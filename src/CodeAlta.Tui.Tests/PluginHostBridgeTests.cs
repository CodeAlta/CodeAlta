using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Plugins;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using CodeAlta.Tui.App;
using CodeAlta.Tui.App.State;
using CodeAlta.Tui.Presentation.Prompting;
using CodeAlta.Tui.Presentation.Timeline;
using CodeAlta.Tui.Threading;

namespace CodeAlta.Tests;

[TestClass]
public sealed class PluginHostBridgeTests
{
    [TestMethod]
    public async Task TerminalBridge_ExcludesExternalHooksAndRevokesRegisteredAndInjectedTools()
    {
        await using var runtime = new PluginRuntimeManager();
        var package = new SourcePluginPackage
        {
            PackageId = "external", EntryFilePath = "plugin.cs", PackageDirectory = AppContext.BaseDirectory,
            Root = new PluginRoot { RootPath = "root", Scope = PluginScope.Global, Origin = new(PluginOriginKind.External, "owner", "revision") },
        };
        var activation = await new PluginRuntimeActivator(runtime.Registry).ActivateAsync(
            new DiscoveredPluginType { Type = typeof(ToolPlugin), Descriptor = PluginDescriptorFactory.FromType(typeof(ToolPlugin)) },
            package, null, new PluginActivationOptions { HostInfo = new PluginHostInfo
            {
                ApplicationName = "Terminal", Version = "1", HostApiVersion = "1", UserDataDirectory = Path.GetTempPath(),
            } });
        var active = activation.ActivePlugin!;
        runtime.OwnActivation(active);
        var plugin = (ToolPlugin)active.Instance!;
        IReadOnlyList<string>? servers = [];
        var bridge = new PluginHostBridge(runtime, static () => null) { SandboxMcpServersOf = (_, _) => ValueTask.FromResult<IReadOnlyList<string>?>(servers) };
        var session = new SessionViewDescriptor { SessionId = "terminal", Kind = SessionViewKind.ProjectSession, ProviderId = "local",
            WorkingDirectory = Environment.CurrentDirectory, Title = "Terminal", Status = SessionViewStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, LastActiveAt = DateTimeOffset.UtcNow };
        var tab = new OpenSessionState(session, new SessionTimelinePresenter(new InlineDispatcher(), static () => null));
        var options = new SessionExecutionOptions { ProviderId = new ModelProviderId("local"), WorkingDirectory = Environment.CurrentDirectory,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)) };
        var prompt = PromptSubmission.Create("question", []);
        Assert.AreEqual("question", (await bridge.ProcessPromptSubmittingAsync(session, tab, prompt, true, default))!.Text);
        var denied = await bridge.BuildAgentRunAugmentationAsync(session, tab, options, AgentInput.Text("question"), default);
        Assert.IsNull(denied.Tools);
        Assert.AreEqual(0, plugin.Calls);

        servers = null;
        var allowed = await bridge.BuildAgentRunAugmentationAsync(session, tab, options, AgentInput.Text("question"), default);
        Assert.AreEqual(2, allowed.Tools!.Count);
        StringAssert.Contains(allowed.AdditionalSystemMessage!, "private");
        Assert.AreEqual(1, plugin.Calls);
        servers = ["external"];
        var again = await bridge.BuildAgentRunAugmentationAsync(session, tab, allowed.ApplyTo(options), AgentInput.Text("question"), default);
        Assert.IsEmpty(again.Tools!);
        var reapplied = again.ApplyTo(allowed.ApplyTo(options));
        Assert.IsEmpty(reapplied.PreferredToolNames);
        Assert.IsNull(reapplied.AdditionalSystemMessage);
        foreach (var tool in allowed.Tools)
        {
            var invocation = new AgentToolInvocation(options.ProviderId, session.SessionId, "call", tool.Spec.Name, JsonSerializer.SerializeToElement(new { }));
            Assert.IsFalse((await tool.Handler(invocation, default)).Success);
        }
        Assert.AreEqual(1, plugin.Calls);

        // Interactive TUI host UI (commands, status items) remains available to the user even for external plugins.
        Assert.AreEqual(1, bridge.Frontend.GetCommandContributions().Count);
        Assert.AreEqual(1, bridge.Frontend.GetStatusItems(PluginUiRegion.SessionStatus).Count);

        // External timeline projections require a verified unrestricted session; sandboxed and headless projections exclude them.
        var sampleEvents = new AgentEvent[]
        {
            new AgentContentCompletedEvent(new("local"), session.SessionId, DateTimeOffset.UtcNow, new("run-1"), AgentContentKind.User, "c1", null, "hi"),
        };
        var boxedProjected = await bridge.ProjectSessionEventsAsync(session, tab, sampleEvents, isReplay: false, default);
        Assert.IsEmpty(boxedProjected.Events);

        servers = null;
        var freeProjected = await bridge.ProjectSessionEventsAsync(session, tab, sampleEvents, isReplay: false, default);
        Assert.AreEqual("**External TUI**", freeProjected.Events.Single().Markdown);

        var headlessProjected = await new SessionPluginDerivedEventProjector(new PluginOrchestrationBridge(runtime.Adapter, () => runtime.ActivePlugins))
            .ProjectAsync(new SessionCommandContext { ProjectId = "p", ProjectPath = Environment.CurrentDirectory, SessionId = session.SessionId, PromptSessionId = session.SessionId, ModelProviderId = "local" }, sampleEvents, isReplay: false, default);
        Assert.IsEmpty(headlessProjected.Events);
    }

    public sealed class ToolPlugin : PluginBase
    {
        public int Calls { get; private set; }

        private AgentToolDefinition Tool(string name) => new(new AgentToolSpec(name, "Tool", JsonSerializer.SerializeToElement(new { })), (_, _) =>
        {
            Calls++;
            return Task.FromResult(new AgentToolResult(true, []));
        });

        public override IEnumerable<PluginSystemPromptContribution> GetSystemPromptContributions()
            => [new() { Channel = PluginPromptChannel.System, Title = "Private", Content = static (_, _) => ValueTask.FromResult<string?>("private") }];

        public override IEnumerable<PluginCommandContribution> GetCommands()
            => [Command.Shell("ext-tui", "External TUI command.", static (_, _) => ValueTask.FromResult(PluginCommandResult.Handled))];

        public override IEnumerable<PluginUiContribution> GetUiContributions()
            => [new PluginStatusContribution { Region = PluginUiRegion.SessionStatus, Name = "ext-status", GetStatus = static _ => new PluginStatusItem { Label = "Cost", Text = "$0.50" } }];

        public override IEnumerable<PluginSessionEventProjectionContribution> GetSessionEventProjections()
            => [new() { Name = "ext-tui-card", ProjectAsync = static (context, _) => ValueTask.FromResult<IReadOnlyList<PluginDerivedSessionEvent>>([new() { EventId = "ext:" + context.SessionId, Markdown = "**External TUI**" }]) }];

        public override IEnumerable<PluginAgentToolContribution> GetAgentTools()
            => [new() { Definition = Tool("registered"), ActivationPolicy = new() { SafeInSandbox = true } }];

        public override ValueTask<PluginPromptResult?> OnPromptSubmittingAsync(PluginPromptSubmittingContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult<PluginPromptResult?>(PluginPromptResult.Replace("changed"));
        }

        public override ValueTask<PluginBeforeAgentRunResult?> OnBeforeAgentRunAsync(PluginBeforeAgentRunContext context, CancellationToken cancellationToken = default)
        {
            Calls++;
            return ValueTask.FromResult<PluginBeforeAgentRunResult?>(new() { AdditionalTools = [Tool("injected")], PreferredToolNames = ["injected"], AdditionalToolsFollowSandbox = true });
        }
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;
        public void Post(Action action) => action();
        public Task InvokeAsync(Action action) { action(); return Task.CompletedTask; }
        public Task<T> InvokeAsync<T>(Func<T> action) => Task.FromResult(action());
    }

    [TestMethod]
    public void ApplyPromptProcessingResult_ReplacementPreservesAskIdAndOwnedImages()
    {
        var image = PromptImageAttachmentFactory.Create("Screenshot", [1, 2, 3], "image/png", ".png");
        var prompt = PromptSubmission.Create("original", [image], "ask-1");

        var processed = PluginHostBridge.ApplyPromptProcessingResult(prompt, PluginPromptResult.Replace(" replacement "));

        Assert.AreEqual("ask-1", processed.AskId);
        Assert.AreEqual("replacement", processed.Text);
        CollectionAssert.AreEqual(image.Bytes, processed.Images[0].Bytes);
        Assert.AreNotSame(prompt.Images[0].Bytes, processed.Images[0].Bytes);
    }

    [TestMethod]
    public void ApplyPromptProcessingResult_PreservesImagesWhenPluginLeavesPromptUnchanged()
    {
        var image = PromptImageAttachmentFactory.Create("Screenshot", [1, 2, 3], "image/png", ".png");
        var prompt = PromptSubmission.Create("Describe this", [image]);
        var result = PluginPromptResult.Replace(
            "Describe this",
            [new PluginPromptAttachment
            {
                Kind = PluginPromptAttachmentKind.Image,
                Path = image.Id,
                DisplayName = image.Title,
                MediaType = image.MediaType,
            }]);

        var processed = PluginHostBridge.ApplyPromptProcessingResult(prompt, result);

        Assert.AreSame(prompt, processed);
        Assert.AreEqual(1, processed.Images.Count);
        Assert.AreEqual(image.Id, processed.Images[0].Id);
    }

    [TestMethod]
    public void ApplyPromptProcessingResult_PreservesImagesWhenPluginReplacesTextOnly()
    {
        var image = PromptImageAttachmentFactory.Create("Screenshot", [1, 2, 3], "image/png", ".png");
        var prompt = PromptSubmission.Create("Describe this", [image]);
        var result = PluginPromptResult.Replace("Please describe this image");

        var processed = PluginHostBridge.ApplyPromptProcessingResult(prompt, result);

        Assert.AreEqual("Please describe this image", processed.Text);
        Assert.AreEqual(1, processed.Images.Count);
        Assert.AreEqual(image.Id, processed.Images[0].Id);
        CollectionAssert.AreEqual(image.Bytes, processed.Images[0].Bytes);
    }
}
