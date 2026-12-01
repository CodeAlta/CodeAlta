using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.DesignSystem;

/// <summary>
/// Built-in plugin that brings the <c>design-system</c> artifact type (W3C DTCG 2025.10 tokens, deterministic CSS and
/// multi-page artboard specimen compiler, WCAG 2.2 AA + advisory APCA auditor, and typed exporters).
/// </summary>
[Plugin(Id, DisplayName = "Design System", Description = "Brings the design-system artifact type: W3C DTCG 2025.10 tokens, multi-mode themes, WCAG 2.2 AA contrast audit, Shadow-DOM component specimens, deck masters, and typed exporters.", Frontends = PluginFrontends.All | PluginFrontends.Cli)]
public sealed class DesignSystemPlugin : PluginBase
{
    /// <summary>The id of the plugin.</summary>
    public const string Id = "design-system";

    /// <inheritdoc />
    public override IEnumerable<ArtifactTypeContribution> GetArtifactTypes() => [DesignSystemArtifactType.Contribution];

    /// <inheritdoc />
    public override IEnumerable<ArtifactExporterContribution> GetArtifactExporters() => DesignSystemExporters.All;
}
