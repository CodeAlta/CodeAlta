using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using CodeAlta.Artifacts;
using CodeAlta.Browser.Tools;
using Markdig;

namespace CodeAlta.Artifacts.Export;

/// <summary>
/// Prepares HTML or Markdown for printing from a sealed site, or bundles it for PowerPoint layout measurement.
/// </summary>
internal static partial class ArtifactFlowHtmlHelper
{
    internal const long MaximumAssetBytes = 32L * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly MarkdownPipeline MarkdownPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .DisableHtml()
        .Build();

    public static bool IsHtml(string entry)
        => entry.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
           || entry.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);

    public static bool IsMarkdown(string entry)
        => ArtifactMarkdownPage.IsMarkdown(entry);

    public static (ReadOnlyMemory<byte> HtmlBytes, IReadOnlyList<ArtifactProblem> Problems) BuildSelfContainedHtml(
        string folder,
        string entry,
        string? documentTitle,
        CancellationToken cancellationToken)
    {
        var (text, _) = ReadEntryText(folder, entry, documentTitle, cancellationToken);
        return InlineLocalAssets(folder, entry, text, cancellationToken);
    }

    public static (ReadOnlyMemory<byte> EntryHtmlBytes, IReadOnlyList<ArtifactProblem> Problems) PrepareSealedSiteEntry(
        string folder,
        string entry,
        string? documentTitle,
        CancellationToken cancellationToken)
    {
        var (text, isMarkdown) = ReadEntryText(folder, entry, documentTitle, cancellationToken);
        var problems = InspectStaticProblems(folder, entry, text, cancellationToken);
        var entryBytes = isMarkdown ? Utf8.GetBytes(text) : ReadOnlyMemory<byte>.Empty;
        return (entryBytes, problems);
    }

    public static string EncodeSitePath(string relativePath)
        => string.Join('/', relativePath.Replace('\\', '/').TrimStart('/').Split('/').Select(Uri.EscapeDataString));

    public static SealedSiteResponse ResolveSiteFile(string folder, string? vendorRoot, string relativePath)
    {
        string asked;
        try
        {
            asked = Uri.UnescapeDataString(relativePath);
        }
        catch (UriFormatException)
        {
            return new SealedSiteResponse(404, null, null);
        }

        var file = ResolveServed(folder, vendorRoot, asked);
        if (file is null)
            return new SealedSiteResponse(404, null, null);

        var bytes = ArtifactContent.Read(folder, file);
        return bytes is null
            ? new SealedSiteResponse(404, null, null)
            : new SealedSiteResponse(200, file.ContentType, bytes);
    }

    public static IReadOnlyList<ArtifactProblem> InspectStaticProblems(
        string folder,
        string entry,
        string html,
        CancellationToken cancellationToken)
    {
        var problems = new List<ArtifactProblem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var parser = new HtmlParser();
        var doc = parser.ParseDocument(html);
        var baseDir = Path.GetDirectoryName(entry.Replace('\\', '/'))?.Replace('\\', '/') ?? string.Empty;
        var vendorRoot = ResolveShippedVendorRoot();

        void AddProblem(string code, string message, string? path)
        {
            if (problems.Count < 200 && seen.Add(code + "\u001F" + path))
                problems.Add(new ArtifactProblem(code, message, path));
        }

        void CheckRef(string? rawRef, string directory, bool stylesheet = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawRef) || problems.Count >= 200) return;
            var trimmed = rawRef.Trim();
            if (IsIgnoredUri(trimmed)) return;
            if (IsExternalUri(trimmed))
            {
                AddProblem("export.external", $"External resource `{trimmed}` was not fetched during offline export.", trimmed);
                return;
            }

            var rel = ResolveRelativeReference(directory, trimmed);
            if (rel is not null && ResolveServed(folder, vendorRoot, rel) is { } served)
            {
                if (!stylesheet) return;
                if (ArtifactContent.Read(folder, served) is { } data)
                {
                    InspectCssUrls(Utf8.GetString(data), Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? string.Empty);
                    return;
                }
            }

            AddProblem("export.missing", $"Referenced asset `{trimmed}` was not found inside the artifact.", trimmed);
        }

        void InspectCssUrls(string? css, string directory)
        {
            if (string.IsNullOrEmpty(css) || !css.Contains("url(", StringComparison.OrdinalIgnoreCase)) return;
            var uncommented = css.Contains("/*", StringComparison.Ordinal) ? CssCommentRegex().Replace(css, string.Empty) : css;
            foreach (Match match in CssUrlRegex().Matches(uncommented))
                CheckRef(match.Groups[1].Value.Trim().Trim('\'', '"'), directory);
        }

        foreach (var link in doc.QuerySelectorAll("link[rel~='stylesheet'][href]"))
            CheckRef(link.GetAttribute("href"), baseDir, stylesheet: true);
        foreach (var style in doc.QuerySelectorAll("style"))
            InspectCssUrls(style.TextContent, baseDir);
        foreach (var styled in doc.QuerySelectorAll("[style]"))
            InspectCssUrls(styled.GetAttribute("style"), baseDir);
        foreach (var element in doc.QuerySelectorAll("script[src], img[src], iframe[src]:not([srcdoc])"))
            CheckRef(element.GetAttribute("src"), baseDir);
        foreach (var element in doc.QuerySelectorAll("img[srcset], source[srcset]"))
        {
            foreach (var candidate in SrcsetCandidates(element.GetAttribute("srcset") ?? string.Empty))
                CheckRef(candidate.Address, baseDir);
        }

        return problems;
    }

    private static (string Html, bool IsMarkdown) ReadEntryText(
        string folder,
        string entry,
        string? documentTitle,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ArtifactPath.IsSafe(entry) || ArtifactContent.Resolve(folder, entry) is not { } full || ArtifactContent.Read(folder, full) is not { } bytes)
            throw new InvalidDataException($"The page `{entry}` is not a file of the artifact that can be read.");

        var text = Encoding.UTF8.GetString(bytes.AsSpan(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0));
        if (IsMarkdown(entry))
        {
            var bodyHtml = Markdig.Markdown.ToHtml(text, MarkdownPipeline);
            var safeTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(documentTitle) ? Path.GetFileNameWithoutExtension(entry) : documentTitle);
            var wrapped = $$"""
                <!doctype html>
                <html lang="en">
                <head>
                  <meta charset="utf-8" />
                  <title>{{safeTitle}}</title>
                  <style>
                    @page { margin: 0.75in; }
                    * { box-sizing: border-box; }
                    body {
                      margin: 0;
                      padding: 48px 56px;
                      font-family: 'Segoe UI', -apple-system, BlinkMacSystemFont, system-ui, sans-serif;
                      font-size: 16px;
                      line-height: 1.6;
                      color: #0f172a;
                      background: #ffffff;
                    }
                    h1, h2, h3, h4 { margin: 1.2em 0 0.5em; line-height: 1.25; color: #0f172a; }
                    h1 { font-size: 2.1em; margin-top: 0; }
                    h2 { font-size: 1.5em; border-bottom: 1px solid #e2e8f0; padding-bottom: 0.25em; }
                    p, ul, ol, pre, table, blockquote { margin: 0 0 1em; }
                    code { font-family: 'Cascadia Mono', Consolas, monospace; font-size: 0.9em; background: #f1f5f9; padding: 0.12em 0.35em; border-radius: 4px; }
                    pre { background: #f8fafc; border: 1px solid #e2e8f0; padding: 14px 18px; border-radius: 8px; overflow-x: auto; }
                    pre code { background: transparent; padding: 0; }
                    blockquote { border-left: 4px solid #3b82f6; padding: 0.2em 0 0.2em 1em; color: #334155; }
                    table { width: 100%; border-collapse: collapse; }
                    th, td { border: 1px solid #cbd5e1; padding: 8px 12px; text-align: left; }
                    th { background: #f1f5f9; font-weight: 600; }
                    img { max-width: 100%; height: auto; }
                  </style>
                </head>
                <body>
                {{bodyHtml}}
                </body>
                </html>
                """;
            return (wrapped, true);
        }

        if (IsHtml(entry))
            return (text, false);

        throw new InvalidDataException($"The entry `{entry}` is not an HTML or Markdown document.");
    }

    private static bool IsIgnoredUri(string trimmed)
        => trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
           || trimmed.StartsWith('#')
           || trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
           || trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
           || trimmed.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
           || trimmed.StartsWith("about:", StringComparison.OrdinalIgnoreCase);

    private static bool IsExternalUri(string trimmed)
        => trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
           || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
           || trimmed.StartsWith("//", StringComparison.Ordinal)
           || trimmed.StartsWith("\\\\", StringComparison.Ordinal)
           || trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase);

    private static string? ResolveRelativeReference(string baseDir, string trimmed)
    {
        var clean = trimmed;
        var q = clean.IndexOfAny(['?', '#']);
        if (q >= 0) clean = clean[..q];
        if (string.IsNullOrEmpty(clean) || clean[0] is '/' or '\\')
            return null;
        try
        {
            clean = Uri.UnescapeDataString(clean);
        }
        catch (UriFormatException)
        {
            return null;
        }
        if (string.IsNullOrEmpty(clean) || clean[0] is '/' or '\\')
            return null;
        return NormalizeRelativePath(string.IsNullOrEmpty(baseDir) ? clean : $"{baseDir}/{clean}");
    }

    /// <summary>
    /// Reads the candidates of a <c>srcset</c>: each an address, which holds no white space, then what says when it is
    /// used. An address may hold commas (data); a comma ends a candidate only after its address.
    /// </summary>
    internal static IReadOnlyList<(string Address, string Descriptor)> SrcsetCandidates(string value)
    {
        var candidates = new List<(string, string)>();
        var index = 0;
        while (index < value.Length && candidates.Count < 64)
        {
            while (index < value.Length && (char.IsWhiteSpace(value[index]) || value[index] == ',')) index++;
            var start = index;
            while (index < value.Length && !char.IsWhiteSpace(value[index])) index++;
            if (index == start) break;
            var address = value[start..index];
            // An address that ends with commas has no descriptor: the commas end the candidate.
            if (address.EndsWith(','))
            {
                candidates.Add((address.TrimEnd(','), string.Empty));
                continue;
            }

            var descriptor = index;
            var depth = 0;
            while (index < value.Length && (value[index] != ',' || depth > 0))
            {
                if (value[index] == '(') depth++;
                else if (value[index] == ')' && depth > 0) depth--;
                index++;
            }

            candidates.Add((address, value[descriptor..index].Trim()));
        }

        return candidates;
    }

    private static ArtifactServedFile? ResolveServed(string folder, string? vendorRoot, string rel)
    {
        if (rel.StartsWith(ArtifactContent.HostLibraryPrefix, StringComparison.Ordinal))
            return ArtifactContent.ResolveHostLibrary(rel[ArtifactContent.HostLibraryPrefix.Length..], vendorRoot);
        if (rel.StartsWith(ArtifactContent.LibraryPrefix, StringComparison.Ordinal))
            return ArtifactContent.ResolveLibrary(folder, rel[ArtifactContent.LibraryPrefix.Length..], vendorRoot);
        return ArtifactContent.Resolve(folder, rel);
    }

    private static (ReadOnlyMemory<byte> HtmlBytes, IReadOnlyList<ArtifactProblem> Problems) InlineLocalAssets(
        string folder,
        string entry,
        string html,
        CancellationToken cancellationToken)
    {
        var problems = new List<ArtifactProblem>();
        long usedBytes = 0;
        var parser = new HtmlParser();
        var doc = parser.ParseDocument(html);
        var baseDir = Path.GetDirectoryName(entry.Replace('\\', '/'))?.Replace('\\', '/') ?? string.Empty;

        var vendorRoot = ResolveShippedVendorRoot();

        string? TryInlineAsset(string? rawRef, bool asDataUri, out string? resolvedRel)
        {
            resolvedRel = null;
            if (string.IsNullOrWhiteSpace(rawRef)) return null;
            var trimmed = rawRef.Trim();
            if (IsIgnoredUri(trimmed))
            {
                return null;
            }

            if (IsExternalUri(trimmed))
            {
                problems.Add(new ArtifactProblem("export.external", $"External resource `{trimmed}` was not fetched during offline export.", trimmed));
                return null;
            }

            var rel = ResolveRelativeReference(baseDir, trimmed);
            resolvedRel = rel;
            if (rel is null || ResolveServed(folder, vendorRoot, rel) is not { } served || ArtifactContent.Read(folder, served) is not { } data)
            {
                problems.Add(new ArtifactProblem("export.missing", $"Referenced asset `{trimmed}` was not found inside the artifact.", trimmed));
                return null;
            }

            if (usedBytes + data.Length > MaximumAssetBytes)
            {
                problems.Add(new ArtifactProblem("export.tooLarge", $"Asset `{trimmed}` exceeded the inline export media budget.", trimmed));
                return null;
            }

            usedBytes += data.Length;
            if (!asDataUri)
                return Encoding.UTF8.GetString(data.AsSpan(data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0));

            var mime = GetMimeType(rel);
            return $"data:{mime};base64,{Convert.ToBase64String(data)}";
        }

        // Rewrite only the original inline styles. Linked sheets have their own base directory.
        foreach (var style in doc.QuerySelectorAll("style").ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(style.TextContent))
                style.TextContent = RewriteCssUrls(folder, entry, vendorRoot, style.TextContent, ref usedBytes, problems);
        }

        // Inline <link rel="stylesheet" href="...">
        foreach (var link in doc.QuerySelectorAll("link[rel~='stylesheet'][href]").ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var href = link.GetAttribute("href");
            var cssText = TryInlineAsset(href, asDataUri: false, out var cssRel);
            if (cssText is null) continue;
            var rewritten = RewriteCssUrls(folder, cssRel ?? entry, vendorRoot, cssText, ref usedBytes, problems);
            var style = doc.CreateElement("style");
            style.TextContent = rewritten.Replace("</style", "<\\/style", StringComparison.OrdinalIgnoreCase);
            link.Parent?.ReplaceChild(style, link);
        }

        // Inline <script src="...">
        foreach (var script in doc.QuerySelectorAll("script[src]").ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var src = script.GetAttribute("src");
            var jsText = TryInlineAsset(src, asDataUri: false, out _);
            if (jsText is null) continue;
            script.RemoveAttribute("src");
            script.TextContent = jsText.Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);
        }

        // Inline <img src="...">
        foreach (var img in doc.QuerySelectorAll("img[src]").ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var src = img.GetAttribute("src");
            var dataUri = TryInlineAsset(src, asDataUri: true, out _);
            if (dataUri is not null)
                img.SetAttribute("src", dataUri);
        }

        var serialized = "<!doctype html>\n" + doc.DocumentElement.OuterHtml;
        return (Utf8.GetBytes(serialized), problems);
    }

    private static string RewriteCssUrls(string folder, string cssRelativePath, string? vendorRoot, string css, ref long usedBytes, List<ArtifactProblem> problems)
    {
        var baseDir = Path.GetDirectoryName(cssRelativePath.Replace('\\', '/'))?.Replace('\\', '/') ?? string.Empty;
        var localUsed = usedBytes;
        var rewritten = CssUrlRegex().Replace(css, match =>
        {
            var raw = match.Groups[1].Value.Trim().Trim('\'', '"');
            if (string.IsNullOrEmpty(raw) || IsIgnoredUri(raw) || IsExternalUri(raw))
                return match.Value;

            // Never fall back to a disk path when the artifact's serving policy refuses a file.
            var rel = ResolveRelativeReference(baseDir, raw);
            if (rel is null || ResolveServed(folder, vendorRoot, rel) is not { } served || ArtifactContent.Read(folder, served) is not { } data)
                return match.Value;

            if (localUsed + data.Length > MaximumAssetBytes)
            {
                problems.Add(new ArtifactProblem("export.tooLarge", $"CSS asset `{raw}` exceeded the inline export media budget.", raw));
                return match.Value;
            }

            localUsed += data.Length;
            return $"url(\"data:{GetMimeType(rel)};base64,{Convert.ToBase64String(data)}\")";
        });
        usedBytes = localUsed;
        return rewritten;
    }

    internal static string? ResolveShippedVendorRoot()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "content", "artifact-vendor");
        if (File.Exists(Path.Combine(beside, "manifest.json"))) return beside;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "CodeAlta", "frontend", "artifact-vendor");
            if (File.Exists(Path.Combine(candidate, "manifest.json"))) return candidate;
            var sibling = Path.Combine(dir.FullName, "CodeAlta", "frontend", "artifact-vendor");
            if (File.Exists(Path.Combine(sibling, "manifest.json"))) return sibling;
        }
        return null;
    }

    private static string? NormalizeRelativePath(string raw)
    {
        var parts = raw.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (stack.Count == 0) return null;
                stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(part);
        }
        return stack.Count == 0 ? null : string.Join('/', stack);
    }

    private static string GetMimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".woff2" => "font/woff2",
        ".woff" => "font/woff",
        ".ttf" => "font/ttf",
        ".otf" => "font/otf",
        _ => "application/octet-stream",
    };

    [GeneratedRegex(@"\burl\(\s*(""[^""]*""|'[^']*'|[^)\s""']+)\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssUrlRegex();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex CssCommentRegex();
}
