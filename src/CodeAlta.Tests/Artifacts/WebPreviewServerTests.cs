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
                new("Set-Cookie", "b=2; Expires=Wed, 09 Jun 2027 10:18:14 GMT; Path=/"), new("Connection", "close"), new("Transfer-Encoding", "chunked"),
            ], new MemoryStream(Encoding.UTF8.GetBytes("<h1>App</h1>")));
        });
        // The port of the app is free here: the address is the one the app has where it runs.
        Assert.AreEqual($"http://localhost:{port}/start?tab=1", address.AbsoluteUri);
        using var browser = Browser();

        using (var request = new HttpRequestMessage(HttpMethod.Get, address))
        {
            request.Headers.TryAddWithoutValidation("X-Test", "hello");
            request.Headers.TryAddWithoutValidation("Cookie", "k=v");
            request.Headers.TryAddWithoutValidation("Origin", $"http://localhost:{port}");
            using var answer = await browser.SendAsync(request, token);
            Assert.AreEqual((HttpStatusCode.OK, "<h1>App</h1>", "text/html; charset=utf-8"),
                (answer.StatusCode, await answer.Content.ReadAsStringAsync(token), answer.Content.Headers.ContentType?.ToString()));
            CollectionAssert.AreEqual(new[] { "yes" }, answer.Headers.GetValues("X-App").ToArray());
            // Each cookie by itself, the comma of a date kept.
            CollectionAssert.AreEqual(new[] { "a=1; Path=/", "b=2; Expires=Wed, 09 Jun 2027 10:18:14 GMT; Path=/" }, answer.Headers.GetValues("Set-Cookie").ToArray());
        }

        Assert.IsTrue(seen.TryDequeue(out var first));
        Assert.AreEqual(("GET", "/start?tab=1", "hello", "k=v", $"http://localhost:{port}"), (first.Method, first.Target, first.Headers["X-Test"], first.Headers["Cookie"], first.Headers["Origin"]));
        // The headers of the connection of the browser are not the app's to know; the one who asks the app names its host.
        foreach (var name in new[] { "Host", "Connection", "Transfer-Encoding", "Content-Length" }) Assert.IsFalse(first.Headers.ContainsKey(name), name);

        using (var put = await browser.PutAsync(new Uri(address, "/api/items/7?x=%20y"), new StringContent("{\"name\":\"seven\"}", Encoding.UTF8, "application/json"), token))
        {
            Assert.AreEqual(HttpStatusCode.Created, put.StatusCode);
        }

        Assert.IsTrue(seen.TryDequeue(out var second));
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
        var address = server.Show("machine/preview", new Uri($"https://localhost:{remote}"), "/", (request, _) =>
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
        Assert.AreEqual(($"https://localhost:{remote}", $"https://localhost:{remote}/page?y=2"), (asked!["Origin"], asked["Referer"]));

        // Only that origin, whole: not an address that starts like it.
        Assert.AreEqual("http://localhost:9/next", WebPreviewServer.Replace("http://localhost:5173/next", "http://localhost:5173", "http://localhost:9"));
        Assert.AreEqual("http://localhost:9", WebPreviewServer.Replace("http://localhost:5173", "http://localhost:5173", "http://localhost:9"));
        Assert.AreEqual("http://localhost:51730/next", WebPreviewServer.Replace("http://localhost:51730/next", "http://localhost:5173", "http://localhost:9"));
        Assert.AreEqual("http://localhost:5173.example.com/", WebPreviewServer.Replace("http://localhost:5173.example.com/", "http://localhost:5173", "http://localhost:9"));
        Assert.AreEqual("/next", WebPreviewServer.Replace("/next", "http://localhost:5173", "http://localhost:9"));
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

        Assert.AreEqual(0, calls);

        // This computer asks: a page of the loopback (the app itself, or another one beside it), a page without an origin, a program.
        foreach (var (name, value) in new[] { ("Origin", address.GetLeftPart(UriPartial.Authority)), ("Origin", "http://localhost:3000"), ("Origin", "null"), ("Sec-Fetch-Site", "same-origin"), ("Sec-Fetch-Site", "none") })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.TryAddWithoutValidation(name, value);
            using var allowed = await browser.SendAsync(request, token);
            Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode, $"{name}: {value}");
        }

        Assert.AreEqual(5, calls);
        Assert.IsFalse(WebPreviewServer.IsFromASite(null));
        Assert.IsTrue(WebPreviewServer.IsFromASite("not an origin"));
    }

    [TestMethod]
    public async Task AnAnswerThatStreams_ReachesTheBrowserAsItComes_AndTheOldestAppStopsForANinth()
    {
        var token = TestContext.CancellationToken;
        var pipe = new Pipe();
        await using var server = new WebPreviewServer();
        var address = server.Show("machine/stream", new Uri($"http://localhost:{FreePort()}"), "/events",
            (_, _) => Task.FromResult(new WebPreviewAnswer(200, [new("Content-Type", "text/event-stream")], pipe.Reader.AsStream())));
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

        // The apps shown at once are bounded: the one shown longest ago stops for a new one.
        for (var index = 1; index < WebPreviewServer.Maximum; index++)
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
