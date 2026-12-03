using System.Text;
using System.Text.RegularExpressions;
using CodeAlta.Core.IO;

namespace CodeAlta.Artifacts;

/// <summary>
/// Type-agnostic static HTML/CSS portability checks for artifact files: flags external resource URLs blocked by
/// the offline artifact CSP and broken local relative asset references.
/// </summary>
internal static partial class ArtifactWebCheck
{
    private const int MaximumFilesToScan = 64;
    private const int MaximumFileBytes = 1024 * 1024;
    private const int MaximumWebWarnings = 32;

    private static readonly string[] IgnoredPrefixes = ["inputs/", "vendor/", "review/", "plugin/"];

    public static void Run(string root, ArtifactManifest manifest, IReadOnlySet<string> paths, List<ArtifactProblem> problems)
    {
        var allowedOrigins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (manifest.Capabilities?.Network is { } origins)
        {
            foreach (var origin in origins)
            {
                if (TryGetOrigin(origin, out var normalized)) allowedOrigins.Add(normalized);
            }
        }

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(manifest.Entry)
            && IsHtmlPath(manifest.Entry)
            && paths.Contains(manifest.Entry))
        {
            candidates.Add(manifest.Entry);
        }

        foreach (var path in paths.Order(StringComparer.Ordinal))
        {
            if (candidates.Count >= MaximumFilesToScan) break;
            if (candidates.Contains(path, StringComparer.Ordinal)) continue;
            if (IsIgnoredPath(path)) continue;
            if (IsHtmlPath(path) || path.EndsWith(".css", StringComparison.OrdinalIgnoreCase))
                candidates.Add(path);
        }

        var emitted = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relPath in candidates)
        {
            if (emitted >= MaximumWebWarnings) break;
            var full = Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar));
            var info = new FileInfo(full);
            if (!info.Exists || info.Length > MaximumFileBytes || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;

            var bytes = SafeFile.ReadAllBytes(full);
            if (bytes is null || bytes.Length == 0) continue;

            var text = Encoding.UTF8.GetString(bytes);
            if (IsHtmlPath(relPath))
            {
                ScanHtml(relPath, text, paths, allowedOrigins, seen, problems, ref emitted);
            }
            else
            {
                ScanCss(relPath, text, paths, allowedOrigins, seen, problems, ref emitted);
            }
        }
    }

    private static void ScanHtml(
        string relPath,
        string html,
        IReadOnlySet<string> paths,
        HashSet<string> allowedOrigins,
        HashSet<string> seen,
        List<ArtifactProblem> problems,
        ref int emitted)
    {
        // Tokenize HTML raw-text elements (comments, <script>, <style>) in a single sequential pass so a JavaScript
        // string literal containing `<style>` or `<img src=...>` is never misparsed as markup or CSS.
        var pos = 0;
        var len = html.Length;
        while (pos < len && emitted < MaximumWebWarnings)
        {
            var lt = html.IndexOf('<', pos);
            if (lt < 0) break;

            // HTML comment <!-- ... -->
            if (StartsWithOrdinal(html, lt, "<!--"))
            {
                var endComment = html.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                pos = endComment >= 0 ? endComment + 3 : len;
                continue;
            }

            // Skip closing tags, declarations (<!DOCTYPE ...>), and processing instructions (<?...?>)
            if (lt + 1 >= len || html[lt + 1] is '/' or '!' or '?')
            {
                var gt = html.IndexOf('>', lt + 1);
                pos = gt >= 0 ? gt + 1 : len;
                continue;
            }

            // Read tag name
            var nameStart = lt + 1;
            var nameEnd = nameStart;
            while (nameEnd < len && IsTagNameChar(html[nameEnd])) nameEnd++;
            if (nameEnd == nameStart)
            {
                pos = lt + 1;
                continue;
            }

            var tagName = html[nameStart..nameEnd];
            var tagClose = FindTagEnd(html, nameEnd);
            if (tagClose < 0) break;
            var attrs = html[nameEnd..tagClose];
            pos = tagClose + 1;

            if (string.Equals(tagName, "script", StringComparison.OrdinalIgnoreCase))
            {
                var src = ExtractAttribute(attrs, "src");
                if (!string.IsNullOrWhiteSpace(src))
                    CheckUrl(relPath, src.Trim(), paths, allowedOrigins, seen, problems, ref emitted);

                // Skip raw-text body until </script>
                var closeIdx = FindClosingRawTextTag(html, pos, "script");
                pos = closeIdx >= 0 ? closeIdx : len;
                continue;
            }

            if (string.Equals(tagName, "style", StringComparison.OrdinalIgnoreCase))
            {
                var endTagStart = FindClosingRawTextTagStart(html, pos, "style");
                var cssBody = endTagStart >= 0 ? html[pos..endTagStart] : html[pos..];
                ScanCss(relPath, cssBody, paths, allowedOrigins, seen, problems, ref emitted);
                if (endTagStart < 0) break;
                var gt = html.IndexOf('>', endTagStart);
                pos = gt >= 0 ? gt + 1 : len;
                continue;
            }

            if (string.Equals(tagName, "link", StringComparison.OrdinalIgnoreCase))
            {
                var rel = ExtractAttribute(attrs, "rel");
                if (rel is null || IsResourceLinkRel(rel))
                {
                    var href = ExtractAttribute(attrs, "href");
                    if (!string.IsNullOrWhiteSpace(href))
                        CheckUrl(relPath, href.Trim(), paths, allowedOrigins, seen, problems, ref emitted);
                }

                continue;
            }

            if (IsSrcResourceTag(tagName))
            {
                var src = ExtractAttribute(attrs, "src");
                if (!string.IsNullOrWhiteSpace(src))
                    CheckUrl(relPath, src.Trim(), paths, allowedOrigins, seen, problems, ref emitted);
            }
        }
    }

    private static void ScanCss(
        string relPath,
        string css,
        IReadOnlySet<string> paths,
        HashSet<string> allowedOrigins,
        HashSet<string> seen,
        List<ArtifactProblem> problems,
        ref int emitted)
    {
        var withoutComments = CssCommentRegex().Replace(css, string.Empty);

        // 1. @import "..." / @import '...' / @import url(...)
        foreach (Match match in CssImportRegex().Matches(withoutComments))
        {
            if (emitted >= MaximumWebWarnings) return;
            var url = FirstMatchedGroup(match, 1, 5).Trim();
            if (url.Length > 0)
                CheckUrl(relPath, url, paths, allowedOrigins, seen, problems, ref emitted);
        }

        // 2. General CSS url(...) references (e.g. @font-face src, background-image, cursor, mask-image).
        foreach (Match match in CssUrlRegex().Matches(withoutComments))
        {
            if (emitted >= MaximumWebWarnings) return;
            var url = FirstMatchedGroup(match, 1, 3).Trim();
            if (url.Length > 0)
                CheckUrl(relPath, url, paths, allowedOrigins, seen, problems, ref emitted);
        }
    }

    private static void CheckUrl(
        string sourceFile,
        string rawUrl,
        IReadOnlySet<string> paths,
        HashSet<string> allowedOrigins,
        HashSet<string> seen,
        List<ArtifactProblem> problems,
        ref int emitted)
    {
        if (rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || rawUrl.StartsWith("//", StringComparison.Ordinal))
        {
            var normalizedForUri = rawUrl.StartsWith("//", StringComparison.Ordinal) ? "https:" + rawUrl : rawUrl;
            if (TryGetOrigin(normalizedForUri, out var origin) && allowedOrigins.Contains(origin)) return;
            var key = $"ext|{sourceFile}|{rawUrl}";
            if (!seen.Add(key)) return;
            emitted++;
            problems.Add(new(
                "web.externalResource",
                $"File `{sourceFile}` loads external resource `{rawUrl}`, which is blocked by the offline artifact CSP.",
                sourceFile,
                ArtifactProblemSeverity.Warning,
                "Bundle the asset locally inside the artifact folder (or use a built-in library via `capabilities.libraries`)."));
            return;
        }

        // Skip non-file schemes (data:, blob:, mailto:, etc.), root-absolute virtual paths, fragments, and template placeholders.
        if (rawUrl.StartsWith('#')
            || rawUrl.StartsWith('/')
            || rawUrl.Contains(':')
            || rawUrl.Contains('{')
            || rawUrl.Contains('}')
            || rawUrl.Contains('$')
            || rawUrl.Any(char.IsWhiteSpace))
        {
            return;
        }

        var trimmed = rawUrl;
        var cut = trimmed.IndexOfAny(['?', '#']);
        if (cut >= 0) trimmed = trimmed[..cut];
        if (string.IsNullOrWhiteSpace(trimmed)) return;
        try { trimmed = Uri.UnescapeDataString(trimmed); } catch { /* keep raw if malformed escape */ }

        if (!TryResolveRelative(sourceFile, trimmed, out var resolved))
        {
            var key = $"escape|{sourceFile}|{rawUrl}";
            if (!seen.Add(key)) return;
            emitted++;
            problems.Add(new(
                "web.missingAsset",
                $"File `{sourceFile}` references `{rawUrl}`, which points outside the artifact folder.",
                sourceFile,
                ArtifactProblemSeverity.Warning,
                "Keep all referenced files inside the artifact folder using relative paths."));
            return;
        }

        // Built-in host-served libraries (`_codealta/lib/...`) are virtual paths resolved by the artifact host.
        if (resolved.StartsWith("_codealta/", StringComparison.OrdinalIgnoreCase)) return;

        if (!paths.Contains(resolved))
        {
            var key = $"missing|{sourceFile}|{resolved}";
            if (!seen.Add(key)) return;
            emitted++;
            problems.Add(new(
                "web.missingAsset",
                $"File `{sourceFile}` references missing local asset `{resolved}`.",
                sourceFile,
                ArtifactProblemSeverity.Warning,
                $"Create `{resolved}` inside the artifact folder or fix the reference in `{sourceFile}`."));
        }
    }

    private static bool StartsWithOrdinal(string text, int index, string prefix)
        => index + prefix.Length <= text.Length && text.AsSpan(index, prefix.Length).Equals(prefix.AsSpan(), StringComparison.Ordinal);

    private static bool IsTagNameChar(char c)
        => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c is '-' or '_';

    private static int FindTagEnd(string html, int start)
    {
        char quote = '\0';
        for (var i = start; i < html.Length; i++)
        {
            var c = html[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }

            if (c is '"' or '\'') quote = c;
            else if (c == '>') return i;
        }

        return -1;
    }

    private static int FindClosingRawTextTagStart(string html, int start, string tagName)
    {
        var needle = "</" + tagName;
        var pos = start;
        while (pos < html.Length)
        {
            var idx = html.IndexOf(needle, pos, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return -1;
            var after = idx + needle.Length;
            if (after >= html.Length || html[after] is '>' or ' ' or '\t' or '\r' or '\n' or '/')
                return idx;
            pos = after;
        }

        return -1;
    }

    private static int FindClosingRawTextTag(string html, int start, string tagName)
    {
        var closeStart = FindClosingRawTextTagStart(html, start, tagName);
        if (closeStart < 0) return -1;
        var gt = html.IndexOf('>', closeStart);
        return gt >= 0 ? gt + 1 : -1;
    }

    private static bool IsSrcResourceTag(string tagName)
        => tagName.Equals("img", StringComparison.OrdinalIgnoreCase)
           || tagName.Equals("source", StringComparison.OrdinalIgnoreCase)
           || tagName.Equals("iframe", StringComparison.OrdinalIgnoreCase)
           || tagName.Equals("embed", StringComparison.OrdinalIgnoreCase)
           || tagName.Equals("audio", StringComparison.OrdinalIgnoreCase)
           || tagName.Equals("video", StringComparison.OrdinalIgnoreCase);

    private static string FirstMatchedGroup(Match match, int first, int last)
    {
        for (var i = first; i <= last; i++)
        {
            if (match.Groups[i].Success) return match.Groups[i].Value;
        }

        return string.Empty;
    }

    private static bool TryResolveRelative(string sourceFile, string relativeUrl, out string resolved)
    {
        var segments = new List<string>();
        var slash = sourceFile.LastIndexOf('/');
        if (slash > 0)
        {
            foreach (var seg in sourceFile[..slash].Split('/', StringSplitOptions.RemoveEmptyEntries))
                segments.Add(seg);
        }

        foreach (var rawSeg in relativeUrl.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawSeg == ".") continue;
            if (rawSeg == "..")
            {
                if (segments.Count == 0)
                {
                    resolved = string.Empty;
                    return false;
                }
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(rawSeg);
        }

        resolved = string.Join('/', segments);
        return resolved.Length > 0;
    }

    private static bool TryGetOrigin(string url, out string origin)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) || uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            origin = uri.IsDefaultPort ? $"{uri.Scheme.ToLowerInvariant()}://{uri.Host.ToLowerInvariant()}" : $"{uri.Scheme.ToLowerInvariant()}://{uri.Host.ToLowerInvariant()}:{uri.Port}";
            return true;
        }
        origin = string.Empty;
        return false;
    }

    private static bool IsHtmlPath(string path)
        => path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);

    private static bool IsIgnoredPath(string path)
    {
        foreach (var prefix in IgnoredPrefixes)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool IsResourceLinkRel(string rel)
    {
        foreach (var token in rel.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Equals("stylesheet", StringComparison.OrdinalIgnoreCase)
                || token.Equals("preload", StringComparison.OrdinalIgnoreCase)
                || token.Equals("modulepreload", StringComparison.OrdinalIgnoreCase)
                || token.Equals("icon", StringComparison.OrdinalIgnoreCase)
                || token.Equals("manifest", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string? ExtractAttribute(string attrs, string name)
    {
        foreach (Match match in AttributeRegex().Matches(attrs))
        {
            if (!string.Equals(match.Groups[1].Value, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (match.Groups[2].Success) return match.Groups[2].Value;
            if (match.Groups[3].Success) return match.Groups[3].Value;
            if (match.Groups[4].Success) return match.Groups[4].Value;
        }
        return null;
    }

    [GeneratedRegex(@"/\*[\s\S]*?\*/", RegexOptions.CultureInvariant)]
    private static partial Regex CssCommentRegex();

    [GeneratedRegex(@"([a-zA-Z_:][a-zA-Z0-9_.:-]*)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'=<>`]+))", RegexOptions.CultureInvariant)]
    private static partial Regex AttributeRegex();

    [GeneratedRegex(@"@import\s+(?:url\(\s*(?:""([^""]+)""|'([^']+)'|([^)\s""']+))\s*\)|""([^""]+)""|'([^']+)')", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssImportRegex();

    [GeneratedRegex(@"\burl\(\s*(?:""([^""]*)""|'([^']*)'|([^)\s""']+))\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssUrlRegex();
}
