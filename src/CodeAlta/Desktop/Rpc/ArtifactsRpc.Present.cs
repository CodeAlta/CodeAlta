using CodeAlta.Artifacts;
using CodeAlta.Desktop.Artifacts;
using NeoAstra.Rpc;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Rpc;

/// <content>Audience-safe presentation show start/stop RPC methods backed by <see cref="PresentationShowController"/>.</content>
internal sealed partial class ArtifactsService
{
    /// <summary>Starts a frozen, audience-only presentation snapshot for an open <c>slides</c> artifact view.</summary>
    [NeoRpcMethod("presentStart")]
    public ArtifactPresentStartResponse PresentStart(ArtifactViewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ArtifactOf(request.ExpectedEpoch, request.Token, out var status) is not { } view)
            return new(status);
        if (_present is null || _artifacts is null)
            return new("unavailable");

        try
        {
            var artifact = Of(view).Open(view.Folder);
            if (artifact.Manifest.Manifest is not { } manifest || !string.Equals(manifest.Type, "slides", StringComparison.OrdinalIgnoreCase))
                return new("unsupported");

            var rev = artifact.Revision ?? view.Revision ?? string.Empty;
            var show = _present.Start(view, rev);
            return new("ok", show.ShowId, show.FrozenRevision, show.SlideCount, show.AudienceUrl);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(ex, "Presentation show could not start.");
            return new("failed", Error: ex.Message);
        }
    }

    /// <summary>Stops an active presentation show and immediately revokes its audience route.</summary>
    [NeoRpcMethod("presentStop")]
    public ArtifactPresentStopResponse PresentStop(ArtifactPresentStopRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ExpectedEpoch != _epoch) return new("stale_epoch");
        if (_present is null) return new("unavailable");
        _present.Stop(request.ShowId);
        return new("ok");
    }
}

/// <summary>Result of starting a frozen audience-only presentation show.</summary>
internal sealed record ArtifactPresentStartResponse(
    string Status,
    string? ShowId = null,
    string? FrozenRevision = null,
    int? SlideCount = null,
    string? AudienceUrl = null,
    string? Error = null);

/// <summary>Request to stop an active presentation show and revoke its audience URL.</summary>
internal sealed record ArtifactPresentStopRequest(string ExpectedEpoch, string ShowId);

/// <summary>Result of stopping an active presentation show.</summary>
internal sealed record ArtifactPresentStopResponse(string Status);
