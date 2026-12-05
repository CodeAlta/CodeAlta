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
    /// <summary>
    /// Gets the id of the format, as <c>alta artifact export --format</c> takes it, written as the id of a type is: a plain
    /// id for a format of the application (<c>pdf</c>), the id of its plugin before a dot for any other (<c>acme.epub</c>).
    /// </summary>
    public required string Id { get; init; }

    /// <summary>Gets the name of the format, such as <c>PDF document</c>.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Gets what the export keeps and what it loses, in a sentence; null for none.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the extension of the file, with its dot, such as <c>.pdf</c> or <c>.alta-artifact.zip</c>.</summary>
    public required string FileExtension { get; init; }

    /// <summary>Gets the media type of the file, such as <c>application/pdf</c>.</summary>
    public required string MediaType { get; init; }

    /// <summary>Gets the ids of the types of artifact the exporter takes; empty for every type.</summary>
    public IReadOnlyList<string> Types { get; init; } = [];

    /// <summary>Gets a JSON Schema, as text, of the options of the export (<see cref="ArtifactExportContext.Options"/>), or <see langword="null"/> for an export without options.</summary>
    public string? OptionsSchema { get; init; }

    /// <summary>Gets what writes the export.</summary>
    public required IArtifactExporter Handler { get; init; }

    /// <summary>
    /// Gets an optional binder used by generic shared document exporters (<c>docx</c>, <c>pptx</c>, <c>pdf</c>) when
    /// an artifact type implements <see cref="IArtifactDocumentSource"/>. Returning <see langword="null"/> indicates
    /// the document source declined this format for that type.
    /// </summary>
    public Func<IArtifactDocumentSource, ArtifactExporterContribution?>? BindDocumentSource { get; init; }

    /// <summary>Gets a message that says why the contribution is not valid, or <see langword="null"/> when it is.</summary>
    /// <returns>The reason, in a sentence.</returns>
    public string? Validate()
    {
        if (!ArtifactManifest.IsTypeId(Id)) return "has an id that is not lowercase letters, digits and hyphens, with one dot after the id of its plugin, such as acme.epub";
        if (ArtifactTypeContribution.NameProblem(DisplayName) is { } problem) return problem;
        // One or more parts, each a dot and lowercase letters, digits or hyphens: `.pdf`, `.alta-artifact.zip`.
        if (FileExtension is not { Length: >= 2 and <= 32 } || !FileExtension.Split('.') .Skip(1).All(static part => part.Length > 0 && part.All(static ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch == '-')) || FileExtension[0] != '.')
            return "has a file extension that is not a dot and lowercase letters, digits or hyphens, such as .pdf";
        if (ArtifactTypeContribution.SchemaProblem(OptionsSchema) is { } schema) return "has options whose schema " + schema;
        // A type, a slash and a subtype, each of the characters a media type is written with.
        if (MediaType?.Split('/') is not [{ Length: > 0 } type, { Length: > 0 } subtype] || !(type + subtype).All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '+' or '_')) return "has no media type, such as application/pdf";
        if (Types is null || Types.Any(static type => !ArtifactManifest.IsTypeId(type))) return "names a type of artifact that is not the id of one";
        return Handler is null ? "has no handler" : null;
    }
}

/// <summary>What an exporter does.</summary>
/// <remarks>
/// <para>
/// The stream is the host's: an exporter writes it and does not close it. It receives a copy of the artifact that holds
/// what the export may hold and nothing else: without the review record unless the export carries it. An export that
/// is canceled, or that fails, leaves nothing: the host writes the file once the exporter ended.
/// </para>
/// <para>
/// A member added to this interface later comes with what it does by default, so that a plugin written before it still
/// compiles.
/// </para>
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
    /// <returns>What the export could not keep, each as a problem that is a loss and not a refusal, for the user to know; empty when it kept everything.</returns>
    ValueTask<IReadOnlyList<ArtifactProblem>> ExportAsync(ArtifactExportContext context, Stream output, CancellationToken cancellationToken);
}

/// <summary>Progress reported by an <see cref="IArtifactExporter"/> while an export runs.</summary>
/// <param name="Message">Short status message shown to the user, such as <c>Measuring slide 12 of 38</c>.</param>
/// <param name="Completed">Completed units of work when known; null when indeterminate.</param>
/// <param name="Total">Total units of work when known and positive; null when indeterminate.</param>
public sealed record ArtifactExportProgress(string Message, int? Completed = null, int? Total = null);

/// <summary>An artifact to export, as an exporter receives it.</summary>
/// <param name="Folder">The full path of a copy of the artifact, which the exporter reads and does not change.</param>
/// <param name="Manifest">The manifest of the artifact.</param>
public sealed record ArtifactExportContext(string Folder, ArtifactManifest Manifest)
{
    /// <summary>Gets the options the caller gave, as the exporter defines them; null for none.</summary>
    public JsonElement? Options { get; init; }

    /// <summary>Gets a value indicating whether the review record is part of the export.</summary>
    public bool IncludeReview { get; init; }

    /// <summary>Gets an optional callback that receives progress updates while the export runs; null when the caller does not track progress.</summary>
    public Action<ArtifactExportProgress>? ReportProgress { get; init; }
}
