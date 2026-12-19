using System.Text.Json;
using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Artifacts;

/// <summary>A type of artifact the running plugins bring, with where it comes from.</summary>
/// <param name="Contribution">The type.</param>
/// <param name="PluginId">The id of the plugin that brings it.</param>
/// <param name="ProjectPath">The folder of the project of a plugin of a project, whose artifacts alone use the type; null for a type every project uses.</param>
public sealed record ArtifactTypeRegistration(ArtifactTypeContribution Contribution, string PluginId, string? ProjectPath = null)
{
    /// <summary>Gets the key of the running plugin that brings the type; null when the host does not say.</summary>
    public string? PluginKey { get; init; }
}

/// <summary>A format the running plugins export artifacts to, with where it comes from.</summary>
/// <param name="Contribution">The exporter.</param>
/// <param name="PluginId">The id of the plugin that brings it.</param>
/// <param name="ProjectPath">The folder of the project of a plugin of a project, whose artifacts alone use the format; null for a format every project uses.</param>
public sealed record ArtifactExporterRegistration(ArtifactExporterContribution Contribution, string PluginId, string? ProjectPath = null);

/// <summary>What the service of artifacts is given by its host.</summary>
public sealed class ArtifactServiceOptions
{
    /// <summary>Gets what gives the types of artifact the running plugins bring, in their registration order.</summary>
    public required Func<IReadOnlyList<ArtifactTypeRegistration>> Types { get; init; }

    /// <summary>
    /// Gets what says whether a plugin of the user is assigned to a space, by the id of the plugin and the id of the
    /// space: what such a plugin brings (a type, a store, a format) is offered only there
    /// (<see cref="ArtifactService.InSpace"/>). Null for a host without spaces, where everything is offered everywhere.
    /// </summary>
    public Func<string, string, bool>? OfferedInSpace { get; init; }

    /// <summary>Gets what gives the formats the running plugins export artifacts to, in their registration order.</summary>
    public Func<IReadOnlyList<ArtifactExporterRegistration>> Exporters { get; init; } = static () => [];

    /// <summary>Gets what gives the stores of artifacts the running plugins bring, in their registration order.</summary>
    public Func<IReadOnlyList<ArtifactStoreRegistration>> Stores { get; init; } = static () => [];

    /// <summary>Gets the record of what the user connected artifacts to; null for a host that keeps none, where the stores of this computer have no folder.</summary>
    public ArtifactStoreConnections? Connections { get; init; }

    /// <summary>Gets the locks that order, in this process, whoever changes one artifact.</summary>
    public FilePathLocks Locks { get; init; } = new();

    /// <summary>Gets the clock.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>Gets the version of the application, written in the provenance of an artifact it creates; null to write none.</summary>
    public string? ApplicationVersion { get; init; }

    /// <summary>Gets the record of the artifacts a person trusted; null for a host that keeps none, where nothing from outside a project is trusted.</summary>
    public ArtifactTrustStore? Trust { get; init; }

    /// <summary>Gets what builds and runs the code an artifact carries; null for a host where no such code runs.</summary>
    public IArtifactCodeHost? Code { get; init; }

    /// <summary>
    /// Gets what gives the secrets this computer knows, as their plain values: what is looked for in an artifact before
    /// it leaves. Null for a host that knows none: what has the shape of a key or of a token is still found.
    /// </summary>
    public Func<IReadOnlyCollection<string>>? KnownSecrets { get; init; }

    /// <summary>
    /// Gets what gives the secrets this computer knows when something is about to leave it (a pack, an export, a push,
    /// an analysis), and fails with an <see cref="IOException"/> when they cannot all be read: what cannot be looked
    /// for is not let out. Null for <see cref="KnownSecrets"/>.
    /// </summary>
    public Func<IReadOnlyCollection<string>>? SecretsOfWhatLeaves { get; init; }

    /// <summary>Gets what asks a model for a safety analysis; null for a host that asks none.</summary>
    public IArtifactAnalyst? Analyst { get; init; }

    /// <summary>Gets what asks the person at this computer to confirm; null for a host where nobody can be asked, and nothing is confirmed.</summary>
    public IArtifactConfirmer? Confirmer { get; init; }

    /// <summary>
    /// Gets the folder of this computer in which what is about to leave is prepared, scanned and kept until it may
    /// leave; null for the temporary folder of the user. Nothing is written where it goes before it may go there.
    /// </summary>
    public string? StagingRoot { get; init; }

    /// <summary>Gets the libraries this host gives the pages of artifacts; null for a host that has none.</summary>
    public ArtifactLibrarySet? Libraries { get; init; }
}

/// <summary>What became of a request to trust an artifact.</summary>
public enum ArtifactTrustOutcome
{
    /// <summary>The person confirmed: the trust is recorded.</summary>
    Trusted,

    /// <summary>The person said no, or did not answer: nothing changed.</summary>
    Declined,

    /// <summary>Nobody can be asked here: nothing changed.</summary>
    Unavailable,

    /// <summary>The code of the artifact, or what it asks for, is not what the person was shown: nothing changed.</summary>
    Changed,
}

/// <summary>
/// Asks a person whether an artifact in which secrets were found leaves all the same. It is the one decision of a save
/// that no agent takes: whoever implements it asks in a way the tools of a session neither see nor answer.
/// </summary>
/// <param name="findings">What was found, without the secrets themselves.</param>
/// <param name="digest">The SHA-256 of the bytes that would leave: the answer is for these bytes, and no others.</param>
/// <param name="destination">Where they would go.</param>
/// <param name="cancellationToken">A token to cancel the question.</param>
/// <returns>Whether the person lets them leave.</returns>
public delegate ValueTask<bool> ArtifactSecretConsent(IReadOnlyList<ArtifactSecretFinding> findings, string digest, string destination, CancellationToken cancellationToken);

/// <summary>What copying the libraries of an artifact into it gave.</summary>
/// <param name="Artifact">The artifact after the copy.</param>
/// <param name="Copied">The libraries that were copied into it from the set of the host.</param>
/// <param name="Carried">The libraries it already carried, which are left as they are.</param>
/// <param name="Missing">The libraries it names that it does not carry and the host does not have.</param>
public sealed record ArtifactVendorResult(ArtifactSnapshot Artifact, IReadOnlyList<string> Copied, IReadOnlyList<string> Carried, IReadOnlyList<string> Missing);

/// <summary>What packing an artifact into a zip gave.</summary>
/// <param name="Path">The zip that was written; null when secrets were found and nobody let them leave: nothing was written.</param>
/// <param name="Files">The files of the artifact that were packed.</param>
/// <param name="Bytes">Their size.</param>
/// <param name="Findings">The secrets that were found, without the secrets themselves.</param>
public sealed record ArtifactPackResult(string? Path, int Files, long Bytes, IReadOnlyList<ArtifactSecretFinding> Findings);

/// <summary>What exporting an artifact to a format gave.</summary>
/// <param name="Path">The file that was written; null when secrets were found and nobody let them leave: nothing was written.</param>
/// <param name="Bytes">The size of the file.</param>
/// <param name="Findings">The secrets that were found, without the secrets themselves.</param>
/// <param name="Losses">What the format could not keep of the artifact, for the user to know.</param>
public sealed record ArtifactExportResult(string? Path, long Bytes, IReadOnlyList<ArtifactSecretFinding> Findings, IReadOnlyList<ArtifactProblem> Losses);

/// <summary>How far a copy of an artifact is trusted, and what a trust of it covers.</summary>
/// <param name="State">How far it is trusted.</param>
/// <param name="Subject">What of it needs trust, as it is on the disk now; null when its manifest cannot be read.</param>
public sealed record ArtifactTrustReport(ArtifactTrustState State, ArtifactTrustSubject? Subject);

/// <summary>An artifact folder as it is now.</summary>
/// <param name="Folder">The full path of its folder.</param>
/// <param name="Manifest">What reading its manifest gave.</param>
/// <param name="Revision">A hash of its content, the review record included: what a change names to say which artifact it changes.</param>
/// <param name="Type">The type that handles it; null when no running plugin brings its type.</param>
public sealed record ArtifactSnapshot(string Folder, ArtifactManifestReadResult Manifest, string Revision, ArtifactTypeRegistration? Type);

/// <summary>What is asked to create an artifact.</summary>
public sealed record ArtifactCreateRequest
{
    /// <summary>Gets the folder of the new artifact, which does not exist or is empty.</summary>
    public required string Folder { get; init; }

    /// <summary>Gets the id of its type.</summary>
    public required string Type { get; init; }

    /// <summary>Gets its title.</summary>
    public required string Title { get; init; }

    /// <summary>Gets its short description; null for none.</summary>
    public string? Description { get; init; }

    /// <summary>Gets its labels; null for none.</summary>
    public IReadOnlyList<string>? Labels { get; init; }

    /// <summary>Gets what the type is given to start from, as the type defines it; null for an artifact that starts empty.</summary>
    public JsonElement? Input { get; init; }

    /// <summary>Gets the folder of the project the artifact is created in, which says which types of a project it may use; null for none.</summary>
    public string? ProjectPath { get; init; }

    /// <summary>Gets the model that writes it, for its provenance; null to write none.</summary>
    public string? Model { get; init; }

    /// <summary>Gets the typed inputs to bind and materialize into <c>inputs/</c> when the artifact is created; null for none.</summary>
    public IReadOnlyList<ArtifactInputBindingRequest>? Inputs { get; init; }
}

/// <summary>What running an operation of a type on an artifact gave.</summary>
/// <param name="Revision">The revision of the artifact after the operation.</param>
/// <param name="Changed">The files the operation wrote or removed, as paths relative to the artifact; the manifest when it changed.</param>
/// <param name="Output">What the operation answers; null for nothing.</param>
/// <param name="HotApplied">Whether the host may apply the update live without remounting the artifact viewer iframe.</param>
/// <param name="Undo">An optional inverse operation payload the host may invoke to undo this mutation.</param>
public sealed record ArtifactOperationOutcome(string Revision, IReadOnlyList<string> Changed, JsonElement? Output, bool HotApplied = false, ArtifactUndoOperation? Undo = null)
{
    /// <summary>Gets optional post-operation static diagnostics (errors, warnings, and info); null when clean or skipped.</summary>
    public IReadOnlyList<ArtifactProblem>? Diagnostics { get; init; }
}

/// <summary>
/// Thrown when an artifact is not the one its caller read: the revision the caller names is not the revision the
/// artifact has. The caller reads the artifact again and makes its change again.
/// </summary>
public sealed class ArtifactConflictException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="currentRevision">The revision the artifact has.</param>
    public ArtifactConflictException(string currentRevision)
        : base("The artifact changed since it was read: read it again, and make the change again.")
        => CurrentRevision = currentRevision;

    /// <summary>Gets the revision the artifact has.</summary>
    public string CurrentRevision { get; }
}

/// <summary>
/// Thrown when an artifact carries code, or asks for what needs the trust of a person, and would come by a copy or a
/// move into a place where it is trusted without one.
/// </summary>
public sealed class ArtifactTrustRequiredException : Exception
{
    /// <summary>Creates the exception.</summary>
    public ArtifactTrustRequiredException()
        : base("This artifact carries code, or asks for what needs the trust of a person: a command does not bring it into a project.")
    {
    }
}

/// <summary>
/// The service of artifacts: what the commands of <c>alta artifact</c>, the window and the scripts all go through to
/// create an artifact and to change it. Every change of one artifact is ordered, names the revision it changes when its
/// caller read one, and leaves an artifact whose manifest is one this version can read.
/// </summary>
/// <remarks>
/// A member takes the folder of an artifact: finding the folder an id or a name stands for is the work of the catalog.
/// The service decides nothing about who may call it: its callers check that before they call.
/// </remarks>
public sealed partial class ArtifactService
{
    private readonly ArtifactServiceOptions _options;
    // The space this service is asked from; null for no space, where every plugin brings what it has.
    private readonly string? _space;

    /// <summary>Creates the service.</summary>
    /// <param name="options">What its host gives it.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
    public ArtifactService(ArtifactServiceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    private ArtifactService(ArtifactServiceOptions options, string? space)
        : this(options) => _space = space;

    /// <summary>Gets the space this service is asked from (<see cref="InSpace"/>); null for none.</summary>
    public string? Space => _space;

    /// <summary>
    /// Gives the service as a space has it: the same artifacts, locks and records, with the types, the stores and the
    /// formats of the plugins that are assigned to that space, as for whatever else a plugin brings.
    /// </summary>
    /// <param name="spaceId">The id of the space of whoever asks; null or blank for no space, where every plugin brings what it has.</param>
    /// <returns>The service for that space; this one when it is asked from that space already.</returns>
    /// <remarks>
    /// In a space its plugin is not assigned to, a type is as the type of a plugin that does not run: no artifact of it
    /// is created there and its operations and its editor are not there, while an artifact of it is still listed,
    /// shown, packed, exported to the formats that are offered, and installed. A plugin of a project follows its
    /// project, which is assigned to spaces itself.
    /// </remarks>
    public ArtifactService InSpace(string? spaceId)
    {
        var space = string.IsNullOrWhiteSpace(spaceId) ? null : spaceId;
        return string.Equals(space, _space, StringComparison.Ordinal) ? this : new ArtifactService(_options, space);
    }

    // Whether what a plugin brings is offered where this service is asked from: the one place that says so, for the
    // types, the stores and the formats.
    private bool Offered(string pluginId, string? projectPath)
        => _space is null || projectPath is not null || _options.OfferedInSpace is not { } offered || offered(pluginId, _space);

    /// <summary>Gets the types of artifact an artifact of a project may have: those every project uses, then those of the plugins of that project.</summary>
    /// <param name="projectPath">The folder of the project; null for the types every project uses.</param>
    /// <returns>The types, one per id: for an id two plugins bring, the first one, a type every project uses before a type of the project.</returns>
    public IReadOnlyList<ArtifactTypeRegistration> GetTypes(string? projectPath)
    {
        var types = new List<ArtifactTypeRegistration>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in _options.Types().OrderBy(static type => type.ProjectPath is null ? 0 : 1))
        {
            if (type.ProjectPath is not null && (projectPath is null || !IsWithin(projectPath, type.ProjectPath))) continue;
            if (!Offered(type.PluginId, type.ProjectPath)) continue;
            if (ids.Add(type.Contribution.Id)) types.Add(type);
        }

        return types;
    }

    /// <summary>Reads an artifact folder as it is now, after putting it back when a change of it was interrupted.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="projectPath">The folder of its project, which says which types of a project it may use; null for none.</param>
    /// <returns>The artifact.</returns>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="IOException">A file of the artifact cannot be read.</exception>
    /// <remarks>It waits for a change of the artifact that is under way in this process: it never reads half of one.</remarks>
    public ArtifactSnapshot Open(string folder, string? projectPath = null)
    {
        var full = FullPath(folder);
        using var held = _options.Locks.Acquire(full);
        return Read(full, projectPath);
    }

    /// <summary>
    /// Ensures derived outputs (such as files under <c>generated/</c>) exist for a writable artifact when its type
    /// compiles outputs on demand and they are absent (for example after cloning a repository that ignores <c>generated/</c>).
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="projectPath">The folder of its project, which says which types of a project it may use; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the build.</param>
    /// <returns><see langword="true"/> when generated files were written; otherwise <see langword="false"/>.</returns>
    public async ValueTask<bool> EnsureGeneratedAsync(string folder, string? projectPath, CancellationToken cancellationToken)
    {
        var full = FullPath(folder);
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        var artifact = Read(full, projectPath);
        if (artifact.Manifest is not { IsWritable: true, Manifest: { } manifest }
            || artifact.Type is not { } type
            || manifest.TypeVersion != type.Contribution.CurrentTypeVersion)
        {
            return false;
        }

        // Never invoke type compilers on an unsafe tree (symlinks, escaping paths, or forbidden files).
        var treeProblems = new List<ArtifactProblem>();
        var paths = ArtifactArchive.ListContent(full, includeReview: true, treeProblems);
        ArtifactArchive.CheckContent(full, paths, ArtifactArchiveLimits.Default, treeProblems);
        if (treeProblems.Any(static p => p.IsError && UnsafeTreeErrorCodes.Contains(p.Code)))
            return false;

        return await type.Contribution.Handler.EnsureGeneratedAsync(new ArtifactTypeContext(full, Clone(manifest)), cancellationToken).ConfigureAwait(false);
    }

    // Reads an artifact whose lock the caller holds.
    private ArtifactSnapshot Read(string folder, string? projectPath = null)
    {
        var full = FullPath(folder);
        ArtifactFolderChange.Recover(full);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"The artifact folder '{folder}' does not exist.");
        var manifest = ReadManifest(full);
        var type = manifest.Manifest?.Type is { } typeId ? GetTypes(projectPath).FirstOrDefault(candidate => candidate.Contribution.Id == typeId) : null;
        return new(full, manifest, ArtifactArchive.ContentHash(full, includeReview: true), type);
    }

    /// <summary>Creates an artifact: its folder, the files its type writes, and its manifest.</summary>
    /// <param name="request">What to create.</param>
    /// <param name="cancellationToken">A token to cancel the creation.</param>
    /// <returns>The artifact.</returns>
    /// <exception cref="ArgumentException">The request names no type that the project may use, or a title that is not one.</exception>
    /// <exception cref="IOException">The folder exists and is not empty, or a file cannot be written.</exception>
    /// <exception cref="InvalidDataException">What the type wrote is not an artifact: nothing is left of it.</exception>
    /// <exception cref="ArtifactOperationException">The type refuses what it was given to start from.</exception>
    public async ValueTask<ArtifactSnapshot> CreateAsync(ArtifactCreateRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var folder = FullPath(request.Folder);
        var type = GetTypes(request.ProjectPath).FirstOrDefault(candidate => candidate.Contribution.Id == request.Type)
            ?? throw new ArgumentException($"No type of artifact `{request.Type}` is available here.", nameof(request));
        var lockPaths = new List<string> { folder };
        if (request.Inputs is { Count: > 0 })
        {
            foreach (var input in request.Inputs)
            {
                var provider = FullPath(input.ProviderFolder);
                if (string.Equals(provider, folder, PathComparison))
                    throw new ArgumentException("An artifact cannot bind itself as an input.", nameof(request));
                lockPaths.Add(provider);
            }
        }

        using var held = await AcquireAllOrderedAsync(lockPaths, cancellationToken).ConfigureAwait(false);
        var existed = Directory.Exists(folder);
        if (File.Exists(folder) || (existed && Directory.EnumerateFileSystemEntries(folder).Any())) throw new IOException($"'{request.Folder}' exists and is not empty: an artifact is created in a new folder.");
        var now = _options.Time.GetUtcNow();
        var manifest = new ArtifactManifest
        {
            Id = Guid.CreateVersion7(now).ToString("D"),
            Type = type.Contribution.Id,
            TypeVersion = type.Contribution.CurrentTypeVersion,
            Card = new ArtifactCard { Title = request.Title, Description = request.Description, Icon = IconName(type.Contribution.Icon), Color = type.Contribution.Color },
            Labels = request.Labels is { Count: > 0 } ? [.. request.Labels] : null,
            Provenance = new ArtifactProvenance { CreatedAt = now, UpdatedAt = now, Model = request.Model, AppVersion = _options.ApplicationVersion },
        };
        // The request is checked before anything is written: a title that is not one, or a missing required input slot, makes no folder.
        if (ArtifactManifestValidator.Validate(manifest) is { Count: > 0 } invalid) throw new ArgumentException(Reasons("The artifact cannot be created", invalid), nameof(request));
        var preparedInputs = await PrepareInputsForCreateAsync(type.Contribution, request.Inputs, folder, request.ProjectPath, cancellationToken).ConfigureAwait(false);
        if (preparedInputs.Count > 0)
        {
            manifest = manifest with { Uses = [.. preparedInputs.Select(static prepared => prepared.Binding)] };
            if (ArtifactManifestValidator.Validate(manifest) is { Count: > 0 } invalidWithUses)
                throw new ArgumentException(Reasons("The artifact inputs cannot be bound", invalidWithUses), nameof(request));
        }

        Directory.CreateDirectory(folder);
        try
        {
            foreach (var prepared in preparedInputs)
            {
                await MaterializeProjectedFilesAsync(folder, prepared.MountPath, prepared.Files, cancellationToken).ConfigureAwait(false);
            }

            var created = await type.Contribution.Handler.CreateAsync(new ArtifactCreateContext(folder, Clone(manifest)) { Input = request.Input }, cancellationToken).ConfigureAwait(false);
            WriteManifest(folder, OwnedBy(manifest, created ?? throw new InvalidDataException("The type gave no manifest back.")));
            var check = ArtifactCheck.Run(folder);
            if (!check.IsValid) throw new InvalidDataException(Reasons($"What the type `{request.Type}` wrote is not an artifact", check.Problems));
        }
        catch
        {
            RemoveCreated(folder, existed);
            throw;
        }

        return Read(folder, request.ProjectPath);
    }

    /// <summary>
    /// Copies an artifact as a new one, which starts from what the other holds: its files without its review record,
    /// under an identity of its own, with the artifact it comes from in its provenance.
    /// </summary>
    /// <param name="folder">The folder of the artifact to copy.</param>
    /// <param name="targetFolder">The folder of the new artifact, which does not exist or is empty.</param>
    /// <param name="title">The title of the new artifact; null to keep the title of the other.</param>
    /// <param name="projectPath">The folder of the project the new artifact is created in; null for none.</param>
    /// <param name="refuseWhatNeedsTrust">Whether an artifact that carries code, or asks for what needs trust, is refused: it is for a copy that leaves the repository that trusts it.</param>
    /// <param name="cancellationToken">A token to cancel the copy.</param>
    /// <returns>The new artifact.</returns>
    /// <exception cref="ArgumentException">One folder is inside the other, or the title is not one.</exception>
    /// <exception cref="InvalidOperationException">The artifact to copy cannot be read by this version.</exception>
    /// <exception cref="ArtifactTrustRequiredException">The artifact needs trust, and <paramref name="refuseWhatNeedsTrust"/> is set: nothing is copied.</exception>
    /// <exception cref="IOException">The target folder exists and is not empty, or a file cannot be copied.</exception>
    /// <exception cref="InvalidDataException">The artifact to copy holds what an artifact does not: nothing is left of the copy.</exception>
    public ValueTask<ArtifactSnapshot> RemixAsync(string folder, string targetFolder, string? title, string? projectPath, bool refuseWhatNeedsTrust, CancellationToken cancellationToken)
        => RemixAsync(folder, targetFolder, title, projectPath, refuseWhatNeedsTrust, withReview: false, cancellationToken);

    /// <summary>
    /// Copies an artifact as a new one (<see cref="RemixAsync(string, string, string?, string?, bool, CancellationToken)"/>),
    /// with its review record when asked: its comments as they are, with the revisions they were written on, its brief,
    /// its decisions and the pictures its comments name. It is how the review that came with a copy from outside is
    /// answered in a project: the copy itself is not changed.
    /// </summary>
    /// <param name="folder">The folder of the artifact to copy.</param>
    /// <param name="targetFolder">The folder of the new artifact, which does not exist or is empty.</param>
    /// <param name="title">The title of the new artifact; null to keep the title of the other.</param>
    /// <param name="projectPath">The folder of the project the new artifact is created in; null for none.</param>
    /// <param name="refuseWhatNeedsTrust">Whether an artifact that carries code, or asks for what needs trust, is refused.</param>
    /// <param name="withReview">Whether the review record of the artifact is copied with its files.</param>
    /// <param name="cancellationToken">A token to cancel the copy.</param>
    /// <returns>The new artifact.</returns>
    /// <exception cref="ArgumentException">One folder is inside the other, or the title is not one.</exception>
    /// <exception cref="InvalidOperationException">The artifact to copy cannot be read by this version.</exception>
    /// <exception cref="ArtifactTrustRequiredException">The artifact needs trust, and <paramref name="refuseWhatNeedsTrust"/> is set: nothing is copied.</exception>
    /// <exception cref="IOException">The target folder exists and is not empty, or a file cannot be copied.</exception>
    /// <exception cref="InvalidDataException">The artifact to copy holds what an artifact does not: nothing is left of the copy.</exception>
    public async ValueTask<ArtifactSnapshot> RemixAsync(string folder, string targetFolder, string? title, string? projectPath, bool refuseWhatNeedsTrust, bool withReview,
        CancellationToken cancellationToken)
    {
        var source = FullPath(folder);
        var target = FullPath(targetFolder);
        if (IsWithin(target, source) || IsWithin(source, target)) throw new ArgumentException("The copy of an artifact is made beside it, not inside it.", nameof(targetFolder));
        using var held = await AcquireBothAsync(source, target, cancellationToken).ConfigureAwait(false);
        var artifact = Read(source);
        var manifest = artifact.Manifest is { IsWritable: true, Manifest: { } current } ? current : throw new InvalidOperationException(NotWritable(artifact));
        // Judged under the lock, on the files that are copied: not on what they were when the caller looked.
        if (refuseWhatNeedsTrust && ArtifactTrust.Describe(source, manifest).NeedsTrust) throw new ArtifactTrustRequiredException();
        var existed = Directory.Exists(target);
        if (File.Exists(target) || (existed && Directory.EnumerateFileSystemEntries(target).Any())) throw new IOException($"'{targetFolder}' exists and is not empty: an artifact is created in a new folder.");
        var now = _options.Time.GetUtcNow();
        var copy = manifest with
        {
            Id = Guid.CreateVersion7(now).ToString("D"),
            Card = (manifest.Card ?? new ArtifactCard()) with { Title = title ?? manifest.Card?.Title },
            Provenance = new ArtifactProvenance { CreatedAt = now, UpdatedAt = now, AppVersion = _options.ApplicationVersion, RemixedFrom = manifest.Id },
        };
        if (ArtifactManifestValidator.Validate(copy) is { Count: > 0 } invalid) throw new ArgumentException(Reasons("The artifact cannot be copied", invalid), nameof(title));
        Directory.CreateDirectory(target);
        try
        {
            CopyContent(source, target, includeReview: withReview, cancellationToken);
            WriteManifest(target, copy);
            var copyType = copy.Type is { } copyTypeId
                ? GetTypes(projectPath).FirstOrDefault(candidate => candidate.Contribution.Id == copyTypeId)
                : null;
            if (copyType is not null && copy.TypeVersion == copyType.Contribution.CurrentTypeVersion)
                await copyType.Contribution.Handler.EnsureGeneratedAsync(new ArtifactTypeContext(target, Clone(copy)), cancellationToken).ConfigureAwait(false);
            var check = ArtifactCheck.Run(target);
            if (!check.IsValid) throw new InvalidDataException(Reasons("The copy is not an artifact", check.Problems));
        }
        catch
        {
            RemoveCreated(target, existed);
            throw;
        }

        return Read(target, projectPath);
    }

    /// <summary>
    /// Moves an artifact to another folder: the same artifact, with its identity and its review, in a new place. It is
    /// how the work of a session that was kept apart becomes an artifact of a project.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="targetFolder">The folder it moves to, which does not exist or is empty.</param>
    /// <param name="projectPath">The folder of the project it moves into; null for none.</param>
    /// <param name="refuseWhatNeedsTrust">Whether an artifact that carries code, or asks for what needs trust, is refused: it is for a move into a project, which trusts what it holds.</param>
    /// <param name="cancellationToken">A token to cancel the move.</param>
    /// <returns>The artifact in its new folder.</returns>
    /// <exception cref="ArgumentException">One folder is inside the other.</exception>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="InvalidOperationException">The folder holds no artifact this version reads: only an artifact is moved.</exception>
    /// <exception cref="ArtifactTrustRequiredException">The artifact needs trust, and <paramref name="refuseWhatNeedsTrust"/> is set: it stays where it is.</exception>
    /// <exception cref="IOException">The target folder exists and is not empty, or a file cannot be read or moved.</exception>
    /// <exception cref="InvalidDataException">The folder holds a link, and cannot be copied to another volume: it stays where it is.</exception>
    public async ValueTask<ArtifactSnapshot> MoveAsync(string folder, string targetFolder, string? projectPath, bool refuseWhatNeedsTrust, CancellationToken cancellationToken)
    {
        var source = FullPath(folder);
        var target = FullPath(targetFolder);
        if (IsWithin(target, source) || IsWithin(source, target)) throw new ArgumentException("An artifact moves to a folder beside it, not inside it.", nameof(targetFolder));
        using var held = await AcquireBothAsync(source, target, cancellationToken).ConfigureAwait(false);
        // Read whole before anything moves: an artifact that cannot be read, or that this version does not understand,
        // stays where it is, and what would need trust is judged on the files that move.
        var artifact = Read(source);
        var manifest = artifact.Manifest is { IsWritable: true, Manifest: { } current } ? current : throw new InvalidOperationException(NotWritable(artifact));
        if (refuseWhatNeedsTrust)
        {
            if (ArtifactTrust.Describe(source, manifest).NeedsTrust) throw new ArtifactTrustRequiredException();
            // A folder moves whole: one that holds what an artifact never carries (a file agents read as instructions,
            // a link, a program) would bring it into the project.
            if (ArtifactCheck.Run(source) is { IsValid: false } check) throw new InvalidDataException(Reasons("The folder holds what an artifact does not", check.Problems));
        }

        var existed = Directory.Exists(target);
        if (File.Exists(target) || (existed && Directory.EnumerateFileSystemEntries(target).Any())) throw new IOException($"'{targetFolder}' exists and is not empty: an artifact moves to a new folder.");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (existed) Directory.Delete(target);
        try
        {
            try
            {
                Directory.Move(source, target);
            }
            catch (IOException) when (Directory.Exists(source) && !Directory.Exists(target))
            {
                // A folder is not renamed across two volumes: it is copied whole, as a rename would have moved it. Then
                // the original goes in two steps: put aside by a rename, which either happens or leaves it untouched, and
                // removed. When it cannot be put aside (a file of it is open), the copy goes: there are never two.
                Directory.CreateDirectory(target);
                var aside = source + ".moved-" + Guid.NewGuid().ToString("N")[..8];
                try
                {
                    CopyTree(new DirectoryInfo(source), target, cancellationToken);
                    Directory.Move(source, aside);
                }
                catch
                {
                    RemoveCreated(target, existed: false);
                    throw;
                }

                try
                {
                    Remove(new DirectoryInfo(aside));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // What is left of it is no artifact any more, and is in nobody's way.
                }
            }
        }
        catch when (existed && !Directory.Exists(target))
        {
            // The empty folder that was there is there again.
            Directory.CreateDirectory(target);
            throw;
        }

        // The same files in another folder: what was read is what is there, and nothing is read again that could fail
        // once the artifact has left its folder.
        var type = GetTypes(projectPath).FirstOrDefault(candidate => candidate.Contribution.Id == manifest.Type);
        return artifact with { Folder = target, Type = type };
    }

    /// <summary>Runs an operation of the type of an artifact.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="operation">The name of the operation.</param>
    /// <param name="input">The input of the operation; null for none.</param>
    /// <param name="expectedRevision">The revision its caller read; null to run on the artifact as it is.</param>
    /// <param name="projectPath">The folder of the project of the artifact; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The revision of the artifact after the operation, what changed and what the operation answers.</returns>
    /// <exception cref="ArgumentException">The type of the artifact has no such operation.</exception>
    /// <exception cref="InvalidOperationException">The artifact cannot be changed by this version, or no running plugin brings its type.</exception>
    /// <exception cref="ArtifactConflictException">The artifact is not at the revision its caller read.</exception>
    /// <exception cref="ArtifactOperationException">The operation refuses what its caller gave it, or did not do what it says it does.</exception>
    /// <exception cref="InvalidDataException">The manifest the operation gave back is not one: the artifact keeps its own.</exception>
    public ValueTask<ArtifactOperationOutcome> RunOperationAsync(string folder, string operation, JsonElement? input, string? expectedRevision, string? projectPath,
        CancellationToken cancellationToken)
        => RunOperationAsync(folder, operation, input, expectedRevision, projectPath, ofProject: false, cancellationToken);

    /// <summary>
    /// Runs an operation of an artifact: one of its type, or one the code the artifact carries adds, when that code may
    /// run.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="operation">The name of the operation.</param>
    /// <param name="input">The input of the operation; null for none.</param>
    /// <param name="expectedRevision">The revision its caller read; null to run on the artifact as it is.</param>
    /// <param name="projectPath">The folder of the project of the artifact; null for none.</param>
    /// <param name="ofProject">Whether the copy is a folder of a project (see <see cref="GetTrust"/>): the code of any other copy runs only once a person trusted it.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The revision of the artifact after the operation, what changed and what the operation answers.</returns>
    /// <exception cref="ArgumentException">The artifact has no such operation.</exception>
    /// <exception cref="InvalidOperationException">The artifact cannot be changed by this version, or no running plugin brings its type.</exception>
    /// <exception cref="ArtifactConflictException">The artifact is not at the revision its caller read.</exception>
    /// <exception cref="ArtifactOperationException">The operation refuses what its caller gave it, or did not do what it says it does.</exception>
    /// <exception cref="InvalidDataException">The manifest the operation gave back is not one: the artifact keeps its own.</exception>
    public ValueTask<ArtifactOperationOutcome> RunOperationAsync(string folder, string operation, JsonElement? input, string? expectedRevision, string? projectPath, bool ofProject,
        CancellationToken cancellationToken)
        => RunOperationAsync(folder, operation, input, expectedRevision, projectPath, ofProject, allowCode: true, cancellationToken);

    /// <summary>
    /// Runs one operation on an artifact, as the overload without <paramref name="allowCode"/> does, for a caller that
    /// may be one that starts no program: the code the artifact carries is then neither built nor run, whatever the
    /// artifact has become since its caller looked at it.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="operation">The name of the operation.</param>
    /// <param name="input">What the operation is given; null for nothing.</param>
    /// <param name="expectedRevision">The revision the caller read; null to run whatever the revision.</param>
    /// <param name="projectPath">The folder of the project of the artifact; null for none.</param>
    /// <param name="ofProject">Whether the copy is a folder of a project (see <see cref="GetTrust"/>).</param>
    /// <param name="allowCode">Whether an operation of the code the artifact carries may run, which builds that code. False keeps to the operations of its type.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The revision of the artifact after the operation, what changed and what the operation answers.</returns>
    /// <exception cref="ArgumentException">The artifact has no such operation, or only its code has and <paramref name="allowCode"/> is false.</exception>
    /// <exception cref="InvalidOperationException">The artifact cannot be changed by this version, or no running plugin brings its type.</exception>
    /// <exception cref="ArtifactConflictException">The artifact is not at the revision its caller read.</exception>
    /// <exception cref="ArtifactOperationException">The operation refuses what its caller gave it, or did not do what it says it does.</exception>
    /// <exception cref="InvalidDataException">The manifest the operation gave back is not one: the artifact keeps its own.</exception>
    public ValueTask<ArtifactOperationOutcome> RunOperationAsync(string folder, string operation, JsonElement? input, string? expectedRevision, string? projectPath, bool ofProject,
        bool allowCode, CancellationToken cancellationToken)
        => RunOperationAsync(folder, operation, input, expectedRevision, projectPath, ofProject, allowCode, includeDiagnostics: true, cancellationToken);

    /// <summary>
    /// Runs one operation on an artifact, allowing callers that do not consume post-operation diagnostics (such as
    /// interactive UI gestures) to skip the post-write static check pass.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="operation">The name of the operation.</param>
    /// <param name="input">What the operation is given; null for nothing.</param>
    /// <param name="expectedRevision">The revision the caller read; null to run whatever the revision.</param>
    /// <param name="projectPath">The folder of the project of the artifact; null for none.</param>
    /// <param name="ofProject">Whether the copy is a folder of a project (see <see cref="GetTrust"/>).</param>
    /// <param name="allowCode">Whether an operation of the code the artifact carries may run, which builds that code. False keeps to the operations of its type.</param>
    /// <param name="includeDiagnostics">Whether to run post-operation static checks after a mutating operation commits.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The revision of the artifact after the operation, what changed, what the operation answers, and any diagnostics.</returns>
    public async ValueTask<ArtifactOperationOutcome> RunOperationAsync(string folder, string operation, JsonElement? input, string? expectedRevision, string? projectPath, bool ofProject,
        bool allowCode, bool includeDiagnostics, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(operation);
        var full = FullPath(folder);
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        var artifact = Read(full, projectPath);
        var manifest = artifact.Manifest is { IsWritable: true, Manifest: { } current } ? current : throw new InvalidOperationException(NotWritable(artifact));
        // An operation of its type first, which needs the plugin of the type at the version of the artifact; then one of
        // the code the artifact carries, which is built only when that code may run.
        var declared = artifact.Type?.Contribution.Handler.Operations.FirstOrDefault(candidate => candidate.Name == operation);
        if (declared is not null)
        {
            Writable(artifact);
        }
        else
        {
            var code = allowCode ? await CodeOfAsync(full, manifest, ofProject, cancellationToken).ConfigureAwait(false) : ArtifactCode.None;
            declared = code.Operations.FirstOrDefault(candidate => candidate.Name == operation);
            if (declared is null)
            {
                var (_, type) = Writable(artifact);
                // Code that did not build, or brought nothing, says why: it may be where the operation is.
                var why = code.Diagnostics.Count == 0 ? string.Empty : " The code of the artifact: " + string.Join(" ", code.Diagnostics.Take(3).Select(static problem => problem.Message));
                throw new ArgumentException($"The type `{type.Contribution.Id}` has no operation `{operation}`, and the artifact brings none of that name.{why}", nameof(operation));
            }
        }

        if (expectedRevision is not null && expectedRevision != artifact.Revision) throw new ArtifactConflictException(artifact.Revision);

        ArtifactOperationResult result;
        if (declared.Staged && !declared.ReadOnly)
        {
            // On a copy, which takes the place of the artifact when the operation ended: one that fails halfway changes nothing.
            ArtifactOperationResult? staged = null;
            await ArtifactFolderChange.ApplyAsync(full, async (copy, token) =>
            {
                staged = await declared.Handler(new ArtifactOperationContext(copy, Clone(manifest), input), token).ConfigureAwait(false) ?? ArtifactOperationResult.None;
                if (staged.Manifest is { } changed) WriteManifest(copy, OwnedBy(manifest, changed));
                RefuseIfChangedSince(full, artifact.Revision);
            }, cancellationToken).ConfigureAwait(false);
            result = staged!;
        }
        else
        {
            // Everything the folder holds, and the manifest as it is written: what tells afterwards what the operation did.
            var before = declared.ReadOnly ? TreeStamp(full) : null;
            var manifestBefore = SafeFile.ReadAllBytes(Path.Combine(full, ArtifactManifest.FileName)) ?? [];
            result = await declared.Handler(new ArtifactOperationContext(full, Clone(manifest), input), cancellationToken).ConfigureAwait(false) ?? ArtifactOperationResult.None;
            if (declared.ReadOnly)
            {
                // Held to its word: an operation that says it only reads leaves the artifact as it was, also the files a
                // pack would leave out.
                if (result.Manifest is not null || result.Changed.Count > 0 || TreeStamp(full) != before)
                    throw new ArtifactOperationException("operation.readOnly", $"The operation `{operation}` says it only reads, and changed the artifact: its files are as the operation left them.");
            }
            else if (result.Manifest is { } changed)
            {
                WriteManifest(full, OwnedBy(manifest, changed));
            }
            else if (!manifestBefore.AsSpan().SequenceEqual(SafeFile.ReadAllBytes(Path.Combine(full, ArtifactManifest.FileName)) ?? []))
            {
                // An operation changes the manifest by giving it back, which is where it is checked: one it wrote by
                // itself is put back as it was.
                SafeFile.WriteAllBytes(Path.Combine(full, ArtifactManifest.FileName), manifestBefore);
                throw new ArtifactOperationException("operation.manifest", $"The operation `{operation}` wrote the manifest of the artifact itself: an operation gives the manifest back, and the service writes it.");
            }
        }

        // Mutation has committed (or was read-only). Always return the committed revision/undo/output even if
        // post-operation static diagnostics are cancelled or a plugin validator throws.
        var revision = ArtifactArchive.ContentHash(full, includeReview: true);
        IReadOnlyList<string> changedFiles = result.Manifest is null ? result.Changed : [.. result.Changed, ArtifactManifest.FileName];
        IReadOnlyList<ArtifactProblem>? diagnostics;
        if (declared.ReadOnly || !includeDiagnostics)
        {
            diagnostics = result.Diagnostics.Count > 0 ? result.Diagnostics : null;
        }
        else if (cancellationToken.IsCancellationRequested)
        {
            diagnostics = MergeDiagnostics(
                result.Diagnostics,
                [new ArtifactProblem("check.incomplete", "Operation committed, but post-operation static checks were skipped because the request was cancelled.", null, ArtifactProblemSeverity.Warning, "Run `alta artifact check` to inspect the updated artifact.")]);
        }
        else
        {
            try
            {
                var check = await CheckUnlockedAsync(full, projectPath, cancellationToken).ConfigureAwait(false);
                diagnostics = MergeDiagnostics(result.Diagnostics, check.Problems);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidDataException or InvalidOperationException or JsonException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                diagnostics = MergeDiagnostics(
                    result.Diagnostics,
                    [new ArtifactProblem("check.incomplete", $"Operation committed, but post-operation static checks did not complete: {ex.Message}", null, ArtifactProblemSeverity.Warning, "Run `alta artifact check` to inspect the updated artifact.")]);
            }
        }

        return new(
            revision,
            changedFiles,
            result.Output,
            HotApplied: declared.HotApply && !declared.ReadOnly,
            Undo: declared.ReadOnly ? null : result.Undo)
        {
            Diagnostics = diagnostics,
        };
    }

    private static IReadOnlyList<ArtifactProblem>? MergeDiagnostics(
        IReadOnlyList<ArtifactProblem> operationDiagnostics,
        IReadOnlyList<ArtifactProblem> checkProblems)
    {
        if (operationDiagnostics.Count == 0 && checkProblems.Count == 0)
            return null;

        var merged = new List<ArtifactProblem>(operationDiagnostics.Count + checkProblems.Count);
        var byKey = new Dictionary<(string Code, string? Path, string Message), int>();
        void AddAll(IReadOnlyList<ArtifactProblem> source)
        {
            foreach (var p in source)
            {
                var key = (p.Code, p.Path, p.Message);
                if (!byKey.TryGetValue(key, out var idx))
                {
                    byKey[key] = merged.Count;
                    merged.Add(p);
                }
                else
                {
                    // Never downgrade a more severe diagnostic (Error < Warning < Info), and keep an actionable hint.
                    var existing = merged[idx];
                    var bestSeverity = p.Severity < existing.Severity ? p.Severity : existing.Severity;
                    var bestHint = p.Severity < existing.Severity
                        ? (string.IsNullOrWhiteSpace(p.Hint) ? existing.Hint : p.Hint)
                        : (string.IsNullOrWhiteSpace(existing.Hint) ? p.Hint : existing.Hint);
                    if (bestSeverity != existing.Severity || !string.Equals(bestHint, existing.Hint, StringComparison.Ordinal))
                        merged[idx] = existing with { Severity = bestSeverity, Hint = bestHint };
                }
            }
        }

        AddAll(operationDiagnostics);
        AddAll(checkProblems);
        merged.Sort(static (a, b) => a.Severity.CompareTo(b.Severity));
        return merged;
    }

    /// <summary>Changes the card and the labels of an artifact.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="change">What changes the card: it receives the card the artifact has and gives the new one.</param>
    /// <param name="labels">The labels of the artifact; null to keep those it has.</param>
    /// <param name="expectedRevision">The revision its caller read; null to change the artifact as it is.</param>
    /// <param name="cancellationToken">A token to cancel the change.</param>
    /// <returns>The artifact after the change.</returns>
    /// <exception cref="InvalidOperationException">The artifact cannot be changed by this version.</exception>
    /// <exception cref="ArtifactConflictException">The artifact is not at the revision its caller read.</exception>
    /// <exception cref="ArgumentException">The new card, or a label, is not one: the artifact keeps its own.</exception>
    public ValueTask<ArtifactSnapshot> UpdateCardAsync(string folder, Func<ArtifactCard, ArtifactCard> change, IReadOnlyList<string>? labels, string? expectedRevision,
        CancellationToken cancellationToken)
        => UpdateCardAsync(folder, change, labels, libraries: null, expectedRevision, cancellationToken);

    /// <summary>
    /// Changes the card of an artifact, its labels, and the libraries its page names (<c>capabilities.libraries</c>): what
    /// the host keeps in the manifest, whatever the type.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="change">Gives the new card from the one the artifact has.</param>
    /// <param name="labels">The new labels; null to keep those it has, empty to remove them.</param>
    /// <param name="libraries">The libraries its page names, each as <c>name@major</c>; null to keep those it names, empty for none.</param>
    /// <param name="expectedRevision">The revision the caller read; null to change the artifact whatever it is now.</param>
    /// <param name="cancellationToken">A token to cancel the wait for the artifact.</param>
    /// <returns>The artifact after the change.</returns>
    /// <exception cref="InvalidOperationException">The artifact cannot be changed by this version.</exception>
    /// <exception cref="ArtifactConflictException">The artifact is not at the revision its caller read.</exception>
    /// <exception cref="ArgumentException">The new card, a label or a library is not one, or a library is one that the artifact does not carry and this host does not have: the artifact keeps its own.</exception>
    public async ValueTask<ArtifactSnapshot> UpdateCardAsync(string folder, Func<ArtifactCard, ArtifactCard> change, IReadOnlyList<string>? labels, IReadOnlyList<string>? libraries,
        string? expectedRevision, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var full = FullPath(folder);
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        var artifact = Read(full);
        var manifest = artifact.Manifest is { IsWritable: true, Manifest: { } current }
            ? current
            : throw new InvalidOperationException(NotWritable(artifact));
        if (expectedRevision is not null && expectedRevision != artifact.Revision) throw new ArtifactConflictException(artifact.Revision);
        var card = change(Clone(manifest).Card ?? new ArtifactCard()) ?? throw new ArgumentException("An artifact has a card.", nameof(change));
        var updated = manifest with { Card = card, Labels = labels is null ? manifest.Labels : labels.Count == 0 ? null : [.. labels] };
        if (libraries is not null)
        {
            // A page names a library to load it: one that is nowhere would not be served.
            if (libraries.FirstOrDefault(id => !ArtifactLibraryFiles.IsId(id) || (_options.Libraries?.Libraries.ContainsKey(id) != true && !ArtifactLibraryFiles.IsCarried(full, id))) is { } unknown)
            {
                throw new ArgumentException(_options.Libraries is { Libraries.Count: > 0 } set
                    ? $"`{unknown}` is no library of this CodeAlta, which has: {string.Join(", ", set.Libraries.Keys.Order(StringComparer.Ordinal).Select(static id => $"`{id}`"))}."
                    : $"`{unknown}` is no library of this CodeAlta, which has none.", nameof(libraries));
            }

            updated = updated with { Capabilities = (updated.Capabilities ?? new ArtifactCapabilities()) with { Libraries = libraries.Count == 0 ? null : [.. libraries.Distinct(StringComparer.Ordinal)] } };
        }

        if (ArtifactManifestValidator.Validate(updated) is { Count: > 0 } invalid) throw new ArgumentException(Reasons("The card is refused", invalid), nameof(change));
        WriteManifest(full, updated);
        return Read(full);
    }

    /// <summary>
    /// Lists the libraries an artifact names that are nowhere: it does not carry them and this host does not have them.
    /// Its page asks for them and is served nothing.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="manifest">Its manifest; null for an artifact whose manifest cannot be read, which names none.</param>
    /// <returns>The libraries, as the manifest names them (<c>name@major</c>).</returns>
    public IReadOnlyList<string> GetMissingLibraries(string folder, ArtifactManifest? manifest)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var full = FullPath(folder);
        return [.. DeclaredLibraries(manifest).Where(id => !ArtifactLibraryFiles.IsCarried(full, id) && _options.Libraries?.Libraries.ContainsKey(id) != true)];
    }

    /// <summary>
    /// Checks an artifact as a whole, without changing it: what the format checks, then what only its type knows.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="projectPath">The folder of its project; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the check.</param>
    /// <returns>What was read and everything that is wrong.</returns>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    public async ValueTask<ArtifactCheckResult> CheckAsync(string folder, string? projectPath, CancellationToken cancellationToken)
    {
        var full = FullPath(folder);
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        return await CheckUnlockedAsync(full, projectPath, cancellationToken).ConfigureAwait(false);
    }

    private static readonly System.Collections.Frozen.FrozenSet<string> UnsafeTreeErrorCodes = System.Collections.Frozen.FrozenSet.ToFrozenSet(
    [
        "archive.link",
        "archive.fileSize",
        "archive.size",
        "archive.entries",
        "archive.entrySize",
        "archive.path",
    ], StringComparer.Ordinal);

    private async ValueTask<ArtifactCheckResult> CheckUnlockedAsync(string full, string? projectPath, CancellationToken cancellationToken)
    {
        ArtifactFolderChange.Recover(full);
        var check = ArtifactCheck.Run(full);
        var manifest = check.Manifest.Manifest;
        var type = manifest?.Type is { } typeId ? GetTypes(projectPath).FirstOrDefault(candidate => candidate.Contribution.Id == typeId) : null;

        // A library the page names, that the artifact does not carry and this host does not have, is not served.
        var absent = GetMissingLibraries(full, manifest)
            .Select(id => new ArtifactProblem("library.missing", LibraryMissing(id, manifest), "capabilities.libraries")).ToArray();
        if (absent.Length > 0) check = check with { Problems = [.. check.Problems, .. absent] };
        var inputProblems = CheckInputs(full, manifest, type?.Contribution);
        if (inputProblems.Count > 0) check = check with { Problems = [.. check.Problems, .. inputProblems] };

        // Never invoke type-specific content validators on an unsafe tree (symlinks, oversized files, or escaping paths).
        if (check.Problems.Any(static p => p.IsError && UnsafeTreeErrorCodes.Contains(p.Code)))
            return check;

        if (type is null || check.Manifest.State != ArtifactManifestState.Current || manifest is null || manifest.TypeVersion != type.Contribution.CurrentTypeVersion)
            return check;

        var own = await type.Contribution.Handler.ValidateAsync(new ArtifactTypeContext(full, Clone(manifest)), cancellationToken).ConfigureAwait(false);
        return own is { Count: > 0 } ? check with { Problems = [.. check.Problems, .. own] } : check;
    }

    /// <summary>
    /// Upgrades an artifact to the versions this CodeAlta and the plugin of its type write: its manifest, then what its
    /// type keeps, on a copy that takes the place of the artifact when the upgrade ended.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="projectPath">The folder of its project; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the upgrade.</param>
    /// <returns>The artifact after the upgrade, and whether anything was upgraded.</returns>
    /// <exception cref="InvalidOperationException">The artifact is of a newer version, is not valid, or its type cannot upgrade it.</exception>
    public async ValueTask<(ArtifactSnapshot Artifact, bool Upgraded)> UpgradeAsync(string folder, string? projectPath, CancellationToken cancellationToken)
    {
        var full = FullPath(folder);
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        var artifact = Read(full, projectPath);
        var manifest = artifact.Manifest is { IsWritable: true, Manifest: { } current } ? current : throw new InvalidOperationException(NotWritable(artifact));
        var type = artifact.Type;
        var typeUpgrade = type is not null && manifest.TypeVersion < type.Contribution.CurrentTypeVersion;
        if (artifact.Manifest.State != ArtifactManifestState.NeedsUpgrade && !typeUpgrade) return (artifact, false);
        if (typeUpgrade && manifest.TypeVersion < type!.Contribution.MinTypeVersion)
            throw new InvalidOperationException($"The artifact is of version {manifest.TypeVersion} of its type, older than the plugin of `{type.Contribution.Id}` upgrades (from {type.Contribution.MinTypeVersion}).");
        await ArtifactFolderChange.ApplyAsync(full, async (copy, token) =>
        {
            var upgraded = manifest;
            if (typeUpgrade)
            {
                var target = type!.Contribution.CurrentTypeVersion;
                var migrated = await type.Contribution.Handler.MigrateAsync(new ArtifactMigrateContext(copy, Clone(manifest), manifest.TypeVersion, target), token).ConfigureAwait(false);
                upgraded = OwnedBy(manifest, migrated ?? throw new InvalidDataException("The type gave no manifest back.")) with { TypeVersion = target };
            }

            WriteManifest(copy, upgraded);
            RefuseIfChangedSince(full, artifact.Revision);
        }, cancellationToken).ConfigureAwait(false);
        return (Read(full, projectPath), true);
    }

    /// <summary>Describes what an artifact holds, in Markdown, as its type tells it.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="projectPath">The folder of its project; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the description.</param>
    /// <returns>The description, or <see langword="null"/> when its type has none, or is not there.</returns>
    public async ValueTask<string?> DescribeAsync(string folder, string? projectPath, CancellationToken cancellationToken)
    {
        var artifact = Open(folder, projectPath);
        return artifact is { Type: { } type, Manifest: { State: ArtifactManifestState.Current or ArtifactManifestState.NeedsUpgrade, Manifest: { } manifest } }
            ? await type.Contribution.Handler.DescribeAsync(new ArtifactTypeContext(artifact.Folder, Clone(manifest)), cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <summary>
    /// Changes the comments of the review of an artifact: the comments are read, changed and written under the lock of
    /// the artifact, so that no two changes lose each other.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="change">The change: it receives the comments as they are and the time, and gives the comments to write.</param>
    /// <param name="cancellationToken">A token to cancel the change.</param>
    /// <returns>The comments after the change.</returns>
    /// <exception cref="InvalidOperationException">The artifact, or its review, cannot be changed by this version.</exception>
    /// <exception cref="IOException">Another process changed the review at the same moment: nothing was written.</exception>
    public ValueTask<ArtifactReviewComments> ChangeReviewAsync(string folder, Func<ArtifactReviewComments, DateTimeOffset, ArtifactReviewComments> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        return ChangeReviewWithFilesAsync(folder, (comments, now) => (change(comments, now), null), cancellationToken);
    }

    /// <summary>The largest file attached to a comment of a review, in bytes.</summary>
    public const int MaximumReviewAttachmentBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Changes the comments of the review of an artifact and puts beside them the files the change attaches to a comment
    /// (a picture of what a thread is about), under the lock of the artifact: the comments never name a file that is not there.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="change">
    /// The change: it receives the comments as they are and the time, and gives the comments to write with the new files
    /// they name, by their path inside the review folder (null for none).
    /// </param>
    /// <param name="cancellationToken">A token to cancel the change.</param>
    /// <returns>The comments after the change.</returns>
    /// <exception cref="ArgumentException">A file is named by a path a review cannot hold, takes the name of a file that is there, or is larger than <see cref="MaximumReviewAttachmentBytes"/>.</exception>
    /// <exception cref="InvalidOperationException">The artifact, or its review, cannot be changed by this version.</exception>
    /// <exception cref="IOException">Another process changed the review at the same moment: nothing was written.</exception>
    public async ValueTask<ArtifactReviewComments> ChangeReviewWithFilesAsync(string folder,
        Func<ArtifactReviewComments, DateTimeOffset, (ArtifactReviewComments Comments, IReadOnlyDictionary<string, ReadOnlyMemory<byte>>? Files)> change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(change);
        var full = FullPath(folder);
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        var artifact = Read(full);
        var manifest = artifact.Manifest is { IsWritable: true, Manifest: { } current } ? current : throw new InvalidOperationException(NotWritable(artifact));
        var reviewFolder = ReviewFolder(full, manifest);
        var read = ArtifactReview.Load(reviewFolder);
        if (read is not { IsWritable: true, Comments: { } comments }) throw new InvalidOperationException(read.State == ArtifactManifestState.Newer
            ? "The review of this artifact was written by a newer CodeAlta: update CodeAlta to change it."
            : Reasons("The review of this artifact cannot be read", read.Problems));
        var (changed, files) = change(comments, _options.Time.GetUtcNow());
        if (changed is null) throw new InvalidOperationException("A review has comments.");
        // The files first, each under a name nothing has: when the comments are not written after all, they are taken away again.
        var written = new List<string>();
        try
        {
            foreach (var (path, bytes) in files ?? new Dictionary<string, ReadOnlyMemory<byte>>())
            {
                if (!ArtifactPath.IsSafe(path) || ArtifactPath.ForbiddenReason(path) is not null || string.Equals(path, ArtifactReviewComments.FileName, StringComparison.OrdinalIgnoreCase)
                    || bytes.Length is 0 or > MaximumReviewAttachmentBytes)
                {
                    throw new ArgumentException($"'{path}' is not a file a comment of a review can attach.", nameof(change));
                }

                var target = ArtifactPath.Combine(reviewFolder, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                try
                {
                    await using var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    written.Add(target);
                    await file.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                }
                catch (IOException) when (!written.Contains(target))
                {
                    throw new ArgumentException($"'{path}' is the name of a file the review has already.", nameof(change));
                }
            }

            if (!ArtifactReview.Save(reviewFolder, changed, read.Revision)) throw new IOException("The review of the artifact changed while it was being changed: nothing was written.");
            written.Clear();
            return changed;
        }
        finally
        {
            foreach (var left in written)
            {
                try { File.Delete(left); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* The failure that brought here is the one that is told. */ }
            }
        }
    }

    /// <summary>
    /// Says how far a copy of an artifact is trusted: whether its code may be built and run, and whether what it asks
    /// for beyond its page is given to it.
    /// </summary>
    /// <param name="folder">The folder of the copy.</param>
    /// <param name="ofProject">
    /// Whether the copy is a folder of a project, which the user trusts as a whole. It is the caller that knows: a copy
    /// installed from outside, or one a session keeps apart, is not.
    /// </param>
    /// <returns>The state, and what a trust covers. An artifact whose manifest cannot be read is not trusted.</returns>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="IOException">A file of the artifact cannot be read.</exception>
    public ArtifactTrustReport GetTrust(string folder, bool ofProject)
    {
        var full = FullPath(folder);
        using var held = _options.Locks.Acquire(full);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"The artifact folder '{folder}' does not exist.");
        if (ReadManifest(full).Manifest is not { } manifest) return new(ArtifactTrustState.Untrusted, null);
        var subject = ArtifactTrust.Describe(full, manifest);
        // What needs trust is read from the manifest: one that is not valid is not a ground to trust anything on.
        return new(subject.NeedsTrust && Judged(full) is null ? ArtifactTrustState.Untrusted : TrustOf(full, subject, ofProject), subject);
    }

    // The manifest of an artifact when a trust can be read from it: one that cannot be read, or that is not valid, gives none.
    private static ArtifactManifest? Judged(string full)
        => ReadManifest(full) is { State: not ArtifactManifestState.Invalid, Manifest: { } manifest } ? manifest : null;

    /// <summary>
    /// Records that the person at this computer trusts a copy of an artifact: its code, and what it asks for beyond
    /// its page, exactly as they were shown. The person confirms with the verification of the user of the system,
    /// which no agent answers; the trust is for the hash they were shown, and the files are hashed again after the
    /// answer, so that what is trusted is what was shown and what is there.
    /// </summary>
    /// <param name="folder">The folder of the copy.</param>
    /// <param name="shownHash">The hash of what the person was shown (<see cref="ArtifactTrustSubject.Hash"/>).</param>
    /// <param name="cancellationToken">A token to stop asking: nothing is then recorded.</param>
    /// <returns>What became of the request.</returns>
    /// <exception cref="ArgumentException"><paramref name="shownHash"/> is empty.</exception>
    /// <exception cref="NotSupportedException">This host keeps no record of trusts.</exception>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="InvalidOperationException">Nothing of the copy needs trust, it cannot be trusted, or its manifest is not one.</exception>
    /// <exception cref="IOException">A file of the artifact cannot be read, or the record cannot be written.</exception>
    public async ValueTask<ArtifactTrustOutcome> TrustAsync(string folder, string shownHash, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(shownHash);
        if (_options.Trust is not { } trust) throw new NotSupportedException("This run of CodeAlta keeps no record of trusted artifacts.");
        var full = FullPath(folder);
        ArtifactManifest manifest;
        using (await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false))
        {
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"The artifact folder '{folder}' does not exist.");
            manifest = Judged(full) ?? throw new InvalidOperationException("The manifest of this artifact cannot be read, or is not valid: there is nothing to trust it on.");
            var subject = ArtifactTrust.Describe(full, manifest);
            if (!subject.NeedsTrust) throw new InvalidOperationException("Nothing of this artifact needs trust.");
            if (!subject.CanBeTrusted) throw new InvalidOperationException("This artifact cannot be trusted: " + string.Join(" ", subject.Problems.Take(3).Select(static problem => problem.Message)));
            if (subject.Hash != shownHash) return ArtifactTrustOutcome.Changed;
        }

        if (_options.Confirmer is not { } confirmer) return ArtifactTrustOutcome.Unavailable;
        // Outside the lock: a person takes the time they take.
        var title = manifest.Card?.Title is { Length: > 0 } named ? named.Length <= 80 ? named : named[..80] : Path.GetFileName(full);
        var answer = await confirmer.ConfirmAsync(new(ArtifactConfirmation.Trust, $"Trust the code of the artifact \u201c{title}\u201d and what it asks for?", shownHash), cancellationToken)
            .ConfigureAwait(false);
        if (answer != ArtifactConfirmationResult.Confirmed) return answer == ArtifactConfirmationResult.Unavailable ? ArtifactTrustOutcome.Unavailable : ArtifactTrustOutcome.Declined;

        using (await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false))
        {
            // Hashed again after the answer: what is recorded is what is there now, and it is what was shown.
            if (Judged(full) is not { } now) return ArtifactTrustOutcome.Changed;
            var subject = ArtifactTrust.Describe(full, now);
            if (!subject.CanBeTrusted || subject.Hash != shownHash) return ArtifactTrustOutcome.Changed;
            await trust.TrustAsync(full, subject, now.Id, cancellationToken).ConfigureAwait(false);
            return ArtifactTrustOutcome.Trusted;
        }
    }

    /// <summary>Takes back the trust a person gave to a copy of an artifact: its code stops, and its page reaches no network.</summary>
    /// <param name="folder">The folder of the copy.</param>
    /// <param name="cancellationToken">A token to cancel the wait for the artifact.</param>
    /// <returns>Whether a trust was recorded for it.</returns>
    /// <exception cref="NotSupportedException">This host keeps no record of trusts.</exception>
    /// <exception cref="IOException">The record cannot be written.</exception>
    public async ValueTask<bool> RevokeTrustAsync(string folder, CancellationToken cancellationToken)
    {
        if (_options.Trust is not { } trust) throw new NotSupportedException("This run of CodeAlta keeps no record of trusted artifacts.");
        var full = FullPath(folder);
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        var revoked = await trust.RevokeAsync(full, cancellationToken).ConfigureAwait(false);
        _options.Code?.Unload(full);
        return revoked;
    }

    /// <summary>
    /// Asks a model what an artifact does, for the person who decides whether to trust it, and keeps what it said
    /// beside the record of trusts. The model reads the text of the files and nothing else, without the lines in which
    /// a secret is found. What it says changes no state of trust.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="model">The model that reads it. Whoever calls this has shown the person which provider receives the artifact.</param>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    /// <returns>What was kept; null when the answer of the model is not an analysis, and nothing was kept.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="model"/> is null.</exception>
    /// <exception cref="NotSupportedException">
    /// This host asks no model, or keeps no record of trusts; the provider answers no such request; or a project the
    /// artifact is in is pseudonymized, and an analysis would send its files as they are.
    /// </exception>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="KeyNotFoundException">The provider is not configured.</exception>
    /// <exception cref="IOException">A file of the artifact cannot be read, or the record cannot be written.</exception>
    public async ValueTask<ArtifactAnalysisRecord?> AnalyzeAsync(string folder, ArtifactAnalysisModel model, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (_options.Analyst is not { } analyst || _options.Trust is not { } trust) throw new NotSupportedException("This run of CodeAlta asks no model for the analysis of an artifact.");
        var full = FullPath(folder);
        ArtifactAnalysisInput input;
        using (await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false))
        {
            if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"The artifact folder '{folder}' does not exist.");
            input = ArtifactAnalysis.Prepare(full, SecretsOfWhatLeaves());
        }

        // Outside the lock: a model may take long. The answer is about the hash that was read, whatever changed since.
        var answer = await analyst.AskAsync(model, input.Prompt, full, cancellationToken).ConfigureAwait(false);
        return ArtifactAnalysis.Parse(answer, input.Digest) is { } result
            ? await trust.RecordAnalysisAsync(full, result, input, model.Provider, model.Model, cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <summary>Gets what a safety analysis said of an artifact, when it is about the content the artifact has now.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <returns>The analysis; null when there is none, when the content changed since, or in a host that keeps none.</returns>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="IOException">A file of the artifact cannot be read.</exception>
    public ArtifactAnalysisRecord? GetAnalysis(string folder)
    {
        if (_options.Trust is not { } trust) return null;
        var full = FullPath(folder);
        using var held = _options.Locks.Acquire(full);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"The artifact folder '{folder}' does not exist.");
        return trust.AnalysisOf(full, ArtifactArchive.ContentHash(full, includeReview: false));
    }

    private ArtifactTrustState TrustOf(string folder, ArtifactTrustSubject subject, bool ofProject)
    {
        if (_options.Trust is { } store) return store.StateOf(folder, subject, ofProject);
        // Without a record of trusts, only what a project holds is trusted.
        return !subject.NeedsTrust ? ArtifactTrustState.NotNeeded : !subject.CanBeTrusted ? ArtifactTrustState.Refused : ofProject ? ArtifactTrustState.Project : ArtifactTrustState.Untrusted;
    }

    /// <summary>
    /// Gets what the code an artifact carries brings to it: its own operations, and what its page can ask. The code is
    /// built and loaded when it was not yet, and only for an artifact that is a folder of a project or that a person
    /// trusted: for any other, nothing is built, and code that ran before is stopped.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="ofProject">Whether the copy is a folder of a project (see <see cref="GetTrust"/>).</param>
    /// <param name="cancellationToken">A token to cancel the build.</param>
    /// <returns>What the code brings; nothing for an artifact without code, whose code may not run, or in a host that runs none.</returns>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    public async ValueTask<ArtifactCode> GetCodeAsync(string folder, bool ofProject, CancellationToken cancellationToken)
    {
        var full = FullPath(folder);
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"The artifact folder '{folder}' does not exist.");
        return Judged(full) is { } manifest ? await CodeOfAsync(full, manifest, ofProject, cancellationToken).ConfigureAwait(false) : ArtifactCode.None;
    }

    /// <summary>Answers a call of the page of an artifact with the code the artifact carries.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="handler">The name of the handler the page calls.</param>
    /// <param name="input">What the page sent; null for nothing.</param>
    /// <param name="ofProject">Whether the copy is a folder of a project (see <see cref="GetTrust"/>).</param>
    /// <param name="cancellationToken">A token to cancel the call.</param>
    /// <returns>What the page receives; null for nothing.</returns>
    /// <exception cref="UnauthorizedAccessException">The code of the artifact may not run: nobody trusted it.</exception>
    /// <exception cref="KeyNotFoundException">The code of the artifact has no such handler.</exception>
    public async ValueTask<JsonElement?> InvokePageHandlerAsync(string folder, string handler, JsonElement? input, bool ofProject, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(handler);
        var full = FullPath(folder);
        ArtifactManifest manifest;
        ArtifactPageHandler found;
        using (await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false))
        {
            manifest = Judged(full) ?? throw new UnauthorizedAccessException("The code of this artifact does not run: its manifest cannot be read, or is not valid.");
            if (TrustOf(full, ArtifactTrust.Describe(full, manifest), ofProject) is not (ArtifactTrustState.Project or ArtifactTrustState.Trusted))
                throw new UnauthorizedAccessException("The code of this artifact does not run: nobody trusted it.");
            var code = await CodeOfAsync(full, manifest, ofProject, cancellationToken).ConfigureAwait(false);
            found = code.PageHandlers.FirstOrDefault(candidate => candidate.Name == handler) ?? throw new KeyNotFoundException($"The code of the artifact has no handler `{handler}`.");
        }

        // Outside the lock: a handler may run for long, and may run an operation of its artifact.
        return await found.Handler(new ArtifactPageCall(full, Clone(manifest), input), cancellationToken).ConfigureAwait(false);
    }

    // Puts a file that was scanned in its place, when it still is the file that was scanned: its bytes are hashed
    // again while nobody else can write them, since a person may have taken a while to answer.
    private static async ValueTask PublishAsync(string staged, string output, string digest, bool replace, CancellationToken cancellationToken)
    {
        // The bytes that were scanned are read once more, and it is that very file, held open, that is copied: what
        // takes its name meanwhile is not what leaves.
        await using var stream = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var now = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        if (now != digest) throw new IOException("The file changed after it was scanned: nothing was written. Run it again.");

        // Only now is anything asked of where the file goes, and anything put there. A file that is there and is not to
        // be replaced is found before anything is copied beside it.
        if (Directory.Exists(output) || (!replace && File.Exists(output))) throw new IOException($"'{output}' exists: it is written to a new file.");
        // Copied beside its place, then put there, so that the place never holds half a file, and a file that was
        // there stays until the new one is whole.
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var arriving = output + ".arriving-" + Guid.NewGuid().ToString("N")[..8];
        // (Only a file this call made is taken away again: a name that was taken is somebody else's.)
        var made = false;
        try
        {
            stream.Position = 0;
            await using (var copy = new FileStream(arriving, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                made = true;
                await stream.CopyToAsync(copy, cancellationToken).ConfigureAwait(false);
            }

            // A file that is replaced may be open elsewhere (a viewer, a folder that is synchronized): replaced as
            // every file of CodeAlta that is written over is.
            if (replace) await StagedFileReplacement.MoveOverAsync(arriving, output).ConfigureAwait(false);
            else File.Move(arriving, output, overwrite: false);
            made = false;
        }
        finally
        {
            if (made)
            {
                try { File.Delete(arriving); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* The failure that brought here is the one that is told. */ }
            }
        }
    }

    // The place, in a folder of this computer that is the user's alone, where a file that is about to leave is written
    // and scanned: its destination, which may be a disk of another computer, gets nothing before the file may leave.
    private string NewStage(string output)
    {
        var folder = Path.Combine(_options.StagingRoot ?? Path.GetTempPath(), "codealta-artifact-leaving-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return Path.Combine(folder, Path.GetFileName(output));
    }

    // Scans the file an exporter wrote. A zip (a document of an office suite is one) is scanned file by file, as the
    // zip of an artifact is; anything else as text, piece by piece when it is large, so that no size leaves unread.
    private static async ValueTask<IReadOnlyList<ArtifactSecretFinding>> ScanExportAsync(string name, Stream stream, IReadOnlyCollection<string> known, CancellationToken cancellationToken)
    {
        const int Piece = 16 * 1024 * 1024;
        const int Overlap = 64 * 1024;
        if (stream.Length == 0) return [];
        // (A finding never shows a name that holds a secret, the name of the file that is written included.)
        if (ArtifactSecretScanner.ScanName(name, known).Count > 0) name = ArtifactSecretScanner.NamePath;
        stream.Position = 0;
        var start = new byte[2];
        if (await stream.ReadAtLeastAsync(start, 2, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) == 2 && start is [(byte)'P', (byte)'K'])
        {
            try
            {
                stream.Position = 0;
                return ArtifactSecretScanner.ScanArchive(stream, known);
            }
            catch (InvalidDataException)
            {
                // A zip that holds more than a scan reads is not read as text, where nothing would be found: it says
                // that it was not read. What only starts as a zip does is read as any other file.
                if (IsZip(stream)) return [new(name, 0, "scan-incomplete", "The file holds more than a scan reads: it may hold secrets.")];
            }
        }

        var findings = new List<ArtifactSecretFinding>();
        var buffer = new byte[(int)Math.Min(stream.Length, Piece)];
        // Each piece starts a little before the end of the one before: a secret across the two is whole in one of them.
        for (long offset = 0; offset < stream.Length; offset += buffer.Length - Overlap)
        {
            cancellationToken.ThrowIfCancellationRequested();
            stream.Position = offset;
            var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            findings.AddRange(ArtifactSecretScanner.Scan(name, buffer.AsSpan(0, read), known));
            if (offset + read >= stream.Length) break;
        }

        return [.. findings.DistinctBy(static finding => (finding.Rule, finding.Preview))];
    }

    private static bool IsZip(Stream stream)
    {
        try
        {
            stream.Position = 0;
            using var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true);
            return zip.Entries.Count >= 0;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    // The code of an artifact whose lock the caller holds. Judged on the files as they are now: what is handed to the
    // host is what was judged, with its hash.
    private async ValueTask<ArtifactCode> CodeOfAsync(string folder, ArtifactManifest manifest, bool ofProject, CancellationToken cancellationToken)
    {
        if (_options.Code is not { } host) return ArtifactCode.None;
        var subject = ArtifactTrust.Describe(folder, manifest);
        // Files under `plugin/` without the source that is built (the chrome of an editor alone) are no code to build.
        if (!subject.PluginFiles.Contains(ArtifactTrust.EntryOf(manifest), StringComparer.Ordinal))
        {
            host.Unload(folder);
            return ArtifactCode.None;
        }

        if (TrustOf(folder, subject, ofProject) is not (ArtifactTrustState.Project or ArtifactTrustState.Trusted))
        {
            // Not trusted, or no longer: nothing of it is built, and what ran stops.
            host.Unload(folder);
            return ArtifactCode.None;
        }

        return await host.LoadAsync(new ArtifactCodeRequest(folder, manifest, subject), cancellationToken).ConfigureAwait(false) ?? ArtifactCode.None;
    }

    /// <summary>
    /// Copies the libraries an artifact names (<c>capabilities.libraries</c>) from the set of the host into its
    /// <c>vendor/</c> folder, and locks each in its manifest: for a folder that is archived, or read where the set of
    /// CodeAlta is not. A library the artifact already carries is left as it is.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="cancellationToken">A token to cancel the copy.</param>
    /// <returns>The artifact, with what was copied, what it carried, and what is nowhere.</returns>
    /// <exception cref="InvalidOperationException">The artifact cannot be changed by this version.</exception>
    /// <exception cref="InvalidDataException">The set of the host is not the one it was built with.</exception>
    public async ValueTask<ArtifactVendorResult> VendorAsync(string folder, CancellationToken cancellationToken)
    {
        var full = FullPath(folder);
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        var artifact = Read(full);
        var manifest = artifact.Manifest is { IsWritable: true, Manifest: { } current } ? current : throw new InvalidOperationException(NotWritable(artifact));
        var declared = DeclaredLibraries(manifest);
        var carried = declared.Where(id => ArtifactLibraryFiles.IsCarried(full, id)).ToArray();
        var copied = declared.Except(carried, StringComparer.Ordinal).Where(id => _options.Libraries?.Libraries.ContainsKey(id) == true).ToArray();
        var missing = declared.Except(carried, StringComparer.Ordinal).Except(copied, StringComparer.Ordinal).ToArray();
        // Nothing to copy, and the manifest says what it carries: the artifact is left as it is.
        if (copied.Length == 0 && SameLocks(Locked(full, manifest), manifest)) return new(artifact, [], carried, missing);
        await ArtifactFolderChange.ApplyAsync(full, (copy, token) =>
        {
            CarryLibraries(copy, copied, token);
            WriteManifest(copy, manifest);
            RefuseIfChangedSince(full, artifact.Revision);
            return ValueTask.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);
        return new(Read(full), copied, carried, missing);
    }

    // The libraries a manifest names, once each.
    private static string[] DeclaredLibraries(ArtifactManifest? manifest)
        => [.. (manifest?.Capabilities?.Libraries ?? []).Where(ArtifactLibraryFiles.IsId).Distinct(StringComparer.Ordinal)];

    private static string LibraryMissing(string id, ArtifactManifest? manifest)
        => manifest?.Capabilities?.LibraryLock?.FirstOrDefault(entry => entry.Name == id) is { } locked
            ? $"The artifact names the library `{id}` (version {locked.Version}, SHA-256 {locked.Sha256}), which it does not carry and this CodeAlta does not have."
            : $"The artifact names the library `{id}`, which it does not carry and this CodeAlta does not have.";

    // Copies libraries of the set of the host into the `vendor/` of a folder. Each file is hashed as it is copied: what
    // an artifact carries is what the set says it holds.
    private void CarryLibraries(string folder, IReadOnlyList<string> libraries, CancellationToken cancellationToken)
    {
        foreach (var id in libraries)
        {
            var library = _options.Libraries!.Libraries[id];
            foreach (var (path, sha256) in library.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var to = ArtifactPath.Combine(ArtifactLibraryFiles.CarriedBy(folder, id), path);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                var bytes = File.ReadAllBytes(ArtifactPath.Combine(Path.Combine(_options.Libraries.Folder, id), path));
                if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) != sha256)
                    throw new InvalidDataException($"The library `{id}` of this CodeAlta is not the one it was built with: `{path}` changed.");
                File.WriteAllBytes(to, bytes);
            }
        }
    }

    // Adds to a copy of an artifact that leaves the libraries it names and does not carry: what is given to somebody
    // else shows the same where the set of CodeAlta is not, and on a later CodeAlta.
    private void CarryDeclaredLibraries(string copy, ArtifactManifest? manifest, CancellationToken cancellationToken)
    {
        var absent = DeclaredLibraries(manifest).Where(id => !ArtifactLibraryFiles.IsCarried(copy, id)).ToArray();
        if (absent.FirstOrDefault(id => _options.Libraries?.Libraries.ContainsKey(id) != true) is { } missing) throw new InvalidDataException(LibraryMissing(missing, manifest));
        CarryLibraries(copy, absent, cancellationToken);
        // The manifest that leaves says which bytes leave with it: the lock of the folder may name a version this host
        // does not have, or none at all.
        if (manifest is not null && Locked(copy, manifest) is var locked && !SameLocks(locked, manifest))
        {
            var content = ArtifactManifestFile.Write(locked with { SchemaVersion = ArtifactManifest.CurrentSchemaVersion });
            if (ArtifactManifestFile.Read(content).State != ArtifactManifestState.Current) throw new InvalidDataException("The manifest of the artifact that leaves would not read.");
            File.WriteAllBytes(Path.Combine(copy, ArtifactManifest.FileName), content);
        }
    }

    // Whether an artifact leaves as its folder is: it carries every library it names, and its manifest says which bytes.
    private bool LeavesAsItIs(string folder, ArtifactManifest? manifest)
        => manifest is null || (DeclaredLibraries(manifest).All(id => ArtifactLibraryFiles.IsCarried(folder, id)) && SameLocks(Locked(folder, manifest), manifest));

    // The manifest with the exact libraries its page loads: the copy the artifact carries, else the one that was locked
    // before, else the one of the host. A lock stays as it is while nothing says otherwise: a later CodeAlta, with a
    // later version of a library, does not rewrite what the page was written against.
    private ArtifactManifest Locked(string folder, ArtifactManifest manifest)
    {
        if (manifest.Capabilities is not { } capabilities) return manifest;
        var before = capabilities.LibraryLock ?? [];
        var locks = new List<ArtifactLibraryLock>();
        foreach (var id in DeclaredLibraries(manifest))
        {
            var was = before.FirstOrDefault(entry => entry.Name == id);
            var hosted = _options.Libraries?.Libraries.GetValueOrDefault(id);
            if (ArtifactLibraryFiles.ReadCarried(folder, id) is { } files)
            {
                var digest = ArtifactLibraryFiles.Digest(files);
                // A copy that is not the one of the host is known by its major version alone.
                locks.Add(was is { } same && same.Sha256 == digest
                    ? same
                    : new ArtifactLibraryLock { Name = id, Sha256 = digest, Version = hosted is { } own && own.Sha256 == digest ? own.Version : id[(id.LastIndexOf('@') + 1)..] });
            }
            else if ((was ?? (hosted is null ? null : new ArtifactLibraryLock { Name = id, Version = hosted.Version, Sha256 = hosted.Sha256 })) is { } kept)
            {
                locks.Add(kept);
            }
        }

        return locks.Count == 0 && before.Count == 0 ? manifest : manifest with { Capabilities = capabilities with { LibraryLock = locks.Count == 0 ? null : locks } };
    }

    private static bool SameLocks(ArtifactManifest one, ArtifactManifest other)
        => (one.Capabilities?.LibraryLock ?? []).Select(static entry => (entry.Name, entry.Version, entry.Sha256))
            .SequenceEqual((other.Capabilities?.LibraryLock ?? []).Select(static entry => (entry.Name, entry.Version, entry.Sha256)));

    /// <summary>
    /// Packs an artifact into a zip that can be given to somebody else. The zip is written beside its place, scanned for
    /// secrets, and put in its place only when none was found or a person let them leave: the bytes that were scanned are
    /// the bytes that leave. The zip carries the libraries the artifact names: those it does not carry itself are added
    /// from the set of the host, and the folder is left as it is.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="outputPath">The zip to write, whose name ends with <see cref="ArtifactArchive.FileSuffix"/> and which does not exist.</param>
    /// <param name="includeReview">Whether the review record travels with the artifact.</param>
    /// <param name="consent">What asks a person when secrets are found; null where no person can answer, and the answer is no.</param>
    /// <param name="cancellationToken">A token to cancel the work.</param>
    /// <returns>The zip that was written, or the secrets that kept it from being written.</returns>
    /// <exception cref="ArgumentException">The output is not such a zip, or is inside the artifact.</exception>
    /// <exception cref="IOException">The output exists, or cannot be written.</exception>
    /// <exception cref="InvalidDataException">The folder holds what an artifact does not, or names a library that is nowhere: nothing is written.</exception>
    public ValueTask<ArtifactPackResult> PackAsync(string folder, string outputPath, bool includeReview, ArtifactSecretConsent? consent, CancellationToken cancellationToken)
        => PackAsync(folder, outputPath, includeReview, consent, replace: false, cancellationToken);

    /// <summary>Packs an artifact as <see cref="PackAsync(string, string, bool, ArtifactSecretConsent?, CancellationToken)"/> does, into a file that may exist.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="outputPath">The zip to write, whose name ends with <see cref="ArtifactArchive.FileSuffix"/>.</param>
    /// <param name="includeReview">Whether the review record travels with the artifact.</param>
    /// <param name="consent">What asks a person when secrets are found; null where no person can answer, and the answer is no.</param>
    /// <param name="replace">Whether a file that is there is replaced, once the new one may leave: the person chose it in a dialog that asked. It stays as it is when nothing is written.</param>
    /// <param name="cancellationToken">A token to cancel the work.</param>
    /// <returns>The zip that was written, or the secrets that kept it from being written.</returns>
    /// <exception cref="ArgumentException">The output is not such a zip, or is inside the artifact.</exception>
    /// <exception cref="IOException">The output exists and is not replaced, or cannot be written.</exception>
    /// <exception cref="InvalidDataException">The folder holds what an artifact does not, or names a library that is nowhere: nothing is written.</exception>
    public async ValueTask<ArtifactPackResult> PackAsync(string folder, string outputPath, bool includeReview, ArtifactSecretConsent? consent, bool replace, CancellationToken cancellationToken)
    {
        var full = FullPath(folder);
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        var output = Path.GetFullPath(outputPath);
        if (!ArtifactName.TryFromZipFileName(Path.GetFileName(output), out _)) throw new ArgumentException($"The zip of an artifact is named `<name>{ArtifactArchive.FileSuffix}`, with a name of lower-case letters, digits and `-`.", nameof(outputPath));
        if (IsWithin(output, full)) throw new ArgumentException("The zip of an artifact is not written inside the artifact.", nameof(outputPath));
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        ArtifactFolderChange.Recover(full);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"The artifact folder '{folder}' does not exist.");
        // A name that holds a secret is asked of nothing before a person lets it leave, not even whether a file of
        // that name is there (a folder of another computer would be told the name): the file is then refused when it
        // is written, if one is there.
        // (The secrets are read once: the name and the bytes are looked at for the same ones.)
        var known = SecretsOfWhatLeaves();
        var inName = ArtifactSecretScanner.ScanName(Path.GetFileName(output), known);
        if (inName.Count == 0 && (Directory.Exists(output) || (!replace && File.Exists(output)))) throw new IOException($"'{outputPath}' exists: the zip of an artifact is written to a new file.");
        // (Prepared under a name that says nothing: the name of the file is given to its place alone.)
        var staged = NewStage("artifact" + ArtifactArchive.FileSuffix);
        try
        {
            // A manifest that does not read is refused by the pack, as it was.
            var manifest = ReadManifest(full) is { State: ArtifactManifestState.Current, Manifest: { } current } ? current : null;
            var (packed, scanned, digest) = await PackStagedAsync(full, manifest, staged, includeReview, known, cancellationToken).ConfigureAwait(false);
            // (The name of the zip leaves with it.)
            IReadOnlyList<ArtifactSecretFinding> findings = [.. scanned, .. inName];
            // Only a person lets a secret leave, and for these bytes and this place alone.
            if (findings.Count > 0 && (consent is null || !await consent(findings, digest, output, cancellationToken).ConfigureAwait(false)))
            {
                return new(null, packed.Files, packed.Bytes, findings);
            }

            await PublishAsync(staged, output, digest, replace, cancellationToken).ConfigureAwait(false);
            return new(output, packed.Files, packed.Bytes, findings);
        }
        finally
        {
            RemoveStaged(Path.GetDirectoryName(staged)!);
        }
    }

    // Packs an artifact into a staged zip and scans those bytes: what a pack and a push both do before anything leaves.
    // The zip carries the libraries the artifact names; the folder is left as it is.
    private async ValueTask<(ArtifactArchiveResult Packed, IReadOnlyList<ArtifactSecretFinding> Findings, string Digest)> PackStagedAsync(string full, ArtifactManifest? manifest, string staged,
        bool includeReview, IReadOnlyCollection<string> known, CancellationToken cancellationToken)
    {
        string? withLibraries = null;
        try
        {
            // An artifact that names libraries it does not carry, or lacks compiled generated outputs, is packed from a staged copy.
            var source = full;
            var packType = manifest?.Type is { } packTypeId
                ? GetTypes(null).FirstOrDefault(candidate => candidate.Contribution.Id == packTypeId)
                : null;
            var needsCompile = manifest is not null
                && packType is not null
                && manifest.TypeVersion == packType.Contribution.CurrentTypeVersion
                && manifest.Entry is { } entryPath
                && ArtifactPath.IsSafe(entryPath)
                && !File.Exists(ArtifactPath.Combine(full, entryPath));
            if (!LeavesAsItIs(full, manifest) || needsCompile)
            {
                // Beside the staged zip, in the folder that is the user's alone: these files are not scanned yet.
                source = withLibraries = Path.Combine(Path.GetDirectoryName(staged)!, "with-libraries");
                Directory.CreateDirectory(source);
                CopyContent(full, source, includeReview, cancellationToken);
                CarryDeclaredLibraries(source, manifest, cancellationToken);
                if (needsCompile)
                    await packType!.Contribution.Handler.EnsureGeneratedAsync(new ArtifactTypeContext(source, Clone(manifest!)), cancellationToken).ConfigureAwait(false);
            }

            await using var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            var packed = ArtifactArchive.Pack(source, stream, includeReview);
            if (!packed.Succeeded) throw new InvalidDataException(Reasons("The artifact cannot be packed", packed.Problems));
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            stream.Position = 0;
            var findings = ArtifactSecretScanner.ScanArchive(stream, known);
            stream.Position = 0;
            return (packed, findings, Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)));
        }
        finally
        {
            if (withLibraries is not null) RemoveStaged(withLibraries);
        }
    }

    /// <summary>Gets the formats an artifact of a project can be exported to.</summary>
    /// <param name="projectPath">The folder of the project; null for the formats every project uses.</param>
    /// <param name="typeId">The id of the type of the artifact; null for the formats of every type.</param>
    /// <returns>The formats, one per id: for an id two plugins bring, the first one, a format every project uses before one of the project.</returns>
    public IReadOnlyList<ArtifactExporterRegistration> GetExporters(string? projectPath, string? typeId = null)
    {
        var documentSource = typeId is not null
            ? GetTypes(projectPath).FirstOrDefault(candidate => candidate.Contribution.Id == typeId)?.Contribution.Handler as IArtifactDocumentSource
            : null;

        var exporters = new List<ArtifactExporterRegistration>();
        var indexById = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var rawExporter in _options.Exporters().OrderBy(static exporter => exporter.ProjectPath is null ? 0 : 1))
        {
            if (rawExporter.ProjectPath is not null && (projectPath is null || !IsWithin(projectPath, rawExporter.ProjectPath))) continue;
            if (!Offered(rawExporter.PluginId, rawExporter.ProjectPath)) continue;
            if (typeId is not null && rawExporter.Contribution.Types is { Count: > 0 } types && !types.Contains(typeId, StringComparer.Ordinal)) continue;

            // Bind generic shared document exporters (docx/pptx/pdf) before selecting the winning exporter per id so
            // a global generic exporter that declines this IArtifactDocumentSource never shadows a valid fallback
            // (for example a project-scoped exporter for the same format id).
            var exporter = rawExporter;
            if (documentSource is not null
                && exporter.Contribution.Types is null or { Count: 0 }
                && exporter.Contribution.BindDocumentSource is { } binder)
            {
                var bound = binder(documentSource);
                if (bound is null) continue;
                var orig = exporter.Contribution;
                exporter = exporter with
                {
                    Contribution = bound with
                    {
                        Id = orig.Id,
                        FileExtension = orig.FileExtension,
                        MediaType = orig.MediaType,
                        BindDocumentSource = null,
                    },
                };
            }

            if (!indexById.TryGetValue(exporter.Contribution.Id, out var existingIndex))
            {
                indexById[exporter.Contribution.Id] = exporters.Count;
                exporters.Add(exporter);
                continue;
            }
            // Preserve registration order (so built-in generic formats like `zip` stay in place) while letting a
            // type-specific exporter replace a generic (Types = []) exporter of the same scope and format id.
            var existing = exporters[existingIndex];
            var sameScope = (existing.ProjectPath is null) == (exporter.ProjectPath is null);
            var existingGeneric = existing.Contribution.Types is null or { Count: 0 };
            var candidateSpecific = typeId is not null && exporter.Contribution.Types is { Count: > 0 } specific && specific.Contains(typeId, StringComparer.Ordinal);
            if (sameScope && existingGeneric && candidateSpecific)
            {
                exporters[existingIndex] = exporter;
            }
        }

        return exporters;
    }

    /// <summary>
    /// Exports an artifact to a format, for the people who do not have CodeAlta. The exporter is given a copy of the
    /// artifact that holds what the export may hold (its review only when it travels); that copy and the file the
    /// exporter wrote are scanned for secrets, and the file is put in its place only when none was found, or when a
    /// person let them leave.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="format">The id of the format.</param>
    /// <param name="outputPath">The file to write, which has the extension of the format and does not exist.</param>
    /// <param name="includeReview">Whether the review record is part of the export.</param>
    /// <param name="exportOptions">The options of the export, as the format defines them; null for none.</param>
    /// <param name="consent">What asks a person when secrets are found; null where no person can answer, and the answer is no.</param>
    /// <param name="projectPath">The folder of the project of the artifact; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the export.</param>
    /// <returns>The file that was written and what the format lost, or the secrets that kept it from being written.</returns>
    /// <exception cref="ArgumentException">No such format takes this artifact, or the output is not a file of that format, or is inside the artifact.</exception>
    /// <exception cref="InvalidOperationException">The artifact cannot be read by this version.</exception>
    /// <exception cref="IOException">The output exists, or cannot be written.</exception>
    /// <exception cref="InvalidDataException">The folder holds what an artifact does not: nothing is written.</exception>
    public ValueTask<ArtifactExportResult> ExportAsync(string folder, string format, string outputPath, bool includeReview, JsonElement? exportOptions, ArtifactSecretConsent? consent,
        string? projectPath, CancellationToken cancellationToken)
        => ExportAsync(folder, format, outputPath, includeReview, exportOptions, consent, projectPath, replace: false, cancellationToken);

    /// <summary>Exports an artifact as <see cref="ExportAsync(string, string, string, bool, JsonElement?, ArtifactSecretConsent?, string?, CancellationToken)"/> does, to a file that may exist.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="format">The id of the format.</param>
    /// <param name="outputPath">The file to write, which has the extension of the format.</param>
    /// <param name="includeReview">Whether the review record is part of the export.</param>
    /// <param name="exportOptions">The options of the export, as the format defines them; null for none.</param>
    /// <param name="consent">What asks a person when secrets are found; null where no person can answer, and the answer is no.</param>
    /// <param name="projectPath">The folder of the project of the artifact; null for none.</param>
    /// <param name="replace">Whether a file that is there is replaced, once the new one may leave. It stays as it is when nothing is written.</param>
    /// <param name="cancellationToken">A token to cancel the export.</param>
    /// <returns>The file that was written and what the format lost, or the secrets that kept it from being written.</returns>
    /// <exception cref="ArgumentException">No such format takes this artifact, or the output is not a file of that format, or is inside the artifact.</exception>
    /// <exception cref="InvalidOperationException">The artifact cannot be read by this version.</exception>
    /// <exception cref="IOException">The output exists and is not replaced, or cannot be written.</exception>
    /// <exception cref="InvalidDataException">The folder holds what an artifact does not: nothing is written.</exception>
    public ValueTask<ArtifactExportResult> ExportAsync(string folder, string format, string outputPath, bool includeReview, JsonElement? exportOptions, ArtifactSecretConsent? consent,
        string? projectPath, bool replace, CancellationToken cancellationToken)
        => ExportAsync(folder, format, outputPath, includeReview, exportOptions, consent, projectPath, replace, expectedRevision: null, cancellationToken);

    /// <summary>Exports an artifact to a file, optionally refusing with <see cref="ArtifactConflictException"/> if the artifact's revision changed since <paramref name="expectedRevision"/>.</summary>
    public ValueTask<ArtifactExportResult> ExportAsync(string folder, string format, string outputPath, bool includeReview, JsonElement? exportOptions, ArtifactSecretConsent? consent,
        string? projectPath, bool replace, string? expectedRevision, CancellationToken cancellationToken)
        => ExportAsync(folder, format, outputPath, includeReview, exportOptions, consent, projectPath, replace, expectedRevision, onProgress: null, cancellationToken);

    /// <summary>Exports an artifact to a file with optional progress reporting and revision locking.</summary>
    public async ValueTask<ArtifactExportResult> ExportAsync(string folder, string format, string outputPath, bool includeReview, JsonElement? exportOptions, ArtifactSecretConsent? consent,
        string? projectPath, bool replace, string? expectedRevision, Action<ArtifactExportProgress>? onProgress, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(format);
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        var full = FullPath(folder);
        var output = Path.GetFullPath(outputPath);
        if (IsWithin(output, full)) throw new ArgumentException("The export of an artifact is not written inside the artifact.", nameof(outputPath));
        onProgress?.Invoke(new ArtifactExportProgress("Preparing export…"));
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        var artifact = Read(full, projectPath);
        if (expectedRevision is not null && !string.Equals(artifact.Revision, expectedRevision, StringComparison.Ordinal))
            throw new ArtifactConflictException(artifact.Revision);
        var manifest = artifact.Manifest is { IsWritable: true, Manifest: { } current } ? current : throw new InvalidOperationException(NotWritable(artifact));
        var exporter = GetExporters(projectPath, manifest.Type).FirstOrDefault(candidate => candidate.Contribution.Id == format)?.Contribution
            ?? throw new ArgumentException($"No format `{format}` is available here.", nameof(format));
        if (exporter.Types is { Count: > 0 } types && !types.Contains(manifest.Type, StringComparer.Ordinal))
            throw new ArgumentException($"The format `{format}` does not take an artifact of the type `{manifest.Type}`.", nameof(format));
        if (!output.EndsWith(exporter.FileExtension, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(output).Length == exporter.FileExtension.Length)
            throw new ArgumentException($"A file of the format `{format}` is named `<name>{exporter.FileExtension}`.", nameof(outputPath));
        // (A name that holds a secret is asked of nothing before a person lets it leave: see the pack.)
        var known = SecretsOfWhatLeaves();
        var inName = ArtifactSecretScanner.ScanName(Path.GetFileName(output), known);
        if (inName.Count == 0 && (Directory.Exists(output) || (!replace && File.Exists(output)))) throw new IOException($"'{outputPath}' exists: an export is written to a new file.");
        var copy = Path.Combine(Path.GetTempPath(), "codealta-artifact-export-" + Guid.NewGuid().ToString("N"));
        // (Prepared under a name that says nothing: an exporter is not given the name the file will have.)
        var staged = NewStage("export" + exporter.FileExtension);
        try
        {
            // What the exporter is given is what the export may hold, and nothing else of the artifact.
            Directory.CreateDirectory(copy);
            CopyContent(full, copy, includeReview, cancellationToken);
            CarryDeclaredLibraries(copy, manifest, cancellationToken);
            if (artifact.Type is { } exportType && manifest.TypeVersion == exportType.Contribution.CurrentTypeVersion)
                await exportType.Contribution.Handler.EnsureGeneratedAsync(new ArtifactTypeContext(copy, Clone(manifest)), cancellationToken).ConfigureAwait(false);
            onProgress?.Invoke(new ArtifactExportProgress("Scanning files for secrets…"));
            var findings = new List<ArtifactSecretFinding>();
            foreach (var file in ArtifactArchive.ListContent(copy, includeReview, []))
            {
                cancellationToken.ThrowIfCancellationRequested();
                findings.AddRange(ArtifactSecretScanner.ScanFile(file, await File.ReadAllBytesAsync(ArtifactPath.Combine(copy, file), cancellationToken).ConfigureAwait(false), known));
            }

            // Nobody to ask: what holds a secret, or is to be written under a name that is one, is not even handed to the exporter.
            if ((findings.Count > 0 || inName.Count > 0) && consent is null) return new(null, 0, [.. findings, .. inName], []);
            // (Asked only now: an exporter is code of a plugin, and sees nothing of what does not leave.)
            if (!exporter.Handler.CanExport(new ArtifactTypeContext(copy, Clone(manifest)))) throw new ArgumentException($"The format `{format}` cannot export this artifact.", nameof(format));

            IReadOnlyList<ArtifactProblem> losses;
            string digest;
            long bytes;
            onProgress?.Invoke(new ArtifactExportProgress($"Exporting {exporter.DisplayName}…"));
            await using (var stream = new FileStream(staged, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                losses = await exporter.Handler.ExportAsync(new ArtifactExportContext(copy, Clone(manifest)) { Options = exportOptions, IncludeReview = includeReview, ReportProgress = onProgress }, stream, cancellationToken)
                    .ConfigureAwait(false) ?? [];
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                bytes = stream.Length;
                onProgress?.Invoke(new ArtifactExportProgress("Finalizing export…"));
                // The file itself too: an exporter could have written a secret into it that the copy did not hold.
                findings.AddRange(await ScanExportAsync(Path.GetFileName(output), stream, known, cancellationToken).ConfigureAwait(false));
                // A format that keeps the files of the artifact (a zip) holds each secret once: it is told once.
                var told = new HashSet<(string, int, string)>();
                findings.RemoveAll(finding => !told.Add((finding.Path, finding.Line, finding.Rule)));
                // The name of the file that is written leaves with it, whatever the file holds: it is said apart.
                findings.AddRange(inName);
                stream.Position = 0;
                digest = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            }

            if (findings.Count > 0 && (consent is null || !await consent(findings, digest, output, cancellationToken).ConfigureAwait(false)))
            {
                return new(null, bytes, findings, losses);
            }

            await PublishAsync(staged, output, digest, replace, cancellationToken).ConfigureAwait(false);
            return new(output, bytes, findings, losses);
        }
        finally
        {
            RemoveStaged(Path.GetDirectoryName(staged)!);
            RemoveStaged(copy);
        }
    }

    /// <summary>
    /// Installs an artifact from its zip into a folder of its own: a copy that came from outside, which is shown as a
    /// page and whose code runs only once a person trusted it. Beside its files, the folder gets the note of where it
    /// came from (<see cref="ArtifactPath.SourceFileName"/>), which is no part of the artifact.
    /// </summary>
    /// <param name="zipPath">The zip of the artifact.</param>
    /// <param name="targetFolder">The folder to create.</param>
    /// <param name="cancellationToken">A token to cancel the work.</param>
    /// <returns>The installed artifact.</returns>
    /// <exception cref="FileNotFoundException">The zip does not exist.</exception>
    /// <exception cref="IOException">The target folder exists, or a file cannot be written.</exception>
    /// <exception cref="InvalidDataException">The zip is not one of an artifact, or holds what an artifact does not: nothing is left of it.</exception>
    public ValueTask<ArtifactSnapshot> InstallAsync(string zipPath, string targetFolder, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(zipPath);
        return InstallAsync(zipPath, targetFolder, new ArtifactSourceNote { Kind = "zip", File = Path.GetFileName(zipPath) }, cancellationToken);
    }

    // Installs a zip with the note of where it came from, which gets the hash of the zip and the time here.
    private async ValueTask<ArtifactSnapshot> InstallAsync(string zipPath, string targetFolder, ArtifactSourceNote note, CancellationToken cancellationToken)
    {
        var zip = Path.GetFullPath(zipPath);
        var target = FullPath(targetFolder);
        using var held = await _options.Locks.AcquireAsync(target, cancellationToken).ConfigureAwait(false);
        if (Directory.Exists(target) || File.Exists(target)) throw new IOException($"'{targetFolder}' exists: an artifact is unpacked into a new folder.");
        // The folders made for this installation: they go with it when it fails.
        var made = Path.GetDirectoryName(target)!;
        while (Path.GetDirectoryName(made) is { Length: > 0 } above && !Directory.Exists(above)) made = above;
        if (Directory.Exists(made)) made = null;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        // Unpacked, checked and given its note beside its place, and put there last: a zip that is refused, a check that
        // fails or an installation that is interrupted leaves no artifact at the place of one.
        var staging = Path.Combine(Path.GetDirectoryName(target)!, ".installing-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            string digest;
            await using (var stream = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                digest = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
                stream.Position = 0;
                ArtifactArchiveResult unpacked;
                try
                {
                    unpacked = ArtifactArchive.Unpack(stream, staging);
                }
                catch (InvalidDataException)
                {
                    throw new InvalidDataException($"'{zipPath}' is not the zip of an artifact.");
                }

                if (!unpacked.Succeeded) throw new InvalidDataException(Reasons("The zip is refused", unpacked.Problems));
            }

            var check = ArtifactCheck.Run(staging);
            if (!check.IsValid) throw new InvalidDataException(Reasons("What the zip holds is not an artifact", check.Problems));
            (note with { Sha256 = digest, InstalledAt = _options.Time.GetUtcNow() }).Write(staging);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(staging, target);
        }
        finally
        {
            RemoveCreated(staging, existed: false);
            // The folders made for this installation go when it failed, while they are empty: another installation may
            // have put its artifact in one of them meanwhile.
            if (made is not null && !Directory.Exists(target))
            {
                for (var folder = Path.GetDirectoryName(target); folder is not null && IsWithin(folder, made); folder = Path.GetDirectoryName(folder))
                {
                    try
                    {
                        if (!Directory.Exists(folder) || Directory.EnumerateFileSystemEntries(folder).Any()) break;
                        Directory.Delete(folder);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        break;
                    }
                }
            }
        }

        return Read(target);
    }

    /// <summary>Reads the comments of the review of an artifact, without changing anything.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <returns>What reading gave; no comment when the artifact has no review yet.</returns>
    /// <exception cref="IOException">The comments cannot be read.</exception>
    public ArtifactReviewReadResult ReadReview(string folder)
    {
        var full = FullPath(folder);
        return ArtifactReview.Load(ReviewFolder(full, ReadManifest(full).Manifest));
    }

    /// <summary>Removes the folder of an artifact, with everything in it.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="cancellationToken">A token to cancel the wait for the artifact.</param>
    /// <returns>A task that ends when the folder is gone.</returns>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="InvalidOperationException">The folder has no manifest: only the folder of an artifact is removed.</exception>
    /// <exception cref="IOException">A file cannot be removed.</exception>
    public async ValueTask DeleteAsync(string folder, CancellationToken cancellationToken)
    {
        var full = FullPath(folder);
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        ArtifactFolderChange.Recover(full);
        var directory = new DirectoryInfo(full);
        if (!directory.Exists) throw new DirectoryNotFoundException($"The artifact folder '{folder}' does not exist.");
        if (!File.Exists(Path.Combine(full, ArtifactManifest.FileName))) throw new InvalidOperationException($"'{folder}' has no `{ArtifactManifest.FileName}`: only the folder of an artifact is removed.");
        Remove(directory);
        _options.Code?.Unload(full);
        // The trust a person gave to that copy goes with it, and what an analysis said of it: another artifact in
        // this folder later is not that one.
        if (_options.Trust is { } trust)
        {
            try
            {
                await trust.ForgetAsync(full, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException)
            {
                // The record cannot be changed now: a trust is for one hash, and what is trusted is that code alone.
            }
        }

        // And where a store kept it is forgotten: nothing in the store changes.
        if (_options.Connections is { } connections)
        {
            try
            {
                await connections.UnbindAsync(full, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException)
            {
                // The record cannot be changed now: it is for one artifact, by its identity, and names no other.
            }
        }
    }

    // The folder of the review record: the one the manifest names, inside the artifact.
    private static string ReviewFolder(string folder, ArtifactManifest? manifest) => ArtifactPath.Combine(folder, manifest?.Review?.Path ?? "review");

    /// <summary>Gives the folder of the review of an artifact: where its comments are, and the files they name as attached.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <returns>The full path of the review folder, which may not exist yet.</returns>
    /// <exception cref="IOException">A link along the path leaves the folder of the artifact.</exception>
    public static string GetReviewFolder(string folder)
    {
        var full = FullPath(folder);
        return ReviewFolder(full, ReadManifest(full).Manifest);
    }

    // The artifact as one that can be changed, with the type that handles it.
    private static (ArtifactManifest Manifest, ArtifactTypeRegistration Type) Writable(ArtifactSnapshot artifact)
    {
        if (artifact.Manifest is not { IsWritable: true, Manifest: { } manifest }) throw new InvalidOperationException(NotWritable(artifact));
        var type = artifact.Type ?? throw new InvalidOperationException($"No running plugin brings the type `{manifest.Type}` of this artifact: it can be shown, not changed by an operation.");
        return manifest.TypeVersion == type.Contribution.CurrentTypeVersion
            ? (manifest, type)
            : throw new InvalidOperationException(manifest.TypeVersion > type.Contribution.CurrentTypeVersion
                ? $"The artifact was written by a newer version of the plugin of `{type.Contribution.Id}`: update the plugin to change it."
                : "The artifact is of an older version of its type: upgrade it first (`alta artifact upgrade`).");
    }

    private static string NotWritable(ArtifactSnapshot artifact) => artifact.Manifest.State switch
    {
        ArtifactManifestState.Newer => "The artifact was created by a newer CodeAlta: update CodeAlta to change it.",
        _ => Reasons("The manifest of the artifact is refused", artifact.Manifest.Problems.Count > 0 ? artifact.Manifest.Problems : [new("manifest.missing", $"The folder has no `{ArtifactManifest.FileName}`.")]),
    };

    // What a type gives back is the manifest of the same artifact: its identity, its type, the versions and host-managed input bindings are the host's.
    private static ArtifactManifest OwnedBy(ArtifactManifest own, ArtifactManifest given)
        => given with { SchemaVersion = own.SchemaVersion, Id = own.Id, Type = own.Type, TypeVersion = own.TypeVersion, Uses = own.Uses };

    private void WriteManifest(string folder, ArtifactManifest manifest)
    {
        var stamped = Locked(folder, manifest) with { Provenance = (manifest.Provenance ?? new ArtifactProvenance()) with { UpdatedAt = _options.Time.GetUtcNow() } };
        var content = ArtifactManifestFile.Write(stamped with { SchemaVersion = ArtifactManifest.CurrentSchemaVersion });
        // What is written is what a reader accepts: a manifest that would be refused is never put in the place of one that is not.
        var read = ArtifactManifestFile.Read(content);
        if (read.State != ArtifactManifestState.Current) throw new InvalidDataException(Reasons("The manifest is refused", read.Problems));
        SafeFile.WriteAllBytes(Path.Combine(folder, ArtifactManifest.FileName), content);
    }

    /// <summary>
    /// Asks the person at this computer to let found secrets leave with a file, in a way no agent answers
    /// (<see cref="IArtifactConfirmer"/>): the answer is for the bytes of this digest and for this destination.
    /// </summary>
    /// <param name="count">How many secrets were found.</param>
    /// <param name="digest">The SHA-256 of the bytes that would leave.</param>
    /// <param name="destination">The full path of the file they would be written to.</param>
    /// <param name="cancellationToken">A token to stop asking: the answer is then no.</param>
    /// <returns><see langword="true"/> when the person confirmed; false when they said no, or when nobody can be asked here.</returns>
    /// <exception cref="ArgumentException"><paramref name="digest"/> or <paramref name="destination"/> is empty.</exception>
    public async ValueTask<bool> ConfirmSecretsLeaveAsync(int count, string digest, string destination, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(digest);
        ArgumentException.ThrowIfNullOrEmpty(destination);
        if (_options.Confirmer is not { } confirmer) return false;
        var message = count == 1 ? $"Let the secret found in this artifact leave to \u201c{destination}\u201d?" : $"Let the {count} secrets found in this artifact leave to \u201c{destination}\u201d?";
        return await confirmer.ConfirmAsync(new ArtifactConfirmation(ArtifactConfirmation.Secrets, message, digest, destination), cancellationToken).ConfigureAwait(false)
            == ArtifactConfirmationResult.Confirmed;
    }

    /// <summary>Gets the secrets this computer knows, as their plain values: what is looked for in what an artifact keeps or lets leave.</summary>
    /// <returns>The secrets; none for a host that knows none.</returns>
    public IReadOnlyCollection<string> GetKnownSecrets() => _options.KnownSecrets?.Invoke() ?? [];

    // The secrets to look for in what is about to leave: all of them, or a failure.
    private IReadOnlyCollection<string> SecretsOfWhatLeaves() => (_options.SecretsOfWhatLeaves ?? _options.KnownSecrets)?.Invoke() ?? [];

    /// <summary>Reads the manifest of an artifact folder, and nothing else of it: what a list of artifacts shows of each.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <returns>What reading gave; a folder without a manifest has an invalid one, without a problem.</returns>
    /// <exception cref="IOException">The manifest cannot be read.</exception>
    public static ArtifactManifestReadResult ReadManifest(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var file = new FileInfo(Path.Combine(folder, ArtifactManifest.FileName));
        // A manifest that is a link is not followed: an artifact holds files.
        if (!file.Exists || file.LinkTarget is not null) return new(null, ArtifactManifestState.Invalid, []);
        return file.Length > ArtifactManifest.MaximumBytes
            ? new(null, ArtifactManifestState.Invalid, [new("manifest.size", $"The manifest is larger than {ArtifactManifest.MaximumBytes / 1024} KiB.")])
            : ArtifactManifestFile.Read(SafeFile.ReadAllBytes(file.FullName) ?? []);
    }

    // A copy a type may change without changing the one the host holds.
    private static ArtifactManifest Clone(ArtifactManifest manifest)
        => ArtifactManifestFile.Read(ArtifactManifestFile.Write(manifest with { SchemaVersion = ArtifactManifest.CurrentSchemaVersion }), ArtifactManifestMigrator.Default).Manifest ?? manifest;

    // The icon of a type is the icon of its artifacts when it is the name of an icon: a file of the plugin is not a file of the artifact.
    private static string? IconName(string? icon) => icon is not null && !icon.Contains('/') && !icon.Contains('.') ? icon : null;

    /// <summary>Relative path of the automatically captured preview thumbnail of an artifact.</summary>
    public const string AutoBannerPath = "card/banner.jpg";

    /// <summary>
    /// Gets a stamp of what the page of an artifact shows: the names, the sizes and the dates of everything its folder
    /// holds, without its review. It reads no file: it says that something changed, not what, and costs little enough
    /// to be asked again and again while a page is shown.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <returns>The stamp.</returns>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="IOException">The folder cannot be listed.</exception>
    public static string GetStamp(string folder)
    {
        var full = FullPath(folder);
        return TreeStamp(full, Path.Combine(full, ArtifactArchive.ReviewFolderOf(full)), Path.Combine(full, "card", "banner.jpg"));
    }

    // Everything a folder holds, as its names, sizes and dates tell it: every file and folder, the ones a pack leaves
    // out and the links too, but what is in the folder that is left out. It says that something changed, not what.
    // A link is an entry, never a folder to walk: it leads where the stamp has nothing to say. A folder that holds
    // more than an artifact ever does is walked that far, and the stamp says there is more.
    private static string TreeStamp(string folder, string? without = null, string? withoutAutoBanner = null)
    {
        const int MaximumEntries = 20_000;
        var autoBannerDir = withoutAutoBanner is null ? null : Path.GetDirectoryName(withoutAutoBanner);
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var count = 0;
        Walk(new DirectoryInfo(folder));
        return Convert.ToHexStringLower(hash.GetHashAndReset());

        // A poll can fall between the write and the atomic rename, including the first time card/ is created.
        bool IsPreview(FileSystemInfo entry)
        {
            if (entry is not FileInfo file) return false;
            if (string.Equals(file.FullName, withoutAutoBanner, PathComparison)) return true;
            const string Prefix = ".banner-";
            return file.Name.Length == Prefix.Length + 32 + 4 && file.Name.StartsWith(Prefix, StringComparison.Ordinal)
                && file.Name.EndsWith(".tmp", StringComparison.Ordinal)
                && Guid.TryParseExact(file.Name.AsSpan(Prefix.Length, 32), "N", out _)
                && string.Equals(file.DirectoryName, autoBannerDir, PathComparison);
        }

        void Walk(DirectoryInfo directory)
        {
            foreach (var entry in directory.EnumerateFileSystemInfos().OrderBy(static entry => entry.Name, StringComparer.Ordinal))
            {
                if (without is not null && string.Equals(entry.FullName, without, StringComparison.Ordinal)) continue;
                if (withoutAutoBanner is not null)
                {
                    if (IsPreview(entry)) continue;
                    // Saving the automatic preview into a newly created card/ folder should not trigger a viewer reload.
                    if (entry is DirectoryInfo cardDir && autoBannerDir is not null
                        && string.Equals(cardDir.FullName, autoBannerDir, PathComparison)
                        && cardDir.LinkTarget is null && !cardDir.Attributes.HasFlag(FileAttributes.ReparsePoint)
                        && cardDir.EnumerateFileSystemInfos().All(IsPreview))
                    {
                        continue;
                    }
                }
                if (++count > MaximumEntries)
                {
                    hash.AppendData("more\n"u8);
                    return;
                }

                // Directory mtimes update lazily in NTFS parent indices and also move when excluded entries change; every walked child is hashed itself.
                var size = entry is FileInfo file ? file.Length : -1;
                var ticks = entry is FileInfo ? entry.LastWriteTimeUtc.Ticks : 0;
                var line = $"{Path.GetRelativePath(folder, entry.FullName)}|{size}|{ticks}|{entry.LinkTarget}\n";
                hash.AppendData(System.Text.Encoding.UTF8.GetBytes(line));
                if (entry is DirectoryInfo below && below.LinkTarget is null && !below.Attributes.HasFlag(FileAttributes.ReparsePoint)) Walk(below);
                if (count > MaximumEntries) return;
            }
        }
    }

    // The copy that takes the place of an artifact was made from the artifact as it was read: a file somebody saved in
    // the artifact meanwhile, with an editor or from another CodeAlta, would be lost with the folder it is in.
    private static void RefuseIfChangedSince(string folder, string revision)
    {
        var current = ArtifactArchive.ContentHash(folder, includeReview: true);
        if (current != revision) throw new ArtifactConflictException(current);
    }

    // The locks of two artifacts, taken in one order whichever is copied or moved to the other. The order is the one
    // the locks tell two paths apart by: two spellings of one pair of folders never wait for each other.
    private async ValueTask<IDisposable> AcquireBothAsync(string one, string other, CancellationToken cancellationToken)
    {
        var first = string.Compare(one, other, PathComparison) < 0 ? one : other;
        var heldFirst = await _options.Locks.AcquireAsync(first, cancellationToken).ConfigureAwait(false);
        try
        {
            var heldSecond = await _options.Locks.AcquireAsync(ReferenceEquals(first, one) ? other : one, cancellationToken).ConfigureAwait(false);
            return new Held(heldSecond, heldFirst);
        }
        catch
        {
            heldFirst.Dispose();
            throw;
        }
    }

    private sealed class Held(IDisposable inner, IDisposable outer) : IDisposable
    {
        public void Dispose()
        {
            inner.Dispose();
            outer.Dispose();
        }
    }

    // Copies a folder whole: every file and every folder, the empty ones too. A link is not followed, and not copied.
    private static void CopyTree(DirectoryInfo source, string target, CancellationToken cancellationToken)
    {
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException($"'{entry.Name}' is a link: an artifact holds files.");
            var to = Path.Combine(target, entry.Name);
            if (entry is DirectoryInfo directory)
            {
                Directory.CreateDirectory(to);
                CopyTree(directory, to, cancellationToken);
            }
            else
            {
                File.Copy(entry.FullName, to);
            }
        }
    }

    // Copies the files of an artifact into an empty folder: what a pack of it would take, and nothing else.
    private static void CopyContent(string source, string target, bool includeReview, CancellationToken cancellationToken)
    {
        var problems = new List<ArtifactProblem>();
        var files = ArtifactArchive.ListContent(source, includeReview, problems);
        if (problems.Count > 0) throw new InvalidDataException(Reasons("The artifact holds what an artifact does not", problems));
        // What an artifact may hold is checked before it is copied, not after: a folder that is no artifact by its size
        // is not copied whole to be refused.
        var limits = ArtifactArchiveLimits.Default;
        if (files.Count > limits.MaximumEntries) throw new InvalidDataException($"An artifact holds at most {limits.MaximumEntries} files; this one has {files.Count}.");
        long total = 0;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var from = ArtifactPath.Combine(source, file);
            total += new FileInfo(from).Length;
            if (total > limits.MaximumTotalBytes) throw new InvalidDataException($"An artifact holds at most {limits.MaximumTotalBytes / (1024 * 1024)} MiB.");
            var to = ArtifactPath.Combine(target, file);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to);
            // A copy that is read-only could not be removed afterwards, where the system keeps such a file.
            File.SetAttributes(to, FileAttributes.Normal);
        }
    }

    // Removes a copy made for an artifact that leaves. What cannot be removed stays in the temporary folder of the
    // system: it never changes what became of the artifact, which is already decided.
    private static void RemoveStaged(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    // Nothing is left of an artifact that was not created: the folder goes when it was made here, its content otherwise.
    private static void RemoveCreated(string folder, bool existed)
    {
        if (existed) foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos()) Remove(entry);
        else if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    private static void Remove(FileSystemInfo entry)
    {
        if (entry is DirectoryInfo directory && directory.LinkTarget is null) directory.Delete(recursive: true);
        else entry.Delete();
    }

    private static string FullPath(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    }

    private static StringComparison PathComparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static bool IsWithin(string path, string root)
    {
        var full = FullPath(path);
        var parent = FullPath(root);
        return full.Equals(parent, PathComparison) || full.StartsWith(parent + Path.DirectorySeparatorChar, PathComparison);
    }

    private static string Reasons(string what, IReadOnlyList<ArtifactProblem> problems)
        => what + ": " + string.Join(" ", problems.Take(5).Select(static problem => problem.Path is null ? problem.Message : $"{problem.Path}: {problem.Message}"));
}
