using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;

namespace CodeAlta.Tests;

/// <summary>
/// A journal whose last record a stopped writer left unfinished (a crash, a power loss): every read of the session
/// leaves that record out, and the next write removes it, so that the session goes on with a journal of whole records.
/// </summary>
[TestClass]
public sealed class SessionJournalCutTailTests
{
    private const string Source = "0199c000-0000-7000-8000-000000000001";
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-20T10:00:00+00:00");

    // Zeros in place of the last bytes, after a whole record or in one, and a record cut inside a character.
    private static IEnumerable<object[]> CutRecords =>
    [
        [new byte[900]],
        [(byte[])[.. "{\"$type\":\"contentCompleted\",\"kind\":\"Assistant\",\"contentId\":\"cut\",\"content\":\"caf"u8, .. new byte[300]]],
        [(byte[])[.. "{\"$type\":\"contentCompleted\",\"kind\":\"Assistant\",\"contentId\":\"cut\",\"content\":\"caf"u8, 0xc3]],
    ];

    [TestMethod]
    [DynamicData(nameof(CutRecords))]
    public async Task SessionWithACutLastRecord_IsReadWithoutIt_AndGoesOnWithWholeRecords(byte[] cut)
    {
        using var temp = TestTempDirectory.Create();
        var fixture = new Fixture(temp.Path);
        var store = fixture.CreateStore();
        var session = await CreateSessionAsync(fixture, store).ConfigureAwait(false);
        await AppendTurnAsync(store, session, "run-1").ConfigureAwait(false);
        await store.AppendNotesAsync(Notes(session, "first"), () => Task.CompletedTask).ConfigureAwait(false);
        await AppendTurnAsync(store, session, "run-2").ConfigureAwait(false);
        var whole = await File.ReadAllBytesAsync(fixture.JournalPath).ConfigureAwait(false);
        var expected = await ReadAsync(fixture.CreateStore()).ConfigureAwait(false);
        Assert.IsFalse(expected.TailOmitted);
        await using (var journal = new FileStream(fixture.JournalPath, FileMode.Append, FileAccess.Write))
        {
            await journal.WriteAsync(cut).ConfigureAwait(false);
        }

        // As at the start of the application once the power is back, with the index and without it.
        var restarted = fixture.CreateStore();
        foreach (var reader in new[] { restarted, new FileSystemAgentSessionStore(fixture.Layout) })
        {
            var read = await ReadAsync(reader).ConfigureAwait(false);
            Assert.IsTrue(read.TailOmitted, "The pages of the history say that they left a record out.");
            AssertSame(expected, read);
        }

        // The session goes on: its notes, then a turn.
        await restarted.AppendNotesAsync(Notes(session, "second"), () => Task.CompletedTask).ConfigureAwait(false);
        await AppendTurnAsync(restarted, session, "run-3").ConfigureAwait(false);

        var bytes = await File.ReadAllBytesAsync(fixture.JournalPath).ConfigureAwait(false);
        CollectionAssert.AreEqual(whole, bytes[..whole.Length], "The whole records are kept, and the cut one is gone.");
        Assert.AreEqual((byte)'{', bytes[whole.Length]);
        var after = await ReadAsync(fixture.CreateStore()).ConfigureAwait(false);
        Assert.IsFalse(after.TailOmitted);
        Assert.AreEqual("second", after.Notes);
        Assert.AreEqual(3, after.Turns.Length);
        CollectionAssert.AreEqual(new[] { "Prompt of run-1", "Prompt of run-2", "Prompt of run-3" },
            after.Turns.Select(static turn => turn.PromptPreview).ToArray());
        Assert.AreEqual(bytes.Length, after.EndOffset);
        // The index is what a read of the whole journal finds, and a strict read takes every record.
        AssertSame(await ReadAsync(new FileSystemAgentSessionStore(fixture.Layout)).ConfigureAwait(false), after);
        Assert.AreEqual(after.Events, (await new FileSystemAgentSessionStore(fixture.Layout).ReadTransferSnapshotAsync(Source, CancellationToken.None).ConfigureAwait(false)).History.Count);
    }

    [TestMethod]
    [DynamicData(nameof(CutRecords))]
    public async Task TransferOfASessionWithACutLastRecord_ReadsItsWholeRecords(byte[] cut)
    {
        using var temp = TestTempDirectory.Create();
        var fixture = new Fixture(temp.Path);
        var store = fixture.CreateStore();
        var session = await CreateSessionAsync(fixture, store).ConfigureAwait(false);
        await AppendTurnAsync(store, session, "run-1").ConfigureAwait(false);
        var whole = await File.ReadAllBytesAsync(fixture.JournalPath).ConfigureAwait(false);
        var events = (await store.ReadEventsAsync(Source).ConfigureAwait(false)).Count;
        await File.WriteAllBytesAsync(fixture.JournalPath, [.. whole, .. cut]).ConfigureAwait(false);

        var snapshot = await fixture.CreateStore().ReadTransferSnapshotAsync(Source, CancellationToken.None).ConfigureAwait(false);

        Assert.AreEqual(events, snapshot.History.Count);
        Assert.AreEqual(whole.Length, snapshot.Revision.Length);
        CollectionAssert.AreEqual(whole, await File.ReadAllBytesAsync(fixture.JournalPath).ConfigureAwait(false));
    }

    private sealed record Reads(bool TailOmitted, int Timeline, int TailPage, int ForwardPage, int Events, AgentSessionTurn[] Turns, long EndOffset,
        long HistoryCount, string[] Usage, string? Notes);

    // Everything the application reads of a session: the pages of its history, its events, its turns, its usage and its notes.
    private static async Task<Reads> ReadAsync(FileSystemAgentSessionStore store)
    {
        var timeline = await store.ReadTimelinePageAsync(Source, null, CancellationToken.None).ConfigureAwait(false);
        var tail = await store.ReadHistoryTailPageAsync(Source, null, CancellationToken.None).ConfigureAwait(false);
        var forward = await store.ReadHistoryPageAsync(Source, null, CancellationToken.None).ConfigureAwait(false);
        Assert.IsNull(timeline.Next, "The fixture fits in one page.");
        Assert.AreEqual(timeline.TailOmitted, tail.TailOmitted);
        Assert.AreEqual(timeline.TailOmitted, forward.TailOmitted);
        var turns = await store.ReadTurnsAsync(Source).ConfigureAwait(false);
        return new(timeline.TailOmitted, timeline.Entries.Count, tail.Entries.Count, forward.Entries.Count,
            (await store.ReadEventsAsync(Source).ConfigureAwait(false)).Count, [.. turns.Turns], turns.EndOffset, turns.HistoryCount,
            [.. (await store.ReadUsageUpdatesAsync(Source).ConfigureAwait(false)).Select(static update => update.RunId + " " + JsonSerializer.Serialize(update.Operation))],
            (await store.ReadLatestNotesAsync(Source).ConfigureAwait(false))?.Markdown);
    }

    private static void AssertSame(Reads expected, Reads actual)
    {
        Assert.AreEqual(expected.Timeline, actual.Timeline);
        Assert.AreEqual(expected.TailPage, actual.TailPage);
        Assert.AreEqual(expected.ForwardPage, actual.ForwardPage);
        Assert.AreEqual(expected.Events, actual.Events);
        CollectionAssert.AreEqual(expected.Turns, actual.Turns);
        Assert.AreEqual(expected.EndOffset, actual.EndOffset);
        Assert.AreEqual(expected.HistoryCount, actual.HistoryCount);
        CollectionAssert.AreEqual(expected.Usage, actual.Usage);
        Assert.AreEqual(expected.Notes, actual.Notes);
    }

    private static AgentNotesEvent Notes(AgentSessionSummary session, string markdown)
        => new(session.ProviderId, session.SessionId, DateTimeOffset.UtcNow, null, AgentNotesUpdateKind.Set, markdown);

    private static async Task<AgentSessionSummary> CreateSessionAsync(Fixture fixture, FileSystemAgentSessionStore store)
    {
        await fixture.Journals.EnsureHeaderAsync(fixture.Descriptor).ConfigureAwait(false);
        var session = new AgentSessionSummary
        {
            SessionId = Source,
            ProviderId = new ModelProviderId("fixture"),
            ProtocolFamily = "openai",
            ProviderKey = "fixture",
            ModelId = "fixture-model",
            WorkingDirectory = fixture.Root,
            Title = "Cut session",
            CreatedAt = Start,
            UpdatedAt = Start,
        };
        await store.UpsertSessionAsync(session).ConfigureAwait(false);
        await store.UpsertStateAsync(new AgentSessionState
        {
            SessionId = Source,
            ProtocolFamily = session.ProtocolFamily,
            ProviderKey = session.ProviderKey,
            UpdatedAt = Start,
        }).ConfigureAwait(false);
        return session;
    }

    // Writes what a run writes: the prompt, a state, a tool with its usage, the answer and the end.
    private static async Task AppendTurnAsync(FileSystemAgentSessionStore store, AgentSessionSummary session, string run)
    {
        var provider = session.ProviderId;
        var id = session.SessionId;
        var runId = new AgentRunId(run);
        var time = DateTimeOffset.UtcNow;
        await store.AppendEventsAsync(session.ProtocolFamily, session.ProviderKey, id,
        [
            new AgentContentCompletedEvent(provider, id, time, runId, AgentContentKind.User, $"user:{run}", null, "Prompt of " + run),
        ]).ConfigureAwait(false);
        await store.UpsertStateAsync(new AgentSessionState
        {
            SessionId = id,
            ProtocolFamily = session.ProtocolFamily,
            ProviderKey = session.ProviderKey,
            ProviderSessionId = "resp-" + run,
            UpdatedAt = time,
        }).ConfigureAwait(false);
        await store.AppendEventsAsync(session.ProtocolFamily, session.ProviderKey, id,
        [
            new AgentActivityEvent(provider, id, time, runId, AgentActivityKind.ToolCall, AgentActivityPhase.Started, $"{run}-tool", null, "read_file", null),
            new AgentSessionUpdateEvent(provider, id, time, runId, AgentSessionUpdateKind.UsageUpdated, "usage", Usage: new AgentSessionUsage(
                LastOperation: new AgentOperationUsageSnapshot(Model: "fixture-model", InputTokens: 100, OutputTokens: 10, Cost: 0.25, CostUnit: "USD"),
                Scope: AgentUsageScope.CurrentWindow, Source: AgentUsageSource.ProviderUsage, UpdatedAt: time)),
            new AgentContentCompletedEvent(provider, id, time, runId, AgentContentKind.Assistant, $"assistant:{run}", null, "Answer to " + run + " — café 日本"),
            new AgentSessionUpdateEvent(provider, id, time, runId, AgentSessionUpdateKind.Idle, null),
        ]).ConfigureAwait(false);
    }

    private sealed class Fixture
    {
        internal Fixture(string root)
        {
            Root = root;
            Options = new CatalogOptions { GlobalRoot = root };
            Layout = new AgentRuntimePathLayout(Options.StateRoot);
            Journals = new SessionViewJournalStore(Options);
            Descriptor = new SessionViewDescriptor
            {
                SessionId = Source, Kind = SessionViewKind.GlobalSession, ProviderId = "fixture", ProviderKey = "fixture",
                WorkingDirectory = root, Title = "Cut session", CreatedAt = Start, UpdatedAt = Start,
            };
        }

        internal string Root { get; }

        internal CatalogOptions Options { get; }

        internal AgentRuntimePathLayout Layout { get; }

        internal SessionViewJournalStore Journals { get; }

        internal SessionViewDescriptor Descriptor { get; }

        internal string JournalPath => Layout.GetSessionFilePath(Source, Start);

        // A store of a new start of the application: it shares nothing in memory with the others, only the database.
        internal FileSystemAgentSessionStore CreateStore() => new SessionViewJournalStore(Options).CreateSessionStore();
    }
}
