using CodeAlta.Artifacts.Export;
using CodeAlta.Plugin.Slides.Export;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Slides;

public sealed partial class SlidesArtifactType
{
    /// <inheritdoc />
    public ArtifactDocumentFormatInfo? Describe(ArtifactDocumentFormat format) => format switch
    {
        ArtifactDocumentFormat.Pptx => new ArtifactDocumentFormatInfo
        {
            DisplayName = "PowerPoint deck",
            Description = "Browser-measured native editable slides (titles, text, tables, masters, and optional speaker notes) with pure-C# fallback when Chromium is absent.",
            OptionsSchema = SlidesPptxExporter.OptionsSchema,
        },
        ArtifactDocumentFormat.Docx => new ArtifactDocumentFormatInfo
        {
            DisplayName = "Word document",
            Description = "Browser-measured landscape Word slides (1 slide per page with native editable text, tables, charts, and pictures, or exact visual-copy pages) and optional speaker notes.",
            OptionsSchema = SlidesDocxExporter.OptionsSchema,
        },
        ArtifactDocumentFormat.Pdf => new ArtifactDocumentFormatInfo
        {
            DisplayName = "PDF slides",
            Description = "Zero-margin vector PDF matching the deck canvas aspect ratio, stripping speaker notes and skipped slides by default.",
            OptionsSchema = SlidesPdfExporter.OptionsSchema,
        },
        _ => null,
    };

    /// <inheritdoc />
    public ValueTask<ArtifactExportDocument> PrepareAsync(
        ArtifactDocumentFormat format,
        ArtifactExportContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        return format switch
        {
            ArtifactDocumentFormat.Pptx => SlidesPptxExporter.PrepareDocumentAsync(context, cancellationToken),
            ArtifactDocumentFormat.Docx => SlidesDocxExporter.PrepareDocumentAsync(context, cancellationToken),
            ArtifactDocumentFormat.Pdf => new ValueTask<ArtifactExportDocument>(SlidesPdfExporter.PreparePrintHtml(context, cancellationToken)),
            _ => throw new InvalidDataException($"Slides does not support document export format `{format}`."),
        };
    }
}
