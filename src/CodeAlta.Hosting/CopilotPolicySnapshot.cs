using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Copilot;

namespace CodeAlta.Hosting;

/// <summary>A managed setting for display. Json preserves the value, including nulls and large numbers.</summary>
/// <param name="Key">The setting name, including the section for a permission or sandbox setting.</param>
/// <param name="Json">The formatted JSON value.</param>
/// <param name="Source">Null for an effective setting, otherwise the channel or projection that supplied another value.</param>
/// <param name="Enforced">Whether CodeAlta applies this value.</param>
public sealed record CopilotPolicyEntry(string Key, string Json, string? Source, bool Enforced);

/// <summary>One provider's last reading, independent of the combined restrictions that apply to every session.</summary>
/// <param name="ProviderKey">The provider that requested the reading.</param>
/// <param name="Host">The GitHub origin of the provider.</param>
/// <param name="Account">The resolved identity, null for a device-only reading.</param>
/// <param name="Sources">The contributing Copilot channels.</param>
/// <param name="ReadAt">When the runtime answered.</param>
/// <param name="State">ready, failed, or unavailable for incomplete details.</param>
/// <param name="HasPolicy">True for a managed account or device, false for an unmanaged account, null when unknown.</param>
/// <param name="Restricts">Whether this provider contributes restrictions.</param>
/// <param name="ManagedKeys">All names reported by the runtime, even without values.</param>
/// <param name="Entries">The effective settings and any additional values supplied by the runtime.</param>
public sealed record CopilotPolicySnapshot(string ProviderKey, string Host, string? Account, IReadOnlyList<string> Sources,
    DateTimeOffset ReadAt, string State, bool? HasPolicy, bool Restricts, IReadOnlyList<string> ManagedKeys, IReadOnlyList<CopilotPolicyEntry> Entries)
{
    internal static CopilotPolicySnapshot Create(string providerKey, string host, CopilotManagedSettings settings, ManagedPolicy policy, DateTimeOffset at)
    {
        var documents = settings.Documents;
        var restricts = !policy.IsEmpty || settings.ForceRemoteSettingsRefresh;
        var present = documents.Complete || settings.ServerManaged || settings.DeviceManaged || documents.Sources.Count > 0 || documents.Values.Count > 0
            || settings.ManagedKeys.Count > 0 || (restricts && !settings.FailClosed);
        bool? hasPolicy = present ? true : settings.FailClosed || settings.Account is null ? null : false;
        var state = settings.FailClosed ? "failed" : (hasPolicy == false || documents.Complete ? "ready" : "unavailable");
        return new(providerKey, host, settings.Account, documents.Sources, at, state, hasPolicy, restricts, settings.ManagedKeys,
            [.. documents.Values.Select(entry => new CopilotPolicyEntry(entry.Key, Format(entry.Value), entry.Source, Enforces(entry)))]);

        bool Enforces(CopilotPolicyValue entry)
        {
            if (entry.Source is not null) return false;
            var value = entry.Value.ValueKind == JsonValueKind.Object && entry.Value.TryGetProperty("overridable", out var inner) ? inner : entry.Value;
            return entry.Key switch
            {
                "permissions.disableBypassPermissionsMode" => policy.BypassPermissionsDisabled && value.ValueKind == JsonValueKind.True,
                "permissions.disableAssistedPermissionsMode" => policy.AssistedPermissionsDisabled && value.ValueKind == JsonValueKind.True,
                "permissions.defaultMode" => policy.DefaultPermissionMode is not null && value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() == settings.DefaultMode,
                "sandbox.enabled" => policy.SandboxRequired && value.ValueKind == JsonValueKind.True,
                "sandbox.failIfUnavailable" => policy.SandboxUnavailableBlocks && value.ValueKind == JsonValueKind.True,
                "sandbox.allowBypass" => policy.RunOutsideSandboxDisallowed && value.ValueKind == JsonValueKind.False,
                "forceRemoteSettingsRefresh" => settings.ForceRemoteSettingsRefresh && value.ValueKind == JsonValueKind.True,
                _ => false,
            };
        }
    }

    private static string Format(JsonElement value)
    {
        if (value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)) return value.GetRawText();
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            value.WriteTo(writer);
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
