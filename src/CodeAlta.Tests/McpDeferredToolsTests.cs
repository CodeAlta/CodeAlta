using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Plugin.Mcp;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Tests;

public sealed partial class McpRuntimeServiceTests
{
    [TestMethod]
    public async Task AProviderThatDefersTools_IsOfferedTheListedToolsOfEveryServer_Deferred_WithoutStartingAny()
    {
        using var project = TempDirectory.Create();
        var log = Path.Combine(project.Path, "tiny.log");
        WriteTinyServerConfig(project.Path, "tiny", logPath: log);
        WriteProjectPolicy(project.Path, """
            [plugins.mcp.servers.tiny]
            direct_tools = ["echo"]
            disabled_tools = ["disabled"]
            """);
        var plugin = new McpPlugin(createPresentation: null, _home.Path);
        int Lists() => File.Exists(log) ? File.ReadAllLines(log).Count(static line => line == "LIST") : 0;
        PluginBeforeAgentRunContext Run(bool defers) => new()
        {
            Plugin = CreatePluginDescriptor(), Services = NoopPluginServices.Create(), ProjectPath = project.Path, SessionId = "session", ProviderDefersTools = defers,
        };

        // A server CodeAlta never listed has nothing to offer, and is not started for it.
        Assert.IsNull(await plugin.OnBeforeAgentRunAsync(Run(defers: true)));
        Assert.AreEqual(0, Lists());

        await using (var service = new McpRuntimeService(_home.Path))
            await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, "tiny", null, CancellationToken.None);
        var listed = Lists();

        var tools = (await plugin.OnBeforeAgentRunAsync(Run(defers: true)))!.AdditionalTools;
        Assert.AreEqual(listed, Lists(), "The tools come from the list CodeAlta keeps: no server starts.");
        // direct_tools stay loaded; every other enabled tool is deferred, in the group of its server.
        var echo = tools.Single(static tool => tool.Spec.Name == "mcp__tiny__echo");
        Assert.IsFalse(echo.Spec.Deferred);
        var deferred = tools.Where(static tool => tool.Spec.Deferred).ToArray();
        Assert.IsNotEmpty(deferred);
        Assert.IsTrue(deferred.All(static tool => tool.Spec.Group == "tiny"));
        Assert.IsFalse(tools.Any(static tool => tool.Spec.Name == "mcp__tiny__disabled"), "A tool the policy turns off is not offered.");
        CollectionAssert.AreEqual(tools.Select(static tool => tool.Spec.Name).ToArray(), (await plugin.OnBeforeAgentRunAsync(Run(defers: true)))!.AdditionalTools.Select(static tool => tool.Spec.Name).ToArray(),
            "The same tools in the same order from one run to the next.");

        // Without native deferral or Code Mode, only explicitly direct tools stay loaded; the rest are omitted.
        var plain = await plugin.OnBeforeAgentRunAsync(Run(defers: false));
        Assert.IsNotNull(plain);
        CollectionAssert.AreEqual(new[] { "mcp__tiny__echo" }, plain.AdditionalTools.Select(static tool => tool.Spec.Name).ToArray());
        Assert.IsFalse(plain.AdditionalTools.Single().Spec.Deferred);
        Assert.AreEqual(AgentToolExposure.Direct, plain.AdditionalTools.Single().Spec.Exposure);

        // A tool of the list starts its server at its first call.
        using var arguments = JsonDocument.Parse("""{"text":"hi"}""");
        var result = await echo.Handler(new AgentToolInvocation(new ModelProviderId("test"), "session", "call", echo.Spec.Name, arguments.RootElement.Clone()), CancellationToken.None);
        Assert.AreEqual("echo:hi", Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items[0]).Value);
        // A script of Code Mode reads the structured content of the result, by the name of the tool in its server.
        Assert.AreEqual("hi", result.Structured?.GetProperty("echoed").GetString());
        Assert.AreEqual("echo", echo.Spec.ScriptName);
        Assert.IsTrue(echo.Spec.RunsInParallel);
        await plugin.DisposeAsync();
    }

    [TestMethod]
    public async Task DirectExposure_DecidesWhichListedToolsStayLoaded()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        await using (var service = new McpRuntimeService(_home.Path))
            await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, "tiny", null, CancellationToken.None);

        async Task<McpCachedToolsResult> ListAsync(string policy)
        {
            WriteProjectPolicy(project.Path, policy);
            await using var service = new McpRuntimeService(_home.Path);
            return service.ListCachedTools(new McpRuntimeRequest { ProjectDirectory = project.Path });
        }

        var none = await ListAsync("[plugins.mcp]\ndirect_exposure = \"none\"\n[plugins.mcp.servers.tiny]\ndirect_tools = [\"echo\"]\n");
        Assert.IsEmpty(none.Loaded);
        Assert.IsTrue(none.Deferred.Any(static tool => tool.Name == "echo"));

        var all = await ListAsync("[plugins.mcp]\ndirect_exposure = \"all\"\n");
        Assert.IsEmpty(all.Deferred);
        Assert.IsTrue(all.Loaded.Count > 1);

        // At most direct_tool_threshold tools stay loaded, the first of the list.
        var capped = await ListAsync("[plugins.mcp]\ndirect_exposure = \"all\"\ndirect_tool_threshold = 1\n");
        Assert.HasCount(1, capped.Loaded);
        Assert.AreEqual(all.Loaded.Count - 1, capped.Deferred.Count);

        // The default (auto) keeps only the tools of direct_tools.
        var auto = await ListAsync("[plugins.mcp.servers.tiny]\ndirect_tools = [\"echo\"]\n");
        CollectionAssert.AreEqual(new[] { "echo" }, auto.Loaded.Select(static tool => tool.Name).ToArray());
    }

    [TestMethod]
    public async Task DirectExposure_WithoutCodeModeOrNativeDeferral_ExposesOnlyPolicyLoadedTools()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null, extraEnv: WithInstructions());
        await using (var service = new McpRuntimeService(_home.Path))
            await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, "tiny", null, CancellationToken.None);

        await using var plugin = new McpPlugin(createPresentation: null, _home.Path);
        PluginBeforeAgentRunContext PlainRun() => new()
        {
            Plugin = CreatePluginDescriptor(), Services = NoopPluginServices.Create(), ProjectPath = project.Path, SessionId = "session",
            ProviderDefersTools = false, HasCodeMode = false,
        };

        // Default policy (auto, no direct_tools) keeps lazy loading intact: nothing offered up front.
        Assert.IsNull(await plugin.OnBeforeAgentRunAsync(PlainRun()));

        // direct_exposure = "all" exposes all enabled model-visible cached tools directly without Code Mode.
        WriteProjectPolicy(project.Path, "[plugins.mcp.servers.tiny]\ndirect_exposure = \"all\"\n");
        var all = await plugin.OnBeforeAgentRunAsync(PlainRun());
        Assert.IsNotNull(all);
        Assert.IsTrue(all.AdditionalTools.Count > 1);
        Assert.IsTrue(all.AdditionalTools.All(static tool => tool.Spec is { Exposure: AgentToolExposure.Direct, Deferred: false }));
        Assert.IsNotEmpty(all.TemporaryPromptContributions);

        // Directory prompt labels a fully loaded server as Loaded even when Code Mode is off.
        var directory = await plugin.GetSystemPromptContributions().First().Content(new PluginSystemPromptContext
        {
            Plugin = CreatePluginDescriptor(), Services = NoopPluginServices.Create(), ProjectPath = project.Path, SessionId = "session",
            IsRun = true, HasCodeMode = false, ProviderDefersTools = false,
        }, CancellationToken.None);
        StringAssert.Contains(directory, "- Loaded: `tiny`");

        WriteProjectPolicy(project.Path, "[plugins.mcp.servers.tiny]\ndirect_tools = ['echo']\n");
        StringAssert.Contains(await DirectoryAsync(plugin, project.Path, code: false), "- Partly loaded: `tiny`");

        // discover_in_prompt = false omits server instructions while still offering direct tools.
        WriteProjectPolicy(project.Path, "[plugins.mcp]\ndiscover_in_prompt = false\n[plugins.mcp.servers.tiny]\ndirect_exposure = \"all\"\n");
        var quiet = await plugin.OnBeforeAgentRunAsync(PlainRun());
        Assert.IsNotNull(quiet);
        Assert.IsTrue(quiet.AdditionalTools.Count > 1);
        Assert.IsEmpty(quiet.TemporaryPromptContributions);

        // direct_exposure = "none" suppresses direct tools even when direct_tools is listed.
        WriteProjectPolicy(project.Path, "[plugins.mcp]\ndirect_exposure = \"none\"\n[plugins.mcp.servers.tiny]\ndirect_tools = [\"echo\"]\n");
        Assert.IsNull(await plugin.OnBeforeAgentRunAsync(PlainRun()));
    }
}
