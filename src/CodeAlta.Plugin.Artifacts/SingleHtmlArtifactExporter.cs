using CodeAlta.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Artifacts;

/// <summary>
/// Exports the page of an artifact as one HTML file that opens without CodeAlta, without its folder and without a
/// network: the style sheets, the scripts, the images and the fonts the page names are written into it as data, and the
/// file reaches nothing else. What one file cannot hold is said as what the export lost.
/// </summary>
public sealed class SingleHtmlArtifactExporter : IArtifactExporter
{
    /// <summary>The id of the format.</summary>
    public const string FormatId = "html";

    /// <summary>Gets the contribution of the exporter.</summary>
    public static ArtifactExporterContribution Contribution { get; } = new()
    {
        Id = FormatId,
        DisplayName = "Single HTML file",
        Description = "The page in one HTML file that opens in any web browser, without a network: its styles, its scripts and its images are written into it. Its scripts run when it is opened, as in any web page.",
        FileExtension = ".html",
        MediaType = "text/html",
        Handler = new SingleHtmlArtifactExporter(),
    };

    /// <summary>Tells whether an artifact has a page this format writes: its entry is an HTML document.</summary>
    /// <param name="context">The artifact.</param>
    /// <returns>Whether it can be exported.</returns>
    public bool CanExport(ArtifactTypeContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return IsHtml(context.Manifest.Entry ?? ArtifactContent.IndexDocument);
    }

    /// <inheritdoc />
    /// <exception cref="InvalidDataException">The entry of the artifact is not an HTML document that can be read.</exception>
    public ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(output);
        var entry = context.Manifest.Entry ?? ArtifactContent.IndexDocument;
        if (!IsHtml(entry)) throw new InvalidDataException($"The entry of the artifact, `{entry}`, is not an HTML document: this format writes an HTML page.");
        var document = SingleHtmlDocument.Build(context.Folder, entry, cancellationToken: cancellationToken);
        document.WriteTo(output);
        return new(document.Problems);
    }

    internal static bool IsHtml(string path)
        => path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
}
