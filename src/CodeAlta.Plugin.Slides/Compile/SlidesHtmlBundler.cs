using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using CodeAlta.Artifacts;
using CodeAlta.Plugin.Slides.Markdown;

namespace CodeAlta.Plugin.Slides.Compile;

/// <summary>
/// Packages a compiled slide HTML file or standalone offline <c>index.html</c> into a single self-contained HTML
/// document by walking the parsed DOM (never raw prose/code blocks) to inline allowlisted local assets
/// (<c>assets/...</c> and <c>inputs/theme/...</c>) as data URIs and neutralize any external URLs.
/// </summary>
public static partial class SlidesHtmlBundler
{
    /// <summary>Default maximum total inlined asset bytes for a single self-contained HTML file (16 MiB).</summary>
    public const long DefaultMaximumInlineBytes = 16L * 1024 * 1024;

    private static readonly HtmlParser HtmlParser = new();

    /// <summary>Bundles an artifact-relative HTML document into a single self-contained UTF-8 HTML payload.</summary>
    public static (byte[] HtmlBytes, IReadOnlyList<ArtifactProblem> Problems, bool ExceededBudget) BundleHtml(
        string artifactFolder,
        string htmlRelativePath,
        long maxInlineBytes = DefaultMaximumInlineBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(htmlRelativePath);

        var fullFolder = Path.GetFullPath(artifactFolder);
        var fullHtmlPath = ArtifactPath.Combine(fullFolder, htmlRelativePath);
        if (!File.Exists(fullHtmlPath))
            throw new FileNotFoundException($"Compiled slide HTML `{htmlRelativePath}` was not found.", fullHtmlPath);

        var html = File.ReadAllText(fullHtmlPath, Encoding.UTF8);
        return BundleHtmlText(fullFolder, htmlRelativePath, html, maxInlineBytes);
    }

    /// <summary>Bundles in-memory compiled slide HTML relative to <paramref name="htmlRelativePath"/> without writing to disk.</summary>
    public static (byte[] HtmlBytes, IReadOnlyList<ArtifactProblem> Problems, bool ExceededBudget) BundleHtmlText(
        string artifactFolder,
        string htmlRelativePath,
        string html,
        long maxInlineBytes = DefaultMaximumInlineBytes,
        bool redistributableFontsOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactFolder);
        ArgumentException.ThrowIfNullOrWhiteSpace(htmlRelativePath);
        ArgumentNullException.ThrowIfNull(html);

        var fullFolder = Path.GetFullPath(artifactFolder);
        var baseDirRel = Path.GetDirectoryName(htmlRelativePath.Replace('\\', '/'))?.Replace('\\', '/') ?? string.Empty;
        var doc = HtmlParser.ParseDocument(html);
        var problems = new List<ArtifactProblem>();
        var inlinedByRelPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? nonRedistributableFonts = null;
        if (redistributableFontsOnly)
        {
            nonRedistributableFonts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var font in ArtifactFontCss.ReadCatalogFonts(fullFolder))
            {
                if (!string.Equals(font.Rights, "redistributable", StringComparison.OrdinalIgnoreCase))
                    nonRedistributableFonts.Add(font.Path);
            }
        }
        long totalInlined = 0;
        var exceeded = false;

        string InlineUrl(string rawUrl, bool requireImageExt = false)
        {
            var trimmed = rawUrl.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return rawUrl;
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                problems.Add(new ArtifactProblem("slides.externalAsset", $"External asset `{trimmed}` was blocked from offline export.", htmlRelativePath));
                return "about:blank";
            }

            var resolvedRel = ResolveRelativeToArtifact(baseDirRel, trimmed);
            if (resolvedRel is null || !IsAllowlistedAssetPath(resolvedRel))
            {
                problems.Add(new ArtifactProblem("slides.disallowedAsset", $"Asset path `{trimmed}` is outside allowlisted `assets/` or `inputs/theme/`.", htmlRelativePath));
                return "about:blank";
            }

            if (requireImageExt && !IsAllowedImageExtension(Path.GetExtension(resolvedRel)))
            {
                problems.Add(new ArtifactProblem("slides.invalidShaderAsset", $"Shader asset `{resolvedRel}` must be an image file (.png, .jpg, .jpeg, .webp, .gif, .avif, .svg).", resolvedRel));
                return "about:blank";
            }

            if (nonRedistributableFonts is not null && nonRedistributableFonts.Contains(resolvedRel))
            {
                problems.Add(new ArtifactProblem(
                    "slides.omittedPrivateFont",
                    $"Omitted non-redistributable font `{resolvedRel}` from offline HTML export.",
                    resolvedRel,
                    ArtifactProblemSeverity.Warning));
                return "about:blank";
            }

            if (inlinedByRelPath.TryGetValue(resolvedRel, out var cachedDataUri))
                return cachedDataUri;

            // Enforce component-by-component symlink-free resolution so ancestor symlinks under assets/ cannot read private files.
            if (!SlidesMarkdownParser.IsLinkFreeRelativePath(fullFolder, resolvedRel, out var diskPath))
            {
                var candidate = ArtifactPath.Combine(fullFolder, resolvedRel);
                if (!File.Exists(candidate))
                    problems.Add(new ArtifactProblem("slides.missingAsset", $"Referenced asset `{resolvedRel}` was not found.", resolvedRel));
                else
                    problems.Add(new ArtifactProblem("slides.symlinkAsset", $"Symbolic link asset `{resolvedRel}` was refused.", resolvedRel));
                return "about:blank";
            }

            if (!File.Exists(diskPath))
            {
                problems.Add(new ArtifactProblem("slides.missingAsset", $"Referenced asset `{resolvedRel}` was not found.", resolvedRel));
                return "about:blank";
            }

            var info = new FileInfo(diskPath);
            if (totalInlined + info.Length > maxInlineBytes)
            {
                exceeded = true;
                problems.Add(new ArtifactProblem("slides.inlineBudgetExceeded", $"Bundled media exceeds the {maxInlineBytes / (1024 * 1024)} MiB single-HTML budget; export as Offline Web Bundle (`slides-web-zip`) instead.", resolvedRel));
                return rawUrl;
            }

            var bytes = File.ReadAllBytes(diskPath);
            totalInlined += bytes.Length;
            var mime = MimeTypeForExtension(Path.GetExtension(diskPath));
            var dataUri = $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
            inlinedByRelPath[resolvedRel] = dataUri;
            return dataUri;
        }

        // Walk ONLY real DOM media attributes (ignoring code/pre prose text).
        foreach (var el in doc.QuerySelectorAll("img[src], video[src], video[poster], source[src], image[href], image[xlink\\:href], [data-shader-image], [data-shader-poster]"))
        {
            if (el.GetAttribute("src") is { Length: > 0 } src)
                el.SetAttribute("src", InlineUrl(src, requireImageExt: el.ClassList.Contains("slide-shader-poster")));
            if (el.GetAttribute("poster") is { Length: > 0 } poster)
                el.SetAttribute("poster", InlineUrl(poster, requireImageExt: true));
            if (el.GetAttribute("href") is { Length: > 0 } href && !href.StartsWith('#'))
                el.SetAttribute("href", InlineUrl(href));
            var shaderImg = el.GetAttribute("data-shader-image");
            var shaderPoster = el.GetAttribute("data-shader-poster");
            if (shaderImg is { Length: > 0 })
            {
                var inlinedImg = InlineUrl(shaderImg, requireImageExt: true);
                el.SetAttribute("data-shader-image", inlinedImg);
                // Avoid emitting duplicate base64 strings when poster points to the same image; runtime reuses data-shader-image.
                if (shaderPoster is { Length: > 0 } && string.Equals(
                        ResolveRelativeToArtifact(baseDirRel, shaderPoster.Trim()),
                        ResolveRelativeToArtifact(baseDirRel, shaderImg.Trim()),
                        StringComparison.OrdinalIgnoreCase))
                {
                    el.RemoveAttribute("data-shader-poster");
                    shaderPoster = null;
                }
            }
            if (shaderPoster is { Length: > 0 })
                el.SetAttribute("data-shader-poster", InlineUrl(shaderPoster, requireImageExt: true));
        }

        // Inline host-served vendor stylesheets and scripts (`_codealta/host/<lib>@<major>/...`) so offline HTML,
        // PDF, PPTX, and DOCX render KaTeX, Pele Mermaid, and highlight.js cleanly with zero network access.
        foreach (var linkEl in doc.QuerySelectorAll("link[rel=stylesheet][href]").ToArray())
        {
            var href = linkEl.GetAttribute("href");
            if (href is null || !TryResolveHostLibraryFile(href, baseDirRel, out var hostRel, out var diskPath))
                continue;
            var cssText = File.ReadAllText(diskPath, Encoding.UTF8);
            var cssDir = Path.GetDirectoryName(diskPath) ?? string.Empty;
            cssText = CssUrlRegex().Replace(cssText, m =>
            {
                var rawFontUrl = m.Groups["url"].Value.Trim().Split('?', '#')[0];
                if (rawFontUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || rawFontUrl.StartsWith('#'))
                    return m.Value;
                var candidate = Path.GetFullPath(Path.Combine(cssDir, rawFontUrl.Replace('/', Path.DirectorySeparatorChar)));
                if (File.Exists(candidate) && candidate.StartsWith(Path.GetFullPath(cssDir), StringComparison.OrdinalIgnoreCase))
                {
                    var fontBytes = File.ReadAllBytes(candidate);
                    var mime = MimeTypeForExtension(Path.GetExtension(candidate));
                    return $"url(\"data:{mime};base64,{Convert.ToBase64String(fontBytes)}\")";
                }
                // Drop unshipped legacy font fallbacks (e.g. KaTeX .woff/.ttf beside shipped .woff2) so no
                // unresolved relative URLs survive in self-contained offline HTML or Strict exports.
                return "url(\"data:application/octet-stream;base64,\")";
            });
            var styleTag = doc.CreateElement("style");
            styleTag.SetAttribute("data-host-lib", hostRel);
            styleTag.TextContent = cssText.Replace("</style", "<\\/style", StringComparison.OrdinalIgnoreCase);
            linkEl.Replace(styleTag);
        }

        foreach (var scriptEl in doc.QuerySelectorAll("script[src]").ToArray())
        {
            var src = scriptEl.GetAttribute("src");
            if (src is null || !TryResolveHostLibraryFile(src, baseDirRel, out var hostRel, out var diskPath))
                continue;
            var jsText = File.ReadAllText(diskPath, Encoding.UTF8);
            var inlineScript = doc.CreateElement("script");
            inlineScript.SetAttribute("data-host-lib", hostRel);
            inlineScript.TextContent = jsText.Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);
            scriptEl.Replace(inlineScript);
        }

        // Walk ONLY <style> blocks for CSS url(...) references (never prose text).
        foreach (var styleEl in doc.QuerySelectorAll("style:not([data-host-lib])"))
        {
            var css = styleEl.TextContent;
            if (!string.IsNullOrWhiteSpace(css))
            {
                styleEl.TextContent = CssUrlRegex().Replace(css, m => $"url(\"{InlineUrl(m.Groups["url"].Value)}\")");
            }
        }

        var serialized = "<!doctype html>\n" + doc.DocumentElement.OuterHtml;
        return (new UTF8Encoding(false).GetBytes(serialized), problems, exceeded);
    }

    /// <summary>
    /// Extracts allowlisted local asset paths referenced strictly by real DOM media attributes and <c>&lt;style&gt;</c>
    /// blocks inside an HTML document (ignoring prose and <c>&lt;code&gt;</c> samples).
    /// </summary>
    public static HashSet<string> CollectReferencedAssets(string html, string baseDirRel)
    {
        var doc = HtmlParser.ParseDocument(html);
        var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            var resolved = ResolveRelativeToArtifact(baseDirRel, raw.Trim());
            if (resolved is not null && IsAllowlistedAssetPath(resolved))
                refs.Add(resolved);
        }

        foreach (var el in doc.QuerySelectorAll("img[src], video[src], video[poster], source[src], image[href], [data-shader-image], [data-shader-poster]"))
        {
            TryAdd(el.GetAttribute("src"));
            TryAdd(el.GetAttribute("poster"));
            TryAdd(el.GetAttribute("href"));
            TryAdd(el.GetAttribute("data-shader-image"));
            TryAdd(el.GetAttribute("data-shader-poster"));
        }

        foreach (var styleEl in doc.QuerySelectorAll("style"))
        {
            foreach (Match m in CssUrlRegex().Matches(styleEl.TextContent ?? string.Empty))
                TryAdd(m.Groups["url"].Value);
        }

        return refs;
    }

    /// <summary>
    /// Collects host-served vendor library files (<c>_codealta/host/...</c>, including CSS font dependencies) referenced
    /// by <paramref name="html"/> so offline Web ZIP bundles can package them beside <c>index.html</c>.
    /// </summary>
    public static Dictionary<string, string> CollectReferencedHostLibraryFiles(string html, string baseDirRel)
    {
        var doc = HtmlParser.ParseDocument(html);
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? raw)
        {
            if (raw is null || !TryResolveHostLibraryFile(raw, baseDirRel, out var hostRel, out var diskPath))
                return;
            files[hostRel] = diskPath;
            if (diskPath.EndsWith(".css", StringComparison.OrdinalIgnoreCase))
            {
                var cssText = File.ReadAllText(diskPath, Encoding.UTF8);
                var cssDir = Path.GetDirectoryName(diskPath) ?? string.Empty;
                var relDir = Path.GetDirectoryName(hostRel.Replace('\\', '/'))?.Replace('\\', '/') ?? string.Empty;
                foreach (Match m in CssUrlRegex().Matches(cssText))
                {
                    var rawFontUrl = m.Groups["url"].Value.Trim().Split('?', '#')[0];
                    if (rawFontUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || rawFontUrl.StartsWith('#'))
                        continue;
                    var candidate = Path.GetFullPath(Path.Combine(cssDir, rawFontUrl.Replace('/', Path.DirectorySeparatorChar)));
                    if (File.Exists(candidate) && candidate.StartsWith(Path.GetFullPath(cssDir), StringComparison.OrdinalIgnoreCase))
                    {
                        var fontRel = string.IsNullOrEmpty(relDir) ? rawFontUrl : $"{relDir}/{rawFontUrl}";
                        files[fontRel] = candidate;
                    }
                }
            }
        }

        foreach (var el in doc.QuerySelectorAll("link[rel=stylesheet][href], script[src]"))
            TryAdd(el.GetAttribute("href") ?? el.GetAttribute("src"));

        return files;
    }

    private static string? ResolveShippedVendorRoot()
    {
        var shipped = Path.Combine(AppContext.BaseDirectory, "content", "artifact-vendor");
        if (File.Exists(Path.Combine(shipped, "manifest.json"))) return shipped;
        // Fallback for unit-test hosts running out of src/CodeAlta.Tests/bin/... where content/artifact-vendor is not copied.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "CodeAlta", "frontend", "artifact-vendor");
            if (File.Exists(Path.Combine(candidate, "manifest.json"))) return candidate;
            var sibling = Path.Combine(dir.FullName, "CodeAlta", "frontend", "artifact-vendor");
            if (File.Exists(Path.Combine(sibling, "manifest.json"))) return sibling;
        }
        return null;
    }

    private static bool TryResolveHostLibraryFile(string rawUrl, string baseDirRel, out string artifactRelPath, out string diskPath)
    {
        artifactRelPath = string.Empty;
        diskPath = string.Empty;
        var resolved = ResolveRelativeToArtifact(baseDirRel, rawUrl.Trim());
        if (resolved is null || !resolved.StartsWith(ArtifactContent.HostLibraryPrefix, StringComparison.Ordinal))
            return false;
        var vendorRoot = ResolveShippedVendorRoot();
        if (vendorRoot is null) return false;
        var subPath = resolved[ArtifactContent.HostLibraryPrefix.Length..];
        if (ArtifactContent.ResolveHostLibrary(subPath, vendorRoot) is not { } served || !File.Exists(served.FullPath))
            return false;
        artifactRelPath = resolved;
        diskPath = served.FullPath;
        return true;
    }

    internal static string? ResolveRelativeToArtifact(string baseDirRel, string relativeUrl)
    {
        var clean = relativeUrl.Split('?', '#')[0].Replace('\\', '/');
        if (clean.StartsWith('/')) return null;

        var combined = string.IsNullOrEmpty(baseDirRel) ? clean : $"{baseDirRel}/{clean}";
        var parts = new Stack<string>();
        foreach (var part in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count == 0) return null;
                parts.Pop();
            }
            else
            {
                parts.Push(part);
            }
        }

        var normalized = string.Join('/', parts.Reverse());
        return ArtifactPath.IsSafe(normalized) ? normalized : null;
    }

    /// <summary>Returns true when <paramref name="artifactRelativePath"/> is under the allowlisted <c>assets/</c> or <c>inputs/theme/</c> folders.</summary>
    public static bool IsAllowlistedAssetPath(string artifactRelativePath)
        => artifactRelativePath.StartsWith("assets/", StringComparison.OrdinalIgnoreCase)
           || artifactRelativePath.StartsWith("inputs/theme/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns true when <paramref name="ext"/> is an allowlisted image file extension.</summary>
    public static bool IsAllowedImageExtension(string ext) => ext.ToLowerInvariant() switch
    {
        ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" or ".avif" or ".svg" => true,
        _ => false,
    };

    /// <summary>Maps a local asset file extension to its MIME media type.</summary>
    public static string MimeTypeForExtension(string ext) => ext.ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".svg" => "image/svg+xml",
        ".woff2" => "font/woff2",
        ".woff" => "font/woff",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        ".mp4" => "video/mp4",
        ".webm" => "video/webm",
        _ => "application/octet-stream",
    };

    [GeneratedRegex(@"url\(\s*['""]?(?<url>[^)'""]+)['""]?\s*\)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex CssUrlRegex();
}
