using CodeAlta.Catalog;
using Microsoft.Data.Sqlite;

namespace CodeAlta.Artifacts;

/// <summary>What bringing the index of artifacts up to date did.</summary>
/// <param name="Total">The artifacts the project maps declare.</param>
/// <param name="Updated">The rows that were written, for an artifact that is new or changed.</param>
/// <param name="Removed">The rows that were removed, for an artifact no map declares any more.</param>
public sealed record ArtifactCatalogSync(int Total, int Updated, int Removed);

/// <summary>
/// Keeps the index of artifacts (<see cref="ArtifactCatalogStore"/>) in line with the files, and answers searches from
/// it. The files are the truth: a row is read again when the manifest of its artifact, or the project that holds it,
/// changed, and a search first brings the index up to date. An index that is empty, damaged or older is made again
/// the same way, from the project maps and the folders.
/// </summary>
/// <remarks>
/// Bringing it up to date reads the project maps, lists the folders where copies from outside are installed, and asks
/// the system for the date of one file per artifact: no artifact is walked. The artifacts are those the project maps
/// declare, those installed in a project (<c>.alta/artifacts</c>) and those installed for the user.
/// </remarks>
public sealed class ArtifactCatalogIndex
{
    private readonly ArtifactCatalogStore _store;
    private readonly ProjectCatalog _projects;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _syncedAt = long.MinValue;
    private int _generation;

    /// <summary>Creates the index.</summary>
    /// <param name="store">Its tables.</param>
    /// <param name="projects">The catalog of projects, whose maps declare the artifacts.</param>
    /// <param name="time">The clock; the one of the system when null.</param>
    /// <exception cref="ArgumentNullException"><paramref name="store"/> or <paramref name="projects"/> is null.</exception>
    public ArtifactCatalogIndex(ArtifactCatalogStore store, ProjectCatalog projects, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(projects);
        _store = store;
        _projects = projects;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Gets the folder where the artifacts installed for the user are (<c>artifacts</c> under the folder of the user); null for none.</summary>
    public string? GlobalArtifactsRoot { get; init; }

    // The copies this index reads from the files: the rows of the others (what a session keeps apart, what is only in a
    // store) are written by who knows them.
    private static readonly string[] OwnScopes = [ArtifactCatalogScopes.Repository, ArtifactCatalogScopes.Installed, ArtifactCatalogScopes.Global];

    /// <summary>Gets or sets for how long a search trusts the index without looking at the files again.</summary>
    public TimeSpan MaximumAge { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Says that an artifact, or a project map, was just changed: the next search looks at the files first, whatever
    /// <see cref="MaximumAge"/>. Whoever changes one calls it, so that a search right after a change finds it.
    /// </summary>
    public void Invalidate() => Volatile.Write(ref _syncedAt, long.MinValue);

    /// <summary>Brings the index up to date with the project maps and the manifests of the artifacts.</summary>
    /// <param name="cancellationToken">A token to cancel the work.</param>
    /// <returns>What was done; <see langword="null"/> when the tables were written by a newer build, and are left alone.</returns>
    public async ValueTask<ArtifactCatalogSync?> SyncAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SyncCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Finds artifacts, after bringing the index up to date when it was not for a moment.</summary>
    /// <param name="query">What is asked.</param>
    /// <param name="cancellationToken">A token to cancel the search.</param>
    /// <returns>The copies that match, and whether there are more; <see langword="null"/> when the tables were written by a newer build: the caller reads the files.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="query"/> is null.</exception>
    public async ValueTask<ArtifactCatalogResult?> QueryAsync(ArtifactCatalogQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A database whose file was replaced has lost its rows, or holds older ones: they are read again at once.
            var syncedAt = Volatile.Read(ref _syncedAt);
            var fresh = syncedAt != long.MinValue && _generation == _store.Generation && _time.GetElapsedTime(syncedAt) < MaximumAge;
            if (!fresh && await SyncCoreAsync(cancellationToken).ConfigureAwait(false) is null) return null;
            try
            {
                return await _store.QueryAsync(query, cancellationToken).ConfigureAwait(false);
            }
            catch (SqliteException) when (fresh)
            {
                // The tables went since the last look (dropped, or the file of the database replaced): they are made
                // again from the files, and the search is answered from them.
                Invalidate();
                return await SyncCoreAsync(cancellationToken).ConfigureAwait(false) is null ? null : await _store.QueryAsync(query, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<ArtifactCatalogSync?> SyncCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Asked every time: it makes the tables in a file that came back without them, and costs one read otherwise.
            await _store.MigrateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ApplicationDatabaseNewerVersionException)
        {
            return null;
        }

        // Tables that are not what this version makes, or a text index that lost rows, would answer wrongly for as long
        // as the stamps say that nothing changed: they are made again, and every row is read from the files.
        try
        {
            if (!await _store.IsConsistentAsync(cancellationToken).ConfigureAwait(false)) await _store.ResetAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException)
        {
            await _store.ResetAsync(cancellationToken).ConfigureAwait(false);
        }

        var generation = _store.Generation;
        var projects = await _projects.LoadAsync(cancellationToken).ConfigureAwait(false);
        var stamps = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var scope in OwnScopes)
        {
            foreach (var (key, stamp) in await _store.ReadStampsAsync(scope, cancellationToken).ConfigureAwait(false)) stamps[key] = stamp;
        }

        var upserts = new List<ArtifactCatalogItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var byId = new Dictionary<string, ProjectDescriptor>(StringComparer.Ordinal);
        foreach (var project in projects) byId.TryAdd(project.Id, project);
        foreach (var project in projects)
        {
            // What the user did not add to the list (an optional sub-project, an archived project) is not found by a search either.
            if (project.Archived) continue;
            // An installed artifact is found with the others of its project, below: it is a copy that came from outside.
            if (project.Installed) continue;
            if (project.Kind == ProjectKind.Artifact)
            {
                Look(project.ProjectPath, ArtifactCatalogScopes.Repository, project.Id, project.DeclaredKey, project.ParentId is { } parent ? byId.GetValueOrDefault(parent) : null);
            }
            else
            {
                LookInstalled(Path.Combine(project.ProjectPath, ".alta", "artifacts"), ArtifactCatalogScopes.Installed, project);
            }
        }

        if (GlobalArtifactsRoot is { } global) LookInstalled(global, ArtifactCatalogScopes.Global, null);

        // The copies that came from outside are the folders of one folder, each named as it was installed.
        void LookInstalled(string installed, string scope, ProjectDescriptor? holder)
        {
            if (!Directory.Exists(installed)) return;
            foreach (var folder in Directory.EnumerateDirectories(installed))
            {
                if (File.Exists(Path.Combine(folder, ArtifactManifest.FileName))) Look(folder, scope, null, Path.GetFileName(folder), holder);
            }
        }

        void Look(string path, string scope, string? subProjectId, string? key, ProjectDescriptor? repository)
        {
            var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!seen.Add(folder)) return;
            var stamp = StampOf(folder, scope, subProjectId, key, repository);
            if (stamps.TryGetValue(folder, out var known) && known == stamp) return;
            upserts.Add(Describe(folder, scope, subProjectId, key, repository, stamp));
        }

        string[] removals = [.. stamps.Keys.Where(key => !seen.Contains(key))];
        await _store.ApplyAsync(upserts, removals, replaceAll: false, cancellationToken).ConfigureAwait(false);
        _generation = generation;
        Volatile.Write(ref _syncedAt, _time.GetTimestamp());
        return new(seen.Count, upserts.Count, removals.Length);
    }

    // What changes when the row of an artifact is out of date: its manifest, whether it has a folder of code, and what
    // the row says of the project that holds it. Everything the row holds is read from these alone.
    private static string StampOf(string folder, string scope, string? subProjectId, string? key, ProjectDescriptor? repository)
    {
        var manifest = new FileInfo(Path.Combine(folder, ArtifactManifest.FileName));
        return string.Join('|',
            manifest.Exists ? $"{manifest.LastWriteTimeUtc.Ticks}:{manifest.Length}" : "missing",
            Directory.Exists(Path.Combine(folder, ArtifactTrust.PluginFolder)) ? "code" : "page",
            scope, subProjectId, key, repository?.Id, repository?.DisplayName);
    }

    private static ArtifactCatalogItem Describe(string folder, string scope, string? subProjectId, string? key, ProjectDescriptor? repository, string stamp)
    {
        ArtifactManifestReadResult read;
        try
        {
            read = ArtifactService.ReadManifest(folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            read = new(null, ArtifactManifestState.Invalid, [new("manifest.unreadable", exception.Message)]);
            // A stamp no artifact has: the row is read again at the next look, when the file may be readable again.
            stamp = "unreadable";
        }

        var manifest = read.Manifest;
        // That a trust may be needed, from what the stamp covers: a folder of code, or a manifest that asks for more than
        // a page. What exactly a trust would cover, and its hash, is computed from the files when the trust is asked.
        var needsTrust = Directory.Exists(Path.Combine(folder, ArtifactTrust.PluginFolder))
            || manifest is { Plugin: not null } or { Capabilities.Network.Count: > 0 } or { Capabilities.Downloads: true } or { Capabilities.Sessions: true };
        var problem = read.Problems.Count > 0 ? read.Problems[0] : null;
        return new()
        {
            LocationKey = folder,
            ArtifactId = manifest?.Id,
            ProjectId = repository?.Id,
            ProjectName = repository?.DisplayName,
            SubProjectId = subProjectId,
            Key = key,
            Scope = scope,
            LocalPath = folder,
            Type = manifest?.Type,
            TypeVersion = manifest?.TypeVersion ?? 0,
            SchemaVersion = manifest?.SchemaVersion ?? 0,
            Title = manifest?.Card?.Title,
            Description = manifest?.Card?.Description,
            Icon = manifest?.Card?.Icon,
            Color = manifest?.Card?.Color,
            Banner = manifest?.Card?.Banner,
            Labels = manifest?.Labels ?? [],
            NeedsTrust = needsTrust,
            State = read.State,
            ProblemCode = problem?.Code ?? (manifest is null ? "manifest.missing" : null),
            ProblemMessage = problem?.Message ?? (manifest is null ? $"The folder has no `{ArtifactManifest.FileName}`." : null),
            UpdatedAt = manifest?.Provenance?.UpdatedAt,
            Stamp = stamp,
        };
    }
}
