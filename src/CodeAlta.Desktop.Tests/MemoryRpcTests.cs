using System.Runtime.CompilerServices;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Memory;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.Ui;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class MemoryRpcTests
{
    private const string Epoch = "11111111-1111-4111-8111-111111111111";
    private static readonly ModelProviderDescriptor Provider = new(new("memory-test-provider"), "Memory test provider")
    {
        IsDefault = true,
        DefaultModelId = "memory-test-model",
    };

    [TestMethod]
    public async Task GetDraftMode_ResolvesDefaultOverrideSandboxSoleSpaceAndPseudonymization()
    {
        await using var f = await Fixture.CreateAsync();
        var project = await f.Host.ProjectCatalog.UpsertFromPathAsync(f.Host.CurrentProject!.ProjectPath);

        Assert.AreEqual("stale_epoch", (await f.Service.GetDraftModeAsync(
            new("other", null, project.Id, "acp:antigravity", "gemini-4-neon", null, null), CancellationToken.None)).Status);
        Assert.AreEqual("invalid", (await f.Service.GetDraftModeAsync(
            new(Epoch, null, project.Id, "acp:antigravity", "gemini-4-neon", null, "bogus"), CancellationToken.None)).Status);

        var defaultDraft = await f.Service.GetDraftModeAsync(
            new(Epoch, SpaceDescriptor.DefaultId, project.Id, "acp:antigravity", "gemini-4-neon", null, null), CancellationToken.None);
        Assert.AreEqual("ok", defaultDraft.Status);
        Assert.AreEqual("read_write", defaultDraft.RequestedMode);
        Assert.AreEqual("read_write", defaultDraft.EffectiveMode);
        Assert.IsFalse(defaultDraft.IsConfidential);
        Assert.IsFalse(defaultDraft.IsSandboxed);
        Assert.IsFalse(defaultDraft.WritesPendingOnly);

        var readOnlyDraft = await f.Service.GetDraftModeAsync(
            new(Epoch, SpaceDescriptor.DefaultId, project.Id, "acp:antigravity", "gemini-4-neon", null, "read_only"), CancellationToken.None);
        Assert.AreEqual("ok", readOnlyDraft.Status);
        Assert.AreEqual("read_only", readOnlyDraft.RequestedMode);
        Assert.AreEqual("read_only", readOnlyDraft.EffectiveMode);

        var sandboxedDraft = await f.Service.GetDraftModeAsync(
            new(Epoch, SpaceDescriptor.DefaultId, project.Id, "acp:antigravity", "gemini-4-neon", "workspace", "read_write"), CancellationToken.None);
        Assert.AreEqual("ok", sandboxedDraft.Status);
        Assert.IsTrue(sandboxedDraft.IsSandboxed);
        Assert.IsTrue(sandboxedDraft.WritesPendingOnly);
        Assert.IsTrue(sandboxedDraft.ProjectScopeOnly);

        // A project belonging solely to a non-default space whose memory is disabled resolves that space when spaceId is omitted.
        var spaceProjectPath = Directory.CreateDirectory(Path.Combine(f.Root, "space-project")).FullName;
        var spaceProject = await f.Host.ProjectCatalog.UpsertFromPathAsync(spaceProjectPath);
        var createdSpace = await f.Host.SpaceCatalog.CreateAsync("Restricted", cancellationToken: CancellationToken.None);
        Assert.AreEqual(SpaceChangeStatus.Ok, createdSpace.Status);
        var restricted = createdSpace.Space!;
        await f.Host.ProjectCatalog.UpdateSpacesAsync(spaceProject.Id, _ => [restricted.Id], CancellationToken.None);
        await f.Host.SpaceCatalog.UpdateSettingsAsync(restricted.Id, s => s with { Memory = new SpaceMemory(Enabled: false) }, CancellationToken.None);

        var soleSpaceDraft = await f.Service.GetDraftModeAsync(
            new(Epoch, null, spaceProject.Id, "acp:antigravity", "gemini-4-neon", null, "read_write"), CancellationToken.None);
        Assert.AreEqual("ok", soleSpaceDraft.Status);
        Assert.AreEqual("read_write", soleSpaceDraft.RequestedMode);
        Assert.AreEqual("off", soleSpaceDraft.EffectiveMode, "omitted spaceId must resolve the project's sole space");

        // A pseudonymized project makes the draft confidential and forces effective memory off.
        var secureProjectPath = Directory.CreateDirectory(Path.Combine(f.Root, "secure-project")).FullName;
        var altaDir = Directory.CreateDirectory(Path.Combine(secureProjectPath, ".alta")).FullName;
        await File.WriteAllTextAsync(Path.Combine(altaDir, "config.toml"), "[privacy]\npseudonymize = true\n");
        var secureProject = await f.Host.ProjectCatalog.UpsertFromPathAsync(secureProjectPath);

        var confidentialDraft = await f.Service.GetDraftModeAsync(
            new(Epoch, SpaceDescriptor.DefaultId, secureProject.Id, "acp:antigravity", "gemini-4-neon", null, "read_write"), CancellationToken.None);
        Assert.AreEqual("ok", confidentialDraft.Status);
        Assert.IsTrue(confidentialDraft.IsConfidential);
        Assert.AreEqual("read_write", confidentialDraft.RequestedMode);
        Assert.AreEqual("off", confidentialDraft.EffectiveMode);

        // When global memory is disabled, requested read_write narrows to effective off.
        var configStore = new CodeAltaConfigStore(f.Host.CatalogOptions);
        configStore.SaveGlobalMemorySettings(configStore.LoadGlobalMemorySettings() with { Enabled = false });
        var disabledDraft = await f.Service.GetDraftModeAsync(
            new(Epoch, SpaceDescriptor.DefaultId, project.Id, "acp:antigravity", "gemini-4-neon", null, "read_write"), CancellationToken.None);
        Assert.AreEqual("ok", disabledDraft.Status);
        Assert.AreEqual("read_write", disabledDraft.RequestedMode);
        Assert.AreEqual("off", disabledDraft.EffectiveMode);
    }

    [TestMethod]
    public async Task CreateSession_WithMemoryModeOff_OmitsMemoryIndexFromInitialProviderInstructions()
    {
        await using var f = await Fixture.CreateAsync();
        var project = await f.Host.ProjectCatalog.UpsertFromPathAsync(f.Host.CurrentProject!.ProjectPath);

        // Seed both a project memory and a user memory so they would appear in the initial index if memory were enabled.
        var person = await f.Host.RuntimeService.ResolvePersonMemoryPrincipalAsync(SpaceDescriptor.DefaultId, project.ProjectPath, CancellationToken.None);
        await f.Host.RuntimeService.MemoryStore.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.Project,
            null,
            MemoryType.Feedback,
            "unique-project-memory-marker",
            "Should never leak when draft memory mode is off.",
            "Project memory body."), cancellationToken: CancellationToken.None);
        await f.Host.RuntimeService.MemoryStore.SaveAsync(person, new MemorySaveRequest(
            MemoryScope.User,
            null,
            MemoryType.User,
            "unique-user-memory-marker",
            "Should never leak in global session when draft memory mode is off.",
            "User memory body."), cancellationToken: CancellationToken.None);

        var workspace = new WorkspaceService(f.Host, Epoch);
        try
        {
            // Invalid memory mode is rejected before admission.
            var invalidReply = await workspace.CreateSessionAsync(new WorkspaceCreateSessionRequest(
                Epoch, "project", project.Id, project.ProjectPath, "Invalid", Provider.ProviderId.Value, MemoryMode: "bogus"), CancellationToken.None);
            Assert.AreEqual("invalid_scope", invalidReply.Status);

            // Default session (no memoryMode override) includes the memory index in provider instructions.
            var defaultReply = await workspace.CreateSessionAsync(new WorkspaceCreateSessionRequest(
                Epoch, "project", project.Id, project.ProjectPath, "Default memory", Provider.ProviderId.Value, SpaceId: SpaceDescriptor.DefaultId), CancellationToken.None);
            Assert.AreEqual("ok", defaultReply.Status);
            Assert.IsTrue(f.Runtime.CreatedInstructions.TryGetValue(defaultReply.SessionId!, out var defaultInstructions));
            Assert.Contains("unique-project-memory-marker", defaultInstructions);

            // Project session created with memoryMode = "off": persisted mode is off and no memory index reaches the provider.
            var offProjectReply = await workspace.CreateSessionAsync(new WorkspaceCreateSessionRequest(
                Epoch, "project", project.Id, project.ProjectPath, "Off project", Provider.ProviderId.Value, SpaceId: SpaceDescriptor.DefaultId, MemoryMode: "off"), CancellationToken.None);
            Assert.AreEqual("ok", offProjectReply.Status);
            var offProjectMode = await f.Service.GetSessionModeAsync(new(Epoch, offProjectReply.SessionId!), CancellationToken.None);
            Assert.AreEqual("ok", offProjectMode.Status);
            Assert.AreEqual("off", offProjectMode.RequestedMode);
            Assert.AreEqual("off", offProjectMode.EffectiveMode);
            Assert.IsTrue(f.Runtime.CreatedInstructions.TryGetValue(offProjectReply.SessionId!, out var offProjectInstructions));
            Assert.DoesNotContain("unique-project-memory-marker", offProjectInstructions);
            Assert.DoesNotContain("unique-user-memory-marker", offProjectInstructions);

            // Global session created with memoryMode = "off": persisted mode is off and no user memory index reaches the provider.
            var offGlobalReply = await workspace.CreateSessionAsync(new WorkspaceCreateSessionRequest(
                Epoch, "global", null, null, "Off global", Provider.ProviderId.Value, SpaceId: SpaceDescriptor.DefaultId, MemoryMode: "off"), CancellationToken.None);
            Assert.AreEqual("ok", offGlobalReply.Status);
            var offGlobalMode = await f.Service.GetSessionModeAsync(new(Epoch, offGlobalReply.SessionId!), CancellationToken.None);
            Assert.AreEqual("ok", offGlobalMode.Status);
            Assert.AreEqual("off", offGlobalMode.RequestedMode);
            Assert.AreEqual("off", offGlobalMode.EffectiveMode);
            Assert.IsTrue(f.Runtime.CreatedInstructions.TryGetValue(offGlobalReply.SessionId!, out var offGlobalInstructions));
            Assert.DoesNotContain("unique-user-memory-marker", offGlobalInstructions);
        }
        finally
        {
            await workspace.CloseSessionsAsync();
            await workspace.CloseImportsAsync();
        }
    }

    [TestMethod]
    public async Task AcpFetchToolCall_IsClassifiedAsUntrustedExternalActivity_AndRoutesAgentSavesToPending()
    {
        var providerId = new ModelProviderId("acp:antigravity");
        var fetchEvent = new AgentActivityEvent(
            providerId, "sess-acp", DateTimeOffset.UtcNow, null,
            AgentActivityKind.ToolCall, AgentActivityPhase.Started, "act-1", null, "fetch", "Fetching https://example.com");
        var searchEvent = new AgentActivityEvent(
            providerId, "sess-acp", DateTimeOffset.UtcNow, null,
            AgentActivityKind.ToolCall, AgentActivityPhase.Started, "act-2", null, "search", "Searching workspace files");

        Assert.IsTrue(SessionRuntimeService.IsUntrustedExternalActivity(fetchEvent), "ACP fetch tool calls must taint the session.");
        Assert.IsFalse(SessionRuntimeService.IsUntrustedExternalActivity(searchEvent), "Generic search can be local and must not blanket-taint.");

        await using var f = await Fixture.CreateAsync();
        var project = await f.Host.ProjectCatalog.UpsertFromPathAsync(f.Host.CurrentProject!.ProjectPath);
        var session = await f.Host.Commands.CreateDraftSessionAsync(
            project, Provider, "ACP fetch taint", null, null, SpaceDescriptor.DefaultId, null, null, null, null, null, null, memoryMode: "read_write");

        await f.Host.RuntimeService.MarkSessionMemoryTaintedAsync(session.SessionId, CancellationToken.None);
        var principal = await f.Host.RuntimeService.ResolveSessionMemoryPrincipalAsync(session, project, CancellationToken.None);
        Assert.IsTrue(principal.IsTainted);

        var saved = await f.Host.RuntimeService.MemoryStore.SaveAsync(principal, new MemorySaveRequest(
            MemoryScope.Project,
            null,
            MemoryType.Reference,
            "fetched-doc-note",
            "Captured after an ACP fetch.",
            "Details from external fetch."), cancellationToken: CancellationToken.None);
        Assert.IsTrue(saved.Succeeded);
        Assert.IsTrue(saved.IsPending, "Tainted ACP session saves must wait in pending review.");
        Assert.AreEqual(MemoryBucket.Pending, saved.Record!.Bucket);
    }

    [TestMethod]
    public void AltaUiActivateOutputAndActiveDesktopUiTools_DoNotSelfTaintSession()
    {
        var providerId = new ModelProviderId("antigravity-acp");
        using var activateDetails = System.Text.Json.JsonDocument.Parse("""
            {
              "toolName": "alta",
              "arguments": { "args": ["ui", "activate"] },
              "result": {
                "success": true,
                "items": [{ "value": "{\"type\":\"alta.ui.activate\",\"tools\":[\"click\",\"list_pages\",\"navigate_page\",\"take_screenshot\",\"take_snapshot\"]}" }]
              }
            }
            """);
        var activateCompleted = new AgentActivityEvent(
            providerId, "sess-ui", DateTimeOffset.UtcNow, null,
            AgentActivityKind.ToolCall, AgentActivityPhase.Completed, "act-ui-1", null, "alta", null, activateDetails.RootElement.Clone());
        Assert.IsFalse(SessionRuntimeService.IsUntrustedExternalActivity(activateCompleted, desktopUiActive: false),
            "alta ui activate output listing navigate_page must not self-taint the session.");

        // Genuine external MCP/webget arguments through alta/exec must still taint.
        using var mcpArgs = System.Text.Json.JsonDocument.Parse("""
            {
              "toolName": "exec",
              "arguments": { "code": "return await mcp.xapi.get_posts({});" },
              "result": { "success": true }
            }
            """);
        var externalExec = new AgentActivityEvent(
            providerId, "sess-ui", DateTimeOffset.UtcNow, null,
            AgentActivityKind.ToolCall, AgentActivityPhase.Completed, "act-exec-1", null, "exec", null, mcpArgs.RootElement.Clone());
        Assert.IsTrue(SessionRuntimeService.IsUntrustedExternalActivity(externalExec, desktopUiActive: true),
            "External MCP calls inside exec arguments must still taint even when Desktop UI tools are active.");

        // Shared Chrome DevTools tool names taint when Browser tools are used (desktopUiActive=false)
        // but do not self-taint when Desktop UI tools are active (desktopUiActive=true).
        foreach (var sharedName in new[] { "navigate_page", "take_snapshot", "take_screenshot", "evaluate_script" })
        {
            var toolEvent = new AgentActivityEvent(
                providerId, "sess-ui", DateTimeOffset.UtcNow, null,
                AgentActivityKind.ToolCall, AgentActivityPhase.Started, $"act-{sharedName}", null, sharedName, null);
            Assert.IsTrue(SessionRuntimeService.IsUntrustedExternalActivity(toolEvent, desktopUiActive: false),
                $"{sharedName} must still taint when Desktop UI tools are not active.");
            Assert.IsFalse(SessionRuntimeService.IsUntrustedExternalActivity(toolEvent, desktopUiActive: true),
                $"{sharedName} must not self-taint when Desktop UI tools are active.");
        }

        // Always-external tools still taint even while Desktop UI tools are active.
        var fetchEvent = new AgentActivityEvent(
            providerId, "sess-ui", DateTimeOffset.UtcNow, null,
            AgentActivityKind.ToolCall, AgentActivityPhase.Started, "act-fetch", null, "webget", null);
        Assert.IsTrue(SessionRuntimeService.IsUntrustedExternalActivity(fetchEvent, desktopUiActive: true),
            "webget must still taint even when Desktop UI tools are active.");
    }

    [TestMethod]
    public async Task RejectPending_SucceedsWhenUiSessionIsIdle_AndBlocksWithSessionNameAndReleaseWhenRunning()
    {
        await using var f = await Fixture.CreateAsync();
        var project = await f.Host.ProjectCatalog.UpsertFromPathAsync(f.Host.CurrentProject!.ProjectPath);

        // Seed two pending memories (simulating a tainted session save waiting in pending/).
        var session = await f.Host.Commands.CreateDraftSessionAsync(
            project, Provider, "Tainted helper", null, null, SpaceDescriptor.DefaultId, null, null, null, null, null, null, memoryMode: "read_write");
        await f.Host.RuntimeService.MarkSessionMemoryTaintedAsync(session.SessionId, CancellationToken.None);
        var taintedPrincipal = await f.Host.RuntimeService.ResolveSessionMemoryPrincipalAsync(session, project, CancellationToken.None);
        var pending1 = await f.Host.RuntimeService.MemoryStore.SaveAsync(taintedPrincipal, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Feedback, "idle-reject-target", "Should be rejectable while UI session is idle.", "Body 1."), cancellationToken: CancellationToken.None);
        var pending2 = await f.Host.RuntimeService.MemoryStore.SaveAsync(taintedPrincipal, new MemorySaveRequest(
            MemoryScope.Project, null, MemoryType.Feedback, "active-reject-target", "Blocked while UI session runs, succeeds after release.", "Body 2."), cancellationToken: CancellationToken.None);
        Assert.IsTrue(pending1.Succeeded && pending1.IsPending);
        Assert.IsTrue(pending2.Succeeded && pending2.IsPending);

        var uiSessionRunning = false;
        var uiSessions = new DesktopUiSessions
        {
            SessionRunning = id => (Volatile.Read(ref uiSessionRunning), id == "ui-sess-1" ? "Inspect Memory UI" : null),
        };
        uiSessions.Set("ui-sess-1", active: true);

        var guardedService = new MemoryService(
            f.Host,
            Epoch,
            () => [.. uiSessions.GetBlockingSessions().Select(static s => new MemoryUiAutomationBlocker(s.SessionId, s.Title))],
            uiSessions.TryReleaseAll);

        // 1. Idle session that activated UI tools hours ago does NOT block RejectPendingAsync.
        var idleReject = await guardedService.RejectPendingAsync(
            new(Epoch, SpaceDescriptor.DefaultId, project.Id, "project", pending1.Record!.Id), CancellationToken.None);
        Assert.AreEqual("ok", idleReject.Status, idleReject.ErrorMessage);

        // 2. Actively running session with UI tools DOES block and names the session in ErrorMessage.
        Volatile.Write(ref uiSessionRunning, true);
        var blockedSingle = await guardedService.RejectPendingAsync(
            new(Epoch, SpaceDescriptor.DefaultId, project.Id, "project", pending2.Record!.Id), CancellationToken.None);
        Assert.AreEqual("ui_automation_active", blockedSingle.Status);
        StringAssert.Contains(blockedSingle.ErrorMessage!, "Inspect Memory UI");

        var blockedBatch = await guardedService.RejectPendingBatchAsync(
            new(Epoch, SpaceDescriptor.DefaultId, project.Id, [new("project", pending2.Record!.Id)]), CancellationToken.None);
        Assert.AreEqual("ui_automation_active", blockedBatch.Status);
        StringAssert.Contains(blockedBatch.ErrorMessage!, "Inspect Memory UI");

        // 3. While a UI tool call is in flight, ReleaseUiAutomation itself is refused so the agent cannot release itself mid-call.
        using (uiSessions.BeginToolCall("ui-sess-1"))
        {
            var refusedRelease = guardedService.ReleaseUiAutomation(new(Epoch));
            Assert.AreEqual("ui_automation_active", refusedRelease.Status);
            Assert.AreEqual(0, refusedRelease.ReleasedCount);
            StringAssert.Contains(refusedRelease.ErrorMessage!, "Inspect Memory UI");
            Assert.IsTrue(uiSessions.IsActive("ui-sess-1"));
        }

        // 4. Between tool calls (session still running/thinking), ReleaseUiAutomation succeeds and unblocks memory actions immediately.
        var released = guardedService.ReleaseUiAutomation(new(Epoch));
        Assert.AreEqual("ok", released.Status);
        Assert.AreEqual(1, released.ReleasedCount);
        Assert.IsFalse(uiSessions.IsActive("ui-sess-1"));

        var afterRelease = await guardedService.RejectPendingBatchAsync(
            new(Epoch, SpaceDescriptor.DefaultId, project.Id, [new("project", pending2.Record!.Id)]), CancellationToken.None);
        Assert.AreEqual("ok", afterRelease.Status, afterRelease.ErrorMessage);
        Assert.AreEqual(1, afterRelease.SucceededCount);
    }

    [TestMethod]
    public void FormatUiAutomationBlockedMessage_FormatsSingleMultipleUntitledAndAnonymousBlockers()
    {
        Assert.AreEqual(
            "Session \"Fix CSS\" is driving this window with UI tools.",
            MemoryService.FormatUiAutomationBlockedMessage([new("s1", "Fix CSS")]));
        Assert.AreEqual(
            "Session s1 is driving this window with UI tools.",
            MemoryService.FormatUiAutomationBlockedMessage([new("s1", null)]));
        Assert.AreEqual(
            "Sessions \"Fix CSS\", \"Check Logs\" are driving this window with UI tools.",
            MemoryService.FormatUiAutomationBlockedMessage([new("s1", "Fix CSS"), new("s2", "Check Logs")]));
        Assert.AreEqual(
            "Person-only memory actions are blocked while an agent is driving this window.",
            MemoryService.FormatUiAutomationBlockedMessage([new("", null)]));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(string root, CodeAltaHost host, MemoryService service, CapturingRuntime runtime)
            => (Root, Host, Service, Runtime) = (root, host, service, runtime);

        public string Root { get; }

        public CodeAltaHost Host { get; }

        public MemoryService Service { get; }

        public CapturingRuntime Runtime { get; }

        public static async Task<Fixture> CreateAsync()
        {
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-memory-rpc-" + Guid.NewGuid().ToString("N"))).FullName;
            var global = Directory.CreateDirectory(Path.Combine(root, "global")).FullName;
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions { GlobalRoot = global, CurrentProjectPath = project, IsHeadless = true, StartPlugins = false },
                CancellationToken.None);
            var runtime = new CapturingRuntime();
            host.ModelProviderRegistry.RegisterOrReplace(Provider, () => runtime);
            return new(root, host, new MemoryService(host, Epoch), runtime);
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }

    private sealed class CapturingRuntime : IModelProviderSessionRuntime
    {
        public Dictionary<string, string> CreatedInstructions { get; } = new(StringComparer.Ordinal);
        public ModelProviderDescriptor Descriptor => Provider;
        public Task StartAsync(CancellationToken token = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken token = default) => Task.CompletedTask;
        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken token = default) => throw new NotSupportedException();
        public IModelProviderTurnExecutor CreateTurnExecutor() => throw new NotSupportedException();
        public Task<IAgentSession> CreateSessionAsync(AgentSessionCreateOptions options, CancellationToken token = default)
        {
            CreatedInstructions[options.SessionId!] = string.Join("\n",
                options.SystemMessage ?? string.Empty,
                options.DeveloperInstructions ?? string.Empty,
                options.SessionInstructions ?? string.Empty);
            return Task.FromResult<IAgentSession>(new CapturingSession(options.SessionId!, options.WorkingDirectory));
        }
        public Task<IAgentSession> ResumeSessionAsync(string id, AgentSessionResumeOptions options, CancellationToken token = default)
            => Task.FromResult<IAgentSession>(new CapturingSession(id, options.WorkingDirectory));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CapturingSession(string id, string? path) : IAgentSession
    {
        public ModelProviderId ProviderId => Provider.ProviderId;
        public string SessionId => id;
        public string? WorkspacePath => path;
        public async IAsyncEnumerable<AgentEvent> StreamEventsAsync([EnumeratorCancellation] CancellationToken token = default)
        { await Task.CompletedTask; yield break; }
        public IDisposable Subscribe(Action<AgentEvent> handler) => new Subscription();
        public Task<AgentRunId> SendAsync(AgentSendOptions options, CancellationToken token = default) => throw new NotSupportedException();
        public Task AbortAsync(CancellationToken token = default) => Task.CompletedTask;
        public Task<AgentRunId> SteerAsync(AgentSteerOptions options, CancellationToken token = default) => throw new NotSupportedException();
        public Task CompactAsync(CancellationToken token = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<AgentEvent>> GetHistoryAsync(CancellationToken token = default) => Task.FromResult<IReadOnlyList<AgentEvent>>([]);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        private sealed class Subscription : IDisposable { public void Dispose() { } }
    }
}
