using CodeAlta.Agent;
using CodeAlta.Plugin.Statistics.Facts;
using CodeAlta.Plugin.Statistics.Query;
using CodeAlta.Plugin.Statistics.Store;

namespace CodeAlta.Plugin.Statistics.Tests;

[TestClass]
public sealed class GenerationStatisticsTests
{
    [TestMethod]
    public void ClockCountsOnlyOutputInTheSameStreamAndNeverTheToolGap()
    {
        var at = DateTimeOffset.UnixEpoch;
        var clock = new AgentGenerationClock(at);
        clock.Observe(AgentContentKind.Reasoning, "r", 0, at);
        Assert.IsNull(clock.Sample);
        clock.Observe(AgentContentKind.Reasoning, "r", 4, at.AddMilliseconds(200));
        Assert.IsNull(clock.Sample!.Value.Rate(5));
        clock.Observe(AgentContentKind.Reasoning, "r", 4, at.AddMilliseconds(700));
        clock.Observe(AgentContentKind.ToolOutput, "tool", 5000, at.AddSeconds(1));
        clock.Observe(AgentContentKind.Assistant, "a", 4, at.AddMinutes(2));
        clock.Observe(AgentContentKind.Assistant, "a", 4, at.AddMinutes(2).AddMilliseconds(500));
        var sample = clock.Sample!.Value;
        Assert.AreEqual(TimeSpan.FromMilliseconds(200).Ticks, sample.FirstTokenLatencyTicks);
        Assert.AreEqual(TimeSpan.TicksPerSecond, sample.DurationTicks);
        Assert.AreEqual(4d, sample.Rate(null));
        Assert.AreEqual(85d, sample.Rate(85));
        Assert.AreEqual(0d, sample.Rate(0));
    }

    [TestMethod]
    public void LiveAndReportedRatesNeedTwoHundredMillisecondsOfStreaming()
    {
        var requestStart = DateTimeOffset.UnixEpoch.AddSeconds(41);
        var clock = new AgentGenerationClock(requestStart);
        var first = requestStart.AddMilliseconds(120);
        clock.Observe(AgentContentKind.Assistant, "a", 2000, first);
        clock.Observe(AgentContentKind.Assistant, "a", 2000, first.AddMilliseconds(10));
        var buffered = clock.Sample!.Value;
        Assert.AreEqual(TimeSpan.FromMilliseconds(120).Ticks, buffered.FirstTokenLatencyTicks);
        Assert.IsNull(buffered.Rate(1000));
        Assert.IsNull(buffered.Rate(null));
        clock.Observe(AgentContentKind.Assistant, "a", 4, first.AddMilliseconds(200));
        Assert.AreEqual(5000d, clock.Sample!.Value.Rate(1000));
    }

    [TestMethod]
    public async Task JournalSamplesSurviveBatchesAndModelsCompareOnlyMeasuredRuns()
    {
        var at = JournalBuilder.Time(0);
        await using var harness = await QueryHarness.CreateAsync(sessions: 0, now: at.AddDays(1));
        var journal = new JournalBuilder().Header(at).State(at, model: "model");
        void Request(string run, int start, int latencyMs, int durationMs, long? reported, long chars)
        {
            var time = at.AddSeconds(start);
            var usage = new AgentSessionUpdateEvent(new ModelProviderId("codex"), journal.SessionId, time.AddMilliseconds(latencyMs + durationMs),
                new AgentRunId(run), AgentSessionUpdateKind.UsageUpdated, null, Usage: new AgentSessionUsage(LastOperation:
                    new AgentOperationUsageSnapshot(Model: "model", OutputTokens: reported)))
                { Generation = new(TimeSpan.FromMilliseconds(latencyMs).Ticks, TimeSpan.FromMilliseconds(durationMs).Ticks, chars) };
            journal.Add(usage.ToJson());
        }

        // A 300-token tool-only request and a 40-second tool execution precede the first stream.
        journal.User(at, "reported").Usage(at.AddSeconds(1), "reported", model: "model", output: 300);
        Request("reported", 41, 100, 2000, 100, 8);
        using var catchUp = new SessionCatchUp();
        using var first = journal.ToStream();
        var partial = catchUp.CatchUp(journal.SessionId, first, null, long.MaxValue, default);
        await harness.AddAsync(partial.Batch);
        journal.Idle(at.AddSeconds(44), "reported");
        journal.User(at.AddSeconds(60), "estimated");
        Request("estimated", 60, 300, 1000, null, 40);
        journal.Idle(at.AddSeconds(63), "estimated");
        journal.User(at.AddSeconds(120), "buffered");
        Request("buffered", 120, 200, 10, 1000, 12);
        journal.Idle(at.AddSeconds(122), "buffered");
        journal.User(at.AddSeconds(130), "legacy").Usage(at.AddSeconds(132), "legacy", output: 1000).Idle(at.AddSeconds(133), "legacy");
        using var stream = journal.ToStream();
        var rest = catchUp.CatchUp(journal.SessionId, stream, partial.Cursor with { State = partial.Cursor.State.Clone() }, long.MaxValue, default);
        await harness.AddAsync(rest.Batch);
        var table = harness.Store.Store.Table("run");
        Assert.AreEqual(1L, await harness.Store.Store.ReadAsync(sql => sql.ScalarLong($"SELECT COUNT(*) FROM {table} WHERE run_id = 'reported' AND output_tokens = 400 AND reported_generation_tokens = 100 AND tokens_per_second = 50 AND ttft_ticks = {TimeSpan.FromMilliseconds(100).Ticks}")));
        Assert.AreEqual(1L, await harness.Store.Store.ReadAsync(sql => sql.ScalarLong($"SELECT COUNT(*) FROM {table} WHERE run_id = 'buffered' AND tokens_per_second IS NULL AND ttft_ticks = {TimeSpan.FromMilliseconds(200).Ticks}")));
        var query = await harness.Queries.ModelsAsync(new StatisticsRequest { Period = "7d" });
        Assert.HasCount(2, query.Generation);
        foreach (var row in query.Generation)
        {
            Assert.AreEqual("codex", row.Provider);
            Assert.AreEqual(110d / 3, row.TokensPerSecond); // (100 measured + 10 estimated) / 3 seconds
            Assert.AreEqual(200d, row.FirstTokenMs);
            Assert.IsTrue(row.Estimated);
        }
        Assert.IsNull(query.Generation[0].Model);
        Assert.AreEqual("model", query.Generation[1].Model);
    }

    [TestMethod]
    public async Task SchemaSevenMigratesWithoutInventingTimingForOldCounts()
    {
        await using var harness = await StoreHarness.CreateAsync();
        var table = harness.Store.Table("run");
        var at = JournalBuilder.Time(0);
        var batch = new FactBatch("old");
        batch.Runs["r"] = new RunRow { SessionId = "old", RunId = "r", Start = at, End = at.AddSeconds(3), OutputTokens = 20 };
        await harness.Store.ApplyAsync(new ApplyRequest { SessionId = "old", Batch = batch, Cursor = new JournalCursor(1, null, new()), FileLength = 1, FileStampTicks = 1 });
        await harness.Store.WriteAsync(sql =>
        {
            foreach (var column in new[] { "tokens_per_second", "generation_ticks", "estimated_output_tokens", "reported_generation_tokens", "ttft_ticks" })
                sql.Execute($"ALTER TABLE {table} DROP COLUMN {column}");
            sql.Execute("UPDATE app_meta SET version = 7 WHERE owner = @p0", harness.Database.Owner);
        });
        await harness.ReopenAsync();
        Assert.AreEqual(1L, await harness.Store.ReadAsync(sql => sql.ScalarLong($"SELECT COUNT(*) FROM {table} WHERE reported_generation_tokens IS NULL AND output_tokens = 20 AND tokens_per_second IS NULL AND ttft_ticks IS NULL")));
    }
}
