using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CodeAlta.Agent;

/// <summary>A search of the tool that finds deferred tools.</summary>
/// <param name="Query">What the model looks for, in its own words.</param>
/// <param name="Limit">The most tools to return.</param>
/// <param name="SessionId">The session that searches.</param>
public sealed record AgentToolSearchQuery(string Query, int Limit, string SessionId);

/// <summary>A tool a search found.</summary>
/// <param name="ToolName">Its name in the session (<see cref="AgentToolSpec.Name"/>).</param>
/// <param name="Description">What it does, in one line, or null.</param>
public sealed record AgentToolSearchHit(string ToolName, string? Description);

/// <summary>Finds the tools that match a search, best first.</summary>
/// <param name="query">The search.</param>
/// <param name="cancellationToken">Stops the search.</param>
/// <returns>The tools found, of any state: those not deferred in the session are said to be there already.</returns>
public delegate ValueTask<IReadOnlyList<AgentToolSearchHit>> AgentToolSearchHandler(AgentToolSearchQuery query, CancellationToken cancellationToken);

/// <summary>
/// The tool that finds deferred tools (<see cref="AgentToolSpec.Deferred"/>) by what they do and loads them: its result names
/// each one with an <see cref="AgentToolResultItem.ToolReference"/>, which the provider expands into the definition of the tool.
/// </summary>
/// <remarks>
/// Its name, description and schema never change, so that the tools of a request stay the same from one request to the next:
/// a provider caches them at the start of the prompt.
/// </remarks>
public static class AgentToolSearch
{
    /// <summary>The name of the tool.</summary>
    public const string ToolName = "tool_search";

    /// <summary>The description of the tool.</summary>
    public const string Description =
        "Find tools that are not loaded yet by what they do, and load them: the MCP tools of the configured servers and other tools of CodeAlta. " +
        "Describe the task in a few words (\"post a message on slack\", \"create a github issue\"). The tools found are loaded at once: call them in your next step. " +
        "Search again with other words when nothing fits.";

    private const int DefaultLimit = 5;
    private const int MaximumLimit = 10;

    /// <summary>Creates the tool.</summary>
    /// <param name="search">What finds the tools.</param>
    /// <returns>The tool, which searches deferred tools (<see cref="AgentToolSpec.SearchesDeferredTools"/>).</returns>
    /// <exception cref="ArgumentNullException"><paramref name="search"/> is null.</exception>
    public static AgentToolDefinition Create(AgentToolSearchHandler search)
    {
        ArgumentNullException.ThrowIfNull(search);
        using var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"query":{"type":"string","description":"What the tool you need does, in a few words."},"limit":{"type":"integer","description":"The most tools to load, 1 to 10; 5 when left out."}},"required":["query"],"additionalProperties":false}
            """);
        return new AgentToolDefinition(
            new AgentToolSpec(ToolName, Description, schema.RootElement.Clone()) { SearchesDeferredTools = true },
            (invocation, cancellationToken) => SearchAsync(search, invocation, cancellationToken));
    }

    private static async Task<AgentToolResult> SearchAsync(AgentToolSearchHandler search, AgentToolInvocation invocation, CancellationToken cancellationToken)
    {
        var arguments = invocation.Arguments;
        var query = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("query", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(query))
        {
            const string missing = "Give `query`: what the tool you need does.";
            return new AgentToolResult(false, [new AgentToolResultItem.Text(missing)], missing);
        }

        var limit = arguments.TryGetProperty("limit", out var limitValue) && limitValue.ValueKind == JsonValueKind.Number && limitValue.TryGetInt32(out var given)
            ? Math.Clamp(given, 1, MaximumLimit)
            : DefaultLimit;
        var runTools = invocation.RunTools;
        IReadOnlyList<AgentToolSearchHit> hits = await search(new AgentToolSearchQuery(query, limit, invocation.SessionId), cancellationToken).ConfigureAwait(false);
        // Where the index has nothing (it is off, or has not read a new list of tools yet), the words of the deferred tools do.
        if (runTools is not null && !hits.Any(hit => runTools.IsDeferred(hit.ToolName)))
        {
            hits = [.. hits, .. MatchWords(query, runTools.GetDeferredTools(), limit)];
        }

        var loaded = new List<AgentToolSearchHit>();
        var present = new List<AgentToolSearchHit>();
        foreach (var hit in hits)
        {
            if (loaded.Count + present.Count >= limit) break;
            if (runTools?.IsDeferred(hit.ToolName) == true) loaded.Add(hit);
            else if (runTools?.IsDirect(hit.ToolName) == true) present.Add(hit);
        }

        var text = new StringBuilder();
        if (loaded.Count == 0 && present.Count == 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"No tool matched \"{query}\". Search again with other words, or look further with `alta search \"{query}\" --kind tool,mcp,skill`.");
            return new AgentToolResult(true, [new AgentToolResultItem.Text(text.ToString())]);
        }

        foreach (var hit in loaded) text.Append("Loaded: ").Append(Line(hit)).Append('\n');
        foreach (var hit in present) text.Append("Already loaded: ").Append(Line(hit)).Append('\n');
        return new AgentToolResult(true, [new AgentToolResultItem.Text(text.ToString().TrimEnd()), .. loaded.Select(static hit => new AgentToolResultItem.ToolReference(hit.ToolName))]);
    }

    private static IEnumerable<AgentToolSearchHit> MatchWords(string query, IReadOnlyList<AgentToolSpec> tools, int limit)
    {
        var tails = new HashSet<string>(StringComparer.Ordinal);
        var words = Tokens(query, tails).Distinct(StringComparer.Ordinal).Take(32).ToArray();
        if (words.Length == 0 || tools.Count == 0) return [];

        // Bound the BM25F pass as in Code Mode, but honor explicit names anywhere in the query.
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(static term => term.Length >= 2 && term.Any(char.IsLetterOrDigit))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entries = tools.Select(tool => new SearchEntry(tool, terms)).ToArray();
        Rank(entries, words, tails);

        // A named tool must beat any number of incidental matches, even in a long multi-tool query.
        return entries
            .Where(static entry => entry.LiteralNameMatch || entry.Score > 0)
            .OrderByDescending(static entry => entry.LiteralNameMatch)
            .ThenByDescending(static entry => entry.IdentifierMatch)
            .ThenByDescending(static entry => entry.Score)
            .ThenBy(static entry => entry.Tool.Name.Length)
            .ThenBy(static entry => entry.Tool.Name, StringComparer.Ordinal)
            .Take(limit)
            .Select(static entry => new AgentToolSearchHit(entry.Tool.Name, FirstLine(entry.Tool.Description)));
    }

    private sealed class SearchEntry
    {
        public SearchEntry(AgentToolSpec tool, HashSet<string> terms)
        {
            Tool = tool;
            var separator = tool.Name.LastIndexOf("__", StringComparison.Ordinal);
            var leaf = separator < 0 ? tool.Name : tool.Name[(separator + 2)..];
            var script = string.IsNullOrWhiteSpace(tool.ScriptName) ? leaf : tool.ScriptName;
            LiteralNameMatch = terms.Contains(tool.Name) || terms.Contains(leaf) || terms.Contains(script);
            var scriptTokens = Tokens(script);
            var nameTokens = Tokens(tool.Name);
            Fields = [scriptTokens, nameTokens, Tokens(tool.Group), Tokens(tool.GroupDescription), Tokens(tool.Description)];
            Names = [scriptTokens.LastOrDefault(), nameTokens.LastOrDefault(), leaf == script ? null : Tokens(leaf).LastOrDefault()];
        }

        public AgentToolSpec Tool { get; }
        public string[][] Fields { get; }
        private string?[] Names { get; }
        public bool LiteralNameMatch { get; }
        public bool IdentifierMatch { get; private set; }
        public double Score { get; set; }

        public double NameBoost(string word)
        {
            var boost = 0d;
            foreach (var token in Fields[0])
            {
                if (token == word)
                {
                    boost = 1;
                    break;
                }

                if (word.Length >= 3 && token.StartsWith(word, StringComparison.Ordinal)) boost = 0.4;
            }

            foreach (var name in Names)
            {
                if (name == word)
                {
                    IdentifierMatch = true;
                    return 2;
                }

                if (word.Length >= 3 && name is not null && name.StartsWith(word, StringComparison.Ordinal))
                {
                    boost = 1.5;
                }
            }

            return boost;
        }

        public double Frequency(string word, ReadOnlySpan<double> weights, ReadOnlySpan<double> averages)
        {
            const double B = 0.75;
            var frequency = 0d;
            for (var field = 0; field < Fields.Length; field++)
            {
                var tokens = Fields[field];
                var count = tokens.AsSpan().Count(word);
                frequency += weights[field] * count / (1 - B + B * tokens.Length / averages[field]);
            }

            return frequency;
        }
    }

    // BM25F: normalize each field separately, then saturate the combined frequency once per tool.
    private static void Rank(SearchEntry[] entries, string[] words, HashSet<string> tails)
    {
        const double K1 = 1.5;
        // Leaf, full name, server, server summary, tool description.
        ReadOnlySpan<double> weights = [8, 4, 4, 1.5, 0.5];
        Span<double> averages = stackalloc double[weights.Length];
        for (var field = 0; field < weights.Length; field++)
        {
            averages[field] = Math.Max(1, entries.Average(entry => entry.Fields[field].Length));
        }

        var matches = new (double Frequency, double Boost)[entries.Length];
        foreach (var word in words)
        {
            var documents = 0;
            var names = 0;
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                var frequency = entry.Frequency(word, weights, averages);
                var boost = entry.NameBoost(word);
                matches[i] = (frequency, boost);
                if (frequency > 0) documents++;
                if (boost > 0) names++;
            }

            // Server summaries can list every operation. A rare leaf word still distinguishes its tool.
            var idf = Math.Log((entries.Length + 1d) / (documents + 0.5));
            var nameIdf = Math.Log((entries.Length + 1d) / (names + 0.5));

            // A guessed verb can be wrong: "find_callers" is stronger evidence for get_callers
            // than a standalone mention of "callers" among other search terms.
            if (tails.Contains(word)) nameIdf *= 2;
            for (var i = 0; i < entries.Length; i++)
            {
                var (frequency, boost) = matches[i];
                entries[i].Score += idf * (K1 + 1) * frequency / (K1 + frequency) + nameIdf * boost;
            }
        }
    }

    // Keep repeated parts for term frequency. The last token of an identifier is its joined spelling,
    // so getDiagnostics, get_diagnostics and Get-Diagnostics match each other.
    private static string[] Tokens(string? text, HashSet<string>? tails = null)
    {
        if (string.IsNullOrEmpty(text)) return [];

        var tokens = new List<string>();
        var index = 0;
        while (index < text.Length)
        {
            if (!char.IsLetterOrDigit(text[index]))
            {
                index++;
                continue;
            }

            var first = tokens.Count;
            while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] is '_' or '-' or '.' or '/'))
            {
                if (!char.IsLetterOrDigit(text[index]))
                {
                    index++;
                    continue;
                }

                var start = index++;
                while (index < text.Length && char.IsLetterOrDigit(text[index]))
                {
                    var previous = text[index - 1];
                    var current = text[index];
                    if (char.IsDigit(previous) != char.IsDigit(current) ||
                        (char.IsUpper(current) && (char.IsLower(previous) || (index + 1 < text.Length && char.IsLower(text[index + 1])))))
                    {
                        break;
                    }

                    index++;
                }

                tokens.Add(text[start..index].ToLowerInvariant());
            }

            if (tokens.Count > first + 1)
            {
                tails?.Add(tokens[^1]);
                tokens.Add(string.Concat(tokens.Skip(first)));
            }
        }

        tokens.RemoveAll(static token => token.Length < 2);
        return tokens.ToArray();
    }

    private static string FirstLine(string text)
    {
        var end = text.IndexOfAny(['\n', '\r']);
        var line = end < 0 ? text : text[..end];
        return line.Length > 200 ? line[..200] + "…" : line;
    }

    private static string Line(AgentToolSearchHit hit)
        => string.IsNullOrWhiteSpace(hit.Description) ? hit.ToolName : hit.ToolName + " — " + hit.Description.Trim();
}
