using CodeAlta.Artifacts;
using CodeAlta.Browser;
using CodeAlta.Browser.Launch;
using CodeAlta.Browser.Tools;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Artifacts;

/// <summary>
/// Exports the page of an artifact as a browser shows it: a PDF document as the browser prints the page, or a PNG image
/// of the whole page. The page is first made one document that holds its files (<see cref="SingleHtmlDocument"/>), then
/// printed by a Chromium browser of this computer, started for it alone and let reach nothing but that document.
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
        var document = SingleHtmlDocument.Build(context.Folder, entry, cancellationToken: cancellationToken);
        if (PagePrinter.FindBrowser() is not { } browser)
            throw new InvalidDataException("No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer: this format prints the page with one. Export it as a single HTML file instead.");
        using var html = new MemoryStream();
        document.WriteTo(html);
        byte[] printed;
        try
        {
            printed = await PagePrinter.PrintAsync(browser, html.GetBuffer().AsMemory(0, (int)html.Length), _kind, PagePrinter.DefaultTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is BrowserLaunchException or BrowserToolException or TimeoutException)
        {
            throw new InvalidDataException($"The browser {browser.Name} could not print the page: {exception.Message}", exception);
        }

        await output.WriteAsync(printed, cancellationToken).ConfigureAwait(false);
        return document.Problems;
    }
}
