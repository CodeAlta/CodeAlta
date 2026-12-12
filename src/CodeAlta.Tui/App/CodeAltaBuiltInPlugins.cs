using CodeAlta.Catalog;
using CodeAlta.Plugin.Acp;
using CodeAlta.Plugin.Artifacts;
using CodeAlta.Plugin.DesignSystem;
using CodeAlta.Plugin.Slides;
using CodeAlta.Plugin.CodexCli;
using CodeAlta.Plugin.CopilotSdk;
using CodeAlta.Plugin.Git;
using CodeAlta.Plugin.Mcp;
using CodeAlta.Plugin.Jira;
using CodeAlta.Plugin.Statistics;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tui.App;

internal static class CodeAltaBuiltInPlugins
{
    public static IReadOnlyList<BuiltInPluginDefinition> All { get; } = CreateRegistry().GetDefinitions();

    private static BuiltInPluginRegistry CreateRegistry()
    {
        var registry = new BuiltInPluginRegistry();
        registry.Add(new BuiltInPluginDefinition
        {
            Id = "git",
            DisplayName = "Git",
            Description = SR.T("Adds an issue prompt picker for GitHub, GitLab and Azure DevOps repositories and exposes their CLIs (gh, glab, az) when available."),
            EnabledByDefault = true,
            PluginType = typeof(GitPlugin),
            Factory = static () => new GitPlugin(GitTerminalContributions.CreatePromptEditorContributions),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        });
        registry.Add(new BuiltInPluginDefinition
        {
            Id = "mcp",
            DisplayName = "MCP",
            Description = SR.T("Connects CodeAlta to configured Model Context Protocol servers."),
            EnabledByDefault = true,
            PluginType = typeof(McpPlugin),
            Factory = static () =>
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var config = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = Path.Combine(home, ".alta"), OtherToolEnvironment = Agent.OtherToolEnvironment.Process });
                return new McpPlugin(McpTerminalContributions.CreatePresentation, null,
                    new McpPluginOptions { ResolveCopilotFolder = () => config.CopilotMcpFolder(home) });
            },
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        });
        registry.Add(new BuiltInPluginDefinition
        {
            Id = "jira",
            DisplayName = "Jira",
            Description = SR.T("The issues of a Jira project, for the projects whose configuration names one."),
            EnabledByDefault = true,
            PluginType = typeof(JiraPlugin),
            Factory = static () => new JiraPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        });
        registry.Add(new BuiltInPluginDefinition
        {
            Id = ArtifactsPlugin.Id,
            DisplayName = SR.T("Artifacts"),
            Description = SR.T("Brings the page, the plain type of artifact: an HTML or Markdown page with its files."),
            EnabledByDefault = true,
            PluginType = typeof(ArtifactsPlugin),
            Factory = static () => new ArtifactsPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        });
        registry.Add(new BuiltInPluginDefinition
        {
            Id = DesignSystemPlugin.Id,
            DisplayName = SR.T("Design System"),
            Description = SR.T("Brings the design-system artifact type: W3C DTCG 2025.10 tokens, multi-mode themes, WCAG 2.2 AA audit, component specimens, and deck masters."),
            EnabledByDefault = true,
            PluginType = typeof(DesignSystemPlugin),
            Factory = static () => new DesignSystemPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        });
        registry.Add(new BuiltInPluginDefinition
        {
            Id = SlidesPlugin.Id,
            DisplayName = SR.T("Slides"),
            Description = SR.T("Brings the slides artifact type: Markdown-first presentation decks with live stage editing, audience-safe presenting, and editable PPTX/PDF/HTML export."),
            EnabledByDefault = true,
            PluginType = typeof(SlidesPlugin),
            Factory = static () => new SlidesPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        });
        registry.Add(new BuiltInPluginDefinition
        {
            Id = CodeAlta.Plugin.ArtifactDrives.ArtifactDrivesPlugin.Id,
            DisplayName = SR.T("Artifact drives"),
            Description = SR.T("Keeps artifacts in the drives of the user (Google Drive, Microsoft 365), in the part of a drive the user gave CodeAlta."),
            EnabledByDefault = true,
            PluginType = typeof(CodeAlta.Plugin.ArtifactDrives.ArtifactDrivesPlugin),
            Factory = static () => new CodeAlta.Plugin.ArtifactDrives.ArtifactDrivesPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        });
        registry.Add(new BuiltInPluginDefinition
        {
            Id = "statistics",
            DisplayName = SR.T("Statistics"),
            Description = SR.T("Projects transient per-turn and session statistics from normalized agent events."),
            EnabledByDefault = true,
            PluginType = typeof(StatisticsPlugin),
            Factory = static () => new StatisticsPlugin(StatisticsTerminalContributions.DecorateProjection),
        });
        registry.Add(new BuiltInPluginDefinition
        {
            Id = AcpPlugin.PluginId,
            DisplayName = "ACP",
            Description = SR.T("Runs the agents of the Agent Client Protocol (ACP) as model providers."),
            EnabledByDefault = true,
            PluginType = typeof(AcpPlugin),
            Factory = static () => new AcpPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        });
        registry.Add(new BuiltInPluginDefinition
        {
            Id = CodexCliPlugin.PluginId,
            DisplayName = "Codex CLI",
            Description = SR.T("Runs OpenAI's Codex app-server as a model provider."),
            EnabledByDefault = true,
            PluginType = typeof(CodexCliPlugin),
            Factory = static () => new CodexCliPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        });
        registry.Add(new BuiltInPluginDefinition
        {
            Id = CopilotSdkPlugin.PluginId,
            DisplayName = "Copilot SDK",
            Description = SR.T("Runs the GitHub Copilot coding agent through its native SDK."),
            EnabledByDefault = true,
            PluginType = typeof(CopilotSdkPlugin),
            Factory = static () =>
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var config = new CodeAltaConfigStore(new CatalogOptions { GlobalRoot = Path.Combine(home, ".alta"), OtherToolEnvironment = Agent.OtherToolEnvironment.Process });
                return new CopilotSdkPlugin { ResolveCopilotFolder = () => config.CopilotUserFolder(home) };
            },
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        });
        return registry;
    }
}
