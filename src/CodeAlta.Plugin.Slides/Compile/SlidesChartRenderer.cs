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
        // Without a bound design system the first series takes the accent of the theme (which each tone keeps readable).
        "var(--ds-chart-1, var(--slide-accent, #38BDF8))",
        "var(--ds-chart-2, #34D399)",
        "var(--ds-chart-3, #FBBF24)",
        "var(--ds-chart-4, #A78BFA)",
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
            sb.Append("  <text x=\"410\" y=\"34\" text-anchor=\"middle\" fill=\"currentColor\" font-size=\"24\" font-weight=\"600\">")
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
            var lx = data.ChartType == "bar" ? 136.0 : 78.0;
            var ly = height - 12;
            for (var s = 0; s < data.Series.Count; s++)
            {
                // The legend is one line: what does not fit is counted, never drawn outside the chart.
                var remaining = data.Series.Count - s;
                var itemWidth = Math.Max(96, data.Series[s].Name.Length * 10.5 + 46);
                if (s > 0 && lx + itemWidth > width - 24 - (remaining > 1 ? 96 : 0))
                {
                    sb.Append($"  <text x=\"{F(lx)}\" y=\"{F(ly)}\" fill=\"currentColor\" font-size=\"17\" opacity=\"0.72\">+{remaining} more</text>\n");
                    break;
                }

                var col = ChartColors[s % ChartColors.Length];
                sb.Append($"  <rect x=\"{F(lx)}\" y=\"{F(ly - 13)}\" width=\"14\" height=\"14\" rx=\"3\" fill=\"{col}\" />\n");
                sb.Append($"  <text x=\"{F(lx + 22)}\" y=\"{F(ly)}\" fill=\"currentColor\" font-size=\"17\" opacity=\"0.85\">{Enc(data.Series[s].Name)}</text>\n");
                lx += itemWidth;
            }
        }

        sb.Append("</svg>\n</div>\n");
        return sb.ToString();
    }

    /// <summary>
    /// Computes the value axis of a chart: a domain that always holds zero, widened to round numbers, and the ticks
    /// that divide it (steps of 1, 2, 2.5 or 5 times a power of ten), so the axis reads 0, 100, 200 and not 86.8, 173.6.
    /// </summary>
    internal static (double MinVal, double MaxVal, IReadOnlyList<double> Ticks) ComputeSignedDomain(SlidesChartData data)
    {
        var rawMin = 0.0;
        var rawMax = 0.0;
        foreach (var series in data.Series)
        {
            foreach (var v in series.Values)
            {
                if (v < rawMin) rawMin = v;
                if (v > rawMax) rawMax = v;
            }
        }

        var span = rawMax - rawMin;
        if (span < 1e-9) return (0.0, 1.0, [0.0, 0.25, 0.5, 0.75, 1.0]);

        var roughStep = span / 4.0;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(roughStep)));
        var normalized = roughStep / magnitude;
        var step = (normalized <= 1.0 ? 1.0 : normalized <= 2.0 ? 2.0 : normalized <= 2.5 ? 2.5 : normalized <= 5.0 ? 5.0 : 10.0) * magnitude;
        var minVal = Math.Floor(rawMin / step + 1e-9) * step;
        var maxVal = Math.Ceiling(rawMax / step - 1e-9) * step;
        var ticks = new List<double>();
        var count = (int)Math.Round((maxVal - minVal) / step);
        for (var i = 0; i <= count; i++)
        {
            // Each tick is computed from the origin, so rounding errors of repeated additions never show as 0.30000000000000004.
            ticks.Add(Math.Round(minVal + i * step, 10));
        }
        return (minVal, maxVal, ticks);
    }

    /// <summary>Formats an axis tick: at most two decimals, and k, M or B for the thousands of large values.</summary>
    internal static string FormatTick(double value)
    {
        var abs = Math.Abs(value);
        if (abs >= 1e9) return F(value / 1e9) + "B";
        if (abs >= 1e6) return F(value / 1e6) + "M";
        if (abs >= 1e4) return F(value / 1e3) + "k";
        return F(value);
    }

    private static void RenderColumnSvg(StringBuilder sb, SlidesChartData data, double width, double height)
    {
        const double padL = 78, padR = 24, padT = 60, padB = 84;
        var plotW = width - padL - padR;
        var plotH = height - padT - padB;
        var (minVal, maxVal, ticks) = ComputeSignedDomain(data);
        var span = maxVal - minVal;
        double MapY(double v) => padT + ((maxVal - v) / span) * plotH;
        var zeroY = MapY(0.0);

        foreach (var tick in ticks)
        {
            var y = MapY(tick);
            sb.Append($"  <line x1=\"{F(padL)}\" y1=\"{F(y)}\" x2=\"{F(width - padR)}\" y2=\"{F(y)}\" stroke=\"currentColor\" stroke-opacity=\"0.14\" />\n");
            sb.Append($"  <text x=\"{F(padL - 12)}\" y=\"{F(y + 5.5)}\" text-anchor=\"end\" fill=\"currentColor\" font-size=\"16\" opacity=\"0.72\">{FormatTick(tick)}</text>\n");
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
            sb.Append($"  <text x=\"{F(padL + c * groupW + groupW / 2.0)}\" y=\"{F(padT + plotH + 28)}\" text-anchor=\"middle\" fill=\"currentColor\" font-size=\"17\">{Enc(data.Categories[c])}</text>\n");
        }
    }

    private static void RenderHorizontalBarSvg(StringBuilder sb, SlidesChartData data, double width, double height)
    {
        const double padL = 136, padR = 36, padT = 60, padB = 84;
        var plotW = width - padL - padR;
        var plotH = height - padT - padB;
        var (minVal, maxVal, ticks) = ComputeSignedDomain(data);
        var span = maxVal - minVal;
        double MapX(double v) => padL + ((v - minVal) / span) * plotW;
        var zeroX = MapX(0.0);

        foreach (var tick in ticks)
        {
            var x = MapX(tick);
            sb.Append($"  <line x1=\"{F(x)}\" y1=\"{F(padT)}\" x2=\"{F(x)}\" y2=\"{F(padT + plotH)}\" stroke=\"currentColor\" stroke-opacity=\"0.14\" />\n");
            sb.Append($"  <text x=\"{F(x)}\" y=\"{F(padT + plotH + 26)}\" text-anchor=\"middle\" fill=\"currentColor\" font-size=\"16\" opacity=\"0.72\">{FormatTick(tick)}</text>\n");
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
            sb.Append($"  <text x=\"{F(padL - 14)}\" y=\"{F(padT + c * groupH + groupH / 2.0 + 6)}\" text-anchor=\"end\" fill=\"currentColor\" font-size=\"17\">{Enc(data.Categories[c])}</text>\n");
        }
    }

    private static void RenderLineSvg(StringBuilder sb, SlidesChartData data, double width, double height)
    {
        const double padL = 78, padR = 36, padT = 60, padB = 84;
        var plotW = width - padL - padR;
        var plotH = height - padT - padB;
        var (minVal, maxVal, ticks) = ComputeSignedDomain(data);
        var span = maxVal - minVal;
        double MapY(double v) => padT + ((maxVal - v) / span) * plotH;
        var zeroY = MapY(0.0);

        foreach (var tick in ticks)
        {
            var y = MapY(tick);
            sb.Append($"  <line x1=\"{F(padL)}\" y1=\"{F(y)}\" x2=\"{F(width - padR)}\" y2=\"{F(y)}\" stroke=\"currentColor\" stroke-opacity=\"0.14\" />\n");
            sb.Append($"  <text x=\"{F(padL - 12)}\" y=\"{F(y + 5.5)}\" text-anchor=\"end\" fill=\"currentColor\" font-size=\"16\" opacity=\"0.72\">{FormatTick(tick)}</text>\n");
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
            sb.Append($"  <polyline fill=\"none\" stroke=\"{col}\" stroke-width=\"4\" stroke-linecap=\"round\" stroke-linejoin=\"round\" points=\"{pts}\" />\n");
            for (var c = 0; c < data.Categories.Count; c++)
            {
                var x = padL + (data.Categories.Count > 1 ? c * stepX : plotW / 2.0);
                var y = MapY(data.Series[s].Values[c]);
                sb.Append($"  <circle cx=\"{F(x)}\" cy=\"{F(y)}\" r=\"6\" fill=\"{col}\" />\n");
            }
        }

        for (var c = 0; c < data.Categories.Count; c++)
        {
            var x = padL + (data.Categories.Count > 1 ? c * stepX : plotW / 2.0);
            sb.Append($"  <text x=\"{F(x)}\" y=\"{F(padT + plotH + 28)}\" text-anchor=\"middle\" fill=\"currentColor\" font-size=\"17\">{Enc(data.Categories[c])}</text>\n");
        }
    }

    private static void RenderPieSvg(StringBuilder sb, SlidesChartData data)
    {
        var values = data.Series[0].Values;
        var sum = values.Where(static v => v > 0).Sum();
        if (sum <= 0) return;

        const double cx = 250, cy = 238, r = 168;
        var positiveIndices = Enumerable.Range(0, data.Categories.Count).Where(i => values[i] > 0).ToList();
        var legendRow = Math.Min(34.0, 330.0 / Math.Max(1, data.Categories.Count));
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
            // The legend is centered on the pie and gives each slice its share of the whole.
            var legendTop = cy - (data.Categories.Count * legendRow) / 2.0;
            var share = (int)Math.Round(v / sum * 100, MidpointRounding.AwayFromZero);
            sb.Append($"  <rect x=\"480\" y=\"{F(legendTop + i * legendRow + 4)}\" width=\"16\" height=\"16\" rx=\"4\" fill=\"{col}\" />\n");
            sb.Append($"  <text x=\"508\" y=\"{F(legendTop + i * legendRow + 18)}\" fill=\"currentColor\" font-size=\"18\">{Enc(data.Categories[i])}</text>\n");
            sb.Append($"  <text x=\"790\" y=\"{F(legendTop + i * legendRow + 18)}\" text-anchor=\"end\" fill=\"currentColor\" font-size=\"18\" opacity=\"0.72\">{F(v)} · {share}%</text>\n");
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