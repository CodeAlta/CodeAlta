using CodeAlta.Artifacts;

namespace CodeAlta.Plugins.Abstractions;

/// <summary>Shared document export formats backed by CodeAlta's unified browser/OpenXML export engine.</summary>
public enum ArtifactDocumentFormat
{
    /// <summary>Microsoft Word document (<c>.docx</c>).</summary>
    Docx,

    /// <summary>Microsoft PowerPoint presentation (<c>.pptx</c>).</summary>
    Pptx,

    /// <summary>Portable Document Format (<c>.pdf</c>).</summary>
    Pdf,
}

/// <summary>
/// Format metadata advertised by an <see cref="IArtifactDocumentSource"/> when binding a shared exporter to an
/// artifact type. Null properties keep the generic exporter's default value.
/// </summary>
public sealed record ArtifactDocumentFormatInfo
{
    /// <summary>Gets an optional type-specific display name for this format (for example, <c>PDF slides</c>).</summary>
    public string? DisplayName { get; init; }

    /// <summary>Gets an optional type-specific description of what the export keeps and loses.</summary>
    public string? Description { get; init; }

    /// <summary>Gets an optional JSON Schema (as text) describing the options accepted by this format for this artifact type.</summary>
    public string? OptionsSchema { get; init; }
}

/// <summary>
/// Optional interface implemented by an <see cref="IArtifactType"/> handler to supply exportable document content
/// (reflowable flow entries, fixed-canvas HTML pages, or print-ready HTML) to CodeAlta's shared <c>docx</c>,
/// <c>pptx</c>, and <c>pdf</c> exporters without reimplementing OpenXML or browser printing.
/// </summary>
public interface IArtifactDocumentSource
{
    /// <summary>
    /// Returns metadata for <paramref name="format"/> if this artifact type supports it through the shared export
    /// engine, or <see langword="null"/> when this source does not offer that format. Must be fast metadata-only
    /// inspection (no folder I/O, compilation, or browser launch).
    /// </summary>
    /// <param name="format">The shared document format being resolved.</param>
    /// <returns>Format metadata when supported, or <see langword="null"/> to omit the format.</returns>
    ArtifactDocumentFormatInfo? Describe(ArtifactDocumentFormat format);

    /// <summary>
    /// Prepares the audience-safe export document from the staged artifact copy in <paramref name="context"/>.
    /// </summary>
    /// <param name="format">The target document format.</param>
    /// <param name="context">The staged export copy, manifest, options, and progress callback.</param>
    /// <param name="cancellationToken">A token to cancel preparation.</param>
    /// <returns>The prepared document payload consumed by the shared export engine.</returns>
    ValueTask<ArtifactExportDocument> PrepareAsync(
        ArtifactDocumentFormat format,
        ArtifactExportContext context,
        CancellationToken cancellationToken);
}

/// <summary>
/// Base payload returned by <see cref="IArtifactDocumentSource.PrepareAsync"/> describing what the shared export
/// engine should convert to Word, PowerPoint, or PDF.
/// </summary>
public abstract record ArtifactExportDocument
{
    /// <summary>Gets non-fatal fidelity or bundling losses detected while preparing the export.</summary>
    public IReadOnlyList<ArtifactProblem> Losses { get; init; } = [];
}

/// <summary>
/// A reflowable HTML or Markdown entry file inside the staged artifact folder (for example, <c>index.html</c> or
/// <c>index.md</c>). Word exports it in semantic document flow; PDF prints it with normal pagination; PowerPoint
/// measures it into slides.
/// </summary>
/// <param name="RelativePath">Safe artifact-relative path to an HTML or Markdown entry inside the staged folder.</param>
public sealed record ArtifactFlowEntry(string RelativePath) : ArtifactExportDocument;

/// <summary>Logical canvas or paper dimensions in CSS pixels (at 96 CSS px/in for PDF, 6,350 EMU/px for Office).</summary>
/// <param name="WidthPx">Positive width in CSS pixels.</param>
/// <param name="HeightPx">Positive height in CSS pixels.</param>
public sealed record ArtifactCanvasSize(int WidthPx, int HeightPx);

/// <summary>One ordered, self-contained fixed-canvas HTML page (such as a slide, board, or poster).</summary>
/// <param name="Id">Stable unique page identifier within the document.</param>
/// <param name="BundledHtml">Self-contained UTF-8 HTML document for this page (with local media inlined).</param>
public sealed record ArtifactHtmlPage(string Id, ReadOnlyMemory<byte> BundledHtml)
{
    /// <summary>Gets an optional page title.</summary>
    public string? Title { get; init; }

    /// <summary>Gets optional authorized speaker/accompanying notes (only populated when explicitly requested).</summary>
    public string? NotesText { get; init; }

    /// <summary>Gets a value indicating whether the page is marked as skipped/hidden.</summary>
    public bool Skipped { get; init; }

    /// <summary>Gets an optional presentation transition name (such as <c>fade</c> or <c>magic</c>) for PowerPoint.</summary>
    public string? Transition { get; init; }
}

/// <summary>
/// Ordered fixed-canvas HTML pages measured by the shared browser engine and emitted as 1-page-per-canvas Word
/// (<c>.docx</c>), PowerPoint (<c>.pptx</c>), or PDF (<c>.pdf</c>) documents.
/// </summary>
/// <param name="Size">Logical canvas size shared by the pages.</param>
/// <param name="Pages">Ordered, audience-safe pages to export.</param>
public sealed record ArtifactCanvasPages(ArtifactCanvasSize Size, IReadOnlyList<ArtifactHtmlPage> Pages) : ArtifactExportDocument
{
    /// <summary>Gets an optional document title written into package properties.</summary>
    public string? Title { get; init; }

    /// <summary>Gets an optional BCP-47 language tag (defaults to <c>en-US</c>).</summary>
    public string? Lang { get; init; }

    /// <summary>Gets the optional export fidelity profile (<c>editable</c>, <c>visual-copy</c>, or <c>strict</c>).</summary>
    public string? Profile { get; init; }

    /// <summary>Gets a value indicating whether authorized notes on pages should be emitted.</summary>
    public bool IncludeNotes { get; init; }

    /// <summary>Gets a value indicating whether pages marked <see cref="ArtifactHtmlPage.Skipped"/> should be included.</summary>
    public bool IncludeSkipped { get; init; }
}

/// <summary>
/// One already-composed, print-paginated self-contained HTML document for exact-paper vector PDF export.
/// Valid for <see cref="ArtifactDocumentFormat.Pdf"/>.
/// </summary>
/// <param name="Paper">Logical page dimensions mapped at 96 CSS px/in with zero margins.</param>
/// <param name="BundledHtml">Self-contained UTF-8 print HTML document.</param>
public sealed record ArtifactPrintHtml(ArtifactCanvasSize Paper, ReadOnlyMemory<byte> BundledHtml) : ArtifactExportDocument;
