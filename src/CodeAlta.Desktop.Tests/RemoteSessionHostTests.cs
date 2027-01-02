using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Fleet;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.SessionHosts;
using CodeAlta.Fleet.Client;
using CodeAlta.Fleet.Identity;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Orchestration.Jobs;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// The host of a paired machine against a real node in this process (a <see cref="CodeAlta.Orchestration.Hosting.CodeAltaHost"/>
/// served by <see cref="FleetNodeService"/> on loopback), through the whole channel stack.
/// </summary>
[TestClass]
public sealed class RemoteSessionHostTests
{
    private static readonly TimeSpan Patience = TestTime.Seconds(30);

    private static readonly RemoteSessionHostOptions Quick = new()
    {
        MinimumBackoff = TimeSpan.FromMilliseconds(50), MaximumBackoff = TimeSpan.FromMilliseconds(200), ListInterval = TimeSpan.FromMilliseconds(200),
        JobOutputInterval = TimeSpan.FromMilliseconds(50),
    };

    public TestContext TestContext { get; set; } = null!;

    // The answer a node takes carries no words of the user: a denial given with some is not sent without them, where
    // they would be lost. The window sends them as a prompt instead, as the requests of a node say.
    [TestMethod]
    public async Task RemoteHost_SendsNoDenialWhoseWordsItCannotCarry()
    {
        var machine = new PairedMachine("node", "device-node", default, [], DateTimeOffset.UnixEpoch, ["view"]);
        await using var host = new RemoteSessionHost(machine, static _ => throw new AssertFailedException("Nothing is sent to the node."));
        var handle = new SessionOwnedPermissionHandle(Guid.NewGuid(), Guid.NewGuid(), 1, new SessionPermissionHandle("session", null, "interaction", Guid.NewGuid()));

        Assert.IsFalse(await host.ResolvePermissionAsync(handle, AgentPermissionDecisionKind.Deny, "Use the dry run instead.", TestContext.CancellationToken));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RemoteHost_DisposalCancelsWaitsAndEndsDisplays_AlsoWhenTheyStartAfterDisposal(bool startBeforeDisposal)
    {
        var token = TestContext.CancellationToken;
        var machine = new PairedMachine("node", "device-node", default, [], DateTimeOffset.UnixEpoch, ["view"]);
        var host = new RemoteSessionHost(machine, static _ => throw new AssertFailedException("A disposed host must not connect."));
        await using var display = host.ObserveDisplayAsync("session", token).GetAsyncEnumerator(token);
        // Calling either side before disposal starts a pending wait; after disposal reproduces a watcher resumed late.
        var online = startBeforeDisposal ? host.WaitOnlineAsync(token) : null;
        var more = startBeforeDisposal ? display.MoveNextAsync().AsTask() : null;

        await host.DisposeAsync();
        online ??= host.WaitOnlineAsync(token);
        more ??= display.MoveNextAsync().AsTask();

        await Assert.ThrowsAsync<OperationCanceledException>(() => online.WithinAsync(Patience, token));
        Assert.IsFalse(await more.WithinAsync(Patience, token), "A disposed host ends its display without throwing.");
    }

    [TestMethod]
    public void RemoteAttachments_RejectMalformedOrCutLists()
    {
        const string file = """
            {"type":"alta.session.attachments.entry","sessionId":"s","kind":"file","offset":"1","index":0,"title":"file","mediaType":null,"fromUser":true,"timestamp":"2026-12-14T00:00:00Z","id":"file"}
            """;
        const string summary = """{"type":"alta.session.attachments.summary","count":1,"truncated":false}""";
        static SessionAttachmentList Parse(string text) => RemoteSessionHost.ParseAttachments(text, "s", default);
        var transcript = file + "\n" + summary;
        Assert.AreEqual("application/octet-stream", Parse(transcript).Attachments.Single().MediaType);
        Assert.IsTrue(Parse(transcript.Replace("\"truncated\":false", "\"truncated\":true", StringComparison.Ordinal)).Truncated);
        // A machine of an older version lists images only, without their kind.
        var unkinded = Parse(transcript.Replace("\"kind\":\"file\",", "", StringComparison.Ordinal)).Attachments.Single();
        Assert.AreEqual(SessionAttachmentKind.Image, unkinded.Kind);
        Assert.AreEqual("image/*", unkinded.MediaType);
        foreach (var bad in new[] { file, summary, file + "\n" + transcript, transcript.Replace("\"file\"", "\"other\"", StringComparison.Ordinal),
            transcript.Replace("\"s\"", "\"another\"", StringComparison.Ordinal), transcript.Replace("\"1\"", "null", StringComparison.Ordinal),
            transcript.Replace("\"index\":0", "\"index\":-1", StringComparison.Ordinal) })
        {
            Assert.AreEqual("read_failed", Assert.ThrowsExactly<AgentSessionHistoryException>(() => Parse(bad)).Code);
        }
    }

    [TestMethod]
    public async Task RemoteHost_ReadsTheImagesOfAToolResult_FromTheFilesOfTheMachine()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartWithReadsAsync(token);
        var machine = await fixture.PairViewerAsync(token);
        await using var host = new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, cancellation), Quick,
            localDeviceId: fixture.ViewerIdentity.DeviceId);
        var registry = new SessionHostRegistry(new SessionHostRegistryTests.RecordingSessionHost(null));
        registry.TakeMembership().Add(host);
        host.Start();
        await WaitForAsync(() => host.State == RemoteMachineState.Online, "the machine to be online", token);
        fixture.Provider.Turns.Enqueue((_, _) => Task.FromResult(ScriptedFleetProvider.Answer("Done.")));
        var created = await host.CreateRemoteSessionAsync(new FleetCreateSessionParams(Prompt: "Create the journal", Selection: new FleetModelSelection("scripted", ScriptedFleetProvider.Model)),
            "images-1", token);
        Assert.IsTrue(await host.WaitListedAsync(created.SessionId, Patience, token));

        // The machine saved the picture in the folder of the session; the record names it by a path of that machine, which is not one of this computer.
        var store = fixture.Host.SessionViewCatalog.JournalStore.CreateSessionStore();
        string? folder = null;
        await WaitForAsync(async () => (folder = await store.GetAttachmentDirectoryAsync(created.SessionId, token)) is not null, "the folder of the session", token);
        Directory.CreateDirectory(folder!);
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5c8AAAAASUVORK5CYII=");
        await File.WriteAllBytesAsync(Path.Combine(folder!, "shot.png"), png, token);
        var details = System.Text.Json.JsonDocument.Parse("""
            {"toolCallId":"call-1","toolName":"view_image","result":{"success":true,"items":[
            {"$type":"localImage","path":"/Users/someone/.alta/sessions/shot.png","mediaType":"image/png","displayName":"shot.png"}]}}
            """).RootElement.Clone();
        var output = new AgentContentCompletedEvent(new("scripted"), created.SessionId, DateTimeOffset.UnixEpoch, new AgentRunId("run"), AgentContentKind.ToolOutput,
            "tool-output:" + Guid.NewGuid().ToString("N"), "call-1", "Viewed image shot.png.", details);
        await store.AppendEventsAsync("test", "scripted", created.SessionId, [output], token);
        OwnedTimelineTail tail = null!;
        await WaitForAsync(async () =>
        {
            // A live row can name a new offset before this desktop has read the corresponding page.
            tail = await fixture.Host.WorkspaceReads.ReadTimelineTailAsync(created.SessionId, null, token);
            return tail.Page!.Entries.Any(entry => entry.Event is AgentContentCompletedEvent content && content.ContentId == output.ContentId);
        }, "the tool result in the timeline", token);
        var offset = tail.Page!.Entries.Single(entry => entry.Event is AgentContentCompletedEvent content && content.ContentId == output.ContentId).Offset;

        var read = await host.ReadPromptImageAsync(created.SessionId, offset, 0, token);
        Assert.AreEqual(PromptImageReadStatus.Ok, read.Status);
        Assert.AreEqual("image/png", read.MediaType);
        CollectionAssert.AreEqual(png, read.Bytes);
        Assert.AreEqual(PromptImageReadStatus.MissingImage, (await host.ReadPromptImageAsync(created.SessionId, offset, 1, token)).Status);

        // The page asks the service, which gives the read to the host of the session: this computer has no such file.
        const string epoch = "epoch";
        var served = await new PromptImagesService(registry, epoch).ReadAsync(new PromptImageRequest(epoch, created.SessionId, offset.ToString(System.Globalization.CultureInfo.InvariantCulture), 0), token);
        Assert.AreEqual("ok", served.Status);
        CollectionAssert.AreEqual(png, Convert.FromBase64String(served.Base64!));

        // The machine lists the images of the session from its journal, with the name of the file and never its path.
        var listed = (await host.ReadSessionAttachmentsAsync(created.SessionId, token)).Attachments.Single();
        Assert.AreEqual(new SessionAttachmentEntry(offset, 0, SessionAttachmentKind.Image, "shot.png", "image/png", false, "view_image", DateTimeOffset.UnixEpoch, "shot.png"), listed);
        var service = new PromptImagesService(registry, epoch);
        var list = await service.ListAsync(new PromptAttachmentListRequest(epoch, created.SessionId), token);
        Assert.AreEqual("ok", list.Status);
        Assert.IsFalse(list.CanReveal, "A remote session never offers local file reveal.");
        Assert.AreEqual(offset.ToString(System.Globalization.CultureInfo.InvariantCulture), list.Attachments!.Single().Offset);
        // A file of a session of another machine is not on this computer.
        Assert.AreEqual(PromptImageReadStatus.Remote, (await host.LocateAttachedFileAsync(created.SessionId, offset, 0, token)).Status);
        Assert.AreEqual("remote", (await service.RevealFileAsync(new PromptFileRevealRequest(epoch, created.SessionId, list.Attachments!.Single().Offset, 0), token)).Status);

        File.Delete(Path.Combine(folder!, "shot.png"));
        Assert.AreEqual(PromptImageReadStatus.MissingFile, (await host.ReadPromptImageAsync(created.SessionId, offset, 0, token)).Status);
    }

    [TestMethod]
    public async Task RemoteHost_ListsReadsAndDrivesTheSessionsOfTheNode()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        var machine = await fixture.PairViewerAsync(token);
        await using var host = new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, cancellation), Quick,
            localDeviceId: fixture.ViewerIdentity.DeviceId);
        var registry = new SessionHostRegistry(new SessionHostRegistryTests.RecordingSessionHost(null));
        registry.TakeMembership().Add(host);
        host.Start();
        await WaitForAsync(() => host.State == RemoteMachineState.Online, "the machine to be online", token);
        Assert.AreEqual("test-node", host.Listing.Info?.Name);

        var created = await host.CreateRemoteSessionAsync(new FleetCreateSessionParams(Title: "Remote session"), "create-1", token);
        Assert.IsTrue(await host.WaitListedAsync(created.SessionId, Patience, token), "The new session is listed once the list is read again.");
        Assert.AreSame(host, registry.Resolve(created.SessionId), "The registry gives a session to the machine that lists it.");
        Assert.AreSame(registry.Local, registry.Resolve(Guid.NewGuid().ToString()), "A session no machine lists is one of this process.");
        // Its composer names the provider as the machine does: a provider of the same key here may be another one.
        var choices = host.SelectionChoices(created.SessionId)!;
        Assert.AreEqual(("scripted", "Scripted"), (choices.Current.ProviderKey, choices.HostProviderName));
        Assert.IsTrue(choices.RemoteAttachments);

        // The display of the node, watched before the send, shows the answer of the turn.
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(token);
        watching.CancelAfter(Patience);
        var answered = Task.Run(async () =>
        {
            await foreach (var replacement in host.ObserveDisplayAsync(created.SessionId, watching.Token))
                if (replacement.Snapshot.Sessions.SelectMany(static session => session.Text)
                    .Any(static text => text.Kind == AgentContentKind.Assistant && text.IsComplete && text.Text.Contains("Hello from the node.", StringComparison.Ordinal)))
                    return true;
            return false;
        }, token);
        var gate = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        fixture.Provider.Turns.Enqueue(ScriptedFleetProvider.WaitThenReply(gate.Task, "Hello from the node.", started));
        await Task.Delay(300, token);

        var request = new OwnedTextSendRequest("send-1", created.SessionId, "Hello node")
        {
            Images = [new OwnedPromptImage("note.txt", "text/plain", "cmVtb3RlIGZpbGU=")],
        };
        var admission = host.AdmitSend(request, token);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Accepted, admission.Kind);
        Assert.IsTrue(host.Admitted(admission.Receipt!.OperationId), "An abort of the send finds its host.");
        Assert.AreSame(host, registry.ResolveOperation(admission.Receipt.OperationId));
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Replay, host.AdmitSend(request, token).Kind,
            "A retry of the same key is the same receipt.");
        var result = await admission.Receipt.Completion.WithinAsync(Patience, token);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, result.Outcome, result.Code);

        await started.Task.WithinAsync(Patience, token);
        var state = await host.ReadRuntimeStateAsync(created.SessionId, token);
        Assert.IsNotNull(state.Entry?.ActiveRunId, "The runtime state names the run at work, which steer and stop are bound to.");
        gate.SetResult();
        Assert.IsTrue(await answered.WithinAsync(Patience, token), "The live display shows the answer.");

        // The timeline: the journal's own events, with the ends of their records and the revision, as the page reads them here.
        OwnedTimelineTail tail = null!;
        await WaitForAsync(async () =>
        {
            tail = await host.ReadTimelineTailAsync(created.SessionId, null, token);
            return tail.Page!.Entries.Any(static entry => entry.Event is AgentContentCompletedEvent { Kind: AgentContentKind.Assistant } content
                && content.Content == "Hello from the node.");
        }, "the answer in the timeline", token);
        Assert.IsNotNull(tail.Page!.Revision);
        Assert.IsTrue(tail.Page.Entries.All(static entry => entry.SourceEnd > entry.Offset), "Each record has its end.");
        Assert.IsTrue(tail.Page.Entries.Any(static entry => entry.Event is AgentContentCompletedEvent { Kind: AgentContentKind.User } content
            && content.Content.Contains("Hello node", StringComparison.Ordinal)), "The prompt sent from here is in the journal of the node.");
        var prompt = tail.Page.Entries.Select(static entry => entry.Event).OfType<AgentContentCompletedEvent>().First(static content => content.Kind == AgentContentKind.User);
        Assert.AreEqual("note.txt", PromptImageHistory.ReadFiles(prompt.Details).Single().Title);
        StringAssert.Contains(fixture.Provider.Prompts.First(), "remote file");
        Assert.AreEqual("send-1", PromptImageHistory.ReadClientRequestId(prompt.Details), "The page finds its prompt by the key it gave it.");
        if (tail.Stamp is { } stamp)
        {
            // The node may still write the end of the turn after its answer: a read with the stamp of the last read brings
            // the records written since, until the journal stays as it is and the read with its stamp reads nothing.
            var deadline = DateTime.UtcNow + Patience;
            OwnedTimelineTail again;
            while (!(again = await host.ReadTimelineTailAsync(created.SessionId, stamp, token)).Unchanged && DateTime.UtcNow < deadline)
            {
                Assert.IsNotNull(again.Page, "A journal that changed is read again.");
                Assert.IsNotNull(again.Stamp);
                stamp = again.Stamp;
                await Task.Delay(50, token);
            }

            Assert.IsTrue(again.Unchanged, "An unchanged journal is not read again.");
        }
        var forward = await host.ReadHistoryPageAsync(created.SessionId, null, token);
        Assert.IsTrue(forward.Entries.Count > 0);
        var record = await host.ReadHistoryRecordAsync(created.SessionId, tail.Page.Entries[^1].Offset, token);
        Assert.AreEqual(tail.Page.Entries[^1].Event.GetType(), record?.GetType(), "One record is read by its offset.");
        // Message Copy uses this same RPC on local and remote sessions; it reads the node, not a local journal path.
        var answer = tail.Page.Entries.First(entry => entry.Event is AgentContentCompletedEvent { Kind: AgentContentKind.Assistant });
        var messageService = new ToolCallsService(registry, "copy-epoch");
        var copied = await messageService.ReadMessageAsync(new("copy-epoch", created.SessionId,
            answer.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture), 0), token);
        Assert.AreEqual("ok", copied.Status);
        Assert.AreEqual(((AgentContentCompletedEvent)answer.Event).Content, copied.Text!.Text);
        Assert.IsFalse(copied.Text.More);

        Assert.AreEqual(0, (await host.ListPermissionsAsync(created.SessionId, token)).Entries.Count);
        _ = host.ListAsks(created.SessionId);
        Assert.IsNull(host.ListAsks(created.SessionId).Head);

        // The list of the page: the session under a project that stands for its machine, which it names.
        var merged = WorkspaceService.WithRemoteSessions(new WorkspaceSnapshot(true, [], [], false, false, false), [host]);
        var row = merged.Sessions.Single(session => session.Id == created.SessionId);
        Assert.AreEqual(machine.DeviceId, row.MachineId);
        Assert.AreEqual("test-node", row.MachineName);
        Assert.AreEqual("Scripted", row.MachineProviderName, "Its row names the provider as the machine does.");
        Assert.AreEqual(WorkspaceService.MachineScopePrefix + machine.DeviceId, row.ProjectId);
        Assert.AreEqual(machine.DeviceId, merged.Projects.Single(project => project.Id == row.ProjectId).MachineId);

        // A session this process lists keeps its row, unless it gave the session to the machine that lists it (a move).
        var copy = new WorkspaceSession(created.SessionId, "Moved", "/here", "scripted", DateTimeOffset.UtcNow, "Moved", false, null, "project", "here", null,
            DateTimeOffset.UtcNow);
        var local = new WorkspaceSnapshot(true, [], [copy], false, false, false);
        Assert.IsNull(WorkspaceService.WithRemoteSessions(local, [host], static _ => null, _ => false).Sessions.Single(session => session.Id == created.SessionId).MachineId);
        Assert.AreEqual(machine.DeviceId, WorkspaceService.WithRemoteSessions(local, [host], static _ => null, _ => true).Sessions.Single(session => session.Id == created.SessionId).MachineId,
            "The read-only copy of a moved session gives its row to the live one.");
    }

    [TestMethod]
    public async Task RemoteHost_ReadsLongMessagesWhole_WithoutLegacyPageLimit()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        var machine = await fixture.PairViewerAsync(token);
        await using var host = new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, cancellation), Quick,
            localDeviceId: fixture.ViewerIdentity.DeviceId);
        var registry = new SessionHostRegistry(new SessionHostRegistryTests.RecordingSessionHost(null));
        registry.TakeMembership().Add(host);
        host.Start();
        await WaitForAsync(() => host.State == RemoteMachineState.Online, "the machine to be online", token);
        var created = await host.CreateRemoteSessionAsync(new FleetCreateSessionParams(Title: "Long message",
            Selection: new FleetModelSelection("scripted", ScriptedFleetProvider.Model)), "copy-large", token);
        Assert.IsTrue(await host.WaitListedAsync(created.SessionId, Patience, token));
        var text = new string('x', ToolCallsService.ChunkCharacters + 1000) + "\nHidden end 😀";
        fixture.Provider.Turns.Enqueue((_, _) => Task.FromResult(ScriptedFleetProvider.Answer(text)));
        var receipt = fixture.Host.Commands.AdmitSend(new("send-large", created.SessionId, "Give me the long answer.")).Receipt;
        Assert.IsNotNull(receipt);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await receipt.Completion.WithinAsync(Patience, token)).Outcome);
        await fixture.Host.RuntimeService.WhenSettledAsync(created.SessionId, token).WithinAsync(Patience, token);

        // The answer fills a page by itself. The end of the turn can put it before the latest page.
        var page = await host.ReadTimelinePageAsync(created.SessionId, null, token);
        AgentSessionHistoryEntry? entry;
        while ((entry = page.Entries.SingleOrDefault(static row => row.Event is AgentContentCompletedEvent { Kind: AgentContentKind.Assistant })) is null)
        {
            Assert.IsNotNull(page.Next, "The remote timeline contains the long answer.");
            page = await host.ReadTimelinePageAsync(created.SessionId, page.Next, token);
        }
        Assert.IsTrue(WorkspaceService.ProjectHistory(new([entry], null, false)).Entries.Single().TextTruncated);
        var service = new ToolCallsService(registry, "copy-epoch");
        var copied = new System.Text.StringBuilder();
        var parts = 0;
        MessageTextResponse reply;
        do
        {
            reply = await service.ReadMessageAsync(new("copy-epoch", created.SessionId,
                entry.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture), copied.Length), token);
            Assert.AreEqual("ok", reply.Status);
            Assert.IsTrue(++parts <= 2, "the complete message fits in two nonempty parts");
            Assert.IsFalse(string.IsNullOrEmpty(reply.Text?.Text));
            copied.Append(reply.Text!.Text);
        } while (reply.Text.More);
        Assert.AreEqual(text, copied.ToString(), "the whole remote record, beyond the legacy 128 KiB limit and one RPC chunk");
    }

    [TestMethod]
    public async Task APairedMachineWithNoSession_HasItsRow_WithItsState()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        var machine = await fixture.PairViewerAsync(token);
        await using var host = new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, cancellation), Quick,
            localDeviceId: fixture.ViewerIdentity.DeviceId);
        var empty = new WorkspaceSnapshot(true, [], [], false, false, false);
        Assert.AreSame(empty, WorkspaceService.WithRemoteSessions(empty, []), "Without a paired machine, the list is the one of this process.");

        // Before it answered, and once it answered with no session: the row of the machine is there, so is its +.
        var before = WorkspaceService.WithRemoteSessions(empty, [host]).Projects.Single();
        Assert.AreEqual(WorkspaceService.MachineScopePrefix + machine.DeviceId, before.Id);
        Assert.AreEqual(machine.DeviceId, before.MachineId);
        Assert.AreEqual("connecting", before.MachineState);
        host.Start();
        await WaitForAsync(() => host.State == RemoteMachineState.Online && host.Listing.Info is not null, "the machine to be online", token);
        var merged = WorkspaceService.WithRemoteSessions(empty, [host]);
        Assert.AreEqual(0, merged.Sessions.Length);
        var row = merged.Projects.Single();
        Assert.AreEqual("test-node", row.Name);
        Assert.AreEqual("online", row.MachineState);
    }

    [TestMethod]
    public async Task RemoteHost_GoesOffline_AndConnectsAgain_WhenTheChannelDrops()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        var machine = await fixture.PairViewerAsync(token);
        var clients = new List<FleetNodeClient>();
        var states = new List<RemoteMachineState>();
        await using var host = new RemoteSessionHost(machine, async cancellation =>
        {
            var client = await FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, cancellation);
            lock (clients) clients.Add(client);
            return client;
        }, Quick);
        host.Changed += changed => { lock (states) states.Add(changed.State); };
        host.Start();
        await WaitForAsync(() => host.State == RemoteMachineState.Online, "the machine to be online", token);

        FleetNodeClient first;
        lock (clients) first = clients[0];
        await first.CloseAsync(token);
        await WaitForAsync(() => { lock (clients) return clients.Count >= 2 && host.State == RemoteMachineState.Online; }, "the machine to be online again", token);
        lock (states) CollectionAssert.IsSubsetOf(new[] { RemoteMachineState.Offline, RemoteMachineState.Connecting, RemoteMachineState.Online }, states.ToArray());
        Assert.IsNotNull(host.LastSeen);
    }

    [TestMethod]
    public async Task RemoteHost_ConnectsAgain_WhenTheMachineClosesTheWebSocketDuringTheHandshake()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        var machine = await fixture.PairViewerAsync(token);
        var attempts = 0;
        // A machine that stops listening while it is reached: the handshake meets a WebSocket closed without its close handshake.
        await using var host = new RemoteSessionHost(machine, cancellation => Interlocked.Increment(ref attempts) == 1
            ? throw new System.Net.WebSockets.WebSocketException(System.Net.WebSockets.WebSocketError.ConnectionClosedPrematurely)
            : FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, cancellation), Quick);
        host.Start();

        await WaitForAsync(() => host.State == RemoteMachineState.Online, "the machine to be online after the failed handshake", token);
        Assert.IsTrue(Volatile.Read(ref attempts) >= 2, "the host tried again");
    }

    [TestMethod]
    public async Task RemoteHost_AdmitsNothing_AndReadsNothing_WhileTheMachineIsOffline()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        var machine = await fixture.PairViewerAsync(token);
        // A machine whose addresses no longer answer.
        var gone = machine with { Addresses = ["127.0.0.1:1"] };
        await using var host = new RemoteSessionHost(gone, cancellation => FleetNodeClient.ConnectAsync(gone, fixture.ViewerIdentity, cancellation), Quick);
        host.Start();
        await WaitForAsync(() => host.State == RemoteMachineState.Offline && host.Problem is not null, "the machine to be offline", token);

        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Closed, host.AdmitSend(new OwnedTextSendRequest("send-1", "some-session", "Hello"), token).Kind);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => host.ReadTimelineTailAsync("some-session", null, token));
        Assert.AreEqual("metadata_unavailable", (await host.ObserveRuntimeStateAsync("some-session", DateTimeOffset.UtcNow, "global", null, null, token)).Status);
    }

    [TestMethod]
    public async Task RemoteHost_IsUnauthorized_OnceTheNodeRevokesTheDevice()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        var machine = await fixture.PairViewerAsync(token);
        await using var host = new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, cancellation), Quick);
        host.Start();
        await WaitForAsync(() => host.State == RemoteMachineState.Online, "the machine to be online", token);

        Assert.IsTrue(await fixture.Service.RevokeAsync(fixture.ViewerIdentity.DeviceId));
        await WaitForAsync(() => host.State == RemoteMachineState.Unauthorized, "the machine to refuse this device", token);
    }

    [TestMethod]
    public async Task DesktopFleet_APairingLinkOfAMachineReachedThroughItsServerOnly_IsNotPairedAlready()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        var registry = new SessionHostRegistry(new SessionHostRegistryTests.RecordingSessionHost(null));
        var fleetRoot = Path.Combine(fixture.ViewerFleetRoot, "..", "desktop-fleet");
        await using var fleet = new DesktopFleet(fleetRoot, registry.TakeMembership(), "desktop",
            static (machine, identity) => new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, identity, cancellation), Quick));
        await fleet.SyncOrganizationMachinesAsync([(fixture.NodeIdentity.DeviceId, "test-node")], token);
        Assert.IsNotNull(fleet.Find(fixture.NodeIdentity.DeviceId), "The server lists the machine: this computer reaches it through its relay.");

        Assert.IsTrue(fleet.TryPreview(fixture.CreatePairingLink(), out var preview, out _));
        Assert.IsFalse(preview.AlreadyPaired, "A machine reached through its server only is not paired: pairing does not replace a pairing.");
    }

    [TestMethod]
    public async Task DesktopFleet_GivesTheSpacesItsMachinesPublish_ForTheirKeys()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        // The machine publishes its Default to a server; this computer links no space of its own.
        await fixture.Host.SpaceCatalog.UpdateSettingsAsync(SpaceDescriptor.DefaultId, settings => settings with { Fleet = new SpaceFleet("https://fleet.example") }, token);
        var registry = new SessionHostRegistry(new SessionHostRegistryTests.RecordingSessionHost(null));
        var fleetRoot = Path.Combine(fixture.ViewerFleetRoot, "..", "desktop-fleet");
        await using var fleet = new DesktopFleet(fleetRoot, registry.TakeMembership(), "desktop",
            static (machine, identity) => new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, identity, cancellation), Quick));
        Assert.AreEqual(0, fleet.PublishedSpaces().Count);
        await fleet.PairAsync(fixture.CreatePairingLink(), token);

        await WaitForAsync(() => fleet.PublishedSpaces().Contains(SpaceDescriptor.DefaultId), "the space the machine publishes", token);
    }

    [TestMethod]
    public async Task DesktopFleet_PairsFromALink_AddsTheHost_AndForgetsTheMachine()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        var registry = new SessionHostRegistry(new SessionHostRegistryTests.RecordingSessionHost(null));
        var fleetRoot = Path.Combine(fixture.ViewerFleetRoot, "..", "desktop-fleet");
        await using var fleet = new DesktopFleet(fleetRoot, registry.TakeMembership(), "desktop",
            static (machine, identity) => new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, identity, cancellation), Quick));
        await fleet.StartAsync(token);
        Assert.AreEqual(0, fleet.Hosts.Count);
        Assert.IsFalse(File.Exists(Path.Combine(fleetRoot, "device-key.json")), "No key is made before a pairing.");

        var link = fixture.CreatePairingLink();
        Assert.IsTrue(fleet.TryPreview(link, out var preview, out _));
        Assert.AreEqual("test-node", preview.Name);
        Assert.AreEqual(fixture.NodeIdentity.Fingerprint.ToShortWords(), preview.Words, "The words are the ones of the key of the node.");
        Assert.AreEqual(6, preview.Words.Split(' ').Length);
        Assert.IsFalse(fleet.TryPreview("codealta-pair://nonsense", out _, out _));

        var machine = await fleet.PairAsync(link, token);
        Assert.AreEqual(fixture.NodeIdentity.DeviceId, machine.DeviceId);
        var host = fleet.Find(machine.DeviceId);
        Assert.IsNotNull(host);
        CollectionAssert.Contains(registry.Remotes.ToArray(), host);
        await WaitForAsync(() => host.State == RemoteMachineState.Online, "the paired machine to be online", token);
        Assert.AreEqual("online", MachinesService.View(host).State);

        // Another instance of the profile reads the same machines at its start.
        var again = new SessionHostRegistry(new SessionHostRegistryTests.RecordingSessionHost(null));
        await using (var restarted = new DesktopFleet(fleetRoot, again.TakeMembership(), "desktop"))
        {
            await restarted.StartAsync(token);
            Assert.AreEqual(machine.DeviceId, restarted.Hosts.Single().MachineId);
        }

        Assert.IsTrue(await fleet.ForgetAsync(machine.DeviceId, token));
        Assert.AreEqual(0, fleet.Hosts.Count);
        Assert.AreEqual(0, registry.Remotes.Count);
        Assert.AreEqual(0, new PairedMachineStore(fleetRoot).List().Count);
        Assert.ThrowsExactly<InvalidOperationException>(() => registry.TakeMembership(), "The membership has one owner.");
    }

    [TestMethod]
    public async Task RuntimeState_ShowsTheSuggestionOfTheMachine_WithAndWithoutEntry_WhileThisComputerShowsThem()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token, null, null, null, false, null, null, showsPromptSuggestions: true);
        var machine = await fixture.PairViewerAsync(token);
        var shows = true;
        await using var host = new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, cancellation),
            Quick with { ShowsPromptSuggestions = () => Volatile.Read(ref shows) });
        host.Start();
        await WaitForAsync(() => host.State == RemoteMachineState.Online, "the machine to be online", token);
        var created = await host.CreateRemoteSessionAsync(new FleetCreateSessionParams(Title: "Suggesting session"), "create-suggesting", token);
        Assert.IsTrue(await host.WaitListedAsync(created.SessionId, Patience, token));
        fixture.Provider.Turns.Enqueue(static (_, _) => Task.FromResult(ScriptedFleetProvider.Answer(
            $"Done.\n{AgentNextPromptTag.Opening}run the tests{AgentNextPromptTag.Closing}")));
        var admission = host.AdmitSend(new OwnedTextSendRequest("send-suggesting", created.SessionId, "Do it"), token);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await admission.Receipt!.Completion.WithinAsync(Patience, token)).Outcome);

        // Attached on the machine: the entry says it, with the run whose answer made it.
        SessionRuntimeCurrentState state = null!;
        await WaitForAsync(async () => (state = await host.ReadRuntimeStateAsync(created.SessionId, token)).Entry?.PromptSuggestion is not null,
            "the suggestion of the entry", token);
        var run = state.Entry!.PromptSuggestionRunId;
        Assert.AreEqual("run the tests", state.Entry.PromptSuggestion);
        Assert.IsNotNull(run, "The suggestion names the run it answers.");
        Assert.IsNull(state.PromptSuggestion, "A session with an entry says it on its entry only.");

        // Detached there, as a session nobody shows is once idle: the state says what its journal keeps.
        Assert.IsTrue(await fixture.Host.RuntimeService.DetachRuntimeSessionAsync(created.SessionId).WithinAsync(Patience, token));
        state = await host.ReadRuntimeStateAsync(created.SessionId, token);
        Assert.IsNull(state.Entry);
        Assert.AreEqual(("run the tests", run), (state.PromptSuggestion, state.PromptSuggestionRunId));

        // The user of this computer turned suggestions off: none shows, whatever the machine says.
        Volatile.Write(ref shows, false);
        state = await host.ReadRuntimeStateAsync(created.SessionId, token);
        Assert.AreEqual((null, null), (state.PromptSuggestion, state.PromptSuggestionRunId));
    }

    [TestMethod]
    public async Task RuntimeState_ShowsNoSuggestion_WithoutTheOption()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token, null, null, null, false, null, null, showsPromptSuggestions: true);
        var machine = await fixture.PairViewerAsync(token);
        await using var host = new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, cancellation), Quick);
        host.Start();
        await WaitForAsync(() => host.State == RemoteMachineState.Online, "the machine to be online", token);
        var created = await host.CreateRemoteSessionAsync(new FleetCreateSessionParams(Title: "Suggesting session"), "create-plain", token);
        var store = fixture.Host.SessionViewCatalog.JournalStore.CreateSessionStore();
        var summary = await store.GetSessionSummaryAsync(created.SessionId, token);
        Assert.IsNotNull(summary);
        await store.UpsertSessionAsync(summary with { PromptSuggestion = "commit it", PromptSuggestionRunId = new AgentRunId("run-1") }, token);
        Assert.IsTrue(await fixture.Host.RuntimeService.DetachRuntimeSessionAsync(created.SessionId, token));
        Assert.AreEqual("commit it", (await fixture.Host.RuntimeService.GetShownStateAsync(created.SessionId, token)).PromptSuggestion,
            "The machine shows it.");

        var state = await host.ReadRuntimeStateAsync(created.SessionId, token);

        Assert.AreEqual((null, null), (state.PromptSuggestion, state.PromptSuggestionRunId), "A host made without the option shows none.");
    }

    [TestMethod]
    [DataRow("busy", true)]
    [DataRow("conflict", true)]
    [DataRow("expired", false)]
    [DataRow(FleetErrorCodes.TransportError, false)]
    [DataRow(FleetErrorCodes.ConnectionClosed, false)]
    [DataRow(RemoteSessionHost.MachineOfflineCode, false)]
    public void RemoteHost_OnlyAConfirmedSteerRefusalCanSkipWithdrawalOnTheNode(string code, bool refused)
    {
        Assert.AreEqual(refused, RemoteSessionHost.SteerAdmissionRefused(new OwnedSessionCommandResult(OwnedSessionCommandOutcome.Failed, null, code)));
    }

    [TestMethod]
    public async Task RemoteHost_TakesBackASteerTheRunOfTheNodeHolds_AndSaysWhenTheAgentHasIt()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartWithReadsAsync(token);
        var machine = await fixture.PairViewerAsync(token);
        await using var host = new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, cancellation), Quick,
            localDeviceId: fixture.ViewerIdentity.DeviceId);
        host.Start();
        await WaitForAsync(() => host.State == RemoteMachineState.Online, "the machine to be online", token);
        var created = await host.CreateRemoteSessionAsync(new FleetCreateSessionParams(Title: "Steered session"), "create-steered", token);
        Assert.IsTrue(await host.WaitListedAsync(created.SessionId, Patience, token));
        var gate = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        fixture.Provider.Turns.Enqueue(ScriptedFleetProvider.WaitThenReply(gate.Task, "Working.", started));
        var send = host.AdmitSend(new OwnedTextSendRequest("send-steered", created.SessionId, "Start working"), token);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await send.Receipt!.Completion.WithinAsync(Patience, token)).Outcome);
        await started.Task.WithinAsync(Patience, token);
        var state = await host.ReadRuntimeStateAsync(created.SessionId, token);
        OwnedTextSteerRequest Steer(string key, string text) => new(key, created.SessionId, state.RuntimeInstanceId, state.Entry!.AttachmentGeneration, state.Entry.ActiveRunId!, text);

        // Taken back at once: the steer still on its way to the node is waited for, so it does not reach the run afterwards.
        var withdrawn = host.AdmitSteer(Steer("steer-back", "Taken back steer"), token);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Accepted, withdrawn.Kind);
        Assert.AreEqual("withdrawn", await host.TryWithdrawSteerAsync(created.SessionId, "steer-back", token).WithinAsync(Patience, token));
        Assert.AreEqual("taken", await host.TryWithdrawSteerAsync(created.SessionId, "steer-back", token).WithinAsync(Patience, token), "It was taken back already.");
        var kept = host.AdmitSteer(Steer("steer-kept", "Kept steer"), token);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await kept.Receipt!.Completion.WithinAsync(Patience, token)).Outcome);
        // The remote receipt acknowledges admission, not delivery. Wait for the same operation on the node
        // before letting the model finish; otherwise the run can end while the steer is still on its way.
        var node = fixture.Host.Commands.AdmitSteer(Steer($"fleet:{fixture.ViewerIdentity.DeviceId}:steer-kept", "Kept steer"), token);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Replay, node.Kind);
        Assert.AreEqual(state.Entry!.ActiveRunId, (await node.Receipt!.Completion.WithinAsync(Patience, token)).RunId?.Value);

        // Two steers can be drained into the same model request; inspecting only its last user prompt misses the first.
        var nextRequest = new TaskCompletionSource<AgentTurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.Turns.Enqueue((request, _) =>
        {
            nextRequest.TrySetResult(request);
            return Task.FromResult(ScriptedFleetProvider.Answer("Done."));
        });
        gate.SetResult();
        var input = (await nextRequest.Task.WithinAsync(Patience, token)).Conversation.Where(message => message.Role == AgentConversationRole.User)
            .SelectMany(message => message.Parts.OfType<AgentMessagePart.Text>()).Select(part => part.Value).ToArray();
        CollectionAssert.Contains(input, "Kept steer");
        CollectionAssert.DoesNotContain(input, "Taken back steer", "The model never got what was taken back.");
        await WaitForAsync(async () => (await host.ReadRuntimeStateAsync(created.SessionId, token)).Entry?.ActiveRunId is null, "the run to end", token);
        Assert.AreEqual("taken", await host.TryWithdrawSteerAsync(created.SessionId, "steer-kept", token).WithinAsync(Patience, token), "The model has it.");
    }

    // A job is the host's: it goes on for a session whether or not the runtime holds an attachment of it, as it holds
    // none for a session that was detached once idle, or not opened since the application started.
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RemoteHost_ListsTheBackgroundJobOfASession_FollowsWhatItWrites_AndStopsIt(bool attached)
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartWithReadsAsync(token);
        var machine = await fixture.PairViewerAsync(token);
        await using var host = new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, cancellation), Quick,
            localDeviceId: fixture.ViewerIdentity.DeviceId);
        host.Start();
        await WaitForAsync(() => host.State == RemoteMachineState.Online, "the machine to be online", token);
        fixture.Provider.Turns.Enqueue((_, _) => Task.FromResult(ScriptedFleetProvider.Answer("Done.")));
        var created = await host.CreateRemoteSessionAsync(new FleetCreateSessionParams(Prompt: "Start", Selection: new FleetModelSelection("scripted", ScriptedFleetProvider.Model)),
            "jobs-1", token);
        Assert.IsTrue(await host.WaitListedAsync(created.SessionId, Patience, token));
        // The first turn ends before anything else: a session detached while its prompt is still sent would be attached again.
        await WaitForAsync(async () => (await host.ReadTimelineTailAsync(created.SessionId, null, token)).Page!.Entries
            .Any(static entry => entry.Event is AgentContentCompletedEvent { Kind: AgentContentKind.Assistant }), "the answer of the first turn", token);
        await WaitForAsync(async () => (await host.ReadRuntimeStateAsync(created.SessionId, token)).Entry is { ActiveRunId: null }, "the first turn to end", token);
        if (!attached) Assert.IsTrue(await fixture.Host.RuntimeService.DetachRuntimeSessionAsync(created.SessionId, token));
        var registry = new SessionHostRegistry(new SessionHostRegistryTests.RecordingSessionHost(null));
        registry.TakeMembership().Add(host);
        // What the two windows read: the one of the machine that runs the session, and the one that views it.
        var epoch = Guid.NewGuid().ToString("D");
        SessionRuntimeStateService[] windows = [new(fixture.Host.RuntimeService, epoch), new(registry, epoch)];
        async Task<SessionRuntimeBackgroundTaskResponse> ShownAsync(SessionRuntimeStateService window)
        {
            var read = await window.CurrentAsync(new(epoch, created.SessionId), token);
            Assert.AreEqual(("ok", attached), (read.Status, read.Entry is not null));
            var tasks = read.Entry?.BackgroundTasks ?? read.BackgroundTasks ?? [];
            Assert.HasCount(1, tasks);
            return tasks[0];
        }

        var command = new HeldCommand();
        var jobs = fixture.Host.RuntimeService.Jobs;
        var job = jobs.Start(new()
        {
            SessionId = created.SessionId, Command = "npm run build", Title = "Build", Folder = fixture.Root, Notification = SessionJobNotification.Never,
            Starter = (_, _, _, onOutput) => { command.Write = onOutput; return command; },
        }).Job!;
        command.Write!("first\n");

        foreach (var window in windows)
        {
            var task = await ShownAsync(window);
            Assert.AreEqual((job.Id, "command", "Build", true, "running"), (task.TaskId, task.Kind, task.Description, task.IsJob, task.State));
        }

        // A refresh of the marks of the rows reads the saved session instead.
        var listed = host.Listing.Sessions.Single(session => session.Id == created.SessionId);
        var observed = await fixture.Host.RuntimeService.ObserveOwnedStateAsync(created.SessionId, listed.CreatedAt, "global", null, null, token);
        Assert.AreEqual(("ok", job.Id), (observed.Status, (observed.State!.Entry?.BackgroundTasks ?? observed.State.BackgroundTasks).Single().TaskId));

        var details = await host.ReadJobAsync(created.SessionId, job.Id, token);
        Assert.AreEqual(("npm run build", fixture.Root), (details?.Command, details?.WorkingDirectory));
        Assert.IsNull(await host.ReadJobAsync("another-session", job.Id, token));

        await using var output = host.ObserveJobOutputAsync(created.SessionId, job.Id, token).GetAsyncEnumerator(token);
        Assert.IsTrue(await output.MoveNextAsync().AsTask().WithinAsync(Patience, token));
        Assert.AreEqual(("first", 0L, true), (output.Current.Text, output.Current.Start, output.Current.IsReset));
        command.Write("second\n");
        Assert.IsTrue(await output.MoveNextAsync().AsTask().WithinAsync(Patience, token));
        Assert.AreEqual(("\nsecond", 5L, false), (output.Current.Text, output.Current.Start, output.Current.IsReset));

        // Stopping needs drive, as the other commands of the session do.
        var paired = fixture.Service.TrustedDevices.List().Single(device => device.DeviceId == fixture.ViewerIdentity.DeviceId).Permissions;
        fixture.Service.TrustedDevices.SetPermissions(fixture.ViewerIdentity.DeviceId, DevicePermissions.View);
        Assert.AreEqual("unavailable", await host.StopBackgroundTaskAsync(created.SessionId, job.Id, token));
        Assert.AreEqual(SessionJobState.Running, jobs.Get(job.Id)!.State);
        fixture.Service.TrustedDevices.SetPermissions(fixture.ViewerIdentity.DeviceId, paired);
        Assert.AreEqual("ok", await host.StopBackgroundTaskAsync(created.SessionId, job.Id, token));

        while (!output.Current.IsComplete) Assert.IsTrue(await output.MoveNextAsync().AsTask().WithinAsync(Patience, token));
        foreach (var window in windows) Assert.AreEqual("stopped", (await ShownAsync(window)).State);
    }

    // A command that goes on until it is killed.
    private sealed class HeldCommand : IShellCommandProcess
    {
        private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Action<string>? Write { get; set; }

        public int? ProcessId => null;

        public Task<int> Completion => _exit.Task;

        public void Kill() => _exit.TrySetResult(1);

        public void Dispose() { }
    }

    [TestMethod]
    public void ToReplacement_KeepsTheTextsToolsAndLifecycleOfTheNode()
    {
        var display = new FleetSessionDisplay("w", "s", 7, 5, true, false, new FleetDisplayLifecycle("RunSubmitted", "run-1", null), 2, null, null,
            [new FleetDisplayText("run-1", "c1", "Assistant", "Hi", false, false) { ClientRequestId = "fleet:me:key-1" }, new FleetDisplayText("run-1", "c2", "NoSuchKind", "?", true, false),
                new FleetDisplayText("run-0", "c0", "Assistant", "An earlier run", true, false)],
            [new FleetDisplayTool("a1", "run-1", "Started", "shell")]);

        var first = RemoteSessionHost.ToReplacement(Guid.NewGuid(), display, initial: true, "fleet:me:");
        var next = RemoteSessionHost.ToReplacement(first.Snapshot.Epoch, display, initial: false);

        Assert.IsTrue(first.IsInitial);
        Assert.IsNull(first.PreviousRevision);
        Assert.IsFalse(first.HasGap);
        Assert.AreEqual(5, next.PreviousRevision);
        Assert.IsTrue(next.HasGap);
        var session = first.Snapshot.Sessions.Single();
        Assert.AreEqual(1, session.Text.Length, "A kind this version does not know, and the texts of earlier runs, are left out.");
        Assert.AreEqual(AgentContentKind.Assistant, session.Text[0].Kind);
        Assert.AreEqual("key-1", session.Text[0].ClientRequestId, "A text of a prompt of this device has the key the page gave it.");
        Assert.AreEqual("shell", session.ToolActivities.Single().Name);
        Assert.AreEqual(SessionLifecycleEventKind.RunSubmitted, session.Lifecycle?.Kind);
        Assert.AreEqual(2, session.QueuedPromptCount);
    }

    private static Task WaitForAsync(Func<bool> condition, string what, CancellationToken cancellationToken)
        => WaitForAsync(() => Task.FromResult(condition()), what, cancellationToken);

    private static async Task WaitForAsync(Func<Task<bool>> condition, string what, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"Waited too long for {what}.");
            await Task.Delay(50, cancellationToken);
        }
    }
}
