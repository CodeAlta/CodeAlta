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

    /// <summary>Opens what a session of a machine showed last: gives the address a browser of this computer reads it at.</summary>
    [NeoRpcMethod("openPreview")]
    public async Task<MachinePreviewOpened> OpenPreviewAsync(MachinePreviewRequest request, CancellationToken cancellationToken)
    {
        if (Refuse(request?.ExpectedEpoch) is { } refused) return new(refused, null, null, null);
        if (request!.MachineId is not { Length: > 0 and <= 64 } id || request.SessionId is not { Length: > 0 and <= MaximumNameLength } sessionId) return new("invalid_request", null, null, null);
        if (PreviewBrowser is not { } browser) return new("unavailable", null, null, null);
        if (_fleet!.Find(id) is not { } host) return new("not_found", null, null, null);
        try
        {
            var shown = await host.ManageAsync((client, token) => client.ListPreviewsAsync(sessionId, token), changes: false, cancellationToken).ConfigureAwait(false);
            if (shown.Previews is not [var preview, ..]) return new("no_preview", null, null, null);
            return new("ok", browser.Show(PreviewSource(host, preview.Id)).AbsoluteUri, preview.Title, null);
        }
        catch (ObjectDisposedException) { return new(RemoteSessionHost.Describe(host.State), null, null, null); }
        catch (FleetException exception) { return new(exception.Error.Code is FleetErrorCodes.Forbidden ? "not_allowed" : exception.Error.Code, null, null, exception.Error.Message); }
        catch (Exception exception) when (exception is IOException or TimeoutException or HttpListenerException) { return new(RemoteSessionHost.MachineOfflineCode, null, null, exception.Message); }
    }

    // What answers the browser for a preview of a machine: each request goes to the machine, whose answer is read whole (a
    // machine sends at most the largest file a page is served). What goes wrong is a status the browser shows.
    internal static ArtifactPageSource PreviewSource(RemoteSessionHost host, string previewId)
        => async (request, origin, viewPath, cancellationToken) =>
        {
            try
            {
                using var answer = await host.ManageAsync((client, token) => client.SendPreviewRequestAsync(previewId, request.Head, request.Path, origin, viewPath, request.Accept,
                    request.Origin, token), changes: false, cancellationToken).ConfigureAwait(false);
                var body = request.Head ? null : await answer.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                return new((int)answer.StatusCode, answer.Content.Headers.ContentType?.ToString(),
                    [.. answer.Headers.SelectMany(static header => header.Value.Select(value => new KeyValuePair<string, string>(header.Key, value)))],
                    body, answer.Content.Headers.ContentLength ?? body?.Length);
            }
            catch (ObjectDisposedException) { return ArtifactPageAnswer.Of(503); }
            catch (FleetException exception)
            {
                return ArtifactPageAnswer.Of(exception.Error.Code switch
                {
                    FleetPreviewMethods.NotFound => 404,
                    FleetErrorCodes.Forbidden or FleetErrorCodes.Revoked or FleetErrorCodes.Unauthenticated => 403,
                    FleetErrorCodes.ServerBusy => 503,
                    _ => 502,
                });
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or FleetConnectionClosedException) { return ArtifactPageAnswer.Of(502); }
        };
}

/// <summary>Asks for what a session of a machine showed.</summary>
/// <param name="ExpectedEpoch">The host epoch the page knows.</param>
/// <param name="MachineId">The machine.</param>
/// <param name="SessionId">The session, as the machine names it.</param>
internal sealed record MachinePreviewRequest(string ExpectedEpoch, string MachineId, string SessionId);

/// <summary>A preview opened for a browser of this computer.</summary>
/// <param name="Status">
/// <c>ok</c>, <c>no_preview</c> (the session showed nothing, or the machine restarted since), <c>not_allowed</c> (this
/// computer may not open the previews of the machine), <c>machine_offline</c>, or the code the machine answered.
/// </param>
/// <param name="Url">The address the preview is read at, on this computer.</param>
/// <param name="Title">What the preview is called.</param>
/// <param name="Message">What the machine said, when it refused or failed.</param>
internal sealed record MachinePreviewOpened(string Status, string? Url, string? Title, string? Message);
