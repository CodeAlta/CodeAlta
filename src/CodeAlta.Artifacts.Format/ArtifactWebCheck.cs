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
            if (!info.Exists || info.Length > MaximumFileBytes) continue;
            var bytes = SafeFile.ReadAllBytes(full);
            if (bytes is null || bytes.Length == 0) continue;

            var text = Encoding.UTF8.GetString(bytes);
            if (IsHtmlPath(relPath))
            {
                ScanHtml(relPath, text, paths, allowedOrigins, seen, problems, ref emitted);
            }
            else
            {
                ScanCssImports(relPath, text, paths, allowedOrigins, seen, problems, ref emitted);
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
        // Strip comments first so commented-out examples do not produce warnings.
        var withoutComments = HtmlCommentRegex().Replace(html, string.Empty);

        // Scan <style> blocks for CSS @import URLs before stripping script bodies.
        foreach (Match styleMatch in StyleBlockRegex().Matches(withoutComments))
        {
            if (emitted >= MaximumWebWarnings) return;
            ScanCssImports(relPath, styleMatch.Groups[1].Value, paths, allowedOrigins, seen, problems, ref emitted);
        }

        // Preserve <script ...> opening tags (so <script src="..."> is checked) while stripping inline script bodies
        // so JavaScript template literals / HTML builders inside scripts never cause false positives.
        var sanitized = InlineScriptBodyRegex().Replace(withoutComments, "$1</script>");

        foreach (Match tagMatch in ResourceTagRegex().Matches(sanitized))
        {
            if (emitted >= MaximumWebWarnings) return;
            var tagName = tagMatch.Groups[1].Value;
            var attrs = tagMatch.Groups[2].Value;
            var isLink = string.Equals(tagName, "link", StringComparison.OrdinalIgnoreCase);
            if (isLink)
            {
                var rel = ExtractAttribute(attrs, "rel");
                if (rel is not null && !IsResourceLinkRel(rel)) continue;
            }

            var url = ExtractAttribute(attrs, isLink ? "href" : "src");
            if (string.IsNullOrWhiteSpace(url)) continue;
            CheckUrl(relPath, url.Trim(), paths, allowedOrigins, seen, problems, ref emitted);
        }
    }

    private static void ScanCssImports(
        string relPath,
        string css,
        IReadOnlySet<string> paths,
        HashSet<string> allowedOrigins,
        HashSet<string> seen,
        List<ArtifactProblem> problems,
        ref int emitted)
    {
        var withoutComments = CssCommentRegex().Replace(css, string.Empty);
        foreach (Match match in CssImportRegex().Matches(withoutComments))
        {
            if (emitted >= MaximumWebWarnings) return;
            var url = (match.Groups[1].Success ? match.Groups[1].Value
                : match.Groups[2].Success ? match.Groups[2].Value
                : match.Groups[3].Success ? match.Groups[3].Value
                : match.Groups[4].Success ? match.Groups[4].Value
                : match.Groups[5].Value).Trim();
            if (string.IsNullOrEmpty(url)) continue;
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

        // Skip non-file schemes, root-absolute virtual paths, fragments, and template placeholders.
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

    private static string? ExtractAttribute(string attrs, string name)
    {
        foreach (Match match in AttributeRegex().Matches(attrs))
        {
            if (!string.Equals(match.Groups[1].Value, name, StringComparison.OrdinalIgnoreCase)) continue;
            return match.Groups[2].Success ? match.Groups[2].Value
                : match.Groups[3].Success ? match.Groups[3].Value
                : match.Groups[4].Value;
        }
        return null;
    }

    private static bool IsResourceLinkRel(string rel)
    {
        foreach (var token in rel.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Equals("stylesheet", StringComparison.OrdinalIgnoreCase)
                || token.Equals("preload", StringComparison.OrdinalIgnoreCase)
                || token.Equals("modulepreload", StringComparison.OrdinalIgnoreCase)
                || token.Equals("icon", StringComparison.OrdinalIgnoreCase)
                || token.Equals("apple-touch-icon", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsHtmlPath(string path)
        => path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);

    private static bool IsIgnoredPath(string path)
        => IgnoredPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CssCommentRegex();

    [GeneratedRegex(@"<style\b[^>]*>(.*?)</style>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex StyleBlockRegex();

    [GeneratedRegex(@"(<script\b[^>]*>).*?</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex InlineScriptBodyRegex();

    [GeneratedRegex(@"<(script|link|img|iframe|source|video|audio)\b([^>]*?)>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ResourceTagRegex();

    [GeneratedRegex(@"([A-Za-z][A-Za-z0-9_-]*)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'=<>`]+))", RegexOptions.CultureInvariant)]
    private static partial Regex AttributeRegex();

    [GeneratedRegex(@"@import\s+(?:url\(\s*(?:""([^""]+)""|'([^']+)'|([^)\s""']+))\s*\)|""([^""]+)""|'([^']+)')", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssImportRegex();
}
