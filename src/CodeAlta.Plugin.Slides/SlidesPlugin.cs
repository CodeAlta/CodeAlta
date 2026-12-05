using CodeAlta.Plugin.Slides.Export;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Slides;

/// <summary>
/// Built-in plugin that brings the <c>slides</c> artifact type: Git-friendly single/split/hybrid Markdown decks,
/// deterministic compilation, round-trip byte-span patching, and pure C# OpenXML/PDF/HTML exporters.
/// </summary>
[Plugin(Id, DisplayName = "Slides", Description = "Brings the slides artifact type: Markdown-first presentation decks with live stage editing, audience-safe presenting, and editable PPTX/PDF/HTML export.", Frontends = PluginFrontends.All | PluginFrontends.Cli)]
public sealed class SlidesPlugin : PluginBase
{
    /// <summary>The id of the plugin.</summary>
    public const string Id = "slides";

    /// <inheritdoc />
    public override IEnumerable<ArtifactTypeContribution> GetArtifactTypes() => [SlidesArtifactType.Contribution];

    /// <inheritdoc />
    public override IEnumerable<ArtifactExporterContribution> GetArtifactExporters() => SlidesExporters.PluginExporters;
}
