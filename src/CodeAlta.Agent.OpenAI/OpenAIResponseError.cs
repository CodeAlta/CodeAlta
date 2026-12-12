using System.Collections.Frozen;
using System.Text.Json;

namespace CodeAlta.Agent.OpenAI;

// Read the original fields before an SDK or a transport adds a status, prefix or parameter to the message.
internal readonly record struct OpenAIResponseError(string? Code, string? Type, string? Message)
{
    // These failures can be reported with status 429, but replaying the same request cannot resolve them.
    private static readonly FrozenDictionary<string, AgentFailureKind> NonRetryableCodes = new Dictionary<string, AgentFailureKind>
    {
        ["api_key_spend_limit_exceeded"] = AgentFailureKind.QuotaExhausted,
        ["flex_unavailable"] = AgentFailureKind.Unavailable,
        ["audio_too_large"] = AgentFailureKind.Other,
        ["audio_too_short"] = AgentFailureKind.Other,
        ["invalid_audio"] = AgentFailureKind.Other,
        ["invalid_audio_data"] = AgentFailureKind.Other,
        ["invalid_audio_format"] = AgentFailureKind.Other,
        ["missing_audio_sample_rate"] = AgentFailureKind.Other,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static bool IsNonRetryable(string? code) => code is not null && NonRetryableCodes.ContainsKey(code);

    public static AgentFailureKind? ClassifyNonRetryable(IReadOnlyList<string> codes)
    {
        foreach (var code in codes)
        {
            if (NonRetryableCodes.TryGetValue(code, out var kind)) return kind;
        }

        return null;
    }

    public static AgentFailureKind? FindNonRetryableSignal(string text)
    {
        foreach (var (code, kind) in NonRetryableCodes)
        {
            if (text.Contains(code, StringComparison.OrdinalIgnoreCase)) return kind;
        }

        return null;
    }

    public static OpenAIResponseError Parse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body) || !body.TrimStart().StartsWith('{'))
        {
            return default;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var error = document.RootElement.TryGetProperty("error"u8, out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : document.RootElement;
            return new(ReadScalar(error, "code"u8), ReadScalar(error, "type"u8), ReadScalar(error, "message"u8));
        }
        catch (JsonException)
        {
            return default;
        }

        static string? ReadScalar(JsonElement element, ReadOnlySpan<byte> name)
            => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
                ? value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Number => value.GetRawText(),
                    _ => null,
                }
                : null;
    }
}
