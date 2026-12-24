using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CodeAlta.Plugins.Abstractions;
using CodeAlta.Plugins.PrivateNetworks;
using XenoAtom.Logging;
using static CodeAlta.Plugin.Mobile.Tests.MobileSettingsTests;

namespace CodeAlta.Plugin.Mobile.Tests;

[TestClass]
public sealed class MobileOwnAddressTests
{
    [TestMethod]
    public void AddressCheck_UsesOnlyTheChosenAddressWithoutCredentialsOrCookies()
    {
        using var handler = (SocketsHttpHandler)OwnAddressNetwork.CreateHandler();
        Assert.IsFalse(handler.AllowAutoRedirect);
        Assert.IsFalse(handler.UseProxy);
        Assert.IsFalse(handler.UseCookies);
        Assert.IsFalse(handler.PreAuthenticate);
        Assert.IsNull(handler.Credentials);
        Assert.IsNull(handler.ActivityHeadersPropagator);
        Assert.IsNull(handler.SslOptions.RemoteCertificateValidationCallback, "the platform validates the certificate");
    }

    [TestMethod]
    public async Task OwnAddressApplied_GivesItsQrCode()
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
    public async Task OwnAddress_IsServedAndAnotherHostIsRefused(string typed, string served, string phoneHost)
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
    public async Task OwnAddressWithPathUserInfoOrLoopback_GivesNoCodeAndIsNotLogged(string typed)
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
    [DataRow("")]
    [DataRow("  ")]
    public async Task MissingOwnAddress_SaysAnHttpsAddressIsNeeded(string typed)
    {
        await using var fixture = OnHost();
        var port = FreePort.Next();
        await fixture.StartAsync(port, 4443);

        var answer = await ApplyAsync(fixture, port, typed);

        Assert.IsNull(answer.Error, "the choice is kept: the address may come later");
        var status = await StatusAsync(fixture);
        Assert.AreEqual((OwnAddressNetwork.ProviderId, "no-address"), (status.Provider.Id, status.Provider.State));
        StringAssert.Contains(status.Provider.Detail, "an HTTPS address is needed");
        Assert.AreEqual((null, null, null), (status.ConnectUrl, status.Address, status.Qr));
        Assert.AreEqual(OwnAddressNetwork.ProviderId, fixture.State.Read().Mode);
    }

    [TestMethod]
    [DataRow("http://desk.example")]
    [DataRow("desk.example:8443")]
    [DataRow("ftp://desk.example")]
    public async Task OwnAddressWithoutHttps_SaysItMustStartWithHttps(string typed)
    {
        await using var fixture = OnHost();
        var port = FreePort.Next();
        await fixture.StartAsync(port, 4443);

        var answer = await ApplyAsync(fixture, port, typed);

        StringAssert.Contains(answer.Error, "must start with https://");
        var status = await StatusAsync(fixture);
        Assert.AreEqual((null, null, null), (status.ConnectUrl, status.Address, status.Qr));
        var path = await ApplyAsync(fixture, port, "HTTPS://desk.example/phones");
        Assert.AreEqual(OwnAddressNetwork.Invalid, path.Error, "an https address with a path is told what is wrong with it");
    }

    [TestMethod]
    public async Task MissingOwnAddressAfterAnotherNetworkServed_ShowsNoCode()
    {
        var port = FreePort.Next();
        var cli = new FakeTailscaleCli()
            .Answer("status --json", FakeTailscaleCli.Running)
            .Answer("serve status --json", "{}")
            .Answer($"serve --bg --https=4443 http://127.0.0.1:{port}", "");
        await using var fixture = new Fixture(cli, plugin: new MobilePlugin(() => [new TailscaleNetwork(cli), new OwnAddressNetwork(static () => null)]));
        await fixture.StartAsync(port, 4443);
        Assert.IsNotNull((await StatusAsync(fixture)).Qr, "Tailscale serves the page first");

        await ApplyAsync(fixture, port, "");

        var status = await StatusAsync(fixture);
        Assert.AreEqual((OwnAddressNetwork.ProviderId, "no-address"), (status.Provider.Id, status.Provider.State));
        Assert.AreEqual((null, null, null), (status.ConnectUrl, status.Address, status.Qr), "the code of the network of before is gone");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OwnAddressThatReachesThisPage_Serves(bool namesLoopback)
    {
        var proxy = new OwnProxy { Host = namesLoopback ? static local => $"127.0.0.1:{local}" : null };
        await using var fixture = OnHost(proxy: proxy);
        var port = FreePort.Next();
        await fixture.StartAsync(port, 4443);

        await ApplyAsync(fixture, port, "https://desk.example:8443");

        CollectionAssert.AreEqual(new[] { ("https://desk.example:8443", HttpStatusCode.OK) }, proxy.Answers.ToArray(), "the page answers its own check through the address");
        var status = await StatusAsync(fixture);
        Assert.AreEqual("serving", status.Provider.State, status.Provider.Detail);
        Assert.IsNotNull(status.Qr);
        using var phone = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        using var login = await SendAsync(phone, HttpMethod.Post, "/api/login",
            namesLoopback ? $"127.0.0.1:{port}" : "desk.example:8443", content: JsonContent.Create(new { token = fixture.Plugin.PairingToken }));
        Assert.AreEqual(HttpStatusCode.OK, login.StatusCode);
        StringAssert.Contains(login.Headers.GetValues("Set-Cookie").Single(), "; secure", "own HTTPS always requires a secure cookie, even without Origin");
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnreachableOwnAddress_SaysWhatMustBeInPlace(bool silent)
    {
        var proxy = new OwnProxy
        {
            Before = silent ? static ct => Task.Delay(Timeout.Infinite, ct) : static _ => throw new HttpRequestException("No route to host (desk.example:8443)"),
        };
        MobileStatus status = null!;
        var log = await LoggedAsync(async () =>
        {
            await using var fixture = OnHost(proxy: proxy);
            var port = FreePort.Next();
            await fixture.StartAsync(port, 4443);

            await ApplyAsync(fixture, port, "https://desk.example:8443");

            status = await StatusAsync(fixture);
            StringAssert.Contains(status.Provider.Detail, $"http://127.0.0.1:{port}");
            using var phone = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using var page = await SendAsync(phone, HttpMethod.Get, "/", "desk.example:8443");
            Assert.AreEqual(HttpStatusCode.MisdirectedRequest, page.StatusCode, "an address that is not served is let in no longer");
        });

        Assert.AreEqual((OwnAddressNetwork.ProviderId, "not-reached"), (status.Provider.Id, status.Provider.State), status.Provider.Detail);
        foreach (var said in new[] { "does not reach", "VPN", "certificate", "Host" }) StringAssert.Contains(status.Provider.Detail, said);
        Assert.AreEqual((null, null, null), (status.ConnectUrl, status.Address, status.Qr));
        foreach (var line in log) Assert.IsFalse(line.Contains("desk.example", StringComparison.OrdinalIgnoreCase), line);
    }

    [TestMethod]
    [DataRow("redirect")]
    [DataRow("foreign")]
    [DataRow("oversized")]
    public async Task OwnAddressWithRedirectOrForeignOrOversizedAnswer_IsNotReached(string kind)
    {
        var (port, sitePort) = (FreePort.Next(), FreePort.Next());
        using var site = new HttpListener();
        site.Prefixes.Add($"http://127.0.0.1:{sitePort}/");
        site.Start();
        var answering = AnswerAsync();
        await using var fixture = OnHost(proxy: new OwnProxy { OtherSite = sitePort });
        await fixture.StartAsync(port, 4443);

        await ApplyAsync(fixture, port, "https://desk.example:8443");

        var status = await StatusAsync(fixture);
        Assert.AreEqual("not-reached", status.Provider.State, status.Provider.Detail);
        Assert.AreEqual((null, null, null), (status.ConnectUrl, status.Address, status.Qr));
        Assert.AreEqual(kind != "oversized", await answering, "an answer without end is not read to its end");

        async Task<bool> AnswerAsync()
        {
            var response = (await site.GetContextAsync()).Response;
            try
            {
                if (kind == "redirect") response.Redirect($"http://127.0.0.1:{port}/api/reach");
                for (var sent = 0; sent < (kind == "oversized" ? 512 : 0); sent++) await response.OutputStream.WriteAsync(new byte[64 * 1024]);
                response.Close();
                return true;
            }
            catch (Exception exception) when (exception is HttpListenerException or IOException)
            {
                return false;
            }
        }
    }

    [TestMethod]
    public async Task OwnAddressWhoseProxyRewritesTheHost_IsNotReached()
    {
        var proxy = new OwnProxy { Host = static _ => "backend.internal" };
        await using var fixture = OnHost(proxy: proxy);
        var port = FreePort.Next();
        await fixture.StartAsync(port, 4443);

        await ApplyAsync(fixture, port, "https://desk.example:8443");

        CollectionAssert.AreEqual(new[] { ("https://desk.example:8443", HttpStatusCode.MisdirectedRequest) }, proxy.Answers.ToArray(), "the page refuses a host nobody named, as it would the phone");
        var status = await StatusAsync(fixture);
        Assert.AreEqual("not-reached", status.Provider.State, status.Provider.Detail);
        Assert.AreEqual((null, null, null), (status.ConnectUrl, status.Address, status.Qr));
    }

    [TestMethod]
    public async Task TryAgain_ServesOnceTheOwnAddressIsFixed()
    {
        var down = true;
        await using var fixture = OnHost(proxy: new OwnProxy { Before = _ => down ? throw new HttpRequestException("down") : Task.CompletedTask });
        var port = FreePort.Next();
        await fixture.StartAsync(port, 4443);
        await ApplyAsync(fixture, port, "https://desk.example:8443");
        Assert.AreEqual("not-reached", (await StatusAsync(fixture)).Provider.State);
        Assert.AreEqual("https://desk.example:8443", fixture.State.Read().OwnAddress, "the address is kept while it is fixed");

        down = false;
        var (tab, _) = await fixture.OpenAsync(MobilePlugin.CanvasId);
        var retried = await tab.InvokeAsync<MobileEmpty, MobileStatus>("mobile.retry", new MobileEmpty());

        Assert.AreEqual("serving", retried.Provider.State, retried.Provider.Detail);
        Assert.AreEqual($"https://desk.example:8443/#k={fixture.Plugin.PairingToken}", retried.ConnectUrl);
        Assert.IsNotNull(retried.Qr);
    }

    [TestMethod]
    public async Task OwnAddressThatIsRefused_IsNotKeptForAnotherNetwork()
    {
        await using var fixture = OnHost();
        var port = FreePort.Next();
        await fixture.StartAsync(port, 4443);
        var before = fixture.State.Read();
        var (page, _) = await fixture.OpenAsync(MobilePlugin.SettingsCanvasId);

        var answer = await page.InvokeAsync<MobileSettingsChange, MobileSettingsView>("mobile.settings.set",
            new MobileSettingsChange(MobilePlugin.DefaultProvider, port, 4444) { OwnAddress = "https://user:password@desk.example" });

        Assert.AreEqual(OwnAddressNetwork.Invalid, answer.Error);
        Assert.AreEqual(before, fixture.State.Read(), "nothing of a refused change is written");
    }

    [TestMethod]
    public async Task OwnAddressWithAPasswordSentWithTailscale_IsRefusedAndNotWritten()
    {
        await using var fixture = new Fixture(new FakeTailscaleCli(installed: false));
        var port = FreePort.Next();
        await fixture.StartAsync(port, 4443);
        var saved = fixture.State.Read();
        var (settings, _) = await fixture.OpenAsync(MobilePlugin.SettingsCanvasId);

        var refused = await settings.InvokeAsync<MobileSettingsChange, MobileSettingsView>("mobile.settings.set",
            new MobileSettingsChange(MobilePlugin.DefaultProvider, port, 4444) { OwnAddress = "https://user:password@desk.example" });

        Assert.AreEqual(OwnAddressNetwork.Invalid, refused.Error);
        Assert.AreEqual(saved, fixture.State.Read(), "nothing of a refused change is written");
    }

    [TestMethod]
    public async Task OwnAddress_IsNotOfferedOnANode()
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

    private static Fixture OnHost(PluginFrontends frontend = PluginFrontends.Desktop, OwnProxy? proxy = null)
    {
        MobilePlugin plugin = null!;
        plugin = new MobilePlugin { OwnAddressHandler = () => new ProxiedHandler(proxy ?? new OwnProxy(), () => plugin.ListeningPort) };
        return new(new FakeTailscaleCli(installed: false), plugin: plugin) { Frontend = frontend };
    }

    private sealed class OwnProxy
    {
        internal Func<int?, string>? Host { get; init; }

        internal Func<CancellationToken, Task>? Before { get; init; }

        internal int? OtherSite { get; init; }

        internal ConcurrentQueue<(string Address, HttpStatusCode Status)> Answers { get; } = new();
    }

    private sealed class ProxiedHandler(OwnProxy proxy, Func<int?> port) : DelegatingHandler(OwnAddressNetwork.CreateHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var asked = request.RequestUri!;
            if (proxy.Before is { } before) await before(cancellationToken);
            if (proxy.OtherSite is null) request.Headers.Host = proxy.Host?.Invoke(port()) ?? asked.Authority;
            request.RequestUri = new Uri($"http://127.0.0.1:{proxy.OtherSite ?? port()}{asked.PathAndQuery}");
            var answer = await base.SendAsync(request, cancellationToken);
            proxy.Answers.Enqueue((asked.GetLeftPart(UriPartial.Authority), answer.StatusCode));
            return answer;
        }
    }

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
