using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Artifacts;

/// <summary>A store of artifacts and the plugin that brings it.</summary>
/// <param name="Contribution">The store.</param>
/// <param name="PluginId">The id of its plugin; <c>builtin</c> for a store of the application itself.</param>
public sealed record ArtifactStoreRegistration(ArtifactStoreContribution Contribution, string PluginId)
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

    /// <summary>Gets the place of the store a new artifact goes to; null to write the artifact where the store keeps it already, or at the place the store gives a new one by default.</summary>
    public string? LocationId { get; init; }

    /// <summary>Gets the revision the caller last read in the store; null for the one this computer last wrote or read there.</summary>
    public string? BaseRevision { get; init; }

    /// <summary>Gets whether the review record travels with the artifact.</summary>
    public bool IncludeReview { get; init; }
}

/// <summary>What writing an artifact in a store gave.</summary>
/// <param name="Store">The store.</param>
/// <param name="Item">The artifact as the store keeps it now; null when nothing was written.</param>
/// <param name="Conflict">Whether the store has a revision the caller has not seen (see <see cref="ArtifactStoreWriteResult"/>).</param>
/// <param name="CurrentRevision">That revision.</param>
/// <param name="Findings">The secrets that were found: they kept the artifact from being written unless a person let them leave.</param>
/// <param name="Files">The number of files of the zip.</param>
/// <param name="Bytes">The bytes its files hold together.</param>
public sealed record ArtifactPushResult(ArtifactStoreRegistration Store, ArtifactStoreItem? Item, bool Conflict, string? CurrentRevision, IReadOnlyList<ArtifactSecretFinding> Findings, int Files, long Bytes);

public sealed partial class ArtifactService
{
    /// <summary>The id of the plugin of a store the application itself brings.</summary>
    public const string BuiltInStorePlugin = "builtin";

    // The most bytes the zip of an artifact holds: what its files may hold together, and what a zip adds around them.
    private static readonly long MaximumZipBytes = ArtifactArchiveLimits.Default.MaximumTotalBytes + (16L * 1024 * 1024);

    private ArtifactStoreRegistration[]? _diskStores;

    /// <summary>Gets the stores of artifacts: the two of this computer, then those the running plugins bring.</summary>
    /// <returns>The stores, each id once.</returns>
    public IReadOnlyList<ArtifactStoreRegistration> GetStores()
    {
        var stores = new List<ArtifactStoreRegistration>(DiskStores());
        foreach (var store in _options.Stores())
        {
            if (!stores.Exists(existing => string.Equals(existing.Id, store.Id, StringComparison.Ordinal))) stores.Add(store);
        }

        return stores;
    }

    /// <summary>Finds a store by its id.</summary>
    /// <param name="id">The id of the store.</param>
    /// <returns>The store.</returns>
    /// <exception cref="ArgumentException">There is no such store.</exception>
    public ArtifactStoreRegistration GetStore(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return GetStores().FirstOrDefault(store => string.Equals(store.Id, id, StringComparison.Ordinal))
            ?? throw new ArgumentException($"There is no store of artifacts `{id}`: `alta artifact stores` lists them.", nameof(id));
    }

    /// <summary>Connects a place of a store: a folder of this computer its caller names, or what the user chooses in the store's own way.</summary>
    /// <param name="storeId">The id of the store.</param>
    /// <param name="location">The place its caller names; null to let the user choose in the store's own way.</param>
    /// <param name="cancellationToken">A token to cancel the connection.</param>
    /// <returns>The place that was connected, or <see langword="null"/> when the user chose none.</returns>
    /// <exception cref="ArgumentException">There is no such store, or it takes no such place.</exception>
    public async ValueTask<ArtifactStoreLocation?> ConnectStoreAsync(string storeId, string? location, CancellationToken cancellationToken)
    {
        var store = GetStore(storeId);
        var connected = await store.Contribution.Handler.ConnectAsync(location, cancellationToken).ConfigureAwait(false);
        // A store of this computer names a folder: the record of it is kept here. A store of a plugin keeps its own.
        if (connected is not null && store.PluginId == BuiltInStorePlugin && _options.Connections is { } connections)
            await connections.AddLocationAsync(store.Id, connected, cancellationToken).ConfigureAwait(false);
        return connected;
    }

    /// <summary>Forgets a connected place of a store. Nothing in the store is removed.</summary>
    /// <param name="storeId">The id of the store.</param>
    /// <param name="locationId">The id of the place.</param>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    /// <returns>A task that ends when the place is forgotten.</returns>
    /// <exception cref="ArgumentException">There is no such store.</exception>
    public async ValueTask DisconnectStoreAsync(string storeId, string locationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(locationId);
        var store = GetStore(storeId);
        if (store.PluginId == BuiltInStorePlugin && _options.Connections is { } connections) await connections.RemoveLocationAsync(store.Id, locationId, cancellationToken).ConfigureAwait(false);
        else await store.Contribution.Handler.DisconnectAsync(locationId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gets where a store keeps an artifact: what a copy that came from a store says of itself, else what this computer recorded when it pushed the artifact.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <returns>The place, or <see langword="null"/> for an artifact that is in no store.</returns>
    public ArtifactStoreBinding? GetStoreBinding(string folder)
    {
        var full = FullPath(folder);
        if (ArtifactSourceNote.Read(full) is { Kind: "store", Store.Length: > 0, Reference.Length: > 0 } note) return new(note.Store, note.Reference, note.Revision);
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
    /// <exception cref="ArgumentException">No store is named for an artifact that is in none, or there is no such store.</exception>
    /// <exception cref="InvalidDataException">The folder holds what an artifact does not: nothing is written.</exception>
    /// <exception cref="IOException">The store could not be written.</exception>
    public async ValueTask<ArtifactPushResult> PushAsync(ArtifactPushRequest request, ArtifactSecretConsent? consent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var full = FullPath(request.Folder);
        using var held = await _options.Locks.AcquireAsync(full, cancellationToken).ConfigureAwait(false);
        ArtifactFolderChange.Recover(full);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"The artifact folder '{request.Folder}' does not exist.");
        var manifest = ReadManifest(full) is { State: ArtifactManifestState.Current, Manifest: { } current } ? current : null;
        var binding = GetStoreBinding(full);
        var store = GetStore(request.Store ?? binding?.Store ?? throw new ArgumentException("The artifact is in no store yet: name the store to write it in (--store).", nameof(request)));
        // The artifact stays where the store keeps it, unless its caller names another store or another place of it.
        var kept = binding is not null && binding.Store == store.Id && request.LocationId is null ? binding : null;
        var folderName = Path.GetFileName(full);
        var name = ArtifactName.IsValid(folderName) ? folderName : ArtifactName.FromTitle(manifest?.Card?.Title ?? folderName);
        var staged = NewStage(ArtifactName.ToZipFileName(name));
        try
        {
            var (packed, findings, digest) = await PackStagedAsync(full, manifest, staged, request.IncludeReview, cancellationToken).ConfigureAwait(false);
            var destination = $"{store.Contribution.DisplayName} ({kept?.Reference ?? request.LocationId ?? "a new artifact"})";
            // Only a person lets a secret leave, and for these bytes and this place alone.
            if (findings.Count > 0 && (consent is null || !await consent(findings, digest, destination, cancellationToken).ConfigureAwait(false)))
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
                written = await store.Contribution.Handler.WriteAsync(new ArtifactStoreWrite
                {
                    Reference = kept?.Reference,
                    LocationId = kept is null ? request.LocationId : null,
                    Name = kept is null ? name : null,
                    ExpectedRevision = kept is null ? null : request.BaseRevision ?? kept.Revision,
                    ArtifactId = manifest?.Id,
                    Type = manifest?.Type,
                    Title = manifest?.Card?.Title,
                }, zip, cancellationToken).ConfigureAwait(false);
            }

            // What the store keeps now is remembered, also when someone else wrote too: this copy is the revision it wrote.
            if (written.Item is { } item) await BindAsync(full, manifest?.Id, new(store.Id, item.Reference, item.Revision), CancellationToken.None).ConfigureAwait(false);
            return new(store, written.Item, written.Conflict, written.CurrentRevision, findings, packed.Files, packed.Bytes);
        }
        finally
        {
            RemoveStaged(Path.GetDirectoryName(staged)!);
        }
    }

    /// <summary>
    /// Reads an artifact from a store and installs it in a folder of its own, as <see cref="InstallAsync(string, string, CancellationToken)"/>
    /// installs a zip: a copy that came from outside, whose note says which store it came from and which revision it is.
    /// </summary>
    /// <param name="storeId">The id of the store.</param>
    /// <param name="reference">The artifact, as the store names it.</param>
    /// <param name="revision">The revision to read; null for the current one.</param>
    /// <param name="targetFolder">The folder to create.</param>
    /// <param name="cancellationToken">A token to cancel the work.</param>
    /// <returns>The installed artifact.</returns>
    /// <exception cref="ArgumentException">There is no such store.</exception>
    /// <exception cref="FileNotFoundException">The store has no such artifact, or no such revision of it.</exception>
    /// <exception cref="IOException">The target folder exists, the store could not be read, or what it gave is larger than an artifact.</exception>
    /// <exception cref="InvalidDataException">What the store has there is not an artifact: nothing is left of it.</exception>
    public async ValueTask<ArtifactSnapshot> PullAsync(string storeId, string reference, string? revision, string targetFolder, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        var store = GetStore(storeId);
        var staged = NewStage("pulled" + ArtifactArchive.FileSuffix);
        try
        {
            ArtifactStoreItem item;
            await using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var bounded = new BoundedWriteStream(file, MaximumZipBytes))
            {
                item = await store.Contribution.Handler.ReadAsync(reference, revision, bounded, cancellationToken).ConfigureAwait(false);
            }

            return await InstallAsync(staged, targetFolder, new ArtifactSourceNote { Kind = "store", Store = store.Id, Reference = item.Reference, Revision = item.Revision ?? revision }, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            RemoveStaged(Path.GetDirectoryName(staged)!);
        }
    }

    /// <summary>Lists the revisions the store of an artifact keeps of it, the latest first.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="limit">The most revisions to give.</param>
    /// <param name="cancellationToken">A token to cancel the listing.</param>
    /// <returns>The store, where it keeps the artifact, and the revisions; no store for an artifact that is in none.</returns>
    public async ValueTask<(ArtifactStoreRegistration? Store, ArtifactStoreBinding? Binding, IReadOnlyList<ArtifactStoreRevision> Revisions)> ListRevisionsAsync(string folder, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        if (GetStoreBinding(folder) is not { } binding) return (null, null, []);
        var store = GetStore(binding.Store);
        return (store, binding, await store.Contribution.Handler.ListRevisionsAsync(binding.Reference, limit, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Gives the address at which a person who has access to an artifact in its store opens it there. It changes no access.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="revision">The revision the address leads to; null for the artifact as it is.</param>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    /// <returns>The store, where it keeps the artifact, and the address; no store for an artifact that is in none, no address for a store that has none.</returns>
    public async ValueTask<(ArtifactStoreRegistration? Store, ArtifactStoreBinding? Binding, Uri? Link)> GetLinkAsync(string folder, string? revision, CancellationToken cancellationToken)
    {
        if (GetStoreBinding(folder) is not { } binding) return (null, null, null);
        var store = GetStore(binding.Store);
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

    // Remembers where a store keeps an artifact: in the note of a copy that came from a store, else in the record of this computer.
    private async ValueTask BindAsync(string folder, string? artifactId, ArtifactStoreBinding binding, CancellationToken cancellationToken)
    {
        if (ArtifactSourceNote.Read(folder) is { Kind: "store" } note)
        {
            (note with { Store = binding.Store, Reference = binding.Reference, Revision = binding.Revision }).Write(folder);
            return;
        }

        if (_options.Connections is { } connections) await connections.BindAsync(folder, artifactId, binding, cancellationToken).ConfigureAwait(false);
    }

    // A stream that takes no more than a number of bytes: what a store gives for an artifact is no larger than one.
    private sealed class BoundedWriteStream(Stream inner, long limit) : Stream
    {
        private long _written;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _written;

        public override long Position { get => _written; set => throw new NotSupportedException(); }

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
            if (_written + count > limit) throw new IOException($"What the store gave is larger than an artifact ({limit / (1024 * 1024)} MiB): it is not read.");
            _written += count;
        }
    }
}
