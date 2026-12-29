using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.LiveTool;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

/// <summary>Actual private queue and action ownership with inert command admission.</summary>
[TestClass]
public sealed class OwnedSessionAskServiceTests
{
    [TestMethod]
    public void ChoiceWithoutFreeform_CapturesTextAloneOrWithAnExplicitChoice()
    {
        var request = new AltaAskRequest
        {
            Questions = [new() { Title = "Decision", Question = "When?", Choices = [new() { Title = "Now" }] }],
        };
        var answer = new AltaAskAnswer { QuestionIndex = 0, FreeformText = "After review" };

        var textOnly = OwnedSessionAskTool.CaptureAnswers(request, [answer]);
        Assert.AreEqual(0, textOnly.Single().SelectedChoiceIndexes.Count);
        var markdown = AltaAskAnswerMarkdownFormatter.Format(request, textOnly).ReplaceLineEndings("\n");
        StringAssert.EndsWith(markdown, "1. When?\n\nAfter review\n");

        var both = OwnedSessionAskTool.CaptureAnswers(request, [answer with { SelectedChoiceIndexes = [0] }]);
        StringAssert.EndsWith(AltaAskAnswerMarkdownFormatter.Format(request, both).ReplaceLineEndings("\n"), "1. When?\n\nNow\n\nAfter review\n");
    }

    [TestMethod]
    public async Task Answer_ClaimsOnceAndRetainsPositiveEvidenceAfterReceiptFailure()
    {
        var receipt = new OwnedSessionCommandReceipt("answer", OwnedSessionCommandKind.Send, "session");
        OwnedAskSubmission? submission = null;
        OwnedTextSendRequest? sent = null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new OwnedSessionAskService(true, (request, context) =>
        {
            sent = request;
            submission = context;
            entered.TrySetResult();
            return new(OwnedSessionCommandAdmissionKind.Accepted, receipt);
        });
        var execution = await Produce(owner);
        var handle = owner.List("session").Head!.Handle;
        var action = new OwnedAskAction(Guid.NewGuid(), handle, [new AltaAskAnswer { QuestionIndex = 0, FreeformText = "answer" }]);
        var first = owner.AnswerAsync(action, default);
        Task<OwnedAskDisposition>? duplicate = null;
        try
        {
            duplicate = owner.AnswerAsync(action, default);
            Assert.AreSame(first, duplicate);
            Assert.AreEqual("submitting", owner.Observe(action.ActionId, handle)!.Status);
            // The launch gate is released by AnswerAsync, but readiness must not assume a scheduling race.
            await entered.Task.WithinAsync(TestTime.Seconds(5));
            Assert.IsNotNull(submission);
            Assert.AreEqual(handle.AskId, submission.AskId);
            Assert.AreEqual("session", sent!.SessionId);
            // The answer to a question is the user's, sent by the host: the timelines name it so.
            Assert.AreEqual(AgentPromptProvenance.UserAnswer, sent.Provenance);
            submission.RecordRunReturned(new("real-run"));
            receipt.Complete(new(OwnedSessionCommandOutcome.Failed, Code: "publication_failed"));
            var result = await first.WithinAsync(TestTime.Seconds(5));
            Assert.AreEqual("admitted", result.Status);
            Assert.AreEqual("real-run", result.RunId);
            Assert.IsNull(owner.List("session").Head);
        }
        finally
        {
            receipt.Complete(new(OwnedSessionCommandOutcome.Cancelled));
            execution.Close();
            owner.CloseAdmission();
            await Join(owner, first, duplicate ?? Task.CompletedTask);
        }
    }

    [TestMethod]
    public async Task Answer_IsAdmittedOnceItsRunStarts_WhileThatRunGoesOn()
    {
        var receipt = new OwnedSessionCommandReceipt("answer", OwnedSessionCommandKind.Send, "session");
        OwnedAskSubmission? submission = null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new OwnedSessionAskService(true, (_, context) =>
        {
            submission = context;
            entered.TrySetResult();
            return new(OwnedSessionCommandAdmissionKind.Accepted, receipt);
        });
        var execution = await Produce(owner);
        var handle = owner.List("session").Head!.Handle;
        var action = new OwnedAskAction(Guid.NewGuid(), handle, [new AltaAskAnswer { QuestionIndex = 0, FreeformText = "answer" }]);
        var answer = owner.AnswerAsync(action, default);
        OwnedSessionAskExecution? send = null;
        try
        {
            await entered.Task.WithinAsync(TestTime.Seconds(5));
            Assert.AreEqual("submitting", owner.Observe(action.ActionId, handle)!.Status);
            // The send of the answer starts the run that carries it: the session has the answer, and its run
            // can go on for minutes. The answer is settled then, not when that run ends.
            send = owner.CreateExecution(Guid.NewGuid(), "session", default, submission);
            send.Bind(Guid.NewGuid(), 1, new("fixture"));
            await send.StartedAsync(new("run-answer"), default);
            var result = await answer.WithinAsync(TestTime.Seconds(5));
            Assert.AreEqual("admitted", result.Status);
            Assert.AreEqual("run-answer", result.RunId);
            Assert.AreEqual("admitted", owner.Observe(action.ActionId, handle)!.Status);
            Assert.IsFalse(receipt.Completion.IsCompleted);
            Assert.IsNull(owner.List("session").Head);
            Assert.AreEqual(0, owner.ListWaitingSessions().Count);
        }
        finally
        {
            receipt.Complete(new(OwnedSessionCommandOutcome.Cancelled));
            send?.Close(); execution.Close(); owner.CloseAdmission();
            await Join(owner, answer);
        }
    }

    [TestMethod]
    public async Task NonAdmission_RotatesHandleAndCancelCannotUseOldGeneration()
    {
        var owner = new OwnedSessionAskService(true, static (_, _) => new(OwnedSessionCommandAdmissionKind.Busy));
        var execution = await Produce(owner);
        Task? answer = null;
        Task? cancel = null;
        try
        {
            var old = owner.List("session").Head!.Handle;
            var pending = owner.AnswerAsync(new(Guid.NewGuid(), old, [new() { QuestionIndex = 0, FreeformText = "a" }]), default);
            answer = pending;
            var refused = await pending.WithinAsync(TestTime.Seconds(5));
            Assert.AreEqual("not_admitted", refused.Status);
            Assert.AreEqual("busy", refused.Reason);
            var fresh = owner.List("session").Head!.Handle;
            Assert.AreEqual(old.ResponseGeneration + 1, fresh.ResponseGeneration);
            var rejected = owner.CancelAsync(new(Guid.NewGuid(), old, []), default);
            cancel = rejected;
            Assert.AreEqual("rejected", (await rejected.WithinAsync(TestTime.Seconds(5))).Status);
            var accepted = owner.CancelAsync(new(Guid.NewGuid(), fresh, []), default);
            cancel = accepted;
            Assert.AreEqual("cancelled", (await accepted.WithinAsync(TestTime.Seconds(5))).Status);
        }
        finally { execution.Close(); owner.CloseAdmission(); await Join(owner, answer ?? Task.CompletedTask, cancel ?? Task.CompletedTask); }
    }

    [TestMethod]
    public async Task Producer_RequiresLifecycleAndClosedHandlerNeverRebinds()
    {
        var owner = new OwnedSessionAskService(true, static (_, _) => throw new AssertFailedException("No send expected."));
        var a = owner.CreateExecution(Guid.NewGuid(), "session", default);
        var invocation = Invocation();
        Assert.IsFalse((await a.Tool.Handler(invocation, default)).Success);
        a.Bind(Guid.NewGuid(), 1, new("fixture"));
        Assert.IsFalse((await a.Tool.Handler(invocation, default)).Success); // Provider ignored StartedAsync.
        Assert.IsNull(owner.List("session").Head);
        await a.StartedAsync(new("run-a"), default);
        Assert.IsTrue((await a.Tool.Handler(invocation, default)).Success);
        Assert.IsFalse((await a.Tool.Handler(invocation, default)).Success);
        a.Close();
        var b = owner.CreateExecution(Guid.NewGuid(), "session", default);
        b.Bind(Guid.NewGuid(), 1, new("fixture"));
        await b.StartedAsync(new("run-b"), default);
        try
        {
            Assert.IsFalse((await a.Tool.Handler(invocation, default)).Success);
            Assert.IsTrue((await b.Tool.Handler(invocation, default)).Success);
        }
        finally { a.Close(); b.Close(); owner.CloseAdmission(); await Join(owner); }
    }

    [TestMethod]
    public async Task SessionTool_AsksThroughTheOpenSendOfItsSessionOncePerSend()
    {
        var owner = new OwnedSessionAskService(true, static (_, _) => throw new AssertFailedException("No send expected."));
        var adapter = new OwnedSessionAltaAskService(owner);
        var caller = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session" };
        var request = new AltaAskRequest { Questions = [new() { Title = "Decision", Question = "How?", Freeform = new() }] };
        // No send of the session is running yet, then one that the provider has not started.
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => adapter.QueueAsync(request, "session", caller));
        var send = owner.CreateExecution(Guid.NewGuid(), "session", default);
        send.Bind(Guid.NewGuid(), 1, new("fixture"));
        Assert.IsNull(owner.QueueFromSession("session", request));
        // A session with its own alta tool gets no second tool of that name; the lifecycle is still joined.
        var composed = send.Compose(new AgentSendOptions { Input = new AgentInput([]) }, includeTool: false);
        Assert.IsNull(composed.AdditionalTools);
        Assert.IsNotNull(composed.RunLifecycle);
        await send.StartedAsync(new("run"), default);
        try
        {
            Assert.IsNull(owner.QueueFromSession("other", request), "Another session has no open send.");
            var queued = await adapter.QueueAsync(request, " session ", caller);
            Assert.AreEqual("session", queued.SessionId);
            Assert.AreEqual(queued.AskId, owner.List("session").Head!.Handle.AskId);
            Assert.IsNull(owner.QueueFromSession("session", request), "One ask per send.");
            Assert.IsFalse((await send.Tool.Handler(Invocation(), default)).Success, "The per-send tool shares that one ask.");
            // A file to review is a plain relative path below the session's checkout.
            foreach (var path in new[] { "../plan.md", "/plan.md", "C:/plan.md", "a//b.md", "a/./b.md", " " })
                Assert.Throws<ArgumentException>(() => owner.QueueFromSession("session", request with { Review = new() { Kind = "file", Path = path } }), path);
            Assert.Throws<ArgumentException>(() => owner.QueueFromSession("session", request with { Review = new() { Kind = "diff" } }));
            Assert.Throws<ArgumentException>(() => owner.QueueFromSession("session", new AltaAskRequest()));
            Assert.AreEqual(0, adapter.GetPending("session").Count);
            Assert.IsNull(adapter.Peek("session"));
        }
        finally { send.Close(); owner.CloseAdmission(); await Join(owner); }
        Assert.IsNull(owner.QueueFromSession("session", request), "A closed owner admits nothing.");
    }

    [TestMethod]
    public async Task ReviewRequest_IsAnsweredWithItsRound_ThenItsAnswers_AndIsForgottenOnceDelivered()
    {
        var receipt = new OwnedSessionCommandReceipt("answer", OwnedSessionCommandKind.Send, "session");
        OwnedTextSendRequest? sent = null;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new OwnedSessionAskService(true, (request, context) =>
        {
            sent = request;
            context.RecordRunReturned(new("run-answer"));
            entered.TrySetResult();
            return new(OwnedSessionCommandAdmissionKind.Accepted, receipt);
        });
        var send = owner.CreateExecution(Guid.NewGuid(), "session", default);
        send.Bind(Guid.NewGuid(), 1, new("fixture"));
        await send.StartedAsync(new("run"), default);
        Task? answer = null;
        try
        {
            // What a planning run ends with: the plan to review and a question about it.
            var request = new AltaAskRequest
            {
                Review = new() { Kind = "file", Path = ".alta\\plans\\plan.md", ProjectId = "p" },
                Questions = [new() { Title = "Scope", Question = "Which scope?", Choices = [new() { Title = "Small" }, new() { Title = "Large" }], Freeform = new() }],
            };
            Assert.IsNotNull(owner.QueueFromSession("session", request));
            var head = owner.List("session").Head!;
            Assert.AreEqual(".alta/plans/plan.md", head.Request.Review!.Path);

            AltaAskAnswer[] answers = [new() { QuestionIndex = 0, SelectedChoiceIndexes = [1] }];
            // The answer of a review carries its round; a cancel never does.
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => owner.AnswerAsync(new(Guid.NewGuid(), head.Handle, answers), default));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => owner.CancelAsync(new(Guid.NewGuid(), head.Handle, [], "# Review"), default));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => owner.AnswerAsync(new(Guid.NewGuid(), head.Handle, answers, new string('x', OwnedSessionAskService.MaximumReviewLength + 1)), default));

            var action = new OwnedAskAction(Guid.NewGuid(), head.Handle, answers, "# Review of `.alta/plans/plan.md`: changes requested\n\n### c1 · line 4\nSplit this step.");
            var pending = owner.AnswerAsync(action, default);
            answer = pending;
            await entered.Task.WithinAsync(TestTime.Seconds(5));
            receipt.Complete(new(OwnedSessionCommandOutcome.Completed, new AgentRunId("run-answer")));
            Assert.AreEqual("admitted", (await pending.WithinAsync(TestTime.Seconds(5))).Status);

            // The prompt the agent receives is the round, then the answers to the questions.
            var text = sent!.Text.ReplaceLineEndings("\n");
            StringAssert.StartsWith(text, "# Review of `.alta/plans/plan.md`: changes requested\n\n### c1 · line 4\nSplit this step.\n\n## Answers\n");
            StringAssert.Contains(text, "Large");
            // The answer of a review request is a review round, not the answer to a question.
            Assert.AreEqual(AgentPromptProvenance.UserReview, sent.Provenance);

            // The delivered request is forgotten; the same answer again gets the outcome it had.
            Assert.IsNull(owner.List("session").Head);
            Assert.AreEqual("admitted", (await owner.AnswerAsync(action, default)).Status);
        }
        finally
        {
            receipt.Complete(new(OwnedSessionCommandOutcome.Cancelled));
            send.Close(); owner.CloseAdmission(); await Join(owner, answer ?? Task.CompletedTask);
        }
    }

    [TestMethod]
    public async Task ReviewRequest_ReplacesTheOneThatWaitsForTheSameTarget()
    {
        var owner = new OwnedSessionAskService(true, static (_, _) => throw new AssertFailedException("No send expected."));
        var sends = new List<OwnedSessionAskExecution>();
        async Task<string> Ask(string path)
        {
            // Each request is of a send of its own: one ask per send.
            var send = owner.CreateExecution(Guid.NewGuid(), "session", default);
            sends.Add(send);
            send.Bind(Guid.NewGuid(), 1, new("fixture"));
            await send.StartedAsync(new("run" + sends.Count), default);
            return owner.QueueFromSession("session", new() { Review = new() { Kind = "file", Path = path, ProjectId = "p" } })!.AskId;
        }

        try
        {
            var first = await Ask("plan.md");
            var other = await Ask("notes.md");
            var second = await Ask("plan.md");

            Assert.IsFalse(owner.IsPending("session", first));
            Assert.IsTrue(owner.IsPending("session", second));
            // It takes the place of the one it replaces: a review the user is writing never gives way to another file.
            Assert.AreEqual(second, owner.List("session").Head!.Handle.AskId);

            var otherAgain = await Ask("notes.md");
            Assert.IsFalse(owner.IsPending("session", other));
            Assert.IsTrue(owner.IsPending("session", otherAgain));
            Assert.AreEqual(second, owner.List("session").Head!.Handle.AskId, "a request further back keeps its place too");
        }
        finally
        {
            foreach (var send in sends) send.Close();
            owner.CloseAdmission(); await Join(owner);
        }
    }

    [TestMethod]
    public async Task AReviewRound_OfAPlainQuestion_IsRefused()
    {
        var owner = new OwnedSessionAskService(true, static (_, _) => throw new AssertFailedException("No send expected."));
        var execution = await Produce(owner);
        try
        {
            var handle = owner.List("session").Head!.Handle;
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => owner.AnswerAsync(new(Guid.NewGuid(), handle,
                [new() { QuestionIndex = 0, FreeformText = "answer" }], "# Review"), default));
        }
        finally { execution.Close(); owner.CloseAdmission(); await Join(owner); }
    }

    [TestMethod]
    public async Task AskCapacity_DoesNotPreventLaterSendLifecycleBinding()
    {
        var owner = new OwnedSessionAskService(true, static (_, _) => throw new AssertFailedException("No dispatch."));
        OwnedSessionAskExecution? extra = null;
        try
        {
            for (var i = 0; i < 256; i++) await Produce(owner);
            extra = owner.CreateExecution(Guid.NewGuid(), "session", default);
            extra.Bind(Guid.NewGuid(), 1, new("fixture"));
            await extra.StartedAsync(new("later-send"), default);
            Assert.IsFalse((await extra.Tool.Handler(Invocation(), default)).Success);
            Assert.IsTrue(owner.List("session").HasMore);
        }
        finally { extra?.Close(); owner.CloseAdmission(); await Join(owner); }
    }

    [TestMethod]
    public async Task ActionCapacity_RetainsReplayAndRejectsBeforeQueueMutation()
    {
        var owner = new OwnedSessionAskService(true, static (_, _) => new(OwnedSessionCommandAdmissionKind.Busy));
        var originals = new List<Task>();
        OwnedAskAction? first = null;
        try
        {
            await Produce(owner);
            for (var i = 0; i < 256; i++)
            {
                var action = new OwnedAskAction(Guid.NewGuid(), owner.List("session").Head!.Handle,
                    [new() { QuestionIndex = 0, FreeformText = "answer" }]);
                first ??= action;
                var original = owner.AnswerAsync(action, default);
                originals.Add(original);
                Assert.AreEqual("not_admitted", (await original.WithinAsync(TestTime.Seconds(5))).Status);
            }
            var retained = owner.AnswerAsync(first!, default);
            Assert.AreSame(originals[0], retained);
            var head = owner.List("session").Head!;
            var rejected = owner.CancelAsync(new(Guid.NewGuid(), head.Handle, []), default);
            originals.Add(rejected);
            Assert.AreEqual("capacity", (await rejected).Status);
            Assert.AreEqual(head, owner.List("session").Head);
        }
        finally { owner.CloseAdmission(); await Join(owner, originals.ToArray()); }
    }

    [TestMethod]
    public async Task ClaimedAnswer_CannotCancelOrForgeOrigin_AndUncertaintySurvivesClose()
    {
        var receipt = new OwnedSessionCommandReceipt("answer", OwnedSessionCommandKind.Send, "session");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = new OwnedSessionAskService(true, (_, _) => { entered.TrySetResult(); return new(OwnedSessionCommandAdmissionKind.Accepted, receipt); });
        var originals = new List<Task>();
        try
        {
            await Produce(owner);
            var handle = owner.List("session").Head!.Handle;
            Assert.Throws<OperationCanceledException>(() => owner.CancelAsync(new(Guid.NewGuid(), handle, []), new CancellationToken(canceled: true)));
            Assert.Throws<ArgumentException>(() => owner.AnswerAsync(new(Guid.NewGuid(), handle,
                [new() { QuestionIndex = 0, FreeformText = new string('x', 8193) }]), default));
            var forged = owner.CancelAsync(new(Guid.NewGuid(), handle with { RuntimeInstanceId = Guid.NewGuid() }, []), default);
            originals.Add(forged);
            Assert.AreEqual("rejected", (await forged).Status);
            var action = new OwnedAskAction(Guid.NewGuid(), handle, [new() { QuestionIndex = 0, FreeformText = "answer" }]);
            var answer = owner.AnswerAsync(action, default);
            originals.Add(answer);
            await entered.Task.WithinAsync(TestTime.Seconds(5));
            var cancel = owner.CancelAsync(new(Guid.NewGuid(), handle, []), default);
            originals.Add(cancel);
            Assert.AreEqual("rejected", (await cancel.WithinAsync(TestTime.Seconds(5))).Status);
            owner.CloseAdmission(); // Must not wait for this answer's dependent receipt.
            Assert.IsFalse(answer.IsCompleted);
            receipt.Complete(new(OwnedSessionCommandOutcome.Failed));
            Assert.AreEqual("indeterminate", (await answer.WithinAsync(TestTime.Seconds(5))).Status);
            Assert.AreEqual("indeterminate", owner.List("session").Head!.State);
            Assert.AreSame(answer, owner.AnswerAsync(action, default));
        }
        finally
        {
            receipt.Complete(new(OwnedSessionCommandOutcome.Cancelled));
            owner.CloseAdmission();
            await Join(owner, originals.ToArray());
        }
    }

    [TestMethod]
    public async Task BusyAdmission_QueuesAnswerWhenEnqueueCallbackSucceeds_AndReportsReasonOtherwise()
    {
        OwnedTextSendRequest? queuedRequest = null;
        var owner = new OwnedSessionAskService(
            true,
            static (_, _) => new(OwnedSessionCommandAdmissionKind.Busy),
            request => { queuedRequest = request; return Task.FromResult<string?>("queue-ask-1"); });
        var execution = await Produce(owner);
        Task? answer = null;
        try
        {
            var handle = owner.List("session").Head!.Handle;
            var pending = owner.AnswerAsync(new(Guid.NewGuid(), handle, [new() { QuestionIndex = 0, FreeformText = "queued yes" }]), default);
            answer = pending;
            var result = await pending.WithinAsync(TestTime.Seconds(5));
            Assert.AreEqual("admitted", result.Status);
            Assert.AreEqual("queue-ask-1", result.RunId);
            Assert.IsNull(result.Reason);
            Assert.IsNotNull(queuedRequest);
            Assert.AreEqual(AgentPromptProvenance.UserAnswer, queuedRequest.Provenance);
            Assert.IsNull(owner.List("session").Head);
        }
        finally { execution.Close(); owner.CloseAdmission(); await Join(owner, answer ?? Task.CompletedTask); }

        // Non-busy refusals (capacity, conflict, closed) never enqueue and report their exact reason.
        foreach (var (kind, expectedReason) in new[]
        {
            (OwnedSessionCommandAdmissionKind.Capacity, "capacity"),
            (OwnedSessionCommandAdmissionKind.Conflict, "conflict"),
            (OwnedSessionCommandAdmissionKind.Closed, "closed"),
        })
        {
            var enqueueCalled = false;
            var refusedOwner = new OwnedSessionAskService(
                true,
                (_, _) => new(kind),
                _ => { enqueueCalled = true; return Task.FromResult<string?>("queue-unexpected"); });
            var refusedExecution = await Produce(refusedOwner);
            Task? refusedWork = null;
            try
            {
                var handle = refusedOwner.List("session").Head!.Handle;
                var pending = refusedOwner.AnswerAsync(new(Guid.NewGuid(), handle, [new() { QuestionIndex = 0, FreeformText = "no" }]), default);
                refusedWork = pending;
                var result = await pending.WithinAsync(TestTime.Seconds(5));
                Assert.AreEqual("not_admitted", result.Status);
                Assert.AreEqual(expectedReason, result.Reason);
                Assert.IsFalse(enqueueCalled, $"Enqueue must not be called for {kind}.");
            }
            finally { refusedExecution.Close(); refusedOwner.CloseAdmission(); await Join(refusedOwner, refusedWork ?? Task.CompletedTask); }
        }
    }

    [TestMethod]
    public void ProducerValidation_RejectsUnknownFileTargetMalformedAndExcessiveInput()
    {
        foreach (var json in new[]
        {
            "{\"file\":null,\"questions\":[]}", "{\"sessionId\":\"other\",\"questions\":[]}",
            "{\"questions\":[{\"title\":\"t\",\"question\":\"q\",\"freeform\":{},\"unknown\":1}]}",
            new string(' ', 65537), "{\"questions\":[{\"title\":\"\\ud800\",\"question\":\"q\",\"freeform\":{}}]}"
        }) Assert.Throws<ArgumentException>(() => OwnedSessionAskTool.ParseRequest(json));

        foreach (var outer in new[]
        {
            "{\"args\":[\"send\",\"--stdin\"],\"stdin\":\"{}\"}",
            "{\"args\":[\"ask\",\"--stdin\"],\"stdin\":\"{}\",\"cwd\":\"other\"}",
            "{\"args\":[\"ask\",\"--session\",\"other\",\"--stdin\"],\"stdin\":\"{}\"}",
        })
        {
            using var document = JsonDocument.Parse(outer);
            Assert.Throws<ArgumentException>(() => OwnedSessionAskTool.ParseInvocation(new(new("fixture"), "session", "call", "alta", document.RootElement)));
        }
    }

    internal static AgentToolInvocation Invocation()
    {
        using var json = JsonDocument.Parse("{\"args\":[\"ask\",\"--stdin\"],\"stdin\":\"{\\\"questions\\\":[{\\\"title\\\":\\\"Question\\\",\\\"question\\\":\\\"Continue?\\\",\\\"freeform\\\":{}}]}\"}");
        return new(new("fixture"), "session", "call", "alta", json.RootElement.Clone());
    }

    internal static async Task<OwnedSessionAskExecution> Produce(OwnedSessionAskService owner)
    {
        var execution = owner.CreateExecution(Guid.NewGuid(), "session", default);
        execution.Bind(Guid.NewGuid(), 1, new("fixture"));
        await execution.StartedAsync(new("producer-run"), default);
        Assert.IsTrue((await execution.Tool.Handler(Invocation(), default)).Success);
        execution.Close();
        return execution;
    }

    private static async Task Join(OwnedSessionAskService owner, params Task[] originals)
    {
        var drain = owner.DrainAsync();
        var all = Task.WhenAll(originals.Append(drain));
        try { await all.WithinAsync(TestTime.Seconds(5)); }
        catch (Exception ex) { ex.Data["RetainedAskOwner"] = owner; ex.Data["OriginalJoin"] = all; throw; }
    }
}
