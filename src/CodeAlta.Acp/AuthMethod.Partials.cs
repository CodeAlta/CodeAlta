using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodeAlta.Acp;

[JsonConverter(typeof(AuthMethodJsonConverter))]
public abstract partial record AuthMethod
{
    /// <summary>
    /// Gets or sets the members of the method that its type does not name, as the agent sent them: the variables of
    /// an <c>env_var</c> method, or what another version of the protocol adds. They are written back with the method.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
}

public sealed partial record AuthMethodAgent : AuthMethod;

public sealed partial record AuthMethodEnvVar : AuthMethod;

public sealed partial record AuthMethodTerminal : AuthMethod;

internal sealed class AuthMethodJsonConverter : JsonConverter<AuthMethod>
{
    public override AuthMethod Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var element = document.RootElement;
        if (!element.TryGetProperty("type", out var typeProperty) ||
            string.IsNullOrWhiteSpace(typeProperty.GetString()) ||
            string.Equals(typeProperty.GetString(), "agent", StringComparison.OrdinalIgnoreCase))
        {
            return element.Deserialize(AuthMethodJsonContext.Default.AuthMethodAgent)
                ?? throw new JsonException("Failed to deserialize ACP auth method.");
        }

        return typeProperty.GetString() switch
        {
            "env_var" => element.Deserialize(AuthMethodJsonContext.Default.AuthMethodEnvVar)
                ?? throw new JsonException("Failed to deserialize ACP env-var auth method."),
            "terminal" => element.Deserialize(AuthMethodJsonContext.Default.AuthMethodTerminal)
                ?? throw new JsonException("Failed to deserialize ACP terminal auth method."),
            _ => element.Deserialize(AuthMethodJsonContext.Default.AuthMethodAgent)
                ?? throw new JsonException("Failed to deserialize ACP auth method."),
        };
    }

    public override void Write(Utf8JsonWriter writer, AuthMethod value, JsonSerializerOptions options)
    {
        // The type of a method is what it is read back by: it is written also for a method that was not read from JSON.
        // An agent method keeps the type it came with, if any: it is the one a method without a type is.
        string? type;
        JsonElement members;
        switch (value)
        {
            case AuthMethodEnvVar envVar:
                type = "env_var";
                members = JsonSerializer.SerializeToElement(envVar, AuthMethodJsonContext.Default.AuthMethodEnvVar);
                break;
            case AuthMethodTerminal terminal:
                type = "terminal";
                members = JsonSerializer.SerializeToElement(terminal, AuthMethodJsonContext.Default.AuthMethodTerminal);
                break;
            case AuthMethodAgent agent:
                type = null;
                members = JsonSerializer.SerializeToElement(agent, AuthMethodJsonContext.Default.AuthMethodAgent);
                break;
            default:
                throw new JsonException($"Unsupported ACP auth method '{value.GetType().FullName}'.");
        }

        writer.WriteStartObject();
        if (type is not null)
        {
            writer.WriteString("type", type);
        }

        foreach (var member in members.EnumerateObject())
        {
            if (type is null || !member.NameEquals("type"))
            {
                member.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.Unspecified,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AuthMethodAgent))]
[JsonSerializable(typeof(AuthMethodEnvVar))]
[JsonSerializable(typeof(AuthMethodTerminal))]
internal sealed partial class AuthMethodJsonContext : JsonSerializerContext;
