using Tomlyn.Model;

namespace CodeAlta.Catalog;

/// <summary>One physical source of declarations, bound to the exact unmerged configuration text read.</summary>
public sealed record PluginSourceOwner
{
    internal PluginSourceOwner(ScopeKind scope, string configPath, string? content, bool inherited)
    {
        Scope = scope;
        ConfigPath = Path.GetFullPath(configPath);
        var directory = Path.GetDirectoryName(ConfigPath)!;
        Root = scope == ScopeKind.Global ? directory : Path.GetDirectoryName(directory)!;
        Revision = content is null ? null : CodeAltaConfigStore.GetGlobalConfigRevision(content);
        Inherited = inherited;
    }

    /// <summary>The global profile or a project, never an overlay.</summary>
    public ScopeKind Scope { get; }

    /// <summary>The profile directory or the declaring project directory, not the inheriting child.</summary>
    public string Root { get; }

    /// <summary>Absolute path of the declaring file.</summary>
    public string ConfigPath { get; }

    /// <summary>Fingerprint of the original text, including comments and line endings; null for an absent file.</summary>
    public string? Revision { get; }

    /// <summary>Whether this declaration is read-only through the selected child.</summary>
    public bool Inherited { get; }
}

/// <summary>A package claim. An invalid claim still shadows farther declarations of the same ID.</summary>
/// <param name="Owner">Where the package was declared.</param>
/// <param name="PackageId">The original spelling of the key; empty for a malformed section.</param>
/// <param name="Spec">The normalized selection, or null when invalid.</param>
/// <param name="Diagnostic">A reason without rejected values, or null for a valid selection.</param>
public sealed record PluginSourceDeclaration(PluginSourceOwner Owner, string PackageId, PluginSourceSpec? Spec, string? Diagnostic);

/// <summary>One change to a declaration, not to the plugin's settings or enablement.</summary>
/// <param name="PackageId">The ID to set or remove, matched without case.</param>
/// <param name="Spec">The whole new selection, or null to remove the source.</param>
public sealed record PluginSourceEdit(string PackageId, PluginSourceSpec? Spec);

internal static class PluginSourceConfig
{
    internal const string Section = "plugin_sources";

    // A quoted TOML key can contain Unicode escapes.
    internal static bool MayContainSection(string content)
        => content.Contains(Section, StringComparison.OrdinalIgnoreCase) || content.Contains('\\');

    internal static IReadOnlyList<PluginSourceDeclaration> Parse(PluginSourceOwner owner, TomlTable root)
    {
        var entries = new Dictionary<string, PluginSourceDeclaration>(StringComparer.OrdinalIgnoreCase);
        foreach (var (section, value) in root)
        {
            if (!section.Equals(Section, StringComparison.OrdinalIgnoreCase)) continue;
            if (value is not TomlTable sources || (section != Section && sources.Count == 0))
            {
                entries[string.Empty] = new(owner, string.Empty, null, "Use a [plugin_sources.<package-id>] table per package.");
                continue;
            }

            foreach (var (id, fields) in sources)
            {
                if (entries.TryGetValue(id, out var previous))
                {
                    entries[id] = previous with { Spec = null, Diagnostic = "Package IDs must be unique without regard to case." };
                    continue;
                }

                entries[id] = section != Section
                    ? new(owner, id, null, "Spell the section plugin_sources in lowercase.")
                    : ParseEntry(owner, id, fields);
            }
        }

        if (entries.Count < 2) return [.. entries.Values];

        // Two IDs for the same folder of the same repository are ambiguous, even on different update channels.
        foreach (var group in entries.Values.Where(static item => item.Spec is not null)
                     .GroupBy(static item => (item.Spec!.Git, item.Spec.Path)).Where(static group => group.Count() > 1))
        {
            foreach (var item in group)
                entries[item.PackageId] = item with { Spec = null, Diagnostic = "This repository and path are declared under multiple package IDs." };
        }

        return [.. entries.Values];
    }

    private static PluginSourceDeclaration ParseEntry(PluginSourceOwner owner, string id, object? fields)
    {
        if (!PluginSourceSpec.IsValidPackageId(id))
            return Invalid("Use a portable package ID of 1–64 ASCII letters, digits, '_', '-' or '.', starting with a letter or digit.");
        if (fields is not TomlTable table)
            return Invalid("A package must be a table containing git.");

        foreach (var (key, value) in table)
        {
            if (key is not ("git" or "path" or "branch" or "tag" or "commit"))
                return Invalid("Only git, path, branch, tag and commit are allowed, in lowercase. Quote package IDs containing dots.");
            if (value is not string) return Invalid($"{key} must be a string.");
        }

        if (Field("git") is not { } git) return Invalid("The required git field is missing.");
        try
        {
            var spec = new PluginSourceSpec(git, Field("path"), Field("branch"), Field("tag"), Field("commit"));
            return new(owner, id, spec, null);
        }
        catch (ArgumentException exception)
        {
            return Invalid(exception.Message);
        }

        string? Field(string key) => table.TryGetValue(key, out var value) ? (string?)value : null;
        PluginSourceDeclaration Invalid(string message) => new(owner, id, null, message);
    }

    internal static void Validate(IEnumerable<PluginSourceDeclaration> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.Diagnostic is null) continue;
            var key = PluginSourceSpec.IsValidPackageId(entry.PackageId) ? "." + ConfigTableSyntax.KeyText(entry.PackageId) : string.Empty;
            throw new InvalidDataException($"Invalid [{Section}{key}] in '{entry.Owner.ConfigPath}': {entry.Diagnostic}");
        }
    }
}
