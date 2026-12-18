using System.Globalization;
using System.Text;
using System.Text.Json;
using AngleSharp.Html.Parser;
using CodeAlta.Artifacts;
using CodeAlta.Browser.Tools;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Artifacts.Export;

/// <summary>
/// Semantic flow backend used by <see cref="ArtifactDocumentExportEngine"/> to convert reflowable HTML or Markdown
/// <see cref="ArtifactFlowEntry"/> documents into flowing Word (<c>.docx</c>) documents.
/// </summary>
public interface IArtifactFlowDocxBackend
{
    /// <summary>Returns whether this backend can export <paramref name="entry"/> as a flowing Word document.</summary>
    bool CanExportFlow(string entry);

    /// <summary>Writes the flowing Word document for <paramref name="entry"/> in <paramref name="folder"/> to <paramref name="output"/>.</summary>
    ValueTask<IReadOnlyList<ArtifactProblem>> ExportFlowAsync(
        string folder,
        string entry,
        Stream output,
        CancellationToken cancellationToken);
}

/// <summary>
/// Unified headless document export engine shared across all artifact types for <c>docx</c>, <c>pptx</c>, and
/// <c>pdf</c>. Works out of the box for any plain HTML or Markdown artifact, and binds seamlessly to any
/// <see cref="IArtifactType"/> implementing <see cref="IArtifactDocumentSource"/>.
/// </summary>
public static class ArtifactDocumentExportEngine
{
    /// <summary>Format id for Word documents (<c>docx</c>).</summary>
    public const string DocxFormatId = "docx";

    /// <summary>Format id for PowerPoint decks (<c>pptx</c>).</summary>
    public const string PptxFormatId = "pptx";

    /// <summary>Format id for PDF documents (<c>pdf</c>).</summary>
    public const string PdfFormatId = "pdf";

    private const int MinCanvasPx = 120;
    private const int MaxCanvasPx = 8192;
    private const int MaxCanvasPages = 500;
    private const long MaxTotalHtmlBytes = 128L * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Creates the generic <c>docx</c> exporter contribution backed by this engine and <paramref name="flowBackend"/>.</summary>
    public static ArtifactExporterContribution CreateDocxContribution(IArtifactFlowDocxBackend flowBackend)
    {
        ArgumentNullException.ThrowIfNull(flowBackend);
        var defaultContribution = new ArtifactExporterContribution
        {
            Id = DocxFormatId,
            DisplayName = "Word document",
            Description = "The page as a Word document: headings, text, lists, tables, links and images, or fixed-canvas pages for visual artifact types.",
            FileExtension = ".docx",
            MediaType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            Handler = new SharedDocumentExporter(ArtifactDocumentFormat.Docx, source: null, flowBackend),
            BindDocumentSource = source => Bind(ArtifactDocumentFormat.Docx, source, flowBackend),
        };
        return defaultContribution;
    }

    /// <summary>Creates the generic <c>pptx</c> exporter contribution backed by this engine.</summary>
    public static ArtifactExporterContribution CreatePptxContribution()
    {
        return new ArtifactExporterContribution
        {
            Id = PptxFormatId,
            DisplayName = "PowerPoint deck",
            Description = "Browser-measured editable PowerPoint slides matching the artifact layout (needs a local Chromium browser for visual HTML measurement).",
            FileExtension = ".pptx",
            MediaType = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            Handler = new SharedDocumentExporter(ArtifactDocumentFormat.Pptx, source: null, flowBackend: null),
            BindDocumentSource = source => Bind(ArtifactDocumentFormat.Pptx, source, flowBackend: null),
        };
    }

    /// <summary>Creates the generic <c>pdf</c> exporter contribution backed by this engine.</summary>
    public static ArtifactExporterContribution CreatePdfContribution()
    {
        return new ArtifactExporterContribution
        {
            Id = PdfFormatId,
            DisplayName = "PDF document",
            Description = "The artifact as a web browser prints it. Needs a Chromium browser on this computer (Edge, Chrome).",
            FileExtension = ".pdf",
            MediaType = "application/pdf",
            Handler = new SharedDocumentExporter(ArtifactDocumentFormat.Pdf, source: null, flowBackend: null),
            BindDocumentSource = source => Bind(ArtifactDocumentFormat.Pdf, source, flowBackend: null),
        };
    }

    private static ArtifactExporterContribution? Bind(
        ArtifactDocumentFormat format,
        IArtifactDocumentSource source,
        IArtifactFlowDocxBackend? flowBackend)
    {
        var info = source.Describe(format);
        if (info is null) return null;
        return format switch
        {
            ArtifactDocumentFormat.Docx => new ArtifactExporterContribution
            {
                Id = DocxFormatId,
                DisplayName = info.DisplayName ?? "Word document",
                Description = info.Description ?? "The artifact exported as a Word document.",
                FileExtension = ".docx",
                MediaType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                OptionsSchema = info.OptionsSchema,
                Handler = new SharedDocumentExporter(ArtifactDocumentFormat.Docx, source, flowBackend),
            },
            ArtifactDocumentFormat.Pptx => new ArtifactExporterContribution
            {
                Id = PptxFormatId,
                DisplayName = info.DisplayName ?? "PowerPoint deck",
                Description = info.Description ?? "The artifact exported as an editable PowerPoint deck.",
                FileExtension = ".pptx",
                MediaType = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
                OptionsSchema = info.OptionsSchema,
                Handler = new SharedDocumentExporter(ArtifactDocumentFormat.Pptx, source, flowBackend: null),
            },
            ArtifactDocumentFormat.Pdf => new ArtifactExporterContribution
            {
                Id = PdfFormatId,
                DisplayName = info.DisplayName ?? "PDF document",
                Description = info.Description ?? "The artifact exported as a PDF document.",
                FileExtension = ".pdf",
                MediaType = "application/pdf",
                OptionsSchema = info.OptionsSchema,
                Handler = new SharedDocumentExporter(ArtifactDocumentFormat.Pdf, source, flowBackend: null),
            },
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };
    }

    /// <summary>Exports a prepared <see cref="ArtifactExportDocument"/> directly into <paramref name="output"/>.</summary>
    public static async ValueTask<IReadOnlyList<ArtifactProblem>> ExportDocumentAsync(
        ArtifactDocumentFormat format,
        ArtifactExportDocument document,
        ArtifactExportContext context,
        Stream output,
        IArtifactFlowDocxBackend? flowBackend,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();

        return document switch
        {
            ResolvedCanvasDocument resolved => await ExportResolvedCanvasAsync(format, resolved, context, output, cancellationToken).ConfigureAwait(false),
            ArtifactCanvasPages canvasPages => await ExportCanvasPagesAsync(format, canvasPages, context, output, cancellationToken).ConfigureAwait(false),
            ArtifactPrintHtml printHtml => await ExportPrintHtmlAsync(format, printHtml, context, output, cancellationToken).ConfigureAwait(false),
            ArtifactFlowEntry flowEntry => await ExportFlowEntryAsync(format, flowEntry, context, output, flowBackend, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidDataException($"Unsupported export document payload `{document.GetType().Name}` for format `{format}`."),
        };
    }

    private static async ValueTask<IReadOnlyList<ArtifactProblem>> ExportResolvedCanvasAsync(
        ArtifactDocumentFormat format,
        ResolvedCanvasDocument resolved,
        ArtifactExportContext context,
        Stream output,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ArtifactProblem> writerLosses;
        switch (format)
        {
            case ArtifactDocumentFormat.Pptx:
                context.ReportProgress?.Invoke(new ArtifactExportProgress("Building PowerPoint deck…", resolved.Deck.Slides.Count, Math.Max(1, resolved.Deck.Slides.Count)));
                writerLosses = await new OpenXmlPptxWriter()
                    .WriteAsync(resolved.Deck, resolved.PptxOptions ?? new CanvasPptxOptions(), output, cancellationToken)
                    .ConfigureAwait(false);
                break;
            case ArtifactDocumentFormat.Docx:
                context.ReportProgress?.Invoke(new ArtifactExportProgress("Building Word document…", resolved.Deck.Slides.Count, Math.Max(1, resolved.Deck.Slides.Count)));
                writerLosses = await new OpenXmlDocxWriter()
                    .WriteAsync(resolved.Deck, resolved.DocxOptions ?? new CanvasDocxOptions(), output, cancellationToken)
                    .ConfigureAwait(false);
                break;
            default:
                throw new InvalidDataException($"Resolved canvas documents are only supported for PPTX and DOCX exports, not `{format}`.");
        }

        return CombineLosses(resolved.Losses, writerLosses);
    }

    private static async ValueTask<IReadOnlyList<ArtifactProblem>> ExportCanvasPagesAsync(
        ArtifactDocumentFormat format,
        ArtifactCanvasPages canvasPages,
        ArtifactExportContext context,
        Stream output,
        CancellationToken cancellationToken)
    {
        ValidateCanvasSize(canvasPages.Size);
        if (canvasPages.Pages is null || canvasPages.Pages.Count == 0)
            throw new InvalidDataException("Canvas export document contains no pages.");
        if (canvasPages.Pages.Count > MaxCanvasPages)
            throw new InvalidDataException($"Canvas export exceeds the maximum of {MaxCanvasPages} pages.");

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        long totalBytes = 0;
        var visiblePages = new List<ArtifactHtmlPage>(canvasPages.Pages.Count);
        foreach (var page in canvasPages.Pages)
        {
            if (string.IsNullOrWhiteSpace(page.Id))
                throw new InvalidDataException("Every canvas export page must have a non-empty id.");
            if (!seenIds.Add(page.Id))
                throw new InvalidDataException($"Duplicate canvas export page id `{page.Id}`.");
            totalBytes += page.BundledHtml.Length;
            if (totalBytes > MaxTotalHtmlBytes)
                throw new InvalidDataException("Canvas export HTML exceeds the maximum inline size budget.");
            if (page.Skipped && !canvasPages.IncludeSkipped)
                continue;
            visiblePages.Add(page);
        }

        if (visiblePages.Count == 0)
            throw new InvalidDataException("Canvas export contains no visible pages.");

        if (format == ArtifactDocumentFormat.Pdf)
        {
            if (!PagePrinter.IsAvailable)
                throw new InvalidDataException("No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer: PDF export prints pages with one.");

            var composed = visiblePages.Count == 1
                ? visiblePages[0].BundledHtml
                : ComposeMultiPagePrintHtml(canvasPages.Size, visiblePages, canvasPages.Title);
            var printOptions = new PagePrintOptions
            {
                Landscape = canvasPages.Size.WidthPx >= canvasPages.Size.HeightPx,
                PreferCssPageSize = true,
                PaperWidthInches = canvasPages.Size.WidthPx / 96.0,
                PaperHeightInches = canvasPages.Size.HeightPx / 96.0,
                MarginTopInches = 0,
                MarginBottomInches = 0,
                MarginLeftInches = 0,
                MarginRightInches = 0,
                PrintBackground = true,
                ViewportWidth = canvasPages.Size.WidthPx,
                ViewportHeight = canvasPages.Size.HeightPx,
            };
            context.ReportProgress?.Invoke(new ArtifactExportProgress($"Printing {visiblePages.Count} page(s) to PDF…"));
            byte[] pdfBytes;
            try
            {
                pdfBytes = await PagePrinter.PrintAsync(composed, PagePrintKind.Pdf, printOptions, PagePrinter.DefaultTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (PagePrintException ex)
            {
                throw new InvalidDataException(ex.Message, ex);
            }
            await output.WriteAsync(pdfBytes, cancellationToken).ConfigureAwait(false);
            return canvasPages.Losses;
        }

        var profile = ParseProfile(canvasPages.Profile, context.Options);
        var formatLabel = format == ArtifactDocumentFormat.Docx ? "Word" : "PPTX";
        if (profile == CanvasExportProfile.VisualCopy && !PageLayoutExtractor.IsAvailable)
            throw new InvalidDataException($"Visual Copy {formatLabel} profile requires a local Chromium browser.");
        if (profile == CanvasExportProfile.StrictEditable && !PageLayoutExtractor.IsAvailable)
            throw new InvalidDataException($"Strict Editable {formatLabel} profile requires a local Chromium browser for verified layout measurement.");

        MeasuredDocumentLayout?[] measured = new MeasuredDocumentLayout?[visiblePages.Count];
        if (PageLayoutExtractor.IsAvailable)
        {
            context.ReportProgress?.Invoke(new ArtifactExportProgress($"Measuring page 0 of {visiblePages.Count}…", 0, visiblePages.Count));
            var extractOptions = new PageLayoutExtractOptions
            {
                ViewportWidth = canvasPages.Size.WidthPx,
                ViewportHeight = canvasPages.Size.HeightPx,
                CaptureIslands = profile != CanvasExportProfile.VisualCopy,
                CaptureFullSlideImage = profile == CanvasExportProfile.VisualCopy,
            };
            var docs = visiblePages.Select(static p => p.BundledHtml).ToArray();
            var batch = await PageLayoutExtractor.ExtractBatchAsync(
                docs,
                extractOptions,
                (done, total) => context.ReportProgress?.Invoke(new ArtifactExportProgress($"Measuring page {done} of {total}…", done, total)),
                cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < Math.Min(visiblePages.Count, batch.Count); i++)
                measured[i] = batch[i];
        }

        var losses = new List<ArtifactProblem>(canvasPages.Losses);
        var layouts = OpenXmlPptxWriter.BuildDefaultLayouts();
        var slides = new List<CanvasSlideInput>(visiblePages.Count);
        for (var i = 0; i < visiblePages.Count; i++)
        {
            var page = visiblePages[i];
            var m = measured[i];
            var nodes = new List<CanvasNodeInput>();
            if (profile == CanvasExportProfile.VisualCopy)
            {
                if (m?.FullSlidePngBytes is not { Length: > 0 } fullPng)
                    throw new InvalidDataException($"Visual Copy {formatLabel} export requires a Chromium full-page PNG capture.");
                nodes.Add(new CanvasNodeInput(
                    Name: $"Page {page.Id} Visual Copy",
                    Kind: CanvasNodeKind.Picture,
                    X: 0,
                    Y: 0,
                    Width: canvasPages.Size.WidthPx,
                    Height: canvasPages.Size.HeightPx,
                    Image: new CanvasImageInput(fullPng, null, page.Title ?? page.Id)));
            }
            else if (m is not null)
            {
                OpenXmlPptxWriter.MapMeasuredElements(page.Id, null, m, nodes, losses);
                if (m.OverflowBottomPx > 4 || m.OverflowRightPx > 4)
                {
                    losses.Add(new ArtifactProblem(
                        "export.canvasOverflow",
                        $"Page `{page.Id}` content overflows the {canvasPages.Size.WidthPx}×{canvasPages.Size.HeightPx} canvas (bottom +{Math.Round(m.OverflowBottomPx)}px, right +{Math.Round(m.OverflowRightPx)}px).",
                        null,
                        ArtifactProblemSeverity.Warning));
                }
            }
            else
            {
                throw new InvalidDataException($"No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer: fixed-canvas {formatLabel} export requires one so CSS-hidden content is never disclosed.");
            }

            slides.Add(new CanvasSlideInput(
                SlideId: page.Id,
                LayoutId: "blank",
                Skipped: page.Skipped,
                BackgroundHex: m?.BackgroundHex ?? "FFFFFF",
                Nodes: nodes,
                NotesText: canvasPages.IncludeNotes && !string.IsNullOrWhiteSpace(page.NotesText) ? page.NotesText.Trim() : null,
                Transition: page.Transition,
                BackgroundGradient: OpenXmlPptxWriter.ConvertGradient(m?.BackgroundGradient),
                BackgroundImagePng: m?.BackgroundImagePngBytes,
                IsDark: m?.IsDark ?? false));
        }

        if (profile == CanvasExportProfile.StrictEditable && losses.Count > 0)
            throw new InvalidDataException($"Strict Editable {formatLabel} export refused due to {losses.Count} fidelity issue(s): {losses[0].Message}");

        var deck = new CanvasDeckInput(
            Title: canvasPages.Title ?? context.Manifest.Card?.Title ?? "Artifact",
            CanvasWidthPx: canvasPages.Size.WidthPx,
            CanvasHeightPx: canvasPages.Size.HeightPx,
            Theme: new CanvasThemePalette(),
            MasterFooter: null,
            ShowSlideNumbers: false,
            Layouts: layouts,
            Slides: slides,
            PreflightLosses: losses,
            Lang: OpenXmlPptxWriter.NormalizeLanguageTag(canvasPages.Lang));

        if (format == ArtifactDocumentFormat.Docx)
        {
            context.ReportProgress?.Invoke(new ArtifactExportProgress("Building Word document…", visiblePages.Count, visiblePages.Count));
            return await new OpenXmlDocxWriter()
                .WriteAsync(deck, new CanvasDocxOptions(profile, canvasPages.IncludeNotes, canvasPages.IncludeSkipped), output, cancellationToken)
                .ConfigureAwait(false);
        }

        context.ReportProgress?.Invoke(new ArtifactExportProgress("Building PowerPoint deck…", visiblePages.Count, visiblePages.Count));
        return await new OpenXmlPptxWriter()
            .WriteAsync(deck, new CanvasPptxOptions(profile, canvasPages.IncludeNotes, canvasPages.IncludeSkipped), output, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async ValueTask<IReadOnlyList<ArtifactProblem>> ExportPrintHtmlAsync(
        ArtifactDocumentFormat format,
        ArtifactPrintHtml printHtml,
        ArtifactExportContext context,
        Stream output,
        CancellationToken cancellationToken)
    {
        if (format != ArtifactDocumentFormat.Pdf)
            throw new InvalidDataException($"Print HTML payloads are only supported for PDF export, not `{format}`.");
        ValidateCanvasSize(printHtml.Paper);
        if (printHtml.BundledHtml.Length == 0 || printHtml.BundledHtml.Length > MaxTotalHtmlBytes)
            throw new InvalidDataException("Print HTML payload is empty or exceeds the maximum inline size budget.");
        if (!PagePrinter.IsAvailable)
            throw new InvalidDataException("No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer: PDF export prints pages with one.");

        var printOptions = new PagePrintOptions
        {
            Landscape = printHtml.Paper.WidthPx >= printHtml.Paper.HeightPx,
            PreferCssPageSize = true,
            PaperWidthInches = printHtml.Paper.WidthPx / 96.0,
            PaperHeightInches = printHtml.Paper.HeightPx / 96.0,
            MarginTopInches = 0,
            MarginBottomInches = 0,
            MarginLeftInches = 0,
            MarginRightInches = 0,
            PrintBackground = true,
            ViewportWidth = printHtml.Paper.WidthPx,
            ViewportHeight = printHtml.Paper.HeightPx,
        };

        context.ReportProgress?.Invoke(new ArtifactExportProgress("Printing document to PDF…"));
        byte[] pdfBytes;
        try
        {
            pdfBytes = await PagePrinter.PrintAsync(printHtml.BundledHtml, PagePrintKind.Pdf, printOptions, PagePrinter.DefaultTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (PagePrintException ex)
        {
            throw new InvalidDataException(ex.Message, ex);
        }

        await output.WriteAsync(pdfBytes, cancellationToken).ConfigureAwait(false);
        return printHtml.Losses;
    }

    private static async ValueTask<IReadOnlyList<ArtifactProblem>> ExportFlowEntryAsync(
        ArtifactDocumentFormat format,
        ArtifactFlowEntry flowEntry,
        ArtifactExportContext context,
        Stream output,
        IArtifactFlowDocxBackend? flowBackend,
        CancellationToken cancellationToken)
    {
        var entry = flowEntry.RelativePath;
        if (!ArtifactPath.IsSafe(entry) || (!ArtifactFlowHtmlHelper.IsHtml(entry) && !ArtifactFlowHtmlHelper.IsMarkdown(entry)))
            throw new InvalidDataException($"The entry `{entry}` is not a valid HTML or Markdown document.");

        if (format == ArtifactDocumentFormat.Docx)
        {
            if (flowBackend is null)
                throw new InvalidDataException("No reflowable Word backend is configured for flow entries.");
            var losses = await flowBackend.ExportFlowAsync(context.Folder, entry, output, cancellationToken).ConfigureAwait(false);
            return CombineLosses(flowEntry.Losses, losses);
        }

        if (format == ArtifactDocumentFormat.Pdf)
        {
            if (!PagePrinter.IsAvailable)
                throw new InvalidDataException("No Chromium browser (Microsoft Edge, Google Chrome) was found on this computer: this format prints the page with one. Export it as a single HTML file instead.");

            var (markdownHtmlBytes, staticProblems) = ArtifactFlowHtmlHelper.PrepareSealedSiteEntry(
                context.Folder,
                entry,
                context.Manifest.Card?.Title,
                cancellationToken);
            var vendorRoot = ArtifactFlowHtmlHelper.ResolveShippedVendorRoot();
            var encodedEntry = ArtifactFlowHtmlHelper.EncodeSitePath(entry);
            var normalizedEntry = entry.Replace('\\', '/').TrimStart('/');
            var markdownHtmlArray = markdownHtmlBytes.IsEmpty ? null : markdownHtmlBytes.ToArray();
            var printOptions = new PagePrintOptions
            {
                ViewportWidth = 1280,
                ViewportHeight = 720,
                ColorScheme = "light",
                PrintBackground = true,
            };

            byte[] printed;
            try
            {
                printed = await PagePrinter.PrintSealedSiteAsync(
                    (_, relativePath, _) =>
                    {
                        if (markdownHtmlArray is not null)
                        {
                            string? unescaped = null;
                            try { unescaped = Uri.UnescapeDataString(relativePath); } catch (UriFormatException) { }
                            if (unescaped is not null && string.Equals(unescaped, normalizedEntry, StringComparison.Ordinal))
                                return new SealedSiteResponse(200, "text/html; charset=utf-8", markdownHtmlArray);
                        }
                        return ArtifactFlowHtmlHelper.ResolveSiteFile(context.Folder, vendorRoot, relativePath);
                    },
                    encodedEntry,
                    PagePrintKind.Pdf,
                    printOptions,
                    PagePrinter.DefaultTimeout,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (PagePrintException ex)
            {
                throw new InvalidDataException(ex.Message, ex);
            }
            await output.WriteAsync(printed, cancellationToken).ConfigureAwait(false);
            return CombineLosses(flowEntry.Losses, staticProblems);
        }

        var (bundledHtml, bundleProblems) = ArtifactFlowHtmlHelper.BuildSelfContainedHtml(
            context.Folder,
            entry,
            context.Manifest.Card?.Title,
            cancellationToken);

        // Generic flow HTML/Markdown -> PowerPoint (16:9 slide deck via Chromium layout measurement).
        var canvasPages = new ArtifactCanvasPages(
            new ArtifactCanvasSize(1920, 1080),
            [new ArtifactHtmlPage("page-1", bundledHtml) { Title = context.Manifest.Card?.Title ?? Path.GetFileNameWithoutExtension(entry) }])
        {
            Title = context.Manifest.Card?.Title ?? Path.GetFileNameWithoutExtension(entry),
            Losses = CombineLosses(flowEntry.Losses, bundleProblems),
        };
        return await ExportCanvasPagesAsync(ArtifactDocumentFormat.Pptx, canvasPages, context, output, cancellationToken).ConfigureAwait(false);
    }

    private static ReadOnlyMemory<byte> ComposeMultiPagePrintHtml(
        ArtifactCanvasSize size,
        IReadOnlyList<ArtifactHtmlPage> pages,
        string? title)
    {
        var parser = new HtmlParser();
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html><head><meta charset=\"utf-8\" /><title>")
          .Append(System.Net.WebUtility.HtmlEncode(title ?? "Document"))
          .Append("</title><style>")
          .Append("@page { size: ").Append(size.WidthPx.ToString(CultureInfo.InvariantCulture)).Append("px ")
          .Append(size.HeightPx.ToString(CultureInfo.InvariantCulture)).Append("px; margin: 0; }")
          .Append("html, body { margin: 0; padding: 0; }")
          .Append(".alta-export-page { position: relative; width: ").Append(size.WidthPx.ToString(CultureInfo.InvariantCulture)).Append("px; height: ")
          .Append(size.HeightPx.ToString(CultureInfo.InvariantCulture)).Append("px; overflow: hidden; page-break-after: always; break-after: page; }")
          .Append(".alta-export-page:last-child { page-break-after: auto; break-after: auto; }")
          .Append("</style>");

        var pageSections = new List<(string? ClassAttr, string? StyleAttr, string InnerHtml)>(pages.Count);
        for (var i = 0; i < pages.Count; i++)
        {
            var doc = parser.ParseDocument(Utf8.GetString(pages[i].BundledHtml.Span));
            var pageIdx = i.ToString(CultureInfo.InvariantCulture);
            foreach (var style in doc.QuerySelectorAll("head style"))
            {
                var css = style.TextContent;
                if (string.IsNullOrWhiteSpace(css)) continue;
                var escapedCss = css.Replace("</style", "<\\/style", StringComparison.OrdinalIgnoreCase);
                // Keep @font-face / @keyframes / @property / @media rules intact while scoping page-specific rules
                // with CSS nesting under `[data-export-page="i"]` so each page preserves its own palette/layout.
                sb.Append("<style>[data-export-page=\"").Append(pageIdx).Append("\"] {\n")
                  .Append(escapedCss)
                  .Append("\n}</style>");
            }

            var body = doc.Body;
            pageSections.Add((body?.GetAttribute("class"), body?.GetAttribute("style"), body?.InnerHtml ?? string.Empty));
        }

        sb.Append("</head><body>");
        for (var i = 0; i < pageSections.Count; i++)
        {
            var (bodyClass, bodyStyle, innerHtml) = pageSections[i];
            sb.Append("<section class=\"alta-export-page");
            if (!string.IsNullOrWhiteSpace(bodyClass))
                sb.Append(' ').Append(System.Net.WebUtility.HtmlEncode(bodyClass));
            sb.Append("\" data-export-page=\"").Append(i.ToString(CultureInfo.InvariantCulture)).Append('"');
            if (!string.IsNullOrWhiteSpace(bodyStyle))
                sb.Append(" style=\"").Append(System.Net.WebUtility.HtmlEncode(bodyStyle)).Append('"');
            sb.Append('>').Append(innerHtml).Append("</section>");
        }
        sb.Append("</body></html>");
        return Utf8.GetBytes(sb.ToString());
    }

    private static CanvasExportProfile ParseProfile(string? explicitProfile, JsonElement? rawOptions)
    {
        var raw = explicitProfile;
        if (string.IsNullOrWhiteSpace(raw)
            && rawOptions is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty("profile", out var p)
            && p.ValueKind == JsonValueKind.String)
        {
            raw = p.GetString();
        }

        return raw?.Trim().ToLowerInvariant() switch
        {
            "visual-copy" => CanvasExportProfile.VisualCopy,
            "strict" => CanvasExportProfile.StrictEditable,
            _ => CanvasExportProfile.EditableDeck,
        };
    }

    private static void ValidateCanvasSize(ArtifactCanvasSize size)
    {
        ArgumentNullException.ThrowIfNull(size);
        if (size.WidthPx is < MinCanvasPx or > MaxCanvasPx || size.HeightPx is < MinCanvasPx or > MaxCanvasPx)
            throw new InvalidDataException($"Canvas dimensions {size.WidthPx}x{size.HeightPx} are outside the allowed range ({MinCanvasPx}..{MaxCanvasPx} px).");
    }

    private static IReadOnlyList<ArtifactProblem> CombineLosses(IReadOnlyList<ArtifactProblem> first, IReadOnlyList<ArtifactProblem> second)
    {
        if (first.Count == 0) return second;
        if (second.Count == 0) return first;
        var all = new List<ArtifactProblem>(first.Count + second.Count);
        all.AddRange(first);
        all.AddRange(second);
        return all;
    }

    private sealed class SharedDocumentExporter(
        ArtifactDocumentFormat format,
        IArtifactDocumentSource? source,
        IArtifactFlowDocxBackend? flowBackend) : IArtifactExporter
    {
        public bool CanExport(ArtifactTypeContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (source is not null) return source.Describe(format) is not null;
            var entry = context.Manifest.Entry ?? ArtifactContent.IndexDocument;
            return format switch
            {
                ArtifactDocumentFormat.Docx => flowBackend is not null && flowBackend.CanExportFlow(entry),
                ArtifactDocumentFormat.Pdf => ArtifactFlowHtmlHelper.IsHtml(entry) || ArtifactFlowHtmlHelper.IsMarkdown(entry),
                ArtifactDocumentFormat.Pptx => ArtifactFlowHtmlHelper.IsHtml(entry) || ArtifactFlowHtmlHelper.IsMarkdown(entry),
                _ => false,
            };
        }

        public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(
            ArtifactExportContext context,
            Stream output,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(output);

            ArtifactExportDocument document;
            if (source is not null)
            {
                document = await source.PrepareAsync(format, context, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidDataException($"Document source returned null for format `{format}`.");
            }
            else
            {
                var entry = context.Manifest.Entry ?? ArtifactContent.IndexDocument;
                document = new ArtifactFlowEntry(entry);
            }

            return await ExportDocumentAsync(format, document, context, output, flowBackend, cancellationToken).ConfigureAwait(false);
        }
    }
}
