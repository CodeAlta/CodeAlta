using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using CodeAlta.Catalog.Secrets;
using CodeAlta.Plugin.ArtifactDrives;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests.Artifacts;

/// <summary>
/// The store of Microsoft 365, against a Microsoft that is played here: the sign-in of a public client, and the
/// requests of Microsoft Graph a store makes. What the real service answers is not proven by these tests.
/// </summary>
[TestClass]
public sealed class Microsoft365StoreTests
{
    private static readonly byte[] First = Encoding.UTF8.GetBytes("the first zip");
    private static readonly byte[] Second = Encoding.UTF8.GetBytes("the second zip, longer");

    [TestMethod]
    public async Task AnArtifact_IsOneFileOfTheFolderOfTheApplication_AndAWriteNamesTheRevisionItsWriterRead()
    {
        using var temp = TestTempDirectory.Create();
        using var graph = new FakeGraph();
        using var drive = new Drive(temp.Path, graph);

        // Nobody is signed in; then the user connects the store, as a public client: a code, its proof, and no secret.
        Assert.IsFalse((await drive.Store.GetStatusAsync(CancellationToken.None)).Ready);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await drive.Store.ListAsync(null, CancellationToken.None));
        var place = await drive.Store.ConnectAsync(null, CancellationToken.None);
        Assert.AreEqual(Microsoft365ArtifactStore.AppFolder, place!.Id);
        var asked = HttpUtility.ParseQueryString(drive.Opened.Single().Query);
        Assert.AreEqual(("login.microsoftonline.com", "client-1", "S256"), (drive.Opened[0].Host, asked["client_id"], asked["code_challenge_method"]));
        // The folder of the application, and no other part of the drive.
        CollectionAssert.AreEqual(new[] { "openid", "profile", "email", "offline_access", "Files.ReadWrite.AppFolder" }, asked["scope"]!.Split(' '));
        var status = await drive.Store.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual((true, "person@contoso.example", Microsoft365ArtifactStore.AppFolder), (status.Ready, status.Account, status.Locations.Single().Id));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.ConnectAsync("Documents", CancellationToken.None));

        // A new artifact: one zip in that folder; the same name again is refused by Microsoft itself.
        var created = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "q4-metrics" }, new MemoryStream(First), CancellationToken.None);
        var item = created.Item!;
        Assert.AreEqual(("q4-metrics", Microsoft365ArtifactStore.AppFolder, (long?)First.Length, "drive-1/item-1"), (item.Name, item.LocationId, item.Size, item.Reference));
        var again = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "q4-metrics" }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, item.Revision, (ArtifactStoreItem?)null), (again.Conflict, again.CurrentRevision, again.Item));

        // A writer who read another revision is refused in the write itself, and the file is what it was.
        var stale = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = "\"{OTHER},9\"" }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, item.Revision), (stale.Conflict, stale.CurrentRevision));
        CollectionAssert.AreEqual(First, graph.Files["item-1"].Versions[^1]);
        Assert.AreEqual("\"{OTHER},9\"", graph.LastIfMatch, "The revision is compared by Microsoft, with the write.");
        var written = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = item.Revision }, new MemoryStream(Second), CancellationToken.None);
        Assert.IsFalse(written.Conflict);
        Assert.AreNotEqual(item.Revision, written.Item!.Revision);

        // Read as it is, and at an older version. The bytes come from another address, which gets no token.
        using var head = new MemoryStream();
        Assert.AreEqual(written.Item.Revision, (await drive.Store.ReadAsync(item.Reference, null, head, CancellationToken.None)).Revision);
        CollectionAssert.AreEqual(Second, head.ToArray());
        using var old = new MemoryStream();
        await drive.Store.ReadAsync(item.Reference, "1.0", old, CancellationToken.None);
        CollectionAssert.AreEqual(First, old.ToArray());
        Assert.AreEqual((2, 0), (graph.Downloads, graph.DownloadsWithAToken));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await drive.Store.ReadAsync(item.Reference, "9.0", new MemoryStream(), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await drive.Store.ReadAsync(item.Reference, item.Revision, new MemoryStream(), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await drive.Store.ReadAsync("drive-1/missing", null, new MemoryStream(), CancellationToken.None));
        // What names a file goes into an address: nothing but two ids of the drive does.
        foreach (var reference in new[] { "item-1", "drive-1/item-1/content", "drive-1/../me", "drive 1/item-1" })
            await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.ReadAsync(reference, null, new MemoryStream(), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "x", LocationId = "Documents" }, new MemoryStream(First), CancellationToken.None));

        // Listed, with its versions the latest first (the latest named as the file is), and its address.
        graph.Add("notes.txt", First);
        var listed = (await drive.Store.ListAsync(null, CancellationToken.None)).Single();
        Assert.AreEqual((item.Reference, written.Item.Revision), (listed.Reference, listed.Revision));
        var revisions = await drive.Store.ListRevisionsAsync(item.Reference, 10, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { written.Item.Revision, "1.0" }, revisions.Select(static revision => revision.Id).ToArray());
        Assert.AreEqual("https://contoso-my.sharepoint.example/item-1", (await drive.Store.GetLinkAsync(item.Reference, null, CancellationToken.None))!.AbsoluteUri);
        Assert.IsNull(await drive.Store.GetLinkAsync(item.Reference, "1.0", CancellationToken.None), "Microsoft has no address for a version.");

        // A zip larger than one request takes is written in parts, at an address that gets no token, and refused the same way.
        var large = RandomNumberGenerator.GetBytes(Microsoft365ArtifactStore.PartBytes + (700 * 1024));
        Assert.IsTrue(large.Length > Microsoft365ArtifactStore.SimpleUploadBytes);
        var refused = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = item.Revision }, new MemoryStream(large), CancellationToken.None);
        Assert.IsTrue(refused.Conflict);
        var big = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = written.Item.Revision }, new MemoryStream(large), CancellationToken.None);
        Assert.AreEqual((long?)large.Length, big.Item!.Size);
        CollectionAssert.AreEqual(large, graph.Files["item-1"].Versions[^1]);
        Assert.AreEqual((2, 0), (graph.Parts, graph.PartsWithAToken), "Two parts, sent where Microsoft said, without the token of the user.");
        var deck = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "deck" }, new MemoryStream(large), CancellationToken.None);
        Assert.AreEqual("deck", deck.Item!.Name);
        Assert.IsTrue((await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "deck" }, new MemoryStream(large), CancellationToken.None)).Conflict);
    }

    // The store with what stands for the user: a browser that answers the sign-in, and a folder.
    private sealed class Drive : IDisposable
    {
        private readonly HttpClient _http;
        private readonly HttpClient _browser = new();
        private readonly DriveAccount _account;
        private readonly FakeGraph _graph;

        public Drive(string root, FakeGraph graph)
        {
            _graph = graph;
            _http = new HttpClient(graph, disposeHandler: false);
            var client = Microsoft365ArtifactStore.Client() with { ClientId = "client-1" };
            _account = new DriveAccount(client, new DriveOAuth(_http, Open), () => Path.Combine(root, "state"), "microsoft-365.bin", static (_, _) => new XorProtector());
            Store = new Microsoft365ArtifactStore(new DriveHttp(_http, _account));
        }

        public Microsoft365ArtifactStore Store { get; }

        public List<Uri> Opened { get; } = [];

        private bool Open(Uri address)
        {
            Opened.Add(address);
            _ = Task.Run(async () =>
            {
                var asked = HttpUtility.ParseQueryString(address.Query);
                _graph.Challenge = asked["code_challenge"];
                using var answer = await _browser.GetAsync($"{asked["redirect_uri"]}?code=code-1&state={asked["state"]}");
            });
            return true;
        }

        public void Dispose()
        {
            _account.Dispose();
            _http.Dispose();
            _browser.Dispose();
        }
    }

    private sealed class XorProtector : ISecretProtector
    {
        public string Kind => "test";

        public byte[] Protect(ReadOnlySpan<byte> value) => [.. value.ToArray().Select(static part => (byte)(part ^ 0x5A))];

        public byte[] Unprotect(ReadOnlySpan<byte> protectedValue) => Protect(protectedValue);
    }

    // Microsoft, as far as a store uses it: the token endpoint of a public client, the folder of the application in
    // Microsoft Graph, and the other host the bytes of a file are read from and written to.
    private sealed class FakeGraph : HttpMessageHandler
    {
        private readonly Dictionary<string, (string? ItemId, string? Name, MemoryStream Bytes)> _sessions = [];
        private readonly HashSet<string> _tokens = [];
        private int _ids;
        private int _items;

        public Dictionary<string, FakeItem> Files { get; } = new(StringComparer.Ordinal);

        public string? Challenge { get; set; }

        public string? LastIfMatch { get; private set; }

        public int Downloads { get; private set; }

        public int DownloadsWithAToken { get; private set; }

        public int Parts { get; private set; }

        public int PartsWithAToken { get; private set; }

        public string Add(string name, byte[] bytes)
        {
            var id = $"item-{++_items}";
            Files[id] = new FakeItem { Name = name, Versions = { bytes } };
            return id;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            var withToken = request.Headers.Authorization is not null;
            if (uri.Host == "login.microsoftonline.com") return Token(HttpUtility.ParseQueryString(Encoding.UTF8.GetString(body)));
            if (uri.Host == "files.contoso.example") return Elsewhere(request, uri, body, withToken);
            if (uri.Host != "graph.microsoft.com") return new HttpResponseMessage(HttpStatusCode.BadGateway);
            if (request.Headers.Authorization is not { Scheme: "Bearer", Parameter: { } token } || !_tokens.Contains(token)) return Error(HttpStatusCode.Unauthorized, "InvalidAuthenticationToken", "Access token is empty.");
            var path = Uri.UnescapeDataString(uri.AbsolutePath["/v1.0".Length..]);
            var ifMatch = request.Headers.TryGetValues("If-Match", out var tags) ? tags.Single() : null;
            if (ifMatch is not null) LastIfMatch = ifMatch;
            const string AppRoot = "/me/drive/special/approot";
            if (path == AppRoot) return Json(static writer => writer.WriteString("id", "approot-1"));
            if (path == AppRoot + "/children")
            {
                return Json(writer =>
                {
                    writer.WriteStartArray("value");
                    foreach (var (id, file) in Files.OrderBy(static file => file.Key, StringComparer.Ordinal))
                    {
                        writer.WriteStartObject();
                        Write(writer, id, file);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                });
            }

            // A file by its name in the folder of the application: `approot:/<name>:/content` and `:/createUploadSession`.
            if (path.StartsWith(AppRoot + ":/", StringComparison.Ordinal))
            {
                var rest = path[(AppRoot.Length + 2)..];
                var name = rest[..rest.IndexOf(':')];
                var action = rest[(rest.IndexOf(':') + 1)..];
                var existing = Files.FirstOrDefault(file => file.Value.Name == name);
                if (action.Length == 0) return existing.Key is null ? Error(HttpStatusCode.NotFound, "itemNotFound", "The resource could not be found.") : Json(writer => Write(writer, existing.Key, existing.Value));
                if (existing.Key is not null) return Error(HttpStatusCode.Conflict, "nameAlreadyExists", "An item with the same name already exists.");
                if (action == "/content" && request.Method == HttpMethod.Put)
                {
                    var id = Add(name, body);
                    return Json(writer => Write(writer, id, Files[id]), HttpStatusCode.Created);
                }

                if (action == "/createUploadSession") return Session(null, name);
            }

            if (path.StartsWith("/drives/drive-1/items/", StringComparison.Ordinal))
            {
                var parts = path["/drives/drive-1/items/".Length..].Split('/');
                if (!Files.TryGetValue(parts[0], out var file)) return Error(HttpStatusCode.NotFound, "itemNotFound", "The resource could not be found.");
                if (parts.Length == 1) return Json(writer => Write(writer, parts[0], file));
                if (parts is [_, "content"] && request.Method == HttpMethod.Get) return Redirect($"https://files.contoso.example/download/{parts[0]}/{file.Versions.Count}");
                if (parts is [_, "content"] && request.Method == HttpMethod.Put)
                {
                    if (ifMatch != file.Tag) return Error(HttpStatusCode.PreconditionFailed, "resourceModified", "ETag does not match current item's value.");
                    file.Versions.Add(body);
                    return Json(writer => Write(writer, parts[0], file));
                }

                if (parts is [_, "createUploadSession"]) return ifMatch != file.Tag ? Error(HttpStatusCode.PreconditionFailed, "resourceModified", "ETag does not match current item's value.") : Session(parts[0], null);
                if (parts is [_, "versions"])
                {
                    return Json(writer =>
                    {
                        writer.WriteStartArray("value");
                        for (var version = file.Versions.Count; version >= 1; version--)
                        {
                            writer.WriteStartObject();
                            writer.WriteString("id", $"{version}.0");
                            writer.WriteString("lastModifiedDateTime", "2026-11-27T12:00:00Z");
                            writer.WriteEndObject();
                        }

                        writer.WriteEndArray();
                    });
                }

                if (parts is [_, "versions", var asked, "content"])
                {
                    return int.TryParse(asked.AsSpan(0, asked.IndexOf('.')), out var number) && number >= 1 && number < file.Versions.Count
                        ? Redirect($"https://files.contoso.example/download/{parts[0]}/{number}")
                        : Error(HttpStatusCode.NotFound, "itemNotFound", "The version could not be found.");
                }
            }

            return Error(HttpStatusCode.BadRequest, "invalidRequest", $"Not a request of the tests: {request.Method} {path}");
        }

        // The other host: the bytes of a file, by an address that needs no token.
        private HttpResponseMessage Elsewhere(HttpRequestMessage request, Uri uri, byte[] body, bool withToken)
        {
            var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts is ["download", var id, var version])
            {
                Downloads++;
                if (withToken) DownloadsWithAToken++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Files[id].Versions[int.Parse(version, System.Globalization.CultureInfo.InvariantCulture) - 1]) };
            }

            if (parts is not ["upload", var session] || request.Method != HttpMethod.Put || !_sessions.TryGetValue(session, out var begun) || request.Content?.Headers.ContentRange is not { From: { } from, Length: { } length })
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            Parts++;
            if (withToken) PartsWithAToken++;
            if (from != begun.Bytes.Length) return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            begun.Bytes.Write(body);
            if (begun.Bytes.Length < length) return new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("""{ "nextExpectedRanges": [] }""") };
            _sessions.Remove(session);
            var item = begun.ItemId ?? Add(begun.Name!, []);
            if (begun.ItemId is null) Files[item].Versions.Clear();
            Files[item].Versions.Add(begun.Bytes.ToArray());
            return Json(writer => Write(writer, item, Files[item]), begun.ItemId is null ? HttpStatusCode.Created : HttpStatusCode.OK);
        }

        private HttpResponseMessage Session(string? itemId, string? name)
        {
            var id = $"session-{++_ids}";
            _sessions[id] = (itemId, name, new MemoryStream());
            return Json(writer => writer.WriteString("uploadUrl", $"https://files.contoso.example/upload/{id}"));
        }

        private HttpResponseMessage Token(System.Collections.Specialized.NameValueCollection form)
        {
            // A public client: an id, and no secret.
            if (form["client_id"] != "client-1" || form["client_secret"] is not null) return Json(static writer => writer.WriteString("error", "invalid_client"), HttpStatusCode.BadRequest);
            if (form["grant_type"] == "authorization_code")
            {
                var proof = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"] ?? string.Empty))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                if (form["code"] != "code-1" || proof != Challenge) return Json(static writer => writer.WriteString("error", "invalid_grant"), HttpStatusCode.BadRequest);
            }
            else if (form["grant_type"] != "refresh_token" || form["refresh_token"] != "refresh-1")
            {
                return Json(static writer => writer.WriteString("error", "invalid_grant"), HttpStatusCode.BadRequest);
            }

            var access = $"access-{++_ids}";
            _tokens.Add(access);
            var claims = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{ "preferred_username": "person@contoso.example" }""")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return Json(writer =>
            {
                writer.WriteString("access_token", access);
                writer.WriteNumber("expires_in", 3600);
                // (Microsoft names a permission of the Graph by its address, or by its short name.)
                writer.WriteString("scope", "openid profile email https://graph.microsoft.com/Files.ReadWrite.AppFolder");
                writer.WriteString("refresh_token", "refresh-1");
                writer.WriteString("id_token", $"e30.{claims}.c2ln");
            });
        }

        private static void Write(Utf8JsonWriter writer, string id, FakeItem file)
        {
            writer.WriteString("id", id);
            writer.WriteString("name", file.Name);
            writer.WriteString("eTag", file.Tag);
            writer.WriteNumber("size", file.Versions[^1].Length);
            writer.WriteString("lastModifiedDateTime", "2026-11-27T12:00:00Z");
            writer.WriteString("webUrl", $"https://contoso-my.sharepoint.example/{id}");
            writer.WriteStartObject("parentReference");
            writer.WriteString("driveId", "drive-1");
            writer.WriteEndObject();
            writer.WriteStartObject("file");
            writer.WriteEndObject();
        }

        private static HttpResponseMessage Redirect(string address)
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found);
            response.Headers.Location = new Uri(address);
            return response;
        }

        private static HttpResponseMessage Json(Action<Utf8JsonWriter> write, HttpStatusCode status = HttpStatusCode.OK)
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                write(writer);
                writer.WriteEndObject();
            }

            return new HttpResponseMessage(status) { Content = new ByteArrayContent(buffer.ToArray()) };
        }

        private static HttpResponseMessage Error(HttpStatusCode status, string code, string message) => Json(writer =>
        {
            writer.WriteStartObject("error");
            writer.WriteString("code", code);
            writer.WriteString("message", message);
            writer.WriteEndObject();
        }, status);
    }

    private sealed class FakeItem
    {
        public required string Name { get; init; }

        public List<byte[]> Versions { get; init; } = [];

        /// <summary>The tag of the file as it is: it changes with each version.</summary>
        public string Tag => $"\"{{TAG-{Name}}},{Versions.Count}\"";
    }
}
