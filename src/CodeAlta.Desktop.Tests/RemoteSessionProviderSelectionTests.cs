using System.Net;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Catalog.ModelTiers;
using CodeAlta.Desktop.Fleet;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.SessionHosts;
using CodeAlta.Fleet.Channels;
using CodeAlta.Fleet.Client;
using CodeAlta.Fleet.Identity;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Fleet.Server;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// End-to-end provider selection on a remote <see cref="FleetNodeService"/> session through
/// <see cref="RemoteSessionHost"/> and <see cref="SessionOperationsService"/>: listing ready/allowed providers,
/// switching providers, immediate listing/choices refresh, sending on the new provider, concurrency/policy/permission
/// enforcement, and graceful degradation against older or offline nodes.
/// </summary>
[TestClass]
public sealed class RemoteSessionProviderSelectionTests
{
    private static readonly TimeSpan Patience = TestTime.Seconds(30);

    private static readonly RemoteSessionHostOptions Quick = new()
    {
        MinimumBackoff = TimeSpan.FromMilliseconds(50),
        MaximumBackoff = TimeSpan.FromMilliseconds(200),
        ListInterval = TimeSpan.FromSeconds(30),
    };

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task RemoteSession_ListsReadyProviders_SwitchesProvider_RefreshesChoices_AndSendsOnNewProvider()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        var secondary = new ScriptedFleetProvider
        {
            Descriptor = new(new ModelProviderId("secondary"), "Secondary Node Provider", "anthropic") { DefaultModelId = "claude-sonnet-node" },
        };
        RegisterCustomModelProvider(fixture.Host.ModelProviderRegistry, secondary, "claude-sonnet-node", "Claude Sonnet Node");
        // A disabled provider and an unready provider must not be listed in providerChoices.
        fixture.Host.ModelProviderRegistry.RegisterOrReplace(
            new ModelProviderDescriptor(new ModelProviderId("disabled-p"), "Disabled", "openai") { IsEnabled = false },
            () => new FailingProbeRuntime(new ModelProviderDescriptor(new ModelProviderId("disabled-p"), "Disabled", "openai") { IsEnabled = false }));
        fixture.Host.ModelProviderRegistry.RegisterOrReplace(
            new ModelProviderDescriptor(new ModelProviderId("broken-p"), "Broken", "openai") { IsEnabled = true },
            () => new FailingProbeRuntime(new ModelProviderDescriptor(new ModelProviderId("broken-p"), "Broken", "openai") { IsEnabled = true }));

        var machine = await fixture.PairViewerAsync(token);
        await using var remoteHost = new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, cancellation), Quick,
            localDeviceId: fixture.ViewerIdentity.DeviceId);
        var registry = new SessionHostRegistry(new SessionHostRegistryTests.RecordingSessionHost(null));
        registry.TakeMembership().Add(remoteHost);
        remoteHost.Start();
        await WaitForAsync(() => remoteHost.State == RemoteMachineState.Online, "the machine to be online", token);

        var created = await remoteHost.CreateRemoteSessionAsync(new FleetCreateSessionParams(Title: "Switch provider test",
            Selection: new FleetModelSelection("scripted", ScriptedFleetProvider.Model, ReasoningEffort: "Low", AgentPromptId: "plan")), "create-switch-1", token);
        Assert.IsTrue(await remoteHost.WaitListedAsync(created.SessionId, Patience, token));

        var initial = remoteHost.AdmitSend(new OwnedTextSendRequest("initial", created.SessionId, "First turn"), token);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await initial.Receipt!.Completion.WithinAsync(Patience, token)).Outcome);
        await fixture.Host.RuntimeService.WhenSettledAsync(created.SessionId, token).WithinAsync(Patience, token);
        var before = (await fixture.Host.Commands.GetSelectionChoicesAsync(created.SessionId, token))!.Current;
        Assert.AreEqual((ScriptedFleetProvider.Model, AgentReasoningEffort.Low, "plan"), (before.ModelId, before.ReasoningEffort, before.AgentPromptId));
        Assert.IsTrue(await fixture.Host.RuntimeService.SetSessionTierAsync(created.SessionId, ModelTier.Quick, token));
        const string epoch = "remote-epoch";
        var ops = new SessionOperationsService(epoch, registry);

        // 1. ProviderChoices routes to the node and returns only ready providers with node display names and types.
        var choices = await ops.ProviderChoicesAsync(new SessionChoicesRequest(epoch, created.SessionId) { MachineId = machine.DeviceId }, token);
        Assert.AreEqual("ok", choices.Status);
        Assert.AreEqual(created.SessionId, choices.SessionId);
        Assert.AreEqual("scripted", choices.ProviderKey);
        Assert.IsNotNull(choices.RuntimeInstanceId);
        Assert.IsNotNull(choices.Revision);
        CollectionAssert.AreEquivalent(new[] { "scripted", "secondary" }, choices.Providers.Select(static p => p.Id).ToArray());
        var secondChoice = choices.Providers.Single(static p => p.Id == "secondary");
        Assert.AreEqual("Secondary Node Provider", secondChoice.Name);
        Assert.AreEqual("anthropic", secondChoice.Type);

        // 2. SelectProvider switches the session to secondary and immediately refreshes RemoteSessionHost.Listing.
        var switched = await ops.SelectProviderAsync(new SessionProviderRequest(epoch, created.SessionId,
            choices.RuntimeInstanceId!, choices.AttachmentGeneration, choices.ProviderKey!, choices.Revision!, "secondary") { MachineId = machine.DeviceId }, token);
        Assert.AreEqual("ok", switched.Status);

        // Without waiting for the 30s poll interval, SelectionChoices reflects the new provider, name, and default model.
        var afterChoices = remoteHost.SelectionChoices(created.SessionId);
        Assert.IsNotNull(afterChoices);
        Assert.AreEqual("secondary", afterChoices.Current.ProviderKey);
        Assert.AreEqual("Secondary Node Provider", afterChoices.HostProviderName);
        Assert.AreEqual("claude-sonnet-node", afterChoices.Current.ModelId);
        var composer = await ops.Choices(new(epoch, created.SessionId) { MachineId = machine.DeviceId }, token);
        Assert.IsTrue(composer.MachineProvider == true);
        Assert.AreEqual("secondary", composer.Current?.ProviderKey);
        Assert.AreEqual("Secondary Node Provider", composer.ProviderName);

        var after = (await fixture.Host.Commands.GetSelectionChoicesAsync(created.SessionId, token))!.Current;
        Assert.AreEqual("plan", after.AgentPromptId);
        Assert.IsNull(await fixture.Host.RuntimeService.GetSessionTierAsync(created.SessionId, token));
        Assert.AreNotEqual(AgentReasoningEffort.Low, after.ReasoningEffort);
        Assert.AreNotEqual(before.ModelId, after.ModelId);

        // 3. Switching again with the old (stale) attachment generation or revision fails with stale_attachment / stale_selection.
        var staleAttachment = await ops.SelectProviderAsync(new SessionProviderRequest(epoch, created.SessionId,
            choices.RuntimeInstanceId!, choices.AttachmentGeneration, choices.ProviderKey!, choices.Revision!, "scripted"), token);
        Assert.AreEqual("stale_attachment", staleAttachment.Status);
        var staleSelection = await ops.SelectProviderAsync(new SessionProviderRequest(epoch, created.SessionId,
            choices.RuntimeInstanceId!, null, choices.ProviderKey!, choices.Revision!, "scripted"), token);
        Assert.AreEqual("stale_selection", staleSelection.Status);

        // A composer that still shows the old provider must not run a prompt on the new account.
        var obsolete = remoteHost.AdmitSend(new OwnedTextSendRequest("stale-send", created.SessionId, "Wrong provider")
            { Selection = new OwnedSessionSelection("scripted", "default", ScriptedFleetProvider.Model, null) }, token);
        Assert.AreEqual(OwnedSessionCommandOutcome.Failed, (await obsolete.Receipt!.Completion.WithinAsync(Patience, token)).Outcome);
        Assert.IsTrue(secondary.Prompts.IsEmpty);

        // 4. Sending the next prompt runs on the new provider (secondary).
        secondary.Turns.Enqueue((_, _) => Task.FromResult(ScriptedFleetProvider.Answer("Hello from secondary!")));
        var send = remoteHost.AdmitSend(new OwnedTextSendRequest("send-after-switch", created.SessionId, "Use secondary"), token);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Accepted, send.Kind);
        var result = await send.Receipt!.Completion.WithinAsync(Patience, token);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, result.Outcome, result.Code);
        await fixture.Host.RuntimeService.WhenSettledAsync(created.SessionId, token).WithinAsync(Patience, token);
        Assert.IsTrue(secondary.Prompts.Any(static p => p.Contains("Use secondary", StringComparison.Ordinal)), "The prompt ran on the newly selected provider.");
        Assert.IsFalse(fixture.Provider.Prompts.Any(static p => p.Contains("Use secondary", StringComparison.Ordinal)), "The old provider did not run the prompt.");
    }

    [TestMethod]
    public async Task RemoteSession_SelectProvider_IdempotentRetryReplaysResult_AndRefusesBusyAndQueuedSessions()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        var secondary = new ScriptedFleetProvider
        {
            Descriptor = new(new ModelProviderId("secondary"), "Secondary", "anthropic") { DefaultModelId = "claude-sonnet-node" },
        };
        RegisterCustomModelProvider(fixture.Host.ModelProviderRegistry, secondary, "claude-sonnet-node", "Claude Sonnet Node");

        var machine = await fixture.PairViewerAsync(token);
        await using var client = await FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, token);
        var created = await client.CreateSessionAsync(new FleetCreateSessionParams(Title: "Retry and busy test"), "create-retry-1", token);

        var choices = await client.GetSessionProviderChoicesAsync(created.SessionId, token);
        Assert.AreEqual("ok", choices.Status);

        // Idempotent retry with the same retryKey replays "ok" instead of failing with stale_selection.
        var request = new FleetSelectProviderParams(created.SessionId, choices.RuntimeInstanceId!.Value, choices.AttachmentGeneration,
            choices.ProviderKey!, choices.Revision!, "secondary");
        Assert.AreEqual("stale_runtime", (await client.SelectSessionProviderAsync(request with { RuntimeInstanceId = Guid.NewGuid() }, "wrong-runtime", token)).Status);
        using (fixture.Host.RuntimeService.HoldScriptChild(created.SessionId))
        {
            Assert.AreEqual("busy", (await client.GetSessionProviderChoicesAsync(created.SessionId, token)).Status);
            Assert.AreEqual("busy", (await client.SelectSessionProviderAsync(request, "script-busy", token)).Status);
        }
        using (var admission = fixture.Host.RuntimeService.TryHoldForSessionWork(created.SessionId))
        {
            Assert.IsNotNull(admission);
            Assert.AreEqual("busy", (await client.SelectSessionProviderAsync(request, "admitting-send", token)).Status);
        }
        // An answered command is replayed even if the session has since become idle. A new attempt needs a new key.
        Assert.AreEqual("busy", (await client.SelectSessionProviderAsync(request, "script-busy", token)).Status);
        var first = await client.SelectSessionProviderAsync(request, "retry-switch-1", token);
        var replay = await client.SelectSessionProviderAsync(request, "retry-switch-1", token);
        Assert.AreEqual("ok", first.Status);
        Assert.AreEqual("ok", replay.Status);
        var stopped = FleetPolicyState.Empty with { Number = 1, LastHash = "h1", Stop = new FleetPolicyStop(FleetPolicyStopScopes.Fleet, [], [], "Stop") };
        fixture.Service.Policy = new FleetPolicyGuard(fixture.NodeIdentity.DeviceId,
            () => [new FleetPolicySource("https://fleet.example", stopped, null, static _ => true)]);
        Assert.AreEqual("ok", (await client.SelectSessionProviderAsync(request, "retry-switch-1", token)).Status);
        fixture.Service.Policy = null;
        var conflict = await Assert.ThrowsExactlyAsync<FleetException>(() =>
            client.SelectSessionProviderAsync(request with { ProviderKey = "scripted" }, "retry-switch-1", token));
        Assert.AreEqual(FleetErrorCodes.InvalidRequest, conflict.Error.Code);

        // Fresh choices for secondary before starting a turn.
        var secondChoices = await client.GetSessionProviderChoicesAsync(created.SessionId, token);
        Assert.AreEqual("ok", secondChoices.Status);
        Assert.AreEqual("secondary", secondChoices.ProviderKey);

        // While a turn is running: choices reports unavailable, and switching with the earlier observation is refused.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        secondary.Turns.Enqueue(ScriptedFleetProvider.WaitThenReply(gate.Task, "Done.", started));
        Assert.AreEqual("accepted", (await client.SendAsync(created.SessionId, "Hold turn", retryKey: "send-hold-1", cancellationToken: token)).Status);
        await started.Task.WithinAsync(Patience, token);

        var whileRunning = await client.GetSessionProviderChoicesAsync(created.SessionId, token);
        Assert.AreEqual("unavailable", whileRunning.Status);
        var busySwitch = await client.SelectSessionProviderAsync(new FleetSelectProviderParams(created.SessionId,
            secondChoices.RuntimeInstanceId!.Value, secondChoices.AttachmentGeneration, secondChoices.ProviderKey!, secondChoices.Revision!, "scripted"),
            "switch-while-running", token);
        Assert.AreNotEqual("ok", busySwitch.Status);

        // Queue a prompt while running, then finish the first turn and verify queue_pending if a queued prompt exists.
        gate.SetResult();
        await fixture.Host.RuntimeService.WhenSettledAsync(created.SessionId, token).WithinAsync(Patience, token);

        // Directly enqueue a pending prompt in the session's journal state and verify queue_pending refusal.
        var idleChoices = await client.GetSessionProviderChoicesAsync(created.SessionId, token);
        Assert.AreEqual("ok", idleChoices.Status);
        var session = await fixture.Host.RuntimeService.TryGetResumableSessionAsync(created.SessionId, token);
        Assert.IsNotNull(session);
        var queuedState = new SessionViewLocalState { ProviderKey = "secondary" };
        queuedState.QueuedPrompts.Add(new SessionViewQueuedPrompt { QueueItemId = "q1", Kind = "prompt", Prompt = "Waiting prompt", State = "queued" });
        await fixture.Host.SessionViewCatalog.JournalStore.AppendStateAsync(session, queuedState, token);
        var queuedSwitch = await client.SelectSessionProviderAsync(new FleetSelectProviderParams(created.SessionId,
            idleChoices.RuntimeInstanceId!.Value, idleChoices.AttachmentGeneration, idleChoices.ProviderKey!, idleChoices.Revision!, "scripted"),
            "switch-while-queued", token);
        Assert.AreEqual(SessionViewChangeRefusedException.QueuePending, queuedSwitch.Status);
    }

    [TestMethod]
    public async Task RemoteSession_ProviderSelection_EnforcesPermissionsPolicyAndPrivacy()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        var allowed = new ScriptedFleetProvider
        {
            Descriptor = new(new ModelProviderId("team-anthropic"), "Team Anthropic", "anthropic") { DefaultModelId = "claude-sonnet-team" },
        };
        RegisterCustomModelProvider(fixture.Host.ModelProviderRegistry, allowed, "claude-sonnet-team", "Claude Sonnet Team");
        var blocked = new ScriptedFleetProvider
        {
            Descriptor = new(new ModelProviderId("blocked-codex"), "Blocked Codex", "codex") { DefaultModelId = "gpt-6.1" },
        };
        RegisterCustomModelProvider(fixture.Host.ModelProviderRegistry, blocked, "gpt-6.1", "GPT 6.1");

        var policy = FleetPolicyState.Empty with { Number = 1, LastHash = "h1", Rules = new FleetPolicyRules(Providers: ["anthropic"]) };
        fixture.Service.Policy = new FleetPolicyGuard(fixture.NodeIdentity.DeviceId,
            () => [new FleetPolicySource("https://fleet.example", policy, null, static _ => true)]);

        var machine = await fixture.PairViewerAsync(token);
        await using var remoteHost = new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, cancellation), Quick);
        remoteHost.Start();
        await WaitForAsync(() => remoteHost.State == RemoteMachineState.Online, "the machine to be online", token);

        var created = await remoteHost.CreateRemoteSessionAsync(new FleetCreateSessionParams(Title: "Policy test",
            Selection: new FleetModelSelection("team-anthropic")), "create-policy-1", token);
        Assert.IsTrue(await remoteHost.WaitListedAsync(created.SessionId, Patience, token));

        // Choices omits providers disallowed by the space's policy.
        var choices = await remoteHost.GetProviderSelectionAsync(created.SessionId, token);
        Assert.AreEqual("ok", choices.Status);
        CollectionAssert.AreEqual(new[] { "team-anthropic" }, choices.Providers.Select(static p => p.Key).ToArray());

        // Attempting to switch to a policy-disallowed provider is refused with policy_refused.
        var refused = await remoteHost.SelectProviderAsync(new OwnedProviderSelectionContext(created.SessionId,
            choices.RuntimeInstanceId!.Value, choices.AttachmentGeneration, choices.ProviderKey!, choices.Revision!, []), "blocked-codex", token);
        Assert.AreEqual("policy_refused", refused);

        // Kill switch stops switching with fleet_stopped.
        policy = policy with { Number = 2, Stop = new FleetPolicyStop(FleetPolicyStopScopes.Fleet, [], [], "Stopped") };
        var halted = await remoteHost.SelectProviderAsync(new OwnedProviderSelectionContext(created.SessionId,
            choices.RuntimeInstanceId!.Value, choices.AttachmentGeneration, choices.ProviderKey!, choices.Revision!, []), "team-anthropic", token);
        Assert.AreEqual("fleet_stopped", halted);
        policy = policy with { Number = 3, Stop = null, Rules = FleetPolicyRules.None };

        // A private session is hidden from both choices and select.
        var priv = await fixture.Host.Commands.CreateDraftSessionAsync(null, allowed.Descriptor, "Private", null, null, null, null, null, null,
            new AgentSessionOptions { Private = true });
        Assert.AreEqual("session_missing", (await remoteHost.GetProviderSelectionAsync(priv.SessionId, token)).Status);
        Assert.AreEqual("session_missing", await remoteHost.SelectProviderAsync(new OwnedProviderSelectionContext(priv.SessionId,
            choices.RuntimeInstanceId!.Value, null, "team-anthropic", "1", []), "blocked-codex", token));

        // A view-only device can read choices, but cannot switch providers (forbidden).
        fixture.Service.TrustedDevices.SetPermissions(fixture.ViewerIdentity.DeviceId, DevicePermissions.View);
        Assert.AreEqual("ok", (await remoteHost.GetProviderSelectionAsync(created.SessionId, token)).Status);
        Assert.AreEqual("forbidden", await remoteHost.SelectProviderAsync(new OwnedProviderSelectionContext(created.SessionId,
            choices.RuntimeInstanceId!.Value, choices.AttachmentGeneration, choices.ProviderKey!, choices.Revision!, []), "blocked-codex", token));
    }

    [TestMethod]
    public async Task RemoteSwitch_UsesProjectSpaceAndPolicy_AndNeverWidensThePermissionMode()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartAsync(token);
        var host = fixture.Host;
        var project = await host.ProjectCatalog.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(fixture.Root, "project")).FullName);
        var space = (await host.SpaceCatalog.CreateAsync("Business")).Space!.Id;
        Assert.IsTrue((await host.SpaceCatalog.AssignAsync(project.Id, [space], [], token)).Succeeded);
        await File.AppendAllTextAsync(host.CatalogOptions.ConfigPath, """

            [providers.other]
            type = "openai-chat"
            spaces = ["personal"]
            """, token);
        foreach (var key in new[] { "target", "other", "wide" })
        {
            var provider = new ScriptedFleetProvider
            {
                Descriptor = new(new ModelProviderId(key), key, "anthropic")
                {
                    DefaultModelId = key + "-model", DefaultPermissionMode = SessionPermissionModes.Bypass,
                    PermissionModes = key == "wide" ? [SessionPermissionModes.Bypass] : [SessionPermissionModes.Ask, SessionPermissionModes.Bypass],
                },
            };
            RegisterCustomModelProvider(host.ModelProviderRegistry, provider, key + "-model", key);
        }

        var session = await host.Commands.CreateDraftSessionAsync(project, fixture.Provider.Descriptor, "Project session");
        var policy = FleetPolicyState.Empty with { Number = 1, LastHash = "h1", Rules = new FleetPolicyRules(Models: ["scripted*"]) };
        fixture.Service.Policy = new FleetPolicyGuard(fixture.NodeIdentity.DeviceId,
            () => [new FleetPolicySource("https://fleet.example", policy, null, id => id == space)]);
        await using var client = await FleetNodeClient.ConnectAsync(await fixture.PairViewerAsync(token), fixture.ViewerIdentity, token);
        Assert.IsTrue(await host.RuntimeService.SetSessionModelChoiceAsync(session.SessionId, null, true, AdaptiveLevel.High, token));
        var choices = await client.GetSessionProviderChoicesAsync(session.SessionId, token);
        CollectionAssert.AreEqual(new[] { "scripted" }, choices.Providers.Select(p => p.Key).ToArray());
        var request = new FleetSelectProviderParams(session.SessionId, choices.RuntimeInstanceId!.Value, choices.AttachmentGeneration,
            choices.ProviderKey!, choices.Revision!, "target");
        async Task RefusedAsync()
        {
            var error = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SelectSessionProviderAsync(request, "policy", token));
            Assert.AreEqual(FleetNodeErrorCodes.PolicyRefused, error.Error.Code);
        }
        await RefusedAsync();
        policy = policy with { Rules = new FleetPolicyRules(Sandbox: "workspace") };
        await RefusedAsync();
        policy = policy with { Rules = new FleetPolicyRules(PermissionMode: SessionPermissionModes.Ask) };
        choices = await client.GetSessionProviderChoicesAsync(session.SessionId, token);
        CollectionAssert.AreEquivalent(new[] { "scripted", "target" }, choices.Providers.Select(p => p.Key).ToArray());
        Assert.AreEqual("provider_outside_space", (await client.SelectSessionProviderAsync(request with { ProviderKey = "other" }, "outside", token)).Status);
        Assert.AreEqual("ok", (await client.SelectSessionProviderAsync(request, "policy", token)).Status);
        Assert.AreEqual(SessionPermissionModes.Ask, await host.RuntimeService.GetPermissionModeAsync(session.SessionId, token));
        Assert.IsFalse((await host.RuntimeService.GetSessionModelChoiceAsync(session.SessionId, token)).Adaptive);
        Assert.IsNull(await host.RuntimeService.GetSessionAdaptiveLevelAsync(session.SessionId, token));
        var blockedSend = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SendAsync(session.SessionId, "Blocked", retryKey: "mode",
            selection: new FleetModelSelection("target") { PermissionMode = SessionPermissionModes.Bypass }, cancellationToken: token));
        Assert.AreEqual(FleetNodeErrorCodes.PolicyRefused, blockedSend.Error.Code);
        var blockedStart = await Assert.ThrowsExactlyAsync<FleetException>(() => client.CreateSessionAsync(new FleetCreateSessionParams(
            ProjectId: project.Id, Selection: new FleetModelSelection("target") { PermissionMode = SessionPermissionModes.Bypass }), "start-mode", token));
        Assert.AreEqual(FleetNodeErrorCodes.PolicyRefused, blockedStart.Error.Code);

        // The session keeps its mode even after the policy has been lifted.
        policy = policy with { Rules = FleetPolicyRules.None };
        var next = await client.GetSessionProviderChoicesAsync(session.SessionId, token);
        Assert.IsFalse(next.Providers.Any(p => p.Key == "wide"));
        var incompatible = await Assert.ThrowsExactlyAsync<FleetException>(() => client.SelectSessionProviderAsync(
            new(session.SessionId, next.RuntimeInstanceId!.Value, next.AttachmentGeneration, next.ProviderKey!, next.Revision!, "wide"), "wide", token));
        Assert.AreEqual(FleetNodeErrorCodes.PolicyRefused, incompatible.Error.Code);
        var moves = host.RuntimeService.Relinquishments;
        Assert.IsTrue(moves.Freeze(session.SessionId, "move", "other"));
        moves.Relinquish(session.SessionId, "move", "other", 2);
        Assert.AreEqual(FleetNodeErrorCodes.SessionNotFound, (await Assert.ThrowsExactlyAsync<FleetException>(() =>
            client.GetSessionProviderChoicesAsync(session.SessionId, token))).Error.Code);
        Assert.AreEqual(FleetNodeErrorCodes.SessionNotFound, (await Assert.ThrowsExactlyAsync<FleetException>(() =>
            client.SelectSessionProviderAsync(request, "moved", token))).Error.Code);
    }

    [TestMethod]
    public async Task RemoteSession_OlderNodeWithoutProviderRpcs_AndOfflineHost_DegradeCleanly()
    {
        var token = TestContext.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "codealta-desktop-fleet-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using var nodeId = DeviceIdentity.LoadOrCreate(Path.Combine(root, "node"));
            using var viewerId = DeviceIdentity.LoadOrCreate(Path.Combine(root, "viewer"));
            var trusted = new TrustedDeviceStore(Path.Combine(root, "node"), TimeProvider.System);
            trusted.Add("viewer", viewerId.Fingerprint, DevicePermissions.View | DevicePermissions.Drive);
            using var cert = nodeId.CreateTlsCertificate();

            // Minimal legacy node: serves node.info and sessions.list, does NOT register sessions.provider.choices / select.
            await using var listener = FleetDirectListener.Start(new IPEndPoint(IPAddress.Loopback, 0), async (accepted, cancel) =>
            {
                await using var channel = await FleetChannelStack.AcceptAsync(accepted.Stream, new FleetChannelServerOptions
                {
                    Certificate = cert,
                    TrustPolicy = trusted,
                }, cancel).ConfigureAwait(false);
                channel.Connection.RegisterRequestHandler(FleetNodeMethods.NodeInfo, (_, _) => ValueTask.FromResult<JsonElement?>(
                    JsonSerializer.SerializeToElement(new FleetNodeInfo("legacy-node", nodeId.DeviceId, "linux", "5.3.0", [], [], ["view", "drive"]),
                        FleetNodeJsonContext.Default.FleetNodeInfo)));
                channel.Connection.RegisterRequestHandler(FleetNodeMethods.SessionsList, (_, _) => ValueTask.FromResult<JsonElement?>(
                    JsonSerializer.SerializeToElement(new FleetSessionListResult(
                        [new FleetSessionSummary("legacy-s1", "Legacy", null, null, null, "claude", "opus", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "idle")],
                        false), FleetNodeJsonContext.Default.FleetSessionListResult)));
                channel.Connection.Start();
                await channel.Connection.Completion.ConfigureAwait(false);
            });

            var machine = new PairedMachine("legacy-node", nodeId.DeviceId, nodeId.Fingerprint,
                [FleetDirectConnector.Format(IPAddress.Loopback, listener.LocalEndPoint.Port)], DateTimeOffset.UtcNow, ["view", "drive"]);
            await using var host = new RemoteSessionHost(machine, cancel => FleetNodeClient.ConnectAsync(machine, viewerId, cancel), Quick);
            host.Start();
            await WaitForAsync(() => host.State == RemoteMachineState.Online, "the legacy node to be online", token);

            var choices = await host.GetProviderSelectionAsync("legacy-s1", token);
            Assert.AreEqual("unsupported", choices.Status);
            Assert.AreEqual(0, choices.Providers.Count);

            var select = await host.SelectProviderAsync(new OwnedProviderSelectionContext("legacy-s1", Guid.NewGuid(), null, "claude", "1", []), "openai", token);
            Assert.AreEqual("unsupported", select);

            // Offline host returns machine_offline cleanly.
            await using var offline = new RemoteSessionHost(machine, static _ => throw new IOException("offline"));
            Assert.AreEqual(RemoteSessionHost.MachineOfflineCode, (await offline.GetProviderSelectionAsync("legacy-s1", token)).Status);
            Assert.AreEqual(RemoteSessionHost.MachineOfflineCode, await offline.SelectProviderAsync(
                new OwnedProviderSelectionContext("legacy-s1", Guid.NewGuid(), null, "claude", "1", []), "openai", token));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void RegisterCustomModelProvider(ModelProviderRegistry registry, ScriptedFleetProvider provider, string modelId, string modelDisplayName)
        => registry.RegisterOrReplace(provider.Descriptor, () => new CustomModelRuntime(provider, modelId, modelDisplayName));

    private static async Task WaitForAsync(Func<bool> condition, string what, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) Assert.Fail($"Timed out waiting for {what}.");
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class CustomModelRuntime(ScriptedFleetProvider owner, string modelId, string modelDisplayName) : IAgentModelProviderRuntime
    {
        public ModelProviderDescriptor Descriptor => owner.Descriptor;

        public ModelProviderRuntimeDescriptor RuntimeDescriptor { get; } = new()
        {
            ProtocolFamily = "test",
            ProviderKey = owner.Descriptor.ProviderId.Value,
            DisplayName = owner.Descriptor.DisplayName,
            TransportKind = AgentTransportKind.OpenAIResponses,
        };

        public IModelProviderModelCatalog? ModelCatalog => null;

        public AgentRuntimeProviderRegistration CreateProviderRegistration() => new() { Provider = RuntimeDescriptor, TurnExecutor = new Executor(owner) };

        public IModelProviderTurnExecutor CreateTurnExecutor() => new Executor(owner);

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ModelProviderProbeResult
            {
                ProviderId = owner.Descriptor.ProviderId,
                Availability = ModelProviderAvailability.Ready,
                Models = [new AgentModelInfo(modelId, DisplayName: modelDisplayName)],
                SelectedModelId = modelId,
            });

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class Executor(ScriptedFleetProvider owner) : IModelProviderTurnExecutor
        {
            public Task<AgentTurnResponse> ExecuteTurnAsync(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
                CancellationToken cancellationToken = default)
            {
                if (request.Conversation.LastOrDefault(static message => message.Role == AgentConversationRole.User) is { } user)
                    owner.Prompts.Enqueue(string.Join("\n", user.Parts.OfType<AgentMessagePart.Text>().Select(static part => part.Value)));
                return owner.Turns.TryDequeue(out var step) ? step(request, cancellationToken) : Task.FromResult(ScriptedFleetProvider.Answer("Done."));
            }
        }
    }

    private sealed class FailingProbeRuntime(ModelProviderDescriptor descriptor) : IAgentModelProviderRuntime
    {
        public ModelProviderDescriptor Descriptor => descriptor;

        public ModelProviderRuntimeDescriptor RuntimeDescriptor { get; } = new()
        {
            ProtocolFamily = "test",
            ProviderKey = descriptor.ProviderId.Value,
            DisplayName = descriptor.DisplayName,
            TransportKind = AgentTransportKind.OpenAIResponses,
        };

        public IModelProviderModelCatalog? ModelCatalog => null;

        public AgentRuntimeProviderRegistration CreateProviderRegistration() => throw new InvalidOperationException("Not ready");

        public IModelProviderTurnExecutor CreateTurnExecutor() => throw new InvalidOperationException("Not ready");

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ModelProviderProbeResult
            {
                ProviderId = descriptor.ProviderId,
                Availability = ModelProviderAvailability.Failed,
                StatusMessage = "Missing API key",
            });

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
