using CodeAlta.Catalog;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins;

/// <summary>Local verification of a Git declaration. Independent of enablement and runtime state.</summary>
public enum ExternalPluginAdmission
{
    /// <summary>No external installation was considered.</summary>
    None,
    /// <summary>The declaration has no matching local installation.</summary>
    ApprovalRequired,
    /// <summary>The configured source no longer matches the approved revision.</summary>
    ConfiguredRevisionChanged,
    /// <summary>The installed files need a reviewed reinstall.</summary>
    Modified,
    /// <summary>The local approval database cannot be trusted.</summary>
    DamagedState,
    /// <summary>Publication did not finish. Review and repair the installation.</summary>
    Interrupted,
    /// <summary>The source binding and installed bytes match.</summary>
    Verified,
}

/// <summary>A winning claim, including a declaration for which no source may be inspected or executed.</summary>
/// <param name="PackageId">The directory or declared ID, not a runtime key.</param>
/// <param name="Root">The logical owner, with the generation root substituted only for an admitted installation.</param>
/// <param name="Declaration">The winning external declaration, if any.</param>
/// <param name="Package">The discovered package, or null when admission was refused.</param>
/// <param name="Diagnostic">Why a claim could not be admitted.</param>
public sealed record PluginInventoryEntry(string PackageId, PluginRoot Root, PluginSourceDeclaration? Declaration,
    SourcePluginPackage? Package, PluginRuntimeDiagnostic? Diagnostic)
{
    /// <summary>Gets the logical origin even when the package is pending.</summary>
    public PluginOrigin Origin => Root.Origin;

    /// <summary>Gets the host's approval and disk-integrity decision for a declaration.</summary>
    public ExternalPluginAdmission Admission { get; internal init; }

    // Only the allowlisted status is carried by LastInventory for sandboxed reads.
    internal PluginUpdateStatus? CachedUpdate { get; init; }
}

/// <summary>One resolution of the host's local and declared packages. Listing it does not calculate source stamps.</summary>
public sealed class PluginInventory
{
    private PluginInventory(PluginRuntimeConfigLoadResult config, List<PluginInventoryEntry> entries, List<PluginRuntimeDiagnostic> diagnostics)
    {
        Config = config;
        Entries = entries;
        Packages = [.. entries.Select(static entry => entry.Package).OfType<SourcePluginPackage>()];
        Diagnostics = diagnostics;
    }

    /// <summary>Gets the configuration used to resolve this inventory.</summary>
    public PluginRuntimeConfigLoadResult Config { get; }

    /// <summary>Gets the winners in root order, including pending and conflicting claims.</summary>
    public IReadOnlyList<PluginInventoryEntry> Entries { get; }

    /// <summary>Gets only discovered packages. Enablement is applied separately, never as a fallback to another owner.</summary>
    public IReadOnlyList<SourcePluginPackage> Packages { get; }

    /// <summary>Gets configuration, folder and admission problems.</summary>
    public IReadOnlyList<PluginRuntimeDiagnostic> Diagnostics { get; }

    /// <summary>Finds the winning claim within a scope, including a claim without a package.</summary>
    public PluginInventoryEntry? Find(PluginScope scope, string id)
        => Entries.FirstOrDefault(entry => entry.Root.Scope == scope && string.Equals(entry.PackageId, id, StringComparison.OrdinalIgnoreCase));

    // Sandboxed list/status can only consult the last host snapshot. Never copy a foreign
    // project's rows, or apply the result for a generation that has since been replaced.
    internal PluginInventory WithChecks(IReadOnlyList<PluginCheckRow> rows)
    {
        List<PluginInventoryEntry>? updated = null;
        for (var i = 0; i < Entries.Count; i++)
        {
            var entry = Entries[i];
            if (entry.Admission != ExternalPluginAdmission.Verified) continue;
            var check = rows.FirstOrDefault(row => row.CheckedAt is not null && row.Entry.Declaration == entry.Declaration
                && row.Entry.Origin == entry.Origin);
            if (check?.Result is not { } result || entry.CachedUpdate == result.Status) continue;
            updated ??= [.. Entries];
            updated[i] = entry with { CachedUpdate = result.Status };
        }
        return updated is null ? this : new(Config, updated, [.. Diagnostics]);
    }

    internal SourcePluginPackage RequireCurrent(SourcePluginPackage requested)
    {
        if (Config.Succeeded && Find(requested.Root.Scope, requested.PackageId)?.Package is { } current
            && current.Matches(requested) && current.Root.ProjectId == requested.Root.ProjectId
            && current.Root.ProjectPath == requested.Root.ProjectPath && current.Root.Inherited == requested.Root.Inherited)
            return current;

        throw new InvalidOperationException("The selected plugin is no longer available from this owner. Refresh the plugin list.");
    }

    /// <summary>Reads fresh policy and resolves only the configured project chain and profile. Never contacts a remote.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    public static PluginInventory Resolve(PluginRuntimeManagerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Resolve(options, LoadConfig(options));
    }

    internal static PluginRuntimeConfigLoadResult LoadConfig(PluginRuntimeManagerOptions options)
    {
        var store = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = options.GlobalRoot, Config = options.Config });
        var project = options.ProjectContext;
        return PluginRuntimeConfigResolver.LoadValidatedConfig(store, store.ConfigPath,
            project is null ? null : Path.Combine(project.ProjectPath, ".alta", "config.toml"),
            project?.ProjectPath, project?.InheritedRoots ?? []);
    }

    // Settings can also supply its own inspection documents, to show errors in individual files.
    internal static PluginInventory Resolve(PluginRuntimeManagerOptions options, PluginRuntimeConfigLoadResult config)
    {
        var entries = new List<PluginInventoryEntry>();
        var diagnostics = new List<PluginRuntimeDiagnostic>(config.Diagnostics);
        var projectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = PluginRuntimeManager.BuildRoots(options);
        foreach (var root in roots)
        {
            var global = root.Scope == PluginScope.Global;
            var document = global ? config.GlobalConfig : config.ProjectConfig;
            var declarations = (document?.PluginSources ?? [])
                .Where(entry => global || SameFolder(entry.Owner.Root, root.ProjectPath!))
                .ToDictionary(static entry => entry.PackageId, StringComparer.OrdinalIgnoreCase);

            try
            {
                // Pick the owner by name before looking inside any package. In particular a pending child
                // suppresses discovery of its ancestor's sidecars, even when the latter is otherwise valid.
                var directories = LocalDirectories(options.GlobalRoot, root.RootPath)
                    .ToLookup(static path => Path.GetFileName(path)!, StringComparer.OrdinalIgnoreCase);
                foreach (var id in declarations.Keys.Union(directories.Select(static group => group.Key), StringComparer.OrdinalIgnoreCase)
                             .Order(StringComparer.OrdinalIgnoreCase))
                {
                    if (!global && projectIds.Contains(id)) continue;
                    var declaration = declarations.GetValueOrDefault(id);
                    var entry = ResolveClaim(options, root, id, declaration, [.. directories[id]]);
                    if (entry is null) continue;
                    if (!global) projectIds.Add(id);
                    entries.Add(entry);
                    if (entry.Diagnostic is { } problem) diagnostics.Add(problem);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                var failure = PluginRuntimeDiagnostic.Error(PluginRuntimeDiagnosticSource.Inventory, exception.Message, path: root.RootPath);
                diagnostics.Add(failure);
                // No evidence that this level is clear: withhold the remaining declarations in this scope.
                // Keep their identities so a same-name built-in or another scope cannot satisfy a requirement.
                foreach (var declaration in document?.PluginSources ?? [])
                {
                    var id = declaration.PackageId;
                    if (entries.Any(entry => entry.Root.Scope == root.Scope && string.Equals(entry.PackageId, id, StringComparison.OrdinalIgnoreCase))) continue;
                    var owner = global ? root : roots.FirstOrDefault(candidate => candidate.Scope == PluginScope.Project
                        && SameFolder(declaration.Owner.Root, candidate.ProjectPath!));
                    if (owner is null) continue;
                    entries.Add(new(id, ExternalRoot(owner, declaration), declaration, null, failure with { PackageId = id }));
                }
                if (!global) break;
            }
        }
        return new PluginInventory(config, entries, diagnostics);
    }

    private static PluginRoot ExternalRoot(PluginRoot local, PluginSourceDeclaration declaration)
        => local with { Origin = new(PluginOriginKind.External, declaration.Owner.Root) };

    private static PluginInventoryEntry? ResolveClaim(PluginRuntimeManagerOptions options, PluginRoot local, string id,
        PluginSourceDeclaration? declaration, string[] folders)
    {
        var root = declaration is null ? local : ExternalRoot(local, declaration);
        PluginInventoryEntry Blocked(string message) => new(id, root, declaration, null,
            PluginRuntimeDiagnostic.Error(PluginRuntimeDiagnosticSource.Inventory, message, id, declaration?.Owner.ConfigPath ?? local.RootPath));

        if (declaration is not null && folders.Length > 0)
            return Blocked($"Local plugin folder '{folders[0]}' conflicts with the external declaration in '{declaration.Owner.ConfigPath}'. Remove one of them.");
        if (folders.Length > 1)
            return Blocked($"Plugin folders '{folders[0]}' and '{folders[1]}' have the same ID ignoring case.");

        if (declaration is null)
        {
            var directory = folders[0];
            if (IsManagedPath(options.GlobalRoot, directory) || IsManagedPath(options.GlobalRoot, Path.Combine(directory, "plugin.cs")))
                return Blocked("A managed plugin cannot be used through a local path.");
            var package = SourcePluginDiscoveryService.DiscoverPackage(root, directory);
            return package is null ? null : new(id, root, null, package, null);
        }

        if (declaration.Spec is null) return Blocked(declaration.Diagnostic ?? "Invalid external plugin declaration.");
        if (options.BuiltIns.Any(builtIn => string.Equals(builtIn.Id, id, StringComparison.OrdinalIgnoreCase)))
            return Blocked($"External plugin '{id}' conflicts with a built-in plugin.");

        PluginInventoryEntry Pending(ExternalPluginAdmission admission, string message)
            => new(id, root, declaration, null, PluginRuntimeDiagnostic.Info(PluginRuntimeDiagnosticSource.Inventory,
                message, id, declaration.Owner.ConfigPath)) { Admission = admission };

        if (options.SafeMode) return Pending(ExternalPluginAdmission.None, "Plugin safe mode is active.");
        const string Modified = "Modified on disk — reinstall.";
        try
        {
            string? generation;
            PluginUpdateStatus? cachedUpdate = null;
            if (options.ApprovedGeneration is { } lookup)
            {
                generation = lookup(options.GlobalRoot, declaration);
            }
            else
            {
                var installation = PluginInstallation.Of(options.GlobalRoot, declaration);
                ExternalPluginApproval? approval;
                try
                {
                    approval = new ExternalPluginApprovalStore(options.GlobalRoot).Read().GetValueOrDefault(installation);
                    if (ExternalPluginPublication.Interrupted(installation, approval))
                        return Pending(ExternalPluginAdmission.Interrupted, "Installation interrupted — review and repair.");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return Pending(ExternalPluginAdmission.DamagedState, "Damaged / unsupported approval state.");
                }
                if (approval is null) return Pending(ExternalPluginAdmission.ApprovalRequired, "Approval required.");
                approval.Verify(options.CreateGit(), declaration, CancellationToken.None);
                generation = approval.Generation;
                cachedUpdate = declaration.Spec is { Branch: null, Tag: null, Commit: not null }
                    ? PluginUpdateStatus.Pinned : new ExternalPluginCheckStore(options.GlobalRoot).Read(approval)?.Result.Status;
            }

            if (generation is null) return Pending(ExternalPluginAdmission.ApprovalRequired, "Approval required.");
            using var lease = ExternalPluginGenerations.Lease(options.GlobalRoot, generation);
            var path = ExternalPluginGenerations.Folder(options.GlobalRoot, generation);
            if (!ValidGeneration(path, id)) return Pending(ExternalPluginAdmission.Modified, Modified);
            var installed = local with { RootPath = path, Origin = new(PluginOriginKind.External, declaration.Owner.Root, generation) };
            var package = SourcePluginDiscoveryService.DiscoverPackage(installed, Path.Combine(path, id));
            return package is null || package.Diagnostics.Count > 0
                ? Pending(ExternalPluginAdmission.Modified, Modified)
                : new(id, installed, declaration, package, null) { Admission = ExternalPluginAdmission.Verified, CachedUpdate = cachedUpdate };
        }
        catch (ExternalPluginException error) when (error.Problem == ExternalPluginProblem.TargetChanged)
        {
            return Pending(ExternalPluginAdmission.ConfiguredRevisionChanged, "Configured revision changed.");
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return Pending(ExternalPluginAdmission.Modified, Modified);
        }
    }

    internal static bool ValidGeneration(string path, string id)
    {
        var generation = new DirectoryInfo(PhysicalPath.NormalizeSystemRoot(Path.GetFullPath(path)));
        for (var directory = generation; directory is not null; directory = directory.Parent)
        {
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        }

        DirectoryInfo? package = null;
        foreach (var child in generation.EnumerateFileSystemInfos())
        {
            if (child.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            if (child is DirectoryInfo folder)
            {
                if (folder.Name != id || package is not null) return false;
                package = folder;
            }
            else if (child.Name is not ("Directory.Build.props" or "Directory.Build.targets" or "Directory.Packages.props"
                         or "global.json" or ".gitignore" or ".codealta.plugins.lock")) return false;
        }
        if (package is null) return false;
        var found = false;
        foreach (var file in package.EnumerateFiles())
        {
            if (!file.Name.Equals("plugin.cs", StringComparison.OrdinalIgnoreCase)) continue;
            if (file.Name != "plugin.cs" || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            found = true;
        }
        return found;
    }

    internal static IEnumerable<string> LocalDirectories(string profile, string path)
    {
        if (!Directory.Exists(path)) return [];
        if (IsManagedPath(profile, path)) throw new IOException("A local plugin root cannot point into the managed plugin store.");
        return Directory.EnumerateDirectories(path);
    }

    internal static bool IsManagedPath(string profile, string path)
    {
        var store = PhysicalPath.Resolve(Path.GetFullPath(Path.Combine(profile, "external-plugins")));
        var resolved = PhysicalPath.Resolve(Path.GetFullPath(path));
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return resolved.Equals(store, comparison) || resolved.StartsWith(store + Path.DirectorySeparatorChar, comparison);
    }

    private static bool SameFolder(string left, string right)
        => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
