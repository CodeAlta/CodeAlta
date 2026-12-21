using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Catalog.Tests;

/// <summary>
/// The list of sessions is kept in memory once read: a listing reads again from the database only the rows this instance
/// wrote since, and all of them when another writer changed the rows.
/// </summary>
[TestClass]
public sealed class SessionListCopyTests
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 10, 24, 12, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task AListing_ReadsAgainOnlyTheRowsWrittenSince_AndAllOfThemAfterAnotherWriter()
    {
        using var root = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = root.Path };
        const int Sessions = 30;
        var descriptors = new List<SessionViewDescriptor>();
        for (var index = 0; index < Sessions; index++) descriptors.Add(await CreateSessionAsync(options, $"session-{index:00}"));

        var journal = new SessionViewCatalog(options).JournalStore;
        var cache = (SessionJournalSqliteCache)journal.ProjectionCache;
        var store = journal.CreateSessionStore();

        // The first listing reads every row; the next one, with nothing written, reads none.
        await AssertListedAsFreshAsync(options, store);
        var reads = cache.RowReadCount;
        Assert.IsGreaterThanOrEqualTo(Sessions, reads);
        await AssertListedAsFreshAsync(options, store);
        Assert.AreEqual(reads, cache.RowReadCount, "nothing was written: nothing is read again");

        // A state this instance writes: that row alone is read again, and the listing shows it.
        await journal.AppendStateAsync(descriptors[7], new SessionViewLocalState { ProviderKey = "openai", ModelId = "model-7" });
        reads = cache.RowReadCount;
        var listed = await AssertListedAsFreshAsync(options, store);
        Assert.AreEqual(reads + 1, cache.RowReadCount, "one row was written: one row is read again");
        Assert.AreEqual("model-7", listed.Single(session => session.SessionId == "session-07").ViewState!.ModelId);

        // A removal: the session is gone from the next listing, without reading the others.
        reads = cache.RowReadCount;
        await cache.RemoveSessionAsync("session-03");
        listed = await AssertListedAsFreshAsync(options, store);
        Assert.IsFalse(listed.Any(static session => session.SessionId == "session-03"));
        Assert.IsLessThanOrEqualTo(reads + 1, cache.RowReadCount);

        // Another writer of the same database: this instance does not know what it changed, and reads every row again.
        await new SessionViewCatalog(options).JournalStore.AppendStateAsync(descriptors[12], new SessionViewLocalState { ProviderKey = "openai", ModelId = "model-12" });
        reads = cache.RowReadCount;
        listed = await AssertListedAsFreshAsync(options, store);
        Assert.IsGreaterThanOrEqualTo(reads + Sessions - 1, cache.RowReadCount);
        Assert.AreEqual("model-12", listed.Single(session => session.SessionId == "session-12").ViewState!.ModelId);
    }

    [TestMethod]
    public async Task GetSessionsAsync_ReadsABatchInOneConnection_ChunksLargeInputs_AndOmitsDeletedJournals()
    {
        using var root = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = root.Path };
        const int Sessions = 25;
        var descriptors = new List<SessionViewDescriptor>();
        for (var index = 0; index < Sessions; index++) descriptors.Add(await CreateSessionAsync(options, $"batch-{index:00}"));

        // Give one session a queued prompt so we verify ViewState.QueuedPromptCount round-trips through batch lookup.
        var queuedState = new SessionViewLocalState { ProviderKey = "openai", ModelId = "model-1" };
        queuedState.QueuedPrompts.Add(new SessionViewQueuedPrompt { QueueItemId = "q1", Kind = "prompt", Prompt = "next", State = "queued" });
        var seedCatalog = new SessionViewCatalog(options);
        await seedCatalog.JournalStore.AppendStateAsync(descriptors[5], queuedState);

        var journal = new SessionViewCatalog(options).JournalStore;
        var cache = (SessionJournalSqliteCache)journal.ProjectionCache;
        var store = journal.CreateSessionStore();
        var context = new AgentSessionCacheProjectionContext(options.SessionsRoot, static (_, _) => Task.FromResult<AgentSessionCacheProjection?>(null));
        // Warm schema once before counting opens.
        _ = await store.ListSessionsAsync().ToArrayAsync();

        // Request > 500 distinct ids with existing sessions placed both before and after the 500-parameter chunk boundary,
        // plus duplicates, blank values, and mixed case.
        var requested = new List<string>(560) { "", "  ", "batch-00" };
        for (var missing = 0; missing < 520; missing++) requested.Add($"missing-{missing:000}");
        requested.Add("BATCH-05");
        requested.Add("batch-05");
        for (var index = 1; index < Sessions; index++) requested.Add($"batch-{index:00}");

        var opensBefore = cache.Database.ConnectionOpenCount;
        var listed = await cache.GetSessionsAsync(requested, context);
        var opensAfter = cache.Database.ConnectionOpenCount;

        Assert.AreEqual(1, opensAfter - opensBefore, "a batch of 500+ ids should open a single SQLite connection");
        Assert.AreEqual(Sessions, listed.Count);
        Assert.AreEqual(1, listed["batch-05"].ViewState?.QueuedPromptCount, "queued session past the first 500-id chunk must be returned");
        Assert.AreEqual(0, listed["batch-00"].ViewState?.QueuedPromptCount);

        // Delete one journal on disk: batch lookup omits the deleted session and keeps the rest.
        File.Delete(listed["batch-02"].JournalPath);
        var afterDelete = await cache.GetSessionsAsync(["batch-00", "batch-02", "batch-05"], context);
        Assert.AreEqual(2, afterDelete.Count);
        Assert.IsFalse(afterDelete.ContainsKey("batch-02"));
        Assert.AreEqual(1, afterDelete["batch-05"].ViewState?.QueuedPromptCount);
    }

    // The listing of the store, compared with the one of a new instance, which reads every row from the database.
    private static async Task<AgentSessionMetadata[]> AssertListedAsFreshAsync(CatalogOptions options, FileSystemAgentSessionStore store)
    {
        var listed = await store.ListSessionsAsync().ToArrayAsync();
        var fresh = await new SessionViewCatalog(options).JournalStore.CreateSessionStore().ListSessionsAsync().ToArrayAsync();
        CollectionAssert.AreEqual(fresh.Select(static session => session.SessionId).ToArray(), listed.Select(static session => session.SessionId).ToArray());
        CollectionAssert.AreEqual(fresh.Select(static session => session.ViewState?.ModelId).ToArray(), listed.Select(static session => session.ViewState?.ModelId).ToArray());
        return listed;
    }

    private static async Task<SessionViewDescriptor> CreateSessionAsync(CatalogOptions options, string sessionId)
    {
        var catalog = new SessionViewCatalog(options);
        var session = new SessionViewDescriptor
        {
            SessionId = sessionId,
            Kind = SessionViewKind.GlobalSession,
            ProviderId = "openai",
            ProviderKey = "openai",
            WorkingDirectory = Path.GetTempPath(),
            Title = sessionId,
            CreatedAt = CreatedAt,
            UpdatedAt = CreatedAt,
        };
        await catalog.JournalStore.EnsureHeaderAsync(session);
        await catalog.JournalStore.CreateSessionStore().UpsertSessionAsync(new AgentSessionSummary
        {
            SessionId = sessionId,
            ProviderId = new ModelProviderId("openai"),
            ProtocolFamily = "openai",
            ProviderKey = "openai",
            ModelId = "model-1",
            WorkingDirectory = Path.GetTempPath(),
            Title = sessionId,
            CreatedAt = CreatedAt,
            UpdatedAt = CreatedAt,
        });
        await catalog.JournalStore.AppendStateAsync(session, new SessionViewLocalState { ProviderKey = "openai", ModelId = "model-1" });
        return session;
    }

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory(string path) => Path = path;

        public string Path { get; }

        public static TempDirectory Create()
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "codealta-list-copy-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return new TempDirectory(path);
        }

        public void Dispose()
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }
}
