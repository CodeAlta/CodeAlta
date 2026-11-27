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
/// The store of Google Drive, against a Google that is played here: the sign-in of an installed application, and the
/// requests of the Drive API a store makes. What the real service answers is not proven by these tests.
/// </summary>
[TestClass]
public sealed class GoogleDriveStoreTests
{
    private static readonly byte[] First = Encoding.UTF8.GetBytes("the first zip");
    private static readonly byte[] Second = Encoding.UTF8.GetBytes("the second zip, longer");

    [TestMethod]
    public async Task TheUserSignsIn_InTheBrowser_AndTheSignInIsKeptProtected()
    {
        using var temp = TestTempDirectory.Create();
        using var google = new FakeGoogle();
        using var drive = new Drive(temp.Path, google);

        // Nobody is signed in: the store says so, and asks nobody anything by itself.
        var status = await drive.Store.GetStatusAsync(CancellationToken.None);
        Assert.IsFalse(status.Ready);
        StringAssert.Contains(status.Message, "store connect google-drive");
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await drive.Store.ListAsync(null, CancellationToken.None));
        Assert.AreEqual(0, drive.Opened.Count, "No browser is opened for a request nobody started.");

        // The user connects it: the browser opens the page of Google, which sends it back to this computer with a
        // code; the code is exchanged with the proof that this application asked for it.
        var place = await drive.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None);
        Assert.AreEqual(GoogleDriveArtifactStore.Root, place!.Id);
        var page = drive.Opened.Single();
        Assert.AreEqual("accounts.google.com", page.Host);
        var asked = HttpUtility.ParseQueryString(page.Query);
        Assert.AreEqual(("code", "client-1", "S256", "offline"), (asked["response_type"], asked["client_id"], asked["code_challenge_method"], asked["access_type"]));
        CollectionAssert.AreEqual(new[] { "openid", "email", "https://www.googleapis.com/auth/drive.file" }, asked["scope"]!.Split(' '), "The files CodeAlta is given, and no other scope of the drive.");
        StringAssert.StartsWith(asked["redirect_uri"], "http://127.0.0.1:");
        Assert.AreEqual(1, google.Authorizations);

        status = await drive.Store.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual((true, "person@example.com"), (status.Ready, status.Account));
        Assert.AreEqual(GoogleDriveArtifactStore.Root, status.Locations.Single().Id);
        // What is kept of the sign-in is protected by the secret store of the machine, here one of the test.
        var kept = File.ReadAllBytes(Path.Combine(temp.Path, "state", "google-drive.bin"));
        Assert.IsFalse(Encoding.UTF8.GetString(kept).Contains("refresh-1", StringComparison.Ordinal));
        StringAssert.Contains(Encoding.UTF8.GetString(new XorProtector().Unprotect(kept)), "refresh-1");

        // Another run of the application is signed in, without a browser: it asks for a token with what was kept.
        using var later = new Drive(temp.Path, google);
        Assert.AreEqual(0, (await later.Store.ListAsync(null, CancellationToken.None)).Count);
        Assert.AreEqual((0, 1), (later.Opened.Count, google.Refreshes));
        // A token that ended is asked again; one Google refuses in the middle of its time, once more.
        later.Time.Advance(TimeSpan.FromHours(2));
        await later.Store.ListAsync(null, CancellationToken.None);
        Assert.AreEqual(2, google.Refreshes);
        google.RevokeAccessTokens();
        await later.Store.ListAsync(null, CancellationToken.None);
        Assert.AreEqual(3, google.Refreshes);

        // Google took the sign-in back: a request nobody started fails and says what to do; nothing is opened.
        google.RefuseRefresh = true;
        later.Time.Advance(TimeSpan.FromHours(2));
        var refused = await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await later.Store.ListAsync(null, CancellationToken.None));
        StringAssert.Contains(refused.Message, "Sign in again");
        Assert.AreEqual(0, later.Opened.Count);

        // Signed out: the file is gone, and the store is as it was.
        await later.Store.SignOutAsync(CancellationToken.None);
        Assert.IsFalse(File.Exists(Path.Combine(temp.Path, "state", "google-drive.bin")));
        Assert.IsFalse((await later.Store.GetStatusAsync(CancellationToken.None)).Ready);

        // A sign-in the user gives up, or that another page answers, signs nobody in.
        using var declined = new Drive(Path.Combine(temp.Path, "other"), google) { Answer = static state => $"error=access_denied&state={state}" };
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await declined.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None));
        using var forged = new Drive(Path.Combine(temp.Path, "forged"), google) { Answer = static _ => "code=code-1&state=not-the-state" };
        await Assert.ThrowsExactlyAsync<TimeoutException>(async () => await forged.ConnectWithoutWaitingAsync());
        Assert.IsFalse((await forged.Store.GetStatusAsync(CancellationToken.None)).Ready);
    }

    [TestMethod]
    public async Task AnArtifact_IsOneFileOfTheDrive_WithItsRevisions_AndIsNotWrittenOverWhatSomeoneElseSaved()
    {
        using var temp = TestTempDirectory.Create();
        using var google = new FakeGoogle();
        using var drive = new Drive(temp.Path, google);
        await drive.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None);

        // A new artifact: one zip at the top of the drive, with what a catalog reads beside it.
        var created = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "q4-metrics", ArtifactId = "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", Type = "page", Title = "Q4 metrics" }, new MemoryStream(First), CancellationToken.None);
        var item = created.Item!;
        Assert.AreEqual(("q4-metrics", GoogleDriveArtifactStore.Root, "page", "Q4 metrics", (long?)First.Length), (item.Name, item.LocationId, item.Type, item.Title, item.Size));
        Assert.AreEqual("q4-metrics.alta-artifact.zip", google.Files[item.Reference].Name);
        // The same name there again is no new artifact.
        var again = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "q4-metrics" }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, item.Revision), (again.Conflict, again.CurrentRevision));
        Assert.AreEqual(1, google.Files.Count);

        // A writer who has not seen the revision the drive has is refused, before anything is sent.
        var stale = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = "another" }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, item.Revision, (ArtifactStoreItem?)null), (stale.Conflict, stale.CurrentRevision, stale.Item));
        Assert.AreEqual(1, google.Files[item.Reference].Revisions.Count);
        // With the revision that is there, the file gets a new one.
        var written = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = item.Revision, Title = "Q4 metrics, final" }, new MemoryStream(Second), CancellationToken.None);
        Assert.IsFalse(written.Conflict);
        Assert.AreNotEqual(item.Revision, written.Item!.Revision);
        Assert.AreEqual("Q4 metrics, final", written.Item.Title);

        // It is read at its head, or at a revision; each is the bytes of that revision.
        using var head = new MemoryStream();
        Assert.AreEqual(written.Item.Revision, (await drive.Store.ReadAsync(item.Reference, null, head, CancellationToken.None)).Revision);
        CollectionAssert.AreEqual(Second, head.ToArray());
        using var old = new MemoryStream();
        Assert.AreEqual(item.Revision, (await drive.Store.ReadAsync(item.Reference, item.Revision, old, CancellationToken.None)).Revision);
        CollectionAssert.AreEqual(First, old.ToArray());
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await drive.Store.ReadAsync(item.Reference, "none", new MemoryStream(), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await drive.Store.ReadAsync("missing", null, new MemoryStream(), CancellationToken.None));
        // What names a file goes into an address: nothing but an id of the drive does.
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.ReadAsync("../about", null, new MemoryStream(), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "x", LocationId = "not-connected" }, new MemoryStream(First), CancellationToken.None));

        // Listed, with its revisions the latest first, its address, and a revision kept for good.
        var listed = (await drive.Store.ListAsync(null, CancellationToken.None)).Single();
        Assert.AreEqual((item.Reference, written.Item.Revision, "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e"), (listed.Reference, listed.Revision, listed.ArtifactId));
        var revisions = await drive.Store.ListRevisionsAsync(item.Reference, 10, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { written.Item.Revision, item.Revision }, revisions.Select(static revision => revision.Id).ToArray());
        Assert.AreEqual("person@example.com", revisions[0].Author);
        Assert.AreEqual($"https://drive.google.com/file/d/{item.Reference}/view", (await drive.Store.GetLinkAsync(item.Reference, null, CancellationToken.None))!.AbsoluteUri);
        Assert.IsTrue(await drive.Store.PinRevisionAsync(item.Reference, item.Revision!, CancellationToken.None));
        Assert.IsTrue((await drive.Store.ListRevisionsAsync(item.Reference, 10, CancellationToken.None))[1].Pinned);

        // Someone else writes between the check of this store and its write: Google Drive takes both. The store finds
        // out, keeps both revisions for good, and says so: nothing is lost, and nothing is hidden.
        google.SomeoneElseWritesFirst = true;
        var both = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = written.Item.Revision }, new MemoryStream(First), CancellationToken.None);
        google.SomeoneElseWritesFirst = false;
        Assert.IsTrue(both.Conflict);
        var all = google.Files[item.Reference].Revisions;
        Assert.AreEqual((4, all[2].Id, all[3].Id), (all.Count, both.CurrentRevision, both.Item!.Revision));
        Assert.IsTrue(all[2].KeepForever && all[3].KeepForever);

        // A file of the drive that is no zip of an artifact is none for the store.
        google.Add("notes.txt", GoogleDriveArtifactStore.Root, First);
        Assert.AreEqual(1, (await drive.Store.ListAsync(null, CancellationToken.None)).Count);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await drive.Store.ReadAsync(google.Files.Single(static file => file.Value.Name == "notes.txt").Key, null, new MemoryStream(), CancellationToken.None));
    }

    [TestMethod]
    public async Task AFolderOfTheDrive_IsGivenByTheUserInThePickerOfGoogle()
    {
        using var temp = TestTempDirectory.Create();
        using var google = new FakeGoogle();
        // A build without the key of the Picker signs the user in, and keeps to the top of the drive.
        using var plain = new Drive(Path.Combine(temp.Path, "plain"), google, picker: false);
        Assert.AreEqual(GoogleDriveArtifactStore.Root, (await plain.Store.ConnectAsync(null, CancellationToken.None))!.Id);
        await Assert.ThrowsExactlyAsync<IOException>(async () => await plain.Store.PickAsync(CancellationToken.None));

        using var drive = new Drive(temp.Path, google) { Picked = """{ "id": "folder-1", "name": "Shared artifacts" }""" };
        var place = await drive.Store.ConnectAsync(null, CancellationToken.None);
        Assert.AreEqual(("folder-1", "Shared artifacts"), (place!.Id, place.DisplayName));
        // The page of the Picker is one of this computer, at an address of its own, with what the Picker needs.
        var picker = drive.Opened[^1];
        Assert.AreEqual("127.0.0.1", picker.Host);
        StringAssert.Contains(drive.PickerPage, "\"key\":\"picker-key\"");
        StringAssert.Contains(drive.PickerPage, "\"app\":\"1234\"");
        StringAssert.Contains(drive.PickerPage, "https://apis.google.com/js/api.js");
        CollectionAssert.AreEqual(new[] { GoogleDriveArtifactStore.Root, "folder-1" }, (await drive.Store.GetStatusAsync(CancellationToken.None)).Locations.Select(static location => location.Id).ToArray());

        // An artifact goes to that folder, and is listed there.
        var created = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "deck", LocationId = "folder-1" }, new MemoryStream(First), CancellationToken.None);
        Assert.AreEqual(("folder-1", "folder-1"), (created.Item!.LocationId, google.Files[created.Item.Reference].Parent));
        Assert.AreEqual(1, (await drive.Store.ListAsync("folder-1", CancellationToken.None)).Count);
        Assert.AreEqual(0, (await drive.Store.ListAsync(GoogleDriveArtifactStore.Root, CancellationToken.None)).Count);

        // The user chooses nothing: nothing is connected. And a place is forgotten without anything of the drive changing.
        drive.Picked = "{}";
        Assert.IsNull(await drive.Store.ConnectAsync(null, CancellationToken.None));
        await drive.Store.DisconnectAsync("folder-1", CancellationToken.None);
        Assert.AreEqual(1, (await drive.Store.GetStatusAsync(CancellationToken.None)).Locations.Count);
        Assert.AreEqual(1, google.Files.Count);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.ListAsync("folder-1", CancellationToken.None));

        // One zip the user chooses becomes an artifact of the store.
        drive.Picked = $$"""{ "id": "{{created.Item.Reference}}", "name": "deck.alta-artifact.zip" }""";
        Assert.AreEqual("deck", (await drive.Store.PickAsync(CancellationToken.None))!.Name);
    }

    // The store with what stands for the user: a browser that answers the sign-in and the Picker, a clock, a folder.
    private sealed class Drive : IDisposable
    {
        private readonly HttpClient _http;
        private readonly HttpClient _browser = new();
        private readonly DriveAccount _account;
        private readonly DriveOAuth _oauth;
        private readonly DriveOAuthClient _client;

        public Drive(string root, FakeGoogle google, bool picker = true)
        {
            _http = new HttpClient(google, disposeHandler: false);
            _client = GoogleDriveArtifactStore.Client() with { ClientId = "client-1", ClientSecret = "desktop-secret" };
            _oauth = new DriveOAuth(_http, Open, Time);
            _account = new DriveAccount(_client, _oauth, () => Path.Combine(root, "state"), "google-drive.bin", static _ => new XorProtector(), Time);
            Store = new GoogleDriveArtifactStore(new DriveHttp(_http, _account), picker ? new GooglePicker("picker-key", "1234-abc.apps.googleusercontent.com", Open, Time) : null);
            Google = google;
        }

        public FakeGoogle Google { get; }

        public GoogleDriveArtifactStore Store { get; }

        public ManualClock Time { get; } = new();

        /// <summary>The addresses the browser of the user was asked to open.</summary>
        public List<Uri> Opened { get; } = [];

        /// <summary>What the page of the provider sends back for a sign-in, from the state it was given.</summary>
        public Func<string, string> Answer { get; init; } = static state => $"code=code-1&state={state}";

        /// <summary>What the user chooses in the Picker, as the page sends it back.</summary>
        public string Picked { get; set; } = "{}";

        /// <summary>The page of the Picker the browser loaded last.</summary>
        public string PickerPage { get; private set; } = string.Empty;

        // A sign-in that gets no answer of its own ends when its time does: a short one here.
        public Task ConnectWithoutWaitingAsync() => _oauth.AuthorizeAsync(_client, TestTime.Milliseconds(400), CancellationToken.None);

        // The browser of the user: it goes where it is sent, and does what the user would.
        private bool Open(Uri address)
        {
            Opened.Add(address);
            _ = Task.Run(async () =>
            {
                if (address.Host == "accounts.google.com")
                {
                    var asked = HttpUtility.ParseQueryString(address.Query);
                    Google.Challenge = asked["code_challenge"];
                    using var answer = await _browser.GetAsync($"{asked["redirect_uri"]}?{Answer(asked["state"]!)}");
                }
                else
                {
                    PickerPage = await _browser.GetStringAsync(address);
                    using var answer = await _browser.PostAsync(new Uri(address, "picked"), new StringContent(Picked, Encoding.UTF8, "text/plain"));
                }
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

    // A clock whose hour the test moves, for what reads the hour; what waits, waits for real.
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class XorProtector : ISecretProtector
    {
        public string Kind => "test";

        public byte[] Protect(ReadOnlySpan<byte> value) => [.. value.ToArray().Select(static part => (byte)(part ^ 0x5A))];

        public byte[] Unprotect(ReadOnlySpan<byte> protectedValue) => Protect(protectedValue);
    }

    // Google, as far as a store uses it: the token endpoint of an installed application, and the files of the Drive API.
    private sealed class FakeGoogle : HttpMessageHandler
    {
        private readonly Dictionary<string, (string? FileId, JsonElement Metadata)> _sessions = [];
        private readonly HashSet<string> _tokens = [];
        private int _ids;

        public Dictionary<string, FakeFile> Files { get; } = new(StringComparer.Ordinal);

        public string? Challenge { get; set; }

        public int Authorizations { get; private set; }

        public int Refreshes { get; private set; }

        public bool RefuseRefresh { get; set; }

        public bool SomeoneElseWritesFirst { get; set; }

        public void RevokeAccessTokens() => _tokens.Clear();

        public string Add(string name, string parent, byte[] bytes)
        {
            var id = $"file-{++_ids}";
            Files[id] = new FakeFile { Name = name, Parent = parent, Revisions = { new FakeRevision { Id = $"rev-{++_ids}", Bytes = bytes } } };
            return id;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            if (uri.Host == "oauth2.googleapis.com") return Token(HttpUtility.ParseQueryString(Encoding.UTF8.GetString(body)));
            if (uri.Host != "www.googleapis.com") return Text(HttpStatusCode.BadGateway, "Not Google.");
            if (request.Headers.Authorization is not { Scheme: "Bearer", Parameter: { } token } || !_tokens.Contains(token)) return Error(HttpStatusCode.Unauthorized, "Invalid Credentials");
            var query = HttpUtility.ParseQueryString(uri.Query);
            var path = uri.AbsolutePath;
            if (path.StartsWith("/upload/drive/v3/files", StringComparison.Ordinal)) return Upload(request.Method, path, query, body);
            var parts = path["/drive/v3/files".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return Json(writer => List(writer, query["q"] ?? string.Empty));
            if (!Files.TryGetValue(parts[0], out var file)) return Error(HttpStatusCode.NotFound, $"File not found: {parts[0]}.");
            if (parts.Length == 1) return Json(writer => Write(writer, parts[0], file));
            if (parts.Length == 2 && parts[1] == "revisions")
            {
                return Json(writer =>
                {
                    writer.WriteStartArray("revisions");
                    foreach (var revision in file.Revisions)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("id", revision.Id);
                        writer.WriteString("modifiedTime", "2026-11-27T12:00:00.000Z");
                        writer.WriteBoolean("keepForever", revision.KeepForever);
                        writer.WriteStartObject("lastModifyingUser");
                        writer.WriteString("emailAddress", revision.Author);
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                });
            }

            if (parts.Length == 3 && parts[1] == "revisions" && file.Revisions.FirstOrDefault(revision => revision.Id == parts[2]) is { } found)
            {
                if (request.Method == HttpMethod.Patch)
                {
                    found.KeepForever = true;
                    return Json(writer =>
                    {
                        writer.WriteString("id", found.Id);
                        writer.WriteBoolean("keepForever", true);
                    });
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(found.Bytes) };
            }

            return Error(HttpStatusCode.NotFound, "Revision not found.");
        }

        private HttpResponseMessage Token(System.Collections.Specialized.NameValueCollection form)
        {
            if (form["client_id"] != "client-1" || form["client_secret"] != "desktop-secret") return TokenError("invalid_client");
            if (form["grant_type"] == "authorization_code")
            {
                // The code is of use only with the proof that the one who asked for it holds.
                var proof = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"] ?? string.Empty))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                if (form["code"] != "code-1" || proof != Challenge || form["redirect_uri"]?.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) != true) return TokenError("invalid_grant");
                Authorizations++;
            }
            else if (form["grant_type"] == "refresh_token")
            {
                if (RefuseRefresh || form["refresh_token"] != "refresh-1") return TokenError("invalid_grant");
                Refreshes++;
            }
            else
            {
                return TokenError("unsupported_grant_type");
            }

            var access = $"access-{_tokens.Count + Authorizations + Refreshes + ++_ids}";
            _tokens.Add(access);
            var claims = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{ "email": "person@example.com" }""")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return Json(writer =>
            {
                writer.WriteString("access_token", access);
                writer.WriteNumber("expires_in", 3600);
                if (form["grant_type"] == "authorization_code") writer.WriteString("refresh_token", "refresh-1");
                writer.WriteString("id_token", $"e30.{claims}.c2ln");
            });
        }

        private HttpResponseMessage Upload(HttpMethod method, string path, System.Collections.Specialized.NameValueCollection query, byte[] body)
        {
            if (query["upload_id"] is { } session)
            {
                if (method != HttpMethod.Put || !_sessions.Remove(session, out var begun)) return Error(HttpStatusCode.NotFound, "No such upload.");
                var id = begun.FileId ?? $"file-{++_ids}";
                if (!Files.TryGetValue(id, out var file))
                {
                    Files[id] = file = new FakeFile { Name = begun.Metadata.GetProperty("name").GetString()!, Parent = begun.Metadata.GetProperty("parents")[0].GetString()! };
                }

                if (begun.Metadata.TryGetProperty("appProperties", out var properties))
                {
                    foreach (var property in properties.EnumerateObject()) file.Properties[property.Name] = property.Value.GetString()!;
                }

                file.Revisions.Add(new FakeRevision { Id = $"rev-{++_ids}", Bytes = body });
                return Json(writer => Write(writer, id, file));
            }

            if (query["uploadType"] != "resumable") return Error(HttpStatusCode.BadRequest, "Only resumable uploads here.");
            var target = path["/upload/drive/v3/files".Length..].Trim('/');
            if (method == HttpMethod.Patch)
            {
                if (!Files.TryGetValue(target, out var existing)) return Error(HttpStatusCode.NotFound, $"File not found: {target}.");
                // Someone else saves the file now, between the check of the store and its write.
                if (SomeoneElseWritesFirst) existing.Revisions.Add(new FakeRevision { Id = $"rev-{++_ids}", Bytes = [9, 9, 9], Author = "someone@example.com" });
            }
            else if (method != HttpMethod.Post || target.Length != 0)
            {
                return Error(HttpStatusCode.BadRequest, "Not an upload.");
            }

            var id2 = $"upload-{++_ids}";
            _sessions[id2] = (method == HttpMethod.Patch ? target : null, JsonDocument.Parse(body).RootElement.Clone());
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Location = new Uri($"https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id={id2}");
            return response;
        }

        // A query of the Drive API, as far as the store writes one.
        private void List(Utf8JsonWriter writer, string query)
        {
            string? Quoted(string before) => query.IndexOf(before, StringComparison.Ordinal) is var at and >= 0 ? query[(at + before.Length)..query.IndexOf('\'', at + before.Length)] : null;
            var named = Quoted("name = '");
            var contains = Quoted("name contains '");
            var parent = query.IndexOf("' in parents", StringComparison.Ordinal) is var end and > 0 ? query[(query.LastIndexOf('\'', end - 1) + 1)..end] : null;
            writer.WriteStartArray("files");
            foreach (var (id, file) in Files.OrderBy(static file => file.Key, StringComparer.Ordinal))
            {
                if (named is not null && file.Name != named || contains is not null && !file.Name.Contains(contains, StringComparison.Ordinal) || parent is not null && file.Parent != parent) continue;
                writer.WriteStartObject();
                Write(writer, id, file);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        private static void Write(Utf8JsonWriter writer, string id, FakeFile file)
        {
            writer.WriteString("id", id);
            writer.WriteString("name", file.Name);
            writer.WriteString("headRevisionId", file.Revisions[^1].Id);
            writer.WriteString("modifiedTime", "2026-11-27T12:00:00.000Z");
            writer.WriteString("size", file.Revisions[^1].Bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            writer.WriteStartArray("parents");
            writer.WriteStringValue(file.Parent);
            writer.WriteEndArray();
            writer.WriteStartObject("appProperties");
            foreach (var (name, value) in file.Properties) writer.WriteString(name, value);
            writer.WriteEndObject();
            writer.WriteBoolean("trashed", false);
            writer.WriteString("webViewLink", $"https://drive.google.com/file/d/{id}/view");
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

        private static HttpResponseMessage Error(HttpStatusCode status, string message) => Json(writer =>
        {
            writer.WriteStartObject("error");
            writer.WriteString("message", message);
            writer.WriteEndObject();
        }, status);

        private static HttpResponseMessage TokenError(string code) => Json(writer => writer.WriteString("error", code), HttpStatusCode.BadRequest);

        private static HttpResponseMessage Text(HttpStatusCode status, string text) => new(status) { Content = new StringContent(text) };
    }

    private sealed class FakeFile
    {
        public required string Name { get; init; }

        public required string Parent { get; init; }

        public Dictionary<string, string> Properties { get; } = new(StringComparer.Ordinal);

        public List<FakeRevision> Revisions { get; init; } = [];
    }

    private sealed class FakeRevision
    {
        public required string Id { get; init; }

        public required byte[] Bytes { get; init; }

        public bool KeepForever { get; set; }

        public string Author { get; init; } = "person@example.com";
    }
}
