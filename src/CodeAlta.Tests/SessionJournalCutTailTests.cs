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

    // A version before 5.0 appended after the cut record without removing it: the first record it wrote is on the line
    // of the cut one, and no reader took that line. The first read that meets it gives the record a line of its own.
    [TestMethod]
    [DynamicData(nameof(CutRecords))]
    public async Task SessionAnEarlierVersionResumedAfterACut_IsRepairedByTheReadThatMeetsTheJoinedRecord(byte[] cut)
    {
        var firstReads = new (string Name, bool MeetsTheLine, Func<FileSystemAgentSessionStore, AgentSessionSummary, Task> Read)[]
        {
            ("the page of the timeline", true, static (store, _) => store.ReadTimelinePageAsync(Source, null, CancellationToken.None)),
            ("the forward page", true, static (store, _) => store.ReadHistoryPageAsync(Source, null, CancellationToken.None)),
            ("the whole history", true, static (store, _) => store.ReadEventsAsync(Source)),
            ("the transfer", true, static (store, _) => store.ReadTransferSnapshotAsync(Source, CancellationToken.None)),
            ("the notes", false, static (store, _) => store.ReadLatestNotesAsync(Source)),
            ("an append of notes", false, static (store, session) => store.AppendNotesAsync(Notes(session, "second"), () => Task.CompletedTask)),
        };
        foreach (var (name, meetsTheLine, firstRead) in firstReads)
        {
            using var temp = TestTempDirectory.Create();
            var fixture = new Fixture(temp.Path);
            var store = fixture.CreateStore();
            var session = await CreateSessionAsync(fixture, store).ConfigureAwait(false);
            await AppendTurnAsync(store, session, "run-1").ConfigureAwait(false);
            await store.AppendNotesAsync(Notes(session, "first"), () => Task.CompletedTask).ConfigureAwait(false);
            var whole = await ReadAsync(fixture.CreateStore()).ConfigureAwait(false);
            // The cut record, then what the earlier version appended: the prompt of the next run on the same line.
            var time = DateTimeOffset.UtcNow;
            AgentEvent[] resumed =
            [
                new AgentContentCompletedEvent(session.ProviderId, Source, time, new AgentRunId("run-2"), AgentContentKind.User, "user:run-2", null, "Prompt of run-2"),
                .. RunEvents(session, "run-2", time),
            ];
            var wholeLength = (int)new FileInfo(fixture.JournalPath).Length;
            await using (var journal = new FileStream(fixture.JournalPath, FileMode.Append, FileAccess.Write))
            {
                await journal.WriteAsync(cut).ConfigureAwait(false);
                await journal.WriteAsync(System.Text.Encoding.UTF8.GetBytes(string.Concat(resumed.Select(static value => value.ToJson() + Environment.NewLine)))).ConfigureAwait(false);
            }

            var damaged = await File.ReadAllBytesAsync(fixture.JournalPath).ConfigureAwait(false);

            var restarted = fixture.CreateStore();
            await firstRead(restarted, session).ConfigureAwait(false);

            var appended = name == "an append of notes" ? 1 : 0;
            // The notes come from the index, which reads a record by its two ends: it tells the joined line only when
            // the cut record does not start as a record does. Every other read meets the line and repairs it itself.
            if (meetsTheLine || cut[0] == 0)
            {
                AssertRepaired(await File.ReadAllBytesAsync(fixture.JournalPath).ConfigureAwait(false));
            }

            var after = await ReadAsync(fixture.CreateStore()).ConfigureAwait(false);
            AssertRepaired(await File.ReadAllBytesAsync(fixture.JournalPath).ConfigureAwait(false));

            // No byte of the journal moved: spaces and line feeds stand where the cut record was.
            void AssertRepaired(byte[] repaired)
            {
                Assert.AreEqual(appended == 0, repaired.Length == damaged.Length, name);
                CollectionAssert.AreEqual(damaged[..wholeLength], repaired[..wholeLength], name);
                Assert.IsTrue(repaired.AsSpan(wholeLength, cut.Length).IndexOfAnyExcept((byte)' ', (byte)'\n') < 0, name);
                Assert.AreEqual((byte)'\n', repaired[wholeLength + cut.Length - 1], name);
                CollectionAssert.AreEqual(damaged[(wholeLength + cut.Length)..], repaired[(wholeLength + cut.Length)..damaged.Length], name);
            }

            Assert.AreEqual((long)after.Events, after.HistoryCount, name + ": the index counts the events of the history, and no blank line.");
            Assert.IsFalse(after.TailOmitted, name);
            Assert.AreEqual(whole.Events + resumed.Length + appended, after.Events, name);
            Assert.AreEqual(whole.Timeline + resumed.Length + appended, after.Timeline, name);
            CollectionAssert.AreEqual(new[] { "Prompt of run-1", "Prompt of run-2" }, after.Turns.Select(static turn => turn.PromptPreview).ToArray(), name);
            Assert.AreEqual(2, after.Usage.Length, name);
            Assert.AreEqual(appended == 1 ? "second" : "first", after.Notes, name);
            // The index is what a read of the whole journal finds, and a strict read takes every record.
            AssertSame(await ReadAsync(new FileSystemAgentSessionStore(fixture.Layout)).ConfigureAwait(false), after);
            Assert.AreEqual(after.Events, (await new FileSystemAgentSessionStore(fixture.Layout).ReadTransferSnapshotAsync(Source, CancellationToken.None).ConfigureAwait(false)).History.Count, name);
        }
    }

    // The rows of a history name their records by their offset. A repair moves no byte: a row read before it still
    // names its record, and the record that shared its line with the cut one is a row of its own, at its own offset.
    // The start of that line names no record any more. An offset that named it (the index took the line for a record
    // before the repair) gets a blank record, as any offset whose record is gone, never an event; and a page asked
    // with a cursor of before the repair is told that the history changed, so that its reader asks again.
    [TestMethod]
    [DynamicData(nameof(CutRecords))]
    public async Task RowsOfARepairedJournal_NameTheirRecords_AndTheOldStartOfTheLineNamesNone(byte[] cut)
    {
        using var temp = TestTempDirectory.Create();
        var fixture = new Fixture(temp.Path);
        var store = fixture.CreateStore();
        var session = await CreateSessionAsync(fixture, store).ConfigureAwait(false);
        await AppendTurnAsync(store, session, "run-1").ConfigureAwait(false);
        var time = DateTimeOffset.UtcNow;
        AgentEvent[] resumed =
        [
            new AgentContentCompletedEvent(session.ProviderId, Source, time, new AgentRunId("run-2"), AgentContentKind.User, "user:run-2", null, "Prompt of run-2"),
            .. RunEvents(session, "run-2", time),
        ];
        var lineStart = new FileInfo(fixture.JournalPath).Length;
        var lines = resumed.Select(static value => System.Text.Encoding.UTF8.GetBytes(value.ToJson() + Environment.NewLine)).ToArray();
        await using (var journal = new FileStream(fixture.JournalPath, FileMode.Append, FileAccess.Write))
        {
            await journal.WriteAsync(cut).ConfigureAwait(false);
            foreach (var line in lines) await journal.WriteAsync(line).ConfigureAwait(false);
        }

        // Where each record that was written after the cut starts: the first on the line of the cut record, the others
        // on lines of their own, as a page read before the repair reported them.
        var offsets = new long[lines.Length];
        offsets[0] = lineStart + cut.Length;
        for (var index = 1; index < lines.Length; index++) offsets[index] = offsets[index - 1] + lines[index - 1].Length;
        var before = new AgentSessionHistoryCursor(Source, new FileInfo(fixture.JournalPath).Length, File.GetLastWriteTimeUtc(fixture.JournalPath).Ticks, offsets[1]);
        var restarted = fixture.CreateStore();
        for (var index = 1; index < lines.Length; index++)
        {
            Assert.AreEqual(resumed[index].ToJson(), (await restarted.ReadHistoryRecordAsync(Source, offsets[index], CancellationToken.None).ConfigureAwait(false))!.ToJson());
        }

        // The lookup at the start of the line meets the joined records, and repairs them.
        Assert.IsNull(await restarted.ReadHistoryRecordAsync(Source, lineStart, CancellationToken.None).ConfigureAwait(false));

        for (var index = 0; index < lines.Length; index++)
        {
            Assert.AreEqual(resumed[index].ToJson(), (await restarted.ReadHistoryRecordAsync(Source, offsets[index], CancellationToken.None).ConfigureAwait(false))!.ToJson());
        }

        var page = await restarted.ReadTimelinePageAsync(Source, null, CancellationToken.None).ConfigureAwait(false);
        Assert.IsFalse(page.Entries.Any(entry => entry.Offset >= lineStart && entry.Offset < offsets[0]), "No row names the start of the line, nor the blank lines in place of the cut record.");
        CollectionAssert.AreEqual(offsets, page.Entries.Where(entry => entry.Offset >= lineStart).Select(static entry => entry.Offset).ToArray());
        foreach (var entry in page.Entries)
        {
            Assert.AreEqual(entry.Event.ToJson(), (await restarted.ReadHistoryRecordAsync(Source, entry.Offset, CancellationToken.None).ConfigureAwait(false))!.ToJson());
        }

        Assert.IsNull(await restarted.ReadHistoryRecordAsync(Source, lineStart, CancellationToken.None).ConfigureAwait(false), "Still no record there.");
        var changed = await Assert.ThrowsExactlyAsync<AgentSessionHistoryException>(() => restarted.ReadHistoryPageAsync(Source, before, CancellationToken.None)).ConfigureAwait(false);
        Assert.AreEqual("history_changed", changed.Code);
    }

    // A whole record whose line end was never written, with the next record on its line: the repair gives it its line
    // end, and the start of the line still names it, as before a reader could take the line.
    [TestMethod]
    [DataRow("\r")]
    [DataRow("\0\0\0")]
    public async Task StartOfARepairedLine_ThatStartsWithAWholeRecord_StillNamesThatRecord(string inPlaceOfTheLineEnd)
    {
        using var temp = TestTempDirectory.Create();
        var fixture = new Fixture(temp.Path);
        var store = fixture.CreateStore();
        var session = await CreateSessionAsync(fixture, store).ConfigureAwait(false);
        await AppendTurnAsync(store, session, "run-1").ConfigureAwait(false);
        var time = DateTimeOffset.UtcNow;
        var prompt = new AgentContentCompletedEvent(session.ProviderId, Source, time, new AgentRunId("run-2"), AgentContentKind.User, "user:run-2", null, "Prompt of run-2");
        var next = RunEvents(session, "run-2", time).First();
        var lineStart = new FileInfo(fixture.JournalPath).Length;
        var head = System.Text.Encoding.UTF8.GetBytes(prompt.ToJson() + inPlaceOfTheLineEnd);
        await File.AppendAllTextAsync(fixture.JournalPath, prompt.ToJson() + inPlaceOfTheLineEnd + next.ToJson() + "\n").ConfigureAwait(false);
        var restarted = fixture.CreateStore();

        // The timeline meets the line and repairs it.
        var page = await restarted.ReadTimelinePageAsync(Source, null, CancellationToken.None).ConfigureAwait(false);

        CollectionAssert.AreEqual(new[] { lineStart, lineStart + head.Length }, page.Entries.Where(entry => entry.Offset >= lineStart).Select(static entry => entry.Offset).ToArray());
        Assert.AreEqual(prompt.ToJson(), (await restarted.ReadHistoryRecordAsync(Source, lineStart, CancellationToken.None).ConfigureAwait(false))!.ToJson());
        Assert.AreEqual(next.ToJson(), (await restarted.ReadHistoryRecordAsync(Source, lineStart + head.Length, CancellationToken.None).ConfigureAwait(false))!.ToJson());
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
        await store.AppendEventsAsync(session.ProtocolFamily, session.ProviderKey, id, RunEvents(session, run, time)).ConfigureAwait(false);
    }

    // What a run writes after its prompt: a tool with its usage, the answer and the end.
    private static AgentEvent[] RunEvents(AgentSessionSummary session, string run, DateTimeOffset time)
    {
        var provider = session.ProviderId;
        var id = session.SessionId;
        var runId = new AgentRunId(run);
        return
        [
            new AgentActivityEvent(provider, id, time, runId, AgentActivityKind.ToolCall, AgentActivityPhase.Started, $"{run}-tool", null, "read_file", null),
            new AgentSessionUpdateEvent(provider, id, time, runId, AgentSessionUpdateKind.UsageUpdated, "usage", Usage: new AgentSessionUsage(
                LastOperation: new AgentOperationUsageSnapshot(Model: "fixture-model", InputTokens: 100, OutputTokens: 10, Cost: 0.25, CostUnit: "USD"),
                Scope: AgentUsageScope.CurrentWindow, Source: AgentUsageSource.ProviderUsage, UpdatedAt: time)),
            new AgentContentCompletedEvent(provider, id, time, runId, AgentContentKind.Assistant, $"assistant:{run}", null, "Answer to " + run + " — café 日本"),
            new AgentSessionUpdateEvent(provider, id, time, runId, AgentSessionUpdateKind.Idle, null),
        ];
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
