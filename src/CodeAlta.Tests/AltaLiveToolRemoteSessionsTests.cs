using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Tests;

public sealed partial class AltaLiveToolTests
{
    [TestMethod]
    public async Task SessionCreate_OnAnotherMachine_AsksForWhatTheCallerHasAtMost_AndRefusesMore()
    {
        using var root = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = root.Path };
        var provider = new StatefulProviderRuntime(new ModelProviderId("remote-test-provider")) { Models = [new AgentModelInfo("synthetic-model")] };
        var providerId = provider.ProviderId;
        var registry = new ModelProviderRegistry();
        registry.RegisterOrReplaceSessionRuntime(new ModelProviderDescriptor(provider.ProviderId, "Synthetic"), () => provider);
        await using var runtime = CreateRuntime(options, registry);
        var parent = await runtime.CreateGlobalSessionAsync(new SessionExecutionOptions
        {
            ProviderId = providerId, ProviderKey = providerId.Value, WorkingDirectory = root.Path, ProjectRoots = [],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }, "Parent");
        runtime.SetDisabledToolPatterns(parent.SessionId, ["web_fetch"]);
        var remote = new RecordingRemoteChildren();
        runtime.RemoteChildren = remote;
        var dispatcher = CreateDispatcher(new AltaServiceCollection().Add(options).Add(runtime).Add(new SessionViewCatalog(options)).Add(new ProjectCatalog(options)));
        var agent = new AltaCallerIdentity { Kind = "agent", SourceSessionId = parent.SessionId };

        var machines = await dispatcher.InvokeAsync(["session", "machines"], caller: agent);
        Assert.AreEqual(AltaExitCodes.Success, machines.ExitCode, machines.Stderr);
        Assert.AreEqual("mac-mini", ReadJsonLines(machines.Stdout).Single(static line => line.GetProperty("type").GetString() == "alta.session.machine").GetProperty("name").GetString());

        var created = await dispatcher.InvokeAsync(["session", "create", "--machine", "mac-mini", "--message", "Run the iOS tests."], caller: agent);
        Assert.AreEqual(AltaExitCodes.Success, created.ExitCode, created.Stderr);
        var record = ReadJsonLines(created.Stdout).Single(static line => line.GetProperty("type").GetString() == "alta.session.created");
        Assert.AreEqual(("child-1", "mac-mini", parent.SessionId), (record.GetProperty("sessionId").GetString(), record.GetProperty("machine").GetString(),
            record.GetProperty("parentSessionId").GetString()));
        var request = remote.Created.Single();
        Assert.AreEqual((parent.SessionId, "mac-mini", "Run the iOS tests."), (request.ParentSessionId, request.Machine, request.Prompt));
        CollectionAssert.Contains(request.DisabledTools.ToArray(), "web_fetch", "The child does without what its parent does without.");
        Assert.AreEqual("default", request.SpaceId);
        Assert.IsTrue(request.SubSessions);
        Assert.AreEqual(runtime.GetEffectivePermissionMode(parent.SessionId), request.PermissionMode, "The widest mode the child may run in is the parent's.");
        Assert.IsNull(request.Project, "Without --project, the machine takes the project of the same repository as the parent's.");

        // More than the caller has: a mode that asks less, a sandbox turned off.
        var wider = await dispatcher.InvokeAsync(["session", "create", "--machine", "mac-mini", "--message", "x", "--permission-mode", "bypassPermissions"],
            caller: new AltaCallerIdentity { Kind = "agent", SourceSessionId = parent.SessionId });
        if (request.PermissionMode != "bypassPermissions")
        {
            Assert.AreEqual(AltaExitCodes.PolicyDenied, wider.ExitCode, wider.Transcript);
            StringAssert.Contains(wider.Transcript, "session.permissionModeDenied");
        }

        var unsandboxed = await dispatcher.InvokeAsync(["session", "create", "--machine", "mac-mini", "--message", "x", "--sandbox", "off"], caller: agent);
        Assert.AreNotEqual(AltaExitCodes.Success, unsandboxed.ExitCode, "An agent turns a sandbox on, never off, on another machine either.");
        var noSubSessions = await dispatcher.InvokeAsync(["session", "create", "--machine", "mac-mini", "--message", "x", "--no-sub-sessions"], caller: agent);
        Assert.AreEqual(AltaExitCodes.Success, noSubSessions.ExitCode, noSubSessions.Stderr);
        Assert.IsFalse(remote.Created[^1].SubSessions);

        // The machine decides: its refusal is the agent's error.
        const string desktopRefusal = "Its owner turns it on in Settings > Fleet > Machines > This computer.";
        remote.Refusal = ("agent_sessions_off", desktopRefusal);
        var off = await dispatcher.InvokeAsync(["session", "create", "--machine", "mac-mini", "--message", "x"], caller: agent);
        Assert.AreEqual(AltaExitCodes.PolicyDenied, off.ExitCode, off.Transcript);
        var error = ReadJsonLines(off.Stdout).Single(static line => line.GetProperty("type").GetString() == "alta.error");
        Assert.AreEqual("machine.policyDenied", error.GetProperty("code").GetString());
        StringAssert.Contains(error.GetProperty("message").GetString(), desktopRefusal);
        remote.Refusal = null;

        // Only an agent, as the child of its own session, starts one; and nothing of this computer's worktrees or tiers goes there.
        Assert.AreEqual(AltaExitCodes.Usage, (await dispatcher.InvokeAsync(["session", "create", "--machine", "mac-mini"], caller: AltaCallerIdentity.Cli)).ExitCode);
        Assert.AreEqual(AltaExitCodes.Usage, (await dispatcher.InvokeAsync(["session", "create", "--machine", "mac-mini", "--worktree"], caller: agent)).ExitCode);
        Assert.AreEqual(AltaExitCodes.Usage, (await dispatcher.InvokeAsync(["session", "create", "--machine", "mac-mini", "--tier", "quick"], caller: agent)).ExitCode);
        Assert.AreEqual(AltaExitCodes.Usage, (await dispatcher.InvokeAsync(["session", "create", "--machine", "mac-mini", "--parent", "someone-else"], caller: agent)).ExitCode);

        // A prompt to a session another machine lists goes there, signed for the caller; it changes nothing of that session.
        var sent = await dispatcher.InvokeAsync(["session", "send", "child-1", "--message", "Now the Android tests."], caller: agent);
        Assert.AreEqual(AltaExitCodes.Success, sent.ExitCode, sent.Stderr);
        Assert.AreEqual(("child-1", "send", "Now the Android tests.", parent.SessionId), (remote.Sent.Single().SessionId, remote.Sent.Single().Kind, remote.Sent.Single().Text,
            remote.Sent.Single().SenderSessionId));
        var queued = await dispatcher.InvokeAsync(["session", "queue", "child-1", "--message", "Then the docs."], caller: agent);
        Assert.AreEqual(AltaExitCodes.Success, queued.ExitCode, queued.Stderr);
        Assert.AreEqual("queue", remote.Sent[^1].Kind);
        Assert.AreEqual("item-7", ReadJsonLines(queued.Stdout).Single(static line => line.GetProperty("type").GetString() == "alta.session.sent").GetProperty("queueItemId").GetString());
        var changing = await dispatcher.InvokeAsync(["session", "send", "child-1", "--message", "x", "--model", "other"], caller: agent);
        Assert.AreEqual(AltaExitCodes.PolicyDenied, changing.ExitCode, changing.Transcript);
        Assert.AreEqual(2, remote.Sent.Count);

        // Its report, as its machine gives it.
        var report = await dispatcher.InvokeAsync(["session", "report", "child-1"], caller: agent);
        Assert.AreEqual(AltaExitCodes.Success, report.ExitCode, report.Transcript);
        var item = ReadJsonLines(report.Stdout).Single(static line => line.GetProperty("type").GetString() == "alta.session.report.item");
        Assert.AreEqual(("mac-mini", "idle", "The iOS tests pass."), (item.GetProperty("machine").GetString(), item.GetProperty("state").GetString(),
            item.GetProperty("finalAnswer").GetString()));
    }

    [TestMethod]
    public async Task SessionReadsAndTakeBacks_OfASessionOnAnotherMachine_RunThere_WithTheirValues()
    {
        using var root = TempDirectory.Create();
        var options = new CatalogOptions { GlobalRoot = root.Path };
        var provider = new StatefulProviderRuntime(new ModelProviderId("remote-read-provider")) { Models = [new AgentModelInfo("synthetic-model")] };
        var registry = new ModelProviderRegistry();
        registry.RegisterOrReplaceSessionRuntime(new ModelProviderDescriptor(provider.ProviderId, "Synthetic"), () => provider);
        await using var runtime = CreateRuntime(options, registry);
        var parent = await runtime.CreateGlobalSessionAsync(new SessionExecutionOptions
        {
            ProviderId = provider.ProviderId, ProviderKey = provider.ProviderId.Value, WorkingDirectory = root.Path, ProjectRoots = [],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }, "Parent");
        var remote = new RecordingRemoteChildren();
        runtime.RemoteChildren = remote;
        var dispatcher = CreateDispatcher(new AltaServiceCollection().Add(options).Add(runtime).Add(new SessionViewCatalog(options)).Add(new ProjectCatalog(options)));
        var agent = new AltaCallerIdentity { Kind = "agent", SourceSessionId = parent.SessionId };

        // A steer there answers the key the machine holds it under, which `unsteer` takes it back by.
        var steered = await dispatcher.InvokeAsync(["session", "steer", "child-1", "--message", "Stop at the first failure."], caller: agent);
        Assert.AreEqual(AltaExitCodes.Success, steered.ExitCode, steered.Transcript);
        var withdrawalId = ReadJsonLines(steered.Stdout).Single(static line => line.GetProperty("type").GetString() == "alta.session.sent").GetProperty("withdrawalId").GetString();
        Assert.AreEqual("fleet:desktop:steer-1", withdrawalId);

        var commands = new (string[] Args, string Read, string[] Arguments, string Options)[]
        {
            (["session", "queued", "child-1"], "session.queued", [], ""),
            (["session", "unqueue", "child-1", "item-7"], "session.unqueue", ["item-7"], ""),
            (["session", "unsteer", "child-1", withdrawalId!], "session.unsteer", [withdrawalId!], ""),
            (["session", "tail", "child-1", "--last", "5", "--include", "user, assistant", "--no-tool-output"], "session.tail", [], "include=user,assistant,last=5,no-tool-output="),
            (["session", "events", "child-1", "--since", "12"], "session.events", [], "limit=50,since=12"),
            (["session", "turns", "child-1", "--last", "2"], "session.turns", [], "last=2"),
            (["session", "status", "child-1"], "session.status", [], ""),
        };
        foreach (var (args, read, arguments, expectedOptions) in commands)
        {
            var result = await dispatcher.InvokeAsync(args, caller: agent);
            Assert.AreEqual(AltaExitCodes.Success, result.ExitCode, string.Join(' ', args) + ": " + result.Transcript);
            var request = remote.Read[^1];
            Assert.AreEqual(("child-1", read), (request.SessionId, request.Read), string.Join(' ', args));
            CollectionAssert.AreEqual(arguments, request.Arguments.ToArray(), read);
            Assert.AreEqual(expectedOptions, string.Join(',', request.Options.OrderBy(static option => option.Key, StringComparer.Ordinal).Select(static option => option.Key + "=" + option.Value)), read);
            // The records are the machine's, with the correlation of this command and the machine named.
            var record = ReadJsonLines(result.Stdout).Single(line => line.GetProperty("type").GetString() == "alta." + read);
            Assert.AreEqual(("mac-mini", "child-1"), (record.GetProperty("machine").GetString(), record.GetProperty("sessionId").GetString()), read);
            Assert.AreNotEqual("theirs", record.GetProperty("correlationId").GetString(), read);
        }

        Assert.AreEqual(commands.Length, remote.Read.Count, "Each command ran once on the machine.");

        // What fails there fails here, with its exit code and its message.
        var gone = await dispatcher.InvokeAsync(["session", "unqueue", "child-1", "gone"], caller: agent);
        Assert.AreEqual(AltaExitCodes.NotFound, gone.ExitCode, gone.Transcript);
        StringAssert.Contains(gone.Transcript, "machine.commandFailed");
        StringAssert.Contains(gone.Transcript, "On mac-mini: No such prompt.");

        // A session no machine lists is not found, as before.
        var missing = await dispatcher.InvokeAsync(["session", "queued", "nobody-1"], caller: agent);
        Assert.AreEqual(AltaExitCodes.NotFound, missing.ExitCode, missing.Transcript);
        Assert.AreEqual(commands.Length + 1, remote.Read.Count);

        await runtime.SetOwnedOptionsAsync(parent, new AgentSessionOptions { Private = true });
        var refused = await dispatcher.InvokeAsync(["session", "tail", "child-1"], caller: agent);
        Assert.AreEqual(AltaExitCodes.PolicyDenied, refused.ExitCode, refused.Transcript);
        StringAssert.Contains(refused.Transcript, "session.privateMachine");
        Assert.AreEqual(commands.Length + 1, remote.Read.Count, "A Private session sent nothing.");

        // A move leaves a recoverable, read-only journal here. Only its new owner knows the current state.
        remote.MovedSessionId = parent.SessionId;
        var local = await dispatcher.InvokeAsync(["session", "status", parent.SessionId], caller: AltaCallerIdentity.Cli);
        Assert.AreEqual(AltaExitCodes.Success, local.ExitCode, local.Transcript);
        Assert.AreEqual(commands.Length + 1, remote.Read.Count, "An owned local session wins over a stale remote listing.");
        runtime.Relinquishments.Relinquish(parent.SessionId, "move-1", "m1", 1);
        var moved = await dispatcher.InvokeAsync(["session", "status", parent.SessionId], caller: AltaCallerIdentity.Cli);
        Assert.AreEqual(AltaExitCodes.Success, moved.ExitCode, moved.Transcript);
        Assert.AreEqual(parent.SessionId, remote.Read[^1].SessionId);
        Assert.IsNull(remote.Read[^1].AgentScope, "A person's read is not an agent read.");
        remote.MovedSessionId = null;
        var unlisted = await dispatcher.InvokeAsync(["session", "status", parent.SessionId], caller: AltaCallerIdentity.Cli);
        Assert.AreEqual(AltaExitCodes.NotFound, unlisted.ExitCode, "An unavailable owner does not make the local copy current.");
    }

    private sealed class RecordingRemoteChildren : IRemoteChildSessions
    {
        public List<RemoteChildRequest> Created { get; } = [];

        public List<RemoteMessageRequest> Sent { get; } = [];

        public (string Code, string Message)? Refusal { get; set; }

        public IReadOnlyList<RemoteMachine> ListMachines() => [new("m1", "mac-mini", "online")];

        public string? MovedSessionId { get; set; }

        public RemoteMachine? FindMachineOf(string sessionId) => sessionId == "child-1" || sessionId == MovedSessionId ? new("m1", "mac-mini", "online") : null;

        public string? FindParentOf(string childSessionId) => childSessionId == "child-1" ? Created.FirstOrDefault()?.ParentSessionId : null;

        public bool HasChildOf(IReadOnlySet<string> localParentIds) => Created.Any(request => localParentIds.Contains(request.ParentSessionId));

        public Task<RemoteChildResult> CreateAsync(RemoteChildRequest request, CancellationToken cancellationToken)
        {
            if (Refusal is { } refusal) return Task.FromResult(new RemoteChildResult("refused", refusal.Code, refusal.Message) { MachineName = "mac-mini" });
            Created.Add(request);
            return Task.FromResult(new RemoteChildResult("created", null, null)
            {
                SessionId = "child-1", MachineId = "m1", MachineName = "mac-mini", ProviderKey = "codex", PermissionMode = "acceptEdits", PromptSent = request.Prompt is not null,
            });
        }

        public Task<RemoteChildAnswer> WaitForAnswerAsync(string childSessionId, TimeSpan? timeout, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteChildAnswer("completed", "Done.", null));

        public Task<RemoteMessageResult> SendAsync(RemoteMessageRequest request, CancellationToken cancellationToken)
        {
            Sent.Add(request);
            return Task.FromResult(request.Kind == "steer"
                ? new RemoteMessageResult("steered", null, null, "mac-mini") { RunId = "run-1", WithdrawalId = "fleet:desktop:steer-1" }
                : request.Kind == "queue" ? new RemoteMessageResult("queued", null, null, "mac-mini") { QueueItemId = "item-7" }
                : new RemoteMessageResult("accepted", null, null, "mac-mini"));
        }

        public List<RemoteSessionReadRequest> Read { get; } = [];

        // Answers as the machine does: the records its command wrote, with its own correlation; a read it fails, with its error.
        public Task<RemoteSessionReadResult> ReadAsync(RemoteSessionReadRequest request, CancellationToken cancellationToken)
        {
            Read.Add(request);
            if (FindMachineOf(request.SessionId) is null)
                return Task.FromResult(new RemoteSessionReadResult("refused", "session_missing", "The session is not listed.", null));
            if (request.Read == "session.unqueue" && request.Arguments is ["gone"])
                return Task.FromResult(new RemoteSessionReadResult("done", null, "No such prompt.", "mac-mini") { ExitCode = AltaExitCodes.NotFound });
            var json = $$"""{"type":"alta.{{request.Read}}","version":1,"correlationId":"theirs","sessionId":"{{request.SessionId}}","arguments":{{System.Text.Json.JsonSerializer.Serialize(request.Arguments)}}}""";
            using var record = System.Text.Json.JsonDocument.Parse(json);
            return Task.FromResult(new RemoteSessionReadResult("done", null, null, "mac-mini") { Records = [record.RootElement.Clone()] });
        }

        public Task<RemoteSessionReport?> ReportAsync(string sessionId, CancellationToken cancellationToken)
            => Task.FromResult(sessionId == "child-1"
                ? new RemoteSessionReport("child-1", "m1", "mac-mini", "Run the iOS tests", "idle", Created.FirstOrDefault()?.ParentSessionId, "The iOS tests pass.", DateTimeOffset.UtcNow)
                : null);
    }
}
