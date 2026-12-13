using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using CodeAlta.Artifacts;

namespace CodeAlta.Tests.Artifacts;

/// <summary>The web apps of elsewhere shown to the browsers of this computer, each on a port of the loopback of its own.</summary>
[TestClass]
public sealed class WebPreviewServerTests
{
    public TestContext TestContext { get; set; } = null!;

    private static HttpClient Browser() => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false });

    private static int FreePort()
    {
        using var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        return ((IPEndPoint)free.LocalEndpoint).Port;
    }

    [TestMethod]
    public async Task ABrowser_AsksTheApp_AtTheAddressOfTheApp_WithEveryMethodItsHeadersAndItsBody()
    {
        var token = TestContext.CancellationToken;
        var port = FreePort();
        var seen = new ConcurrentQueue<(string Method, string Target, Dictionary<string, string> Headers, string Body)>();
        await using var server = new WebPreviewServer();
        var address = server.Show("machine/preview", new Uri($"http://localhost:{port}"), "/start?tab=1", async (request, cancellation) =>
        {
            var body = request.Body is null ? "" : await new StreamReader(request.Body).ReadToEndAsync(cancellation);
            seen.Enqueue((request.Method, request.Target, request.Headers.ToDictionary(static header => header.Key, static header => header.Value, StringComparer.OrdinalIgnoreCase), body));
            return new WebPreviewAnswer(request.Method == "PUT" ? 201 : 200,
            [
                new("Content-Type", "text/html; charset=utf-8"), new("X-App", "yes"), new("Set-Cookie", "a=1; Path=/"),
                new("Set-Cookie", "b=2; Max-Age=3600; Path=/"), new("Connection", "close"), new("Transfer-Encoding", "chunked"),
            ], new MemoryStream(Encoding.UTF8.GetBytes("<h1>App</h1>")));
        });
        // The port of the app is free here: the address is the one the app has where it runs.
        Assert.AreEqual($"http://localhost:{port}/start?tab=1", address.AbsoluteUri);
        using var browser = Browser();

        using (var request = new HttpRequestMessage(HttpMethod.Get, address))
        {
            request.Headers.TryAddWithoutValidation("X-Test", "hello");
            request.Headers.TryAddWithoutValidation("Cookie", "k=v");
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer local");
            request.Headers.TryAddWithoutValidation("Origin", $"http://localhost:{port}");
            using var answer = await browser.SendAsync(request, token);
            Assert.AreEqual((HttpStatusCode.OK, "<h1>App</h1>", "text/html; charset=utf-8"),
                (answer.StatusCode, await answer.Content.ReadAsStringAsync(token), answer.Content.Headers.ContentType?.ToString()));
            CollectionAssert.AreEqual(new[] { "yes" }, answer.Headers.GetValues("X-App").ToArray());
            Assert.IsFalse(answer.Headers.Contains("Set-Cookie"));
        }

        Assert.IsTrue(seen.TryDequeue(out var first));
        Assert.AreEqual(("GET", "/start?tab=1", "hello", $"http://localhost:{port}"), (first.Method, first.Target, first.Headers["X-Test"], first.Headers["Origin"]));
        // The headers of the connection of the browser are not the app's to know; the one who asks the app names its host.
        foreach (var name in new[] { "Host", "Connection", "Transfer-Encoding", "Content-Length", "Cookie", "Authorization" }) Assert.IsFalse(first.Headers.ContainsKey(name), name);

        using (var put = await browser.PutAsync(new Uri(address, "/api/items/7?x=%20y"), new StringContent("{\"name\":\"seven\"}", Encoding.UTF8, "application/json"), token))
        {
            Assert.AreEqual(HttpStatusCode.Created, put.StatusCode);
        }

        Assert.IsTrue(seen.TryDequeue(out var second));
        Assert.IsFalse(second.Headers.ContainsKey("Cookie"));
        Assert.AreEqual(("PUT", "/api/items/7?x=%20y", "{\"name\":\"seven\"}", "application/json; charset=utf-8"), (second.Method, second.Target, second.Body, second.Headers["Content-Type"]));

        // Shown again, it is at the same address; by its other name of the loopback it is the same app.
        Assert.AreEqual(address, server.Show("machine/preview", new Uri($"http://localhost:{port}"), "/start?tab=1", (_, _) => Task.FromResult(WebPreviewAnswer.Of(200, "again"))));
        Assert.AreEqual("again", await browser.GetStringAsync($"http://127.0.0.1:{port}/", token));
    }

    [TestMethod]
    public async Task OnAnotherPort_TheOriginOfTheApp_IsRewrittenWhereAHeaderNamesIt()
    {
        var token = TestContext.CancellationToken;
        // The port of the app is taken on this computer.
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        var remote = ((IPEndPoint)taken.LocalEndpoint).Port;
        Dictionary<string, string>? asked = null;
        await using var server = new WebPreviewServer();
        var address = server.Show("machine/preview", new Uri($"https://[::1]:{remote}"), "/", (request, _) =>
        {
            asked = request.Headers.ToDictionary(static header => header.Key, static header => header.Value, StringComparer.OrdinalIgnoreCase);
            return Task.FromResult(new WebPreviewAnswer(302,
            [
                new("Location", $"https://localhost:{remote}/next?x=1"), new("Access-Control-Allow-Origin", $"https://localhost:{remote}"), new("X-Elsewhere", "https://example.com/"),
            ], new MemoryStream()));
        });
        Assert.AreNotEqual(remote, address.Port);
        Assert.AreEqual(("http", "localhost", "/"), (address.Scheme, address.Host, address.PathAndQuery));
        var here = address.GetLeftPart(UriPartial.Authority);

        using var browser = Browser();
        using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new StringContent("x") };
        request.Headers.TryAddWithoutValidation("Origin", here);
        request.Headers.TryAddWithoutValidation("Referer", here + "/page?y=2");
        using var answer = await browser.SendAsync(request, token);
        Assert.AreEqual((HttpStatusCode.Redirect, here + "/next?x=1", here), (answer.StatusCode, answer.Headers.GetValues("Location").Single(), answer.Headers.GetValues("Access-Control-Allow-Origin").Single()));
        Assert.AreEqual("https://example.com/", answer.Headers.GetValues("X-Elsewhere").Single());
        Assert.AreEqual(($"https://[::1]:{remote}", $"https://[::1]:{remote}/page?y=2"), (asked!["Origin"], asked["Referer"]));

        // The origin of the app by any name of the loopback, also where an address begins at its host: an address that keeps the
        // port of the app would reach whatever has that port on this computer.
        const string Here = "http://localhost:9";
        Assert.AreEqual("http://localhost:9/next?x=1#top", WebPreviewServer.Move("http://localhost:5173/next?x=1#top", "http", 5173, Here));
        Assert.AreEqual("http://localhost:9", WebPreviewServer.Move("http://localhost:5173", "http", 5173, Here));
        Assert.AreEqual("http://localhost:9/callback?token=1", WebPreviewServer.Move("//localhost:5173/callback?token=1", "http", 5173, Here));
        Assert.AreEqual("http://localhost:9/next", WebPreviewServer.Move("http://127.0.0.1:5173/next", "http", 5173, Here));
        Assert.AreEqual("http://localhost:9/next", WebPreviewServer.Move("http://[::1]:5173/next", "http", 5173, Here));
        Assert.AreEqual("http://localhost:9/?x=1", WebPreviewServer.Move("http://LOCALHOST:5173?x=1", "http", 5173, Here));
        // Nothing else: another port, another scheme, another host that starts like it, a path, what is no address.
        foreach (var kept in new[] { "http://localhost:51730/next", "https://localhost:5173/next", "http://localhost:5173.example.com/", "http://example.com:5173/", "/next", "next?x=1", "*", "", "//example.com:5173/x", "http://user@localhost:5173/" })
            Assert.AreEqual(kept, WebPreviewServer.Move(kept, "http", 5173, Here), kept);
    }

    [TestMethod]
    public async Task APageOfASite_AndAWebSocket_AreRefused_BeforeTheAppIsAsked()
    {
        var token = TestContext.CancellationToken;
        var calls = 0;
        await using var server = new WebPreviewServer();
        var address = server.Show("machine/preview", new Uri($"http://127.0.0.1:{FreePort()}"), "/", (_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(WebPreviewAnswer.Of(200, "ok"));
        });
        Assert.AreEqual("127.0.0.1", address.Host);
        using var browser = Browser();

        foreach (var (name, value) in new[] { ("Sec-Fetch-Site", "cross-site"), ("Origin", "https://example.com"), ("Origin", "http://192.168.1.20:5173") })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new StringContent("x") };
            request.Headers.TryAddWithoutValidation(name, value);
            using var refused = await browser.SendAsync(request, token);
            Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode, $"{name}: {value}");
        }

        using (var socket = new HttpRequestMessage(HttpMethod.Get, address))
        {
            socket.Headers.Connection.Add("Upgrade");
            socket.Headers.Upgrade.Add(new ProductHeaderValue("websocket"));
            socket.Headers.TryAddWithoutValidation("Sec-WebSocket-Key", "dGhlIHNhbXBsZSBub25jZQ==");
            socket.Headers.TryAddWithoutValidation("Sec-WebSocket-Version", "13");
            using var refused = await browser.SendAsync(socket, token);
            Assert.AreEqual(HttpStatusCode.NotImplemented, refused.StatusCode);
        }

        // A page of a site that reaches the port under a name of its own is refused too, whatever its other headers say.
        // Use a separate client so the synthetic Host override does not share the loopback keep-alive pool: on Linux,
        // managed HttpListener rejects an unmatched Host with 400 and can emit an empty 200 if that socket is reused.
        using (var renamedBrowser = Browser())
        using (var renamed = new HttpRequestMessage(HttpMethod.Get, address))
        {
            renamed.Headers.Host = $"evil.example:{address.Port}";
            using var refused = await renamedBrowser.SendAsync(renamed, token);
            Assert.AreNotEqual(HttpStatusCode.OK, refused.StatusCode);
        }

        Assert.AreEqual(0, calls);

        // This computer asks: a page of the loopback (the app itself, or another one beside it), or a program with no Origin header.
        foreach (var (name, value) in new[] { ("Origin", address.GetLeftPart(UriPartial.Authority)), ("Origin", "http://localhost:3000"), ("Sec-Fetch-Site", "same-origin"), ("Sec-Fetch-Site", "none") })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.TryAddWithoutValidation(name, value);
            using var allowed = await browser.SendAsync(request, token);
            Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode, $"{name}: {value}");
            Assert.AreEqual("ok", await allowed.Content.ReadAsStringAsync(token), $"{name}: {value}");
        }

        Assert.AreEqual(4, calls);
        Assert.IsFalse(WebPreviewServer.IsFromASite(null));
        Assert.IsTrue(WebPreviewServer.IsFromASite("null"), "An opaque origin is not a trusted loopback origin.");
        Assert.IsTrue(WebPreviewServer.IsFromASite("not an origin"));
    }

    [TestMethod]
    public async Task AnAnswerThatStreams_ReachesTheBrowserAsItComes_AndTheOldestAppStopsForANinth()
    {
        var token = TestContext.CancellationToken;
        var pipe = new Pipe();
        await using var server = new WebPreviewServer();
        var address = server.Show("machine/stream", new Uri($"http://localhost:{FreePort()}"), "/events",
            (request, _) => Task.FromResult(request.Target == "/events"
                ? new WebPreviewAnswer(200, [new("Content-Type", "text/event-stream")], pipe.Reader.AsStream())
                : WebPreviewAnswer.Of(200, "ok")));
        using var browser = Browser();
        // The headers of an answer reach the browser with the first part of its body.
        var asked = browser.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token);
        await pipe.Writer.WriteAsync("one\n"u8.ToArray(), token);
        using (var answer = await asked.WithinAsync(TestTime.Seconds(20)))
        {
            Assert.AreEqual("text/event-stream", answer.Content.Headers.ContentType?.ToString());
            using var reader = new StreamReader(await answer.Content.ReadAsStreamAsync(token));
            Assert.AreEqual("one", await reader.ReadLineAsync(token).AsTask().WithinAsync(TestTime.Seconds(20)));
            await pipe.Writer.WriteAsync("two\n"u8.ToArray(), token);
            Assert.AreEqual("two", await reader.ReadLineAsync(token).AsTask().WithinAsync(TestTime.Seconds(20)));
            await pipe.Writer.CompleteAsync();
            Assert.IsNull(await reader.ReadLineAsync(token).AsTask().WithinAsync(TestTime.Seconds(20)));
        }

        // What the Connection header of the browser names is of its connection, and an app that stays quiet too long is not
        // waited for: the browser is told, and the request is stopped at the app.
        var silent = new Pipe();
        IReadOnlyList<KeyValuePair<string, string>>? asked2 = null;
        var quietAddress = server.Show("machine/quiet", new Uri($"http://localhost:{FreePort()}"), "/", (request, _) =>
        {
            asked2 = request.Headers;
            return Task.FromResult(new WebPreviewAnswer(200, [], silent.Reader.AsStream()));
        });
        server.QuietTime = TimeSpan.FromMilliseconds(400); // not a limit
        using (var hop = new HttpRequestMessage(HttpMethod.Get, quietAddress))
        {
            hop.Headers.Connection.Add("X-Hop");
            hop.Headers.TryAddWithoutValidation("X-Hop", "of the connection");
            hop.Headers.TryAddWithoutValidation("X-Kept", "yes");
            var pending = browser.SendAsync(hop, HttpCompletionOption.ResponseHeadersRead, token);
            await silent.Writer.WriteAsync("first\n"u8.ToArray(), token);
            using var quietAnswer = await pending.WithinAsync(TestTime.Seconds(20));
            await using var stream = await quietAnswer.Content.ReadAsStreamAsync(token);
            // The answer ends for the browser: cut short where the listener can cut it, else as its last part.
            try
            {
                var buffer = new byte[64];
                while (await stream.ReadAsync(buffer, token).AsTask().WithinAsync(TestTime.Seconds(20)) > 0) { }
            }
            catch (IOException)
            {
            }
        }

        var given = asked2 ?? [];
        Assert.IsTrue(given.Any(static header => header.Key == "X-Kept") && !given.Any(static header => header.Key.Equals("X-Hop", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue((await silent.Writer.FlushAsync(token).AsTask().WithinAsync(TestTime.Seconds(20))).IsCompleted, "the app is told that nobody reads its answer");
        server.QuietTime = TimeSpan.FromMinutes(2); // not a limit

        // The apps shown at once are bounded: the one shown longest ago stops for a new one.
        for (var index = 2; index < WebPreviewServer.Maximum; index++)
            server.Show($"machine/{index}", new Uri($"http://localhost:{FreePort()}"), "/", (_, _) => Task.FromResult(WebPreviewAnswer.Of(200, "ok")));
        Assert.AreEqual(HttpStatusCode.OK, (await browser.GetAsync(new Uri(address, "/again"), token)).StatusCode);
        server.Show("machine/ninth", new Uri($"http://localhost:{FreePort()}"), "/", (_, _) => Task.FromResult(WebPreviewAnswer.Of(200, "ok")));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => browser.GetAsync(new Uri(address, "/gone"), token));

        // What is no web app of the loopback is not shown.
        foreach (var origin in new[] { "http://example.com:5173", "ftp://localhost:21", "http://192.168.1.20:5173" })
            Assert.ThrowsExactly<ArgumentException>(() => server.Show("machine/x", new Uri(origin), "/", (_, _) => Task.FromResult(WebPreviewAnswer.Of(200, "ok"))), origin);
        Assert.ThrowsExactly<ArgumentException>(() => server.Show("machine/x", new Uri("http://localhost:5173"), "start", (_, _) => Task.FromResult(WebPreviewAnswer.Of(200, "ok"))));
    }
}
