using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace CodeAlta.Plugin.Slides.Export;

/// <summary>
/// Emits native OpenXML DrawingML Chart parts (<c>ppt/charts/chartN.xml</c>, <c>ppt/charts/_rels/chartN.xml.rels</c>)
/// backed by real embedded Excel workbooks (<c>ppt/embeddings/Microsoft_Excel_WorksheetN.xlsx</c>) so PowerPoint's
/// native <em>Edit Data</em> works cleanly. Zero reflection, NativeAOT-compatible.
/// </summary>
internal static class SlidesPptxChartWriter
{
    internal const string RelTypeChart = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/chart";
    internal const string RelTypePackage = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/package";
    internal const string ContentTypeChart = "application/vnd.openxmlformats-officedocument.drawingml.chart+xml";
    internal const string ContentTypeXlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private const string NsP = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string NsA = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string NsC = "http://schemas.openxmlformats.org/drawingml/2006/chart";
    private const string NsR = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string NsRel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string NsCt = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const string NsSs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    private static readonly XmlWriterSettings XmlSettings = new()
    {
        Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        Indent = false,
        OmitXmlDeclaration = false,
    };

    /// <summary>Writes the <c>&lt;p:graphicFrame&gt;</c> referencing <paramref name="chartRelId"/> on a slide.</summary>
    public static void WriteChartGraphicFrame(XmlWriter w, uint shapeId, SlidesPptxNodeInput node, string chartRelId)
    {
        w.WriteStartElement("p", "graphicFrame", NsP);

        w.WriteStartElement("p", "nvGraphicFramePr", NsP);
        w.WriteStartElement("p", "cNvPr", NsP);
        w.WriteAttributeString("id", shapeId.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("name", string.IsNullOrWhiteSpace(node.MatchKey) ? node.Name : $"!!{node.MatchKey}");
        w.WriteEndElement();
        w.WriteStartElement("p", "cNvGraphicFramePr", NsP);
        w.WriteEndElement();
        w.WriteStartElement("p", "nvPr", NsP);
        w.WriteEndElement();
        w.WriteEndElement(); // nvGraphicFramePr

        w.WriteStartElement("p", "xfrm", NsP);
        w.WriteStartElement("a", "off", NsA);
        w.WriteAttributeString("x", ToEmu(node.X));
        w.WriteAttributeString("y", ToEmu(node.Y));
        w.WriteEndElement();
        w.WriteStartElement("a", "ext", NsA);
        w.WriteAttributeString("cx", ToEmu(Math.Max(120, node.Width)));
        w.WriteAttributeString("cy", ToEmu(Math.Max(120, node.Height)));
        w.WriteEndElement();
        w.WriteEndElement(); // p:xfrm

        w.WriteStartElement("a", "graphic", NsA);
        w.WriteStartElement("a", "graphicData", NsA);
        w.WriteAttributeString("uri", NsC);
        w.WriteStartElement("c", "chart", NsC);
        w.WriteAttributeString("xmlns", "r", null, NsR);
        w.WriteAttributeString("r", "id", NsR, chartRelId);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement(); // a:graphic

        w.WriteEndElement(); // p:graphicFrame
    }

    /// <summary>Writes <c>ppt/charts/chartN.xml</c> with cached categories/values and an external workbook link.</summary>
    public static void WriteChartXml(XmlWriter w, SlidesPptxChartInput chart)
    {
        w.WriteStartElement("c", "chartSpace", NsC);
        w.WriteAttributeString("xmlns", "a", null, NsA);
        w.WriteAttributeString("xmlns", "r", null, NsR);

        w.WriteStartElement("c", "date1904", NsC);
        w.WriteAttributeString("val", "0");
        w.WriteEndElement();
        w.WriteStartElement("c", "roundedCorners", NsC);
        w.WriteAttributeString("val", "0");
        w.WriteEndElement();

        w.WriteStartElement("c", "chart", NsC);
        if (!string.IsNullOrWhiteSpace(chart.Title))
        {
            w.WriteStartElement("c", "title", NsC);
            w.WriteStartElement("c", "tx", NsC);
            w.WriteStartElement("c", "rich", NsC);
            w.WriteStartElement("a", "bodyPr", NsA);
            w.WriteEndElement();
            w.WriteStartElement("a", "lstStyle", NsA);
            w.WriteEndElement();
            w.WriteStartElement("a", "p", NsA);
            w.WriteStartElement("a", "r", NsA);
            w.WriteElementString("a", "t", NsA, chart.Title);
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndElement(); // a:rich
            w.WriteEndElement(); // c:tx
            w.WriteStartElement("c", "overlay", NsC);
            w.WriteAttributeString("val", "0");
            w.WriteEndElement();
            w.WriteEndElement(); // c:title
            w.WriteStartElement("c", "autoTitleDeleted", NsC);
            w.WriteAttributeString("val", "0");
            w.WriteEndElement();
        }
        else
        {
            w.WriteStartElement("c", "autoTitleDeleted", NsC);
            w.WriteAttributeString("val", "1");
            w.WriteEndElement();
        }

        w.WriteStartElement("c", "plotArea", NsC);
        w.WriteStartElement("c", "layout", NsC);
        w.WriteEndElement();

        var isPie = string.Equals(chart.ChartType, "pie", StringComparison.OrdinalIgnoreCase);
        var isLine = string.Equals(chart.ChartType, "line", StringComparison.OrdinalIgnoreCase);
        var isBar = string.Equals(chart.ChartType, "bar", StringComparison.OrdinalIgnoreCase);

        if (isPie)
        {
            w.WriteStartElement("c", "pieChart", NsC);
            w.WriteStartElement("c", "varyColors", NsC);
            w.WriteAttributeString("val", "1");
            w.WriteEndElement();
            if (chart.Series.Count > 0) WriteSeries(w, chart, 0, isPie: true);
            w.WriteEndElement(); // pieChart
        }
        else if (isLine)
        {
            w.WriteStartElement("c", "lineChart", NsC);
            w.WriteStartElement("c", "grouping", NsC);
            w.WriteAttributeString("val", "standard");
            w.WriteEndElement();
            for (var s = 0; s < chart.Series.Count; s++) WriteSeries(w, chart, s, isPie: false);
            WriteAxisIds(w);
            w.WriteEndElement(); // lineChart
        }
        else
        {
            w.WriteStartElement("c", "barChart", NsC);
            w.WriteStartElement("c", "barDir", NsC);
            w.WriteAttributeString("val", isBar ? "bar" : "col");
            w.WriteEndElement();
            w.WriteStartElement("c", "grouping", NsC);
            w.WriteAttributeString("val", "clustered");
            w.WriteEndElement();
            for (var s = 0; s < chart.Series.Count; s++) WriteSeries(w, chart, s, isPie: false);
            WriteAxisIds(w);
            w.WriteEndElement(); // barChart
        }

        if (!isPie)
        {
            WriteCategoryAxis(w);
            WriteValueAxis(w);
        }

        w.WriteEndElement(); // plotArea

        w.WriteStartElement("c", "legend", NsC);
        w.WriteStartElement("c", "legendPos", NsC);
        w.WriteAttributeString("val", "b");
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("c", "plotVisOnly", NsC);
        w.WriteAttributeString("val", "1");
        w.WriteEndElement();

        w.WriteEndElement(); // c:chart

        w.WriteStartElement("c", "externalData", NsC);
        w.WriteAttributeString("r", "id", NsR, "rId1");
        w.WriteStartElement("c", "autoUpdate", NsC);
        w.WriteAttributeString("val", "0");
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteEndElement(); // c:chartSpace
    }

    /// <summary>Writes <c>ppt/charts/_rels/chartN.xml.rels</c> pointing at the embedded Excel workbook.</summary>
    public static void WriteChartRels(XmlWriter w, int chartNumber)
    {
        w.WriteStartElement("Relationships", NsRel);
        w.WriteStartElement("Relationship", NsRel);
        w.WriteAttributeString("Id", "rId1");
        w.WriteAttributeString("Type", RelTypePackage);
        w.WriteAttributeString("Target", $"../embeddings/Microsoft_Excel_Worksheet{chartNumber}.xlsx");
        w.WriteEndElement();
        w.WriteEndElement();
    }

    /// <summary>Generates a minimal, OOXML-valid embedded <c>.xlsx</c> workbook matching the chart series data.</summary>
    public static byte[] BuildEmbeddedWorkbookBytes(SlidesPptxChartInput chart)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipXml(zip, "[Content_Types].xml", w =>
            {
                w.WriteStartElement("Types", NsCt);
                WriteDefaultCt(w, "rels", "application/vnd.openxmlformats-package.relationships+xml");
                WriteDefaultCt(w, "xml", "application/xml");
                WriteOverrideCt(w, "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
                WriteOverrideCt(w, "/xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
                w.WriteEndElement();
            });

            WriteZipXml(zip, "_rels/.rels", w =>
            {
                w.WriteStartElement("Relationships", NsRel);
                w.WriteStartElement("Relationship", NsRel);
                w.WriteAttributeString("Id", "rId1");
                w.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument");
                w.WriteAttributeString("Target", "xl/workbook.xml");
                w.WriteEndElement();
                w.WriteEndElement();
            });

            WriteZipXml(zip, "xl/workbook.xml", w =>
            {
                w.WriteStartElement("workbook", NsSs);
                w.WriteAttributeString("xmlns", "r", null, NsR);
                w.WriteStartElement("sheets", NsSs);
                w.WriteStartElement("sheet", NsSs);
                w.WriteAttributeString("name", "Sheet1");
                w.WriteAttributeString("sheetId", "1");
                w.WriteAttributeString("r", "id", NsR, "rId1");
                w.WriteEndElement();
                w.WriteEndElement();
                w.WriteEndElement();
            });

            WriteZipXml(zip, "xl/_rels/workbook.xml.rels", w =>
            {
                w.WriteStartElement("Relationships", NsRel);
                w.WriteStartElement("Relationship", NsRel);
                w.WriteAttributeString("Id", "rId1");
                w.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet");
                w.WriteAttributeString("Target", "worksheets/sheet1.xml");
                w.WriteEndElement();
                w.WriteEndElement();
            });

            WriteZipXml(zip, "xl/worksheets/sheet1.xml", w =>
            {
                w.WriteStartElement("worksheet", NsSs);
                w.WriteStartElement("sheetData", NsSs);

                var effectiveSeriesCount = string.Equals(chart.ChartType, "pie", StringComparison.OrdinalIgnoreCase)
                    ? Math.Min(1, chart.Series.Count)
                    : chart.Series.Count;

                // Row 1: header (Category + Series names)
                w.WriteStartElement("row", NsSs);
                w.WriteAttributeString("r", "1");
                WriteInlineStringCell(w, "A1", "Category");
                for (var s = 0; s < effectiveSeriesCount; s++)
                {
                    WriteInlineStringCell(w, $"{ColLetter(s + 1)}1", chart.Series[s].Name);
                }
                w.WriteEndElement();

                // Rows 2..N+1: categories & numeric values
                for (var r = 0; r < chart.Categories.Count; r++)
                {
                    var rowNum = r + 2;
                    w.WriteStartElement("row", NsSs);
                    w.WriteAttributeString("r", rowNum.ToString(CultureInfo.InvariantCulture));
                    WriteInlineStringCell(w, $"A{rowNum}", chart.Categories[r]);
                    for (var s = 0; s < effectiveSeriesCount; s++)
                    {
                        var v = r < chart.Series[s].Values.Count ? chart.Series[s].Values[r] : 0.0;
                        w.WriteStartElement("c", NsSs);
                        w.WriteAttributeString("r", $"{ColLetter(s + 1)}{rowNum}");
                        w.WriteElementString("v", NsSs, v.ToString("R", CultureInfo.InvariantCulture));
                        w.WriteEndElement();
                    }
                    w.WriteEndElement();
                }

                w.WriteEndElement(); // sheetData
                w.WriteEndElement(); // worksheet
            });
        }

        return ms.ToArray();
    }

    private static void WriteSeries(XmlWriter w, SlidesPptxChartInput chart, int seriesIndex, bool isPie)
    {
        var s = chart.Series[seriesIndex];
        var col = ColLetter(seriesIndex + 1);
        var lastRow = chart.Categories.Count + 1;

        w.WriteStartElement("c", "ser", NsC);
        w.WriteStartElement("c", "idx", NsC);
        w.WriteAttributeString("val", seriesIndex.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
        w.WriteStartElement("c", "order", NsC);
        w.WriteAttributeString("val", seriesIndex.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();

        w.WriteStartElement("c", "tx", NsC);
        w.WriteStartElement("c", "strRef", NsC);
        w.WriteElementString("c", "f", NsC, $"Sheet1!${col}$1");
        w.WriteStartElement("c", "strCache", NsC);
        w.WriteStartElement("c", "ptCount", NsC);
        w.WriteAttributeString("val", "1");
        w.WriteEndElement();
        w.WriteStartElement("c", "pt", NsC);
        w.WriteAttributeString("idx", "0");
        w.WriteElementString("c", "v", NsC, s.Name);
        w.WriteEndElement();
        w.WriteEndElement(); // strCache
        w.WriteEndElement(); // strRef
        w.WriteEndElement(); // tx

        w.WriteStartElement("c", "cat", NsC);
        w.WriteStartElement("c", "strRef", NsC);
        w.WriteElementString("c", "f", NsC, $"Sheet1!$A$2:$A${lastRow}");
        w.WriteStartElement("c", "strCache", NsC);
        w.WriteStartElement("c", "ptCount", NsC);
        w.WriteAttributeString("val", chart.Categories.Count.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
        for (var i = 0; i < chart.Categories.Count; i++)
        {
            w.WriteStartElement("c", "pt", NsC);
            w.WriteAttributeString("idx", i.ToString(CultureInfo.InvariantCulture));
            w.WriteElementString("c", "v", NsC, chart.Categories[i]);
            w.WriteEndElement();
        }
        w.WriteEndElement(); // strCache
        w.WriteEndElement(); // strRef
        w.WriteEndElement(); // cat

        w.WriteStartElement("c", "val", NsC);
        w.WriteStartElement("c", "numRef", NsC);
        w.WriteElementString("c", "f", NsC, $"Sheet1!${col}$2:${col}${lastRow}");
        w.WriteStartElement("c", "numCache", NsC);
        w.WriteElementString("c", "formatCode", NsC, "General");
        w.WriteStartElement("c", "ptCount", NsC);
        w.WriteAttributeString("val", chart.Categories.Count.ToString(CultureInfo.InvariantCulture));
        w.WriteEndElement();
        for (var i = 0; i < chart.Categories.Count; i++)
        {
            var val = i < s.Values.Count ? s.Values[i] : 0.0;
            w.WriteStartElement("c", "pt", NsC);
            w.WriteAttributeString("idx", i.ToString(CultureInfo.InvariantCulture));
            w.WriteElementString("c", "v", NsC, val.ToString("R", CultureInfo.InvariantCulture));
            w.WriteEndElement();
        }
        w.WriteEndElement(); // numCache
        w.WriteEndElement(); // numRef
        w.WriteEndElement(); // val

        _ = isPie;
        w.WriteEndElement(); // c:ser
    }

    private static void WriteAxisIds(XmlWriter w)
    {
        w.WriteStartElement("c", "axId", NsC);
        w.WriteAttributeString("val", "1001");
        w.WriteEndElement();
        w.WriteStartElement("c", "axId", NsC);
        w.WriteAttributeString("val", "1002");
        w.WriteEndElement();
    }

    private static void WriteCategoryAxis(XmlWriter w)
    {
        w.WriteStartElement("c", "catAx", NsC);
        w.WriteStartElement("c", "axId", NsC);
        w.WriteAttributeString("val", "1001");
        w.WriteEndElement();
        w.WriteStartElement("c", "scaling", NsC);
        w.WriteStartElement("c", "orientation", NsC);
        w.WriteAttributeString("val", "minMax");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("c", "delete", NsC);
        w.WriteAttributeString("val", "0");
        w.WriteEndElement();
        w.WriteStartElement("c", "axPos", NsC);
        w.WriteAttributeString("val", "b");
        w.WriteEndElement();
        w.WriteStartElement("c", "tickLblPos", NsC);
        w.WriteAttributeString("val", "nextTo");
        w.WriteEndElement();
        w.WriteStartElement("c", "crossAx", NsC);
        w.WriteAttributeString("val", "1002");
        w.WriteEndElement();
        w.WriteStartElement("c", "crosses", NsC);
        w.WriteAttributeString("val", "autoZero");
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteValueAxis(XmlWriter w)
    {
        w.WriteStartElement("c", "valAx", NsC);
        w.WriteStartElement("c", "axId", NsC);
        w.WriteAttributeString("val", "1002");
        w.WriteEndElement();
        w.WriteStartElement("c", "scaling", NsC);
        w.WriteStartElement("c", "orientation", NsC);
        w.WriteAttributeString("val", "minMax");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteStartElement("c", "delete", NsC);
        w.WriteAttributeString("val", "0");
        w.WriteEndElement();
        w.WriteStartElement("c", "axPos", NsC);
        w.WriteAttributeString("val", "l");
        w.WriteEndElement();
        w.WriteStartElement("c", "tickLblPos", NsC);
        w.WriteAttributeString("val", "nextTo");
        w.WriteEndElement();
        w.WriteStartElement("c", "crossAx", NsC);
        w.WriteAttributeString("val", "1001");
        w.WriteEndElement();
        w.WriteStartElement("c", "crosses", NsC);
        w.WriteAttributeString("val", "autoZero");
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteInlineStringCell(XmlWriter w, string cellRef, string text)
    {
        w.WriteStartElement("c", NsSs);
        w.WriteAttributeString("r", cellRef);
        w.WriteAttributeString("t", "inlineStr");
        w.WriteStartElement("is", NsSs);
        w.WriteElementString("t", NsSs, text);
        w.WriteEndElement();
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

    private static string ColLetter(int zeroBasedIndex)
    {
        var n = zeroBasedIndex;
        var sb = new StringBuilder();
        do
        {
            sb.Insert(0, (char)('A' + (n % 26)));
            n = (n / 26) - 1;
        } while (n >= 0);
        return sb.ToString();
    }

    private static string ToEmu(double px)
        => ((long)Math.Round(px * SlidesPptxPackageWriter.EmuPerLogicalPixel)).ToString(CultureInfo.InvariantCulture);
}
