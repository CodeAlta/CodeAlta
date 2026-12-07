using System.Net;
using CodeAlta.Artifacts;
using CodeAlta.Desktop.Fleet;
using CodeAlta.Fleet.Client;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// The previews of the sessions of another machine (<c>doc/fleet/sessions-across-machines.md</c>): what a session showed
/// there with <c>alta artifact open</c>, opened in a browser of this computer. The server that shows the artifacts of this
/// computer to a browser (<see cref="ArtifactBrowserServer"/>) gives the requests of the page to the machine, over the
/// channel its sessions are driven on: no port of the machine is reached, and the machine names what it shows.
/// </summary>
internal sealed partial class MachinesService
{
    /// <summary>Gets what shows a preview to a browser of this computer; null when the service opens none.</summary>
    internal ArtifactBrowserServer? PreviewBrowser { get; init; }

    /// <summary>Gets what shows the web app of a preview to a browser of this computer, on a port of its own; null when the service opens none.</summary>
    internal WebPreviewServer? WebPreviews { get; init; }

    /// <summary>Lists what a session of a machine showed, the last first: the previews a browser of this computer can open.</summary>
    [NeoRpcMethod("previews")]
    public async Task<MachinePreviewList> PreviewsAsync(MachinePreviewRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return new(refused, null, []);
        if (request!.MachineId is not { Length: > 0 and <= 64 } id || request.SessionId is not { Length: > 0 and <= MaximumNameLength } sessionId) return new("invalid_request", null, []);
        if (_fleet!.Find(id) is not { } host) return new("not_found", null, []);
        try
        {
            var shown = await ShownAsync(host, sessionId, cancellationToken).ConfigureAwait(false);
            return new("ok", null, [.. shown.Select(static preview => new MachinePreviewItem(preview.Id, preview.Title, preview.Kind))]);
        }
        catch (ObjectDisposedException) { return new(RemoteSessionHost.Describe(host.State), null, []); }
        catch (FleetException exception) { return new(exception.Error.Code is FleetErrorCodes.Forbidden ? "not_allowed" : exception.Error.Code, exception.Error.Message, []); }
        catch (Exception exception) when (exception is IOException or TimeoutException) { return new(RemoteSessionHost.MachineOfflineCode, exception.Message, []); }
    }

    /// <summary>
    /// Opens what a session of a machine showed, the preview the request names or else the last one: gives the address a
    /// browser of this computer reads it at.
    /// </summary>
    [NeoRpcMethod("openPreview")]
    public async Task<MachinePreviewOpened> OpenPreviewAsync(MachinePreviewRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return new(refused, null, null, null);
        if (request!.MachineId is not { Length: > 0 and <= 64 } id || request.SessionId is not { Length: > 0 and <= MaximumNameLength } sessionId
            || request.PreviewId is { Length: 0 or > 64 })
        {
            return new("invalid_request", null, null, null);
        }

        if (PreviewBrowser is not { } browser) return new("unavailable", null, null, null);
        if (_fleet!.Find(id) is not { } host) return new("not_found", null, null, null);
        try
        {
            var shown = await ShownAsync(host, sessionId, cancellationToken).ConfigureAwait(false);
            if ((request.PreviewId is { } asked ? shown.FirstOrDefault(preview => preview.Id == asked) : shown.FirstOrDefault()) is not { } preview) return new("no_preview", null, null, null);
            if (preview.Kind == WebKind)
            {
                // A web app has a port of this computer of its own: its address, its origin and its links are those of the app.
                // The port is the one of the server on its machine, whichever preview shows it: shown again after the machine
                // restarted, or by another session, the app is at the address a browser already has.
                if (WebPreviews is not { } web) return new("unavailable", null, null, null);
                return new("ok", web.Show($"{id}/{preview.Origin}", new Uri(preview.Origin!), preview.Entry!, WebSource(host, preview.Id)).AbsoluteUri, preview.Title, null);
            }

            return new("ok", browser.Show(PreviewSource(host, preview.Id), new(preview.Entry!, preview.Title)).AbsoluteUri, preview.Title, null);
        }
        catch (ObjectDisposedException) { return new(RemoteSessionHost.Describe(host.State), null, null, null); }
        catch (FleetException exception) { return new(exception.Error.Code is FleetErrorCodes.Forbidden ? "not_allowed" : exception.Error.Code, null, null, exception.Error.Message); }
        catch (Exception exception) when (exception is IOException or TimeoutException or HttpListenerException) { return new(RemoteSessionHost.MachineOfflineCode, null, null, exception.Message); }
    }

    // What a session showed that has a document to start at, the last first: the others are of a folder that is gone, or
    // changed since. What the machine says is bounded before it is shown or named in a page, and a kind this computer
    // does not know how to open (one a newer machine shows) is not offered.
    private static async Task<FleetPreviewInfo[]> ShownAsync(RemoteSessionHost host, string sessionId, CancellationToken cancellationToken)
    {
        var shown = await host.ManageAsync((client, token) => client.ListPreviewsAsync(sessionId, token), changes: false, cancellationToken).ConfigureAwait(false);
        return [.. (shown.Previews ?? []).Where(static preview => preview is { Id: { Length: > 0 and <= 64 }, Entry: { Length: > 0 and <= MaximumLinkLength },
            Title: { Length: > 0 and <= SessionPreviews.MaximumTitleLength }, Kind: "artifact" or "document" or WebKind } && (preview.Kind != WebKind || IsWebApp(preview)))];
    }

    private const string WebKind = "web";

    // A web app a machine names: an origin of its loopback and a path, and nothing else an address could hold.
    private static bool IsWebApp(FleetPreviewInfo preview)
        => preview.Origin is { Length: > 0 and <= 64 } origin && Uri.TryCreate(origin, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" && address.IsLoopback
           && address.UserInfo.Length == 0 && address.PathAndQuery == "/" && address.Fragment.Length == 0
           && preview.Entry is { Length: <= SessionWebApp.MaximumEntryLength } entry && entry[0] == '/' && !entry.AsSpan().ContainsAnyInRange('\0', ' ');

    // What asks the web app of a preview for a browser of this computer. What goes wrong is an answer that says so.
    internal static WebPreviewSource WebSource(RemoteSessionHost host, string previewId)
        => async (request, cancellationToken) =>
        {
            try
            {
                var answer = await host.ManageAsync((client, token) => client.SendWebPreviewRequestAsync(previewId, request.Method, request.Target,
                    [.. request.Headers.Select(static header => new FleetPreviewHeader(header.Key, header.Value))], request.Body, token), changes: false, cancellationToken).ConfigureAwait(false);
                return new WebPreviewAnswer(answer.Status, [.. answer.Headers.Select(static header => new KeyValuePair<string, string>(header.Name, header.Value))], answer.Body);
            }
            catch (ObjectDisposedException) { return WebPreviewAnswer.Of(503, "The machine of this web app is not connected."); }
            catch (FleetException exception)
            {
                return exception.Error.Code switch
                {
                    FleetPreviewMethods.NotFound => WebPreviewAnswer.Of(404, "This web app is not shown any more: its server ended. Ask its session to start it and show it again."),
                    FleetErrorCodes.Forbidden or FleetErrorCodes.Revoked or FleetErrorCodes.Unauthenticated => WebPreviewAnswer.Of(403, "This computer may not open the previews of the machine."),
                    FleetErrorCodes.ServerBusy => WebPreviewAnswer.Of(503, "The machine has too many requests of previews under way: try again."),
                    _ => WebPreviewAnswer.Of(502, "The machine refused the request: " + exception.Error.Message),
                };
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or FleetConnectionClosedException)
            {
                return WebPreviewAnswer.Of(502, exception.Message);
            }
        };

    // What gives the browser the files of a preview of a machine: each one is asked of the machine and read whole, up to
    // the largest file a page is served: a machine that sends more is not read further. What goes wrong is a status.
    internal static ArtifactPageSource PreviewSource(RemoteSessionHost host, string previewId)
        => async (head, path, accept, viewPath, cancellationToken) =>
        {
            try
            {
                using var answer = await host.ManageAsync((client, token) => client.SendPreviewRequestAsync(previewId, head, path, viewPath, accept, token), changes: false,
                    cancellationToken).ConfigureAwait(false);
                if (answer.Content.Headers.ContentLength > ArtifactContent.MaximumServedBytes) return ArtifactPageFile.Of(502);
                byte[]? body = null;
                if (!head)
                {
                    await using var stream = await answer.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    using var read = new MemoryStream();
                    var buffer = new byte[81920];
                    int count;
                    while ((count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        if (read.Length + count > ArtifactContent.MaximumServedBytes) return ArtifactPageFile.Of(502);
                        read.Write(buffer, 0, count);
                    }

                    body = read.ToArray();
                }

                return new((int)answer.StatusCode, answer.Content.Headers.ContentType?.ToString(), body, body?.Length ?? answer.Content.Headers.ContentLength);
            }
            catch (ObjectDisposedException) { return ArtifactPageFile.Of(503); }
            catch (FleetException exception)
            {
                return ArtifactPageFile.Of(exception.Error.Code switch
                {
                    FleetPreviewMethods.NotFound => 404,
                    FleetErrorCodes.Forbidden or FleetErrorCodes.Revoked or FleetErrorCodes.Unauthenticated => 403,
                    FleetErrorCodes.ServerBusy => 503,
                    _ => 502,
                });
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or FleetConnectionClosedException) { return ArtifactPageFile.Of(502); }
        };
}

/// <summary>Asks for what a session of a machine showed.</summary>
/// <param name="ExpectedEpoch">The host epoch the page knows.</param>
/// <param name="MachineId">The machine.</param>
/// <param name="SessionId">The session, as the machine names it.</param>
/// <param name="PreviewId">The preview to open; null for the last one the session showed.</param>
internal sealed record MachinePreviewRequest(string ExpectedEpoch, string MachineId, string SessionId, string? PreviewId = null);

/// <summary>What a session of a machine showed.</summary>
/// <param name="Status"><c>ok</c>, <c>not_allowed</c>, <c>machine_offline</c>, or the code the machine answered.</param>
/// <param name="Message">What the machine said, when it refused or failed.</param>
/// <param name="Previews">The previews, the last one first.</param>
internal sealed record MachinePreviewList(string Status, string? Message, MachinePreviewItem[] Previews);

/// <summary>One thing a session showed.</summary>
/// <param name="Id">The id of the preview.</param>
/// <param name="Title">What it is called.</param>
/// <param name="Kind"><c>artifact</c>, <c>document</c> for a plain page of a project, or <c>web</c> for a web app.</param>
internal sealed record MachinePreviewItem(string Id, string Title, string Kind);

/// <summary>A preview opened for a browser of this computer.</summary>
/// <param name="Status">
/// <c>ok</c>, <c>no_preview</c> (the session showed nothing, or the machine restarted since), <c>not_allowed</c> (this
/// computer may not open the previews of the machine), <c>machine_offline</c>, or the code the machine answered.
/// </param>
/// <param name="Url">The address the preview is read at, on this computer.</param>
/// <param name="Title">What the preview is called.</param>
/// <param name="Message">What the machine said, when it refused or failed.</param>
internal sealed record MachinePreviewOpened(string Status, string? Url, string? Title, string? Message);
