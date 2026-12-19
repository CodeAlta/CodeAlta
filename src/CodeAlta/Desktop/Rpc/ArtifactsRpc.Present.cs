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
            var service = Of(view);
            // Retry once if a concurrent edit lands between revision capture and snapshot publication so HTML and media
            // are guaranteed to come from the exact same revision.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var before = service.Open(view.Folder);
                if (before.Manifest.Manifest is not { } manifest || !string.Equals(manifest.Type, "slides", StringComparison.OrdinalIgnoreCase))
                    return new("unsupported");

                var revBefore = before.Revision ?? view.Revision ?? string.Empty;
                var show = _present.Start(view, revBefore);
                if (show is null)
                    return new("closed");

                var after = service.Open(view.Folder);
                if (string.Equals(after.Revision ?? string.Empty, revBefore, StringComparison.Ordinal))
                {
                    var slides = show.Slides
                        .Select(static s => new ArtifactPresentSpeakerSlideDto(s.Id, s.Title, s.StepCount, s.NotesMarkdown, s.Transition,
                            s.PreviewUrl, s.Width, s.Height, s.Mode))
                        .ToArray();
                    return new("ok", show.ShowId, show.FrozenRevision, show.SlideCount, show.AudienceUrl, Slides: slides);
                }

                // Artifact changed mid-capture: immediately revoke the mixed-revision snapshot and retry once.
                _present.Stop(show.ShowId);
            }

            return new("changed", Error: "The deck changed while starting presentation; try again.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            if (LogManager.IsInitialized) LogManager.GetLogger(LogName).Warn(ex, "Presentation show could not start.");
            return new("failed", Error: ex.Message);
        }
    }

    /// <summary>Stops an active presentation show, closes any separate audience window, and immediately revokes its audience route.</summary>
    [NeoRpcMethod("presentStop")]
    public async Task<ArtifactPresentStopResponse> PresentStopAsync(ArtifactPresentStopRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ExpectedEpoch != _epoch) return new("stale_epoch");
        if (_present is null) return new("unavailable");
        _present.Stop(request.ShowId);
        if (_windows is not null)
        {
            try { await _windows.CloseAudienceWindowAsync(request.ShowId).ConfigureAwait(false); } catch { }
        }
        return new("ok");
    }

    /// <summary>Lists connected OS displays so the presenter can pick an external audience screen.</summary>
    [NeoRpcMethod("presentDisplays")]
    public async Task<ArtifactPresentDisplaysResponse> PresentDisplaysAsync(ArtifactPresentDisplaysRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ExpectedEpoch != _epoch) return new("stale_epoch");
        if (_windows is null) return new("unavailable");
        var displays = await _windows.DisplaysAsync().ConfigureAwait(false);
        var list = displays.Select(static d => new ArtifactPresentDisplayDto(d.Id, d.Name, d.IsPrimary)).ToArray();
        return new("ok", list);
    }

    /// <summary>Opens a separate RPC-free audience OS window for an active presentation show.</summary>
    [NeoRpcMethod("presentOpenAudienceWindow")]
    public async Task<ArtifactPresentOpenWindowResponse> PresentOpenAudienceWindowAsync(ArtifactPresentOpenWindowRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ExpectedEpoch != _epoch) return new("stale_epoch");
        if (_present is null || _windows is null) return new("unavailable");
        if (string.IsNullOrWhiteSpace(request.ShowId) || string.IsNullOrWhiteSpace(request.AudienceUrl))
            return new("invalid", Error: "Missing showId or audienceUrl.");
        if (!request.AudienceUrl.StartsWith("artifact://", StringComparison.OrdinalIgnoreCase)
            || !request.AudienceUrl.Contains("/p/", StringComparison.Ordinal))
            return new("invalid", Error: "Audience window may only navigate to a frozen /p/ audience route.");

        var (opened, displayId, error) = await _windows.OpenAudienceWindowAsync(
            request.ShowId,
            request.Title ?? "Presentation",
            request.AudienceUrl,
            request.DisplayId,
            revokedId => _present.Stop(revokedId)).ConfigureAwait(false);

        return opened ? new("ok", displayId) : new("failed", Error: error ?? "Could not open audience window.");
    }

    /// <summary>Sends a control command to the separate RPC-free audience window and returns its acknowledged state JSON.</summary>
    [NeoRpcMethod("presentCommand")]
    public async Task<ArtifactPresentCommandResponse> PresentCommandAsync(ArtifactPresentCommandRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ExpectedEpoch != _epoch) return new("stale_epoch");
        if (_windows is null) return new("unavailable");
        var stateJson = await _windows.SendAudienceCommandAsync(request.ShowId, request.CommandJson, cancellationToken).ConfigureAwait(false);
        return stateJson is null ? new("closed") : new("ok", stateJson);
    }
}

/// <summary>Speaker-console metadata for one visible slide (strictly returned to Desktop host; never on the audience route).</summary>
internal sealed record ArtifactPresentSpeakerSlideDto(
    string Id,
    string Title,
    int StepCount,
    string? NotesMarkdown,
    string Transition,
    string? PreviewUrl,
    int Width,
    int Height,
    string Mode);

/// <summary>Result of starting a frozen audience-only presentation show.</summary>
internal sealed record ArtifactPresentStartResponse(
    string Status,
    string? ShowId = null,
    string? FrozenRevision = null,
    int? SlideCount = null,
    string? AudienceUrl = null,
    string? Error = null,
    IReadOnlyList<ArtifactPresentSpeakerSlideDto>? Slides = null);

/// <summary>Request to stop an active presentation show and revoke its audience URL.</summary>
internal sealed record ArtifactPresentStopRequest(string ExpectedEpoch, string ShowId);

/// <summary>Result of stopping an active presentation show.</summary>
internal sealed record ArtifactPresentStopResponse(string Status);

internal sealed record ArtifactPresentDisplaysRequest(string ExpectedEpoch);
internal sealed record ArtifactPresentDisplayDto(string Id, string Name, bool IsPrimary);
internal sealed record ArtifactPresentDisplaysResponse(string Status, IReadOnlyList<ArtifactPresentDisplayDto>? Displays = null);
internal sealed record ArtifactPresentOpenWindowRequest(string ExpectedEpoch, string ShowId, string AudienceUrl, string? Title = null, string? DisplayId = null);
internal sealed record ArtifactPresentOpenWindowResponse(string Status, string? DisplayId = null, string? Error = null);
internal sealed record ArtifactPresentCommandRequest(string ExpectedEpoch, string ShowId, string CommandJson);
internal sealed record ArtifactPresentCommandResponse(string Status, string? StateJson = null);
