using CodeAlta.Core.IO;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Artifacts;

/// <summary>A store of artifacts and the plugin that brings it.</summary>
/// <param name="Contribution">The store.</param>
/// <param name="PluginId">The id of its plugin; <c>builtin</c> for a store of the application itself.</param>
/// <param name="ProjectPath">The folder of the project whose plugin brings the store, which only the artifacts of that project use; null for a store every project uses.</param>
public sealed record ArtifactStoreRegistration(ArtifactStoreContribution Contribution, string PluginId, string? ProjectPath = null)
{
    /// <summary>Gets the id of the store.</summary>
    public string Id => Contribution.Id;
}

/// <summary>What to write of an artifact in a store.</summary>
public sealed record ArtifactPushRequest
{
    /// <summary>Gets the folder of the artifact.</summary>
    public required string Folder { get; init; }

    /// <summary>Gets the id of the store; null for the store the artifact is kept in already.</summary>
    public string? Store { get; init; }

    /// <summary>
    /// Gets a place of the store. Null writes the artifact where the store keeps it already, or, for an artifact the store
    /// has not, at the place the store gives a new one by default. The place the store keeps the artifact in names that
    /// same artifact; any other place makes a new artifact there.
    /// </summary>
    public string? LocationId { get; init; }

    /// <summary>Gets the revision the caller last read in the store, for an artifact the store keeps already; null for the one this computer last wrote or read there.</summary>
    public string? BaseRevision { get; init; }

    /// <summary>Gets the folder of the project the artifact is of, which says which stores of the plugins of a project it may use; null for none.</summary>
    public string? ProjectPath { get; init; }

    /// <summary>Gets whether the review record travels with the artifact.</summary>
    public bool IncludeReview { get; init; }

    /// <summary>
    /// Gets what whoever chose where the artifact goes was shown: the store, its account and where it keeps the
    /// artifact. Nothing is written once one of them is another. Null from a caller that chose nothing from a list: the
    /// push then writes for the account the store is under when it looks at what leaves.
    /// </summary>
    public ArtifactPushExpectation? Expected { get; init; }
}

/// <summary>What a store was when a person chose it for an artifact (<see cref="ArtifactPushRequest.Expected"/>).</summary>
public sealed record ArtifactPushExpectation
{
    /// <summary>Gets the plugin that brought the store: two plugins may bring a store of one id.</summary>
    public required string PluginId { get; init; }

    /// <summary>Gets the folder of the project the store is of; null for a store every project uses.</summary>
    public string? ProjectPath { get; init; }

    /// <summary>Gets what named the sign-in of the store (<see cref="ArtifactStoreStatus.AccountKey"/>); null for a store that names none.</summary>
    public string? AccountKey { get; init; }

    /// <summary>Gets the account the store showed (<see cref="ArtifactStoreStatus.Account"/>); null for a store that showed none.</summary>
    public string? Account { get; init; }

    /// <summary>
    /// Gets what the store named the artifact by where it was chosen to go: the artifact a push writes a new revision
    /// of. Null for a place the store kept no artifact of this one in: a push makes a new artifact there.
    /// </summary>
    public string? Reference { get; init; }
}

/// <summary>What a person chose for a push is no longer what it was (<see cref="ArtifactPushRequest.Expected"/>): nothing was written, and they choose again.</summary>
public sealed class ArtifactPushChangedException : IOException
{
    /// <summary>Creates the failure.</summary>
    /// <param name="message">What changed, in a sentence a person can act on.</param>
    public ArtifactPushChangedException(string message)
        : base(message)
    {
    }
}

/// <summary>What writing an artifact in a store gave.</summary>
/// <param name="Store">The store.</param>
/// <param name="Item">The artifact as the store keeps it now; null when nothing was written.</param>
/// <param name="Conflict">Whether the store has a revision the caller has not seen (see <see cref="ArtifactStoreWriteResult"/>).</param>
/// <param name="CurrentRevision">That revision.</param>
/// <param name="Findings">The secrets that were found: they kept the artifact from being written unless a person let them leave.</param>
/// <param name="Files">The number of files of the zip.</param>
/// <param name="Bytes">The bytes its files hold together.</param>
public sealed record ArtifactPushResult(ArtifactStoreRegistration Store, ArtifactStoreItem? Item, bool Conflict, string? CurrentRevision, IReadOnlyList<ArtifactSecretFinding> Findings, int Files, long Bytes)
{
    /// <summary>
    /// Gets why this computer could not record where the store keeps the artifact, although the store wrote it; null when
    /// it is recorded. The next push then names the store again, and would make a second artifact there.
    /// </summary>
    public string? BindingProblem { get; init; }
}

/// <summary>What reading an artifact from a store and installing it gave.</summary>
/// <param name="Artifact">The installed copy.</param>
/// <param name="Item">The artifact as the store gave it.</param>
/// <param name="BindingProblem">Why this computer could not record where the store keeps the artifact; null when it is recorded.</param>
public sealed record ArtifactPullResult(ArtifactSnapshot Artifact, ArtifactStoreItem Item, string? BindingProblem);

public sealed partial class ArtifactService
{
    /// <summary>The id of the plugin of a store the application itself brings.</summary>
    public const string BuiltInStorePlugin = "builtin";

    // The most bytes the zip of an artifact holds: what its files may hold together, and what a zip adds around them.
    private static readonly long MaximumZipBytes = ArtifactArchiveLimits.Default.MaximumTotalBytes + (16L * 1024 * 1024);

    private ArtifactStoreRegistration[]? _diskStores;

    /// <summary>Gets the stores every project uses: the two of this computer, then those the running plugins bring.</summary>
    /// <returns>The stores, each id once.</returns>
    public IReadOnlyList<ArtifactStoreRegistration> GetStores() => GetStores(null);

    /// <summary>Gets the stores an artifact of a project may be kept in: those every project uses, then those of the plugins of that project.</summary>
    /// <param name="projectPath">The folder of the project; null for the stores every project uses.</param>
    /// <returns>The stores, each id once: for an id two plugins bring, the first one, a store every project uses before a store of the project.</returns>
    public IReadOnlyList<ArtifactStoreRegistration> GetStores(string? projectPath)
    {
        var stores = new List<ArtifactStoreRegistration>(DiskStores());
        foreach (var store in _options.Stores().OrderBy(static store => store.ProjectPath is null ? 0 : 1))
        {
            if (store.ProjectPath is not null && (projectPath is null || !IsWithin(projectPath, store.ProjectPath))) continue;
            if (!Offered(store.PluginId, store.ProjectPath)) continue;
            if (!stores.Exists(existing => string.Equals(existing.Id, store.Id, StringComparison.Ordinal))) stores.Add(store);
        }

        return stores;
    }

    /// <summary>Finds a store by its id.</summary>
    /// <param name="id">The id of the store.</param>
    /// <param name="projectPath">The folder of the project whose artifact uses it; null for the stores every project uses.</param>
    /// <returns>The store.</returns>
    /// <exception cref="ArgumentException">There is no such store for that project.</exception>
    public ArtifactStoreRegistration GetStore(string id, string? projectPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return GetStores(projectPath).FirstOrDefault(store => string.Equals(store.Id, id, StringComparison.Ordinal))
            ?? throw new ArgumentException($"There is no store of artifacts `{id}`: `alta artifact stores` lists them.", nameof(id));
    }

    /// <summary>Connects a place of a store: a folder of this computer its caller names, or what the user chooses in the store's own way.</summary>
    /// <param name="storeId">The id of the store.</param>
    /// <param name="location">The place its caller names; null to let the user choose in the store's own way.</param>
    /// <param name="projectPath">The folder of the project of whoever asks, which says which stores of a project's plugins there are; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the connection.</param>
    /// <returns>The place that was connected, or <see langword="null"/> when the user chose none.</returns>
    /// <exception cref="ArgumentException">There is no such store, or it takes no such place.</exception>
    public async ValueTask<ArtifactStoreLocation?> ConnectStoreAsync(string storeId, string? location, string? projectPath, CancellationToken cancellationToken)
    {
        var store = GetStore(storeId, projectPath);
        var connected = await store.Contribution.Handler.ConnectAsync(location, cancellationToken).ConfigureAwait(false);
        // A store of this computer names a folder: the record of it is kept here. A store of a plugin keeps its own.
        if (connected is not null && store.PluginId == BuiltInStorePlugin && _options.Connections is { } connections)
            await connections.AddLocationAsync(store.Id, connected, cancellationToken).ConfigureAwait(false);
        return connected;
    }

    /// <summary>Forgets a connected place of a store. Nothing in the store is removed.</summary>
    /// <param name="storeId">The id of the store.</param>
    /// <param name="locationId">The id of the place.</param>
    /// <param name="projectPath">The folder of the project of whoever asks; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    /// <returns>A task that ends when the place is forgotten.</returns>
    /// <exception cref="ArgumentException">There is no such store.</exception>
    public async ValueTask DisconnectStoreAsync(string storeId, string locationId, string? projectPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(locationId);
        var store = GetStore(storeId, projectPath);
        if (store.PluginId != BuiltInStorePlugin || _options.Connections is not { } connections)
        {
            await store.Contribution.Handler.DisconnectAsync(locationId, cancellationToken).ConfigureAwait(false);
            return;
        }

        // The place as it was recorded, when it is given so: a folder that became a link since is still the place that
        // was connected, not the one its link leads to now. Else the folder a path names.
        var recorded = connections.LocationsOf(store.Id).Any(location => string.Equals(location.Id, locationId, StringComparison.Ordinal));
        await connections.RemoveLocationAsync(store.Id, recorded ? locationId : DiskLocation(locationId), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Signs the user out of a store on this computer. Nothing in the store is removed.</summary>
    /// <param name="storeId">The id of the store.</param>
    /// <param name="projectPath">The folder of the project of whoever asks; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    /// <returns>A task that ends when the user is signed out.</returns>
    /// <exception cref="ArgumentException">There is no such store.</exception>
    public ValueTask SignOutStoreAsync(string storeId, string? projectPath, CancellationToken cancellationToken)
        => GetStore(storeId, projectPath).Contribution.Handler.SignOutAsync(cancellationToken);

    /// <summary>
    /// Lets the user give a store one artifact that is already there, in the store's own way: what a store that reaches
    /// only what it was given cannot list.
    /// </summary>
    /// <param name="storeId">The id of the store.</param>
    /// <param name="projectPath">The folder of the project of whoever asks; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the choice.</param>
    /// <returns>The store and the artifact the user chose; no artifact when the user chose none, or for a store that lists what it holds.</returns>
    /// <exception cref="ArgumentException">There is no such store.</exception>
    public async ValueTask<(ArtifactStoreRegistration Store, ArtifactStoreItem? Item)> PickFromStoreAsync(string storeId, string? projectPath, CancellationToken cancellationToken)
    {
        var store = GetStore(storeId, projectPath);
        return (store, await store.Contribution.Handler.PickAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Gets where a store keeps an artifact, as this computer recorded it for its user when it pushed or pulled the
    /// artifact. Nothing the folder holds says it: a file of a folder decides no place a push writes.
    /// </summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <returns>The place, or <see langword="null"/> for an artifact that is in no store.</returns>
    public ArtifactStoreBinding? GetStoreBinding(string folder)
    {
        var full = FullPath(folder);
        return _options.Connections?.BindingOf(full, ReadManifest(full).Manifest?.Id);
    }

    /// <summary>
    /// Writes an artifact in a store: packed and scanned for secrets as <see cref="PackAsync(string, string, bool, ArtifactSecretConsent?, CancellationToken)"/>
    /// does, then given to the store, which refuses it when it has a revision its caller has not seen. An artifact that is
    /// in the store already is written over itself; any other is a new artifact there.
    /// </summary>
    /// <param name="request">What to write, and where.</param>
    /// <param name="consent">What asks a person when secrets are found; null where no person can answer, and the answer is no.</param>
    /// <param name="cancellationToken">A token to cancel the work.</param>
    /// <returns>What the store keeps now, the conflict that kept it from being written, or the secrets that did.</returns>
    /// <exception cref="ArgumentException">No store is named for an artifact that is in none, there is no such store, a revision is given for an artifact the store has not, or the place is the artifact itself.</exception>
    /// <exception cref="InvalidOperationException">This computer cannot record where the store keeps the artifact: nothing is written.</exception>
    /// <exception cref="InvalidDataException">The folder holds what an artifact does not: nothing is written.</exception>
    /// <exception cref="ArtifactStoreAccountChangedException">The store is under another sign-in than the one the artifact is written for: nothing is written.</exception>
    /// <exception cref="ArtifactPushChangedException">The store, or where it keeps the artifact, is no longer what its caller was shown: nothing is written.</exception>
    /// <exception cref="UnauthorizedAccessException">Nobody is signed in to the store, or it refuses the write.</exception>
    /// <exception cref="IOException">The store could not be written.</exception>
    public async ValueTask<ArtifactPushResult> PushAsync(ArtifactPushRequest request, ArtifactSecretConsent? consent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var full = FullPath(request.Folder);
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        ArtifactFolderChange.Recover(full);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"The artifact folder '{request.Folder}' does not exist.");
        var read = ReadManifest(full);
        // A manifest that does not read is refused by the pack, as it was; its identity is the one a record of it has.
        var manifest = read is { State: ArtifactManifestState.Current, Manifest: { } current } ? current : null;
        var binding = _options.Connections?.BindingOf(full, read.Manifest?.Id);
        var store = GetStore(request.Store ?? binding?.Store ?? throw new ArgumentException("The artifact is in no store yet: name the store to write it in (--store).", nameof(request)), request.ProjectPath);
        var disk = store.PluginId == BuiltInStorePlugin;
        var location = request.LocationId is { } named && disk ? DiskLocation(named) : request.LocationId;
        // The artifact stays where the store keeps it, unless its caller names another store or another place of it.
        var kept = binding is not null && binding.Store == store.Id && (location is null || string.Equals(location, binding.LocationId, StringComparison.Ordinal)) ? binding : null;
        // What a person chose is what is written: the store of the plugin that showed it (another plugin may bring a
        // store of the same id by now), and the artifact the store kept where they chose, or none: a new revision of
        // that one, or a new artifact, and never one for the other. Looked at here, with the artifact held: nothing
        // changes where it is kept from now on.
        if (request.Expected is { } chosen)
        {
            if (!string.Equals(store.PluginId, chosen.PluginId, StringComparison.Ordinal) || !string.Equals(store.ProjectPath, chosen.ProjectPath, StringComparison.Ordinal))
                throw new ArtifactPushChangedException($"{store.Contribution.DisplayName} is no longer the store that was chosen: nothing was written. Choose again.");
            if (!string.Equals(kept?.Reference, chosen.Reference, StringComparison.Ordinal))
                throw new ArtifactPushChangedException($"{store.Contribution.DisplayName} no longer keeps the artifact where it did when the place was chosen: nothing was written. Choose again.");
        }

        if (kept is null && request.BaseRevision is not null)
            throw new ArgumentException("The store does not keep the artifact in that place yet: a revision to start from (--base-revision) is for an artifact it keeps already.", nameof(request));
        var folderName = Path.GetFileName(full);
        var name = ArtifactName.IsValid(folderName) ? folderName : ArtifactName.FromTitle(manifest?.Card?.Title ?? folderName);
        // A store of this computer writes a folder or a file: never the artifact itself, nor anything inside it.
        if (disk && (kept?.Reference ?? (location is null ? null : Path.Combine(location, name))) is { } destination && IsWithin(PhysicalPath.Canonical(destination), PhysicalPath.Canonical(full)))
            throw new ArgumentException("An artifact is not written onto itself, nor inside itself: name another folder.", nameof(request));
        // What cannot be recorded afterwards is found out before anything leaves.
        _options.Connections?.EnsureWritable();
        // The sign-in the store is under when what leaves is looked at is the one it is written for: a person who is
        // asked may take minutes to answer, and somebody may sign in as another account meanwhile.
        var status = await ReadyStatusAsync(store, cancellationToken).ConfigureAwait(false);
        // (A store names its sign-in by a key, by the account it shows, or by neither: what there is must stay.)
        var account = request.Expected is { } expected ? (Key: expected.AccountKey, Name: expected.Account) : (Key: status.AccountKey, Name: status.Account);
        ThrowIfAnotherAccount(store, status, account);
        // (Prepared under a name that says nothing: a store reads no name from the file it is given.)
        var staged = NewStage("artifact" + ArtifactArchive.FileSuffix);
        try
        {
            var secrets = SecretsOfWhatLeaves();
            var (packed, scanned, digest) = await PackStagedAsync(full, manifest, staged, request.IncludeReview, secrets, cancellationToken).ConfigureAwait(false);
            // What the store is told beside the zip leaves too, as it is told: the name of a new artifact, which is
            // no file of the zip, and the title, the type and the identity, which the zip holds as JSON writes them
            // (an escape there can hide from the scan of the zip what the store is then given in clear). A name, a
            // type and an identity are looked at for the secrets this computer knows: an ordinary name has the shape
            // of a key (`sk-telecom-q4-revenue-report`). A title is free text, and is looked at as a text is.
            // What has the shape of a credential in the manifest was found there by the scan of the zip unless an
            // escape hid it: it is not said twice. (A finding of a secret this computer knows shows its length and no
            // more: two that look the same may be two secrets, so each is said, as is what is in no file of the zip.)
            var inManifest = scanned.Where(static found => found.Path == ArtifactManifest.FileName).ToArray();
            IReadOnlyList<ArtifactSecretFinding> told =
            [
                .. ArtifactSecretScanner.ScanName(string.Join('\n', manifest?.Type, manifest?.Id), secrets),
                .. ArtifactSecretScanner.Scan(ArtifactSecretScanner.NamePath, System.Text.Encoding.UTF8.GetBytes(manifest?.Card?.Title ?? string.Empty), secrets),
            ];
            IReadOnlyList<ArtifactSecretFinding> findings =
            [
                .. scanned,
                .. kept is null ? ArtifactSecretScanner.ScanName(name, secrets) : [],
                .. told.Where(finding => finding.Rule == "known-secret" || !inManifest.Any(found => found.Rule == finding.Rule && found.Preview == finding.Preview)),
            ];
            // (The account is named as the store shows it now, when it is the one the artifact is written for.)
            var signedInAs = status.Account is { Length: > 0 } shown ? $", {shown}" : string.Empty;
            var destinationName = $"{store.Contribution.DisplayName}{signedInAs} ({kept?.Reference ?? location ?? "a new artifact"})";
            // Only a person lets a secret leave, and for these bytes and this place alone.
            if (findings.Count > 0 && (consent is null || !await consent(findings, digest, destinationName, cancellationToken).ConfigureAwait(false)))
            {
                return new(store, null, false, null, findings, packed.Files, packed.Bytes);
            }

            ArtifactStoreWriteResult written;
            await using (var zip = new FileStream(staged, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                // The bytes that leave are the bytes that were scanned: a person may have taken a while to answer.
                var now = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(zip, cancellationToken).ConfigureAwait(false));
                if (now != digest) throw new IOException("The zip changed after it was scanned: nothing was written. Run it again.");
                zip.Position = 0;
                // A store that names its sign-in by a key holds its own write to it. One that somebody is signed in
                // to and that gives no key cannot (it shows an account, or not even that): it is looked at once more,
                // now that nobody and nothing is waited for, and this is the last look.
                if (account.Key is null && (account.Name is not null || status.SignedIn))
                    ThrowIfAnotherAccount(store, await ReadyStatusAsync(store, cancellationToken).ConfigureAwait(false), account);
                written = await store.Contribution.Handler.WriteAsync(new ArtifactStoreWrite
                {
                    Reference = kept?.Reference,
                    // The place its caller names, also for an artifact the store keeps: the store says when the artifact is no longer there.
                    LocationId = location,
                    Name = kept is null ? name : null,
                    ExpectedRevision = kept is null ? null : request.BaseRevision ?? kept.Revision,
                    ArtifactId = manifest?.Id,
                    Type = manifest?.Type,
                    Title = manifest?.Card?.Title,
                    AccountKey = account.Key,
                }, zip, cancellationToken).ConfigureAwait(false);
            }

            // What the store keeps now is remembered, also when someone else wrote too: this copy is the revision it
            // wrote. Its place is the one the store says, also when it says none: an artifact somebody moved out of the
            // connected places is not remembered where it was.
            var problem = written.Item is { } item
                ? await BindAsync(full, read.Manifest?.Id, new(store.Id, item.Reference, item.Revision) { LocationId = item.LocationId }).ConfigureAwait(false)
                : null;
            return new(store, written.Item, written.Conflict, written.CurrentRevision, findings, packed.Files, packed.Bytes) { BindingProblem = problem };
        }
        finally
        {
            RemoveStaged(Path.GetDirectoryName(staged)!);
        }
    }

    // What a store is now, when it can be written: one nobody is signed in to is refused before anything is prepared
    // for it, and is not written by whoever signs in while a person is asked.
    private static async ValueTask<ArtifactStoreStatus> ReadyStatusAsync(ArtifactStoreRegistration store, CancellationToken cancellationToken)
    {
        var status = await store.Contribution.Handler.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (status.Ready) return status;
        var why = status.Message is { Length: > 0 } said ? said : $"{store.Contribution.DisplayName} is not ready: connect it first.";
        // (Somebody is signed in and the store cannot be used all the same: it is not a refusal of who asks.)
        throw status.SignedIn || status.Account is { Length: > 0 } ? new IOException(why) : new UnauthorizedAccessException(why);
    }

    private static void ThrowIfAnotherAccount(ArtifactStoreRegistration store, ArtifactStoreStatus status, (string? Key, string? Name) account)
    {
        // By its key when the store gives one: the name an account is shown by may change. Else by that name.
        if (!string.Equals(status.AccountKey, account.Key, StringComparison.Ordinal) || (account.Key is null && !string.Equals(status.Account, account.Name, StringComparison.Ordinal)))
            throw new ArtifactStoreAccountChangedException($"{store.Contribution.DisplayName} is no longer signed in as it was: nothing was written. Choose again.");
    }

    /// <summary>
    /// Reads an artifact from a store and installs it in a folder of its own, as <see cref="InstallAsync(string, string, CancellationToken)"/>
    /// installs a zip: a copy that came from outside, whose note says which store it came from and which revision it is.
    /// </summary>
    /// <param name="storeId">The id of the store.</param>
    /// <param name="reference">The artifact, as the store names it.</param>
    /// <param name="revision">The revision to read; null for the current one.</param>
    /// <param name="installedRoot">The folder the copies from outside are installed in: the copy is a folder of it.</param>
    /// <param name="name">The name of that folder; null for the name the store gives the artifact.</param>
    /// <param name="projectPath">The folder of the project the copy is installed for, which says which stores of a project's plugins there are; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the work.</param>
    /// <returns>The installed artifact, as the store gave it.</returns>
    /// <exception cref="ArgumentException">There is no such store, or the store names the artifact by what is no name of a folder.</exception>
    /// <exception cref="FileNotFoundException">The store has no such artifact, or no such revision of it.</exception>
    /// <exception cref="IOException">A copy of that name is installed already, the store could not be read, or what it gave is larger than an artifact.</exception>
    /// <exception cref="InvalidDataException">What the store gave is not the artifact that was asked for, or no artifact: nothing is left of it.</exception>
    public async ValueTask<ArtifactPullResult> PullAsync(string storeId, string reference, string? revision, string installedRoot, string? name, string? projectPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        var store = GetStore(storeId, projectPath);
        var staged = NewStage("pulled" + ArtifactArchive.FileSuffix);
        try
        {
            ArtifactStoreItem item;
            await using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var bounded = new BoundedWriteStream(file, MaximumZipBytes))
            {
                item = await store.Contribution.Handler.ReadAsync(reference, revision, bounded, cancellationToken).ConfigureAwait(false);
            }

            if (revision is not null && item.Revision is { } given && given != revision) throw new InvalidDataException($"The store gave the revision `{given}` of the artifact, not `{revision}`: nothing was installed.");
            name ??= item.Name;
            if (!ArtifactName.IsValid(name)) throw new ArgumentException($"The store names the artifact `{name}`, which is no name to install it under: give one (--name).", nameof(name));
            var target = Path.Combine(FullPath(installedRoot), name);
            var artifact = await InstallAsync(staged, target, new ArtifactSourceNote { Kind = "store", Store = store.Id, Reference = item.Reference, Revision = item.Revision ?? revision }, cancellationToken)
                .ConfigureAwait(false);
            var id = artifact.Manifest.Manifest?.Id;
            // What a store says of an artifact beside its zip is what a writer said: the zip is what the artifact is.
            if (item.ArtifactId is { } announced && !string.Equals(announced, id, StringComparison.Ordinal))
            {
                RemoveCreated(target, existed: false);
                throw new InvalidDataException("The store announces another artifact than the one its zip holds: nothing was installed.");
            }

            var problem = await BindAsync(target, id, new(store.Id, item.Reference, item.Revision ?? revision) { LocationId = item.LocationId }).ConfigureAwait(false);
            return new(artifact, item, problem);
        }
        finally
        {
            RemoveStaged(Path.GetDirectoryName(staged)!);
        }
    }

    /// <summary>Lists the revisions the store of an artifact keeps of it, the latest first.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="limit">The most revisions to give.</param>
    /// <param name="projectPath">The folder of the project whose stores are looked in; null for the stores every project uses.</param>
    /// <param name="ofProject">
    /// Whether the folder is one of a project, which the user trusts as a whole: not a copy that came from outside, a
    /// folder reached through a link, or a folder somebody merely named. Git is run only there, since it reads the
    /// settings of the repository it is run in.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the listing.</param>
    /// <returns>
    /// The store, where it keeps the artifact, and the revisions. An artifact that is in no store has no store here;
    /// when it is of a project, its revisions are the commits of git that changed its folder, if any.
    /// </returns>
    public async ValueTask<(ArtifactStoreRegistration? Store, ArtifactStoreBinding? Binding, IReadOnlyList<ArtifactStoreRevision> Revisions)> ListRevisionsAsync(string folder, int limit, string? projectPath,
        bool ofProject, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if (GetStoreBinding(folder) is not { } binding)
            return (null, null, ofProject ? await ArtifactGitHistory.ListAsync(Path.GetFullPath(folder), limit, cancellationToken).ConfigureAwait(false) : []);
        var store = GetStore(binding.Store, projectPath);
        return (store, binding, await store.Contribution.Handler.ListRevisionsAsync(binding.Reference, limit, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Gives the address at which a person who has access to an artifact in its store opens it there. It changes no access.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="revision">The revision the address leads to; null for the artifact as it is.</param>
    /// <param name="projectPath">The folder of the project the artifact is of; null for none.</param>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    /// <returns>The store, where it keeps the artifact, and the address; no store for an artifact that is in none, no address for a store that has none.</returns>
    public async ValueTask<(ArtifactStoreRegistration? Store, ArtifactStoreBinding? Binding, Uri? Link)> GetLinkAsync(string folder, string? revision, string? projectPath, CancellationToken cancellationToken)
    {
        if (GetStoreBinding(folder) is not { } binding) return (null, null, null);
        var store = GetStore(binding.Store, projectPath);
        return (store, binding, await store.Contribution.Handler.GetLinkAsync(binding.Reference, revision, cancellationToken).ConfigureAwait(false));
    }

    // The two stores of this computer, whose folders are the ones the user connected.
    private ArtifactStoreRegistration[] DiskStores()
    {
        if (_diskStores is { } made) return made;
        IReadOnlyList<ArtifactStoreLocation> Of(string store) => _options.Connections?.LocationsOf(store) ?? [];
        return _diskStores =
        [
            new(new ArtifactStoreContribution
            {
                Id = FolderArtifactStore.StoreId,
                DisplayName = "Folder",
                Description = "Artifacts kept as folders in a folder of this computer the user connected.",
                Handler = new FolderArtifactStore(() => Of(FolderArtifactStore.StoreId), _options.Locks),
            }, BuiltInStorePlugin),
            new(new ArtifactStoreContribution
            {
                Id = ZipArtifactStore.StoreId,
                DisplayName = "Zip files",
                Description = $"Artifacts kept as `<name>{ArtifactArchive.FileSuffix}` files in a folder of this computer the user connected, such as one a drive keeps in sync.",
                Handler = new ZipArtifactStore(() => Of(ZipArtifactStore.StoreId), _options.Locks),
            }, BuiltInStorePlugin),
        ];
    }

    // The place of a store of this computer, as the store names it: a folder by its one spelling.
    private static string DiskLocation(string location) => PhysicalPath.Canonical(Path.GetFullPath(location));

    // Records where a store keeps an artifact, for the user of this computer. The store wrote already: a record that
    // cannot be made is said, not thrown, so that what the store keeps is still told.
    private async ValueTask<string?> BindAsync(string folder, string? artifactId, ArtifactStoreBinding binding)
    {
        if (_options.Connections is not { } connections) return null;
        try
        {
            await connections.BindAsync(folder, artifactId, binding, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
        {
            return exception.Message;
        }
    }

    // A stream that takes no more than a number of bytes: what a store gives for an artifact is no larger than one.
    private sealed class BoundedWriteStream(Stream inner, long limit) : Stream
    {
        private long _written;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => Interlocked.Read(ref _written);

        public override long Position { get => Length; set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Take(buffer.Length);
            inner.Write(buffer);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Take(buffer.Length);
            return inner.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        private void Take(int count)
        {
            if (Interlocked.Add(ref _written, count) > limit) throw new IOException($"What the store gave is larger than an artifact ({limit / (1024 * 1024)} MiB): it is not read.");
        }
    }
}
