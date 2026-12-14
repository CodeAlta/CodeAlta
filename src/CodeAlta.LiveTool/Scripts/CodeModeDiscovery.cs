using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Agent.Runtime;
using CodeAlta.CodeMode;
using CodeAlta.Orchestration.Runtime.Scripts;

namespace CodeAlta.LiveTool.Scripts;

/// <summary>
/// What a script learns of its own functions: <c>codemode.help()</c> lists the namespaces, <c>codemode.search()</c>
/// finds functions by what they do, <c>codemode.describe()</c> gives their TypeScript declarations. The answers come
/// in the script, after the cached part of the prompt, so the model learns the API without a longer prompt. The scripts
/// of the library are found too, as <c>workflow:&lt;name&gt;</c>, which <c>workflow("name", args)</c> runs.
/// </summary>
public sealed partial class CodeModeDiscovery : ICodeModeCallHandler
{
    /// <summary>The namespace of discovery in scripts.</summary>
    public const string Namespace = "codemode";

    /// <summary>The prefix of the paths of the scripts of the library in the results of search.</summary>
    public const string WorkflowPrefix = "workflow:";

    private readonly Func<CodeModeApi> _api;
    private readonly Func<IReadOnlyList<CodeModeLibraryScript>>? _scripts;
    private readonly Dictionary<string, CodeModeMcpServerMetadata> _servers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _uiPaths = new(StringComparer.Ordinal);
    private readonly string _uncached;

    private const string UiNote = "[UI view: call directly or via alta mcp tool call when the rendered view is needed]";
    private const string IndexServer = "Index a server with alta.mcp.tool.search({ server: \"<id>\" }) for the next exec.";

    /// <summary>Creates the discovery of an API.</summary>
    /// <param name="api">The API of the run, the discovery functions included.</param>
    /// <exception cref="ArgumentNullException"><paramref name="api"/> is null.</exception>
    public CodeModeDiscovery(Func<CodeModeApi> api)
        : this(api, null)
    {
    }

    /// <summary>Creates the discovery of an API and of the scripts of a library.</summary>
    /// <param name="api">The API of the run, the discovery functions included.</param>
    /// <param name="scripts">Lists the scripts of the library the run sees (those of its project and of its space), or null for none.</param>
    /// <exception cref="ArgumentNullException"><paramref name="api"/> is null.</exception>
    public CodeModeDiscovery(Func<CodeModeApi> api, Func<IReadOnlyList<CodeModeLibraryScript>>? scripts)
        : this(api, scripts, null, CodeModeMcpMetadata.Empty)
    {
    }

    internal CodeModeDiscovery(Func<CodeModeApi> api, Func<IReadOnlyList<CodeModeLibraryScript>>? scripts, ToolScriptBinding? tools, CodeModeMcpMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(api);
        _api = api;
        _scripts = scripts;
        _uncached = metadata.UncachedServers.Count == 0 ? string.Empty
            : $"Not yet cached: {string.Join(", ", metadata.UncachedServers.Order(StringComparer.Ordinal))}. {IndexServer}";
        if (tools is null || metadata.Servers.Count == 0)
        {
            return;
        }

        // Join only bound servers, by raw keys. A normalized namespace is not a server key, nor a leaf a tool name.
        foreach (var (key, prefix) in tools.NamespaceByServer)
        {
            if (metadata.Servers.TryGetValue(key, out var server))
            {
                _servers.Add(prefix, server);
            }
        }

        foreach (var (path, spec) in tools.ToolByPath)
        {
            if (spec.Group is { Length: > 0 } key && metadata.Servers.TryGetValue(key, out var server)
                && server.UiToolNames?.Contains(ToolScriptBinding.RawName(spec)) == true)
            {
                _uiPaths.Add(path);
            }
        }
    }

    /// <summary>Gets the discovery functions, for the API of a run.</summary>
    public static IReadOnlyList<CodeModeFunction> Functions { get; } =
    [
        new($"{Namespace}.help")
        {
            Description = "Lists the namespaces of this session, or the functions of one (`{ path: \"alta.session\" }`), with one line each.",
            InputSchemaJson = """{"type":"object","properties":{"path":{"type":"string","description":"A namespace, such as alta.session or mcp.github."}}}""",
            ResultType = "string",
        },
        new($"{Namespace}.search")
        {
            Description = "Finds functions, and scripts of the library (`workflow:<name>`, run with workflow(\"name\", args)), by what they do. Read the declaration of a result with describe before calling it.",
            InputSchemaJson = """{"type":"object","properties":{"query":{"type":"string","description":"What you want to do, in a few words."},"limit":{"type":"integer","minimum":1,"description":"The most results, 10 by default."}},"required":["query"]}""",
            // A string says why nothing matched.
            ResultType = "{ path: string; description: string }[] | string",
        },
        new($"{Namespace}.describe")
        {
            Description = "Gives the TypeScript declaration of a function, or of every function of a namespace.",
            InputSchemaJson = """{"type":"object","properties":{"path":{"type":"string","description":"A function or a namespace, such as alta.session.create."}},"required":["path"]}""",
            ResultType = "string",
        },
    ];

    // The functions a script calls by their own name. They are what scripts are written with, so search gives those that
    // match first, and help and describe know them: models that searched for sessions found only `alta.session.*`, whose
    // send does not wait for the answer. One that needs a function of the host is there only when the run has it.
    private static IReadOnlyList<GlobalFunction> Globals { get; } =
    [
        new("agent", "Starts a sub-agent: creates a child session for a part of the work, sends it the prompt, waits for it and resolves with its final answer, or with the JSON value it answered when schema is given. Several at once with Promise.all or parallel. It runs on the model and the reasoning effort of this session, unless model, tier or reasoning say otherwise; an option it does not take is an error.",
            CodeModeAgentBinding.AgentDeclaration,
            CodeModeAgentBinding.Path),
        new("session", "Creates a sub-agent session the script keeps for several prompts: run(prompt) sends one and resolves with its answer, close() ends it; with worktree: true it works in its own git worktree, named by worktree.",
            CodeModeAgentBinding.SessionDeclaration,
            CodeModeAgentBinding.Path),
        new("workflow", "Runs a script of the library by its name (search finds them as workflow:<name>), or a script file, with its arguments, and resolves with what it returns.",
            "declare function workflow(name: string, args?: Record<string, unknown>): Promise<any>;\ndeclare function workflow(file: { scriptPath: string }, args?: Record<string, unknown>): Promise<any>;",
            null),
        new("parallel", "Runs functions at once, at most limit (8) at a time; a failure is null in the results and a warning in the output.",
            "declare function parallel<T>(thunks: (() => Promise<T>)[], options?: { limit?: number }): Promise<(T | null)[]>;",
            null),
        new("pipeline", "Takes each item through stages on its own, without waiting for the other items at each stage; an item that fails is null.",
            "declare function pipeline(items: unknown[], ...stages: ((value: any, index: number) => unknown)[]): Promise<unknown[]>;",
            null),
        new("step", "Groups the calls of one part of the work under an id; a resumed run replays the recorded result of a step that completed.",
            "declare function step<T>(id: string, fn: () => T | Promise<T>): Promise<T>;",
            null),
        new("ask", "Asks the user a question and resolves with the answer; throws an AskError when nobody can answer.",
            "declare function ask(question: string, options?: { choices?: string[]; default?: string }): Promise<string>;",
            CodeModeAskBinding.Path),
        new("notify", "Tells the user with a notification of CodeAlta: one of the system while CodeAlta is in the background, a notice in the window otherwise. A click opens the session named, else the session that runs the script; resolves with shown false when nothing can show it.",
            "declare function notify(notification: string | { title: string; body?: string; tone?: \"info\" | \"success\" | \"warning\" | \"danger\"; session?: string }): Promise<{ shown: boolean }>;",
            CodeModeNotifyBinding.Path),
        new("image", "Attaches a picture file (PNG, JPEG, GIF or WebP, 8 MB at most) to the result of the script: the user sees it, and the model too. A relative path starts from the working folder; 8 pictures per run at most.",
            "declare function image(path: string, options?: { title?: string }): void;",
            null),
        new("present", "Shows Markdown to the user on the card of the run, at once; each call adds a part, and the result tells the model what was presented. For a long run the user waits on (progress, intermediate findings) and for a report; the value the script returns stays for the model.",
            "declare function present(markdown: string): void;",
            null),
        new("sleep", "Waits: milliseconds, or \"30s\", \"5m\", \"2h\", \"1d\" (7 days at most).",
            "declare function sleep(duration: number | string): Promise<void>;",
            null),
        new("store", "Keeps a JSON value for the later scripts of this session; load(key) reads it back.",
            "declare function store(key: string, value: unknown): Promise<void>;\ndeclare function load(key: string): Promise<any>;",
            CodeModeValueBinding.StorePath),
    ];

    /// <inheritdoc />
    public ValueTask<CodeModeCallResult> InvokeAsync(CodeModeCall call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        using var document = JsonDocument.Parse(call.ArgumentsJson);
        var arguments = document.RootElement;
        var api = _api();
        return ValueTask.FromResult(call.Path switch
        {
            $"{Namespace}.help" => CodeModeCallResult.Text(Help(api, String(arguments, "path"))),
            $"{Namespace}.search" => Search(api, Scripts(), String(arguments, "query") ?? string.Empty, arguments.TryGetProperty("limit", out var limit) && limit.TryGetInt32(out var count) ? count : 10),
            $"{Namespace}.describe" => String(arguments, "path")?.Trim() is { } scriptPath && scriptPath.StartsWith(WorkflowPrefix, StringComparison.Ordinal)
                ? DescribeScript(Scripts(), scriptPath[WorkflowPrefix.Length..])
                : FindGlobal(api, String(arguments, "path")) is { } global ? CodeModeCallResult.Text(DescribeGlobal(global))
                : Describe(api, String(arguments, "path") ?? string.Empty),
            _ => CodeModeCallResult.Failure(new CodeModeCallError("TypeError", $"`{call.Path}` is not a function of {Namespace}.")),
        });
    }

    private string Help(CodeModeApi api, string? path)
    {
        var prefix = path?.Trim().TrimEnd('.') ?? string.Empty;
        if (FindGlobal(api, prefix) is { } global)
        {
            return DescribeGlobal(global);
        }

        if (prefix == ToolScriptBinding.McpNamespace)
        {
            var directory = new StringBuilder();
            foreach (var (name, count) in Namespaces(api, prefix).OrderBy(static group => group.Name, StringComparer.Ordinal))
            {
                directory.Append(name).Append(" (").Append(count.ToString(CultureInfo.InvariantCulture)).Append(count == 1 ? " tool)" : " tools)");
                if (_servers.TryGetValue(name, out var server))
                {
                    AppendDetail(server.Title);
                    AppendDetail(server.Description);
                    AppendDetail(server.Summary);
                }

                void AppendDetail(string? value)
                {
                    if (FirstLine(value) is { Length: > 0 } detail) directory.Append(" — ").Append(detail);
                }

                directory.Append('\n');
            }

            if (directory.Length > 0)
            {
                directory.Append("Call codemode.help({ path: \"mcp.<server>\" }) for full server instructions and tools.\n");
            }
            else
            {
                directory.Append("No MCP tools are bound in this run.\n");
            }

            return directory.Append(_uncached).ToString().TrimEnd();
        }

        var functions = api.Under(prefix).ToArray();
        if (functions.Length == 0)
        {
            return $"No function under `{prefix}`. Namespaces: {string.Join(", ", Namespaces(api, string.Empty).Select(static entry => entry.Name))}. {GlobalsLine(api)}";
        }

        var builder = new StringBuilder();
        // A server has only leaves. Even for a large one, show the tools rather than treating each as a namespace.
        var groups = prefix.StartsWith(ToolScriptBinding.McpNamespace + ".", StringComparison.Ordinal) ? [] : Namespaces(api, prefix).ToArray();
        if (prefix.Length == 0 || groups.Length > 12)
        {
            foreach (var (name, count) in groups)
            {
                builder.Append(name).Append(" (").Append(count.ToString(CultureInfo.InvariantCulture)).Append(count == 1 ? " function)\n" : " functions)\n");
            }

            builder.Append("Call codemode.help({ path }) for the functions of a namespace, codemode.describe({ path }) for their declarations.");
            if (prefix.Length == 0)
            {
                builder.Append('\n').Append(GlobalsLine(api));
            }

            return builder.ToString();
        }

        var instructions = _servers.GetValueOrDefault(prefix)?.Instructions;
        if (!string.IsNullOrWhiteSpace(instructions))
        {
            builder.Append("Server instructions:\n").Append(InstructionDocumentLoader.TruncateUtf8OnLineBoundary(instructions, 8192, out var truncated));
            builder.Append(truncated ? "\n… (instructions truncated)\n\n" : "\n\n");
        }

        foreach (var function in functions.Take(200))
        {
            builder.Append(function.Path).Append(" — ").Append(FirstLine(function.Description));
            if (_uiPaths.Contains(function.Path))
            {
                builder.Append(' ').Append(UiNote);
            }

            builder.Append('\n');
        }

        if (functions.Length > 200)
        {
            builder.Append("… ").Append((functions.Length - 200).ToString(CultureInfo.InvariantCulture)).Append(" more: narrow the path.\n");
        }

        return builder.ToString().TrimEnd();
    }

    // The namespaces one level below a prefix, with the number of functions under each.
    private static IEnumerable<(string Name, int Count)> Namespaces(CodeModeApi api, string prefix)
    {
        var depth = prefix.Length == 0 ? 1 : prefix.Count(static c => c == '.') + 2;
        return api.Under(prefix)
            .Select(function => string.Join('.', function.Path.Split('.').Take(depth)))
            .GroupBy(static name => name, StringComparer.Ordinal)
            .Select(static group => (group.Key, group.Count()));
    }

    // The scripts of the library, or none when it cannot be read.
    private IReadOnlyList<CodeModeLibraryScript> Scripts()
    {
        try
        {
            return _scripts?.Invoke() ?? [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static CodeModeCallResult DescribeScript(IReadOnlyList<CodeModeLibraryScript> scripts, string name)
        => scripts.FirstOrDefault(script => script.Name == name) is { } script
            ? CodeModeCallResult.Text(BuiltInAltaCommandContributor.Declaration(script))
            : CodeModeCallResult.Failure(new CodeModeCallError("TypeError", $"No script `{name}` in the library of this session: alta.script.list({{}}) lists them."));

    private CodeModeCallResult Search(CodeModeApi api, IReadOnlyList<CodeModeLibraryScript> scripts, string query, int limit)
    {
        query = query.Trim();
        var words = Tokens(query).Distinct(StringComparer.Ordinal).Take(32).ToArray();
        if (words.Length == 0)
        {
            return CodeModeCallResult.Failure(new CodeModeCallError("TypeError", "codemode.search({ query }): say what you want to do, in a few words."));
        }

        var entries = Entries(api, scripts).ToArray();
        Rank(entries, words);
        var hits = entries.Where(static entry => entry.Score > 0)
            .OrderByDescending(entry => entry.Path == query)
            .ThenByDescending(static entry => entry.GlobalNameMatched && entry.Matches >= 2)
            .ThenByDescending(static entry => entry.Score)
            .ThenBy(static entry => entry.Path.Length)
            .ThenBy(static entry => entry.Path, StringComparer.Ordinal)
            .Take(Math.Clamp(limit, 1, 50))
            .ToArray();
        if (hits.Length == 0)
        {
            // Compare short identifiers, not entire descriptions or unbounded user input.
            var needle = words.MaxBy(static word => word.Length)!;
            needle = needle[..Math.Min(needle.Length, 64)];
            var near = entries.OrderBy(entry => entry.Fields[0].Concat(entry.Fields[1])
                    .Select(token => Distance(token[..Math.Min(token.Length, 64)], needle)).DefaultIfEmpty(int.MaxValue).Min())
                .ThenBy(static entry => entry.Path.Length)
                .ThenBy(static entry => entry.Path, StringComparer.Ordinal)
                .Take(3).Select(static entry => entry.Path);
            var guidance = _uncached.Length == 0 ? $"alta.mcp.list({{}}) lists configured servers. {IndexServer}" : _uncached;
            return CodeModeCallResult.Text($"No function matches `{query}`. Did you mean? {string.Join(", ", near)}. " +
                $"codemode.help({{ path: \"mcp\" }}) lists MCP namespaces. {guidance} Use alta.mcp.activate only for direct calls or rendered views.");
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var hit in hits)
            {
                writer.WriteStartObject();
                writer.WriteString("path", hit.Path);
                writer.WriteString("description", hit.Description);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return CodeModeCallResult.Success(Encoding.UTF8.GetString(stream.ToArray()));
    }

    private static IEnumerable<GlobalFunction> AvailableGlobals(CodeModeApi api)
        => Globals.Where(global => global.Requires is null || api.Under(global.Requires).Any());

    // A function called by name, `load` with `store`.
    private static GlobalFunction? FindGlobal(CodeModeApi api, string? name)
    {
        var trimmed = name?.Trim().TrimEnd('(', ')', ' ');
        return string.IsNullOrEmpty(trimmed) ? null
            : AvailableGlobals(api).FirstOrDefault(global => global.Name == trimmed || global.Declaration.Contains($"function {trimmed}(", StringComparison.Ordinal));
    }

    private static string DescribeGlobal(GlobalFunction global) => $"/** {global.Description} */\n{global.Declaration}";

    private static string GlobalsLine(CodeModeApi api)
    {
        var globals = AvailableGlobals(api).ToArray();
        return $"Functions called by name: {string.Join(", ", globals.Select(static global => global.Name == "store" ? "store, load" : global.Name))} (codemode.describe({{ path: \"{globals[0].Name}\" }}) gives one).";
    }

    // A function a script calls by its name, outside the namespaces.
    private sealed record GlobalFunction(string Name, string Description, string Declaration, string? Requires);

    private IEnumerable<SearchEntry> Entries(CodeModeApi api, IReadOnlyList<CodeModeLibraryScript> scripts)
    {
        foreach (var global in AvailableGlobals(api))
        {
            // These are also how callers refer to the helpers, rather than to commands under alta.session or alta.script.
            var aliases = global.Name switch
            {
                "agent" => "sub-agent session",
                "session" => "sub-agent",
                "workflow" => "library script",
                "store" => "load",
                _ => string.Empty,
            };
            yield return new SearchEntry(global.Name, global.Description, global.Name, aliases, global.Description, null, null, global: true);
        }

        foreach (var function in api.Functions)
        {
            if (function.Path.StartsWith(Namespace + ".", StringComparison.Ordinal))
            {
                continue;
            }

            var dot = function.Path.LastIndexOf('.');
            var scope = function.Path[..dot];
            var metadata = _servers.TryGetValue(scope, out var server) ? $"{server.Title} {server.Description} {server.Summary}" : null;
            yield return new SearchEntry(function.Path, FirstLine(function.Description), function.Path[(dot + 1)..], scope,
                function.Description, metadata, function.InputSchemaJson);
        }

        foreach (var script in scripts)
        {
            if (script.Problem is null)
            {
                yield return new SearchEntry(WorkflowPrefix + script.Name,
                    $"Script of the library, run with workflow(\"{script.Name}\", args): {FirstLine(script.Description)}",
                    script.Name, "workflow library script", script.Description, script.WhenToUse, script.ParametersSchemaJson);
            }
        }
    }

    private sealed class SearchEntry
    {
        public SearchEntry(string path, string description, string leaf, string scope, string? body, string? summary, string? schema, bool global = false)
        {
            Path = path;
            Description = description;
            Global = global;
            var (names, descriptions) = Arguments(schema);
            Fields = [Tokens(leaf), Tokens(scope), Tokens(body), Tokens(summary), Tokens(names), Tokens(descriptions)];
        }

        public string Path { get; }
        public string Description { get; }
        public string[][] Fields { get; }
        public bool GlobalNameMatched { get; private set; }
        public int Matches { get; set; }
        public double Score { get; set; }

        private bool Global { get; }

        public double Frequency(string word, ReadOnlySpan<double> weights, ReadOnlySpan<double> averages)
        {
            const double B = 0.65;
            var frequency = 0d;
            for (var field = 0; field < weights.Length; field++)
            {
                var tokens = Fields[field];
                var count = 0d;
                foreach (var token in tokens)
                {
                    if (token == word)
                    {
                        count++;
                    }
                    else if (IsPrefix(word, token))
                    {
                        count += 0.4;
                    }
                }

                if (count > 0)
                {
                    frequency += weights[field] * count / (1 - B + B * tokens.Length / averages[field]);
                    GlobalNameMatched |= Global && field <= 1;
                }
            }

            return frequency;
        }

        // The last token of a leaf is its whole spelling. Keep "lookup" above "lookupUser" and both above a
        // description repeating "lookup": the name boost, unlike term frequency, is not subject to saturation.
        public double NameBoost(string word)
        {
            if (Fields[0] is not [.., var leaf])
            {
                return 0;
            }

            return leaf == word ? 1 : IsPrefix(word, leaf) ? 0.65 : 0;
        }

        private static bool IsPrefix(string word, string token) => word.Length >= 3 && token.StartsWith(word, StringComparison.Ordinal);
    }

    // BM25F: normalize each field's frequency by its own typical length before weighting and saturating.
    // Count a document just once for IDF, even if a term occurs in both its name and its description.
    private static void Rank(SearchEntry[] entries, string[] words)
    {
        const double K1 = 1.5;
        // Leaf, namespace, description, server summary, argument names, argument descriptions.
        ReadOnlySpan<double> weights = [6, 3, 1.5, 1, 2.5, 1];
        Span<double> averages = stackalloc double[weights.Length];
        for (var field = 0; field < weights.Length; field++)
        {
            averages[field] = Math.Max(1, entries.Average(entry => entry.Fields[field].Length));
        }

        var frequencies = new double[entries.Length];
        foreach (var word in words)
        {
            var documents = 0;
            for (var i = 0; i < entries.Length; i++)
            {
                frequencies[i] = entries[i].Frequency(word, weights, averages);
                if (frequencies[i] > 0)
                {
                    documents++;
                    entries[i].Matches++;
                }
            }

            var idf = Math.Log(1 + (entries.Length - documents + 0.5) / (documents + 0.5));
            for (var i = 0; i < entries.Length; i++)
            {
                var frequency = frequencies[i];
                if (frequency > 0)
                {
                    entries[i].Score += idf * ((K1 + 1) * frequency / (K1 + frequency) + entries[i].NameBoost(word));
                }
            }
        }
    }

    // Preserve repeated words for term frequency. Keep both the parts of an identifier and the unbroken spelling,
    // so findSymbolReferences, find_symbol_references and findsymbolreferences can find each other.
    private static string[] Tokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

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
            while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] is '_' or '-'))
            {
                if (text[index] is '_' or '-')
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
                tokens.Add(string.Concat(tokens.Skip(first)));
            }
        }

        return tokens.ToArray();
    }

    private static (string? Names, string? Descriptions) Arguments(string? schemaJson)
    {
        if (string.IsNullOrEmpty(schemaJson))
        {
            return default;
        }

        try
        {
            using var schema = JsonDocument.Parse(schemaJson);
            if (schema.RootElement.ValueKind == JsonValueKind.Object && schema.RootElement.TryGetProperty("properties", out var properties)
                && properties.ValueKind == JsonValueKind.Object)
            {
                var names = new StringBuilder();
                var descriptions = new StringBuilder();
                foreach (var property in properties.EnumerateObject())
                {
                    names.Append(property.Name).Append(' ');
                    descriptions.Append(String(property.Value, "description")).Append(' ');
                }

                return (names.ToString(), descriptions.ToString());
            }
        }
        catch (JsonException)
        {
            // A malformed schema cannot contribute keywords, but the function itself is still searchable.
        }

        return default;
    }

    // The most functions one describe declares: more would not fit the result of a script.
    private const int MaxDescribed = 100;

    private CodeModeCallResult Describe(CodeModeApi api, string path)
    {
        var trimmed = path.Trim().TrimEnd('.');
        var functions = api.Under(trimmed).ToArray();
        // A function every member of a namespace carries (`alta.session.create.help`) is declared once, at its root.
        if (functions.Length == 0 && trimmed.LastIndexOf('.') is > 0 and var dot && api.Under(trimmed[..dot]).Any()
            && api.Find(trimmed[..trimmed.IndexOf('.')] + trimmed[dot..]) is { OnEveryMember: true } carried)
        {
            functions = [carried with { Path = trimmed }];
        }

        if (functions.Length == 0)
        {
            var near = api.Functions.Select(static function => function.Path)
                .OrderBy(candidate => Distance(candidate, trimmed))
                .FirstOrDefault();
            return CodeModeCallResult.Failure(new CodeModeCallError("TypeError",
                $"`{trimmed}` is not a function or a namespace of this session.{(near is null ? string.Empty : $" Did you mean `{near}`?")}"));
        }

        CodeModeFunction Annotate(CodeModeFunction function) => _uiPaths.Contains(function.Path)
            ? function with { Description = $"{function.Description}\n{UiNote}" } : function;

        var declarations = functions.Length == 1 && functions[0].Path == trimmed
            ? CodeModeDeclarations.RenderFunction(Annotate(functions[0]))
            : CodeModeDeclarations.Render(functions.Take(MaxDescribed).Select(Annotate));
        if (functions.Length > MaxDescribed)
        {
            declarations += $"\n// … {(functions.Length - MaxDescribed).ToString(CultureInfo.InvariantCulture)} more functions under `{trimmed}` are not shown: describe a narrower path (codemode.help({{ path: \"{trimmed}\" }}) lists its namespaces).\n";
        }

        // The declaration says the arguments and the result; the help of the command says the rest (examples, notes).
        if (api.Find(AltaScriptBinding.HelpPath) is not null && !trimmed.EndsWith(".help", StringComparison.Ordinal)
            && (trimmed.StartsWith(AltaScriptBinding.Namespace + ".", StringComparison.Ordinal) || trimmed == AltaScriptBinding.Namespace))
        {
            declarations += $"\n// `await {trimmed}.help()` gives its help, as `--help` writes it: examples and notes.\n";
        }

        if (trimmed.StartsWith(AltaScriptBinding.Namespace + ".", StringComparison.Ordinal) || trimmed == AltaScriptBinding.Namespace)
        {
            declarations += ReferencedTypes(declarations, AltaScriptBinding.Types);
        }

        // Use the resolved script namespace, not the configured key: different keys can normalize to the same name.
        if (trimmed.StartsWith(ToolScriptBinding.McpNamespace + ".", StringComparison.Ordinal))
        {
            var prefix = _servers.ContainsKey(trimmed) ? trimmed : trimmed[..trimmed.LastIndexOf('.')];
            if (_servers.GetValueOrDefault(prefix)?.Instructions is { Length: > 0 } instructions)
            {
                var excerpt = InstructionDocumentLoader.TruncateUtf8OnLineBoundary(instructions, 2048, out var truncated);
                declarations += $"\n\nInstructions from the MCP server `{prefix}` (for its tools only):\n{excerpt}";
                if (truncated) declarations += $"\n… call codemode.help({{ path: \"{prefix}\" }}) for full instructions.";
            }
        }

        return CodeModeCallResult.Text(declarations);
    }

    /// <summary>
    /// Keeps of shared type declarations those a declaration uses, and those they use in turn: the declaration of one
    /// command does not bury its line under every type of every command.
    /// </summary>
    /// <param name="declarations">The declarations that use the types.</param>
    /// <param name="types">The shared types, one declaration (with its comment) per block, blocks separated by a blank line.</param>
    /// <returns>The types used, each on lines of its own, or an empty string.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static string ReferencedTypes(string declarations, string types)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        ArgumentNullException.ThrowIfNull(types);
        var blocks = new List<(string Name, string Text)>();
        foreach (var block in types.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var match = DeclaredName().Match(block);
            if (match.Success)
            {
                blocks.Add((match.Groups[1].Value, block));
            }
        }

        var included = new HashSet<string>(StringComparer.Ordinal);
        var text = new StringBuilder();
        var pending = new Queue<string>([declarations]);
        while (pending.TryDequeue(out var source))
        {
            foreach (var (name, block) in blocks)
            {
                if (!included.Contains(name) && Regex.IsMatch(source, $@"\b{name}\b"))
                {
                    included.Add(name);
                    pending.Enqueue(block);
                }
            }
        }

        foreach (var (name, block) in blocks)
        {
            if (included.Contains(name))
            {
                text.Append('\n').Append(block).Append('\n');
            }
        }

        return text.ToString();
    }

    [GeneratedRegex(@"(?:interface|type)\s+(\w+)")]
    private static partial Regex DeclaredName();

    private static string? String(JsonElement arguments, string name)
        => arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var line = text.AsSpan().Trim();
        var end = line.IndexOfAny('\r', '\n');
        if (end >= 0)
        {
            line = line[..end].TrimEnd();
        }

        return line.Length <= 160 ? line.ToString() : string.Concat(line[..(char.IsHighSurrogate(line[159]) ? 159 : 160)], "…");
    }

    private static int Distance(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }
}

/// <summary>Sends each call of a script to the handler of its namespace.</summary>
public sealed class CodeModeCallRouter : ICodeModeCallHandler
{
    private readonly IReadOnlyList<(string Namespace, ICodeModeCallHandler Handler)> _handlers;

    /// <summary>Creates a router.</summary>
    /// <param name="handlers">The handlers, by the path they run or by the first segment of the paths they run.</param>
    /// <exception cref="ArgumentNullException"><paramref name="handlers"/> is null.</exception>
    public CodeModeCallRouter(IReadOnlyList<(string Namespace, ICodeModeCallHandler Handler)> handlers)
    {
        ArgumentNullException.ThrowIfNull(handlers);
        _handlers = handlers;
    }

    /// <inheritdoc />
    public ValueTask<CodeModeCallResult> InvokeAsync(CodeModeCall call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        // A handler of the exact path first (codemode.agent), then the handler of its namespace.
        foreach (var (name, handler) in _handlers)
        {
            if (name == call.Path)
            {
                return handler.InvokeAsync(call, cancellationToken);
            }
        }

        var root = call.Path.Split('.', 2)[0];
        foreach (var (name, handler) in _handlers)
        {
            if (name == root)
            {
                return handler.InvokeAsync(call, cancellationToken);
            }
        }

        return ValueTask.FromResult(CodeModeCallResult.Failure(new CodeModeCallError("TypeError", $"`{call.Path}` is not a function of this session.")));
    }
}
