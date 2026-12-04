using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Slides.Compile;

namespace CodeAlta.Desktop.Artifacts;

/// <summary>Snapshot metadata for an active audience-safe presentation show.</summary>
internal sealed record PresentationShowSnapshot(
    string ShowId,
    string ArtifactToken,
    string FolderCopy,
    string FrozenRevision,
    int SlideCount,
    string AudienceUrl);

/// <summary>
/// Owns frozen, allowlisted audience-only presentation shows for <c>type: "slides"</c>. Compiles audience HTML directly
/// in memory (never writing to disk and never trusting stale <c>index.html</c> on disk) and snapshots ONLY that compiled
/// <c>index.html</c> plus referenced allowlisted <c>assets/</c> and <c>inputs/theme/</c> files via
/// <see cref="DesktopArtifactViews.OpenAudienceSnapshot"/>—physically excluding <c>deck.md</c>, <c>slides/*.md</c>,
/// speaker notes, skipped slides, <c>review/</c>, unreferenced assets, Desktop helper script, and host RPC.
/// </summary>
internal sealed class PresentationShowController
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DesktopArtifactViews _views;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PresentationShowSnapshot> _shows = new(StringComparer.Ordinal);

    internal PresentationShowController(DesktopArtifactViews views)
    {
        ArgumentNullException.ThrowIfNull(views);
        _views = views;
    }

    /// <summary>
    /// Compiles and freezes an audience-only snapshot of a <c>slides</c> artifact view, refusing decks with fatal
    /// source errors or symbolic link assets.
    /// </summary>
    internal PresentationShowSnapshot Start(DesktopArtifactView view, string revision)
    {
        ArgumentNullException.ThrowIfNull(view);

        var compiled = SlidesCompiler.Compile(view.Folder, writeOutputs: false);
        if (SlidesCompiler.HasFatalCompileError(compiled.Diagnostics))
            throw new InvalidDataException($"Cannot present deck with fatal source errors: {compiled.Diagnostics[0].Message}");

        var indexText = compiled.AudienceHtml;
        if (string.IsNullOrEmpty(indexText))
            throw new InvalidDataException("Compiled audience HTML was empty.");

        var indexBytes = Utf8.GetBytes(indexText);
        var allowlisted = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.Ordinal)
        {
            [ArtifactContent.IndexDocument] = (indexBytes, ArtifactContent.ContentTypeOf(ArtifactContent.IndexDocument)),
        };

        var referencedAssets = SlidesHtmlBundler.CollectReferencedAssets(indexText, string.Empty);
        foreach (var rel in referencedAssets)
        {
            if (!ArtifactPath.IsSafe(rel) || !SlidesHtmlBundler.IsAllowlistedAssetPath(rel))
                continue;

            // Resolve and read via ArtifactContent so parent-directory symlinks, file symlinks, and size limits are enforced.
            if (ArtifactContent.Resolve(view.Folder, rel) is not { } served)
                continue;
            if (ArtifactContent.Read(view.Folder, served) is not { } bytes)
                continue;

            allowlisted[rel] = (bytes, SlidesHtmlBundler.MimeTypeForExtension(Path.GetExtension(rel)));
        }

        var visibleCount = compiled.Scene.Slides.Count(static s => !s.Skipped);
        var snapshot = _views.OpenAudienceSnapshot(view.Folder, revision, allowlisted);
        var show = new PresentationShowSnapshot(
            snapshot.Token,
            view.Token,
            DesktopArtifactViews.CopyOf(view.Folder),
            revision,
            visibleCount,
            snapshot.IndexUrl);

        lock (_gate)
        {
            _shows[show.ShowId] = show;
        }

        return show;
    }

    /// <summary>Stops an active presentation show and immediately revokes its frozen audience URL.</summary>
    internal bool Stop(string showId)
    {
        if (string.IsNullOrEmpty(showId)) return false;
        var removed = _views.CloseAudienceSnapshot(showId);
        lock (_gate) _shows.Remove(showId);
        return removed;
    }

    /// <summary>Stops all active presentation shows belonging to a closed artifact view token.</summary>
    internal void StopForView(string artifactToken)
    {
        if (string.IsNullOrEmpty(artifactToken)) return;
        string[] toStop;
        lock (_gate)
        {
            toStop = _shows.Values.Where(s => string.Equals(s.ArtifactToken, artifactToken, StringComparison.Ordinal)).Select(static s => s.ShowId).ToArray();
            foreach (var id in toStop) _shows.Remove(id);
        }

        foreach (var id in toStop) _views.CloseAudienceSnapshot(id);
    }

    /// <summary>Stops all active presentation shows belonging to an artifact folder (e.g. when trust changes).</summary>
    internal void StopForFolder(string folder)
    {
        if (string.IsNullOrEmpty(folder)) return;
        var copy = DesktopArtifactViews.CopyOf(folder);
        string[] toStop;
        lock (_gate)
        {
            toStop = _shows.Values.Where(s => DesktopArtifactViews.CopyNames.Equals(s.FolderCopy, copy)).Select(static s => s.ShowId).ToArray();
            foreach (var id in toStop) _shows.Remove(id);
        }

        foreach (var id in toStop) _views.CloseAudienceSnapshot(id);
    }
}
