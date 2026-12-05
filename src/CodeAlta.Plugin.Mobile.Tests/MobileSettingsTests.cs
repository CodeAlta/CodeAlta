using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using CodeAlta.Plugins.PrivateNetworks;

namespace CodeAlta.Plugin.Mobile.Tests;

/// <summary>The settings page of the Mobile plugin: what it declares, and how a change of the ports moves the server and what Tailscale serves.</summary>
[TestClass]
public sealed class MobileSettingsTests
{
    [TestMethod]
    public void ThePlugin_DeclaresItsTab_AndItsSettingsPage()
    {
        var canvases = MobileFakes.Plugin(new FakeTailscaleCli()).GetCanvases().ToArray();

        Assert.AreEqual(2, canvases.Length);
        var tab = canvases.Single(static canvas => canvas.Id == MobilePlugin.CanvasId);
        Assert.AreEqual(PluginCanvasPlacement.Tab, tab.Placement);
        var settings = canvases.Single(static canvas => canvas.Id == MobilePlugin.SettingsCanvasId);
        Assert.AreEqual(("Mobile", "smartphone", PluginCanvasScope.Application, PluginCanvasPlacement.Settings), (settings.Title, settings.Icon, settings.Scope, settings.Placement));
        Assert.IsFalse(string.IsNullOrWhiteSpace(settings.Description));
    }

    [TestMethod]
    public async Task TheTab_HasTheStatusAndTheRetry_AndTheSettingsPage_TheSettingsAndTheReset()
    {
        await using var fixture = new Fixture(new FakeTailscaleCli(installed: false));
        await fixture.StartAsync(FreePort.Next(), 4443);

        var (tab, tabView) = await fixture.OpenAsync(MobilePlugin.CanvasId);
        var (page, pageView) = await fixture.OpenAsync(MobilePlugin.SettingsCanvasId);

        CollectionAssert.AreEquivalent(new[] { "mobile.status", "mobile.retry", "mobile.act", "mobile.settings.set" }, tab.Names.ToArray());
        CollectionAssert.AreEquivalent(new[] { "mobile.settings.get", "mobile.settings.set", "mobile.reset" }, page.Names.ToArray());
        Assert.AreEqual(MobilePlugin.AppModule, tabView.Script?.AppModule);
        Assert.AreEqual(MobilePlugin.SettingsModule, pageView.Script?.AppModule);
    }

    [TestMethod]
    public async Task TheOtherMachinesOptIn_SurvivesStartupBeforeTheFleetExists_AndIsNeverEnabledOnANode()
    {
        var state = new MemoryState();
        await state.WriteJsonAsync(PluginStateScope.User, "mobile.json", new MobileSettings { Port = FreePort.Next(), ShowOtherMachines = true });
        await using (var desktop = new Fixture(new FakeTailscaleCli(installed: false), state))
        {
            await desktop.StartAsync(2584, 2584, write: false);
            Assert.IsTrue(desktop.Plugin.Settings().ShowOtherMachines, "The fleet attaches after plugins start; it must not erase the owner's opt-in.");
            var (tab, _) = await desktop.OpenAsync(MobilePlugin.CanvasId);
            var changed = await tab.InvokeAsync<MobileSettingsChange, MobileSettingsView>("mobile.settings.set", new(null, null, null, false));
            Assert.IsFalse(changed.ShowOtherMachines, "The tab can turn the same setting off.");
        }
        await state.WriteJsonAsync(PluginStateScope.User, "mobile.json", new MobileSettings { Port = FreePort.Next(), ShowOtherMachines = true });
        await using var node = new Fixture(new FakeTailscaleCli(installed: false), state) { Frontend = PluginFrontends.Node };
        await node.StartAsync(2584, 2584, write: false);
        Assert.IsFalse(node.Plugin.Settings().ShowOtherMachines, "A node never becomes a gateway, even if old settings ask it to.");
    }

    [TestMethod]
    public async Task PortsOutOfRange_AreRefused_AndNothingChanges()
    {
        var cli = new FakeTailscaleCli(installed: false);
        await using var fixture = new Fixture(cli);
        var port = FreePort.Next();
        await fixture.StartAsync(port, 4443);
        var saved = fixture.State.Text;
        var (page, _) = await fixture.OpenAsync(MobilePlugin.SettingsCanvasId);

        foreach (var (local, https) in new (int?, int?)[] { (1023, 4443), (65536, 4443), (null, 4443), (port, 80), (port, 70000) })
        {
            var answer = await page.InvokeAsync<MobileSettingsChange, MobileSettingsView>("mobile.settings.set", new MobileSettingsChange(null, local, https));
            Assert.IsNotNull(answer.Error, $"{local} and {https} are refused");
            StringAssert.Contains(answer.Error, "1024 to 65535");
            Assert.AreEqual((port, 4443), (answer.Port, answer.HttpsPort), "the ports of now come back with the refusal");
        }

        Assert.AreEqual(saved, fixture.State.Text, "nothing is saved");
        Assert.AreEqual("listening", fixture.Plugin.Settings().Server);
        Assert.IsTrue(MobilePlugin.IsPort(1024) && MobilePlugin.IsPort(65535) && !MobilePlugin.IsPort(0));
    }

    [TestMethod]
    public async Task NewPorts_AreSaved_TheServerMoves_AndTailscaleServesTheNewPortsAfterTheOldOnesAreTakenOff()
    {
        var (oldPort, newPort) = (FreePort.Next(), FreePort.Next());
        var cli = new FakeTailscaleCli()
            .Answer("status --json", FakeTailscaleCli.Running)
            .Answer("serve status --json", "{}")
            .Answer($"serve --bg --https=4443 http://127.0.0.1:{oldPort}", "");
        await using var fixture = new Fixture(cli);
        await fixture.StartAsync(oldPort, 4443);
        Assert.AreEqual("https://desk.tail1234.ts.net:4443", fixture.Plugin.Settings().Address);
        var access = await fixture.AccessAsync();
        var phone = (await access.SignInAsync(await access.PairAsync(CancellationToken.None), CancellationToken.None))!;
        var (page, _) = await fixture.OpenAsync(MobilePlugin.SettingsCanvasId);

        // Tailscale now serves the old ports: they are what is taken off.
        cli.Answer("serve status --json", Served(4443, oldPort))
            .Answer("serve --https=4443 off", "")
            .Answer($"serve --bg --https=5443 http://127.0.0.1:{newPort}", "");
        var answer = await page.InvokeAsync<MobileSettingsChange, MobileSettingsView>("mobile.settings.set", new MobileSettingsChange(null, newPort, 5443));

        Assert.IsNull(answer.Error);
        Assert.AreEqual((newPort, 5443), (answer.Port, answer.HttpsPort));
        Assert.AreEqual("listening", answer.Server, "the server answers on its new port at once");
        Assert.IsNull(answer.Address, "the view is not served on the tailnet until Tailscale says so");
        Assert.AreEqual("pending", answer.Provider.State, "the answer is the change itself, whatever Tailscale answers meanwhile");
        await WaitAsync(() => fixture.Plugin.Settings().Provider.State == "serving", "Tailscale serves the new ports");
        Assert.AreEqual("https://desk.tail1234.ts.net:5443", fixture.Plugin.Settings().Address);

        var calls = cli.Calls.ToList();
        var off = calls.IndexOf("serve --https=4443 off");
        var on = calls.IndexOf($"serve --bg --https=5443 http://127.0.0.1:{newPort}");
        Assert.IsTrue(off >= 0 && on > off, "the old handler is taken off before the new one is published: " + string.Join(" | ", calls));
        Assert.IsTrue(await ListensAsync(newPort), "the server listens on the new port");
        Assert.IsFalse(await ListensAsync(oldPort), "and no longer on the old one");
        var saved = fixture.State.Read();
        Assert.AreEqual((newPort, 5443), (saved.Port, saved.HttpsPort), "the ports are saved");
        Assert.IsTrue((await fixture.AccessAsync()).IsPhone(phone), "the phones stay signed in");
        Assert.IsTrue(page.Events.Any(static change => change.Name == "mobile.settings.changed"), "the page hears the change");
    }

    [TestMethod]
    public async Task ANewTailnetPort_KeepsTheServer_AndMovesWhatTailscaleServes()
    {
        var port = FreePort.Next();
        var cli = new FakeTailscaleCli()
            .Answer("status --json", FakeTailscaleCli.Running)
            .Answer("serve status --json", "{}")
            .Answer($"serve --bg --https=4443 http://127.0.0.1:{port}", "");
        await using var fixture = new Fixture(cli);
        await fixture.StartAsync(port, 4443);
        var (page, _) = await fixture.OpenAsync(MobilePlugin.SettingsCanvasId);

        cli.Answer("serve status --json", Served(4443, port))
            .Answer("serve --https=4443 off", "")
            .Answer($"serve --bg --https=6443 http://127.0.0.1:{port}", "");
        await page.InvokeAsync<MobileSettingsChange, MobileSettingsView>("mobile.settings.set", new MobileSettingsChange(null, port, 6443));
        await WaitAsync(() => fixture.Plugin.Settings().Address == "https://desk.tail1234.ts.net:6443", "Tailscale serves the new port");

        Assert.IsTrue(cli.Calls.Contains("serve --https=4443 off"));
        Assert.IsTrue(await ListensAsync(port));
    }

    [TestMethod]
    public async Task TheSamePorts_ChangeNothing()
    {
        var port = FreePort.Next();
        var cli = new FakeTailscaleCli(installed: false);
        await using var fixture = new Fixture(cli);
        await fixture.StartAsync(port, 4443);
        var (page, _) = await fixture.OpenAsync(MobilePlugin.SettingsCanvasId);
        var writes = fixture.State.Writes;

        var answer = await page.InvokeAsync<MobileSettingsChange, MobileSettingsView>("mobile.settings.set", new MobileSettingsChange(null, port, 4443));

        Assert.IsNull(answer.Error);
        Assert.AreEqual(writes, fixture.State.Writes, "nothing is written");
        Assert.AreEqual(0, page.Events.Count);
    }

    [TestMethod]
    public async Task TheReset_GivesANewPairingToken_SignsEveryPhoneOut_AndKeepsThePorts()
    {
        var port = FreePort.Next();
        await using var fixture = new Fixture(new FakeTailscaleCli(installed: false));
        await fixture.StartAsync(port, 4443);
        var (tab, _) = await fixture.OpenAsync(MobilePlugin.CanvasId);
        await tab.InvokeAsync<MobileEmpty, MobileStatus>("mobile.status", new MobileEmpty());
        var access = await fixture.AccessAsync();
        var before = access.PairingToken!;
        var phone = (await access.SignInAsync(before, CancellationToken.None))!;
        var (page, _) = await fixture.OpenAsync(MobilePlugin.SettingsCanvasId);

        var answer = await page.InvokeAsync<MobileEmpty, MobileSettingsView>("mobile.reset", new MobileEmpty());

        access = await fixture.AccessAsync();
        Assert.AreNotEqual(before, fixture.Plugin.PairingToken);
        Assert.IsTrue(MobileToken.IsValid(fixture.Plugin.PairingToken));
        Assert.IsNull(await access.SignInAsync(before, CancellationToken.None), "the code of before no longer signs in");
        Assert.IsFalse(access.IsPhone(phone), "the phones of before are signed out");
        Assert.AreEqual((port, 4443), (answer.Port, answer.HttpsPort));
        Assert.IsFalse(JsonSerializer.Serialize(answer, page.JsonOptions).Contains(fixture.Plugin.PairingToken!, StringComparison.Ordinal), "the page never gets the token");
    }

    [TestMethod]
    public async Task TheFiles_KeepNoSecret_TheTabMakesThePairingToken_AndARestartMakesANewOneForTheSamePhones()
    {
        var port = FreePort.Next();
        var state = new MemoryState();
        string token, phone;
        await using (var fixture = new Fixture(new FakeTailscaleCli(installed: false), state))
        {
            await fixture.StartAsync(port, 4443);
            Assert.IsNull(fixture.Plugin.PairingToken, "no pairing token until the tab shows the code");
            var (tab, _) = await fixture.OpenAsync(MobilePlugin.CanvasId);
            await tab.InvokeAsync<MobileEmpty, MobileStatus>("mobile.status", new MobileEmpty());
            token = fixture.Plugin.PairingToken!;
            Assert.IsTrue(MobileToken.IsValid(token));
            phone = (await (await fixture.AccessAsync()).SignInAsync(token, CancellationToken.None))!;
            Assert.AreNotEqual(token, phone, "a phone gets a key of its own");
        }

        Assert.IsFalse(state.AllText.Contains(token, StringComparison.Ordinal), "the pairing token is not on disk");
        Assert.IsFalse(state.AllText.Contains(phone, StringComparison.Ordinal), "the key of the phone is not on disk");
        StringAssert.Contains(state.AllText, MobileAccess.Hash(phone));

        await using var restarted = new Fixture(new FakeTailscaleCli(installed: false), state);
        await restarted.StartAsync(port, 4443, write: false);
        var access = await restarted.AccessAsync();
        Assert.IsTrue(access.IsPhone(phone), "a phone signed in stays signed in after a restart");
        Assert.IsNull(restarted.Plugin.PairingToken);
        var (again, _) = await restarted.OpenAsync(MobilePlugin.CanvasId);
        await again.InvokeAsync<MobileEmpty, MobileStatus>("mobile.status", new MobileEmpty());
        Assert.AreNotEqual(token, restarted.Plugin.PairingToken, "the tab makes a new pairing token");
        Assert.IsNull(await access.SignInAsync(token, CancellationToken.None), "the pairing token of before no longer signs in");
        Assert.IsNull(await access.SignInAsync("0123456789abcdefghijklmnopqrstuvwxyzABCDEFG", CancellationToken.None), "a wrong token is refused");
        Assert.IsNull(await access.SignInAsync(MobileAccess.Hash(phone), CancellationToken.None), "the hash on disk signs nothing in");
    }

    [TestMethod]
    public async Task AFileOfBefore_WithTheTokenItself_IsMigrated_AndItsPhonesStaySignedIn()
    {
        var port = FreePort.Next();
        const string Legacy = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFG";
        var state = new MemoryState();
        await state.WriteJsonAsync(PluginStateScope.User, "mobile.json", new MobileSettings { Token = Legacy, Port = port, HttpsPort = 4443 });
        await using var fixture = new Fixture(new FakeTailscaleCli(installed: false), state);

        await fixture.StartAsync(port, 4443, write: false);

        Assert.IsFalse(state.AllText.Contains(Legacy, StringComparison.Ordinal), "the token leaves the files");
        Assert.IsNull(state.Read().Token);
        Assert.AreEqual((port, 4443), (state.Read().Port, state.Read().HttpsPort), "the ports stay");
        var access = await fixture.AccessAsync();
        Assert.IsTrue(access.IsPhone(Legacy), "the cookie of a phone of before still signs it in");
        Assert.AreEqual(Legacy, await access.SignInAsync(Legacy, CancellationToken.None), "and so does the token it kept");
        Assert.IsFalse(access.IsPhone("ZYXWVUTSRQPONMLKJIHGFEDCBAzyxwvutsrqponmlkji"), "a wrong key is refused");
    }

    [TestMethod]
    public async Task AHostThatCannotSayTheAsks_StopsNothing_AndTheAsksOfBeforeAreKept()
    {
        var asks = new FailingAsks();
        await using var fixture = new Fixture(new FakeTailscaleCli(installed: false), asks: asks);
        await fixture.StartAsync(FreePort.Next(), 4443);

        Assert.AreEqual("s1", (await fixture.Plugin.ReadAskingAsync(CancellationToken.None))!.Single().SessionId);
        asks.Fail = true;
        Assert.IsNull(await fixture.Plugin.ReadAskingAsync(CancellationToken.None), "a failure keeps the asks of the last flush");
        Assert.IsNull(await fixture.Plugin.ReadAskingAsync(CancellationToken.None), "and does not stop the next reading");
        asks.Fail = false;
        Assert.IsNotNull(await fixture.Plugin.ReadAskingAsync(CancellationToken.None));
    }

    private sealed class FailingAsks : IPluginAskService
    {
        internal bool Fail { get; set; }

        public bool HasAsks => true;

        public ValueTask<IReadOnlyList<PluginAskSummary>> ListAskingAsync(CancellationToken cancellationToken = default)
            => Fail ? throw new InvalidOperationException("The host closes.") : ValueTask.FromResult<IReadOnlyList<PluginAskSummary>>([new("s1", "ask-1", "0", "pending", false)]);

        public ValueTask<PluginAsk?> GetPendingAsync(string sessionId, CancellationToken cancellationToken = default) => ValueTask.FromResult<PluginAsk?>(null);

        public ValueTask<PluginAskOutcome> AnswerAsync(PluginAskReference ask, IReadOnlyList<PluginAskAnswer> answers, PluginAskReviewAnswer? review, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new PluginAskOutcome("unavailable"));

        public ValueTask<PluginAskOutcome> CancelAsync(PluginAskReference ask, CancellationToken cancellationToken = default) => ValueTask.FromResult(new PluginAskOutcome("unavailable"));
    }

    [TestMethod]
    public async Task APortInUse_LeavesTheProviderSayingSo_NotWaiting()
    {
        var (port, taken) = (FreePort.Next(), FreePort.Next());
        using var other = new TcpListener(IPAddress.Loopback, taken);
        other.Start();
        await using var fixture = new Fixture(new FakeTailscaleCli(installed: false));
        await fixture.StartAsync(port, 4443);
        var (page, _) = await fixture.OpenAsync(MobilePlugin.SettingsCanvasId);

        await page.InvokeAsync<MobileSettingsChange, MobileSettingsView>("mobile.settings.set", new MobileSettingsChange(null, taken, 4443));
        await WaitAsync(() => !fixture.Plugin.Settings().Provider.Working, "the publication ends");

        var settings = fixture.Plugin.Settings();
        Assert.AreNotEqual("listening", settings.Server, settings.ServerDetail);
        Assert.AreEqual("failed", settings.Provider.State, "nothing is published without a server, and nothing waits");
    }

    [TestMethod]
    public async Task ADeveloperInstance_ServesItsOwnPort_BesideTheNormalInstance_AndNeverSavesIt()
    {
        var (port, httpsPort, developerPort) = (FreePort.Next(), 4443, FreePort.Next());
        var state = new MemoryState();
        await using var normal = new Fixture(new FakeTailscaleCli(installed: false), state);
        await normal.StartAsync(port, httpsPort);
        Assert.AreEqual("listening", normal.Plugin.Settings().Server);

        // The developer instance reads the file the normal instance wrote, and publishes its own port on the tailnet, for both.
        var cli = new FakeTailscaleCli()
            .Answer("status --json", FakeTailscaleCli.Running)
            .Answer("serve status --json", "{}")
            .Answer($"serve --bg --https={developerPort} http://127.0.0.1:{developerPort}", "");
        await using var developer = new Fixture(cli, state, plugin: MobileFakes.Plugin(cli, developerPort: developerPort)) { IsDeveloper = true };
        await developer.StartAsync(port, httpsPort, write: false);

        var settings = developer.Plugin.Settings();
        Assert.AreEqual("listening", settings.Server, settings.ServerDetail);
        Assert.IsTrue(await ListensAsync(developerPort), "the developer instance listens on its own port");
        Assert.AreEqual(developerPort, developer.Plugin.ListeningPort);
        Assert.AreEqual(port, normal.Plugin.ListeningPort, "the normal instance keeps its port");
        Assert.AreEqual((port, httpsPort), (settings.Port, settings.HttpsPort), "the page shows the saved ports, which both instances share");
        await WaitAsync(() => developer.Plugin.Settings().Provider.State == "serving", "Tailscale serves the port of the developer instance");
        Assert.AreEqual($"https://desk.tail1234.ts.net:{developerPort}", developer.Plugin.Settings().Address);
        Assert.AreEqual(developerPort, developer.Plugin.Status().Port, "the tab says the port it listens on");
        var (page, _) = await developer.OpenAsync(MobilePlugin.SettingsCanvasId);
        var refused = await page.InvokeAsync<MobileSettingsChange, MobileSettingsView>("mobile.settings.set", new MobileSettingsChange("tailscale", port, 5443));
        Assert.IsNotNull(refused.Error, "applying different ports must not report success when the developer port is fixed");
        var saved = state.Read();
        Assert.AreEqual((port, httpsPort), (saved.Port, saved.HttpsPort), "the file the normal instance reads is left as it is");
    }

    [TestMethod]
    public async Task ADeveloperInstance_KeepsPhoneAccessAndCookiesSeparateOnTheSameHost()
    {
        var (port, developerPort) = (FreePort.Next(), FreePort.Next());
        var state = new MemoryState();
        var cli = new FakeTailscaleCli(installed: false);
        await using var normal = new Fixture(cli, state);
        await normal.StartAsync(port, 4443);

        using var phone = new HttpClient(new HttpClientHandler { UseProxy = false });
        var normalUrl = $"http://127.0.0.1:{port}";
        var developerUrl = $"http://127.0.0.1:{developerPort}";
        using var normalLogin = await phone.PostAsJsonAsync(normalUrl + "/api/login", new { token = await normal.Plugin.Access!.PairAsync(default) });
        Assert.AreEqual(HttpStatusCode.OK, normalLogin.StatusCode);

        await using var developer = new Fixture(cli, state, plugin: MobileFakes.Plugin(cli, developerPort: developerPort)) { IsDeveloper = true };
        await developer.StartAsync(port, 4443, write: false);
        Assert.AreEqual(0, developer.Plugin.Access!.PhoneCount, "developer access does not load normal phone keys");
        using var beforePairing = await phone.GetAsync(developerUrl + "/api/search?q=notes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, beforePairing.StatusCode, "signing in to the normal instance does not sign in to the developer instance");

        using var developerLogin = await phone.PostAsJsonAsync(developerUrl + "/api/login", new { token = await developer.Plugin.Access!.PairAsync(default) });
        Assert.AreEqual(HttpStatusCode.OK, developerLogin.StatusCode);
        using var normalSessions = await phone.GetAsync(normalUrl + "/api/sessions");
        Assert.AreEqual(HttpStatusCode.OK, normalSessions.StatusCode, "signing in on another port does not replace the first cookie");
        using var developerSearch = await phone.GetAsync(developerUrl + "/api/search?q=notes");
        Assert.AreEqual(HttpStatusCode.OK, developerSearch.StatusCode);
        Assert.AreNotEqual(await phone.GetStringAsync(normalUrl + "/api/push"), await phone.GetStringAsync(developerUrl + "/api/push"),
            "each instance has its own push identity");

        await normal.Plugin.Access.ResetAsync(default);
        await developer.Plugin.Access.RenewAsync(default);
        var saved = await state.ReadJsonAsync<MobileAccessFile>(PluginStateScope.User, MobileAccess.FileName);
        Assert.IsNotNull(saved);
        Assert.IsEmpty(saved.Phones, "a developer write must not bring back phones the normal instance signed out");
        using var afterReset = await phone.GetAsync(developerUrl + "/api/search?q=notes");
        Assert.AreEqual(HttpStatusCode.OK, afterReset.StatusCode, "resetting the normal instance does not sign the developer instance out");
    }

    [TestMethod]
    public async Task ADeveloperInstance_LeavesLegacySettingsForTheNormalInstanceToMigrate()
    {
        var (port, developerPort) = (FreePort.Next(), FreePort.Next());
        var state = new MemoryState();
        var legacy = new MobileSettings { Port = port, Token = MobileToken.Create() };
        await state.WriteJsonAsync(PluginStateScope.User, "mobile.json", legacy);
        var cli = new FakeTailscaleCli(installed: false);
        await using var developer = new Fixture(cli, state, plugin: MobileFakes.Plugin(cli, developerPort: developerPort)) { IsDeveloper = true };
        await developer.StartAsync(port, 4443, write: false);

        Assert.IsTrue(legacy == state.Read(), "starting the developer instance does not change the normal instance's settings");
        Assert.IsFalse(developer.Plugin.Access!.IsPhone(legacy.Token), "the normal instance's legacy credential is not adopted by the developer instance");
        var (page, _) = await developer.OpenAsync(MobilePlugin.SettingsCanvasId);
        await page.InvokeAsync<MobileSettingsChange, MobileSettingsView>("mobile.settings.set", new MobileSettingsChange(null, null, null, true));
        Assert.IsTrue(legacy == state.Read(), "changing developer settings does not change the normal instance's settings");
        await using var normal = new Fixture(cli, state);
        await normal.StartAsync(port, 4443, write: false);
        Assert.IsTrue(normal.Plugin.Access!.IsPhone(legacy.Token));
        Assert.IsNull(state.Read().Token, "the normal instance migrates and removes its legacy token");
    }

    // What `tailscale serve status --json` says when the HTTPS port serves the server of the plugin on its local port.
    private static string Served(int httpsPort, int localPort)
        => """{"Web":{"desk.tail1234.ts.net:HTTPS":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:LOCAL"}}}}}"""
            .Replace("HTTPS", httpsPort.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("LOCAL", localPort.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);

    internal static async Task WaitAsync(Func<bool> condition, string what)
    {
        var end = DateTime.UtcNow + TestTime.Seconds(15);
        while (!condition())
        {
            Assert.IsTrue(DateTime.UtcNow < end, "Waited for " + what);
            await Task.Delay(20);
        }
    }

    private static async Task<bool> ListensAsync(int port)
    {
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync("127.0.0.1", port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>The plugin of a window, attached to services of the tests and started on the ports a test gives.</summary>
    internal sealed class Fixture(FakeTailscaleCli cli, MemoryState? state = null, IPluginAskService? asks = null, MobilePlugin? plugin = null) : IAsyncDisposable
    {
        internal MobilePlugin Plugin { get; } = plugin ?? MobileFakes.Plugin(cli);

        internal MemoryState State { get; } = state ?? new();

        /// <summary>Gets whether the plugin runs in a developer instance, beside the normal one.</summary>
        internal bool IsDeveloper { get; init; }

        /// <summary>Gets the application the plugin runs in: the desktop, unless a test says a node.</summary>
        internal PluginFrontends Frontend { get; init; } = PluginFrontends.Desktop;

        // The access of the plugin, read from its files when it started.
        internal Task<MobileAccess> AccessAsync() => Task.FromResult(Plugin.Access!);

        internal async Task StartAsync(int port, int httpsPort, bool write = true)
        {
            if (write) await State.WriteJsonAsync(PluginStateScope.User, "mobile.json", new MobileSettings { Port = port, HttpsPort = httpsPort });
            var services = new Services(State) { Asks = asks ?? NoopPluginAskService.Instance };
            Plugin.AttachRuntimeContext(new PluginRuntimeContext
            {
                Plugin = PluginDescriptorFactory.FromType(typeof(MobilePlugin)),
                Host = new PluginHostInfo { ApplicationName = "CodeAlta", Version = "test", HostApiVersion = "1", UserDataDirectory = Path.GetTempPath(), Frontend = Frontend, HasInteractiveUi = Frontend == PluginFrontends.Desktop, IsDeveloper = IsDeveloper },
                Logger = services.Logger,
                Services = services,
                PackageDirectory = Path.GetTempPath(),
            });
            await Plugin.StartAsync(CancellationToken.None);
        }

        internal async Task<(RecordingRpc Rpc, PluginCanvasView View)> OpenAsync(string canvasId)
        {
            var rpc = new RecordingRpc();
            var view = await Plugin.GetCanvases().Single(canvas => canvas.Id == canvasId).Open(new TestCanvas(rpc, canvasId), CancellationToken.None);
            return (rpc, view);
        }

        public async ValueTask DisposeAsync() => await Plugin.DisposeAsync();
    }

    /// <summary>The services a window gives the plugin, with the state in memory.</summary>
    internal sealed class Services(MemoryState state) : IPluginServices
    {
        private readonly NoopPluginServices _inner = NoopPluginServices.Create();

        public XenoAtom.Logging.Logger Logger => _inner.Logger;

        public IPluginUiService Ui => _inner.Ui;

        public IPluginStateStore State => state;

        public IPluginWorkspaceService Workspace => _inner.Workspace;

        public IPluginSessionService Sessions => _inner.Sessions;

        public IPluginPromptService Prompts => _inner.Prompts;

        public IPluginAgentService Agents => _inner.Agents;

        public IPluginTaskService Tasks => _inner.Tasks;

        public IPluginAltaService Alta { get; } = new FakeAlta();

        public IPluginSpaceService Spaces { get; } = new FakeSpaces("default");

        public IPluginAppFileService AppFiles { get; } = new FakeFiles().Add("mobile.html", "<!doctype html><p>Phone</p>", "text/html");

        public IPluginAskService Asks { get; init; } = NoopPluginAskService.Instance;
    }

    /// <summary>The state of the plugin, kept as JSON in memory.</summary>
    internal sealed class MemoryState : IPluginStateStore
    {
        private readonly ConcurrentDictionary<(PluginStateScope Scope, string Name), string> _files = new();
        private int _writes;

        internal int Writes => Volatile.Read(ref _writes);

        internal string? Text => _files.GetValueOrDefault((PluginStateScope.User, "mobile.json"));

        /// <summary>Every file of the plugin, as JSON.</summary>
        internal string AllText => string.Join("\n", _files.Values);

        internal MobileSettings Read() => JsonSerializer.Deserialize<MobileSettings>(Text!)!;

        public string GetDirectory(PluginStateScope scope) => Path.GetTempPath();

        public ValueTask<T?> ReadJsonAsync<T>(PluginStateScope scope, string name, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_files.TryGetValue((scope, name), out var text) ? JsonSerializer.Deserialize<T>(text) : default);

        public ValueTask WriteJsonAsync<T>(PluginStateScope scope, string name, T value, CancellationToken cancellationToken = default)
        {
            _files[(scope, name)] = JsonSerializer.Serialize(value);
            Interlocked.Increment(ref _writes);
            return ValueTask.CompletedTask;
        }

        public ValueTask DeleteAsync(PluginStateScope scope, string name, CancellationToken cancellationToken = default)
        {
            _files.TryRemove((scope, name), out _);
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>The registry of the calls of a page: a test calls its handlers as the host does, and reads the events it published.</summary>
    internal sealed class RecordingRpc : IPluginCanvasRpc
    {
        private readonly Dictionary<string, Delegate> _handlers = new(StringComparer.Ordinal);

        internal ConcurrentQueue<(string Name, JsonElement Value)> Events { get; } = new();

        public bool IsAvailable => true;

        public JsonSerializerOptions JsonOptions { get; set; } = new(JsonSerializerDefaults.Web);

        public IReadOnlyCollection<string> Names => _handlers.Keys;

        public void Handle<TRequest, TResult>(string name, PluginRpcHandler<TRequest, TResult> handler) => Add(name, handler);

        public void Handle<TRequest>(string name, PluginRpcVoidHandler<TRequest> handler) => Add(name, handler);

        public void Stream<TRequest, TItem>(string name, PluginRpcStreamHandler<TRequest, TItem> handler) => Add(name, handler);

        public ValueTask PublishAsync<T>(string name, T value, CancellationToken cancellationToken = default)
        {
            Events.Enqueue((name, JsonSerializer.SerializeToElement(value, JsonOptions.GetTypeInfo(typeof(T)))));
            return ValueTask.CompletedTask;
        }

        /// <summary>Calls a handler with a request that went through JSON, as the one a script sends does.</summary>
        internal async Task<TResult> InvokeAsync<TRequest, TResult>(string name, TRequest request)
        {
            var json = JsonSerializer.Serialize(request, JsonOptions.GetTypeInfo(typeof(TRequest)));
            var read = (TRequest)JsonSerializer.Deserialize(json, JsonOptions.GetTypeInfo(typeof(TRequest)))!;
            return await ((PluginRpcHandler<TRequest, TResult>)_handlers[name])(read, CancellationToken.None);
        }

        private void Add(string name, Delegate handler)
        {
            Assert.IsTrue(PluginRpc.IsValidName(name), name);
            Assert.IsTrue(_handlers.TryAdd(name, handler), $"{name} is registered twice");
        }
    }

    /// <summary>An instance of a page that is open.</summary>
    private sealed class TestCanvas(RecordingRpc rpc, string canvasId) : PluginCanvasContext
    {
        private readonly CancellationTokenSource _closed = new();

        public override string InstanceId => "instance-" + canvasId;

        public override string CanvasId => canvasId;

        public override string? SpaceId => null;

        public override string? ProjectId => null;

        public override string? SessionId => null;

        public override string? Key => null;

        public override JsonElement? Input => null;

        public override bool IsVisible => true;

        public override bool IsOpen => !_closed.IsCancellationRequested;

        public override CancellationToken Closed => _closed.Token;

        public override event Action<bool>? VisibilityChanged { add { } remove { } }

        public override IPluginCanvasRpc Rpc { get; } = rpc;

        public override ValueTask SetTitleAsync(string? title, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public override ValueTask SetStatusAsync(string? status, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public override ValueTask UpdateAsync(string html, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public override ValueTask InvalidateAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    }
}
