using CodeAlta.Agent;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

// In-memory publication/observation fixtures plus a named-checkout source guard; no host, profiles or providers.
[TestClass]
public sealed class RuntimeDisplayProjectionTests
{
    [TestMethod]
    public async Task Publication_CommitsBeforeOriginalDelivery_AndSurvivesLoss()
    {
        var publisher = new SessionRuntimeEventPublisher(1);
        var original = Text("one");
        Assert.IsTrue(publisher.TryPublish(original));
        await using var events = publisher.ReadAllAsync().GetAsyncEnumerator();
        Assert.IsTrue(await events.MoveNextAsync());
        Assert.AreSame(original, events.Current);
        Assert.AreEqual("one", publisher.Display.GetSnapshot().Sessions.Single().Text.Single().Text);
        publisher.TryPublish(Text("two"));
        Assert.IsFalse(publisher.TryPublish(Text("three")));
        Assert.AreEqual(1L, publisher.DroppedCount);
        Assert.AreEqual("onetwothree", publisher.Display.GetSnapshot().Sessions.Single().Text.Single().Text);
        publisher.Complete();
    }

    [TestMethod]
    public async Task SessionObservation_IsWokenByItsSessionAndTheCounters_NotByTheOtherSessions()
    {
        var publisher = new SessionRuntimeEventPublisher(1);
        publisher.TryPublish(Text("mine", "a"));
        await using var observer = publisher.Display.ObserveSessionAsync("A").GetAsyncEnumerator();
        Assert.IsTrue(await observer.MoveNextAsync());
        Assert.IsTrue(observer.Current.IsInitial);
        Assert.AreEqual("mine", observer.Current.Snapshot.Sessions.Single().Text.Single().Text, "The session identity is matched without case.");

        // The commits of another session do not wake it.
        for (var i = 0; i < 10; i++) publisher.TryPublish(Text("x", "b"));
        var next = observer.MoveNextAsync().AsTask();
        await Task.Delay(50);
        Assert.IsFalse(next.IsCompleted);

        publisher.TryPublish(Text(" more", "a"));
        Assert.IsTrue(await next.WithinAsync(TestTime.Seconds(10)));
        Assert.AreEqual("mine more", observer.Current.Snapshot.Sessions.Single().Text.Single().Text);
        Assert.IsTrue(observer.Current.HasGap, "The revisions of the other session were not sent.");

        // An omitted event changes the counters of every replacement: it wakes the observation.
        next = observer.MoveNextAsync().AsTask();
        publisher.TryPublish(Text("omitted", " "));
        Assert.IsTrue(await next.WithinAsync(TestTime.Seconds(10)));
        Assert.AreEqual(1L, observer.Current.Snapshot.OmittedSessionEvents);
        Assert.AreEqual(1, publisher.Display.SubscriberCount);

        publisher.Complete();
        Assert.IsTrue(await observer.MoveNextAsync());
        Assert.IsTrue(observer.Current.Snapshot.IsClosed);
        Assert.IsFalse(await observer.MoveNextAsync());
        Assert.AreEqual(0, publisher.Display.SubscriberCount);
    }

    [TestMethod]
    public async Task SessionObservation_OfAnEvictedSession_IsWokenAndShowsItGone()
    {
        var publisher = new SessionRuntimeEventPublisher(1);
        publisher.TryPublish(Text("first", "session-0"));
        await using var observer = publisher.Display.ObserveSessionAsync("session-0").GetAsyncEnumerator();
        Assert.IsTrue(await observer.MoveNextAsync());
        Assert.HasCount(1, observer.Current.Snapshot.Sessions);
        var next = observer.MoveNextAsync().AsTask();
        for (var i = 1; i <= RuntimeDisplayProjection.MaxSessions; i++) publisher.TryPublish(Text("x", $"session-{i}"));
        Assert.IsTrue(await next.WithinAsync(TestTime.Seconds(10)));
        while (observer.Current.Snapshot.EvictedSessions == 0)
            Assert.IsTrue(await observer.MoveNextAsync().AsTask().WithinAsync(TestTime.Seconds(10)));
        Assert.IsEmpty(observer.Current.Snapshot.Sessions);
        publisher.Complete();
    }

    [TestMethod]
    public async Task SubscribePublicationRace_HasAtomicBaselineOrReplacement()
    {
        for (var i = 0; i < 100; i++)
        {
            var publisher = new SessionRuntimeEventPublisher(1);
            using var timeout = new CancellationTokenSource(TestTime.Seconds(5));
            await using var observer = publisher.Display.ObserveAsync(timeout.Token).GetAsyncEnumerator();
            var admission = Task.Run(() => publisher.TryPublish(Text("admitted")));
            Assert.IsTrue(await observer.MoveNextAsync());
            var initial = observer.Current;
            Assert.IsTrue(initial.IsInitial);
            await admission;
            if (initial.Snapshot.Revision == 0)
            {
                Assert.IsTrue(await observer.MoveNextAsync());
                Assert.AreEqual(0L, observer.Current.PreviousRevision);
            }
            Assert.AreEqual(1L, observer.Current.Snapshot.Revision);
            Assert.AreEqual("admitted", observer.Current.Snapshot.Sessions.Single().Text.Single().Text);
            publisher.Complete();
        }
    }

    [TestMethod]
    public async Task SlowObserver_GetsExplicitGapAndLatestTerminalReplacement()
    {
        var publisher = new SessionRuntimeEventPublisher(1);
        await using var observer = publisher.Display.ObserveAsync().GetAsyncEnumerator();
        Assert.IsTrue(await observer.MoveNextAsync());
        for (var i = 0; i < 1000; i++) publisher.TryPublish(Text("x"));
        publisher.TryPublish(new SessionLifecycleRuntimeEvent("session", DateTimeOffset.UtcNow,
            new SessionLifecycleEvent { SessionId = "session", Kind = SessionLifecycleEventKind.RunCompleted, RunId = "run" }));
        publisher.Complete();
        Assert.AreEqual(0, publisher.Display.SubscriberCount);
        Assert.IsTrue(await observer.MoveNextAsync());
        Assert.IsTrue(observer.Current.HasGap);
        Assert.IsTrue(observer.Current.Snapshot.IsClosed);
        Assert.AreEqual(SessionLifecycleEventKind.RunCompleted, observer.Current.Snapshot.Sessions.Single().Lifecycle!.Value.Kind);
        Assert.IsFalse(await observer.MoveNextAsync());
        Assert.IsFalse(publisher.TryPublish(Text("late")));
        Assert.AreEqual(1002L, publisher.Display.GetSnapshot().Revision);
        await using var late = publisher.Display.ObserveAsync().GetAsyncEnumerator();
        Assert.IsTrue(await late.MoveNextAsync());
        Assert.IsTrue(late.Current.IsInitial);
        Assert.IsTrue(late.Current.Snapshot.IsClosed);
        Assert.IsFalse(await late.MoveNextAsync());
    }

    [TestMethod]
    public async Task CancellationAndDisposal_ReleaseEvenSuspendedSubscriptions()
    {
        var publisher = new SessionRuntimeEventPublisher(1);
        using var cancellation = new CancellationTokenSource();
        await using var observer = publisher.Display.ObserveAsync(cancellation.Token).GetAsyncEnumerator();
        Assert.IsTrue(await observer.MoveNextAsync());
        Assert.AreEqual(1, publisher.Display.SubscriberCount);
        cancellation.Cancel();
        Assert.AreEqual(0, publisher.Display.SubscriberCount);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await observer.MoveNextAsync());
        var detached = publisher.Display.ObserveAsync().GetAsyncEnumerator();
        Assert.IsTrue(await detached.MoveNextAsync());
        await detached.DisposeAsync();
        Assert.AreEqual(0, publisher.Display.SubscriberCount);
        publisher.Complete();
    }

    [TestMethod]
    public async Task SlowSubscription_DoesNotDelayAnother_AndPendingCancellationReleases()
    {
        var publisher = new SessionRuntimeEventPublisher(1);
        using var cancellation = new CancellationTokenSource();
        await using var fast = publisher.Display.ObserveAsync(cancellation.Token).GetAsyncEnumerator();
        await using var slow = publisher.Display.ObserveAsync().GetAsyncEnumerator();
        Assert.IsTrue(await fast.MoveNextAsync());
        Assert.IsTrue(await slow.MoveNextAsync());
        for (var i = 0; i < 20; i++)
        {
            publisher.TryPublish(Text("x", i % 2 == 0 ? "a" : "b"));
            Assert.IsTrue(await fast.MoveNextAsync());
            Assert.IsFalse(fast.Current.HasGap);
            Assert.AreEqual(i + 1L, fast.Current.Snapshot.Revision);
        }
        Assert.IsTrue(await slow.MoveNextAsync());
        Assert.IsTrue(slow.Current.HasGap);
        Assert.AreEqual(fast.Current.Snapshot.Revision, slow.Current.Snapshot.Revision);
        var pending = fast.MoveNextAsync().AsTask();
        Assert.IsFalse(pending.IsCompleted);
        cancellation.Cancel();
        Assert.AreEqual(1, publisher.Display.SubscriberCount);
        await Assert.ThrowsAsync<OperationCanceledException>(() => pending);
        publisher.Complete();
        Assert.AreEqual(0, publisher.Display.SubscriberCount);
    }

    [TestMethod]
    public async Task ParallelSessions_OrderRevisions_AndKeepIndependentImmutableState()
    {
        var publisher = new SessionRuntimeEventPublisher(1);
        publisher.TryPublish(Text("before", "a"));
        var before = publisher.Display.GetSnapshot();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(session => Task.Run(() =>
        {
            for (var i = 0; i < 100; i++) publisher.TryPublish(Text("x", session.ToString()));
        })));
        var after = publisher.Display.GetSnapshot();
        Assert.AreEqual(801L, after.Revision);
        Assert.AreEqual(before.Epoch, after.Epoch);
        Assert.AreEqual(9, after.Sessions.Length);
        Assert.AreEqual(1, before.Sessions.Length);
        Assert.AreEqual("before", before.Sessions.Single().Text.Single().Text);
        Assert.IsTrue(after.Sessions.Where(s => s.SessionId != "a").All(s => s.Text.Single().Text == new string('x', 100)));
        Assert.AreNotEqual(after.Epoch, new SessionRuntimeEventPublisher(1).Display.GetSnapshot().Epoch);
        publisher.Complete();
    }

    [TestMethod]
    public void Bounds_KeepLatestStatus_AndReportOmissionWithoutRetainingGraphs()
    {
        var publisher = new SessionRuntimeEventPublisher(1);
        publisher.TryPublish(new SessionQueueRuntimeEvent("session", DateTimeOffset.UtcNow, 7, null, new string('q', 10000), true));
        publisher.TryPublish(new SessionAgentConfigurationRuntimeEvent("session", DateTimeOffset.UtcNow, "provider", "key", "model", null, "prompt"));
        for (var i = 0; i < RuntimeDisplayProjection.MaxTextItemsPerSession + 1; i++)
            publisher.TryPublish(Text(new string('x', RuntimeDisplayProjection.MaxTextCharacters + 100), contentId: i.ToString()));
        var session = publisher.Display.GetSnapshot().Sessions.Single();
        Assert.AreEqual(7, session.QueuedPromptCount);
        Assert.AreEqual("model", session.Configuration!.Value.ModelId);
        Assert.AreEqual(1L, session.EvictedTextItems);
        Assert.AreEqual(RuntimeDisplayProjection.MaxTextItemsPerSession, session.Text.Length);
        Assert.IsTrue(session.Text.All(item => item.IsTruncated && item.Text.Length == RuntimeDisplayProjection.MaxTextCharacters));
        // An oversized provider item identity is compacted, not omitted, so history can correlate the same item.
        var longContentId = new string('i', RuntimeDisplayProjection.MaxIdentifierCharacters + 1);
        publisher.TryPublish(Text("compacted", contentId: longContentId));
        var compacted = publisher.Display.GetSnapshot().Sessions.Single();
        Assert.AreEqual(RuntimeDisplayProjection.CompactIdentifier(longContentId), compacted.Text[^1].ContentId);
        Assert.AreEqual(0L, compacted.UnsupportedEvents);
        publisher.TryPublish(Text("not retained", contentId: longContentId + "\ud800"));
        Assert.AreEqual(1L, publisher.Display.GetSnapshot().Sessions.Single().UnsupportedEvents);
        publisher.TryPublish(Text("not retained", session: new string('s', RuntimeDisplayProjection.MaxIdentifierCharacters + 1)));
        Assert.AreEqual(1L, publisher.Display.GetSnapshot().OmittedSessionEvents);
        for (var i = 0; i < RuntimeDisplayProjection.MaxSessions; i++) publisher.TryPublish(Text("x", session: i.ToString()));
        var snapshot = publisher.Display.GetSnapshot();
        Assert.AreEqual(RuntimeDisplayProjection.MaxSessions, snapshot.Sessions.Length);
        Assert.AreEqual(1L, snapshot.EvictedSessions);
        publisher.Complete();
    }

    [TestMethod]
    public async Task SubscriberAdmission_IsBounded()
    {
        var publisher = new SessionRuntimeEventPublisher(1);
        var observers = new List<IAsyncEnumerator<RuntimeDisplayReplacement>>();
        try
        {
            for (var i = 0; i < RuntimeDisplayProjection.MaxSubscribers; i++)
            {
                var observer = publisher.Display.ObserveAsync().GetAsyncEnumerator();
                observers.Add(observer);
                Assert.IsTrue(await observer.MoveNextAsync());
            }
            await using var excess = publisher.Display.ObserveAsync().GetAsyncEnumerator();
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await excess.MoveNextAsync());
        }
        finally
        {
            foreach (var observer in observers) await observer.DisposeAsync();
            publisher.Complete();
        }
        Assert.AreEqual(0, publisher.Display.SubscriberCount);
    }

    [TestMethod]
    public void CompletionReplacesTruncatedPrefix_AndLateDeltaCannotUnfinalize()
    {
        var publisher = new SessionRuntimeEventPublisher(1);
        publisher.TryPublish(Text(new string('x', RuntimeDisplayProjection.MaxTextCharacters - 1) + "😀"));
        publisher.TryPublish(Text("not the missing surrogate"));
        var before = publisher.Display.GetSnapshot();
        Assert.AreEqual(RuntimeDisplayProjection.MaxTextCharacters - 1, before.Sessions.Single().Text.Single().Text.Length);
        publisher.TryPublish(new SessionAgentEvent("session", new AgentContentCompletedEvent(new ModelProviderId("fake"),
            "session", DateTimeOffset.UtcNow, new AgentRunId("run"), AgentContentKind.Assistant, "content", null, "final")));
        publisher.TryPublish(Text("late"));
        var after = publisher.Display.GetSnapshot().Sessions.Single();
        Assert.AreEqual("final", after.Text.Single().Text);
        Assert.IsTrue(after.Text.Single().IsComplete);
        Assert.IsFalse(after.Text.Single().IsTruncated);
        Assert.IsFalse(after.Text.Single().StartedWithDelta);
        Assert.AreEqual(1L, after.UnsupportedEvents);
        Assert.IsTrue(before.Sessions.Single().Text.Single().IsTruncated);
        publisher.Complete();
    }

    [TestMethod]
    public void UserMessage_IsShownWithoutTheLinesThatNameItsImageFiles()
    {
        var publisher = new SessionRuntimeEventPublisher(1);
        var path = @"C:\catalog\sessions\2026\09\23\session.attachments\one.png";
        using var details = System.Text.Json.JsonDocument.Parse(
            """{"items":[{"$type":"text","text":"Look"},{"$type":"localImage","path":"C:\\catalog\\sessions\\2026\\09\\23\\session.attachments\\one.png","displayName":"One","mediaType":"image/png"}]}""");
        SessionAgentEvent Message(AgentContentKind kind, string contentId) => new("session", new AgentContentCompletedEvent(new ModelProviderId("fake"),
            "session", DateTimeOffset.UtcNow, new AgentRunId("run"), kind, contentId, null, $"Look{Environment.NewLine}Local image (One): {path}", details.RootElement));
        publisher.TryPublish(Message(AgentContentKind.User, "user"));
        publisher.TryPublish(Message(AgentContentKind.Assistant, "assistant"));
        var text = publisher.Display.GetSnapshot().Sessions.Single().Text;
        Assert.AreEqual("Look", text.Single(row => row.Kind == AgentContentKind.User).Text);
        // Only a user message records its own images: other text is never rewritten.
        StringAssert.EndsWith(text.Single(row => row.Kind == AgentContentKind.Assistant).Text, path);
        publisher.Complete();
    }

    [TestMethod]
    public void UserMessage_IsShownWithoutTheLinesOfItsFiles_AndWithTheIdentityOfItsSend()
    {
        var publisher = new SessionRuntimeEventPublisher(1);
        using var details = System.Text.Json.JsonDocument.Parse(
            """{"items":[{"$type":"text","text":"Read"},{"$type":"localFile","path":"/catalog/session.attachments/report.pdf","displayName":"report.pdf","mediaType":"application/pdf"}],"clientRequestId":"send-1"}""");
        publisher.TryPublish(new SessionAgentEvent("session", new AgentContentCompletedEvent(new ModelProviderId("fake"), "session", DateTimeOffset.UtcNow,
            new AgentRunId("run"), AgentContentKind.User, "user", null, "Read\nAttached file (report.pdf): /catalog/session.attachments/report.pdf", details.RootElement)));
        var row = publisher.Display.GetSnapshot().Sessions.Single().Text.Single();
        Assert.AreEqual("Read", row.Text);
        Assert.AreEqual("send-1", row.ClientRequestId);
        publisher.Complete();
    }

    [TestMethod]
    public void CatalogAndMetadata_AreCopiedAsValues_NotMutableRecordsOrJsonGraphs()
    {
        var publisher = new SessionRuntimeEventPublisher(1);
        var descriptor = new CodeAlta.Catalog.SessionViewDescriptor { SessionId = "session", ProviderId = "fake", ModelId = "before" };
        publisher.TryPublish(new SessionCatalogRuntimeEvent("session", DateTimeOffset.UtcNow, descriptor));
        var before = publisher.Display.GetSnapshot();
        descriptor.ModelId = "mutated";
        Assert.AreEqual("before", publisher.Display.GetSnapshot().Sessions.Single().Configuration!.Value.ModelId);
        publisher.TryPublish(new SessionHostEvent("session", DateTimeOffset.UtcNow, AgentSessionUpdateKind.Warning,
            new string('w', RuntimeDisplayProjection.MaxMetadataCharacters + 1)));
        var after = publisher.Display.GetSnapshot().Sessions.Single();
        Assert.IsTrue(after.MetadataTruncated);
        Assert.AreEqual(RuntimeDisplayProjection.MaxMetadataCharacters, after.StatusMessage!.Length);
        Assert.IsFalse(before.Sessions.Single().MetadataTruncated);
        publisher.Complete();
    }

    [TestMethod]
    public void RendererContracts_ContainOnlyImmutableTypedValues()
    {
        // Current architecture guard, not a frozen source/hash reconstruction. Check the entire DTO property closure.
        var pending = new Queue<Type>([typeof(RuntimeDisplayReplacement)]);
        var visited = new HashSet<Type>();
        while (pending.TryDequeue(out var type))
        {
            if (!visited.Add(type)) continue;
            // DateTimeOffset is the only BCL value besides string/Guid/primitives: an immutable source-event timestamp.
            if (type == typeof(string) || type == typeof(Guid) || type == typeof(DateTimeOffset) || type.IsPrimitive || type.IsEnum) continue;
            if (Nullable.GetUnderlyingType(type) is { } underlying) { pending.Enqueue(underlying); continue; }
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(System.Collections.Immutable.ImmutableArray<>))
            { pending.Enqueue(type.GenericTypeArguments[0]); continue; }
            Assert.IsTrue(type.IsValueType && type.IsDefined(typeof(System.Runtime.CompilerServices.IsReadOnlyAttribute), false), type.FullName);
            Assert.AreEqual(typeof(RuntimeDisplayReplacement).Namespace, type.Namespace);
            foreach (var property in type.GetProperties()) pending.Enqueue(property.PropertyType);
        }
    }

    [TestMethod]
    public async Task MalformedDisplayFields_AreCountedWithoutBreakingOriginalPublication()
    {
        var publisher = new SessionRuntimeEventPublisher(8);
        publisher.TryPublish(Text("retained"));
        var malformed = Text(null!);
        var lifecycle = new SessionLifecycleRuntimeEvent("session", DateTimeOffset.UtcNow, null!);
        var catalog = new SessionCatalogRuntimeEvent("session", DateTimeOffset.UtcNow, null!);
        Assert.IsTrue(publisher.TryPublish(malformed));
        Assert.IsTrue(publisher.TryPublish(lifecycle));
        Assert.IsTrue(publisher.TryPublish(catalog));
        var snapshot = publisher.Display.GetSnapshot();
        Assert.AreEqual(4L, snapshot.Revision);
        Assert.AreEqual(3L, snapshot.Sessions.Single().UnsupportedEvents);
        Assert.AreEqual("retained", snapshot.Sessions.Single().Text.Single().Text);
        await using var originals = publisher.ReadAllAsync().GetAsyncEnumerator();
        Assert.IsTrue(await originals.MoveNextAsync());
        Assert.IsTrue(await originals.MoveNextAsync());
        Assert.AreSame(malformed, originals.Current);
        Assert.IsTrue(await originals.MoveNextAsync());
        Assert.AreSame(lifecycle, originals.Current);
        Assert.IsTrue(await originals.MoveNextAsync());
        Assert.AreSame(catalog, originals.Current);
        publisher.Complete();
    }

    [TestMethod]
    public void RunAndContentIdentity_AreIndependent_AndFinalDoesNotReplaceOtherItems()
    {
        var publisher = new SessionRuntimeEventPublisher(1);
        publisher.TryPublish(Text("run one", contentId: "shared"));
        publisher.TryPublish(new SessionAgentEvent("session", new AgentContentDeltaEvent(new ModelProviderId("fake"),
            "session", DateTimeOffset.UtcNow, new AgentRunId("second-run"), AgentContentKind.Assistant, "shared", null, "run two")));
        publisher.TryPublish(Text("other item", contentId: "other"));
        publisher.TryPublish(new SessionAgentEvent("session", new AgentContentCompletedEvent(new ModelProviderId("fake"),
            "session", DateTimeOffset.UtcNow, new AgentRunId("run"), AgentContentKind.Assistant, "shared", null, "first final")));
        var items = publisher.Display.GetSnapshot().Sessions.Single().Text;
        Assert.AreEqual(3, items.Length);
        Assert.AreEqual("first final", items.Single(i => i.RunId == "run" && i.ContentId == "shared").Text);
        Assert.AreEqual("run two", items.Single(i => i.RunId == "second-run").Text);
        Assert.AreEqual("other item", items.Single(i => i.ContentId == "other").Text);
        publisher.Complete();
    }

    [TestMethod]
    public async Task MalformedStableUtf16Identities_AreOmittedWithoutChangingOriginalEffects()
    {
        foreach (var malformed in new[] { "\ud800", "\udc00", "x\ud800x", "x\udc00x", "\ud800\ud800", "\udc00\ud800" })
        {
            var publisher = new SessionRuntimeEventPublisher(8);
            SessionRuntimeEvent[] invalid = [Text("bad session", malformed), Text("bad content", contentId: malformed),
                new SessionAgentEvent("session", new AgentContentDeltaEvent(new ModelProviderId("fake"), "session", DateTimeOffset.UtcNow,
                    new AgentRunId(malformed), AgentContentKind.Assistant, "content", null, "bad run"))];
            foreach (var original in invalid) Assert.IsTrue(publisher.TryPublish(original));
            var snapshot = publisher.Display.GetSnapshot();
            Assert.AreEqual(1L, snapshot.OmittedSessionEvents);
            Assert.AreEqual(2L, snapshot.Sessions.Single().UnsupportedEvents);
            Assert.AreEqual(0, snapshot.Sessions.Single().Text.Length);
            await using var reader = publisher.ReadAllAsync().GetAsyncEnumerator();
            foreach (var original in invalid)
            {
                Assert.IsTrue(await reader.MoveNextAsync());
                Assert.AreSame(original, reader.Current);
            }
            publisher.TryPublish(Text("valid pair", "session", "😀"));
            Assert.AreEqual("😀", publisher.Display.GetSnapshot().Sessions.Single().Text.Single().ContentId);
            var pairedIdentity = new string('x', RuntimeDisplayProjection.MaxIdentifierCharacters - 2) + "😀";
            publisher.TryPublish(new SessionAgentEvent(pairedIdentity, new AgentContentDeltaEvent(new ModelProviderId("fake"),
                pairedIdentity, DateTimeOffset.UtcNow, new AgentRunId(pairedIdentity), AgentContentKind.Assistant,
                pairedIdentity, null, "valid paired identities at bound")));
            var paired = publisher.Display.GetSnapshot().Sessions.Single(session => session.SessionId == pairedIdentity).Text.Single();
            Assert.AreEqual(pairedIdentity, paired.RunId);
            Assert.AreEqual(pairedIdentity, paired.ContentId);
            publisher.Complete();
        }
    }

    [TestMethod]
    public void ConversationWait_IsShownFromTheWaitingUpdateUntilReleaseOrRunEnd()
    {
        var publisher = new SessionRuntimeEventPublisher(8);
        var request = new AgentConversationHeldRequest(new ModelProviderId("claude-code"), "session", new AgentRunId("run"), "request",
            DateTimeOffset.UtcNow, "conversation", new AgentConversationHolder(AgentConversationHolderOrigin.VsCode, "VS Code", 42),
            [AgentConversationHeldChoice.Wait, AgentConversationHeldChoice.Cancel]);
        SessionAgentEvent Update(string state) => new("session", new AgentSessionUpdateEvent(new ModelProviderId("claude-code"), "session",
            DateTimeOffset.UtcNow, new AgentRunId("run"), AgentSessionUpdateKind.Info, "waiting", AgentConversationHeldUpdates.CreateDetails(request, state)));
        RuntimeDisplayConversationWait? Wait() => publisher.Display.GetSnapshot().Sessions.Single().ConversationWait;

        publisher.TryPublish(Text("before"));
        Assert.IsNull(Wait());
        publisher.TryPublish(Update(AgentConversationHeldUpdates.Waiting));
        Assert.AreEqual("VS Code", Wait()?.OriginText);
        // Another update of the session (a plain Info, a text) leaves the wait as it is.
        publisher.TryPublish(new SessionAgentEvent("session", new AgentSessionUpdateEvent(new ModelProviderId("claude-code"), "session",
            DateTimeOffset.UtcNow, null, AgentSessionUpdateKind.Info, "other")));
        Assert.AreEqual("VS Code", Wait()?.OriginText);
        publisher.TryPublish(Update(AgentConversationHeldUpdates.Released));
        Assert.IsNull(Wait());

        publisher.TryPublish(Update(AgentConversationHeldUpdates.Waiting));
        publisher.TryPublish(new SessionLifecycleRuntimeEvent("session", DateTimeOffset.UtcNow,
            new SessionLifecycleEvent { SessionId = "session", Kind = SessionLifecycleEventKind.RunAborted, RunId = "run" }));
        Assert.IsNull(Wait());

        // Where the other process runs is bounded.
        var longOrigin = request with { Holder = request.Holder with { OriginText = new string('x', 200) } };
        publisher.TryPublish(new SessionAgentEvent("session", new AgentSessionUpdateEvent(new ModelProviderId("claude-code"), "session",
            DateTimeOffset.UtcNow, null, AgentSessionUpdateKind.Info, null, AgentConversationHeldUpdates.CreateDetails(longOrigin, AgentConversationHeldUpdates.Waiting))));
        Assert.AreEqual(RuntimeDisplayProjection.MaxConversationWaitOriginCharacters, Wait()?.OriginText.Length);
        publisher.Complete();
    }

    [TestMethod]
    public void LiveGenerationRate_IsReplacedEvenAfterTheTextPrefixFilled_AndClearsAtToolStart()
    {
        var publisher = new SessionRuntimeEventPublisher(8);
        var delta = (AgentContentDeltaEvent)Text(new string('t', RuntimeDisplayProjection.MaxTextCharacters + 1)).Event;
        void Publish(AgentEvent item) => publisher.TryPublish(new SessionAgentEvent("session", item));
        double? Rate() => publisher.Display.GetSnapshot().Sessions.Single().GenerationRate;
        Publish(delta);
        Assert.IsNull(Rate());
        Publish(delta with { EstimatedTokensPerSecond = 42.5 });
        Assert.AreEqual(42.5, Rate());
        Publish(new AgentActivityEvent(delta.ProviderId, "session", delta.Timestamp, delta.RunId, AgentActivityKind.ToolCall,
            AgentActivityPhase.Started, "tool", null, "shell", null));
        Assert.IsNull(Rate());
        publisher.Complete();
    }

    private static SessionAgentEvent Text(string text, string session = "session", string contentId = "content") => new(session,
        new AgentContentDeltaEvent(new ModelProviderId("fake"), session, DateTimeOffset.UtcNow, new AgentRunId("run"),
            AgentContentKind.Assistant, contentId, null, text));
}
