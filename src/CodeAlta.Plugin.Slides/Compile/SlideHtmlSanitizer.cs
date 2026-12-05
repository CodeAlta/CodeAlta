using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>
/// Strict AngleSharp-backed HTML, SVG, and CSS sanitizer for compiled slide output. Strips scripts, styles, event
/// handlers, <c>foreignObject</c>, iframes, unsafe <c>srcset</c> URLs, CSS <c>&lt;/style&gt;</c> breakouts, external
/// URLs, and unsafe protocols while preserving safe inline SVG and markup.
/// </summary>
public static partial class SlideHtmlSanitizer
{
    private static readonly HtmlParser Parser = new();

    private static readonly System.Collections.Frozen.FrozenSet<string> BlockedTags = System.Collections.Frozen.FrozenSet.ToFrozenSet(
    [
        "script", "style", "iframe", "frame", "frameset", "object", "embed", "applet", "base", "meta", "link", "form", "input", "button", "textarea", "select", "foreignobject",
    ], StringComparer.OrdinalIgnoreCase);

    private static readonly System.Collections.Frozen.FrozenSet<string> UrlAttributes = System.Collections.Frozen.FrozenSet.ToFrozenSet(
    [
        "href", "xlink:href", "src", "poster", "action", "formaction", "data",
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>Sanitizes an HTML or inline SVG fragment, returning safe serialized markup.</summary>
    public static string SanitizeFragment(string rawHtml, bool allowExternalLinks = true)
    {
        if (string.IsNullOrWhiteSpace(rawHtml)) return string.Empty;

        var doc = Parser.ParseDocument($"<!doctype html><html><body>{rawHtml}</body></html>");
        var body = doc.Body;
        if (body is null) return string.Empty;

        SanitizeChildren(body, allowExternalLinks);
        return body.InnerHtml;
    }

    /// <summary>
    /// Sanitizes CSS intended for an inline <c>&lt;style&gt;</c> element: neutralizes <c>&lt;/style</c> breakouts,
    /// strips <c>@import</c>, and neutralizes external/unsafe <c>url(...)</c> references.
    /// </summary>
    public static string SanitizeStyleTagContent(string? rawCss)
    {
        if (string.IsNullOrWhiteSpace(rawCss)) return string.Empty;

        // Neutralize any `<` inside inline <style> (valid CSS outside strings never uses `<`; `\3c ` is valid CSS in strings),
        // making </style> breakouts and literal HTML tags inside <style> impossible.
        var css = rawCss.Replace("<", "\\3c ", StringComparison.Ordinal);
        // Strip @import rules so author CSS cannot fetch remote or disallowed resources.
        css = CssImportRuleRegex().Replace(css, "/* blocked-import */");
        // Neutralize remote or unsafe url(...) references inside CSS.
        css = CssUrlCallRegex().Replace(css, m =>
        {
            var rawUrl = m.Groups["url"].Value.Trim();
            if (rawUrl.Length == 0 || rawUrl.StartsWith('#')) return m.Value;
            var lower = rawUrl.ToLowerInvariant();
            if (lower.StartsWith("http://", StringComparison.Ordinal)
                || lower.StartsWith("https://", StringComparison.Ordinal)
                || lower.StartsWith("//", StringComparison.Ordinal)
                || lower.StartsWith("javascript:", StringComparison.Ordinal)
                || lower.StartsWith("file:", StringComparison.Ordinal)
                || lower.StartsWith("data:text/html", StringComparison.Ordinal))
            {
                return "url(\"about:blank\")";
            }

            return m.Value;
        });

        return css;
    }

    private static void SanitizeChildren(INode parent, bool allowExternalLinks)
    {
        var children = parent.ChildNodes.ToArray();
        foreach (var child in children)
        {
            if (child is IElement el)
            {
                if (BlockedTags.Contains(el.LocalName))
                {
                    el.Remove();
                    continue;
                }

                var attrs = el.Attributes.ToArray();
                foreach (var attr in attrs)
                {
                    var name = attr.Name;
                    if (name.StartsWith("on", StringComparison.OrdinalIgnoreCase))
                    {
                        el.RemoveAttribute(name);
                        continue;
                    }

                    if (string.Equals(name, "style", StringComparison.OrdinalIgnoreCase))
                    {
                        if (ContainsUnsafeCssUrl(attr.Value))
                            el.RemoveAttribute(name);
                        continue;
                    }

                    if (string.Equals(name, "srcset", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!IsSafeSrcSet(el.LocalName, attr.Value))
                            el.RemoveAttribute(name);
                        continue;
                    }

                    if (UrlAttributes.Contains(name))
                    {
                        if (!IsSafeUrl(el.LocalName, name, attr.Value, allowExternalLinks))
                            el.RemoveAttribute(name);
                    }
                }

                SanitizeChildren(el, allowExternalLinks);
            }
        }
    }

    private static bool IsSafeSrcSet(string tagName, string rawSrcSet)
    {
        if (string.IsNullOrWhiteSpace(rawSrcSet)) return true;
        foreach (var candidate in rawSrcSet.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var urlPart = candidate.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrEmpty(urlPart) || !IsSafeUrl(tagName, "src", urlPart, allowExternalLinks: false))
                return false;
        }

        return true;
    }

    private static bool IsSafeUrl(string tagName, string attrName, string rawValue, bool allowExternalLinks)
    {
        var val = rawValue.Trim();
        if (val.Length == 0) return true;
        if (val.StartsWith('#')) return true;

        var lower = val.ToLowerInvariant();
        if (lower.StartsWith("javascript:", StringComparison.Ordinal)
            || lower.StartsWith("vbscript:", StringComparison.Ordinal)
            || lower.StartsWith("file:", StringComparison.Ordinal))
            return false;

        // SVG <use href="..."> must reference local fragment IDs only (never external files/URLs).
        if (string.Equals(tagName, "use", StringComparison.OrdinalIgnoreCase))
            return val.StartsWith('#');

        // Hyperlinks (<a href>) may point to https/http/mailto when explicitly allowed.
        if (string.Equals(tagName, "a", StringComparison.OrdinalIgnoreCase) && string.Equals(attrName, "href", StringComparison.OrdinalIgnoreCase))
        {
            return allowExternalLinks && (lower.StartsWith("https://", StringComparison.Ordinal)
                || lower.StartsWith("http://", StringComparison.Ordinal)
                || lower.StartsWith("mailto:", StringComparison.Ordinal));
        }

        // Media sources (img/video/source) must be relative local paths (no protocol, no //, no ..).
        if (lower.StartsWith("http://", StringComparison.Ordinal)
            || lower.StartsWith("https://", StringComparison.Ordinal)
            || lower.StartsWith("//", StringComparison.Ordinal)
            || lower.StartsWith("data:text/html", StringComparison.Ordinal)
            || lower.StartsWith("data:application/", StringComparison.Ordinal))
            return false;

        if (lower.StartsWith("data:image/png;base64,", StringComparison.Ordinal)
            || lower.StartsWith("data:image/jpeg;base64,", StringComparison.Ordinal)
            || lower.StartsWith("data:image/webp;base64,", StringComparison.Ordinal)
            || lower.StartsWith("data:image/gif;base64,", StringComparison.Ordinal))
            return true;

        return !val.Contains("..", StringComparison.Ordinal) && !val.Contains(':', StringComparison.Ordinal);
    }

    private static bool ContainsUnsafeCssUrl(string styleValue)
        => styleValue.Contains("url(", StringComparison.OrdinalIgnoreCase)
           || styleValue.Contains("expression(", StringComparison.OrdinalIgnoreCase)
           || styleValue.Contains("@import", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"<\s*/\s*style\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex StyleCloseBreakoutRegex();

    [GeneratedRegex(@"@import\b[^;]*;?", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex CssImportRuleRegex();

    [GeneratedRegex(@"url\(\s*(['""]?)(?<url>[^)'""]+)\1\s*\)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex CssUrlCallRegex();
}
