using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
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
/// The revision of an artifact is the tag Microsoft gives its file (its eTag), and a write names the tag its writer
/// read: Microsoft refuses it in the same step when the file has another (<c>If-Match</c>), so nothing somebody else
/// saved is written over. An older revision is named by the id of its version.
/// </summary>
internal sealed class Microsoft365ArtifactStore : IArtifactStore
{
    /// <summary>The id of the store.</summary>
    public const string StoreId = "microsoft-365";

    /// <summary>The id of the one place of the store: the folder of the application in the drive of the user.</summary>
    public const string AppFolder = "approot";

    /// <summary>The largest zip written in one request; a larger one is written in parts.</summary>
    internal const long SimpleUploadBytes = 4L * 1024 * 1024;

    /// <summary>The size of a part: a multiple of 320 KiB, as Microsoft asks.</summary>
    internal const int PartBytes = 32 * 320 * 1024;
    private const string Graph = "https://graph.microsoft.com/v1.0";
    private const string Root = Graph + "/me/drive/special/approot";
    private const string Select = "$select=id,name,eTag,size,lastModifiedDateTime,parentReference,webUrl,file,folder";
    private const int MaximumPages = 20;

    private readonly DriveHttp _http;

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
        if (!Account.IsRegistered) return new(new ArtifactStoreStatus(false, "This build of CodeAlta is not registered at Microsoft: Microsoft 365 cannot be used with it."));
        if (Account.Unreadable is { } unreadable) return new(new ArtifactStoreStatus(false, unreadable));
        if (!Account.IsSignedIn) return new(new ArtifactStoreStatus(false, $"Nobody is signed in to Microsoft on this computer: the user connects it (`alta artifact store connect {StoreId}`)."));
        return new(new ArtifactStoreStatus(true) { Account = Account.Account, Locations = Places });
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreLocation?> ConnectAsync(string? location, CancellationToken cancellationToken)
    {
        if (location is not null && location != AppFolder) throw new ArgumentException($"Microsoft 365 keeps the artifacts of CodeAlta in one place, the folder of the application: give no place, or `{AppFolder}`.", nameof(location));
        // The user signs in, in the browser; the folder of the application is made by Microsoft when it is first asked for.
        await Account.GetAccessTokenAsync(interactive: true, cancellationToken).ConfigureAwait(false);
        using var folder = await _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{Root}?$select=id,name"), "reading the folder of the application", cancellationToken).ConfigureAwait(false);
        return Places[0];
    }

    /// <inheritdoc />
    public async ValueTask SignOutAsync(CancellationToken cancellationToken) => await Account.SignOutAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ArtifactStoreItem>> ListAsync(string? locationId, CancellationToken cancellationToken)
    {
        if (locationId is not null && locationId != AppFolder) throw new ArgumentException($"`{locationId}` is not a place of Microsoft 365 the user connected.", nameof(locationId));
        var items = new List<ArtifactStoreItem>();
        var address = $"{Root}/children?{Select}&$top=200";
        for (var pages = 0; pages < MaximumPages; pages++)
        {
            var page = address;
            using var listed = await _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, page), "listing the artifacts", cancellationToken).ConfigureAwait(false);
            if (listed.RootElement.TryGetProperty("value", out var children) && children.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in children.EnumerateArray())
                {
                    if (Item(child) is { } item) items.Add(item);
                }
            }

            // The next page is one of Microsoft Graph, or there is none: the token goes to no other host.
            if (DriveHttp.Text(listed.RootElement, "@odata.nextLink") is not { } next || !next.StartsWith(Graph + "/", StringComparison.Ordinal)) break;
            address = next;
        }

        return items;
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreItem> ReadAsync(string reference, string? revision, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        var address = Address(reference, nameof(reference));
        using var file = await GetAsync(address, cancellationToken).ConfigureAwait(false);
        var item = Item(file.RootElement) ?? throw new InvalidDataException($"The file `{reference}` of Microsoft 365 is not the zip of an artifact.");
        // The file as it is, or one of its versions by the id Microsoft gives it.
        var content = revision is null || revision == item.Revision ? $"{address}/content" : $"{address}/versions/{Uri.EscapeDataString(Version(revision))}/content";
        await DownloadAsync(content, output, $"reading `{item.Name}`", cancellationToken).ConfigureAwait(false);
        return revision is null ? item : item with { Revision = revision };
    }

    /// <inheritdoc />
    public async ValueTask<ArtifactStoreWriteResult> WriteAsync(ArtifactStoreWrite write, Stream zip, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(zip);
        string address;
        string? tag;
        if (write.Reference is { } reference)
        {
            address = Address(reference, nameof(write));
            // A tag is needed to write over a file: Microsoft compares it with the one the file has, in the write itself.
            tag = write.ExpectedRevision is { Length: > 0 } expected ? expected : throw new ArgumentException("A new revision of an artifact names the revision its writer read.", nameof(write));
        }
        else
        {
            if (write.LocationId is not null and not AppFolder) throw new ArgumentException($"`{write.LocationId}` is not a place of Microsoft 365 the user connected.", nameof(write));
            if (!ArtifactName.IsValid(write.Name)) throw new ArgumentException($"`{write.Name}` is not the name of an artifact: lowercase letters, digits and hyphens.", nameof(write));
            address = $"{Root}:/{Uri.EscapeDataString(ArtifactName.ToZipFileName(write.Name!))}:";
            tag = null;
        }

        var start = zip.Position;
        var length = zip.Length - start;
        using var response = length <= SimpleUploadBytes
            ? await _http.SendAsync(() =>
            {
                zip.Position = start;
                // A new artifact never takes the place of a file of that name: Microsoft refuses it.
                var request = new HttpRequestMessage(HttpMethod.Put, $"{address}/content{(tag is null ? "?@microsoft.graph.conflictBehavior=fail" : string.Empty)}")
                {
                    Content = new LeaveOpenContent(zip, length, "application/zip"),
                };
                if (tag is not null) request.Headers.TryAddWithoutValidation("If-Match", tag);
                return request;
            }, cancellationToken).ConfigureAwait(false)
            : await UploadInPartsAsync(address, tag, zip, start, length, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
        {
            // Somebody else wrote: what the file is now is told, and nothing of it changed.
            return ArtifactStoreWriteResult.Conflicted(await CurrentTagAsync(address, cancellationToken).ConfigureAwait(false));
        }

        if (!response.IsSuccessStatusCode) throw await _http.FailureAsync(response, "writing the artifact", cancellationToken).ConfigureAwait(false);
        // Microsoft has the write: what it says of the file is read whatever its caller does meanwhile.
        try
        {
            using var written = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(CancellationToken.None).ConfigureAwait(false));
            return new(Item(written.RootElement) ?? throw new IOException("Microsoft 365 did not give the file it wrote."));
        }
        catch (JsonException exception)
        {
            throw new IOException("Microsoft 365 wrote the artifact and did not say what it wrote.", exception);
        }
    }

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<ArtifactStoreRevision>> ListRevisionsAsync(string reference, int limit, CancellationToken cancellationToken)
    {
        var address = Address(reference, nameof(reference));
        using var file = await GetAsync(address, cancellationToken).ConfigureAwait(false);
        var tag = DriveHttp.Text(file.RootElement, "eTag");
        using var listed = await _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{address}/versions?$top={Math.Clamp(limit, 1, 200)}"), "listing the versions", cancellationToken).ConfigureAwait(false);
        var revisions = new List<ArtifactStoreRevision>();
        if (listed.RootElement.TryGetProperty("value", out var versions) && versions.ValueKind == JsonValueKind.Array)
        {
            foreach (var version in versions.EnumerateArray())
            {
                if (DriveHttp.Text(version, "id") is not { Length: > 0 } id) continue;
                var author = version.TryGetProperty("lastModifiedBy", out var by) && by.TryGetProperty("user", out var user) ? DriveHttp.Text(user, "email") ?? DriveHttp.Text(user, "displayName") : null;
                // The latest version is the file as it is: it is named as the file is, by its tag.
                revisions.Add(new(revisions.Count == 0 && tag is not null ? tag : id, Time(version)) { Author = author });
                if (revisions.Count == limit) break;
            }
        }

        return revisions;
    }

    /// <inheritdoc />
    public async ValueTask<Uri?> GetLinkAsync(string reference, string? revision, CancellationToken cancellationToken)
    {
        // Microsoft has one address for a file, and none for a version of it.
        if (revision is not null) return null;
        using var file = await GetAsync(Address(reference, nameof(reference)), cancellationToken).ConfigureAwait(false);
        return DriveHttp.Text(file.RootElement, "webUrl") is { } link && Uri.TryCreate(link, UriKind.Absolute, out var address) && address.Scheme == Uri.UriSchemeHttps ? address : null;
    }

    private Task<JsonDocument> GetAsync(string address, CancellationToken cancellationToken)
        => _http.JsonAsync(() => new HttpRequestMessage(HttpMethod.Get, $"{address}?{Select}"), "reading the file", cancellationToken);

    private async Task<string?> CurrentTagAsync(string address, CancellationToken cancellationToken)
    {
        try
        {
            using var file = await GetAsync(address, cancellationToken).ConfigureAwait(false);
            return DriveHttp.Text(file.RootElement, "eTag");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    // Reads the bytes of a file. Microsoft answers with the address they are at, which is good for a short time and
    // needs no token: the token of the user is not sent there.
    private async Task DownloadAsync(string address, Stream output, string what, CancellationToken cancellationToken)
    {
        using var response = await _http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, address), cancellationToken, headersOnly: true).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Found or HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect && response.Headers.Location is { IsAbsoluteUri: true, Scheme: "https" } elsewhere)
        {
            using var content = await _http.PlainAsync(() => new HttpRequestMessage(HttpMethod.Get, elsewhere), cancellationToken, headersOnly: true).ConfigureAwait(false);
            if (!content.IsSuccessStatusCode) throw await _http.FailureAsync(content, what, cancellationToken).ConfigureAwait(false);
            await _http.CopyBodyAsync(content, output, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!response.IsSuccessStatusCode) throw await _http.FailureAsync(response, what, cancellationToken).ConfigureAwait(false);
        await _http.CopyBodyAsync(response, output, cancellationToken).ConfigureAwait(false);
    }

    // Writes a large file in parts, at an address Microsoft gives for it, which needs no token. The tag its writer read
    // is checked when the upload starts.
    private async Task<HttpResponseMessage> UploadInPartsAsync(string address, string? tag, Stream zip, long start, long length, CancellationToken cancellationToken)
    {
        var begun = await _http.SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"{address}/createUploadSession")
            {
                Content = new StringContent($$"""{ "item": { "@microsoft.graph.conflictBehavior": "{{(tag is null ? "fail" : "replace")}}" } }""", Encoding.UTF8, "application/json"),
            };
            if (tag is not null) request.Headers.TryAddWithoutValidation("If-Match", tag);
            return request;
        }, cancellationToken).ConfigureAwait(false);
        if (!begun.IsSuccessStatusCode) return begun;
        Uri session;
        using (begun)
        {
            using var json = JsonDocument.Parse(await begun.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
            session = DriveHttp.Text(json.RootElement, "uploadUrl") is { } url && Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps
                ? parsed
                : throw new IOException("Microsoft 365 did not say where to write the artifact.");
        }

        var buffer = new byte[PartBytes];
        for (long sent = 0; ;)
        {
            zip.Position = start + sent;
            var count = await zip.ReadAtLeastAsync(buffer.AsMemory(0, (int)Math.Min(PartBytes, length - sent)), (int)Math.Min(PartBytes, length - sent), throwOnEndOfStream: true, cancellationToken).ConfigureAwait(false);
            var from = sent;
            var part = await _http.PlainAsync(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Put, session) { Content = new ByteArrayContent(buffer, 0, count) };
                request.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, from + count - 1, length);
                return request;
            }, cancellationToken).ConfigureAwait(false);
            sent += count;
            // The answer to the last part is the file; to the others, what is still expected.
            if (sent >= length || !part.IsSuccessStatusCode) return part;
            part.Dispose();
        }
    }

    // The artifact a file of the drive is; null for what is none (another name, a folder).
    private static ArtifactStoreItem? Item(JsonElement file)
    {
        if (DriveHttp.Text(file, "id") is not { Length: > 0 } id || file.TryGetProperty("folder", out _) || !ArtifactName.TryFromZipFileName(DriveHttp.Text(file, "name"), out var name)) return null;
        if (!file.TryGetProperty("parentReference", out var parent) || DriveHttp.Text(parent, "driveId") is not { Length: > 0 } drive) return null;
        return new($"{drive}/{id}", name)
        {
            Revision = DriveHttp.Text(file, "eTag"),
            LocationId = AppFolder,
            ModifiedAt = Time(file),
            Size = file.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) ? bytes : null,
        };
    }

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

    private static bool IsId(string value) => value is { Length: > 0 and <= 256 } && value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '!' or '-' or '_' or '.');

    // The id of a version, as Microsoft writes them (`3.0`).
    private static string Version(string revision)
        => revision is { Length: > 0 and <= 32 } && revision.All(static character => char.IsAsciiDigit(character) || character == '.')
            ? revision
            : throw new FileNotFoundException($"Microsoft 365 keeps no revision `{revision}` of the artifact: an older one is named by the id of its version.");
}
