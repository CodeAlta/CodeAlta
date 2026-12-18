using System.Text;
using CodeAlta.Agent.Runtime;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Mcp;

/// <summary>The cached servers and the keys of servers still to index, visible to one session.</summary>
public sealed record McpDirectorySnapshot(IReadOnlyList<McpDirectoryServer> Servers, IReadOnlyList<string> UncachedServers);

/// <summary>What a script can learn about a server, using the original server key and tool names.</summary>
public sealed record McpDirectoryServer(string ServerKey, string Summary, string? Instructions, IReadOnlySet<string>? UiToolNames)
{
    /// <summary>Gets the server's display title, if supplied.</summary>
    public string? Title { get; init; }

    /// <summary>Gets the server's description of its capabilities, if supplied.</summary>
    public string? Description { get; init; }
}

internal static class McpServerDirectory
{
    private const int ServerBytes = 250;
    private const int DirectoryBytes = 4096;

    internal static McpDirectorySnapshot Snapshot(IReadOnlyList<McpCachedServer> visible)
    {
        var servers = new List<McpDirectoryServer>();
        var uncached = new List<string>();
        foreach (var server in visible)
        {
            if (server.Status == McpCachedServerStatus.Uncached)
            {
                uncached.Add(server.ServerKey);
                continue;
            }

            var uiTools = server.HasUiTools
                ? server.Loaded.Concat(server.Deferred).Where(static tool => tool.UiResourceUri is not null)
                    .Select(static tool => tool.Name).ToHashSet(StringComparer.Ordinal)
                : null;
            servers.Add(new McpDirectoryServer(server.ServerKey, Summary(server), server.Instructions, uiTools)
            {
                Title = server.ServerTitle, Description = server.ServerDescription,
            });
        }

        return new McpDirectorySnapshot(servers, uncached);
    }

    internal static string Format(McpCachedCatalog catalog, IReadOnlyList<string> activeServers, PluginSystemPromptContext context)
    {
        var exec = context.IsRun && context.HasCodeMode;
        var deferred = context.IsRun && context.ProviderDefersTools;
        var guidance = Guidance(context, exec, deferred, catalog.VisibleServers.Any(static server => server.Status == McpCachedServerStatus.Uncached));
        const string heading = "MCP servers:";
        const string omitted = "\n- … (more servers)";
        var builder = new StringBuilder(heading);
        var remaining = DirectoryBytes - Encoding.UTF8.GetByteCount(heading) - Encoding.UTF8.GetByteCount(guidance);
        var maxServers = Math.Max(1, catalog.Policy.PromptMaxServers);
        var shown = 0;
        // The catalog is ordered by key. Keep active servers first when the directory has to omit some.
        var active = activeServers.ToHashSet(StringComparer.Ordinal);
        foreach (var server in catalog.VisibleServers.OrderByDescending(server => active.Contains(server.ServerKey)))
        {
            var line = ServerLine(server, active.Contains(server.ServerKey), exec, deferred);
            var bytes = 1 + Encoding.UTF8.GetByteCount(line);
            var reserve = shown + 1 < catalog.VisibleServers.Count ? Encoding.UTF8.GetByteCount(omitted) : 0;
            if (shown >= maxServers || bytes + reserve > remaining)
            {
                builder.Append(omitted);
                break;
            }

            builder.Append('\n').Append(line);
            remaining -= bytes;
            shown++;
        }

        return builder.Append(guidance).ToString();
    }

    private static string Guidance(PluginSystemPromptContext context, bool exec, bool deferred, bool uncached)
    {
        var guidance = new StringBuilder();
        if (deferred)
        {
            guidance.Append("\nUse `").Append(context.UsesHarnessToolSearch ? "ToolSearch" : "tool_search").Append("` to find deferred tools.");
        }

        if (exec)
        {
            guidance.Append("\nCached tools need no activation in `exec`. Get full server instructions and tools with `codemode.help({ path: \"mcp.<server>\" })`. Use `codemode.search({ query })`, `codemode.describe({ path })`, then `mcp.<server>.<tool>(args)`.");
        }

        if (context.HasAlta)
        {
            if (!exec && !deferred)
            {
                guidance.Append("\nFind tools with `alta mcp tool search --server <id> --query <words>`; inspect with `alta mcp tool describe --server <id> --tool <name>`; call with `alta mcp tool call --server <id> --tool <name> --arguments '<json>'`.");
            }
            else if (uncached)
            {
                guidance.Append("\nFor uncached servers use `alta mcp tool search --server <id>`").Append(exec ? " to index tools for the next `exec`." : ".");
            }

            guidance.Append("\nFor direct calls activate just one tool: `alta mcp activate <id>/<tool>`.");
        }

        return guidance.ToString();
    }

    private static string ServerLine(McpCachedServer server, bool active, bool exec, bool deferred)
    {
        var label = active ? "Active"
            : server.Status != McpCachedServerStatus.Cached ? "Inactive"
            : server.Deferred.Count == 0 ? "Loaded"
            : !exec && !deferred && server.Loaded.Count > 0 ? "Partly loaded"
            : !exec && !deferred ? "Inactive"
            : deferred ? "Deferred" : "Available in `exec`";
        // Leave room for the closing code span and cache status even for an unusually long server key.
        var key = Limit(McpPlugin.OneLine(server.ServerKey, ServerBytes), ServerBytes / 2);
        var prefix = $"- {label}: `{key}` ";
        return prefix + NamespaceDescription(server, ServerBytes - Encoding.UTF8.GetByteCount(prefix));
    }

    internal static string NamespaceDescription(McpCachedServer server) => NamespaceDescription(server, ServerBytes);

    private static string NamespaceDescription(McpCachedServer server, int maxBytes)
    {
        var count = server.EligibleToolCount switch
        {
            0 => string.Empty,
            1 => "1 tool: ",
            var n => FormattableString.Invariant($"{n} tools: "),
        };
        // Reserve space for the tool count and names even when both the key and title are long.
        var title = McpPlugin.OneLine(server.ServerTitle ?? string.Empty, ServerBytes);
        var description = McpPlugin.OneLine(server.ServerDescription ?? string.Empty, ServerBytes);
        if (title.Equals(server.ServerKey, StringComparison.OrdinalIgnoreCase)) title = string.Empty;
        var budget = Math.Min(110, maxBytes - 64);
        var text = title.Length == 0 ? description : description.Length == 0 ? title : $"{Limit(title, budget / 2)} — {description}";
        var heading = text.Length == 0 ? string.Empty : Limit(text, budget) + " · ";
        return Limit($"{heading}{count}{Summary(server)}", maxBytes);
    }

    // Only capability names from the model-visible catalog, never free-form instructions in the directory.
    private static string Summary(McpCachedServer server)
    {
        if (server.Status == McpCachedServerStatus.Uncached) return "(not yet cached)";
        if (server.Status == McpCachedServerStatus.CachedEmpty) return "(0 tools)";
        var names = string.Join(", ", server.RepresentativeToolNames.Select(static name => McpPlugin.OneLine(name, ServerBytes)));
        var more = server.EligibleToolCount > server.RepresentativeToolNames.Count ? ", …" : string.Empty;
        return Limit(names + more, ServerBytes);
    }

    private static string Limit(string text, int maxBytes)
        => Encoding.UTF8.GetByteCount(text) <= maxBytes ? text
            : InstructionDocumentLoader.TruncateUtf8OnLineBoundary(text, maxBytes - "…"u8.Length, out _) + "…";
}
