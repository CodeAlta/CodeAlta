using CodeAlta.Artifacts;

namespace CodeAlta.Plugins.Abstractions;

/// <summary>
/// A store of artifacts a plugin brings: a place where people keep their files and where an artifact can be kept, read
/// back and found again, such as a drive. CodeAlta has no place of its own: an artifact lives where people work.
/// </summary>
/// <remarks>
/// Return it from <see cref="PluginBase.GetArtifactStores"/>. Every store keeps an artifact in its zip form
/// (<see cref="ArtifactArchive"/>); the host packs it, scans it for secrets and asks the user what has to be asked
/// before it gives the zip to the store.
/// </remarks>
public sealed record ArtifactStoreContribution
{
    /// <summary>
    /// Gets the id of the store, written as the id of a type is: a plain id for a store of the application
    /// (<c>google-drive</c>), the id of its plugin before a dot for any other (<c>acme.drive</c>).
    /// </summary>
    public required string Id { get; init; }

    /// <summary>Gets the name of the store, such as <c>Google Drive</c>.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Gets what the store is, in a sentence; null for none.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the icon of the store, given as the icon of a canvas is (<see cref="PluginCanvasContribution.Icon"/>); null for a neutral one.</summary>
    public string? Icon { get; init; }

    /// <summary>Gets what reads and writes the artifacts of the store.</summary>
    public required IArtifactStore Handler { get; init; }

    /// <summary>Gets a message that says why the contribution is not valid, or <see langword="null"/> when it is.</summary>
    /// <returns>The reason, in a sentence.</returns>
    public string? Validate()
    {
        if (!ArtifactManifest.IsTypeId(Id)) return "has an id that is not lowercase letters, digits and hyphens, with one dot after the id of its plugin, such as acme.drive";
        if (ArtifactTypeContribution.NameProblem(DisplayName) is { } problem) return problem;
        return Handler is null ? "has no handler" : null;
    }
}

/// <summary>
/// What a store of artifacts does. A store reaches only what its user gave it: the artifacts CodeAlta put there, and the
/// places the user connected. It never lists or reads anything else, also when its account could.
/// </summary>
/// <remarks>
/// <para>
/// The streams are the host's: a store reads or writes them and does not close them. A token cancels a read or a write
/// until the store has it committed: a write that the store accepted is not undone by a cancellation that comes after,
/// and its result is given. A failure of the store (no network, no access, a quota) is an <see cref="IOException"/> or
/// an <see cref="UnauthorizedAccessException"/>, with a message a person can act on.
/// </para>
/// <para>
/// A member added to this interface later comes with what it does by default, so that a plugin written before it still
/// compiles.
/// </para>
/// </remarks>
public interface IArtifactStore
{
    /// <summary>Says whether the store can be used now, for whom, and which places of it are connected.</summary>
    /// <param name="cancellationToken">A token to cancel the reading.</param>
    /// <returns>The state of the store.</returns>
    ValueTask<ArtifactStoreStatus> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>Lists the artifacts of a connected place.</summary>
    /// <param name="locationId">The id of the place (<see cref="ArtifactStoreLocation.Id"/>); null for every connected place.</param>
    /// <param name="cancellationToken">A token to cancel the listing.</param>
    /// <returns>The artifacts.</returns>
    ValueTask<IReadOnlyList<ArtifactStoreItem>> ListAsync(string? locationId, CancellationToken cancellationToken);

    /// <summary>Reads the zip of an artifact.</summary>
    /// <param name="reference">The artifact, as the store names it (<see cref="ArtifactStoreItem.Reference"/>).</param>
    /// <param name="revision">The revision to read; null for the current one.</param>
    /// <param name="output">The stream the zip is written to. The host gives one that takes no more than an artifact may hold.</param>
    /// <param name="cancellationToken">A token to cancel the reading.</param>
    /// <returns>The artifact as it was read, with the revision that was read.</returns>
    /// <exception cref="FileNotFoundException">The store has no such artifact, or no such revision of it.</exception>
    /// <exception cref="InvalidDataException">What the store has there is not an artifact.</exception>
    ValueTask<ArtifactStoreItem> ReadAsync(string reference, string? revision, Stream output, CancellationToken cancellationToken);

    /// <summary>
    /// Writes the zip of an artifact: a new artifact (<see cref="ArtifactStoreWrite.Reference"/> is null), or a new revision
    /// of one in its place. What someone else saved meanwhile is never lost: a store that can refuse and write in one
    /// step refuses; one that cannot writes, finds out afterwards, keeps both revisions and says so
    /// (<see cref="ArtifactStoreWriteResult"/>). A store that tells no revision cannot do either, and says so in what it is.
    /// </summary>
    /// <param name="write">Where to write, and the revision the caller last read.</param>
    /// <param name="zip">The zip, which can be read and sought.</param>
    /// <param name="cancellationToken">A token to cancel the writing.</param>
    /// <returns>The artifact as it is now, or the conflict that kept it from being written.</returns>
    ValueTask<ArtifactStoreWriteResult> WriteAsync(ArtifactStoreWrite write, Stream zip, CancellationToken cancellationToken);

    /// <summary>Lists the revisions of an artifact the store keeps, the latest first.</summary>
    /// <param name="reference">The artifact, as the store names it.</param>
    /// <param name="limit">The most revisions to give.</param>
    /// <param name="cancellationToken">A token to cancel the listing.</param>
    /// <returns>The revisions; empty for a store that keeps none.</returns>
    ValueTask<IReadOnlyList<ArtifactStoreRevision>> ListRevisionsAsync(string reference, int limit, CancellationToken cancellationToken) => new([]);

    /// <summary>Gives the address at which a person who has access to the artifact in the store opens it there. It changes no access.</summary>
    /// <param name="reference">The artifact, as the store names it.</param>
    /// <param name="revision">The revision the address leads to; null for the artifact as it is.</param>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    /// <returns>The address, or <see langword="null"/> for a store that has none.</returns>
    ValueTask<Uri?> GetLinkAsync(string reference, string? revision, CancellationToken cancellationToken) => new((Uri?)null);

    /// <summary>Asks the store to keep a revision for as long as the artifact, where a store forgets old revisions by itself.</summary>
    /// <param name="reference">The artifact, as the store names it.</param>
    /// <param name="revision">The revision to keep.</param>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    /// <returns>Whether the revision is kept; false for a store that keeps every revision, or none.</returns>
    ValueTask<bool> PinRevisionAsync(string reference, string revision, CancellationToken cancellationToken) => new(false);

    /// <summary>
    /// Lets the user give the store one artifact that is already there, in the store's own way: a store that reaches only
    /// what its user gave it cannot list what it was not given. It is started by a person and answered by a person.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the choice.</param>
    /// <returns>The artifact the user chose, or <see langword="null"/> when the user chose none, or for a store that lists what it holds.</returns>
    ValueTask<ArtifactStoreItem?> PickAsync(CancellationToken cancellationToken) => new((ArtifactStoreItem?)null);

    /// <summary>Signs the user out of the store and forgets what the sign-in gave. Nothing in the store is removed.</summary>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    /// <returns>A task that ends when the user is signed out.</returns>
    ValueTask SignOutAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>
    /// Connects a place of the store: signs the user in when needed and lets the user choose the place, in the store's
    /// own way. It is started by a person and answered by a person.
    /// </summary>
    /// <param name="location">The place its caller names, as the store takes one (a path, an address); null to let the user choose in the store's own way.</param>
    /// <param name="cancellationToken">A token to cancel the connection.</param>
    /// <returns>The place that was connected, or <see langword="null"/> when the user chose none, or for a store that has no place to connect.</returns>
    ValueTask<ArtifactStoreLocation?> ConnectAsync(string? location, CancellationToken cancellationToken) => new((ArtifactStoreLocation?)null);

    /// <summary>Forgets a connected place. Nothing in the store is removed.</summary>
    /// <param name="locationId">The id of the place.</param>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    /// <returns>A task that ends when the place is forgotten.</returns>
    ValueTask DisconnectAsync(string locationId, CancellationToken cancellationToken) => ValueTask.CompletedTask;
}

/// <summary>The state of a store of artifacts.</summary>
/// <param name="Ready">Whether the store can read and write now.</param>
/// <param name="Message">Why it cannot, or what the user has to do, in a sentence; null when there is nothing to say.</param>
public sealed record ArtifactStoreStatus(bool Ready, string? Message = null)
{
    /// <summary>Gets the account the store is signed in with, as the store shows it; null for a store without an account, and for an account the store has no name for.</summary>
    public string? Account { get; init; }

    /// <summary>
    /// Gets what names the sign-in the store is under, for whoever compares two answers: the same text for the same
    /// sign-in, another for another, whatever the accounts are called (two may share a name, and one may have none).
    /// It holds nothing of the sign-in itself. A writer gives it back (<see cref="ArtifactStoreWrite.AccountKey"/>), so
    /// that what a person chose for one account is never written for another. Null for a store without an account.
    /// A store that has accounts and gives no key is compared by the account it shows (<see cref="Account"/>), up to
    /// the moment it is given the zip: only a store that gives a key can hold its own write to the sign-in it names.
    /// </summary>
    public string? AccountKey { get; init; }

    /// <summary>
    /// Gets a value indicating whether the store keeps a sign-in on this computer, which the user can end
    /// (<see cref="IArtifactStore.SignOutAsync"/>): somebody is signed in, with a name the store shows or without, or a
    /// sign-in is kept that cannot be read now.
    /// </summary>
    public bool SignedIn { get; init; }

    /// <summary>
    /// Gets a value indicating whether connecting does something now (<see cref="IArtifactStore.ConnectAsync"/>): the user
    /// can sign in, or add a place. False for a store nobody can sign in to as it is (a build its provider does not
    /// know, a sign-in that cannot be read) and for one that has every place it can have. What shows the stores offers
    /// no way to connect then.
    /// </summary>
    public bool CanConnect { get; init; } = true;

    /// <summary>Gets the places of the store the user connected.</summary>
    public IReadOnlyList<ArtifactStoreLocation> Locations { get; init; } = [];
}

/// <summary>A place of a store the user connected, such as a folder of a drive.</summary>
/// <param name="Id">The id of the place, as the store names it.</param>
/// <param name="DisplayName">The name of the place, as the user knows it.</param>
public sealed record ArtifactStoreLocation(string Id, string DisplayName)
{
    /// <summary>
    /// Gets a value indicating whether the store has this place of itself, such as the folder a drive gives the
    /// application: the user did not connect it, and it is not disconnected.
    /// </summary>
    public bool Permanent { get; init; }
}

/// <summary>An artifact in a store.</summary>
/// <param name="Reference">
/// The artifact, as the store names it: what its other members take. A reference names one artifact for every account
/// of the store: CodeAlta keeps it with an artifact of this computer and gives it back later, whoever the store is
/// signed in as by then. A store whose names are good for one account only puts the account in them.
/// </param>
/// <param name="Name">The name of the artifact (<see cref="ArtifactName"/>).</param>
public sealed record ArtifactStoreItem(string Reference, string Name)
{
    /// <summary>Gets the revision of the artifact in the store; null for a store that tells none.</summary>
    public string? Revision { get; init; }

    /// <summary>Gets the place of the store the artifact is in; null when it is in none of the connected ones.</summary>
    public string? LocationId { get; init; }

    /// <summary>Gets when the artifact was last written; null when the store does not tell.</summary>
    public DateTimeOffset? ModifiedAt { get; init; }

    /// <summary>Gets the size of its zip, in bytes; null when the store does not tell.</summary>
    public long? Size { get; init; }

    /// <summary>
    /// Gets the identity of the artifact (<see cref="ArtifactManifest.Id"/>), when the store keeps it beside the zip: a
    /// catalog then knows an artifact without reading it. It is what a writer said, not what the zip says: it is checked
    /// when the zip is read.
    /// </summary>
    public string? ArtifactId { get; init; }

    /// <summary>Gets the type of the artifact, when the store keeps it beside the zip.</summary>
    public string? Type { get; init; }

    /// <summary>Gets the title of the artifact, when the store keeps it beside the zip.</summary>
    public string? Title { get; init; }
}

/// <summary>Where a zip is written in a store.</summary>
public sealed record ArtifactStoreWrite
{
    /// <summary>Gets the artifact to write a new revision of, as the store names it; null for a new artifact.</summary>
    public string? Reference { get; init; }

    /// <summary>
    /// Gets the place of the store its writer names: where a new artifact goes, null for the place the store gives it by
    /// default; for an artifact the store keeps, the place its writer believes it is in, which the store refuses when the
    /// artifact is no longer there, and null when its writer names none.
    /// </summary>
    public string? LocationId { get; init; }

    /// <summary>
    /// Gets the name of a new artifact (<see cref="ArtifactName"/>). A store in which two files may have one name gives the
    /// new one its own identity: the name is what people see, the reference is what names the artifact.
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// Gets the revision the caller last read. The store writes only when it is still the current one; null for a new
    /// artifact, which is written only when the store has none of that name there.
    /// </summary>
    public string? ExpectedRevision { get; init; }

    /// <summary>Gets the identity of the artifact, for a store that keeps it beside the zip (<see cref="ArtifactStoreItem.ArtifactId"/>).</summary>
    public string? ArtifactId { get; init; }

    /// <summary>Gets the type of the artifact, for a store that keeps it beside the zip.</summary>
    public string? Type { get; init; }

    /// <summary>Gets the title of the artifact, for a store that keeps it beside the zip.</summary>
    public string? Title { get; init; }

    /// <summary>
    /// Gets the sign-in the zip is written for, as the store named it (<see cref="ArtifactStoreStatus.AccountKey"/>) when
    /// its writer looked: a store that has accounts writes only while it is under that very sign-in, from its first
    /// request to its last, and fails with <see cref="ArtifactStoreAccountChangedException"/> otherwise. Null from a
    /// writer that looked at none.
    /// </summary>
    public string? AccountKey { get; init; }
}

/// <summary>
/// A store is no longer under the sign-in its caller saw, or the sign-in changed while the store was used: nothing more
/// is read or written for the caller, who looks at the store again.
/// </summary>
public sealed class ArtifactStoreAccountChangedException : IOException
{
    /// <summary>Creates the failure.</summary>
    /// <param name="message">What happened, in a sentence a person can act on.</param>
    public ArtifactStoreAccountChangedException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// What writing a zip in a store gave. Three outcomes: written (<paramref name="Item"/>, no conflict); refused, since the
/// store has another revision than the one the caller last read (no item, a conflict); and, for a store that cannot
/// refuse and write in one step, written while someone else wrote too (an item and a conflict): both revisions are then
/// in the store, and none is lost.
/// </summary>
/// <param name="Item">The artifact as this write left it in the store; null when nothing was written.</param>
/// <param name="Conflict">Whether the store has a revision the caller has not seen.</param>
/// <param name="CurrentRevision">That revision, when there is a conflict.</param>
public sealed record ArtifactStoreWriteResult(ArtifactStoreItem? Item, bool Conflict = false, string? CurrentRevision = null)
{
    /// <summary>Makes the result of a write that was refused.</summary>
    /// <param name="currentRevision">The revision the store has.</param>
    /// <returns>The result.</returns>
    public static ArtifactStoreWriteResult Conflicted(string? currentRevision) => new(null, true, currentRevision);
}

/// <summary>A revision of an artifact a store keeps.</summary>
/// <param name="Id">The revision, as the store names it.</param>
/// <param name="ModifiedAt">When it was written; null when the store does not tell.</param>
public sealed record ArtifactStoreRevision(string Id, DateTimeOffset? ModifiedAt)
{
    /// <summary>Gets a value indicating whether the store keeps it for as long as the artifact (<see cref="IArtifactStore.PinRevisionAsync"/>).</summary>
    public bool Pinned { get; init; }

    /// <summary>Gets who wrote it, as the store shows it; null when the store does not tell.</summary>
    public string? Author { get; init; }

    /// <summary>Gets what the store says of it, such as the subject of a commit; null for nothing.</summary>
    public string? Summary { get; init; }
}
