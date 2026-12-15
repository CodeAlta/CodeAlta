using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Tests;

/// <summary>The records of a journal that name attachments, read in one pass with the offsets of their lines.</summary>
[TestClass]
public sealed class AgentSessionAttachmentRecordsTests
{
    private const string Source = "0199a000-0000-7000-8000-000000000021";
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-12-14T10:00:00+00:00");
    private static readonly ModelProviderId Provider = ModelProviderIds.OpenAIResponses;

    [TestMethod]
    public async Task ReadAttachmentRecords_ListsTheMessagesAndToolResultsWithAttachments_AtTheirOffsets()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(temp.Path));
        await CreateSessionAsync(store).ConfigureAwait(false);
        Assert.AreEqual(0, (await CollectAsync(store, Source).ConfigureAwait(false)).Count, "A journal without attachments has none.");

        var prompt = Content(AgentContentKind.User, "Look", Details("items", "/sessions/a.png"));
        var tool = Content(AgentContentKind.ToolOutput, "Viewed image b.png.", Tool("/sessions/b.png"));
        var file = Content(AgentContentKind.User, "Read it", JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["items"] = new object[] { new Dictionary<string, string> { ["$type"] = "localFile", ["path"] = "/sessions/report.pdf", ["mediaType"] = "application/pdf" } },
        }));
        await AppendAsync(store,
            Content(AgentContentKind.User, "No image", null),
            prompt,
            // Text that only names an image, in an answer and in a tool result without one, is no image.
            Content(AgentContentKind.Assistant, "{\"$type\":\"localImage\",\"path\":\"/x.png\"}", null),
            Content(AgentContentKind.ToolOutput, "\"localImage\" is only text here", null),
            // A record larger than a timeline record is passed, and does not hide the records after it.
            new AgentRawEvent(Provider, Source, Start, "local.toolMessage", JsonSerializer.SerializeToElement(new { output = new string('x', AgentJournalHistoryReader.TimelineRecordBytes + 1024) }), new("run")),
            Content(AgentContentKind.ToolOutput, new string('y', AgentJournalHistoryReader.TimelineRecordBytes + 1024), Tool("/sessions/too-large.png")),
            // A record cut by several reads of the scan.
            Content(AgentContentKind.ToolOutput, new string('z', 300 * 1024), Tool("/sessions/c.png")),
            tool,
            file).ConfigureAwait(false);

        var records = await CollectAsync(store, Source).ConfigureAwait(false);

        CollectionAssert.AreEqual(new[] { prompt.ContentId, ((AgentContentCompletedEvent)records[1].Event).ContentId, tool.ContentId, file.ContentId },
            records.Select(record => ((AgentContentCompletedEvent)record.Event).ContentId).ToArray());
        StringAssert.StartsWith(((AgentContentCompletedEvent)records[1].Event).Content, "zzz");
        // Each offset is that of the line of its record: the record read there is the one listed.
        foreach (var record in records)
        {
            var read = await store.ReadHistoryRecordAsync(Source, record.Offset, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(((AgentContentCompletedEvent)record.Event).ContentId, ((AgentContentCompletedEvent)read!).ContentId);
        }

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => CollectAsync(store, " ")).ConfigureAwait(false);
        var missing = await Assert.ThrowsExactlyAsync<AgentSessionHistoryException>(() => CollectAsync(store, "0199a000-0000-7000-8000-0000000000ff")).ConfigureAwait(false);
        Assert.AreEqual("missing_session", missing.Code);
    }

    [TestMethod]
    public async Task ReadAttachmentRecords_ReadsTheLegacyAttachmentsOfAPrompt()
    {
        using var temp = TestTempDirectory.Create();
        var store = new FileSystemAgentSessionStore(new AgentRuntimePathLayout(temp.Path));
        await CreateSessionAsync(store).ConfigureAwait(false);
        var legacy = Content(AgentContentKind.User, "Old", JsonSerializer.SerializeToElement(new { attachments = new[] { new { path = "/sessions/old.png", title = "Old", mediaType = "image/png" } } }));
        await AppendAsync(store, legacy).ConfigureAwait(false);

        var records = await CollectAsync(store, Source).ConfigureAwait(false);

        Assert.AreEqual(legacy.ContentId, ((AgentContentCompletedEvent)records.Single().Event).ContentId);
    }

    [TestMethod]
    public async Task ReadAttachmentRecords_HandlesUtf8BomCrlfMalformedLinesAndIncompleteTail()
    {
        using var temp = TestTempDirectory.Create();
        var layout = new AgentRuntimePathLayout(temp.Path);
        var store = new FileSystemAgentSessionStore(layout);
        await CreateSessionAsync(store).ConfigureAwait(false);
        var journalPath = layout.GetSessionFilePath(Source, Start);

        var first = Content(AgentContentKind.User, "First", Details("items", "/sessions/first.png"));
        var second = Content(AgentContentKind.ToolOutput, "Second", Tool("/sessions/second.png"));
        var trailing = Content(AgentContentKind.User, "Incomplete", Details("items", "/sessions/trailing.png"));
        var firstJson = JsonSerializer.Serialize<AgentEvent>(first, AgentJsonSerializerContext.Default.AgentEvent);
        var malformedJson = "{\"$type\":\"contentCompleted\",\"kind\":\"User\",\"broken\":\"localImage\"";
        var secondJson = JsonSerializer.Serialize<AgentEvent>(second, AgentJsonSerializerContext.Default.AgentEvent);
        var trailingJson = JsonSerializer.Serialize<AgentEvent>(trailing, AgentJsonSerializerContext.Default.AgentEvent);

        // UTF-8 BOM + first record on line 1, malformed line, CRLF line, and an unterminated trailing line.
        var payload = string.Concat(firstJson, "\r\n", malformedJson, "\n", secondJson, "\r\n", trailingJson);
        await File.WriteAllBytesAsync(journalPath, [0xef, 0xbb, 0xbf, .. System.Text.Encoding.UTF8.GetBytes(payload)]).ConfigureAwait(false);

        var records = await CollectAsync(store, Source).ConfigureAwait(false);

        CollectionAssert.AreEqual(new[] { first.ContentId, second.ContentId },
            records.Select(record => ((AgentContentCompletedEvent)record.Event).ContentId).ToArray());
        Assert.AreEqual(3L, records[0].Offset, "The first record starts immediately after the UTF-8 BOM.");
        foreach (var record in records)
        {
            var read = await store.ReadHistoryRecordAsync(Source, record.Offset, CancellationToken.None).ConfigureAwait(false);
            Assert.AreEqual(((AgentContentCompletedEvent)record.Event).ContentId, ((AgentContentCompletedEvent)read!).ContentId);
        }

        foreach (var bom in new byte[][] { [0xff, 0xfe], [0xfe, 0xff], [0xff, 0xfe, 0, 0], [0, 0, 0xfe, 0xff] })
        {
            await File.WriteAllBytesAsync(journalPath, bom).ConfigureAwait(false);
            var unsupported = await Assert.ThrowsExactlyAsync<AgentSessionHistoryException>(() => CollectAsync(store, Source)).ConfigureAwait(false);
            Assert.AreEqual("unsupported_format", unsupported.Code);
        }
    }

    [TestMethod]
    public async Task ReadAttachmentRecords_AcceptsTheSameJsonSpellingsAsARecordRead()
    {
        using var temp = TestTempDirectory.Create();
        var layout = new AgentRuntimePathLayout(temp.Path);
        var store = new FileSystemAgentSessionStore(layout);
        await CreateSessionAsync(store).ConfigureAwait(false);
        var message = Content(AgentContentKind.User, "Hello", Details("items", "/sessions/a.png"));
        var json = JsonSerializer.Serialize<AgentEvent>(message, AgentJsonSerializerContext.Default.AgentEvent);
        var reordered = json.Replace("\"kind\":\"User\",", "\"extra\":0, \"kind\" : \"User\",", StringComparison.Ordinal);
        var escaped = json.Replace("localImage", @"local\u0049mage", StringComparison.Ordinal);
        // The second line starts just before a buffer boundary.
        var first = reordered.PadRight(128 * 1024 - 8);
        await File.WriteAllTextAsync(layout.GetSessionFilePath(Source, Start), $"{first}\n{escaped}\r\n  {json}\n").ConfigureAwait(false);
        long[] offsets = [0, first.Length + 1, first.Length + 1 + escaped.Length + 2];
        foreach (var offset in offsets)
        {
            Assert.IsInstanceOfType<AgentContentCompletedEvent>(await store.ReadHistoryRecordAsync(Source, offset, default).ConfigureAwait(false));
        }

        var records = await CollectAsync(store, Source).ConfigureAwait(false);
        CollectionAssert.AreEqual(offsets, records.Select(record => record.Offset).ToArray());
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => CollectAsync(store, Source, canceled.Token)).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ReadAttachmentRecords_StopsAtTheCapturedLengthAndHonorsCancellationBetweenRecords()
    {
        using var temp = TestTempDirectory.Create();
        var layout = new AgentRuntimePathLayout(temp.Path);
        var store = new FileSystemAgentSessionStore(layout);
        await CreateSessionAsync(store).ConfigureAwait(false);
        var message = Content(AgentContentKind.User, "Hello", Details("items", "/sessions/a.png"));
        await AppendAsync(store, message).ConfigureAwait(false);
        var path = layout.GetSessionFilePath(Source, Start);
        var another = JsonSerializer.Serialize<AgentEvent>(message, AgentJsonSerializerContext.Default.AgentEvent) + "\n";
        var visited = 0;
        await store.ReadAttachmentRecordsAsync(Source, _ =>
        {
            if (++visited == 1) File.AppendAllText(path, another);
        }, default).ConfigureAwait(false);
        Assert.AreEqual(1, visited);
        Assert.AreEqual(2, (await CollectAsync(store, Source).ConfigureAwait(false)).Count);

        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => store.ReadAttachmentRecordsAsync(Source,
            _ => cancellation.Cancel(), cancellation.Token)).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ReadAttachmentRecords_RejectsALinkToAnotherJournal()
    {
        using var temp = TestTempDirectory.Create();
        var layout = new AgentRuntimePathLayout(temp.Path);
        var store = new FileSystemAgentSessionStore(layout);
        await CreateSessionAsync(store).ConfigureAwait(false);
        var path = layout.GetSessionFilePath(Source, Start);
        var outside = Path.Combine(temp.Path, "other.jsonl");
        File.Move(path, outside);
        try { File.CreateSymbolicLink(path, outside); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Inconclusive("Creating symbolic links requires platform permission.");
        }

        var failure = await Assert.ThrowsExactlyAsync<AgentSessionHistoryException>(() => CollectAsync(store, Source)).ConfigureAwait(false);
        Assert.AreEqual("outside_root", failure.Code);
    }

    private static async Task<List<AgentSessionHistoryEntry>> CollectAsync(FileSystemAgentSessionStore store, string sessionId, CancellationToken token = default)
    {
        var records = new List<AgentSessionHistoryEntry>();
        await store.ReadAttachmentRecordsAsync(sessionId, records.Add, token).ConfigureAwait(false);
        return records;
    }

    private static AgentContentCompletedEvent Content(AgentContentKind kind, string text, JsonElement? details)
        => new(Provider, Source, Start, new AgentRunId("run"), kind, $"content:{Guid.CreateVersion7()}", null, text, details);

    // The details of a user message with one local image.
    private static JsonElement Details(string list, string path)
        => JsonSerializer.SerializeToElement(new Dictionary<string, object> { [list] = new object[] { new Dictionary<string, string> { ["$type"] = "localImage", ["path"] = path, ["mediaType"] = "image/png" } } });

    // The details of a tool result with one local image.
    private static JsonElement Tool(string path)
        => JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["toolName"] = "view_image",
            ["result"] = new Dictionary<string, object> { ["items"] = new object[] { new Dictionary<string, string> { ["$type"] = "localImage", ["path"] = path, ["mediaType"] = "image/png" } } },
        });

    private static Task AppendAsync(FileSystemAgentSessionStore store, params AgentEvent[] events)
        => store.AppendEventsAsync("openai", "openai", Source, events);

    private static async Task CreateSessionAsync(FileSystemAgentSessionStore store)
    {
        await store.UpsertSessionAsync(new AgentSessionSummary
        {
            SessionId = Source,
            ProviderId = Provider,
            ProtocolFamily = "openai",
            ProviderKey = "openai",
            ModelId = "gpt-5.4",
            WorkingDirectory = "/repo/sample",
            Title = "Sample session",
            CreatedAt = Start,
            UpdatedAt = Start,
        }).ConfigureAwait(false);
        await store.UpsertStateAsync(new AgentSessionState { SessionId = Source, ProtocolFamily = "openai", ProviderKey = "openai", UpdatedAt = Start }).ConfigureAwait(false);
    }
}
