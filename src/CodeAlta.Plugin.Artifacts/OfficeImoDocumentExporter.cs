using System.Text;
using CodeAlta.Artifacts;
using CodeAlta.Artifacts.Export;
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
/// with CSS are not, and the export says what was lost. Nothing is fetched from the web and the converter reads no file
/// by itself: the images of the artifact are given to it in the text.
/// </summary>
public sealed class OfficeImoDocumentExporter : IArtifactExporter, IArtifactFlowDocxBackend
{
    /// <summary>The id of the format.</summary>
    public const string FormatId = "docx";

    /// <summary>The most things one export says it lost.</summary>
    internal const int MaximumLosses = 48;

    /// <summary>The most characters of images written into the text a document is made from.</summary>
    internal const long MaximumImageCharacters = 64L * 1024 * 1024;

    /// <summary>Gets the shared reflowable DOCX backend supplied to <see cref="ArtifactDocumentExportEngine"/>.</summary>
    internal static IArtifactFlowDocxBackend FlowBackend { get; } = new OfficeImoDocumentExporter();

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

    /// <inheritdoc />
    public bool CanExportFlow(string entry)
        => SingleHtmlArtifactExporter.IsHtml(entry) || ArtifactMarkdownPage.IsMarkdown(entry);

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ArtifactProblem>> ExportFlowAsync(string folder, string entry, Stream output, CancellationToken cancellationToken)
        => ExportAsync(new ArtifactExportContext(folder, new ArtifactManifest { Id = "00000000-0000-0000-0000-000000000000", Type = "page", Entry = entry }), output, cancellationToken);

    /// <summary>Tells whether an artifact has a page this format writes: its entry is an HTML or a Markdown document.</summary>
    /// <param name="context">The artifact.</param>
    /// <returns>Whether it can be exported.</returns>
    public bool CanExport(ArtifactTypeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var entry = context.Manifest.Entry ?? ArtifactContent.IndexDocument;
        return CanExportFlow(entry);
    }

    /// <inheritdoc />
    /// <exception cref="InvalidDataException">The entry of the artifact is not an HTML or a Markdown document that can be read, or it could not be made a Word document.</exception>
    public async ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(output);
        var entry = context.Manifest.Entry ?? ArtifactContent.IndexDocument;
        var markdown = ArtifactMarkdownPage.IsMarkdown(entry);
        if (!markdown && !SingleHtmlArtifactExporter.IsHtml(entry))
            throw new InvalidDataException($"The entry of the artifact, `{entry}`, is not an HTML or a Markdown document: this format writes a page.");
        var losses = new Losses();
        // A package is written where it can be read back: straight to the file of the export, or through memory.
        var target = output.CanSeek && output.CanRead ? output : new MemoryStream();
        try
        {
            if (markdown) WriteMarkdown(context.Folder, entry, target, losses, cancellationToken);
            else WriteHtml(context.Folder, entry, target, losses, cancellationToken);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or InvalidDataException or IOException or UnauthorizedAccessException or OutOfMemoryException))
        {
            // What the converter refuses of a page is a page that cannot be written in this format, said as that.
            throw new InvalidDataException($"The page could not be written as a Word document: {OneLine(exception.Message)}", exception);
        }

        if (!ReferenceEquals(target, output))
        {
            await using (target.ConfigureAwait(false))
            {
                target.Position = 0;
                await target.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
            }
        }

        return losses.All;
    }

    private static void WriteMarkdown(string folder, string entry, Stream target, Losses losses, CancellationToken cancellationToken)
    {
        if (ArtifactContent.Resolve(folder, entry) is not { } file || ArtifactContent.Read(folder, file) is not { } bytes)
            throw new InvalidDataException($"The page `{entry}` is not a file of the artifact that can be read.");
        // The page is read once, and the document is made from what was read. An image stays in the text of its line:
        // read as a block of its own, an image at the start of a line would take the place of the whole line.
        using var page = MarkdownDocument.Parse(Encoding.UTF8.GetString(bytes.AsSpan(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0)), new MarkdownLoadOptions { StandaloneImageBlocks = false });
        MarkdownImages.Embed(page, folder, entry, MaximumImageCharacters, losses.Add, cancellationToken);
        OfficeConversionReport? report = null;
        var options = new MarkdownWordExportOptions
        {
            // The images of the page hold their data now, and no other image is left in it: the converter, which
            // looks for the file of an image it is given the address of, is given none.
            ImageSources = new OfficeImageSourcePolicy { IncludeLocalFiles = false, IncludeRemoteImages = false, IncludeDataUris = true },
            FallbackRemoteImagesToHyperlinks = false,
            OnReport = value => report = value,
        };
        cancellationToken.ThrowIfCancellationRequested();
        using var word = page.ToWord(options, cancellationToken);
        word.Save(target);
        if (report is not null) Report(report, folder, losses);
    }

    private static void WriteHtml(string folder, string entry, Stream target, Losses losses, CancellationToken cancellationToken)
    {
        // The images are written into the page first: the converter keeps an image only when the page holds it, and
        // nothing else of the page changes.
        var page = SingleHtmlDocument.Build(folder, entry, imagesOnly: true, MaximumImageCharacters, cancellationToken);
        foreach (var problem in page.Problems) losses.Add(problem);
        using var none = new HttpClient(new NoNetwork());
        // The profile of the library for a page nobody vouches for (an image only when the page holds it as data, no
        // linked style sheet, bounds on what it reads and decodes), with a client that reaches nothing and no folder to read from.
        // Parse with HighFidelityPrint so @media print rules apply (e.g. showing all slides in a deck with page breaks
        // and hiding screen-only HUD overlays) and editable-layout projection runs in paged mode instead of exceeding
        // continuous image surface dimensions on long multi-page documents.
        var parseOptions = HtmlLoadOptions.UntrustedDefaults;
        parseOptions.Profile = HtmlConversionProfile.HighFidelityPrint;
        var parsed = HtmlConversionDocument.Parse(page.Html, parseOptions);
        OfficeConversionReport? report = null;
        var options = HtmlWordExportOptions.UntrustedDefaults;
        options.HttpClient = none;
        options.OnReport = value => report = value;
        cancellationToken.ThrowIfCancellationRequested();
        WordDocument word;
        try
        {
            word = parsed.ToWord(options, cancellationToken);
        }
        catch (Exception ex) when (options.ImportEditableLayoutRegions && ex is InvalidOperationException or OfficeLimitExceededException && IsLayoutProjectionLimitFailure(ex))
        {
            // A page whose positioned/paged layout still exceeds the layout engine's surface or page-count bounds
            // converts cleanly in semantic document flow when editable layout projection is disabled.
            var fallback = HtmlWordExportOptions.UntrustedDefaults;
            fallback.HttpClient = none;
            fallback.ImportEditableLayoutRegions = false;
            fallback.OnReport = value => report = value;
            word = parsed.ToWord(fallback, cancellationToken);
            losses.Add(new("export.docx.layout-simplified",
                "Positioned or floating CSS layout exceeded Word layout projection bounds and was converted in semantic document flow."));
        }

        using (word)
        {
            cancellationToken.ThrowIfCancellationRequested();
            word.Save(target);
        }
        if (report is not null) Report(report, folder, losses);
    }

    private static bool IsLayoutProjectionLimitFailure(Exception exception)
        => exception.Message.Contains("maximum image surface dimensions", StringComparison.OrdinalIgnoreCase)
           || exception.Message.Contains("maximum page count", StringComparison.OrdinalIgnoreCase);

    // What the document does not keep, one line per kind of loss, the gravest first. A message of the converter names
    // no folder of this computer.
    private static void Report(OfficeConversionReport report, string folder, Losses losses)
    {
        foreach (var kind in report.Diagnostics.GroupBy(static diagnostic => diagnostic.Code, StringComparer.Ordinal)
                     .OrderByDescending(static kind => kind.Max(static diagnostic => (int)diagnostic.Severity)).ThenByDescending(static kind => kind.Count()))
        {
            var count = kind.Count();
            var message = (kind.First().Message ?? string.Empty).Replace(folder, "(the artifact)", StringComparison.OrdinalIgnoreCase)
                .Replace(Environment.CurrentDirectory, "(a folder)", StringComparison.OrdinalIgnoreCase);
            losses.Add(new("export.docx." + CodeOf(kind.Key), OneLine($"{message}{(count > 1 ? $" ({count} times)" : string.Empty)}")));
        }
    }

    // The code of a loss from the code the converter gives it: lowercase letters, digits and hyphens.
    private static string CodeOf(string? code)
    {
        var builder = new StringBuilder();
        foreach (var character in code ?? string.Empty)
        {
            if (builder.Length == 48) break;
            var lower = char.ToLowerInvariant(character);
            builder.Append(lower is (>= 'a' and <= 'z') or (>= '0' and <= '9') ? lower : '-');
        }

        return builder.Length == 0 ? "lost" : builder.ToString();
    }

    private static string OneLine(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length > 300 ? line[..300] + "…" : line;
    }

    // What an export lost, each thing once and no more than a person reads.
    private sealed class Losses
    {
        private readonly HashSet<(string, string?)> _said = [];

        public List<ArtifactProblem> All { get; } = [];

        public void Add(ArtifactProblem loss)
        {
            if (All.Count < MaximumLosses && _said.Add((loss.Code, loss.Path))) All.Add(loss);
        }
    }

    // The converter is given a client that reaches nothing: an export reads the files of the artifact, never the web.
    private sealed class NoNetwork : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new HttpRequestException("An export reads nothing from the web."));
    }
}
