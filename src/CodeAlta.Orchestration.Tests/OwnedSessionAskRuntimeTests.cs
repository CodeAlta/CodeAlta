using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

/// <summary>Production send-option/lifecycle adapter with deterministic, inert callbacks.</summary>
[TestClass]
public sealed class OwnedSessionAskRuntimeTests
{
    [TestMethod]
    public Task RealOwnedRoute_PropagatesAskIdRejectsPlainReplayAndClosesRetainedProducer()
        => RealFixture.Run();

    [TestMethod]
    public Task BusySession_QueuesAskAnswerAndDeliversWhenActiveRunEnds()
        => RealFixture.RunBusyQueue();

    [TestMethod]
    public async Task Compose_PreservesAllOptionsAndClosesBothAfterStartFailure()
    {
        var owner = new OwnedSessionAskService(true, static (_, _) => throw new AssertFailedException("No dispatch."));
        var execution = owner.CreateExecution(Guid.NewGuid(), "session", default);
        execution.Bind(Guid.NewGuid(), 1, new("fixture"));
        var failure = new InvalidOperationException("original start failure");
        var hook = new Hook(failure);
        var options = new AgentSendOptions
        {
            Input = AgentInput.Text("answer"), AskId = "original-ask", RunLifecycle = hook,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
        };
        var composed = execution.Compose(options);
        Assert.AreSame(options.Input, composed.Input);
        Assert.AreEqual(options.AskId, composed.AskId);
        Assert.AreSame(options.OnPermissionRequest, composed.OnPermissionRequest);
        Assert.IsNotNull(composed.AdditionalTools);
        Assert.AreSame(execution.Tool, composed.AdditionalTools.Single());
        Task? start = null;
        Task? close = null;
        try
        {
            start = composed.RunLifecycle!.StartedAsync(new("actual"), default);
            var caught = await Assert.ThrowsAsync<InvalidOperationException>(() => start);
            Assert.AreSame(failure, caught);
        }
        finally
        {
            close = composed.RunLifecycle!.ClosingAsync(new("actual"));
            owner.CloseAdmission();
            var drain = owner.DrainAsync();
            var all = Task.WhenAll(close, drain);
            try { await all.WithinAsync(TestTime.Seconds(5)); }
            catch (Exception ex) { ex.Data["OriginalJoin"] = all; ex.Data["AskOwner"] = owner; ex.Data["OriginalStart"] = start; throw; }
        }
        Assert.AreEqual(1, hook.Closed);
        Assert.IsFalse((await execution.Tool.Handler(OwnedSessionAskServiceTests.Invocation(), default)).Success);
    }

    [TestMethod]
    public async Task PartialStart_ClosesIndependentComponentsBeforeBlockedJoin()
    {
        var owner = new OwnedSessionAskService(true, static (_, _) => throw new AssertFailedException("No dispatch."));
        var execution = owner.CreateExecution(Guid.NewGuid(), "session", default);
        execution.Bind(Guid.NewGuid(), 1, new("fixture"));
        var first = new GatedClose();
        var failure = new InvalidOperationException("second start failed");
        var second = new Hook(failure);
        var lifecycle = execution.Compose(new() { Input = AgentInput.Text("ask"),
            RunLifecycle = OwnedSessionAskExecution.Combine(first, second) }).RunLifecycle!;
        Task? closing = null;
        try
        {
            var starting = lifecycle.StartedAsync(new("actual"), default);
            Assert.AreSame(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => starting));
            closing = lifecycle.ClosingAsync(new("actual"));
            await first.Entered.Task.WithinAsync(TestTime.Seconds(5));
            // First closing signals Entered synchronously; Combined invokes the second before awaiting both.
            // Use the second component's own readiness, never a scheduler-dependent counter assertion.
            await second.CloseEntered.Task.WithinAsync(TestTime.Seconds(5));
            Assert.IsFalse(closing.IsCompleted);
            Assert.IsFalse((await execution.Tool.Handler(OwnedSessionAskServiceTests.Invocation(), default)).Success);
        }
        finally
        {
            first.Release.TrySetResult();
            execution.Close();
            owner.CloseAdmission();
            var drain = owner.DrainAsync();
            var all = Task.WhenAll(closing ?? Task.CompletedTask, drain);
            try { await all.WithinAsync(TestTime.Seconds(5)); }
            catch (Exception ex) { ex.Data["OriginalJoin"] = all; ex.Data["AskOwner"] = owner; ex.Data["FirstComponent"] = first; throw; }
        }
    }

    [TestMethod]
    public void SubmissionContext_IsReferenceOwnedAndPreservesFirstValidReturn()
    {
        var a = new OwnedAskSubmission(Guid.NewGuid(), "ask");
        var b = new OwnedAskSubmission(a.ActionId, a.AskId);
        Assert.IsFalse(OwnedSessionCommandService.SameAskContext(a, b));
        Assert.IsFalse(OwnedSessionCommandService.SameAskContext(a, null));
        Assert.IsFalse(OwnedSessionCommandService.SameAskContext(null, a));
        Assert.IsTrue(OwnedSessionCommandService.SameAskContext(a, a));
        Assert.IsTrue(OwnedSessionCommandService.SameAskContext(null, null));
        a.RecordRunReturned(default);
        Assert.IsNull(a.PositiveRunId);
        a.RecordRunReturned(new("real"));
        a.RecordRunReturned(new("replacement"));
        Assert.AreEqual("real", a.PositiveRunId);
    }

    private sealed class Hook(Exception failure) : AgentRunLifecycle
    {
        internal int Closed { get; private set; }
        internal TaskCompletionSource CloseEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task StartedAsync(AgentRunId runId, CancellationToken executionToken) => Task.FromException(failure);
        public override Task ClosingAsync(AgentRunId runId) { Closed++; CloseEntered.TrySetResult(); return Task.CompletedTask; }
    }

    private sealed class GatedClose : AgentRunLifecycle
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task StartedAsync(AgentRunId runId, CancellationToken executionToken) => Task.CompletedTask;
        public override Task ClosingAsync(AgentRunId runId) { Entered.TrySetResult(); return Release.Task; }
    }

    // Source-only until parent audits all explicit-root/cache/shipped-content routes. Roots are never deleted.
    private sealed class RealFixture
    {
        private readonly List<Task> _originals = [];
        private readonly string _root = Path.Combine(Path.GetTempPath(), "CodeAlta-owned-ask-" + Guid.NewGuid().ToString("N"));
        private readonly Provider _provider = new();
        private CodeAltaHost? _host;
        private Task? _lifetime;
        private volatile bool _closing;
        private Task Keep(Task value) { lock (_originals) _originals.Add(value); return value; }
        private Task<T> Keep<T>(Task<T> value) { Keep((Task)value); return value; }

        internal static Task Run()
            => ExecuteAsync(static fixture => fixture.RunPrimaryScenarioAsync());

        internal static Task RunBusyQueue()
            => ExecuteAsync(static fixture => fixture.RunBusyQueueScenarioAsync(), askOnSecondSend: false);

        private static async Task ExecuteAsync(Func<RealFixture, Task> scenario, bool askOnSecondSend = true)
        {
            var fixture = new RealFixture();
            fixture._provider.AskOnSecondSend = askOnSecondSend;
            var launch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture._lifetime = fixture.RunOwned(launch.Task, scenario);
            launch.TrySetResult();
            var observation = fixture._lifetime.WithinAsync(TestTime.Seconds(30));
            try { await observation; }
            catch (Exception ex)
            {
                fixture._closing = true;
                ex.Data["RetainedFixture"] = fixture; ex.Data["RetainedRoot"] = fixture._root;
                ex.Data["OriginalLifetime"] = fixture._lifetime; ex.Data["OriginalObservation"] = observation;
                throw;
            }
            finally { fixture._provider.ReleaseAnswer.TrySetResult(); }
        }

        private async Task RunOwned(Task launch, Func<RealFixture, Task> scenario)
        {
            await launch;
            try
            {
                for (var node = new DirectoryInfo(Path.GetDirectoryName(_root)!); node is not null; node = node.Parent)
                    if ((node.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse ancestry.");
                if (Directory.Exists(_root) || File.Exists(_root)) throw new IOException("Fixture root exists.");
                var home = Path.Combine(_root, "home"); var global = Path.Combine(_root, "global");
                var projectRoot = Path.Combine(_root, "project"); var builtin = Path.Combine(_root, "builtin");
                foreach (var directory in new[] { home, global, projectRoot, builtin }) Directory.CreateDirectory(directory);
                Directory.CreateDirectory(Path.Combine(builtin, ".git"));
                File.WriteAllText(Path.Combine(builtin, ".git", "config"), "[core]\nignorecase = true\nexcludesfile = fixture.ignore\n");
                File.WriteAllText(Path.Combine(builtin, ".git", "fixture.ignore"), "");
                var catalog = new CatalogOptions { GlobalRoot = global };
                var project = await Keep(new ProjectCatalog(catalog).UpsertFromPathAsync(projectRoot, CancellationToken.None));
                var session = new SessionViewDescriptor
                {
                    SessionId = "session", Kind = SessionViewKind.ProjectSession, ProjectRef = project.Id,
                    ProviderId = "fixture", ProviderKey = "fixture", WorkingDirectory = projectRoot,
                    Title = "Ask fixture", ModelId = "fixture-model", AgentPromptId = "default", CreatedAt = DateTimeOffset.UtcNow,
                };
                var journals = new SessionViewJournalStore(catalog);
                await Keep(journals.EnsureHeaderAsync(session, CancellationToken.None));
                var store = journals.CreateSessionStore();
                await Keep(store.UpsertSessionAsync(new AgentSessionSummary
                {
                    SessionId = "session", ProviderId = new("fixture"), ProviderKey = "fixture", WorkingDirectory = projectRoot,
                    Title = session.Title, CreatedAt = session.CreatedAt, UpdatedAt = session.CreatedAt, ModelId = "fixture-model", AgentPromptId = "default",
                }, CancellationToken.None));
                await Keep(journals.AppendStateAsync(session, new SessionViewLocalState { ProviderKey = "fixture", ModelId = "fixture-model", AgentPromptId = "default" }, CancellationToken.None));
                Assert.IsNotNull(await Keep(store.GetSessionAsync("session", CancellationToken.None)));
                _host = await Keep(CodeAltaHost.CreateAsync(new()
                {
                    GlobalRoot = global, CurrentProjectPath = projectRoot, DiscoveryScope = new(home, _root), BuiltInSkillRoot = builtin,
                    StartPlugins = false, OwnsLogging = false, IsHeadless = true, PluginEnvironment = FrozenDictionary<string, string?>.Empty,
                    EnableOwnedAsks = true, ConfigureModelProviders = registry => registry.RegisterOrReplace(_provider.Descriptor, () => new Runtime(_provider)),
                }, CancellationToken.None));
                if (_closing) return; // A timed-out setup still owns and closes a late host.
                await scenario(this);
            }
            finally
            {
                _provider.ReleaseAnswer.TrySetResult(); // Release independently before any dependent join.
                if (_host is not null) await Keep(_host.DisposeAsync().AsTask());
                Task[] originals; lock (_originals) originals = [.. _originals];
                await Task.WhenAll(originals);
                // All task-owned roots are deliberately retained, including on success.
            }
        }

        private async Task RunPrimaryScenarioAsync()
        {
            var host = _host!;
            var send = host.Commands.AdmitSend(new("initial", "session", "ask"));
            Assert.IsNotNull(send.Receipt);
            await Keep(send.Receipt.Completion);
            var head = host.Commands.Asks.List("session").Head;
            Assert.IsNotNull(head);
            // The session is one that waits for the user, for a summary of every session.
            CollectionAssert.AreEqual(new[] { "session" }, host.Commands.Asks.ListWaitingSessions().ToArray());
            var action = new OwnedAskAction(Guid.NewGuid(), head.Handle, [new() { QuestionIndex = 0, FreeformText = "yes" }]);
            var answer = Keep(host.Commands.Asks.AnswerAsync(action, default));
            await Keep(_provider.AnswerEntered.Task);
            Assert.AreEqual(head.Handle.AskId, _provider.AnswerOptions!.AskId);
            // The run that carries the answer has started and goes on: the answer is admitted all the same,
            // where it was "submitting" until that run ended (a page waits 8 seconds for it).
            Assert.AreEqual("admitted", (await Keep(answer.WithinAsync(TestTime.Seconds(10)))).Status);
            Assert.IsFalse(_provider.ReleaseAnswer.Task.IsCompleted);
            Assert.AreEqual("fake-2", host.Commands.Asks.Observe(action.ActionId, head.Handle)!.RunId);
            var formatted = AltaAskAnswerMarkdownFormatter.Format(head.Request, action.Answers);
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict,
                host.Commands.AdmitSend(new(action.ActionId.ToString("D"), "session", formatted)).Kind);
            Assert.AreEqual(1, _provider.Attachments);
            Assert.IsFalse((await Keep(_provider.FirstTool!.Handler(OwnedSessionAskServiceTests.Invocation(), default))).Success);
            // The run of the answer asked again: that ask is the head now.
            var next = host.Commands.Asks.List("session").Head!;
            Assert.AreNotEqual(head.Handle.AskId, next.Handle.AskId);
            _provider.ReleaseAnswer.TrySetResult();
            // Reverse collision: a public send reserves the exact key and text before the ask action. The send of the
            // answer leaves the session once its released run has returned.
            var second = new OwnedAskAction(Guid.NewGuid(), next.Handle, [new() { QuestionIndex = 0, FreeformText = "next" }]);
            var nextText = AltaAskAnswerMarkdownFormatter.Format(next.Request, second.Answers);
            var deadline = DateTimeOffset.UtcNow + TestTime.Seconds(10);
            OwnedSessionCommandAdmission plain;
            while ((plain = host.Commands.AdmitSend(new(second.ActionId.ToString("D"), "session", nextText))).Kind == OwnedSessionCommandAdmissionKind.Busy
                && DateTimeOffset.UtcNow < deadline)
                await Keep(Task.Delay(10));
            Assert.IsNotNull(plain.Receipt);
            await Keep(plain.Receipt.Completion);
            Assert.AreEqual("not_admitted", (await Keep(host.Commands.Asks.AnswerAsync(second, default))).Status);
        }

        private async Task RunBusyQueueScenarioAsync()
        {
            var host = _host!;
            var send = host.Commands.AdmitSend(new("initial", "session", "ask"));
            Assert.IsNotNull(send.Receipt);
            await Keep(send.Receipt.Completion);
            var head = host.Commands.Asks.List("session").Head;
            Assert.IsNotNull(head);

            // Start an active turn on the session (e.g. a sub-agent/job prompt) while the ask is still pending.
            var busySend = host.Commands.AdmitSend(new("bg-work", "session", "background work"));
            Assert.IsNotNull(busySend.Receipt);
            await Keep(_provider.AnswerEntered.Task.WithinAsync(TestTime.Seconds(10)));

            // Answering the ask while busy queues it durably instead of returning not_admitted.
            var action = new OwnedAskAction(Guid.NewGuid(), head.Handle, [new() { QuestionIndex = 0, FreeformText = "queued answer" }]);
            var disposition = await Keep(host.Commands.Asks.AnswerAsync(action, default).WithinAsync(TestTime.Seconds(10)));
            Assert.AreEqual("admitted", disposition.Status);
            Assert.IsNull(disposition.Reason);
            Assert.IsNotNull(disposition.RunId);
            StringAssert.StartsWith(disposition.RunId, "queue-");
            Assert.IsNull(host.Commands.Asks.List("session").Head);

            // Once the active turn finishes, the queued answer drains with UserAnswer provenance and the formatted text.
            _provider.ReleaseAnswer.TrySetResult();
            await Keep(busySend.Receipt.Completion.WithinAsync(TestTime.Seconds(10)));
            await Keep(_provider.ThirdEntered.Task.WithinAsync(TestTime.Seconds(10)));
            Assert.IsNotNull(_provider.ThirdOptions);
            Assert.AreEqual(AgentPromptProvenance.UserAnswer, _provider.ThirdOptions.Provenance);
            var thirdText = string.Join("\n", _provider.ThirdOptions.Input.Items.OfType<AgentInputItem.Text>().Select(static item => item.Value));
            StringAssert.Contains(thirdText, "queued answer");
        }
    }

    private sealed class Provider
    {
        internal ModelProviderDescriptor Descriptor { get; } = new(new("fixture"), "Inert ask fixture") { DefaultModelId = "fixture-model" };
        internal bool AskOnSecondSend = true;
        internal int Sends;
        internal int Attachments;
        internal AgentToolDefinition? FirstTool;
        internal AgentSendOptions? AnswerOptions;
        internal AgentSendOptions? ThirdOptions;
        internal TaskCompletionSource AnswerEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseAnswer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ThirdEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class Runtime(Provider owner) : IModelProviderSessionRuntime
    {
        public ModelProviderDescriptor Descriptor => owner.Descriptor;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default) => throw new AssertFailedException("No probe allowed.");
        public IModelProviderTurnExecutor CreateTurnExecutor() => throw new AssertFailedException("No real provider allowed.");
        public Task<IAgentSession> CreateSessionAsync(AgentSessionCreateOptions options, CancellationToken cancellationToken = default)
        { owner.Attachments++; return Task.FromResult<IAgentSession>(new Session(owner, options.SessionId!, options.WorkingDirectory)); }
        public Task<IAgentSession> ResumeSessionAsync(string sessionId, AgentSessionResumeOptions options, CancellationToken cancellationToken = default)
        { owner.Attachments++; return Task.FromResult<IAgentSession>(new Session(owner, sessionId, options.WorkingDirectory)); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class Session(Provider owner, string sessionId, string? workingDirectory) : IAgentSession
    {
        private readonly Lock _gate = new();
        private readonly List<Action<AgentEvent>> _handlers = [];

        public ModelProviderId ProviderId => owner.Descriptor.ProviderId;
        public string SessionId => sessionId;
        public string? WorkspacePath => workingDirectory;
        public async IAsyncEnumerable<AgentEvent> StreamEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        { await Task.CompletedTask; yield break; }
        public IDisposable Subscribe(Action<AgentEvent> handler)
        {
            lock (_gate) _handlers.Add(handler);
            return new Subscription(this, handler);
        }

        private void Unsubscribe(Action<AgentEvent> handler)
        {
            lock (_gate) _handlers.Remove(handler);
        }

        private void Publish(AgentEvent @event)
        {
            Action<AgentEvent>[] snapshot;
            lock (_gate) snapshot = [.. _handlers];
            foreach (var handler in snapshot) handler(@event);
        }

        public async Task<AgentRunId> SendAsync(AgentSendOptions options, CancellationToken cancellationToken = default)
        {
            var send = ++owner.Sends;
            var run = new AgentRunId("fake-" + send);
            try
            {
                if (options.RunLifecycle is not null) await options.RunLifecycle.StartedAsync(run, cancellationToken);
                var tool = options.AdditionalTools!.Single();
                if (send == 1) owner.FirstTool = tool;
                if (send == 1 || (send == 2 && owner.AskOnSecondSend))
                    Assert.IsTrue((await tool.Handler(OwnedSessionAskServiceTests.Invocation(), cancellationToken)).Success);
                if (send == 2)
                {
                    owner.AnswerOptions = options; owner.AnswerEntered.TrySetResult();
                    await owner.ReleaseAnswer.Task;
                }
                else if (send == 3)
                {
                    owner.ThirdOptions = options; owner.ThirdEntered.TrySetResult();
                }
                cancellationToken.ThrowIfCancellationRequested();
                return run;
            }
            finally
            {
                Publish(new AgentSessionUpdateEvent(ProviderId, sessionId, DateTimeOffset.UtcNow, run, AgentSessionUpdateKind.Idle, "idle"));
                if (options.RunLifecycle is not null) await options.RunLifecycle.ClosingAsync(run);
            }
        }
        public Task AbortAsync(CancellationToken cancellationToken = default) { owner.ReleaseAnswer.TrySetResult(); return Task.CompletedTask; }
        public Task<AgentRunId> SteerAsync(AgentSteerOptions options, CancellationToken cancellationToken = default) => throw new AssertFailedException("No steer.");
        public Task CompactAsync(CancellationToken cancellationToken = default) => throw new AssertFailedException("No compact.");
        public Task<IReadOnlyList<AgentEvent>> GetHistoryAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AgentEvent>>([]);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Subscription(Session session, Action<AgentEvent> handler) : IDisposable
        {
            public void Dispose() => session.Unsubscribe(handler);
        }
    }
}
