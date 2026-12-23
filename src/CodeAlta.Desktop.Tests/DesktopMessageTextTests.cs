using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Desktop.Rpc;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class DesktopMessageTextTests
{
    private const string Epoch = "0199a000-0000-7000-8000-000000000001";
    private const string Session = "session";

    [TestMethod]
    public async Task MessageReadFailures_KeepOnlySafeStatusCodes()
    {
        var service = new ToolCallsService((_, _, _) => Task.FromException<AgentEvent?>(new IOException("private message and file path")), null, Epoch);
        Assert.AreEqual(new MessageTextResponse("read_failed", null),
            await service.ReadMessageAsync(new(Epoch, Session, "10", 0), CancellationToken.None));
    }

    [TestMethod]
    public async Task AMessageTheHistoryShortens_IsReadWhole_InParts()
    {
        var text = string.Concat(Enumerable.Range(0, 30_000).Select(static index => $"line {index}\n"));
        var message = new AgentContentCompletedEvent(new("provider"), Session, DateTimeOffset.UnixEpoch, new("run"), AgentContentKind.Assistant, "content", null, text);
        var service = new ToolCallsService((_, offset, _) => Task.FromResult<AgentEvent?>(offset == 10 ? message : null), null, Epoch);

        // The row of the message has its start only, and says so.
        var row = WorkspaceService.ProjectHistory(new([new AgentSessionHistoryEntry(10, message)], null, false)).Entries.Single();
        Assert.IsTrue(row.TextTruncated);
        Assert.IsLessThan(text.Length, row.Text!.Length);

        var read = new System.Text.StringBuilder();
        var parts = 0;
        MessageTextResponse part;
        do
        {
            part = await service.ReadMessageAsync(new(Epoch, Session, "10", read.Length), CancellationToken.None);
            Assert.AreEqual("ok", part.Status);
            Assert.AreEqual(text.Length, part.Text!.Length);
            read.Append(part.Text.Text);
            parts++;
        }
        while (part.Text.More);

        Assert.AreEqual(text, read.ToString());
        Assert.AreEqual(2, parts, "the text is longer than one part");
    }

    [TestMethod]
    public async Task APartAScriptPresented_IsTheTextOfItsRow_AndIsReadWhole()
    {
        var markdown = string.Concat(Enumerable.Range(0, 20_000).Select(static index => $"- finding {index}\n"));
        var part = new AgentWorkflowEvent(new("codealta"), Session, DateTimeOffset.UnixEpoch, null, AgentWorkflowEventKind.Presented, "run-7f3c2a")
        {
            CallId = "call-1", StepId = "scan", Markdown = markdown,
        };
        var service = new ToolCallsService((_, offset, _) => Task.FromResult<AgentEvent?>(offset == 10 ? part : null), null, Epoch);

        var row = WorkspaceService.ProjectHistory(new([new AgentSessionHistoryEntry(10, part)], null, false)).Entries.Single();
        Assert.AreEqual("workflow", row.EventType);
        Assert.AreEqual("Presented", row.Kind);
        Assert.AreEqual("scan", row.ActivityId);
        Assert.AreEqual("call-1", row.ParentActivityId);
        Assert.IsTrue(row.TextTruncated);
        StringAssert.StartsWith(markdown, row.Text!);
        Assert.IsFalse(row.Details!.Contains("finding", StringComparison.Ordinal), "the part is not in its details too");

        var read = new System.Text.StringBuilder();
        MessageTextResponse reply;
        do
        {
            reply = await service.ReadMessageAsync(new(Epoch, Session, "10", read.Length), CancellationToken.None);
            Assert.AreEqual("ok", reply.Status);
            read.Append(reply.Text!.Text);
        }
        while (reply.Text.More);

        Assert.AreEqual(markdown, read.ToString());
    }

    [TestMethod]
    public async Task OnlyAMessage_OfTheCurrentHost_FromAPositionInIt_IsRead()
    {
        var message = new AgentContentCompletedEvent(new("provider"), Session, DateTimeOffset.UnixEpoch, new("run"), AgentContentKind.User, "content", null, "short");
        var call = new AgentActivityEvent(new("provider"), Session, DateTimeOffset.UnixEpoch, new("run"), AgentActivityKind.ToolCall, AgentActivityPhase.Completed,
            "activity", null, "shell_command", null, JsonSerializer.SerializeToElement(new { command = "dir" }));
        var service = new ToolCallsService((_, offset, _) => Task.FromResult<AgentEvent?>(offset switch { 1 => message, 2 => call, _ => null }), null, Epoch);

        Assert.AreEqual("short", (await service.ReadMessageAsync(new(Epoch, Session, "1", 0), CancellationToken.None)).Text!.Text);
        Assert.AreEqual("missing_record", (await service.ReadMessageAsync(new(Epoch, Session, "2", 0), CancellationToken.None)).Status, "a tool call is read by its window");
        Assert.AreEqual("missing_record", (await service.ReadMessageAsync(new(Epoch, Session, "3", 0), CancellationToken.None)).Status);
        Assert.AreEqual("invalid", (await service.ReadMessageAsync(new(Epoch, Session, "1", 6), CancellationToken.None)).Status);
        Assert.AreEqual("invalid", (await service.ReadMessageAsync(new(Epoch, Session, "-1", 0), CancellationToken.None)).Status);
        Assert.AreEqual("stale_epoch", (await service.ReadMessageAsync(new("0199a000-0000-7000-8000-000000000002", Session, "1", 0), CancellationToken.None)).Status);
        Assert.AreEqual("unavailable", (await new ToolCallsService().ReadMessageAsync(new(Epoch, Session, "1", 0), CancellationToken.None)).Status);
    }

    // A journal that was written to after a record a power loss cut holds a line with the cut record and a whole
    // message. The read that meets the line gives the message a line of its own: its window reads it by the offset of
    // its row. The start of that line then names no record: a window that asks for it is told so, as for any row whose
    // record is gone, and is never given an empty text as a message.
    [TestMethod]
    public async Task AMessageWrittenAfterACutRecord_IsReadByTheOffsetOfItsRow_AndTheStartOfItsLineIsNoRecord()
    {
        const string id = "0199a000-0000-7000-8000-000000000041";
        var start = DateTimeOffset.Parse("2026-04-06T10:00:00+00:00", System.Globalization.CultureInfo.InvariantCulture);
        var provider = ModelProviderIds.OpenAIResponses;
        var root = Directory.CreateTempSubdirectory("codealta-joined-").FullName;
        try
        {
            var layout = new AgentRuntimePathLayout(root);
            var store = new FileSystemAgentSessionStore(layout);
            await store.UpsertSessionAsync(new AgentSessionSummary
            {
                SessionId = id, ProviderId = provider, ProtocolFamily = "openai", ProviderKey = "openai", ModelId = "gpt-5.4",
                WorkingDirectory = "/repo/sample", Title = "Sample session", CreatedAt = start, UpdatedAt = start,
            });
            await store.UpsertStateAsync(new AgentSessionState { SessionId = id, ProtocolFamily = "openai", ProviderKey = "openai", UpdatedAt = start });
            await store.AppendEventsAsync("openai", "openai", id,
            [
                new AgentContentCompletedEvent(provider, id, start, new("run-1"), AgentContentKind.Assistant, "content-1", null, "Before the cut"),
                new AgentContentCompletedEvent(provider, id, start, new("run-2"), AgentContentKind.User, "content-2", null, "The prompt after the cut"),
                new AgentContentCompletedEvent(provider, id, start, new("run-2"), AgentContentKind.Assistant, "content-3", null, "Its answer"),
            ]);

            // As an earlier version left it: the record cut by the power loss, then the prompt on the same line.
            var path = layout.GetSessionFilePath(id, start);
            var bytes = await File.ReadAllBytesAsync(path);
            var lineStart = bytes.AsSpan().IndexOf("{\"$type\":\"contentCompleted\",\"kind\":\"User\""u8);
            Assert.IsGreaterThan(0, lineStart);
            byte[] cut = [.. "{\"$type\":\"contentCompleted\",\"kind\":\"Assistant\",\"contentId\":\"cut\",\"content\":\"caf"u8, .. new byte[200]];
            await File.WriteAllBytesAsync(path, [.. bytes[..lineStart], .. cut, .. bytes[lineStart..]]);

            // Another start of the application: nothing is remembered of the journal.
            store = new FileSystemAgentSessionStore(layout);
            var service = new ToolCallsService(store.ReadHistoryRecordAsync, null, Epoch);
            static string Number(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

            var old = await service.ReadMessageAsync(new(Epoch, id, Number(lineStart), 0), CancellationToken.None);
            Assert.AreEqual(("missing_record", null), (old.Status, old.Text));

            var page = await store.ReadTimelinePageAsync(id, null, CancellationToken.None);
            var rows = WorkspaceService.ProjectHistory(page).Entries;
            Assert.IsFalse(page.Entries.Any(entry => entry.Offset == lineStart), "No row names the start of the line.");
            var prompt = page.Entries.Single(static entry => entry.Event is AgentContentCompletedEvent { ContentId: "content-2" });
            Assert.AreEqual(lineStart + cut.Length, prompt.Offset);
            Assert.IsTrue(rows.All(static row => row.Text is not { Length: 0 }), "No row shows an empty text.");
            foreach (var entry in page.Entries)
            {
                var read = await service.ReadMessageAsync(new(Epoch, id, Number(entry.Offset), 0), CancellationToken.None);
                Assert.AreEqual(("ok", ((AgentContentCompletedEvent)entry.Event).Content), (read.Status, read.Text!.Text));
            }

            old = await service.ReadMessageAsync(new(Epoch, id, Number(lineStart), 0), CancellationToken.None);
            Assert.AreEqual(("missing_record", null), (old.Status, old.Text));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
