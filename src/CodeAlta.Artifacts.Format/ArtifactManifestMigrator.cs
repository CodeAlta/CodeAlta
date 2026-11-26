using System.Text.Json.Nodes;

namespace CodeAlta.Artifacts;

/// <summary>
/// Upgrades the manifest of an older version, one version at a time, in memory. A step changes the JSON of version
/// <c>n</c> into the JSON of version <c>n + 1</c> and nothing else: it reads no file and keeps the members it does not
/// know. The file is rewritten only when the user, or an edit that needs the new shape, asks for it.
/// </summary>
internal sealed class ArtifactManifestMigrator
{
    private readonly Action<JsonObject>[] _steps;

    /// <summary>The steps from version 1 to the version this CodeAlta writes. Version 1 is the first: there is none yet.</summary>
    public static ArtifactManifestMigrator Default { get; } = new([]);

    /// <summary>Creates a migrator.</summary>
    /// <param name="steps">The steps in order: the first upgrades version 1 to version 2, the next version 2 to version 3.</param>
    public ArtifactManifestMigrator(IEnumerable<Action<JsonObject>> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        _steps = [.. steps];
    }

    /// <summary>Gets the version the steps lead to.</summary>
    public int CurrentVersion => _steps.Length + 1;

    /// <summary>Upgrades the JSON of a manifest of an older version to <see cref="CurrentVersion"/>, in place.</summary>
    /// <param name="root">The manifest, whose <c>schemaVersion</c> is a whole number of 1 or more.</param>
    /// <returns>Null when the manifest is now of the current version; else why a step failed.</returns>
    public ArtifactProblem? Upgrade(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var version = root["schemaVersion"]!.GetValue<int>();
        while (version < CurrentVersion)
        {
            try
            {
                _steps[version - 1](root);
            }
            // A step reads a manifest whose shape it does not control: whatever it trips on, the manifest is refused.
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                return new("manifest.upgrade", $"The manifest of version {version} could not be upgraded to version {version + 1}: {exception.Message}", "schemaVersion");
            }

            version++;
            root["schemaVersion"] = version;
        }

        return null;
    }
}
