using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Plugins;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Orchestration.Tests;

[TestClass]
public sealed class HostCapabilityPlumbingTests
{
    [TestMethod]
    public async Task BeforeRunAndBothPromptPaths_SeeTheSameEffectiveToolsAndGrants()
    {
        var registry = new PluginContributionRegistry();
        await using var active = await ActivateAsync(registry);
        var plugin = (ProbePlugin)active.Instance!;
        IReadOnlyList<string>? servers = [];
        var disabled = new HashSet<string> { "alta" };
        var bridge = new PluginOrchestrationBridge(new PluginContributionAdapterService(registry), () => [active])
        {
            DisabledToolsOf = (_, _) => ValueTask.FromResult<IReadOnlySet<string>>(disabled),
            DefersToolsOf = (_, model, _) => ValueTask.FromResult(model == "override"),
            UsesHarnessToolSearchOf = provider => provider == "scripted",
            SandboxMcpServersOf = (_, _) => ValueTask.FromResult<IReadOnlyList<string>?>(servers),
        };
        var options = HeadlessTestRoot.Options(new ScriptedTurnProvider(), Environment.CurrentDirectory, [Tool("exec"), Tool("alta")]);
        await bridge.AugmentAttachmentAsync(options, null, "session");
        var attachment = plugin.Prompts.Single();
        Assert.IsNull(plugin.Before);
        Assert.IsFalse(attachment.IsRun);
        Assert.IsTrue(attachment.HasCodeMode);
        Assert.IsFalse(attachment.HasAlta);
        Assert.IsEmpty(attachment.SandboxMcpServers!);

        plugin.Prompts.Clear();
        servers = ["fixture"];
        disabled.Clear();
        disabled.Add("exec");
        await bridge.AugmentRunAsync(options, AgentInput.Text("hello"), null, "session", null, [], "override");
        var before = plugin.Before!;
        Assert.IsTrue(before.IsRun && before.HasAlta && before.ProviderDefersTools && before.UsesHarnessToolSearch);
        Assert.IsFalse(before.HasCodeMode);
        Assert.AreEqual("alta", before.ActiveToolNames.Single());
        Assert.AreEqual("fixture", before.SandboxMcpServers!.Single());
        Assert.HasCount(2, plugin.Prompts);
        foreach (var prompt in plugin.Prompts)
        {
            Assert.IsTrue(prompt.IsRun && prompt.HasAlta && prompt.ProviderDefersTools && prompt.UsesHarnessToolSearch);
            Assert.IsFalse(prompt.HasCodeMode);
            Assert.AreEqual("fixture", prompt.SandboxMcpServers!.Single());
        }

        servers = null;
        disabled.Clear();
        await bridge.AugmentRunAsync(HeadlessTestRoot.Options(new ScriptedTurnProvider(), Environment.CurrentDirectory, [Tool("alta")]),
            AgentInput.Text("again"), null, "session");
        Assert.IsNull(plugin.Before!.SandboxMcpServers);
        Assert.IsFalse(plugin.Before.HasCodeMode);
        Assert.IsFalse(plugin.Before.ProviderDefersTools);
    }

    [TestMethod]
    public async Task RunCapabilities_FollowHostAndSessionPatternsBeforeAttachment()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var options = HeadlessTestRoot.Options(provider, root.ProjectRoot, [Tool("alta"), Tool("exec")]);
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Patterns", null, null);
        host.RuntimeService.SetDisabledToolPatterns(session.SessionId, ["EX*"]);
        host.RuntimeService.ToolPatternGate = static (_, _) => ValueTask.FromResult<IReadOnlyList<string>?>(["al*a"]);
        var scope = new PluginAdapterOperationOptions { SessionId = session.SessionId, ProjectId = host.CurrentProject.Id };
        var disabled = await host.Commands.Plugins!.DisabledRunToolsOf!(scope, null, default);
        Assert.IsTrue(disabled.Contains("alta") && disabled.Contains("exec"));
    }

    [TestMethod]
    public async Task DynamicTools_KeepTheirHostChecksAcrossPromotionAndBackgroundCalls()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var registry = new PluginContributionRegistry();
        await using var active = await ActivateAsync(registry);
        var plugin = (ProbePlugin)active.Instance!;
        IReadOnlyList<ActivePluginInstance> running = [active];
        IReadOnlyList<string>? servers = ["fixture"];
        var bridge = new PluginOrchestrationBridge(new PluginContributionAdapterService(registry), () => running)
        {
            SandboxMcpServersOf = (_, _) => ValueTask.FromResult<IReadOnlyList<string>?>(servers),
        };
        host.RuntimeService.ToolPlugins = bridge;
        host.RuntimeService.ToolInterceptorOf = bridge.CreateToolInterceptor;
        var calls = 0;
        var dynamicTool = Tool("probe") with { Handler = (_, _) =>
        {
            calls++;
            return Task.FromResult(new AgentToolResult(true, []));
        } };
        IAgentRunToolInvoker? background = null;
        AgentRunTools? commands = null;
        IReadOnlyList<AgentToolSpec> pending = [];
        var discover = Tool("discover") with { Handler = (invocation, token) =>
        {
            commands = invocation.RunTools!.ForPlugin(active.OwnerToken)!;
            commands.AddScriptTools([dynamicTool, Tool("blocked_probe")]);
            pending = invocation.Tools!.ListTools();
            return invocation.Tools.InvokeAsync(new AgentNestedToolCall("probe", Json("{}")), token);
        } };
        var promote = Tool("promote") with { Handler = async (invocation, token) =>
        {
            background = invocation.Tools!;
            var nested = await background.InvokeAsync(new AgentNestedToolCall("probe", Json("{}")), token);
            commands!.Promote([dynamicTool]);
            return nested;
        } };
        var options = HeadlessTestRoot.Options(provider, root.ProjectRoot, [discover, promote]);
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Dynamic tools", null, null);
        host.RuntimeService.SetDisabledToolPatterns(session.SessionId, ["blocked_*"]);
        provider.Script(session.SessionId, ScriptedTurnProvider.CallTool("discover", "{}"), ScriptedTurnProvider.CallTool("promote", "{}", "call-2"),
            ScriptedTurnProvider.CallTool("probe", "{}", "call-3"), ScriptedTurnProvider.Reply("Done"));
        await host.RuntimeService.SendAsync(session, options, new AgentSendOptions { Input = AgentInput.Text("hello") });

        var requests = provider.RequestsOf(session.SessionId);
        Assert.IsFalse(requests[1].Tools.Any(static tool => tool.Spec.Name == "probe"));
        var direct = requests[2].Tools.Single(static tool => tool.Spec.Name == "probe");
        Assert.IsFalse(commands!.Contains("blocked_probe"));
        Assert.AreEqual(AgentToolExposure.Scripts, pending.Single(static tool => tool.Name == "probe").Exposure);
        Assert.IsFalse(pending.Any(static tool => tool.Name == "blocked_probe"));
        Assert.AreEqual(3, calls);
        Assert.AreEqual(3, plugin.ProbeCalls);
        Assert.AreEqual(3, plugin.ProbeResults);
        Assert.IsFalse((await direct.Handler(new AgentToolInvocation(provider.ProviderId, "another-session", "call", "probe", Json("{}")), default)).Success);
        async Task<bool> BackgroundAsync() => (await background!.InvokeAsync(new AgentNestedToolCall("probe", Json("{}")), default)).Success;
        Assert.IsTrue(await BackgroundAsync());
        servers = [];
        Assert.IsFalse(await BackgroundAsync());
        servers = null;
        Assert.IsFalse(await BackgroundAsync());
        servers = ["fixture"];
        await using var replacement = await ActivateAsync(new PluginContributionRegistry());
        running = [replacement];
        Assert.IsFalse(await BackgroundAsync());
        Assert.IsEmpty(commands.Add([Tool("after_reload")]));
        Assert.AreEqual(4, calls);
    }

    [TestMethod]
    public void AttachmentSignatures_TrackToolMetadataButNotSchemaFormatting()
    {
        var tool = Tool("probe");
        var spec = tool.Spec with { OutputSchema = Json("""{"type":"object","properties":{"x":{"type":"string"}}}""") };
        string Signature(AgentToolSpec value) => SessionRuntimeService.CreateToolSignatures([tool with { Spec = value }]).Single();
        var original = Signature(spec);
        Assert.AreEqual(original, Signature(spec with { OutputSchema = Json("""{ "properties" : {"x":{"type":"string"}}, "type":"object" }""") }));
        Assert.AreNotEqual(original, Signature(spec with { Exposure = AgentToolExposure.Scripts }));
        Assert.AreNotEqual(original, Signature(spec with { ScriptsTakeOver = true }));
        Assert.AreNotEqual(original, Signature(spec with { StaysDirect = true }));
        Assert.AreNotEqual(original, Signature(spec with { ReadOnly = true }));
        Assert.AreNotEqual(original, Signature(spec with { OutputSchema = Json("{}") }));
        Assert.AreNotEqual(original, Signature(spec with { OutputSchema = null }));
        Assert.AreNotEqual(original, Signature(spec with { Group = "server" }));
        Assert.AreNotEqual(original, Signature(spec with { GroupDescription = "Search documents" }));
        Assert.AreNotEqual(original, Signature(spec with { ScriptName = "read" }));
    }

    private static JsonElement Json(string value) => JsonElement.Parse(value);

    private static AgentToolDefinition Tool(string name) => new(new AgentToolSpec(name, name, Json("{}")),
        static (_, _) => Task.FromResult(new AgentToolResult(true, [])));

    private static async Task<ActivePluginInstance> ActivateAsync(PluginContributionRegistry registry)
    {
        var activation = await new PluginRuntimeActivator(registry).ActivateAsync(
            new DiscoveredPluginType { Type = typeof(ProbePlugin), Descriptor = PluginDescriptorFactory.FromType(typeof(ProbePlugin)) }, null, null,
            new PluginActivationOptions { HostInfo = new PluginHostInfo
            {
                ApplicationName = "Test", Version = "1", HostApiVersion = "1", UserDataDirectory = Path.GetTempPath(), IsHeadless = true,
            } });
        return activation.ActivePlugin!;
    }

    public sealed class ProbePlugin : PluginBase
    {
        public List<PluginSystemPromptContext> Prompts { get; } = [];
        public PluginBeforeAgentRunContext? Before { get; private set; }
        public int ProbeCalls { get; private set; }
        public int ProbeResults { get; private set; }

        public override IEnumerable<PluginSystemPromptContribution> GetSystemPromptContributions() => [Part("main")];

        private PluginSystemPromptContribution Part(string title) => new()
        {
            Title = title, Channel = PluginPromptChannel.Developer,
            Content = (context, _) => { Prompts.Add(context); return ValueTask.FromResult<string?>(title); },
        };

        public override ValueTask<PluginBeforeAgentRunResult?> OnBeforeAgentRunAsync(PluginBeforeAgentRunContext context, CancellationToken cancellationToken = default)
        {
            Before = context;
            return ValueTask.FromResult<PluginBeforeAgentRunResult?>(new() { TemporaryPromptContributions = [Part("temporary")] });
        }

        public override ValueTask<PluginToolCallResult?> OnToolCallAsync(PluginToolCallContext context, CancellationToken cancellationToken = default)
        {
            if (context.ToolName == "probe" && context.ToolKind == PluginToolKind.Plugin && context.ToolPluginId is not null) ProbeCalls++;
            return ValueTask.FromResult<PluginToolCallResult?>(null);
        }

        public override ValueTask<PluginToolResult?> OnToolResultAsync(PluginToolResultContext context, CancellationToken cancellationToken = default)
        {
            if (context.ToolName == "probe" && context.ToolKind == PluginToolKind.Plugin && context.ToolPluginId is not null) ProbeResults++;
            return ValueTask.FromResult<PluginToolResult?>(null);
        }
    }
}
