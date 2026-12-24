using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.Logging;
using static CodeAlta.Plugin.Mobile.Tests.MobileSettingsTests;

namespace CodeAlta.Plugin.Mobile.Tests;

[TestClass]
public sealed class MobileOwnAddressTests
{
    [TestMethod]
    public async Task own_address_applied_gives_its_qr_code()
    {
        await using var fixture = OnHost();
        var port = FreePort.Next();
        await fixture.StartAsync(port, 4443);

        var answer = await ApplyAsync(fixture, port, "https://desk.example:8443");

        Assert.IsNull(answer.Error);
        var status = await StatusAsync(fixture);
        Assert.AreEqual((OwnAddressNetwork.ProviderId, "serving"), (status.Provider.Id, status.Provider.State), status.Provider.Detail);
        Assert.AreEqual("https://desk.example:8443", status.Address);
        Assert.AreEqual($"https://desk.example:8443/#k={fixture.Plugin.PairingToken}", status.ConnectUrl);
        Assert.IsNotNull(status.Qr);
        Assert.AreEqual("https://desk.example:8443", fixture.State.Read().OwnAddress, "the address is kept between starts");
        Assert.AreEqual("https://desk.example:8443", fixture.Plugin.Settings().OwnAddress, "the settings page shows it again");
    }

    [TestMethod]
    [DataRow("https://desk.example:8443/", "https://desk.example:8443", "desk.example:8443")]
    [DataRow("https://Desk.example:443", "https://desk.example", "desk.example")]
    [DataRow("https://bücher.example", "https://xn--bcher-kva.example", "xn--bcher-kva.example")]
    [DataRow("https://[fd00::2]:8443", "https://[fd00::2]:8443", "[fd00::2]:8443")]
    public async Task own_address_is_served_and_another_host_is_refused(string typed, string served, string phoneHost)
    {
        await using var fixture = OnHost();
        var port = FreePort.Next();
        await fixture.StartAsync(port, 4443);
        await ApplyAsync(fixture, port, typed);

        var status = await StatusAsync(fixture);

        Assert.AreEqual($"{served}/#k={fixture.Plugin.PairingToken}", status.ConnectUrl);
        using var phone = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        using var page = await SendAsync(phone, HttpMethod.Get, "/", phoneHost);
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode, "the page answers at the address the phone names");
        using var login = await SendAsync(phone, HttpMethod.Post, "/api/login", phoneHost, content: JsonContent.Create(new { token = fixture.Plugin.PairingToken }));
        Assert.AreEqual(HttpStatusCode.OK, login.StatusCode, "the token of the code signs the phone in");
        var key = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("key").GetString();
        using var sessions = await SendAsync(phone, HttpMethod.Get, "/api/sessions", phoneHost, key);
        Assert.AreEqual(HttpStatusCode.OK, sessions.StatusCode, "the phone opens the sessions");
        using var other = await SendAsync(phone, HttpMethod.Get, "/", "other.example");
        Assert.AreEqual(HttpStatusCode.MisdirectedRequest, other.StatusCode, "a host the owner did not name is refused");
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow("https://desk.example/phones")]
    [DataRow("https://desk.example/?key=secret")]
    [DataRow("https://desk.example/#secret")]
    [DataRow("https://ana:secret@desk.example")]
    [DataRow("https://localhost:8443")]
    [DataRow("https://127.0.0.1:8443")]
    [DataRow("https://[::1]:8443")]
    [DataRow("http://desk.example")]
    [DataRow("desk.example")]
    public async Task own_address_with_path_user_info_or_loopback_gives_no_code_and_is_not_logged(string typed)
    {
        MobileStatus started = null!, applied = null!;
        MobileSettingsView refused = null!;
        MobileSettings kept = null!;

        var log = await LoggedAsync(async () =>
        {
            await using var edited = OnHost();
            var port = FreePort.Next();
            await edited.State.WriteJsonAsync(PluginStateScope.User, "mobile.json", new MobileSettings { Port = port, Mode = OwnAddressNetwork.ProviderId, OwnAddress = typed });
            await edited.StartAsync(port, 4443, write: false);
            started = await StatusAsync(edited);
            await using var fixture = OnHost();
            port = FreePort.Next();
            await fixture.StartAsync(port, 4443);
            refused = await ApplyAsync(fixture, port, typed);
            applied = await StatusAsync(fixture);
            kept = fixture.State.Read();
        });

        Assert.AreEqual((OwnAddressNetwork.ProviderId, "failed"), (started.Provider.Id, started.Provider.State), "a file edited by hand serves nothing");
        Assert.AreEqual((null, null, null), (started.ConnectUrl, started.Address, started.Qr), "no code leads a phone there");
        StringAssert.Contains(started.Provider.Detail, "https://", "the line says what to type");
        Assert.AreEqual(started.Provider.Detail, refused.Error, "the page says why the address is refused");
        Assert.AreEqual((null, null, null), (applied.ConnectUrl, applied.Address, applied.Qr));
        Assert.AreEqual((MobilePlugin.DefaultProvider, null), (kept.Mode, kept.OwnAddress), "an address that is refused is not kept");
        Assert.IsTrue(log.Any(static line => line.Contains(OwnAddressNetwork.ProviderId, StringComparison.Ordinal)), "the log is read");
        foreach (var line in log)
            foreach (var hidden in new[] { typed, "secret", "desk.example" })
                Assert.IsFalse(line.Contains(hidden, StringComparison.OrdinalIgnoreCase), line);
    }

    [TestMethod]
    public async Task own_address_is_not_offered_on_a_node()
    {
        var port = FreePort.Next();
        await using var node = OnHost(PluginFrontends.Node);
        await node.State.WriteJsonAsync(PluginStateScope.User, "mobile.json", new MobileSettings { Port = port, Mode = OwnAddressNetwork.ProviderId, OwnAddress = "https://desk.example" });
        await node.StartAsync(port, 4443, write: false);

        Assert.IsEmpty(node.Plugin.Settings().Providers, "a node offers the networks of its host alone");
        Assert.IsNull(node.Plugin.Settings().Address, "a file that names it serves nothing through it");
        Assert.IsNotNull((await ApplyAsync(node, port, "https://desk.example")).Error, "a node refuses it");
        await using var desktop = OnHost();
        await desktop.StartAsync(FreePort.Next(), 4443);
        CollectionAssert.AreEqual(new[] { (OwnAddressNetwork.ProviderId, "My own HTTPS address", false) },
            desktop.Plugin.Settings().Providers.Select(static network => (network.Id, network.Name, network.PublicPort)).ToArray(), "a desktop offers it after them");
    }

    private static async Task<string[]> LoggedAsync(Func<Task> action)
    {
        var writer = new CaptureLogWriter();
        var config = new LogManagerConfig();
        config.RootLogger.MinimumLevel = LogLevel.All;
        config.RootLogger.Writers.Add(writer);
        LogManager.Shutdown();
        LogManager.Initialize(config);
        try
        {
            await action();
        }
        finally
        {
            LogManager.Shutdown();
            LogManager.InitializeForAsync(new LogManagerConfig());
        }

        return [.. writer.Lines];
    }

    private sealed class CaptureLogWriter : LogWriter
    {
        internal ConcurrentQueue<string> Lines { get; } = new();

        protected override void Log(LogMessage logMessage) => Lines.Enqueue(logMessage.Text.ToString() + logMessage.Exception);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient phone, HttpMethod method, string path, string host, string? key = null, HttpContent? content = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Host = host;
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return await phone.SendAsync(request);
    }

    private static Fixture OnHost(PluginFrontends frontend = PluginFrontends.Desktop)
        => new(new FakeTailscaleCli(installed: false), plugin: new MobilePlugin()) { Frontend = frontend };

    private static async Task<MobileSettingsView> ApplyAsync(Fixture fixture, int port, string address)
    {
        var (page, _) = await fixture.OpenAsync(MobilePlugin.SettingsCanvasId);
        var answer = await page.InvokeAsync<MobileSettingsChange, MobileSettingsView>("mobile.settings.set",
            new MobileSettingsChange(OwnAddressNetwork.ProviderId, port, null) { OwnAddress = address });
        await WaitAsync(() => !fixture.Plugin.Settings().Provider.Working, "the publication ends");
        return answer;
    }

    private static async Task<MobileStatus> StatusAsync(Fixture fixture)
    {
        var (tab, _) = await fixture.OpenAsync(MobilePlugin.CanvasId);
        return await tab.InvokeAsync<MobileEmpty, MobileStatus>("mobile.status", new MobileEmpty());
    }
}
