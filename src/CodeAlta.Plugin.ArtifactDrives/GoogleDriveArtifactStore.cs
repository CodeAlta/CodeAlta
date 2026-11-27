using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Plugins.Abstractions;
using CodeAlta.SignInClients;

namespace CodeAlta.Plugin.ArtifactDrives;

/// <summary>
/// Keeps artifacts in the Google Drive of the user, each as one zip that is updated in its place. CodeAlta asks for the
/// scope <c>drive.file</c> and no other: it reaches the files it created, and the files and folders the user gave it in
/// the Picker of Google, never the rest of the drive. The revision of an artifact is the head revision of its file.
/// Google Drive cannot refuse and write in one step: the head revision is checked, the file is written, and its
/// revisions are read again; when somebody else wrote in between, both revisions are kept for good and the write says so.
/// </summary>
internal sealed class GoogleDriveArtifactStore : IArtifactStore
{
    /// <summary>The id of the store.</summary>
    public const string StoreId = "google-drive";

    /// <summary>The id of the place a new artifact goes to when no folder is named: the top of the drive of the user.</summary>
    public const string Root = "root";

    private const string Api = "https://www.googleapis.com/drive/v3/files";
    private const string Upload = "https://www.googleapis.com/upload/drive/v3/files";
    private const string Fields = "id,name,headRevisionId,modifiedTime,size,parents,appProperties,trashed,webViewLink";
    private const string FolderType = "application/vnd.google-apps.folder";
    private const int MaximumPages = 20;

    private readonly DriveHttp _http;
    private readonly GooglePicker? _picker;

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
        // A refresh token is given to an installed application that asks for it, the first time the user agrees.
        AuthorizationParameters = new Dictionary<string, string> { ["access_type"] = "offline", ["prompt"] = "consent" },
    };

    private DriveAccount Account => _http.Account;

    /// <inheritdoc />
    public ValueTask<ArtifactStoreStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        if (!Account.IsRegistered) return new(new ArtifactStoreStatus(false, "This build of CodeAlta is not registered at Google: Google Drive cannot be used with it."));
        if (!Account.IsSignedIn) return new(new ArtifactStoreStatus(false, $"Nobody is signed in to Google on this computer: the user connects it (`alta artifact store connect {StoreId}`)."));
        return new(new ArtifactStoreStatus(true) { Account = Account.Account, Locations = Places() });
    }

    // The places an artifact goes to: the top of the drive, where CodeAlta sees the files it created, then the folders the user gave it.
    private IReadOnlyList<ArtifactStoreLocation> Places() => [new(Root, "My Drive (what CodeAlta put there)"), .. Account.Locations];

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreLocation?> ConnectAsync(string? location, CancellationToken cancellationToken)
    {
        if (location is not null && location != Root) throw new ArgumentException("A folder of Google Drive is chosen by the user in the Picker of Google: give no place, or `root` to sign in only.", nameof(location));
        // The user signs in, in the browser; then chooses a folder, when this build can show the Picker.
        var token = await Account.GetAccessTokenAsync(interactive: true, cancellationToken).ConfigureAwait(false);
        if (location == Root || _picker is null) return Places()[0];
        if (await _picker.PickAsync(token, folders: true, cancellationToken).ConfigureAwait(false) is not { } picked) return null;
        var place = new ArtifactStoreLocation(Id(picked.Id, nameof(location)), picked.Name);
        Account.Connect(place);
        return place;
    }

    /// <inheritdoc />
    public ValueTask DisconnectAsync(string locationId, CancellationToken cancellationToken)
    {
        if (locationId != Root) Account.Disconnect(locationId);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask SignOutAsync(CancellationToken cancellationToken)
    {
        Account.SignOut();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreItem?> PickAsync(CancellationToken cancellationToken)
    {
        if (_picker is null) throw new IOException("This build of CodeAlta has no key for the Picker of Google: a file of the drive cannot be chosen with it.");
        var token = await Account.GetAccessTokenAsync(interactive: true, cancellationToken).ConfigureAwait(false);
        if (await _picker.PickAsync(token, folders: false, cancellationToken).ConfigureAwait(false) is not { } picked) return null;
        using var file = await GetAsync(Id(picked.Id, "reference"), cancellationToken).ConfigureAwait(false);
        return Item(file.RootElement, null) ?? throw new InvalidDataException($"`{picked.Name}` is not the zip of an artifact: its name ends with {ArtifactArchive.FileSuffix}.");
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ArtifactStoreItem>> ListAsync(string? locationId, CancellationToken cancellationToken)
    {
        if (locationId is not null && !Places().Any(place => place.Id == locationId)) throw new ArgumentException($"`{locationId}` is not a place of Google Drive the user connected.", nameof(locationId));
        // What `drive.file` lets CodeAlta see, and nothing else: the query is over the files the user gave it.
        var query = $"trashed = false and name contains '{ArtifactArchive.FileSuffix}'" + (locationId is null ? string.Empty : $" and '{Quote(locationId)}' in parents");
        var items = new List<ArtifactStoreItem>();
        string? page = null;
        for (var pages = 0; pages < MaximumPages; pages++)
        {
            var address = $"{Api}?q={Uri.EscapeDataString(query)}&fields={Uri.EscapeDataString($"nextPageToken,files({Fields})")}&pageSize=200&spaces=drive&supportsAllDrives=true&includeItemsFromAllDrives=true"
                + (page is null ? string.Empty : $"&pageToken={Uri.EscapeDataString(page)}");
            using var listed = await _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, address), "listing the artifacts", cancellationToken).ConfigureAwait(false);
            if (listed.RootElement.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                foreach (var file in files.EnumerateArray())
                {
                    if (Item(file, locationId) is { } item) items.Add(item);
                }
            }

            page = DriveHttp.Text(listed.RootElement, "nextPageToken");
            if (page is null) break;
        }

        return items;
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreItem> ReadAsync(string reference, string? revision, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        var id = Id(reference, nameof(reference));
        using var file = await GetAsync(id, cancellationToken).ConfigureAwait(false);
        var item = Item(file.RootElement, null) ?? throw new InvalidDataException($"The file `{reference}` of Google Drive is not the zip of an artifact.");
        // The bytes of one revision, by its id: what is read is the revision that is told, whatever is written meanwhile.
        var read = revision is null ? item.Revision ?? throw new InvalidDataException($"Google Drive tells no revision of `{item.Name}`: it is not a file it keeps as one.") : Id(revision, nameof(revision));
        using var response = await _http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}/{id}/revisions/{read}?alt=media"), cancellationToken, headersOnly: true).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw await _http.FailureAsync(response, $"reading the revision `{read}` of `{item.Name}`", cancellationToken).ConfigureAwait(false);
        await using (var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await body.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        return item with { Revision = read };
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreWriteResult> WriteAsync(ArtifactStoreWrite write, Stream zip, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(zip);
        if (write.Reference is not { } reference) return await CreateAsync(write, zip, cancellationToken).ConfigureAwait(false);
        var id = Id(reference, nameof(write));
        using var before = await GetAsync(id, cancellationToken).ConfigureAwait(false);
        var head = DriveHttp.Text(before.RootElement, "headRevisionId");
        if (Item(before.RootElement, null) is null) throw new InvalidDataException($"The file `{reference}` of Google Drive is not the zip of an artifact.");
        // The check, then the write: Google Drive has no write that is refused when the file changed.
        if (head != write.ExpectedRevision) return ArtifactStoreWriteResult.Conflicted(head);
        using var written = await UploadAsync(HttpMethod.Patch, $"{Upload}/{id}", () => Metadata(write, name: null, parent: null), zip, cancellationToken).ConfigureAwait(false);
        var item = Item(written.RootElement, null) ?? throw new IOException("Google Drive did not give the file it wrote.");
        // What was written between the check and the write is found now: nothing of it is lost, and it is said.
        var others = (await RevisionsAsync(id, cancellationToken).ConfigureAwait(false)).SkipWhile(revision => revision.Id != head).Skip(1).Where(revision => revision.Id != item.Revision).ToArray();
        if (others.Length == 0 || head is null) return new(item);
        foreach (var kept in others.Select(static other => other.Id).Append(item.Revision!)) await PinRevisionAsync(id, kept, cancellationToken).ConfigureAwait(false);
        return new(item, Conflict: true, CurrentRevision: others[^1].Id);
    }

    private async ValueTask<ArtifactStoreWriteResult> CreateAsync(ArtifactStoreWrite write, Stream zip, CancellationToken cancellationToken)
    {
        if (!ArtifactName.IsValid(write.Name)) throw new ArgumentException($"`{write.Name}` is not the name of an artifact: lowercase letters, digits and hyphens.", nameof(write));
        var parent = write.LocationId ?? Root;
        if (!Places().Any(place => place.Id == parent)) throw new ArgumentException($"`{parent}` is not a place of Google Drive the user connected.", nameof(write));
        var name = ArtifactName.ToZipFileName(write.Name!);
        // A new artifact is written only when the place has none of that name that CodeAlta can see.
        var query = $"trashed = false and name = '{Quote(name)}' and '{Quote(parent)}' in parents";
        using (var same = await _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}?q={Uri.EscapeDataString(query)}&fields={Uri.EscapeDataString("files(id,headRevisionId)")}&pageSize=1&supportsAllDrives=true&includeItemsFromAllDrives=true"),
                   "looking for an artifact of that name", cancellationToken).ConfigureAwait(false))
        {
            if (same.RootElement.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array && files.GetArrayLength() > 0)
                return ArtifactStoreWriteResult.Conflicted(DriveHttp.Text(files[0], "headRevisionId"));
        }

        using var created = await UploadAsync(HttpMethod.Post, Upload, () => Metadata(write, name, parent), zip, cancellationToken).ConfigureAwait(false);
        return new(Item(created.RootElement, parent) ?? throw new IOException("Google Drive did not give the file it wrote."));
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ArtifactStoreRevision>> ListRevisionsAsync(string reference, int limit, CancellationToken cancellationToken)
    {
        var revisions = await RevisionsAsync(Id(reference, nameof(reference)), cancellationToken).ConfigureAwait(false);
        return [.. revisions.Reverse().Take(Math.Max(0, limit))];
    }

    /// <inheritdoc />
    public async ValueTask<Uri?> GetLinkAsync(string reference, string? revision, CancellationToken cancellationToken)
    {
        // Google Drive has one address for a file: its revisions are reached from it, by whoever has access.
        using var file = await GetAsync(Id(reference, nameof(reference)), cancellationToken).ConfigureAwait(false);
        return DriveHttp.Text(file.RootElement, "webViewLink") is { } link && Uri.TryCreate(link, UriKind.Absolute, out var address) && address.Scheme == Uri.UriSchemeHttps ? address : null;
    }

    /// <inheritdoc />
    public async ValueTask<bool> PinRevisionAsync(string reference, string revision, CancellationToken cancellationToken)
    {
        var address = $"{Api}/{Id(reference, nameof(reference))}/revisions/{Id(revision, nameof(revision))}?fields=id,keepForever";
        using var pinned = await _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Patch, address) { Content = Json(static writer => writer.WriteBoolean("keepForever", true)) },
            $"keeping the revision `{revision}`", cancellationToken).ConfigureAwait(false);
        return pinned.RootElement.TryGetProperty("keepForever", out var kept) && kept.ValueKind == JsonValueKind.True;
    }

    // The revisions of a file, the oldest first, as Google Drive lists them.
    private async Task<IReadOnlyList<ArtifactStoreRevision>> RevisionsAsync(string id, CancellationToken cancellationToken)
    {
        var revisions = new List<ArtifactStoreRevision>();
        string? page = null;
        for (var pages = 0; pages < MaximumPages; pages++)
        {
            var address = $"{Api}/{id}/revisions?fields={Uri.EscapeDataString("nextPageToken,revisions(id,modifiedTime,keepForever,lastModifyingUser(displayName,emailAddress))")}&pageSize=200"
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
            if (page is null) break;
        }

        return revisions;
    }

    private Task<JsonDocument> GetAsync(string id, CancellationToken cancellationToken)
        => _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Api}/{id}?fields={Uri.EscapeDataString(Fields)}&supportsAllDrives=true"), "reading the file", cancellationToken);

    // Writes a file in two requests, as Google Drive takes a file of any size: what it is, then its bytes at the address the first answer gives.
    private async Task<JsonDocument> UploadAsync(HttpMethod method, string address, Func<HttpContent> metadata, Stream zip, CancellationToken cancellationToken)
    {
        var start = zip.Position;
        var length = zip.Length - start;
        Uri session;
        using (var begun = await _http.SendAsync(() =>
               {
                   // (A request that is sent again is made again, with its content.)
                   var request = new HttpRequestMessage(method, $"{address}?uploadType=resumable&supportsAllDrives=true&fields={Uri.EscapeDataString(Fields)}") { Content = metadata() };
                   request.Headers.TryAddWithoutValidation("X-Upload-Content-Type", "application/zip");
                   request.Headers.TryAddWithoutValidation("X-Upload-Content-Length", length.ToString(CultureInfo.InvariantCulture));
                   return request;
               }, cancellationToken).ConfigureAwait(false))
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
            return new HttpRequestMessage(HttpMethod.Put, session) { Content = new LeaveOpenContent(zip, length) };
        }, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw await _http.FailureAsync(response, "writing the artifact", cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (JsonException exception)
        {
            throw new IOException("Google Drive wrote the artifact and did not say what it wrote.", exception);
        }
    }

    // What a file is, for Google Drive: its name and its folder when it is new, and what a catalog reads beside the zip.
    private static HttpContent Metadata(ArtifactStoreWrite write, string? name, string? parent) => Json(writer =>
    {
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

    // The artifact a file of the drive is; null for a file that is none (another name, a folder, a file in the bin).
    private ArtifactStoreItem? Item(JsonElement file, string? locationId)
    {
        if (DriveHttp.Text(file, "id") is not { Length: > 0 } id || !ArtifactName.TryFromZipFileName(DriveHttp.Text(file, "name"), out var name)) return null;
        if (file.TryGetProperty("trashed", out var trashed) && trashed.ValueKind == JsonValueKind.True) return null;
        var properties = file.TryGetProperty("appProperties", out var given) ? given : default;
        // The place: the connected folder the file is in, else the top of the drive, where what CodeAlta created is seen.
        var parent = file.TryGetProperty("parents", out var parents) && parents.ValueKind == JsonValueKind.Array && parents.GetArrayLength() > 0 ? parents[0].GetString() : null;
        return new(id, name)
        {
            Revision = DriveHttp.Text(file, "headRevisionId"),
            LocationId = locationId ?? (Account.Locations.Any(place => place.Id == parent) ? parent : Root),
            ModifiedAt = Time(file),
            Size = long.TryParse(DriveHttp.Text(file, "size"), NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : null,
            ArtifactId = DriveHttp.Text(properties, "codealtaArtifactId"),
            Type = DriveHttp.Text(properties, "codealtaType"),
            Title = DriveHttp.Text(properties, "codealtaTitle"),
        };
    }

    private static DateTimeOffset? Time(JsonElement element)
        => DateTimeOffset.TryParse(DriveHttp.Text(element, "modifiedTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    // The id of a file or of a revision, as Google writes them: what goes into an address is letters, digits, `-` and `_`.
    private static string Id(string? value, string parameter)
        => value is { Length: > 0 and <= 128 } && value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
            ? value
            : throw new ArgumentException($"`{value}` is not the id of a file or of a revision of Google Drive.", parameter);

    // A text inside the quotes of a query of Google Drive.
    private static string Quote(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);

    // The bytes of a stream that belongs to the host: sent from where it is, and left open.
    private sealed class LeaveOpenContent(Stream stream, long length) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) => stream.CopyToAsync(target);

        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken cancellationToken) => stream.CopyToAsync(target, cancellationToken);

        protected override bool TryComputeLength(out long computed)
        {
            computed = length;
            return true;
        }
    }
}
