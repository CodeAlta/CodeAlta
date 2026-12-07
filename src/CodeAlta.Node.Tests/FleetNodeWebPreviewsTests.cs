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
        var created = await client.CreateSessionAsync(new FleetCreateSessionParams(Title: "Runs a web app"), "create-web-preview", token);
        await using var app = TestWebApp.Start();
        // The server of this test is of no job: the test says what the system would, and the commands test the real answer.
        var served = true;
        fixture.Fleet.Service.WebServedAge = TimeSpan.Zero; // not a limit
        fixture.Fleet.Service.WebAppServedBy = (session, host, port, _) => Task.FromResult(served && session == created.SessionId && host == "127.0.0.1" && port == app.Port);
        var preview = fixture.Node.Host.Previews.ShowWebApp(created.SessionId, new SessionWebApp("http", "127.0.0.1", app.Port, "/start?tab=1", "job-1"), $"127.0.0.1:{app.Port}/start?tab=1");

        var listed = (await client.ListPreviewsAsync(created.SessionId, token)).Previews.Single();
        Assert.AreEqual((preview.Id, "web", "/start?tab=1", $"http://127.0.0.1:{app.Port}"), (listed.Id, listed.Kind, listed.Entry, listed.Origin));

        // A request with a method, a query, headers and a body of several parts: the app gets them as the browser sent them,
        // but for the headers of a connection and the host, which is the one of the app.
        var payload = RandomNumberGenerator.GetBytes(300_000);
        FleetPreviewHeader[] sent =
        [
            new("X-Test", "hello"), new("Content-Type", "application/json"), new("Cookie", "k=v"), new("Accept-Encoding", "gzip"),
            new("Host", "evil.example"), new("Connection", "close"), new("Transfer-Encoding", "chunked"),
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
            // The headers of the answer come back, each value by itself, without those of the connection.
            CollectionAssert.AreEqual(new[] { "yes" }, Values(answer, "X-App"));
            CollectionAssert.AreEqual(new[] { "a=1; Path=/", "b=2; Expires=Wed, 09 Jun 2027 10:18:14 GMT; Path=/" }, Values(answer, "Set-Cookie"));
            Assert.IsEmpty(Values(answer, "Transfer-Encoding"));
            Assert.IsEmpty(Values(answer, "Connection"));
        }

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
        await app.ForeverEnded.WithinAsync(TestTime.Seconds(30));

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

        // A device the owner took Preview from asks nothing.
        fixture.Fleet.Service.TrustedDevices.SetPermissions(fixture.ViewerIdentity.DeviceId, DevicePermissions.View | DevicePermissions.Drive | DevicePermissions.Start);
        var forbidden = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendWebPreviewRequestAsync(preview.Id, "GET", "/echo", [], null, token));
        Assert.AreEqual(FleetErrorCodes.Forbidden, forbidden.Error.Code);
        fixture.Fleet.Service.TrustedDevices.SetPermissions(fixture.ViewerIdentity.DeviceId, DevicePermissions.View | DevicePermissions.Preview);

        // The job of the session no longer serves the port: whatever listens there now is not asked.
        var before = app.Requests("GET");
        served = false;
        var gone = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendWebPreviewRequestAsync(preview.Id, "GET", "/echo", [], null, token));
        Assert.AreEqual(FleetPreviewMethods.NotFound, gone.Error.Code);
        Assert.AreEqual(before, app.Requests("GET"));

        // A server that does not answer is said so, and nothing waits forever.
        served = true;
        await app.DisposeAsync();
        var down = await Assert.ThrowsExactlyAsync<IOException>(() => client.SendWebPreviewRequestAsync(preview.Id, "GET", "/echo", [], null, token));
        StringAssert.Contains(down.Message, "did not answer");
    }

    private static string[] Values(FleetWebPreviewAnswer answer, string name)
        => [.. answer.Headers.Where(header => header.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(static header => header.Value)];

    // A web app on the loopback of this computer, as a session would run one.
    private sealed class TestWebApp : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _stream = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _foreverEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _requests = new();
        private long _written;
        private Task _loop = Task.CompletedTask;

        public int Port { get; private init; }

        public byte[] Big { get; } = RandomNumberGenerator.GetBytes(3_000_000);

        public Task ForeverEnded => _foreverEnded.Task;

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
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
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
                            + $"connection={request.Headers["Connection"]};length={body.Length};sha={Convert.ToHexStringLower(SHA256.HashData(body.ToArray()))};";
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
                        await response.OutputStream.WriteAsync("one\n"u8.ToArray());
                        await response.OutputStream.FlushAsync();
                        await _stream.Task;
                        await response.OutputStream.WriteAsync("two\n"u8.ToArray());
                        break;
                    case "/forever":
                        response.SendChunked = true;
                        var block = new byte[64 * 1024];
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
                            _foreverEnded.TrySetResult();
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
