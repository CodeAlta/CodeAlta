using System.Globalization;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;
using CodeAlta.LiveTool;
using CodeAlta.LiveTool.Scripts;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Plugin.Mcp;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.CommandLine;

namespace CodeAlta.Tests;

public sealed partial class McpRuntimeServiceTests
{
    [TestMethod]
    public async Task ProgressiveDiscovery_ExposesOnlyExplicitDirectToolsAndTheirInstructions()
    {
        using var project = TempDirectory.Create();
        var (cache, definitions) = CreateCatalog(project.Path, "docs");
        var definition = definitions["docs"];
        cache.Write(definition,
        [
            CatalogTool("docs", "search") with { ReadOnly = true, OutputSchema = JsonElement.Parse("""{"type":"object"}""") },
            CatalogTool("docs", "fetch"), CatalogTool("docs", "hidden") with { Visibility = ["app"] },
        ], instructions: TinyInstructions + new string('x', McpServerInstructions.MaximumChars),
            instructionsScope: McpRuntimeService.InstructionsScopeOf(definition, null), serverTitle: "Library", serverDescription: "Find books");
        await using var plugin = new McpPlugin(null, _home.Path);
        var context = ScriptRun(project.Path);
        var run = await plugin.OnBeforeAgentRunAsync(context);
        Assert.IsNotNull(run);
        Assert.IsEmpty(run.TemporaryPromptContributions);
        Assert.IsTrue(run.AdditionalToolsFollowSandbox);
        CollectionAssert.AreEqual(new[] { "fetch", "search" }, run.AdditionalTools.Select(static tool => tool.Spec.ScriptName).ToArray());
        Assert.IsTrue(run.AdditionalTools.All(static tool => tool.Spec is { Exposure: AgentToolExposure.Scripts, Deferred: false, Group: "docs" }));
        var search = run.AdditionalTools.Single(static tool => tool.Spec.ScriptName == "search").Spec;
        Assert.IsTrue(search.ReadOnly);
        Assert.AreEqual("object", search.OutputSchema!.Value.GetProperty("type").GetString());
        var directory = await DirectoryAsync(plugin, project.Path);
        StringAssert.Contains(directory, "`docs` Library — Find books · 2 tools: fetch, search");
        Assert.DoesNotContain("Lifecycle", directory!);

        WriteProjectPolicy(project.Path, "[plugins.mcp.servers.docs]\ndirect_tools = [\"fetch\"]\n");
        var selected = (await plugin.OnBeforeAgentRunAsync(context))!.AdditionalTools;
        Assert.AreEqual("fetch", selected.Single(static tool => tool.Spec.Exposure == AgentToolExposure.Direct).Spec.ScriptName);
        Assert.AreEqual("search", selected.Single(static tool => tool.Spec.Exposure == AgentToolExposure.Scripts).Spec.ScriptName);
        StringAssert.Contains(await RunInstructionsAsync(plugin, context), TinyInstructions);

        var native = await plugin.OnBeforeAgentRunAsync(ScriptRun(project.Path, defers: true));
        Assert.IsTrue(native!.AdditionalTools.All(static tool => tool.Spec.Exposure == AgentToolExposure.Direct));
        Assert.AreEqual("search", native.AdditionalTools.Single(static tool => tool.Spec.Deferred).Spec.ScriptName);
        Assert.IsNotEmpty(native.TemporaryPromptContributions);
        Assert.IsTrue(native.AdditionalTools.All(static tool => tool.Spec.GroupDescription == "Library — Find books · 2 tools: fetch, search"));

        WriteProjectPolicy(project.Path, "[plugins.mcp]\ndirect_exposure = \"all\"\n");
        var eager = (await plugin.OnBeforeAgentRunAsync(context))!.AdditionalTools;
        Assert.HasCount(2, eager);
        Assert.IsTrue(eager.All(static tool => tool.Spec is { Exposure: AgentToolExposure.Direct, Deferred: false }));
    }

    [TestMethod]
    public async Task ProgressiveDiscovery_PromotesTheOwnedToolAndRestoresItInAFreshPlugin()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null, extraEnv: WithInstructions());
        await using (var service = new McpRuntimeService(_home.Path))
            await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, "tiny", null, default);
        await using var plugin = new McpPlugin(null, _home.Path);
        var initial = (await plugin.OnBeforeAgentRunAsync(ScriptRun(project.Path)))!.AdditionalTools;
        var owner = Guid.NewGuid();
        var tools = OwnedRun(owner, initial);
        Assert.IsTrue(tools.Contains("mcp__tiny__echo"));
        Assert.IsFalse(tools.IsDirect("mcp__tiny__echo"));
        var result = await McpCommandAsync(plugin, project.Path, tools.ForPlugin(owner), null, "activate", "tiny/echo");
        StringAssert.Contains(result, "\"toolsAvailable\":\"now\"");
        Assert.IsTrue(tools.IsDirect("mcp__tiny__echo"));
        Assert.AreEqual(owner, tools.Take()!.Single().PluginOwner);
        Assert.IsFalse(tools.IsDirect("mcp__tiny__secret"));
        var loaded = tools.TakeLoaded()!;
        Assert.AreEqual("mcp:tiny/echo", loaded.Single());

        await using var resumed = new McpPlugin(null, _home.Path);
        var next = ScriptRun(project.Path, loaded: loaded);
        var restored = (await resumed.OnBeforeAgentRunAsync(next))!.AdditionalTools;
        Assert.HasCount(initial.Count, restored);
        Assert.AreEqual("echo", restored.Single(static tool => tool.Spec.Exposure == AgentToolExposure.Direct).Spec.ScriptName);
        StringAssert.Contains(await RunInstructionsAsync(resumed, next), TinyInstructions);
    }

    [TestMethod]
    public async Task ProgressiveDiscovery_IndexesTheWholeEligibleListingWithoutDemotingOrKeepingTools()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null, extraEnv: UiTools());
        WriteProjectPolicy(project.Path, "[plugins.mcp.servers.tiny]\ndisabled_tools = [\"disabled\"]\n");
        await using var plugin = new McpPlugin(null, _home.Path, new McpPluginOptions { ShowsApps = true });
        var owner = Guid.NewGuid();
        var direct = McpPlugin.CreateAgentTool(CatalogTool("tiny", "secret"), project.Path, _home.Path, null);
        var tools = OwnedRun(owner, [direct]);
        var result = await McpCommandAsync(plugin, project.Path, tools.ForPlugin(owner), ["tiny"], "tool", "search", "--server", "tiny", "--query", "echo");
        StringAssert.Contains(result, "\"matchingToolCount\":1");
        StringAssert.Contains(result, "next `exec`");
        Assert.DoesNotContain("show_view", result);
        Assert.DoesNotContain("serverInstructions", result);
        Assert.IsTrue(tools.IsDirect("mcp__tiny__secret"));
        var indexed = tools.Take()!;
        CollectionAssert.AreEquivalent(new[] { "echo", "model_only", "show_view" }, indexed.Select(static tool => tool.Spec.ScriptName).ToArray());
        Assert.IsTrue(indexed.All(tool => tool.PluginOwner == owner && tool.Spec is { Exposure: AgentToolExposure.Scripts, Deferred: false }));
        Assert.IsNull(tools.TakeLoaded());
        Assert.IsNull(await plugin.OnBeforeAgentRunAsync(RunContext(project.Path, "session")), "Search did not activate anything.");
        StringAssert.Contains(await DirectoryAsync(plugin, project.Path), "`tiny` 4 tools:");

        // A failed refresh must not resurrect the successful listing in a fresh run.
        WriteProjectPolicy(project.Path, "[plugins.mcp.servers.tiny]\nenabled = false\n");
        var fresh = OwnedRun(owner, []);
        var failed = await McpCommandAsync(plugin, project.Path, fresh.ForPlugin(owner), null, "tool", "search", "--server", "tiny", "--refresh");
        StringAssert.Contains(failed, "\"diagnosticCount\":1");
        Assert.DoesNotContain("next `exec`", failed);
        Assert.IsNull(fresh.Take());
        Assert.IsNull(fresh.TakeLoaded());
    }

    [TestMethod]
    public async Task ProgressiveDiscovery_SearchAndDescribeGiveScopedInstructionsWithoutActivation()
    {
        using var project = TempDirectory.Create();
        var log = Path.Combine(project.Path, "tiny.log");
        WriteTinyServerConfig(project.Path, "tiny", logPath: log, extraEnv: WithInstructions());
        await using var plugin = new McpPlugin(null, _home.Path);
        async Task CheckAsync(string command, params string[] args)
        {
            var output = await McpCommandAsync(plugin, project.Path, null, null, ["tool", command, "--server", "tiny", .. args]);
            var record = JsonElement.Parse(output.TrimEnd().Split('\n')[^1]);
            Assert.AreEqual("alta.mcp.tool." + command, record.GetProperty("type").GetString());
            var entry = record.GetProperty("serverInstructions").EnumerateArray().Single();
            Assert.AreEqual("tiny", entry.GetProperty("server").GetString());
            Assert.AreEqual(TinyInstructions, entry.GetProperty("instructions").GetString());
            StringAssert.Contains(record.GetProperty("serverInstructionsNote").GetString(), McpServerInstructions.Provenance);
        }

        await CheckAsync("search", "--refresh");
        await CheckAsync("search", "--query", "echo");
        Assert.AreEqual(1, File.ReadLines(log).Count(static line => line == "LIST"));
        await CheckAsync("describe", "--tool", "echo");
        Assert.IsNull(await plugin.OnBeforeAgentRunAsync(RunContext(project.Path, "session")));
    }

    [TestMethod]
    public async Task ProgressiveDiscovery_DirectoryFollowsTheEffectiveCapabilities()
    {
        using var project = TempDirectory.Create();
        var (cache, definitions) = CreateCatalog(project.Path, "docs", "cold", "empty");
        cache.Write(definitions["docs"], [CatalogTool("docs", "search")]);
        cache.Write(definitions["empty"], []);
        await using var plugin = new McpPlugin(null, _home.Path);
        var prompt = await DirectoryAsync(plugin, project.Path);
        StringAssert.Contains(prompt, "Available in `exec`: `docs` 1 tool: search");
        StringAssert.Contains(prompt, "`cold` (not yet cached)");
        StringAssert.Contains(prompt, "`empty` (0 tools)");
        StringAssert.Contains(prompt, """codemode.help({ path: "mcp.<server>" })""");
        StringAssert.Contains(prompt, "codemode.search({ query })");
        StringAssert.Contains(prompt, "codemode.describe({ path })");
        StringAssert.Contains(prompt, "mcp.<server>.<tool>(args)");
        StringAssert.Contains(prompt, "next `exec`");
        Assert.DoesNotContain("tool_search", prompt!);

        var native = await DirectoryAsync(plugin, project.Path, defers: true, alta: false);
        StringAssert.Contains(native, "Deferred: `docs`");
        StringAssert.Contains(native, "`tool_search`");
        StringAssert.Contains(native, "`exec`");
        Assert.DoesNotContain("alta ", native!);
        var harness = await DirectoryAsync(plugin, project.Path, code: false, defers: true, harness: true);
        StringAssert.Contains(harness, "`ToolSearch`");
        Assert.DoesNotContain("exec", harness!);

        var plain = await DirectoryAsync(plugin, project.Path, code: false);
        StringAssert.Contains(plain, "Inactive: `docs`");
        StringAssert.Contains(plain, "alta mcp tool search --server <id> --query <words>");
        StringAssert.Contains(plain, "alta mcp tool describe --server <id> --tool <name>");
        StringAssert.Contains(plain, "alta mcp tool call --server <id> --tool <name> --arguments '<json>'");
        StringAssert.Contains(plain, "alta mcp activate <id>/<tool>");
        Assert.DoesNotContain("exec", plain!);
        var attachment = await DirectoryAsync(plugin, project.Path, run: false, alta: false, defers: true);
        Assert.DoesNotContain("exec", attachment!);
        Assert.DoesNotContain("tool_search", attachment!);
        Assert.DoesNotContain("alta ", attachment!);
        Assert.IsNull(await DirectoryAsync(plugin, project.Path, sandbox: []));
        var metadata = await plugin.GetCachedDirectorySnapshotAsync("session", project.Path, null, ["cold"], default);
        Assert.IsEmpty(metadata.Servers);
        Assert.AreEqual("cold", metadata.UncachedServers.Single());
    }

    [TestMethod]
    public async Task ProgressiveDiscovery_DirectoryLimitsWholeLinesAndTheEntireUtf8Block()
    {
        using var project = TempDirectory.Create();
        var keys = Enumerable.Range(1, 40).Select(i => FormattableString.Invariant($"server{i:00}")).Reverse().ToArray();
        var (cache, definitions) = CreateCatalog(project.Path, keys);
        var longName = "lookup\n`" + string.Concat(Enumerable.Repeat("中文🔍", 100));
        foreach (var (key, definition) in definitions)
            cache.Write(definition, [CatalogTool(key, longName) with { Alias = "mcp__" + key + "__lookup" }],
                instructionsScope: McpRuntimeService.InstructionsScopeOf(definition, null),
                serverTitle: key == "server01" ? "SERVER01" : "図書館\n" + new string('文', 150), serverDescription: "Find\tbooks " + longName);
        await using var plugin = new McpPlugin(null, _home.Path);
        WriteProjectPolicy(project.Path, "[plugins.mcp]\nprompt_max_servers = 40\n");
        var prompt = await DirectoryAsync(plugin, project.Path);
        Assert.IsNotNull(prompt);
        Assert.AreEqual(prompt, await DirectoryAsync(plugin, project.Path));
        StringAssert.Contains(prompt, "… (more servers)");
        StringAssert.Contains(prompt, "`server01` Find books");
        StringAssert.Contains(prompt, "`server02` 図書館 文");
        StringAssert.Contains(prompt, "… — Find books");
        StringAssert.Contains(prompt, "1 tool: lookup '中文🔍");
        Assert.DoesNotContain("�", prompt);
        var utf8 = new UTF8Encoding(false, true);
        Assert.IsTrue(utf8.GetByteCount(prompt) <= 4096);
        var lines = prompt.Split('\n').Where(static line => line.Contains("`server", StringComparison.Ordinal)).ToArray();
        Assert.IsTrue(lines.Length is > 1 and < 40);
        for (var index = 0; index < lines.Length; index++)
        {
            StringAssert.Contains(lines[index], FormattableString.Invariant($"`server{index + 1:00}`"));
            Assert.IsTrue(utf8.GetByteCount(lines[index]) <= 250);
            StringAssert.EndsWith(lines[index], "…");
        }

        var snapshot = await plugin.GetCachedDirectorySnapshotAsync("session", project.Path, null, null, default);
        Assert.HasCount(40, snapshot.Servers);
        Assert.IsTrue(snapshot.Servers.All(server => utf8.GetByteCount(server.Summary) <= 250));

        Assert.IsTrue(snapshot.Servers.All(server => server.Title?.Length <= 128 && server.Description?.Length <= 300));
        var run = await plugin.OnBeforeAgentRunAsync(ScriptRun(project.Path, defers: true));
        foreach (var tool in run!.AdditionalTools)
        {
            var summary = tool.Spec.GroupDescription!;
            Assert.IsTrue(utf8.GetByteCount(summary) <= 250);
            StringAssert.Contains(summary, "Find books");
            StringAssert.Contains(summary, "1 tool: lookup");
        }

        var uncached = new McpCachedServer(longName, McpCachedServerStatus.Uncached);
        var directory = McpServerDirectory.Format(new([longName], [uncached], new McpPolicyOptions { PromptMaxServers = 1 }, new HashSet<string>()), [], DirectoryContext(project.Path, null));
        StringAssert.Contains(directory, "…` (not yet cached)");
        Assert.IsTrue(utf8.GetByteCount(directory.Split('\n')[1]) <= 250);
    }

    [TestMethod]
    public async Task ProgressiveDiscovery_TheSandboxHidesSkillsCommandsAndActivationsWithoutForgettingThem()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null, extraEnv: Skills());
        WriteTinyServerConfig(_home.Path, "other", logPath: null, global: true);
        await using var plugin = new McpPlugin(null, _home.Path, new McpPluginOptions { LoadsSkills = true });
        await McpCommandAsync(plugin, project.Path, null, null, "activate", "tiny");
        var skills = plugin.GetSystemPromptContributions().Single(static part => part.Title == "MCP skills");
        var restricted = DirectoryContext(project.Path, ["other"]);
        StringAssert.Contains(await skills.Content(DirectoryContext(project.Path, null), default), "refunds");
        Assert.IsNull(await skills.Content(restricted, default));
        Assert.DoesNotContain("tiny", (await DirectoryAsync(plugin, project.Path, sandbox: ["other"]))!);
        Assert.IsNull(await DirectoryAsync(plugin, project.Path, sandbox: []));
        foreach (var command in new string[][] { ["list"], ["status"], ["config", "sources"], ["auth", "status"], ["tool", "search"], ["activate", "other"] })
        {
            var result = await McpCommandAsync(plugin, project.Path, null, ["other"], command);
            Assert.DoesNotContain("\"tiny\"", result);
            StringAssert.Contains(result, "other");
        }

        Assert.AreEqual(string.Empty, await McpCommandAsync(plugin, project.Path, null, [], "list"));
        StringAssert.Contains(await DirectoryAsync(plugin, project.Path), "Active: `tiny`");
        var visible = (await plugin.OnBeforeAgentRunAsync(RunContext(project.Path, "session")))!.AdditionalTools;
        Assert.IsTrue(visible.Any(static tool => tool.Spec.Group == "tiny"));
    }

    [TestMethod]
    public async Task ProgressiveDiscovery_SearchThenExecUsesRealMetadataAndKeepsTheProviderPrefixByteStable()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null, extraEnv: new Dictionary<string, string>(UiTools()) { ["MCP_TEST_INSTRUCTIONS"] = TinyInstructions });
        var plugin = new McpPlugin(null, _home.Path, new McpPluginOptions { ShowsApps = true });
        var provider = new ProgressiveProvider();
        await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = Path.Combine(_home.Path, ".alta"),
            CurrentProjectPath = project.Path,
            IsHeadless = true,
            OwnedCommandReceiptCapacity = 16,
            PluginBuiltIns = [new BuiltInPluginDefinition { Id = "mcp", DisplayName = "MCP", PluginType = typeof(McpPlugin), Factory = () => plugin }],
            ConfigureModelProviders = registry => registry.RegisterOrReplace(provider.Descriptor, () => provider),
        }, default);
        await using var alta = HeadlessAltaTools.Attach(host, new HeadlessAltaToolsOptions
        {
            Registry = AltaCommandRegistryOptions.Cli,
            CodeMode = "on",
            McpMetadata = async (request, token) =>
            {
                var allowed = await host.RuntimeService.GetSandboxMcpServersAsync(request.SessionId, token);
                var snapshot = await plugin.GetCachedDirectorySnapshotAsync(request.SessionId, request.ProjectDirectory, request.SpaceId, allowed, token);
                return new CodeModeMcpMetadata(snapshot.Servers.ToDictionary(static server => server.ServerKey,
                    static server => new CodeModeMcpServerMetadata(server.ServerKey, server.Summary, server.Instructions, server.UiToolNames)
                    {
                        Title = server.Title, Description = server.Description,
                    }),
                    snapshot.UncachedServers);
            },
        });
        var session = await host.Commands.CreateDraftSessionAsync(host.CurrentProject, provider.Descriptor, "Progressive discovery");
        var send = host.Commands.AdmitSend(new("first", session.SessionId, "Search and call the MCP server"));
        var outcome = await send.Receipt!.Completion.WithinAsync(TestTime.Seconds(30));
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, outcome.Outcome, outcome.Code);
        Assert.HasCount(3, provider.Requests);
        var first = provider.Requests[0];
        Assert.IsTrue(first.Tools.Any(static tool => tool.Spec.Name == "exec"));
        Assert.IsFalse(first.Tools.Any(static tool => tool.Spec.Group == "tiny"));
        Assert.DoesNotContain("Lifecycle", first.DeveloperInstructions ?? string.Empty);
        static byte[] Prefix(AgentTurnRequest request) => JsonSerializer.SerializeToUtf8Bytes(new
        {
            request.SystemMessage, request.DeveloperInstructions, request.SessionInstructions, Tools = request.Tools.Select(static tool => tool.Spec),
        });
        foreach (var request in provider.Requests.Skip(1))
        {
            Assert.AreEqual(first.RunId, request.RunId);
            CollectionAssert.AreEqual(Prefix(first), Prefix(request));
        }

        var results = provider.Requests[^1].Conversation.SelectMany(static message => message.Parts).OfType<AgentMessagePart.ToolResult>().ToArray();
        var text = string.Join('\n', results.SelectMany(static result => result.Result.Items).OfType<AgentToolResultItem.Text>().Select(static item => item.Value));
        Assert.IsTrue(results.All(static result => result.Result.Success), text);
        StringAssert.Contains(text, "next `exec`");
        StringAssert.Contains(text, "mcp.tiny (5 tools) — disabled, echo, model_only");
        StringAssert.Contains(text, "Lifecycle");
        StringAssert.Contains(text, "[UI view:");
        StringAssert.Contains(text, "same turn");
        Assert.IsEmpty(await host.RuntimeService.GetLoadedToolsAsync(session.SessionId));

        // The tool called through exec is shown as active & used in DescribeSession without promoting explicit activation.
        var mcpSnapshot = new McpManagementService(_home.Path).RefreshSnapshot(new McpManagementRequest { ProjectDirectory = project.Path, ProbeWritability = false });
        var sessionServers = plugin.DescribeSession(mcpSnapshot, session.SessionId);
        var tinyView = sessionServers.Single(static server => server.Server.Key == "tiny");
        Assert.IsFalse(tinyView.Activated);
        Assert.IsTrue(tinyView.InUse);
        Assert.AreEqual(1, tinyView.ActiveToolCount);
        Assert.IsTrue(tinyView.Tools.Single(static tool => tool.Name == "echo").Active);
        Assert.IsTrue(tinyView.Tools.Single(static tool => tool.Name == "echo").Used);
        Assert.IsFalse(tinyView.Tools.Single(static tool => tool.Name == "model_only").Active);

        // Reloading the session in a fresh plugin instance still sees the used tool from the session journal.
        var persistedActivity = await host.RuntimeService.GetSessionToolActivityAsync(session.SessionId);
        CollectionAssert.Contains(persistedActivity.CalledToolNames.ToArray(), "mcp__tiny__echo");
        await using var freshPlugin = new McpPlugin(null, _home.Path, new McpPluginOptions { ShowsApps = true });
        var reloadedView = freshPlugin.DescribeSession(
            mcpSnapshot,
            session.SessionId,
            new McpSessionObservedActivity(persistedActivity.LoadedTools, persistedActivity.DeferredLoadedToolNames, persistedActivity.CalledToolNames))
            .Single(static server => server.Server.Key == "tiny");
        Assert.IsTrue(reloadedView.InUse);
        Assert.AreEqual(1, reloadedView.ActiveToolCount);
        Assert.IsTrue(reloadedView.Tools.Single(static tool => tool.Name == "echo").Used);

        // A rewind replaces the journal but keeps its id. Only the copy should still show the call.
        host.RuntimeService.SessionRewound += plugin.ForgetSessionActivity;
        var turns = await host.RuntimeService.ReadSessionTurnsAsync(session.SessionId);
        var rewind = await host.RuntimeService.RewindSessionAsync(new SessionRewindRequest
        {
            SessionId = session.SessionId, BeforeRunId = turns!.Turns.Turns.Single().RunId,
        });
        Assert.AreEqual("ok", rewind.Status);
        Assert.IsEmpty((await host.RuntimeService.GetSessionToolActivityAsync(session.SessionId)).CalledToolNames);
        Assert.IsFalse(plugin.DescribeSession(mcpSnapshot, session.SessionId).Any(static server => server.InUse));
        var copy = await host.RuntimeService.GetSessionToolActivityAsync(rewind.RemovedTurns!.SessionId);
        CollectionAssert.Contains(copy.CalledToolNames.ToArray(), "mcp__tiny__echo");
    }

    private static AgentRunTools OwnedRun(Guid owner, IReadOnlyList<AgentToolDefinition> tools)
        => new(AgentToolBridge.CreateDefinitionMap([.. tools.Select(tool => tool with { PluginOwner = owner })]),
            static (id, tool) => tool with { PluginOwner = id }, static _ => false);

    private static PluginBeforeAgentRunContext ScriptRun(string project, bool defers = false, IReadOnlyList<string>? loaded = null) => new()
    {
        Plugin = CreatePluginDescriptor(), Services = NoopPluginServices.Create(), ProjectPath = project, SessionId = "session",
        IsRun = true, HasCodeMode = true, HasAlta = true, ProviderDefersTools = defers, LoadedTools = loaded ?? [],
    };

    private static PluginSystemPromptContext DirectoryContext(string project, IReadOnlyList<string>? sandbox, bool code = true,
        bool alta = true, bool defers = false, bool harness = false, bool run = true) => new()
    {
        Plugin = CreatePluginDescriptor(), Services = NoopPluginServices.Create(), ProjectPath = project, SessionId = "session",
        IsRun = run, HasCodeMode = code, HasAlta = alta, ProviderDefersTools = defers, UsesHarnessToolSearch = harness, SandboxMcpServers = sandbox,
    };

    private static ValueTask<string?> DirectoryAsync(McpPlugin plugin, string project, IReadOnlyList<string>? sandbox = null,
        bool code = true, bool alta = true, bool defers = false, bool harness = false, bool run = true)
        => plugin.GetSystemPromptContributions().Single(static part => part.Title == "MCP servers")
            .Content(DirectoryContext(project, sandbox, code, alta, defers, harness, run), default);

    private static async Task<string> McpCommandAsync(McpPlugin plugin, string project, AgentRunTools? tools, IReadOnlyList<string>? sandbox, params string[] args)
    {
        var stdout = new StringWriter(CultureInfo.InvariantCulture);
        var stderr = new StringWriter(CultureInfo.InvariantCulture);
        var context = CreateAltaContext(stdout, stderr, project, "session") with
        {
            RunTools = tools, ResolveSourceSandboxMcpServersAsync = _ => ValueTask.FromResult(sandbox),
        };
        var app = new CommandApp("alta", "test") { plugin.GetAltaCommands().Single().CreateCommandNode(context) };
        Assert.AreEqual(0, await app.RunAsync(["mcp", .. args], new CommandRunConfig { Out = TextWriter.Null, Error = stderr }), stdout + stderr.ToString());
        return stdout.ToString();
    }

    private sealed class ProgressiveProvider : IAgentModelProviderRuntime, IModelProviderTurnExecutor
    {
        public List<AgentTurnRequest> Requests { get; } = [];
        public ModelProviderDescriptor Descriptor { get; } = new(new ModelProviderId("progressive"), "Progressive") { DefaultModelId = "fixture" };
        public ModelProviderRuntimeDescriptor RuntimeDescriptor { get; } = new()
        {
            ProtocolFamily = "test", ProviderKey = "progressive", DisplayName = "Progressive", TransportKind = AgentTransportKind.OpenAIResponses,
        };
        public IModelProviderModelCatalog? ModelCatalog => null;
        public AgentRuntimeProviderRegistration CreateProviderRegistration() => new() { Provider = RuntimeDescriptor, TurnExecutor = this };
        public IModelProviderTurnExecutor CreateTurnExecutor() => this;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ModelProviderProbeResult { ProviderId = Descriptor.ProviderId, Availability = ModelProviderAvailability.Ready });

        public Task<AgentTurnResponse> ExecuteTurnAsync(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            AgentMessagePart part = Requests.Count switch
            {
                1 => new AgentMessagePart.ToolCall("index", "alta", JsonElement.Parse("""{"args":["mcp","tool","search","--server","tiny","--query","show_view"]}""")),
                2 => new AgentMessagePart.ToolCall("invoke", "exec", JsonSerializer.SerializeToElement(new
                {
                    code = """
                        return [await codemode.help({path: "mcp"}), await codemode.help({path: "mcp.tiny"}),
                            (await mcp.tiny.echo({text: "same turn"})).echoed].join("\n");
                        """,
                })),
                _ => new AgentMessagePart.Text("done"),
            };
            return Task.FromResult(new AgentTurnResponse { AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [part]) });
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
