using System.Text;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using CodeAlta.Artifacts;

namespace CodeAlta.Plugin.Artifacts;

/// <summary>
/// Makes one HTML document of a page of an artifact and the files it names: its style sheets, its scripts, its images
/// and its fonts are written into it, so that it opens anywhere, without the folder it came from. What a document
/// cannot hold (a file a script loads by itself, a page a link leads to, what is on the web) stays out, and is said.
/// </summary>
internal static partial class SingleHtmlDocument
{
    /// <summary>The most bytes of files written into one document.</summary>
    internal const long MaximumInlinedBytes = 64L * 1024 * 1024;

    /// <summary>The most style sheets one sheet brings in through the others it imports.</summary>
    internal const int MaximumImportDepth = 8;

    /// <summary>The document made, and what it does not hold.</summary>
    /// <param name="Html">The document, as UTF-8 text.</param>
    /// <param name="Problems">What was left out, each with its code (<c>export.*</c>) and the file or the address it is about.</param>
    /// <param name="Inlined">The files written into the document, as paths inside the artifact.</param>
    internal sealed record Result(string Html, IReadOnlyList<ArtifactProblem> Problems, IReadOnlyList<string> Inlined);

    /// <summary>Makes the document of a page.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="entry">The page, as a path inside the artifact.</param>
    /// <param name="images">Whether only the images are written into the document: the styles and the scripts stay as they are named.</param>
    /// <returns>The document.</returns>
    /// <exception cref="InvalidDataException">The page is not a file of the artifact that can be read.</exception>
    internal static Result Build(string folder, string entry, bool images = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(entry);
        var work = new Work(folder);
        if (work.Read(entry) is not { } page) throw new InvalidDataException($"The page `{entry}` is not a file of the artifact that can be read.");
        var document = new HtmlParser().ParseDocument(Encoding.UTF8.GetString(page));
        var directory = DirectoryOf(entry);

        if (!images)
        {
            foreach (var link in document.QuerySelectorAll("link[href]").Where(static link => Rel(link, "stylesheet")).ToArray())
            {
                if (work.Local(directory, link.GetAttribute("href"), "export.external", "A style sheet of the web is not written into the document.") is not { } path) continue;
                if (work.Text(path) is not { } sheet) continue;
                var style = document.CreateElement("style");
                if (link.GetAttribute("media") is { Length: > 0 } media) style.SetAttribute("media", media);
                style.TextContent = work.Css(sheet, DirectoryOf(path), 0);
                link.Replace(style);
            }

            foreach (var script in document.QuerySelectorAll("script[src]").ToArray())
            {
                if (work.Local(directory, script.GetAttribute("src"), "export.external", "A script of the web is not written into the document.") is not { } path) continue;
                if (work.Text(path) is not { } code) continue;
                // A module that imports another file would look for it beside the document.
                if (string.Equals(script.GetAttribute("type"), "module", StringComparison.OrdinalIgnoreCase) && RelativeImport().IsMatch(code))
                    work.Problem("export.module", "A module imports other files: they are not written into the document.", path);
                script.RemoveAttribute("src");
                // The end of the element is the first `</script` of its text: one inside the code is written so that it is not read as the end.
                script.TextContent = EndOfScript().Replace(code, "<\\/script");
            }

            foreach (var style in document.QuerySelectorAll("style")) style.TextContent = work.Css(style.TextContent, directory, 0);
            foreach (var styled in document.QuerySelectorAll("[style]"))
            {
                if (styled.GetAttribute("style") is { } inline && inline.Contains("url(", StringComparison.OrdinalIgnoreCase)) styled.SetAttribute("style", work.Css(inline, directory, 0));
            }
        }

        foreach (var (selector, attribute) in Sources)
        {
            foreach (var element in document.QuerySelectorAll(selector))
            {
                if (work.Local(directory, element.GetAttribute(attribute), "export.external", "A file of the web is not written into the document.") is { } path
                    && work.DataUri(path) is { } data)
                {
                    element.SetAttribute(attribute, data);
                }
            }
        }

        // The images of a drawing (SVG), named by either of the two attributes a drawing has for it.
        foreach (var image in document.All.Where(static element => element.LocalName == "image"))
        {
            foreach (var attribute in (string[])["href", "xlink:href"])
            {
                if (work.Local(directory, image.GetAttribute(attribute), "export.external", "A file of the web is not written into the document.") is { } path && work.DataUri(path) is { } data)
                    image.SetAttribute(attribute, data);
            }
        }

        foreach (var element in document.QuerySelectorAll("img[srcset], source[srcset]"))
        {
            element.SetAttribute("srcset", string.Join(", ", (element.GetAttribute("srcset") ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(candidate =>
                {
                    var parts = candidate.Split(' ', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    return parts.Length > 0 && work.Local(directory, parts[0], "export.external", "A file of the web is not written into the document.") is { } path && work.DataUri(path) is { } data
                        ? parts.Length > 1 ? $"{data} {parts[1]}" : data
                        : candidate;
                })));
        }

        if (!images)
        {
            // What a document cannot hold: another page, and what a frame shows.
            foreach (var frame in document.QuerySelectorAll("iframe[src], frame[src], object[data], embed[src]"))
            {
                var address = frame.GetAttribute("src") ?? frame.GetAttribute("data");
                if (IsRelative(address)) work.Problem("export.frame", "What a frame shows is not written into the document.", address);
            }

            var pages = document.QuerySelectorAll("a[href]").Select(static link => link.GetAttribute("href")).Where(static href => IsRelative(href) && !href!.StartsWith('#'))
                .Select(static href => href!.Split('#', '?')[0]).Where(static href => href.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            if (pages.Length > 0)
                work.Problem("export.link", $"The document links to {pages.Length} other file(s) of the artifact, which are not in it: {string.Join(", ", pages.Take(5))}{(pages.Length > 5 ? "…" : string.Empty)}.", pages[0]);

            // A document written as UTF-8 says so, whatever the page said.
            foreach (var declared in document.QuerySelectorAll("meta").Where(static meta => meta.HasAttribute("charset")
                || string.Equals(meta.GetAttribute("http-equiv"), "Content-Type", StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                declared.Remove();
            }

            var charset = document.CreateElement("meta");
            charset.SetAttribute("charset", "utf-8");
            (document.Head ?? document.DocumentElement).Prepend(charset);
        }

        return new(document.ToHtml(), work.Problems, [.. work.Inlined.Order(StringComparer.Ordinal)]);
    }

    // The elements that show a file, and the attribute that names it.
    private static readonly (string Selector, string Attribute)[] Sources =
    [
        ("img[src]", "src"), ("input[type=image][src]", "src"), ("source[src]", "src"), ("audio[src]", "src"), ("video[src]", "src"), ("video[poster]", "poster"), ("track[src]", "src"),
        ("link[rel~=icon][href]", "href"),
    ];

    private static bool Rel(IElement link, string value)
        => (link.GetAttribute("rel") ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(value, StringComparer.OrdinalIgnoreCase);

    // An address that names a file beside the document: no scheme, no host, no fragment alone.
    private static bool IsRelative(string? address)
        => !string.IsNullOrWhiteSpace(address) && !address.StartsWith("//", StringComparison.Ordinal) && !Scheme().IsMatch(address);

    private static string DirectoryOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    // The path inside the artifact that an address names from a folder of it; null when it leaves the artifact.
    private static string? Combine(string directory, string address)
    {
        var relative = address.Split('#', '?')[0];
        try { relative = Uri.UnescapeDataString(relative); } catch (UriFormatException) { return null; }
        var segments = new List<string>(relative.StartsWith('/') ? [] : directory.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var segment in relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (segments.Count == 0) return null;
                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return segments.Count == 0 ? null : string.Join('/', segments);
    }

    private sealed class Work(string folder)
    {
        private readonly Dictionary<string, string?> _data = new(StringComparer.Ordinal);
        private readonly HashSet<string> _said = new(StringComparer.Ordinal);
        private long _bytes;

        public List<ArtifactProblem> Problems { get; } = [];

        public HashSet<string> Inlined { get; } = new(StringComparer.Ordinal);

        public void Problem(string code, string message, string? path)
        {
            if (_said.Add(code + "\u001F" + path) && Problems.Count < 200) Problems.Add(new(code, message, path));
        }

        // The file of the artifact an address names; null for what is not one (the web, a data address, nothing), said when it should be said.
        public string? Local(string directory, string? address, string externalCode, string externalMessage)
        {
            if (string.IsNullOrWhiteSpace(address) || address.StartsWith('#') || address.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                || address.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) || address.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (!IsRelative(address))
            {
                Problem(externalCode, externalMessage, address.Length > 200 ? address[..200] : address);
                return null;
            }

            if (Combine(directory, address.Trim()) is not { } path)
            {
                Problem("export.missing", "A file the page names is not a file of the artifact.", address);
                return null;
            }

            return path;
        }

        // The bytes of a file of the artifact a page may load; null, and said, for what is none, or once the document holds enough.
        public byte[]? Read(string path)
        {
            if (ArtifactContent.Resolve(folder, path) is not { } file || ArtifactContent.Read(folder, file) is not { } bytes)
            {
                Problem("export.missing", "A file the page names is not a file of the artifact.", path);
                return null;
            }

            if (_bytes + bytes.Length > MaximumInlinedBytes)
            {
                Problem("export.tooLarge", $"The files of the page are more than a document holds ({MaximumInlinedBytes / (1024 * 1024)} MiB): this one is left out.", path);
                return null;
            }

            _bytes += bytes.Length;
            Inlined.Add(path);
            return bytes;
        }

        public string? Text(string path) => Read(path) is { } bytes ? Encoding.UTF8.GetString(bytes.AsSpan(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0)) : null;

        public string? DataUri(string path)
        {
            if (_data.TryGetValue(path, out var known)) return known;
            var data = Read(path) is { } bytes ? $"data:{ArtifactContent.ContentTypeOf(path)};base64,{Convert.ToBase64String(bytes)}" : null;
            _data[path] = data;
            return data;
        }

        // A style sheet with the sheets it imports and the files it names written into it.
        public string Css(string sheet, string directory, int depth)
        {
            sheet = CssImport().Replace(sheet, match =>
            {
                var address = match.Groups["url"].Value;
                if (Local(directory, address, "export.external", "A style sheet of the web is not written into the document.") is not { } path) return match.Value;
                if (depth >= MaximumImportDepth)
                {
                    Problem("export.missing", "Style sheets import each other too deep: this one is left out.", path);
                    return string.Empty;
                }

                if (Text(path) is not { } imported) return string.Empty;
                var inner = Css(imported, DirectoryOf(path), depth + 1);
                // The media the import is for, when it names some.
                return match.Groups["media"].Value.Trim() is { Length: > 0 } media ? $"@media {media} {{\n{inner}\n}}" : inner;
            });
            return CssUrl().Replace(sheet, match =>
            {
                var address = match.Groups["url"].Value.Trim();
                return Local(directory, address, "export.external", "A file of the web is not written into the document.") is { } path && DataUri(path) is { } data
                    ? $"url(\"{data}\")"
                    : match.Value;
            });
        }
    }

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9+.-]*:", RegexOptions.CultureInvariant)]
    private static partial Regex Scheme();

    [GeneratedRegex("</script", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EndOfScript();

    [GeneratedRegex("""(?:\bimport\s*(?:[\w*{}\s,$]+\s*from\s*)?|\bimport\s*\(\s*|\bfrom\s*)["']\.{0,2}/""", RegexOptions.CultureInvariant)]
    private static partial Regex RelativeImport();

    [GeneratedRegex("""@import\s+(?:url\(\s*)?["']?(?<url>[^"')\s;]+)["']?\s*\)?(?<media>[^;]*);""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssImport();

    [GeneratedRegex("""url\(\s*(?:"(?<url>[^"]*)"|'(?<url>[^']*)'|(?<url>[^)"']*))\s*\)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CssUrl();
}
