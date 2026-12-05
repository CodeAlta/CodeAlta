using CodeAlta.Agent;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

/// <summary>Mailbox-only run binding fixtures; no host, store, provider or tool is created.</summary>
[TestClass]
public sealed class SessionOwnedRunBindingTests
{
    [TestMethod]
    public Task OwnedRunBinding_IsOneTimeAndDoesNotCancelUnrelatedExecution() => Fixture.Run(async f =>
    {
        var first = await f.CreateExecution();
        var second = await f.CreateExecution();
        var a = f.NewSource();
        var b = f.NewSource();
        Assert.IsTrue(await f.Wait(f.Permissions.BindOwnedRunAsync(first, new("a"), a.Token).AsTask()));
        Assert.IsFalse(await f.Wait(f.Permissions.BindOwnedRunAsync(first, new("b"), b.Token).AsTask()));
        Assert.IsTrue(await f.Wait(f.Permissions.BindOwnedRunAsync(second, new("b"), b.Token).AsTask()));
        var firstCallback = f.Permissions.CreateOwnedCommandHandler(first);
        var secondCallback = f.Permissions.CreateOwnedCommandHandler(second);
        var wrong = f.Keep(firstCallback(f.Request("wrong", "b"), CancellationToken.None));
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Wait(wrong)).Kind);
        var pendingA = f.Keep(firstCallback(f.Request("first", null), CancellationToken.None));
        var pendingB = f.Keep(secondCallback(f.Request("second", "b"), CancellationToken.None));
        var page = await f.Wait(f.Permissions.ListOwnedCommandsAsync("session", CancellationToken.None).AsTask());
        Assert.HasCount(2, page.Entries);
        var handleA = page.Entries.Single(entry => entry.Handle.OperationId == first.OperationId).Handle;
        var handleB = page.Entries.Single(entry => entry.Handle.OperationId == second.OperationId).Handle;
        var cancelA = f.Keep(a.CancelAsync());
        Assert.IsFalse(await f.Wait(f.Permissions.ResolveOwnedCommandAsync(handleA, AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask()));
        await f.Wait(cancelA);
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await f.Wait(pendingA)).Kind);
        Assert.IsFalse(pendingB.IsCompleted);
        Assert.IsTrue(await f.Wait(f.Permissions.ResolveOwnedCommandAsync(handleB, AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Wait(pendingB)).Kind);
        await f.Wait(f.Permissions.CloseOwnedExecutionAsync(first));
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Wait(f.Keep(firstCallback(f.Request("late", "a"), CancellationToken.None)))).Kind);
        await f.Wait(f.Keep(b.CancelAsync()));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Wait(pendingB)).Kind);
    });

    [TestMethod]
    public Task OwnedRunBinding_RejectsUnattachedClosedAndAlreadyCancelledBindings() => Fixture.Run(async f =>
    {
        var token = f.NewSource();
        var execution = await f.Wait(f.Permissions.CreateOwnedExecutionAsync(Guid.NewGuid(), "session", CancellationToken.None).AsTask());
        Assert.IsNotNull(execution);
        Assert.IsFalse(await f.Wait(f.Permissions.BindOwnedRunAsync(execution, new("run"), token.Token).AsTask()));
        var attached = await f.CreateExecution();
        await f.Wait(f.Keep(token.CancelAsync()));
        Assert.IsFalse(await f.Wait(f.Permissions.BindOwnedRunAsync(attached, new("run"), token.Token).AsTask()));
        await f.Wait(f.Permissions.CloseOwnedExecutionAsync(attached));
        var fresh = f.NewSource();
        Assert.IsFalse(await f.Wait(f.Permissions.BindOwnedRunAsync(attached, new("run"), fresh.Token).AsTask()));
    });

    [TestMethod]
    public Task OwnedReview_PresentsAFileChangeByItsRoot_AndStillRefusesWhatItCannotShowWhole() => Fixture.Run(async f =>
    {
        var execution = await f.CreateExecution();
        var callback = f.Permissions.CreateOwnedCommandHandler(execution);

        // A file change is reviewed like a command: it carries the root it asks to write under, and nothing of
        // the shape of a command.
        var pending = f.Keep(callback(f.FileChange("edit", "inert-directory"), CancellationToken.None));
        var entry = (await f.Wait(f.Permissions.ListOwnedCommandsAsync("session", CancellationToken.None).AsTask())).Entries.Single();
        Assert.AreEqual("fileChange", entry.Request.Kind);
        Assert.AreEqual("inert-directory", entry.Request.GrantRoot);
        Assert.IsNull(entry.Request.Command);
        Assert.IsNull(entry.Request.WorkingDirectory);
        Assert.IsTrue(await f.Wait(f.Permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Wait(pending)).Kind);

        // A file change that does not say where it would write is not presented, and a command that carries
        // more than the review shows whole is still refused rather than shown as less than it is.
        Assert.AreEqual(AgentPermissionDecisionKind.Deny,
            (await f.Wait(f.Keep(callback(f.FileChange("rootless", null), CancellationToken.None)))).Kind);
        Assert.AreEqual(AgentPermissionDecisionKind.Deny,
            (await f.Wait(f.Keep(callback(f.Request("rich", null) with { ProposedExecPolicyAmendment = ["inert"] }, CancellationToken.None)))).Kind);
    });

    [TestMethod]
    public Task OwnedPermission_KeepsTheApprovalPolicyItsSendStartedWith() => Fixture.Run(async f =>
    {
        // The user turns the review on and off while the host runs: the next send follows, with no restart, and
        // a send that runs keeps what it started with. These executions review nothing, so the automatic-approval
        // policy alone answers each request.
        f.AutoApprove = true;
        var started = f.Permissions.CreateOwnedCommandHandler(await f.CreateExecution(reviewCommands: false));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce,
            (await f.Wait(f.Keep(started(f.Request("approved", null), CancellationToken.None)))).Kind);

        f.AutoApprove = false;
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce,
            (await f.Wait(f.Keep(started(f.Request("still-approved", null), CancellationToken.None)))).Kind,
            "A send that started unreviewed is not denied when the review is turned on: it is approved until it ends.");
        var next = f.Permissions.CreateOwnedCommandHandler(await f.CreateExecution(reviewCommands: false));
        Assert.AreEqual(AgentPermissionDecisionKind.Deny,
            (await f.Wait(f.Keep(next(f.Request("refused", null), CancellationToken.None)))).Kind);
    });

    [TestMethod]
    public Task OwnedPermission_OfASendWithoutExecution_KeepsTheApprovalPolicyItStartedWith() => Fixture.Run(async f =>
    {
        // A send that reviews nothing and asks the user nothing has no owned execution: its default decision is
        // fixed when it starts all the same, so turning the review on while it runs does not deny what it does.
        f.AutoApprove = true;
        var started = f.Permissions.CreateSendDefaultPermissionHandler(null);
        f.AutoApprove = false;
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce,
            (await f.Wait(f.Keep(started(f.Request("still-approved", null), CancellationToken.None)))).Kind);
        Assert.AreEqual(AgentPermissionDecisionKind.Deny,
            (await f.Wait(f.Keep(f.Permissions.CreateSendDefaultPermissionHandler(null)(f.Request("refused", null), CancellationToken.None)))).Kind);
        // The policy of a session the send started with decides over the host.
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce,
            (await f.Wait(f.Keep(f.Permissions.CreateSendDefaultPermissionHandler(SessionPermissionPolicy.Approve)(f.Request("bypassed", null), CancellationToken.None)))).Kind);
    });

    [TestMethod]
    public Task GrantWaiting_AllowsWhatTheNewPolicyGrants_OfItsSessionOnly_AndNeverAQuestionToTheUser() => Fixture.Run(async f =>
    {
        // Two sessions with a mode of their own, which asks first. The first has two commands, a file change and a
        // question that wait for the user; the second has a command that waits.
        f.Permissions.SessionPolicy = static _ => SessionPermissionPolicy.Review;
        var run = f.NewSource();
        var execution = await f.CreateExecution(SessionPermissionPolicy.Review, enableUserInput: true, "session");
        Assert.IsTrue(await f.Wait(f.Permissions.BindOwnedRunAsync(execution, new("run"), run.Token).AsTask()));
        var other = await f.CreateExecution(SessionPermissionPolicy.Review, enableUserInput: false, "other");
        var callback = f.Permissions.CreateOwnedCommandHandler(execution);
        var command = f.Keep(callback(f.Request("command", null), CancellationToken.None));
        var change = f.Keep(callback(f.FileChange("change", "inert-directory"), CancellationToken.None));
        var managed = f.Keep(callback(f.FileChange("managed", "inert-directory") with { RequiresUserDecision = true }, CancellationToken.None));
        var refused = f.Keep(callback(f.Request("refused", null), CancellationToken.None));
        var foreign = f.Keep(f.Permissions.CreateOwnedCommandHandler(other)(f.Request("foreign", null) with { SessionId = "other" }, CancellationToken.None));
        var question = f.Permissions.CreateOwnedUserInputHandler(execution)(
            new AgentUserInputRequest(new("inert"), "session", DateTimeOffset.UtcNow, null, "question",
                new AgentUserInputForm([new("Q", "Question", Options: [new("yes"), new("no")], AllowFreeform: false)])), CancellationToken.None);
        var waiting = (await f.Wait(f.Permissions.ListOwnedCommandsAsync("session", CancellationToken.None).AsTask())).Entries;
        Assert.HasCount(4, waiting);
        var form = (await f.Wait(f.Permissions.ListOwnedUserInputsAsync("session", CancellationToken.None).AsTask())).Entries.Single();

        // The user refuses one request before the mode changes: the change does not answer it a second time.
        Assert.IsTrue(await f.Wait(f.Permissions.ResolveOwnedCommandAsync(
            waiting.Single(static entry => entry.Handle.Attempt.InteractionId == "refused").Handle, AgentPermissionDecisionKind.Deny, CancellationToken.None).AsTask()));

        // Accept edits allows the file change that waits and no command; a mode that asks allows nothing.
        Assert.AreEqual(1, await f.Wait(f.Permissions.GrantWaitingOwnedAsync("session", SessionPermissionPolicy.AcceptEdits).AsTask()));
        var allowedChange = await f.Wait(change);
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, allowedChange.Kind);
        Assert.AreEqual(AgentPermissionDecisionSource.Policy, allowedChange.Source);
        Assert.AreEqual(0, await f.Wait(f.Permissions.GrantWaitingOwnedAsync("session", SessionPermissionPolicy.Review).AsTask()));
        Assert.IsFalse(command.IsCompleted);

        // Bypass allows the command that waits: not the one the user refused, not the request of the other session,
        // and not the question, which only the user answers.
        Assert.AreEqual(1, await f.Wait(f.Permissions.GrantWaitingOwnedAsync("session", SessionPermissionPolicy.Approve).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Wait(command)).Kind);
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Wait(refused)).Kind);
        Assert.HasCount(1, (await f.Wait(f.Permissions.ListOwnedCommandsAsync("other", CancellationToken.None).AsTask())).Entries);
        Assert.IsFalse(foreign.IsCompleted);
        Assert.IsFalse(managed.IsCompleted, "Changing the session policy cannot answer a provider-required human review.");
        Assert.IsTrue(await f.Wait(f.Permissions.ResolveOwnedCommandAsync(
            waiting.Single(static entry => entry.Handle.Attempt.InteractionId == "managed").Handle, AgentPermissionDecisionKind.Deny, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionSource.User, (await f.Wait(managed)).Source);
        Assert.AreEqual(form, (await f.Wait(f.Permissions.ListOwnedUserInputsAsync("session", CancellationToken.None).AsTask())).Entries.Single());
        Assert.IsFalse(question.IsCompleted);

        Assert.IsTrue(await f.Wait(f.Permissions.CancelOwnedUserInputAsync(form.Handle, CancellationToken.None).AsTask()));
        await Assert.ThrowsAsync<OperationCanceledException>(() => question.WithinAsync(TestTime.Seconds(5)));
    });

    [TestMethod]
    public Task CommandOutsideTheSandbox_WaitsForTheUserInEveryMode() => Fixture.Run(async f =>
    {
        // Bypass, and a host that approves by itself: a command of the session would be allowed at once.
        f.AutoApprove = true;
        f.Permissions.SessionPolicy = static _ => SessionPermissionPolicy.Approve;
        f.Permissions.SessionReviewTarget = id => id == "session" ? new(Guid.NewGuid(), f.SessionAttachment, new("inert")) : null;
        var outside = f.Request("outside", null) with { OutsideSandbox = true };

        var asked = f.Keep(f.Permissions.OwnedDefaultPermissionHandler(outside, CancellationToken.None));
        var entry = await f.WaitForOwned("session");

        Assert.IsTrue(entry.Request.OutsideSandbox, "the card says the command leaves the sandbox");
        Assert.AreEqual(0, await f.Wait(f.Permissions.GrantWaitingOwnedAsync("session", SessionPermissionPolicy.Approve).AsTask()), "a change of the mode answers nothing of it");
        Assert.IsFalse(asked.IsCompleted);
        Assert.IsTrue(await f.Wait(f.Permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Wait(asked)).Kind);
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Wait(f.Permissions.OwnedDefaultPermissionHandler(f.Request("inside", null), CancellationToken.None))).Kind,
            "a command in the sandbox follows the mode");
    });

    [TestMethod]
    public Task SkillRequest_WaitsForTheUserInEveryMode_AndOnlyACheckableSkillIsAllowedFromNowOn() => Fixture.Run(async f =>
    {
        // Bypass, and a host that approves by itself: a command of the session would be allowed at once.
        f.AutoApprove = true;
        f.Permissions.SessionPolicy = static _ => SessionPermissionPolicy.Approve;
        f.Permissions.SessionReviewTarget = id => id == "session" ? new(Guid.NewGuid(), f.SessionAttachment, new("inert")) : null;
        var skill = new AgentSkillPermissionRequest(new("asked-by-a-command"), "unset", DateTimeOffset.UtcNow, null, "load",
            "billing", "refunds", "skill://acme/billing/refunds/SKILL.md", 2, 233, Dynamic: false);

        var asked = f.Keep(f.Permissions.RequestForSessionAsync("session", skill, CancellationToken.None));
        var entry = await f.WaitForOwned("session");

        Assert.AreEqual(AgentSkillPermissionRequest.SkillKind, entry.Request.Kind);
        Assert.AreEqual(new SessionPermissionSkill("billing", "refunds", "skill://acme/billing/refunds/SKILL.md", 2, 233, false), entry.Request.Skill);
        // The request has the session and its provider, whatever the command gave it.
        Assert.AreEqual("inert", entry.Request.ProviderId.Value);
        // A change of the mode answers nothing of it.
        Assert.AreEqual(0, await f.Wait(f.Permissions.GrantWaitingOwnedAsync("session", SessionPermissionPolicy.Approve).AsTask()));
        Assert.IsFalse(asked.IsCompleted);
        Assert.IsTrue(await f.Wait(f.Permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.AllowAlways, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowAlways, (await f.Wait(asked)).Kind);

        // A skill its server generates can be allowed once only.
        var dynamic = f.Keep(f.Permissions.RequestForSessionAsync("session", skill with { InteractionId = "dynamic", FileCount = 0, TotalBytes = 0, Dynamic = true }, CancellationToken.None));
        var dynamicEntry = await f.WaitForOwned("session");
        Assert.IsFalse(await f.Wait(f.Permissions.ResolveOwnedCommandAsync(dynamicEntry.Handle, AgentPermissionDecisionKind.AllowAlways, CancellationToken.None).AsTask()));
        Assert.IsTrue(await f.Wait(f.Permissions.ResolveOwnedCommandAsync(dynamicEntry.Handle, AgentPermissionDecisionKind.Deny, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Wait(dynamic)).Kind);

        // Nor is a command allowed from now on.
        var execution = await f.CreateExecution();
        var command = f.Keep(f.Permissions.CreateOwnedCommandHandler(execution)(f.Request("command", null), CancellationToken.None));
        var commandEntry = await f.WaitForOwned("session");
        Assert.IsFalse(await f.Wait(f.Permissions.ResolveOwnedCommandAsync(commandEntry.Handle, AgentPermissionDecisionKind.AllowAlways, CancellationToken.None).AsTask()));
        Assert.IsTrue(await f.Wait(f.Permissions.ResolveOwnedCommandAsync(commandEntry.Handle, AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask()));
        await f.Wait(command);

        // A session that cannot be asked has it denied, and so does a default that would approve by itself.
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Wait(f.Permissions.RequestForSessionAsync("nobody", skill, CancellationToken.None))).Kind);
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Wait(f.Permissions.OwnedDefaultPermissionHandler(skill with { SessionId = "session" }, CancellationToken.None))).Kind);
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Wait(f.Permissions.CreateSendDefaultPermissionHandler(null)(skill, CancellationToken.None))).Kind);
        // A frontend that registers it never has it approved for the user.
        var registration = await f.Wait(f.Permissions.RegisterAsync("session", skill with { InteractionId = "registered" }, autoApprove: true, CancellationToken.None));
        Assert.IsTrue(registration.IsPending);
        Assert.IsTrue(await f.Wait(f.Permissions.ResolveAsync(registration.Snapshot.Handle, AgentPermissionDecisionKind.Deny).AsTask()));
        await f.Wait(registration.Completion);
    });

    private sealed class Fixture
    {
        private readonly object _gate = new();
        private readonly List<Task> _work = [];
        private readonly List<CancellationTokenSource> _sources = [];
        private readonly List<Exception> _failures = [];
        private Task? _lifetime;
        /// <summary>The host's automatic-approval policy, read again for every request.</summary>
        internal bool AutoApprove { get; set; }
        internal SessionPermissionService Permissions { get; }
        private readonly OwnedProviderEventForwarding.Attachment _attachment = new(new OwnedProviderEventForwarding(), 1,
            new("session", "inert-handle"), static () => Task.CompletedTask, static () => Task.CompletedTask);
        private readonly OwnedProviderEventForwarding.Attachment _otherAttachment = new(new OwnedProviderEventForwarding(), 1,
            new("other", "inert-handle"), static () => Task.CompletedTask, static () => Task.CompletedTask);
        internal Fixture() => Permissions = new SessionPermissionService(() => AutoApprove);
        internal OwnedProviderEventForwarding.Attachment SessionAttachment => _attachment;
        // The one request of a session that waits for the user, once it waits.
        internal async Task<SessionOwnedPermissionSnapshot> WaitForOwned(string sessionId)
        {
            for (var attempt = 0; attempt < 500; attempt++)
            {
                var entries = (await Wait(Permissions.ListOwnedCommandsAsync(sessionId, CancellationToken.None).AsTask())).Entries;
                if (entries.Count == 1) return entries[0];
                await Task.Delay(10);
            }

            throw new AssertFailedException("No request of the session waits for the user.");
        }
        internal Task Keep(Task task) { lock (_gate) _work.Add(task); return task; }
        internal Task<T> Keep<T>(Task<T> task) { Keep((Task)task); return task; }
        internal Task Wait(Task task) => Keep(Keep(task).WithinAsync(TestTime.Seconds(5)));
        internal Task<T> Wait<T>(Task<T> task) => Keep(Keep(task).WithinAsync(TestTime.Seconds(5)));
        internal CancellationTokenSource NewSource()
        {
            var source = new CancellationTokenSource();
            lock (_gate) _sources.Add(source);
            return source;
        }
        internal Task<SessionPermissionService.OwnedPermissionExecution> CreateExecution() => CreateExecution(reviewCommands: true);
        internal async Task<SessionPermissionService.OwnedPermissionExecution> CreateExecution(bool reviewCommands)
        {
            var execution = await Wait(Permissions.CreateOwnedExecutionAsync(Guid.NewGuid(), "session", CancellationToken.None, reviewCommands, false).AsTask());
            Assert.IsNotNull(execution);
            Assert.IsTrue(await Wait(Permissions.BindOwnedExecutionAsync(execution, Guid.NewGuid(), _attachment, new("inert")).AsTask()));
            return execution;
        }
        // An execution of a session that has a mode of its own, on the attachment of that session.
        internal async Task<SessionPermissionService.OwnedPermissionExecution> CreateExecution(SessionPermissionPolicy policy, bool enableUserInput, string sessionId)
        {
            var execution = await Wait(Permissions.CreateOwnedExecutionAsync(Guid.NewGuid(), sessionId, CancellationToken.None, policy, enableUserInput).AsTask());
            Assert.IsNotNull(execution);
            Assert.IsTrue(await Wait(Permissions.BindOwnedExecutionAsync(execution, Guid.NewGuid(), sessionId == "session" ? _attachment : _otherAttachment, new("inert")).AsTask()));
            return execution;
        }
        internal AgentCommandPermissionRequest Request(string interaction, string? run) => new(new("inert"), "session", DateTimeOffset.UtcNow,
            run is null ? null : new AgentRunId(run), interaction, null, "inert text only", "inert-directory", null, "fixture", null, null, null);
        internal AgentFileChangePermissionRequest FileChange(string interaction, string? grantRoot) => new(new("inert"), "session",
            DateTimeOffset.UtcNow, null, interaction, grantRoot, "fixture");
        internal static async Task Run(Func<Fixture, Task> body)
        {
            var f = new Fixture();
            f._lifetime = f.RunOwned(body);
            try { await f._lifetime.WithinAsync(TestTime.Seconds(30)); }
            catch (Exception ex) { lock (f._gate) f._failures.Add(ex); }
            Exception[] failures;
            lock (f._gate) failures = [.. f._failures];
            if (failures.Length > 0)
            {
                var error = new AggregateException("Mailbox fixture failed; unconfirmed lifetime remains retained.", failures);
                error.Data["RetainedFixture"] = f;
                throw error;
            }
        }
        private async Task RunOwned(Func<Fixture, Task> body)
        {
            try { await body(this); }
            catch (Exception ex) { lock (_gate) _failures.Add(ex); }
            finally
            {
                CancellationTokenSource[] sources;
                lock (_gate) sources = [.. _sources];
                foreach (var source in sources) _ = Keep(source.CancelAsync());
                _ = Keep(Permissions.DisposeAsync().AsTask());
                Task[] tasks;
                lock (_gate) tasks = [.. _work];
                await Task.WhenAll(tasks.Distinct().Select(Join));
                Task[] lateTasks;
                lock (_gate) lateTasks = _work.Except(tasks).ToArray();
                await Task.WhenAll(lateTasks.Select(Join));
                foreach (var source in sources) source.Dispose();
                _attachment.Cancellation.Dispose();
                _otherAttachment.Cancellation.Dispose();
            }
        }
        private async Task Join(Task task)
        {
            try { await task.ConfigureAwait(false); }
            catch (Exception ex) { lock (_gate) _failures.Add(ex); }
        }
    }
}
