using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugins.Abstractions;
using CodeAlta.SignInClients;

namespace CodeAlta.Plugin.ArtifactDrives;

/// <summary>
/// Keeps artifacts in the Google Drive of the user, each as one zip that is updated in its place. CodeAlta asks for the
/// scope <c>drive.file</c> and no other of the drive: it reaches the files it created, and the files and folders the
/// user gave it in the Picker of Google, never the rest of the drive. The revision of an artifact is the head revision
/// of its file. Google Drive cannot refuse and write in one step: the head revision is checked, the file is written,
/// and its revisions are read again; when somebody else wrote in between, both revisions are kept for good and the
/// write says so. When the revisions do not show both ends of that interval, nothing can be told, and nothing is.
/// </summary>
internal sealed class GoogleDriveArtifactStore : IArtifactStore
{
    /// <summary>The id of the store.</summary>
    public const string StoreId = "google-drive";

    /// <summary>The id of the place a new artifact goes to when no folder is named: the top of the drive of the user.</summary>
    public const string Root = "root";

    private const string Api = "https://www.googleapis.com/drive/v3/files";
    private const string Upload = "https://www.googleapis.com/upload/drive/v3/files";
    private const string Fields = "id,name,mimeType,headRevisionId,md5Checksum,modifiedTime,size,parents,appProperties,trashed,webViewLink";
    private const string FolderType = "application/vnd.google-apps.folder";
    // What Google Drive keeps that is no file of bytes: a folder, a shortcut, a document of its editors.
    private const string GoogleType = "application/vnd.google-apps.";
    private const int MaximumPages = 50;

    // How long what follows a write Google accepted may take: it is finished whatever its caller does meanwhile.
    private static readonly TimeSpan AfterWrite = TimeSpan.FromSeconds(30);

    private readonly DriveHttp _http;
    private readonly GooglePicker? _picker;
    // The id of the top of the drive of the account that is signed in; a null id when Google Drive does not give it to this application.
    private TopOfDrive? _root;

    /// <summary>Creates the store.</summary>
    /// <param name="http">The requests of the account of the user.</param>
    /// <param name="picker">What lets the user choose a file or a folder of the drive; null for a build without the key of the Picker.</param>
    public GoogleDriveArtifactStore(DriveHttp http, GooglePicker? picker)
    {
        ArgumentNullException.ThrowIfNull(http);
        (_http, _picker) = (http, picker);
    }

    /// <summary>Makes the client of CodeAlta at Google.</summary>
    /// <returns>The client.</returns>
    public static DriveOAuthClient Client() => new("Google", RegisteredClients.GoogleClientId, RegisteredClients.GoogleClientSecret,
        new Uri("https://accounts.google.com/o/oauth2/v2/auth"), new Uri("https://oauth2.googleapis.com/token"),
        ["openid", "email", "https://www.googleapis.com/auth/drive.file"])
    {
        RequiredScopes = ["https://www.googleapis.com/auth/drive.file"],
        // A refresh token is given to an installed application that asks for it, the first time the user agrees.
        AuthorizationParameters = new Dictionary<string, string> { ["access_type"] = "offline", ["prompt"] = "consent" },
    };

    private DriveAccount Account => _http.Account;

    /// <inheritdoc />
    public ValueTask<ArtifactStoreStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        // What is said is of one moment of the file: the account and its places are those of one sign-in.
        var look = Account.Look();
        // (A sign-in that cannot be read is still one the user can end, and so is one a build that is not registered finds.)
        if (look.Unreadable is { } unreadable) return new(new ArtifactStoreStatus(false, unreadable) { SignedIn = true, CanConnect = false });
        if (!Account.IsRegistered)
            return new(new ArtifactStoreStatus(false, "This build of CodeAlta is not registered at Google: Google Drive cannot be used with it.") { SignedIn = look.SignedIn, CanConnect = false });
        if (!look.SignedIn) return new(new ArtifactStoreStatus(false, $"Nobody is signed in to Google on this computer: the user connects it (`alta artifact store connect {StoreId}`)."));
        // (A folder is given in the Picker of Google: a build without its key has the top of the drive only.)
        return new(new ArtifactStoreStatus(true) { Account = look.Account, AccountKey = look.Key, Locations = [TopOfTheDrive, .. look.Locations], SignedIn = true, CanConnect = _picker is not null });
    }

    private static ArtifactStoreLocation TopOfTheDrive { get; } = new(Root, "My Drive (what CodeAlta put there)") { Permanent = true };

    // The places an artifact goes to: the top of the drive, where CodeAlta sees the files it created, then the folders
    // the user gave it, under the sign-in of the operation that runs.
    private IReadOnlyList<ArtifactStoreLocation> Places() => [TopOfTheDrive, .. _http.Locations];

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreLocation?> ConnectAsync(string? location, CancellationToken cancellationToken)
    {
        if (location is not null && location != Root) throw new ArgumentException("A folder of Google Drive is chosen by the user in the Picker of Google: give no place, or `root` to sign in only.", nameof(location));
        using var operation = _http.Operation();
        // The user signs in, in the browser; then chooses a folder, when this build can show the Picker. What is chosen
        // is looked at, and kept, under the sign-in the Picker was shown for.
        var token = await _http.TokenAsync(interactive: true, cancellationToken).ConfigureAwait(false);
        if (location == Root || _picker is null) return Places()[0];
        if (await _picker.PickAsync(token, folders: true, cancellationToken).ConfigureAwait(false) is not { } picked) return null;
        // What the page sent is an id: what it names is asked of Google, which says whether it is a folder CodeAlta was given.
        var id = Id(picked.Id, nameof(location));
        using var folder = await GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (DriveHttp.Text(folder.RootElement, "mimeType") != FolderType || IsTrashed(folder.RootElement)) throw new ArgumentException("What was chosen in Google Drive is not a folder.", nameof(location));
        var place = new ArtifactStoreLocation(id, DriveHttp.Text(folder.RootElement, "name") ?? picked.Name);
        await Account.ConnectAsync(place, _http.SignIn, cancellationToken).ConfigureAwait(false);
        return place;
    }

    /// <inheritdoc />
    public async ValueTask DisconnectAsync(string locationId, CancellationToken cancellationToken)
    {
        if (locationId == Root) throw new ArgumentException($"The top of the drive is where CodeAlta puts an artifact when no folder is named: it is not forgotten. To leave Google Drive, sign out (`alta artifact store signout {StoreId}`).", nameof(locationId));
        await Account.DisconnectAsync(locationId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask SignOutAsync(CancellationToken cancellationToken)
    {
        await Account.SignOutAsync(cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _root, null);
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreItem?> PickAsync(CancellationToken cancellationToken)
    {
        if (_picker is null) throw new IOException("This build of CodeAlta has no key for the Picker of Google: a file of the drive cannot be chosen with it.");
        using var operation = _http.Operation();
        var token = await _http.TokenAsync(interactive: true, cancellationToken).ConfigureAwait(false);
        if (await _picker.PickAsync(token, folders: false, cancellationToken).ConfigureAwait(false) is not { } picked) return null;
        return await ItemAsync(Id(picked.Id, "reference"), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ArtifactStoreItem>> ListAsync(string? locationId, CancellationToken cancellationToken)
    {
        using var operation = _http.Operation();
        var places = Places();
        if (locationId is not null && !places.Any(place => place.Id == locationId)) throw new ArgumentException($"`{locationId}` is not a place of Google Drive the user connected.", nameof(locationId));
        // The files of each place, by the folder they are in. What `drive.file` lets CodeAlta see there is what the
        // user gave it; a name is looked at here, since Google Drive searches names by their start, not by their end.
        var items = new List<ArtifactStoreItem>();
        foreach (var place in locationId is null ? places.Select(static place => place.Id) : [locationId])
        {
            foreach (var file in await QueryAsync($"trashed = false and mimeType != '{FolderType}' and '{Quote(place)}' in parents", Fields, first: false, cancellationToken).ConfigureAwait(false))
            {
                if (Item(file, null, place) is not { } item) continue;
                items.Add(item);
                // What is listed at the top of the drive is in the folder Google gives that top.
                if (place == Root) Learn(file);
            }
        }

        return items;
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreItem> ReadAsync(string reference, string? revision, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        var id = Id(reference, nameof(reference));
        using var operation = _http.Operation();
        var item = await ItemAsync(id, cancellationToken).ConfigureAwait(false);
        if (revision is not null && revision != item.Revision)
        {
            // An older revision, by its id. Google Drive gives one only while it keeps it, and to who may read the revisions of the file.
            var old = Id(revision, nameof(revision));
            using var kept = await _http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}/{Uri.EscapeDataString(id)}/revisions/{Uri.EscapeDataString(old)}?alt=media"), cancellationToken, headersOnly: true).ConfigureAwait(false);
            if (!kept.IsSuccessStatusCode)
            {
                // A revision Google Drive no longer keeps, or refuses to who may not read the revisions of the file, is
                // one it does not give. A refusal that asks to wait, or says the drive is full, is said as what it is.
                // What Google did not word, as the page of something on the way, says nothing of the revision.
                var refused = kept.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden;
                var what = $"reading the revision `{revision}` of `{item.Name}`";
                var (said, code) = await _http.ReasonAsync(kept, cancellationToken).ConfigureAwait(false);
                if (refused && said is null && code is null) throw new IOException($"Google Drive refused a request without saying why ({what}): run it again.");
                var failure = _http.FailureOf(kept, what, said, code);
                throw refused && failure is FileNotFoundException or UnauthorizedAccessException
                    ? new FileNotFoundException($"Google Drive does not give the revision `{revision}` of `{item.Name}`: it gives an older revision only while it keeps it, and to who may read the revisions of the file.")
                    : failure;
            }

            await _http.CopyBodyAsync(kept, output, cancellationToken).ConfigureAwait(false);
            // What is said of the file beside its zip is said of the file as it is now, not of this revision.
            return new(item.Reference, item.Name) { Revision = revision, LocationId = item.LocationId };
        }

        // The file as it is, which whoever may read it may read. Its revision is the one it had before and after the read:
        // a file that somebody wrote meanwhile is read again by its caller.
        using (var response = await _http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}/{Uri.EscapeDataString(id)}?alt=media&supportsAllDrives=true"), cancellationToken, headersOnly: true).ConfigureAwait(false))
        {
            if (!response.IsSuccessStatusCode) throw await _http.FailureAsync(response, $"reading `{item.Name}`", cancellationToken).ConfigureAwait(false);
            await _http.CopyBodyAsync(response, output, cancellationToken).ConfigureAwait(false);
        }

        var after = await ItemAsync(id, cancellationToken).ConfigureAwait(false);
        return after.Revision == item.Revision ? item : throw new IOException($"`{item.Name}` was written in Google Drive while it was read: run it again.");
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreWriteResult> WriteAsync(ArtifactStoreWrite write, Stream zip, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(zip);
        using var operation = _http.Operation();
        _http.Expect(write.AccountKey);
        if (write.Reference is not { } reference) return await CreateAsync(write, zip, cancellationToken).ConfigureAwait(false);
        var id = Id(reference, nameof(write));
        var before = await ItemAsync(id, cancellationToken).ConfigureAwait(false);
        // Without a revision to compare, nothing says what a write would go over.
        var head = before.Revision ?? throw new InvalidDataException($"Google Drive tells no revision of `{before.Name}`: it cannot be written over what somebody else may have saved.");
        // The check, then the write: Google Drive has no write that is refused when the file changed.
        // A place its writer names is the place the file is in: a file that was moved is not written where it no longer is.
        if (write.LocationId is not null && before.LocationId != write.LocationId)
            throw new ArgumentException($"`{before.Name}` is not in that place of Google Drive any more: name no place to write it where it is.", nameof(write));
        if (head != write.ExpectedRevision) return ArtifactStoreWriteResult.Conflicted(head);
        var (written, ours) = await UploadAsync(HttpMethod.Patch, $"{Upload}/{Uri.EscapeDataString(id)}", () => Metadata(write, name: null, parent: null), zip, id, place: null, cancellationToken).ConfigureAwait(false);
        // Google Drive took the write and its answer was lost, and the file is not what was written any more: somebody
        // wrote after it. The revision of this write is not known, and the one the file has is not taken for it.
        if (!ours) return new(written with { Revision = null }, Conflict: true, CurrentRevision: written.Revision);
        // Google Drive has the write: what follows finds out whether somebody else wrote in between, and no failure of it,
        // nor its caller giving up, takes the write back or hides it.
        try
        {
            using var time = new CancellationTokenSource(AfterWrite);
            var revisions = await RevisionsAsync(id, time.Token).ConfigureAwait(false);
            var (from, to) = (IndexOf(revisions, head), IndexOf(revisions, written.Revision));
            // Both ends of the interval are needed to say anything of what is between them.
            if (from < 0 || to <= from + 1) return new(written);
            var others = revisions.Skip(from + 1).Take(to - from - 1).ToArray();
            foreach (var kept in others.Select(static other => other.Id).Append(written.Revision!))
            {
                try
                {
                    await PinRevisionAsync(id, kept, time.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    // A file holds 200 revisions kept for good: beyond them, Google Drive keeps this one as long as it keeps any.
                }
            }

            return new(written, Conflict: true, CurrentRevision: others[^1].Id);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return new(written);
        }

        static int IndexOf(IReadOnlyList<ArtifactStoreRevision> revisions, string? id)
        {
            for (var index = 0; index < revisions.Count; index++)
            {
                if (revisions[index].Id == id) return index;
            }

            return -1;
        }
    }

    private async ValueTask<ArtifactStoreWriteResult> CreateAsync(ArtifactStoreWrite write, Stream zip, CancellationToken cancellationToken)
    {
        if (!ArtifactName.IsValid(write.Name)) throw new ArgumentException($"`{write.Name}` is not the name of an artifact: lowercase letters, digits and hyphens.", nameof(write));
        var parent = write.LocationId ?? Root;
        if (!Places().Any(place => place.Id == parent)) throw new ArgumentException($"`{parent}` is not a place of Google Drive the user connected.", nameof(write));
        var name = ArtifactName.ToZipFileName(write.Name!);
        // A new artifact is written only when the place has none of that name that CodeAlta can see.
        var query = $"trashed = false and name = '{Quote(name)}' and '{Quote(parent)}' in parents";
        if ((await QueryAsync(query, "id,headRevisionId", first: true, cancellationToken).ConfigureAwait(false)).FirstOrDefault() is { ValueKind: JsonValueKind.Object } same)
            return ArtifactStoreWriteResult.Conflicted(DriveHttp.Text(same, "headRevisionId"));
        // The file has its id before it is made, when Google makes one: an answer that is lost is then found by that id, and by no other file of that name.
        var made = await NewIdAsync(cancellationToken).ConfigureAwait(false);
        var (created, ours) = await UploadAsync(HttpMethod.Post, Upload, () => Metadata(write, name, parent, made), zip, made, parent, cancellationToken, query).ConfigureAwait(false);
        // Google took the write and its answer was lost, and the file holds something else by now: somebody wrote after it.
        if (!ours) return new(created with { Revision = null }, Conflict: true, CurrentRevision: created.Revision);
        // Two writers may each have found the place free: Google Drive keeps two files of one name. It is found now, and said.
        try
        {
            using var time = new CancellationTokenSource(AfterWrite);
            foreach (var other in await QueryAsync(query, "id,headRevisionId", first: false, time.Token).ConfigureAwait(false))
            {
                if (DriveHttp.Text(other, "id") != created.Reference) return new(created, Conflict: true, CurrentRevision: DriveHttp.Text(other, "headRevisionId"));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // The artifact is written: what could not be looked at afterwards changes nothing of that.
        }

        return new(created);
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ArtifactStoreRevision>> ListRevisionsAsync(string reference, int limit, CancellationToken cancellationToken)
    {
        using var operation = _http.Operation();
        var revisions = await RevisionsAsync(Id(reference, nameof(reference)), cancellationToken).ConfigureAwait(false);
        return [.. Enumerable.Reverse(revisions).Take(Math.Max(0, limit))];
    }

    /// <inheritdoc />
    public async ValueTask<Uri?> GetLinkAsync(string reference, string? revision, CancellationToken cancellationToken)
    {
        using var operation = _http.Operation();
        // Google Drive has one address for a file, and none for a revision of it.
        if (revision is not null) return null;
        using var file = await GetAsync(Id(reference, nameof(reference)), cancellationToken).ConfigureAwait(false);
        return DriveHttp.Text(file.RootElement, "webViewLink") is { } link && Uri.TryCreate(link, UriKind.Absolute, out var address) && address.Scheme == Uri.UriSchemeHttps ? address : null;
    }

    /// <inheritdoc />
    public async ValueTask<bool> PinRevisionAsync(string reference, string revision, CancellationToken cancellationToken)
    {
        using var operation = _http.Operation();
        var address = $"{Api}/{Uri.EscapeDataString(Id(reference, nameof(reference)))}/revisions/{Uri.EscapeDataString(Id(revision, nameof(revision)))}?fields=id,keepForever";
        using var pinned = await _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Patch, address) { Content = Json(static writer => writer.WriteBoolean("keepForever", true)) },
            $"keeping the revision `{revision}`", cancellationToken).ConfigureAwait(false);
        return pinned.RootElement.TryGetProperty("keepForever", out var kept) && kept.ValueKind == JsonValueKind.True;
    }

    // The revisions of a file, the oldest first, as Google Drive lists them: all of them, or a failure.
    private async Task<IReadOnlyList<ArtifactStoreRevision>> RevisionsAsync(string id, CancellationToken cancellationToken)
    {
        var revisions = new List<ArtifactStoreRevision>();
        string? page = null;
        for (var pages = 0; ; pages++)
        {
            if (pages == MaximumPages) throw new IOException("Google Drive lists more revisions of the file than CodeAlta reads.");
            var address = $"{Api}/{Uri.EscapeDataString(id)}/revisions?fields={Uri.EscapeDataString("nextPageToken,revisions(id,modifiedTime,keepForever,lastModifyingUser(displayName,emailAddress))")}&pageSize=1000"
                + (page is null ? string.Empty : $"&pageToken={Uri.EscapeDataString(page)}");
            using var listed = await _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, address), "listing the revisions", cancellationToken).ConfigureAwait(false);
            if (listed.RootElement.TryGetProperty("revisions", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in entries.EnumerateArray())
                {
                    if (DriveHttp.Text(entry, "id") is not { Length: > 0 } revision) continue;
                    var author = entry.TryGetProperty("lastModifyingUser", out var user) ? DriveHttp.Text(user, "emailAddress") ?? DriveHttp.Text(user, "displayName") : null;
                    revisions.Add(new(revision, Time(entry)) { Pinned = entry.TryGetProperty("keepForever", out var kept) && kept.ValueKind == JsonValueKind.True, Author = author });
                }
            }

            page = DriveHttp.Text(listed.RootElement, "nextPageToken");
            if (page is null) return revisions;
        }
    }

    // The files a query finds: all of them (a page that holds none may be followed by one that does), or the first one.
    private async Task<IReadOnlyList<JsonElement>> QueryAsync(string query, string fields, bool first, CancellationToken cancellationToken)
    {
        var found = new List<JsonElement>();
        string? page = null;
        for (var pages = 0; ; pages++)
        {
            if (pages == MaximumPages) throw new IOException("Google Drive lists more files than CodeAlta reads in one place.");
            var address = $"{Api}?q={Uri.EscapeDataString(query)}&fields={Uri.EscapeDataString($"nextPageToken,files({fields})")}&pageSize=200&spaces=drive&supportsAllDrives=true&includeItemsFromAllDrives=true"
                + (page is null ? string.Empty : $"&pageToken={Uri.EscapeDataString(page)}");
            using var listed = await _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, address), "listing the files", cancellationToken).ConfigureAwait(false);
            if (listed.RootElement.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                foreach (var file in files.EnumerateArray()) found.Add(file.Clone());
            }

            page = DriveHttp.Text(listed.RootElement, "nextPageToken");
            if (page is null || (first && found.Count > 0)) return found;
        }
    }

    private Task<JsonDocument> GetAsync(string id, CancellationToken cancellationToken)
        => _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}/{Uri.EscapeDataString(id)}?fields={Uri.EscapeDataString(Fields)}&supportsAllDrives=true"), "reading the file", cancellationToken);

    // The artifact a file of the drive is, by its id, with the place it is in. When Google does not give the top of
    // the drive and the folder of the file is no folder the user connected, the file is looked for at the top by its
    // name: "the top is not known" is not "the file is somewhere else".
    private async Task<ArtifactStoreItem> ItemAsync(string id, CancellationToken cancellationToken)
    {
        using var file = await GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (IsTrashed(file.RootElement)) throw new FileNotFoundException($"The file `{id}` of Google Drive is in the bin.");
        var rootId = await RootIdAsync(cancellationToken).ConfigureAwait(false);
        var item = Item(file.RootElement, rootId, null) ?? throw new InvalidDataException($"The file `{id}` of Google Drive is not the zip of an artifact.");
        if (item.LocationId is not null || rootId is not null || DriveHttp.Text(file.RootElement, "name") is not { } name) return item;
        // (A file that tells no folder, as one of a shared drive somebody else owns, is not at the top of this drive.)
        if (!file.RootElement.TryGetProperty("parents", out var folders) || folders.ValueKind != JsonValueKind.Array || folders.GetArrayLength() == 0) return item;
        foreach (var listed in await QueryAsync($"trashed = false and name = '{Quote(name)}' and '{Root}' in parents", "id,parents", first: false, cancellationToken).ConfigureAwait(false))
        {
            // Whatever is listed at the top tells what the top is.
            Learn(listed);
            if (DriveHttp.Text(listed, "id") == id) return item with { LocationId = Root };
        }

        return item;
    }

    // The id Google Drive gives the top of the drive of this sign-in: what a file there has as its folder. An
    // application that is given single files may be refused the top itself: it is then not known, until a file is
    // listed or written there.
    private async Task<string?> RootIdAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _root) is { } root && root.SignIn == _http.SignIn) return root.Id;
        string? id = null;
        using (var top = await _http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}/root?fields=id"), cancellationToken, headersOnly: true).ConfigureAwait(false))
        {
            if (top.IsSuccessStatusCode)
            {
                using var json = await _http.TryReadJsonAsync(top, AfterWrite, cancellationToken).ConfigureAwait(false);
                // (An answer that cannot be read says nothing: it is not kept as "the top is not given".)
                id = json is not null && DriveHttp.Text(json.RootElement, "id") is { Length: > 0 } given ? given : throw new IOException("Google Drive did not say what the top of the drive is: run it again.");
            }
            else if (await RefusesAsync(top, "reading the top of the drive", cancellationToken).ConfigureAwait(false) is { } failure)
            {
                throw failure;
            }
        }

        // (Kept under the sign-in the request was made under, which is the one of the operation.)
        Volatile.Write(ref _root, new(_http.SignIn, id));
        return id;
    }

    // What an answer that did not succeed means for something Google gives some applications and not others: nothing
    // (null) when it refuses that thing itself, which is then done without; else the failure to throw. A sign-in that
    // ended, a request to wait and a drive that fails are failures: they say nothing of what the application is given.
    private async Task<Exception?> RefusesAsync(HttpResponseMessage response, string what, CancellationToken cancellationToken)
    {
        var (said, code) = await _http.ReasonAsync(response, cancellationToken).ConfigureAwait(false);
        // (A refusal Google did not word, as the page of something on the way, says nothing of what Google gives.)
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden && said is null && code is null)
            return new IOException($"Google Drive refused a request without saying why ({what}): run it again.");
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        var failure = _http.FailureOf(response, what, said, code);
        return response.StatusCode == HttpStatusCode.Forbidden && failure is UnauthorizedAccessException ? null : failure;
    }

    // The folder of a file that is at the top of the drive is the top of the drive: learnt when Google did not give it.
    private void Learn(JsonElement file)
    {
        var signIn = _http.SignIn;
        if (Volatile.Read(ref _root) is { Id: not null } known && known.SignIn == signIn) return;
        if (file.TryGetProperty("parents", out var parents) && parents.ValueKind == JsonValueKind.Array && parents.GetArrayLength() > 0 && parents[0].GetString() is { Length: > 0 } top)
            Volatile.Write(ref _root, new(signIn, top));
    }

    // An id for a file that is about to be made, when Google makes one for this application; null when it does not.
    private async Task<string?> NewIdAsync(CancellationToken cancellationToken)
    {
        using var made = await _http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}/generateIds?count=1&space=drive&type=files"), cancellationToken, headersOnly: true).ConfigureAwait(false);
        if (!made.IsSuccessStatusCode)
        {
            // Only a refusal to make ids means that Google makes none for this application: nothing is written yet, and
            // a request to wait or a drive that fails is said, not worked around with a weaker way to find the file.
            return await RefusesAsync(made, "starting to write the artifact", cancellationToken).ConfigureAwait(false) is { } failure ? throw failure : null;
        }

        using var json = await _http.TryReadJsonAsync(made, AfterWrite, cancellationToken).ConfigureAwait(false);
        return json is not null && json.RootElement.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() > 0
            && ids[0].ValueKind == JsonValueKind.String && ids[0].GetString() is { Length: > 0 and <= 512 } id && id is not ("." or "..")
            && !id.Any(static character => character is '/' or '\\' or '?' or '#' or '%' || char.IsWhiteSpace(character) || char.IsControl(character))
            ? id
            : throw new IOException("Google Drive did not give the id of the file it is about to make: run it again.");
    }

    // Writes a file in two requests, as Google Drive takes a file of any size: what it is, then its bytes at the address the first
    // answer gives. Once Google Drive took the bytes, what it says of the file is read whatever the caller does, within
    // a time of its own. When that answer is lost, the file is asked for, and is the one of this write when it holds
    // the bytes that were written: it is said (`Ours`) when it does not, since somebody then wrote after this write.
    private async Task<(ArtifactStoreItem Item, bool Ours)> UploadAsync(HttpMethod method, string address, Func<HttpContent> metadata, Stream zip, string? id, string? place, CancellationToken cancellationToken,
        string? sameName = null)
    {
        var start = zip.Position;
        var length = zip.Length - start;
        // Asked before anything is written: nothing but the answer of the write is waited for after it.
        var rootId = await RootIdAsync(cancellationToken).ConfigureAwait(false);
        Uri session;
        using (var begun = await _http.SendAsync(() =>
               {
                   // (A request that is sent again is made again, with its content.)
                   var request = new HttpRequestMessage(method, $"{address}?uploadType=resumable&supportsAllDrives=true&fields={Uri.EscapeDataString(Fields)}") { Content = metadata() };
                   request.Headers.TryAddWithoutValidation("X-Upload-Content-Type", "application/zip");
                   request.Headers.TryAddWithoutValidation("X-Upload-Content-Length", length.ToString(CultureInfo.InvariantCulture));
                   return request;
               }, cancellationToken, headersOnly: true).ConfigureAwait(false))
        {
            if (!begun.IsSuccessStatusCode) throw await _http.FailureAsync(begun, "starting to write the artifact", cancellationToken).ConfigureAwait(false);
            // The bytes go where Google says, and nowhere else: an address of its upload service.
            session = begun.Headers.Location is { IsAbsoluteUri: true, Scheme: "https", Host: "www.googleapis.com" } location
                ? location
                : throw new IOException("Google Drive did not say where to write the artifact.");
        }

        using var response = await _http.SendAsync(() =>
        {
            zip.Position = start;
            return new HttpRequestMessage(HttpMethod.Put, session) { Content = new LeaveOpenContent(zip, length, "application/zip") };
        }, cancellationToken, headersOnly: true).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw await _http.FailureAsync(response, "writing the artifact", cancellationToken).ConfigureAwait(false);
        using (var written = await _http.TryReadJsonAsync(response, AfterWrite, CancellationToken.None).ConfigureAwait(false))
        {
            if (written is not null && Item(written.RootElement, rootId, place) is { } told && (id is null || told.Reference == id))
            {
                // The answer is taken when it tells the revision that was made and, for a file whose place is not
                // known from its caller, the folder it is in. One that names the file and no more is completed below.
                if (told.Revision is { Length: > 0 } && (place is not null || written.RootElement.TryGetProperty("parents", out _)))
                {
                    if (place == Root) Learn(written.RootElement);
                    return (told, true);
                }

                id ??= told.Reference;
            }
        }

        // The answer was lost; the write was not. The file is found by its id, or by its name where it was made, and
        // by its bytes: what holds other bytes is not what was written here.
        using var time = new CancellationTokenSource(AfterWrite);
        try
        {
            zip.Position = start;
            var sum = Convert.ToHexStringLower(await MD5.HashDataAsync(zip, time.Token).ConfigureAwait(false));
            if (id is not null)
            {
                using var file = await GetAsync(id, time.Token).ConfigureAwait(false);
                // (The file that was asked for, and no other. One that tells no revision is not known to be this write.)
                if (Item(file.RootElement, rootId, place) is { } now && now.Reference == id)
                {
                    var ours = now.Revision is { Length: > 0 } && DriveHttp.Text(file.RootElement, "md5Checksum") == sum;
                    if (ours && place == Root) Learn(file.RootElement);
                    return (now, ours);
                }
            }
            else if (sameName is not null)
            {
                foreach (var file in await QueryAsync(sameName, Fields, first: false, time.Token).ConfigureAwait(false))
                {
                    if (DriveHttp.Text(file, "md5Checksum") == sum && Item(file, rootId, place) is { } made)
                    {
                        if (place == Root) Learn(file);
                        return (made, true);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            throw new IOException($"Google Drive wrote the artifact and did not say what it wrote: `alta artifact store list {StoreId}` gives it.", exception);
        }

        throw new IOException($"Google Drive wrote the artifact and did not say what it wrote: `alta artifact store list {StoreId}` gives it.");
    }

    // What a file is, for Google Drive: its name and its folder when it is new, and what a catalog reads beside the zip.
    private static HttpContent Metadata(ArtifactStoreWrite write, string? name, string? parent, string? id = null) => Json(writer =>
    {
        if (id is not null) writer.WriteString("id", id);
        if (name is not null) writer.WriteString("name", name);
        if (parent is not null)
        {
            writer.WriteStartArray("parents");
            writer.WriteStringValue(parent);
            writer.WriteEndArray();
        }

        writer.WriteString("mimeType", "application/zip");
        writer.WriteStartObject("appProperties");
        Property(writer, "codealtaArtifactId", write.ArtifactId);
        Property(writer, "codealtaType", write.Type);
        Property(writer, "codealtaTitle", write.Title);
        writer.WriteEndObject();
    });

    // A property of an application holds 124 bytes with its name: a longer text is cut, between two characters.
    private static void Property(Utf8JsonWriter writer, string name, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        var room = 124 - Encoding.UTF8.GetByteCount(name);
        while (Encoding.UTF8.GetByteCount(value) > room) value = value[..^(char.IsLowSurrogate(value[^1]) && value.Length > 1 ? 2 : 1)];
        writer.WriteString(name, value);
    }

    private static HttpContent Json(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        var content = new ByteArrayContent(buffer.ToArray());
        content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
        return content;
    }

    private static bool IsTrashed(JsonElement file) => file.TryGetProperty("trashed", out var trashed) && trashed.ValueKind == JsonValueKind.True;

    // The artifact a file of the drive is; null for what is none (another name, a folder, a document of Google).
    // Its place is the one it is listed in, else the top of the drive or a connected folder when it is in one, else none.
    private ArtifactStoreItem? Item(JsonElement file, string? rootId, string? place)
    {
        if (DriveHttp.Text(file, "id") is not { Length: > 0 } id || !ArtifactName.TryFromZipFileName(DriveHttp.Text(file, "name"), out var name)) return null;
        if (DriveHttp.Text(file, "mimeType") is { } type && type.StartsWith(GoogleType, StringComparison.Ordinal)) return null;
        var properties = file.TryGetProperty("appProperties", out var given) ? given : default;
        var parent = file.TryGetProperty("parents", out var parents) && parents.ValueKind == JsonValueKind.Array && parents.GetArrayLength() > 0 ? parents[0].GetString() : null;
        return new(id, name)
        {
            Revision = DriveHttp.Text(file, "headRevisionId"),
            LocationId = place ?? (parent is null ? null : parent == rootId ? Root : _http.Locations.Any(connected => connected.Id == parent) ? parent : null),
            ModifiedAt = Time(file),
            Size = long.TryParse(DriveHttp.Text(file, "size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : null,
            ArtifactId = DriveHttp.Text(properties, "codealtaArtifactId"),
            Type = DriveHttp.Text(properties, "codealtaType"),
            Title = DriveHttp.Text(properties, "codealtaTitle"),
        };
    }

    private sealed record TopOfDrive(string SignIn, string? Id);

    private static DateTimeOffset? Time(JsonElement element)
        => DateTimeOffset.TryParse(DriveHttp.Text(element, "modifiedTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    // The id of a file or of a revision, which Google gives and does not describe: anything that is one part of an address.
    private static string Id(string? value, string parameter)
        => value is { Length: > 0 and <= 512 } and not ("." or "..") && !value.Any(static character => character is '/' or '\\' or '?' or '#' or '%' || char.IsWhiteSpace(character) || char.IsControl(character))
            ? value
            : throw new ArgumentException($"`{value}` is not the id of a file or of a revision of Google Drive.", parameter);

    // A text inside the quotes of a query of Google Drive.
    private static string Quote(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
}
