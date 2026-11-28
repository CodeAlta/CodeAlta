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
        Assert.AreEqual((true, "person@contoso.example", Microsoft365ArtifactStore.AppFolder, true), (status.Ready, status.Account, status.Locations.Single().Id, status.Locations.Single().Permanent));
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.ConnectAsync("Documents", CancellationToken.None));

        // A new artifact: one zip in that folder, written through an upload session, the one way of writing for which
        // Microsoft documents a condition. The same name again is refused by Microsoft itself.
        var created = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "q4-metrics" }, new MemoryStream(First), CancellationToken.None);
        var item = created.Item!;
        Assert.AreEqual(("q4-metrics", Microsoft365ArtifactStore.AppFolder, (long?)First.Length, "drive-1/item-1"), (item.Name, item.LocationId, item.Size, item.Reference));
        Assert.AreEqual(("fail", 1, 0), (graph.LastConflictBehavior, graph.Parts, graph.PartsWithAToken));
        var again = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "q4-metrics" }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, item.Revision, (ArtifactStoreItem?)null), (again.Conflict, again.CurrentRevision, again.Item));

        // A writer who read another revision is told before anything is sent, and the file is what it was.
        var sessions = graph.Sessions;
        var stale = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = "\"{OTHER},9\"" }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, item.Revision, sessions), (stale.Conflict, stale.CurrentRevision, graph.Sessions));
        CollectionAssert.AreEqual(First, graph.Files["item-1"].Versions[^1]);
        // Somebody writes just after the file was looked at: the tag goes with the session, and Microsoft refuses it there.
        var other = Encoding.UTF8.GetBytes("somebody else's zip");
        graph.BeforeSession = () => graph.Files["item-1"].Versions.Add(other);
        var crossed = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = item.Revision }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, graph.Files["item-1"].Tag, item.Revision), (crossed.Conflict, crossed.CurrentRevision, graph.LastIfMatch));
        CollectionAssert.AreEqual(other, graph.Files["item-1"].Versions[^1]);
        graph.Files["item-1"].Versions.RemoveAt(1);
        var written = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = item.Revision, LocationId = Microsoft365ArtifactStore.AppFolder }, new MemoryStream(Second), CancellationToken.None);
        Assert.IsFalse(written.Conflict);
        Assert.AreNotEqual(item.Revision, written.Item!.Revision);
        Assert.AreEqual(("replace", Microsoft365ArtifactStore.AppFolder), (graph.LastConflictBehavior, written.Item.LocationId));

        // Read as it is, and at an older version, by the id Microsoft gives it, which is no number. The bytes come
        // from another address, which gets no token. What is said of an older version is not the size of the file as it is.
        using var head = new MemoryStream();
        Assert.AreEqual(written.Item.Revision, (await drive.Store.ReadAsync(item.Reference, null, head, CancellationToken.None)).Revision);
        CollectionAssert.AreEqual(Second, head.ToArray());
        using var old = new MemoryStream();
        var older = await drive.Store.ReadAsync(item.Reference, "ver1.0", old, CancellationToken.None);
        CollectionAssert.AreEqual(First, old.ToArray());
        Assert.AreEqual(("ver1.0", (long?)null), (older.Revision, older.Size));
        Assert.AreEqual((2, 0), (graph.Downloads, graph.DownloadsWithAToken));
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await drive.Store.ReadAsync(item.Reference, "ver9.0", new MemoryStream(), CancellationToken.None));
        // The tag the file had is no id of a version; and what would leave the address of the versions is asked of nobody.
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await drive.Store.ReadAsync(item.Reference, item.Revision, new MemoryStream(), CancellationToken.None));
        var downloads = graph.Downloads;
        foreach (var revision in new[] { "..", ".", "ver1.0/../..", "a b", "a%2f" })
            await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await drive.Store.ReadAsync(item.Reference, revision, new MemoryStream(), CancellationToken.None), $"revision `{revision}`");
        Assert.AreEqual(downloads, graph.Downloads);
        await Assert.ThrowsExactlyAsync<FileNotFoundException>(async () => await drive.Store.ReadAsync("drive-1/missing", null, new MemoryStream(), CancellationToken.None));
        // What names a file goes into an address: nothing but two ids of the drive does.
        var requests = graph.Requests;
        foreach (var reference in new[] { "item-1", "drive-1/item-1/content", "drive-1/../me", "drive 1/item-1", "drive-1/..", "./item-1" })
            await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.ReadAsync(reference, null, new MemoryStream(), CancellationToken.None), reference);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "x", LocationId = "Documents" }, new MemoryStream(First), CancellationToken.None));
        // The revision a writer read is one tag, as Microsoft gave it: not "whatever the file is", not one of several.
        foreach (var revision in new[] { "", "*", "\"a\", \"b\"", "W/\"a\"", "\"a\"\r\nX-Other: 1", "a,b", "\"", "\"a\\\"b\"" })
        {
            await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
                await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = revision }, new MemoryStream(First), CancellationToken.None), $"revision `{revision}`");
        }

        Assert.AreEqual(requests, graph.Requests, "None of these was asked of Microsoft.");

        // Listed, with its versions the latest first (the latest named as the file is), and its address.
        graph.Add("notes.txt", First);
        var listed = (await drive.Store.ListAsync(null, CancellationToken.None)).Single();
        Assert.AreEqual((item.Reference, written.Item.Revision), (listed.Reference, listed.Revision));
        var revisions = await drive.Store.ListRevisionsAsync(item.Reference, 10, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { written.Item.Revision, "ver1.0" }, revisions.Select(static revision => revision.Id).ToArray());
        Assert.AreEqual(1, (await drive.Store.ListRevisionsAsync(item.Reference, 1, CancellationToken.None)).Count);
        Assert.AreEqual(0, (await drive.Store.ListRevisionsAsync(item.Reference, 0, CancellationToken.None)).Count);
        Assert.AreEqual("https://contoso-my.sharepoint.example/item-1", (await drive.Store.GetLinkAsync(item.Reference, null, CancellationToken.None))!.AbsoluteUri);
        Assert.IsNull(await drive.Store.GetLinkAsync(item.Reference, "ver1.0", CancellationToken.None), "Microsoft has no address for a version.");

        // A large zip is written in parts, at an address that gets no token.
        var large = RandomNumberGenerator.GetBytes(Microsoft365ArtifactStore.PartBytes + (700 * 1024));
        var parts = graph.Parts;
        var big = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = written.Item.Revision }, new MemoryStream(large), CancellationToken.None);
        Assert.AreEqual((long?)large.Length, big.Item!.Size);
        CollectionAssert.AreEqual(large, graph.Files["item-1"].Versions[^1]);
        Assert.AreEqual((parts + 2, 0), (graph.Parts, graph.PartsWithAToken), "Two parts, sent where Microsoft said, without the token of the user.");
        var deck = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "deck" }, new MemoryStream(large), CancellationToken.None);
        Assert.AreEqual("deck", deck.Item!.Name);
        Assert.IsTrue((await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "deck" }, new MemoryStream(large), CancellationToken.None)).Conflict);

        // A personal account names a file by a tag without quotes: it is the revision as well.
        graph.Files["item-1"].Quoted = false;
        var plain = (await drive.Store.ListAsync(null, CancellationToken.None)).First(static listed => listed.Name == "q4-metrics").Revision!;
        Assert.IsFalse(plain.Contains('"'));
        Assert.IsFalse((await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = plain }, new MemoryStream(First), CancellationToken.None)).Conflict);
        Assert.AreEqual(plain, graph.LastIfMatch);
    }

    [TestMethod]
    public async Task WhatSomebodyElseWrites_IsNeitherTakenForWhatWasRead_NorWrittenOver_AndAWriteMicrosoftTookIsTold()
    {
        using var temp = TestTempDirectory.Create();
        using var graph = new FakeGraph();
        using var drive = new Drive(temp.Path, graph);
        await drive.Store.ConnectAsync(null, CancellationToken.None);
        var item = (await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "q4-metrics" }, new MemoryStream(First), CancellationToken.None)).Item!;
        var file = graph.Files["item-1"];
        var other = Encoding.UTF8.GetBytes("somebody else's zip");

        // Somebody writes between the look at the file and its bytes: the bytes of the one are not given under the revision of the other.
        graph.BeforeContent = () => { graph.BeforeContent = null; file.Versions.Add(other); };
        var torn = await Assert.ThrowsExactlyAsync<IOException>(async () => await drive.Store.ReadAsync(item.Reference, null, new MemoryStream(), CancellationToken.None));
        StringAssert.Contains(torn.Message, "changed in Microsoft 365 while it was read");
        using var again = new MemoryStream();
        var read = await drive.Store.ReadAsync(item.Reference, null, again, CancellationToken.None);
        CollectionAssert.AreEqual(other, again.ToArray());

        // Somebody writes while a large zip is on its way: Microsoft compared the tag when the upload started, so the
        // file is looked at once more before the part that ends it. Nothing is written over, and Microsoft keeps nothing of the upload.
        var large = RandomNumberGenerator.GetBytes(Microsoft365ArtifactStore.PartBytes + (700 * 1024));
        var third = Encoding.UTF8.GetBytes("a third zip");
        graph.AfterAPart = () => { graph.AfterAPart = null; file.Versions.Add(third); };
        var crossed = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = read.Revision }, new MemoryStream(large), CancellationToken.None);
        Assert.AreEqual((true, file.Tag, (ArtifactStoreItem?)null, 1), (crossed.Conflict, crossed.CurrentRevision, crossed.Item, graph.SessionsEnded));
        CollectionAssert.AreEqual(third, file.Versions[^1]);

        // A part Microsoft does not take ends the write, and the upload with it; a request sent to an address of an
        // upload that Microsoft no longer takes says nothing of the sign-in of the user.
        graph.FailPart = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsExactlyAsync<IOException>(async () => await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = file.Tag }, new MemoryStream(large), CancellationToken.None));
        graph.FailPart = HttpStatusCode.Unauthorized;
        var expired = await Assert.ThrowsExactlyAsync<IOException>(async () => await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = file.Tag }, new MemoryStream(large), CancellationToken.None));
        Assert.IsFalse(expired.Message.Contains("sign-in", StringComparison.Ordinal), expired.Message);
        graph.FailPart = null;
        Assert.AreEqual(3, graph.SessionsEnded);
        CollectionAssert.AreEqual(third, file.Versions[^1]);
        Assert.IsTrue((await drive.Store.GetStatusAsync(CancellationToken.None)).Ready);

        // A file of that name that came while a new artifact was on its way: Microsoft says so with the last part.
        graph.AfterAPart = () => { graph.AfterAPart = null; graph.Add("deck.alta-artifact.zip", other); };
        var taken = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "deck" }, new MemoryStream(large), CancellationToken.None);
        Assert.AreEqual((true, graph.Files["item-2"].Tag, (ArtifactStoreItem?)null), (taken.Conflict, taken.CurrentRevision, taken.Item));

        // Microsoft took the write, and its caller gives up while the answer is on its way: the write is told all the same.
        using var gone = new CancellationTokenSource();
        graph.OnTheLastPart = gone.Cancel;
        var told = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = file.Tag }, new MemoryStream(Second), gone.Token);
        graph.OnTheLastPart = null;
        Assert.AreEqual((false, file.Tag), (told.Conflict, told.Item!.Revision));
        CollectionAssert.AreEqual(Second, file.Versions[^1]);

        // An answer that names the file and nothing more, as the documentation of Microsoft shows one: the file is asked for.
        graph.BareReceipt = true;
        var bare = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = file.Tag }, new MemoryStream(First), CancellationToken.None);
        Assert.AreEqual((file.Tag, item.Reference, Microsoft365ArtifactStore.AppFolder), (bare.Item!.Revision, bare.Item.Reference, bare.Item.LocationId));
        var notes = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "notes" }, new MemoryStream(First), CancellationToken.None);
        Assert.AreEqual(("notes", graph.Files["item-3"].Tag), (notes.Item!.Name, notes.Item.Revision));
        graph.BareReceipt = false;

        // An answer that names the file and nothing more, and somebody wrote right after this write: what the file is
        // now is not what was written, so its tag is not taken for the one of this write, and the conflict is said.
        graph.BareReceipt = true;
        graph.OnTheLastPart = () => file.Versions.Add(other);
        var after = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = file.Tag }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, (string?)null, file.Tag), (after.Conflict, after.Item!.Revision, after.CurrentRevision));
        // The same for bytes of the same length. A drive that gives no sum of the bytes of a file (a work account) has
        // them read back and compared: the size of a file says nothing of who wrote it.
        var same = Second.Reverse().ToArray();
        var downloads = graph.Downloads;
        graph.OnTheLastPart = () => file.Versions.Add(same);
        var compared = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = file.Tag }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, (string?)null, file.Tag, downloads + 1), (compared.Conflict, compared.Item!.Revision, compared.CurrentRevision, graph.Downloads));
        // The bytes that are read back are those of the file as it is then. Somebody who writes between the look at
        // the file and its bytes, even the very same bytes, made another revision: the one that was looked at is not
        // said to be this write, and the revision the file has at the end is the one that is told.
        graph.OnTheLastPart = null;
        graph.BeforeContent = () => { graph.BeforeContent = null; file.Versions.Add([.. Second]); };
        var between = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = file.Tag }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, (string?)null, file.Tag), (between.Conflict, between.Item!.Revision, between.CurrentRevision));
        // A look after the bytes that tells no revision does not say that the file is still the one that was read:
        // the bytes are the same, and the write is not told as one whose revision is known.
        graph.BeforeContent = () => { graph.BeforeContent = null; file.NoTag = true; };
        var tagless = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = file.Tag }, new MemoryStream(Second), CancellationToken.None);
        file.NoTag = false;
        Assert.AreEqual((true, (string?)null, (string?)null), (tagless.Conflict, tagless.Item!.Revision, tagless.CurrentRevision), "No revision is told that the last look did not give.");
        // And where Microsoft gives the sum of the file, by that sum: nothing is read back.
        file.Sums = true;
        downloads = graph.Downloads;
        graph.OnTheLastPart = () => file.Versions.Add(same);
        var summed = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = file.Tag }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, (string?)null, file.Tag, downloads), (summed.Conflict, summed.Item!.Revision, summed.CurrentRevision, graph.Downloads));
        graph.OnTheLastPart = null;
        // With nobody after it, the file holds what was written: it is this write.
        var alone = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = file.Tag }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((false, file.Tag), (alone.Conflict, alone.Item!.Revision));
        graph.BareReceipt = false;
        // An answer that names another file than the one that was written is not the answer to this write.
        graph.ReceiptOf = "item-2";
        var mine = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = file.Tag }, new MemoryStream(First), CancellationToken.None);
        Assert.AreEqual((item.Reference, file.Tag, false), (mine.Item!.Reference, mine.Item.Revision, mine.Conflict));
        // The same for a new artifact: nothing is bound to the file such an answer names. The file that was made is
        // then known by its name alone, and a name is no identity (somebody may have moved the new file and put
        // another there): it is this write when it holds what was written, by the sum of its bytes where Microsoft
        // gives one, else by its bytes, read back.
        graph.SumsOfNewFiles = true;
        var roadmap = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "roadmap" }, new MemoryStream(First), CancellationToken.None);
        var made = graph.Files.Single(static kept => kept.Value.Name == "roadmap.alta-artifact.zip");
        Assert.AreEqual(("roadmap", false, made.Value.Tag), (roadmap.Item!.Name, roadmap.Conflict, roadmap.Item.Revision));
        StringAssert.EndsWith(roadmap.Item.Reference, "/" + made.Key);
        graph.SumsOfNewFiles = false;
        var plan = await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "plan" }, new MemoryStream(First), CancellationToken.None);
        Assert.AreEqual(("plan", false, graph.Files.Single(static kept => kept.Value.Name == "plan.alta-artifact.zip").Value.Tag), (plan.Item!.Name, plan.Conflict, plan.Item.Revision));
        // A file of that name that holds something else is not known to be this write: nothing is bound to it, and the
        // user is told where to look.
        graph.OnTheLastPart = () => graph.Files.Single(static kept => kept.Value.Name == "untold.alta-artifact.zip").Value.Versions.Add(First.Reverse().ToArray());
        var untold = await Assert.ThrowsExactlyAsync<IOException>(async () => await drive.Store.WriteAsync(new ArtifactStoreWrite { Name = "untold" }, new MemoryStream(First), CancellationToken.None));
        StringAssert.Contains(untold.Message, "did not say what it wrote");
        graph.OnTheLastPart = null;
        graph.ReceiptOf = null;

        // A writer who names no revision read none, as after a write whose revision could not be told: nothing is
        // written over the file, and the revision it has is said.
        var versions = file.Versions.Count;
        var blind = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, file.Tag, versions), (blind.Conflict, blind.CurrentRevision, file.Versions.Count));

        // Somebody writes once the upload of a small zip has started, before its one part: nothing is written over.
        var ended = graph.SessionsEnded;
        graph.AfterSession = () => file.Versions.Add(other);
        var small = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = item.Reference, ExpectedRevision = file.Tag }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((true, file.Tag, ended + 1), (small.Conflict, small.CurrentRevision, graph.SessionsEnded));
        CollectionAssert.AreEqual(other, file.Versions[^1]);

        // The address Microsoft gave for the bytes of a file is refused: that says nothing of the sign-in of the user.
        graph.FailDownload = HttpStatusCode.Unauthorized;
        var address = await Assert.ThrowsExactlyAsync<IOException>(async () => await drive.Store.ReadAsync(item.Reference, null, new MemoryStream(), CancellationToken.None));
        Assert.IsFalse(address.Message.Contains("sign-in", StringComparison.Ordinal), address.Message);
        graph.FailDownload = null;

        // The revisions are read between two looks at the file: a list read across a write is read again.
        graph.BeforeVersions = () => { graph.BeforeVersions = null; file.Versions.Add(other); };
        var revisions = await drive.Store.ListRevisionsAsync(item.Reference, 2, CancellationToken.None);
        Assert.AreEqual(file.Tag, revisions[0].Id);
    }

    [TestMethod]
    public async Task AList_IsReadToItsEndOrSaysThatItGoesOn_AndAFileIsInThePlaceItIsIn()
    {
        using var temp = TestTempDirectory.Create();
        using var graph = new FakeGraph { PageSize = 2 };
        using var drive = new Drive(temp.Path, graph);
        await drive.Store.ConnectAsync(null, CancellationToken.None);
        foreach (var name in new[] { "a", "b", "c", "d", "e" }) graph.Add($"{name}.alta-artifact.zip", First);
        // What is no file is no artifact, whatever its name: a package, what was removed, a folder.
        graph.Files[graph.Add("p.alta-artifact.zip", First)].Kind = "package";
        graph.Files[graph.Add("r.alta-artifact.zip", First)].Kind = "deleted";
        graph.Files[graph.Add("f.alta-artifact.zip", First)].Kind = "folder";

        // Page after page, each asked of Microsoft Graph with the token of the user.
        CollectionAssert.AreEqual(new[] { "a", "b", "c", "d", "e" }, (await drive.Store.ListAsync(null, CancellationToken.None)).Select(static item => item.Name).ToArray());
        Assert.AreEqual(4, graph.ListPages);
        // A list that goes on beyond what is read is said, not cut; and the rest of a list is asked of Microsoft only.
        graph.PageSize = 1;
        for (var index = 0; index < Microsoft365ArtifactStore.MaximumPages; index++) graph.Add($"more-{index}.alta-artifact.zip", First);
        var cut = await Assert.ThrowsExactlyAsync<IOException>(async () => await drive.Store.ListAsync(null, CancellationToken.None));
        StringAssert.Contains(cut.Message, "more files there than CodeAlta lists");
        graph.PageSize = 2;
        graph.NextPageElsewhere = true;
        await Assert.ThrowsExactlyAsync<IOException>(async () => await drive.Store.ListAsync(null, CancellationToken.None));
        Assert.AreEqual(0, graph.RequestsElsewhereWithAToken);
        graph.NextPageElsewhere = false;

        // A file the user moved into a folder of the folder of the application is in no place the store lists: it is
        // read by what names it, said to be in no place, and not written as if it were where it was.
        var moved = graph.Files["item-1"];
        moved.Parent = "folder-9";
        var read = await drive.Store.ReadAsync("drive-1/item-1", null, new MemoryStream(), CancellationToken.None);
        Assert.IsNull(read.LocationId);
        await Assert.ThrowsExactlyAsync<ArgumentException>(async () => await drive.Store.WriteAsync(
            new ArtifactStoreWrite { Reference = read.Reference, ExpectedRevision = read.Revision, LocationId = Microsoft365ArtifactStore.AppFolder }, new MemoryStream(Second), CancellationToken.None));
        CollectionAssert.AreEqual(First, moved.Versions[^1]);
        var written = await drive.Store.WriteAsync(new ArtifactStoreWrite { Reference = read.Reference, ExpectedRevision = read.Revision }, new MemoryStream(Second), CancellationToken.None);
        Assert.AreEqual((false, (string?)null), (written.Conflict, written.Item!.LocationId));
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
    // Microsoft Graph, and the other host the bytes of a file are read from and written to. A file is written through
    // an upload session only: the request that writes a file in one step is not one of these tests, since Microsoft
    // documents no condition for it. The tag of a session is compared when the session starts, and not when it ends.
    private sealed class FakeGraph : HttpMessageHandler
    {
        private const string Folder = "approot-1";
        private readonly Dictionary<string, (string? ItemId, string? Name, MemoryStream Bytes)> _sessions = [];
        private readonly HashSet<string> _tokens = [];
        private int _ids;
        private int _items;

        public Dictionary<string, FakeItem> Files { get; } = new(StringComparer.Ordinal);

        public string? Challenge { get; set; }

        public string? LastIfMatch { get; private set; }

        public string? LastConflictBehavior { get; private set; }

        /// <summary>The requests Microsoft Graph was sent.</summary>
        public int Requests { get; private set; }

        public int Sessions { get; private set; }

        public int SessionsEnded { get; private set; }

        public int Downloads { get; private set; }

        public int DownloadsWithAToken { get; private set; }

        public int Parts { get; private set; }

        public int PartsWithAToken { get; private set; }

        public int ListPages { get; private set; }

        public int RequestsElsewhereWithAToken { get; private set; }

        /// <summary>The files of one page of a list; all of them by default.</summary>
        public int PageSize { get; set; } = int.MaxValue;

        /// <summary>Whether the rest of a list is said to be at another host.</summary>
        public bool NextPageElsewhere { get; set; }

        /// <summary>Whether the answer to the last part of an upload names the file and nothing more.</summary>
        public bool BareReceipt { get; set; }

        /// <summary>Gets or sets whether Microsoft gives the SHA-256 of the files that are made from now on.</summary>
        public bool SumsOfNewFiles { get; set; }

        /// <summary>What a part of an upload is answered, in place of taking it.</summary>
        public HttpStatusCode? FailPart { get; set; }

        public Action? BeforeSession { get; set; }

        /// <summary>Runs once an upload was started, before any of its parts.</summary>
        public Action? AfterSession { get; set; }

        /// <summary>The item the answer to the last part of an upload names, in place of the one that was written.</summary>
        public string? ReceiptOf { get; set; }

        /// <summary>What the address of the bytes of a file answers, in place of the bytes.</summary>
        public HttpStatusCode? FailDownload { get; set; }

        public Action? BeforeContent { get; set; }

        public Action? BeforeVersions { get; set; }

        /// <summary>Runs once a part that is not the last was taken.</summary>
        public Action? AfterAPart { get; set; }

        /// <summary>Runs once the last part was taken, before it is answered.</summary>
        public Action? OnTheLastPart { get; set; }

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
            if (uri.Host != "graph.microsoft.com")
            {
                if (withToken) RequestsElsewhereWithAToken++;
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }

            Requests++;
            if (request.Headers.Authorization is not { Scheme: "Bearer", Parameter: { } token } || !_tokens.Contains(token)) return Error(HttpStatusCode.Unauthorized, "InvalidAuthenticationToken", "Access token is empty.");
            var path = Uri.UnescapeDataString(uri.AbsolutePath["/v1.0".Length..]);
            var ifMatch = request.Headers.TryGetValues("If-Match", out var tags) ? tags.Single() : null;
            if (ifMatch is not null) LastIfMatch = ifMatch;
            const string AppRoot = "/me/drive/special/approot";
            if (path == AppRoot)
            {
                return Json(static writer =>
                {
                    writer.WriteString("id", Folder);
                    writer.WriteStartObject("parentReference");
                    writer.WriteString("driveId", "drive-1");
                    writer.WriteEndObject();
                });
            }

            if (path == AppRoot + "/children")
            {
                ListPages++;
                var skip = int.TryParse(HttpUtility.ParseQueryString(uri.Query)["$skiptoken"], out var skipped) ? skipped : 0;
                var all = Files.Where(static file => file.Value.Parent == Folder).OrderBy(static file => int.Parse(file.Key["item-".Length..], System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                var page = all.Skip(skip).Take(PageSize).ToArray();
                return Json(writer =>
                {
                    writer.WriteStartArray("value");
                    foreach (var (id, file) in page)
                    {
                        writer.WriteStartObject();
                        Write(writer, id, file);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                    if (skip + page.Length < all.Length)
                        writer.WriteString("@odata.nextLink", $"https://{(NextPageElsewhere ? "graph.contoso.example" : "graph.microsoft.com")}/v1.0{AppRoot}/children?$skiptoken={skip + page.Length}");
                });
            }

            // A file by its name in the folder of the application: `approot:/<name>` is the file, `approot:/<name>:/createUploadSession` starts an upload.
            if (path.StartsWith(AppRoot + ":/", StringComparison.Ordinal))
            {
                var rest = path[(AppRoot.Length + 2)..];
                var colon = rest.IndexOf(':');
                var name = colon < 0 ? rest : rest[..colon];
                var existing = Files.FirstOrDefault(file => file.Value.Name == name && file.Value.Parent == Folder);
                if (colon < 0) return existing.Key is null ? Error(HttpStatusCode.NotFound, "itemNotFound", "The resource could not be found.") : Json(writer => Write(writer, existing.Key, existing.Value));
                if (rest[colon..] == ":/createUploadSession" && request.Method == HttpMethod.Post)
                {
                    LastConflictBehavior = Behavior(body);
                    if (existing.Key is not null && LastConflictBehavior == "fail") return Error(HttpStatusCode.Conflict, "nameAlreadyExists", "An item with the same name already exists.");
                    return Session(null, name);
                }
            }

            if (path.StartsWith("/drives/drive-1/items/", StringComparison.Ordinal))
            {
                var parts = path["/drives/drive-1/items/".Length..].Split('/');
                if (!Files.TryGetValue(parts[0], out var file)) return Error(HttpStatusCode.NotFound, "itemNotFound", "The resource could not be found.");
                if (parts.Length == 1 && request.Method == HttpMethod.Get) return Json(writer => Write(writer, parts[0], file));
                if (parts is [_, "content"] && request.Method == HttpMethod.Get)
                {
                    BeforeContent?.Invoke();
                    return Redirect($"https://files.contoso.example/download/{parts[0]}/{file.Versions.Count}");
                }

                if (parts is [_, "createUploadSession"] && request.Method == HttpMethod.Post)
                {
                    BeforeSession?.Invoke();
                    BeforeSession = null;
                    LastConflictBehavior = Behavior(body);
                    // The tag is compared here, when the upload starts.
                    return ifMatch is not null && ifMatch != file.Tag ? Error(HttpStatusCode.PreconditionFailed, "resourceModified", "ETag does not match current item's value.") : Session(parts[0], null);
                }

                if (parts is [_, "versions"])
                {
                    BeforeVersions?.Invoke();
                    return Json(writer =>
                    {
                        writer.WriteStartArray("value");
                        for (var version = file.Versions.Count; version >= 1; version--)
                        {
                            writer.WriteStartObject();
                            writer.WriteString("id", $"ver{version}.0");
                            writer.WriteString("lastModifiedDateTime", "2026-11-27T12:00:00Z");
                            writer.WriteEndObject();
                        }

                        writer.WriteEndArray();
                    });
                }

                if (parts is [_, "versions", var asked, "content"])
                {
                    return asked.StartsWith("ver", StringComparison.Ordinal) && asked.EndsWith(".0", StringComparison.Ordinal) && int.TryParse(asked.AsSpan(3, asked.Length - 5), out var number) && number >= 1 && number < file.Versions.Count
                        ? Redirect($"https://files.contoso.example/download/{parts[0]}/{number}")
                        : Error(HttpStatusCode.NotFound, "itemNotFound", "The version could not be found.");
                }
            }

            return Error(HttpStatusCode.BadRequest, "invalidRequest", $"Not a request of the tests: {request.Method} {path}");
        }

        private static string? Behavior(byte[] body)
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.GetProperty("item").GetProperty("@microsoft.graph.conflictBehavior").GetString();
        }

        // The other host: the bytes of a file, by an address that needs no token.
        private HttpResponseMessage Elsewhere(HttpRequestMessage request, Uri uri, byte[] body, bool withToken)
        {
            var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts is ["download", var id, var version])
            {
                Downloads++;
                if (withToken) DownloadsWithAToken++;
                if (FailDownload is { } refused) return Error(refused, "unauthenticated", "The address is no longer good.");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Files[id].Versions[int.Parse(version, System.Globalization.CultureInfo.InvariantCulture) - 1]) };
            }

            if (parts is not ["upload", var session] || !_sessions.TryGetValue(session, out var begun)) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Delete)
            {
                _sessions.Remove(session);
                SessionsEnded++;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (request.Method != HttpMethod.Put || request.Content?.Headers.ContentRange is not { From: { } from, To: { } to, Length: { } length } || to - from + 1 != body.Length)
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            Parts++;
            if (withToken) PartsWithAToken++;
            if (FailPart is { } failure) return Error(failure, "generalException", "The part was not taken.");
            if (from != begun.Bytes.Length) return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
            // A part that is not the last is a multiple of 320 KiB.
            if (to + 1 < length && body.Length % (320 * 1024) != 0) return new HttpResponseMessage(HttpStatusCode.BadRequest);
            begun.Bytes.Write(body);
            if (begun.Bytes.Length < length)
            {
                AfterAPart?.Invoke();
                return new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent($$"""{ "nextExpectedRanges": ["{{begun.Bytes.Length}}-"] }""") };
            }

            // The upload ends with its last part: the file is made, or replaced, whatever it is by now. A new file
            // does not take the place of one of its name that came meanwhile.
            if (begun.ItemId is null && Files.Any(file => file.Value.Name == begun.Name && file.Value.Parent == Folder))
                return Error(HttpStatusCode.Conflict, "nameAlreadyExists", "Another file exists with the same name as the uploaded session.");
            _sessions.Remove(session);
            var item = begun.ItemId ?? Add(begun.Name!, []);
            if (begun.ItemId is null && SumsOfNewFiles) Files[item].Sums = true;
            if (begun.ItemId is null) Files[item].Versions.Clear();
            Files[item].Versions.Add(begun.Bytes.ToArray());
            OnTheLastPart?.Invoke();
            return Json(writer =>
            {
                if (ReceiptOf is { } another)
                {
                    Write(writer, another, Files[another]);
                    return;
                }

                if (!BareReceipt)
                {
                    Write(writer, item, Files[item]);
                    return;
                }

                writer.WriteString("id", item);
                writer.WriteString("name", Files[item].Name);
                writer.WriteNumber("size", Files[item].Versions[^1].Length);
                writer.WriteStartObject("file");
                writer.WriteEndObject();
            }, begun.ItemId is null ? HttpStatusCode.Created : HttpStatusCode.OK);
        }

        private HttpResponseMessage Session(string? itemId, string? name)
        {
            Sessions++;
            var id = $"session-{++_ids}";
            _sessions[id] = (itemId, name, new MemoryStream());
            if (AfterSession is { } after)
            {
                AfterSession = null;
                after();
            }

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
            if (!file.NoTag) writer.WriteString("eTag", file.Tag);
            writer.WriteNumber("size", file.Versions[^1].Length);
            writer.WriteString("lastModifiedDateTime", "2026-11-27T12:00:00Z");
            writer.WriteString("webUrl", $"https://contoso-my.sharepoint.example/{id}");
            writer.WriteStartObject("parentReference");
            writer.WriteString("driveId", "drive-1");
            writer.WriteString("id", file.Parent);
            writer.WriteEndObject();
            // What an item is: a file has the facet of one, and what was removed says so beside it.
            writer.WriteStartObject(file.Kind == "deleted" ? "file" : file.Kind);
            if (file.Sums)
            {
                writer.WriteStartObject("hashes");
                writer.WriteString("sha256Hash", Convert.ToHexString(SHA256.HashData(file.Versions[^1])));
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            if (file.Kind == "deleted")
            {
                writer.WriteStartObject("deleted");
                writer.WriteEndObject();
            }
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

        /// <summary>The folder the file is in: the one of the application, unless the user moved it.</summary>
        public string Parent { get; set; } = "approot-1";

        /// <summary>Whether Microsoft tells no tag of the file.</summary>
        public bool NoTag { get; set; }

        /// <summary>What the item is: a file, or what is none (<c>package</c>, <c>folder</c>, <c>deleted</c>).</summary>
        public string Kind { get; set; } = "file";

        /// <summary>Whether Microsoft gives the SHA-256 of the file, as a personal drive does.</summary>
        public bool Sums { get; set; }

        /// <summary>Whether its tag is written in quotes, as a work account has it; a personal account has it without.</summary>
        public bool Quoted { get; set; } = true;

        /// <summary>The tag of the file as it is: it changes with each version.</summary>
        public string Tag => Quoted ? $"\"{{TAG-{Name}}},{Versions.Count}\"" : $"aTAG{Name.Replace('.', '-')}{Versions.Count}";
    }
}
