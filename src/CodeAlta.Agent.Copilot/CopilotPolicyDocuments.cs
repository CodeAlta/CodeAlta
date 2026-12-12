using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Copilot.Rpc;

namespace CodeAlta.Agent.Copilot;

// A null source denotes the effective setting. Keep additional values from before composition (in particular,
// intersected permissions.allow lists, which are absent from resolved.settings) and typed projections.
internal sealed record CopilotPolicyValue(string Key, JsonElement Value, string? Source);

internal sealed record CopilotPolicyDocuments
{
    internal IReadOnlyList<CopilotPolicyValue> Values { get; init; } = [];
    internal IReadOnlyList<string> Sources { get; init; } = [];
    internal bool Complete { get; init; }

    internal static CopilotPolicyDocuments Capture(ManagedSettingsResolvedData resolved, IList<ManagedSettingsLayer> layers,
        ManagedSettingsValues? typed, JsonElement? permissions)
    {
        var sources = new HashSet<string>(StringComparer.Ordinal);
        if (resolved.ServerManaged) sources.Add("server");
        if (resolved.DeviceManaged) sources.Add("device");
        if (resolved.PolicyHelperManaged == true) sources.Add("policyHelper");
        if (resolved.ClientManaged == true) sources.Add("client");
        if (sources.Count == 0 && resolved.Source.Value is { Length: > 0 } source && source != "none") sources.Add(source);

        var values = Entries(resolved.Settings, null).ToList();
        var effective = values.ToLookup(static entry => entry.Key, StringComparer.Ordinal);
        foreach (var layer in layers)
        {
            if (layer.Settings is not { ValueKind: JsonValueKind.Object }) continue;
            sources.Add(layer.Source);
            AddAdditional(Entries(layer.Settings, layer.Source));
        }
        if (typed is not null)
        {
            AddAdditional(Entries(JsonSerializer.SerializeToElement(typed, PolicyJsonContext.Default.ManagedSettingsValues), "values"));
        }

        var intersected = resolved.PermissionsAllowIntersected == true;
        if ((intersected || resolved.Settings is null) && (permissions ?? resolved.PermissionsContext?.Permissions) is { } context)
            AddAdditional([new CopilotPolicyValue("permissions", context.Clone(), "permissionsContext")]);

        // An absent document is normal for an unmanaged account, not for one with a policy or named keys.
        var names = values.Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        if (resolved.Settings is { ValueKind: JsonValueKind.Object } settings)
            foreach (var property in settings.EnumerateObject()) names.Add(property.Name);
        var complete = resolved.Settings is { ValueKind: JsonValueKind.Object }
            && resolved.ManagedKeys.All(names.Contains)
            && (!intersected || values.Count(entry => entry.Key == "permissions.allow") >= 2);
        return new CopilotPolicyDocuments { Values = values, Sources = [.. sources], Complete = complete };

        void AddAdditional(IEnumerable<CopilotPolicyValue> entries)
        {
            foreach (var entry in entries)
                if (!effective[entry.Key].Any(item => JsonElement.DeepEquals(item.Value, entry.Value))) values.Add(entry);
        }
    }

    private static IEnumerable<CopilotPolicyValue> Entries(JsonElement? document, string? channel)
    {
        if (document is not { ValueKind: JsonValueKind.Object } root) yield break;
        foreach (var property in root.Clone().EnumerateObject())
        {
            // A section can contain both enforced and unsupported settings. Keep other structured values whole.
            if (property.Name is "permissions" or "sandbox" && property.Value.ValueKind == JsonValueKind.Object
                && property.Value.EnumerateObject().Any())
            {
                foreach (var child in property.Value.EnumerateObject())
                    yield return new CopilotPolicyValue($"{property.Name}.{child.Name}", child.Value, channel);
            }
            else yield return new CopilotPolicyValue(property.Name, property.Value, channel);
        }
    }

    internal CopilotPolicyDocuments WithPreview(CopilotPolicyDocuments preview) => new()
    {
        Values = [.. Values, .. preview.Values],
        Sources = [.. Sources.Union(preview.Sources, StringComparer.Ordinal)],
        Complete = preview.Complete && (Complete || (Sources.Count == 0 && Values.Count == 0)),
    };
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ManagedSettingsValues))]
internal sealed partial class PolicyJsonContext : JsonSerializerContext;
