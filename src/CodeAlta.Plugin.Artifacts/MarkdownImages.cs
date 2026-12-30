using CodeAlta.Artifacts;
using OfficeIMO.Markdown;

namespace CodeAlta.Plugin.Artifacts;

/// <summary>
/// Gives the images of a page of Markdown the data of their files, in the page as the converter read it: after it,
/// every image of the page holds its data and no other image is left, so what makes a document of the page has no
/// address of an image to follow, on a disk or on a network. The text is read once, by the reader of the converter,
/// and the images are changed in what that reader made of it: no second reading of the text decides what an image is.
/// An image that is not written in (one of the web, one the artifact does not hold, one too many) becomes the text
/// that stands for it.
/// </summary>
internal static class MarkdownImages
{
    /// <summary>Gives the images of a page their data.</summary>
    /// <param name="document">The page, as it was read: it is changed.</param>
    /// <param name="folder">The folder of the artifact.</param>
    /// <param name="entry">The page, as a path inside the artifact: an address is read from its folder.</param>
    /// <param name="budget">The most characters of images the page holds, each use of an image counted.</param>
    /// <param name="lost">Told of each image that is not written in, and of what an image loses.</param>
    /// <param name="cancellationToken">A token to stop.</param>
    /// <exception cref="InvalidDataException">An image of the page could not be given its data, nor made text.</exception>
    internal static void Embed(MarkdownDocument document, string folder, string entry, long budget, Action<ArtifactProblem> lost, CancellationToken cancellationToken = default)
    {
        var work = new Work(folder, SingleHtmlDocument.DirectoryOf(entry), budget, lost, cancellationToken);
        // The images that stand alone, wherever a block holds blocks.
        document.Rewrite(new Blocks(work));
        // The images in a text: of a paragraph, a heading, a cell, a link.
        foreach (var inlines in document.Descendants().OfType<InlineSequence>().ToArray())
        {
            if (inlines.Nodes.Any(static node => node is ImageInline or ImageLinkInline)) inlines.ReplaceItems(inlines.Nodes.Select(work.Inline).ToArray());
        }

        // The converter looks for the file of an image it is given the address of: an image the changes above did not
        // reach stops the export, rather than be looked for.
        foreach (var node in document.Descendants())
        {
            if (Unembedded(node)) throw new InvalidDataException("An image of the page could not be given its data: the page is not written as a Word document.");
        }
    }

    /// <summary>Tells whether a part of a page is an image that names an address: one that does not hold its data.</summary>
    internal static bool Unembedded(MarkdownObject node) => node switch
    {
        ImageBlock image => !IsData(image.Path) || (!string.IsNullOrEmpty(image.PictureFallbackPath) && !IsData(image.PictureFallbackPath)) || image.PictureSources.Count > 0,
        ImageInline image => !IsData(image.Src),
        ImageLinkInline => true,
        _ => false,
    };

    private static bool IsData(string? address) => address is not null && address.StartsWith("data:", StringComparison.OrdinalIgnoreCase);

    private sealed class Blocks(Work work) : MarkdownRewriter
    {
        protected override IMarkdownBlock RewriteCurrentBlock(IMarkdownBlock block) => block is ImageBlock image ? work.Block(image) : base.RewriteCurrentBlock(block);
    }

    private sealed class Work(string folder, string directory, long budget, Action<ArtifactProblem> lost, CancellationToken cancellationToken)
    {
        private long _written;

        // An image that stands alone, with its data; or the text that stands for it.
        public IMarkdownBlock Block(ImageBlock image)
        {
            if (Source(image.Path) is not { } data)
            {
                var text = TextOf(image.PlainAltText, image.AltText);
                if (!string.IsNullOrEmpty(image.Caption)) text = text.Length == 0 ? image.Caption : $"{text}: {image.Caption}";
                var inlines = new InlineSequence();
                return new ParagraphBlock(string.IsNullOrEmpty(image.Hyperlink) ? inlines.Text(text) : inlines.Link(text.Length == 0 ? image.Hyperlink : text, image.Hyperlink, image.LinkTitle, null, null));
            }

            Unlinked(image.Hyperlink);
            // The image is made again from what it shows: what else it named (another file for another screen) is not kept.
            return new ImageBlock(data, image.AltText, image.Title, image.Width, image.Height, null, null, null, null, image.PlainAltText) { Caption = image.Caption };
        }

        // An image in a text, with its data; or the text that stands for it. Anything else is kept as it is.
        public IMarkdownInline Inline(IMarkdownInline node)
        {
            switch (node)
            {
                case ImageInline image:
                    return Source(image.Src) is { } data ? new ImageInline(image.AltText, data, image.Title, image.PlainAltText) : new MarkdownTextRun(TextOf(image.PlainAltText, image.AltText));
                case ImageLinkInline image:
                    if (Source(image.ImageUrl) is not { } linked)
                    {
                        var text = TextOf(image.PlainAltText, image.AltText);
                        return new LinkInline(text.Length == 0 ? image.Hyperlink : text, image.Hyperlink, image.LinkTitle, null, null);
                    }

                    Unlinked(image.Hyperlink);
                    return new ImageInline(image.AltText, linked, image.Title, image.PlainAltText);
                default:
                    return node;
            }
        }

        // The converter writes an image that is a link as its link alone: the image is kept, and the link is said.
        private void Unlinked(string? link)
        {
            if (!string.IsNullOrEmpty(link)) lost(new("export.docx.image-link", "An image that is a link is written without its link.", Short(link)));
        }

        private static string TextOf(string? plain, string? written) => !string.IsNullOrEmpty(plain) ? plain : written ?? string.Empty;

        private static string Short(string address) => address.Length > 200 ? address[..200] : address;

        // The data an image is shown from: the data the page holds already, or the file of the artifact its address
        // names. Each use is counted. Null, and said, for what is no image of the artifact and for one too many.
        private string? Source(string? address)
        {
            cancellationToken.ThrowIfCancellationRequested();
            address = address?.Trim() ?? string.Empty;
            if (IsData(address))
            {
                if (_written + address.Length > budget)
                {
                    lost(new("export.tooLarge", "The images of the page are more than a document holds: this one is left out.", address[..Math.Min(address.Length, 48)]));
                    return null;
                }

                _written += address.Length;
                return address;
            }

            var shown = Short(address);
            // An address with a scheme, a host or a root is one of the web or of a computer: never one of the artifact.
            if (address.Contains(':', StringComparison.Ordinal) || address.StartsWith("//", StringComparison.Ordinal) || address.StartsWith('\\'))
            {
                lost(new("export.external", "An image that is not a file of the artifact is not written into the document.", shown));
                return null;
            }

            // What cannot fit is not read at all.
            if (SingleHtmlDocument.Combine(directory, address) is not { } path || !ArtifactContent.ContentTypeOf(path).StartsWith("image/", StringComparison.Ordinal)
                || ArtifactContent.Resolve(folder, path) is not { } file || !string.Equals(file.Path, path, StringComparison.Ordinal) || new FileInfo(file.FullPath) is not { Exists: true, Length: var length })
            {
                lost(new("export.missing", "An image the page names is not an image of the artifact.", shown));
                return null;
            }

            var written = ((length + 2) / 3 * 4) + 32;
            if (_written + written > budget || ArtifactContent.Read(folder, file) is not { } bytes)
            {
                lost(new("export.tooLarge", "The images of the page are more than a document holds: this one is left out.", shown));
                return null;
            }

            _written += written;
            return $"data:{ArtifactContent.ContentTypeOf(path).Replace(" ", string.Empty, StringComparison.Ordinal)};base64,{Convert.ToBase64String(bytes)}";
        }
    }
}
