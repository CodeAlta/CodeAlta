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
/// requests of the Drive API a store makes, answered as the documentation of Google says they are (a name is searched by
/// its start, the top of a drive has an id of its own, an older revision is given only while it is kept and to who may
/// read revisions). What the real service answers is not proven by these tests.
/// </summary>
[TestClass]
public sealed class GoogleDriveStoreTests
{
    private const string DriveScope = "https://www.googleapis.com/auth/drive.file";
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
        CollectionAssert.AreEqual(new[] { "openid", "email", DriveScope }, asked["scope"]!.Split(' '), "The files CodeAlta is given, and no other scope of the drive.");
        StringAssert.StartsWith(asked["redirect_uri"], "http://127.0.0.1:");
        Assert.AreEqual(1, google.Authorizations);
        // The browser had its page before the server of the loopback went.
        await drive.LastVisit;
        StringAssert.Contains(drive.CallbackPage, "You can close this tab.");

        status = await drive.Store.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual((true, "person@example.com"), (status.Ready, status.Account));
        Assert.AreEqual(GoogleDriveArtifactStore.Root, status.Locations.Single().Id);
        // What is kept of the sign-in is protected by the secret store of the machine, here one of the test, and says how.
        var path = Path.Combine(temp.Path, "state", "google-drive.bin");
        using (var kept = JsonDocument.Parse(File.ReadAllBytes(path)))
        {
            Assert.AreEqual("test", kept.RootElement.GetProperty("protection").GetString());
            var state = Convert.FromBase64String(kept.RootElement.GetProperty("state").GetString()!);
            Assert.IsFalse(Encoding.UTF8.GetString(state).Contains("refresh-1", StringComparison.Ordinal));
            StringAssert.Contains(Encoding.UTF8.GetString(new XorProtector().Unprotect(state)), "refresh-1");
        }

        if (!OperatingSystem.IsWindows()) Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path), "The user alone reads it.");

        // Another CodeAlta of the user is signed in, without a browser: it asks for a token with what was kept, and
        // names no scope again, which Google does not take there.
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
        var refused = await Assert.ThrowsExactlyAsync<DriveSignInExpiredException>(async () => await later.Store.ListAsync(null, CancellationToken.None));
        StringAssert.Contains(refused.Message, "Sign in again");
        Assert.AreEqual(0, later.Opened.Count);
        google.RefuseRefresh = false;

        // Signed out by one CodeAlta: the file is gone, and the other, which was signed in, is not any more.
        await later.Store.SignOutAsync(CancellationToken.None);
        Assert.IsFalse(File.Exists(path));
        Assert.IsFalse((await later.Store.GetStatusAsync(CancellationToken.None)).Ready);
        Assert.IsFalse((await drive.Store.GetStatusAsync(CancellationToken.None)).Ready);

        // A sign-in the user gives up, one another page answers, one without the permission for the files: nobody is signed in.
        using var declined = new Drive(Path.Combine(temp.Path, "declined"), google) { Answer = static state => $"error=access_denied&state={state}" };
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await declined.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None));
        using var forged = new Drive(Path.Combine(temp.Path, "forged"), google) { Answer = static _ => "code=code-1&state=not-the-state" };
        await Assert.ThrowsExactlyAsync<IOException>(forged.SignInWithoutAnAnswerAsync);
        Assert.IsFalse((await forged.Store.GetStatusAsync(CancellationToken.None)).Ready);
        google.GrantedScope = "openid email";
        using var partial = new Drive(Path.Combine(temp.Path, "partial"), google);
        var without = await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await partial.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None));
        StringAssert.Contains(without.Message, DriveScope);
        Assert.IsFalse((await partial.Store.GetStatusAsync(CancellationToken.None)).Ready);
    }

    [TestMethod]
    public async Task ASignInThatCannotBeReadNow_IsSaid_AndIsNotWrittenOver()
    {
        using var temp = TestTempDirectory.Create();
        using var google = new FakeGoogle();
        using (var drive = new Drive(temp.Path, google))
        {
            await drive.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None);
        }

        var path = Path.Combine(temp.Path, "state", "google-drive.bin");
        var kept = File.ReadAllBytes(path);

        // The key store of the system is locked: the sign-in is there, and cannot be read. It is not "nobody signed
        // in", nothing is opened, and what is kept is left as it is.
        using (var locked = new Drive(temp.Path, google, protector: new XorProtector { Locked = true }))
        {
            var status = await locked.Store.GetStatusAsync(CancellationToken.None);
            Assert.IsFalse(status.Ready);
            StringAssert.Contains(status.Message, "cannot be read now");
            await Assert.ThrowsExactlyAsync<IOException>(async () => await locked.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None));
            await Assert.ThrowsExactlyAsync<IOException>(async () => await locked.Store.ListAsync(null, CancellationToken.None));
            Assert.AreEqual(0, locked.Opened.Count);
        }

        CollectionAssert.AreEqual(kept, File.ReadAllBytes(path));
        // The user unlocks the key store: the same CodeAlta reads the sign-in a moment later, without being started again.
        var keys = new XorProtector { Locked = true };
        using (var unlocked = new Drive(temp.Path, google, protector: keys))
        {
            Assert.IsFalse((await unlocked.Store.GetStatusAsync(CancellationToken.None)).Ready);
            keys.Locked = false;
            unlocked.Time.Advance(DriveAccount.UnreadableFor + TimeSpan.FromSeconds(1));
            Assert.AreEqual((true, "person@example.com"), ((await unlocked.Store.GetStatusAsync(CancellationToken.None)).Ready, (await unlocked.Store.GetStatusAsync(CancellationToken.None)).Account));
            Assert.AreEqual(0, (await unlocked.Store.ListAsync(null, CancellationToken.None)).Count);
            Assert.AreEqual(0, unlocked.Opened.Count);
        }

        CollectionAssert.AreEqual(kept, File.ReadAllBytes(path));
        // The same for a file another protection wrote, and for one that is damaged: only a sign-out removes it.
        using (var other = new Drive(temp.Path, google, protector: new XorProtector { Kind = "another" }))
        {
            StringAssert.Contains((await other.Store.GetStatusAsync(CancellationToken.None)).Message, "cannot be read now");
        }

        File.WriteAllText(path, "{ not a state");
        using var damaged = new Drive(temp.Path, google);
        StringAssert.Contains((await damaged.Store.GetStatusAsync(CancellationToken.None)).Message, "damaged");
        await Assert.ThrowsExactlyAsync<IOException>(async () => await damaged.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None));
        await damaged.Store.SignOutAsync(CancellationToken.None);
        Assert.AreEqual(GoogleDriveArtifactStore.Root, (await damaged.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None))!.Id);
        Assert.IsTrue((await damaged.Store.GetStatusAsync(CancellationToken.None)).Ready);
    }

    [TestMethod]
    public async Task AnArtifact_IsOneFileOfTheDrive_WithItsRevisions_AndIsNotWrittenOverWhatSomeoneElseSaved()
    {
        using var temp = TestTempDirectory.Create();
        // Every list comes a page at a time: nothing of a list is missed for being on its second page.
        using var google = new FakeGoogle { PageSize = 1 };
        using var drive = new Drive(temp.Path, google);
        await drive.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None);

        // A new artifact: one zip at the top of the drive, with what a catalog reads beside it.
        var created = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "q4-metrics", ArtifactId = "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", Type = "page", Title = "Q4 metrics" }, new MemoryStream(First), CancellationToken.None);
        var item = created.Item!;
        Assert.AreEqual(("q4-metrics", GoogleDriveArtifactStore.Root, "page", "Q4 metrics", (long?)First.Length), (item.Name, item.LocationId, item.Type, item.Title, item.Size));
        Assert.AreEqual(("q4-metrics.alta-artifact.zip", FakeGoogle.RootId), (google.Files[item.Reference].Name, google.Files[item.Reference].Parent));
        // The same name there again is no new artifact.
        var again = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "q4-metrics" }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, item.Revision), (again.Conflict, again.CurrentRevision));
        Assert.AreEqual(1, google.Files.Count);

        // A writer who has not seen the revision the drive has is refused, before anything is sent.
        var stale = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = "another" }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, item.Revision, (ArtifactStoreItem?)null), (stale.Conflict, stale.CurrentRevision, stale.Item));
        Assert.AreEqual(1, google.Files[item.Reference].Revisions.Count);
        // With the revision that is there, the file gets a new one. Once Google took it, the write is told, whatever
        // its caller does meanwhile.
        using var givenUp = new CancellationTokenSource();
        google.AfterAnUpload = givenUp.Cancel;
        var written = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = item.Revision, Title = "Q4 metrics, final" }, new MemoryStream(Second), givenUp.Token);
        Assert.IsTrue(givenUp.IsCancellationRequested);
        Assert.IsFalse(written.Conflict);
        Assert.AreNotEqual(item.Revision, written.Item!.Revision);
        Assert.AreEqual("Q4 metrics, final", written.Item.Title);

        // It is read as it is by whoever may read it; an older revision is given while Google keeps it.
        using var head = new MemoryStream();
        Assert.AreEqual(written.Item.Revision, (await drive.Store.ReadAsync(item.Reference, null, head, CancellationToken.None)).Revision);
        CollectionAssert.AreEqual(Second, head.ToArray());
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await drive.Store.ReadAsync(item.Reference, item.Revision, new MemoryStream(), CancellationToken.None));
        Assert.IsTrue(await drive.Store.PinRevisionAsync(item.Reference, item.Revision!, CancellationToken.None));
        using var old = new MemoryStream();
        var older = await drive.Store.ReadAsync(item.Reference, item.Revision, old, CancellationToken.None);
        CollectionAssert.AreEqual(First, old.ToArray());
        // What is said of the file beside its zip is said of the file as it is: not of an older revision.
        Assert.AreEqual((item.Revision, (string?)null, (long?)null), (older.Revision, older.Title, older.Size));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await drive.Store.ReadAsync(item.Reference, "none", new MemoryStream(), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await drive.Store.ReadAsync("missing", null, new MemoryStream(), CancellationToken.None));
        // What names a file goes into an address: nothing that would be more than one part of it.
        foreach (var reference in new[] { "../about", "a/b", "a?b", "a b", ".." })
            await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.ReadAsync(reference, null, new MemoryStream(), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "x", LocationId = "not-connected" }, new MemoryStream(First), CancellationToken.None));

        // Listed by the folder it is in, with its revisions the latest first and its address.
        google.Add("notes.txt", FakeGoogle.RootId, First);
        google.Add("folder.alta-artifact.zip", FakeGoogle.RootId, [], "application/vnd.google-apps.folder");
        google.Add("document.alta-artifact.zip", FakeGoogle.RootId, [], "application/vnd.google-apps.document");
        google.Add("binned.alta-artifact.zip", FakeGoogle.RootId, First, trashed: true);
        var listed = (await drive.Store.ListAsync(null, CancellationToken.None)).Single();
        Assert.AreEqual((item.Reference, written.Item.Revision, "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", GoogleDriveArtifactStore.Root), (listed.Reference, listed.Revision, listed.ArtifactId, listed.LocationId));
        var revisions = await drive.Store.ListRevisionsAsync(item.Reference, 10, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { written.Item.Revision, item.Revision }, revisions.Select(static revision => revision.Id).ToArray());
        Assert.AreEqual(("person@example.com", true), (revisions[0].Author, revisions[1].Pinned));
        Assert.AreEqual($"https://drive.google.com/file/d/{item.Reference}/view", (await drive.Store.GetLinkAsync(item.Reference, null, CancellationToken.None))!.AbsoluteUri);
        Assert.IsNull(await drive.Store.GetLinkAsync(item.Reference, item.Revision, CancellationToken.None), "Google Drive has no address for a revision.");

        // Someone else writes between the check of this store and its write: Google Drive takes both. The store finds
        // out, keeps both revisions for good, and says so. A revision it cannot keep for good changes nothing of that.
        google.SomeoneElseWritesFirst = true;
        google.RefusePins = true;
        var both = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = written.Item.Revision }, new MemoryStream(First), CancellationToken.None);
        google.SomeoneElseWritesFirst = google.RefusePins = false;
        Assert.IsTrue(both.Conflict);
        var all = google.Files[item.Reference].Revisions;
        Assert.AreEqual((4, all[2].Id, all[3].Id), (all.Count, both.CurrentRevision, both.Item!.Revision));
        google.SomeoneElseWritesFirst = true;
        var kept = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = both.Item.Revision }, new MemoryStream(Second), CancellationToken.None);
        google.SomeoneElseWritesFirst = false;
        Assert.IsTrue(kept.Conflict && all[4].KeepForever && all[5].KeepForever);
        // A revision written after this one is not what this write went over: it is no conflict of this write.
        google.SomeoneElseWritesAfter = true;
        var before = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = kept.Item!.Revision }, new MemoryStream(First), CancellationToken.None);
        google.SomeoneElseWritesAfter = false;
        Assert.IsFalse(before.Conflict);

        // What is no zip of an artifact is none for the store: another name, a folder or a document of Google of that name, a file in the bin.
        string Named(string name) => google.Files.Single(file => file.Value.Name == name).Key;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await drive.Store.ReadAsync(Named("notes.txt"), null, new MemoryStream(), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(async () => await drive.Store.ReadAsync(Named("document.alta-artifact.zip"), null, new MemoryStream(), CancellationToken.None));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await drive.Store.ReadAsync(Named("binned.alta-artifact.zip"), null, new MemoryStream(), CancellationToken.None));

        // A drive that is full says so, as what it is.
        google.Full = true;
        var full = await Assert.ThrowsExactlyAsync<IOException>(async () => await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "another" }, new MemoryStream(First), CancellationToken.None));
        StringAssert.Contains(full.Message, "no room left");
    }

    [TestMethod]
    public async Task WhoIsSignedIn_IsWhatTheFileSays_ForEveryCodeAltaOfTheUser()
    {
        using var temp = TestTempDirectory.Create();
        using var google = new FakeGoogle();
        using var one = new Drive(temp.Path, google);
        using var other = new Drive(temp.Path, google);
        var path = Path.Combine(temp.Path, "state", "google-drive.bin");
        await one.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None);
        await one.Store.ListAsync(null, CancellationToken.None);

        // Another CodeAlta signs the user out: the token this one holds is not used once more, and nothing is asked of Google.
        await other.Store.SignOutAsync(CancellationToken.None);
        var (requests, refreshes) = (google.ApiRequests, google.Refreshes);
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await one.Store.ListAsync(null, CancellationToken.None));
        Assert.AreEqual((requests, refreshes), (google.ApiRequests, google.Refreshes));

        // The other signs the user in again: this one is signed in by that sign-in, and asks for a token of it.
        await other.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None);
        await one.Store.ListAsync(null, CancellationToken.None);
        Assert.AreEqual((refreshes + 1, 1), (google.Refreshes, one.Opened.Count));

        // The user signs out while Google is asked for a token: the answer that was on its way signs nobody in again.
        one.Time.Advance(TimeSpan.FromHours(2));
        google.BeforeARefreshIsAnswered = () => other.Store.SignOutAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await one.Store.ListAsync(null, CancellationToken.None));
        Assert.IsFalse(File.Exists(path));
        Assert.IsFalse((await one.Store.GetStatusAsync(CancellationToken.None)).Ready);
        Assert.AreEqual(1, one.Opened.Count, "Nothing was opened for a request nobody started.");

        // Two requests that need the user at the same moment open one browser, not two.
        using var third = new Drive(temp.Path, google);
        await Task.WhenAll(third.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None).AsTask(), third.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None).AsTask());
        Assert.AreEqual(1, third.Opened.Count);
        Assert.IsTrue((await one.Store.GetStatusAsync(CancellationToken.None)).Ready);

        // A request whose caller gave up gets no token, not even one that is kept.
        using var gone = new CancellationTokenSource();
        gone.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await third.Store.ListAsync(null, gone.Token));

        // Google gives a new token to keep with each one it is asked, and ends the one before. Two CodeAlta ask at the
        // same moment: the one that comes second is refused what it sent, finds what the first kept, and goes on with it.
        google.Rotates = true;
        one.Time.Advance(TimeSpan.FromHours(4));
        third.Time.Advance(TimeSpan.FromHours(4));
        google.BeforeARefreshIsAnswered = () => third.Store.ListAsync(null, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        await one.Store.ListAsync(null, CancellationToken.None);
        Assert.AreEqual((1, 1), (one.Opened.Count, third.Opened.Count), "Nobody was asked to sign in again.");
        google.Rotates = false;

        // The user signs out while the browser is on the page of the sign-in: the answer that comes after signs nobody in.
        using var empty = TestTempDirectory.Create();
        Drive? late = null;
        using var crossed = new Drive(empty.Path, google)
        {
            Answer = state =>
            {
                late!.Store.SignOutAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
                return $"code=code-1&state={state}";
            },
        };
        late = crossed;
        await Assert.ThrowsAsync<IOException>(async () => await crossed.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None));
        Assert.IsFalse((await crossed.Store.GetStatusAsync(CancellationToken.None)).Ready);
        // A place that is forgotten where nobody is signed in writes nothing.
        await crossed.Store.DisconnectAsync("a-folder", CancellationToken.None);
        Assert.IsFalse(File.Exists(Path.Combine(empty.Path, "state", "google-drive.bin")));
    }

    [TestMethod]
    public async Task ASignInAnOlderBuildKept_IsNotTakenForAnotherOne()
    {
        using var temp = TestTempDirectory.Create();
        using var google = new FakeGoogle();
        var path = Path.Combine(temp.Path, "state", "google-drive.bin");
        // A build before this one kept a sign-in without an id of its own.
        WriteAnOlderState(path, "refresh-1", "person@example.com");
        using var drive = new Drive(temp.Path, google);
        await drive.Store.ListAsync(null, CancellationToken.None);
        Assert.AreEqual((1, 0), (google.Refreshes, drive.Opened.Count));
        // It has one since it was used: what is kept in memory is bound to it.
        using (var kept = JsonDocument.Parse(File.ReadAllBytes(path)))
        {
            StringAssert.Contains(Encoding.UTF8.GetString(new XorProtector().Unprotect(Convert.FromBase64String(kept.RootElement.GetProperty("state").GetString()!))), "\"signIn\"");
        }

        // Such a build signs somebody else in meanwhile: the token kept for the first is not used for the second.
        google.Kept.Add("refresh-2");
        WriteAnOlderState(path, "refresh-2", "somebody@example.com");
        var refreshes = google.Refreshes;
        await drive.Store.ListAsync(null, CancellationToken.None);
        Assert.AreEqual((refreshes + 1, 0), (google.Refreshes, drive.Opened.Count));

        // Such a state has places. An operation that starts on it reads them before the state has an id: it goes on
        // under the id that very state is given, and its places are used.
        var folder = google.Add("Shared artifacts", "elsewhere", [], "application/vnd.google-apps.folder");
        WriteAnOlderState(path, "refresh-1", "person@example.com", folder);
        using var older = new Drive(temp.Path, google);
        Assert.AreEqual(0, (await older.Store.ListAsync(folder, CancellationToken.None)).Count);
        // Another CodeAlta signs somebody else in between the places it read and its first request: nothing is asked
        // of Google under the other sign-in for a place of the first, and nothing is written there.
        WriteAnOlderState(path, "refresh-1", "person@example.com", folder);
        using var crossed = new Drive(temp.Path, google);
        google.BeforeARefreshIsAnswered = () => WriteAnOlderState(path, "refresh-2", "somebody@example.com");
        var switched = await Assert.ThrowsAsync<IOException>(async () =>
            await crossed.Store.WriteAsync(new ArtifactStoreWrite { Name = "deck", LocationId = folder }, new MemoryStream(First), CancellationToken.None));
        StringAssert.Contains(switched.Message, "changed while it was used");
        Assert.IsFalse(google.Files.Values.Any(static kept => kept.Name == "deck.alta-artifact.zip"));

        // Who signs in anew on a state that tells no account for good (an older build kept the name it showed, which
        // two accounts may share) has none of its places.
        WriteAnOlderState(path, "refresh-1", "person@example.com", folder);
        using var anew = new Drive(temp.Path, google);
        google.RefuseRefresh = true;
        await anew.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None);
        google.RefuseRefresh = false;
        var status = await anew.Store.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual((true, "person@example.com", 1), (status.Ready, status.Account, anew.Opened.Count));
        CollectionAssert.AreEqual(new[] { GoogleDriveArtifactStore.Root }, status.Locations.Select(static location => location.Id).ToArray());
    }

    [TestMethod]
    public async Task AWriteGoogleTook_IsToldAsWhatItIs_AlsoWhenItsAnswerIsLost_AndTheTopOfTheDriveNeedNotBeGiven()
    {
        using var temp = TestTempDirectory.Create();
        // Google may refuse the top of a drive to an application that is given single files.
        using var google = new FakeGoogle { RefuseRoot = true };
        using var drive = new Drive(temp.Path, google);
        await drive.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None);
        Assert.AreEqual(0, (await drive.Store.ListAsync(null, CancellationToken.None)).Count);

        // An artifact is written at the top all the same, and the top is learnt from it: asked once, and no more.
        var created = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "q4-metrics" }, new MemoryStream(First), CancellationToken.None);
        var reference = created.Item!.Reference;
        Assert.AreEqual(GoogleDriveArtifactStore.Root, created.Item.LocationId);
        Assert.AreEqual(GoogleDriveArtifactStore.Root, (await drive.Store.ReadAsync(reference, null, new MemoryStream(), CancellationToken.None)).LocationId);
        Assert.AreEqual(1, google.RootRequests);

        // The answer to a write is lost. The file holds the bytes that were written: it is this write.
        var file = google.Files[reference];
        google.LoseTheAnswer = true;
        var written = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = reference, ExpectedRevision = created.Item.Revision }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((false, file.Revisions[^1].Id, false), (written.Conflict, written.Item!.Revision, google.LoseTheAnswer));
        // The answer is lost, and somebody wrote right after: the revision the file has now is not taken for the one of this write.
        (google.LoseTheAnswer, google.SomeoneElseWritesAfter) = (true, true);
        var crossed = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = reference, ExpectedRevision = written.Item.Revision }, new MemoryStream(First), CancellationToken.None);
        google.SomeoneElseWritesAfter = false;
        Assert.AreEqual((true, (string?)null, file.Revisions[^1].Id), (crossed.Conflict, crossed.Item!.Revision, crossed.CurrentRevision));
        // A new artifact whose answer is lost is found where it was made, by its name and its bytes.
        google.LoseTheAnswer = true;
        var deck = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "deck" }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual(("deck", GoogleDriveArtifactStore.Root, (long?)Second.Length), (deck.Item!.Name, deck.Item.LocationId, deck.Item.Size));

        // A place its writer names for an artifact the store keeps is the place the file is in.
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.WriteAsync(
            new ArtifactStoreWrite { Reference = reference, ExpectedRevision = file.Revisions[^1].Id, LocationId = "another-folder" }, new MemoryStream(First), CancellationToken.None));
        Assert.IsFalse((await drive.Store.WriteAsync(
            new ArtifactStoreWrite { Reference = reference, ExpectedRevision = file.Revisions[^1].Id, LocationId = GoogleDriveArtifactStore.Root }, new MemoryStream(First), CancellationToken.None)).Conflict);

        // Google asks to wait: an older revision is not said to be gone for that. Nor is it when Google no longer takes the sign-in.
        google.SlowDown = true;
        var wait = await Assert.ThrowsExactlyAsync<IOException>(async () => await drive.Store.ReadAsync(reference, created.Item.Revision, new MemoryStream(), CancellationToken.None));
        StringAssert.Contains(wait.Message, "asks to wait");
        (google.SlowDown, google.ForgetsWhoAsksForARevision) = (false, true);
        var ended = await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(async () => await drive.Store.ReadAsync(reference, created.Item.Revision, new MemoryStream(), CancellationToken.None));
        StringAssert.Contains(ended.Message, "connect the store again");
        google.ForgetsWhoAsksForARevision = false;

        // Another CodeAlta, which was not there when the top of the drive was learnt: the artifact is at the top for it
        // too, found there by its name, and a write that names the top is a write of that file.
        using var later = new Drive(temp.Path, google);
        var seen = await later.Store.ReadAsync(reference, null, new MemoryStream(), CancellationToken.None);
        Assert.AreEqual((GoogleDriveArtifactStore.Root, 2), (seen.LocationId, google.RootRequests));
        var kept = await later.Store.WriteAsync(new ArtifactStoreWrite { Reference = reference, ExpectedRevision = seen.Revision, LocationId = GoogleDriveArtifactStore.Root }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((false, GoogleDriveArtifactStore.Root), (kept.Conflict, kept.Item!.LocationId));

        // A Google that makes no id before the file: a new artifact whose answer is lost is found by its name and its bytes.
        (google.MakesIds, google.LoseTheAnswer) = (false, true);
        var named = await later.Store.WriteAsync(new ArtifactStoreWrite { Name = "notes" }, new MemoryStream(First), CancellationToken.None);
        Assert.AreEqual(("notes", GoogleDriveArtifactStore.Root, false), (named.Item!.Name, named.Item.LocationId, named.Conflict));

        // With an id made before the file, a new artifact whose answer is lost is found by that id.
        (google.MakesIds, google.LoseTheAnswer) = (true, true);
        var made = await later.Store.WriteAsync(new ArtifactStoreWrite { Name = "made" }, new MemoryStream(Second), CancellationToken.None);
        StringAssert.StartsWith(made.Item!.Reference, "made-");
        Assert.AreEqual((false, GoogleDriveArtifactStore.Root, google.Files[made.Item.Reference].Revisions[^1].Id), (made.Conflict, made.Item.LocationId, made.Item.Revision));
        // An answer that names the file and no more is not a revision to keep: the file is asked for, and is this write
        // with its revision and its place, for a new artifact and for a new revision of one.
        google.BareAnswer = true;
        var bare = await later.Store.WriteAsync(new ArtifactStoreWrite { Name = "bare" }, new MemoryStream(First), CancellationToken.None);
        Assert.AreEqual((false, GoogleDriveArtifactStore.Root, google.Files[bare.Item!.Reference].Revisions[^1].Id), (bare.Conflict, bare.Item.LocationId, bare.Item.Revision));
        google.BareAnswer = true;
        var again = await later.Store.WriteAsync(new ArtifactStoreWrite { Reference = bare.Item.Reference, ExpectedRevision = bare.Item.Revision }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((false, GoogleDriveArtifactStore.Root, google.Files[bare.Item.Reference].Revisions[^1].Id), (again.Conflict, again.Item!.LocationId, again.Item.Revision));

        // Google asks to wait when it is asked the top of the drive, or an id: that is said, nothing is written, and
        // it is not kept as "Google does not give it": the next request asks again.
        using var fresh = new Drive(temp.Path, google);
        google.Busy = true;
        var roots = google.RootRequests;
        var busy = await Assert.ThrowsExactlyAsync<IOException>(async () => await fresh.Store.ReadAsync(reference, null, new MemoryStream(), CancellationToken.None));
        StringAssert.Contains(busy.Message, "asks to wait");
        busy = await Assert.ThrowsExactlyAsync<IOException>(async () => await fresh.Store.WriteAsync(new ArtifactStoreWrite { Name = "waits" }, new MemoryStream(First), CancellationToken.None));
        StringAssert.Contains(busy.Message, "asks to wait");
        Assert.IsFalse(google.Files.Values.Any(static kept => kept.Name == "waits.alta-artifact.zip"));
        google.Busy = false;
        // Nor is a refusal that Google did not word, as the page of something on the way.
        google.RefusedOnTheWay = true;
        await Assert.ThrowsExactlyAsync<IOException>(async () => await fresh.Store.ReadAsync(reference, null, new MemoryStream(), CancellationToken.None));
        google.RefusedOnTheWay = false;
        Assert.AreEqual(GoogleDriveArtifactStore.Root, (await fresh.Store.ReadAsync(reference, null, new MemoryStream(), CancellationToken.None)).LocationId);
        Assert.AreEqual(roots + 3, google.RootRequests);
    }

    [TestMethod]
    public async Task AFolderOrAFileOfTheDrive_IsGivenByTheUserInThePickerOfGoogle()
    {
        using var temp = TestTempDirectory.Create();
        using var google = new FakeGoogle();
        // A build without the key of the Picker signs the user in, and keeps to the top of the drive.
        using var plain = new Drive(Path.Combine(temp.Path, "plain"), google, picker: false);
        Assert.AreEqual(GoogleDriveArtifactStore.Root, (await plain.Store.ConnectAsync(null, CancellationToken.None))!.Id);
        await Assert.ThrowsExactlyAsync<IOException>(async () => await plain.Store.PickAsync(CancellationToken.None));

        var folder = google.Add("Shared artifacts", "elsewhere", [], "application/vnd.google-apps.folder");
        using var drive = new Drive(temp.Path, google) { Picked = word => $$"""{ "word": "{{word}}", "id": "{{folder}}", "name": "A name the page says" }""" };
        var place = await drive.Store.ConnectAsync(null, CancellationToken.None);
        // What the page says is an id: the folder and its name are what Google says of it.
        Assert.AreEqual((folder, "Shared artifacts"), (place!.Id, place.DisplayName));
        // The page of the Picker is one of this computer, at an address of its own, with what the Picker needs; it is
        // given once, and the choice is taken from that page alone.
        await drive.LastVisit;
        var picker = drive.Opened[^1];
        Assert.AreEqual("127.0.0.1", picker.Host);
        StringAssert.Contains(drive.PickerPage, "\"key\":\"picker-key\"");
        StringAssert.Contains(drive.PickerPage, "\"app\":\"1234\"");
        StringAssert.Contains(drive.PickerPage, "https://apis.google.com/js/api.js");
        Assert.AreEqual((HttpStatusCode.NotFound, HttpStatusCode.BadRequest, HttpStatusCode.OK), (drive.SecondLoad, drive.ChoiceWithoutTheWord, drive.Choice));
        CollectionAssert.AreEqual(new[] { GoogleDriveArtifactStore.Root, folder }, (await drive.Store.GetStatusAsync(CancellationToken.None)).Locations.Select(static location => location.Id).ToArray());

        // An artifact goes to that folder, and is listed there.
        var created = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "deck", LocationId = folder }, new MemoryStream(First), CancellationToken.None);
        Assert.AreEqual((folder, folder), (created.Item!.LocationId, google.Files[created.Item.Reference].Parent));
        Assert.AreEqual(1, (await drive.Store.ListAsync(folder, CancellationToken.None)).Count);
        Assert.AreEqual(0, (await drive.Store.ListAsync(GoogleDriveArtifactStore.Root, CancellationToken.None)).Count);
        Assert.AreEqual(folder, (await drive.Store.ReadAsync(created.Item.Reference, null, new MemoryStream(), CancellationToken.None)).LocationId);

        // What the user chose that is no folder connects nothing; nor does a choice of nothing.
        drive.Picked = word => $$"""{ "word": "{{word}}", "id": "{{created.Item.Reference}}", "name": "deck.alta-artifact.zip" }""";
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.ConnectAsync(null, CancellationToken.None));
        drive.Picked = static word => $$"""{ "word": "{{word}}" }""";
        Assert.IsNull(await drive.Store.ConnectAsync(null, CancellationToken.None));

        // One zip the user chooses, which somebody shared for reading only, is an artifact of the store. It is in no
        // place the user connected, and not at the top of the drive: naming a place for it later makes a copy there.
        var shared = google.Add("plan.alta-artifact.zip", "a-folder-of-somebody", Second);
        google.Files[shared].ReadOnly = true;
        drive.Picked = word => $$"""{ "word": "{{word}}", "id": "{{shared}}", "name": "plan.alta-artifact.zip" }""";
        var picked = await drive.Store.PickAsync(CancellationToken.None);
        Assert.AreEqual(("plan", (string?)null), (picked!.Name, picked.LocationId));
        using var read = new MemoryStream();
        await drive.Store.ReadAsync(shared, null, read, CancellationToken.None);
        CollectionAssert.AreEqual(Second, read.ToArray());

        // A place is forgotten without anything of the drive changing; the top of the drive is not a place to forget.
        await drive.Store.DisconnectAsync(folder, CancellationToken.None);
        Assert.AreEqual(1, (await drive.Store.GetStatusAsync(CancellationToken.None)).Locations.Count);
        Assert.IsTrue(google.Files.ContainsKey(created.Item.Reference));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.ListAsync(folder, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.DisconnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None));
        // Its artifact is then in no place the user connected.
        Assert.IsNull((await drive.Store.ReadAsync(created.Item.Reference, null, new MemoryStream(), CancellationToken.None)).LocationId);

        // Who signs in again keeps the places of the sign-in before as the same account only: by what Google names it
        // by for good, whatever it is called now. (Google no longer takes what was kept: the user signs in anew.)
        async Task SignInAnewAsync(string claims)
        {
            (google.Claims, google.RefuseRefresh) = (claims, true);
            drive.Time.Advance(TimeSpan.FromHours(2));
            await drive.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None);
            google.RefuseRefresh = false;
        }

        drive.Picked = word => $$"""{ "word": "{{word}}", "id": "{{folder}}", "name": "Shared artifacts" }""";
        await drive.Store.ConnectAsync(null, CancellationToken.None);
        await SignInAnewAsync("""{ "email": "renamed@example.com", "sub": "subject-1" }""");
        var renamed = await drive.Store.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual("renamed@example.com", renamed.Account);
        CollectionAssert.AreEqual(new[] { GoogleDriveArtifactStore.Root, folder }, renamed.Locations.Select(static location => location.Id).ToArray());
        // Another account that is called the same has none of them.
        await SignInAnewAsync("""{ "email": "renamed@example.com", "sub": "subject-2" }""");
        CollectionAssert.AreEqual(new[] { GoogleDriveArtifactStore.Root }, (await drive.Store.GetStatusAsync(CancellationToken.None)).Locations.Select(static location => location.Id).ToArray());

        // What names a sign-in for whoever chose a place under it holds nothing of it, and is another for another
        // account, whatever the two are called. A zip is written for the sign-in its writer saw, and for no other:
        // nothing is asked of Google under another.
        var seen = (await drive.Store.GetStatusAsync(CancellationToken.None)).AccountKey!;
        await SignInAnewAsync("""{ "email": "renamed@example.com", "sub": "subject-3" }""");
        var now = await drive.Store.GetStatusAsync(CancellationToken.None);
        Assert.AreEqual(("renamed@example.com", 32, false), (now.Account, seen.Length, seen == now.AccountKey));
        Assert.IsFalse(now.AccountKey!.Contains(drive.Account.SignIn[2..], StringComparison.Ordinal), "The key is made from what names the sign-in, and does not show it.");
        // It is made with what this CodeAlta drew when it started: another one, on the same sign-in, names it another
        // way, so that a key says nothing outside the process it was given in, and nothing can be tried against it.
        using (var twin = new Drive(temp.Path, google))
        {
            var theirs = await twin.Store.GetStatusAsync(CancellationToken.None);
            Assert.AreEqual((now.Account, false), (theirs.Account, theirs.AccountKey == now.AccountKey));
        }

        var asked = google.ApiRequests;
        await Assert.ThrowsExactlyAsync<ArtifactStoreAccountChangedException>(async () =>
            await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "for-the-other", AccountKey = seen }, new MemoryStream(First), CancellationToken.None));
        Assert.AreEqual(asked, google.ApiRequests, "Nothing is asked of Google under another sign-in than the one the zip is written for.");
        Assert.IsNotNull((await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "for-this-one", AccountKey = now.AccountKey }, new MemoryStream(First), CancellationToken.None)).Item);
        Assert.IsFalse(google.Files.Values.Any(static file => file.Name.StartsWith("for-the-other", StringComparison.Ordinal)));

        // While the Picker is open, another CodeAlta signs the user out, and in again. What is chosen is then neither
        // looked at nor kept: the Picker was shown for another sign-in.
        using var elsewhere = new Drive(temp.Path, google);
        var (requests, pickedUnder) = (0, drive.Account.SignIn);
        drive.Picked = word =>
        {
            elsewhere.Store.SignOutAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
            elsewhere.Store.ConnectAsync(GoogleDriveArtifactStore.Root, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            requests = google.ApiRequests;
            return $$"""{ "word": "{{word}}", "id": "{{folder}}", "name": "Shared artifacts" }""";
        };
        var switched = await Assert.ThrowsAsync<IOException>(async () => await drive.Store.ConnectAsync(null, CancellationToken.None));
        StringAssert.Contains(switched.Message, "changed while it was used");
        Assert.AreEqual(requests, google.ApiRequests, "Nothing is asked of Google under the other sign-in.");
        CollectionAssert.AreEqual(new[] { GoogleDriveArtifactStore.Root }, (await drive.Store.GetStatusAsync(CancellationToken.None)).Locations.Select(static location => location.Id).ToArray());
        // A place that was looked at under one sign-in is not recorded once the file holds another, nor once it holds none.
        var chosen = new ArtifactStoreLocation(folder, "Shared artifacts");
        await Assert.ThrowsExactlyAsync<ArtifactStoreAccountChangedException>(async () => await drive.Account.ConnectAsync(chosen, pickedUnder, CancellationToken.None));
        await drive.Store.SignOutAsync(CancellationToken.None);
        await Assert.ThrowsExactlyAsync<ArtifactStoreAccountChangedException>(async () => await drive.Account.ConnectAsync(chosen, pickedUnder, CancellationToken.None));
        Assert.IsFalse(File.Exists(Path.Combine(temp.Path, "state", "google-drive.bin")));
    }

    // The store with what stands for the user: a browser that answers the sign-in and the Picker, a clock, a folder.
    private sealed class Drive : IDisposable
    {
        private readonly HttpClient _http;
        private readonly HttpClient _browser = new();
        private readonly DriveAccount _account;
        private readonly DriveOAuth _oauth;
        private readonly DriveOAuthClient _client;
        private readonly List<Task> _visits = [];

        public Drive(string root, FakeGoogle google, bool picker = true, XorProtector? protector = null)
        {
            _http = new HttpClient(google, disposeHandler: false);
            _client = GoogleDriveArtifactStore.Client() with { ClientId = "client-1", ClientSecret = "desktop-secret" };
            _oauth = new DriveOAuth(_http, Open, Time);
            _account = new DriveAccount(_client, _oauth, () => Path.Combine(root, "state"), "google-drive.bin", (_, _) => protector ?? new XorProtector(), Time);
            Store = new GoogleDriveArtifactStore(new DriveHttp(_http, _account), picker ? new GooglePicker("picker-key", "1234-abc.apps.googleusercontent.com", Open, Time) : null);
            Google = google;
        }

        public FakeGoogle Google { get; }

        public GoogleDriveArtifactStore Store { get; }

        public DriveAccount Account => _account;

        public ManualClock Time { get; } = new();

        /// <summary>The addresses the browser of the user was asked to open.</summary>
        public List<Uri> Opened { get; } = [];

        /// <summary>What the page of the provider sends back for a sign-in, from the state it was given.</summary>
        public Func<string, string> Answer { get; init; } = static state => $"code=code-1&state={state}";

        /// <summary>What the user chooses in the Picker, as the page sends it back, from the word the page was given.</summary>
        public Func<string, string> Picked { get; set; } = static word => $$"""{ "word": "{{word}}" }""";

        /// <summary>The page the browser was shown when it came back from the provider.</summary>
        public string CallbackPage { get; private set; } = string.Empty;

        /// <summary>The page of the Picker the browser loaded last.</summary>
        public string PickerPage { get; private set; } = string.Empty;

        /// <summary>What the page of the Picker answers when it is asked a second time.</summary>
        public HttpStatusCode SecondLoad { get; private set; }

        /// <summary>What a choice that does not carry the word of the page is answered.</summary>
        public HttpStatusCode ChoiceWithoutTheWord { get; private set; }

        /// <summary>What the choice of the page is answered.</summary>
        public HttpStatusCode Choice { get; private set; }

        /// <summary>What the browser did at the address it was last sent to, once it is done.</summary>
        public Task LastVisit { get; private set; } = Task.CompletedTask;

        // A sign-in that gets no answer of its own ends when its time does: a short one here.
        public Task SignInWithoutAnAnswerAsync() => _oauth.AuthorizeAsync(_client, TestTime.Milliseconds(400), CancellationToken.None);

        // The browser of the user: it goes where it is sent, and does what the user would.
        private bool Open(Uri address)
        {
            Opened.Add(address);
            var visit = Task.Run(async () =>
            {
                if (address.Host == "accounts.google.com")
                {
                    var asked = HttpUtility.ParseQueryString(address.Query);
                    Google.Challenge = asked["code_challenge"];
                    CallbackPage = await _browser.GetStringAsync($"{asked["redirect_uri"]}?{Answer(asked["state"]!)}");
                    return;
                }

                PickerPage = await _browser.GetStringAsync(address);
                var word = PickerPage[(PickerPage.IndexOf("\"word\":\"", StringComparison.Ordinal) + 8)..];
                word = word[..word.IndexOf('"')];
                using (var second = await _browser.GetAsync(address)) SecondLoad = second.StatusCode;
                using (var wrong = await _browser.PostAsync(new Uri(address, "picked"), new StringContent("""{ "word": "guessed", "id": "x" }""", Encoding.UTF8, "text/plain"))) ChoiceWithoutTheWord = wrong.StatusCode;
                using var answer = await _browser.PostAsync(new Uri(address, "picked"), new StringContent(Picked(word), Encoding.UTF8, "text/plain"));
                Choice = answer.StatusCode;
            });
            // Negative OAuth tests do not await LastVisit; observe faults so GC finalization cannot surface them in another test.
            _ = visit.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            lock (_visits) _visits.Add(visit);
            LastVisit = visit;
            return true;
        }

        public void Dispose()
        {
            _account.Dispose();
            _http.Dispose();
            _browser.Dispose();
            Task[] visits;
            lock (_visits) visits = [.. _visits];
            try { Task.WaitAll(visits, TestTime.Seconds(5)); }
            catch (AggregateException) { }
        }
    }

    // Writes the file of a sign-in as a build before sign-ins had an id wrote it.
    private static void WriteAnOlderState(string path, string refreshToken, string account, string? folder = null)
    {
        object[] places = folder is null ? [] : [new Dictionary<string, object> { ["id"] = folder, ["name"] = "A folder" }];
        var state = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, object> { ["refreshToken"] = refreshToken, ["account"] = account, ["locations"] = places }));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, object> { ["schemaVersion"] = 1, ["protection"] = "test", ["state"] = Convert.ToBase64String(new XorProtector().Protect(state)) }));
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
        public string Kind { get; init; } = "test";

        /// <summary>Whether the key store behind the protection cannot be used now.</summary>
        public bool Locked { get; set; }

        public byte[] Protect(ReadOnlySpan<byte> value) => Locked ? throw new SecretStoreUnavailableException("The key store is locked.") : [.. value.ToArray().Select(static part => (byte)(part ^ 0x5A))];

        public byte[] Unprotect(ReadOnlySpan<byte> protectedValue) => Protect(protectedValue);
    }

    // Google, as far as a store uses it: the token endpoint of an installed application, and the files of the Drive API.
    private sealed class FakeGoogle : HttpMessageHandler
    {
        /// <summary>The id Google gives the top of the drive: what a file there has as its folder. `root` is only a way to name it in a request.</summary>
        public const string RootId = "0AHx9-top-of-the-drive";

        private readonly Dictionary<string, (string? FileId, JsonElement Metadata)> _sessions = [];
        private readonly HashSet<string> _tokens = [];
        private int _ids;

        public Dictionary<string, FakeFile> Files { get; } = new(StringComparer.Ordinal);

        public string? Challenge { get; set; }

        public int Authorizations { get; private set; }

        public int Refreshes { get; private set; }

        public bool RefuseRefresh { get; set; }

        /// <summary>The scopes the user left on when signing in.</summary>
        public string GrantedScope { get; set; } = $"openid email {DriveScope}";

        public bool SomeoneElseWritesFirst { get; set; }

        public bool SomeoneElseWritesAfter { get; set; }

        public bool RefusePins { get; set; }

        /// <summary>Whether the top of the drive is refused to the application, which is given single files.</summary>
        public bool RefuseRoot { get; init; }

        /// <summary>Gets or sets whether Google asks to wait when it is asked the top of the drive, or an id for a file to make.</summary>
        public bool Busy { get; set; }

        /// <summary>Gets or sets whether a request for the top of the drive is refused by something on the way, in words that are not Google's.</summary>
        public bool RefusedOnTheWay { get; set; }

        /// <summary>Gets or sets whether the answer to the next upload names the file and no more.</summary>
        public bool BareAnswer { get; set; }

        /// <summary>Gets or sets what Google says of who signs in: the account as it is shown, and what names it for good.</summary>
        public string Claims { get; set; } = """{ "email": "person@example.com", "sub": "subject-1" }""";

        /// <summary>The times the top of the drive was asked for.</summary>
        public int RootRequests { get; private set; }

        /// <summary>The requests the Drive API was sent.</summary>
        public int ApiRequests { get; private set; }

        /// <summary>Whether the answer to the next upload Google takes is lost on its way: the upload is taken all the same.</summary>
        public bool LoseTheAnswer { get; set; }

        /// <summary>Whether Google asks to wait when an older revision is read.</summary>
        public bool SlowDown { get; set; }

        /// <summary>Runs once, when a token is asked for with what was kept, before Google looks at it.</summary>
        public Action? BeforeARefreshIsAnswered { get; set; }

        /// <summary>What keeps a user signed in, as Google gives it at a sign-in.</summary>
        public string RefreshToken { get; set; } = "refresh-1";

        /// <summary>Whether a token asked for with what was kept comes with a new one to keep, which ends the one before.</summary>
        public bool Rotates { get; set; }

        /// <summary>What Google still takes to keep a user signed in.</summary>
        public HashSet<string> Kept { get; } = ["refresh-1"];

        /// <summary>Whether Google makes the id of a file before the file, when asked.</summary>
        public bool MakesIds { get; set; } = true;

        /// <summary>Whether the bytes of an older revision are refused as the request of nobody, whatever its token.</summary>
        public bool ForgetsWhoAsksForARevision { get; set; }

        public bool Full { get; set; }

        /// <summary>The most entries of one page of a list; 0 for all of them.</summary>
        public int PageSize { get; init; }

        /// <summary>Called once, at the first request that follows an upload Google took: its caller gives up then.</summary>
        public Action? AfterAnUpload { get; set; }

        private bool _uploaded;

        public void RevokeAccessTokens() => _tokens.Clear();

        public string Add(string name, string parent, byte[] bytes, string type = "application/zip", bool trashed = false)
        {
            var id = $"file-{++_ids}";
            Files[id] = new FakeFile { Name = name, Parent = parent, Type = type, Trashed = trashed, Revisions = { new FakeRevision { Id = $"rev-{++_ids}", Bytes = bytes } } };
            return id;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            if (uri.Host == "oauth2.googleapis.com") return Token(HttpUtility.ParseQueryString(Encoding.UTF8.GetString(body)));
            if (uri.Host != "www.googleapis.com") return new HttpResponseMessage(HttpStatusCode.BadGateway);
            ApiRequests++;
            if (request.Headers.Authorization is not { Scheme: "Bearer", Parameter: { } token } || !_tokens.Contains(token)) return Error(HttpStatusCode.Unauthorized, "authError", "Invalid Credentials");
            var query = HttpUtility.ParseQueryString(uri.Query);
            var path = uri.AbsolutePath;
            if (path.StartsWith("/upload/drive/v3/files", StringComparison.Ordinal)) return Upload(request, path, query, body);
            if (_uploaded && AfterAnUpload is { } after)
            {
                (_uploaded, AfterAnUpload) = (false, null);
                after();
            }

            var parts = path["/drive/v3/files".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return List(query);
            if (parts is ["generateIds"])
            {
                if (Busy) return Error(HttpStatusCode.Forbidden, "userRateLimitExceeded", "User Rate Limit Exceeded.");
                if (!MakesIds) return Error(HttpStatusCode.Forbidden, "insufficientPermissions", "Insufficient Permission.");
                return Json(writer =>
                {
                    writer.WriteStartArray("ids");
                    writer.WriteStringValue($"made-{++_ids}");
                    writer.WriteEndArray();
                });
            }

            // `root` names the top of the drive in a request.
            if (parts is ["root"])
            {
                RootRequests++;
                if (RefusedOnTheWay) return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("<html><body>Access denied by the proxy.</body></html>", Encoding.UTF8, "text/html") };
                if (Busy) return Error(HttpStatusCode.Forbidden, "userRateLimitExceeded", "User Rate Limit Exceeded.");
                return RefuseRoot ? Error(HttpStatusCode.NotFound, "notFound", "File not found: root.") : Json(static writer => writer.WriteString("id", RootId));
            }

            if (!Files.TryGetValue(parts[0], out var file)) return Error(HttpStatusCode.NotFound, "notFound", $"File not found: {parts[0]}.");
            if (parts.Length == 1)
            {
                return query["alt"] == "media"
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file.Revisions[^1].Bytes) }
                    : Json(writer => Write(writer, parts[0], file));
            }

            // The revisions of a file are for who may write it.
            if (file.ReadOnly) return Error(HttpStatusCode.Forbidden, "insufficientFilePermissions", "The user does not have sufficient permissions for this file.");
            if (parts.Length == 2 && parts[1] == "revisions")
            {
                var from = int.TryParse(query["pageToken"], out var given) ? given : 0;
                var count = PageSize > 0 ? PageSize : file.Revisions.Count;
                return Json(writer =>
                {
                    if (from + count < file.Revisions.Count) writer.WriteString("nextPageToken", (from + count).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    writer.WriteStartArray("revisions");
                    foreach (var revision in file.Revisions.Skip(from).Take(count))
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
                    if (RefusePins) return Error(HttpStatusCode.Forbidden, "revisionsLimitExceeded", "The limit of revisions kept forever is reached.");
                    found.KeepForever = true;
                    return Json(writer =>
                    {
                        writer.WriteString("id", found.Id);
                        writer.WriteBoolean("keepForever", true);
                    });
                }

                if (ForgetsWhoAsksForARevision && query["alt"] == "media") return Error(HttpStatusCode.Unauthorized, "authError", "Invalid Credentials");
                if (SlowDown && query["alt"] == "media") return Error(HttpStatusCode.Forbidden, "userRateLimitExceeded", "User Rate Limit Exceeded.");
                // The bytes of a revision that is not the head are given while it is kept for good.
                return query["alt"] == "media" && (found.KeepForever || found == file.Revisions[^1])
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(found.Bytes) }
                    : Error(HttpStatusCode.Forbidden, "revisionNotDownloadable", "Only revisions kept forever can be downloaded.");
            }

            return Error(HttpStatusCode.NotFound, "notFound", "Revision not found.");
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
                // A refresh names no scope.
                if (form["scope"] is not null) return TokenError("invalid_scope");
                if (BeforeARefreshIsAnswered is { } before)
                {
                    BeforeARefreshIsAnswered = null;
                    before();
                }

                if (RefuseRefresh || form["refresh_token"] is not { } kept || !Kept.Contains(kept)) return TokenError("invalid_grant");
                Refreshes++;
                if (Rotates)
                {
                    Kept.Remove(kept);
                    RefreshToken = $"refresh-{++_ids}";
                    Kept.Add(RefreshToken);
                }

            }
            else
            {
                return TokenError("unsupported_grant_type");
            }

            var access = $"access-{++_ids}";
            _tokens.Add(access);
            var claims = Convert.ToBase64String(Encoding.UTF8.GetBytes(Claims)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return Json(writer =>
            {
                writer.WriteString("access_token", access);
                writer.WriteNumber("expires_in", 3600);
                writer.WriteString("scope", GrantedScope);
                if (form["grant_type"] == "authorization_code" || Rotates) writer.WriteString("refresh_token", RefreshToken);
                writer.WriteString("id_token", $"e30.{claims}.c2ln");
            });
        }

        private HttpResponseMessage Upload(HttpRequestMessage request, string path, System.Collections.Specialized.NameValueCollection query, byte[] body)
        {
            if (query["upload_id"] is { } session)
            {
                if (request.Method != HttpMethod.Put || !_sessions.Remove(session, out var begun)) return Error(HttpStatusCode.NotFound, "notFound", "No such upload.");
                if (request.Content?.Headers.ContentType?.MediaType != "application/zip") return Error(HttpStatusCode.BadRequest, "badContent", "The bytes of an upload have a type.");
                var id = begun.FileId ?? (begun.Metadata.TryGetProperty("id", out var made) ? made.GetString()! : $"file-{++_ids}");
                if (!Files.TryGetValue(id, out var file))
                {
                    var parent = begun.Metadata.GetProperty("parents")[0].GetString()!;
                    Files[id] = file = new FakeFile { Name = begun.Metadata.GetProperty("name").GetString()!, Parent = parent == "root" ? RootId : parent, Type = "application/zip" };
                }

                if (begun.Metadata.TryGetProperty("appProperties", out var properties))
                {
                    foreach (var property in properties.EnumerateObject()) file.Properties[property.Name] = property.Value.GetString()!;
                }

                file.Revisions.Add(new FakeRevision { Id = $"rev-{++_ids}", Bytes = body });
                var mine = file.Revisions.Count;
                // Someone else saves the file right after.
                if (SomeoneElseWritesAfter) file.Revisions.Add(new FakeRevision { Id = $"rev-{++_ids}", Bytes = [8, 8], Author = "someone@example.com" });
                // (An upload that was taken before anybody asked to be told is not the one that is waited for.)
                _uploaded = AfterAnUpload is not null;
                if (LoseTheAnswer)
                {
                    LoseTheAnswer = false;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                }

                if (BareAnswer)
                {
                    BareAnswer = false;
                    return Json(writer =>
                    {
                        writer.WriteString("id", id);
                        writer.WriteString("name", file.Name);
                    });
                }

                return Json(writer => Write(writer, id, file, mine));
            }

            if (query["uploadType"] != "resumable") return Error(HttpStatusCode.BadRequest, "badRequest", "Only resumable uploads here.");
            if (Full) return Error(HttpStatusCode.Forbidden, "storageQuotaExceeded", "The user's Drive storage quota has been exceeded.");
            var target = path["/upload/drive/v3/files".Length..].Trim('/');
            if (request.Method == HttpMethod.Patch)
            {
                if (!Files.TryGetValue(target, out var existing)) return Error(HttpStatusCode.NotFound, "notFound", $"File not found: {target}.");
                if (existing.ReadOnly) return Error(HttpStatusCode.Forbidden, "insufficientFilePermissions", "The user does not have sufficient permissions for this file.");
                // Someone else saves the file now, between the check of the store and its write.
                if (SomeoneElseWritesFirst) existing.Revisions.Add(new FakeRevision { Id = $"rev-{++_ids}", Bytes = [9, 9, 9], Author = "someone@example.com" });
            }
            else if (request.Method != HttpMethod.Post || target.Length != 0)
            {
                return Error(HttpStatusCode.BadRequest, "badRequest", "Not an upload.");
            }

            var upload = $"upload-{++_ids}";
            _sessions[upload] = (request.Method == HttpMethod.Patch ? target : null, JsonDocument.Parse(body).RootElement.Clone());
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Location = new Uri($"https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&upload_id={upload}");
            return response;
        }

        // A query of the Drive API, as far as the store writes one. A name is searched whole (`name = '…'`): what
        // searches inside a name matches its start in Google Drive, never its end, and is refused here.
        private HttpResponseMessage List(System.Collections.Specialized.NameValueCollection parameters)
        {
            var query = parameters["q"] ?? string.Empty;
            if (query.Contains("name contains", StringComparison.Ordinal)) return Error(HttpStatusCode.BadRequest, "invalid", "The tests take no search inside a name.");
            string? Quoted(string before) => query.IndexOf(before, StringComparison.Ordinal) is var at and >= 0 ? query[(at + before.Length)..query.IndexOf('\'', at + before.Length)] : null;
            var named = Quoted("name = '");
            var folders = !query.Contains("mimeType != 'application/vnd.google-apps.folder'", StringComparison.Ordinal);
            var parent = query.IndexOf("' in parents", StringComparison.Ordinal) is var end and > 0 ? query[(query.LastIndexOf('\'', end - 1) + 1)..end] : null;
            if (parent == "root") parent = RootId;
            var found = Files.OrderBy(static file => file.Key, StringComparer.Ordinal)
                .Where(file => !file.Value.Trashed && (named is null || file.Value.Name == named) && (parent is null || file.Value.Parent == parent) && (folders || file.Value.Type != "application/vnd.google-apps.folder"))
                .ToArray();
            var from = int.TryParse(parameters["pageToken"], out var given) ? given : 0;
            var count = PageSize > 0 ? PageSize : found.Length;
            return Json(writer =>
            {
                if (from + count < found.Length) writer.WriteString("nextPageToken", (from + count).ToString(System.Globalization.CultureInfo.InvariantCulture));
                writer.WriteStartArray("files");
                foreach (var (id, file) in found.Skip(from).Take(count))
                {
                    writer.WriteStartObject();
                    Write(writer, id, file);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            });
        }

        private static void Write(Utf8JsonWriter writer, string id, FakeFile file, int? head = null)
        {
            var revision = file.Revisions[(head ?? file.Revisions.Count) - 1];
            writer.WriteString("id", id);
            writer.WriteString("name", file.Name);
            writer.WriteString("mimeType", file.Type);
            writer.WriteString("headRevisionId", revision.Id);
            writer.WriteString("md5Checksum", Convert.ToHexStringLower(MD5.HashData(revision.Bytes)));
            writer.WriteString("modifiedTime", "2026-11-27T12:00:00.000Z");
            writer.WriteString("size", revision.Bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            writer.WriteStartArray("parents");
            writer.WriteStringValue(file.Parent);
            writer.WriteEndArray();
            writer.WriteStartObject("appProperties");
            foreach (var (name, value) in file.Properties) writer.WriteString(name, value);
            writer.WriteEndObject();
            writer.WriteBoolean("trashed", file.Trashed);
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

        // An error as the Drive API writes one: a message, and the reason of its first error.
        private static HttpResponseMessage Error(HttpStatusCode status, string reason, string message) => Json(writer =>
        {
            writer.WriteStartObject("error");
            writer.WriteString("message", message);
            writer.WriteStartArray("errors");
            writer.WriteStartObject();
            writer.WriteString("reason", reason);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }, status);

        private static HttpResponseMessage TokenError(string code) => Json(writer => writer.WriteString("error", code), HttpStatusCode.BadRequest);
    }

    private sealed class FakeFile
    {
        public required string Name { get; init; }

        public required string Parent { get; init; }

        public required string Type { get; init; }

        public bool Trashed { get; init; }

        /// <summary>Whether the account may read the file and nothing more: somebody shared it for reading.</summary>
        public bool ReadOnly { get; set; }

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
