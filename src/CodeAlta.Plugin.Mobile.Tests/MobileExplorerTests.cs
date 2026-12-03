using System.Text.Json.Nodes;
using CodeAlta.Agent;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Mobile.Tests;

[TestClass]
public sealed class MobileExplorerTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 24, 10, 0, 0, TimeSpan.Zero);
    private static readonly ModelProviderId Provider = new("codex");

    [TestMethod]
    public async Task TheViewOfTheExplorer_IsOfferedOnlyOnceTurnedOn_AndTheChoiceIsKept()
    {
        await using var fixture = new MobileSettingsTests.Fixture(new FakeTailscaleCli(installed: false));
        await fixture.StartAsync(FreePort.Next(), 4443);
        var explorer = fixture.Plugin.GetCanvases().Single(static canvas => canvas.Id == MobilePlugin.ExplorerCanvasId);

        Assert.IsFalse(explorer.IsOffered!(), "the Explorer has no phone button until the user turns it on");
        Assert.AreEqual((true, false), (fixture.Plugin.Settings().HasExplorer, fixture.Plugin.Settings().ShowInExplorer), "a desktop offers the switch, off");

        var (page, _) = await fixture.OpenAsync(MobilePlugin.SettingsCanvasId);
        var view = await page.InvokeAsync<MobileSettingsChange, MobileSettingsView>("mobile.settings.set", new(null, null, null, ShowInExplorer: true));

        Assert.AreEqual((null, true), (view.Error, view.ShowInExplorer));
        Assert.IsTrue(explorer.IsOffered());
        Assert.IsTrue((await fixture.State.ReadJsonAsync<MobileSettings>(PluginStateScope.User, "mobile.json"))!.ShowInExplorer, "the choice is kept");
        view = await page.InvokeAsync<MobileSettingsChange, MobileSettingsView>("mobile.settings.set", new(null, null, null, ShowInExplorer: false));
        Assert.IsFalse(view.ShowInExplorer || explorer.IsOffered(), "and turned off again");
    }

    [TestMethod]
    public async Task TheViewOfTheExplorer_ListsTheSessionsOfTheSpaceOfItsWindow_AndFollowsThemLive()
    {
        await using var fixture = new MobileSettingsTests.Fixture(new FakeTailscaleCli(installed: false));
        await fixture.StartAsync(FreePort.Next(), 4443);
        var alta = (FakeAlta)fixture.Services!.Alta;
        alta.Answer("session list", FakeAlta.Session("s1", "p1", "work", "2026-10-24T10:00:00Z", "Fix the parser"))
            .Answer("session status s1", FakeAlta.Status("s1", "p1", "work"))
            .Answer("session status s2", FakeAlta.Status("s2", "p1", "play"));

        var (rpc, view) = await fixture.OpenAsync(MobilePlugin.ExplorerCanvasId, space: "work");

        Assert.AreEqual(MobilePlugin.ExplorerModule, view.Script?.AppModule);
        CollectionAssert.AreEquivalent(new[] { "mobile.sessions.list", "mobile.sessions.live" }, rpc.Names.ToArray());
        var page = await rpc.InvokeAsync<MobileSessionsPage, JsonObject>("mobile.sessions.list", new(0, 20));
        Assert.AreEqual(("s1", "Fix the parser"), ((string?)page["sessions"]![0]!["id"], (string?)page["sessions"]![0]!["title"]), "the page the phone reads");
        var lists = alta.CallsOf("session list");
        Assert.IsTrue(lists.Length > 0 && lists.All(static args => args.SkipWhile(static arg => arg != "--space").Skip(1).FirstOrDefault() == "work"),
            "only the space the window shows is listed, whatever the spaces of the plugin");

        // Two sessions work, one in another space: the view hears of the one it lists, as a phone does.
        foreach (var session in new[] { "s2", "s1" })
            await fixture.Plugin.OnAgentEventAsync(new PluginAgentEventContext
            {
                Plugin = PluginDescriptorFactory.FromType(typeof(MobilePlugin)), Services = fixture.Services, ProjectId = "p1",
                Event = new AgentActivityEvent(Provider, session, At, null, AgentActivityKind.Turn, AgentActivityPhase.Started, "turn-" + session, null, null, null),
            });
        using var cancel = new CancellationTokenSource(TestTime.Seconds(10));
        await using var live = rpc.StreamAsync<MobileEmpty, JsonObject>("mobile.sessions.live", new MobileEmpty(), cancel.Token).GetAsyncEnumerator(cancel.Token);
        Assert.IsTrue(await live.MoveNextAsync());
        Assert.AreEqual(("s1", "running", MobileMachines.Local), ((string?)live.Current["id"], (string?)live.Current["live"], (string?)live.Current["machineId"]));
        await cancel.CancelAsync();
    }
}
