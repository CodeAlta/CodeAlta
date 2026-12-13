using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.CodeMode;

namespace CodeAlta.LiveTool.Scripts;

/// <summary>
/// The tools of a run as functions of its scripts: <c>tools.read_file(args)</c> for the session's tools and the tools of
/// plugins, <c>mcp.&lt;server&gt;.&lt;tool&gt;(args)</c> for the tools of MCP servers. A call runs through the run's own
/// handler (<see cref="IAgentRunToolInvoker"/>), with its permissions and its sandbox.
/// </summary>
public sealed class ToolScriptBinding : ICodeModeCallHandler
{
    /// <summary>The namespace of the session's tools in scripts.</summary>
    public const string ToolsNamespace = "tools";

    /// <summary>The namespace of the tools of MCP servers in scripts.</summary>
    public const string McpNamespace = "mcp";

    private readonly IAgentRunToolInvoker _invoker;

    /// <summary>Creates the binding of the tools of a run.</summary>
    /// <param name="invoker">The tools of the run.</param>
    /// <param name="excluded">Tools scripts reach otherwise, such as <c>alta</c>, whose commands are functions of their own.</param>
    /// <exception cref="ArgumentNullException"><paramref name="invoker"/> or <paramref name="excluded"/> is null.</exception>
    public ToolScriptBinding(IAgentRunToolInvoker invoker, IEnumerable<string> excluded)
    {
        ArgumentNullException.ThrowIfNull(invoker);
        ArgumentNullException.ThrowIfNull(excluded);
        _invoker = invoker;
        var skip = excluded.ToHashSet(StringComparer.Ordinal);
        var groups = invoker.ListTools()
            .Where(spec => !skip.Contains(spec.Name) && !spec.SearchesDeferredTools)
            .GroupBy(static spec => spec.Group ?? string.Empty, StringComparer.Ordinal)
            .OrderBy(static group => group.Key, StringComparer.Ordinal).ToArray();
        NamespaceByServer = Allocate(groups.Where(static group => group.Key.Length > 0).Select(static group => (group.Key, group.Key)))
            .ToFrozenDictionary(static pair => pair.Key, static pair => $"{McpNamespace}.{pair.Value}", StringComparer.Ordinal);

        var byPath = new Dictionary<string, AgentToolSpec>(StringComparer.Ordinal);
        var functions = new List<CodeModeFunction>();
        foreach (var group in groups)
        {
            var isServer = group.Key.Length > 0;
            var prefix = isServer ? NamespaceByServer[group.Key] : ToolsNamespace;
            var leaves = Allocate(group.Select(static spec => (spec.Name, RawName(spec))));
            foreach (var spec in group.OrderBy(static spec => spec.Name, StringComparer.Ordinal))
            {
                var path = $"{prefix}.{leaves[spec.Name]}";
                byPath.Add(path, spec);
                functions.Add(new CodeModeFunction(path)
                {
                    Description = spec.Description,
                    InputSchemaJson = spec.InputSchema.ValueKind == JsonValueKind.Object ? spec.InputSchema.GetRawText() : null,
                    OutputSchemaJson = spec.OutputSchema?.GetRawText(),
                    // A tool of an MCP server without a schema gives its structured content when it has one, else its text.
                    ResultType = spec.OutputSchema is not null ? null : isServer ? "unknown" : "string",
                    Parallel = spec.RunsInParallel,
                    TextArgument = spec.FreeformInput?.ArgumentName,
                });
            }
        }

        ToolByPath = byPath.ToFrozenDictionary(StringComparer.Ordinal);
        Functions = functions;
    }

    internal FrozenDictionary<string, AgentToolSpec> ToolByPath { get; }

    internal FrozenDictionary<string, string> NamespaceByServer { get; }

    internal static string RawName(AgentToolSpec spec)
        => spec.Group is { Length: > 0 } && spec.ScriptName is { Length: > 0 } name ? name : spec.Name;

    // Reserve all plain spellings first: a generated suffix can itself be another tool's real name. Raw names
    // determine the suffix, never the order in which the host listed the tools or their server-specific aliases.
    private static Dictionary<string, string> Allocate(IEnumerable<(string Key, string RawName)> names)
    {
        var groups = names.OrderBy(static name => name.RawName, StringComparer.Ordinal).ThenBy(static name => name.Key, StringComparer.Ordinal)
            .GroupBy(static name => CodeModeNames.ToIdentifier(name.RawName), StringComparer.Ordinal).ToArray();
        var used = groups.Select(static group => group.Key).ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var suffix = group.Count() > 1 || IsReserved(group.Key);
            foreach (var (key, rawName) in group)
            {
                var identifier = group.Key;
                if (suffix)
                {
                    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawName));
                    var stem = $"{identifier}_h{Convert.ToHexStringLower(hash, 0, 4)}";
                    identifier = stem;
                    for (var n = 2; !used.Add(identifier); n++)
                    {
                        identifier = stem + "_" + n.ToString(CultureInfo.InvariantCulture);
                    }
                }

                result.Add(key, identifier);
            }
        }

        return result;
    }

    // Strict-mode keywords, Object.prototype members and hooks invoked implicitly by promises and JSON.
    private static bool IsReserved(string name) => name is
        "arguments" or "await" or "break" or "case" or "catch" or "class" or "const" or "continue" or "debugger" or "default" or "delete" or
        "do" or "else" or "enum" or "eval" or "export" or "extends" or "false" or "finally" or "for" or "function" or "if" or "implements" or
        "import" or "in" or "instanceof" or "interface" or "let" or "new" or "null" or "package" or "private" or "protected" or "public" or
        "return" or "static" or "super" or "switch" or "this" or "throw" or "true" or "try" or "typeof" or "var" or "void" or "while" or "with" or "yield" or
        "constructor" or "__proto__" or "prototype" or "toString" or "toLocaleString" or "valueOf" or "hasOwnProperty" or "isPrototypeOf" or
        "propertyIsEnumerable" or "__defineGetter__" or "__defineSetter__" or "__lookupGetter__" or "__lookupSetter__" or "then" or "toJSON";

    /// <summary>Gets whether a path is a tool that declares its calls idempotent (<see cref="AgentToolSpec.Idempotent"/>).</summary>
    /// <param name="path">The path of a function.</param>
    /// <returns>True when it is one.</returns>
    public bool IsIdempotent(string path) => ToolByPath.TryGetValue(path, out var spec) && spec.Idempotent;

    /// <summary>Gets the functions, one per tool.</summary>
    public IReadOnlyList<CodeModeFunction> Functions { get; }

    /// <summary>Gets whether a path is a tool of this binding.</summary>
    /// <param name="path">The path of a function.</param>
    /// <returns>True when it is one.</returns>
    public bool Contains(string path) => ToolByPath.ContainsKey(path);

    /// <inheritdoc />
    public async ValueTask<CodeModeCallResult> InvokeAsync(CodeModeCall call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (!ToolByPath.TryGetValue(call.Path, out var spec))
        {
            return CodeModeCallResult.Failure(new CodeModeCallError("TypeError", $"`{call.Path}` is not a tool of this session."));
        }

        using var arguments = JsonDocument.Parse(call.ArgumentsJson);
        var result = await _invoker.InvokeAsync(new AgentNestedToolCall(spec.Name, arguments.RootElement.Clone()) { StepId = call.StepId }, cancellationToken).ConfigureAwait(false);
        return Read(result, spec.Name);
    }

    /// <summary>
    /// Reads a tool result as a script receives it: its structured value when the tool gives one (also when the call
    /// failed, as a command that exits with an error code), else its text, else a <c>ToolError</c>.
    /// </summary>
    /// <param name="result">The result of the tool.</param>
    /// <param name="toolName">The name of the tool.</param>
    /// <returns>The outcome of the call.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="result"/> is null.</exception>
    public static CodeModeCallResult Read(AgentToolResult result, string toolName)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Structured is { } structured)
        {
            return CodeModeCallResult.Success(structured.GetRawText());
        }

        var text = new StringBuilder();
        foreach (var item in result.Items)
        {
            var part = item switch
            {
                AgentToolResultItem.Text value => value.Value,
                AgentToolResultItem.Image image => $"[image {image.DisplayName ?? image.MediaType}]",
                AgentToolResultItem.LocalImage image => $"[image {image.DisplayName ?? image.Path}]",
                AgentToolResultItem.ImageUrl => "[image]",
                AgentToolResultItem.ToolReference reference => "Loaded tool: " + reference.ToolName,
                _ => null,
            };
            if (part is null)
            {
                continue;
            }

            if (text.Length > 0)
            {
                text.Append('\n');
            }

            text.Append(part);
        }

        return result.Success
            ? CodeModeCallResult.Text(text.ToString())
            : CodeModeCallResult.Failure(new CodeModeCallError("ToolError", result.Error ?? (text.Length > 0 ? text.ToString() : $"{toolName} failed.")) { Code = toolName });
    }
}
