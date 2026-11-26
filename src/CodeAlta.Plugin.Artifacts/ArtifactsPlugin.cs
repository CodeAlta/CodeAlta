using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Artifacts;

/// <summary>
/// Built-in plugin that brings the plain type of artifact, the page, on the contracts every plugin writes a type
/// against: what it does, another plugin can do for a type of its own.
/// </summary>
[Plugin(Id, DisplayName = "Artifacts", Description = "Brings the page, the plain type of artifact: an HTML or Markdown page with its files.", Frontends = PluginFrontends.All | PluginFrontends.Cli)]
public sealed class ArtifactsPlugin : PluginBase
{
    /// <summary>The id of the plugin.</summary>
    public const string Id = "artifacts";

    /// <inheritdoc />
    public override IEnumerable<ArtifactTypeContribution> GetArtifactTypes() => [PageArtifactType.Contribution];

    /// <inheritdoc />
    public override IEnumerable<ArtifactExporterContribution> GetArtifactExporters() => [ZipArtifactExporter.Contribution];
}
