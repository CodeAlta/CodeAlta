using CodeAlta.Artifacts;
using CodeAlta.Artifacts.Export;
using CodeAlta.Browser.Tools;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Artifacts;

/// <summary>
/// Exports the page of an artifact as a browser shows it: a PDF document as the browser prints the page, or a PNG image
/// of the whole page. The page is served from its artifact folder in a sealed loopback Chromium browser that can reach
/// nothing outside that folder.
/// </summary>
public sealed class PrintedArtifactExporter : IArtifactExporter
{
    /// <summary>The id of the PDF format.</summary>
    public const string PdfFormatId = "pdf";

    /// <summary>The id of the PNG format.</summary>
    public const string PngFormatId = "png";

    private readonly PagePrintKind _kind;

    private PrintedArtifactExporter(PagePrintKind kind) => _kind = kind;

    /// <summary>Gets the contribution of the exporter of PDF documents.</summary>
    public static ArtifactExporterContribution Pdf { get; } = new()
    {
        Id = PdfFormatId,
        DisplayName = "PDF document",
        Description = "The page as a web browser prints it. Needs a Chromium browser on this computer (Edge, Chrome).",
        FileExtension = ".pdf",
        MediaType = "application/pdf",
        Handler = new PrintedArtifactExporter(PagePrintKind.Pdf),
    };

    /// <summary>Gets the contribution of the exporter of PNG images.</summary>
    public static ArtifactExporterContribution Png { get; } = new()
    {
        Id = PngFormatId,
        DisplayName = "PNG image",
        Description = "A picture of the whole page, as a web browser shows it. Needs a Chromium browser on this computer (Edge, Chrome).",
        FileExtension = ".png",
        MediaType = "image/png",
        Handler = new PrintedArtifactExporter(PagePrintKind.Png),
    };

    /// <summary>Tells whether an artifact has a page this format prints: its entry is an HTML document.</summary>
    /// <param name="context">The artifact.</param>
    /// <returns>Whether it can be exported.</returns>
    public bool CanExport(ArtifactTypeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return SingleHtmlArtifactExporter.IsHtml(context.Manifest.Entry ?? ArtifactContent.IndexDocument);
    }

    /// <inheritdoc />
    /// <exception cref="InvalidDataException">The entry of the artifact is not an HTML document that can be read, this computer has no browser to print with, or the browser could not print the page.</exception>
    public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(output);
        var entry = context.Manifest.Entry ?? ArtifactContent.IndexDocument;
        if (!SingleHtmlArtifactExporter.IsHtml(entry)) throw new InvalidDataException($"The entry of the artifact, `{entry}`, is not an HTML document: this format prints an HTML page.");
        var (_, problems) = ArtifactFlowHtmlHelper.PrepareSealedSiteEntry(context.Folder, entry, context.Manifest.Card?.Title, cancellationToken);
        if (!PagePrinter.IsAvailable)
            throw new InvalidDataException("No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer: this format prints the page with one. Export it as a single HTML file instead.");

        var vendorRoot = ArtifactFlowHtmlHelper.ResolveShippedVendorRoot();
        var encodedEntry = ArtifactFlowHtmlHelper.EncodeSitePath(entry);
        var printOptions = new PagePrintOptions
        {
            ViewportWidth = 1280,
            ViewportHeight = 720,
            ColorScheme = _kind == PagePrintKind.Pdf ? "light" : null,
            PrintBackground = true,
        };

        byte[] printed;
        try
        {
            printed = await PagePrinter.PrintSealedSiteAsync(
                (_, relativePath, _) => ArtifactFlowHtmlHelper.ResolveSiteFile(context.Folder, vendorRoot, relativePath),
                encodedEntry,
                _kind,
                printOptions,
                PagePrinter.DefaultTimeout,
                cancellationToken).ConfigureAwait(false);
        }
        catch (PagePrintException exception)
        {
            throw new InvalidDataException(exception.Message, exception);
        }

        await output.WriteAsync(printed, cancellationToken).ConfigureAwait(false);
        return problems;
    }
}
