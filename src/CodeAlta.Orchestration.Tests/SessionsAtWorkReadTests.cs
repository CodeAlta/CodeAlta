using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.SystemPrompts;

namespace CodeAlta.Orchestration.Tests;

[TestClass]
public sealed class SessionsAtWorkReadTests
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task ReadSessionsAtWorkAsync_WithMetadata_OpensNoSqliteConnections_CreatesNoIdleActors_AndDetectsWork()
    {
        await using var registry = new ModelProviderRegistry();
        var provider = new ScriptedTurnProvider();
        provider.Register(registry);
        await using var f = await Fixture.CreateAsync(registry);

        for (var index = 0; index < 20; index++)
            await f.CreateProjectSessionAsync($"idle-{index:00}", queued: false);
        await f.CreateProjectSessionAsync("queued-session", queued: true);
        await f.CreateProjectSessionAsync("busy-session", queued: false);

        var options = HeadlessTestRoot.Options(provider, f.Project.ProjectPath);
        var running = await f.Runtime.CreateProjectSessionAsync(f.Project, options, "Running");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Script(running.SessionId, ScriptedTurnProvider.WaitThenReply(release.Task, "Done", started));
        var send = f.Runtime.SendAsync(running, options, new AgentSendOptions { Input = AgentInput.Text("work") });
        try
        {
            await started.Task.WithinAsync(TestDeadlines.Hang);
            var snapshot = await f.Workspace.ReadSnapshotAsync(CancellationToken.None);
            Assert.IsGreaterThanOrEqualTo(23, snapshot.Sessions.Count);

            var actorsBefore = f.Runtime.ActiveActorCount;
            var opensBefore = f.Runtime.DatabaseConnectionOpenCount;
            var atWork = await f.Runtime.ReadSessionsAtWorkAsync(
                snapshot.Sessions,
                id => string.Equals(id, "busy-session", StringComparison.OrdinalIgnoreCase));
            var opensAfter = f.Runtime.DatabaseConnectionOpenCount;
            var actorsAfter = f.Runtime.ActiveActorCount;

            Assert.AreEqual(0, opensAfter - opensBefore, "metadata overload must not open SQLite connections");
            Assert.AreEqual(actorsBefore, actorsAfter, "checking idle sessions must not allocate SessionActors");
            Assert.IsTrue(atWork.Contains("queued-session"), "queued prompt from snapshot metadata marks session at work");
            Assert.IsTrue(atWork.Contains("busy-session"), "busy callback marks session at work");
            Assert.IsTrue(atWork.Contains(running.SessionId), "active run marks session at work");
            Assert.IsFalse(atWork.Contains("idle-00"));
            Assert.IsFalse(atWork.Contains("idle-19"));
        }
        finally
        {
            release.TrySetResult();
            await send.WithinAsync(TestDeadlines.Hang);
        }
    }

    [TestMethod]
    public async Task ReadSessionsAtWorkAsync_WithSessionIds_BatchesSqliteReadsIntoOneConnection_AndCreatesNoIdleActors()
    {
        await using var f = await Fixture.CreateAsync();

        var ids = new List<string>();
        for (var index = 0; index < 25; index++)
        {
            var id = $"idle-{index:00}";
            await f.CreateProjectSessionAsync(id, queued: false);
            ids.Add(id);
        }

        await f.CreateProjectSessionAsync("queued-one", queued: true);
        ids.Add("queued-one");
        ids.Add("QUEUED-ONE"); // duplicate with different casing

        // Warm schema once before counting opens.
        _ = await f.Workspace.ReadSnapshotAsync(CancellationToken.None);

        var actorsBefore = f.Runtime.ActiveActorCount;
        var opensBefore = f.Runtime.DatabaseConnectionOpenCount;
        var atWork = await f.Runtime.ReadSessionsAtWorkAsync(ids, id => string.Equals(id, "idle-03", StringComparison.OrdinalIgnoreCase));
        var opensAfter = f.Runtime.DatabaseConnectionOpenCount;
        var actorsAfter = f.Runtime.ActiveActorCount;

        Assert.AreEqual(1, opensAfter - opensBefore, "all non-busy ids should be queried in a single SQLite connection");
        Assert.AreEqual(actorsBefore, actorsAfter, "checking idle session ids must not allocate SessionActors");
        CollectionAssert.AreEquivalent(new[] { "idle-03", "queued-one" }, atWork.ToArray());

        // When every requested session is already busy, SQLite is not opened at all.
        var busyOpensBefore = f.Runtime.DatabaseConnectionOpenCount;
        var busyOnly = await f.Runtime.ReadSessionsAtWorkAsync(["idle-00", "idle-01"], static _ => true);
        Assert.AreEqual(0, f.Runtime.DatabaseConnectionOpenCount - busyOpensBefore);
        CollectionAssert.AreEquivalent(new[] { "idle-00", "idle-01" }, busyOnly.ToArray());

        // Padded ids are trimmed consistently and blank ids are rejected in both overloads.
        var padded = await f.Runtime.ReadSessionsAtWorkAsync(["  queued-one  ", "queued-one"], static _ => false);
        CollectionAssert.AreEquivalent(new[] { "queued-one" }, padded.ToArray());
        await Assert.ThrowsAsync<ArgumentException>(() => f.Runtime.ReadSessionsAtWorkAsync(["  "], static _ => false));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Runtime.ReadSessionsAtWorkAsync(
            [new AgentSessionMetadata("   ", CreatedAt, CreatedAt, null, null, f.Project.ProjectPath, null)],
            static _ => false));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly TempDirectory _temp;
        private readonly AgentHub _hub;

        private Fixture(TempDirectory temp, AgentHub hub, SessionRuntimeService runtime, OwnedSessionWorkspace workspace,
            SessionViewJournalStore journal, ProjectDescriptor project)
        {
            _temp = temp;
            _hub = hub;
            Runtime = runtime;
            Workspace = workspace;
            Journal = journal;
            Project = project;
        }

        public SessionRuntimeService Runtime { get; }

        public OwnedSessionWorkspace Workspace { get; }

        public SessionViewJournalStore Journal { get; }

        public ProjectDescriptor Project { get; }

        public static async Task<Fixture> CreateAsync(ModelProviderRegistry? registry = null)
        {
            var temp = new TempDirectory();
            var app = Path.Combine(temp.Path, "app");
            var builtInPrompts = Path.Combine(app, "content", "prompts");
            Directory.CreateDirectory(Path.Combine(builtInPrompts, "agents"));
            Directory.CreateDirectory(Path.Combine(builtInPrompts, "system"));
            File.WriteAllText(Path.Combine(builtInPrompts, "agents", "default.prompt.md"),
                "---\nname: Default\nskills: false\nruntime_context: false\ntool_guidance: false\n---\nDefault prompt.");
            File.WriteAllText(Path.Combine(builtInPrompts, "system", "default.system-prompt.md"), "System prompt.");

            var home = Directory.CreateDirectory(Path.Combine(temp.Path, "home")).FullName;
            var globalRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "alta")).FullName;
            var projectDir = Directory.CreateDirectory(Path.Combine(temp.Path, "project")).FullName;

            var hub = new AgentHub(registry ?? new ModelProviderRegistry(), globalRoot);
            var options = new CatalogOptions { GlobalRoot = globalRoot };
            var sessionViewCatalog = new SessionViewCatalog(options);
            var projects = new ProjectCatalog(options);
            var project = await projects.UpsertFromPathAsync(projectDir);
            var discoveryScope = new SessionDiscoveryScope(home, temp.Path);
            var templates = new AgentInstructionTemplateProvider(null, options, new FileSystemPromptContentLocator(app), null, discoveryScope);
            var runtime = new SessionRuntimeService(hub, new AgentSessionCatalog(sessionViewCatalog.JournalStore.CreateSessionStore()), projects,
                sessionViewCatalog, templates, options);
            var workspace = new OwnedSessionWorkspace(projects, sessionViewCatalog.JournalStore, runtime);
            return new Fixture(temp, hub, runtime, workspace, sessionViewCatalog.JournalStore, project);
        }

        public async Task CreateProjectSessionAsync(string id, bool queued)
        {
            var session = new SessionViewDescriptor
            {
                SessionId = id,
                Kind = SessionViewKind.ProjectSession,
                ProviderId = "codex",
                ProviderKey = "codex",
                ProjectRef = Project.Id,
                WorkingDirectory = Project.ProjectPath,
                Title = id,
                SpaceId = SpaceDescriptor.DefaultId,
                Status = SessionViewStatus.Active,
                CreatedAt = CreatedAt,
                UpdatedAt = CreatedAt,
                LastActiveAt = CreatedAt,
            };
            await Journal.EnsureHeaderAsync(session);
            await Journal.CreateSessionStore().UpsertSessionAsync(new AgentSessionSummary
            {
                SessionId = id,
                ProviderId = new ModelProviderId("codex"),
                ProviderKey = "codex",
                ProtocolFamily = "codex",
                WorkingDirectory = Project.ProjectPath,
                Title = id,
                CreatedAt = CreatedAt,
                UpdatedAt = CreatedAt,
            });
            var local = new SessionViewLocalState { ProviderKey = "codex" };
            if (queued) local.QueuedPrompts.Add(new SessionViewQueuedPrompt { QueueItemId = "q1", Kind = "prompt", Prompt = "later", State = "queued" });
            await Journal.AppendStateAsync(session, local);
        }

        public async ValueTask DisposeAsync()
        {
            await Workspace.DisposeAsync();
            await Runtime.DisposeAsync();
            await _hub.DisposeAsync();
            _temp.Dispose();
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "codealta-at-work-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
