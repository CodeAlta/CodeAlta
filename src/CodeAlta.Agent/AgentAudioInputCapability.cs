using System.Text.Json;

namespace CodeAlta.Agent;

/// <summary>Reads model audio-input metadata independently of the provider's transport.</summary>
public static class AgentAudioInputCapability
{
    /// <summary>Returns the advertised support, or null when the model gives no usable answer.</summary>
    public static bool? Read(AgentModelInfo? model)
    {
        if (model?.Capabilities is not { } metadata) return null;

        var advertised = false;
        foreach (var (key, value) in metadata)
        {
            if (key.Equals("supportsAudioInput", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("audioInput", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("supportsAudio", StringComparison.OrdinalIgnoreCase))
            {
                // A provider can explicitly disable audio even if a model catalog adds it to the modalities.
                if (value is false or JsonElement { ValueKind: JsonValueKind.False }) return false;
                if (value is true or JsonElement { ValueKind: JsonValueKind.True }) advertised = true;
            }
        }

        if (advertised) return true;
        bool? modalities = null;
        foreach (var (key, value) in metadata)
        {
            if (key.Equals("inputModalities", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("input_modalities", StringComparison.OrdinalIgnoreCase))
            {
                modalities = value switch
                {
                    IEnumerable<object?> items => items.Any(IsAudio),
                    JsonElement { ValueKind: JsonValueKind.Array } array => array.EnumerateArray().Any(item => IsAudio(item)),
                    _ => modalities,
                };
                if (modalities == true) return true;
            }
        }

        return modalities;

        static bool IsAudio(object? value)
            => string.Equals(value is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : value as string,
                "audio", StringComparison.OrdinalIgnoreCase);
    }
}
