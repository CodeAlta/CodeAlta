using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>Flags describing which optional rich-content runtimes a compiled slide or deck uses.</summary>
public readonly record struct SlidesRichFeatures(bool HasMath, bool HasMermaid, bool HasCode)
{
    /// <summary>Gets whether any rich-content runtime is required.</summary>
    public bool Any => HasMath || HasMermaid || HasCode;

    /// <summary>Combines two feature flags sets.</summary>
    public SlidesRichFeatures Merge(SlidesRichFeatures other)
        => new(HasMath || other.HasMath, HasMermaid || other.HasMermaid, HasCode || other.HasCode);
}

/// <summary>
/// Compile-time support for LaTeX equations (KaTeX + mhchem), Mermaid diagrams (Pele), and syntax-highlighted code
/// blocks (highlight.js) inside Slides decks.
/// </summary>
public static partial class SlidesRichContent
{
    /// <summary>A single currency-safe math expression extracted before Markdig runs.</summary>
    public readonly record struct MathPlaceholder(string Token, string Formula, bool IsDisplay);

    /// <summary>
    /// Extracts currency-safe inline (<c>$...$</c>) and display (<c>$$...$$</c>) LaTeX expressions from Markdown before
    /// Markdig renders so underscores, backslashes, and matrix rows are never mangled, while normal currency prose
    /// (such as <c>$12M to $18M</c>) remains literal text.
    /// </summary>
    public static string ProtectMathInMarkdown(string markdown, out List<MathPlaceholder> placeholders)
    {
        placeholders = [];
        if (string.IsNullOrEmpty(markdown) || !markdown.Contains('$', StringComparison.Ordinal))
            return markdown;

        var sb = new StringBuilder(markdown.Length);
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        var len = markdown.Length;
        var i = 0;
        var atLineStart = true;

        while (i < len)
        {
            // Skip fenced code blocks (``` or ~~~) verbatim.
            if (atLineStart)
            {
                var ws = i;
                while (ws < len && markdown[ws] == ' ') ws++;
                if (ws + 2 < len && (markdown[ws] == '`' || markdown[ws] == '~') && markdown[ws + 1] == markdown[ws] && markdown[ws + 2] == markdown[ws])
                {
                    var fenceChar = markdown[ws];
                    var fenceLen = 0;
                    while (ws + fenceLen < len && markdown[ws + fenceLen] == fenceChar) fenceLen++;
                    var lineEnd = markdown.IndexOf('\n', ws + fenceLen);
                    if (lineEnd < 0)
                    {
                        sb.Append(markdown, i, len - i);
                        break;
                    }
                    sb.Append(markdown, i, lineEnd - i + 1);
                    i = lineEnd + 1;
                    while (i < len)
                    {
                        var nextEnd = markdown.IndexOf('\n', i);
                        var segEnd = nextEnd < 0 ? len : nextEnd + 1;
                        var lineSpan = markdown.AsSpan(i, (nextEnd < 0 ? len : nextEnd) - i).Trim();
                        sb.Append(markdown, i, segEnd - i);
                        i = segEnd;
                        if (lineSpan.Length >= fenceLen && IsAllChar(lineSpan, fenceChar))
                            break;
                    }
                    atLineStart = true;
                    continue;
                }
            }

            // Skip inline code spans (`...`).
            if (markdown[i] == '`')
            {
                var tickCount = 0;
                while (i + tickCount < len && markdown[i + tickCount] == '`') tickCount++;
                var closeIdx = FindClosingTicks(markdown, i + tickCount, tickCount);
                if (closeIdx >= 0)
                {
                    var spanEnd = closeIdx + tickCount;
                    sb.Append(markdown, i, spanEnd - i);
                    atLineStart = markdown[spanEnd - 1] == '\n';
                    i = spanEnd;
                    continue;
                }
                sb.Append(markdown, i, tickCount);
                i += tickCount;
                atLineStart = false;
                continue;
            }

            // Escaped dollar (\$): keep as-is for Markdig.
            if (markdown[i] == '\\' && i + 1 < len && markdown[i + 1] == '$')
            {
                sb.Append("\\$");
                i += 2;
                atLineStart = false;
                continue;
            }

            if (markdown[i] == '$')
            {
                var isDisplay = i + 1 < len && markdown[i + 1] == '$';
                var markLen = isDisplay ? 2 : 1;
                var end = FindClosingDollar(markdown, i + markLen, isDisplay);
                if (end >= 0)
                {
                    var formula = markdown.Substring(i + markLen, end - (i + markLen));
                    var valid = !string.IsNullOrWhiteSpace(formula);
                    if (valid && !isDisplay)
                    {
                        // Guard against currency prose like "$12M to $18M":
                        // inline math cannot start/end with whitespace, span a newline, or be followed immediately by a digit.
                        var nextAfter = end + 1 < len ? markdown[end + 1] : '\0';
                        if (char.IsWhiteSpace(formula[0]) || char.IsWhiteSpace(formula[^1])
                            || formula.Contains('\n', StringComparison.Ordinal)
                            || (nextAfter >= '0' && nextAfter <= '9'))
                        {
                            valid = false;
                        }
                    }

                    if (valid)
                    {
                        var token = $"ALTAMATH{nonce}P{placeholders.Count.ToString(CultureInfo.InvariantCulture)}Z";
                        placeholders.Add(new MathPlaceholder(token, formula.Trim(), isDisplay));
                        sb.Append(token);
                        i = end + markLen;
                        atLineStart = false;
                        continue;
                    }
                }
            }

            var ch = markdown[i];
            sb.Append(ch);
            atLineStart = ch == '\n';
            i++;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Restores extracted LaTeX math placeholders and converts fenced <c>mermaid</c> and <c>math</c>/<c>latex</c>
    /// code blocks into rich slide elements ready for KaTeX and Pele rendering.
    /// </summary>
    public static string RestoreMathAndTransformRichBlocks(string sanitizedHtml, IReadOnlyList<MathPlaceholder> placeholders)
    {
        var html = sanitizedHtml;

        // 1. Transform fenced ```mermaid blocks into capture-ready SVG islands rendered by Pele.
        if (html.Contains("language-mermaid", StringComparison.OrdinalIgnoreCase))
        {
            html = MermaidCodeBlockRegex().Replace(html, static m =>
            {
                var encodedCode = m.Groups["code"].Value.Trim();
                return $"<div class=\"slide-mermaid\" data-layout-capture=\"island\"><pre class=\"slide-mermaid-source\">{encodedCode}</pre></div>";
            });
        }

        // 2. Transform fenced ```math / ```latex / ```tex blocks into KaTeX display blocks.
        if (html.Contains("language-math", StringComparison.OrdinalIgnoreCase)
            || html.Contains("language-latex", StringComparison.OrdinalIgnoreCase)
            || html.Contains("language-tex", StringComparison.OrdinalIgnoreCase))
        {
            html = MathCodeBlockRegex().Replace(html, static m =>
            {
                var encodedCode = m.Groups["code"].Value.Trim();
                return $"<div class=\"slide-math-display\" data-math-display=\"1\" data-layout-capture=\"island\">{encodedCode}</div>";
            });
        }

        // 3. Restore inline/display math placeholders strictly inside DOM text nodes (never HTML attributes or
        //    <code>/<pre>/<script>/<style> elements) so link titles and literal code spans remain untouched.
        if (placeholders.Count > 0)
        {
            html = RestoreMathInDomTextNodes(html, placeholders);
        }

        return html;
    }

    private static readonly HtmlParser MathHtmlParser = new();

    private static string RestoreMathInDomTextNodes(string html, IReadOnlyList<MathPlaceholder> placeholders)
    {
        var doc = MathHtmlParser.ParseDocument("<body>" + html + "</body>");
        var body = doc.Body;
        if (body is null) return html;

        var byToken = new Dictionary<string, MathPlaceholder>(placeholders.Count, StringComparer.Ordinal);
        foreach (var ph in placeholders) byToken[ph.Token] = ph;

        var textNodes = new List<IText>();
        CollectRestorableTextNodes(body, textNodes);

        foreach (var textNode in textNodes)
        {
            var value = textNode.Data;
            if (string.IsNullOrEmpty(value) || !value.Contains("ALTAMATH", StringComparison.Ordinal))
                continue;

            var matches = new List<(int Index, MathPlaceholder Placeholder)>();
            foreach (var ph in placeholders)
            {
                var pos = 0;
                while ((pos = value.IndexOf(ph.Token, pos, StringComparison.Ordinal)) >= 0)
                {
                    matches.Add((pos, ph));
                    pos += ph.Token.Length;
                }
            }
            if (matches.Count == 0) continue;
            matches.Sort(static (a, b) => a.Index.CompareTo(b.Index));

            // If this display placeholder is the sole content of a standalone <p>, unwrap the <p> to avoid invalid <p><div>.
            if (matches.Count == 1
                && matches[0].Placeholder.IsDisplay
                && textNode.ParentElement is { TagName: "P" } para
                && para.ChildNodes.Length == 1
                && string.Equals(value.Trim(), matches[0].Placeholder.Token, StringComparison.Ordinal))
            {
                var div = doc.CreateElement("div");
                div.ClassName = "slide-math-display";
                div.SetAttribute("data-math-display", "1");
                div.SetAttribute("data-layout-capture", "island");
                div.TextContent = matches[0].Placeholder.Formula;
                para.Parent?.ReplaceChild(div, para);
                continue;
            }

            var parent = textNode.Parent;
            if (parent is null) continue;
            var cursor = 0;
            foreach (var (idx, ph) in matches)
            {
                if (idx < cursor) continue;
                if (idx > cursor)
                    parent.InsertBefore(doc.CreateTextNode(value[cursor..idx]), textNode);

                var mathEl = doc.CreateElement(ph.IsDisplay ? "div" : "span");
                mathEl.ClassName = ph.IsDisplay ? "slide-math-display" : "slide-math-inline";
                mathEl.SetAttribute("data-math-display", ph.IsDisplay ? "1" : "0");
                if (ph.IsDisplay) mathEl.SetAttribute("data-layout-capture", "island");
                mathEl.TextContent = ph.Formula;
                parent.InsertBefore(mathEl, textNode);
                cursor = idx + ph.Token.Length;
            }
            if (cursor < value.Length)
                parent.InsertBefore(doc.CreateTextNode(value[cursor..]), textNode);
            parent.RemoveChild(textNode);
        }

        // Restore any placeholders that landed inside HTML attributes (e.g. Markdown link title="$x$") back to their
        // original `$...$` / `$$...$$` source so random placeholder tokens never leak into rendered attributes.
        foreach (var el in body.QuerySelectorAll("*"))
        {
            foreach (var attr in el.Attributes.ToArray())
            {
                if (!attr.Value.Contains("ALTAMATH", StringComparison.Ordinal)) continue;
                var restored = attr.Value;
                foreach (var ph in placeholders)
                {
                    var delim = ph.IsDisplay ? "$$" : "$";
                    restored = restored.Replace(ph.Token, delim + ph.Formula + delim, StringComparison.Ordinal);
                }
                el.SetAttribute(attr.Name, restored);
            }
        }

        return body.InnerHtml;
    }

    private static void CollectRestorableTextNodes(INode root, List<IText> results)
    {
        foreach (var child in root.ChildNodes)
        {
            if (child is IText text)
            {
                results.Add(text);
                continue;
            }
            if (child is IElement el)
            {
                var tag = el.TagName;
                if (tag is "CODE" or "PRE" or "SCRIPT" or "STYLE") continue;
                CollectRestorableTextNodes(el, results);
            }
        }
    }

    /// <summary>Inspects rendered slide/deck HTML to determine which vendor libraries are required.</summary>
    public static SlidesRichFeatures DetectFeatures(string html)
    {
        if (string.IsNullOrEmpty(html)) return default;
        var hasMath = html.Contains("slide-math-display", StringComparison.Ordinal)
                      || html.Contains("slide-math-inline", StringComparison.Ordinal);
        var hasMermaid = html.Contains("slide-mermaid-source", StringComparison.Ordinal);
        var hasCode = html.Contains("<code class=\"language-", StringComparison.OrdinalIgnoreCase);
        return new SlidesRichFeatures(hasMath, hasMermaid, hasCode);
    }

    /// <summary>Appends minimal <c>&lt;link&gt;</c> and <c>&lt;script&gt;</c> tags referencing host-served vendor libraries.</summary>
    public static void AppendHeadAssets(StringBuilder sb, SlidesRichFeatures features, string hostLibPrefix)
    {
        if (!features.Any) return;
        if (features.HasMath)
        {
            sb.Append("  <link rel=\"stylesheet\" href=\"").Append(hostLibPrefix).Append("katex@0/katex.min.css\" />\n");
            sb.Append("  <script src=\"").Append(hostLibPrefix).Append("katex@0/katex.min.js\"></script>\n");
            sb.Append("  <script src=\"").Append(hostLibPrefix).Append("katex@0/mhchem.min.js\"></script>\n");
        }
        if (features.HasCode)
        {
            sb.Append("  <script src=\"").Append(hostLibPrefix).Append("highlight.js@11/highlight.min.js\"></script>\n");
        }
        if (features.HasMermaid)
        {
            sb.Append("  <script src=\"").Append(hostLibPrefix).Append("pele@1/pele.min.js\"></script>\n");
        }
    }

    /// <summary>Builds the inline synchronous bootstrap script that renders KaTeX, Pele Mermaid SVGs, and highlight.js blocks.</summary>
    public static string BuildInlineRuntimeScript(SlidesRichFeatures features)
    {
        if (!features.Any) return string.Empty;
        var sb = new StringBuilder();
        sb.Append("<script>\n(() => {\n");
        if (features.HasCode)
        {
            sb.Append("""
              if (typeof hljs !== 'undefined' && typeof hljs.highlightElement === 'function') {
                for (const code of document.querySelectorAll('pre code[class*="language-"]')) {
                  try {
                    const cls = Array.from(code.classList).find(c => c.startsWith('language-'));
                    const lang = cls ? cls.slice('language-'.length).toLowerCase() : '';
                    if (lang && lang !== 'text' && lang !== 'plaintext' && lang !== 'plain') {
                      const pre = code.closest('pre');
                      if (pre && !pre.dataset.codeLang) pre.dataset.codeLang = lang;
                    }
                    hljs.highlightElement(code);
                  } catch { /* Keep plain code if language is unknown. */ }
                }
              }

            """);
        }
        if (features.HasMath)
        {
            sb.Append("""
              if (typeof katex !== 'undefined' && typeof katex.render === 'function') {
                for (const el of document.querySelectorAll('.slide-math-display, .slide-math-inline')) {
                  const src = el.textContent || '';
                  if (!src.trim()) continue;
                  try {
                    katex.render(src, el, { displayMode: el.dataset.mathDisplay === '1', throwOnError: false, strict: false });
                  } catch { /* Keep raw formula text on syntax errors. */ }
                }
              }

            """);
        }
        if (features.HasMermaid)
        {
            sb.Append("""
              if (typeof pele !== 'undefined' && typeof pele.render === 'function') {
                const parser = new DOMParser();
                for (const host of document.querySelectorAll('.slide-mermaid')) {
                  const srcEl = host.querySelector('.slide-mermaid-source');
                  if (!srcEl) continue;
                  const src = (srcEl.textContent || '').trim();
                  if (!src) continue;
                  try {
                    const rendered = pele.render(src, { links: false, images: false });
                    const svgText = typeof rendered === 'string'
                      ? rendered
                      : (rendered && typeof rendered.svg === 'string' ? rendered.svg : '');
                    if (svgText && svgText.trim().startsWith('<svg')) {
                      const parsed = parser.parseFromString(svgText, 'image/svg+xml');
                      const svg = parsed.documentElement;
                      if (svg && svg.tagName.toLowerCase() === 'svg' && !parsed.querySelector('parsererror')) {
                        for (const bad of Array.from(svg.querySelectorAll('script, foreignObject'))) bad.remove();
                        svg.classList.add('pele', 'slide-mermaid-svg');
                        if (!svg.getAttribute('viewBox')) {
                          const w = parseFloat(svg.getAttribute('width') || '0');
                          const h = parseFloat(svg.getAttribute('height') || '0');
                          if (w > 0 && h > 0) svg.setAttribute('viewBox', `0 0 ${w} ${h}`);
                        }
                        host.replaceChildren(document.importNode(svg, true));
                      }
                    }
                  } catch { /* Keep readable Mermaid source fallback on parse errors. */ }
                }
              }

            """);
        }
        sb.Append("})();\n</script>");
        return sb.ToString();
    }

    private static bool IsAllChar(ReadOnlySpan<char> span, char ch)
    {
        for (var i = 0; i < span.Length; i++)
            if (span[i] != ch) return false;
        return span.Length > 0;
    }

    private static int FindClosingTicks(string text, int start, int tickCount)
    {
        var i = start;
        while (i < text.Length)
        {
            if (text[i] == '`')
            {
                var run = 0;
                while (i + run < text.Length && text[i + run] == '`') run++;
                if (run == tickCount) return i;
                i += run;
                continue;
            }
            i++;
        }
        return -1;
    }

    private static int FindClosingDollar(string text, int start, bool isDisplay)
    {
        var i = start;
        while (i < text.Length)
        {
            if (!isDisplay)
            {
                // Inline math never crosses newlines or inline code spans.
                if (text[i] == '\n') return -1;
                if (text[i] == '`')
                {
                    var ticks = 0;
                    while (i + ticks < text.Length && text[i + ticks] == '`') ticks++;
                    var close = FindClosingTicks(text, i + ticks, ticks);
                    if (close < 0) return -1;
                    i = close + ticks;
                    continue;
                }
            }

            var matched = isDisplay
                ? (text[i] == '$' && i + 1 < text.Length && text[i + 1] == '$')
                : text[i] == '$';
            if (matched)
            {
                var backslashes = 0;
                for (var j = i - 1; j >= start && text[j] == '\\'; j--) backslashes++;
                if (backslashes % 2 == 0)
                    return i;
            }
            i++;
        }
        return -1;
    }

    [GeneratedRegex(@"<pre>\s*<code\s+class=""[^""]*\blanguage-mermaid\b[^""]*""[^>]*>(?<code>[\s\S]*?)</code>\s*</pre>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MermaidCodeBlockRegex();

    [GeneratedRegex(@"<pre>\s*<code\s+class=""[^""]*\blanguage-(?:math|latex|tex)\b[^""]*""[^>]*>(?<code>[\s\S]*?)</code>\s*</pre>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MathCodeBlockRegex();
}
