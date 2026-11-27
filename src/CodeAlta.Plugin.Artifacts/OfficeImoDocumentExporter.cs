using System.Text;
using System.Text.RegularExpressions;
using CodeAlta.Artifacts;
using CodeAlta.Plugins.Abstractions;
using OfficeIMO;
using OfficeIMO.Html;
using OfficeIMO.Markdown;
using OfficeIMO.Word;
using OfficeIMO.Word.Html;
using OfficeIMO.Word.Markdown;

namespace CodeAlta.Plugin.Artifacts;

/// <summary>
/// Exports the page of an artifact as a Word document. A page of Markdown is written whole. Of an HTML page, the
/// headings, the text, the lists, the tables, the links and the images are kept; what a script draws and a layout made
/// with CSS are not, and the export says what was lost. Nothing is fetched from the web: only the files of the artifact
/// are read.
/// </summary>
public sealed partial class OfficeImoDocumentExporter : IArtifactExporter
{
    /// <summary>The id of the format.</summary>
    public const string FormatId = "docx";

    /// <summary>The most kinds of loss one export tells of.</summary>
    internal const int MaximumLosses = 24;

    /// <summary>Gets the contribution of the exporter.</summary>
    public static ArtifactExporterContribution Contribution { get; } = new()
    {
        Id = FormatId,
        DisplayName = "Word document",
        Description = "The page as a Word document: its headings, text, lists, tables, links and images. What a script draws and a layout made with CSS are not kept.",
        FileExtension = ".docx",
        MediaType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        Handler = new OfficeImoDocumentExporter(),
    };

    /// <summary>Tells whether an artifact has a page this format writes: its entry is an HTML or a Markdown document.</summary>
    /// <param name="context">The artifact.</param>
    /// <returns>Whether it can be exported.</returns>
    public bool CanExport(ArtifactTypeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var entry = context.Manifest.Entry ?? ArtifactContent.IndexDocument;
        return SingleHtmlArtifactExporter.IsHtml(entry) || ArtifactMarkdownPage.IsMarkdown(entry);
    }

    /// <inheritdoc />
    /// <exception cref="InvalidDataException">The entry of the artifact is not an HTML or a Markdown document that can be read.</exception>
    public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(output);
        var entry = context.Manifest.Entry ?? ArtifactContent.IndexDocument;
        var losses = new List<ArtifactProblem>();
        using var written = new MemoryStream();
        if (ArtifactMarkdownPage.IsMarkdown(entry))
        {
            if (ArtifactContent.Resolve(context.Folder, entry) is not { } file || ArtifactContent.Read(context.Folder, file) is not { } bytes)
                throw new InvalidDataException($"The page `{entry}` is not a file of the artifact that can be read.");
            var markdown = WithImages(Encoding.UTF8.GetString(bytes), context.Folder, entry, losses);
            var warnings = new List<string>();
            var options = new MarkdownWordExportOptions
            {
                // The images are in the text already, as data: the converter reads nothing from a disk or from the web.
                AllowLocalImages = false, AllowRemoteImages = false, AllowDataUriImages = true, OnWarning = warnings.Add,
            };
            using var word = MarkdownDocument.Parse(markdown, null).ToWord(options);
            word.Save(written);
            foreach (var warning in warnings.Distinct(StringComparer.Ordinal).Take(MaximumLosses)) losses.Add(new("export.lost", OneLine(warning)));
        }
        else if (SingleHtmlArtifactExporter.IsHtml(entry))
        {
            // The images are written into the page first: the converter keeps an image only when the page holds it.
            var page = SingleHtmlDocument.Build(context.Folder, entry, images: true);
            losses.AddRange(page.Problems);
            using var none = new HttpClient(new NoNetwork());
            var options = new HtmlWordExportOptions { BasePath = context.Folder, HttpClient = none };
            using var word = HtmlConversionDocument.Parse(page.Html, null).ToWord(options, out OfficeConversionReport report);
            word.Save(written);
            // What the document does not keep, one line per kind of loss, the gravest first.
            foreach (var kind in report.Diagnostics.GroupBy(static diagnostic => diagnostic.Code, StringComparer.Ordinal)
                         .OrderByDescending(static kind => kind.Max(static diagnostic => (int)diagnostic.Severity)).ThenByDescending(static kind => kind.Count()).Take(MaximumLosses))
            {
                var count = kind.Count();
                losses.Add(new("export.lost", OneLine($"{kind.First().Message}{(count > 1 ? $" ({count} times)" : string.Empty)}"), kind.Key));
            }
        }
        else
        {
            throw new InvalidDataException($"The entry of the artifact, `{entry}`, is not an HTML or a Markdown document: this format writes a page.");
        }

        written.Position = 0;
        await written.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        return losses;
    }

    // The Markdown with the images of the artifact it names written into it, as data: an image the artifact does not
    // hold, or one of the web, stays as it is named, and is a loss of the export.
    internal static string WithImages(string markdown, string folder, string entry, List<ArtifactProblem> losses)
    {
        var slash = entry.LastIndexOf('/');
        var directory = slash < 0 ? string.Empty : entry[..(slash + 1)];
        long total = 0;
        return MarkdownImage().Replace(markdown, match =>
        {
            var address = match.Groups["url"].Value;
            if (address.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return match.Value;
            if (address.Contains(':', StringComparison.Ordinal) || address.StartsWith("//", StringComparison.Ordinal))
            {
                losses.Add(new("export.external", "An image of the web is not written into the document.", address.Length > 200 ? address[..200] : address));
                return match.Value;
            }

            string path;
            try { path = Uri.UnescapeDataString(address.Split('#', '?')[0]); } catch (UriFormatException) { path = address; }
            path = (path.StartsWith('/') ? path.TrimStart('/') : directory + path).Replace('\\', '/');
            if (path.Split('/').Contains("..") || ArtifactContent.Resolve(folder, path) is not { } file || ArtifactContent.Read(folder, file) is not { } bytes
                || (total += bytes.Length) > SingleHtmlDocument.MaximumInlinedBytes)
            {
                losses.Add(new("export.missing", "An image the page names is not a file of the artifact that can be written into the document.", address));
                return match.Value;
            }

            return $"{match.Groups["open"].Value}data:{ArtifactContent.ContentTypeOf(path)};base64,{Convert.ToBase64String(bytes)}{match.Groups["close"].Value}";
        });
    }

    private static string OneLine(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length > 300 ? line[..300] + "…" : line;
    }

    // An image of Markdown: `![text](address "title")`.
    [GeneratedRegex("""(?<open>!\[[^\]\n]*\]\(\s*)(?<url>[^)\s]+)(?<close>(?:\s+"[^"\n]*")?\s*\))""", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownImage();

    // The converter is given a client that reaches nothing: an export reads the files of the artifact, never the web.
    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new HttpRequestException("An export reads nothing from the web."));
    }
}
