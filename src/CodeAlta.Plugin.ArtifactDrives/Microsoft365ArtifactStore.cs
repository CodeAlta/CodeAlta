using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugins.Abstractions;
using CodeAlta.SignInClients;

namespace CodeAlta.Plugin.ArtifactDrives;

/// <summary>
/// Keeps artifacts in the OneDrive of the user, personal or of a work account, each as one zip that is updated in its
/// place. CodeAlta asks Microsoft for <c>Files.ReadWrite.AppFolder</c> and no other file permission: the token reaches
/// the folder of the application in the drive (<c>Apps/CodeAlta</c>) and nothing else of it, which Microsoft enforces.
/// The revision of an artifact is the tag Microsoft gives its file (its eTag). Every write is an upload session, the
/// one way of writing a file for which Microsoft documents a condition: a new artifact never takes the place of a file
/// of its name, and a new revision names the tag its writer read (<c>If-Match</c>), which Microsoft compares when the
/// session starts. The tag is looked at once more before the part that ends the upload; what somebody else writes
/// while that last part travels is not seen. An older revision is named by the id of its version, which is not a tag.
/// </summary>
internal sealed class Microsoft365ArtifactStore : IArtifactStore
{
    /// <summary>The id of the store.</summary>
    public const string StoreId = "microsoft-365";

    /// <summary>The id of the one place of the store: the folder of the application in the drive of the user.</summary>
    public const string AppFolder = "approot";

    /// <summary>The size of a part: a multiple of 320 KiB, as Microsoft asks.</summary>
    internal const int PartBytes = 32 * 320 * 1024;

    /// <summary>The most pages of a list that are read: a list that goes on is said, not cut.</summary>
    internal const int MaximumPages = 20;
    private const string Graph = "https://graph.microsoft.com/v1.0";
    private const string Root = Graph + "/me/drive/special/approot";
    private const string Select = "$select=id,name,eTag,size,lastModifiedDateTime,parentReference,webUrl,file,folder,deleted";
    private const int MaximumHops = 3;

    // How long the answer to a write Microsoft took is waited for, whatever the caller of the write does.
    private static readonly TimeSpan AfterWrite = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SessionEnd = TimeSpan.FromSeconds(10);

    private readonly DriveHttp _http;
    // The folder of the application in the drive of the sign-in it was asked for.
    private AppFolderOf? _folder;

    /// <summary>Creates the store.</summary>
    /// <param name="http">The requests of the account of the user.</param>
    public Microsoft365ArtifactStore(DriveHttp http)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
    }

    /// <summary>Makes the client of CodeAlta at Microsoft: a public client, for personal accounts and for the accounts of any organization.</summary>
    /// <returns>The client.</returns>
    public static DriveOAuthClient Client() => new("Microsoft", RegisteredClients.MicrosoftClientId, null,
        new Uri("https://login.microsoftonline.com/common/oauth2/v2.0/authorize"), new Uri("https://login.microsoftonline.com/common/oauth2/v2.0/token"),
        ["openid", "profile", "email", "offline_access", "Files.ReadWrite.AppFolder"])
    {
        RequiredScopes = ["Files.ReadWrite.AppFolder"],
        SendScopeOnRefresh = true,
        AuthorizationParameters = new Dictionary<string, string> { ["prompt"] = "select_account" },
    };

    private DriveAccount Account => _http.Account;

    private static IReadOnlyList<ArtifactStoreLocation> Places { get; } = [new(AppFolder, "Apps/CodeAlta (the folder of CodeAlta in OneDrive)") { Permanent = true }];

    /// <inheritdoc />
    public ValueTask<ArtifactStoreStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        // What is said is of one moment of the file.
        var look = Account.Look();
        // (A sign-in that cannot be read is still one the user can end, and so is one a build that is not registered finds.)
        if (look.Unreadable is { } unreadable) return new(new ArtifactStoreStatus(false, unreadable) { SignedIn = true, CanConnect = false });
        if (!Account.IsRegistered)
            return new(new ArtifactStoreStatus(false, "This build of CodeAlta is not registered at Microsoft: Microsoft 365 cannot be used with it.") { SignedIn = look.SignedIn, CanConnect = false });
        if (!look.SignedIn) return new(new ArtifactStoreStatus(false, $"Nobody is signed in to Microsoft on this computer: the user connects it (`alta artifact store connect {StoreId}`)."));
        // (Its one place is connected with the sign-in: there is no other to add.)
        return new(new ArtifactStoreStatus(true) { Account = look.Account, AccountKey = look.Key, Locations = Places, SignedIn = true, CanConnect = false });
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreLocation?> ConnectAsync(string? location, CancellationToken cancellationToken)
    {
        if (location is not null && location != AppFolder) throw new ArgumentException($"Microsoft 365 keeps the artifacts of CodeAlta in one place, the folder of the application: give no place, or `{AppFolder}`.", nameof(location));
        using var operation = _http.Operation();
        // The user signs in, in the browser; the folder of the application is made by Microsoft when it is first asked for.
        await _http.TokenAsync(interactive: true, cancellationToken).ConfigureAwait(false);
        await FolderAsync(cancellationToken).ConfigureAwait(false);
        return Places[0];
    }

    /// <inheritdoc />
    public async ValueTask SignOutAsync(CancellationToken cancellationToken)
    {
        await Account.SignOutAsync(cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _folder, null);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ArtifactStoreItem>> ListAsync(string? locationId, CancellationToken cancellationToken)
    {
        if (locationId is not null && locationId != AppFolder) throw new ArgumentException($"`{locationId}` is not a place of Microsoft 365 the user connected.", nameof(locationId));
        using var operation = _http.Operation();
        var items = new List<ArtifactStoreItem>();
        await foreach (var child in PagesAsync($"{Root}/children?{Select}&$top=200", "listing the artifacts", cancellationToken).ConfigureAwait(false))
        {
            // What the folder lists is in the folder.
            if (Item(child, AppFolder) is { } item) items.Add(item);
        }

        return items;
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreItem> ReadAsync(string reference, string? revision, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        var address = Address(reference, nameof(reference));
        using var operation = _http.Operation();
        var item = await ItemAsync(address, reference, cancellationToken).ConfigureAwait(false);
        if (revision is null || revision == item.Revision)
        {
            await DownloadAsync($"{address}/content", output, $"reading `{item.Name}`", cancellationToken).ConfigureAwait(false);
            // The file is looked at again: the bytes of a write that came meanwhile are not given under the revision before it.
            using var after = await GetAsync(address, cancellationToken).ConfigureAwait(false);
            if (DriveHttp.Text(after.RootElement, "eTag") != item.Revision) throw new IOException($"`{item.Name}` changed in Microsoft 365 while it was read: read it again.");
            return item;
        }

        // One of its versions, by the id Microsoft gives it: bytes of another time, which have neither the size nor the date of the file as it is.
        await DownloadAsync($"{address}/versions/{Uri.EscapeDataString(Version(revision))}/content", output, $"reading a revision of `{item.Name}`", cancellationToken).ConfigureAwait(false);
        return item with { Revision = revision, Size = null, ModifiedAt = null };
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreWriteResult> WriteAsync(ArtifactStoreWrite write, Stream zip, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(zip);
        if (write.LocationId is not null and not AppFolder) throw new ArgumentException($"`{write.LocationId}` is not a place of Microsoft 365 the user connected.", nameof(write));
        var start = zip.Position;
        var length = zip.Length - start;
        if (length <= 0) throw new ArgumentException("The zip of an artifact is not empty.", nameof(zip));
        using var operation = _http.Operation();
        _http.Expect(write.AccountKey);
        // The address the upload starts at, the address of the file it makes, and the tag its writer read.
        string address, file;
        string? tag, place = AppFolder;
        AppFolderOf? folder = null;
        if (write.Reference is { } reference)
        {
            file = address = Address(reference, nameof(write));
            tag = write.ExpectedRevision is null ? null : Tag(write.ExpectedRevision, nameof(write));
            // The file as it is, before anything is sent: a writer who read another revision is told at once, and a
            // place the writer names is the place the file is in.
            var current = await ItemAsync(address, reference, cancellationToken).ConfigureAwait(false);
            if (write.LocationId is not null && current.LocationId != write.LocationId)
                throw new ArgumentException($"`{current.Name}` is not in that place of Microsoft 365 any more: name no place to write it where it is.", nameof(write));
            // (A writer who names no revision read none, as after a write whose revision could not be told: the file
            // is not written over, and the revision it has is said.)
            if (tag is null || current.Revision != tag) return ArtifactStoreWriteResult.Conflicted(current.Revision);
            place = current.LocationId;
        }
        else
        {
            if (!ArtifactName.IsValid(write.Name)) throw new ArgumentException($"`{write.Name}` is not the name of an artifact: lowercase letters, digits and hyphens.", nameof(write));
            file = $"{Root}:/{Uri.EscapeDataString(ArtifactName.ToZipFileName(write.Name!))}";
            address = file + ":";
            tag = null;
            // (The folder and its drive are known before anything is written: the file that is made is told by them, and asked for by its id.)
            folder = await FolderAsync(cancellationToken).ConfigureAwait(false);
        }

        // The session: a new artifact never takes the place of a file of that name, and a new revision names the tag its writer read.
        Uri session;
        using (var begun = await _http.SendAsync(() =>
               {
                   var request = new HttpRequestMessage(HttpMethod.Post, $"{address}/createUploadSession")
                   {
                       Content = new StringContent($$"""{ "item": { "@microsoft.graph.conflictBehavior": "{{(tag is null ? "fail" : "replace")}}" } }""", Encoding.UTF8, "application/json"),
                   };
                   if (tag is not null) request.Headers.TryAddWithoutValidation("If-Match", tag);
                   return request;
               }, cancellationToken, headersOnly: true).ConfigureAwait(false))
        {
            if (await RefusedAsync(begun, "starting to write the artifact", cancellationToken).ConfigureAwait(false)) return await ConflictAsync(file, cancellationToken).ConfigureAwait(false);
            using var json = await _http.TryReadJsonAsync(begun, AfterWrite, cancellationToken).ConfigureAwait(false);
            session = json is not null && DriveHttp.Text(json.RootElement, "uploadUrl") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps
                ? parsed
                : throw new IOException("Microsoft 365 did not say where to write the artifact.");
        }

        // The parts, at the address Microsoft gave for them, which needs no token: the token of the user is not sent there.
        var committed = false;
        try
        {
            var buffer = new byte[(int)Math.Min(PartBytes, length)];
            for (long sent = 0; ;)
            {
                var size = (int)Math.Min(PartBytes, length - sent);
                zip.Position = start + sent;
                await zip.ReadExactlyAsync(buffer.AsMemory(0, size), cancellationToken).ConfigureAwait(false);
                var (from, last) = (sent, sent + size >= length);
                // Microsoft compared the tag when the session started, not when it ends: before the part that ends
                // it, the file is looked at once more, and what somebody wrote during the upload is not written over.
                if (last && tag is not null)
                {
                    using var now = await GetAsync(file, cancellationToken).ConfigureAwait(false);
                    if (DriveHttp.Text(now.RootElement, "eTag") is var head && head != tag) return ArtifactStoreWriteResult.Conflicted(head);
                }

                using var part = await _http.PlainAsync(() =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Put, session) { Content = new ByteArrayContent(buffer, 0, size) };
                    request.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, from + size - 1, length);
                    return request;
                }, cancellationToken, headersOnly: true).ConfigureAwait(false);
                if (!last)
                {
                    // More is expected: anything else is no part Microsoft took.
                    if (part.StatusCode != HttpStatusCode.Accepted) throw await _http.FailureAsync(part, "writing a part of the artifact", cancellationToken, plain: true).ConfigureAwait(false);
                    sent += size;
                    continue;
                }

                // A file of that name that came during the upload, or a tag that is no longer the one of the file.
                if (await RefusedAsync(part, "writing the artifact", cancellationToken, plain: true).ConfigureAwait(false)) return await ConflictAsync(file, cancellationToken).ConfigureAwait(false);
                if (part.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created)) throw new IOException($"Microsoft 365 took the artifact and did not make its file (status {(int)part.StatusCode}): write it again.");
                committed = true;
                // Microsoft has the write: what it says of the file is read whatever the caller does meanwhile, within a time of its own.
                using var receipt = await _http.TryReadJsonAsync(part, AfterWrite, CancellationToken.None).ConfigureAwait(false);
                return await WrittenAsync(receipt, file, write.Reference, write.Reference is null ? write.Name : null, folder, place, zip, start, length).ConfigureAwait(false);
            }
        }
        finally
        {
            // An upload that did not end leaves nothing waiting at Microsoft.
            if (!committed) await EndSessionAsync(session).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ArtifactStoreRevision>> ListRevisionsAsync(string reference, int limit, CancellationToken cancellationToken)
    {
        if (limit <= 0) return [];
        var address = Address(reference, nameof(reference));
        using var operation = _http.Operation();
        // The latest version is the file as it is, and is named as the file is, by its tag: the tag is read before
        // and after the versions, and a list read across a write is read again.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var before = await GetAsync(address, cancellationToken).ConfigureAwait(false);
            var tag = DriveHttp.Text(before.RootElement, "eTag");
            var revisions = new List<ArtifactStoreRevision>();
            await foreach (var version in PagesAsync($"{address}/versions", "listing the versions", cancellationToken, all: false).ConfigureAwait(false))
            {
                if (DriveHttp.Text(version, "id") is not { Length: > 0 } id) continue;
                var author = version.TryGetProperty("lastModifiedBy", out var by) && by.TryGetProperty("user", out var user) ? DriveHttp.Text(user, "email") ?? DriveHttp.Text(user, "displayName") : null;
                revisions.Add(new(revisions.Count == 0 && tag is not null ? tag : id, Time(version)) { Author = author });
                if (revisions.Count == limit) break;
            }

            using var after = await GetAsync(address, cancellationToken).ConfigureAwait(false);
            if (DriveHttp.Text(after.RootElement, "eTag") == tag) return revisions;
        }

        throw new IOException("The artifact kept changing in Microsoft 365 while its revisions were listed: list them again.");
    }

    /// <inheritdoc />
    public async ValueTask<Uri?> GetLinkAsync(string reference, string? revision, CancellationToken cancellationToken)
    {
        // Microsoft has one address for a file, and none for a version of it.
        if (revision is not null) return null;
        using var operation = _http.Operation();
        using var file = await GetAsync(Address(reference, nameof(reference)), cancellationToken).ConfigureAwait(false);
        return DriveHttp.Text(file.RootElement, "webUrl") is { } link && Uri.TryCreate(link, UriKind.Absolute, out var address) && address.Scheme == Uri.UriSchemeHttps ? address : null;
    }

    private Task<JsonDocument> GetAsync(string address, CancellationToken cancellationToken)
        => _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{address}?{Select}"), "reading the file", cancellationToken);

    // The artifact a file is, with the place it is in: the folder of the application, or none when it was moved elsewhere.
    private async Task<ArtifactStoreItem> ItemAsync(string address, string reference, CancellationToken cancellationToken)
    {
        var folder = await FolderAsync(cancellationToken).ConfigureAwait(false);
        using var file = await GetAsync(address, cancellationToken).ConfigureAwait(false);
        var inFolder = file.RootElement.TryGetProperty("parentReference", out var parent) && DriveHttp.Text(parent, "id") == folder.Id
            && (folder.Drive is null || DriveHttp.Text(parent, "driveId") is not { } drive || drive == folder.Drive);
        return Item(file.RootElement, inFolder ? AppFolder : null) ?? throw new InvalidDataException($"The file `{reference}` of Microsoft 365 is not the zip of an artifact.");
    }

    // The folder of the application, asked once for the sign-in the requests are made under.
    private async Task<AppFolderOf> FolderAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _folder) is { } known && known.SignIn == _http.SignIn) return known;
        using var folder = await _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Root}?$select=id,parentReference"), "reading the folder of the application", cancellationToken).ConfigureAwait(false);
        var id = DriveHttp.Text(folder.RootElement, "id") is { Length: > 0 } given ? given : throw new IOException("Microsoft 365 did not give the folder of the application.");
        // (Kept under the sign-in the request was made under, which is the one of the operation.)
        var found = new AppFolderOf(_http.SignIn, folder.RootElement.TryGetProperty("parentReference", out var parent) && DriveHttp.Text(parent, "driveId") is { } drive && IsId(drive) ? drive : null, id);
        Volatile.Write(ref _folder, found);
        return found;
    }

    // The items of a list, page after page. A page is one of Microsoft Graph: the token goes to no other host. A list
    // of artifacts that has more pages than are read is said (`all`); a history is read as far as its reader goes.
    private async IAsyncEnumerable<JsonElement> PagesAsync(string address, string what, [EnumeratorCancellation] CancellationToken cancellationToken, bool all = true)
    {
        for (var pages = 0; ; pages++)
        {
            if (pages == MaximumPages)
            {
                if (all) throw new IOException($"Microsoft 365 has more files there than CodeAlta lists ({what}): it lists {MaximumPages} pages.");
                yield break;
            }

            var page = address;
            using var listed = await _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, page), what, cancellationToken).ConfigureAwait(false);
            if (listed.RootElement.TryGetProperty("value", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray()) yield return item;
            }

            if (DriveHttp.Text(listed.RootElement, "@odata.nextLink") is not { } next) yield break;
            if (!next.StartsWith(Graph + "/", StringComparison.Ordinal)) throw new IOException($"Microsoft 365 gave an address for the rest of a list that is not its own ({what}).");
            address = next;
        }
    }

    // Whether Microsoft refused a write because of what the file is now: a tag that is not the one of the file, or a
    // file of that name. Any other answer that is no success is a failure.
    private async Task<bool> RefusedAsync(HttpResponseMessage response, string what, CancellationToken cancellationToken, bool plain = false)
    {
        if (response.IsSuccessStatusCode) return false;
        if (response.StatusCode == HttpStatusCode.PreconditionFailed) return true;
        if (response.StatusCode != HttpStatusCode.Conflict) throw await _http.FailureAsync(response, what, cancellationToken, plain).ConfigureAwait(false);
        using var json = await _http.TryReadJsonAsync(response, SessionEnd, cancellationToken).ConfigureAwait(false);
        var error = json is not null && json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var said) ? said : default;
        if (DriveHttp.Text(error, "code") == "nameAlreadyExists") return true;
        throw new IOException($"Microsoft failed ({what}): {DriveHttp.Text(error, "message") ?? "status 409"}.");
    }

    // The refusal of a write, with the tag the file has now when Microsoft gives it: the refusal is known either way.
    private async Task<ArtifactStoreWriteResult> ConflictAsync(string file, CancellationToken cancellationToken)
    {
        try
        {
            using var now = await GetAsync(file, cancellationToken).ConfigureAwait(false);
            return ArtifactStoreWriteResult.Conflicted(DriveHttp.Text(now.RootElement, "eTag"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return ArtifactStoreWriteResult.Conflicted(null);
        }
    }

    // What a write made, from what Microsoft answered. The answer is taken when it says all of the file and names the
    // file that was written. It may name the file and nothing more (the documentation shows such an answer), or be
    // lost: the file is then asked for, by the id of the answer or where it was written, and is this write when it
    // holds what was written, its size and its SHA-256 where Microsoft gives one. A file that holds something else was
    // written by somebody after this write: its tag is not taken for the one of this write, and the conflict is said.
    // The file that was written is the one that was asked for, or, for a new one, the file of that name in the folder
    // of the application: an answer that names another file is not this write, and nothing is bound to it.
    private async Task<ArtifactStoreWriteResult> WrittenAsync(JsonDocument? receipt, string file, string? reference, string? name, AppFolderOf? folder, string? place, Stream zip, long start, long length)
    {
        bool Written(JsonElement item, ArtifactStoreItem read) => reference is not null ? read.Reference == reference : read.Name == name && InFolder(item, folder);
        if (receipt is not null && Item(receipt.RootElement, place) is { Revision.Length: > 0 } told && Written(receipt.RootElement, told)) return new(told);
        // The id of an answer that names the new file and no more; an answer that names a file of another name, or
        // one in another folder, gives none.
        var bare = reference is null && receipt is not null && DriveHttp.Text(receipt.RootElement, "id") is { } id && IsId(id)
            && (DriveHttp.Text(receipt.RootElement, "name") is not { } named || (ArtifactName.TryFromZipFileName(named, out var said) && said == name))
            // (An answer that names no folder is completed by asking for the file; one that names another folder is not this write.)
            && (!receipt.RootElement.TryGetProperty("parentReference", out var where) || DriveHttp.Text(where, "id") is null || InFolder(receipt.RootElement, folder))
            ? id
            : null;
        // What says which file was written: the file that was asked for, or the id Microsoft gave the new one. A new
        // file whose answer is lost is only where it was written, and a name is no identity: somebody may have moved
        // it and put another there.
        var identified = reference is not null || bare is not null;
        var address = bare is not null && folder?.Drive is { } drive ? $"{Graph}/drives/{Uri.EscapeDataString(drive)}/items/{Uri.EscapeDataString(bare)}" : file;
        using var time = new CancellationTokenSource(AfterWrite);
        try
        {
            using var now = await GetAsync(address, time.Token).ConfigureAwait(false);
            if (Item(now.RootElement, place) is { } found && Written(now.RootElement, found) && (bare is null || DriveHttp.Text(now.RootElement, "id") == bare))
            {
                // It is this write when it holds what was written: its size, and the sum of its bytes where Microsoft
                // gives one, else its bytes themselves, read back. A tag alone says nothing: somebody may have written
                // a file of the same size right after.
                var current = found.Revision;
                if (found.Revision is { Length: > 0 } && found.Size == length)
                {
                    (var holds, current) = await HoldsAsync(now.RootElement, found, address, zip, start, length, time.Token).ConfigureAwait(false);
                    if (holds) return new(found);
                }

                // The file that was written holds something else: somebody wrote after this write. A file known by
                // its name alone that holds something else is not known to be this write at all: nothing is bound to it.
                if (identified) return new(found with { Revision = null }, Conflict: true, CurrentRevision: current);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            throw new IOException($"Microsoft 365 wrote the artifact, and did not say what it wrote: `alta artifact store list {StoreId}` gives it.", exception);
        }

        throw new IOException($"Microsoft 365 wrote the artifact, and did not say what it wrote: `alta artifact store list {StoreId}` gives it.");
    }

    // Whether a file holds the bytes that were written, under the revision it was found at: by the SHA-256 Microsoft
    // gives of it with that revision, else (a work account gives another sum) by its bytes, which are read back and
    // compared as they come, up to the first that differs. The bytes that are read back are those of the file as it is
    // then: the file is looked at again after them, and what somebody wrote meanwhile is not taken for this write.
    // Says also the revision the file has at the end, for whoever is told that somebody else wrote.
    private async Task<(bool Holds, string? Current)> HoldsAsync(JsonElement file, ArtifactStoreItem found, string address, Stream zip, long start, long length, CancellationToken cancellationToken)
    {
        zip.Position = start;
        if (file.TryGetProperty("file", out var facet) && facet.TryGetProperty("hashes", out var hashes) && DriveHttp.Text(hashes, "sha256Hash") is { Length: > 0 } sum)
            return (string.Equals(sum, Convert.ToHexString(await SHA256.HashDataAsync(zip, cancellationToken).ConfigureAwait(false)), StringComparison.OrdinalIgnoreCase), found.Revision);
        await using var compared = new ComparedStream(zip, length);
        try
        {
            await DownloadAsync($"{Address(found.Reference, nameof(found))}/content", compared, "reading back what was written", cancellationToken).ConfigureAwait(false);
        }
        catch (ComparedStream.DifferentException)
        {
            // (Nothing more of another file is read.)
        }

        using var after = await GetAsync(address, cancellationToken).ConfigureAwait(false);
        // (A look that tells no revision does not say that the file is the one that was read.)
        var current = DriveHttp.Text(after.RootElement, "eTag");
        return (compared.Same && current is not null && current == found.Revision, current ?? found.Revision);
    }

    // Takes bytes and compares them with those of a stream as they come: nothing of them is kept.
    private sealed class ComparedStream(Stream expected, long length) : Stream
    {
        private readonly byte[] _buffer = new byte[81920];
        private long _taken;
        private bool _differs;

        /// <summary>Gets whether every byte that was expected came, and no other.</summary>
        public bool Same => !_differs && _taken == length;

        /// <summary>A byte came that was not expected: what writes them stops.</summary>
        public sealed class DifferentException : Exception;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _taken;

        public override long Position { get => _taken; set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (!buffer.IsEmpty)
            {
                var size = (int)Math.Min(Math.Min(buffer.Length, _buffer.Length), Math.Max(0, length - _taken));
                // More than was written, or another byte than was written: it is another file, and no more of it is taken.
                if (size == 0 || _differs)
                {
                    _differs = true;
                    throw new DifferentException();
                }

                expected.ReadExactly(_buffer, 0, size);
                if (!buffer[..size].SequenceEqual(_buffer.AsSpan(0, size)))
                {
                    _differs = true;
                    throw new DifferentException();
                }

                _taken += size;
                buffer = buffer[size..];
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    // Ends an upload that is given up, so that Microsoft keeps nothing of it. Its failure changes nothing: Microsoft
    // forgets such an upload by itself after a time.
    private async Task EndSessionAsync(Uri session)
    {
        using var time = new CancellationTokenSource(SessionEnd);
        try
        {
            using var ended = await _http.PlainAsync(() => new HttpRequestMessage(HttpMethod.Delete, session), time.Token, headersOnly: true).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
        }
    }

    // Reads the bytes of a file. Microsoft answers with the address they are at, which is good for a short time and
    // needs no token: the token of the user is not sent there.
    private async Task DownloadAsync(string address, Stream output, string what, CancellationToken cancellationToken)
    {
        var response = await _http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, address), cancellationToken, headersOnly: true).ConfigureAwait(false);
        var plain = false;
        try
        {
            for (var hops = 0; response.StatusCode is HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect && response.Headers.Location is { IsAbsoluteUri: true } elsewhere; hops++)
            {
                if (hops == MaximumHops) throw new IOException($"Microsoft 365 sends the bytes of the file from address to address ({what}).");
                response.Dispose();
                response = await _http.PlainAsync(() => new HttpRequestMessage(HttpMethod.Get, elsewhere), cancellationToken, headersOnly: true).ConfigureAwait(false);
                plain = true;
            }

            // (What the address of the bytes refuses says nothing of the sign-in of the user.)
            if (!response.IsSuccessStatusCode) throw await _http.FailureAsync(response, what, cancellationToken, plain).ConfigureAwait(false);
            await _http.CopyBodyAsync(response, output, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            response.Dispose();
        }
    }

    // The artifact a file of the drive is, in the place its caller knows it to be in; null for what is none: another
    // name, a folder, a package, what was removed.
    private static ArtifactStoreItem? Item(JsonElement file, string? place)
    {
        if (DriveHttp.Text(file, "id") is not { Length: > 0 } id || !file.TryGetProperty("file", out _) || file.TryGetProperty("folder", out _) || file.TryGetProperty("deleted", out _)) return null;
        if (!ArtifactName.TryFromZipFileName(DriveHttp.Text(file, "name"), out var name)) return null;
        if (!file.TryGetProperty("parentReference", out var parent) || DriveHttp.Text(parent, "driveId") is not { Length: > 0 } drive || !IsId(drive) || !IsId(id)) return null;
        return new($"{drive}/{id}", name)
        {
            Revision = DriveHttp.Text(file, "eTag"),
            LocationId = place,
            ModifiedAt = Time(file),
            Size = file.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) ? bytes : null,
        };
    }

    private sealed record AppFolderOf(string SignIn, string? Drive, string Id);

    // Whether a file says it is in the folder of the application: its folder is named, and is that one.
    private static bool InFolder(JsonElement file, AppFolderOf? folder)
        => folder is not null && file.TryGetProperty("parentReference", out var parent) && DriveHttp.Text(parent, "id") == folder.Id
            && (folder.Drive is null || DriveHttp.Text(parent, "driveId") is not { } drive || drive == folder.Drive);

    private static DateTimeOffset? Time(JsonElement element)
        => DateTimeOffset.TryParse(DriveHttp.Text(element, "lastModifiedDateTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    // The address of a file from its reference, `<drive>/<item>`: each part is an id of Microsoft, and nothing else goes into an address.
    private static string Address(string? reference, string parameter)
    {
        var parts = reference?.Split('/');
        return parts is { Length: 2 } && IsId(parts[0]) && IsId(parts[1])
            ? $"{Graph}/drives/{Uri.EscapeDataString(parts[0])}/items/{Uri.EscapeDataString(parts[1])}"
            : throw new ArgumentException($"`{reference}` is not a file of Microsoft 365 as CodeAlta names one: `<drive>/<item>`.", parameter);
    }

    private static bool IsId(string value)
        => value is { Length: > 0 and <= 256 } and not ("." or "..") && value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '!' or '-' or '_' or '.');

    // The tag a writer read, as the one value of `If-Match`: one tag as Microsoft gave it, in quotes or not. Not "any
    // revision" (`*`), not a list of tags, not a weak one, and nothing a header is not made of.
    private static string Tag(string? revision, string parameter)
    {
        if (revision is not { Length: > 0 }) throw new ArgumentException("A new revision of an artifact names the revision its writer read.", parameter);
        var one = revision.Length <= 512 && revision.All(static character => character is > ' ' and < '\u007f')
            && (revision[0] == '"'
                ? revision.Length > 2 && revision[^1] == '"' && revision.AsSpan(1, revision.Length - 2).IndexOfAny('"', '\\') < 0
                : revision.AsSpan().IndexOfAny('"', ',', '*') < 0 && !revision.StartsWith("W/", StringComparison.Ordinal));
        return one ? revision : throw new ArgumentException($"`{revision}` is not a revision of an artifact as Microsoft 365 names the one a file has: `alta artifact show` gives it.", parameter);
    }

    // The id of a version, which Microsoft makes as it likes (`3.0`, or letters and digits): one part of an address, and never a way out of it.
    private static string Version(string revision)
    {
        if (revision.Contains('"')) throw new FileNotFoundException("Microsoft 365 names an older revision by the id of its version, not by the tag the file had then: `alta artifact revisions` lists them.");
        return revision is { Length: > 0 and <= 256 } and not ("." or "..") && !revision.Any(static character => char.IsControl(character) || char.IsWhiteSpace(character) || character is '/' or '\\' or '?' or '#' or '%')
            ? revision
            : throw new FileNotFoundException($"Microsoft 365 keeps no revision `{revision}` of the artifact.");
    }
}
