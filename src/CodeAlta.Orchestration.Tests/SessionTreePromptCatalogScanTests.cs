using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.SystemPrompts;

namespace CodeAlta.Orchestration.Tests;

[TestClass]
public sealed class SessionTreePromptCatalogScanTests
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task IsFolderAtWorkAsync_ChecksRunningSessionsWithoutDiscoveringPrompts()
    {
        await using var registry = new ModelProviderRegistry();
        var provider = new ScriptedTurnProvider();
        provider.Register(registry);
        await using var f = await Fixture.CreateAsync(promptCount: 1, registry: registry);
        var options = HeadlessTestRoot.Options(provider, f.ProjectA.ProjectPath);
        var session = await f.Runtime.CreateProjectSessionAsync(f.ProjectA, options, "Running");
        // The provider can start before the session actor records the active run that IsFolderAtWorkAsync reads.
        var projected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Runtime.RunEventObserver += envelope =>
        {
            if (envelope.SessionId == session.SessionId && envelope.Event is AgentContentCompletedEvent { Kind: AgentContentKind.User, RunId: not null })
                projected.TrySetResult();
        };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Script(session.SessionId, ScriptedTurnProvider.WaitThenReply(release.Task, "Done"));
        var send = f.Runtime.SendAsync(session, options, new AgentSendOptions { Input = AgentInput.Text("work") });
        try
        {
            await projected.Task.WithinAsync(TestDeadlines.Hang);
            f.ResetPromptScans();
            Assert.IsTrue(await f.Runtime.IsFolderAtWorkAsync(f.ProjectA.ProjectPath, exceptSessionId: null));
            Assert.IsFalse(await f.Runtime.IsFolderAtWorkAsync(f.ProjectB.ProjectPath, exceptSessionId: null));
            Assert.AreEqual(0, f.PromptScans);
        }
        finally
        {
            release.TrySetResult();
            await send.WithinAsync(TestDeadlines.Hang);
        }
    }

    [TestMethod]
    public async Task StopSubAgentsAsync_ClearsStoredDescendantQueuesWithoutDiscoveringPrompts()
    {
        await using var f = await Fixture.CreateAsync(promptCount: 2);
        await f.CreateProjectSessionAsync(f.ProjectA, "root", agentPromptId: "reviewer");
        await f.CreateProjectSessionAsync(f.ProjectA, "child", parent: "root", agentPromptId: "prompt-01", queued: true);
        await f.CreateProjectSessionAsync(f.ProjectB, "leaf", parent: "child", agentPromptId: "prompt-02", queued: true);

        f.ResetPromptScans();
        var stopped = await f.Runtime.StopSubAgentsAsync("root");

        CollectionAssert.AreEquivalent(new[] { "child", "leaf" }, stopped.Stopped.ToArray());
        Assert.AreEqual(2, stopped.ClearedQueuedPrompts);
        Assert.AreEqual(0, f.PromptScans);
    }

    [TestMethod]
    public async Task SetSessionArchivedAsync_SharesPromptDiscoveryAcrossTree_AndSkipsUnrelatedSessions()
    {
        await using var f = await Fixture.CreateAsync(promptCount: 40);
        await f.CreateProjectSessionAsync(f.ProjectA, "root", agentPromptId: "REVIEWER");
        await f.CreateProjectSessionAsync(f.ProjectA, "child-1", parent: "root", agentPromptId: "prompt-01");
        await f.CreateProjectSessionAsync(f.ProjectA, "child-2", parent: "root", agentPromptId: "removed-prompt");
        await f.CreateProjectSessionAsync(f.ProjectA, "grandchild-1", parent: "child-1", agentPromptId: "prompt-10");
        await f.CreateProjectSessionAsync(f.ProjectA, "grandchild-2", parent: "child-2", agentPromptId: "prompt-20");

        // Unrelated sessions in both projects: ListStoredSessionsAsync scans them, so metadata-only
        // recovery must not trigger prompt discovery for any of them.
        await f.CreateProjectSessionAsync(f.ProjectA, "other-a", agentPromptId: "prompt-02");
        await f.CreateProjectSessionAsync(f.ProjectB, "other-b-1", agentPromptId: "prompt-03");
        await f.CreateProjectSessionAsync(f.ProjectB, "other-b-2", agentPromptId: "prompt-04");

        f.ResetPromptScans();
        var archived = await f.Runtime.SetSessionArchivedAsync("root", archived: true, withChildren: true);

        Assert.AreEqual("ok", archived.Status);
        CollectionAssert.AreEquivalent(new[] { "root", "child-1", "child-2", "grandchild-1", "grandchild-2" }, archived.Changed.ToArray());
        Assert.AreEqual(1, f.PromptScans, "Archiving a 5-session tree in one project should scan that project's prompt catalog at most once.");

        var events = await f.DrainCatalogEventsAsync(expectedCount: 5);
        var byId = events.ToDictionary(static item => item.SessionId, StringComparer.OrdinalIgnoreCase);
        Assert.AreEqual("reviewer", byId["root"].Session.AgentPromptId, "Published catalog events must preserve canonical resolved prompt ids.");
        Assert.AreEqual("prompt-01", byId["child-1"].Session.AgentPromptId);
        Assert.AreEqual("default", byId["child-2"].Session.AgentPromptId, "Unknown prompt ids fall back to default in published catalog events.");
        Assert.AreEqual("prompt-10", byId["grandchild-1"].Session.AgentPromptId);
        Assert.AreEqual("prompt-20", byId["grandchild-2"].Session.AgentPromptId);

        f.ResetPromptScans();
        var restored = await f.Runtime.SetSessionArchivedAsync("root", archived: false, withChildren: true);

        Assert.AreEqual("ok", restored.Status);
        CollectionAssert.AreEquivalent(new[] { "root", "child-1", "child-2", "grandchild-1", "grandchild-2" }, restored.Changed.ToArray());
        Assert.AreEqual(1, f.PromptScans, "Restoring the tree should scan the project's prompt catalog at most once.");
    }

    [TestMethod]
    public async Task SpaceMoves_AvoidPerSessionPromptCatalogScans()
    {
        await using var f = await Fixture.CreateAsync(promptCount: 40);
        var createdSpace = await f.SpaceCatalog.CreateAsync("Work");
        Assert.AreEqual(SpaceChangeStatus.Ok, createdSpace.Status);
        var workSpaceId = createdSpace.Space!.Id;

        await f.CreateProjectSessionAsync(f.ProjectA, "root", agentPromptId: "REVIEWER");
        await f.CreateProjectSessionAsync(f.ProjectA, "child-1", parent: "root", agentPromptId: "prompt-01");
        await f.CreateProjectSessionAsync(f.ProjectA, "child-2", parent: "root", agentPromptId: "prompt-02");
        await f.CreateProjectSessionAsync(f.ProjectA, "grandchild", parent: "child-1", agentPromptId: "prompt-03");
        await f.CreateProjectSessionAsync(f.ProjectB, "unrelated-b-1", agentPromptId: "prompt-04");
        await f.CreateProjectSessionAsync(f.ProjectB, "unrelated-b-2", agentPromptId: "prompt-05");

        f.ResetPromptScans();
        var movedFamily = await f.Runtime.MoveOwnedSessionToSpaceAsync("root", workSpaceId, static _ => false);

        Assert.AreEqual("ok", movedFamily.Status);
        Assert.HasCount(4, movedFamily.Moved);
        Assert.AreEqual(1, f.PromptScans, "Moving a session family to another space should scan the project prompt catalog once.");

        var familyEvents = await f.DrainCatalogEventsAsync(expectedCount: 4);
        Assert.AreEqual("reviewer", familyEvents.Single(item => item.SessionId == "root").Session.AgentPromptId);

        f.ResetPromptScans();
        var movedProject = await f.Runtime.MoveOwnedProjectSessionsAsync(f.ProjectA.Id, workSpaceId, SpaceDescriptor.DefaultId, static _ => false);

        Assert.AreEqual("ok", movedProject.Status);
        Assert.HasCount(4, movedProject.Moved);
        Assert.AreEqual(1, f.PromptScans, "Moving all project sessions between spaces should scan the project prompt catalog once.");

        var projectEvents = await f.DrainCatalogEventsAsync(expectedCount: 4);
        Assert.AreEqual("reviewer", projectEvents.Single(item => item.SessionId == "root").Session.AgentPromptId);

        // A project-only prompt is not available in a global chat.
        for (var i = 1; i <= 5; i++)
            await f.CreateGlobalSessionAsync($"chat-{i}", spaceId: workSpaceId, agentPromptId: "REVIEWER");

        f.ResetPromptScans();
        var movedChats = await f.Runtime.MoveOwnedSpaceChatsAsync(workSpaceId, SpaceDescriptor.DefaultId, static _ => false);

        Assert.AreEqual("ok", movedChats.Status);
        Assert.HasCount(5, movedChats.Moved);
        // Global metadata has no project root; local state resolves against the chat's working directory.
        Assert.IsLessThanOrEqualTo(2, f.PromptScans, "Moving 5 space chats should share prompt discovery instead of scanning per chat.");
        var chatEvents = await f.DrainCatalogEventsAsync(expectedCount: 5);
        foreach (var item in chatEvents) Assert.AreEqual("default", item.Session.AgentPromptId);
    }

    [TestMethod]
    public async Task DeleteTree_PreviewAndUnrestrictedDeleteSkipPromptScans_AndAuthorizeSharesDiscovery()
    {
        await using var f = await Fixture.CreateAsync(promptCount: 40);
        // Cross-project tree: root + 2 children in ProjectA, 2 grandchildren in ProjectB.
        await f.CreateProjectSessionAsync(f.ProjectA, "root", agentPromptId: "REVIEWER");
        await f.CreateProjectSessionAsync(f.ProjectA, "child-1", parent: "root", agentPromptId: "prompt-01");
        await f.CreateProjectSessionAsync(f.ProjectA, "child-2", parent: "root", agentPromptId: "missing-prompt");
        await f.CreateProjectSessionAsync(f.ProjectB, "grandchild-1", parent: "child-1", agentPromptId: "prompt-05");
        await f.CreateProjectSessionAsync(f.ProjectB, "grandchild-2", parent: "child-2", agentPromptId: "prompt-06");
        // Separate unrelated tree to test unrestricted deletion too.
        await f.CreateProjectSessionAsync(f.ProjectA, "free-root", agentPromptId: "prompt-07");
        await f.CreateProjectSessionAsync(f.ProjectA, "free-child-1", parent: "free-root", agentPromptId: "prompt-08");
        await f.CreateProjectSessionAsync(f.ProjectA, "free-child-2", parent: "free-root", agentPromptId: "prompt-09");

        f.ResetPromptScans();
        var tree = await f.Runtime.ListSessionTreeAsync("root");
        CollectionAssert.AreEquivalent(new[] { "root", "child-1", "child-2", "grandchild-1", "grandchild-2" }, tree.ToArray());
        Assert.AreEqual(0, f.PromptScans, "Listing a stored tree must not scan prompt catalogs.");

        var preview = await f.Runtime.ReadSessionTreeForDeletionAsync("root", CancellationToken.None);

        Assert.IsNotNull(preview);
        Assert.HasCount(5, preview.Members);
        Assert.AreEqual(0, f.PromptScans, "Deletion tree preview must not scan prompt catalogs.");

        var authorizedPrompts = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        f.ResetPromptScans();
        var deletedWithAuth = await f.Runtime.DeleteOwnedCatalogSessionTreeAsync(
            preview.SessionId,
            preview.ProjectId,
            preview.WorkspacePath,
            preview.Title,
            preview.Descendants,
            static _ => false,
            session =>
            {
                authorizedPrompts[session.SessionId] = session.AgentPromptId;
                return ValueTask.FromResult(true);
            },
            localOnly: true,
            hasQueuedSend: null);

        Assert.AreEqual("ok", deletedWithAuth.Status);
        Assert.HasCount(5, deletedWithAuth.Deleted);
        Assert.AreEqual(2, f.PromptScans, "Authorized deletion across 2 projects should scan each project's prompt catalog once.");
        Assert.AreEqual("reviewer", authorizedPrompts["root"], "Authorization callback must receive resolved canonical prompt id.");
        Assert.AreEqual("prompt-01", authorizedPrompts["child-1"]);
        Assert.AreEqual("default", authorizedPrompts["child-2"], "Authorization callback must receive fallback default prompt id for missing prompts.");
        Assert.AreEqual("prompt-05", authorizedPrompts["grandchild-1"]);
        Assert.AreEqual("prompt-06", authorizedPrompts["grandchild-2"]);

        f.ResetPromptScans();
        var freePreview = await f.Runtime.ReadSessionTreeForDeletionAsync("free-root", CancellationToken.None);
        Assert.IsNotNull(freePreview);
        var deletedWithoutAuth = await f.Runtime.DeleteOwnedCatalogSessionTreeAsync(
            freePreview.SessionId,
            freePreview.ProjectId,
            freePreview.WorkspacePath,
            freePreview.Title,
            freePreview.Descendants,
            static _ => false,
            authorize: null,
            localOnly: false,
            hasQueuedSend: null);

        Assert.AreEqual("ok", deletedWithoutAuth.Status);
        Assert.HasCount(3, deletedWithoutAuth.Deleted);
        Assert.AreEqual(0, f.PromptScans, "Unrestricted tree preview and deletion must not scan prompt catalogs.");
    }

    [TestMethod]
    public async Task ProjectMoveAndLineageQueries_ShareOrSkipPromptDiscovery()
    {
        await using var f = await Fixture.CreateAsync(promptCount: 40);
        var automation = new AltaActorProvenance { Kind = AltaActorProvenance.AutomationKind, SourceSessionId = "auto-origin" };
        await f.CreateProjectSessionAsync(f.ProjectA, "root", agentPromptId: "REVIEWER", createdBy: automation);
        await f.CreateProjectSessionAsync(f.ProjectA, "child-1", parent: "root", agentPromptId: "prompt-01");
        await f.CreateProjectSessionAsync(f.ProjectA, "child-2", parent: "child-1", agentPromptId: "prompt-02");
        await f.CreateProjectSessionAsync(f.ProjectA, "leaf", parent: "child-2", agentPromptId: "prompt-03");

        var leaf = (await f.Runtime.TryGetRecoverableSessionAsync("leaf"))!;
        f.ResetPromptScans();
        var creator = await f.Runtime.FindLineageCreatorAsync(leaf, static by => by.Kind == AltaActorProvenance.AutomationKind, CancellationToken.None);

        Assert.IsNotNull(creator);
        Assert.AreEqual(0, f.PromptScans, "FindLineageCreatorAsync must not scan prompt catalogs.");

        var observedPrompts = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        f.ResetPromptScans();
        var matched = await f.Runtime.AnyInLineageAsync(leaf, current =>
        {
            observedPrompts[current.SessionId] = current.AgentPromptId;
            return string.Equals(current.SessionId, "root", StringComparison.OrdinalIgnoreCase)
                && string.Equals(current.AgentPromptId, "reviewer", StringComparison.Ordinal);
        }, CancellationToken.None);

        Assert.IsTrue(matched);
        Assert.AreEqual(1, f.PromptScans, "AnyInLineageAsync should share prompt discovery across ancestors in the same project.");
        Assert.AreEqual("reviewer", observedPrompts["root"]);

        f.ResetPromptScans();
        File.Delete(Path.Combine(f.ProjectB.ProjectPath, ".alta", "prompts", "agents", "reviewer.prompt.md"));
        var moved = await f.Runtime.MoveOwnedSessionAsync("root", f.ProjectA.Id, f.ProjectA.ProjectPath, f.ProjectB.Id, f.ProjectB.ProjectPath, static _ => false);

        Assert.AreEqual("ok", moved.Status);
        Assert.HasCount(4, moved.Moved);
        Assert.AreEqual(1, f.PromptScans, "Moving a 4-session tree to another project should scan the target project's prompt catalog once.");
        var movedEvents = await f.DrainCatalogEventsAsync(expectedCount: 4);
        Assert.AreEqual("default", movedEvents.Single(item => item.SessionId == "root").Session.AgentPromptId,
            "The root's prompt is only available in the source project.");
        Assert.AreEqual("prompt-03", movedEvents.Single(item => item.SessionId == "leaf").Session.AgentPromptId);
    }

    [TestMethod]
    public async Task MetadataOnlyTreeOperations_PreserveValidateDiscoveryProjectRoot()
    {
        await using var f = await Fixture.CreateAsync(promptCount: 5, restrictDiscoveryToProjectA: true);
        await f.CreateProjectSessionAsync(f.ProjectB, "outside-root", agentPromptId: "prompt-01");
        await f.CreateProjectSessionAsync(f.ProjectB, "outside-child", parent: "outside-root", agentPromptId: "prompt-02");

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => f.Runtime.ReadSessionTreeForDeletionAsync("outside-root", CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => f.Runtime.SetSessionArchivedAsync("outside-root", archived: true, withChildren: true));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => f.Runtime.MoveOwnedSessionToSpaceAsync("outside-root", SpaceDescriptor.DefaultId, static _ => false));
        Assert.AreEqual(0, f.PromptScans, "Discovery boundary rejection must occur without scanning prompt catalogs.");
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly TempDirectory _temp;
        private readonly AgentHub _hub;
        private readonly CountingPromptContentLocator _locator;

        private Fixture(TempDirectory temp, AgentHub hub, SessionRuntimeService runtime, SessionViewJournalStore journal,
            SpaceCatalog spaceCatalog, ProjectDescriptor projectA, ProjectDescriptor projectB, CatalogOptions options,
            CountingPromptContentLocator locator)
        {
            _temp = temp;
            _hub = hub;
            Runtime = runtime;
            Journal = journal;
            SpaceCatalog = spaceCatalog;
            ProjectA = projectA;
            ProjectB = projectB;
            Options = options;
            _locator = locator;
        }

        public SessionRuntimeService Runtime { get; }

        public SessionViewJournalStore Journal { get; }

        public SpaceCatalog SpaceCatalog { get; }

        public ProjectDescriptor ProjectA { get; }

        public ProjectDescriptor ProjectB { get; }

        public CatalogOptions Options { get; }

        public int PromptScans => _locator.Roots;

        public void ResetPromptScans() => _locator.Reset();

        public static async Task<Fixture> CreateAsync(int promptCount, bool restrictDiscoveryToProjectA = false, ModelProviderRegistry? registry = null)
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
            var projectADir = Directory.CreateDirectory(Path.Combine(temp.Path, "allowed", "project-a")).FullName;
            var projectBDir = Directory.CreateDirectory(Path.Combine(temp.Path, "other", "project-b")).FullName;

            SeedProjectPrompts(projectADir, promptCount);
            SeedProjectPrompts(projectBDir, promptCount);

            var hub = new AgentHub(registry ?? new ModelProviderRegistry(), globalRoot);
            var options = new CatalogOptions { GlobalRoot = globalRoot };
            var sessionViewCatalog = new SessionViewCatalog(options);
            var projects = new ProjectCatalog(options);
            var spaceCatalog = new SpaceCatalog(projects);
            var projectA = await projects.UpsertFromPathAsync(projectADir);
            var projectB = await projects.UpsertFromPathAsync(projectBDir);

            var discoveryScope = new SessionDiscoveryScope(home, restrictDiscoveryToProjectA ? Path.Combine(temp.Path, "allowed") : temp.Path);
            var locator = new CountingPromptContentLocator(new FileSystemPromptContentLocator(app));
            var templates = new AgentInstructionTemplateProvider(null, options, new FileSystemPromptContentLocator(app), null, discoveryScope);
            var runtime = new SessionRuntimeService(hub, new AgentSessionCatalog(sessionViewCatalog.JournalStore.CreateSessionStore()), projects,
                sessionViewCatalog, templates, options)
            {
                PromptCatalog = new AgentPromptCatalog(locator),
            };
            return new Fixture(temp, hub, runtime, sessionViewCatalog.JournalStore, spaceCatalog, projectA, projectB, options, locator);
        }

        private static void SeedProjectPrompts(string projectRoot, int count)
        {
            var agentsDir = Directory.CreateDirectory(Path.Combine(projectRoot, ".alta", "prompts", "agents")).FullName;
            File.WriteAllText(Path.Combine(agentsDir, "reviewer.prompt.md"),
                "---\nname: Reviewer\nskills: false\nruntime_context: false\ntool_guidance: false\n---\nReview carefully.");
            for (var i = 1; i <= count; i++)
            {
                File.WriteAllText(Path.Combine(agentsDir, $"prompt-{i:D2}.prompt.md"),
                    $"---\nname: Prompt {i:D2}\nskills: false\nruntime_context: false\ntool_guidance: false\n---\nPrompt body {i:D2}.");
            }
        }

        public async Task CreateProjectSessionAsync(ProjectDescriptor project, string id, string? parent = null,
            string? agentPromptId = null, string? spaceId = null, AltaActorProvenance? createdBy = null, bool queued = false)
        {
            var session = new SessionViewDescriptor
            {
                SessionId = id,
                Kind = SessionViewKind.ProjectSession,
                ProviderId = "codex",
                ProviderKey = "codex",
                ProjectRef = project.Id,
                ParentSessionId = parent,
                CreatedBy = createdBy,
                WorkingDirectory = project.ProjectPath,
                Title = id,
                SpaceId = spaceId ?? SpaceDescriptor.DefaultId,
                Status = SessionViewStatus.Active,
                CreatedAt = CreatedAt,
                UpdatedAt = CreatedAt,
                LastActiveAt = CreatedAt,
                AgentPromptId = agentPromptId,
            };
            await Journal.EnsureHeaderAsync(session);
            var store = Journal.CreateSessionStore();
            await store.UpsertSessionAsync(new()
            {
                SessionId = id,
                ProviderId = new("codex"),
                ProviderKey = "codex",
                ProtocolFamily = "codex",
                WorkingDirectory = project.ProjectPath,
                Title = id,
                ParentSessionId = parent,
                AgentPromptId = agentPromptId,
                CreatedAt = CreatedAt,
                UpdatedAt = CreatedAt,
            });
            var local = new SessionViewLocalState
            {
                ProviderKey = "codex",
                ParentSessionId = parent,
                CreatedBy = createdBy,
                AgentPromptId = agentPromptId,
            };
            if (queued) local.QueuedPrompts.Add(new SessionViewQueuedPrompt { QueueItemId = "q1", Kind = "prompt", Prompt = "later", State = "queued" });
            await Journal.AppendStateAsync(session, local);
        }

        public async Task CreateGlobalSessionAsync(string id, string spaceId, string? agentPromptId = null)
        {
            var session = new SessionViewDescriptor
            {
                SessionId = id,
                Kind = SessionViewKind.GlobalSession,
                ProviderId = "codex",
                ProviderKey = "codex",
                WorkingDirectory = Options.GlobalRoot,
                Title = id,
                SpaceId = spaceId,
                Status = SessionViewStatus.Active,
                CreatedAt = CreatedAt,
                UpdatedAt = CreatedAt,
                LastActiveAt = CreatedAt,
                AgentPromptId = agentPromptId,
            };
            await Journal.EnsureHeaderAsync(session);
            var store = Journal.CreateSessionStore();
            await store.UpsertSessionAsync(new()
            {
                SessionId = id,
                ProviderId = new("codex"),
                ProviderKey = "codex",
                ProtocolFamily = "codex",
                WorkingDirectory = Options.GlobalRoot,
                Title = id,
                AgentPromptId = agentPromptId,
                CreatedAt = CreatedAt,
                UpdatedAt = CreatedAt,
            });
            var local = new SessionViewLocalState
            {
                ProviderKey = "codex",
                AgentPromptId = agentPromptId,
            };
            await Journal.AppendStateAsync(session, local);
        }

        public async Task<IReadOnlyList<SessionCatalogRuntimeEvent>> DrainCatalogEventsAsync(int expectedCount)
        {
            var events = new List<SessionCatalogRuntimeEvent>(expectedCount);
            using var cts = new CancellationTokenSource(TestTime.Seconds(5));
            await foreach (var runtimeEvent in Runtime.StreamEventsAsync(cts.Token).ConfigureAwait(false))
            {
                if (runtimeEvent is SessionCatalogRuntimeEvent catalog)
                {
                    events.Add(catalog);
                    if (events.Count == expectedCount) break;
                }
            }

            return events;
        }

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync();
            await _hub.DisposeAsync();
            _temp.Dispose();
        }
    }

    private sealed class CountingPromptContentLocator(ISystemPromptContentLocator inner) : ISystemPromptContentLocator
    {
        private int _roots;

        public int Roots => Volatile.Read(ref _roots);

        public void Reset() => Interlocked.Exchange(ref _roots, 0);

        public SystemPromptContentRoots GetRoots(SystemPromptDiscoveryContext context)
        {
            Interlocked.Increment(ref _roots);
            return inner.GetRoots(context);
        }

        public string ResolveBuiltInPromptPath(string relativePromptPath) => inner.ResolveBuiltInPromptPath(relativePromptPath);

        public string ResolveBuiltInDocPath(string fileName) => inner.ResolveBuiltInDocPath(fileName);
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "codealta-prompt-scans-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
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
