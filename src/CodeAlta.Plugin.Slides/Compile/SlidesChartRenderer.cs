using System.Globalization;
using System.Net;
using System.Text;
using CodeAlta.Plugin.Slides.Markdown;

namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>One numeric series inside a parsed <c>::: chart</c> block.</summary>
public sealed record SlidesChartSeries(string Name, IReadOnlyList<double> Values);

/// <summary>Structured chart data parsed from inline CSV or Markdown pipe-table syntax inside <c>::: chart</c>.</summary>
public sealed record SlidesChartData(
    string ChartType,
    string? Title,
    IReadOnlyList<string> Categories,
    IReadOnlyList<SlidesChartSeries> Series);

/// <summary>
/// Parses <c>::: chart</c> containers (CSV or Markdown pipe-table) and renders crisp, accessible inline SVG charts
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
    public static SlidesChartData? TryParse(SlideNodeAst node)
    {
        var chartType = node.RawAttributes is not null && node.RawAttributes.TryGetValue("type", out var t) && !string.IsNullOrWhiteSpace(t)
            ? t.Trim().ToLowerInvariant()
            : "column";
        if (chartType is not ("bar" or "column" or "line" or "pie")) chartType = "column";

        var title = node.RawAttributes is not null && node.RawAttributes.TryGetValue("title", out var ttl) && !string.IsNullOrWhiteSpace(ttl)
            ? ttl.Trim()
            : null;

        var lines = node.MarkdownText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var bodyLines = lines.Length >= 3 ? lines[1..^1] : lines;
        var rows = new List<string[]>();

        foreach (var raw in bodyLines)
        {
            var trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("```", StringComparison.Ordinal)) continue;
            if (trimmed.StartsWith('|'))
            {
                var cells = trimmed.Trim('|').Split('|').Select(static c => c.Trim()).ToArray();
                if (cells.Length >= 2 && cells.All(static c => c.Length > 0 && c.All(static ch => ch is '-' or ':' or ' ')))
                    continue; // Markdown table separator row
                if (cells.Length >= 2) rows.Add(cells);
            }
            else if (trimmed.Contains(','))
            {
                var cells = SplitCsvRow(trimmed);
                if (cells.Length >= 2) rows.Add(cells);
            }
        }

        if (rows.Count < 2) return null;

        var header = rows[0];
        var seriesCount = header.Length - 1;
        var categories = new List<string>(rows.Count - 1);
        var seriesValues = Enumerable.Range(0, seriesCount).Select(_ => new List<double>()).ToArray();

        for (var r = 1; r < rows.Count; r++)
        {
            var row = rows[r];
            categories.Add(row[0]);
            for (var s = 0; s < seriesCount; s++)
            {
                var rawVal = s + 1 < row.Length ? row[s + 1].Trim().TrimEnd('%').Replace("$", "", StringComparison.Ordinal).Replace(",", "", StringComparison.Ordinal) : "0";
                var parsed = double.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) && double.IsFinite(num) ? num : 0.0;
                seriesValues[s].Add(parsed);
            }
        }

        var series = new List<SlidesChartSeries>(seriesCount);
        for (var s = 0; s < seriesCount; s++)
        {
            series.Add(new SlidesChartSeries(header[s + 1], seriesValues[s]));
        }

        return new SlidesChartData(chartType, title, categories, series);
    }

    /// <summary>Renders a parsed chart node as an accessible inline SVG using <c>--ds-chart-*</c> tokens.</summary>
    public static string RenderSvgHtml(SlideNodeAst node)
    {
        var data = TryParse(node);
        if (data is null || data.Categories.Count == 0 || data.Series.Count == 0)
        {
            return $"<div class=\"slide-chart\" data-alta-id=\"{Enc(node.NodeId)}\" data-chart=\"true\"><p>Empty chart data.</p></div>\n";
        }

        const double width = 820;
        const double height = 440;
        var sb = new StringBuilder();
        sb.Append("<div class=\"slide-chart\" data-alta-id=\"").Append(Enc(node.NodeId))
          .Append("\" data-chart=\"true\" data-chart-type=\"").Append(Enc(data.ChartType)).Append("\">\n");
        sb.Append("<svg viewBox=\"0 0 820 440\" width=\"820\" height=\"440\" role=\"img\" aria-label=\"")
          .Append(Enc(data.Title ?? "Data chart")).Append("\" xmlns=\"http://www.w3.org/2000/svg\">\n");

        if (!string.IsNullOrWhiteSpace(data.Title))
        {
            sb.Append("  <text x=\"410\" y=\"32\" text-anchor=\"middle\" fill=\"currentColor\" font-size=\"22\" font-weight=\"600\">")
              .Append(Enc(data.Title)).Append("</text>\n");
        }

        if (data.ChartType == "pie")
        {
            RenderPieSvg(sb, data);
        }
        else if (data.ChartType == "line")
        {
            RenderLineSvg(sb, data, width, height);
        }
        else
        {
            RenderColumnSvg(sb, data, width, height);
        }

        // Legend at bottom
        var lx = 80.0;
        var ly = height - 14;
        for (var s = 0; s < data.Series.Count; s++)
        {
            var col = ChartColors[s % ChartColors.Length];
            sb.Append($"  <rect x=\"{F(lx)}\" y=\"{F(ly - 11)}\" width=\"12\" height=\"12\" rx=\"3\" fill=\"{col}\" />\n");
            sb.Append($"  <text x=\"{F(lx + 18)}\" y=\"{F(ly)}\" fill=\"currentColor\" font-size=\"14\" opacity=\"0.85\">{Enc(data.Series[s].Name)}</text>\n");
            lx += Math.Max(90, data.Series[s].Name.Length * 9 + 36);
        }

        sb.Append("</svg>\n</div>\n");
        return sb.ToString();
    }

    private static void RenderColumnSvg(StringBuilder sb, SlidesChartData data, double width, double height)
    {
        const double padL = 72, padR = 32, padT = 56, padB = 76;
        var plotW = width - padL - padR;
        var plotH = height - padT - padB;
        var maxVal = Math.Max(1.0, data.Series.SelectMany(static s => s.Values).Select(Math.Abs).DefaultIfEmpty(1.0).Max() * 1.15);

        for (var g = 0; g <= 4; g++)
        {
            var y = padT + plotH * g / 4.0;
            var tick = maxVal * (4 - g) / 4.0;
            sb.Append($"  <line x1=\"{F(padL)}\" y1=\"{F(y)}\" x2=\"{F(width - padR)}\" y2=\"{F(y)}\" stroke=\"currentColor\" stroke-opacity=\"0.14\" />\n");
            sb.Append($"  <text x=\"{F(padL - 10)}\" y=\"{F(y + 4)}\" text-anchor=\"end\" fill=\"currentColor\" font-size=\"13\" opacity=\"0.7\">{F(tick)}</text>\n");
        }

        var groupW = plotW / data.Categories.Count;
        var barW = Math.Max(10, Math.Min(52, (groupW * 0.72) / data.Series.Count));
        for (var c = 0; c < data.Categories.Count; c++)
        {
            var gx = padL + c * groupW + (groupW - barW * data.Series.Count) / 2.0;
            for (var s = 0; s < data.Series.Count; s++)
            {
                var v = Math.Max(0, data.Series[s].Values[c]);
                var bh = (v / maxVal) * plotH;
                var bx = gx + s * barW;
                var by = padT + plotH - bh;
                var col = ChartColors[s % ChartColors.Length];
                sb.Append($"  <rect x=\"{F(bx + 2)}\" y=\"{F(by)}\" width=\"{F(Math.Max(4, barW - 4))}\" height=\"{F(bh)}\" rx=\"5\" fill=\"{col}\" />\n");
            }
            sb.Append($"  <text x=\"{F(padL + c * groupW + groupW / 2.0)}\" y=\"{F(padT + plotH + 24)}\" text-anchor=\"middle\" fill=\"currentColor\" font-size=\"14\">{Enc(data.Categories[c])}</text>\n");
        }
    }

    private static void RenderLineSvg(StringBuilder sb, SlidesChartData data, double width, double height)
    {
        const double padL = 72, padR = 32, padT = 56, padB = 76;
        var plotW = width - padL - padR;
        var plotH = height - padT - padB;
        var maxVal = Math.Max(1.0, data.Series.SelectMany(static s => s.Values).Select(Math.Abs).DefaultIfEmpty(1.0).Max() * 1.15);

        for (var g = 0; g <= 4; g++)
        {
            var y = padT + plotH * g / 4.0;
            var tick = maxVal * (4 - g) / 4.0;
            sb.Append($"  <line x1=\"{F(padL)}\" y1=\"{F(y)}\" x2=\"{F(width - padR)}\" y2=\"{F(y)}\" stroke=\"currentColor\" stroke-opacity=\"0.14\" />\n");
            sb.Append($"  <text x=\"{F(padL - 10)}\" y=\"{F(y + 4)}\" text-anchor=\"end\" fill=\"currentColor\" font-size=\"13\" opacity=\"0.7\">{F(tick)}</text>\n");
        }

        var stepX = data.Categories.Count > 1 ? plotW / (data.Categories.Count - 1) : 0;
        for (var s = 0; s < data.Series.Count; s++)
        {
            var col = ChartColors[s % ChartColors.Length];
            var pts = new StringBuilder();
            for (var c = 0; c < data.Categories.Count; c++)
            {
                var x = padL + (data.Categories.Count > 1 ? c * stepX : plotW / 2.0);
                var y = padT + plotH - (Math.Max(0, data.Series[s].Values[c]) / maxVal) * plotH;
                if (c > 0) pts.Append(' ');
                pts.Append(F(x)).Append(',').Append(F(y));
            }
            sb.Append($"  <polyline fill=\"none\" stroke=\"{col}\" stroke-width=\"3.5\" stroke-linecap=\"round\" stroke-linejoin=\"round\" points=\"{pts}\" />\n");
            for (var c = 0; c < data.Categories.Count; c++)
            {
                var x = padL + (data.Categories.Count > 1 ? c * stepX : plotW / 2.0);
                var y = padT + plotH - (Math.Max(0, data.Series[s].Values[c]) / maxVal) * plotH;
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
        var angle = -Math.PI / 2.0;
        for (var i = 0; i < data.Categories.Count; i++)
        {
            var v = Math.Max(0, values[i]);
            var sweep = (v / sum) * Math.PI * 2.0;
            var x1 = cx + r * Math.Cos(angle);
            var y1 = cy + r * Math.Sin(angle);
            var x2 = cx + r * Math.Cos(angle + sweep);
            var y2 = cy + r * Math.Sin(angle + sweep);
            var largeArc = sweep > Math.PI ? 1 : 0;
            var col = ChartColors[i % ChartColors.Length];
            sb.Append($"  <path d=\"M {F(cx)} {F(cy)} L {F(x1)} {F(y1)} A {F(r)} {F(r)} 0 {largeArc} 1 {F(x2)} {F(y2)} Z\" fill=\"{col}\" />\n");
            sb.Append($"  <rect x=\"520\" y=\"{F(96 + i * 30)}\" width=\"14\" height=\"14\" rx=\"3\" fill=\"{col}\" />\n");
            sb.Append($"  <text x=\"544\" y=\"{F(108 + i * 30)}\" fill=\"currentColor\" font-size=\"15\">{Enc(data.Categories[i])} ({F(v)})</text>\n");
            angle += sweep;
        }
    }

    private static string[] SplitCsvRow(string line)
    {
        var list = new List<string>();
        var cur = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"') { inQuotes = !inQuotes; continue; }
            if (ch == ',' && !inQuotes) { list.Add(cur.ToString().Trim()); cur.Clear(); continue; }
            cur.Append(ch);
        }
        list.Add(cur.ToString().Trim());
        return [.. list];
    }

    private static string F(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    private static string Enc(string s) => WebUtility.HtmlEncode(s);
}
