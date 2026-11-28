using System.Text.Json;
using CodeAlta.Artifacts;
using CodeAlta.Desktop.Artifacts;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <content>What the page of an artifact asks of the plugin its artifact carries (<c>artifact/plugin.invoke</c>).</content>
internal sealed partial class ArtifactsService
{
    /// <summary>The most calls of the pages of one copy that run at a time: a page that asks for more is told to wait.</summary>
    internal const int MaximumPageCalls = 8;

    // The calls that run, by the copy (`DesktopArtifactViews.CopyOf`): a page that is read again starts with a new
    // bridge, and the calls of the document before may still run.
    private readonly Dictionary<string, int> _pageCalls = new(DesktopArtifactViews.CopyNames);

    /// <summary>
    /// Calls a handler of the plugin an artifact carries, for the page of a view. The engine runs the code only of a
    /// copy that is a folder of a project or that a person trusted, as it is at the call: a view that was opened before
    /// a trust was taken back calls nothing.
    /// </summary>
    [NeoRpcMethod("invoke", TimeoutMilliseconds = 120_000)]
    public async Task<ArtifactInvokeResponse> InvokeAsync(ArtifactInvokeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view) return new(status);
        if (!ArtifactName.IsValid(request.Handler) || request.Input is { Length: > MaximumOperationJsonLength }) return new("invalid");
        JsonDocument? input = null;
        try
        {
            if (request.Input is { } text) input = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return new("invalid");
        }

        var copy = DesktopArtifactViews.CopyOf(view.Folder);
        lock (_pageCalls)
        {
            var running = _pageCalls.GetValueOrDefault(copy);
            if (running >= MaximumPageCalls) return new("busy");
            _pageCalls[copy] = running + 1;
        }

        try
        {
            using (input)
            {
                var place = await _places!.LocateAsync(view.Folder, cancellationToken).ConfigureAwait(false);
                var answer = await _artifacts!.InvokePageHandlerAsync(view.Folder, request.Handler, input?.RootElement.Clone(), place.OfProject, cancellationToken).ConfigureAwait(false);
                var output = answer?.GetRawText();
                // An answer the window does not carry is not given in part.
                return output is { Length: > MaximumOperationJsonLength } ? new("too_large") : new("ok", output);
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Nobody trusted the code of this copy, or its trust was taken back: nothing ran.
            return new("untrusted");
        }
        catch (KeyNotFoundException)
        {
            return new("unknown");
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            // The code of the artifact failed: the page is told that it did, and the log why (what a handler throws may
            // name files of this computer, which a page is not told).
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(exception, "A handler of the code of an artifact failed.");
            return new("failed");
        }
        finally
        {
            lock (_pageCalls)
            {
                if (_pageCalls.GetValueOrDefault(copy) is > 1 and var running) _pageCalls[copy] = running - 1;
                else _pageCalls.Remove(copy);
            }
        }
    }
}

/// <summary>A call of the page of an artifact to the plugin its artifact carries.</summary>
/// <param name="ExpectedEpoch">The epoch of the host the page started with.</param>
/// <param name="Token">The token of the view.</param>
/// <param name="Handler">The name of the handler.</param>
/// <param name="Input">What the page sent, as JSON; null for nothing.</param>
internal sealed record ArtifactInvokeRequest(string ExpectedEpoch, string Token, string Handler, string? Input);

/// <summary>What a handler of the plugin of an artifact answered.</summary>
/// <param name="Status">
/// <c>ok</c>; <c>untrusted</c> (the code of this copy does not run: nobody trusted it, or it has none that can be
/// read); <c>unknown</c> (no such handler); <c>busy</c> (too many calls of this copy run); <c>too_large</c> (the answer
/// is larger than the window carries); <c>invalid</c>; <c>failed</c> (the handler failed); or why the view is not there.
/// </param>
/// <param name="Output">What the handler answered, as JSON; null for nothing.</param>
internal sealed record ArtifactInvokeResponse(string Status, string? Output = null);
