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
                        .Select(static s => new ArtifactPresentSpeakerSlideDto(s.Id, s.Title, s.StepCount, s.NotesMarkdown, s.Transition))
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

/// <summary>Speaker-console metadata for one visible slide (strictly returned to Desktop host; never on the audience route).</summary>
internal sealed record ArtifactPresentSpeakerSlideDto(
    string Id,
    string Title,
    int StepCount,
    string? NotesMarkdown,
    string Transition);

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
