using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Artifacts;
using CodeAlta.Desktop.Rpc;
using CodeAlta.LiveTool;
using CodeAlta.Plugin.Slides;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class ArtifactLiveViewsTests
{
    private static readonly byte[] Secret = [.. Enumerable.Range(1, ArtifactOriginSecret.Length).Select(static value => (byte)value)];
    private string _root = null!;

    [TestInitialize]
    public void Init() => _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-live-views-" + Guid.NewGuid().ToString("N"))).FullName;

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [TestMethod]
    public void ArtifactViewAction_Validate_EnforcesNamingReservedPrefixAndSchemas()
    {
        Assert.IsNull(new ArtifactViewAction { Name = "present.next", Description = "Advance one step." }.Validate());
        Assert.IsNull(new ArtifactViewAction { Name = "acme.zoom-fit", Description = "Fit canvas.", InputSchema = """{"type":"object"}""" }.Validate());
        Assert.IsNotNull(new ArtifactViewAction { Name = "view.stage", Description = "Reserved prefix." }.Validate());
        Assert.IsNotNull(new ArtifactViewAction { Name = "view", Description = "Reserved root." }.Validate());
        Assert.IsNotNull(new ArtifactViewAction { Name = "Present.Next", Description = "Uppercase rejected." }.Validate());
        Assert.IsNotNull(new ArtifactViewAction { Name = "slides..goto", Description = "Empty segment rejected." }.Validate());
        Assert.IsNotNull(new ArtifactViewAction { Name = "slides.goto", Description = "Bad schema.", InputSchema = "not-json" }.Validate());

        // SlidesArtifactType's declared ViewActions must all validate cleanly.
        Assert.IsNull(SlidesArtifactType.Contribution.Validate());
        Assert.IsTrue(SlidesArtifactType.Contribution.ViewActions.Any(a => a.Name == "present.start"));
        Assert.IsTrue(SlidesArtifactType.Contribution.ViewActions.Any(a => a.Name == "present.next"));
        Assert.IsTrue(SlidesArtifactType.Contribution.ViewActions.Any(a => a.Name == "slides.goto"));
    }

    [TestMethod]
    public async Task DesktopArtifactTabs_LiveViews_DispatchesActionsRespectsBoundariesAndCloses()
    {
        var tabs = new DesktopArtifactTabs();
        var views = new DesktopArtifactViews(static () => Secret);
        var folder = Directory.CreateDirectory(Path.Combine(_root, "deck")).FullName;
        var outsideFolder = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;

        var view = views.Open(folder, [], ofProject: true, shownHash: null, fromOutside: false, revision: "r1", space: "space-a");
        var outsideView = views.Open(outsideFolder, [], ofProject: false, shownHash: null, fromOutside: true, revision: "r1", space: "space-a");

        tabs.RegisterView(view, "deck-1", "Demo Deck", SlidesArtifactType.TypeId, "main");
        tabs.RegisterView(outsideView, "ext-1", "External", SlidesArtifactType.TypeId, "main");

        // WaitUntilOpenAsync completes as soon as the tab reports initial state.
        var waitTask = tabs.WaitUntilOpenAsync(folder, TimeSpan.FromSeconds(5), null, CancellationToken.None).AsTask();
        tabs.ReportViewState(view.Token, "main", active: true, presenting: false, stateJson: """{"panel":"editor","presenting":false}""", registeredActions: ["slides.inspector"]);
        var openedState = await waitTask;
        Assert.IsNotNull(openedState);
        Assert.AreEqual("main", openedState.WindowLabel);
        CollectionAssert.Contains(openedState.RegisteredActions.ToArray(), "slides.inspector");

        // ListAsync returns both open views in space-a; caller in space-b sees none and gets view.otherSpace.
        tabs.CallerSpaceOf = (s, _) => ValueTask.FromResult<string?>(s == "s-other" ? "space-b" : "space-a");
        Assert.AreEqual(2, (await tabs.ListAsync("s-main", CancellationToken.None)).Count);
        Assert.AreEqual(0, (await tabs.ListAsync("s-other", CancellationToken.None)).Count);
        var otherSpaceRes = await tabs.InvokeAsync(folder, "view.state", null, TimeSpan.FromSeconds(2), "s-other", CancellationToken.None);
        Assert.AreEqual("view.otherSpace", otherSpaceRes.ErrorCode);

        // WaitUntilOpenAsync in space-b must NOT be satisfied by a state report from a space-a view of the same folder.
        var wrongSpaceWait = await tabs.WaitUntilOpenAsync(folder, TimeSpan.FromMilliseconds(120), "s-other", CancellationToken.None);
        Assert.IsNull(wrongSpaceWait);

        // FromOutside view blocks type actions while allowing built-in view.* actions.
        var blockedOutside = await tabs.InvokeAsync(outsideFolder, "present.start", null, TimeSpan.FromSeconds(2), "s-main", CancellationToken.None);
        Assert.AreEqual("view.unavailable", blockedOutside.ErrorCode);

        // Simulate a watching Desktop window answering action & close events.
        var events = new List<ArtifactShowEvent>();
        using var watchSub = tabs.Watch("main", evt =>
        {
            events.Add(evt);
            if (evt.Kind == "action" && evt.RequestId is not null)
            {
                tabs.CompleteRequest(evt.RequestId, evt.Token, "ok", null, null,
                    outputJson: """{"slideId":"s2","index":1,"step":0,"presenting":true}""",
                    stateJson: """{"presenting":true,"stage":{"activeSlideId":"s2"}}""");
            }
            else if (evt.Kind == "close" && evt.RequestId is not null)
            {
                tabs.CompleteRequest(evt.RequestId, evt.Token, "ok", null, null, outputJson: """{"closed":true}""", stateJson: null);
                tabs.UnregisterView(evt.Token!);
            }
        });

        var actionRes = await tabs.InvokeAsync(folder, "present.next", null, TimeSpan.FromSeconds(3), "s-main", CancellationToken.None);
        Assert.AreEqual("ok", actionRes.Status);
        StringAssert.Contains(actionRes.OutputJson, "\"slideId\":\"s2\"");
        Assert.IsTrue(events.Any(e => e.Kind == "action" && e.Action == "present.next" && e.Token == view.Token));

        var closeRes = await tabs.CloseAsync(folder, TimeSpan.FromSeconds(3), "s-main", CancellationToken.None);
        Assert.AreEqual("ok", closeRes.Status);
        Assert.AreEqual(1, (await tabs.ListAsync("s-main", CancellationToken.None)).Count);
    }

    [TestMethod]
    public async Task AltaArtifactViewCommands_ListShowDoClose_WorkEndToEndThroughLiveTool()
    {
        var options = new CatalogOptions { GlobalRoot = Path.Combine(_root, "home") };
        var projects = new ProjectCatalog(options);
        var projectDir = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        var project = await projects.UpsertFromPathAsync(projectDir);

        var artifactService = new ArtifactService(new ArtifactServiceOptions
        {
            Types = static () => [new(SlidesArtifactType.Contribution, SlidesPlugin.Id)],
        });
        var deckFolder = Path.Combine(projectDir, "artifacts", "pitch");
        await artifactService.CreateAsync(new() { Folder = deckFolder, Type = SlidesArtifactType.TypeId, Title = "Pitch Deck" }, CancellationToken.None);

        var tabs = new DesktopArtifactTabs();
        var views = new DesktopArtifactViews(static () => Secret);
        var view = views.Open(deckFolder, [], ofProject: true, shownHash: null, fromOutside: false, revision: "r1", space: null);
        tabs.RegisterView(view, "pitch", "Pitch Deck", SlidesArtifactType.TypeId, "main");
        tabs.ReportViewState(view.Token, "main", active: true, presenting: false, stateJson: """{"panel":"none","stage":{"mode":"focused"}}""", registeredActions: ["slides.inspector"]);

        using var watchSub = tabs.Watch("main", evt =>
        {
            if (evt.Kind == "action" && evt.RequestId is not null)
            {
                tabs.CompleteRequest(evt.RequestId, evt.Token, "ok", null, null,
                    outputJson: evt.Action == "view.state" ? """{"panel":"none"}""" : """{"action":"done"}""",
                    stateJson: """{"panel":"editor","presenting":true}""");
            }
            else if (evt.Kind == "close" && evt.RequestId is not null)
            {
                tabs.CompleteRequest(evt.RequestId, evt.Token, "ok", null, null, """{"closed":true}""", null);
                tabs.UnregisterView(evt.Token!);
            }
        });

        var services = new AltaServiceCollection()
            .Add(options)
            .Add(projects)
            .Add(artifactService)
            .Add<IAltaArtifactView>(tabs)
            .Add<IAltaArtifactLiveViews>(tabs);
        var registry = new AltaCommandRegistry();
        var dispatcher = new AltaCommandDispatcher(registry, services);
        services.Add(registry).Add(dispatcher);


        // 1. alta artifact types advertises Slides viewActions
        var typesRes = await dispatcher.InvokeAsync(["artifact", "types"], cwd: projectDir, caller: AltaCallerIdentity.Host);
        Assert.AreEqual(0, typesRes.ExitCode, typesRes.Stderr);
        StringAssert.Contains(typesRes.Stdout, "\"viewActions\"");
        StringAssert.Contains(typesRes.Stdout, "\"present.start\"");

        // 2. alta artifact view list
        var listRes = await dispatcher.InvokeAsync(["artifact", "view", "list"], cwd: projectDir, caller: AltaCallerIdentity.Host);
        Assert.AreEqual(0, listRes.ExitCode, listRes.Stderr);
        StringAssert.Contains(listRes.Stdout, "alta.artifact.view.item");
        StringAssert.Contains(listRes.Stdout, "Pitch Deck");

        // 3. alta artifact view show
        var showRes = await dispatcher.InvokeAsync(["artifact", "view", "show", deckFolder], cwd: projectDir, caller: AltaCallerIdentity.Host);
        Assert.AreEqual(0, showRes.ExitCode, showRes.Stderr);
        StringAssert.Contains(showRes.Stdout, "alta.artifact.view.state");
        StringAssert.Contains(showRes.Stdout, "\"view.stage\"");
        StringAssert.Contains(showRes.Stdout, "\"present.next\"");

        // 4. alta artifact view do (valid Slides action)
        var doRes = await dispatcher.InvokeAsync(["artifact", "view", "do", deckFolder, "present.next"], cwd: projectDir, caller: AltaCallerIdentity.Host);
        Assert.AreEqual(0, doRes.ExitCode, doRes.Stderr);
        StringAssert.Contains(doRes.Stdout, "alta.artifact.view.action");
        StringAssert.Contains(doRes.Stdout, "\"present.next\"");

        // 5. alta artifact view do (undeclared action fails with view.actionNotFound)
        var badRes = await dispatcher.InvokeAsync(["artifact", "view", "do", deckFolder, "nonexistent.action"], cwd: projectDir, caller: AltaCallerIdentity.Host);
        Assert.AreEqual(AltaExitCodes.NotFound, badRes.ExitCode);
        StringAssert.Contains(badRes.Stdout + badRes.Stderr, "view.actionNotFound");

        // 6. alta artifact view close
        var closeRes = await dispatcher.InvokeAsync(["artifact", "view", "close", deckFolder], cwd: projectDir, caller: AltaCallerIdentity.Host);
        Assert.AreEqual(0, closeRes.ExitCode, closeRes.Stderr);
        StringAssert.Contains(closeRes.Stdout, "alta.artifact.view.closed");
    }

    [TestMethod]
    public async Task DesktopArtifactTabs_ReloadPruneOutputLimitAndAbortOnClose_AreHandledCleanly()
    {
        var views = new DesktopArtifactViews(static () => Secret);
        var tabs = new DesktopArtifactTabs { IsViewLive = token => views.Find(token) is not null };
        var folder = Directory.CreateDirectory(Path.Combine(_root, "reload-deck")).FullName;

        var v1 = views.Open(folder, [], ofProject: true, shownHash: null, fromOutside: false, revision: "r1", space: null);
        tabs.RegisterView(v1, "r", "Reload Deck", SlidesArtifactType.TypeId, "main");

        // 1. Atomic ReplaceView during reload keeps the view open and re-points in-flight actions.
        var v2 = views.Open(folder, [], ofProject: true, shownHash: null, fromOutside: false, revision: "r2", space: null);
        views.Close(v1.Token);
        tabs.ReplaceView(v1.Token, v2, "r", "Reload Deck", SlidesArtifactType.TypeId);
        Assert.AreEqual(1, (await tabs.ListAsync(null, CancellationToken.None)).Count);

        // 2. Oversized action output fails with view.outputTooLarge instead of corrupting JSON.
        using (tabs.Watch("main", evt =>
        {
            if (evt.Kind == "action" && evt.RequestId is not null)
            {
                // Wrong token must be rejected.
                Assert.IsFalse(tabs.CompleteRequest(evt.RequestId, "wrong-token", "ok", null, null, """{"x":1}""", null));
                tabs.CompleteRequest(evt.RequestId, evt.Token, "ok", null, null, "\"" + new string('a', 70_000) + "\"", null);
            }
        }))
        {
            var bigRes = await tabs.InvokeAsync(folder, "view.state", null, TimeSpan.FromSeconds(3), null, CancellationToken.None);
            Assert.AreEqual("error", bigRes.Status);
            Assert.AreEqual("view.outputTooLarge", bigRes.ErrorCode);
        }

        // 3. Closing a tab while an action is in flight fails the action with view.closed (never ok {"closed":true}).
        using (tabs.Watch("main", evt =>
        {
            if (evt.Kind == "action" && evt.Token is not null)
                tabs.UnregisterView(evt.Token);
        }))
        {
            var closedDuringAction = await tabs.InvokeAsync(folder, "present.next", null, TimeSpan.FromSeconds(3), null, CancellationToken.None);
            Assert.AreEqual("error", closedDuringAction.Status);
            Assert.AreEqual("view.closed", closedDuringAction.ErrorCode);
        }

        // 4. Ghost tabs closed directly in DesktopArtifactViews (e.g. CloseFolder on trust revoke) are pruned automatically.
        var v3 = views.Open(folder, [], ofProject: true, shownHash: null, fromOutside: false, revision: "r3", space: null);
        tabs.RegisterView(v3, "r", "Reload Deck", SlidesArtifactType.TypeId, "main");
        Assert.AreEqual(1, (await tabs.ListAsync(null, CancellationToken.None)).Count);
        views.CloseFolder(folder);
        Assert.AreEqual(0, (await tabs.ListAsync(null, CancellationToken.None)).Count);
    }
}
