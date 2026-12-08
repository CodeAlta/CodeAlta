using CodeAlta.Agent;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Tests;

// Pure mailbox fixtures: no runtime/host/provider constructors or application/profile discovery.
[TestClass]
public sealed class SessionPermissionServiceTests
{
    [TestMethod]
    public async Task AutoApprove_AllowsOnceWithoutPendingRetention()
    {
        await using var service = new SessionPermissionService();
        var registration = await service.RegisterAsync("session", Request(), true, CancellationToken.None);
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await registration.Completion).Kind);
        Assert.IsFalse(registration.IsPending);
        Assert.AreEqual(0, (await service.ListAsync()).Count);
        Assert.IsFalse(await service.ResolveAsync(registration.Snapshot.Handle, AgentPermissionDecisionKind.Deny));
    }

    [TestMethod]
    public async Task BrowserRequest_WaitsUnderAutoApproveAndOnlyASiteIsAllowedFromNowOn()
    {
        await using var service = new SessionPermissionService();
        AgentBrowserPermissionRequest Browser(string interaction, string? site) => new(new ModelProviderId("codex"), "session", DateTimeOffset.UnixEpoch, null, interaction, "Microsoft Edge", "Default", site);
        var session = await service.RegisterAsync("session", Browser("use", null), true, CancellationToken.None);
        var site = await service.RegisterAsync("session", Browser("site", "example.com"), true, CancellationToken.None);
        Assert.IsTrue(session.IsPending, "The user's browser is never allowed by a permission mode.");
        Assert.IsTrue(site.IsPending);
        Assert.AreEqual(new SessionPermissionBrowser("Microsoft Edge", "Default", "example.com"), site.Snapshot.Browser);
        Assert.IsFalse(await service.ResolveAsync(session.Snapshot.Handle, AgentPermissionDecisionKind.AllowAlways), "The browser itself is allowed for the session only.");
        Assert.IsTrue(await service.ResolveAsync(site.Snapshot.Handle, AgentPermissionDecisionKind.AllowAlways));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowAlways, (await site.Completion).Kind);
        Assert.IsTrue(await service.ResolveAsync(session.Snapshot.Handle, AgentPermissionDecisionKind.AllowOnce));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await session.Completion).Kind);
    }

    [TestMethod]
    public async Task CredentialRequest_WaitsUnderAutoApproveAndOnlyASignInIsAllowedForItsSite()
    {
        await using var service = new SessionPermissionService();
        AgentCredentialPermissionRequest Credential(string interaction, string action, string subject) => new(new ModelProviderId("browser"), "session", DateTimeOffset.UnixEpoch, null, interaction, action, subject, "With GitHub of 1Password");
        var bind = await service.RegisterAsync("session", Credential("bind", "bind", "TOKEN"), true, CancellationToken.None);
        var signIn = await service.RegisterAsync("session", Credential("sign-in", AgentCredentialPermissionRequest.SignInAction, "https://github.com"), true, CancellationToken.None);
        Assert.IsTrue(bind.IsPending && signIn.IsPending, "No permission mode answers a request about the vaults.");
        Assert.AreEqual(new SessionPermissionCredential("sign_in", "https://github.com", "With GitHub of 1Password"), signIn.Snapshot.Credential);
        Assert.IsFalse(await service.ResolveAsync(bind.Snapshot.Handle, AgentPermissionDecisionKind.AllowAlways), "A change of the vaults is allowed once only.");
        Assert.IsTrue(await service.ResolveAsync(signIn.Snapshot.Handle, AgentPermissionDecisionKind.AllowAlways));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowAlways, (await signIn.Completion).Kind);
        Assert.IsTrue(await service.ResolveAsync(bind.Snapshot.Handle, AgentPermissionDecisionKind.Deny));

        await using var trusted = new SessionPermissionService { FullTrust = true };
        var unattended = await trusted.RequestForSessionAsync("session", Credential("headless", AgentCredentialPermissionRequest.SignInAction, "https://github.com"), CancellationToken.None);
        Assert.AreEqual((AgentPermissionDecisionKind.Deny, AgentPermissionDecisionSource.Unattended), (unattended.Kind, unattended.Source));
        StringAssert.Contains(unattended.DescribeDenial(), "sign in to a website");
    }

    [TestMethod]
    public async Task SessionDeletionRequest_WaitsUnderAutoApprove_IsAllowedOnceOnly_AndATrustedHostDeniesIt()
    {
        await using var service = new SessionPermissionService();
        var request = new AgentSessionDeletionPermissionRequest(new ModelProviderId("alta"), "session", DateTimeOffset.UnixEpoch, null, "delete", 3,
            "\"Old work\" — chat, updated 2026-11-01, 2 sessions below");
        var registration = await service.RegisterAsync("session", request, true, CancellationToken.None);
        Assert.IsTrue(registration.IsPending, "No permission mode deletes sessions for the user.");
        Assert.AreEqual(new SessionPermissionSessionDeletion(3, request.Detail), registration.Snapshot.SessionDeletion);
        Assert.IsFalse(await service.ResolveAsync(registration.Snapshot.Handle, AgentPermissionDecisionKind.AllowAlways), "A deletion is allowed once only.");
        Assert.IsTrue(await service.ResolveAsync(registration.Snapshot.Handle, AgentPermissionDecisionKind.AllowOnce));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await registration.Completion).Kind);

        await using var trusted = new SessionPermissionService { FullTrust = true };
        var unattended = await trusted.RequestForSessionAsync("session", request with { InteractionId = "headless" }, CancellationToken.None);
        Assert.AreEqual((AgentPermissionDecisionKind.Deny, AgentPermissionDecisionSource.Unattended), (unattended.Kind, unattended.Source));
        StringAssert.Contains(unattended.DescribeDenial(), "delete sessions");
    }

    [TestMethod]
    public async Task BrowserRequest_IsDeniedByAHostThatTrustsItsSessions_ForNobodyIsThereToAgree()
    {
        await using var service = new SessionPermissionService { FullTrust = true };
        var request = new AgentBrowserPermissionRequest(new ModelProviderId("codex"), "session", DateTimeOffset.UnixEpoch, null, "use", "Microsoft Edge", "Default", null);
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await service.RequestForSessionAsync("session", request, CancellationToken.None)).Kind);
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await service.RequestForSessionAsync("session", Request(), CancellationToken.None)).Kind);
    }

    [TestMethod]
    public async Task Denials_SayWhetherTheUserARuleOrARunWithoutUserDeniedThem()
    {
        await using (var service = new SessionPermissionService())
        {
            var registration = await service.RegisterAsync("session", Request(), false, CancellationToken.None);
            Assert.IsTrue(await service.ResolveAsync(registration.Snapshot.Handle, AgentPermissionDecisionKind.Deny));
            var byUser = await registration.Completion;
            Assert.AreEqual((AgentPermissionDecisionKind.Deny, AgentPermissionDecisionSource.User), (byUser.Kind, byUser.Source));
            Assert.AreEqual("The user denied this action in CodeAlta.", byUser.DescribeDenial());

            // A host that neither approves nor asks: its permission mode denies what it does not approve.
            var byPolicy = await service.OwnedDefaultPermissionHandler(Request(), CancellationToken.None);
            Assert.AreEqual((AgentPermissionDecisionKind.Deny, AgentPermissionDecisionSource.Policy), (byPolicy.Kind, byPolicy.Source));
            Assert.AreEqual("CodeAlta's permission rules denied this action: the permission mode of this session does not approve it, and this run does not ask the user.",
                byPolicy.DescribeDenial());

            // A request put to the user, for a session that is not open anywhere the user could be asked.
            var notOpen = await service.RequestForSessionAsync("session", Request(), CancellationToken.None);
            Assert.AreEqual((AgentPermissionDecisionKind.Deny, AgentPermissionDecisionSource.Unattended), (notOpen.Kind, notOpen.Source));
            Assert.AreEqual("CodeAlta denied this action without asking the user: the session is not open where the user could be asked.", notOpen.DescribeDenial());
        }

        await using (var service = new SessionPermissionService { FullTrust = true })
        {
            var outside = await service.OwnedDefaultPermissionHandler(Request() with { OutsideSandbox = true }, CancellationToken.None);
            Assert.AreEqual((AgentPermissionDecisionKind.Deny, AgentPermissionDecisionSource.Unattended), (outside.Kind, outside.Source));
            StringAssert.Contains(outside.DescribeDenial(), "only the user can let a command run outside the sandbox");
        }
    }

    [TestMethod]
    public async Task AProviderRequiredHumanReview_IsNotAnsweredByAutoApprovalOrFullTrust()
    {
        var request = Request() with { RequiresUserDecision = true };
        await using var service = new SessionPermissionService();
        var review = await service.RegisterAsync("session", request, autoApprove: true, CancellationToken.None);
        Assert.IsTrue(review.IsPending);
        Assert.IsTrue(await service.ResolveAsync(review.Snapshot.Handle, AgentPermissionDecisionKind.AllowOnce));
        Assert.AreEqual(AgentPermissionDecisionSource.User, (await review.Completion).Source);
        service.FullTrust = true;
        Assert.AreEqual(AgentPermissionDecisionSource.Unattended, (await service.OwnedDefaultPermissionHandler(request, CancellationToken.None)).Source);
    }

    [TestMethod]
    public async Task PendingSnapshot_IsIndependentImmutableScalarData()
    {
        await using var service = new SessionPermissionService();
        var actions = new List<AgentCommandPreviewAction> { new(AgentCommandPreviewKind.Read, "original") };
        var amendments = new List<string> { "original" };
        var request = Request() with { Actions = actions, ProposedExecPolicyAmendment = amendments };
        var registration = await service.RegisterAsync("captured-session", request, false, CancellationToken.None);
        actions.Clear();
        amendments.Clear();
        request = request with { SessionId = "mutated", InteractionId = "mutated", Command = "mutated" };
        var snapshots = await service.ListAsync();
        var snapshot = snapshots.Single();
        Assert.AreEqual("captured-session", snapshot.Handle.SessionId);
        Assert.AreEqual("interaction", snapshot.Handle.InteractionId);
        Assert.AreEqual("run", snapshot.Handle.RunId);
        Assert.AreEqual("echo preview", snapshot.Command);
        Assert.IsFalse(snapshots is SessionPermissionSnapshot[]);
        Assert.ThrowsExactly<NotSupportedException>(() => ((IList<SessionPermissionSnapshot>)snapshots)[0] = snapshot with { Command = "changed" });
        Assert.IsTrue(registration.IsPending);
        Assert.IsFalse(registration.Completion.IsCompleted);
        await service.CancelAsync(snapshot.Handle);
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await registration.Completion).Kind);
        Assert.AreEqual(1, snapshots.Count, "An earlier snapshot is not a live mutable view.");
        Assert.AreEqual(0, (await service.ListAsync()).Count);
    }

    [TestMethod]
    public async Task Resolve_RejectsWrongIdentityInvalidValueReplayAndReusedProviderId()
    {
        await using var service = new SessionPermissionService();
        var first = await service.RegisterAsync("session", Request(), false, CancellationToken.None);
        var handle = first.Snapshot.Handle;
        foreach (var wrong in new[]
        {
            handle with { SessionId = "other" }, handle with { RunId = "other" }, handle with { RunId = null },
            handle with { InteractionId = "other" }, handle with { AttemptId = Guid.NewGuid() },
        })
        {
            Assert.IsFalse(await service.ResolveAsync(wrong, AgentPermissionDecisionKind.AllowOnce));
            Assert.IsFalse(await service.CancelAsync(wrong));
            Assert.IsFalse(await service.IsPendingAsync(wrong));
        }

        Assert.IsFalse(await service.ResolveAsync(handle, (AgentPermissionDecisionKind)123));
        Assert.IsTrue(await service.IsPendingAsync(handle));
        Assert.IsTrue(await service.ResolveAsync(handle, AgentPermissionDecisionKind.Deny));
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await first.Completion).Kind);
        Assert.IsFalse(await service.ResolveAsync(handle, AgentPermissionDecisionKind.AllowOnce));
        var second = await service.RegisterAsync("session", Request(), false, CancellationToken.None);
        Assert.AreNotEqual(handle.AttemptId, second.Snapshot.Handle.AttemptId);
        Assert.IsFalse(await service.ResolveAsync(handle, AgentPermissionDecisionKind.AllowOnce));
        Assert.IsTrue(second.IsPending);
        Assert.IsTrue(await service.ResolveAsync(second.Snapshot.Handle, AgentPermissionDecisionKind.AllowForSession));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowForSession, (await second.Completion).Kind);
        Assert.AreEqual(0, (await service.ListAsync()).Count);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancellationBeforeRegistration_NeverApproves(bool autoApprove)
    {
        await using var service = new SessionPermissionService();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var registration = await service.RegisterAsync("session", Request(), autoApprove, cancellation.Token);
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await registration.Completion).Kind);
        Assert.AreEqual(0, (await service.ListAsync()).Count);
    }

    [TestMethod]
    public async Task CancellationDuringRegistration_RemovesPendingCompletion()
    {
        await using var service = new SessionPermissionService();
        using var cancellation = new CancellationTokenSource();
        var registering = service.RegisterAsync("session", Request(), false, cancellation.Token);
        cancellation.Cancel();
        var registration = await registering;
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await registration.Completion).Kind);
        Assert.AreEqual(0, (await service.ListAsync()).Count);
    }

    [TestMethod]
    public async Task CancellationBeforeCleanup_IsExcludedFromReadsAndCannotApprove()
    {
        await using var service = new SessionPermissionService();
        using var cancellation = new CancellationTokenSource();
        var registration = await service.RegisterAsync("session", Request(), false, cancellation.Token);
        var listed = -1;
        var pending = true;
        var accepted = true;
        // Cancellation callbacks execute LIFO. This callback runs before WaitAsync's cancellation
        // callback, so the owner's asynchronous cleanup cannot have been scheduled yet.
        using var beforeCleanup = cancellation.Token.Register(() =>
        {
            listed = service.ListAsync().AsTask().GetAwaiter().GetResult().Count;
            pending = service.IsPendingAsync(registration.Snapshot.Handle).AsTask().GetAwaiter().GetResult();
            accepted = service.ResolveAsync(registration.Snapshot.Handle, AgentPermissionDecisionKind.AllowOnce)
                .AsTask().GetAwaiter().GetResult();
        });

        cancellation.Cancel();

        Assert.AreEqual(0, listed, "Canceled requests must be excluded even before their cleanup message.");
        Assert.IsFalse(pending);
        Assert.IsFalse(accepted);
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await registration.Completion).Kind);
        Assert.AreEqual(0, (await service.ListAsync()).Count);
    }

    [TestMethod]
    public async Task CallerCancellationAfterRegistration_RejectsLateAllow()
    {
        await using var service = new SessionPermissionService();
        using var cancellation = new CancellationTokenSource();
        var registration = await service.RegisterAsync("session", Request(), false, cancellation.Token);
        Assert.IsTrue(registration.IsPending);
        cancellation.Cancel();
        Assert.IsFalse(await service.ResolveAsync(registration.Snapshot.Handle, AgentPermissionDecisionKind.AllowOnce));
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await registration.Completion).Kind);
        Assert.AreEqual(0, (await service.ListAsync()).Count);
    }

    [TestMethod]
    public async Task CancellationAndResponseRace_CompletesExactlyOnceWithoutRetention()
    {
        await using var service = new SessionPermissionService();
        for (var i = 0; i < 40; i++)
        {
            using var cancellation = new CancellationTokenSource();
            var registration = await service.RegisterAsync("session", Request(), false, cancellation.Token);
            var response = service.ResolveAsync(registration.Snapshot.Handle, AgentPermissionDecisionKind.AllowOnce).AsTask();
            cancellation.Cancel();
            var accepted = await response;
            var decision = await registration.Completion;
            Assert.AreEqual(accepted ? AgentPermissionDecisionKind.AllowOnce : AgentPermissionDecisionKind.Cancel, decision.Kind);
            Assert.IsFalse(await service.CancelAsync(registration.Snapshot.Handle));
            Assert.AreEqual(decision, await registration.Completion);
            Assert.AreEqual(0, (await service.ListAsync()).Count);
        }
    }

    [TestMethod]
    public async Task ConcurrentSessionsAndRuns_HaveIndependentAttemptLifetimes()
    {
        await using var service = new SessionPermissionService();
        var registrations = await Task.WhenAll(
            service.RegisterAsync("one", Request(), false, CancellationToken.None),
            service.RegisterAsync("two", Request(), false, CancellationToken.None),
            service.RegisterAsync("one", Request() with { RunId = null }, false, CancellationToken.None));
        Assert.AreEqual(3, (await service.ListAsync()).Count);
        Assert.AreEqual(1, await service.CancelRunAsync("one", "run"));
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await registrations[0].Completion).Kind);
        Assert.IsTrue(registrations[1].IsPending);
        Assert.IsTrue(registrations[2].IsPending);
        Assert.AreEqual(1, await service.CancelRunAsync("one", null));
        Assert.IsTrue(await service.ResolveAsync(registrations[1].Snapshot.Handle, AgentPermissionDecisionKind.Deny));
        await Task.WhenAll(registrations.Select(static registration => registration.Completion));
        Assert.AreEqual(0, (await service.ListAsync()).Count);
    }

    [TestMethod]
    public async Task Shutdown_CompletesPendingAndRejectsNewRequestsAndLateResponses()
    {
        var service = new SessionPermissionService();
        try
        {
            var pending = await service.RegisterAsync("session", Request(), false, CancellationToken.None);
            await Task.WhenAll(service.DisposeAsync().AsTask(), service.DisposeAsync().AsTask());
            Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await pending.Completion).Kind);
            Assert.AreEqual(0, (await service.ListAsync()).Count);
            Assert.IsFalse(await service.ResolveAsync(pending.Snapshot.Handle, AgentPermissionDecisionKind.AllowOnce));
            var late = await service.RegisterAsync("session", Request(), true, CancellationToken.None);
            Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await late.Completion).Kind);
        }
        finally { await service.DisposeAsync(); }
    }

    [TestMethod]
    public async Task ValidationFailure_DoesNotCreatePendingState()
    {
        await using var service = new SessionPermissionService();
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.RegisterAsync(" ", Request(), false, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentNullException>(() => service.RegisterAsync("session", null!, false, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => service.RegisterAsync("session", Request() with { InteractionId = "" }, false, CancellationToken.None));
        Assert.AreEqual(0, (await service.ListAsync()).Count);
    }

    internal static AgentCommandPermissionRequest Request() => new(
        new ModelProviderId("test"), "session", DateTimeOffset.UnixEpoch, new AgentRunId("run"), "interaction",
        null, "echo preview", null, null, "test reason", null, null, null);

    /// <summary>A file-change request of the same session, asking to write under <paramref name="grantRoot"/>.</summary>
    internal static AgentFileChangePermissionRequest FileChange(string? grantRoot) => new(
        new ModelProviderId("test"), "session", DateTimeOffset.UnixEpoch, null, "interaction", grantRoot, "test reason");

    [TestMethod]
    public async Task OwnedPermission_ValidatesCompletePayloadAndRestrictsTrustedResolution()
    {
        var service = new SessionPermissionService();
        var forwarding = new OwnedProviderEventForwarding();
        var attachment = forwarding.RegisterAttachment("session", "handle", () => Task.CompletedTask, () => Task.CompletedTask);
        attachment.CompleteSetup();
        var request = Request() with { RunId = null, WorkingDirectory = "Q:\\fixture" };
        var deliveries = new List<Task<AgentPermissionDecision>>();
        try
        {
            var execution = await service.CreateOwnedExecutionAsync(Guid.NewGuid(), "session", CancellationToken.None);
            Assert.IsNotNull(execution);
            Assert.IsTrue(await service.BindOwnedExecutionAsync(execution, Guid.NewGuid(), attachment, new ModelProviderId("test")));
            foreach (var invalid in new AgentPermissionRequest[]
            {
                new AgentGenericPermissionRequest(new ModelProviderId("test"), "session", DateTimeOffset.UnixEpoch, null, "interaction", "commandExecution", default),
                // A file change is reviewed, but only when it says where it would write and says it completely.
                FileChange(null), FileChange(" "), FileChange(new string('x', SessionPermissionService.OwnedDirectoryLimit + 1)),
                FileChange("bad\udc00"),
                FileChange("Q:\\fixture") with { InteractionId = " " }, FileChange("Q:\\fixture") with { SessionId = "other" },
                request with { SessionId = "other" }, request with { ProviderId = new ModelProviderId("other") },
                request with { SessionId = "SESSION" },
                request with { Kind = "other" },
                request with { InteractionId = " " }, request with { RunId = new AgentRunId("bad\ud800") },
                request with { RunId = new AgentRunId(new string('x', SessionPermissionService.OwnedIdentityLimit + 1)) },
                request with { Command = " " }, request with { WorkingDirectory = null },
                request with { WorkingDirectory = new string('x', SessionPermissionService.OwnedDirectoryLimit + 1) },
                request with { InteractionId = new string('x', SessionPermissionService.OwnedIdentityLimit + 1) },
                request with { InteractionId = " padded" }, request with { InteractionId = "bad\0id" },
                request with { WorkingDirectory = "bad\udc00" }, request with { Command = "bad\0command" },
                request with { Reason = "bad\ud800" }, request with { ApprovalId = "approval" },
                request with { Actions = [] }, request with { Network = new("host", "https") },
                request with { ProposedExecPolicyAmendment = [] }, request with { ProposedNetworkPolicyAmendments = [] },
            })
            {
                var denied = service.HandleOwnedCommandAsync(execution, invalid, CancellationToken.None);
                deliveries.Add(denied);
                Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await denied.WithinAsync(TestTime.Seconds(5))).Kind);
            }

            // A command or a reason longer than the review shows is not denied unseen: it waits, shown cut, and says so.
            foreach (var (longer, shownCommand, shownReason) in new (AgentPermissionRequest, string?, string?)[]
            {
                (request with { Command = new string('x', SessionPermissionService.OwnedCommandLimit - 1) + "\U0001f600" },
                    new string('x', SessionPermissionService.OwnedCommandLimit - 1), request.Reason),
                (request with { Reason = new string('r', SessionPermissionService.OwnedReasonLimit + 1) },
                    request.Command, new string('r', SessionPermissionService.OwnedReasonLimit)),
                (FileChange("Q:\\fixture") with { Reason = new string('r', SessionPermissionService.OwnedReasonLimit + 1) },
                    null, new string('r', SessionPermissionService.OwnedReasonLimit)),
            })
            {
                var waiting = service.HandleOwnedCommandAsync(execution, longer, CancellationToken.None);
                deliveries.Add(waiting);
                var shown = (await service.ListAsync()).Single();
                Assert.IsTrue(shown.Shortened);
                Assert.AreEqual(shownCommand, shown.Command, "Cut without splitting a character");
                Assert.AreEqual(shownReason, shown.Reason);
                Assert.IsFalse(waiting.IsCompleted);
                Assert.IsTrue(await service.ResolveAsync(shown.Handle, AgentPermissionDecisionKind.Deny));
                Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await waiting.WithinAsync(TestTime.Seconds(5))).Kind);
            }

            request = request with
            {
                Command = new string('x', SessionPermissionService.OwnedCommandLimit - 2) + "\U0001f600",
                WorkingDirectory = new string('x', SessionPermissionService.OwnedDirectoryLimit),
                Reason = new string('x', SessionPermissionService.OwnedReasonLimit),
                InteractionId = new string('x', SessionPermissionService.OwnedIdentityLimit),
            };
            // A complete file change is presented by the root it asks to write under, and carries nothing of
            // the shape of a command.
            var change = FileChange(new string('x', SessionPermissionService.OwnedDirectoryLimit));
            var changePending = service.HandleOwnedCommandAsync(execution, change, CancellationToken.None);
            deliveries.Add(changePending);
            var changeSnapshot = (await service.ListAsync()).Single();
            Assert.AreEqual("fileChange", changeSnapshot.Kind);
            Assert.AreEqual(change.GrantRoot, changeSnapshot.GrantRoot);
            Assert.AreEqual(change.Reason, changeSnapshot.Reason);
            Assert.IsNull(changeSnapshot.Command);
            Assert.IsNull(changeSnapshot.WorkingDirectory);
            Assert.IsTrue(await service.ResolveAsync(changeSnapshot.Handle, AgentPermissionDecisionKind.Deny));
            Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await changePending.WithinAsync(TestTime.Seconds(5))).Kind);

            var pending = service.HandleOwnedCommandAsync(execution, request, CancellationToken.None);
            deliveries.Add(pending);
            var snapshot = (await service.ListAsync()).Single();
            Assert.AreEqual("commandExecution", snapshot.Kind);
            Assert.AreEqual(request.Command, snapshot.Command);
            Assert.AreEqual(request.WorkingDirectory, snapshot.WorkingDirectory);
            Assert.AreEqual(request.Reason, snapshot.Reason);
            Assert.IsNull(snapshot.GrantRoot);
            Assert.IsFalse(snapshot.Shortened, "A request at the limits is shown whole");
            var handle = snapshot.Handle;
            Assert.IsFalse(await service.ResolveAsync(handle, AgentPermissionDecisionKind.AllowForSession));
            Assert.IsTrue(await service.IsPendingAsync(handle));
            Assert.IsTrue(await service.ResolveAsync(handle, AgentPermissionDecisionKind.AllowOnce));
            Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await pending.WithinAsync(TestTime.Seconds(5))).Kind);
            await service.CloseOwnedExecutionAsync(execution);
            Assert.IsFalse(await service.BindOwnedExecutionAsync(execution, Guid.NewGuid(), attachment, new ModelProviderId("test")));
        }
        finally
        {
            await CloseOwnedFixtureAsync(service, forwarding, attachment, deliveries, []);
        }
    }

    [TestMethod]
    public async Task OwnedPermission_GlobalCapacityReclaimsCompletedAttemptsAndExecutions()
    {
        var service = new SessionPermissionService();
        var forwarding = new OwnedProviderEventForwarding();
        var attachment = forwarding.RegisterAttachment("session", "handle", () => Task.CompletedTask, () => Task.CompletedTask);
        attachment.CompleteSetup();
        var deliveries = new List<Task<AgentPermissionDecision>>();
        try
        {
            var request = Request() with { WorkingDirectory = "Q:\\fixture" };
            // A runaway send: its requests wait up to the bound of a send, and its next one is denied. The other sends
            // keep their places, until the bound of the service.
            SessionPermissionService.OwnedPermissionExecution? runaway = null;
            for (var i = 0; i < SessionPermissionService.OwnedPendingLimit / SessionPermissionService.OwnedPendingPerExecutionLimit; i++)
            {
                var execution = await service.CreateOwnedExecutionAsync(Guid.NewGuid(), "session", CancellationToken.None);
                Assert.IsNotNull(execution);
                runaway ??= execution;
                Assert.IsTrue(await service.BindOwnedExecutionAsync(execution, Guid.NewGuid(), attachment, new ModelProviderId("test")));
                for (var j = 0; j < SessionPermissionService.OwnedPendingPerExecutionLimit; j++)
                    deliveries.Add(service.HandleOwnedCommandAsync(execution, request, CancellationToken.None));
                if (i > 0) continue;
                var beyond = service.HandleOwnedCommandAsync(execution, request, CancellationToken.None);
                deliveries.Add(beyond);
                Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await beyond.WithinAsync(TestTime.Seconds(5))).Kind);
            }
            Assert.AreEqual(SessionPermissionService.OwnedPendingLimit, (await service.ListAsync()).Count);
            var extra = await service.CreateOwnedExecutionAsync(Guid.NewGuid(), "session", CancellationToken.None);
            Assert.IsNotNull(extra);
            Assert.IsTrue(await service.BindOwnedExecutionAsync(extra, Guid.NewGuid(), attachment, new ModelProviderId("test")));
            var denied = service.HandleOwnedCommandAsync(extra, request, CancellationToken.None);
            deliveries.Add(denied);
            Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await denied.WithinAsync(TestTime.Seconds(5))).Kind);
            await service.CloseOwnedExecutionAsync(runaway!);
            var reclaimed = service.HandleOwnedCommandAsync(extra, request, CancellationToken.None);
            deliveries.Add(reclaimed);
            Assert.AreEqual(SessionPermissionService.OwnedPendingLimit - SessionPermissionService.OwnedPendingPerExecutionLimit + 1,
                (await service.ListAsync()).Count);
            await service.CloseOwnedExecutionAsync(extra);
            Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await reclaimed.WithinAsync(TestTime.Seconds(5))).Kind);
            // Individually closed records do not exhaust the live execution cap or need tombstones.
            for (var i = 0; i < SessionPermissionService.OwnedExecutionLimit * 2; i++)
            {
                var execution = await service.CreateOwnedExecutionAsync(Guid.NewGuid(), "session", CancellationToken.None);
                Assert.IsNotNull(execution);
                await service.CloseOwnedExecutionAsync(execution);
            }
        }
        finally
        {
            await CloseOwnedFixtureAsync(service, forwarding, attachment, deliveries, []);
        }
    }

    [TestMethod]
    public async Task OwnedPermission_AssociationAndCancellationResolutionOrderingAreAuthoritative()
    {
        var service = new SessionPermissionService();
        await using var other = new SessionPermissionService();
        var forwarding = new OwnedProviderEventForwarding();
        var attachment = forwarding.RegisterAttachment("session", "handle", () => Task.CompletedTask, () => Task.CompletedTask);
        attachment.CompleteSetup();
        var deliveries = new List<Task<AgentPermissionDecision>>();
        var cancellations = new List<CancellationTokenSource>();
        try
        {
            Assert.IsNull(await service.CreateOwnedExecutionAsync(Guid.Empty, "session", CancellationToken.None));
            Assert.IsNull(await service.CreateOwnedExecutionAsync(Guid.NewGuid(), "bad\ud800", CancellationToken.None));
            for (var i = 0; i < 12; i++)
            {
                var cancellation = new CancellationTokenSource();
                cancellations.Add(cancellation);
                var execution = await service.CreateOwnedExecutionAsync(Guid.NewGuid(), "session", cancellation.Token);
                Assert.IsNotNull(execution);
                Assert.IsNull(await service.CreateOwnedExecutionAsync(execution.OperationId, "session", cancellation.Token));
                Assert.IsFalse(await other.BindOwnedExecutionAsync(execution, Guid.NewGuid(), attachment, new ModelProviderId("test")));
                Assert.IsTrue(await service.BindOwnedExecutionAsync(execution, Guid.NewGuid(), attachment, new ModelProviderId("test")));
                Assert.IsFalse(await service.BindOwnedExecutionAsync(execution, Guid.NewGuid(), attachment, new ModelProviderId("test")));
                var request = Request() with { RunId = null, WorkingDirectory = "Q:\\fixture", Command = "inert \U0001f600" };
                var wrongOwner = other.HandleOwnedCommandAsync(execution, request, CancellationToken.None);
                deliveries.Add(wrongOwner);
                Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await wrongOwner.WithinAsync(TestTime.Seconds(5))).Kind);
                var pending = service.HandleOwnedCommandAsync(execution, request, CancellationToken.None);
                deliveries.Add(pending);
                var handle = (await service.ListAsync()).Single().Handle;
                Assert.IsFalse(await service.ResolveAsync(handle with { AttemptId = Guid.NewGuid() }, AgentPermissionDecisionKind.AllowOnce));
                if (i % 3 == 0) cancellation.Cancel();
                var response = service.ResolveAsync(handle, AgentPermissionDecisionKind.AllowOnce).AsTask();
                if (i % 3 == 1) Assert.IsTrue(await response); // Accepted before invalidation remains accepted.
                cancellation.Cancel(); // Other iterations race cancellation against the queued response.
                var accepted = await response;
                if (i % 3 == 0) Assert.IsFalse(accepted);
                await service.CloseOwnedExecutionAsync(execution);
                Assert.AreEqual(accepted ? AgentPermissionDecisionKind.AllowOnce : AgentPermissionDecisionKind.Cancel,
                    (await pending.WithinAsync(TestTime.Seconds(5))).Kind);
                Assert.IsFalse(await service.ResolveAsync(handle, AgentPermissionDecisionKind.AllowOnce));
                var late = service.HandleOwnedCommandAsync(execution, request, CancellationToken.None);
                deliveries.Add(late);
                Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await late.WithinAsync(TestTime.Seconds(5))).Kind);
            }
        }
        finally
        {
            await CloseOwnedFixtureAsync(service, forwarding, attachment, deliveries, cancellations);
        }
    }

    [TestMethod]
    public async Task OwnedPermission_CapacityAndCancellationReleaseBookkeeping()
    {
        var service = new SessionPermissionService();
        var forwarding = new OwnedProviderEventForwarding();
        var attachment = forwarding.RegisterAttachment("session", "handle", () => Task.CompletedTask, () => Task.CompletedTask);
        attachment.CompleteSetup();
        var cancellation = new CancellationTokenSource();
        var deliveries = new List<Task<AgentPermissionDecision>>();
        try
        {
            var executions = new List<SessionPermissionService.OwnedPermissionExecution>();
            for (var i = 0; i < SessionPermissionService.OwnedExecutionLimit; i++)
            {
                var execution = await service.CreateOwnedExecutionAsync(Guid.NewGuid(), "session", cancellation.Token);
                Assert.IsNotNull(execution);
                executions.Add(execution);
            }
            Assert.IsNull(await service.CreateOwnedExecutionAsync(Guid.NewGuid(), "session", cancellation.Token));
            var first = executions[0];
            Assert.IsTrue(await service.BindOwnedExecutionAsync(first, Guid.NewGuid(), attachment, new ModelProviderId("test")));
            for (var i = 0; i < 4; i++)
                deliveries.Add(service.HandleOwnedCommandAsync(first, Request() with { WorkingDirectory = "Q:\\fixture" }, CancellationToken.None));
            var handles = (await service.ListAsync()).Select(snapshot => snapshot.Handle).ToArray();
            cancellation.Cancel();
            foreach (var handle in handles)
                Assert.IsFalse(await service.ResolveAsync(handle, AgentPermissionDecisionKind.AllowOnce));
            await service.CloseOwnedAdmissionAsync();
            await Task.WhenAll(deliveries).WithinAsync(TestTime.Seconds(5));
            Assert.AreEqual(0, (await service.ListAsync()).Count);
            Assert.IsNull(await service.CreateOwnedExecutionAsync(Guid.NewGuid(), "session", CancellationToken.None));
            // Closing owned admission must not dispose or change trusted TUI registration.
            var tui = await service.RegisterAsync("session", Request(), true, CancellationToken.None);
            Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await tui.Completion).Kind);
        }
        finally
        {
            await CloseOwnedFixtureAsync(service, forwarding, attachment, deliveries, [cancellation]);
        }
    }

    // An agent makes several calls at once and each one asks, as Claude Code does: one send has more requests than the
    // window of the card. None is denied unseen: they all wait, the window lists the oldest four, and each answer brings
    // the next one in, in the order they came, also after requests answered before them.
    [TestMethod]
    public async Task OwnedPermission_RequestsOfOneSendBeyondTheWindowWaitAndComeInTheirTurn()
    {
        var service = new SessionPermissionService();
        var forwarding = new OwnedProviderEventForwarding();
        var attachment = forwarding.RegisterAttachment("session", "handle", () => Task.CompletedTask, () => Task.CompletedTask);
        attachment.CompleteSetup();
        var deliveries = new List<Task<AgentPermissionDecision>>();
        try
        {
            var execution = await service.CreateOwnedExecutionAsync(Guid.NewGuid(), "session", CancellationToken.None);
            Assert.IsNotNull(execution);
            Assert.IsTrue(await service.BindOwnedExecutionAsync(execution, Guid.NewGuid(), attachment, new ModelProviderId("test")));
            AgentCommandPermissionRequest Command(string command) => Request() with { Command = command, WorkingDirectory = "Q:\\fixture" };
            foreach (var earlier in new[] { "earlier 1", "earlier 2" })
            {
                var answered = service.HandleOwnedCommandAsync(execution, Command(earlier), CancellationToken.None);
                deliveries.Add(answered);
                var handle = (await service.ListOwnedCommandsAsync("session", default)).Entries.Single().Handle;
                Assert.IsTrue(await service.ResolveOwnedCommandAsync(handle, AgentPermissionDecisionKind.AllowOnce, default));
                Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await answered.WithinAsync(TestTime.Seconds(5))).Kind);
            }

            var commands = Enumerable.Range(1, 7).Select(static i => $"call {i}").ToList();
            var waiting = commands.Select(command => service.HandleOwnedCommandAsync(execution, Command(command), CancellationToken.None)).ToList();
            deliveries.AddRange(waiting);
            Assert.AreEqual(commands.Count, (await service.ListAsync()).Count, "Every request of the send waits for the user.");
            Assert.IsFalse(waiting.Any(static delivery => delivery.IsCompleted));
            for (var i = 0; i < commands.Count; i++)
            {
                var page = await service.ListOwnedCommandsAsync("session", default);
                CollectionAssert.AreEqual(commands.Skip(i).Take(4).ToArray(), page.Entries.Select(static entry => entry.Request.Command).ToArray());
                Assert.AreEqual(commands.Count - i > 4, page.HasMore);
                var decision = i % 2 == 0 ? AgentPermissionDecisionKind.AllowOnce : AgentPermissionDecisionKind.Deny;
                Assert.IsTrue(await service.ResolveOwnedCommandAsync(page.Entries[0].Handle, decision, default));
                Assert.AreEqual(decision, (await waiting[i].WithinAsync(TestTime.Seconds(5))).Kind);
                if (i is not (0 or 2)) continue;
                // A request that comes while older ones wait takes the place of an answered one, and still comes last.
                commands.Add($"late call {i}");
                waiting.Add(service.HandleOwnedCommandAsync(execution, Command(commands[^1]), CancellationToken.None));
                deliveries.Add(waiting[^1]);
            }
            Assert.AreEqual(0, (await service.ListOwnedCommandsAsync("session", default)).Entries.Count);
        }
        finally { await CloseOwnedFixtureAsync(service, forwarding, attachment, deliveries, []); }
    }

    [TestMethod]
    public async Task OwnedReview_WindowIsBoundedSelectedAndExcludesTrustedRegistrations()
    {
        var service = new SessionPermissionService();
        var forwarding = new OwnedProviderEventForwarding();
        var attachment = forwarding.RegisterAttachment("session", "handle", () => Task.CompletedTask, () => Task.CompletedTask);
        attachment.CompleteSetup();
        var deliveries = new List<Task<AgentPermissionDecision>>();
        try
        {
            var trusted = await service.RegisterAsync("session", Request(), false, CancellationToken.None);
            deliveries.Add(trusted.Completion);
            for (var i = 0; i < 2; i++)
            {
                var execution = await service.CreateOwnedExecutionAsync(Guid.NewGuid(), "session", CancellationToken.None);
                Assert.IsNotNull(execution);
                Assert.IsTrue(await service.BindOwnedExecutionAsync(execution, Guid.NewGuid(), attachment, new ModelProviderId("test")));
                for (var j = 0; j < 4; j++)
                    deliveries.Add(service.HandleOwnedCommandAsync(execution, Request() with { WorkingDirectory = "Q:\\fixture" }, CancellationToken.None));
            }
            Assert.AreEqual(0, (await service.ListOwnedCommandsAsync("other", default)).Entries.Count);
            var page = await service.ListOwnedCommandsAsync("session", default);
            Assert.AreEqual(4, page.Entries.Count);
            Assert.IsTrue(page.HasMore);
            Assert.IsFalse(page.Entries.Any(entry => entry.Handle.Attempt == trusted.Snapshot.Handle));
            foreach (var entry in page.Entries)
            {
                Assert.AreEqual(entry.Request.Handle, entry.Handle.Attempt);
                Assert.IsTrue(await service.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.Deny, default));
            }
            var next = await service.ListOwnedCommandsAsync("session", default);
            Assert.AreEqual(4, next.Entries.Count);
            Assert.IsFalse(next.HasMore);
            Assert.IsFalse(next.Entries.Any(entry => page.Entries.Contains(entry)));
            Assert.IsTrue(await service.IsPendingAsync(trusted.Snapshot.Handle));
            Assert.IsFalse(await service.ResolveOwnedCommandAsync(next.Entries[0].Handle with { Attempt = trusted.Snapshot.Handle }, AgentPermissionDecisionKind.AllowOnce, default));
            // The existing trusted TUI policy remains independent of the renderer route.
            Assert.IsTrue(await service.ResolveAsync(trusted.Snapshot.Handle, AgentPermissionDecisionKind.AllowForSession));
        }
        finally { await CloseOwnedFixtureAsync(service, forwarding, attachment, deliveries, []); }
    }

    [TestMethod]
    public async Task OwnedReview_ExactBindingDecisionAndReplayAreMailboxAuthoritative()
    {
        var service = new SessionPermissionService();
        var forwarding = new OwnedProviderEventForwarding();
        var attachment = forwarding.RegisterAttachment("session", "handle", () => Task.CompletedTask, () => Task.CompletedTask);
        attachment.CompleteSetup();
        var deliveries = new List<Task<AgentPermissionDecision>>();
        try
        {
            var execution = await service.CreateOwnedExecutionAsync(Guid.NewGuid(), "session", CancellationToken.None);
            Assert.IsNotNull(execution);
            Assert.IsTrue(await service.BindOwnedExecutionAsync(execution, Guid.NewGuid(), attachment, new ModelProviderId("test")));
            foreach (var runId in new AgentRunId?[] { null, new("run") })
            foreach (var decision in new[] { AgentPermissionDecisionKind.AllowOnce, AgentPermissionDecisionKind.Deny, AgentPermissionDecisionKind.Cancel })
            {
                var delivery = service.HandleOwnedCommandAsync(execution, Request() with { RunId = runId, WorkingDirectory = "Q:\\fixture" }, default);
                deliveries.Add(delivery);
                var handle = (await service.ListOwnedCommandsAsync("session", default)).Entries.Single().Handle;
                foreach (var wrong in new[] { handle with { OperationId = Guid.NewGuid() }, handle with { RuntimeInstanceId = Guid.NewGuid() },
                    handle with { AttachmentGeneration = handle.AttachmentGeneration + 1 }, handle with { Attempt = handle.Attempt with { SessionId = "other" } },
                    handle with { Attempt = handle.Attempt with { RunId = "wrong-run" } }, handle with { Attempt = handle.Attempt with { InteractionId = "other" } },
                    handle with { Attempt = handle.Attempt with { AttemptId = Guid.NewGuid() } } })
                    Assert.IsFalse(await service.ResolveOwnedCommandAsync(wrong, AgentPermissionDecisionKind.AllowOnce, default));
                Assert.IsFalse(await service.ResolveOwnedCommandAsync(handle, AgentPermissionDecisionKind.AllowForSession, default));
                Assert.IsFalse(await service.ResolveOwnedCommandAsync(handle, (AgentPermissionDecisionKind)999, default));
                Assert.IsTrue(await service.ResolveOwnedCommandAsync(handle, decision, default));
                Assert.IsFalse(await service.ResolveOwnedCommandAsync(handle, decision, default));
                Assert.AreEqual(decision, (await delivery.WithinAsync(TestTime.Seconds(5))).Kind);
            }
            var closing = service.HandleOwnedCommandAsync(execution, Request() with { WorkingDirectory = "Q:\\fixture" }, default);
            deliveries.Add(closing);
            var stale = (await service.ListOwnedCommandsAsync("session", default)).Entries.Single().Handle;
            await service.InvalidateOwnedOperationAsync(execution.OperationId);
            Assert.IsFalse(await service.ResolveOwnedCommandAsync(stale, AgentPermissionDecisionKind.AllowOnce, default));
            Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await closing.WithinAsync(TestTime.Seconds(5))).Kind);
            Assert.AreEqual(0, (await service.ListOwnedCommandsAsync("session", default)).Entries.Count);
        }
        finally { await CloseOwnedFixtureAsync(service, forwarding, attachment, deliveries, []); }
    }

    [TestMethod]
    public async Task OwnedReview_CancellationAndExecutionClosureInvalidateReturnedWindows()
    {
        var service = new SessionPermissionService();
        var forwarding = new OwnedProviderEventForwarding();
        var attachment = forwarding.RegisterAttachment("session", "handle", () => Task.CompletedTask, () => Task.CompletedTask);
        attachment.CompleteSetup();
        var deliveries = new List<Task<AgentPermissionDecision>>();
        var cancellation = new CancellationTokenSource();
        try
        {
            foreach (var identity in new[] { "", " padded ", "bad\ud800", "bad\n", new string('x', 129) })
                Assert.Throws<ArgumentException>(() => service.ListOwnedCommandsAsync(identity, default));
            var execution = await service.CreateOwnedExecutionAsync(Guid.NewGuid(), "session", cancellation.Token);
            Assert.IsNotNull(execution);
            Assert.IsTrue(await service.BindOwnedExecutionAsync(execution, Guid.NewGuid(), attachment, new ModelProviderId("test")));
            var delivery = service.HandleOwnedCommandAsync(execution, Request() with { WorkingDirectory = "Q:\\fixture" }, default);
            deliveries.Add(delivery);
            var handle = (await service.ListOwnedCommandsAsync("session", default)).Entries.Single().Handle;
            Assert.Throws<OperationCanceledException>(() => service.ListOwnedCommandsAsync("session", new CancellationToken(true)));
            Assert.Throws<OperationCanceledException>(() => service.ResolveOwnedCommandAsync(handle, AgentPermissionDecisionKind.AllowOnce, new CancellationToken(true)));
            Assert.IsTrue(await service.IsPendingAsync(handle.Attempt)); // Canceling an RPC is not a permission Cancel.
            cancellation.Cancel();
            Assert.IsFalse(await service.ResolveOwnedCommandAsync(handle, AgentPermissionDecisionKind.AllowOnce, default));
            Assert.AreEqual(0, (await service.ListOwnedCommandsAsync("session", default)).Entries.Count);
            await service.CloseOwnedExecutionAsync(execution);
            Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await delivery.WithinAsync(TestTime.Seconds(5))).Kind);
            Assert.IsFalse(await service.ResolveOwnedCommandAsync(handle, AgentPermissionDecisionKind.Cancel, default));
        }
        finally { await CloseOwnedFixtureAsync(service, forwarding, attachment, deliveries, [cancellation]); }
        Assert.AreEqual(0, (await service.ListOwnedCommandsAsync("session", default)).Entries.Count);
    }

    private static async Task CloseOwnedFixtureAsync(SessionPermissionService service, OwnedProviderEventForwarding forwarding,
        OwnedProviderEventForwarding.Attachment attachment, List<Task<AgentPermissionDecision>> deliveries, IReadOnlyList<CancellationTokenSource> sources)
    {
        var disposal = service.DisposeAsync().AsTask();
        var completion = Task.WhenAll(deliveries.Cast<Task>().Append(disposal));
        Task? retirement = null;
        try
        {
            await completion.WithinAsync(TestTime.Seconds(5));
            retirement = forwarding.RetireAsync(attachment);
            await retirement.WithinAsync(TestTime.Seconds(5));
            foreach (var source in sources) source.Dispose();
        }
        catch (Exception error)
        {
            // Failed/timed-out cleanup is not permission to release sources or lose the original work.
            error.Data["RetainedOwnedPermissionFixture"] = new { service, forwarding, attachment, deliveries, sources, disposal, completion, retirement };
            throw;
        }
    }
}
