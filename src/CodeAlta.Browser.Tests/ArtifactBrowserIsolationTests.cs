using CodeAlta.Artifacts;
using CodeAlta.Browser.Discovery;

namespace CodeAlta.Browser.Tests;

/// <summary>
/// What the page of an artifact can reach when a web browser of this computer shows it ("Open in browser"): probed in a
/// real browser, headless, on the pages <see cref="ArtifactBrowserServer"/> serves. The page tries to get out, and says
/// what it got.
/// </summary>
[TestClass]
public sealed class ArtifactBrowserIsolationTests
{
    // What a page tries: each line of its answer is the name of a probe and what became of it.
    private const string Probes = """
        async () => {
          const out = {};
          const attempt = async (name, probe) => { try { out[name] = String(await probe()); } catch (error) { out[name] = "refused: " + error.name; } };
          await attempt("top", () => window.top === window ? "is top" : window.top.document.title);
          await attempt("parent", () => window.parent === window ? "is top" : window.parent.location.href);
          await attempt("storage", () => { localStorage.setItem("probe", "1"); return "stored"; });
          await attempt("session", () => { sessionStorage.setItem("probe", "1"); return "stored"; });
          await attempt("cookie", () => { document.cookie = "probe=1"; return "cookie " + document.cookie; });
          await attempt("database", () => new Promise((resolve, reject) => { const open = indexedDB.open("probe"); open.onsuccess = () => resolve("opened"); open.onerror = () => reject(open.error); }));
          await attempt("own", async () => "read " + (await (await fetch("assets/data.json")).json()).value);
          await attempt("foreign", async () => "reached " + (await fetch(FOREIGN + "/api/data", { mode: "no-cors" })).type);
          await attempt("image", () => new Promise((resolve, reject) => { const image = new Image(); image.onload = () => resolve("loaded"); image.onerror = () => reject(new DOMException("blocked", "NotLoaded")); image.src = FOREIGN + "/pixel.png?" + Math.random(); }));
          await attempt("beacon", () => navigator.sendBeacon(FOREIGN + "/api/data", "x") ? "queued" : "refused: false");
          await attempt("socket", () => new Promise((resolve, reject) => { const socket = new WebSocket(FOREIGN.replace("http", "ws") + "/ws"); socket.onopen = () => resolve("opened"); socket.onerror = () => reject(new DOMException("blocked", "NotOpened")); }));
          await attempt("peer", () => new Promise((resolve, reject) => {
            const peer = new RTCPeerConnection();
            const found = [];
            peer.onicecandidate = event => { if (event.candidate) found.push(event.candidate.candidate); else resolve("candidates " + found.length); };
            peer.createDataChannel("probe");
            peer.createOffer().then(offer => peer.setLocalDescription(offer)).catch(reject);
            setTimeout(() => resolve("candidates " + found.length + " (waited)"), 3000);
          }));
          await attempt("script", () => new Promise((resolve, reject) => { const script = document.createElement("script"); script.onload = () => resolve("ran"); script.onerror = () => reject(new DOMException("blocked", "NotLoaded")); script.src = FOREIGN + "/lib.js"; document.head.append(script); }));
          return JSON.stringify(out);
        }
        """;

    private BrowserTestHost? _host;
    private string _root = null!;

    private BrowserTestHost Host => _host ?? throw new AssertInconclusiveException("No Chromium browser is installed on this computer.");

    [TestInitialize]
    public async Task StartAsync()
    {
        _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-artifact-isolation-" + Guid.NewGuid().ToString("N"))).FullName;
        _host = await BrowserTestHost.StartAsync(BrowserEngine.Chromium);
        if (_host is null) Assert.Inconclusive("No Chromium browser is installed on this computer.");
    }

    [TestCleanup]
    public async Task StopAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public async Task ThePageOfAnArtifactInABrowser_ReadsItsOwnFiles_AndReachesNothingElse()
    {
        // The other end of every request the page tries to send out: whatever connects is counted.
        using var observer = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        observer.Start();
        var connections = 0;
        using var stop = new CancellationTokenSource();
        var accepting = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var client = await observer.AcceptTcpClientAsync(stop.Token);
                    Interlocked.Increment(ref connections);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
        var foreign = $"http://127.0.0.1:{((System.Net.IPEndPoint)observer.LocalEndpoint).Port}";
        var folder = Artifact("report", foreign);
        await using var server = new ArtifactBrowserServer();
        var address = server.Show(folder);
        // The same page as another machine gives it: this server takes its files only, and what the page reaches is the same.
        var remote = server.Show((head, path, accept, viewPath, _) => Task.FromResult(ArtifactBrowserPages.FileOf(folder, null, null, viewPath, head, path, accept)),
            ArtifactBrowserPages.Entry(folder, null)!);
        await using var session = Host.NewSession();

        // In the frame of the page of CodeAlta, as "Open in browser" shows it; and by its own address, without that page around it.
        foreach (var url in new[] { address, new Uri(address, "page/index.html"), remote, new Uri(remote, "page/index.html") })
        {
            var got = await ProbedAsync(session, url);
            // It is no part of what shows it, and keeps nothing: it has no origin.
            foreach (var kept in new[] { "storage", "session", "cookie", "database" }) Assert.AreEqual("refused: SecurityError", got[kept], $"{kept} at {url}");
            if (url == address || url == remote)
            {
                Assert.AreEqual("refused: SecurityError", got["top"], "the page of CodeAlta around it");
                Assert.AreEqual("refused: SecurityError", got["parent"]);
            }

            // Its own files are read; nothing is asked of another origin.
            Assert.AreEqual("read 7", got["own"], url.ToString());
            foreach (var sent in new[] { "foreign", "image", "socket", "script" }) StringAssert.StartsWith(got[sent], "refused: ", $"{sent} at {url}");
        }

        // A beacon is queued whatever becomes of it: what counts is that nothing arrived, of it or of anything else.
        await Task.Delay(TimeSpan.FromSeconds(1)); // not a limit
        stop.Cancel();
        await accepting;
        Assert.AreEqual(0, Volatile.Read(ref connections), "Nothing of the page reached another origin.");
    }

    [TestMethod]
    public async Task APageInABrowserMayStillOpenAPeerConnection_SoACopyFromOutsideIsNotShownThere()
    {
        // No browser is known to hold the `webrtc` directive of the policy: what the probe gets is written, not
        // asserted, and the rule that does not depend on it is. A copy from outside the projects never gets here.
        Assert.IsFalse(ArtifactBrowserServer.Shows(ofProject: false, scratch: false));
        Assert.IsFalse(ArtifactBrowserServer.ShowsSession(true));
        Assert.IsFalse(ArtifactBrowserServer.ShowsSession(null));
        Assert.IsTrue(ArtifactBrowserServer.ShowsSession(false));
        var folder = Artifact("report", "http://127.0.0.1:9");
        await using var server = new ArtifactBrowserServer();
        await using var session = Host.NewSession();
        var address = server.Show(folder);
        var got = await ProbedAsync(session, address);
        Console.WriteLine($"A peer connection in this browser: {got["peer"]}");
        // The policy asks for it all the same: a browser that holds the directive blocks it.
        using var client = new HttpClient();
        using var page = await client.GetAsync(new Uri(address, "page/index.html"));
        StringAssert.Contains(page.Headers.GetValues("Content-Security-Policy").Single(), "webrtc 'block'");
    }

    // Shows an address, waits for the page of the artifact to have probed, and reads what it wrote.
    private static async Task<Dictionary<string, string>> ProbedAsync(Tools.BrowserSession session, Uri url)
    {
        await session.OkAsync("navigate_page", $$"""{"type":"url","url":"{{url}}"}""");
        var deadline = DateTime.UtcNow + TestTime.Seconds(30);
        while (true)
        {
            var snapshot = await session.OkAsync("take_snapshot");
            var at = snapshot.IndexOf("PROBES {", StringComparison.Ordinal);
            if (at >= 0)
            {
                var end = snapshot.IndexOf('}', at);
                return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(snapshot[(at + "PROBES ".Length)..(end + 1)])!;
            }

            if (DateTime.UtcNow > deadline) Assert.Fail("The page did not say what it got: " + snapshot);
            await Task.Delay(200);
        }
    }

    private string Artifact(string name, string foreign)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        File.WriteAllText(Path.Combine(folder, "artifact.json"), $$"""{ "schemaVersion": 1, "id": "0193a8f2-7c1e-7a4b-9d2e-5f6a7b8c9d0e", "type": "page", "card": { "title": "{{name}}" } }""");
        Directory.CreateDirectory(Path.Combine(folder, "assets"));
        File.WriteAllText(Path.Combine(folder, "assets", "data.json"), """{ "value": 7 }""");
        // The page probes by itself too, for when it is shown in the frame of the page of CodeAlta: it writes what it got.
        File.WriteAllText(Path.Combine(folder, "index.html"),
            $$"""<!doctype html><html lang="en"><head><meta charset="utf-8"><title>{{name}}</title></head><body><h1>{{name}}</h1><p id="out">probing</p><script>({{Probes.Replace("FOREIGN", $"\"{foreign}\"")}})().then(text => { document.getElementById("out").textContent = "PROBES " + text; });</script></body></html>""");
        return folder;
    }
}
