using CodeAlta.Agent;
using CodeAlta.Plugin.Mcp;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests;

public sealed partial class McpRuntimeServiceTests
{
    [TestMethod]
    public async Task RequiredServers_ThatStart_PassTheCheck_AndTheOthersAreNamedWithTheirReason()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(_home.Path, "tiny", logPath: null, global: true);
        WriteTinyServerConfig(project.Path, "off", logPath: null);
        WriteProjectPolicy(project.Path, """
            [plugins.mcp.servers.tiny]
            required = true

            [plugins.mcp.servers.off]
            required = true
            enabled = false

            [plugins.mcp.servers.ghost]
            required = true

            [plugins.mcp.servers.optional]
            required = false
            """);
        await using var plugin = new McpPlugin(createPresentation: null, _home.Path);

        CollectionAssert.AreEqual(new[] { "ghost", "off", "tiny" }, plugin.GetRequiredServers(project.Path).ToArray());
        var failures = await plugin.CheckRequiredServersAsync(project.Path, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "ghost", "off" }, failures.Select(static failure => failure.Server).ToArray(), string.Join(Environment.NewLine, failures));
        Assert.AreEqual("server_not_found", failures[0].Code);
        Assert.AreEqual("server_disabled", failures[1].Code);
        Assert.AreEqual(0, (await plugin.CheckRequiredServersAsync(null, CancellationToken.None)).Count, "The user's configuration requires nothing.");
    }

    [TestMethod]
    public async Task GlobalConfigContent_IsThePolicyOfTheUser_InPlaceOfItsFile()
    {
        var globalPath = McpPolicyWriter.GetGlobalPolicyPath(_home.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(globalPath)!);
        File.WriteAllText(globalPath, "[plugins.mcp.servers.tiny]\nenabled = true\n");
        // What a host lays over the file (altacli -c plugins.mcp.servers.tiny.enabled=false) is what the plugin reads.
        var content = "[plugins.mcp.servers.tiny]\nenabled = false\nrequired = true\n";
        await using var plugin = new McpPlugin(createPresentation: null, _home.Path, new McpPluginOptions { GlobalConfigContent = () => content });

        Assert.IsFalse(plugin.ConfigCache.LoadPolicy(globalPath, null).Servers["tiny"].Enabled!.Value);
        CollectionAssert.AreEqual(new[] { "tiny" }, plugin.GetRequiredServers(null).ToArray());

        await using var fromFile = new McpPlugin(createPresentation: null, _home.Path);
        Assert.IsTrue(fromFile.ConfigCache.LoadPolicy(globalPath, null).Servers["tiny"].Enabled!.Value);
        Assert.AreEqual(0, fromFile.GetRequiredServers(null).Count);
    }

    [TestMethod]
    public async Task PolicyActivate_InvalidDefinitionDoesNotBreakDiscoveryOrStartupChecks()
    {
        using var project = TempDirectory.Create();
        WriteProjectPolicy(project.Path, "[plugins.mcp.servers.tiny]\nactivate = true\nrequired = true\n");
        File.WriteAllText(McpConfigDiscovery.GetProjectConfigPath(project.Path), """{"mcpServers":{"tiny":{"command":"one","command":"two"}}}""");
        await using var plugin = new McpPlugin(createPresentation: null, _home.Path);
        var run = await plugin.OnBeforeAgentRunAsync(new PluginBeforeAgentRunContext
        {
            Plugin = CreatePluginDescriptor(), Services = NoopPluginServices.Create(), ProjectPath = project.Path, SessionId = "session",
        });
        Assert.IsNull(run);
        var failures = await plugin.CheckSessionServersAsync("session", project.Path, null, null, CancellationToken.None);
        Assert.AreEqual("tiny", failures.Single().Server);
    }

    [TestMethod]
    public async Task PolicyActivate_DoesNotDisplaceOtherDirectToolsOrAddDiscoveryWhenHidden()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "alpha", logPath: null, extraEnv: WithInstructions());
        var global = Path.Combine(_home.Path, ".alta", "mcp.json");
        Directory.CreateDirectory(Path.GetDirectoryName(global)!);
        File.WriteAllText(global, """{"mcpServers":{"beta":{"command":"beta-server"}}}""");
        WriteProjectPolicy(project.Path, """
            [plugins.mcp]
            direct_exposure = "all"
            direct_tool_threshold = 1
            discover_in_prompt = false
            [plugins.mcp.servers.alpha]
            activate = true
            """);
        await using var plugin = new McpPlugin(createPresentation: null, _home.Path);
        var definition = plugin.ConfigCache.Discover(project.Path, new McpHome(_home.Path, null)).EffectiveServers.Single(s => s.Definition.Key == "beta").Definition;
        new McpToolListCache(McpToolListCache.FolderOf(_home.Path)).Write(definition, [CatalogTool("beta", "search")]);
        var run = await plugin.OnBeforeAgentRunAsync(new PluginBeforeAgentRunContext
        {
            Plugin = CreatePluginDescriptor(), Services = NoopPluginServices.Create(), ProjectPath = project.Path, SessionId = "session",
        });
        Assert.IsNotNull(run);
        Assert.IsTrue(run.AdditionalTools.Any(static tool => tool.Spec.Name == "mcp__alpha__echo"));
        Assert.IsTrue(run.AdditionalTools.Any(static tool => tool.Spec.Name == "mcp__beta__search"));
        Assert.IsEmpty(run.TemporaryPromptContributions);
    }

    [TestMethod]
    public async Task PolicyActivate_AndHostActivatedServers_ExposeDirectToolsFromColdCacheWithoutCodeMode()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        WriteProjectPolicy(project.Path, """
            [plugins.mcp]
            direct_exposure = "none"
            direct_tool_threshold = 0

            [plugins.mcp.servers.tiny]
            activate = true
            disabled_tools = ["disabled"]

            [plugins.mcp.servers.unconfigured]
            activate = true
            """);

        await using var plugin = new McpPlugin(createPresentation: null, _home.Path);
        PluginBeforeAgentRunContext Run(string? spaceId = null, IReadOnlyList<string>? sandbox = null) => new()
        {
            Plugin = CreatePluginDescriptor(), Services = NoopPluginServices.Create(), ProjectPath = project.Path, SessionId = "session-auto",
            ProviderDefersTools = false, HasCodeMode = false, SpaceId = spaceId, SandboxMcpServers = sandbox,
        };

        // Cold cache: starts tiny on the session connection and exposes all enabled tools directly (unconfigured policy entry is ignored).
        var first = await plugin.OnBeforeAgentRunAsync(Run());
        Assert.IsNotNull(first);
        Assert.IsTrue(first.AdditionalTools.Any(static tool => tool.Spec.Name == "mcp__tiny__echo"));
        Assert.IsFalse(first.AdditionalTools.Any(static tool => tool.Spec.Name == "mcp__tiny__disabled"));
        Assert.IsTrue(first.AdditionalTools.All(static tool => tool.Spec is { Exposure: CodeAlta.Agent.AgentToolExposure.Direct, Deferred: false }));
        Assert.IsEmpty(first.TemporaryPromptContributions, "An unconfigured policy activate entry emits no diagnostic.");

        var snapshot = plugin.ManagementService.RefreshSnapshot(new McpManagementRequest { ProjectDirectory = project.Path });
        McpSessionServerView View() => plugin.DescribeSession(snapshot, "session-auto").Single(static view => view.Server.Key == "tiny");
        Assert.IsTrue(View().Activated);
        Assert.AreEqual(first.AdditionalTools.Count, View().ActiveToolCount);

        // Sandbox and space restrictions still apply to policy-activated servers.
        Assert.IsNull(await plugin.OnBeforeAgentRunAsync(Run(sandbox: [])));
        Assert.IsFalse(View().InUse);
        var globalPolicy = McpPolicyWriter.GetGlobalPolicyPath(_home.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(globalPolicy)!);
        File.WriteAllText(globalPolicy, "[plugins.mcp.servers.tiny]\nspaces = [\"work\"]\n");
        Assert.IsNull(await plugin.OnBeforeAgentRunAsync(Run(spaceId: "personal")));
        Assert.IsNotNull(await plugin.OnBeforeAgentRunAsync(Run(spaceId: "work")));

        // Disabled servers are never auto-activated; project activate = false turns off a global activate = true.
        File.WriteAllText(globalPolicy, "[plugins.mcp.servers.tiny]\nactivate = true\n");
        WriteProjectPolicy(project.Path, "[plugins.mcp.servers.tiny]\nactivate = false\n");
        Assert.IsNull(await plugin.OnBeforeAgentRunAsync(Run()));

        // Host ActivatedServers (--activate-mcp) overrides project activate = false, while still respecting enabled = false.
        await using var hostActivated = new McpPlugin(createPresentation: null, _home.Path, new McpPluginOptions { ActivatedServers = ["tiny"] });
        var forced = await hostActivated.OnBeforeAgentRunAsync(Run());
        Assert.IsNotNull(forced);
        Assert.IsTrue(forced.AdditionalTools.Any(static tool => tool.Spec.Name == "mcp__tiny__echo"));

        WriteProjectPolicy(project.Path, "[plugins.mcp.servers.tiny]\nenabled = false\n");
        Assert.IsNull(await hostActivated.OnBeforeAgentRunAsync(Run()));
        var failures = await hostActivated.CheckRequiredServersAsync(project.Path, ["tiny", "ghost"], CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "ghost", "tiny" }, failures.Select(static f => f.Server).ToArray());
    }
}
