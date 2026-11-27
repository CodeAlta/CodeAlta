using CodeAlta.Artifacts;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Artifacts;
using CodeAlta.Desktop.Rpc;
using NeoAstra;

namespace CodeAlta.Desktop.Tests;

/// <summary>The views of artifacts the window asks its host for.</summary>
[TestClass]
public sealed class ArtifactsRpcTests
{
    private const string Epoch = "epoch-1";
    private static readonly byte[] Secret = [.. Enumerable.Range(1, ArtifactOriginSecret.Length).Select(static value => (byte)value)];
    private string _root = null!;
    private ProjectDescriptor _contoso = null!;
    private ArtifactTrustStore _trust = null!;
    private DesktopArtifactViews _views = null!;
    private ArtifactsService _service = null!;
    private readonly Person _person = new();

    [TestInitialize]
    public async Task CreateHost()
    {
        _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-artifacts-rpc-" + Guid.NewGuid().ToString("N"))).FullName;
        var options = new CatalogOptions { GlobalRoot = Path.Combine(_root, "home") };
        var projects = new ProjectCatalog(options);
        _contoso = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(_root, "code", "contoso")).FullName);
        _trust = new ArtifactTrustStore(ArtifactTrustStore.PathOf(options.GlobalRoot));
        _views = new DesktopArtifactViews(static () => Secret);
        _service = new ArtifactsService(new ArtifactService(new ArtifactServiceOptions { Types = static () => [], Trust = _trust, Confirmer = _person }),
            new ArtifactPlaces(projects, options), _views, Epoch);
    }

    [TestCleanup]
    public void DeleteHost() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task ThePersonCommentsAnArtifactInItsTab_AndSendsWhatIsOpenToASession()
    {
        var report = Artifact(Path.Combine(_contoso.ProjectPath, "artifacts", "report"), "Q4 `report`", entry: "pages/start.html");
        var sent = new List<(string Session, string Text)>();
        string? refusal = null;
        var artifacts = new ArtifactService(new ArtifactServiceOptions { Types = static () => [], KnownSecrets = static () => ["correct-horse-battery-staple"] });
        var service = new ArtifactsService(artifacts, new ArtifactPlaces(new ProjectCatalog(new CatalogOptions { GlobalRoot = Path.Combine(_root, "home") }), new CatalogOptions { GlobalRoot = Path.Combine(_root, "home") }),
            _views, Epoch, send: (session, text, _) =>
            {
                sent.Add((session, text));
                return Task.FromResult(refusal);
            });
        var view = (await service.OpenAsync(new(Epoch, report), CancellationToken.None)).View!;
        Assert.AreEqual(("ok", 0), Of(service.Comments(new(Epoch, view.Token))));

        // A comment on an element the page named: the thread keeps the page, the element and one line of what it reads.
        var commented = await service.CommentAsync(new(Epoch, view.Token, "pages/start.html", "main > h1", "  Start\n  of the report ", new(8, 16, 320, 40), " The title is too long. "), CancellationToken.None);
        Assert.AreEqual(("ok", 1), Of(commented));
        var thread = commented.Threads[0];
        Assert.AreEqual(("open", "element", "pages/start.html", "main > h1", "Start of the report"), (thread.Status, thread.Kind, thread.Page, thread.Selector, thread.Text));
        Assert.AreEqual(("user", "user", "The title is too long."), (thread.Comments[0].Author, thread.Comments[0].AuthorKind, thread.Comments[0].Body));
        // One on the artifact as a whole, and what the page reads is not kept when it looks like a secret.
        Assert.AreEqual("document", (await service.CommentAsync(new(Epoch, view.Token, null, null, null, null, "Add a summary."), CancellationToken.None)).Threads[1].Kind);
        var secret = (await service.CommentAsync(new(Epoch, view.Token, "pages/start.html", "#key", "The password is correct-horse-battery-staple", null, "Remove this."), CancellationToken.None)).Threads[2];
        Assert.AreEqual(("element", (string?)null), (secret.Kind, secret.Text));
        Assert.IsFalse(File.ReadAllText(Path.Combine(report, "review", "comments.json")).Contains("correct-horse", StringComparison.Ordinal));
        // The review is a file of the artifact: the commands of an agent read the same threads.
        Assert.AreEqual(3, artifacts.ReadReview(report).Comments!.Threads.Count);

        // What is no comment, or is about a place outside the artifact, is refused, and writes nothing.
        foreach (var bad in new ArtifactCommentRequest[]
                 {
                     new(Epoch, view.Token, null, null, null, null, "  "), new(Epoch, view.Token, "../outside.html", "h1", null, null, "x"),
                     new(Epoch, view.Token, null, new string('a', 600), null, null, "x"), new(Epoch, view.Token, null, null, null, new(0, 0, double.NaN, 1), "x"),
                     new(Epoch, view.Token, null, null, null, null, new string('x', ArtifactsService.MaximumCommentLength + 1)),
                 })
        {
            Assert.AreEqual("invalid", (await service.CommentAsync(bad, CancellationToken.None)).Status);
        }

        Assert.AreEqual("closed", (await service.CommentAsync(new(Epoch, new string('0', 32), null, null, null, null, "x"), CancellationToken.None)).Status);
        Assert.AreEqual("stale_epoch", (await service.CommentAsync(new("other", view.Token, null, null, null, null, "x"), CancellationToken.None)).Status);
        Assert.AreEqual("unavailable", (await new ArtifactsService().CommentAsync(new(Epoch, view.Token, null, null, null, null, "x"), CancellationToken.None)).Status);
        Assert.AreEqual(3, artifacts.ReadReview(report).Comments!.Threads.Count);

        // An agent answers and marks the thread; the person replies, which opens it again, then resolves it.
        await artifacts.ChangeReviewAsync(report, (comments, now) => ArtifactReview.Address(ArtifactReview.Reply(comments, thread.Id, "codex", ArtifactReviewAuthorKinds.Agent, "Shortened.", now), thread.Id), CancellationToken.None);
        Assert.AreEqual("addressed", service.Comments(new(Epoch, view.Token)).Threads[0].Status);
        var replied = await service.ReplyAsync(new(Epoch, view.Token, thread.Id, "Shorter still."), CancellationToken.None);
        Assert.AreEqual(("open", 3), (replied.Threads[0].Status, replied.Threads[0].Comments.Count));
        Assert.AreEqual("not_found", (await service.ReplyAsync(new(Epoch, view.Token, "none", "x"), CancellationToken.None)).Status);
        Assert.AreEqual("resolved", (await service.ResolveAsync(new(Epoch, view.Token, secret.Id), CancellationToken.None)).Threads[2].Status);

        // What is open goes to the session the person chose, as a prompt that says what to do with it.
        Assert.AreEqual(("ok", 2), Sent(await service.SendReviewAsync(new(Epoch, view.Token, "01a21c24-9a9c-7fa8-acec-0156382564e2"), CancellationToken.None)));
        var (session, prompt) = sent.Single();
        Assert.AreEqual("01a21c24-9a9c-7fa8-acec-0156382564e2", session);
        StringAssert.StartsWith(prompt, "# Comments on the artifact `` Q4 `report` ``\n\nI commented this artifact in CodeAlta: 2 threads are open. Its folder is `" + report + "`.");
        StringAssert.Contains(prompt, $"## Thread `{thread.Id}`\n- Page: `pages/start.html`\n- Element: `main > h1`\n- Its text: `Start of the report`\n\nMe:\nThe title is too long.\n\nAgent:\nShortened.\n\nMe:\nShorter still.\n");
        StringAssert.Contains(prompt, "- About the artifact as a whole\n\nMe:\nAdd a summary.\n");
        StringAssert.Contains(prompt, "`alta artifact comment address <folder> <thread>`");
        Assert.IsFalse(prompt.Contains(secret.Id, StringComparison.Ordinal), "A resolved thread is not sent.");
        Assert.IsFalse(prompt.StartsWith("# Review of", StringComparison.Ordinal), "It is not a review of changes, which a session answers another way.");

        // A session that does not take it, a session that is none, and a host that sends nothing.
        refusal = "The session is archived.";
        Assert.AreEqual(("send_failed", 0), Sent(await service.SendReviewAsync(new(Epoch, view.Token, "s1"), CancellationToken.None)));
        Assert.AreEqual("invalid", (await service.SendReviewAsync(new(Epoch, view.Token, "s1 --stdin"), CancellationToken.None)).Status);
        Assert.AreEqual("unavailable", (await _service.SendReviewAsync(new(Epoch, (await _service.OpenAsync(new(Epoch, report), CancellationToken.None)).View!.Token, "s1"), CancellationToken.None)).Status);
        // Nothing open: nothing to send.
        foreach (var open in service.Comments(new(Epoch, view.Token)).Threads.Where(static candidate => candidate.Status == "open"))
            await service.ResolveAsync(new(Epoch, view.Token, open.Id), CancellationToken.None);
        refusal = null;
        Assert.AreEqual(("nothing", 0), Sent(await service.SendReviewAsync(new(Epoch, view.Token, "s1"), CancellationToken.None)));
        Assert.AreEqual(2, sent.Count);

        static (string Status, int Count) Of(ArtifactCommentsResponse response) => (response.Status, response.Threads.Count);
        static (string Status, int Threads) Sent(ArtifactReviewSendResponse response) => (response.Status, response.Threads);
    }

    [TestMethod]
    public async Task AView_IsOpenedForTheFolderOfAnArtifact_AndSaysWhatItIsTrustedWith()
    {
        var report = Artifact(Path.Combine(_contoso.ProjectPath, "artifacts", "report"), "Report", entry: "pages/start.html", network: "https://cdn.example.com", code: true);

        var opened = await _service.OpenAsync(new(Epoch, report), CancellationToken.None);

        Assert.AreEqual("ok", opened.Status);
        var view = opened.View!;
        Assert.AreEqual((report, "Report", "page", "project", true, "repo", _contoso.Id), (view.Folder, view.Title, view.TypeId, view.Trust, view.HasCode, view.Scope, view.ProjectId));
        Assert.AreEqual(view.Prefix + "pages/start.html", view.Url);
        StringAssert.StartsWith(view.Prefix, "artifact://");
        CollectionAssert.AreEqual(new[] { "https://cdn.example.com" }, view.Network.ToArray(), "A folder of a project is trusted with what it asks for.");
        // What the frame is given is served, with the network of the view in its policy.
        var document = _views.GetResponse(Request(view.Url))!;
        Assert.AreEqual(200, document.StatusCode);
        StringAssert.Contains(document.Headers["Content-Security-Policy"], "connect-src 'self' https://cdn.example.com;");

        // The same artifact as a copy from outside: its page is shown, and it reaches no network until a person trusted it.
        var installed = Artifact(Path.Combine(_contoso.ProjectPath, ".alta", "artifacts", "report"), "Report", entry: "pages/start.html", network: "https://cdn.example.com", code: true);
        var outside = (await _service.OpenAsync(new(Epoch, installed), CancellationToken.None)).View!;
        Assert.AreEqual(("untrusted", true, "installed", 0), (outside.Trust, outside.HasCode, outside.Scope, outside.Network.Count));
        StringAssert.Contains(_views.GetResponse(Request(outside.Url))!.Headers["Content-Security-Policy"], "connect-src 'self';");
        Assert.AreNotEqual(new Uri(view.Url).Host, new Uri(outside.Url).Host, "Two copies never share an origin.");

        // A person trusts it; a reload reads the artifact again, under a new token, and the page of the token before gets nothing.
        var manifest = ArtifactService.ReadManifest(installed).Manifest!;
        await _trust.TrustAsync(installed, ArtifactTrust.Describe(installed, manifest), manifest.Id);
        // The view says so at once: what it showed is no longer what its artifact is trusted with.
        Assert.AreNotEqual(outside.Stamp, _service.Stamp(new(Epoch, outside.Token)).Stamp);
        var reloaded = await _service.ReloadAsync(new(Epoch, outside.Token), CancellationToken.None);
        Assert.AreEqual(("ok", "trusted", 1), (reloaded.Status, reloaded.View!.Trust, reloaded.View.Network.Count));
        Assert.AreNotEqual(outside.Token, reloaded.View.Token);
        Assert.AreEqual(new Uri(outside.Url).Host, new Uri(reloaded.View.Url).Host, "The same copy keeps its origin.");
        Assert.AreEqual(404, _views.GetResponse(Request(outside.Url))!.StatusCode);
        Assert.AreEqual("closed", (await _service.ReloadAsync(new(Epoch, outside.Token), CancellationToken.None)).Status);

        Assert.AreEqual("ok", _service.Close(new(Epoch, reloaded.View.Token)).Status);
        Assert.AreEqual("closed", _service.Close(new(Epoch, reloaded.View.Token)).Status);
        Assert.AreEqual(404, _views.GetResponse(Request(reloaded.View.Url))!.StatusCode);
    }

    [TestMethod]
    public async Task WhatIsNoArtifact_OrARequestOfAnotherHost_OpensNoView()
    {
        var report = Artifact(Path.Combine(_contoso.ProjectPath, "artifacts", "report"), "Report");
        var broken = Path.Combine(_contoso.ProjectPath, "artifacts", "broken");
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "artifact.json"), "{ not a manifest");

        Assert.AreEqual("stale_epoch", (await _service.OpenAsync(new("epoch-0", report), CancellationToken.None)).Status);
        Assert.AreEqual("invalid", (await _service.OpenAsync(new(Epoch, "artifacts/report"), CancellationToken.None)).Status);
        Assert.AreEqual("invalid", (await _service.OpenAsync(new(Epoch, string.Empty), CancellationToken.None)).Status);
        Assert.AreEqual("not_found", (await _service.OpenAsync(new(Epoch, Path.Combine(_contoso.ProjectPath, "artifacts")), CancellationToken.None)).Status);
        Assert.AreEqual("invalid_artifact", (await _service.OpenAsync(new(Epoch, broken), CancellationToken.None)).Status);
        Assert.AreEqual("stale_epoch", (await _service.ReloadAsync(new("epoch-0", "t"), CancellationToken.None)).Status);
        Assert.AreEqual("stale_epoch", _service.Close(new("epoch-0", "t")).Status);
        Assert.AreEqual(0, _views.Count);

        // Before the host has started, nothing is available.
        var unavailable = new ArtifactsService();
        Assert.AreEqual("unavailable", (await unavailable.OpenAsync(new(Epoch, report), CancellationToken.None)).Status);
        Assert.AreEqual("unavailable", (await unavailable.ReloadAsync(new(Epoch, "t"), CancellationToken.None)).Status);
        Assert.AreEqual("unavailable", unavailable.Close(new(Epoch, "t")).Status);
    }

    [TestMethod]
    public async Task TheStampOfAView_ChangesWithTheFilesAPageShows_AndNotWithTheReview()
    {
        var report = Artifact(Path.Combine(_contoso.ProjectPath, "artifacts", "report"), "Report");
        var view = (await _service.OpenAsync(new(Epoch, report), CancellationToken.None)).View!;

        var stamp = _service.Stamp(new(Epoch, view.Token));
        Assert.AreEqual(("ok", view.Stamp), (stamp.Status, stamp.Stamp), "The view says what its files were when it opened.");
        Assert.AreEqual(stamp.Stamp, _service.Stamp(new(Epoch, view.Token)).Stamp, "Nothing changed: the same stamp.");
        // A comment on the artifact is no change of its page.
        Directory.CreateDirectory(Path.Combine(report, "review"));
        File.WriteAllText(Path.Combine(report, "review", "comments.jsonl"), "{}");
        Assert.AreEqual(stamp.Stamp, _service.Stamp(new(Epoch, view.Token)).Stamp);
        // A file of the page that changes, or a new one, is.
        File.WriteAllText(Path.Combine(report, "index.html"), "<h1>Page, changed</h1>");
        var changed = _service.Stamp(new(Epoch, view.Token)).Stamp;
        Assert.AreNotEqual(stamp.Stamp, changed);
        File.WriteAllText(Path.Combine(report, "style.css"), "h1 { color: red }");
        var withStyle = _service.Stamp(new(Epoch, view.Token)).Stamp;
        Assert.AreNotEqual(changed, withStyle);
        // A link is an entry of the folder, never a folder to walk: what is behind it is not looked at.
        var outside = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(report, "linked"), outside);
            var linked = _service.Stamp(new(Epoch, view.Token)).Stamp;
            Assert.AreNotEqual(withStyle, linked);
            File.WriteAllText(Path.Combine(outside, "large.bin"), "outside");
            Assert.AreEqual(linked, _service.Stamp(new(Epoch, view.Token)).Stamp);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // This system does not let the test create a link: the rest is checked all the same.
        }

        Assert.AreEqual("stale_epoch", _service.Stamp(new("epoch-0", view.Token)).Status);
        _service.Close(new(Epoch, view.Token));
        Assert.AreEqual(("closed", null), (_service.Stamp(new(Epoch, view.Token)).Status, _service.Stamp(new(Epoch, view.Token)).Stamp));
        Assert.AreEqual("unavailable", new ArtifactsService().Stamp(new(Epoch, view.Token)).Status);
    }

    [TestMethod]
    public async Task AnArtifactACommandAsksToShow_ReachesThePageThatWatches()
    {
        var tabs = new DesktopArtifactTabs();
        var options = new CatalogOptions { GlobalRoot = Path.Combine(_root, "home") };
        var service = new ArtifactsService(new ArtifactService(new ArtifactServiceOptions { Types = static () => [] }), new ArtifactPlaces(new ProjectCatalog(options), options), _views, Epoch, tabs);
        Assert.IsFalse(tabs.Show("/projects/contoso/artifacts/report", "Report", _contoso.Id, null), "No page watches: nothing is there to show it.");

        using var stop = new CancellationTokenSource();
        await using var watching = service.WatchAsync(new(Epoch), null, stop.Token).GetAsyncEnumerator(stop.Token);
        var next = watching.MoveNextAsync();
        Assert.IsTrue(tabs.Show("/projects/contoso/artifacts/report", " ", _contoso.Id, "session-1"));

        Assert.IsTrue(await next);
        Assert.AreEqual(new ArtifactShowEvent("/projects/contoso/artifacts/report", null, _contoso.Id), watching.Current);
        // A page of another host, and a host whose commands show nothing, are told nothing.
        await foreach (var _ in service.WatchAsync(new("epoch-0"), null, CancellationToken.None)) Assert.Fail("A page of another epoch watches nothing.");
        await foreach (var _ in _service.WatchAsync(new(Epoch), null, CancellationToken.None)) Assert.Fail("A host without tabs has nothing to tell.");
        await stop.CancelAsync();
    }

    [TestMethod]
    public async Task TheArtifactOfAView_IsShownInABrowserOfThisComputer_AtAnAddressTheWindowOpens()
    {
        var report = Artifact(Path.Combine(_contoso.ProjectPath, "artifacts", "report"), "Report");
        await using var browser = new ArtifactBrowserServer { Launcher = static _ => false };
        var options = new CatalogOptions { GlobalRoot = Path.Combine(_root, "home") };
        var service = new ArtifactsService(new ArtifactService(new ArtifactServiceOptions { Types = static () => [] }), new ArtifactPlaces(new ProjectCatalog(options), options), _views, Epoch,
            browser: browser);
        var view = (await service.OpenAsync(new(Epoch, report), CancellationToken.None)).View!;

        var shown = service.Browse(new(Epoch, view.Token));

        Assert.AreEqual("ok", shown.Status);
        var address = new Uri(shown.Url!);
        Assert.AreEqual(("http", "127.0.0.1"), (address.Scheme, address.Host));
        using var client = new HttpClient();
        StringAssert.Contains(await client.GetStringAsync(address), "sandbox=\"allow-scripts allow-forms\"");
        StringAssert.Contains(await client.GetStringAsync(new Uri(address, "page/index.html")), "<h1>Page</h1>");

        Assert.AreEqual("stale_epoch", service.Browse(new("epoch-0", view.Token)).Status);
        service.Close(new(Epoch, view.Token));
        Assert.AreEqual(("closed", null), (service.Browse(new(Epoch, view.Token)).Status, service.Browse(new(Epoch, view.Token)).Url));
        // A host that serves no browser, and one that has not started.
        Assert.AreEqual("unavailable", _service.Browse(new(Epoch, "t")).Status);
        Assert.AreEqual("unavailable", new ArtifactsService().Browse(new(Epoch, "t")).Status);
    }

    [TestMethod]
    public async Task ThePersonAtTheComputer_TrustsWhatTheViewShowed_AndTakesItBack()
    {
        var installed = Artifact(Path.Combine(_contoso.ProjectPath, ".alta", "artifacts", "report"), "Report", network: "https://cdn.example.com", code: true);
        var view = (await _service.OpenAsync(new(Epoch, installed), CancellationToken.None)).View!;

        // The view says what a trust covers, for the person who decides.
        var asks = view.Asks!;
        Assert.AreEqual(("untrusted", true, false, false), (view.Trust, asks.CanBeTrusted, asks.Downloads, asks.Sessions));
        CollectionAssert.AreEqual(new[] { "plugin/plugin.cs" }, asks.PluginFiles.ToArray());
        CollectionAssert.AreEqual(new[] { "https://cdn.example.com" }, asks.Network.ToArray());
        Assert.IsNull((await _service.OpenAsync(new(Epoch, Artifact(Path.Combine(_contoso.ProjectPath, "artifacts", "page"), "Page")), CancellationToken.None)).View!.Asks, "A page alone asks for nothing.");

        // They say no: nothing changes. They say yes: the trust is recorded, for the hash the view showed.
        _person.Answer = ArtifactConfirmationResult.Declined;
        Assert.AreEqual("declined", (await _service.TrustAsync(new(Epoch, view.Token, asks.Hash), CancellationToken.None)).Status);
        Assert.AreEqual(0, _trust.List().Count);
        _person.Answer = ArtifactConfirmationResult.Unavailable;
        Assert.AreEqual("unavailable", (await _service.TrustAsync(new(Epoch, view.Token, asks.Hash), CancellationToken.None)).Status);
        _person.Answer = ArtifactConfirmationResult.Confirmed;
        Assert.AreEqual("changed", (await _service.TrustAsync(new(Epoch, view.Token, "another-hash"), CancellationToken.None)).Status, "Not what the view showed.");
        // A second view of the same copy, as another tab or another window has it.
        var beside = (await _service.OpenAsync(new(Epoch, installed), CancellationToken.None)).View!;
        Assert.AreEqual("trusted", (await _service.TrustAsync(new(Epoch, view.Token, asks.Hash), CancellationToken.None)).Status);
        Assert.AreEqual(asks.Hash, _trust.List().Single().Hash);
        // Every view of the copy showed what it was before: they are closed, and their tabs open them again, trusted.
        Assert.AreEqual(("closed", "closed"), (_service.Stamp(new(Epoch, view.Token)).Status, _service.Stamp(new(Epoch, beside.Token)).Status));
        Assert.AreEqual(404, _views.GetResponse(Request(beside.Url))!.StatusCode);
        var trusted = (await _service.OpenAsync(new(Epoch, installed), CancellationToken.None)).View!;
        var alsoTrusted = (await _service.OpenAsync(new(Epoch, installed), CancellationToken.None)).View!;
        Assert.AreEqual(("trusted", 1, 1), (trusted.Trust, trusted.Network.Count, alsoTrusted.Network.Count));

        // Taken back in one tab: no document of the copy keeps the network it had, in this tab or in the other.
        Assert.AreEqual("ok", (await _service.RevokeAsync(new(Epoch, trusted.Token), CancellationToken.None)).Status);
        Assert.AreEqual("closed", _service.Stamp(new(Epoch, alsoTrusted.Token)).Status);
        Assert.AreEqual(404, _views.GetResponse(Request(alsoTrusted.Url))!.StatusCode);
        var again = (await _service.OpenAsync(new(Epoch, installed), CancellationToken.None)).View!;
        Assert.AreEqual(("untrusted", 0), (again.Trust, again.Network.Count));
        Assert.AreEqual("none", (await _service.RevokeAsync(new(Epoch, again.Token), CancellationToken.None)).Status);
        // A trust is for what the view showed: a view that showed another subject trusts nothing, whatever the page names.
        var stale = (await _service.OpenAsync(new(Epoch, installed), CancellationToken.None)).View!;
        File.WriteAllText(Path.Combine(installed, "plugin", "plugin.cs"), "// other code");
        var current = ArtifactTrust.Describe(installed, ArtifactService.ReadManifest(installed).Manifest!).Hash!;
        Assert.AreEqual("changed", (await _service.TrustAsync(new(Epoch, stale.Token, current), CancellationToken.None)).Status, "The view showed the code before.");
        Assert.AreEqual("changed", (await _service.TrustAsync(new(Epoch, stale.Token, stale.Asks!.Hash), CancellationToken.None)).Status, "What it showed is no longer there.");
        Assert.AreEqual(0, _trust.List().Count);
        File.WriteAllText(Path.Combine(installed, "plugin", "plugin.cs"), "// code");

        // What is no request of this host, or names no view, trusts nothing.
        Assert.AreEqual("stale_epoch", (await _service.TrustAsync(new("epoch-0", view.Token, asks.Hash), CancellationToken.None)).Status);
        Assert.AreEqual("closed", (await _service.TrustAsync(new(Epoch, view.Token, asks.Hash), CancellationToken.None)).Status);
        Assert.AreEqual("closed", (await _service.RevokeAsync(new(Epoch, view.Token), CancellationToken.None)).Status);
        var page = (await _service.OpenAsync(new(Epoch, Path.Combine(_contoso.ProjectPath, "artifacts", "page")), CancellationToken.None)).View!;
        Assert.AreEqual("refused", (await _service.TrustAsync(new(Epoch, page.Token, "any"), CancellationToken.None)).Status, "Nothing of a page needs trust.");
        Assert.AreEqual("invalid", (await _service.TrustAsync(new(Epoch, page.Token, string.Empty), CancellationToken.None)).Status);
        Assert.AreEqual("unavailable", (await new ArtifactsService().TrustAsync(new(Epoch, "t", "h"), CancellationToken.None)).Status);
        Assert.AreEqual(0, _trust.List().Count);
    }

    // Stands for the person at the computer.
    private sealed class Person : IArtifactConfirmer
    {
        public ArtifactConfirmationResult Answer { get; set; } = ArtifactConfirmationResult.Declined;

        public ValueTask<ArtifactConfirmationResult> ConfirmAsync(ArtifactConfirmation request, CancellationToken cancellationToken) => new(Answer);
    }

    private static string Artifact(string folder, string title, string entry = "index.html", string? network = null, bool code = false)
    {
        Directory.CreateDirectory(Path.Combine(folder, Path.GetDirectoryName(entry) ?? string.Empty));
        var capabilities = network is null ? string.Empty : $$""", "capabilities": { "network": ["{{network}}"] }""";
        File.WriteAllText(Path.Combine(folder, "artifact.json"),
            $$"""{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "page", "entry": "{{entry}}", "card": { "title": "{{title}}" }{{capabilities}} }""");
        File.WriteAllText(Path.Combine(folder, entry.Replace('/', Path.DirectorySeparatorChar)), "<h1>Page</h1>");
        if (code)
        {
            Directory.CreateDirectory(Path.Combine(folder, "plugin"));
            File.WriteAllText(Path.Combine(folder, "plugin", "plugin.cs"), "// code");
        }

        return folder;
    }

    private static NeoResourceRequest Request(string url)
        => new(new Uri(url), "GET", new Dictionary<string, string>(), null, NeoResourceKind.Document, false, ReadOnlyMemory<byte>.Empty);
}
