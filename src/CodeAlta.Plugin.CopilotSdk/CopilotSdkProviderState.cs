using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeAlta.Plugin.CopilotSdk;

internal sealed record CopilotSdkProviderState(string Kind, string SessionId, int Users, int Assistants, string? Instructions)
{
    public static CopilotSdkProviderState? Read(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.Object } json) return null;
        try
        {
            return json.Deserialize(CopilotSdkJsonContext.Default.CopilotSdkProviderState) is { Kind: CopilotSdkPlugin.PluginId, SessionId.Length: > 0, Users: >= 0, Assistants: >= 0 } state ? state : null;
        }
        catch (JsonException) { return null; }
    }

    public JsonElement ToJson() => JsonSerializer.SerializeToElement(this, CopilotSdkJsonContext.Default.CopilotSdkProviderState);
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CopilotSdkProviderState))]
internal sealed partial class CopilotSdkJsonContext : JsonSerializerContext;
