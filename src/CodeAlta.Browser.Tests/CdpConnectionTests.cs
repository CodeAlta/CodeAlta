using System.IO.Pipelines;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CodeAlta.Browser.Cdp;
using CodeAlta.Browser.Drivers;
using CodeAlta.Core.Processes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace CodeAlta.Browser.Tests;

/// <summary>The CDP connection against a fake endpoint that answers as a browser would.</summary>
[TestClass]
public sealed class CdpConnectionTests
{
    /// <summary>A WebSocket endpoint whose behavior the test writes: it gets each message and the socket.</summary>
    private sealed class FakeEndpoint : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private FakeEndpoint(WebApplication app, Uri address)
        {
            _app = app;
            Address = address;
        }

        public Uri Address { get; }

        public static async Task<FakeEndpoint> StartAsync(Func<JsonElement, Func<string, Task>, Task> onMessage, bool abortOnClose = false)
        {
            var port = Launch.LaunchHelpers.FreePort();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
            var app = builder.Build();
            app.UseWebSockets();
            app.Map("/devtools/browser/test", async (HttpContext context) =>
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var send = new SemaphoreSlim(1, 1);
                async Task Send(string text)
                {
                    await send.WaitAsync();
                    try { await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None); }
                    finally { send.Release(); }
                }

                var buffer = new byte[1 << 16];
                while (socket.State == WebSocketState.Open)
                {
                    var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        if (abortOnClose) context.Abort();
                        else await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                        break;
                    }
                    using var document = JsonDocument.Parse(buffer.AsMemory(0, result.Count));
                    if (document.RootElement.GetProperty("method").GetString() == "Test.close")
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                        break;
                    }

                    if (document.RootElement.GetProperty("method").GetString() == "Test.abort")
                    {
                        // The socket goes without a word, as it does when the browser is killed.
                        context.Abort();
                        break;
                    }

                    await onMessage(document.RootElement.Clone(), Send);
                }
            });
            await app.StartAsync();
            return new FakeEndpoint(app, new Uri($"ws://127.0.0.1:{port}/devtools/browser/test"));
        }

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    [TestMethod]
    public async Task ContainedCdp_UsesPipeFramesAndFailsPendingCommandsOnInvalidInput()
    {
        var requests = new Pipe();
        var replies = new Pipe();
        var killed = false;
        using var owner = new MemoryStream();
        var pipe = new BrowserPipe(new(requests.Writer.AsStream(), replies.Reader.AsStream(), () => killed = true, owner), false);
        var input = new BrowserPipeReader(requests.Reader.AsStream());
        await using var connection = CdpConnection.ConnectPipe(pipe);
        var first = connection.Browser.Page.EnableAsync();
        var request = await input.ReadAsync(default).AsTask().WithinAsync(TestTime.Seconds(10));
        using var parsed = JsonDocument.Parse(request);
        Assert.AreEqual("Page.enable", parsed.RootElement.GetProperty("method").GetString());
        var id = parsed.RootElement.GetProperty("id").GetInt64();
        await replies.Writer.WriteAsync(Encoding.UTF8.GetBytes($"{{\"id\":{id},\"result\":{{}}}}\0"));
        await first.WithinAsync(TestTime.Seconds(10));
        var pending = connection.Browser.Page.EnableAsync();
        await replies.Writer.WriteAsync("{\"id\":2,\"error\":true}\0"u8.ToArray());
        await Assert.ThrowsExactlyAsync<CdpException>(() => pending.WithinAsync(TestTime.Seconds(10)));
        Assert.IsTrue(killed);
    }

    [TestMethod]
    public async Task ContainedCdp_RejectsInvalidTypedEventsWithoutLeavingCommandsWaiting()
    {
        var replies = new Pipe();
        using var owner = new MemoryStream();
        var pipe = new BrowserPipe(new(Stream.Null, replies.Reader.AsStream(), () => replies.Writer.Complete(), owner), false);
        await using var connection = CdpConnection.ConnectPipe(pipe);
        var delivered = false;
        using var subscription = connection.Browser.Page.OnFrameStartedLoading(_ => delivered = true);
        var pending = connection.Browser.Page.EnableAsync();
        await replies.Writer.WriteAsync("{\"method\":\"Page.frameStartedLoading\",\"params\":{\"frameId\":[]}}\0"u8.ToArray());
        await Assert.ThrowsExactlyAsync<CdpException>(() => pending.WithinAsync(TestTime.Seconds(10)));
        Assert.IsTrue(pipe.Closed);
        Assert.IsFalse(delivered);
    }

    [TestMethod]
    public async Task BiDi_RoundTripsThroughTheWebSocketRelayAndTheDriverTransport()
    {
        await using var endpoint = await FakeEndpoint.StartAsync((message, send) =>
            send($$$"""{"type":"success","id":{{{message.GetProperty("id").GetInt64()}}},"result":{"ready":true,"message":"ok"}}"""));
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(endpoint.Address, default);
        var requests = new Pipe();
        var replies = new Pipe();
        using var stop = new CancellationTokenSource();
        var bridge = Sandbox.Worker.BrowserRelay.BridgeAsync(socket, requests.Reader.AsStream(), replies.Writer.AsStream(), stop.Token);
        using var owner = new MemoryStream();
        var pipe = new BrowserPipe(new(requests.Writer.AsStream(), replies.Reader.AsStream(), () =>
        {
            stop.Cancel();
            replies.Writer.Complete();
        }, owner), true);
        await using var driver = new WebDriverBiDi.BiDiDriver(TestTime.Seconds(10), new WebDriverBiDi.Protocol.Transport(new Drivers.BiDi.RelayConnection(pipe)));
        await driver.StartAsync("stdio", default).WithinAsync(TestTime.Seconds(10));
        var status = await driver.Session.StatusAsync(new WebDriverBiDi.Session.StatusCommandParameters()).WithinAsync(TestTime.Seconds(10));
        Assert.IsTrue(status.IsReady);
        await driver.StopAsync().WithinAsync(TestTime.Seconds(10));
        try { await bridge.WithinAsync(TestTime.Seconds(10)); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    [TestMethod]
    public async Task ContainedFrames_CancellingAPartialReadEndsTheRelayOnce()
    {
        var replies = new Pipe();
        using var owner = new MemoryStream();
        var kills = 0;
        var pipe = new BrowserPipe(new(Stream.Null, replies.Reader.AsStream(), () => Interlocked.Increment(ref kills), owner), false);
        await replies.Writer.WriteAsync("{"u8.ToArray());
        using var stop = new CancellationTokenSource();
        var pending = pipe.ReceiveAsync(stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending.WithinAsync(TestTime.Seconds(10)));
        pipe.Abort();
        Assert.AreEqual(1, kills);
    }

    [TestMethod]
    public async Task ContainedFrames_RejectTruncationInvalidJsonDepthSizeAndEnvelopes()
    {
        foreach (var bytes in new[]
        {
            new byte[] { 0xFF, 0 }, new byte[1], "{\"id\":1}"u8.ToArray(), "not json\0"u8.ToArray(), "[]\0"u8.ToArray(),
            "{\"id\":1,\"id\":2,\"result\":{}}\0"u8.ToArray(), "{\"id\":-1,\"result\":{}}\0"u8.ToArray(),
            "{\"method\":true}\0"u8.ToArray(), "{\"method\":\"a\",\"params\":42}\0"u8.ToArray(),
            Encoding.UTF8.GetBytes(new string('[', 65) + new string(']', 65) + "\0"),
            new byte[BrowserPipeReader.MaximumBytes + 1],
        })
        {
            if (bytes.Length > BrowserPipeReader.MaximumBytes) bytes.AsSpan().Fill((byte)'x');
            var killed = false;
            using var input = new MemoryStream(bytes);
            var pipe = new BrowserPipe(new(Stream.Null, input, () => killed = true, input), false);
            try { await pipe.ReceiveAsync(default); Assert.Fail("Accepted an invalid frame."); }
            catch (Exception exception) when (exception is JsonException or InvalidDataException or EndOfStreamException) { }
            Assert.IsTrue(killed);
        }

        Assert.ThrowsExactly<InvalidDataException>(() => BrowserPipe.Validate("{\"type\":\"success\",\"id\":1,\"result\":false}"u8.ToArray(), true));
    }

    [TestMethod]
    public async Task EventsReachTheirSessionInOrderBeforeTheAnswerThatFollowsThem()
    {
        await using var endpoint = await FakeEndpoint.StartAsync(async (message, send) =>
        {
            var id = message.GetProperty("id").GetInt64();
            // Many events, then the answer: a handler must see each of them, in order.
            for (var index = 0; index < 200; index++) await send($$"""{"method":"Page.frameStartedLoading","params":{"frameId":"{{index}}"},"sessionId":"s1"}""");
            await send($$"""{"id":{{id}},"result":{},"sessionId":"s1"}""");
        });
        await using var connection = await CdpConnection.ConnectAsync(endpoint.Address, CancellationToken.None);
        var session = connection.Session("s1");
        var seen = new List<string>();
        using var subscription = session.Page.OnFrameStartedLoading(item => { lock (seen) seen.Add(item.FrameId); });
        await session.Page.EnableAsync(cancellationToken: CancellationToken.None);
        await session.FlushAsync(CancellationToken.None);
        lock (seen) CollectionAssert.AreEqual(Enumerable.Range(0, 200).Select(static index => index.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray(), seen);
    }

    [TestMethod]
    public async Task AnErrorOfTheBrowserFailsItsCommand()
    {
        await using var endpoint = await FakeEndpoint.StartAsync((message, send)
            => send($$$"""{"id":{{{message.GetProperty("id").GetInt64()}}},"error":{"code":-32000,"message":"Cannot navigate to invalid URL"}}"""));
        await using var connection = await CdpConnection.ConnectAsync(endpoint.Address, CancellationToken.None);
        var failure = await Assert.ThrowsExactlyAsync<CdpException>(() => connection.Browser.Page.NavigateAsync(new PageNavigateParams { Url = "x" }));
        Assert.AreEqual(-32000, failure.Code);
        StringAssert.Contains(failure.Message, "Cannot navigate to invalid URL");
    }

    [TestMethod]
    public async Task DisposalSettlesPendingCommandsEvenIfTheBrowserDropsTheCloseHandshake()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var endpoint = await FakeEndpoint.StartAsync((_, _) =>
        {
            received.TrySetResult();
            return Task.CompletedTask;
        }, abortOnClose: true);
        var connection = await CdpConnection.ConnectAsync(endpoint.Address, CancellationToken.None);
        var pending = connection.Browser.Page.EnableAsync(cancellationToken: CancellationToken.None);
        await received.Task.WithinAsync(TestTime.Seconds(10));

        await connection.DisposeAsync().AsTask().WithinAsync(TestTime.Seconds(10));
        Assert.IsTrue(connection.IsClosed);
        await Assert.ThrowsExactlyAsync<CdpException>(() => pending.WithinAsync(TestTime.Seconds(10)));
    }

    [TestMethod]
    public async Task ADetachedSessionFailsItsPendingCommands()
    {
        var detach = new TaskCompletionSource();
        await using var endpoint = await FakeEndpoint.StartAsync(async (message, send) =>
        {
            // The command of the session is never answered: the target detaches instead.
            if (message.TryGetProperty("sessionId", out _)) await send("""{"method":"Target.detachedFromTarget","params":{"sessionId":"s2"}}""");
        });
        await using var connection = await CdpConnection.ConnectAsync(endpoint.Address, CancellationToken.None);
        var session = connection.Session("s2");
        var failure = await Assert.ThrowsExactlyAsync<CdpException>(() => session.Page.EnableAsync(cancellationToken: CancellationToken.None));
        StringAssert.Contains(failure.Message, "target was closed");
        await session.Completed.WithinAsync(TestTime.Seconds(5));
    }

    [TestMethod]
    public async Task ASocketThatClosesFailsWhatWaits()
    {
        await using var endpoint = await FakeEndpoint.StartAsync((message, send) => Task.CompletedTask);
        await using var connection = await CdpConnection.ConnectAsync(endpoint.Address, CancellationToken.None);
        var pending = connection.Browser.Page.EnableAsync(cancellationToken: CancellationToken.None);
        // The endpoint closes on this command, with the other one still waiting.
        _ = connection.SendAsync(null, "Test.close", new PageEnableParams(), CdpJsonContext.Default.PageEnableParams, CancellationToken.None);
        var failure = await Assert.ThrowsExactlyAsync<CdpException>(() => pending.WithinAsync(TestTime.Seconds(10)));
        StringAssert.Contains(failure.Message, "closed");
        await connection.Closed.WithinAsync(TestTime.Seconds(5));
        Assert.IsTrue(connection.IsClosed);
        // What ended the connection is said, to what waited and to what is asked later.
        StringAssert.Contains(failure.Message, "the browser ended it");
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<CdpException>(() => connection.Browser.Page.EnableAsync(cancellationToken: CancellationToken.None))).Message, "the browser ended it");
    }

    [TestMethod]
    public async Task AClosedConnectionSaysWhatEndedIt()
    {
        await using var endpoint = await FakeEndpoint.StartAsync((message, send) => Task.CompletedTask);
        // The socket breaks under a command that waits (the browser was killed).
        await using (var broken = await CdpConnection.ConnectAsync(endpoint.Address, CancellationToken.None))
        {
            var pending = broken.Browser.Page.EnableAsync(cancellationToken: CancellationToken.None);
            _ = broken.SendAsync(null, "Test.abort", new PageEnableParams(), CdpJsonContext.Default.PageEnableParams, CancellationToken.None);
            StringAssert.Contains((await Assert.ThrowsExactlyAsync<CdpException>(() => pending.WithinAsync(TestTime.Seconds(10)))).Message, "it broke (");
            await broken.Closed.WithinAsync(TestTime.Seconds(5));
            StringAssert.Contains((await Assert.ThrowsExactlyAsync<CdpException>(() => broken.Browser.Page.EnableAsync(cancellationToken: CancellationToken.None))).Message, "it broke (");
        }

        // The connection is closed on this side, with a command that waits and one that is asked after.
        var connection = await CdpConnection.ConnectAsync(endpoint.Address, CancellationToken.None);
        var waiting = connection.Browser.Page.EnableAsync(cancellationToken: CancellationToken.None);
        await connection.DisposeAsync();
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<CdpException>(() => waiting.WithinAsync(TestTime.Seconds(10)))).Message, "it was closed here");
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<CdpException>(() => connection.Browser.Page.EnableAsync(cancellationToken: CancellationToken.None))).Message, "it was closed here");
    }

    [TestMethod]
    public void UrlFallbackTitle_IsRecognized()
    {
        Assert.IsTrue(Drivers.Cdp.CdpPage.IsUrlFallbackTitle("", "http://127.0.0.1:51810/styled"));
        Assert.IsTrue(Drivers.Cdp.CdpPage.IsUrlFallbackTitle("http://127.0.0.1:51810/styled", "http://127.0.0.1:51810/styled"));
        Assert.IsTrue(Drivers.Cdp.CdpPage.IsUrlFallbackTitle("127.0.0.1:51810/styled", "http://127.0.0.1:51810/styled"));
        Assert.IsTrue(Drivers.Cdp.CdpPage.IsUrlFallbackTitle("127.0.0.1:51810", "http://127.0.0.1:51810/"));
        Assert.IsFalse(Drivers.Cdp.CdpPage.IsUrlFallbackTitle("Styled", "http://127.0.0.1:51810/styled"));
        Assert.IsFalse(Drivers.Cdp.CdpPage.IsUrlFallbackTitle("CodeAlta browser", "http://127.0.0.1:51810/"));
    }
}
