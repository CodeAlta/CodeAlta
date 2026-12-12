using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CodeAlta.Artifacts;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Orchestration.Jobs;

namespace CodeAlta.Fleet.NodeApi;

/// <summary>
/// The methods and events of the web apps the sessions of a machine show: the server of a background job of a session,
/// asked from another computer as a browser there asks it.
/// </summary>
public static class FleetWebPreviewMethods
{
    /// <summary>
    /// A request to the web app of a preview (<see cref="FleetWebPreviewRequest"/>), answered at once: what the app
    /// answers comes as <see cref="HeadEvent"/>, <see cref="ChunkEvent"/> and <see cref="EndEvent"/>. View and Preview.
    /// <see cref="FleetPreviewMethods.HttpCancel"/> stops it.
    /// </summary>
    public const string Request = "preview.web.request";

    /// <summary>A part of the body of a request, answered once the app took it.</summary>
    public const string Body = "preview.web.body";

    /// <summary>Says how many parts of an answer the computer that asked has read since it last said so.</summary>
    public const string Ack = "preview.web.ack";

    /// <summary>The status and the headers of the answer of the app (<see cref="FleetWebPreviewHead"/>).</summary>
    public const string HeadEvent = "preview.web.head";

    /// <summary>A part of the body of the answer (<see cref="FleetPreviewHttpChunk"/>).</summary>
    public const string ChunkEvent = "preview.web.chunk";

    /// <summary>The end of the answer (<see cref="FleetPreviewHttpEnd"/>); with an error and no head when the app did not answer.</summary>
    public const string EndEvent = "preview.web.end";

    /// <summary>How many parts of an answer the machine sends beyond those the computer that asked said it read.</summary>
    public const int Window = 16;

    /// <summary>The most bytes of a part of a body, either way.</summary>
    public const int ChunkBytes = 64 * 1024;

    /// <summary>The most characters of a part of a body in base64: four for three bytes.</summary>
    public const int ChunkCharacters = (ChunkBytes + 2) / 3 * 4;
}

/// <summary>A header of a request or of an answer.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Value">Its value.</param>
public sealed record FleetPreviewHeader(string Name, string Value);

/// <summary>A request to the web app of a preview.</summary>
/// <param name="RequestId">Its id, chosen by the caller.</param>
/// <param name="PreviewId">The preview.</param>
/// <param name="Method">The method.</param>
/// <param name="Target">The path and the query, from <c>/</c>, still encoded as the browser sent them.</param>
/// <param name="Headers">The headers of the browser, without those of the connection; its <c>Content-Length</c> says how long the body is.</param>
/// <param name="HasBody">Whether a body follows as <see cref="FleetWebPreviewMethods.Body"/>.</param>
public sealed record FleetWebPreviewRequest(string RequestId, string PreviewId, string Method, string Target, IReadOnlyList<FleetPreviewHeader>? Headers, bool HasBody);

/// <summary>A part of the body of a request.</summary>
/// <param name="RequestId">The request.</param>
/// <param name="Data">The bytes in base64, or null for none.</param>
/// <param name="Last">Whether the body ends here.</param>
public sealed record FleetWebPreviewBody(string RequestId, string? Data, bool Last);

/// <summary>Says that parts of an answer were read.</summary>
/// <param name="RequestId">The request.</param>
/// <param name="Count">How many parts, since the last time.</param>
public sealed record FleetWebPreviewAck(string RequestId, int Count);

/// <summary>The start of the answer of a web app.</summary>
/// <param name="RequestId">The request.</param>
/// <param name="Status">The status the app answered.</param>
/// <param name="Headers">Its headers, without those of the connection.</param>
public sealed record FleetWebPreviewHead(string RequestId, int Status, IReadOnlyList<FleetPreviewHeader> Headers);

// The web apps of the sessions of the machine: the server a background job of a session runs on the loopback, which the
// session showed with `alta artifact open <address>`. A device that may see the session and has Preview asks it as its
// browser does, and the machine asks the server: a port of the machine forwarded to that computer, for that server alone.
// The target is the address the session showed and nothing else: the caller names a preview and a path. The machine
// connects to the loopback itself, at an address it then checks a job of the session serves, at each connection it
// makes: one made for a preview is never used for another. It never follows a redirect and keeps no cookie; the bodies
// stream both ways in parts, no faster than they are read. A request ends with its channel, and once its caller may no
// longer see the session.
public sealed partial class FleetNodeService
{
    private const int MaxWebTargetLength = 8192;
    private const int MaxWebHeaders = 128;
    private const int MaxWebHeaderCharacters = 64 * 1024;

    // A body this long, or of a length that is not told, is sent once the app said it takes it (Expect: 100-continue): an
    // app that refuses a request at once is then heard, where it would wait behind a body it does not read.
    private const long WebBodyAskedFirst = 256 * 1024;

    // The host of the address the machine asks at: it names the preview, so that a connection is kept for that preview
    // alone. No name is looked up: the machine connects to the loopback itself (ConnectToWebAppAsync).
    private const string WebHostSuffix = ".preview.invalid";

    private static readonly FrozenSet<string> WebMethods = new[] { "GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS" }.ToFrozenSet(StringComparer.Ordinal);

    // The headers of one connection, and those the machine writes itself.
    private static readonly FrozenSet<string> WebHeadersNotForwarded = new[]
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding", "Upgrade",
        "Host", "Content-Length", "Expect",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<(FleetConnection, string), WebExchange> _webExchanges = new();
    private HttpMessageInvoker? _webClient;

    /// <summary>How often a request under way looks again whether its caller may still see the session of the app, which ends it.</summary>
    internal TimeSpan WebVisibilityInterval { get; set; } = TimeSpan.FromSeconds(2);

    // What says whether a running job of a session serves a port (the session, the address of the loopback, the port), for
    // tests whose server is of no job; null for what the system tells.
    internal Func<string, string, int, CancellationToken, Task<string?>>? WebAppServedBy { get; set; }

    // The server is on the loopback of this computer: no proxy is between, and the certificate a development server
    // gives itself is the one of this computer.
    private HttpMessageInvoker WebClient => LazyInitializer.EnsureInitialized(ref _webClient, () => new HttpMessageInvoker(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        Expect100ContinueTimeout = TimeSpan.FromSeconds(1),
        ConnectCallback = ConnectToWebAppAsync,
        SslOptions = { RemoteCertificateValidationCallback = static (_, _, _, _) => true },
    }));

    private void RegisterWebPreviews(FleetNodeCaller caller)
    {
        On(caller, FleetWebPreviewMethods.Request, Access.Preview, FleetPreviewJsonContext.Default.FleetWebPreviewRequest, FleetPreviewJsonContext.Default.FleetEmpty, WebPreviewRequestAsync);
        // A channel feeds and acknowledges its own requests only, whatever its rights now.
        On(caller, FleetWebPreviewMethods.Body, Access.Paired, FleetPreviewJsonContext.Default.FleetWebPreviewBody, FleetPreviewJsonContext.Default.FleetEmpty, WebPreviewBodyAsync);
        On(caller, FleetWebPreviewMethods.Ack, Access.Paired, FleetPreviewJsonContext.Default.FleetWebPreviewAck, FleetPreviewJsonContext.Default.FleetEmpty, WebPreviewAckAsync);
    }

    private async Task<FleetEmpty> WebPreviewRequestAsync(FleetNodeCall call, FleetWebPreviewRequest parameters, CancellationToken cancellationToken)
    {
        if (parameters.RequestId is not { Length: > 0 and <= 64 } requestId) throw new FleetException(FleetErrorCodes.InvalidParams, null, "A request needs an id of 1 to 64 characters.");
        if (parameters.Method is not { } method || !WebMethods.Contains(method))
            throw new FleetException(FleetErrorCodes.Forbidden, null, "A web app is asked with GET, HEAD, POST, PUT, PATCH, DELETE or OPTIONS.");
        if (parameters.Target is not { Length: > 0 and <= MaxWebTargetLength } target || target[0] != '/' || target.AsSpan().ContainsAnyInRange('\0', ' ') || target.AsSpan().ContainsAny('#', '\u007f'))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "The address of the request is not a path of a web app.");
        var (headers, length) = WebRequestHeaders(parameters.Headers);

        var connection = call.Caller.Connection;
        var stop = ReservePreviewRequest(connection, requestId, web: true);
        try
        {
            // A web app of a session the caller does not see is not shown to exist.
            if (_host.Previews.Find(parameters.PreviewId) is not { WebApp: { } app } preview
                || (call.Device is { OwnSessionsOnly: true } member && !Principals.Owns(preview.SessionId, member.PersonId, member.OrganizationId))
                || !await MayStillPreviewAsync(call, preview.SessionId, cancellationToken).ConfigureAwait(false))
            {
                throw new FleetException(FleetPreviewMethods.NotFound, null, "No session of this machine shows this web app any more: ask its session to start it and show it again.");
            }

            // The preview and the path the caller asks below it: nothing of the caller is the host or the port.
            var host = preview.Id + WebHostSuffix;
            if (!Uri.TryCreate($"{app.Scheme}://{host}:{app.Port.ToString(CultureInfo.InvariantCulture)}{target}", UriKind.Absolute, out var address) || address.Scheme != app.Scheme
                || address.Port != app.Port || !string.Equals(address.Host, host, StringComparison.OrdinalIgnoreCase) || address.UserInfo.Length > 0)
            {
                throw new FleetException(FleetErrorCodes.InvalidParams, null, "The address of the request is not a path of a web app.");
            }

            var exchange = new WebExchange(stop, parameters.HasBody);
            _webExchanges[(connection, requestId)] = exchange;
            _ = Task.Run(() => RunWebExchangeAsync(connection, requestId, method, address, app, headers, parameters.HasBody ? length : null, exchange), CancellationToken.None);
            _ = Task.Run(() => EndWebExchangeWhenHiddenAsync(call, preview.SessionId, exchange), CancellationToken.None);
            return new FleetEmpty();
        }
        catch
        {
            ReleasePreviewRequest(connection, requestId);
            stop.Dispose();
            throw;
        }
    }

    // The connection of a request to the app of a preview: to the loopback of this computer, at the port the session
    // showed, and kept only when a running job of the session serves that very address once it is made. The program that
    // listens there then is the one the connection reached, or the connection is of a program that ended. A connection
    // serves the preview it was made for alone (the host of its address names the preview), for as long as it lasts.
    private async ValueTask<Stream> ConnectToWebAppAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        if (!host.EndsWith(WebHostSuffix, StringComparison.OrdinalIgnoreCase) || _host.Previews.Find(host[..^WebHostSuffix.Length]) is not { WebApp: { } app } preview
            || app.Port != context.DnsEndPoint.Port)
        {
            throw new IOException("No session of this machine shows this web app any more.");
        }

        // The address the session named, or for `localhost` both families at once and the one that answers first: a server
        // of `localhost` listens on one of them or on both, and Windows takes two seconds to say that nothing listens on
        // the other. One that answers and is of no job of the session is left for the next.
        IPAddress[] addresses = IPAddress.TryParse(app.Host, out var named) ? [named] : [IPAddress.Loopback, IPAddress.IPv6Loopback];
        var attempts = addresses.Where(IPAddress.IsLoopback).Select(address => ConnectToLoopbackAsync(address, app.Port, cancellationToken)).ToList();
        Exception? failure = null;
        try
        {
            while (attempts.Count > 0)
            {
                var first = await Task.WhenAny(attempts).ConfigureAwait(false);
                attempts.Remove(first);
                Socket socket;
                try
                {
                    socket = await first.ConfigureAwait(false);
                }
                catch (SocketException exception)
                {
                    failure = exception;
                    continue;
                }

                try
                {
                    var at = ((IPEndPoint)socket.RemoteEndPoint!).Address.ToString();
                    var jobId = WebAppServedBy is { } servedBy
                        ? await servedBy(preview.SessionId, at, app.Port, cancellationToken).ConfigureAwait(false)
                        : (await SessionJobPorts.FindAsync(_host.RuntimeService.Jobs, preview.SessionId, at, app.Port, cancellationToken).ConfigureAwait(false))?.Id;
                    if (jobId == app.JobId) return new NetworkStream(socket, ownsSocket: true);
                    failure = new IOException("No background job of its session serves the port of this web app any more: its server ended, or another program took its port.");
                    socket.Dispose();
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        }
        finally
        {
            // What still tries to connect is not waited for: its socket goes once it ends.
            foreach (var attempt in attempts)
            {
                _ = attempt.ContinueWith(static ended =>
                {
                    if (ended.IsCompletedSuccessfully) ended.Result.Dispose();
                    else _ = ended.Exception;
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        throw failure ?? new IOException("The web app has no address of the loopback.");
    }

    private static async Task<Socket> ConnectToLoopbackAsync(IPAddress address, int port, CancellationToken cancellationToken)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), cancellationToken).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // Ends a request once its caller may no longer see the session of the app or open its previews: a stream that goes on
    // would show what the caller is refused if it asked again.
    private async Task EndWebExchangeWhenHiddenAsync(FleetNodeCall call, string sessionId, WebExchange exchange)
    {
        try
        {
            var token = exchange.Stop.Token;
            while (true)
            {
                await Task.Delay(WebVisibilityInterval, token).ConfigureAwait(false);
                if (await MayStillPreviewAsync(call, sessionId, token).ConfigureAwait(false)) continue;
                exchange.Cancel("this computer may not see the session of the web app any more");
                return;
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException)
        {
            // The request ended.
        }
    }

    private async Task<bool> MayStillPreviewAsync(FleetNodeCall call, string sessionId, CancellationToken cancellationToken)
    {
        try
        {
            RequireOwnSession(Authorize(call.Caller, Access.Preview), new FleetSessionRef(sessionId));
        }
        catch (FleetException)
        {
            return false;
        }

        if (!await MaySeeAsync(call, sessionId, cancellationToken).ConfigureAwait(false)) return false;
        var sandbox = await _host.RuntimeService.GetSessionSandboxAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return CodeAlta.Artifacts.ArtifactBrowserServer.ShowsSession(sandbox.IsSandboxed);
    }

    // The headers of the browser the app is given: well formed, bounded, and none of one connection, also those a
    // Connection header names. The length of the body the browser told comes beside them.
    private static (List<FleetPreviewHeader> Headers, long? Length) WebRequestHeaders(IReadOnlyList<FleetPreviewHeader>? given)
    {
        var headers = new List<FleetPreviewHeader>();
        if (given is null) return (headers, null);
        if (given.Count > MaxWebHeaders) throw new FleetException(FleetErrorCodes.InvalidParams, null, $"A request has at most {MaxWebHeaders} headers.");
        var characters = 0;
        long? length = null;
        var ofConnection = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in given)
        {
            if (header?.Name is not { Length: > 0 } name || header.Value is not { } value || !IsHeaderName(name) || value.AsSpan().ContainsAny('\r', '\n', '\0'))
                throw new FleetException(FleetErrorCodes.InvalidParams, null, "A header of the request is not one.");
            if ((characters += name.Length + value.Length) > MaxWebHeaderCharacters) throw new FleetException(FleetErrorCodes.InvalidParams, null, "The headers of the request are too long.");
            if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase)) ofConnection.UnionWith(value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            else if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var told) || (length is { } before && before != told))
                    throw new FleetException(FleetErrorCodes.InvalidParams, null, "The length of the body of the request is not one.");
                length = told;
            }
            else if (!WebHeadersNotForwarded.Contains(name)) headers.Add(new(name, value));
        }

        headers.RemoveAll(header => ofConnection.Contains(header.Name));
        return (headers, length);
    }

    // A token of HTTP: letters, digits and the marks a header name may have.
    private static bool IsHeaderName(string name)
    {
        foreach (var character in name)
        {
            if (!char.IsAsciiLetterOrDigit(character) && "!#$%&'*+-.^_`|~".IndexOf(character) < 0) return false;
        }

        return true;
    }

    private async Task RunWebExchangeAsync(FleetConnection connection, string requestId, string method, Uri address, SessionWebApp app, List<FleetPreviewHeader> headers, long? length,
        WebExchange exchange)
    {
        long sequence = 0;
        string? error = null;
        try
        {
            var token = exchange.Stop.Token;
            using var request = new HttpRequestMessage(new HttpMethod(method), address) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
            // The app is asked by the name the session showed it under, whatever the address of this request names.
            request.Headers.Host = app.Origin[(app.Scheme.Length + 3)..];
            if (exchange.Body is { } pipe)
            {
                request.Content = new StreamContent(pipe.Reader.AsStream());
                request.Content.Headers.ContentLength = length;
                if (length is null or > WebBodyAskedFirst) request.Headers.ExpectContinue = true;
            }

            foreach (var header in headers)
            {
                // A header of the body (its type, its encoding) is one of the content; without a body there is none to give it to.
                if (!request.Headers.TryAddWithoutValidation(header.Name, header.Value)) request.Content?.Headers.TryAddWithoutValidation(header.Name, header.Value);
            }

            using var response = await WebClient.SendAsync(request, token).ConfigureAwait(false);
            await SendWebEventAsync(connection, FleetWebPreviewMethods.HeadEvent, new FleetWebPreviewHead(requestId, (int)response.StatusCode, WebAnswerHeaders(response)),
                FleetPreviewJsonContext.Default.FleetWebPreviewHead, token).ConfigureAwait(false);
            if (method != "HEAD")
            {
                await using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var buffer = ArrayPool<byte>.Shared.Rent(FleetWebPreviewMethods.ChunkBytes);
                try
                {
                    // A part is sent as soon as the app wrote it, so that an answer that streams (events, a long download) does.
                    int read;
                    while ((read = await body.ReadAsync(buffer.AsMemory(0, FleetWebPreviewMethods.ChunkBytes), token).ConfigureAwait(false)) > 0)
                    {
                        await exchange.Window.WaitAsync(token).ConfigureAwait(false);
                        await SendWebEventAsync(connection, FleetWebPreviewMethods.ChunkEvent, new FleetPreviewHttpChunk(requestId, sequence++, Convert.ToBase64String(buffer, 0, read)),
                            FleetPreviewJsonContext.Default.FleetPreviewHttpChunk, token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped by the one that asked, which knows it, or by the machine, which says why.
            error = exchange.StoppedBecause ?? "cancelled";
        }
        catch (HttpRequestException exception)
        {
            error = "unreachable: " + ((exception.InnerException as IOException)?.Message ?? exception.Message);
        }
        catch (Exception exception) when (exception is IOException or FleetConnectionClosedException or ObjectDisposedException or InvalidOperationException)
        {
            error = exception.Message;
        }
        finally
        {
            _webExchanges.TryRemove((connection, requestId), out _);
            ReleasePreviewRequest(connection, requestId);
            exchange.Dispose();
        }

        try
        {
            await SendWebEventAsync(connection, FleetWebPreviewMethods.EndEvent, new FleetPreviewHttpEnd(requestId, sequence, error), FleetPreviewJsonContext.Default.FleetPreviewHttpEnd,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FleetConnectionClosedException or ObjectDisposedException or IOException or OperationCanceledException or InvalidOperationException)
        {
        }
    }

    private static ValueTask SendWebEventAsync<T>(FleetConnection connection, string name, T value, JsonTypeInfo<T> type, CancellationToken cancellationToken)
        => connection.SendEventAsync(new FleetEvent(name, JsonSerializer.SerializeToElement(value, type)), cancellationToken);

    // The headers of the answer of the app, without those of its connection to this computer (also those its Connection
    // header names), and bounded as those of a request.
    private static List<FleetPreviewHeader> WebAnswerHeaders(HttpResponseMessage response)
    {
        var headers = new List<FleetPreviewHeader>();
        var characters = 0;
        var ofConnection = response.Headers.NonValidated.TryGetValues("Connection", out var named)
            ? named.SelectMany(static value => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : [];
        foreach (var (name, values) in response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated))
        {
            if (ofConnection.Contains(name) || (WebHeadersNotForwarded.Contains(name) && !name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var value in values)
            {
                if (headers.Count >= 2 * MaxWebHeaders || (characters += name.Length + value.Length) > MaxWebHeaderCharacters) return headers;
                headers.Add(new(name, value));
            }
        }

        return headers;
    }

    private async Task<FleetEmpty> WebPreviewBodyAsync(FleetNodeCall call, FleetWebPreviewBody parameters, CancellationToken cancellationToken)
    {
        if (!_webExchanges.TryGetValue((call.Caller.Connection, parameters.RequestId ?? ""), out var exchange) || exchange.Body is not { } pipe)
            throw new FleetException(FleetPreviewMethods.NotFound, null, "No request of this channel waits for a body.");
        byte[] bytes = [];
        if (parameters.Data is { Length: > 0 } data)
        {
            if (data.Length > FleetWebPreviewMethods.ChunkCharacters) throw new FleetException(FleetErrorCodes.InvalidParams, null, "A part of a body is too long.");
            try { bytes = Convert.FromBase64String(data); }
            catch (FormatException) { throw new FleetException(FleetErrorCodes.InvalidParams, null, "A part of a body is not base64."); }
        }

        try
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, exchange.Stop.Token);
            // One part at a time, in the order they come: the caller sends the next once this one is answered.
            await exchange.BodyGate.WaitAsync(both.Token).ConfigureAwait(false);
            try
            {
                // The app that reads slowly makes this wait: the body is not kept whole in memory here.
                if (bytes.Length > 0) await pipe.Writer.WriteAsync(bytes, both.Token).ConfigureAwait(false);
                if (parameters.Last) await pipe.Writer.CompleteAsync().ConfigureAwait(false);
            }
            finally
            {
                exchange.BodyGate.Release();
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // The request ended meanwhile: the app answered without reading its body, or it was stopped.
            if (cancellationToken.IsCancellationRequested) throw;
            throw new FleetException(FleetPreviewMethods.NotFound, null, "No request of this channel waits for a body.");
        }

        return new FleetEmpty();
    }

    private Task<FleetEmpty> WebPreviewAckAsync(FleetNodeCall call, FleetWebPreviewAck parameters, CancellationToken cancellationToken)
    {
        if (_webExchanges.TryGetValue((call.Caller.Connection, parameters.RequestId ?? ""), out var exchange)) exchange.Acknowledge(parameters.Count);
        return Task.FromResult(new FleetEmpty());
    }

    // A request to a web app under way: what stops it, what feeds its body, and how many parts of its answer may still be sent.
    private sealed class WebExchange(CancellationTokenSource stop, bool hasBody) : IDisposable
    {
        private readonly Lock _gate = new();
        private bool _disposed;

        public CancellationTokenSource Stop { get; } = stop;

        // The body waits here for the app to read it, never more than a megabyte of it.
        public Pipe? Body { get; } = hasBody ? new Pipe(new PipeOptions(pauseWriterThreshold: 1024 * 1024, resumeWriterThreshold: 512 * 1024, useSynchronizationContext: false)) : null;

        public SemaphoreSlim BodyGate { get; } = new(1, 1);

        public SemaphoreSlim Window { get; } = new(FleetWebPreviewMethods.Window, FleetWebPreviewMethods.Window);

        // The computer that asked read parts: as many more may be sent, never more than the window.
        public void Acknowledge(int count)
        {
            lock (_gate)
            {
                if (_disposed || count <= 0) return;
                var room = FleetWebPreviewMethods.Window - Window.CurrentCount;
                if (room > 0) Window.Release(Math.Min(count, room));
            }
        }

        // Why the machine stopped the request; null when it did not.
        public string? StoppedBecause { get; private set; }

        // Stops the request, unless it ended already.
        public void Cancel(string because)
        {
            lock (_gate)
            {
                if (_disposed) return;
                StoppedBecause ??= because;
                Stop.Cancel();
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                // What still writes the body, or waits to, ends with the request.
                Stop.Cancel();
            }

            try
            {
                Body?.Writer.Complete();
                Body?.Reader.Complete();
            }
            catch (InvalidOperationException)
            {
                // A part was being written as the request ended: its write was just cancelled, and ends by itself.
            }

            Stop.Dispose();
            Window.Dispose();
            BodyGate.Dispose();
        }
    }
}
