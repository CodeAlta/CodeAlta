using System.Text;
using System.Text.Json;
using CodeAlta.Acp;
using CodeAlta.Agent;
using CodeAlta.Agent.Harness;

namespace CodeAlta.Plugin.Acp;

/// <summary>Maps the tool calls of an agent to the tool calls a CodeAlta session records.</summary>
internal static class AcpToolCalls
{
    private static readonly string[] ServerSeparators = ["__", "/", ":", ".", "-", "_"];

    /// <summary>
    /// Maps a <c>tool_call</c> to the name, the arguments and the kind of the tool call the session records: a tool of
    /// CodeAlta keeps its name and arguments; a tool of the agent is named by its kind, with names the window shows as
    /// a command, a file read or an edit, and arguments that hold its title and its input.
    /// </summary>
    public static (string Name, JsonElement Arguments, bool CodeAlta) Map(
        JsonElement update,
        IReadOnlyDictionary<string, AgentToolDefinition> codeAltaTools,
        string workingDirectory)
    {
        var title = AcpJson.GetString(update, "title");
        var toolName = AcpJson.GetString(update, "name");
        var kind = AcpJson.GetString(update, "kind");
        update.TryGetProperty("rawInput", out var rawInput);
        var hasLocations = AcpJson.TryGetArray(update, "locations", out var locations) && locations.GetArrayLength() > 0;
        if (FindCodeAltaTool(kind, toolName, title, rawInput, hasLocations, codeAltaTools) is { } tool)
        {
            return (tool.Name, tool.Arguments, true);
        }

        var path = FirstPath(update, rawInput);
        var name = kind switch
        {
            "execute" => "shell",
            "read" => "read",
            "edit" or "delete" or "move" when path is not null => "Edit",
            "edit" or "delete" or "move" => "edit",
            "search" => "search",
            "fetch" => "fetch",
            "think" => "think",
            "switch_mode" => "switch_mode",
            _ => HarnessToolCallBridge.SanitizeName(
                toolName is { Length: > 0 and <= 40 } ? toolName
                : title is { Length: > 0 and <= 40 } ? title
                : "tool"),
        };
        var arguments = AcpJson.Build(writer =>
        {
            writer.WriteStartObject();
            if (title is not null)
            {
                writer.WriteString("title", title);
            }

            if (kind == "execute" && FindCommand(rawInput) is { } command)
            {
                writer.WriteString("command", command);
            }

            if (path is not null)
            {
                // The name the file tools of CodeAlta read the path of a change from: the session follows the file.
                writer.WriteString("file_path", FullPath(path, workingDirectory));
            }

            if (rawInput.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in rawInput.EnumerateObject())
                {
                    if (property.Name is "title" or "command" or "file_path")
                    {
                        continue;
                    }

                    property.WriteTo(writer);
                }
            }
            else if (rawInput.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                writer.WritePropertyName("input");
                rawInput.WriteTo(writer);
            }

            writer.WriteEndObject();
        });
        return (name, arguments, false);
    }

    /// <summary>
    /// Creates the result of a call from its final update: its content, else its raw output, with the pictures of its
    /// content. A read of an image file that reports no picture (the Antigravity CLI says only
    /// <c>Showing binary file of type image/png</c>) has the file as its picture: the session shows what the agent
    /// looked at.
    /// </summary>
    public static AgentToolResult CreateResult(JsonElement update, bool success, string workingDirectory)
    {
        var images = new List<AgentToolResultItem>();
        var text = update.TryGetProperty("content", out var content) ? AcpPrompts.RenderToolContent(content, images) : string.Empty;
        if (string.IsNullOrWhiteSpace(text) && update.TryGetProperty("rawOutput", out var rawOutput) && rawOutput.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            text = rawOutput.ValueKind == JsonValueKind.String ? rawOutput.GetString() ?? string.Empty : rawOutput.GetRawText();
        }

        if (success && images.Count == 0 && ReadImageFile(update, workingDirectory) is { } file)
        {
            images.Add(file);
        }

        if (string.IsNullOrWhiteSpace(text) && (!success || images.Count == 0))
        {
            text = success ? NoOutput : "The tool call failed.";
        }

        return new AgentToolResult(success, string.IsNullOrWhiteSpace(text) ? images : [new AgentToolResultItem.Text(text), .. images], success ? null : text);
    }

    // The largest image file a session accepts.
    private const long ImageFileLimit = 64L * 1024 * 1024;

    // The file of a read of an image, known by its extension: the session checks its bytes.
    private static AgentToolResultItem.Image? ReadImageFile(JsonElement update, string workingDirectory)
    {
        if (AcpJson.GetString(update, "kind") != "read")
        {
            return null;
        }

        update.TryGetProperty("rawInput", out var rawInput);
        if (FirstPath(update, rawInput) is not { } path)
        {
            return null;
        }

        var mediaType = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            _ => null,
        };
        if (mediaType is null)
        {
            return null;
        }

        try
        {
            var file = new FileInfo(FullPath(path, workingDirectory));
            return file.Exists && file.Length is > 0 and <= ImageFileLimit
                ? new AgentToolResultItem.Image(Convert.ToBase64String(File.ReadAllBytes(file.FullName)), mediaType, file.Name)
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns the full path of a file a call names: a path that is not rooted is in the working directory, and on
    /// Windows the path of a file URI (<c>/C:/work/a.png</c>, as the Antigravity CLI names the file of a read that
    /// ended) is the path on its drive.
    /// </summary>
    public static string FullPath(string path, string workingDirectory)
    {
        if (OperatingSystem.IsWindows() && path.Length > 3 && path[0] == '/' && char.IsAsciiLetter(path[1]) && path[2] == ':' && path[3] is '/' or '\\')
        {
            path = path[1..];
        }

        return Path.IsPathFullyQualified(path) ? path : Path.GetFullPath(Path.Combine(workingDirectory, path));
    }

    /// <summary>Creates the result of a call the agent went on from without reporting its end.</summary>
    public static AgentToolResult CreateUnreportedResult() => new(true, [new AgentToolResultItem.Text(NoOutput)]);

    private const string NoOutput = "(no output)";

    /// <summary>Renders a <c>plan</c> update as a checklist.</summary>
    public static string RenderPlan(JsonElement update)
    {
        var builder = new StringBuilder();
        if (AcpJson.TryGetArray(update, "entries", out var entries))
        {
            foreach (var entry in entries.EnumerateArray())
            {
                var status = AcpJson.GetString(entry, "status");
                builder.Append(status switch { "completed" => "- [x] ", "in_progress" => "- [~] ", _ => "- [ ] " })
                    .AppendLine(AcpJson.GetString(entry, "content") ?? string.Empty);
            }
        }

        return builder.Length == 0 ? "Plan updated." : builder.ToString().TrimEnd();
    }

    /// <summary>Renders a <c>plan_update</c> payload (either structured <c>items</c> or <c>markdown</c>).</summary>
    public static string RenderPlanUpdate(JsonElement plan)
    {
        if (string.Equals(AcpJson.GetString(plan, "type"), "markdown", StringComparison.Ordinal))
        {
            var content = AcpJson.GetString(plan, "content");
            if (!string.IsNullOrWhiteSpace(content))
            {
                return content.Trim();
            }

            var path = AcpJson.GetString(plan, "path");
            return string.IsNullOrWhiteSpace(path) ? "Plan updated." : path.Trim();
        }

        return RenderPlan(plan);
    }

    /// <summary>Returns the command of the input of a call that runs one, or <see langword="null"/>.</summary>
    public static string? FindCommand(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var name in (string[])["command", "cmd", "commandLine", "script"])
        {
            if (input.TryGetProperty(name, out var value))
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString();
                }

                if (value.ValueKind == JsonValueKind.Array)
                {
                    return string.Join(' ', value.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.String).Select(static item => item.GetString()));
                }
            }
        }

        return null;
    }

    /// <summary>Returns the first file a call names: its locations, else a path of its input, or <see langword="null"/>.</summary>
    public static string? FirstPath(JsonElement toolCall, JsonElement input)
    {
        if (AcpJson.TryGetArray(toolCall, "locations", out var locations))
        {
            foreach (var location in locations.EnumerateArray())
            {
                if (AcpJson.GetString(location, "path") is { Length: > 0 } path)
                {
                    return path;
                }
            }
        }

        foreach (var name in (string[])["path", "file_path", "filePath", "file"])
        {
            if (AcpJson.GetString(input, name) is { Length: > 0 } path)
            {
                return path;
            }
        }

        return null;
    }

    // The names under which an agent that calls the tools of MCP servers through a tool of its own (Grok Build's
    // `use_tool`: { tool_name: "codealta__exec", tool_input: { ... } }, or Antigravity's `call_mcp_tool`:
    // { ServerName: "codealta", ToolName: "alta", Arguments: { ... } }) gives the tool, its server and its arguments.
    // Matched case-insensitively so camelCase, snake_case and PascalCase wrappers all work.
    private static readonly System.Collections.Immutable.ImmutableArray<string> WrappedToolKeys = ["tool", "toolName", "tool_name"];
    private static readonly System.Collections.Immutable.ImmutableArray<string> WrappedServerKeys = ["server", "serverName", "server_name"];
    private static readonly System.Collections.Immutable.ImmutableArray<string> WrappedArgumentKeys = ["arguments", "tool_input", "toolInput", "input"];

    // A call of a tool of the MCP server of CodeAlta: its title or name names the tool, alone or after the name of the
    // server ("alta", "codealta/alta", "mcp__codealta__alta", "mcp_codealta_alta"), or a tool of the agent that relays
    // MCP calls names it in its input.
    // A relayed call must be known as the tool of CodeAlta it is: the call the agent then makes on the MCP server is
    // matched to it and runs with the session's run, where a call matched to none runs by itself, without the run's
    // tools (a script of `exec` would have no `tools`).
    private static (string Name, JsonElement Arguments)? FindCodeAltaTool(
        string? kind,
        string? toolName,
        string? title,
        JsonElement rawInput,
        bool hasLocations,
        IReadOnlyDictionary<string, AgentToolDefinition> tools)
    {
        if (tools.Count == 0)
        {
            return null;
        }

        var isOtherKind = kind is null or "other";
        // Only "other" (or omitted) and "execute" without file locations (e.g. Antigravity's call_mcp_tool) can wrap
        // CodeAlta MCP calls; file-action kinds ("edit", "delete", "move", "read", ...) must never be rewritten as MCP tools.
        var canWrap = isOtherKind || (string.Equals(kind, "execute", StringComparison.Ordinal) && !hasLocations);
        if (canWrap && FindWrappedCodeAltaTool(rawInput, tools, requireExplicitServer: !isOtherKind) is { } wrappedTool)
        {
            return wrappedTool;
        }

        if (!isOtherKind)
        {
            return null;
        }

        if (toolName is not null && MatchName(toolName.Trim(), tools, out _) is { } matchedName)
        {
            return (matchedName, rawInput.ValueKind == JsonValueKind.Object ? rawInput.Clone() : AcpJson.EmptyObject);
        }

        if (title is null || MatchName(title.Trim(), tools, out _) is not { } name)
        {
            return null;
        }

        return (name, rawInput.ValueKind == JsonValueKind.Object ? rawInput.Clone() : AcpJson.EmptyObject);
    }

    private static (string Name, JsonElement Arguments)? FindWrappedCodeAltaTool(
        JsonElement rawInput,
        IReadOnlyDictionary<string, AgentToolDefinition> tools,
        bool requireExplicitServer)
    {
        if (rawInput.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // A shell command carrying a command field is never treated as a relayed CodeAlta MCP tool.
        if (requireExplicitServer && FindCommand(rawInput) is not null)
        {
            return null;
        }

        if (FirstStringIgnoreCase(rawInput, WrappedToolKeys) is not { } wrapped ||
            MatchName(wrapped.Trim(), tools, out var wrappedHasServerPrefix) is not { } wrappedName)
        {
            return null;
        }

        var server = FirstStringIgnoreCase(rawInput, WrappedServerKeys);
        if (server is not null)
        {
            if (!string.Equals(server.Trim(), AcpPrompts.McpServerName, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }
        else if (requireExplicitServer && !wrappedHasServerPrefix)
        {
            return null;
        }

        return (wrappedName, WrappedArguments(rawInput));
    }

    private static string? FirstStringIgnoreCase(JsonElement input, System.Collections.Immutable.ImmutableArray<string> names)
    {
        foreach (var name in names)
        {
            if (TryGetPropertyIgnoreCase(input, name, out var value) &&
                value.ValueKind == JsonValueKind.String &&
                value.GetString() is { Length: > 0 } text)
            {
                return text;
            }
        }

        return null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement input, string name, out JsonElement value)
    {
        if (input.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in input.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    // The arguments of a relayed call: an object, or an object written as a JSON string.
    private static JsonElement WrappedArguments(JsonElement input)
    {
        foreach (var name in WrappedArgumentKeys)
        {
            if (!TryGetPropertyIgnoreCase(input, name, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Object)
            {
                return value.Clone();
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                try
                {
                    using var document = JsonDocument.Parse(value.GetString()!);
                    if (document.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        return document.RootElement.Clone();
                    }
                }
                catch (JsonException)
                {
                    // Not JSON: not the arguments.
                }
            }
        }

        return AcpJson.EmptyObject;
    }

    /// <summary>Returns whether <paramref name="name" /> identifies <paramref name="expectedToolName" /> in <paramref name="tools" />.</summary>
    public static bool MatchesCodeAltaToolName(string name, string expectedToolName, IReadOnlyDictionary<string, AgentToolDefinition> tools)
        => string.Equals(MatchName(name.Trim(), tools, out _), expectedToolName, StringComparison.Ordinal);

    private static string? MatchName(string text, IReadOnlyDictionary<string, AgentToolDefinition> tools, out bool hasServerPrefix)
    {
        if (tools.ContainsKey(text))
        {
            hasServerPrefix = false;
            return text;
        }

        // "mcp_codealta_alta" is how the Antigravity CLI names the tool, as of 1.5.20.
        foreach (var prefix in (string[])["mcp__", "mcp_", ""])
        {
            foreach (var separator in ServerSeparators)
            {
                var start = prefix + AcpPrompts.McpServerName + separator;
                if (!text.StartsWith(start, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var remainder = text[start.Length..];
                if (separator is ":" or "/" or "-")
                {
                    remainder = remainder.TrimStart();
                }

                if (tools.ContainsKey(remainder))
                {
                    hasServerPrefix = true;
                    return remainder;
                }
            }
        }

        // "alta (codealta)", "alta (MCP: codealta)".
        var open = text.IndexOf(" (", StringComparison.Ordinal);
        if (open > 0 && text.EndsWith(')') && text.Contains(AcpPrompts.McpServerName, StringComparison.OrdinalIgnoreCase) && tools.ContainsKey(text[..open]))
        {
            hasServerPrefix = true;
            return text[..open];
        }

        hasServerPrefix = false;
        return null;
    }
}

/// <summary>Reads the configuration options of a session of an agent: its models and its reasoning efforts.</summary>
internal static class AcpConfigOptions
{
    /// <summary>Returns the option of a category (<c>model</c>, <c>thought_level</c>, <c>mode</c>), else the one with that id.</summary>
    public static JsonElement? Find(JsonElement options, string category)
    {
        if (options.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        JsonElement? byId = null;
        foreach (var option in options.EnumerateArray())
        {
            if (string.Equals(AcpJson.GetString(option, "category"), category, StringComparison.Ordinal))
            {
                return option;
            }

            if (string.Equals(AcpJson.GetString(option, "id"), category, StringComparison.Ordinal))
            {
                byId ??= option;
            }
        }

        return byId;
    }

    /// <summary>Lists the values of a select or boolean option, flattening groups; a value listed twice is kept once.</summary>
    public static IReadOnlyList<AcpOptionValue> Values(JsonElement option)
    {
        if (string.Equals(AcpJson.GetString(option, "type"), "boolean", StringComparison.Ordinal))
        {
            return [new AcpOptionValue("false", "Off", null, default), new AcpOptionValue("true", "On", null, default)];
        }

        var values = new List<AcpOptionValue>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (option.TryGetProperty("options", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            Collect(items);
        }

        return values;

        void Collect(JsonElement array)
        {
            foreach (var item in array.EnumerateArray())
            {
                if (item.TryGetProperty("options", out var group) && group.ValueKind == JsonValueKind.Array)
                {
                    Collect(group);
                    continue;
                }

                if (AcpJson.GetString(item, "value") is { Length: > 0 } value && seen.Add(value))
                {
                    values.Add(new AcpOptionValue(value, AcpJson.GetString(item, "name"), AcpJson.GetString(item, "description"),
                        AcpJson.TryGetObject(item, "_meta", out var meta) ? meta.Clone() : default));
                }
            }
        }
    }

    /// <summary>Returns the current value of a select or boolean config option as a string, or <see langword="null"/>.</summary>
    public static string? CurrentValue(JsonElement option)
    {
        if (option.ValueKind != JsonValueKind.Object || !option.TryGetProperty("currentValue", out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    /// <summary>
    /// Lists the models the <c>model</c> option offers. The options are the whole state of the session for its current
    /// model: that one has the reasoning efforts of the <c>thought_level</c> option, none when there is no such option,
    /// and the other options of the session; what the others have is not known from them.
    /// </summary>
    public static IReadOnlyList<AcpListedModel> ReadModels(JsonElement options)
    {
        if (Find(options, "model") is not { } model)
        {
            return [];
        }

        var current = AcpJson.GetString(model, "currentValue");
        return [.. Values(model).Select(value => string.Equals(value.Value, current, StringComparison.Ordinal)
            ? AcpListedModel.From(value) with { Efforts = ReadEfforts(options), DefaultEffort = CurrentEffort(options), Options = ReadModelOptions(options) }
            : AcpListedModel.From(value))];
    }

    /// <summary>
    /// Returns the option of the reasoning effort: the <c>thought_level</c> option whose values are efforts. A model may
    /// have another one, such as Cursor's <c>thinking</c> on or off beside its <c>effort</c>, or instead of it: that one is
    /// an option of the model (<see cref="ReadModelOptions"/>).
    /// </summary>
    public static JsonElement? EffortOption(JsonElement options)
    {
        if (options.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var option in options.EnumerateArray())
        {
            if (IsThoughtLevel(option) && Values(option).Any(static value => ToEffort(value.Value) is not null and not AgentReasoningEffort.None))
            {
                return option;
            }
        }

        return null;
    }

    /// <summary>
    /// Lists the options of the current model, as CodeAlta offers them: those of <c>model_config</c> (its context, a fast
    /// mode) and a <c>thought_level</c> option that is not the effort, such as a toggle of thinking. An option of another
    /// category is a setting of the session, not of its model.
    /// </summary>
    public static IReadOnlyList<AgentModelOption> ReadModelOptions(JsonElement options)
    {
        if (options.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var effort = EffortOption(options) is { } effortOption ? AcpJson.GetString(effortOption, "id") : null;
        var listed = new List<AgentModelOption>();
        foreach (var option in options.EnumerateArray())
        {
            var id = AcpJson.GetString(option, "id");
            var category = AcpJson.GetString(option, "category");
            if (string.IsNullOrWhiteSpace(id) || category is not ("model_config" or "thought_level") ||
                string.Equals(id, effort, StringComparison.Ordinal))
            {
                continue;
            }

            var type = AcpJson.GetString(option, "type");
            if (string.Equals(type, "boolean", StringComparison.Ordinal))
            {
                var currentBool = CurrentValue(option);
                if (currentBool is not ("true" or "false"))
                {
                    continue;
                }

                listed.Add(new AgentModelOption(
                    id,
                    AcpJson.GetString(option, "name") is { Length: > 0 } boolName ? boolName : id,
                    [new AgentModelOptionValue("false", "Off"), new AgentModelOptionValue("true", "On")],
                    currentBool)
                {
                    Description = AcpJson.GetString(option, "description"),
                });
                continue;
            }

            if (type is not null && !string.Equals(type, "select", StringComparison.Ordinal))
            {
                continue;
            }

            var values = Values(option).Select(static value => new AgentModelOptionValue(value.Value, value.Name)).ToArray();
            var current = AcpJson.GetString(option, "currentValue");
            if (values.Length < 2 || current is null || !values.Any(value => string.Equals(value.Value, current, StringComparison.Ordinal)))
            {
                continue;
            }

            listed.Add(new AgentModelOption(id, AcpJson.GetString(option, "name") is { Length: > 0 } name ? name : id, values, current)
            {
                Description = AcpJson.GetString(option, "description"),
            });
        }

        return listed;
    }

    /// <summary>Lists the reasoning efforts the <c>thought_level</c> option offers now, as CodeAlta names them.</summary>
    public static IReadOnlyList<AgentReasoningEffort> ReadEfforts(JsonElement options)
        => EffortOption(options) is { } option
            ? [.. Values(option).Select(static value => ToEffort(value.Value)).OfType<AgentReasoningEffort>().Distinct()]
            : [];

    /// <summary>Returns the reasoning effort the <c>thought_level</c> option is set to, or <see langword="null"/>.</summary>
    public static AgentReasoningEffort? CurrentEffort(JsonElement options)
        => EffortOption(options) is { } option ? ToEffort(AcpJson.GetString(option, "currentValue")) : null;

    /// <summary>Returns the value of the <c>thought_level</c> option that stands for an effort, or <see langword="null"/>.</summary>
    public static string? EffortValue(JsonElement options, AgentReasoningEffort effort)
        => EffortOption(options) is { } option
            ? Values(option).Select(static value => value.Value).FirstOrDefault(value => ToEffort(value) == effort)
            : null;

    // The category of the effort, or its id for an agent that gives no category.
    private static bool IsThoughtLevel(JsonElement option)
        => AcpJson.GetString(option, "category") is { } category
            ? string.Equals(category, "thought_level", StringComparison.Ordinal)
            : string.Equals(AcpJson.GetString(option, "id"), "thought_level", StringComparison.Ordinal);

    /// <summary>Creates the request that sets a select option of a session to a value.</summary>
    public static SetSessionConfigOptionRequest CreateSetRequest(string sessionId, string configId, string value)
        => new()
        {
            Value = AcpJson.Build(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("sessionId", sessionId);
                writer.WriteString("configId", configId);
                writer.WriteString("value", value);
                writer.WriteEndObject();
            }),
        };

    /// <summary>Creates the request that sets a boolean option of a session.</summary>
    public static SetSessionConfigOptionRequest CreateSetBooleanRequest(string sessionId, string configId, bool value)
        => new()
        {
            Value = AcpJson.Build(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("sessionId", sessionId);
                writer.WriteString("configId", configId);
                writer.WriteString("type", "boolean");
                writer.WriteBoolean("value", value);
                writer.WriteEndObject();
            }),
        };

    public static AgentReasoningEffort? ToEffort(string? value)
        => value?.Trim().ToLowerInvariant() switch
        {
            "none" or "off" => AgentReasoningEffort.None,
            "minimal" => AgentReasoningEffort.Minimal,
            "low" => AgentReasoningEffort.Low,
            "medium" => AgentReasoningEffort.Medium,
            "high" => AgentReasoningEffort.High,
            "xhigh" or "x-high" or "extra-high" => AgentReasoningEffort.XHigh,
            "max" or "maximum" => AgentReasoningEffort.Max,
            _ => null,
        };
}

/// <summary>Says how a prompt ended when it did not end as it should.</summary>
internal static class AcpStopReasons
{
    public static string? Describe(JsonElement stopReason, string agentName)
        => (stopReason.ValueKind == JsonValueKind.String ? stopReason.GetString() : null) switch
        {
            "max_tokens" => $"_{agentName} stopped: its output limit was reached._",
            "max_turn_requests" => $"_{agentName} stopped: the limit of its model requests for one turn was reached._",
            "refusal" => $"_{agentName} refused to go on with this request._",
            "error" => $"_{agentName} stopped because of an error._",
            _ => null,
        };
}
