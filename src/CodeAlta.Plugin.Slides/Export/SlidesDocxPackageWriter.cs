using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using CodeAlta.Artifacts;

namespace CodeAlta.Plugin.Slides.Export;

/// <summary>
/// Options controlling <c>.docx</c> slide export behavior.
/// </summary>
public sealed record SlidesDocxOptions(
    SlidesExportProfile Profile = SlidesExportProfile.EditableDeck,
    bool IncludeNotes = false,
    bool IncludeSkipped = false);

/// <summary>
/// Pure C# OpenXML (<c>.docx</c>) package writer built directly on <see cref="ZipArchive"/> and <see cref="XmlWriter"/>
/// (zero reflection, NativeAOT-compatible). Emits exact-aspect landscape pages (1 slide = 1 page) with full-bleed
/// per-slide backgrounds, native WordprocessingShape (<c>wps:wsp</c>) editable text boxes and cards, native Word
/// tables (<c>w:tbl</c>), native DrawingML charts (<c>c:chart</c> + embedded <c>.xlsx</c>), pictures with PNG fallback
/// and <c>asvg:svgBlip</c> vector extensions, and optional speaker-notes pages.
/// </summary>
public sealed class SlidesDocxPackageWriter
{
    /// <summary>WordprocessingML maximum page size in EMU (22 inches = 31,680 twips).</summary>
    private const double MaxWordPageEmu = 20_116_800.0;

    private const string NsW = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string NsR = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string NsWp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private const string NsA = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string NsPic = "http://schemas.openxmlformats.org/drawingml/2006/picture";
    private const string NsC = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private const string NsWps = "http://schemas.microsoft.com/office/word/2010/wordprocessingShape";
    private const string NsMc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private const string NsW14 = "http://schemas.microsoft.com/office/word/2010/wordml";
    private const string NsWp14 = "http://schemas.microsoft.com/office/word/2010/wordprocessingDrawing";
    private const string NsAsvg = "http://schemas.microsoft.com/office/drawing/2016/SVG/main";
    private const string NsRel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string NsCt = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const string NsCp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
    private const string NsDc = "http://purl.org/dc/elements/1.1/";
    private const string NsEp = "http://schemas.openxmlformats.org/officeDocument/2006/extended-properties";
    private const string SvgBlipExtUri = "{96DAC541-7B7A-43D3-8B79-37D633B846F1}";

    private const string RelTypeOfficeDoc = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument";
    private const string RelTypeCoreProps = "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties";
    private const string RelTypeExtProps = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/extended-properties";
    private const string RelTypeStyles = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles";
    private const string RelTypeSettings = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/settings";
    private const string RelTypeTheme = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/theme";
    private const string RelTypeNumbering = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/numbering";
    private const string RelTypeImage = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/image";
    private const string RelTypeHyperlink = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink";

    private static readonly XmlWriterSettings XmlSettings = new()
    {
        Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        Indent = false,
        OmitXmlDeclaration = false,
    };

    /// <summary>Writes a complete, valid <c>.docx</c> package to <paramref name="output"/>.</summary>
    public ValueTask<IReadOnlyList<ArtifactProblem>> WriteAsync(
        SlidesPptxDeckInput deck,
        SlidesDocxOptions options,
        Stream output,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deck);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();

        var canvasW = Math.Max(320, deck.CanvasWidthPx);
        var canvasH = Math.Max(180, deck.CanvasHeightPx);
        // 1920x1080 -> 12,192,000 x 6,858,000 EMU (13.333" x 7.5" landscape), clamped within Word's 22" maximum.
        var emuPerPx = Math.Min(
            (double)SlidesPptxPackageWriter.EmuPerLogicalPixel,
            Math.Min(MaxWordPageEmu / canvasW, MaxWordPageEmu / canvasH));

        var pageWidthEmu = (long)Math.Round(canvasW * emuPerPx);
        var pageHeightEmu = (long)Math.Round(canvasH * emuPerPx);
        var pageWidthTwips = Math.Max(720L, (long)Math.Round(pageWidthEmu / 635.0));
        var pageHeightTwips = Math.Max(720L, (long)Math.Round(pageHeightEmu / 635.0));

        var docRels = new List<DocRel>();
        var nextRelId = 1;
        string AddRel(string type, string target, bool external = false)
        {
            var id = $"rId{nextRelId++}";
            docRels.Add(new DocRel(id, type, target, external));
            return id;
        }

        // Reserve standard Word part relationships.
        AddRel(RelTypeStyles, "styles.xml");
        AddRel(RelTypeSettings, "settings.xml");
        AddRel(RelTypeTheme, "theme/theme1.xml");

        var mediaFiles = new List<(string Path, byte[] Bytes)>();
        var mediaRelByHash = new Dictionary<string, string>(StringComparer.Ordinal);
        var mediaCounter = 1;
        var hasSvgMedia = false;

        string RegisterMedia(byte[] bytes, string ext)
        {
            var hash = ext + ":" + Convert.ToHexString(SHA256.HashData(bytes));
            if (mediaRelByHash.TryGetValue(hash, out var existingRelId))
                return existingRelId;
            var fileName = $"image{mediaCounter++}.{ext}";
            mediaFiles.Add(($"word/media/{fileName}", bytes));
            if (ext == "svg") hasSvgMedia = true;
            var relId = AddRel(RelTypeImage, $"media/{fileName}");
            mediaRelByHash[hash] = relId;
            return relId;
        }

        var hyperlinkRelByUrl = new Dictionary<string, string>(StringComparer.Ordinal);
        string? RegisterHyperlink(string? href)
        {
            if (!IsExternalHyperlink(href)) return null;
            var url = href!.Trim();
            if (hyperlinkRelByUrl.TryGetValue(url, out var existing)) return existing;
            var relId = AddRel(RelTypeHyperlink, url, external: true);
            hyperlinkRelByUrl[url] = relId;
            return relId;
        }

        var chartEntries = new List<(int ChartNumber, SlidesPptxChartInput Chart)>();
        string RegisterChart(SlidesPptxChartInput chart)
        {
            var num = chartEntries.Count + 1;
            chartEntries.Add((num, chart));
            return AddRel(SlidesPptxChartWriter.RelTypeChart, $"charts/chart{num}.xml");
        }

        var listDefs = new List<ListDefinition>();
        var listNumIdByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        int RegisterList(string listKind, string bulletColorHex, string fontFamily, int fontSizeHalfPt, int orderedStartAt, long marginLeftTwips, long hangingTwips)
        {
            var key = $"{listKind}|{bulletColorHex}|{fontFamily}|{fontSizeHalfPt}|{orderedStartAt}|{marginLeftTwips}|{hangingTwips}";
            if (listNumIdByKey.TryGetValue(key, out var existing)) return existing;
            var numId = listDefs.Count + 1;
            listDefs.Add(new ListDefinition(numId, listKind, bulletColorHex, fontFamily, fontSizeHalfPt, orderedStartAt, marginLeftTwips, hangingTwips));
            listNumIdByKey[key] = numId;
            return numId;
        }

        // Pre-serialize document.xml into memory so all dynamic relationships (media, hyperlinks, charts, numbering)
        // are collected before writing [Content_Types].xml, word/_rels/document.xml.rels, and word/numbering.xml.
        byte[] documentXmlBytes;
        int totalPages;
        using (var docStream = new MemoryStream())
        {
            using (var w = XmlWriter.Create(docStream, XmlSettings))
            {
                w.WriteStartDocument(standalone: true);
                totalPages = WriteDocumentXml(
                    w,
                    deck,
                    options,
                    emuPerPx,
                    pageWidthEmu,
                    pageHeightEmu,
                    pageWidthTwips,
                    pageHeightTwips,
                    RegisterMedia,
                    RegisterHyperlink,
                    RegisterChart,
                    RegisterList,
                    cancellationToken);
                w.WriteEndDocument();
            }
            documentXmlBytes = docStream.ToArray();
        }

        var hasNumbering = listDefs.Count > 0;
        if (hasNumbering)
        {
            AddRel(RelTypeNumbering, "numbering.xml");
        }

        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipXml(zip, "[Content_Types].xml", w => WriteContentTypes(w, hasSvgMedia, hasNumbering, chartEntries.Count));
            WriteZipXml(zip, "_rels/.rels", WriteRootRels);
            WriteZipXml(zip, "docProps/core.xml", w => WriteCoreProps(w, deck.Title));
            WriteZipXml(zip, "docProps/app.xml", w => WriteAppProps(w, totalPages));
            WriteZipXml(zip, "word/styles.xml", w => WriteStylesXml(w, deck.Theme, NormalizeLanguageTag(deck.Lang)));
            WriteZipXml(zip, "word/settings.xml", WriteSettingsXml);
            WriteZipXml(zip, "word/theme/theme1.xml", w => WriteThemeXml(w, deck.Theme));
            if (hasNumbering)
            {
                WriteZipXml(zip, "word/numbering.xml", w => WriteNumberingXml(w, listDefs));
            }
            WriteZipXml(zip, "word/_rels/document.xml.rels", w => WriteDocumentRels(w, docRels));
            WriteZipBytes(zip, "word/document.xml", documentXmlBytes);

            foreach (var (path, bytes) in mediaFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WriteZipBytes(zip, path, bytes);
            }

            foreach (var (chartNum, chart) in chartEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WriteZipXml(zip, $"word/charts/chart{chartNum}.xml", w => SlidesPptxChartWriter.WriteChartXml(w, chart));
                WriteZipXml(zip, $"word/charts/_rels/chart{chartNum}.xml.rels", w => SlidesPptxChartWriter.WriteChartRels(w, chartNum));
                WriteZipBytes(zip, $"word/embeddings/Microsoft_Excel_Worksheet{chartNum}.xlsx", SlidesPptxChartWriter.BuildEmbeddedWorkbookBytes(chart));
            }
        }

        return new(deck.PreflightLosses);
    }

    private static int WriteDocumentXml(
        XmlWriter w,
        SlidesPptxDeckInput deck,
        SlidesDocxOptions options,
        double emuPerPx,
        long pageWidthEmu,
        long pageHeightEmu,
        long pageWidthTwips,
        long pageHeightTwips,
        Func<byte[], string, string> registerMedia,
        Func<string?, string?> registerHyperlink,
        Func<SlidesPptxChartInput, string> registerChart,
        Func<string, string, string, int, int, long, long, int> registerList,
        CancellationToken cancellationToken)
    {
        w.WriteStartElement("w", "document", NsW);
        w.WriteAttributeString("xmlns", "r", null, NsR);
        w.WriteAttributeString("xmlns", "wp", null, NsWp);
        w.WriteAttributeString("xmlns", "a", null, NsA);
        w.WriteAttributeString("xmlns", "pic", null, NsPic);
        w.WriteAttributeString("xmlns", "c", null, NsC);
        w.WriteAttributeString("xmlns", "wps", null, NsWps);
        w.WriteAttributeString("xmlns", "mc", null, NsMc);
        w.WriteAttributeString("xmlns", "w14", null, NsW14);
        w.WriteAttributeString("xmlns", "wp14", null, NsWp14);
        w.WriteAttributeString("mc", "Ignorable", NsMc, "w14 wp14");

        w.WriteStartElement("w", "body", NsW);

        var nextDocPrId = 1u;
        var pageCount = 0;
        var lang = NormalizeLanguageTag(deck.Lang);

        if (deck.Slides.Count == 0)
        {
            WriteMinimalAnchorParagraph(w, pageBreakBefore: false, static _ => { });
            pageCount = 1;
        }
        else
        {
            for (var slideIndex = 0; slideIndex < deck.Slides.Count; slideIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var slide = deck.Slides[slideIndex];
                var isFirstPage = pageCount == 0;
                pageCount++;

                var isDark = slide.IsDark ?? deck.Theme.IsDark;
                var slideBgHex = ResolveSlideBackgroundHex(slide, deck.Theme, isDark);

                WriteMinimalAnchorParagraph(w, pageBreakBefore: !isFirstPage, writer =>
                {
                    // Layer 0: Full-bleed slide background anchored to page behind document content.
                    WriteSlideBackground(
                        writer,
                        ref nextDocPrId,
                        slide,
                        slideBgHex,
                        pageWidthEmu,
                        pageHeightEmu,
                        registerMedia);

                    // Layers 1..K: Slide visual elements in exact stacking order.
                    var relHeight = 251659264u;
                    foreach (var node in slide.Nodes)
                    {
                        relHeight += 1024u;
                        switch (node.Kind)
                        {
                            case SlidesPptxNodeKind.ShapeText:
                                WriteShapeTextAnchor(
                                    writer,
                                    ref nextDocPrId,
                                    relHeight,
                                    node,
                                    slideBgHex,
                                    emuPerPx,
                                    lang,
                                    registerHyperlink,
                                    registerList);
                                break;
                            case SlidesPptxNodeKind.Table:
                                WriteTableAnchor(
                                    writer,
                                    ref nextDocPrId,
                                    relHeight,
                                    node,
                                    slideBgHex,
                                    emuPerPx,
                                    lang,
                                    registerHyperlink,
                                    registerList);
                                break;
                            case SlidesPptxNodeKind.Picture:
                                WritePictureAnchor(
                                    writer,
                                    ref nextDocPrId,
                                    relHeight,
                                    node,
                                    emuPerPx,
                                    registerMedia);
                                break;
                            case SlidesPptxNodeKind.Chart when node.Chart is not null:
                                WriteChartAnchor(
                                    writer,
                                    ref nextDocPrId,
                                    relHeight,
                                    node,
                                    emuPerPx,
                                    registerChart);
                                break;
                        }
                    }
                });

                // Opt-in speaker notes page (strictly omitted when IncludeNotes is false).
                if (options.IncludeNotes && !string.IsNullOrWhiteSpace(slide.NotesText))
                {
                    pageCount++;
                    WriteSpeakerNotesPage(
                        w,
                        ref nextDocPrId,
                        slideIndex + 1,
                        slide.SlideId,
                        slide.NotesText!,
                        deck.Theme,
                        emuPerPx,
                        pageWidthEmu,
                        pageHeightEmu,
                        lang);
                }
            }
        }

        // Document section properties: exact slide landscape/portrait page size with zero margins.
        w.WriteStartElement("w", "sectPr", NsW);
        w.WriteStartElement("w", "pgSz", NsW);
        w.WriteAttributeString("w", "w", NsW, pageWidthTwips.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("w", "h", NsW, pageHeightTwips.ToString(CultureInfo.InvariantCulture));
        if (pageWidthTwips > pageHeightTwips)
            w.WriteAttributeString("w", "orient", NsW, "landscape");
        w.WriteEndElement();
        w.WriteStartElement("w", "pgMar", NsW);
        w.WriteAttributeString("w", "top", NsW, "0");
        w.WriteAttributeString("w", "right", NsW, "0");
        w.WriteAttributeString("w", "bottom", NsW, "0");
        w.WriteAttributeString("w", "left", NsW, "0");
        w.WriteAttributeString("w", "header", NsW, "0");
        w.WriteAttributeString("w", "footer", NsW, "0");
        w.WriteAttributeString("w", "gutter", NsW, "0");
        w.WriteEndElement();
        w.WriteEndElement(); // w:sectPr

        w.WriteEndElement(); // w:body
        w.WriteEndElement(); // w:document
        return pageCount;
    }

    private static void WriteMinimalAnchorParagraph(XmlWriter w, bool pageBreakBefore, Action<XmlWriter> writeRuns)
    {
        w.WriteStartElement("w", "p", NsW);
        w.WriteStartElement("w", "pPr", NsW);
        if (pageBreakBefore)
        {
            w.WriteStartElement("w", "pageBreakBefore", NsW);
            w.WriteEndElement();
        }
        w.WriteStartElement("w", "spacing", NsW);
        w.WriteAttributeString("w", "before", NsW, "0");
        w.WriteAttributeString("w", "after", NsW, "0");
        w.WriteAttributeString("w", "line", NsW, "20");
        w.WriteAttributeString("w", "lineRule", NsW, "exact");
        w.WriteEndElement();
        w.WriteStartElement("w", "rPr", NsW);
        w.WriteStartElement("w", "sz", NsW);
        w.WriteAttributeString("w", "val", NsW, "2");
        w.WriteEndElement();
        w.WriteStartElement("w", "szCs", NsW);
        w.WriteAttributeString("w", "val", NsW, "2");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement(); // w:pPr

        writeRuns(w);

        w.WriteEndElement(); // w:p
    }

    private static void WriteSlideBackground(
        XmlWriter w,
        ref uint nextDocPrId,
        SlidesPptxSlideInput slide,
        string slideBgHex,
        long pageWidthEmu,
        long pageHeightEmu,
        Func<byte[], string, string> registerMedia)
    {
        var docPrId = nextDocPrId++;
        const uint BgRelativeHeight = 251658240u;

        if (slide.BackgroundImagePng is { Length: > 0 } bgPng)
        {
            var relId = registerMedia(bgPng, "png");
            w.WriteStartElement("w", "r", NsW);
            w.WriteStartElement("w", "drawing", NsW);
            WriteAnchorOpen(w, 0, 0, pageWidthEmu, pageHeightEmu, behindDoc: true, BgRelativeHeight, docPrId, $"Slide {slide.SlideId} Background", descr: null, noChangeAspect: false);
            w.WriteStartElement("a", "graphic", NsA);
            w.WriteStartElement("a", "graphicData", NsA);
            w.WriteAttributeString("uri", NsPic);

            w.WriteStartElement("pic", "pic", NsPic);
            w.WriteStartElement("pic", "nvPicPr", NsPic);
            w.WriteStartElement("pic", "cNvPr", NsPic);
            w.WriteAttributeString("id", docPrId.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("name", $"Slide {SanitizeXmlText(slide.SlideId)} Background");
            w.WriteEndElement();
            w.WriteStartElement("pic", "cNvPicPr", NsPic);
            w.WriteEndElement();
            w.WriteEndElement();

            w.WriteStartElement("pic", "blipFill", NsPic);
            w.WriteStartElement("a", "blip", NsA);
            w.WriteAttributeString("r", "embed", NsR, relId);
            w.WriteEndElement();
            w.WriteStartElement("a", "stretch", NsA);
            w.WriteStartElement("a", "fillRect", NsA);
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndElement();

            w.WriteStartElement("pic", "spPr", NsPic);
            WriteDrawingXfrm(w, pageWidthEmu, pageHeightEmu, 0);
            WritePresetGeometry(w, isEllipse: false, cornerRadiusPx: 0, widthPx: 1, heightPx: 1);
            w.WriteEndElement();

            w.WriteEndElement(); // pic:pic
            w.WriteEndElement(); // a:graphicData
            w.WriteEndElement(); // a:graphic
            w.WriteEndElement(); // wp:anchor
            w.WriteEndElement(); // w:drawing
            w.WriteEndElement(); // w:r
            return;
        }

        // Solid or linear-gradient full-bleed background shape.
        w.WriteStartElement("w", "r", NsW);
        w.WriteStartElement("mc", "AlternateContent", NsMc);
        w.WriteStartElement("mc", "Choice", NsMc);
        w.WriteAttributeString("Requires", "wps");
        w.WriteStartElement("w", "drawing", NsW);
        WriteAnchorOpen(w, 0, 0, pageWidthEmu, pageHeightEmu, behindDoc: true, BgRelativeHeight, docPrId, $"Slide {slide.SlideId} Background", descr: null, noChangeAspect: false);
        w.WriteStartElement("a", "graphic", NsA);
        w.WriteStartElement("a", "graphicData", NsA);
        w.WriteAttributeString("uri", NsWps);

        w.WriteStartElement("wps", "wsp", NsWps);
        w.WriteStartElement("wps", "cNvSpPr", NsWps);
        w.WriteEndElement();
        w.WriteStartElement("wps", "spPr", NsWps);
        WriteDrawingXfrm(w, pageWidthEmu, pageHeightEmu, 0);
        WritePresetGeometry(w, isEllipse: false, cornerRadiusPx: 0, widthPx: 1, heightPx: 1);
        if (slide.BackgroundGradient is not null)
            WriteLinearGradientFill(w, slide.BackgroundGradient);
        else
            WriteSolidRgbFill(w, slideBgHex, 1.0);
        w.WriteStartElement("a", "ln", NsA);
        w.WriteStartElement("a", "noFill", NsA);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement(); // wps:spPr
        w.WriteStartElement("wps", "bodyPr", NsWps);
        w.WriteEndElement();
        w.WriteEndElement(); // wps:wsp

        w.WriteEndElement(); // a:graphicData
        w.WriteEndElement(); // a:graphic
        w.WriteEndElement(); // wp:anchor
        w.WriteEndElement(); // w:drawing
        w.WriteEndElement(); // mc:Choice
        w.WriteEndElement(); // mc:AlternateContent
        w.WriteEndElement(); // w:r
    }

    private static void WriteShapeTextAnchor(
        XmlWriter w,
        ref uint nextDocPrId,
        uint relHeight,
        SlidesPptxNodeInput node,
        string slideBgHex,
        double emuPerPx,
        string lang,
        Func<string?, string?> registerHyperlink,
        Func<string, string, string, int, int, long, long, int> registerList)
    {
        var hasText = node.Paragraphs is { Count: > 0 } paras
            && paras.Any(static p => p.Runs.Any(static r => !string.IsNullOrEmpty(r.Text) || r.LineBreakAfter));
        var hasFill = node.FillGradient is not null || !string.IsNullOrWhiteSpace(node.FillHex);
        var hasStroke = !string.IsNullOrWhiteSpace(node.StrokeHex) && node.StrokeWidthPx > 0.05;
        if (!hasText && !hasFill && !hasStroke && node.Shadow is null)
            return;

        var strokeInset = hasStroke ? node.StrokeWidthPx * 0.5 : 0.0;
        var geomX = node.X + strokeInset;
        var geomY = node.Y + strokeInset;
        var geomW = Math.Max(1.0, node.Width - strokeInset * 2.0);
        var geomH = Math.Max(1.0, node.Height - strokeInset * 2.0);
        var geomRadius = Math.Max(0.0, node.CornerRadiusPx - strokeInset);

        // Give transparent borderless text boxes slight width/height breathing room so minor Chromium-vs-Word
        // glyph metric differences do not cause unexpected orphan line wraps or bottom descender clipping.
        var isTransparentTextOnly = hasText && !hasFill && !hasStroke && node.Shadow is null;
        if (isTransparentTextOnly)
        {
            var firstAlign = node.Paragraphs![0].Align;
            var extraW = node.NoWrap ? 24.0 : 4.0;
            var extraH = 10.0;
            if (string.Equals(firstAlign, "center", StringComparison.OrdinalIgnoreCase))
                geomX -= extraW * 0.5;
            else if (string.Equals(firstAlign, "right", StringComparison.OrdinalIgnoreCase))
                geomX -= extraW;
            geomW += extraW;
            geomH += extraH;
        }

        var xEmu = ToEmu(geomX, emuPerPx);
        var yEmu = ToEmu(geomY, emuPerPx);
        var cxEmu = Math.Max(6350L, ToEmu(geomW, emuPerPx));
        var cyEmu = Math.Max(6350L, ToEmu(geomH, emuPerPx));

        // Resolve effective opaque surface behind text inside this shape for alpha-blending Word text colors.
        var effectiveBgHex = ResolveShapeBackgroundHex(node, slideBgHex);

        var vAnchor = node.VerticalAnchor?.ToLowerInvariant() switch
        {
            "middle" or "center" or "ctr" => "ctr",
            "bottom" or "b" => "b",
            _ => "t",
        };
        // Word shrinks geometric shapes (e.g. circles/pills) to text width when txBox="1" + wrap="none" are combined.
        // Emit txBox="1" only on transparent/plain rect text boxes, and keep wrap="square" on filled/stroked shapes.
        var isGeometricAutoShape = node.IsEllipse || geomRadius > 0.5 || hasFill || hasStroke;
        var insets = node.TextInsets;
        if (hasText && isGeometricAutoShape && node.Paragraphs!.Count == 1 && vAnchor != "ctr")
        {
            var singlePara = node.Paragraphs[0];
            var maxFontPx = singlePara.Runs.Count > 0 ? singlePara.Runs.Max(static r => r.FontSizePx) : 20.0;
            var linePx = Math.Max(singlePara.LineHeightPx ?? maxFontPx * 1.25, maxFontPx * 1.15);
            var vertInsetPx = (insets?.TopPx ?? 0.0) + (insets?.BottomPx ?? 0.0);
            // Single-line filled/stroked pill/callout boxes whose CSS top+bottom padding + line height fill the box
            // render cleanly without bottom clipping when centered vertically with zero vertical insets.
            if (vertInsetPx + linePx >= geomH - 4.0)
                vAnchor = "ctr";
        }
        var singleCenteredBadge = hasText && vAnchor == "ctr" && node.Paragraphs!.Count == 1;

        var docPrId = nextDocPrId++;
        w.WriteStartElement("w", "r", NsW);
        w.WriteStartElement("mc", "AlternateContent", NsMc);
        w.WriteStartElement("mc", "Choice", NsMc);
        w.WriteAttributeString("Requires", "wps");
        w.WriteStartElement("w", "drawing", NsW);

        WriteAnchorOpen(w, xEmu, yEmu, cxEmu, cyEmu, behindDoc: false, relHeight, docPrId, node.Name, descr: null, noChangeAspect: false);

        w.WriteStartElement("a", "graphic", NsA);
        w.WriteStartElement("a", "graphicData", NsA);
        w.WriteAttributeString("uri", NsWps);

        w.WriteStartElement("wps", "wsp", NsWps);
        w.WriteStartElement("wps", "cNvSpPr", NsWps);
        if (hasText && !isGeometricAutoShape)
            w.WriteAttributeString("txBox", "1");
        w.WriteEndElement();

        w.WriteStartElement("wps", "spPr", NsWps);
        WriteDrawingXfrm(w, cxEmu, cyEmu, node.RotationDeg);
        WritePresetGeometry(w, node.IsEllipse, geomRadius, geomW, geomH);

        if (node.FillGradient is not null)
        {
            WriteLinearGradientFill(w, node.FillGradient);
        }
        else if (!string.IsNullOrWhiteSpace(node.FillHex))
        {
            WriteSolidRgbFill(w, node.FillHex!, node.FillAlpha * node.Opacity);
        }
        else
        {
            w.WriteStartElement("a", "noFill", NsA);
            w.WriteEndElement();
        }

        if (hasStroke)
        {
            w.WriteStartElement("a", "ln", NsA);
            w.WriteAttributeString("w", Math.Max(6350L, ToEmu(node.StrokeWidthPx, emuPerPx)).ToString(CultureInfo.InvariantCulture));
            WriteSolidRgbFill(w, node.StrokeHex!, node.StrokeAlpha * node.Opacity);
            w.WriteEndElement();
        }
        else
        {
            w.WriteStartElement("a", "ln", NsA);
            w.WriteStartElement("a", "noFill", NsA);
            w.WriteEndElement();
            w.WriteEndElement();
        }

        if (node.Shadow is not null)
        {
            WriteOuterShadow(w, node.Shadow, emuPerPx);
        }

        w.WriteEndElement(); // wps:spPr

        if (hasText)
        {
            w.WriteStartElement("wps", "txbx", NsWps);
            w.WriteStartElement("w", "txbxContent", NsW);
            WriteWordParagraphs(w, node.Paragraphs!, effectiveBgHex, emuPerPx, lang, registerHyperlink, registerList, useAutoLineSpacing: singleCenteredBadge);
            w.WriteEndElement(); // w:txbxContent
            w.WriteEndElement(); // wps:txbx
        }

        var lIns = insets is not null ? Math.Max(0L, ToEmu(insets.LeftPx, emuPerPx)) : 0L;
        var rIns = insets is not null ? Math.Max(0L, ToEmu(insets.RightPx, emuPerPx)) : 0L;
        // When Word vertically centers text (anchor="ctr"), omit CSS vertical insets so single-line pills/badges
        // never double-constrain vertical height and clip descenders.
        var tIns = vAnchor == "ctr" ? 0L : (insets is not null ? Math.Max(0L, ToEmu(insets.TopPx, emuPerPx)) : 0L);
        var bIns = vAnchor == "ctr" ? 0L : (insets is not null ? Math.Max(0L, ToEmu(insets.BottomPx, emuPerPx)) : 0L);

        // Word collapses a text box from its left edge when txBox="1" + wrap="none" is used, which breaks center/right
        // alignment and shrinks geometric shapes. Keep wrap="square" for geometric shapes and centered/right-aligned text.
        var firstParaAlign = hasText ? node.Paragraphs![0].Align : null;
        var alignNeedsBoxWidth = string.Equals(firstParaAlign, "center", StringComparison.OrdinalIgnoreCase)
            || string.Equals(firstParaAlign, "right", StringComparison.OrdinalIgnoreCase);

        w.WriteStartElement("wps", "bodyPr", NsWps);
        w.WriteAttributeString("rot", "0");
        w.WriteAttributeString("vert", "horz");
        w.WriteAttributeString("wrap", (node.NoWrap && !isGeometricAutoShape && !alignNeedsBoxWidth) ? "none" : "square");
        w.WriteAttributeString("lIns", lIns.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("tIns", tIns.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("rIns", rIns.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("bIns", bIns.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("anchor", vAnchor);
        w.WriteAttributeString("anchorCtr", "0");
        w.WriteStartElement("a", "noAutofit", NsA);
        w.WriteEndElement();
        w.WriteEndElement(); // wps:bodyPr

        w.WriteEndElement(); // wps:wsp
        w.WriteEndElement(); // a:graphicData
        w.WriteEndElement(); // a:graphic
        w.WriteEndElement(); // wp:anchor
        w.WriteEndElement(); // w:drawing
        w.WriteEndElement(); // mc:Choice
        w.WriteEndElement(); // mc:AlternateContent
        w.WriteEndElement(); // w:r
    }

    private static void WriteTableAnchor(
        XmlWriter w,
        ref uint nextDocPrId,
        uint relHeight,
        SlidesPptxNodeInput node,
        string slideBgHex,
        double emuPerPx,
        string lang,
        Func<string?, string?> registerHyperlink,
        Func<string, string, string, int, int, long, long, int> registerList)
    {
        var cells = node.TableCells;
        if (cells is not { Count: > 0 }) return;

        var rows = cells.Max(static c => c.Row + Math.Max(1, c.RowSpan));
        var cols = cells.Max(static c => c.Column + Math.Max(1, c.ColSpan));
        if (rows <= 0 || cols <= 0) return;

        var colWidthsPx = new double[cols];
        if (node.ColumnWidthsPx is { Count: > 0 } cw)
        {
            var sumMeasured = 0.0;
            for (var c = 0; c < cols; c++)
            {
                colWidthsPx[c] = c < cw.Count && cw[c] > 4 ? cw[c] : Math.Max(40.0, node.Width / cols);
                sumMeasured += colWidthsPx[c];
            }
            if (sumMeasured > 1 && Math.Abs(sumMeasured - node.Width) > 2)
            {
                var factor = node.Width / sumMeasured;
                for (var c = 0; c < cols; c++) colWidthsPx[c] *= factor;
            }
        }
        else
        {
            var even = Math.Max(40.0, node.Width / cols);
            for (var c = 0; c < cols; c++) colWidthsPx[c] = even;
        }

        var colWidthsTwips = new long[cols];
        long totalTableWidthTwips = 0;
        for (var c = 0; c < cols; c++)
        {
            colWidthsTwips[c] = Math.Max(120L, ToTwips(colWidthsPx[c], emuPerPx));
            totalTableWidthTwips += colWidthsTwips[c];
        }

        var rowHeightsTwips = new long[rows];
        var hasMeasuredRowHeights = node.RowHeightsPx is { Count: > 0 };
        long sumRowHeightsTwips = 0;
        for (var r = 0; r < rows; r++)
        {
            var px = hasMeasuredRowHeights && r < node.RowHeightsPx!.Count && node.RowHeightsPx[r] > 8
                ? node.RowHeightsPx[r]
                : Math.Max(32.0, node.Height / rows);
            rowHeightsTwips[r] = Math.Max(180L, ToTwips(px, emuPerPx));
            sumRowHeightsTwips += rowHeightsTwips[r];
        }

        // Build exact occupancy grid so RowSpan (vMerge) and ColSpan (gridSpan) map cleanly into WordprocessingML.
        var grid = new SlidesPptxTableCell?[rows, cols];
        foreach (var cell in cells)
        {
            var rs = Math.Max(1, cell.RowSpan);
            var cs = Math.Max(1, cell.ColSpan);
            for (var rr = cell.Row; rr < Math.Min(rows, cell.Row + rs); rr++)
            {
                for (var cc = cell.Column; cc < Math.Min(cols, cell.Column + cs); cc++)
                {
                    grid[rr, cc] = cell;
                }
            }
        }

        // Give the transparent table host generous vertical room so bottom rows and the trailing paragraph never clip.
        var xEmu = ToEmu(node.X, emuPerPx);
        var yEmu = ToEmu(node.Y, emuPerPx);
        var cxEmu = Math.Max(6350L, totalTableWidthTwips * 635L + 12700L);
        var cyEmu = Math.Max(6350L, Math.Max(ToEmu(node.Height + 72.0, emuPerPx), sumRowHeightsTwips * 635L + 220000L));

        var docPrId = nextDocPrId++;
        w.WriteStartElement("w", "r", NsW);
        w.WriteStartElement("mc", "AlternateContent", NsMc);
        w.WriteStartElement("mc", "Choice", NsMc);
        w.WriteAttributeString("Requires", "wps");
        w.WriteStartElement("w", "drawing", NsW);

        WriteAnchorOpen(w, xEmu, yEmu, cxEmu, cyEmu, behindDoc: false, relHeight, docPrId, node.Name, descr: null, noChangeAspect: false);

        w.WriteStartElement("a", "graphic", NsA);
        w.WriteStartElement("a", "graphicData", NsA);
        w.WriteAttributeString("uri", NsWps);

        w.WriteStartElement("wps", "wsp", NsWps);
        w.WriteStartElement("wps", "cNvSpPr", NsWps);
        w.WriteAttributeString("txBox", "1");
        w.WriteEndElement();

        w.WriteStartElement("wps", "spPr", NsWps);
        WriteDrawingXfrm(w, cxEmu, cyEmu, node.RotationDeg);
        WritePresetGeometry(w, isEllipse: false, cornerRadiusPx: 0, widthPx: node.Width, heightPx: node.Height);
        w.WriteStartElement("a", "noFill", NsA);
        w.WriteEndElement();
        w.WriteStartElement("a", "ln", NsA);
        w.WriteStartElement("a", "noFill", NsA);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement(); // wps:spPr

        w.WriteStartElement("wps", "txbx", NsWps);
        w.WriteStartElement("w", "txbxContent", NsW);

        w.WriteStartElement("w", "tbl", NsW);
        w.WriteStartElement("w", "tblPr", NsW);
        w.WriteStartElement("w", "tblW", NsW);
        w.WriteAttributeString("w", "w", NsW, totalTableWidthTwips.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("w", "type", NsW, "dxa");
        w.WriteEndElement();
        w.WriteStartElement("w", "tblBorders", NsW);
        foreach (var edge in new[] { "top", "left", "bottom", "right", "insideH", "insideV" })
        {
            w.WriteStartElement("w", edge, NsW);
            w.WriteAttributeString("w", "val", NsW, "none");
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("w", "tblLayout", NsW);
        w.WriteAttributeString("w", "type", NsW, "fixed");
        w.WriteEndElement();
        w.WriteStartElement("w", "tblCellMar", NsW);
        foreach (var edge in new[] { "top", "left", "bottom", "right" })
        {
            w.WriteStartElement("w", edge, NsW);
            w.WriteAttributeString("w", "w", NsW, "0");
            w.WriteAttributeString("w", "type", NsW, "dxa");
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteEndElement(); // w:tblPr

        w.WriteStartElement("w", "tblGrid", NsW);
        for (var c = 0; c < cols; c++)
        {
            w.WriteStartElement("w", "gridCol", NsW);
            w.WriteAttributeString("w", "w", NsW, colWidthsTwips[c].ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }
        w.WriteEndElement(); // w:tblGrid

        for (var r = 0; r < rows; r++)
        {
            w.WriteStartElement("w", "tr", NsW);
            w.WriteStartElement("w", "trPr", NsW);
            w.WriteStartElement("w", "trHeight", NsW);
            w.WriteAttributeString("w", "val", NsW, rowHeightsTwips[r].ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("w", "hRule", NsW, hasMeasuredRowHeights ? "exact" : "atLeast");
            w.WriteEndElement();
            w.WriteEndElement(); // w:trPr

            var c = 0;
            while (c < cols)
            {
                var cell = grid[r, c];
                if (cell is null)
                {
                    WriteEmptyTableCell(w, colWidthsTwips[c]);
                    c++;
                    continue;
                }

                // Columns covered by an earlier horizontal span in the same row are omitted in WordprocessingML
                // (represented by gridSpan on the anchor cell).
                if (cell.Column < c)
                {
                    c++;
                    continue;
                }

                var colSpan = Math.Min(Math.Max(1, cell.ColSpan), cols - c);
                long spanWidthTwips = 0;
                for (var k = 0; k < colSpan; k++) spanWidthTwips += colWidthsTwips[c + k];

                var isVerticalStart = cell.Row == r;
                var isVerticalContinuation = cell.Row < r;
                var hasRowSpan = cell.RowSpan > 1;

                var cellBgHex = !string.IsNullOrWhiteSpace(cell.FillHex)
                    ? BlendHex(CleanHex(cell.FillHex, slideBgHex), slideBgHex, cell.FillAlpha)
                    : slideBgHex;

                w.WriteStartElement("w", "tc", NsW);
                w.WriteStartElement("w", "tcPr", NsW);
                w.WriteStartElement("w", "tcW", NsW);
                w.WriteAttributeString("w", "w", NsW, spanWidthTwips.ToString(CultureInfo.InvariantCulture));
                w.WriteAttributeString("w", "type", NsW, "dxa");
                w.WriteEndElement();

                if (colSpan > 1)
                {
                    w.WriteStartElement("w", "gridSpan", NsW);
                    w.WriteAttributeString("w", "val", NsW, colSpan.ToString(CultureInfo.InvariantCulture));
                    w.WriteEndElement();
                }

                if (hasRowSpan)
                {
                    w.WriteStartElement("w", "vMerge", NsW);
                    if (isVerticalStart)
                        w.WriteAttributeString("w", "val", NsW, "restart");
                    w.WriteEndElement();
                }

                WriteTableCellBorders(w, cell, cellBgHex, emuPerPx, isVerticalStart, r == Math.Min(rows - 1, cell.Row + Math.Max(1, cell.RowSpan) - 1));

                if (!string.IsNullOrWhiteSpace(cell.FillHex))
                {
                    w.WriteStartElement("w", "shd", NsW);
                    w.WriteAttributeString("w", "val", NsW, "clear");
                    w.WriteAttributeString("w", "color", NsW, "auto");
                    w.WriteAttributeString("w", "fill", NsW, cellBgHex);
                    w.WriteEndElement();
                }

                var vAlign = cell.VerticalAlign?.ToLowerInvariant() switch
                {
                    "middle" or "center" or "ctr" => "center",
                    "bottom" or "b" => "bottom",
                    _ => "center",
                };
                var pad = cell.Padding;
                var padLeft = pad is not null ? Math.Max(0L, ToTwips(pad.LeftPx, emuPerPx)) : 90L;
                var padRight = pad is not null ? Math.Max(0L, ToTwips(pad.RightPx, emuPerPx)) : 90L;
                // In Microsoft Word, explicit vertical tcMar adds on top of w:trHeight, inflating measured rows and
                // pushing trailing rows past the table host box. When rows use exact measured heights with vertical
                // centering, zero vertical cell margins keep each row at its exact browser-measured height.
                long padTop;
                long padBottom;
                if (hasMeasuredRowHeights && vAlign == "center")
                {
                    padTop = 0L;
                    padBottom = 0L;
                }
                else
                {
                    var rawPadTop = pad is not null ? Math.Max(0L, ToTwips(pad.TopPx, emuPerPx)) : 60L;
                    var rawPadBottom = pad is not null ? Math.Max(0L, ToTwips(pad.BottomPx, emuPerPx)) : 60L;
                    var spanRowTwips = 0L;
                    for (var rr = r; rr < Math.Min(rows, r + Math.Max(1, cell.RowSpan)); rr++) spanRowTwips += rowHeightsTwips[rr];
                    var cellMaxFontTwips = cell.Paragraphs is { Count: > 0 }
                        ? cell.Paragraphs.SelectMany(static p => p.Runs).Select(r0 => ToTwips(r0.FontSizePx * 1.25, emuPerPx)).DefaultIfEmpty(220L).Max()
                        : 220L;
                    var maxVertPadEach = Math.Max(0L, (spanRowTwips - cellMaxFontTwips) / 2L);
                    padTop = Math.Min(rawPadTop, maxVertPadEach);
                    padBottom = Math.Min(rawPadBottom, maxVertPadEach);
                }
                w.WriteStartElement("w", "tcMar", NsW);
                WriteTcMarginSide(w, "top", padTop);
                WriteTcMarginSide(w, "left", padLeft);
                WriteTcMarginSide(w, "bottom", padBottom);
                WriteTcMarginSide(w, "right", padRight);
                w.WriteEndElement();

                w.WriteStartElement("w", "vAlign", NsW);
                w.WriteAttributeString("w", "val", NsW, vAlign);
                w.WriteEndElement();

                w.WriteEndElement(); // w:tcPr

                if (!isVerticalContinuation && cell.Paragraphs is { Count: > 0 })
                {
                    WriteWordParagraphs(w, cell.Paragraphs, cellBgHex, emuPerPx, lang, registerHyperlink, registerList, useAutoLineSpacing: true);
                }
                else
                {
                    WriteMinimalAnchorParagraph(w, pageBreakBefore: false, static _ => { });
                }

                w.WriteEndElement(); // w:tc
                c += colSpan;
            }

            w.WriteEndElement(); // w:tr
        }

        w.WriteEndElement(); // w:tbl

        // WordprocessingML requires a trailing paragraph after a table inside w:txbxContent.
        WriteMinimalAnchorParagraph(w, pageBreakBefore: false, static _ => { });

        w.WriteEndElement(); // w:txbxContent
        w.WriteEndElement(); // wps:txbx

        w.WriteStartElement("wps", "bodyPr", NsWps);
        w.WriteAttributeString("rot", "0");
        w.WriteAttributeString("vert", "horz");
        w.WriteAttributeString("wrap", "square");
        w.WriteAttributeString("lIns", "0");
        w.WriteAttributeString("tIns", "0");
        w.WriteAttributeString("rIns", "0");
        w.WriteAttributeString("bIns", "0");
        w.WriteAttributeString("anchor", "t");
        w.WriteAttributeString("anchorCtr", "0");
        w.WriteStartElement("a", "noAutofit", NsA);
        w.WriteEndElement();
        w.WriteEndElement(); // wps:bodyPr

        w.WriteEndElement(); // wps:wsp
        w.WriteEndElement(); // a:graphicData
        w.WriteEndElement(); // a:graphic
        w.WriteEndElement(); // wp:anchor
        w.WriteEndElement(); // w:drawing
        w.WriteEndElement(); // mc:Choice
        w.WriteEndElement(); // mc:AlternateContent
        w.WriteEndElement(); // w:r
    }

    private static void WritePictureAnchor(
        XmlWriter w,
        ref uint nextDocPrId,
        uint relHeight,
        SlidesPptxNodeInput node,
        double emuPerPx,
        Func<byte[], string, string> registerMedia)
    {
        if (node.Image is null) return;
        var pngBytes = node.Image.PngFallbackBytes is { Length: > 0 } b ? b : SlidesPptxPackageWriter.MinimalTransparentPng;
        var pngRelId = registerMedia(pngBytes, "png");
        string? svgRelId = null;
        if (node.Image.SvgBytes is { Length: > 0 } svgBytes)
        {
            svgRelId = registerMedia(svgBytes, "svg");
        }

        var hasStroke = !string.IsNullOrWhiteSpace(node.StrokeHex) && node.StrokeWidthPx > 0.05;
        var strokeInset = hasStroke ? node.StrokeWidthPx * 0.5 : 0.0;
        var geomX = node.X + strokeInset;
        var geomY = node.Y + strokeInset;
        var geomW = Math.Max(1.0, node.Width - strokeInset * 2.0);
        var geomH = Math.Max(1.0, node.Height - strokeInset * 2.0);
        var geomRadius = Math.Max(0.0, node.CornerRadiusPx - strokeInset);

        var xEmu = ToEmu(geomX, emuPerPx);
        var yEmu = ToEmu(geomY, emuPerPx);
        var cxEmu = Math.Max(6350L, ToEmu(geomW, emuPerPx));
        var cyEmu = Math.Max(6350L, ToEmu(geomH, emuPerPx));

        var docPrId = nextDocPrId++;
        var descr = string.IsNullOrWhiteSpace(node.Image.AltText) ? null : node.Image.AltText;

        w.WriteStartElement("w", "r", NsW);
        w.WriteStartElement("w", "drawing", NsW);
        WriteAnchorOpen(w, xEmu, yEmu, cxEmu, cyEmu, behindDoc: false, relHeight, docPrId, node.Name, descr, noChangeAspect: false);

        w.WriteStartElement("a", "graphic", NsA);
        w.WriteStartElement("a", "graphicData", NsA);
        w.WriteAttributeString("uri", NsPic);

        w.WriteStartElement("pic", "pic", NsPic);
        w.WriteStartElement("pic", "nvPicPr", NsPic);
        w.WriteStartElement("pic", "cNvPr", NsPic);
        w.WriteAttributeString("id", docPrId.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("name", SanitizeXmlText(node.Name));
        if (descr is not null)
            w.WriteAttributeString("descr", SanitizeXmlText(descr));
        w.WriteEndElement();
        w.WriteStartElement("pic", "cNvPicPr", NsPic);
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("pic", "blipFill", NsPic);
        w.WriteStartElement("a", "blip", NsA);
        w.WriteAttributeString("r", "embed", NsR, pngRelId);
        if (node.Opacity < 0.996)
        {
            w.WriteStartElement("a", "alphaModFix", NsA);
            w.WriteAttributeString("amt", Math.Clamp((int)Math.Round(node.Opacity * 100000.0), 0, 100000).ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }
        if (!string.IsNullOrWhiteSpace(svgRelId))
        {
            w.WriteStartElement("a", "extLst", NsA);
            w.WriteStartElement("a", "ext", NsA);
            w.WriteAttributeString("uri", SvgBlipExtUri);
            w.WriteStartElement("asvg", "svgBlip", NsAsvg);
            w.WriteAttributeString("r", "embed", NsR, svgRelId);
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement(); // a:blip

        // Honor CSS object-fit: cover / contain with exact OOXML <a:srcRect> math (before <a:stretch>).
        if (node.Image is { NaturalWidth: > 0, NaturalHeight: > 0 } img
            && !string.IsNullOrWhiteSpace(img.ObjectFit))
        {
            var fit = img.ObjectFit.Trim().ToLowerInvariant();
            if (fit is "cover" or "contain")
            {
                var boxW = Math.Max(1.0, node.Width);
                var boxH = Math.Max(1.0, node.Height);
                var s = fit == "cover"
                    ? Math.Max(boxW / img.NaturalWidth, boxH / img.NaturalHeight)
                    : Math.Min(boxW / img.NaturalWidth, boxH / img.NaturalHeight);
                var fw = boxW / (img.NaturalWidth * s);
                var fh = boxH / (img.NaturalHeight * s);
                var px = Math.Clamp(img.ObjectPositionX, 0.0, 1.0);
                var py = Math.Clamp(img.ObjectPositionY, 0.0, 1.0);
                var l = (int)Math.Round((1.0 - fw) * px * 100000.0);
                var r = (int)Math.Round((1.0 - fw) * (1.0 - px) * 100000.0);
                var t = (int)Math.Round((1.0 - fh) * py * 100000.0);
                var bCrop = (int)Math.Round((1.0 - fh) * (1.0 - py) * 100000.0);
                if (Math.Abs(l) > 250 || Math.Abs(r) > 250 || Math.Abs(t) > 250 || Math.Abs(bCrop) > 250)
                {
                    w.WriteStartElement("a", "srcRect", NsA);
                    if (l != 0) w.WriteAttributeString("l", l.ToString(CultureInfo.InvariantCulture));
                    if (t != 0) w.WriteAttributeString("t", t.ToString(CultureInfo.InvariantCulture));
                    if (r != 0) w.WriteAttributeString("r", r.ToString(CultureInfo.InvariantCulture));
                    if (bCrop != 0) w.WriteAttributeString("b", bCrop.ToString(CultureInfo.InvariantCulture));
                    w.WriteEndElement();
                }
            }
        }

        w.WriteStartElement("a", "stretch", NsA);
        w.WriteStartElement("a", "fillRect", NsA);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement(); // pic:blipFill

        w.WriteStartElement("pic", "spPr", NsPic);
        WriteDrawingXfrm(w, cxEmu, cyEmu, node.RotationDeg);
        WritePresetGeometry(w, node.IsEllipse, geomRadius, geomW, geomH);
        if (!string.IsNullOrWhiteSpace(node.FillHex))
        {
            WriteSolidRgbFill(w, node.FillHex!, node.FillAlpha);
        }
        if (hasStroke)
        {
            w.WriteStartElement("a", "ln", NsA);
            w.WriteAttributeString("w", Math.Max(6350L, ToEmu(node.StrokeWidthPx, emuPerPx)).ToString(CultureInfo.InvariantCulture));
            WriteSolidRgbFill(w, node.StrokeHex!, node.StrokeAlpha);
            w.WriteEndElement();
        }
        if (node.Shadow is not null)
        {
            WriteOuterShadow(w, node.Shadow, emuPerPx);
        }
        w.WriteEndElement(); // pic:spPr

        w.WriteEndElement(); // pic:pic
        w.WriteEndElement(); // a:graphicData
        w.WriteEndElement(); // a:graphic
        w.WriteEndElement(); // wp:anchor
        w.WriteEndElement(); // w:drawing
        w.WriteEndElement(); // w:r
    }

    private static void WriteChartAnchor(
        XmlWriter w,
        ref uint nextDocPrId,
        uint relHeight,
        SlidesPptxNodeInput node,
        double emuPerPx,
        Func<SlidesPptxChartInput, string> registerChart)
    {
        var chartRelId = registerChart(node.Chart!);
        var xEmu = ToEmu(node.X, emuPerPx);
        var yEmu = ToEmu(node.Y, emuPerPx);
        var cxEmu = Math.Max(120L * (long)Math.Round(emuPerPx), ToEmu(Math.Max(120.0, node.Width), emuPerPx));
        var cyEmu = Math.Max(120L * (long)Math.Round(emuPerPx), ToEmu(Math.Max(120.0, node.Height), emuPerPx));

        var docPrId = nextDocPrId++;
        w.WriteStartElement("w", "r", NsW);
        w.WriteStartElement("w", "drawing", NsW);
        WriteAnchorOpen(w, xEmu, yEmu, cxEmu, cyEmu, behindDoc: false, relHeight, docPrId, node.Name, descr: null, noChangeAspect: false);

        w.WriteStartElement("a", "graphic", NsA);
        w.WriteStartElement("a", "graphicData", NsA);
        w.WriteAttributeString("uri", NsC);
        w.WriteStartElement("c", "chart", NsC);
        w.WriteAttributeString("r", "id", NsR, chartRelId);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteEndElement(); // wp:anchor
        w.WriteEndElement(); // w:drawing
        w.WriteEndElement(); // w:r
    }

    private static void WriteSpeakerNotesPage(
        XmlWriter w,
        ref uint nextDocPrId,
        int slideNumber,
        string slideId,
        string notesText,
        SlidesPptxThemePalette theme,
        double emuPerPx,
        long pageWidthEmu,
        long pageHeightEmu,
        string lang)
    {
        var bodyFont = string.IsNullOrWhiteSpace(theme.BodyFont) ? "Segoe UI" : theme.BodyFont;
        var headingFont = string.IsNullOrWhiteSpace(theme.HeadingFont) ? bodyFont : theme.HeadingFont;
        var padEmu = ToEmu(96.0, emuPerPx);
        var boxW = Math.Max(6350L, pageWidthEmu - padEmu * 2);
        var boxH = Math.Max(6350L, pageHeightEmu - padEmu * 2);

        var bgId = nextDocPrId++;
        var boxId = nextDocPrId++;
        WriteMinimalAnchorParagraph(w, pageBreakBefore: true, writer =>
        {
            // Light neutral notes page canvas.
            writer.WriteStartElement("w", "r", NsW);
            writer.WriteStartElement("mc", "AlternateContent", NsMc);
            writer.WriteStartElement("mc", "Choice", NsMc);
            writer.WriteAttributeString("Requires", "wps");
            writer.WriteStartElement("w", "drawing", NsW);
            WriteAnchorOpen(writer, 0, 0, pageWidthEmu, pageHeightEmu, behindDoc: true, 251658240u, bgId, $"Slide {slideNumber} Notes Background", null, false);
            writer.WriteStartElement("a", "graphic", NsA);
            writer.WriteStartElement("a", "graphicData", NsA);
            writer.WriteAttributeString("uri", NsWps);
            writer.WriteStartElement("wps", "wsp", NsWps);
            writer.WriteStartElement("wps", "cNvSpPr", NsWps);
            writer.WriteEndElement();
            writer.WriteStartElement("wps", "spPr", NsWps);
            WriteDrawingXfrm(writer, pageWidthEmu, pageHeightEmu, 0);
            WritePresetGeometry(writer, false, 0, 1, 1);
            WriteSolidRgbFill(writer, "F8FAFC", 1.0);
            writer.WriteStartElement("a", "ln", NsA);
            writer.WriteStartElement("a", "noFill", NsA);
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteStartElement("wps", "bodyPr", NsWps);
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();

            // Notes content box.
            writer.WriteStartElement("w", "r", NsW);
            writer.WriteStartElement("mc", "AlternateContent", NsMc);
            writer.WriteStartElement("mc", "Choice", NsMc);
            writer.WriteAttributeString("Requires", "wps");
            writer.WriteStartElement("w", "drawing", NsW);
            WriteAnchorOpen(writer, padEmu, padEmu, boxW, boxH, behindDoc: false, 251660288u, boxId, $"Slide {slideNumber} Notes", null, false);
            writer.WriteStartElement("a", "graphic", NsA);
            writer.WriteStartElement("a", "graphicData", NsA);
            writer.WriteAttributeString("uri", NsWps);
            writer.WriteStartElement("wps", "wsp", NsWps);
            writer.WriteStartElement("wps", "cNvSpPr", NsWps);
            writer.WriteAttributeString("txBox", "1");
            writer.WriteEndElement();
            writer.WriteStartElement("wps", "spPr", NsWps);
            WriteDrawingXfrm(writer, boxW, boxH, 0);
            WritePresetGeometry(writer, false, 0, 1, 1);
            writer.WriteStartElement("a", "noFill", NsA);
            writer.WriteEndElement();
            writer.WriteStartElement("a", "ln", NsA);
            writer.WriteStartElement("a", "noFill", NsA);
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteStartElement("wps", "txbx", NsWps);
            writer.WriteStartElement("w", "txbxContent", NsW);

            // Header paragraph
            writer.WriteStartElement("w", "p", NsW);
            writer.WriteStartElement("w", "pPr", NsW);
            writer.WriteStartElement("w", "spacing", NsW);
            writer.WriteAttributeString("w", "before", NsW, "0");
            writer.WriteAttributeString("w", "after", NsW, "200");
            writer.WriteEndElement();
            writer.WriteEndElement();
            WriteWordRun(writer, $"Slide {slideNumber} ({slideId}) — Speaker Notes", headingFont, 32, bold: true, italic: false, underline: false, strikethrough: false, "0F172A", null, false, null, 0, lang);
            writer.WriteEndElement();

            // Notes body paragraphs
            var lines = notesText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            foreach (var line in lines)
            {
                writer.WriteStartElement("w", "p", NsW);
                writer.WriteStartElement("w", "pPr", NsW);
                writer.WriteStartElement("w", "spacing", NsW);
                writer.WriteAttributeString("w", "before", NsW, "0");
                writer.WriteAttributeString("w", "after", NsW, "120");
                writer.WriteAttributeString("w", "line", NsW, "300");
                writer.WriteAttributeString("w", "lineRule", NsW, "auto");
                writer.WriteEndElement();
                writer.WriteEndElement();
                if (!string.IsNullOrEmpty(line))
                    WriteWordRun(writer, line, bodyFont, 24, bold: false, italic: false, underline: false, strikethrough: false, "1E293B", null, false, null, 0, lang);
                writer.WriteEndElement();
            }

            writer.WriteEndElement(); // w:txbxContent
            writer.WriteEndElement(); // wps:txbx
            writer.WriteStartElement("wps", "bodyPr", NsWps);
            writer.WriteAttributeString("wrap", "square");
            writer.WriteAttributeString("lIns", "0");
            writer.WriteAttributeString("tIns", "0");
            writer.WriteAttributeString("rIns", "0");
            writer.WriteAttributeString("bIns", "0");
            writer.WriteAttributeString("anchor", "t");
            writer.WriteStartElement("a", "noAutofit", NsA);
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
            writer.WriteEndElement();
        });
    }

    private static void WriteWordParagraphs(
        XmlWriter w,
        IReadOnlyList<SlidesPptxParagraph> paragraphs,
        string surfaceBgHex,
        double emuPerPx,
        string lang,
        Func<string?, string?> registerHyperlink,
        Func<string, string, string, int, int, long, long, int> registerList,
        bool useAutoLineSpacing = false)
    {
        for (var pIdx = 0; pIdx < paragraphs.Count; pIdx++)
        {
            var para = paragraphs[pIdx];
            var isLast = pIdx == paragraphs.Count - 1;
            var firstRun = para.Runs.FirstOrDefault();

            w.WriteStartElement("w", "p", NsW);
            w.WriteStartElement("w", "pPr", NsW);

            // Real Word list numbering for bulleted and ordered lists.
            int? numId = null;
            if (para.ListKind is "bullet" or "ordered")
            {
                var bulletHex = CleanHex(para.BulletColorHex, firstRun?.ColorHex ?? "38BDF8");
                var fontFamily = string.IsNullOrWhiteSpace(firstRun?.FontFamily) ? "Segoe UI" : firstRun!.FontFamily;
                var fontSizeHalfPt = ToHalfPoints(firstRun?.FontSizePx ?? 28.0, emuPerPx);
                var startAt = para.OrderedStartAt is > 0 ? para.OrderedStartAt.Value : 1;
                var level = Math.Clamp(para.ListLevel, 0, 8);
                var marginLeftPx = para.MarginLeftPx > 0 ? para.MarginLeftPx : 26.0 * (level + 1);
                var hangingPx = para.IndentPx < 0 ? Math.Abs(para.IndentPx) : 20.0;
                numId = registerList(
                    para.ListKind,
                    bulletHex,
                    fontFamily,
                    fontSizeHalfPt,
                    startAt,
                    Math.Max(180L, ToTwips(marginLeftPx, emuPerPx)),
                    Math.Max(120L, ToTwips(hangingPx, emuPerPx)));
            }

            if (numId.HasValue)
            {
                w.WriteStartElement("w", "numPr", NsW);
                w.WriteStartElement("w", "ilvl", NsW);
                w.WriteAttributeString("w", "val", NsW, Math.Clamp(para.ListLevel, 0, 8).ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
                w.WriteStartElement("w", "numId", NsW);
                w.WriteAttributeString("w", "val", NsW, numId.Value.ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
                w.WriteEndElement();
            }

            // Spacing: before, after, and line height.
            var beforeTwips = pIdx > 0 && para.SpaceBeforePx > 0.5 ? Math.Max(0L, ToTwips(para.SpaceBeforePx, emuPerPx)) : 0L;
            var afterTwips = !isLast && para.SpaceAfterPx > 0.5 ? Math.Max(0L, ToTwips(para.SpaceAfterPx, emuPerPx)) : 0L;
            w.WriteStartElement("w", "spacing", NsW);
            w.WriteAttributeString("w", "before", NsW, beforeTwips.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("w", "after", NsW, afterTwips.ToString(CultureInfo.InvariantCulture));
            if (useAutoLineSpacing)
            {
                w.WriteAttributeString("w", "line", NsW, "240");
                w.WriteAttributeString("w", "lineRule", NsW, "auto");
            }
            else if (para.LineHeightPx is > 0 and double lh)
            {
                var maxRunFontPx = para.Runs.Count > 0 ? para.Runs.Max(static r => r.FontSizePx) : 28.0;
                var lineTwips = Math.Max(80L, ToTwips(lh, emuPerPx));
                var minFontTwips = Math.Max(80L, ToTwips(maxRunFontPx * 0.96, emuPerPx));
                var effectiveLineTwips = Math.Max(lineTwips, minFontTwips);
                // Exact line spacing preserves tight display headings without Word inflating vertical rhythm.
                w.WriteAttributeString("w", "line", NsW, effectiveLineTwips.ToString(CultureInfo.InvariantCulture));
                w.WriteAttributeString("w", "lineRule", NsW, "exact");
            }
            w.WriteEndElement();

            // Explicit indentation for non-list indented paragraphs (lists get indentation from numbering.xml).
            if (!numId.HasValue && (para.MarginLeftPx > 0.5 || Math.Abs(para.IndentPx) > 0.5))
            {
                w.WriteStartElement("w", "ind", NsW);
                if (para.MarginLeftPx > 0.5)
                    w.WriteAttributeString("w", "left", NsW, ToTwips(para.MarginLeftPx, emuPerPx).ToString(CultureInfo.InvariantCulture));
                if (para.IndentPx > 0.5)
                    w.WriteAttributeString("w", "firstLine", NsW, ToTwips(para.IndentPx, emuPerPx).ToString(CultureInfo.InvariantCulture));
                else if (para.IndentPx < -0.5)
                    w.WriteAttributeString("w", "hanging", NsW, ToTwips(-para.IndentPx, emuPerPx).ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
            }

            // Alignment.
            var jc = para.Align?.ToLowerInvariant() switch
            {
                "center" => "center",
                "right" => "right",
                "justify" => "both",
                _ => "left",
            };
            w.WriteStartElement("w", "jc", NsW);
            w.WriteAttributeString("w", "val", NsW, jc);
            w.WriteEndElement();

            // Default paragraph run properties keep empty lines / end-of-paragraph markers at the right size.
            if (firstRun is not null)
            {
                var defSz = ToHalfPoints(firstRun.FontSizePx, emuPerPx);
                w.WriteStartElement("w", "rPr", NsW);
                WriteRunFontElement(w, string.IsNullOrWhiteSpace(firstRun.FontFamily) ? "Segoe UI" : firstRun.FontFamily);
                w.WriteStartElement("w", "sz", NsW);
                w.WriteAttributeString("w", "val", NsW, defSz.ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
                w.WriteStartElement("w", "szCs", NsW);
                w.WriteAttributeString("w", "val", NsW, defSz.ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
                w.WriteEndElement();
            }

            w.WriteEndElement(); // w:pPr

            // Emit styled runs (with hyperlinks and explicit soft line breaks).
            foreach (var run in para.Runs)
            {
                var fontFamily = string.IsNullOrWhiteSpace(run.FontFamily) ? "Segoe UI" : run.FontFamily;
                var szHalfPt = ToHalfPoints(run.FontSizePx, emuPerPx);
                var rawColorHex = run.TextGradient is { Stops.Count: > 0 } grad
                    ? CleanHex(grad.Stops[0].ColorHex, CleanHex(run.ColorHex, "F8FAFC"))
                    : CleanHex(run.ColorHex, "F8FAFC");
                var colorHex = run.ColorAlpha < 0.996
                    ? BlendHex(rawColorHex, surfaceBgHex, run.ColorAlpha)
                    : rawColorHex;

                string? highlightHex = null;
                if (!string.IsNullOrWhiteSpace(run.HighlightHex))
                {
                    var cleanHi = CleanHex(run.HighlightHex, surfaceBgHex);
                    highlightHex = run.HighlightAlpha < 0.996
                        ? BlendHex(cleanHi, surfaceBgHex, run.HighlightAlpha)
                        : cleanHi;
                }

                long? letterSpacingTwips = run.LetterSpacingPx is { } ls && Math.Abs(ls) > 0.05
                    ? ToTwips(ls, emuPerPx)
                    : null;

                var linkRelId = registerHyperlink(run.Href);
                if (!string.IsNullOrEmpty(run.Text))
                {
                    if (linkRelId is not null)
                    {
                        w.WriteStartElement("w", "hyperlink", NsW);
                        w.WriteAttributeString("r", "id", NsR, linkRelId);
                        w.WriteAttributeString("w", "history", NsW, "1");
                    }

                    WriteWordRun(
                        w,
                        run.Text,
                        fontFamily,
                        szHalfPt,
                        run.Bold,
                        run.Italic,
                        run.Underline,
                        run.Strikethrough,
                        colorHex,
                        letterSpacingTwips,
                        run.AllCaps,
                        highlightHex,
                        run.BaselinePercent,
                        lang,
                        run.TextGradient);

                    if (linkRelId is not null)
                    {
                        w.WriteEndElement(); // w:hyperlink
                    }
                }

                if (run.LineBreakAfter)
                {
                    w.WriteStartElement("w", "r", NsW);
                    w.WriteStartElement("w", "rPr", NsW);
                    WriteRunFontElement(w, fontFamily);
                    w.WriteStartElement("w", "sz", NsW);
                    w.WriteAttributeString("w", "val", NsW, szHalfPt.ToString(CultureInfo.InvariantCulture));
                    w.WriteEndElement();
                    w.WriteStartElement("w", "szCs", NsW);
                    w.WriteAttributeString("w", "val", NsW, szHalfPt.ToString(CultureInfo.InvariantCulture));
                    w.WriteEndElement();
                    w.WriteEndElement();
                    w.WriteStartElement("w", "br", NsW);
                    w.WriteEndElement();
                    w.WriteEndElement();
                }
            }

            w.WriteEndElement(); // w:p
        }
    }

    private static void WriteWordRun(
        XmlWriter w,
        string text,
        string fontFamily,
        int fontSizeHalfPt,
        bool bold,
        bool italic,
        bool underline,
        bool strikethrough,
        string colorHex,
        long? letterSpacingTwips,
        bool allCaps,
        string? highlightHex,
        int baselinePercent,
        string lang,
        SlidesPptxLinearGradient? textGradient = null)
    {
        w.WriteStartElement("w", "r", NsW);
        w.WriteStartElement("w", "rPr", NsW);
        WriteRunFontElement(w, fontFamily);
        if (bold)
        {
            w.WriteStartElement("w", "b", NsW);
            w.WriteEndElement();
            w.WriteStartElement("w", "bCs", NsW);
            w.WriteEndElement();
        }
        if (italic)
        {
            w.WriteStartElement("w", "i", NsW);
            w.WriteEndElement();
            w.WriteStartElement("w", "iCs", NsW);
            w.WriteEndElement();
        }
        if (allCaps)
        {
            w.WriteStartElement("w", "caps", NsW);
            w.WriteEndElement();
        }
        if (strikethrough)
        {
            w.WriteStartElement("w", "strike", NsW);
            w.WriteEndElement();
        }
        w.WriteStartElement("w", "color", NsW);
        w.WriteAttributeString("w", "val", NsW, colorHex);
        w.WriteEndElement();
        if (letterSpacingTwips is { } spc && spc != 0)
        {
            w.WriteStartElement("w", "spacing", NsW);
            w.WriteAttributeString("w", "val", NsW, Math.Clamp(spc, -200L, 600L).ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }
        w.WriteStartElement("w", "sz", NsW);
        w.WriteAttributeString("w", "val", NsW, fontSizeHalfPt.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
        w.WriteStartElement("w", "szCs", NsW);
        w.WriteAttributeString("w", "val", NsW, fontSizeHalfPt.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
        if (underline)
        {
            w.WriteStartElement("w", "u", NsW);
            w.WriteAttributeString("w", "val", NsW, "single");
            w.WriteEndElement();
        }
        if (!string.IsNullOrWhiteSpace(highlightHex))
        {
            w.WriteStartElement("w", "shd", NsW);
            w.WriteAttributeString("w", "val", NsW, "clear");
            w.WriteAttributeString("w", "color", NsW, "auto");
            w.WriteAttributeString("w", "fill", NsW, highlightHex);
            w.WriteEndElement();
        }
        if (baselinePercent > 0)
        {
            w.WriteStartElement("w", "vertAlign", NsW);
            w.WriteAttributeString("w", "val", NsW, "superscript");
            w.WriteEndElement();
        }
        else if (baselinePercent < 0)
        {
            w.WriteStartElement("w", "vertAlign", NsW);
            w.WriteAttributeString("w", "val", NsW, "subscript");
            w.WriteEndElement();
        }
        if (!string.IsNullOrWhiteSpace(lang))
        {
            w.WriteStartElement("w", "lang", NsW);
            w.WriteAttributeString("w", "val", NsW, lang);
            w.WriteEndElement();
        }
        if (textGradient is { Stops.Count: >= 2 })
        {
            WriteWord14TextGradientFill(w, textGradient);
        }
        w.WriteEndElement(); // w:rPr

        var cleanText = SanitizeXmlText(text);
        var parts = cleanText.Split('\n');
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                w.WriteStartElement("w", "br", NsW);
                w.WriteEndElement();
            }
            if (parts[i].Length > 0)
            {
                w.WriteStartElement("w", "t", NsW);
                if (parts[i].StartsWith(' ') || parts[i].EndsWith(' ') || parts[i].Contains("  ", StringComparison.Ordinal))
                    w.WriteAttributeString("xml", "space", null, "preserve");
                w.WriteString(parts[i]);
                w.WriteEndElement();
            }
        }

        w.WriteEndElement(); // w:r
    }

    private static void WriteRunFontElement(XmlWriter w, string fontFamily)
    {
        var clean = SanitizeXmlText(fontFamily);
        w.WriteStartElement("w", "rFonts", NsW);
        w.WriteAttributeString("w", "ascii", NsW, clean);
        w.WriteAttributeString("w", "hAnsi", NsW, clean);
        w.WriteAttributeString("w", "cs", NsW, clean);
        w.WriteAttributeString("w", "eastAsia", NsW, clean);
        w.WriteEndElement();
    }

    private static void WriteAnchorOpen(
        XmlWriter w,
        long xEmu,
        long yEmu,
        long cxEmu,
        long cyEmu,
        bool behindDoc,
        uint relativeHeight,
        uint docPrId,
        string name,
        string? descr,
        bool noChangeAspect)
    {
        w.WriteStartElement("wp", "anchor", NsWp);
        w.WriteAttributeString("distT", "0");
        w.WriteAttributeString("distB", "0");
        w.WriteAttributeString("distL", "0");
        w.WriteAttributeString("distR", "0");
        w.WriteAttributeString("simplePos", "0");
        w.WriteAttributeString("relativeHeight", relativeHeight.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("behindDoc", behindDoc ? "1" : "0");
        w.WriteAttributeString("locked", "0");
        w.WriteAttributeString("layoutInCell", "1");
        w.WriteAttributeString("allowOverlap", "1");

        w.WriteStartElement("wp", "simplePos", NsWp);
        w.WriteAttributeString("x", "0");
        w.WriteAttributeString("y", "0");
        w.WriteEndElement();

        w.WriteStartElement("wp", "positionH", NsWp);
        w.WriteAttributeString("relativeFrom", "page");
        w.WriteElementString("wp", "posOffset", NsWp, xEmu.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();

        w.WriteStartElement("wp", "positionV", NsWp);
        w.WriteAttributeString("relativeFrom", "page");
        w.WriteElementString("wp", "posOffset", NsWp, yEmu.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();

        w.WriteStartElement("wp", "extent", NsWp);
        w.WriteAttributeString("cx", Math.Max(1L, cxEmu).ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("cy", Math.Max(1L, cyEmu).ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();

        w.WriteStartElement("wp", "effectExtent", NsWp);
        w.WriteAttributeString("l", "0");
        w.WriteAttributeString("t", "0");
        w.WriteAttributeString("r", "0");
        w.WriteAttributeString("b", "0");
        w.WriteEndElement();

        w.WriteStartElement("wp", "wrapNone", NsWp);
        w.WriteEndElement();

        w.WriteStartElement("wp", "docPr", NsWp);
        w.WriteAttributeString("id", docPrId.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("name", SanitizeXmlText(string.IsNullOrWhiteSpace(name) ? $"Object {docPrId}" : name));
        if (!string.IsNullOrWhiteSpace(descr))
            w.WriteAttributeString("descr", SanitizeXmlText(descr!));
        w.WriteEndElement();

        w.WriteStartElement("wp", "cNvGraphicFramePr", NsWp);
        if (noChangeAspect)
        {
            w.WriteStartElement("a", "graphicFrameLocks", NsA);
            w.WriteAttributeString("noChangeAspect", "1");
            w.WriteEndElement();
        }
        w.WriteEndElement();
    }

    private static void WriteDrawingXfrm(XmlWriter w, long cxEmu, long cyEmu, double rotationDeg)
    {
        w.WriteStartElement("a", "xfrm", NsA);
        if (Math.Abs(rotationDeg) > 0.01)
            w.WriteAttributeString("rot", ((int)Math.Round(((rotationDeg % 360.0) + 360.0) % 360.0 * 60000.0)).ToString(CultureInfo.InvariantCulture));
        w.WriteStartElement("a", "off", NsA);
        w.WriteAttributeString("x", "0");
        w.WriteAttributeString("y", "0");
        w.WriteEndElement();
        w.WriteStartElement("a", "ext", NsA);
        w.WriteAttributeString("cx", Math.Max(1L, cxEmu).ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("cy", Math.Max(1L, cyEmu).ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WritePresetGeometry(XmlWriter w, bool isEllipse, double cornerRadiusPx, double widthPx, double heightPx)
    {
        w.WriteStartElement("a", "prstGeom", NsA);
        if (isEllipse)
        {
            w.WriteAttributeString("prst", "ellipse");
            w.WriteStartElement("a", "avLst", NsA);
            w.WriteEndElement();
        }
        else if (cornerRadiusPx > 0.5)
        {
            w.WriteAttributeString("prst", "roundRect");
            var minSide = Math.Max(1.0, Math.Min(widthPx, heightPx));
            var adj = Math.Clamp((int)Math.Round(cornerRadiusPx / minSide * 100000.0), 0, 50000);
            w.WriteStartElement("a", "avLst", NsA);
            w.WriteStartElement("a", "gd", NsA);
            w.WriteAttributeString("name", "adj");
            w.WriteAttributeString("fmla", $"val {adj}");
            w.WriteEndElement();
            w.WriteEndElement();
        }
        else
        {
            w.WriteAttributeString("prst", "rect");
            w.WriteStartElement("a", "avLst", NsA);
            w.WriteEndElement();
        }
        w.WriteEndElement();
    }

    private static void WriteTableCellBorders(
        XmlWriter w,
        SlidesPptxTableCell cell,
        string cellBgHex,
        double emuPerPx,
        bool includeTop,
        bool includeBottom)
    {
        var fallback = !string.IsNullOrWhiteSpace(cell.BorderHex)
            ? new SlidesPptxBorderSide(1.0, cell.BorderHex!, 1.0)
            : null;
        var hasPerSide = cell.BorderTop is not null || cell.BorderRight is not null || cell.BorderBottom is not null || cell.BorderLeft is not null;

        var top = includeTop ? (hasPerSide ? cell.BorderTop : fallback) : null;
        var left = hasPerSide ? cell.BorderLeft : fallback;
        var bottom = includeBottom ? (hasPerSide ? cell.BorderBottom : fallback) : null;
        var right = hasPerSide ? cell.BorderRight : fallback;

        w.WriteStartElement("w", "tcBorders", NsW);
        WriteCellBorderSide(w, "top", top, cellBgHex, emuPerPx);
        WriteCellBorderSide(w, "left", left, cellBgHex, emuPerPx);
        WriteCellBorderSide(w, "bottom", bottom, cellBgHex, emuPerPx);
        WriteCellBorderSide(w, "right", right, cellBgHex, emuPerPx);
        w.WriteEndElement();
    }

    private static void WriteCellBorderSide(XmlWriter w, string name, SlidesPptxBorderSide? side, string bgHex, double emuPerPx)
    {
        w.WriteStartElement("w", name, NsW);
        if (side is null || side.WidthPx <= 0.05)
        {
            w.WriteAttributeString("w", "val", NsW, "none");
        }
        else
        {
            var colorHex = side.Alpha < 0.996
                ? BlendHex(CleanHex(side.ColorHex, "334155"), bgHex, side.Alpha)
                : CleanHex(side.ColorHex, "334155");
            // Word border width is in eighths of a point (1/8 pt = 1587.5 EMU).
            var sz = Math.Clamp((int)Math.Round(side.WidthPx * emuPerPx / 1587.5), 2, 96);
            w.WriteAttributeString("w", "val", NsW, "single");
            w.WriteAttributeString("w", "sz", NsW, sz.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("w", "space", NsW, "0");
            w.WriteAttributeString("w", "color", NsW, colorHex);
        }
        w.WriteEndElement();
    }

    private static void WriteEmptyTableCell(XmlWriter w, long widthTwips)
    {
        w.WriteStartElement("w", "tc", NsW);
        w.WriteStartElement("w", "tcPr", NsW);
        w.WriteStartElement("w", "tcW", NsW);
        w.WriteAttributeString("w", "w", NsW, widthTwips.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("w", "type", NsW, "dxa");
        w.WriteEndElement();
        w.WriteEndElement();
        WriteMinimalAnchorParagraph(w, pageBreakBefore: false, static _ => { });
        w.WriteEndElement();
    }

    private static void WriteTcMarginSide(XmlWriter w, string side, long twips)
    {
        w.WriteStartElement("w", side, NsW);
        w.WriteAttributeString("w", "w", NsW, twips.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("w", "type", NsW, "dxa");
        w.WriteEndElement();
    }

    private static void WriteSolidRgbFill(XmlWriter w, string hex, double alpha)
    {
        w.WriteStartElement("a", "solidFill", NsA);
        w.WriteStartElement("a", "srgbClr", NsA);
        w.WriteAttributeString("val", CleanHex(hex, "000000"));
        if (alpha < 0.996)
        {
            w.WriteStartElement("a", "alpha", NsA);
            w.WriteAttributeString("val", Math.Clamp((int)Math.Round(alpha * 100000.0), 0, 100000).ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteLinearGradientFill(XmlWriter w, SlidesPptxLinearGradient grad)
    {
        var stops = grad.Stops.OrderBy(static s => s.Position).ToList();
        if (stops.Count < 2)
        {
            if (stops.Count == 1) WriteSolidRgbFill(w, stops[0].ColorHex, stops[0].Alpha);
            return;
        }

        var ooxmlDeg = ((grad.AngleDeg - 90.0) % 360.0 + 360.0) % 360.0;
        var angVal = Math.Clamp((int)Math.Round(ooxmlDeg * 60000.0), 0, 21599999);

        w.WriteStartElement("a", "gradFill", NsA);
        w.WriteStartElement("a", "gsLst", NsA);
        foreach (var stop in stops)
        {
            var pos = Math.Clamp((int)Math.Round(stop.Position * 100000.0), 0, 100000);
            w.WriteStartElement("a", "gs", NsA);
            w.WriteAttributeString("pos", pos.ToString(CultureInfo.InvariantCulture));
            w.WriteStartElement("a", "srgbClr", NsA);
            w.WriteAttributeString("val", CleanHex(stop.ColorHex, "000000"));
            if (stop.Alpha < 0.996)
            {
                w.WriteStartElement("a", "alpha", NsA);
                w.WriteAttributeString("val", Math.Clamp((int)Math.Round(stop.Alpha * 100000.0), 0, 100000).ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
            }
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("a", "lin", NsA);
        w.WriteAttributeString("ang", angVal.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("scaled", "1");
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteWord14TextGradientFill(XmlWriter w, SlidesPptxLinearGradient grad)
    {
        var stops = grad.Stops.OrderBy(static s => s.Position).ToList();
        if (stops.Count < 2) return;

        var ooxmlDeg = ((grad.AngleDeg - 90.0) % 360.0 + 360.0) % 360.0;
        var angVal = Math.Clamp((int)Math.Round(ooxmlDeg * 60000.0), 0, 21599999);

        w.WriteStartElement("w14", "textFill", NsW14);
        w.WriteStartElement("w14", "gradFill", NsW14);
        w.WriteStartElement("w14", "gsLst", NsW14);
        foreach (var stop in stops)
        {
            var pos = Math.Clamp((int)Math.Round(stop.Position * 100000.0), 0, 100000);
            w.WriteStartElement("w14", "gs", NsW14);
            w.WriteAttributeString("w14", "pos", NsW14, pos.ToString(CultureInfo.InvariantCulture));
            w.WriteStartElement("w14", "srgbClr", NsW14);
            w.WriteAttributeString("w14", "val", NsW14, CleanHex(stop.ColorHex, "000000"));
            if (stop.Alpha < 0.996)
            {
                w.WriteStartElement("w14", "alpha", NsW14);
                w.WriteAttributeString("w14", "val", NsW14, Math.Clamp((int)Math.Round(stop.Alpha * 100000.0), 0, 100000).ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
            }
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("w14", "lin", NsW14);
        w.WriteAttributeString("w14", "ang", NsW14, angVal.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("w14", "scaled", NsW14, "1");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteOuterShadow(XmlWriter w, SlidesPptxShadow shadow, double emuPerPx)
    {
        var distPx = Math.Sqrt(shadow.OffsetXPx * shadow.OffsetXPx + shadow.OffsetYPx * shadow.OffsetYPx);
        var dirDeg = (Math.Atan2(shadow.OffsetYPx, shadow.OffsetXPx) * (180.0 / Math.PI) + 360.0) % 360.0;
        var blurEmu = Math.Max(0L, ToEmu(Math.Min(shadow.BlurPx, 120.0), emuPerPx));
        var distEmu = Math.Max(0L, ToEmu(Math.Min(distPx, 120.0), emuPerPx));
        var dirVal = Math.Clamp((int)Math.Round(dirDeg * 60000.0), 0, 21599999);
        var alpha = Math.Clamp((int)Math.Round(shadow.Alpha * 100000.0), 1000, 100000);

        w.WriteStartElement("a", "effectLst", NsA);
        w.WriteStartElement("a", "outerShdw", NsA);
        w.WriteAttributeString("blurRad", blurEmu.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("dist", distEmu.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("dir", dirVal.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("algn", "tl");
        w.WriteAttributeString("rotWithShape", "0");
        w.WriteStartElement("a", "srgbClr", NsA);
        w.WriteAttributeString("val", CleanHex(shadow.ColorHex, "000000"));
        w.WriteStartElement("a", "alpha", NsA);
        w.WriteAttributeString("val", alpha.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteContentTypes(XmlWriter w, bool hasSvgMedia, bool hasNumbering, int chartCount)
    {
        w.WriteStartElement("Types", NsCt);
        WriteDefaultCt(w, "rels", "application/vnd.openxmlformats-package.relationships+xml");
        WriteDefaultCt(w, "xml", "application/xml");
        WriteDefaultCt(w, "png", "image/png");
        if (hasSvgMedia) WriteDefaultCt(w, "svg", "image/svg+xml");
        if (chartCount > 0) WriteDefaultCt(w, "xlsx", SlidesPptxChartWriter.ContentTypeXlsx);

        WriteOverrideCt(w, "/word/document.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml");
        WriteOverrideCt(w, "/word/styles.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml");
        WriteOverrideCt(w, "/word/settings.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.settings+xml");
        WriteOverrideCt(w, "/word/theme/theme1.xml", "application/vnd.openxmlformats-officedocument.theme+xml");
        if (hasNumbering) WriteOverrideCt(w, "/word/numbering.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml");
        WriteOverrideCt(w, "/docProps/core.xml", "application/vnd.openxmlformats-package.core-properties+xml");
        WriteOverrideCt(w, "/docProps/app.xml", "application/vnd.openxmlformats-officedocument.extended-properties+xml");
        for (var i = 1; i <= chartCount; i++)
        {
            WriteOverrideCt(w, $"/word/charts/chart{i}.xml", SlidesPptxChartWriter.ContentTypeChart);
        }
        w.WriteEndElement();
    }

    private static void WriteRootRels(XmlWriter w)
    {
        w.WriteStartElement("Relationships", NsRel);
        WriteRel(w, "rId1", RelTypeOfficeDoc, "word/document.xml");
        WriteRel(w, "rId2", RelTypeCoreProps, "docProps/core.xml");
        WriteRel(w, "rId3", RelTypeExtProps, "docProps/app.xml");
        w.WriteEndElement();
    }

    private static void WriteDocumentRels(XmlWriter w, IReadOnlyList<DocRel> rels)
    {
        w.WriteStartElement("Relationships", NsRel);
        foreach (var rel in rels)
        {
            WriteRel(w, rel.Id, rel.Type, rel.Target, rel.External);
        }
        w.WriteEndElement();
    }

    private static void WriteCoreProps(XmlWriter w, string title)
    {
        w.WriteStartElement("cp", "coreProperties", NsCp);
        w.WriteAttributeString("xmlns", "dc", null, NsDc);
        w.WriteElementString("dc", "title", NsDc, SanitizeXmlText(string.IsNullOrWhiteSpace(title) ? "Slides Deck" : title));
        w.WriteElementString("dc", "creator", NsDc, "CodeAlta");
        w.WriteEndElement();
    }

    private static void WriteAppProps(XmlWriter w, int pages)
    {
        w.WriteStartElement("Properties", NsEp);
        w.WriteElementString("Application", NsEp, "CodeAlta Slides");
        w.WriteElementString("Pages", NsEp, Math.Max(1, pages).ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
    }

    private static void WriteSettingsXml(XmlWriter w)
    {
        w.WriteStartElement("w", "settings", NsW);
        w.WriteStartElement("w", "displayBackgroundShape", NsW);
        w.WriteEndElement();
        w.WriteStartElement("w", "compat", NsW);
        w.WriteStartElement("w", "compatSetting", NsW);
        w.WriteAttributeString("w", "name", NsW, "compatibilityMode");
        w.WriteAttributeString("w", "uri", NsW, "http://schemas.microsoft.com/office/word");
        w.WriteAttributeString("w", "val", NsW, "15");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteStylesXml(XmlWriter w, SlidesPptxThemePalette theme, string lang)
    {
        var bodyFont = string.IsNullOrWhiteSpace(theme.BodyFont) ? "Segoe UI" : theme.BodyFont;
        w.WriteStartElement("w", "styles", NsW);

        w.WriteStartElement("w", "docDefaults", NsW);
        w.WriteStartElement("w", "rPrDefault", NsW);
        w.WriteStartElement("w", "rPr", NsW);
        WriteRunFontElement(w, bodyFont);
        w.WriteStartElement("w", "sz", NsW);
        w.WriteAttributeString("w", "val", NsW, "22");
        w.WriteEndElement();
        w.WriteStartElement("w", "szCs", NsW);
        w.WriteAttributeString("w", "val", NsW, "22");
        w.WriteEndElement();
        w.WriteStartElement("w", "lang", NsW);
        w.WriteAttributeString("w", "val", NsW, lang);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("w", "pPrDefault", NsW);
        w.WriteStartElement("w", "pPr", NsW);
        w.WriteStartElement("w", "spacing", NsW);
        w.WriteAttributeString("w", "before", NsW, "0");
        w.WriteAttributeString("w", "after", NsW, "0");
        w.WriteAttributeString("w", "line", NsW, "240");
        w.WriteAttributeString("w", "lineRule", NsW, "auto");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement(); // w:docDefaults

        w.WriteStartElement("w", "style", NsW);
        w.WriteAttributeString("w", "type", NsW, "paragraph");
        w.WriteAttributeString("w", "default", NsW, "1");
        w.WriteAttributeString("w", "styleId", NsW, "Normal");
        w.WriteStartElement("w", "name", NsW);
        w.WriteAttributeString("w", "val", NsW, "Normal");
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteEndElement();
    }

    private static void WriteNumberingXml(XmlWriter w, IReadOnlyList<ListDefinition> defs)
    {
        w.WriteStartElement("w", "numbering", NsW);
        foreach (var def in defs)
        {
            w.WriteStartElement("w", "abstractNum", NsW);
            w.WriteAttributeString("w", "abstractNumId", NsW, def.NumId.ToString(CultureInfo.InvariantCulture));
            w.WriteStartElement("w", "multiLevelType", NsW);
            w.WriteAttributeString("w", "val", NsW, "hybridMultilevel");
            w.WriteEndElement();

            for (var lvl = 0; lvl < 9; lvl++)
            {
                var leftTwips = def.MarginLeftTwips + lvl * 300L;
                w.WriteStartElement("w", "lvl", NsW);
                w.WriteAttributeString("w", "ilvl", NsW, lvl.ToString(CultureInfo.InvariantCulture));
                w.WriteStartElement("w", "start", NsW);
                w.WriteAttributeString("w", "val", NsW, (lvl == 0 ? def.OrderedStartAt : 1).ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
                w.WriteStartElement("w", "numFmt", NsW);
                w.WriteAttributeString("w", "val", NsW, def.ListKind == "ordered" ? "decimal" : "bullet");
                w.WriteEndElement();
                w.WriteStartElement("w", "lvlText", NsW);
                w.WriteAttributeString("w", "val", NsW, def.ListKind == "ordered" ? $"%{lvl + 1}." : "•");
                w.WriteEndElement();
                w.WriteStartElement("w", "lvlJc", NsW);
                w.WriteAttributeString("w", "val", NsW, "left");
                w.WriteEndElement();
                w.WriteStartElement("w", "pPr", NsW);
                w.WriteStartElement("w", "ind", NsW);
                w.WriteAttributeString("w", "left", NsW, leftTwips.ToString(CultureInfo.InvariantCulture));
                w.WriteAttributeString("w", "hanging", NsW, def.HangingTwips.ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
                w.WriteEndElement();
                w.WriteStartElement("w", "rPr", NsW);
                WriteRunFontElement(w, def.FontFamily);
                w.WriteStartElement("w", "color", NsW);
                w.WriteAttributeString("w", "val", NsW, def.BulletColorHex);
                w.WriteEndElement();
                w.WriteStartElement("w", "sz", NsW);
                w.WriteAttributeString("w", "val", NsW, def.FontSizeHalfPt.ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
                w.WriteStartElement("w", "szCs", NsW);
                w.WriteAttributeString("w", "val", NsW, def.FontSizeHalfPt.ToString(CultureInfo.InvariantCulture));
                w.WriteEndElement();
                w.WriteEndElement();
                w.WriteEndElement(); // w:lvl
            }
            w.WriteEndElement(); // w:abstractNum
        }

        foreach (var def in defs)
        {
            w.WriteStartElement("w", "num", NsW);
            w.WriteAttributeString("w", "numId", NsW, def.NumId.ToString(CultureInfo.InvariantCulture));
            w.WriteStartElement("w", "abstractNumId", NsW);
            w.WriteAttributeString("w", "val", NsW, def.NumId.ToString(CultureInfo.InvariantCulture));
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement();
    }

    private static void WriteThemeXml(XmlWriter w, SlidesPptxThemePalette theme)
    {
        w.WriteStartElement("a", "theme", NsA);
        w.WriteAttributeString("name", SanitizeXmlText(theme.Name));
        w.WriteStartElement("a", "themeElements", NsA);

        w.WriteStartElement("a", "clrScheme", NsA);
        w.WriteAttributeString("name", "CodeAlta");
        WriteThemeClr(w, "dk1", theme.Dark1);
        WriteThemeClr(w, "lt1", theme.Light1);
        WriteThemeClr(w, "dk2", theme.Dark2);
        WriteThemeClr(w, "lt2", theme.Light2);
        WriteThemeClr(w, "accent1", theme.Accent1);
        WriteThemeClr(w, "accent2", theme.Accent2);
        WriteThemeClr(w, "accent3", theme.Accent3);
        WriteThemeClr(w, "accent4", theme.Accent4);
        WriteThemeClr(w, "accent5", theme.Accent5);
        WriteThemeClr(w, "accent6", theme.Accent6);
        WriteThemeClr(w, "hlink", theme.Hyperlink);
        WriteThemeClr(w, "folHlink", theme.FollowedHyperlink);
        w.WriteEndElement();

        w.WriteStartElement("a", "fontScheme", NsA);
        w.WriteAttributeString("name", "CodeAlta");
        w.WriteStartElement("a", "majorFont", NsA);
        w.WriteStartElement("a", "latin", NsA); w.WriteAttributeString("typeface", theme.HeadingFont); w.WriteEndElement();
        w.WriteStartElement("a", "ea", NsA); w.WriteAttributeString("typeface", string.Empty); w.WriteEndElement();
        w.WriteStartElement("a", "cs", NsA); w.WriteAttributeString("typeface", string.Empty); w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("a", "minorFont", NsA);
        w.WriteStartElement("a", "latin", NsA); w.WriteAttributeString("typeface", theme.BodyFont); w.WriteEndElement();
        w.WriteStartElement("a", "ea", NsA); w.WriteAttributeString("typeface", string.Empty); w.WriteEndElement();
        w.WriteStartElement("a", "cs", NsA); w.WriteAttributeString("typeface", string.Empty); w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("a", "fmtScheme", NsA);
        w.WriteAttributeString("name", "CodeAlta");
        w.WriteStartElement("a", "fillStyleLst", NsA);
        for (var i = 0; i < 3; i++)
        {
            w.WriteStartElement("a", "solidFill", NsA);
            w.WriteStartElement("a", "schemeClr", NsA);
            w.WriteAttributeString("val", "phClr");
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("a", "lnStyleLst", NsA);
        for (var i = 0; i < 3; i++)
        {
            w.WriteStartElement("a", "ln", NsA);
            w.WriteAttributeString("w", "9525");
            w.WriteStartElement("a", "solidFill", NsA);
            w.WriteStartElement("a", "schemeClr", NsA);
            w.WriteAttributeString("val", "phClr");
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("a", "effectStyleLst", NsA);
        for (var i = 0; i < 3; i++)
        {
            w.WriteStartElement("a", "effectStyle", NsA);
            w.WriteStartElement("a", "effectLst", NsA);
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteStartElement("a", "bgFillStyleLst", NsA);
        for (var i = 0; i < 3; i++)
        {
            w.WriteStartElement("a", "solidFill", NsA);
            w.WriteStartElement("a", "schemeClr", NsA);
            w.WriteAttributeString("val", "phClr");
            w.WriteEndElement();
            w.WriteEndElement();
        }
        w.WriteEndElement();
        w.WriteEndElement(); // fmtScheme

        w.WriteEndElement(); // themeElements
        w.WriteEndElement(); // theme
    }

    private static void WriteThemeClr(XmlWriter w, string name, string hex)
    {
        w.WriteStartElement("a", name, NsA);
        w.WriteStartElement("a", "srgbClr", NsA);
        w.WriteAttributeString("val", CleanHex(hex, "000000"));
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static string ResolveSlideBackgroundHex(SlidesPptxSlideInput slide, SlidesPptxThemePalette theme, bool isDark)
    {
        var fallback = isDark ? CleanHex(theme.Dark1, "09090B") : CleanHex(theme.Light1, "FFFFFF");
        if (!string.IsNullOrWhiteSpace(slide.BackgroundHex))
            return CleanHex(slide.BackgroundHex, fallback);
        if (slide.BackgroundGradient is { Stops.Count: > 0 } grad)
            return CleanHex(grad.Stops[0].ColorHex, fallback);
        return fallback;
    }

    private static string ResolveShapeBackgroundHex(SlidesPptxNodeInput node, string slideBgHex)
    {
        if (!string.IsNullOrWhiteSpace(node.FillHex))
        {
            var fill = CleanHex(node.FillHex, slideBgHex);
            return BlendHex(fill, slideBgHex, node.FillAlpha * node.Opacity);
        }
        if (node.FillGradient is { Stops.Count: > 0 } grad)
        {
            var stop = grad.Stops[0];
            return BlendHex(CleanHex(stop.ColorHex, slideBgHex), slideBgHex, stop.Alpha * node.Opacity);
        }
        return slideBgHex;
    }

    private static string BlendHex(string fgHex, string bgHex, double alpha)
    {
        var a = Math.Clamp(alpha, 0.0, 1.0);
        if (a >= 0.996) return fgHex;
        if (!TryParseRgb(fgHex, out var fr, out var fg, out var fb) || !TryParseRgb(bgHex, out var br, out var bg, out var bb))
            return fgHex;
        var r = (int)Math.Round(fr * a + br * (1.0 - a));
        var g = (int)Math.Round(fg * a + bg * (1.0 - a));
        var b = (int)Math.Round(fb * a + bb * (1.0 - a));
        return $"{Math.Clamp(r, 0, 255):X2}{Math.Clamp(g, 0, 255):X2}{Math.Clamp(b, 0, 255):X2}";
    }

    private static bool TryParseRgb(string hex, out int r, out int g, out int b)
    {
        r = g = b = 0;
        if (hex.Length != 6) return false;
        return int.TryParse(hex.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r)
            && int.TryParse(hex.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g)
            && int.TryParse(hex.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
    }

    private static long ToEmu(double logicalPx, double emuPerPx)
        => (long)Math.Round(Math.Clamp(logicalPx, -10000.0, 10000.0) * emuPerPx);

    private static long ToTwips(double logicalPx, double emuPerPx)
        => (long)Math.Round(Math.Clamp(logicalPx, -10000.0, 10000.0) * emuPerPx / 635.0);

    private static int ToHalfPoints(double fontSizePx, double emuPerPx)
        => Math.Clamp((int)Math.Round(fontSizePx * emuPerPx / 6350.0), 4, 400);

    private static void WriteDefaultCt(XmlWriter w, string ext, string ct)
    {
        w.WriteStartElement("Default", NsCt);
        w.WriteAttributeString("Extension", ext);
        w.WriteAttributeString("ContentType", ct);
        w.WriteEndElement();
    }

    private static void WriteOverrideCt(XmlWriter w, string partName, string ct)
    {
        w.WriteStartElement("Override", NsCt);
        w.WriteAttributeString("PartName", partName);
        w.WriteAttributeString("ContentType", ct);
        w.WriteEndElement();
    }

    private static void WriteRel(XmlWriter w, string id, string type, string target, bool external = false)
    {
        w.WriteStartElement("Relationship", NsRel);
        w.WriteAttributeString("Id", id);
        w.WriteAttributeString("Type", type);
        w.WriteAttributeString("Target", target);
        if (external) w.WriteAttributeString("TargetMode", "External");
        w.WriteEndElement();
    }

    private static void WriteZipXml(ZipArchive zip, string path, Action<XmlWriter> write)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = XmlWriter.Create(stream, XmlSettings);
        writer.WriteStartDocument(standalone: true);
        write(writer);
        writer.WriteEndDocument();
    }

    private static void WriteZipBytes(ZipArchive zip, string path, byte[] bytes)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }

    private static bool IsExternalHyperlink(string? href)
    {
        if (string.IsNullOrWhiteSpace(href)) return false;
        var s = href.Trim();
        return s.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
               || s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
               || s.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeLanguageTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "en-US";
        var s = raw.Trim();
        if (s.Contains('-')) return s;
        return s.ToLowerInvariant() switch
        {
            "en" => "en-US",
            "fr" => "fr-FR",
            "de" => "de-DE",
            "es" => "es-ES",
            "ja" => "ja-JP",
            "zh" => "zh-CN",
            _ => s,
        };
    }

    private static string SanitizeXmlText(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        StringBuilder? sb = null;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                sb?.Append(ch);
                sb?.Append(text[i + 1]);
                i++;
                continue;
            }
            var valid = ch == 0x09 || ch == 0x0A || ch == 0x0D || (ch >= 0x20 && ch <= 0xD7FF) || (ch >= 0xE000 && ch <= 0xFFFD);
            if (!valid)
            {
                sb ??= new StringBuilder(text, 0, i, text.Length);
                continue;
            }
            sb?.Append(ch);
        }
        return sb is null ? text : sb.ToString();
    }

    private static string CleanHex(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var s = raw.Trim().TrimStart('#');
        if (s.Length == 3 && s.All(Uri.IsHexDigit))
            return string.Create(6, s, static (span, src) =>
            {
                span[0] = span[1] = char.ToUpperInvariant(src[0]);
                span[2] = span[3] = char.ToUpperInvariant(src[1]);
                span[4] = span[5] = char.ToUpperInvariant(src[2]);
            });
        return s.Length == 6 && s.All(Uri.IsHexDigit) ? s.ToUpperInvariant() : fallback;
    }

    private sealed record DocRel(string Id, string Type, string Target, bool External);

    private sealed record ListDefinition(
        int NumId,
        string ListKind,
        string BulletColorHex,
        string FontFamily,
        int FontSizeHalfPt,
        int OrderedStartAt,
        long MarginLeftTwips,
        long HangingTwips);
}
