using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CodeAlta.Artifacts;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Fleet.NodeApi;

/// <summary>The methods and events of the previews of the sessions of a machine: what a session showed, opened from another computer.</summary>
public static class FleetPreviewMethods
{
    /// <summary>What a session showed (<see cref="FleetPreviewList"/>). View and Preview.</summary>
    public const string List = "preview.list";

    /// <summary>A file of the page of a preview; its body comes back as <see cref="HttpChunkEvent"/> then <see cref="HttpEndEvent"/>. View and Preview.</summary>
    public const string Http = "preview.http";

    /// <summary>Stops a request.</summary>
    public const string HttpCancel = "preview.http.cancel";

    /// <summary>A part of the body of the answer of a request.</summary>
    public const string HttpChunkEvent = "preview.http.chunk";

    /// <summary>The end of the answer of a request.</summary>
    public const string HttpEndEvent = "preview.http.end";

    /// <summary>The error of a preview no session the caller sees shows.</summary>
    public const string NotFound = "preview.not_found";
}

/// <summary>Asks what a session showed.</summary>
/// <param name="SessionId">The session.</param>
public sealed record FleetPreviewListParams(string SessionId);

/// <summary>What a session showed.</summary>
/// <param name="Id">The id of the preview.</param>
/// <param name="SessionId">The session.</param>
/// <param name="Title">What it is called.</param>
/// <param name="Kind"><c>artifact</c>, <c>document</c> for a plain document of a project, or <c>web</c> for a web app.</param>
/// <param name="ShownAt">When the session showed it last.</param>
/// <param name="Entry">
/// The document its page starts at, as a path below the page with forward slashes; null when there is none a page may load
/// now. For a web app, the path and the query it starts at, from <c>/</c>.
/// </param>
/// <param name="Origin">The origin of a web app on the machine, such as <c>http://localhost:5173</c>; null for the others.</param>
public sealed record FleetPreviewInfo(string Id, string SessionId, string Title, string Kind, DateTimeOffset ShownAt, string? Entry, string? Origin = null);

/// <summary>What a session showed, the last first.</summary>
/// <param name="Previews">The previews.</param>
public sealed record FleetPreviewList(IReadOnlyList<FleetPreviewInfo> Previews)
{
    /// <summary>Gets whether the session runs in a sandbox; absent on machines that did not check.</summary>
    public bool? Sandboxed { get; init; }
}

/// <summary>Asks for a file of the page of a preview.</summary>
/// <param name="RequestId">Its id, chosen by the caller.</param>
/// <param name="PreviewId">The preview.</param>
/// <param name="Method"><c>GET</c> or <c>HEAD</c>.</param>
/// <param name="Path">The path of the file below the page, still encoded as the browser sent it.</param>
/// <param name="ViewPath">
/// The path of the view on the computer of the browser, <c>/a/&lt;token&gt;/</c>: a page the machine makes for the answer
/// (a Markdown file shown as a page) loads the libraries of the host below it.
/// </param>
/// <param name="Accept">The <c>Accept</c> header of the request, or null.</param>
public sealed record FleetPreviewHttpRequest(string RequestId, string PreviewId, string Method, string Path, string ViewPath, string? Accept);

/// <summary>The start of the answer of a request: its body follows as events. The computer that asked gives the file its headers.</summary>
/// <param name="Status">200 with the file, else why there is none.</param>
/// <param name="ContentType">The type of the file, or null.</param>
/// <param name="Length">The length of the file when it is known, or null.</param>
public sealed record FleetPreviewHttpResponse(int Status, string? ContentType, long? Length);

/// <summary>A part of the body of an answer.</summary>
/// <param name="RequestId">The request.</param>
/// <param name="Sequence">Its order, from 0.</param>
/// <param name="Data">The bytes in base64.</param>
public sealed record FleetPreviewHttpChunk(string RequestId, long Sequence, string Data);

/// <summary>The end of an answer.</summary>
/// <param name="RequestId">The request.</param>
/// <param name="Count">How many parts were sent.</param>
/// <param name="Error">Why it ended early, or null.</param>
public sealed record FleetPreviewHttpEnd(string RequestId, long Count, string? Error);

/// <summary>Stops a request.</summary>
/// <param name="RequestId">The request.</param>
public sealed record FleetPreviewHttpCancel(string RequestId);

/// <summary>The JSON of the previews on the node API.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FleetPreviewListParams))]
[JsonSerializable(typeof(FleetPreviewList))]
[JsonSerializable(typeof(FleetPreviewHttpRequest))]
[JsonSerializable(typeof(FleetPreviewHttpResponse))]
[JsonSerializable(typeof(FleetPreviewHttpChunk))]
[JsonSerializable(typeof(FleetPreviewHttpEnd))]
[JsonSerializable(typeof(FleetPreviewHttpCancel))]
[JsonSerializable(typeof(FleetWebPreviewRequest))]
[JsonSerializable(typeof(FleetWebPreviewBody))]
[JsonSerializable(typeof(FleetWebPreviewAck))]
[JsonSerializable(typeof(FleetWebPreviewHead))]
[JsonSerializable(typeof(FleetEmpty))]
public sealed partial class FleetPreviewJsonContext : JsonSerializerContext;

// The previews of the sessions of the machine: what a session showed with `alta artifact open` (CodeAltaHost.Previews), which a
// device that may see the session and has Preview opens in the browser of its computer. That computer makes the page around
// the preview and the headers of every file itself, and asks the machine for the files only, as preview.http: the machine reads
// them from the folder the session showed, as it does for a browser of its own (ArtifactBrowserPages.FileOf): the files a
// page may load, and nothing a session did not show. No port is opened, and the caller names a preview, never a path of the
// machine. The body streams back as events, in parts that fit a frame.
public sealed partial class FleetNodeService
{
    internal const int PreviewChunkBytes = 256 * 1024;
    private const int MaxPreviewPathLength = 4096;

    // The most requests of one channel under way at once, the reading of their files included: beyond this, the caller retries
    // later. The files of pages and the requests to web apps are counted apart: a page that waits on an app holds no file back.
    internal const int MaxPreviewRequestsPerChannel = 16;

    // FileOf materializes a whole file. Only one such body per channel may be read or pumped at a time;
    // the other admitted requests wait without allocating their bodies.
    private readonly ConditionalWeakTable<FleetConnection, SemaphoreSlim> _previewFileSlots = new();
    private readonly Lock _previewGate = new();
    private readonly ConcurrentDictionary<(FleetConnection, string), CancellationTokenSource> _previewRequests = new();
    // Which of them are requests to web apps, and the channels whose end stops their requests.
    private readonly ConcurrentDictionary<(FleetConnection, string), byte> _webRequests = new();
    private readonly ConcurrentDictionary<FleetConnection, byte> _previewChannels = new();
    private readonly string? _previewLibraries = ArtifactLibraries.ShippedFolder();

    private void RegisterPreviews(FleetNodeCaller caller)
    {
        On(caller, FleetPreviewMethods.List, Access.Preview, FleetPreviewJsonContext.Default.FleetPreviewListParams, FleetPreviewJsonContext.Default.FleetPreviewList, PreviewListAsync);
        On(caller, FleetPreviewMethods.Http, Access.Preview, FleetPreviewJsonContext.Default.FleetPreviewHttpRequest, FleetPreviewJsonContext.Default.FleetPreviewHttpResponse,
            PreviewHttpAsync);
        // A channel stops its own requests only, whatever its rights now.
        On(caller, FleetPreviewMethods.HttpCancel, Access.Paired, FleetPreviewJsonContext.Default.FleetPreviewHttpCancel, FleetPreviewJsonContext.Default.FleetEmpty,
            PreviewHttpCancelAsync);
        RegisterWebPreviews(caller);
    }

    private async Task<FleetPreviewList> PreviewListAsync(FleetNodeCall call, FleetPreviewListParams parameters, CancellationToken cancellationToken)
    {
        var sessionId = (await RequireViewedSessionAsync(parameters.SessionId, cancellationToken).ConfigureAwait(false)).SessionId;
        if (!await MaySeeAsync(call, sessionId, cancellationToken).ConfigureAwait(false)) throw SessionNotFound(sessionId);
        var sandbox = await _host.RuntimeService.GetSessionSandboxAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (!ArtifactBrowserServer.ShowsSession(sandbox.IsSandboxed)) return new([]) { Sandboxed = true };
        return new([.. _host.Previews.Of(sessionId).Select(static preview => preview.WebApp is { } app
            ? new FleetPreviewInfo(preview.Id, preview.SessionId, preview.Title, "web", preview.ShownAt, app.Entry, app.Origin)
            : new FleetPreviewInfo(preview.Id, preview.SessionId, preview.Title, preview.Document is null ? "artifact" : "document", preview.ShownAt,
                preview.IsStillThere() ? ArtifactBrowserPages.Entry(preview.Folder, preview.Document)?.Path : null))]) { Sandboxed = false };
    }

    private async Task<FleetPreviewHttpResponse> PreviewHttpAsync(FleetNodeCall call, FleetPreviewHttpRequest parameters, CancellationToken cancellationToken)
    {
        if (parameters.RequestId is not { Length: > 0 and <= 64 } requestId) throw new FleetException(FleetErrorCodes.InvalidParams, null, "A request needs an id of 1 to 64 characters.");
        if (parameters.Method is not ("GET" or "HEAD")) throw new FleetException(FleetErrorCodes.Forbidden, null, "A preview answers GET and HEAD only.");
        // The view path is written into a page the machine makes: the path of a view of the computer that asks, and nothing else.
        if (parameters.Path is not { Length: <= MaxPreviewPathLength } path || parameters.ViewPath is not { } viewPath || !PreviewViewPath().IsMatch(viewPath))
            throw new FleetException(FleetErrorCodes.InvalidParams, null, "The address of the request is not one of a preview.");

        // The request holds its place from here on, the reading of its file included, and a stop that comes meanwhile finds it.
        var connection = call.Caller.Connection;
        var stop = ReservePreviewRequest(connection, requestId, web: false);
        var slot = _previewFileSlots.GetValue(connection, static _ => new SemaphoreSlim(1, 1));
        var ownsSlot = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, cancellationToken);
            await slot.WaitAsync(linked.Token).ConfigureAwait(false);
            ownsSlot = true;

            // A preview of a session the caller does not see is not shown to exist; one whose folder leads elsewhere since
            // the session showed it is not what was shown.
            if (_host.Previews.Find(parameters.PreviewId) is not { } preview
                || !await MayStillPreviewAsync(call, preview.SessionId, linked.Token).ConfigureAwait(false)
                || !preview.IsStillThere())
            {
                throw new FleetException(FleetPreviewMethods.NotFound, null, "No session of this machine shows this preview any more: ask its session to show it again.");
            }

            // The file is read off the handler of the channel, which serves the other calls meanwhile.
            var file = await Task.Run(() => ArtifactBrowserPages.FileOf(preview.Folder, preview.Document, _previewLibraries, viewPath, parameters.Method == "HEAD", path,
                parameters.Accept, preview.PhysicalFolder), linked.Token).ConfigureAwait(false);
            // The pump owns the slot and the request until the end event is queued.
            _ = Task.Run(() => PumpPreviewAnswerAsync(connection, requestId, file.Body ?? [], stop, slot), CancellationToken.None);
            return new(file.Status, file.ContentType, file.Length);
        }
        catch
        {
            if (ownsSlot) slot.Release();
            ReleasePreviewRequest(connection, requestId);
            stop.Dispose();
            throw;
        }
    }

    // Gives a request its place among those of its channel and of its kind (a file of a page, or a request to a web app),
    // and what stops it. The requests of a channel stop when it closes.
    private CancellationTokenSource ReservePreviewRequest(FleetConnection connection, string requestId, bool web)
    {
        var stop = new CancellationTokenSource();
        lock (_previewGate)
        {
            var ofTheKind = _previewRequests.Keys.Count(key => ReferenceEquals(key.Item1, connection) && _webRequests.ContainsKey(key) == web);
            var refused = ofTheKind >= MaxPreviewRequestsPerChannel
                ? new FleetException(FleetErrorCodes.ServerBusy, FleetErrorHints.Retry, $"This computer already has {MaxPreviewRequestsPerChannel} requests of previews under way: try again in a moment.")
                : !_previewRequests.TryAdd((connection, requestId), stop) ? new FleetException(FleetErrorCodes.InvalidParams, null, "A request with this id is under way.") : null;
            if (refused is not null)
            {
                stop.Dispose();
                throw refused;
            }

            if (web) _webRequests[(connection, requestId)] = 0;
            if (!_previewChannels.TryAdd(connection, 0)) return stop;
        }

        // Asked once for the channel, not at each request. A request that waits (on its app, on what its caller reads) is not
        // told otherwise that nobody listens any more.
        _ = connection.Completion.ContinueWith(_ =>
        {
            _previewChannels.TryRemove(connection, out byte _);
            foreach (var (key, request) in _previewRequests)
            {
                if (!ReferenceEquals(key.Item1, connection)) continue;
                try { request.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return stop;
    }

    private void ReleasePreviewRequest(FleetConnection connection, string requestId)
    {
        lock (_previewGate)
        {
            _previewRequests.TryRemove((connection, requestId), out _);
            _webRequests.TryRemove((connection, requestId), out _);
        }
    }

    private async Task PumpPreviewAnswerAsync(FleetConnection connection, string requestId, byte[] body, CancellationTokenSource stop, SemaphoreSlim slot)
    {
        try
        {
            long sequence = 0;
            string? error = null;
            try
            {
                stop.Token.ThrowIfCancellationRequested();
                for (var offset = 0; offset < body.Length; offset += PreviewChunkBytes)
                {
                    var chunk = new FleetPreviewHttpChunk(requestId, sequence, Convert.ToBase64String(body, offset, Math.Min(PreviewChunkBytes, body.Length - offset)));
                    await connection.SendEventAsync(new FleetEvent(FleetPreviewMethods.HttpChunkEvent,
                        JsonSerializer.SerializeToElement(chunk, FleetPreviewJsonContext.Default.FleetPreviewHttpChunk)), stop.Token).ConfigureAwait(false);
                    sequence++;
                }
            }
            catch (OperationCanceledException)
            {
                error = "cancelled";
            }
            catch (Exception exception) when (exception is IOException or FleetException or ObjectDisposedException)
            {
                error = "Could not send the preview file.";
            }

            await connection.SendEventAsync(new FleetEvent(FleetPreviewMethods.HttpEndEvent,
                JsonSerializer.SerializeToElement(new FleetPreviewHttpEnd(requestId, sequence, error), FleetPreviewJsonContext.Default.FleetPreviewHttpEnd))).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FleetException or ObjectDisposedException or IOException or OperationCanceledException)
        {
        }
        finally
        {
            slot.Release();
            ReleasePreviewRequest(connection, requestId);
            stop.Dispose();
        }
    }

    private Task<FleetEmpty> PreviewHttpCancelAsync(FleetNodeCall call, FleetPreviewHttpCancel parameters, CancellationToken cancellationToken)
    {
        if (_previewRequests.TryGetValue((call.Caller.Connection, parameters.RequestId ?? ""), out var stop))
        {
            try { stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        return Task.FromResult(new FleetEmpty());
    }

    // The whole value, and no line end after it.
    [GeneratedRegex(@"\A/a/[0-9a-f]{32}/\z", RegexOptions.CultureInvariant)]
    private static partial Regex PreviewViewPath();
}
