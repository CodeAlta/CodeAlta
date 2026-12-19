using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Slides.Compile;

namespace CodeAlta.Desktop.Artifacts;

/// <summary>Speaker-only slide metadata returned strictly to the authenticated Desktop presenter console (NEVER served on the audience route).</summary>
internal sealed record PresentationSpeakerSlide(
    string Id,
    string Title,
    int StepCount,
    string? NotesMarkdown,
    string Transition,
    string? PreviewUrl,
    int Width,
    int Height,
    string Mode);

/// <summary>Snapshot metadata for an active audience-safe presentation show.</summary>
internal sealed record PresentationShowSnapshot(
    string ShowId,
    string ArtifactToken,
    string FrozenRevision,
    int SlideCount,
    string AudienceUrl,
    IReadOnlyList<PresentationSpeakerSlide> Slides);

/// <summary>
/// Owns frozen, allowlisted audience-only presentation shows for <c>type: "slides"</c>. Compiles audience HTML directly
/// in memory (never writing to disk and never trusting stale <c>index.html</c> on disk), enforces per-show retained-byte
/// budgets during capture, and publishes atomically into <see cref="DesktopArtifactViews"/> only while the owner view is
/// live—physically excluding <c>deck.md</c>, <c>slides/*.md</c>, speaker notes, skipped slides, <c>review/</c>,
/// unreferenced assets, Desktop helper script, and host RPC.
/// </summary>
internal sealed class PresentationShowController
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private readonly DesktopArtifactViews _views;

    internal PresentationShowController(DesktopArtifactViews views)
    {
        ArgumentNullException.ThrowIfNull(views);
        _views = views;
    }

    /// <summary>
    /// Compiles and freezes an audience-only snapshot of a <c>slides</c> artifact view, refusing decks with fatal
    /// source errors, symbolic link assets, or media exceeding the per-show retained-byte budget. Returns null if the
    /// owning view was closed or evicted before publication.
    /// </summary>
    internal PresentationShowSnapshot? Start(DesktopArtifactView view, string revision)
    {
        ArgumentNullException.ThrowIfNull(view);

        var compiled = SlidesCompiler.Compile(view.Folder, writeOutputs: false);
        if (SlidesCompiler.HasFatalCompileError(compiled.Diagnostics))
            throw new InvalidDataException($"Cannot present deck with fatal source errors: {compiled.Diagnostics[0].Message}");

        var indexText = compiled.AudienceHtml;
        if (string.IsNullOrEmpty(indexText))
            throw new InvalidDataException("Compiled audience HTML was empty.");

        var indexBytes = Utf8.GetBytes(indexText);
        long capturedBytes = indexBytes.LongLength;
        if (capturedBytes > DesktopArtifactViews.MaximumAudienceShowBytes)
            throw new InvalidDataException($"Compiled audience HTML exceeds the {DesktopArtifactViews.MaximumAudienceShowBytes / (1024 * 1024)} MiB in-memory presentation budget.");

        var allowlisted = new Dictionary<string, (byte[] Bytes, string ContentType)>(StringComparer.Ordinal)
        {
            [ArtifactContent.IndexDocument] = (indexBytes, ArtifactContent.ContentTypeOf(ArtifactContent.IndexDocument)),
        };

        var referencedAssets = SlidesHtmlBundler.CollectReferencedAssets(indexText, string.Empty);
        foreach (var rel in referencedAssets)
        {
            if (!ArtifactPath.IsSafe(rel) || !SlidesHtmlBundler.IsAllowlistedAssetPath(rel))
                continue;

            // Resolve and read via ArtifactContent so parent-directory symlinks, file symlinks, and per-file limits are enforced.
            if (ArtifactContent.Resolve(view.Folder, rel) is not { } served)
                continue;

            var fileInfo = new FileInfo(served.FullPath);
            if (!fileInfo.Exists) continue;
            if (capturedBytes + fileInfo.Length > DesktopArtifactViews.MaximumAudienceShowBytes)
                throw new InvalidDataException($"Presentation media exceeds the {DesktopArtifactViews.MaximumAudienceShowBytes / (1024 * 1024)} MiB in-memory snapshot budget.");

            if (ArtifactContent.Read(view.Folder, served) is not { } bytes)
                continue;
            capturedBytes += bytes.LongLength;
            if (capturedBytes > DesktopArtifactViews.MaximumAudienceShowBytes)
                throw new InvalidDataException($"Presentation media exceeds the {DesktopArtifactViews.MaximumAudienceShowBytes / (1024 * 1024)} MiB in-memory snapshot budget.");

            allowlisted[rel] = (bytes, SlidesHtmlBundler.MimeTypeForExtension(Path.GetExtension(rel)));
        }

        // A board thumbnail must never load mutable draft HTML. Freeze only visible, freshly compiled
        // documents, after media: if the budget is tight the remaining slides use their title instead.
        var visible = compiled.Scene.Slides.Where(static slide => !slide.Skipped).ToArray();
        foreach (var slide in visible)
        {
            if (compiled.CompiledFiles is not { } files || !files.TryGetValue(slide.HtmlFile, out var bytes)
                || capturedBytes + bytes.LongLength > DesktopArtifactViews.MaximumAudienceShowBytes)
                continue;
            allowlisted[slide.HtmlFile] = (bytes, ArtifactContent.ContentTypeOf(slide.HtmlFile));
            capturedBytes += bytes.LongLength;
        }

        if (_views.TryOpenAudienceSnapshot(view.Token, view.Folder, revision, allowlisted) is not { } snapshot)
            return null;

        var speakerSlides = visible.Select(s => new PresentationSpeakerSlide(
            s.Id, s.Title, s.StepCount, s.NotesMarkdown, s.Transition,
            allowlisted.ContainsKey(s.HtmlFile) ? snapshot.Prefix + s.HtmlFile : null,
            compiled.Scene.CanvasWidth, compiled.Scene.CanvasHeight, s.Mode)).ToArray();

        return new PresentationShowSnapshot(snapshot.Token, view.Token, revision, speakerSlides.Length, snapshot.IndexUrl, speakerSlides);
    }

    /// <summary>Stops an active presentation show and immediately revokes its frozen audience URL.</summary>
    internal bool Stop(string showId)
        => !string.IsNullOrEmpty(showId) && _views.CloseAudienceSnapshot(showId);
}
