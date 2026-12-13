using System.Buffers;
using System.Collections.Frozen;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Harness;
using CodeAlta.Agent.Runtime.Tools;
using Microsoft.Copilot;
using Microsoft.Extensions.AI;

namespace CodeAlta.Plugin.CopilotSdk;

internal static class CopilotSdkToolBridge
{
    public static IReadOnlyDictionary<string, AgentToolDefinition> Exposed(IReadOnlyList<AgentToolDefinition> tools)
        => AgentToolBridge.CreateDefinitionMap(tools)
            .Where(static pair => pair.Value.Spec.Exposure != AgentToolExposure.Scripts
                && !AgentBuiltInToolFactory.BuiltInToolNames.Contains(pair.Key, StringComparer.Ordinal))
            .ToFrozenDictionary(StringComparer.Ordinal);

    // Copilot's edit/create argument spellings differ from the names used on CodeAlta's file-change cards.
    public static JsonElement Arguments(string name, JsonElement? arguments)
    {
        if (arguments is not { ValueKind: JsonValueKind.Object } args) return CopilotSdkSession.EmptyObject;
        if (name is not ("edit" or "create")) return args;
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in args.EnumerateObject())
            {
                writer.WritePropertyName(property.Name switch { "old_str" => "old_string", "new_str" => "new_string", "file_text" => "content", _ => property.Name });
                property.Value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return JsonElement.Parse(buffer.WrittenSpan);
    }

    public static ICollection<AIFunctionDeclaration> Wrap(IReadOnlyDictionary<string, AgentToolDefinition> tools, Func<ToolInvocation, CancellationToken, Task<AgentToolResult>> invoke)
        => [.. tools.Select(pair => new CopilotSdkBridgedTool(pair.Key, pair.Value, invoke))];
}

internal sealed class CopilotSdkBridgedTool(string name, AgentToolDefinition definition, Func<ToolInvocation, CancellationToken, Task<AgentToolResult>> invoke) : AIFunction
{
    public override string Name => name;
    public override string Description => definition.Spec.Description;
    public override JsonElement JsonSchema => definition.Spec.InputSchema;
    public override IReadOnlyDictionary<string, object?> AdditionalProperties { get; } = new Dictionary<string, object?> { ["skip_permission"] = true }.ToFrozenDictionary();

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var result = arguments.Context?.TryGetValue(typeof(ToolInvocation), out var value) == true && value is ToolInvocation call && call.ToolName == Name
            ? await invoke(call, cancellationToken).ConfigureAwait(false) : HarnessToolCallBridge.Failure("Missing Copilot tool invocation.");
        var images = result.Items.OfType<AgentToolResultItem.Image>().Select(image => new ToolBinaryResult { Type = ToolBinaryResultType.Image, MimeType = image.MediaType, Data = image.Base64Data, Description = image.DisplayName }).ToList();
        return new ToolResultAIContent(new ToolResultObject
        {
            TextResultForLlm = string.Join('\n', result.Items.OfType<AgentToolResultItem.Text>().Select(text => text.Value)),
            BinaryResultsForLlm = images.Count == 0 ? null : images, ResultType = result.Success ? "success" : "failure", Error = result.Error,
        });
    }
}
