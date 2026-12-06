using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Compaction;

namespace CodeAlta.Tests;

/// <summary>
/// The context a session of a llama.cpp model uses: an unloaded model reports no context of its own, and the session
/// re-reads the catalog until the model loads, taking then the context it runs with.
/// </summary>
[TestClass]
public sealed class AgentSessionLlamaContextTests
{
    [TestMethod]
    public Task Session_ReResolvesTheContext_OnceTheLlamaModelLoads() => Fixture.RunAsync(async f =>
    {
        await f.Wait(f.Send("first prompt"));
        await f.Wait(f.Send("second prompt"));

        Assert.AreEqual(2, f.Executor.TurnContexts.Count, "One turn per prompt, no other reads of the model.");
        Assert.IsNull(f.Executor.TurnContexts[0], "Before the model loads it reports no real context.");
        Assert.AreEqual(160_000L, f.Executor.TurnContexts[1], "Once the model loads, the session uses the context it runs with.");
    });

    private sealed class Fixture
    {
        private readonly object _gate = new();
        private readonly List<Task> _work = [];
        private readonly List<Exception> _failures = [];
        private readonly string _root = Path.Combine(Path.GetTempPath(), "CodeAlta-llama-context-" + Guid.NewGuid().ToString("N"));
        internal string SessionId { get; } = Guid.CreateVersion7().ToString();
        internal CatalogExecutor Executor { get; } = new();
        internal AgentSession Session { get; private set; } = null!;
        internal FileSystemAgentSessionStore Store { get; private set; } = null!;
        internal CancellationToken Token { get; private set; }
        private Task? _lifetime;

        internal Task<T> Keep<T>(Task<T> task) { lock (_gate) _work.Add(task); return task; }
        internal Task Keep(Task task) { lock (_gate) _work.Add(task); return task; }
        internal Task<T> Wait<T>(Task<T> task) => Keep(task.WithinAsync(TestTime.Seconds(5)));
        internal Task<AgentRunId> Send(string text) => Keep(Session.SendAsync(new AgentSendOptions { Input = AgentInput.Text(text) }, Token));

        internal static async Task RunAsync(Func<Fixture, Task> body)
        {
            var f = new Fixture();
            f._lifetime = f.RunOwnedAsync(body);
            try { await f._lifetime.WithinAsync(TestTime.Seconds(30)); }
            catch (Exception ex) { lock (f._gate) f._failures.Add(ex); }
            finally
            {
                // A timeout is a permanent failure, never permission to dispose a live session/source.
                try { await f._lifetime.WithinAsync(TestTime.Seconds(5)); }
                catch (Exception ex) { lock (f._gate) f._failures.Add(ex); }
            }
            Exception[] failures;
            lock (f._gate) failures = [.. f._failures];
            if (failures.Length > 0)
            {
                var error = new AggregateException("Llama context fixture retained at " + f._root, failures);
                error.Data["RetainedFixture"] = f;
                throw error;
            }
        }

        private async Task RunOwnedAsync(Func<Fixture, Task> body)
        {
            using var cancellation = new CancellationTokenSource();
            Token = cancellation.Token;
            try
            {
                for (var node = new DirectoryInfo(Path.GetDirectoryName(_root)!); node is not null; node = node.Parent)
                    if ((node.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse fixture ancestry.");
                if (Directory.Exists(_root) || File.Exists(_root)) throw new IOException("Fixture root already exists.");
                var working = Path.Combine(_root, "work");
                Directory.CreateDirectory(working);
                Store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(Path.Combine(_root, "store")));
                var now = new DateTimeOffset(2026, 9, 12, 0, 0, 0, TimeSpan.Zero);
                var provider = new ModelProviderRuntimeDescriptor
                {
                    ProtocolFamily = "openai-responses", ProviderKey = "llama-context-fixture", DisplayName = "Llama context fixture",
                    TransportKind = AgentTransportKind.OpenAIResponses, BaseUri = new Uri("https://llama-context-fixture.invalid/"),
                    Profile = new AgentProviderProfile(), Compaction = AgentCompactionSettings.Default with { Enabled = false },
                };
                var summary = new AgentSessionSummary
                {
                    SessionId = SessionId, ProviderId = ModelProviderIds.OpenAIResponses, ProtocolFamily = provider.ProtocolFamily,
                    ProviderKey = provider.ProviderKey, ModelId = "qwen", WorkingDirectory = working, CreatedAt = now, UpdatedAt = now,
                };
                var state = new AgentSessionState { SessionId = SessionId, ProtocolFamily = provider.ProtocolFamily, ProviderKey = provider.ProviderKey, UpdatedAt = now };
                await Keep(Store.UpsertSessionAsync(summary, Token));
                await Keep(Store.UpsertStateAsync(state, Token));
                var options = new AgentSessionCreateOptions
                {
                    ProviderKey = provider.ProviderKey, Model = summary.ModelId, WorkingDirectory = working, ProjectRoots = [working],
                    InstructionsAlreadyComposed = true, SystemMessage = "Isolated fixture instructions.", DeveloperInstructions = "No instruction discovery.",
                    Tools = [], OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.Deny)),
                    OnUserInputRequest = static (_, _) => throw new InvalidOperationException("No user input in fixture."),
                };
                // The model as the catalog gave it when the session started: not loaded, so no real context, marked
                // provisional. The executor's catalog is what the session re-reads, and the model has loaded by then.
                var unloaded = new AgentModelInfo("qwen", Capabilities: new Dictionary<string, object?> { [AgentModelInfo.ContextProvisionalKey] = true });
                Session = new AgentSession(ModelProviderIds.OpenAIResponses, provider, summary, state, [], Store, Executor, options,
                    cachedModels: [unloaded]);
                // The lifetime awaits this original body; it is not included in its own dependency join.
                await body(this);
            }
            catch (Exception ex) { lock (_gate) _failures.Add(ex); }
            finally
            {
                var cancel = Keep(cancellation.CancelAsync());
                Task[] work;
                lock (_gate) work = [.. _work];
                // Observe every original concurrently; no timeout here can release a still-live source.
                var joins = work.Select(Join).ToArray();
                await Task.WhenAll(joins);
                if (Session is not null)
                {
                    var disposal = Session.DisposeAsync().AsTask();
                    await Join(disposal);
                }
            }
        }

        private async Task Join(Task task)
        {
            try { await task.ConfigureAwait(false); }
            catch (Exception ex) { lock (_gate) _failures.Add(ex); }
        }
    }

    // A catalog that, once the session re-reads it, gives the model loaded: the context it runs with. It records the
    // context of the model the session resolved for each turn, to see when it re-reads it.
    private sealed class CatalogExecutor : IModelProviderTurnExecutor, IModelProviderModelCatalog
    {
        internal List<long?> TurnContexts { get; } = [];

        public Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(ModelProviderRuntimeDescriptor provider, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AgentModelInfo>>(
            [
                new AgentModelInfo("qwen", Capabilities: new Dictionary<string, object?>
                {
                    ["contextWindow"] = 160_000L, ["contextWindowTokens"] = 160_000L,
                }),
            ]);

        public Task<AgentTurnResponse> ExecuteTurnAsync(AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (TurnContexts) TurnContexts.Add(request.ModelInfo?.GetContextSize());
            return Task.FromResult(new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant,
                    [new AgentMessagePart.Text("Inert answer")]),
            });
        }
    }
}
