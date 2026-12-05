using System.Text;
using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using CodeAlta.Artifacts;

namespace CodeAlta.Plugin.Artifacts;

/// <summary>
/// Makes one HTML document of a page of an artifact and the files it names, so that it opens anywhere, without the
/// folder it came from and without a network. Each file stays what it was for the page, a style sheet, a script, an
/// image, a font, and is given as data in the place of its address: nothing of a file becomes markup of the document,
/// and a script runs when it did. The document carries a policy that lets it load nothing but itself, so what could
/// not be written in (a file of the web, a file that is missing, what a frame shows) is not fetched by whoever opens
/// it; each such thing is said. The scripts of the page run in the document as they did in the page: it is a page,
/// to open as one trusts a page, and a script of it can still send its reader to another address.
/// </summary>
internal static class SingleHtmlDocument
{
    /// <summary>The most characters of files written into one document, as they are written (encoded), each use counted.</summary>
    internal const long MaximumInlinedCharacters = 96L * 1024 * 1024;

    /// <summary>The most style sheets one sheet brings in through the others it imports.</summary>
    internal const int MaximumImportDepth = 8;

    /// <summary>The most times a document reads a style sheet, each import of the same sheet counted.</summary>
    internal const int MaximumSheets = 256;

    /// <summary>The most things one document says it left out.</summary>
    internal const int MaximumProblems = 200;

    /// <summary>
    /// The policy of the document: it loads what is written into it, and nothing else. No address of the web, no file
    /// beside it, no frame, no worker, no connection to another browser, no form sent, and no base that would move its
    /// addresses. A policy says what a document loads, not where its reader goes.
    /// </summary>
    internal const string Policy = "default-src 'none'; img-src data:; media-src data:; font-src data:; style-src 'unsafe-inline' data:; script-src 'unsafe-inline' data:; "
        + "connect-src 'none'; frame-src 'none'; worker-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; webrtc 'block'";

    /// <summary>The document made, and what it does not hold.</summary>
    internal sealed class Result(IHtmlDocument document, IReadOnlyList<ArtifactProblem> problems, IReadOnlyList<string> inlined)
    {
        /// <summary>Gets what was left out, each with its code (<c>export.*</c>) and the file or the address it is about.</summary>
        public IReadOnlyList<ArtifactProblem> Problems { get; } = problems;

        /// <summary>Gets the files written into the document, as paths inside the artifact.</summary>
        public IReadOnlyList<string> Inlined { get; } = inlined;

        /// <summary>Gets the document as text.</summary>
        public string Html => document.ToHtml();

        /// <summary>Writes the document as UTF-8.</summary>
        /// <param name="output">Where it is written.</param>
        public void WriteTo(Stream output)
        {
            using var writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), 64 * 1024, leaveOpen: true);
            document.ToHtml(writer);
        }
    }

    /// <summary>Makes the document of a page.</summary>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="entry">The page, as a path inside the artifact.</param>
    /// <param name="imagesOnly">
    /// Whether only the images the page shows are written into it, and nothing else of it changes: what a converter
    /// that reads the page as a text with images needs.
    /// </param>
    /// <param name="budget">The most characters of files written in; <see cref="MaximumInlinedCharacters"/> by default.</param>
    /// <param name="cancellationToken">A token to stop.</param>
    /// <returns>The document.</returns>
    /// <exception cref="InvalidDataException">The page is not a file of the artifact that can be read.</exception>
    internal static Result Build(string folder, string entry, bool imagesOnly = false, long budget = MaximumInlinedCharacters, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(entry);
        var work = new Work(folder, budget, cancellationToken);
        if (work.Read(entry, counted: false) is not { } page) throw new InvalidDataException($"The page `{entry}` is not a file of the artifact that can be read.");
        var document = new HtmlParser().ParseDocument(Encoding.UTF8.GetString(page.AsSpan(page.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0)));
        var directory = DirectoryOf(entry);

        foreach (var image in document.QuerySelectorAll("img[src]")) work.Rewrite(image, "src", directory, "An image of the web is not written into the document.");
        if (imagesOnly)
        {
            // What reads the page next is given no address to follow: an image is data, or it is not there, and
            // nothing else of the page names a file or a place.
            foreach (var element in document.All.ToArray())
            {
                // A style that may name a file goes whole, with what else it says: a reader of the page would look for the file.
                if (element.LocalName is "link" or "base" || (element.LocalName == "style" && MayNameAFile(element.TextContent)))
                {
                    element.Remove();
                    continue;
                }

                foreach (var attribute in Followed)
                {
                    if (element.GetAttribute(attribute) is { } address && !address.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase)) element.RemoveAttribute(attribute);
                }

                if (element.GetAttribute("style") is { } inline && MayNameAFile(inline)) element.RemoveAttribute("style");
                // An address on what is no link (an image or a part of a drawing) is one a reader of the page would follow.
                if (element.LocalName is not ("a" or "area")) element.RemoveAttribute("href");
                if (element.Attributes.FirstOrDefault(static attribute => attribute.Name == "xlink:href") is { } linked) element.Attributes.RemoveNamedItem(linked.Name);
            }

            return new(document, work.Problems, work.InlinedPaths());
        }

        // A base would move every address of the page: the document has none, and its addresses are those of its folder.
        foreach (var moved in document.QuerySelectorAll("base").ToArray())
        {
            work.Problem("export.base", "The page moves its addresses with a base: the document does not, and reads them from the folder of the page.", moved.GetAttribute("href"));
            moved.Remove();
        }

        foreach (var meta in document.QuerySelectorAll("meta").ToArray())
        {
            var kind = meta.GetAttribute("http-equiv");
            if (string.Equals(kind, "refresh", StringComparison.OrdinalIgnoreCase))
            {
                work.Problem("export.refresh", "The page sends its reader elsewhere after a time: the document does not.", meta.GetAttribute("content"));
                meta.Remove();
            }
            else if (meta.HasAttribute("charset") || string.Equals(kind, "Content-Type", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "Content-Security-Policy", StringComparison.OrdinalIgnoreCase))
            {
                // The document is UTF-8 and has the policy of an export, whatever the page said of either.
                meta.Remove();
            }
        }

        foreach (var link in document.QuerySelectorAll("link[href]"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Rel(link, "stylesheet"))
            {
                if (work.Local(directory, link.GetAttribute("href"), "A style sheet of the web is not written into the document.") is not { } path || work.Sheet(path, 0) is not { } sheet) continue;
                link.SetAttribute("href", sheet);
                Unpin(link);
            }
            else if (Rel(link, "icon") || Rel(link, "apple-touch-icon"))
            {
                work.Rewrite(link, "href", directory, "An icon of the web is not written into the document.");
            }
            else if (Rel(link, "preload") || Rel(link, "modulepreload") || Rel(link, "prefetch") || Rel(link, "prerender") || Rel(link, "preconnect") || Rel(link, "dns-prefetch") || Rel(link, "manifest"))
            {
                // What only prepares a load the document no longer makes.
                link.Remove();
            }
        }

        foreach (var script in document.QuerySelectorAll("script[src]"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (work.Local(directory, script.GetAttribute("src"), "A script of the web is not written into the document.") is not { } path) continue;
            if (work.Read(path) is not { } code) continue;
            // A module that imports another file by its place would look for it beside the document.
            if (string.Equals(script.GetAttribute("type"), "module", StringComparison.OrdinalIgnoreCase) && ImportsByPlace(code))
                work.Problem("export.module", "A module imports other files: they are not written into the document.", path);
            var kept = WithoutSourceMap(code);
            if (work.Data("text/javascript;charset=utf-8", kept.Length == code.Length ? code : kept.ToArray(), path) is not { } data) continue;
            script.SetAttribute("src", data);
            Unpin(script);
        }

        // A script of a drawing is named by another attribute: the policy of the document does not let it load.
        foreach (var script in document.All.Where(static element => element.LocalName == "script" && !element.HasAttribute("src")))
        {
            var address = script.Attributes.FirstOrDefault(static attribute => attribute.Name is "href" or "xlink:href")?.Value;
            if (!string.IsNullOrWhiteSpace(address)) work.Problem("export.missing", "A script of a drawing is not written into the document.", Short(address.Trim()));
        }

        // What tells a browser to load a page ahead of its reader, or to tell an address of a click.
        foreach (var rules in document.QuerySelectorAll("script").Where(static script => string.Equals(script.GetAttribute("type")?.Trim(), "speculationrules", StringComparison.OrdinalIgnoreCase)).ToArray()) rules.Remove();
        foreach (var told in document.QuerySelectorAll("[ping]")) told.RemoveAttribute("ping");

        // The styles written in the page itself stay its text: only the addresses they name change.
        foreach (var style in document.QuerySelectorAll("style"))
        {
            if (NamesAFile(style.TextContent)) style.TextContent = work.Css(style.TextContent, directory, 0);
        }

        foreach (var styled in document.QuerySelectorAll("[style]"))
        {
            if (styled.GetAttribute("style") is { } inline && NamesAFile(inline)) styled.SetAttribute("style", work.Css(inline, directory, 0));
        }

        foreach (var (selector, attribute) in Sources)
        {
            foreach (var element in document.QuerySelectorAll(selector)) work.Rewrite(element, attribute, directory, "A file of the web is not written into the document.");
        }

        // The images of a drawing (SVG), named by either of the two attributes a drawing has for it.
        foreach (var image in document.All.Where(static element => element.LocalName == "image"))
        {
            work.Rewrite(image, "href", directory, "An image of the web is not written into the document.");
            work.Rewrite(image, "xlink:href", directory, "An image of the web is not written into the document.");
        }

        // A drawing that takes a part of another file would fetch it: the document does not.
        foreach (var use in document.All.Where(static element => element.LocalName == "use"))
        {
            var address = use.Attributes.FirstOrDefault(static attribute => attribute.Name is "href" or "xlink:href")?.Value;
            if (!string.IsNullOrWhiteSpace(address) && !address.TrimStart().StartsWith('#')) work.Problem("export.missing", "A drawing takes a part of another file, which is not written into the document.", Short(address.Trim()));
        }

        // A module written in the page that imports a file by its place would look for it beside the document.
        if (document.QuerySelectorAll("script:not([src])").Any(static script => string.Equals(script.GetAttribute("type"), "module", StringComparison.OrdinalIgnoreCase)
                && ImportsByPlace(Encoding.UTF8.GetBytes(script.TextContent))))
        {
            work.Problem("export.module", "A module imports other files: they are not written into the document.", null);
        }

        foreach (var element in document.QuerySelectorAll("img[srcset], source[srcset]"))
        {
            element.SetAttribute("srcset", string.Join(", ", Candidates(element.GetAttribute("srcset") ?? string.Empty).Select(candidate =>
                work.Local(directory, candidate.Address, "An image of the web is not written into the document.") is { } path && work.File(path, candidate.Address) is { } data
                    ? candidate.Descriptor.Length > 0 ? $"{data} {candidate.Descriptor}" : data
                    : candidate.Descriptor.Length > 0 ? $"{candidate.Address} {candidate.Descriptor}" : candidate.Address)));
        }

        // What a document cannot hold: what a frame shows, and the other pages a link leads to.
        foreach (var frame in document.QuerySelectorAll("iframe[src], frame[src], object[data], embed[src]"))
        {
            var address = (frame.GetAttribute("src") ?? frame.GetAttribute("data"))?.Trim();
            if (IsRelative(address)) work.Problem("export.frame", "What a frame shows is not written into the document.", address);
            else if (!string.IsNullOrWhiteSpace(address) && !address.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) work.Problem("export.external", "What a frame shows is not written into the document.", Short(address));
        }

        var pages = document.QuerySelectorAll("a[href]").Select(static link => link.GetAttribute("href")?.Trim()).Where(static href => IsRelative(href) && !href!.StartsWith('#'))
            .Select(static href => href!.Split('#', '?')[0]).Where(static href => href.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (pages.Length > 0)
            work.Problem("export.link", $"The document links to {pages.Length} other file(s) of the artifact, which are not in it: {string.Join(", ", pages.Take(5))}{(pages.Length > 5 ? "…" : string.Empty)}.", pages[0]);

        var head = document.Head ?? document.DocumentElement;
        var policy = document.CreateElement("meta");
        policy.SetAttribute("http-equiv", "Content-Security-Policy");
        policy.SetAttribute("content", Policy);
        var charset = document.CreateElement("meta");
        charset.SetAttribute("charset", "utf-8");
        head.Prepend(charset, policy);
        return new(document, work.Problems, work.InlinedPaths());
    }

    // The attributes through which an element loads a file by itself.
    private static readonly string[] Followed = ["src", "srcset", "poster", "data", "background"];

    // The elements that show a file besides an image, and the attribute that names it.
    private static readonly (string Selector, string Attribute)[] Sources =
    [
        ("input[type=image][src]", "src"), ("source[src]", "src"), ("audio[src]", "src"), ("video[src]", "src"), ("video[poster]", "poster"), ("track[src]", "src"),
    ];

    // What says a file is the one its page expected: the file is given as data now, which those checks do not apply to.
    private static void Unpin(IElement element)
    {
        element.RemoveAttribute("integrity");
        element.RemoveAttribute("crossorigin");
    }

    private static bool Rel(IElement link, string value)
        => (link.GetAttribute("rel") ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains(value, StringComparer.OrdinalIgnoreCase);

    private static bool NamesAFile(string css)
        => css.Contains("url(", StringComparison.OrdinalIgnoreCase) || css.Contains("@import", StringComparison.OrdinalIgnoreCase) || css.Contains("image-set(", StringComparison.OrdinalIgnoreCase);

    // Whether a style may name a file, in any way a style has: behind an escape, which can spell any of them, too.
    private static bool MayNameAFile(string css) => css.Contains('\\') || NamesAFile(css) || css.Contains("src(", StringComparison.OrdinalIgnoreCase);

    // A script or a style sheet without its last line when that line names its source map at an address: the tools of
    // a browser would fetch the map when the reader of the document opens them.
    private static ReadOnlySpan<byte> WithoutSourceMap(ReadOnlySpan<byte> code)
    {
        var text = code.TrimEnd(" \t\r\n"u8);
        var start = text.LastIndexOfAny((byte)'\n', (byte)'\r') + 1;
        var line = text[start..].TrimStart(" \t"u8);
        if (!line.StartsWith("//#"u8) && !line.StartsWith("//@"u8) && !line.StartsWith("/*#"u8)) return code;
        var named = line.IndexOf("sourceMappingURL="u8);
        return named < 0 || line[(named + 17)..].StartsWith("data:"u8) ? code : code[..start];
    }

    // An address that names a file beside the document: no scheme and no host.
    private static bool IsRelative(string? address)
        => !string.IsNullOrWhiteSpace(address) && !address.StartsWith("//", StringComparison.Ordinal) && !HasScheme(address);

    // `scheme:` at the start: a letter, then letters, digits, `+`, `.` or `-`, then a colon.
    private static bool HasScheme(string address)
    {
        if (address.Length == 0 || !char.IsAsciiLetter(address[0])) return false;
        for (var index = 1; index < address.Length; index++)
        {
            var character = address[index];
            if (character == ':') return true;
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('+' or '.' or '-')) return false;
        }

        return false;
    }

    private static string Short(string address) => address.Length > 200 ? address[..200] : address;

    /// <summary>Gives the folder of a path inside an artifact; empty for a file at its root.</summary>
    internal static string DirectoryOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    /// <summary>
    /// Gives the path inside the artifact that an address names from a folder of it, without what follows a <c>?</c> or
    /// a <c>#</c>; null when it leaves the artifact or names nothing.
    /// </summary>
    internal static string? Combine(string directory, string address)
    {
        var relative = address;
        var cut = relative.IndexOfAny(['#', '?']);
        if (cut >= 0) relative = relative[..cut];
        try { relative = Uri.UnescapeDataString(relative); } catch (UriFormatException) { return null; }
        relative = relative.Replace('\\', '/');
        var segments = new List<string>(relative.StartsWith('/') ? [] : directory.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var segment in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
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

    // The `#fragment` of an address, which names a part of the file (a symbol of a drawing): kept after the data.
    private static string FragmentOf(string address)
    {
        var hash = address.IndexOf('#');
        return hash < 0 ? string.Empty : address[hash..];
    }

    // Whether the code of a module imports a file by its place (`./x.js`, `../x.js`, `/x.js`): a quote, then such a
    // start, close after `import` or `from`. A hint for what is said, not a reading of the code.
    private static bool ImportsByPlace(byte[] code)
    {
        var text = Encoding.UTF8.GetString(code);
        for (var index = 0; index < text.Length - 2; index++)
        {
            if (text[index] is not ('"' or '\'')) continue;
            var next = text[index + 1];
            if (next != '/' && !(next == '.' && (text[index + 2] == '/' || (text[index + 2] == '.' && index + 3 < text.Length && text[index + 3] == '/')))) continue;
            var before = text.AsSpan(Math.Max(0, index - 48), index - Math.Max(0, index - 48));
            if (before.Contains("import", StringComparison.Ordinal) || before.Contains("from", StringComparison.Ordinal)) return true;
        }

        return false;
    }

    /// <summary>
    /// Reads the candidates of a <c>srcset</c>: each an address, which holds no white space, then what says when it is
    /// used. An address may hold commas (data); a comma ends a candidate only after its address.
    /// </summary>
    internal static IReadOnlyList<(string Address, string Descriptor)> Candidates(string value)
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

    private sealed class Work(string folder, long budget, CancellationToken cancellationToken)
    {
        private readonly Dictionary<string, byte[]?> _files = new(StringComparer.Ordinal);
        private readonly HashSet<string> _said = new(StringComparer.Ordinal);
        private readonly HashSet<string> _inlined = new(StringComparer.Ordinal);
        private readonly HashSet<string> _importing = new(StringComparer.Ordinal);
        private long _written;
        private int _sheets;

        public List<ArtifactProblem> Problems { get; } = [];

        public IReadOnlyList<string> InlinedPaths() => [.. _inlined.Order(StringComparer.Ordinal)];

        public void Problem(string code, string message, string? path)
        {
            if (_said.Add(code + "\u001F" + path) && Problems.Count < MaximumProblems) Problems.Add(new(code, message, path));
        }

        // The file of the artifact an address names; null for what is not one (the web, data, nothing), said when it is the web or leaves the artifact.
        public string? Local(string directory, string? address, string externalMessage)
        {
            // An address is read without the white space around it, as a browser reads one.
            address = address?.Trim();
            if (string.IsNullOrEmpty(address) || address.StartsWith('#') || address.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                || address.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) || address.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (!IsRelative(address))
            {
                Problem("export.external", externalMessage, Short(address));
                return null;
            }

            if (Combine(directory, address) is not { } path)
            {
                Problem("export.missing", "A file the page names is not a file of the artifact.", Short(address));
                return null;
            }

            return path;
        }

        // The bytes of a file of the artifact a page may load, read once; null, and said, for what is none.
        public byte[]? Read(string path, bool counted = true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_files.TryGetValue(path, out var bytes))
            {
                // A library the page asks its host for is the one the artifact carries: an export is given a copy
                // that carries what it names, and a library it does not carry is not in the document.
                var file = path.StartsWith(ArtifactContent.LibraryPrefix, StringComparison.Ordinal)
                    ? ArtifactContent.ResolveLibrary(folder, path[ArtifactContent.LibraryPrefix.Length..], hostLibraries: null)
                    : ArtifactContent.Resolve(folder, path) is { } named && string.Equals(named.Path, path, StringComparison.Ordinal) ? named : null;
                // (A folder is not the page it holds: a file is the one that was named, or none.)
                // What cannot fit in what is left of the document is not read at all.
                if (file is not null && counted && new FileInfo(file.FullPath) is { Exists: true, Length: var length } && length > budget - _written)
                {
                    Problem("export.tooLarge", "A file of the page is more than a document holds: it is left out.", path);
                    return null;
                }

                bytes = file is null ? null : ArtifactContent.Read(folder, file);
                _files[path] = bytes;
            }

            if (bytes is null) Problem("export.missing", "A file the page names is not a file of the artifact.", path);
            return bytes;
        }

        // Data in the place of an address: the type of the file and its bytes. Each use is counted as it is written;
        // null, and said, once the document holds as much as it may.
        public string? Data(string contentType, byte[] bytes, string path)
        {
            // A type as an address holds it: without the spaces a header has, which would end the address where it is one of several.
            contentType = contentType.Replace(" ", string.Empty, StringComparison.Ordinal);
            // Four characters for three bytes, and the few of the start.
            var length = contentType.Length + 13 + (((long)bytes.Length + 2) / 3 * 4);
            if (_written + length > budget)
            {
                Problem("export.tooLarge", "The files of the page are more than a document holds: this one is left out.", path);
                return null;
            }

            _written += length;
            _inlined.Add(path);
            return $"data:{contentType};base64,{Convert.ToBase64String(bytes)}";
        }

        // The data of a file as it is, with the part of it the address names (`#symbol`).
        public string? File(string path, string address)
            => Read(path) is { } bytes && Data(ArtifactContent.ContentTypeOf(path), bytes, path) is { } data ? data + FragmentOf(address) : null;

        public void Rewrite(IElement element, string attribute, string directory, string externalMessage)
        {
            // The attribute that is there gets the data: one of a drawing has a namespace, and setting it by its name would add a second one.
            if (element.Attributes.FirstOrDefault(candidate => candidate.Name == attribute) is { } named && Local(directory, named.Value, externalMessage) is { } path
                && File(path, named.Value.Trim()) is { } data)
            {
                named.Value = data;
            }
        }

        // A style sheet of the artifact as data, with the sheets it imports and the files it names in it.
        public string? Sheet(string path, int depth)
        {
            // A sheet that imports itself, straight or through others, is written once.
            if (!_importing.Add(path))
            {
                Problem("export.missing", "Style sheets import each other in a circle: this one is left out.", path);
                return null;
            }

            try
            {
                if (++_sheets > MaximumSheets)
                {
                    Problem("export.tooLarge", "The page brings in more style sheets than a document holds: this one is left out.", path);
                    return null;
                }

                if (Read(path) is not { } bytes) return null;
                var text = Encoding.UTF8.GetString(WithoutSourceMap(bytes.AsSpan(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0)));
                // The files a sheet names are written into its text, and its text into the document: they count once,
                // as the sheet. A sheet that is left out leaves nothing of them, in the count or among what was written in.
                var (written, inlined) = (_written, _inlined.ToArray());
                var css = Css(text, DirectoryOf(path), depth);
                _written = written;
                if (Data("text/css;charset=utf-8", Encoding.UTF8.GetBytes(css), path) is { } data) return data;
                _inlined.Clear();
                _inlined.UnionWith(inlined);
                return null;
            }
            finally
            {
                _importing.Remove(path);
            }
        }

        // The text of a style sheet with data in the place of the addresses it names: those of `url(...)` and of
        // `@import`, outside its comments and its strings. Everything else of it is kept as it is written.
        public string Css(string sheet, string directory, int depth)
        {
            var output = new StringBuilder(sheet.Length + 64);
            var index = 0;
            // How deep in the parentheses of an `image-set(` the place is: 0 outside one.
            var choices = 0;
            while (index < sheet.Length)
            {
                if ((index & 0xFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
                var character = sheet[index];
                if (character == '/' && index + 1 < sheet.Length && sheet[index + 1] == '*')
                {
                    var end = sheet.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    end = end < 0 ? sheet.Length : end + 2;
                    output.Append(sheet, index, end - index);
                    index = end;
                    continue;
                }

                if (character is '"' or '\'')
                {
                    var end = EndOfString(sheet, index);
                    // A string that stands among the choices of `image-set(` is the address of one of them.
                    if (choices == 1 && Unquote(sheet, index, end) is var choice && Local(directory, choice, "An image of the web is not written into the document.") is { } chosen
                        && File(chosen, choice) is { } picture)
                    {
                        output.Append("url(\"").Append(picture).Append("\")");
                    }
                    else
                    {
                        output.Append(sheet, index, end - index);
                    }

                    index = end;
                    continue;
                }

                if (choices == 0 && character is 'i' or 'I' && StartsWith(sheet, index, "image-set("))
                {
                    choices = 1;
                    output.Append(sheet, index, 10);
                    index += 10;
                    continue;
                }

                if (character == '@' && StartsWith(sheet, index, "@import"))
                {
                    var at = SkipBlank(sheet, index + 7);
                    (string? Address, int End) named = (null, at);
                    if (at < sheet.Length && sheet[at] is '"' or '\'')
                    {
                        var closed = EndOfString(sheet, at);
                        named = (Unquote(sheet, at, closed), closed);
                    }
                    else if (StartsWith(sheet, at, "url("))
                    {
                        named = Address(sheet, at + 4);
                    }

                    var (address, end) = named;
                    if (address is not null)
                    {
                        // What follows the address (the media, a layer, a condition) is kept: only the address changes.
                        if (Local(directory, address, "A style sheet of the web is not written into the document.") is { } path)
                        {
                            if (depth >= MaximumImportDepth) Problem("export.missing", "Style sheets import each other too deep: this one is left out.", path);
                            else if (Sheet(path, depth + 1) is { } data)
                            {
                                output.Append("@import url(\"").Append(data).Append("\")");
                                index = end;
                                continue;
                            }
                        }

                        output.Append(sheet, index, end - index);
                        index = end;
                        continue;
                    }
                }

                if (character is 'u' or 'U' && StartsWith(sheet, index, "url(") && (index == 0 || !IsNameCharacter(sheet[index - 1])))
                {
                    var (address, end) = Address(sheet, index + 4);
                    if (address is not null)
                    {
                        if (Local(directory, address, "A file of the web is not written into the document.") is { } path && File(path, address) is { } data) output.Append("url(\"").Append(data).Append("\")");
                        else output.Append(sheet, index, end - index);
                        index = end;
                        continue;
                    }
                }

                if (choices > 0)
                {
                    if (character == '(') choices++;
                    else if (character == ')') choices--;
                }

                output.Append(character);
                index++;
            }

            return output.ToString();
        }

        private static bool StartsWith(string text, int index, string value)
            => index >= 0 && index + value.Length <= text.Length && string.Compare(text, index, value, 0, value.Length, StringComparison.OrdinalIgnoreCase) == 0;

        private static bool IsNameCharacter(char character) => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' || character > 0x7F;

        private static int SkipSpace(string text, int index)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
            return index;
        }

        // The place after the white space and the comments that start at a place.
        private static int SkipBlank(string text, int index)
        {
            while (true)
            {
                index = SkipSpace(text, index);
                if (index + 1 >= text.Length || text[index] != '/' || text[index + 1] != '*') return index;
                var end = text.IndexOf("*/", index + 2, StringComparison.Ordinal);
                if (end < 0) return text.Length;
                index = end + 2;
            }
        }

        // The place after a string that starts at `start`: after its closing quote, or where its line ends.
        private static int EndOfString(string text, int start)
        {
            var quote = text[start];
            for (var index = start + 1; index < text.Length; index++)
            {
                var character = text[index];
                if (character == '\\')
                {
                    // A backslash takes the character after it, and an end of line of two characters as one.
                    index++;
                    if (index + 1 < text.Length && text[index] == '\r' && text[index + 1] == '\n') index++;
                    continue;
                }

                if (character == quote) return index + 1;
                if (character is '\n' or '\r') return index;
            }

            return text.Length;
        }

        // What a string holds, from its opening quote at `start` to `end`, the place after it.
        private static string Unquote(string text, int start, int end)
        {
            var last = end > start + 1 && text[end - 1] == text[start] ? end - 1 : end;
            return Unescape(text.AsSpan(start + 1, Math.Max(0, last - start - 1)));
        }

        // The address of `url(` whose content starts at `start`, and the place after its `)`; no address for what is not one.
        private static (string? Address, int End) Address(string text, int start)
        {
            var index = SkipSpace(text, start);
            if (index >= text.Length) return (null, start);
            string address;
            if (text[index] is '"' or '\'')
            {
                var end = EndOfString(text, index);
                address = Unquote(text, index, end);
                index = SkipSpace(text, end);
            }
            else
            {
                var from = index;
                while (index < text.Length && text[index] != ')' && !char.IsWhiteSpace(text[index]) && text[index] is not ('"' or '\'' or '('))
                {
                    if (text[index] == '\\')
                    {
                        index++;
                        // A character named by its number takes its digits, and one white space that ends them.
                        var digits = 0;
                        while (digits < 6 && index < text.Length && char.IsAsciiHexDigit(text[index]))
                        {
                            index++;
                            digits++;
                        }

                        if (digits > 0)
                        {
                            if (index < text.Length && char.IsWhiteSpace(text[index])) index++;
                            continue;
                        }
                    }

                    index++;
                }

                address = Unescape(text.AsSpan(from, Math.Min(index, text.Length) - from));
                index = SkipSpace(text, Math.Min(index, text.Length));
            }

            return index < text.Length && text[index] == ')' && address.Length > 0 ? (address, index + 1) : (null, start);
        }

        // A backslash before a character gives that character (a space, a parenthesis); before one to six hexadecimal
        // digits, the character of that number, with one white space after the digits that ends them.
        private static string Unescape(ReadOnlySpan<char> text)
        {
            if (!text.Contains('\\')) return text.ToString();
            var builder = new StringBuilder(text.Length);
            for (var index = 0; index < text.Length; index++)
            {
                if (text[index] != '\\' || index + 1 >= text.Length)
                {
                    builder.Append(text[index]);
                    continue;
                }

                index++;
                var digits = 0;
                while (digits < 6 && index + digits < text.Length && char.IsAsciiHexDigit(text[index + digits])) digits++;
                if (digits == 0)
                {
                    builder.Append(text[index]);
                    continue;
                }

                var value = int.Parse(text.Slice(index, digits), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
                builder.Append(value is 0 or > 0x10FFFF or (>= 0xD800 and <= 0xDFFF) ? "\uFFFD" : char.ConvertFromUtf32(value));
                index += digits - 1;
                if (index + 1 < text.Length && char.IsWhiteSpace(text[index + 1])) index++;
            }

            return builder.ToString();
        }
    }
}
