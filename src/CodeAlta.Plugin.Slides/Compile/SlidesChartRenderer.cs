using System.Globalization;
using System.Net;
using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Slides.Markdown;

namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>One numeric series inside a parsed <c>::: chart</c> block.</summary>
public sealed record SlidesChartSeries(string Name, IReadOnlyList<double> Values);

/// <summary>Structured chart data parsed from inline CSV or Markdown pipe-table syntax inside <c>::: chart</c>.</summary>
public sealed record SlidesChartData(
    string ChartType,
    string? Title,
    IReadOnlyList<string> Categories,
    IReadOnlyList<SlidesChartSeries> Series,
    IReadOnlyList<ArtifactProblem>? Diagnostics = null);

/// <summary>
/// Parses <c>::: chart</c> containers (RFC 4180 CSV or Markdown pipe-table) with strict privacy &amp; data validation
/// and renders accessible inline SVG charts (column, horizontal bar, line, and pie with signed axes and zero baselines)
/// using Design System <c>--ds-chart-1..6</c> CSS tokens.
/// </summary>
public static class SlidesChartRenderer
{
    private static readonly string[] ChartColors =
    [
        "var(--ds-chart-1, #38BDF8)",
        "var(--ds-chart-2, #A78BFA)",
        "var(--ds-chart-3, #34D399)",
        "var(--ds-chart-4, #FBBF24)",
        "var(--ds-chart-5, #FB7185)",
        "var(--ds-chart-6, #94A3B8)",
    ];

    /// <summary>Parses a <c>::: chart</c> AST node into structured categories and numeric series.</summary>
    public static SlidesChartData? TryParse(SlideNodeAst node, List<ArtifactProblem>? diagnostics = null)
    {
        var diags = diagnostics ?? [];

        // Privacy boundary: reject any chart container that holds a nested `::: notes` block so private speaker notes
        // can NEVER leak into SVG labels, chart caches, or embedded Excel workbooks.
        if (ContainsNestedNotesBlock(node.MarkdownText))
        {
            diags.Add(new ArtifactProblem(
                "slides.chart.nestedNotes",
                $"Chart `{node.NodeId}` contains a nested `::: notes` block; chart rendering/export was refused to protect private notes.",
                node.OuterSpan.File));
            return null;
        }

        var rawType = node.RawAttributes is not null && node.RawAttributes.TryGetValue("type", out var t) && !string.IsNullOrWhiteSpace(t)
            ? t.Trim().ToLowerInvariant()
            : "column";
        string chartType;
        if (rawType is "bar" or "column" or "line" or "pie")
        {
            chartType = rawType;
        }
        else
        {
            diags.Add(new ArtifactProblem(
                "slides.chart.unsupportedType",
                $"Chart `{node.NodeId}` uses unsupported type `{rawType}`; expected bar, column, line, or pie.",
                node.OuterSpan.File));
            return null;
        }

        var title = node.RawAttributes is not null && node.RawAttributes.TryGetValue("title", out var ttl) && !string.IsNullOrWhiteSpace(ttl)
            ? ttl.Trim()
            : null;

        var bodyText = ExtractInnerBody(node.MarkdownText);
        if (string.IsNullOrWhiteSpace(bodyText)) return null;

        var rows = ParseRows(bodyText);
        if (rows.Count < 2)
        {
            diags.Add(new ArtifactProblem(
                "slides.chart.insufficientData",
                $"Chart `{node.NodeId}` needs a header row and at least one data row.",
                node.OuterSpan.File));
            return null;
        }

        var header = rows[0];
        if (header.Length < 2) return null;
        var seriesCount = header.Length - 1;
        var categories = new List<string>(rows.Count - 1);
        var seriesValues = Enumerable.Range(0, seriesCount).Select(_ => new List<double>()).ToArray();

        for (var r = 1; r < rows.Count; r++)
        {
            var row = rows[r];
            if (row.Length != header.Length)
            {
                diags.Add(new ArtifactProblem(
                    "slides.chart.rowWidthMismatch",
                    $"Chart `{node.NodeId}` row {r} has {row.Length} column(s) but header has {header.Length}.",
                    node.OuterSpan.File));
                return null;
            }
            categories.Add(row[0]);
            for (var s = 0; s < seriesCount; s++)
            {
                var cell = row[s + 1].Trim();
                if (string.IsNullOrEmpty(cell))
                {
                    diags.Add(new ArtifactProblem(
                        "slides.chart.missingValue",
                        $"Chart `{node.NodeId}` has a missing value at row {r}, column {s + 2}; use an explicit number.",
                        node.OuterSpan.File));
                    return null;
                }
                var normalized = cell.TrimEnd('%').Replace("$", "", StringComparison.Ordinal).Replace(",", "", StringComparison.Ordinal);
                if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) || !double.IsFinite(num))
                {
                    diags.Add(new ArtifactProblem(
                        "slides.chart.invalidNumber",
                        $"Chart `{node.NodeId}` has non-numeric value `{cell}` at row {r}, column {s + 2}.",
                        node.OuterSpan.File));
                    return null;
                }
                seriesValues[s].Add(num);
            }
        }

        var series = new List<SlidesChartSeries>(seriesCount);
        for (var s = 0; s < seriesCount; s++)
        {
            series.Add(new SlidesChartSeries(header[s + 1], seriesValues[s]));
        }

        // Pie charts plot a single series consistently across SVG plot, SVG legend, OOXML cache, and embedded .xlsx workbook.
        if (chartType == "pie" && series.Count > 1)
        {
            diags.Add(new ArtifactProblem(
                "slides.chart.pieSingleSeries",
                $"Pie chart `{node.NodeId}` received {series.Count} series; only the first series (`{series[0].Name}`) is plotted and exported.",
                node.OuterSpan.File));
            series = [series[0]];
        }

        return new SlidesChartData(chartType, title, categories, series, diags);
    }

    /// <summary>Renders a parsed chart node as an accessible inline SVG using <c>--ds-chart-*</c> tokens and motion attributes.</summary>
    public static string RenderSvgHtml(SlideNodeAst node, List<ArtifactProblem>? diagnostics = null)
    {
        var data = TryParse(node, diagnostics);
        var sb = new StringBuilder();
        sb.Append("<div class=\"slide-chart\" data-alta-id=\"").Append(Enc(node.NodeId)).Append("\" data-chart=\"true\"");
        if (data is not null) sb.Append(" data-chart-type=\"").Append(Enc(data.ChartType)).Append('"');
        if (node.Motion is not null)
        {
            if (node.Motion.Step is { } step) sb.Append(" data-step=\"").Append(step.ToString(CultureInfo.InvariantCulture)).Append('"');
            if (!string.IsNullOrWhiteSpace(node.Motion.Enter)) sb.Append(" data-enter=\"").Append(Enc(node.Motion.Enter)).Append('"');
            if (!string.IsNullOrWhiteSpace(node.Motion.Match)) sb.Append(" data-match=\"").Append(Enc(node.Motion.Match)).Append('"');
            var hasDelay = SlidesMarkdownParser.TryNormalizeCssTimeMs(node.Motion.Delay, out var d);
            var hasDur = SlidesMarkdownParser.TryNormalizeCssTimeMs(node.Motion.Duration, out var dur);
            if (hasDelay || hasDur)
            {
                sb.Append(" style=\"");
                if (hasDelay) sb.Append("--enter-delay:").Append(d).Append(';');
                if (hasDur) sb.Append("--enter-duration:").Append(dur).Append(';');
                sb.Append('"');
            }
        }
        sb.Append(">\n");

        if (data is null || data.Categories.Count == 0 || data.Series.Count == 0)
        {
            sb.Append("<p>Chart data could not be rendered.</p>\n</div>\n");
            return sb.ToString();
        }

        const double width = 820;
        const double height = 440;
        // Put data-alta-id and data-chart-id directly on <svg> so browser measurement matches the exact chart node without duplicating it!
        sb.Append("<svg data-alta-id=\"").Append(Enc(node.NodeId))
          .Append("\" data-chart-id=\"").Append(Enc(node.NodeId))
          .Append("\" viewBox=\"0 0 820 440\" width=\"820\" height=\"440\" role=\"img\" aria-label=\"")
          .Append(Enc(data.Title ?? "Data chart")).Append("\" xmlns=\"http://www.w3.org/2000/svg\">\n");

        if (!string.IsNullOrWhiteSpace(data.Title))
        {
            sb.Append("  <text x=\"410\" y=\"32\" text-anchor=\"middle\" fill=\"currentColor\" font-size=\"22\" font-weight=\"600\">")
              .Append(Enc(data.Title)).Append("</text>\n");
        }

        switch (data.ChartType)
        {
            case "pie":
                RenderPieSvg(sb, data);
                break;
            case "line":
                RenderLineSvg(sb, data, width, height);
                break;
            case "bar":
                RenderHorizontalBarSvg(sb, data, width, height);
                break;
            default:
                RenderColumnSvg(sb, data, width, height);
                break;
        }

        // Bottom series legend (for column/bar/line; pie draws its category legend beside the pie).
        if (data.ChartType != "pie")
        {
            var lx = 80.0;
            var ly = height - 14;
            for (var s = 0; s < data.Series.Count; s++)
            {
                var col = ChartColors[s % ChartColors.Length];
                sb.Append($"  <rect x=\"{F(lx)}\" y=\"{F(ly - 11)}\" width=\"12\" height=\"12\" rx=\"3\" fill=\"{col}\" />\n");
                sb.Append($"  <text x=\"{F(lx + 18)}\" y=\"{F(ly)}\" fill=\"currentColor\" font-size=\"14\" opacity=\"0.85\">{Enc(data.Series[s].Name)}</text>\n");
                lx += Math.Max(90, data.Series[s].Name.Length * 9 + 36);
            }
        }

        sb.Append("</svg>\n</div>\n");
        return sb.ToString();
    }

    private static (double MinVal, double MaxVal) ComputeSignedDomain(SlidesChartData data)
    {
        var all = data.Series.SelectMany(static s => s.Values).ToList();
        var rawMin = all.Count > 0 ? all.Min() : 0.0;
        var rawMax = all.Count > 0 ? all.Max() : 1.0;
        var minVal = Math.Min(0.0, rawMin);
        var maxVal = Math.Max(0.0, rawMax);
        var span = maxVal - minVal;
        if (span < 1e-9)
        {
            maxVal = 1.0;
            minVal = 0.0;
        }
        else
        {
            if (maxVal > 0) maxVal += span * 0.12;
            if (minVal < 0) minVal -= span * 0.12;
        }
        return (minVal, maxVal);
    }

    private static void RenderColumnSvg(StringBuilder sb, SlidesChartData data, double width, double height)
    {
        const double padL = 78, padR = 32, padT = 56, padB = 76;
        var plotW = width - padL - padR;
        var plotH = height - padT - padB;
        var (minVal, maxVal) = ComputeSignedDomain(data);
        var span = maxVal - minVal;
        double MapY(double v) => padT + ((maxVal - v) / span) * plotH;
        var zeroY = MapY(0.0);

        for (var g = 0; g <= 4; g++)
        {
            var y = padT + plotH * g / 4.0;
            var tick = maxVal - span * g / 4.0;
            sb.Append($"  <line x1=\"{F(padL)}\" y1=\"{F(y)}\" x2=\"{F(width - padR)}\" y2=\"{F(y)}\" stroke=\"currentColor\" stroke-opacity=\"0.14\" />\n");
            sb.Append($"  <text x=\"{F(padL - 10)}\" y=\"{F(y + 4)}\" text-anchor=\"end\" fill=\"currentColor\" font-size=\"13\" opacity=\"0.7\">{F(tick)}</text>\n");
        }
        sb.Append($"  <line x1=\"{F(padL)}\" y1=\"{F(zeroY)}\" x2=\"{F(width - padR)}\" y2=\"{F(zeroY)}\" stroke=\"currentColor\" stroke-opacity=\"0.45\" stroke-width=\"1.5\" />\n");

        var groupW = plotW / data.Categories.Count;
        var barW = Math.Max(10, Math.Min(52, (groupW * 0.72) / data.Series.Count));
        for (var c = 0; c < data.Categories.Count; c++)
        {
            var gx = padL + c * groupW + (groupW - barW * data.Series.Count) / 2.0;
            for (var s = 0; s < data.Series.Count; s++)
            {
                var v = data.Series[s].Values[c];
                var vy = MapY(v);
                var by = Math.Min(vy, zeroY);
                var bh = Math.Abs(vy - zeroY);
                var bx = gx + s * barW;
                var col = ChartColors[s % ChartColors.Length];
                sb.Append($"  <rect x=\"{F(bx + 2)}\" y=\"{F(by)}\" width=\"{F(Math.Max(4, barW - 4))}\" height=\"{F(Math.Max(1, bh))}\" rx=\"4\" fill=\"{col}\" />\n");
            }
            sb.Append($"  <text x=\"{F(padL + c * groupW + groupW / 2.0)}\" y=\"{F(padT + plotH + 24)}\" text-anchor=\"middle\" fill=\"currentColor\" font-size=\"14\">{Enc(data.Categories[c])}</text>\n");
        }
    }

    private static void RenderHorizontalBarSvg(StringBuilder sb, SlidesChartData data, double width, double height)
    {
        const double padL = 136, padR = 36, padT = 56, padB = 72;
        var plotW = width - padL - padR;
        var plotH = height - padT - padB;
        var (minVal, maxVal) = ComputeSignedDomain(data);
        var span = maxVal - minVal;
        double MapX(double v) => padL + ((v - minVal) / span) * plotW;
        var zeroX = MapX(0.0);

        for (var g = 0; g <= 4; g++)
        {
            var x = padL + plotW * g / 4.0;
            var tick = minVal + span * g / 4.0;
            sb.Append($"  <line x1=\"{F(x)}\" y1=\"{F(padT)}\" x2=\"{F(x)}\" y2=\"{F(padT + plotH)}\" stroke=\"currentColor\" stroke-opacity=\"0.14\" />\n");
            sb.Append($"  <text x=\"{F(x)}\" y=\"{F(padT + plotH + 22)}\" text-anchor=\"middle\" fill=\"currentColor\" font-size=\"13\" opacity=\"0.7\">{F(tick)}</text>\n");
        }
        sb.Append($"  <line x1=\"{F(zeroX)}\" y1=\"{F(padT)}\" x2=\"{F(zeroX)}\" y2=\"{F(padT + plotH)}\" stroke=\"currentColor\" stroke-opacity=\"0.45\" stroke-width=\"1.5\" />\n");

        var groupH = plotH / data.Categories.Count;
        var barH = Math.Max(8, Math.Min(36, (groupH * 0.72) / data.Series.Count));
        for (var c = 0; c < data.Categories.Count; c++)
        {
            var gy = padT + c * groupH + (groupH - barH * data.Series.Count) / 2.0;
            for (var s = 0; s < data.Series.Count; s++)
            {
                var v = data.Series[s].Values[c];
                var vx = MapX(v);
                var bx = Math.Min(vx, zeroX);
                var bw = Math.Abs(vx - zeroX);
                var by = gy + s * barH;
                var col = ChartColors[s % ChartColors.Length];
                sb.Append($"  <rect x=\"{F(bx)}\" y=\"{F(by + 1)}\" width=\"{F(Math.Max(1, bw))}\" height=\"{F(Math.Max(4, barH - 2))}\" rx=\"4\" fill=\"{col}\" />\n");
            }
            sb.Append($"  <text x=\"{F(padL - 12)}\" y=\"{F(padT + c * groupH + groupH / 2.0 + 5)}\" text-anchor=\"end\" fill=\"currentColor\" font-size=\"14\">{Enc(data.Categories[c])}</text>\n");
        }
    }

    private static void RenderLineSvg(StringBuilder sb, SlidesChartData data, double width, double height)
    {
        const double padL = 78, padR = 32, padT = 56, padB = 76;
        var plotW = width - padL - padR;
        var plotH = height - padT - padB;
        var (minVal, maxVal) = ComputeSignedDomain(data);
        var span = maxVal - minVal;
        double MapY(double v) => padT + ((maxVal - v) / span) * plotH;
        var zeroY = MapY(0.0);

        for (var g = 0; g <= 4; g++)
        {
            var y = padT + plotH * g / 4.0;
            var tick = maxVal - span * g / 4.0;
            sb.Append($"  <line x1=\"{F(padL)}\" y1=\"{F(y)}\" x2=\"{F(width - padR)}\" y2=\"{F(y)}\" stroke=\"currentColor\" stroke-opacity=\"0.14\" />\n");
            sb.Append($"  <text x=\"{F(padL - 10)}\" y=\"{F(y + 4)}\" text-anchor=\"end\" fill=\"currentColor\" font-size=\"13\" opacity=\"0.7\">{F(tick)}</text>\n");
        }
        sb.Append($"  <line x1=\"{F(padL)}\" y1=\"{F(zeroY)}\" x2=\"{F(width - padR)}\" y2=\"{F(zeroY)}\" stroke=\"currentColor\" stroke-opacity=\"0.35\" stroke-width=\"1.5\" />\n");

        var stepX = data.Categories.Count > 1 ? plotW / (data.Categories.Count - 1) : 0;
        for (var s = 0; s < data.Series.Count; s++)
        {
            var col = ChartColors[s % ChartColors.Length];
            var pts = new StringBuilder();
            for (var c = 0; c < data.Categories.Count; c++)
            {
                var x = padL + (data.Categories.Count > 1 ? c * stepX : plotW / 2.0);
                var y = MapY(data.Series[s].Values[c]);
                if (c > 0) pts.Append(' ');
                pts.Append(F(x)).Append(',').Append(F(y));
            }
            sb.Append($"  <polyline fill=\"none\" stroke=\"{col}\" stroke-width=\"3.5\" stroke-linecap=\"round\" stroke-linejoin=\"round\" points=\"{pts}\" />\n");
            for (var c = 0; c < data.Categories.Count; c++)
            {
                var x = padL + (data.Categories.Count > 1 ? c * stepX : plotW / 2.0);
                var y = MapY(data.Series[s].Values[c]);
                sb.Append($"  <circle cx=\"{F(x)}\" cy=\"{F(y)}\" r=\"5\" fill=\"{col}\" />\n");
            }
        }

        for (var c = 0; c < data.Categories.Count; c++)
        {
            var x = padL + (data.Categories.Count > 1 ? c * stepX : plotW / 2.0);
            sb.Append($"  <text x=\"{F(x)}\" y=\"{F(padT + plotH + 24)}\" text-anchor=\"middle\" fill=\"currentColor\" font-size=\"14\">{Enc(data.Categories[c])}</text>\n");
        }
    }

    private static void RenderPieSvg(StringBuilder sb, SlidesChartData data)
    {
        var values = data.Series[0].Values;
        var sum = values.Where(static v => v > 0).Sum();
        if (sum <= 0) return;

        const double cx = 320, cy = 220, r = 140;
        var positiveIndices = Enumerable.Range(0, data.Categories.Count).Where(i => values[i] > 0).ToList();
        var angle = -Math.PI / 2.0;

        for (var i = 0; i < data.Categories.Count; i++)
        {
            var v = Math.Max(0, values[i]);
            var col = ChartColors[i % ChartColors.Length];
            if (v > 0)
            {
                if (positiveIndices.Count == 1)
                {
                    // Full circle when a single positive slice represents 100% (SVG arc with identical start/end draws nothing).
                    sb.Append($"  <circle cx=\"{F(cx)}\" cy=\"{F(cy)}\" r=\"{F(r)}\" fill=\"{col}\" />\n");
                }
                else
                {
                    var sweep = (v / sum) * Math.PI * 2.0;
                    var x1 = cx + r * Math.Cos(angle);
                    var y1 = cy + r * Math.Sin(angle);
                    var x2 = cx + r * Math.Cos(angle + sweep);
                    var y2 = cy + r * Math.Sin(angle + sweep);
                    var largeArc = sweep > Math.PI ? 1 : 0;
                    sb.Append($"  <path d=\"M {F(cx)} {F(cy)} L {F(x1)} {F(y1)} A {F(r)} {F(r)} 0 {largeArc} 1 {F(x2)} {F(y2)} Z\" fill=\"{col}\" />\n");
                    angle += sweep;
                }
            }
            sb.Append($"  <rect x=\"520\" y=\"{F(96 + i * 30)}\" width=\"14\" height=\"14\" rx=\"3\" fill=\"{col}\" />\n");
            sb.Append($"  <text x=\"544\" y=\"{F(108 + i * 30)}\" fill=\"currentColor\" font-size=\"15\">{Enc(data.Categories[i])} ({F(v)})</text>\n");
        }
    }

    private static bool ContainsNestedNotesBlock(string markdownText)
    {
        foreach (var raw in markdownText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var trimmed = raw.TrimStart();
            if (!trimmed.StartsWith(":::", StringComparison.Ordinal)) continue;
            var rest = trimmed.TrimStart(':').TrimStart();
            if (rest.StartsWith("notes", StringComparison.OrdinalIgnoreCase)
                && (rest.Length == 5 || char.IsWhiteSpace(rest[5]) || rest[5] == '{'))
            {
                return true;
            }
        }
        return false;
    }

    private static string ExtractInnerBody(string markdownText)
    {
        var lines = markdownText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = 0;
        var end = lines.Length;
        if (end > 0 && lines[0].TrimStart().StartsWith(":::", StringComparison.Ordinal)) start = 1;
        if (end > start && lines[end - 1].Trim().All(static c => c == ':') && lines[end - 1].Trim().Length >= 3) end--;

        var sb = new StringBuilder();
        for (var i = start; i < end; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.StartsWith("```", StringComparison.Ordinal)) continue;
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(lines[i]);
        }
        return sb.ToString();
    }

    private static List<string[]> ParseRows(string bodyText)
    {
        var firstNonBlank = bodyText.Split('\n').FirstOrDefault(static l => !string.IsNullOrWhiteSpace(l))?.Trim();
        if (firstNonBlank is null) return [];
        if (firstNonBlank.StartsWith('|'))
        {
            return ParsePipeTableRows(bodyText);
        }
        return ParseCsvRecords(bodyText);
    }

    private static List<string[]> ParsePipeTableRows(string bodyText)
    {
        var rows = new List<string[]>();
        foreach (var raw in bodyText.Split('\n'))
        {
            var trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed) || !trimmed.StartsWith('|')) continue;
            var cells = SplitEscapedPipeRow(trimmed);
            if (cells.Length >= 2 && cells.All(static c => c.Length > 0 && c.All(static ch => ch is '-' or ':' or ' ')))
                continue;
            if (cells.Length >= 2) rows.Add(cells);
        }
        return rows;
    }

    private static string[] SplitEscapedPipeRow(string line)
    {
        var inner = line.Trim();
        if (inner.StartsWith('|')) inner = inner[1..];
        if (inner.EndsWith('|') && !inner.EndsWith("\\|", StringComparison.Ordinal)) inner = inner[..^1];

        var cells = new List<string>();
        var cur = new StringBuilder();
        for (var i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '\\' && i + 1 < inner.Length && inner[i + 1] == '|')
            {
                cur.Append('|');
                i++;
                continue;
            }
            if (inner[i] == '|')
            {
                cells.Add(cur.ToString().Trim());
                cur.Clear();
                continue;
            }
            cur.Append(inner[i]);
        }
        cells.Add(cur.ToString().Trim());
        return [.. cells];
    }

    private static List<string[]> ParseCsvRecords(string text)
    {
        var rows = new List<string[]>();
        var currentRow = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    cell.Append(ch);
                }
            }
            else
            {
                if (ch == '"' && cell.Length == 0)
                {
                    inQuotes = true;
                }
                else if (ch == ',')
                {
                    currentRow.Add(cell.ToString().Trim());
                    cell.Clear();
                }
                else if (ch == '\n')
                {
                    currentRow.Add(cell.ToString().Trim());
                    cell.Clear();
                    if (currentRow.Count >= 2 && currentRow.Any(static c => c.Length > 0))
                        rows.Add([.. currentRow]);
                    currentRow.Clear();
                }
                else if (ch != '\r')
                {
                    cell.Append(ch);
                }
            }
        }

        if (cell.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(cell.ToString().Trim());
            if (currentRow.Count >= 2 && currentRow.Any(static c => c.Length > 0))
                rows.Add([.. currentRow]);
        }
        return rows;
    }

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    private static string Enc(string s) => WebUtility.HtmlEncode(s);
}