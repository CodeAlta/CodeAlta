using System.Text.Json;
using CodeAlta.Artifacts;

namespace CodeAlta.Plugins.Abstractions;

/// <summary>
/// A format a plugin exports artifacts to, for the people who do not have CodeAlta: a document, a picture, a deck.
/// </summary>
/// <remarks>
/// Return it from <see cref="PluginBase.GetArtifactExporters"/>. The host scans the artifact for secrets and asks the user
/// what has to be asked before it calls the exporter, and writes the file once the exporter ended.
/// </remarks>
public sealed record ArtifactExporterContribution
{
    /// <summary>Gets the id of the format, as <c>alta artifact export --format</c> takes it: 1 to 64 lowercase letters, digits and hyphens, such as <c>pdf</c>.</summary>
    public required string Id { get; init; }

    /// <summary>Gets the name of the format, such as <c>PDF document</c>.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Gets what the export keeps and what it loses, in a sentence; null for none.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the extension of the file, with its dot, such as <c>.pdf</c>.</summary>
    public required string FileExtension { get; init; }

    /// <summary>Gets the media type of the file, such as <c>application/pdf</c>.</summary>
    public required string MediaType { get; init; }

    /// <summary>Gets the ids of the types of artifact the exporter takes; empty for every type.</summary>
    public IReadOnlyList<string> Types { get; init; } = [];

    /// <summary>Gets what writes the export.</summary>
    public required IArtifactExporter Handler { get; init; }

    /// <summary>Gets a message that says why the contribution is not valid, or <see langword="null"/> when it is.</summary>
    /// <returns>The reason, in a sentence.</returns>
    public string? Validate()
    {
        if (!ArtifactName.IsValid(Id)) return "has an id that is not 1 to 64 lowercase letters, digits and hyphens";
        if (string.IsNullOrWhiteSpace(DisplayName) || DisplayName.Length > ArtifactTypeContribution.MaximumDisplayNameLength) return $"has no display name, or one longer than {ArtifactTypeContribution.MaximumDisplayNameLength} characters";
        if (FileExtension is not { Length: >= 2 and <= 16 } || FileExtension[0] != '.' || !FileExtension.Skip(1).All(static ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch)))
            return "has a file extension that is not a dot and lowercase letters or digits, such as .pdf";
        if (string.IsNullOrWhiteSpace(MediaType) || !MediaType.Contains('/') || MediaType.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch))) return "has no media type, such as application/pdf";
        if (Types is null || Types.Any(static type => !ArtifactManifest.IsTypeId(type))) return "names a type of artifact that is not the id of one";
        return Handler is null ? "has no handler" : null;
    }
}

/// <summary>What an exporter does.</summary>
/// <remarks>
/// A member added to this interface later comes with what it does by default, so that a plugin written before it still
/// compiles.
/// </remarks>
public interface IArtifactExporter
{
    /// <summary>Says whether an artifact can be exported: an exporter of pages takes a page, and may not take every page.</summary>
    /// <param name="context">The artifact.</param>
    /// <returns>Whether <see cref="ExportAsync"/> can write it.</returns>
    bool CanExport(ArtifactTypeContext context) => true;

    /// <summary>Writes the export of an artifact.</summary>
    /// <param name="context">The artifact, in a copy the exporter reads and does not change, and the options of the export.</param>
    /// <param name="output">The stream the file is written to.</param>
    /// <param name="cancellationToken">A token to cancel the export.</param>
    /// <returns>What the export could not keep, for the user to know; empty when it kept everything.</returns>
    ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken);
}

/// <summary>An artifact to export, as an exporter receives it.</summary>
/// <param name="Folder">The full path of a copy of the artifact, which the exporter reads and does not change.</param>
/// <param name="Manifest">The manifest of the artifact.</param>
public sealed record ArtifactExportContext(string Folder, ArtifactManifest Manifest)
{
    /// <summary>Gets the options the caller gave, as the exporter defines them; null for none.</summary>
    public JsonElement? Options { get; init; }

    /// <summary>Gets a value indicating whether the review record is part of the export.</summary>
    public bool IncludeReview { get; init; }
}
