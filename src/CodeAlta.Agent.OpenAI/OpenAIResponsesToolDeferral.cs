#pragma warning disable OPENAI001
#pragma warning disable SCME0001

using System.Buffers;
using System.ClientModel.Primitives;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;
using OpenAI;
using OpenAI.Responses;

namespace CodeAlta.Agent.OpenAI;

// OpenAI 2.15 can read and write extensible ResponseTool and ResponseItem models but has no factories for
// tool search. Keep them in the SDK collections, not a patch over $.tools or $.input: a second write, the
// request fingerprint and a continuation clone then all see exactly the same tools and items.
internal sealed partial class OpenAIResponsesToolDeferral
{
    private readonly List<ToolNamespace> _namespaces = [];
    private readonly HashSet<string> _searchCallIds = new(StringComparer.Ordinal);

    public OpenAIResponsesToolDeferral(AgentTurnRequest request, bool allowStrictTools)
    {
        if (!request.Tools.Any(static tool => tool.Spec.Deferred)) return;

        // Assign aliases once, over the whole registration, not just the hits of an individual search.
        var groups = AgentToolBridge.CreateDefinitionMap(request.Tools)
            .Where(pair => pair.Value.Spec.Deferred && request.DisabledTools?.Contains(pair.Value.Spec.Name) != true &&
                !AgentToolPatterns.IsDisabled(pair.Value.Spec.Name, request.DisabledToolPatterns))
            .GroupBy(static pair => string.IsNullOrWhiteSpace(pair.Value.Spec.Group) ? "tools" : pair.Value.Spec.Group, StringComparer.Ordinal)
            .OrderBy(static group => group.Key, StringComparer.Ordinal);
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var name = AgentToolBridge.GetRegisteredToolName(InvalidNamespaceCharacters().Replace(group.Key, "_"), usedNames);
            var functions = new List<DeferredFunction>();
            foreach (var (registeredName, tool) in group.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                var parameters = AgentToolBridge.CreateOpenAIInputSchema(tool.Spec.InputSchema, allowStrictTools, out var strict);
                functions.Add(new DeferredFunction(registeredName, tool.Spec, parameters, strict));
            }

            var description = group.Select(static pair => pair.Value.Spec.GroupDescription).FirstOrDefault(static text => !string.IsNullOrWhiteSpace(text));
            _namespaces.Add(new ToolNamespace(name, description ?? $"Tools of {name}.", functions));
        }
    }

    public void AddTools(CreateResponseOptions options, IReadOnlyList<AgentToolDefinition> tools)
    {
        if (_namespaces.Count == 0) return;
        foreach (var group in _namespaces)
        {
            options.Tools.Add(ModelReaderWriter.Read<ResponseTool>(
                Write(writer => WriteNamespace(writer, group, group.Functions)), ModelReaderWriterOptions.Json, OpenAIContext.Default)!);
        }

        if (tools.FirstOrDefault(static tool => tool.Spec.SearchesDeferredTools) is { } search)
        {
            var declaration = Write(writer =>
            {
                writer.WriteString("type", "tool_search");
                writer.WriteString("execution", "client");
                writer.WriteString("description", search.Spec.Description);
                writer.WritePropertyName("parameters");
                AgentToolBridge.CreateOpenAIInputSchema(search.Spec.InputSchema, allowStrict: false, out _).WriteTo(writer);
            });
            options.Tools.Add(ModelReaderWriter.Read<ResponseTool>(declaration, ModelReaderWriterOptions.Json, OpenAIContext.Default)!);
        }
    }

    public static bool IsSearchCall(ResponseItem item)
        => item.Patch.TryGetValue("$.type"u8, out string? type) ? type == "tool_search_call" : item.Kind.ToString() == "tool_search_call";

    public static AgentMessagePart.ToolCall ReadSearchCall(ResponseItem item)
    {
        if (!item.Patch.TryGetValue("$.call_id"u8, out string? id) || string.IsNullOrWhiteSpace(id) ||
            !item.Patch.TryGetJson("$.arguments"u8, out var json))
        {
            throw new JsonException("Missing call_id or arguments in a tool_search_call.");
        }

        var arguments = JsonElement.Parse(json.Span);
        if (arguments.ValueKind == JsonValueKind.String)
        {
            arguments = JsonElement.Parse(arguments.GetString()!);
        }

        if (arguments.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("Expected an object for tool_search_call arguments.");
        }

        return new AgentMessagePart.ToolCall(id, AgentToolSearch.ToolName, arguments) { IsToolSearch = true };
    }

    public ResponseItem CreateSearchCall(AgentMessagePart.ToolCall call)
    {
        _searchCallIds.Add(call.CallId);
        var data = Write(writer =>
        {
            writer.WriteString("type", "tool_search_call");
            writer.WriteString("call_id", call.CallId);
            writer.WriteString("execution", "client");
            writer.WritePropertyName("arguments");
            call.Arguments.WriteTo(writer);
        });
        return ModelReaderWriter.Read<ResponseItem>(data, ModelReaderWriterOptions.Json, OpenAIContext.Default)!;
    }

    public ResponseItem? CreateSearchOutput(AgentMessagePart.ToolResult result)
    {
        if (!_searchCallIds.Remove(result.CallId)) return null;

        var hits = result.Result.Items.OfType<AgentToolResultItem.ToolReference>()
            .Select(static reference => reference.ToolName).ToHashSet(StringComparer.Ordinal);
        var data = Write(writer =>
        {
            writer.WriteString("type", "tool_search_output");
            writer.WriteString("call_id", result.CallId);
            writer.WriteString("execution", "client");
            writer.WriteString("status", "completed");
            writer.WriteStartArray("tools");
            foreach (var group in _namespaces)
            {
                var matched = group.Functions.Where(function => hits.Contains(function.Spec.Name)).ToArray();
                if (matched.Length == 0) continue;
                writer.WriteStartObject();
                WriteNamespace(writer, group, matched);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        });
        return ModelReaderWriter.Read<ResponseItem>(data, ModelReaderWriterOptions.Json, OpenAIContext.Default)!;
    }

    private static void WriteNamespace(Utf8JsonWriter writer, ToolNamespace group, IReadOnlyList<DeferredFunction> functions)
    {
        writer.WriteString("type", "namespace");
        writer.WriteString("name", group.Name);
        writer.WriteString("description", group.Description);
        writer.WriteStartArray("tools");
        foreach (var function in functions)
        {
            writer.WriteStartObject();
            writer.WriteString("type", "function");
            writer.WriteString("name", function.Name);
            writer.WriteString("description", function.Spec.Description);
            writer.WritePropertyName("parameters");
            function.Parameters.WriteTo(writer);
            writer.WriteBoolean("strict", function.Strict);
            writer.WriteBoolean("defer_loading", true);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static BinaryData Write(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        write(writer);
        writer.WriteEndObject();
        writer.Flush();
        return BinaryData.FromBytes(buffer.WrittenMemory);
    }

    [GeneratedRegex(@"[^a-zA-Z0-9_-]+")]
    private static partial Regex InvalidNamespaceCharacters();

    private sealed record ToolNamespace(string Name, string Description, List<DeferredFunction> Functions);
    private sealed record DeferredFunction(string Name, AgentToolSpec Spec, JsonElement Parameters, bool Strict);
}
