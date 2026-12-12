using System.Net;
using System.Security.Cryptography;
using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Fleet.Client;
using CodeAlta.Fleet.Identity;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Node.Tests;

/// <summary>
/// The web apps of the sessions of a node over its API: a device with Preview asks the server a session showed as its
/// browser does, with every method, its headers and bodies that stream both ways, and reaches nothing else of the machine.
/// </summary>
[TestClass]
public sealed class FleetNodeWebPreviewsTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ADeviceWithPreview_AsksTheWebAppASessionShowed_AsItsBrowserDoes()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await NodeFixture.StartAsync(token);
        var machine = await fixture.PairViewerAsync(token);
        await using var client = await FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, token);
        await File.WriteAllTextAsync(fixture.Node.Host.CatalogOptions.ConfigPath, "[sandbox]\nall_sessions = \"off\"\n", token);
        var created = await client.CreateSessionAsync(new FleetCreateSessionParams(Title: "Runs a web app"), "create-web-preview", token);
        await using var app = TestWebApp.Start();
        // The server of this test is of no job: the test says what the system would, and the commands test the real answer.
        var served = true;
        fixture.Fleet.Service.WebVisibilityInterval = TimeSpan.FromMilliseconds(100); // not a limit
        var (refusingPort, refusing) = RefusingServer(token);
        fixture.Fleet.Service.WebAppServedBy = (session, host, port, _)
            => Task.FromResult(served && session == created.SessionId && host == "127.0.0.1" ? (port == app.Port ? "job-1" : port == refusingPort ? "job-2" : null) : null);
        var preview = fixture.Node.Host.Previews.ShowWebApp(created.SessionId, new SessionWebApp("http", "127.0.0.1", app.Port, "/start?tab=1", "job-1"), $"127.0.0.1:{app.Port}/start?tab=1");

        var listed = (await client.ListPreviewsAsync(created.SessionId, token)).Previews.Single();
        Assert.AreEqual((preview.Id, "web", "/start?tab=1", $"http://127.0.0.1:{app.Port}"), (listed.Id, listed.Kind, listed.Entry, listed.Origin));

        // A request with a method, a query, headers and a body of several parts: the app gets them as the browser sent them,
        // but for the headers of a connection and the host, which is the one of the app.
        var payload = RandomNumberGenerator.GetBytes(300_000);
        FleetPreviewHeader[] sent =
        [
            new("X-Test", "hello"), new("Content-Type", "application/json"), new("Cookie", "k=v"), new("Accept-Encoding", "gzip"), new("Content-Length", "300000"),
            new("Host", "evil.example"), new("Connection", "close, X-Hop"), new("X-Hop", "of the connection"), new("Transfer-Encoding", "chunked"),
        ];
        using (var answer = await client.SendWebPreviewRequestAsync(preview.Id, "PUT", "/echo?x=1&y=%20z", sent, new MemoryStream(payload), token))
        {
            Assert.AreEqual(201, answer.Status);
            var text = await new StreamReader(answer.Body).ReadToEndAsync(token);
            StringAssert.Contains(text, "method=PUT;");
            StringAssert.Contains(text, "target=/echo?x=1&y=%20z;");
            StringAssert.Contains(text, $"host=127.0.0.1:{app.Port};");
            StringAssert.Contains(text, "x-test=hello;");
            StringAssert.Contains(text, "content-type=application/json;");
            StringAssert.Contains(text, "cookie=k=v;");
            StringAssert.Contains(text, "accept-encoding=gzip;");
            StringAssert.Contains(text, $"length=300000;sha={Convert.ToHexStringLower(SHA256.HashData(payload))};");
            // The length the browser told is the one the app is told, and what a Connection header names stays behind.
            StringAssert.Contains(text, "content-length=300000;x-hop=;");
            // The headers of the answer come back, each value by itself, without those of the connection.
            CollectionAssert.AreEqual(new[] { "yes" }, Values(answer, "X-App"));
            CollectionAssert.AreEqual(new[] { "a=1; Path=/", "b=2; Expires=Wed, 09 Jun 2027 10:18:14 GMT; Path=/" }, Values(answer, "Set-Cookie"));
            Assert.IsEmpty(Values(answer, "Transfer-Encoding"));
            Assert.IsEmpty(Values(answer, "Connection"));
        }

        // A body longer than what waits here goes in parts, once the app said it takes it; one of a length that is not told too.
        var long1 = RandomNumberGenerator.GetBytes(3_000_000);
        foreach (var told in new[] { true, false })
        {
            FleetPreviewHeader[] headers = told ? [new("Content-Length", "3000000")] : [];
            using var answer = await client.SendWebPreviewRequestAsync(preview.Id, "POST", "/echo", headers, new MemoryStream(long1), token);
            StringAssert.Contains(await new StreamReader(answer.Body).ReadToEndAsync(token), $"length=3000000;sha={Convert.ToHexStringLower(SHA256.HashData(long1))};");
        }

        // An app that refuses a request at once is heard at once: a long body is sent once the app said it takes it, so its
        // answer does not wait behind a body it does not read.
        var strict = fixture.Node.Host.Previews.ShowWebApp(created.SessionId, new SessionWebApp("http", "127.0.0.1", refusingPort, "/", "job-2"), $"127.0.0.1:{refusingPort}");
        using (var refusedBody = await client.SendWebPreviewRequestAsync(strict.Id, "POST", "/upload", [new("Content-Length", "3000000")], new MemoryStream(long1), token)
                   .WithinAsync(TestTime.Seconds(20)))
        {
            Assert.AreEqual(413, refusedBody.Status);
        }

        var asked = await refusing.WithinAsync(TestTime.Seconds(20));
        StringAssert.Contains(asked, "POST /upload HTTP/1.1");
        StringAssert.Contains(asked, "Expect: 100-continue");
        StringAssert.Contains(asked, "Content-Length: 3000000");

        // A large answer comes whole, in its order, with its length.
        using (var large = await client.SendWebPreviewRequestAsync(preview.Id, "GET", "/big", [], null, token))
        {
            Assert.AreEqual((200, "3000000"), (large.Status, Values(large, "Content-Length").Single()));
            using var read = new MemoryStream();
            await large.Body.CopyToAsync(read, token);
            CollectionAssert.AreEqual(app.Big, read.ToArray());
        }

        using (var head = await client.SendWebPreviewRequestAsync(preview.Id, "HEAD", "/big", [], null, token))
        {
            Assert.AreEqual((200, "3000000"), (head.Status, Values(head, "Content-Length").Single()));
            Assert.AreEqual(0, await head.Body.ReadAsync(new byte[16], token));
        }

        // A redirect is given to the browser, never followed from the machine.
        using (var redirect = await client.SendWebPreviewRequestAsync(preview.Id, "GET", "/redirect", [], null, token))
        {
            Assert.AreEqual((302, "http://example.com/elsewhere"), (redirect.Status, Values(redirect, "Location").Single()));
        }

        // An answer that streams comes as the app writes it: the first part is read while the app holds the second.
        using (var stream = await client.SendWebPreviewRequestAsync(preview.Id, "GET", "/stream", [], null, token))
        {
            var reader = new StreamReader(stream.Body);
            Assert.AreEqual("one", await reader.ReadLineAsync(token).AsTask().WithinAsync(TestTime.Seconds(20)));
            app.ReleaseStream();
            Assert.AreEqual("two", await reader.ReadLineAsync(token).AsTask().WithinAsync(TestTime.Seconds(20)));
            Assert.IsNull(await reader.ReadLineAsync(token).AsTask().WithinAsync(TestTime.Seconds(20)));
        }

        // An answer that is not read is not sent on: the app is held, and goes on once its reader does. Dropped before its end,
        // the request is stopped at the app.
        var endless = await client.SendWebPreviewRequestAsync(preview.Id, "GET", "/forever", [], null, token);
        var held = await app.WhenHeldAsync().WithinAsync(TestTime.Seconds(30));
        var buffer = new byte[64 * 1024];
        for (long taken = 0; taken < held;) taken += await endless.Body.ReadAsync(buffer, token);
        await app.WhenWrittenBeyondAsync(held).WithinAsync(TestTime.Seconds(30));
        endless.Dispose();
        await app.WhenForeverEndedAsync(1).WithinAsync(TestTime.Seconds(30));

        // A channel that closes ends its requests at the app, also one whose answer nobody reads any more.
        await using (var second = await FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, token))
        {
            _ = await second.SendWebPreviewRequestAsync(preview.Id, "GET", "/forever", [], null, token);
            await app.WhenForeverStartedAsync(2).WithinAsync(TestTime.Seconds(30));
        }

        await app.WhenForeverEndedAsync(2).WithinAsync(TestTime.Seconds(30));

        // What is no request of a browser to an app is refused before the app is asked.
        foreach (var (method, target) in new[] { ("TRACE", "/echo"), ("CONNECT", "/echo") })
        {
            var refusedMethod = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendWebPreviewRequestAsync(preview.Id, method, target, [], null, token));
            Assert.AreEqual(FleetErrorCodes.Forbidden, refusedMethod.Error.Code, method);
        }

        foreach (var target in new[] { "echo", "http://example.com/", "/echo#part", "/ec ho", "/echo\r\nX: y", "" })
        {
            var invalid = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendWebPreviewRequestAsync(preview.Id, "GET", target, [], null, token));
            Assert.AreEqual(FleetErrorCodes.InvalidParams, invalid.Error.Code, target);
        }

        foreach (var header in new FleetPreviewHeader[] { new("X-Bad", "a\r\nInjected: yes"), new("Bad Name", "a"), new("", "a") })
        {
            var invalid = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendWebPreviewRequestAsync(preview.Id, "GET", "/echo", [header], null, token));
            Assert.AreEqual(FleetErrorCodes.InvalidParams, invalid.Error.Code, header.Name);
        }

        Assert.AreEqual(0, app.Requests("TRACE") + app.Requests("CONNECT"));

        // No other preview, and no file of a folder through a web app; a web app has no files of a folder either.
        var unknown = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendWebPreviewRequestAsync(new string('0', 32), "GET", "/echo", [], null, token));
        Assert.AreEqual(FleetPreviewMethods.NotFound, unknown.Error.Code);
        var noFiles = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendPreviewRequestAsync(preview.Id, false, "index.html", "/a/0123456789abcdef0123456789abcdef/", null, token));
        Assert.AreEqual(FleetPreviewMethods.NotFound, noFiles.Error.Code);

        // A device the owner took Preview from asks nothing, and an answer it was reading ends: it would not be given again.
        app.HoldStream();
        var watched = await client.SendWebPreviewRequestAsync(preview.Id, "GET", "/stream", [], null, token);
        var line = new StreamReader(watched.Body);
        Assert.AreEqual("one", await line.ReadLineAsync(token).AsTask().WithinAsync(TestTime.Seconds(20)));
        fixture.Fleet.Service.TrustedDevices.SetPermissions(fixture.ViewerIdentity.DeviceId, DevicePermissions.View | DevicePermissions.Drive | DevicePermissions.Start);
        var hidden = await Assert.ThrowsExactlyAsync<IOException>(() => line.ReadLineAsync(token).AsTask().WithinAsync(TestTime.Seconds(20)));
        StringAssert.Contains(hidden.Message, "may not see");
        var forbidden = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendWebPreviewRequestAsync(preview.Id, "GET", "/echo", [], null, token));
        Assert.AreEqual(FleetErrorCodes.Forbidden, forbidden.Error.Code);
        fixture.Fleet.Service.TrustedDevices.SetPermissions(fixture.ViewerIdentity.DeviceId, DevicePermissions.View | DevicePermissions.Preview);
        app.ReleaseStream();

        // Another program took the port of the app: a connection made to it is not kept, whatever listens there now, and
        // nothing of the connections made before reaches it.
        await app.RestartAsync();
        var before = app.Requests("GET");
        served = false;
        var takenOver = await Assert.ThrowsExactlyAsync<IOException>(() => client.SendWebPreviewRequestAsync(preview.Id, "GET", "/echo", [], null, token));
        StringAssert.Contains(takenOver.Message, "No background job");
        Assert.AreEqual(before, app.Requests("GET"));
        // The job of the session serves it again.
        served = true;
        using (var again = await client.SendWebPreviewRequestAsync(preview.Id, "GET", "/echo", [], null, token)) Assert.AreEqual(201, again.Status);

        // A server that does not answer is said so, and nothing waits forever.
        await app.DisposeAsync();
        var down = await Assert.ThrowsExactlyAsync<IOException>(() => client.SendWebPreviewRequestAsync(preview.Id, "GET", "/echo", [], null, token));
        StringAssert.Contains(down.Message, "did not answer");
    }

    // A server that refuses a request as soon as it has read its head: it reads nothing of the body, and invites none.
    private static (int Port, Task<string> Head) RefusingServer(CancellationToken token)
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return (port, Task.Run(async () =>
        {
            using (listener)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                var stream = client.GetStream();
                var buffer = new byte[8192];
                var head = new StringBuilder();
                while (!head.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var read = await stream.ReadAsync(buffer, token);
                    if (read == 0) break;
                    head.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                await stream.WriteAsync("HTTP/1.1 413 Payload Too Large\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
                return head.ToString();
            }
        }, token));
    }

    private static string[] Values(FleetWebPreviewAnswer answer, string name)
        => [.. answer.Headers.Where(header => header.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(static header => header.Value)];

    // A web app on the loopback of this computer, as a session would run one.
    private sealed class TestWebApp : IAsyncDisposable
    {
        private HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private TaskCompletionSource _stream = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _requests = new();
        private long _written;
        private int _foreverStarted;
        private int _foreverEnded;
        private Task _loop = Task.CompletedTask;

        public int Port { get; private init; }

        public byte[] Big { get; } = RandomNumberGenerator.GetBytes(3_000_000);

        public async Task WhenForeverStartedAsync(int count)
        {
            while (Volatile.Read(ref _foreverStarted) < count) await Task.Delay(50);
        }

        public async Task WhenForeverEndedAsync(int count)
        {
            while (Volatile.Read(ref _foreverEnded) < count) await Task.Delay(50);
        }

        // The stream of the next request waits again before its second part.
        public void HoldStream() => _stream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Another listener on the same port: the connections made to the first one end.
        public async Task RestartAsync()
        {
            _listener.Stop();
            _listener.Close();
            await _loop;
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _loop = Task.Run(AcceptAsync);
        }

        public static TestWebApp Start()
        {
            for (var attempt = 0; ; attempt++)
            {
                int port;
                using (var free = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
                {
                    free.Start();
                    port = ((IPEndPoint)free.LocalEndpoint).Port;
                }

                var app = new TestWebApp { Port = port };
                app._listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                try
                {
                    app._listener.Start();
                }
                catch (HttpListenerException) when (attempt < 5)
                {
                    continue;
                }

                app._loop = Task.Run(app.AcceptAsync);
                return app;
            }
        }

        public int Requests(string method) => _requests.GetValueOrDefault(method);

        public void ReleaseStream() => _stream.TrySetResult();

        // How much the endless answer wrote once it is held: nothing more is taken from it for a while.
        public async Task<long> WhenHeldAsync()
        {
            var last = -1L;
            while (true)
            {
                await Task.Delay(400);
                var now = Interlocked.Read(ref _written);
                if (now > 0 && now == last) return now;
                last = now;
            }
        }

        public async Task WhenWrittenBeyondAsync(long amount)
        {
            while (Interlocked.Read(ref _written) <= amount) await Task.Delay(50);
        }

        private async Task AcceptAsync()
        {
            var listener = _listener;
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
                _ = Task.Run(() => AnswerAsync(context));
            }
        }

        private async Task AnswerAsync(HttpListenerContext context)
        {
            var request = context.Request;
            var response = context.Response;
            _requests.AddOrUpdate(request.HttpMethod, 1, static (_, count) => count + 1);
            try
            {
                switch (request.Url!.AbsolutePath)
                {
                    case "/echo":
                    {
                        using var body = new MemoryStream();
                        await request.InputStream.CopyToAsync(body);
                        var text = $"method={request.HttpMethod};target={request.RawUrl};host={request.Headers["Host"]};x-test={request.Headers["X-Test"]};"
                            + $"content-type={request.ContentType};cookie={request.Headers["Cookie"]};accept-encoding={request.Headers["Accept-Encoding"]};"
                            + $"connection={request.Headers["Connection"]};length={body.Length};sha={Convert.ToHexStringLower(SHA256.HashData(body.ToArray()))};"
                            + $"content-length={request.Headers["Content-Length"]};x-hop={request.Headers["X-Hop"]};";
                        response.StatusCode = 201;
                        response.Headers.Add("X-App", "yes");
                        response.Headers.Add("Set-Cookie", "a=1; Path=/");
                        response.Headers.Add("Set-Cookie", "b=2; Expires=Wed, 09 Jun 2027 10:18:14 GMT; Path=/");
                        var bytes = Encoding.UTF8.GetBytes(text);
                        response.ContentLength64 = bytes.Length;
                        await response.OutputStream.WriteAsync(bytes);
                        break;
                    }
                    case "/big":
                        response.ContentLength64 = Big.Length;
                        if (request.HttpMethod != "HEAD") await response.OutputStream.WriteAsync(Big);
                        break;
                    case "/redirect":
                        response.StatusCode = 302;
                        response.Headers.Add("Location", "http://example.com/elsewhere");
                        break;
                    case "/stream":
                        response.SendChunked = true;
                        var held = _stream;
                        await response.OutputStream.WriteAsync("one\n"u8.ToArray());
                        await response.OutputStream.FlushAsync();
                        await held.Task;
                        await response.OutputStream.WriteAsync("two\n"u8.ToArray());
                        break;
                    case "/forever":
                        response.SendChunked = true;
                        var block = new byte[64 * 1024];
                        Interlocked.Increment(ref _foreverStarted);
                        try
                        {
                            while (!_stop.IsCancellationRequested)
                            {
                                await response.OutputStream.WriteAsync(block, _stop.Token);
                                await response.OutputStream.FlushAsync(_stop.Token);
                                Interlocked.Add(ref _written, block.Length);
                            }
                        }
                        finally
                        {
                            Interlocked.Increment(ref _foreverEnded);
                        }

                        break;
                    default:
                        response.StatusCode = 404;
                        break;
                }

                response.Close();
            }
            catch (Exception exception) when (exception is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException)
            {
                // The one that asked went away.
                response.Abort();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_stop.IsCancellationRequested) return;
            _stop.Cancel();
            _stream.TrySetResult();
            try { _listener.Stop(); }
            catch (ObjectDisposedException) { }
            _listener.Close();
            await _loop;
        }
    }
}
