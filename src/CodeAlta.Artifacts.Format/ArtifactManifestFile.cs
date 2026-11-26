using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodeAlta.Artifacts;

/// <summary>What a manifest that was read is, for this version of CodeAlta.</summary>
public enum ArtifactManifestState
{
    /// <summary>The manifest is of the version this CodeAlta writes.</summary>
    Current,

    /// <summary>The manifest is of an older version: it was upgraded in memory, and the file is unchanged.</summary>
    NeedsUpgrade,

    /// <summary>
    /// The manifest is of a newer version: what this CodeAlta understands of it was read, and the artifact is not
    /// written, so that nothing a newer CodeAlta put there is lost.
    /// </summary>
    Newer,

    /// <summary>The manifest cannot be used: <see cref="ArtifactManifestReadResult.Problems"/> says why.</summary>
    Invalid,
}

/// <summary>A reason a manifest, or a file of an artifact, is refused.</summary>
/// <param name="Code">A stable code, such as <c>manifest.id</c>.</param>
/// <param name="Message">What is wrong, for a person.</param>
/// <param name="Path">The member of the manifest, or the file of the artifact, it is about.</param>
public sealed record ArtifactProblem(string Code, string Message, string? Path = null);

/// <summary>What reading a manifest gave.</summary>
/// <param name="Manifest">The manifest, or null when it could not be read at all.</param>
/// <param name="State">What the manifest is for this version of CodeAlta.</param>
/// <param name="Problems">Why the manifest is invalid; empty otherwise.</param>
public sealed record ArtifactManifestReadResult(ArtifactManifest? Manifest, ArtifactManifestState State, IReadOnlyList<ArtifactProblem> Problems)
{
    /// <summary>Gets a value indicating whether the artifact may be written by this version of CodeAlta.</summary>
    public bool IsWritable => State is ArtifactManifestState.Current or ArtifactManifestState.NeedsUpgrade;
}

/// <summary>Reads and writes the manifest of an artifact.</summary>
public static class ArtifactManifestFile
{
    /// <summary>
    /// Reads a manifest. An older version is upgraded in memory; a newer one is read for what this CodeAlta
    /// understands of it and is not checked further; the current one is checked whole.
    /// </summary>
    /// <param name="utf8Json">The content of <c>artifact.json</c>.</param>
    /// <returns>The manifest, what it is for this version, and why it is refused when it is.</returns>
    public static ArtifactManifestReadResult Read(ReadOnlySpan<byte> utf8Json) => Read(utf8Json, ArtifactManifestMigrator.Default);

    /// <summary>Writes a manifest as indented UTF-8 JSON that ends with a line feed.</summary>
    /// <param name="manifest">The manifest.</param>
    /// <returns>The content of <c>artifact.json</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="manifest"/> is null.</exception>
    /// <exception cref="ArgumentException">The manifest is of another version than the one this CodeAlta writes.</exception>
    public static byte[] Write(ArtifactManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.SchemaVersion != ArtifactManifest.CurrentSchemaVersion)
        {
            throw new ArgumentException($"A manifest of version {manifest.SchemaVersion} is not written by this version of CodeAlta, which writes version {ArtifactManifest.CurrentSchemaVersion}.", nameof(manifest));
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(manifest, ArtifactJsonContext.Default.ArtifactManifest);
        var content = new byte[json.Length + 1];
        json.CopyTo(content, 0);
        content[^1] = (byte)'\n';
        return content;
    }

    internal static ArtifactManifestReadResult Read(ReadOnlySpan<byte> utf8Json, ArtifactManifestMigrator migrator)
    {
        if (utf8Json.Length > ArtifactManifest.MaximumBytes)
        {
            return Invalid("manifest.size", $"The manifest is larger than {ArtifactManifest.MaximumBytes / 1024} KiB.");
        }

        JsonObject? root;
        try
        {
            // A member written twice is refused here: which of the two a reader takes is not left to chance.
            root = JsonNode.Parse(utf8Json, documentOptions: new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false }) as JsonObject;
        }
        catch (JsonException exception)
        {
            return Invalid("manifest.json", $"The manifest is not valid JSON: {exception.Message}");
        }

        if (root is null) return Invalid("manifest.json", "The manifest is not a JSON object.");
        if (root["schemaVersion"] is not JsonValue versionValue || !versionValue.TryGetValue<int>(out var version) || version < 1)
        {
            return Invalid("manifest.schemaVersion", "The manifest has no `schemaVersion`, or it is not a whole number of 1 or more.", "schemaVersion");
        }

        var state = ArtifactManifestState.Current;
        if (version > migrator.CurrentVersion)
        {
            state = ArtifactManifestState.Newer;
        }
        else if (version < migrator.CurrentVersion)
        {
            if (migrator.Upgrade(root) is { } problem) return new(null, ArtifactManifestState.Invalid, [problem]);
            state = ArtifactManifestState.NeedsUpgrade;
        }

        ArtifactManifest? manifest;
        try
        {
            manifest = root.Deserialize(ArtifactJsonContext.Default.ArtifactManifest);
        }
        catch (JsonException exception)
        {
            // Of a newer version, a member may have changed its shape: nothing of it is guessed.
            return state == ArtifactManifestState.Newer
                ? new(null, state, [])
                : Invalid("manifest.shape", $"A member of the manifest has not the shape it must have: {exception.Message}");
        }

        if (manifest is null) return Invalid("manifest.json", "The manifest is not a JSON object.");
        if (state == ArtifactManifestState.Newer) return new(WhatIsUnderstood(manifest), state, []);
        var problems = ArtifactManifestValidator.Validate(manifest);
        return problems.Count == 0 ? new(manifest, state, []) : new(manifest, ArtifactManifestState.Invalid, problems);
    }

    // Of a manifest of a newer version, only what reads as this version reads it: a member this version would refuse
    // (a path that leaves the artifact, what is not an origin) is left out, so that nothing that shows the artifact
    // meets a value no check has seen.
    private static ArtifactManifest WhatIsUnderstood(ArtifactManifest manifest)
    {
        foreach (var member in ArtifactManifestValidator.Validate(manifest).Select(static problem => problem.Path))
        {
            manifest = member switch
            {
                "id" => manifest with { Id = null },
                "type" => manifest with { Type = null },
                "bridgeVersion" => manifest with { BridgeVersion = null },
                "entry" => manifest with { Entry = null },
                "labels" => manifest with { Labels = null },
                "designSystem.name" or "designSystem.path" => manifest with { DesignSystem = null },
                "review.path" => manifest with { Review = null },
                "plugin.entry" or "plugin.minHostApiVersion" => manifest with { Plugin = new ArtifactPluginSettings { Entry = null } },
                "viewport" or "viewport.mode" => manifest with { Viewport = null },
                "tweaks" => manifest with { Tweaks = null },
                "typeData" => manifest with { TypeData = null },
                "card.title" when manifest.Card is { } card => manifest with { Card = card with { Title = null } },
                "card.description" when manifest.Card is { } card => manifest with { Card = card with { Description = null } },
                "card.icon" when manifest.Card is { } card => manifest with { Card = card with { Icon = null } },
                "card.color" when manifest.Card is { } card => manifest with { Card = card with { Color = null } },
                "card.banner" when manifest.Card is { } card => manifest with { Card = card with { Banner = null } },
                "capabilities.network" when manifest.Capabilities is { } capabilities => manifest with { Capabilities = capabilities with { Network = [.. (capabilities.Network ?? []).Where(ArtifactManifestValidator.IsHttpsOrigin).Take(16)] } },
                "capabilities.libraries" when manifest.Capabilities is { } capabilities => manifest with { Capabilities = capabilities with { Libraries = null } },
                "capabilities.libraryLock" when manifest.Capabilities is { } capabilities => manifest with { Capabilities = capabilities with { LibraryLock = null } },
                _ => manifest,
            };
        }

        return manifest;
    }

    private static ArtifactManifestReadResult Invalid(string code, string message, string? path = null)
        => new(null, ArtifactManifestState.Invalid, [new(code, message, path)]);
}
