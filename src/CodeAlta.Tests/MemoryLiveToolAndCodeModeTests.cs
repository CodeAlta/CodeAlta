using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Memory;
using CodeAlta.CodeMode;
using CodeAlta.Hosting;
using CodeAlta.LiveTool;
using CodeAlta.LiveTool.Scripts;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Memory;

namespace CodeAlta.Tests;

[TestClass]
public sealed class MemoryLiveToolAndCodeModeTests
{
    private static readonly string TestProjectId = Guid.CreateVersion7().ToString("D");

    private static async Task<(SessionRuntimeService Runtime, AltaCommandDispatcher Dispatcher, AltaScriptBinding Binding, string ProjectDir)> CreateHarnessAsync(string rootPath)
    {
        var globalRoot = Path.Combine(rootPath, "global");
        var stateRoot = Path.Combine(rootPath, "state");
        var projectDir = Path.Combine(rootPath, "repo");
        Directory.CreateDirectory(globalRoot);
        Directory.CreateDirectory(stateRoot);
        Directory.CreateDirectory(projectDir);

        var catalogOptions = new CatalogOptions { GlobalRoot = globalRoot, StateRoot = stateRoot };
        var projectCatalog = new ProjectCatalog(catalogOptions);
        var sessionViewCatalog = new SessionViewCatalog(catalogOptions);
        var hub = new AgentHub(new ModelProviderRegistry());
        var agentSessionCatalog = new AgentSessionCatalog(sessionViewCatalog.JournalStore.CreateSessionStore());
        var templates = new AgentInstructionTemplateProvider(catalogOptions: catalogOptions);

        var runtime = new SessionRuntimeService(hub, agentSessionCatalog, projectCatalog, sessionViewCatalog, templates, catalogOptions);
        await projectCatalog.SaveAsync(new ProjectDescriptor
        {
            Id = TestProjectId,
            Slug = "repo",
            Name = "repo",
            DisplayName = "Repo",
            ProjectPath = projectDir,
        }, "test", CancellationToken.None);

        var registry = new AltaCommandRegistry();
        var services = new AltaServiceCollection()
            .Add(catalogOptions)
            .Add(projectCatalog)
            .Add(sessionViewCatalog)
            .Add(new SpaceCatalog(projectCatalog))
            .Add(runtime)
            .Add(registry);
        var dispatcher = new AltaCommandDispatcher(registry, services);
        var binding = new AltaScriptBinding(dispatcher.Describe(AltaCallerIdentity.Cli, projectDir), runsCommandLines: true);
        return (runtime, dispatcher, binding, projectDir);
    }

    [TestMethod]
    public async Task CodeMode_AltaMemoryNamespace_DescribesAndExecutesFullCrudEndToEnd()
    {
        using var temp = TestTempDirectory.Create();
        var (runtime, dispatcher, binding, projectDir) = await CreateHarnessAsync(temp.Path);
        await using (runtime)
        {
            // 1. Verify Code Mode exposes typed declarations for all `alta.memory.*` commands.
            var api = new CodeModeApi(binding.Functions);
            var paths = binding.Functions.Select(static f => f.Path).ToHashSet(StringComparer.Ordinal);
            Assert.IsTrue(paths.Contains("alta.memory.list"));
            Assert.IsTrue(paths.Contains("alta.memory.read"));
            Assert.IsTrue(paths.Contains("alta.memory.search"));
            Assert.IsTrue(paths.Contains("alta.memory.save"));
            Assert.IsTrue(paths.Contains("alta.memory.delete"));
            Assert.IsTrue(paths.Contains("alta.memory.promote"));
            StringAssert.Contains(api.Declarations, "memory: {");

            // 2. Execute a real Code Mode JS script that saves, lists, reads, searches, and deletes a memory!
            var caller = AltaCallerIdentity.Host with { SourceProjectId = TestProjectId, ScriptRunId = "run-mem-1" };
            var host = new CodeModeHost(api, new CodeModeScriptCache());
            var result = await host.RunAsync(CodeModeSource.Prepare("""
                const saved = await alta.memory.save({
                  scope: "project",
                  type: "feedback",
                  name: "Prefer Debug build",
                  description: "Always compile with -c Debug when Release is running",
                  stdin: "On Windows the Release binary is locked while Desktop runs."
                });
                const listed = await alta.memory.list({ scope: "project" });
                const read = await alta.memory.read({ id: saved.id, scope: "project" });
                const found = await alta.memory.search({ query: "Release binary locked" });
                const deleted = await alta.memory.delete({ id: saved.id, scope: "project" });
                return { saved, listCount: listed.length, readBody: read.body, foundCount: found.length, trashed: deleted.trashed };
                """),
                new AltaScriptCallHandler(dispatcher, binding, caller, projectDir));

            Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
            using var doc = JsonDocument.Parse(result.ValueJson!);
            Assert.AreEqual(false, doc.RootElement.GetProperty("saved").GetProperty("pending").GetBoolean());
            Assert.IsTrue(doc.RootElement.GetProperty("listCount").GetInt32() >= 2); // item + summary
            StringAssert.Contains(doc.RootElement.GetProperty("readBody").GetString(), "Release binary is locked");
            Assert.IsTrue(doc.RootElement.GetProperty("foundCount").GetInt32() >= 2); // hit + summary
            Assert.IsTrue(doc.RootElement.GetProperty("trashed").GetBoolean());
        }
    }

    [TestMethod]
    public void AltaSandboxGate_AllowsOnlyExplicitMemoryVerbsAndRefusesDeleteAndPromote()
    {
        Assert.IsTrue(AltaSandboxGate.Allows("alta memory list"));
        Assert.IsTrue(AltaSandboxGate.Allows("alta memory read"));
        Assert.IsTrue(AltaSandboxGate.Allows("alta memory search"));
        Assert.IsTrue(AltaSandboxGate.Allows("alta memory save"));

        Assert.IsFalse(AltaSandboxGate.Allows("alta memory delete"), "Sandboxed sessions must not delete memories.");
        Assert.IsFalse(AltaSandboxGate.Allows("alta memory promote"), "Sandboxed sessions must not promote memories.");
    }

    [TestMethod]
    public async Task PromptSnapshot_StaysByteIdenticalAcrossSavesAndRefreshesOnlyOnCompaction()
    {
        using var temp = TestTempDirectory.Create();
        var (runtime, _, _, projectDir) = await CreateHarnessAsync(temp.Path);
        await using (runtime)
        {
            var project = new ProjectDescriptor { Id = TestProjectId, Slug = "repo", DisplayName = "Repo", ProjectPath = projectDir };
            var session = new SessionViewDescriptor
            {
                SessionId = "sess-cache-1",
                ProviderId = "codex",
                ProviderKey = "codex",
                ProjectRef = TestProjectId,
                WorkingDirectory = projectDir,
                Kind = SessionViewKind.ProjectSession,
                CreatedAt = DateTimeOffset.UtcNow,
            };

            var snap1 = await runtime.EnsureSessionMemorySnapshotAsync(session, project, "codex", "gpt-5", CancellationToken.None);
            Assert.IsNotNull(snap1);
            StringAssert.Contains(snap1, "No memories are stored yet");

            // Save a new memory mid-session: snapshot MUST remain byte-identical!
            var principal = await runtime.ResolveSessionMemoryPrincipalAsync(session, project, CancellationToken.None);
            var saved = await runtime.MemoryStore.SaveAsync(principal, new MemorySaveRequest(
                MemoryScope.Project, null, MemoryType.Project, "Freeze Friday", "Deploy freeze", "Freeze begins 2026-12-11."));
            Assert.IsTrue(saved.Succeeded);

            var snap2 = await runtime.EnsureSessionMemorySnapshotAsync(session, project, "codex", "gpt-5", CancellationToken.None);
            Assert.AreEqual(snap1, snap2, "Prompt memory snapshot must remain byte-identical across mid-session saves.");

            // Compaction clears the snapshot -> next window sees the new memory!
            await runtime.ClearSessionMemorySnapshotAsync(session, CancellationToken.None);
            var snap3 = await runtime.EnsureSessionMemorySnapshotAsync(session, project, "codex", "gpt-5", CancellationToken.None);
            Assert.AreNotEqual(snap1, snap3);
            StringAssert.Contains(snap3!, "Freeze Friday");
        }
    }

    [TestMethod]
    public void MemoryPromptHelper_EmitsCodeModeGuidanceAndHonestOffNote()
    {
        var codeModeOnly = MemoryPromptHelper.BuildMemoryIndexSection(MemoryMode.ReadWrite, "## Project (feedback)\n- `fb1` — Title: Desc", codeMode: "only");
        Assert.IsNotNull(codeModeOnly);
        StringAssert.Contains(codeModeOnly, "alta.memory.list");
        StringAssert.Contains(codeModeOnly, "alta.memory.save");
        StringAssert.Contains(codeModeOnly, "codemode.describe");

        var codeModeOn = MemoryPromptHelper.BuildMemoryIndexSection(MemoryMode.ReadWrite, "## Project (feedback)\n- `fb1` — Title: Desc", codeMode: "on");
        Assert.IsNotNull(codeModeOn);
        StringAssert.Contains(codeModeOn, "alta memory list");
        StringAssert.Contains(codeModeOn, "alta.memory.save");

        var offNote = MemoryPromptHelper.BuildModeChangeNote(MemoryMode.Off);
        StringAssert.Contains(offNote, "already included in earlier turns remains in provider conversation history");

        // Grouped auto-recall clearly distinguishes same-slug records across different scopes.
        var now = DateTimeOffset.UtcNow;
        var recall = MemoryPromptHelper.BuildAutoRecallNote([
            new MemoryRecord("release-process", MemoryScope.Project, "repo-1", MemoryBucket.Active, MemoryType.Project, MemoryOrigin.User, "Project release", "Desc", "Release on Thursdays.", now, now, "r1", "f1", []),
            new MemoryRecord("release-process", MemoryScope.User, null, MemoryBucket.Active, MemoryType.User, MemoryOrigin.User, "Personal release checklist", "Desc", "Check changelog.", now, now, "r2", "f2", []),
        ]);
        Assert.IsNotNull(recall);
        StringAssert.Contains(recall, "## Project (project)");
        StringAssert.Contains(recall, "## User (user)");
        StringAssert.Contains(recall, "Release on Thursdays.");
        StringAssert.Contains(recall, "Check changelog.");
    }

    [TestMethod]
    public async Task ClaudeMemoryImporter_PreviewsAndImportsIdempotentlySkippingSecrets()
    {
        using var temp = TestTempDirectory.Create();
        var claudeMemDir = Path.Combine(temp.Path, "claude-mem");
        Directory.CreateDirectory(claudeMemDir);

        File.WriteAllText(Path.Combine(claudeMemDir, "MEMORY.md"), "# Index\n");
        File.WriteAllText(Path.Combine(claudeMemDir, "feedback_tests.md"), """
            ---
            name: Run no-build tests
            description: Pass --no-build after dotnet build
            type: feedback
            ---
            Always pass --no-build so frontend RPC generation does not race.
            """);
        File.WriteAllText(Path.Combine(claudeMemDir, "leaked.md"), "token = ghp_" + new string('X', 36));

        var store = new MemoryStore(Path.Combine(temp.Path, "memory"));
        var person = new MemoryPrincipal { IsPerson = true, SpaceId = "personal", ProjectKey = "repo-key" };

        var preview = await ClaudeMemoryImporter.PreviewAsync(store, person, claudeMemDir);
        Assert.IsTrue(preview.Found);
        Assert.AreEqual(2, preview.CandidateCount);
        Assert.AreEqual(1, preview.NewCount);
        Assert.AreEqual(1, preview.RejectedCount);

        var imported = await ClaudeMemoryImporter.ImportAsync(store, person, claudeMemDir);
        Assert.IsTrue(imported.Succeeded, imported.ErrorMessage);
        Assert.AreEqual(1, imported.ImportedCount);
        Assert.AreEqual(1, imported.RejectedCount);

        // Second run is idempotent!
        var second = await ClaudeMemoryImporter.ImportAsync(store, person, claudeMemDir);
        Assert.AreEqual(0, second.ImportedCount);
        Assert.AreEqual(1, second.SkippedDuplicateCount);
    }

    [TestMethod]
    public async Task RunScopedMemoryAuthority_EnforcesHumanOnlyAcrossOverlappingSendsProviderRunsSteersAndCliMcp()
    {
        using var temp = TestTempDirectory.Create();
        var globalRoot = Path.Combine(temp.Path, "global");
        var stateRoot = Path.Combine(temp.Path, "state");
        var projectDir = Path.Combine(temp.Path, "repo");
        Directory.CreateDirectory(globalRoot);
        Directory.CreateDirectory(stateRoot);
        Directory.CreateDirectory(projectDir);

        var catalogOptions = new CatalogOptions { GlobalRoot = globalRoot, StateRoot = stateRoot };
        var projectCatalog = new ProjectCatalog(catalogOptions);
        var sessionViewCatalog = new SessionViewCatalog(catalogOptions);
        var provider = new ScriptedMemoryTurnProvider();
        var providerRegistry = new ModelProviderRegistry();
        providerRegistry.RegisterOrReplace(provider.Descriptor, () => provider);
        var hub = new AgentHub(providerRegistry, stateRootPath: stateRoot);
        var agentSessionCatalog = new AgentSessionCatalog(sessionViewCatalog.JournalStore.CreateSessionStore());
        var templates = new AgentInstructionTemplateProvider(catalogOptions: catalogOptions);

        await using var runtime = new SessionRuntimeService(hub, agentSessionCatalog, projectCatalog, sessionViewCatalog, templates, catalogOptions);
        var project = new ProjectDescriptor { Id = TestProjectId, Slug = "repo", Name = "repo", DisplayName = "Repo", ProjectPath = projectDir };
        await projectCatalog.SaveAsync(project, "test", CancellationToken.None);

        var exec = new SessionExecutionOptions
        {
            ProviderId = provider.Descriptor.ProviderId,
            ProviderKey = provider.Descriptor.ProviderId.Value,
            WorkingDirectory = projectDir,
            Model = "fake-model",
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        };

        var session = await runtime.CreateProjectSessionAsync(project, exec, title: "Human Root", CancellationToken.None);

        async Task<bool> TrySaveDuringRunAsync(string title)
        {
            var principal = await runtime.ResolveSessionMemoryPrincipalAsync(session, project, CancellationToken.None);
            var res = await runtime.MemoryStore.SaveAsync(principal, new MemorySaveRequest(
                MemoryScope.Project, null, MemoryType.Project, title, "Desc", "Body"));
            return res.Succeeded;
        }

        // 1. Overlapping sends: a human send waiting behind an active non-human run MUST NOT lift the non-human run's restriction!
        var nonHumanEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseNonHuman = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nonHumanWriteBeforeOverlap = false;
        var nonHumanWriteWhileHumanWaits = false;
        var humanWriteAfterNonHuman = false;
        var callIndex = 0;

        provider.OnExecute = async (_, ct) =>
        {
            var idx = Interlocked.Increment(ref callIndex);
            if (idx == 1)
            {
                nonHumanWriteBeforeOverlap = await TrySaveDuringRunAsync("From Job Before");
                nonHumanEntered.TrySetResult();
                await releaseNonHuman.Task.WaitAsync(ct);
                nonHumanWriteWhileHumanWaits = await TrySaveDuringRunAsync("From Job While Human Waits");
            }
            else if (idx == 2)
            {
                humanWriteAfterNonHuman = await TrySaveDuringRunAsync("From Waiting Human");
            }
        };

        var jobSendTask = runtime.SendAsync(session, exec, new AgentSendOptions
        {
            Input = AgentInput.Text("Background job done"),
            Provenance = AgentPromptProvenance.BackgroundJob,
        }, CancellationToken.None);
        await nonHumanEntered.Task.WithinAsync(TestTime.Seconds(10));

        // Queue a human send while the non-human run still holds the run gate!
        var humanSendTask = runtime.SendAsync(session, exec, new AgentSendOptions
        {
            Input = AgentInput.Text("Remember this human fact"),
        }, CancellationToken.None);
        await Task.Delay(50);
        releaseNonHuman.TrySetResult();
        await Task.WhenAll(jobSendTask, humanSendTask).WithinAsync(TestTime.Seconds(10));

        Assert.IsFalse(nonHumanWriteBeforeOverlap, "Background-job turn must not write memories.");
        Assert.IsFalse(nonHumanWriteWhileHumanWaits, "A waiting human send must not lift the active non-human run's memory restriction.");
        Assert.IsTrue(humanWriteAfterNonHuman, "The admitted human turn must be allowed to write memories.");

        // 2. Provider-initiated turn in the same human session MUST be restricted to ReadOnly!
        var providerTurnRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerTurnWrite = true;
        provider.OnExecute = async (_, _) =>
        {
            providerTurnWrite = await TrySaveDuringRunAsync("From Provider Turn");
            providerTurnRan.TrySetResult();
        };
        provider.TriggerProviderTurn(session.SessionId, "Claude Code started a turn by itself.");
        await providerTurnRan.Task.WithinAsync(TestTime.Seconds(10));
        Assert.IsFalse(providerTurnWrite, "Provider-initiated turn must not write memories.");

        // 3. Non-human steer delivered to an active human turn: allowed BEFORE steer is consumed, refused AFTER steer is consumed!
        var humanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBeforeSteer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeBeforeSteerConsumed = false;
        var writeAfterSteerConsumed = true;
        var steerSegment = 0;

        provider.OnExecute = async (_, ct) =>
        {
            var seg = Interlocked.Increment(ref steerSegment);
            if (seg == 1)
            {
                humanStarted.TrySetResult();
                await releaseBeforeSteer.Task.WaitAsync(ct);
                // Steer is queued/not yet consumed (or withdrawn) -> human turn still has write authority!
                writeBeforeSteerConsumed = await TrySaveDuringRunAsync("Before Steer Consumed");
            }
            else if (seg == 2)
            {
                // Steer was consumed -> run is now restricted!
                writeAfterSteerConsumed = await TrySaveDuringRunAsync("After Steer Consumed");
            }
        };

        var steeredRun = runtime.SendAsync(session, exec, new AgentSendOptions { Input = AgentInput.Text("Start work") }, CancellationToken.None);
        await humanStarted.Task.WithinAsync(TestTime.Seconds(10));

        // First steer a non-human input and immediately withdraw it — withdrawn steer must not restrict the run.
        await runtime.SteerAsync(session, exec, new AgentSteerOptions
        {
            Input = AgentInput.Text("Withdrawn reminder"),
            Provenance = AgentPromptProvenance.Reminder,
            WithdrawalId = "w-1",
        }, CancellationToken.None);
        Assert.IsTrue(await runtime.TryWithdrawSteerAsync(session, "w-1", CancellationToken.None));

        // Now steer a non-human job input that WILL be consumed on the next segment.
        await runtime.SteerAsync(session, exec, new AgentSteerOptions
        {
            Input = AgentInput.Text("Job finished mid-run"),
            Provenance = AgentPromptProvenance.BackgroundJob,
        }, CancellationToken.None);
        releaseBeforeSteer.TrySetResult();
        await steeredRun.WithinAsync(TestTime.Seconds(10));

        Assert.IsTrue(writeBeforeSteerConsumed, "Unconsumed/withdrawn steer must not restrict the human turn yet.");
        Assert.IsFalse(writeAfterSteerConsumed, "Consuming a non-human steer must cap the executing run at ReadOnly.");

        // 4. CLI and MCP callers sending via alta session send to a human root session MUST be refused memory writes,
        // unless OnBehalfOfUser is true!
        var registry = new AltaCommandRegistry();
        var services = new AltaServiceCollection()
            .Add(catalogOptions)
            .Add(projectCatalog)
            .Add(sessionViewCatalog)
            .Add(new SpaceCatalog(projectCatalog))
            .Add(runtime)
            .Add(registry);
        var dispatcher = new AltaCommandDispatcher(registry, services);

        var cliWrite = true;
        provider.OnExecute = async (_, _) => cliWrite = await TrySaveDuringRunAsync("From Cli Caller");
        var cliExec = await dispatcher.InvokeAsync(["session", "send", session.SessionId, "--stdin"], stdin: "Run from CLI", caller: AltaCallerIdentity.Cli, cwd: projectDir, cancellationToken: CancellationToken.None);
        Assert.AreEqual(0, cliExec.ExitCode);
        Assert.IsFalse(cliWrite, "CLI caller sending to a human session must not write memories.");

        // A client of the MCP server hands its prompt over and goes on: the send returns while the run it started goes on.
        var mcpWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.OnExecute = async (_, _) => mcpWrite.TrySetResult(await TrySaveDuringRunAsync("From Mcp Caller"));
        var mcpCaller = new AltaCallerIdentity { Kind = "mcp" };
        var mcpExec = await dispatcher.InvokeAsync(["session", "send", session.SessionId, "--stdin"], stdin: "Run from MCP", caller: mcpCaller, cwd: projectDir, cancellationToken: CancellationToken.None);
        Assert.AreEqual(0, mcpExec.ExitCode);
        Assert.IsFalse(await mcpWrite.Task.WithinAsync(TestTime.Seconds(10)), "MCP caller sending to a human session must not write memories.");
        // Its run ends before the next caller sends: that one runs with its own handler.
        await runtime.WhenSettledAsync(session.SessionId).WithinAsync(TestTime.Seconds(10));

        var onBehalfWrite = false;
        provider.OnExecute = async (_, _) => onBehalfWrite = await TrySaveDuringRunAsync("From OnBehalfOfUser Caller");
        var mobileCaller = new AltaCallerIdentity { Kind = "plugin", OnBehalfOfUser = true };
        var mobileExec = await dispatcher.InvokeAsync(["session", "send", session.SessionId, "--stdin"], stdin: "Run from phone", caller: mobileCaller, cwd: projectDir, cancellationToken: CancellationToken.None);
        Assert.AreEqual(0, mobileExec.ExitCode);
        Assert.IsTrue(onBehalfWrite, "Caller acting OnBehalfOfUser must retain interactive user write authority.");
    }

    private sealed class ScriptedMemoryTurnProvider : IAgentModelProviderRuntime, IModelProviderTurnExecutor, IAgentProviderInitiatedTurns
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Action> _handlers = new(StringComparer.Ordinal);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _pendingTurns = new(StringComparer.Ordinal);

        public Func<AgentTurnRequest, CancellationToken, Task>? OnExecute { get; set; }

        public ModelProviderDescriptor Descriptor { get; } = new(new ModelProviderId("fake-mem"), "Fake Mem") { DefaultModelId = "fake-model" };

        public ModelProviderRuntimeDescriptor RuntimeDescriptor { get; } = new()
        {
            ProtocolFamily = "test",
            ProviderKey = "fake-mem",
            DisplayName = "Fake Mem",
            TransportKind = AgentTransportKind.OpenAIResponses,
        };

        public IModelProviderModelCatalog? ModelCatalog => null;

        public AgentRuntimeProviderRegistration CreateProviderRegistration() => new() { Provider = RuntimeDescriptor, TurnExecutor = this };

        public IModelProviderTurnExecutor CreateTurnExecutor() => this;

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ModelProviderProbeResult
            {
                ProviderId = Descriptor.ProviderId,
                Availability = ModelProviderAvailability.Ready,
                Models = [new AgentModelInfo("fake-model", DisplayName: "Fake Model")],
                SelectedModelId = "fake-model",
            });

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public IDisposable OnProviderTurn(string sessionId, Action handler)
        {
            _handlers[sessionId] = handler;
            return new RemoveOnDispose(_handlers, sessionId);
        }

        public string? GetPendingProviderTurn(string sessionId)
            => _pendingTurns.TryRemove(sessionId, out var msg) ? msg : null;

        public void TriggerProviderTurn(string sessionId, string message)
        {
            _pendingTurns[sessionId] = message;
            if (_handlers.TryGetValue(sessionId, out var handler))
            {
                handler();
            }
        }

        public async Task<AgentTurnResponse> ExecuteTurnAsync(
            AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            CancellationToken cancellationToken = default)
        {
            if (OnExecute is { } hook)
            {
                await hook(request, cancellationToken).ConfigureAwait(false);
            }

            var contentId = "content-" + Guid.NewGuid().ToString("N");
            await onUpdate(new AgentTurnDelta { Kind = AgentContentKind.Assistant, ContentId = contentId, Text = "ok" }, cancellationToken).ConfigureAwait(false);
            return new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, [new AgentMessagePart.Text("ok")]),
                RequiresProviderFollowUp = false,
            };
        }

        private sealed class RemoveOnDispose(System.Collections.Concurrent.ConcurrentDictionary<string, Action> map, string key) : IDisposable
        {
            public void Dispose() => map.TryRemove(key, out _);
        }
    }
}
