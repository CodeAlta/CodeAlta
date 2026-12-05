using CodeAlta.Plugin.Acp;
using CodeAlta.Plugin.CodexCli;
using CodeAlta.Plugin.CopilotSdk;
using CodeAlta.Plugin.Git;
using CodeAlta.Plugin.Jira;
using CodeAlta.Plugin.Mcp;
using CodeAlta.Plugin.Mobile;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Node;

/// <summary>
/// The built-in plugins of a node: those that run without a window (Git, Jira, MCP, ACP, Codex CLI), as
/// <c>altacli</c> has them, the statistics of its sessions, and the page of the phones, which only a host that stays on
/// serves. The browser comes with its own part of the fleet.
/// </summary>
internal static class NodeBuiltInPlugins
{
    /// <summary>The id of the MCP plugin.</summary>
    public const string McpId = "mcp";

    /// <summary>The options of the MCP plugin of a node, which its sign-ins use too (<see cref="NodeSignIns"/>).</summary>
    /// <param name="root">The CodeAlta folder of the profile of the node; null for <c>~/.alta</c>.</param>
    /// <returns>The options.</returns>
    // No window shows the views of MCP Apps, and the skills of servers, whose load always asks, are left out until the node can
    // route the question to a person.
    internal static McpPluginOptions McpOptions(string? root) => new() { ShowsApps = false, LoadsSkills = false, CodeAltaRoot = root };

    private static BuiltInPluginDefinition Mcp(string? root) => new()
    {
        Id = McpId, DisplayName = "MCP",
        Description = "Connects CodeAlta to configured Model Context Protocol servers.",
        PluginType = typeof(McpPlugin), Factory = () => new McpPlugin(McpOptions(root)),
        Frontends = PluginFrontends.All | PluginFrontends.Cli,
    };

    /// <summary>The id of the Mobile plugin.</summary>
    public const string MobileId = "mobile";

    /// <summary>The folder of the files of the page of the phones, beside the application (<c>MobilePage.targets</c>).</summary>
    internal static string MobilePageRoot => Path.Combine(AppContext.BaseDirectory, "mobile-page");

    // Off until the owner of the node turns it on (altanode mobile on): it publishes the machine on a private network.
    private static BuiltInPluginDefinition Mobile { get; } = new()
    {
        Id = MobileId, DisplayName = "Mobile",
        Description = "The sessions of this machine on a phone, through Tailscale or Dev Tunnels.",
        EnabledByDefault = false, Frontends = PluginFrontends.Desktop | PluginFrontends.Node,
        PluginType = typeof(MobilePlugin), Factory = static () => new MobilePlugin(hasConversationIndex: false),
    };

    /// <summary>The id of the Statistics plugin.</summary>
    public const string StatisticsId = "statistics";

    /// <summary>The built-in plugins of a node whose sessions are in the state root of <paramref name="catalog"/>.</summary>
    /// <param name="catalog">The folders of the node.</param>
    /// <returns>The plugins: <see cref="All"/> and the Statistics plugin, which counts the sessions of the node.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="catalog"/> is null.</exception>
    public static IReadOnlyList<BuiltInPluginDefinition> For(CodeAlta.Catalog.CatalogOptions catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var journals = new CodeAlta.Agent.Runtime.FileSystemSessionJournalCatalog(new CodeAlta.Agent.Runtime.AgentRuntimePathLayout(catalog.StateRoot));
        return
        [
            // The MCP servers, their tokens and their caches of the node's own profile, also when it is not ~/.alta (--data-root).
            .. All.Select(plugin => plugin.Id == McpId ? Mcp(catalog.GlobalRoot) : plugin),
            new()
            {
                Id = StatisticsId, DisplayName = "Statistics",
                Description = "Keeps the statistics of the sessions of the node, which it publishes to the servers of its spaces.",
                PluginType = typeof(CodeAlta.Plugin.Statistics.StatisticsPlugin),
                Factory = () => CodeAlta.Plugin.Statistics.StatisticsPlugin.CreateForHost(journals),
                Frontends = PluginFrontends.All | PluginFrontends.Cli,
            },
            Mobile,
        ];
    }

    /// <summary>The built-in plugins of a node that need nothing of its folders.</summary>
    public static IReadOnlyList<BuiltInPluginDefinition> All { get; } =
    [
        new()
        {
            Id = "git", DisplayName = "Git",
            Description = "Exposes the GitHub, GitLab and Azure DevOps CLIs (gh, glab, az) to sessions when they are available.",
            PluginType = typeof(GitPlugin), Factory = static () => new GitPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        },
        Mcp(null),
        new()
        {
            Id = "jira", DisplayName = "Jira",
            Description = "The issues of a Jira project, for the projects whose configuration names one.",
            PluginType = typeof(JiraPlugin), Factory = static () => new JiraPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        },
        new()
        {
            Id = CodeAlta.Plugin.Artifacts.ArtifactsPlugin.Id, DisplayName = "Artifacts",
            Description = "Brings the page, the plain type of artifact: an HTML or Markdown page with its files.",
            PluginType = typeof(CodeAlta.Plugin.Artifacts.ArtifactsPlugin), Factory = static () => new CodeAlta.Plugin.Artifacts.ArtifactsPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        },
        new()
        {
            Id = CodeAlta.Plugin.DesignSystem.DesignSystemPlugin.Id, DisplayName = "Design System",
            Description = "Brings the design-system artifact type: W3C DTCG 2025.10 tokens, multi-mode themes, WCAG 2.2 AA audit, component specimens, and deck masters.",
            PluginType = typeof(CodeAlta.Plugin.DesignSystem.DesignSystemPlugin), Factory = static () => new CodeAlta.Plugin.DesignSystem.DesignSystemPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        },
        new()
        {
            Id = CodeAlta.Plugin.Slides.SlidesPlugin.Id, DisplayName = "Slides",
            Description = "Brings the slides artifact type: Markdown-first presentation decks with live stage editing, audience-safe presenting, and editable PPTX/PDF/HTML export.",
            PluginType = typeof(CodeAlta.Plugin.Slides.SlidesPlugin), Factory = static () => new CodeAlta.Plugin.Slides.SlidesPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        },
        new()
        {
            Id = AcpPlugin.PluginId, DisplayName = "ACP",
            Description = "Runs the agents of the Agent Client Protocol (ACP) as model providers.",
            PluginType = typeof(AcpPlugin), Factory = static () => new AcpPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        },
        new()
        {
            Id = CodexCliPlugin.PluginId, DisplayName = "Codex CLI",
            Description = "Runs OpenAI's Codex app-server as a model provider.",
            PluginType = typeof(CodexCliPlugin), Factory = static () => new CodexCliPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        },
        new()
        {
            Id = CopilotSdkPlugin.PluginId, DisplayName = "Copilot SDK",
            Description = "Runs the GitHub Copilot coding agent through its native SDK.",
            PluginType = typeof(CopilotSdkPlugin), Factory = static () => new CopilotSdkPlugin(),
            Frontends = PluginFrontends.All | PluginFrontends.Cli,
        },
    ];
}
