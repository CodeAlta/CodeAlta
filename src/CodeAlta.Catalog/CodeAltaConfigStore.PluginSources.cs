using CodeAlta.Core.IO;
using Tomlyn.Model;

namespace CodeAlta.Catalog;

public sealed partial class CodeAltaConfigStore
{
    /// <summary>
    /// Reads the physical profile declarations without a cache, including a revision for an empty or missing file.
    /// An ignored profile contributes no declarations and cannot be edited.
    /// </summary>
    /// <exception cref="InvalidDataException">The configuration cannot be parsed or fails strict validation.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access is denied or the path is linked.</exception>
    public (PluginSourceOwner Owner, IReadOnlyList<PluginSourceDeclaration> Declarations) LoadGlobalPluginSources()
        => LoadPluginSources(ScopeKind.Global, ConfigPath, _config.IgnoreUserConfig);

    /// <summary>
    /// Reads one declaring project's physical file without a cache. Select the owner explicitly for editing;
    /// <see cref="LoadProject(string, IReadOnlyList{string})"/> reports the effective, possibly inherited declarations.
    /// A project sharing the global file has no project declarations.
    /// </summary>
    /// <exception cref="ArgumentException">The project root is empty.</exception>
    /// <exception cref="InvalidDataException">The configuration cannot be parsed or fails strict validation.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">Access is denied or the path is linked.</exception>
    public (PluginSourceOwner Owner, IReadOnlyList<PluginSourceDeclaration> Declarations) LoadProjectPluginSources(string projectRoot)
        => LoadPluginSources(ScopeKind.Project, GetProjectConfigPath(projectRoot), IsGlobalConfigOfProject(projectRoot));

    private (PluginSourceOwner, IReadOnlyList<PluginSourceDeclaration>) LoadPluginSources(ScopeKind scope, string path, bool ignore)
    {
        path = Path.GetFullPath(path);
        if (ignore) return (new PluginSourceOwner(scope, path, null, false), []);
        RejectLinkedConfig(path);
        var text = SharedTextFile.TryReadAllText(path);
        var owner = new PluginSourceOwner(scope, path, text, false);
        if (string.IsNullOrWhiteSpace(text)) return (owner, []);
        var layer = new ConfigLayer($"'{path}'", path, text, IsFile: true);
        var entries = PluginSourceConfig.Parse(owner, layer.Parse());
        if (_config.Strict) RejectUnknownSettings([layer], entries);
        return (owner, entries);
    }

    // Always use the actual file, never the serialized result of a merge. Even an invalid entry owns its ID.
    private IReadOnlyList<PluginSourceDeclaration> ReadDeclarations(ConfigLayer layer, ScopeKind scope, TomlTable? table = null, bool inherited = false)
    {
        if (scope == ScopeKind.Project && IsGlobalConfigPath(layer.SourceName)) return [];
        if (table is null && !PluginSourceConfig.MayContainSection(layer.Text)) return [];
        table ??= layer.Parse();
        if (CodeAltaConfigOverlay.FindKey(table, PluginSourceConfig.Section) is null) return [];
        var owner = new PluginSourceOwner(scope, layer.SourceName, layer.Text, inherited);
        var entries = PluginSourceConfig.Parse(owner, table);
        try
        {
            RejectLinkedConfig(owner.ConfigPath);
            return entries;
        }
        catch (UnauthorizedAccessException)
        {
            // A linked config may still supply ordinary settings. Never take a package from it.
            return [.. entries.Select(static entry => entry with { Spec = null, Diagnostic = "Plugin sources require an unlinked configuration path." })];
        }
    }

    /// <summary>
    /// Applies a batch of whole source changes to one owning file, only if its revision is still current.
    /// Plugin settings, policy and other text are not rewritten.
    /// </summary>
    /// <returns>Whether the text changed.</returns>
    /// <exception cref="ArgumentNullException">The owner, edits or an edit is null.</exception>
    /// <exception cref="ArgumentException">A package ID is invalid or repeated.</exception>
    /// <exception cref="InvalidOperationException">The file is stale, inherited, ignored, read-only or not owned by this scope, or a local folder already claims a new ID.</exception>
    /// <exception cref="InvalidDataException">The edit is ambiguous, unsupported or produces invalid configuration.</exception>
    /// <exception cref="IOException">The file could not be read, locked or replaced.</exception>
    /// <exception cref="UnauthorizedAccessException">Access is denied or the path is linked.</exception>
    public bool SavePluginSources(PluginSourceOwner expected, IReadOnlyList<PluginSourceEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(edits);
        ThrowIfReadOnly();
        if (expected.Inherited) throw new InvalidOperationException("Edit inherited plugin sources at the declaring project.");
        var global = expected.Scope == ScopeKind.Global;
        if (global && (_config.IgnoreUserConfig || _options.ReadOnlyGlobalState))
            throw new InvalidOperationException("The global profile is ignored or read-only.");
        if (!global && IsGlobalConfigOfProject(expected.Root))
            throw new InvalidOperationException("This project shares the global configuration. Edit the global plugin sources instead.");
        var path = Path.GetFullPath(global ? ConfigPath : GetProjectConfigPath(expected.Root));
        if (path != expected.ConfigPath) throw new InvalidOperationException("The plugin source owner changed.");

        var changes = edits.ToArray();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in changes)
        {
            ArgumentNullException.ThrowIfNull(change);
            if (!PluginSourceSpec.IsValidPackageId(change.PackageId) || !ids.Add(change.PackageId))
                throw new ArgumentException("Each edit must name a valid, distinct plugin package ID.", nameof(edits));
        }

        using var writing = global ? LockGlobalConfig() : ConfigFileLock.Acquire(path);
        RejectLinkedConfig(path);
        var original = SharedTextFile.TryReadAllText(path, out var encoding);
        var current = new PluginSourceOwner(expected.Scope, path, original, false);
        const string Stale = "The configuration changed. Reload the plugin sources and review the changes again.";
        if (current != expected) throw new InvalidOperationException(Stale);

        var text = original ?? string.Empty;
        var layer = new ConfigLayer($"'{path}'", path, text, IsFile: true);
        var root = layer.Parse();
        var entries = PluginSourceConfig.Parse(current, root).ToDictionary(static entry => entry.PackageId, StringComparer.OrdinalIgnoreCase);
        if (CodeAltaConfigOverlay.FindKey(root, PluginSourceConfig.Section) is { } section
            && (section != PluginSourceConfig.Section || root[section] is not TomlTable { Kind: not ObjectKind.InlineTable }))
            throw new InvalidDataException("Change plugin_sources to explicit [plugin_sources.<package-id>] tables by hand before editing.");

        foreach (var change in changes)
        {
            entries.TryGetValue(change.PackageId, out var previous);
            if (previous is null && change.Spec is not null)
            {
                var plugins = Path.Combine(Path.GetDirectoryName(path)!, "plugins");
                if (Directory.Exists(plugins) && Directory.EnumerateDirectories(plugins)
                    .Any(folder => string.Equals(Path.GetFileName(folder), change.PackageId, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"A local plugin folder already claims '{change.PackageId}' in '{plugins}'.");
            }
            text = EditPluginSource(text, previous, change);
        }

        if (text == (original ?? string.Empty)) return false;
        var updated = layer with { Text = text };
        var parsed = PluginSourceConfig.Parse(current, updated.Parse());
        if (_config.Strict) RejectUnknownSettings([updated], parsed);
        var selected = parsed.Where(entry => ids.Contains(entry.PackageId)).ToDictionary(static entry => entry.PackageId, StringComparer.OrdinalIgnoreCase);
        PluginSourceConfig.Validate(selected.Values);
        foreach (var change in changes)
        {
            if (selected.GetValueOrDefault(change.PackageId)?.Spec != change.Spec)
                throw new InvalidDataException("The source edit could not be represented exactly. Edit the declaration by hand.");
        }

        _ = ParseLoadedContent(path, text);

        RejectLinkedConfig(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        RejectLinkedConfig(path);
        // A text editor does not take the store's mutex. Check again after parsing and applying the batch.
        if (SharedTextFile.TryReadAllText(path, out var latestEncoding) != original || !encoding.Equals(latestEncoding))
            throw new InvalidOperationException(Stale);
        try
        {
            SharedTextFile.WriteUnlinked(path, text, encoding);
            return true;
        }
        finally
        {
            Written();
        }
    }

    private static string EditPluginSource(string text, PluginSourceDeclaration? previous, PluginSourceEdit change)
    {
        var id = previous?.PackageId ?? change.PackageId;
        string[] table = [PluginSourceConfig.Section, id];
        if (previous is not null && (previous.Spec is null || ConfigTableSyntax.TableStart(text, table) is null))
            throw new InvalidDataException($"Correct this declaration by hand as an explicit [plugin_sources.{ConfigTableSyntax.KeyText(id)}] table with a git field.");
        if (change.Spec is not { } spec)
            return previous is null ? text : ConfigTableSyntax.RemoveTable(text, table);

        // Only change values that differ: a pin update keeps even the spelling and quotes of the original remote.
        var old = previous?.Spec;
        if (old?.Git != spec.Git) text = ConfigTableSyntax.SetText(text, table, "git", spec.Git);
        if ((old?.Path ?? string.Empty) != spec.Path) text = ConfigTableSyntax.SetText(text, table, "path", spec.Path.Length == 0 ? null : spec.Path);
        if (old?.Branch != spec.Branch) text = ConfigTableSyntax.SetText(text, table, "branch", spec.Branch);
        if (old?.Tag != spec.Tag) text = ConfigTableSyntax.SetText(text, table, "tag", spec.Tag);
        if (old?.Commit != spec.Commit) text = ConfigTableSyntax.SetText(text, table, "commit", spec.Commit);
        return text;
    }

    // Check from the root down, before opening anything under a redirected directory. A missing component may
    // be created by an edit; an inaccessible one is not a missing one.
    private static void RejectLinkedConfig(string path)
    {
        path = PhysicalPath.NormalizeSystemRoot(Path.GetFullPath(path));
        var current = Path.GetPathRoot(path)!;
        foreach (var part in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new UnauthorizedAccessException("Plugin sources require an unlinked configuration path.");
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return;
            }
        }
    }
}
