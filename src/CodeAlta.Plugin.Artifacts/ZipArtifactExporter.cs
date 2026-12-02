using CodeAlta.Artifacts;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Artifacts;

/// <summary>
/// Exports an artifact, of any type, as the zip another CodeAlta opens: its files as they are, with its review when the
/// export carries it.
/// </summary>
public sealed class ZipArtifactExporter : IArtifactExporter
{
    /// <summary>The id of the format.</summary>
    public const string FormatId = "zip";

    /// <summary>Gets the contribution of the exporter.</summary>
    public static ArtifactExporterContribution Contribution { get; } = new()
    {
        Id = FormatId,
        DisplayName = "CodeAlta artifact",
        Description = "The artifact whole, in one file that another CodeAlta opens and installs.",
        FileExtension = ArtifactArchive.FileSuffix,
        MediaType = "application/zip",
        Handler = new ZipArtifactExporter(),
    };

    /// <inheritdoc />
    /// <exception cref="InvalidDataException">The artifact holds what an artifact does not.</exception>
    public ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(output);
        var packed = ArtifactArchive.Pack(context.Folder, output, context.IncludeReview);
        if (!packed.Succeeded) throw new InvalidDataException("The artifact cannot be packed: " + string.Join(" ", packed.Problems.Take(5).Select(static problem => problem.Message)));
        return new(Array.Empty<ArtifactProblem>());
    }
}
