using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CodeAlta.Agent;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugin.Mobile.Tests;

[TestClass]
public sealed class MobilePushTests
{
    [TestMethod]
    public void OnlyTurnEndsAndNewActionableRequestsNotify_WithoutRepeatingPolls()
    {
        var events = new MobilePushEvents();
        events.Observe(Turn(AgentActivityPhase.Started));
        var ask = new PluginAskSummary("s1", "ask", "0", "pending", false);
        events.Pending([ask], []);
        Assert.IsFalse(events.Reader.TryRead(out _), "An ordinary ask is not actionable until the turn ends.");
        events.Observe(Turn(AgentActivityPhase.Completed));
        events.Observe(Turn(AgentActivityPhase.Completed));
        Assert.AreEqual(new MobilePushNotice("s1", "completed"), Read(events));
        events.Pending([ask], []);
        Assert.AreEqual(new MobilePushNotice("s1", "answer"), Read(events));
        events.Pending([ask], []);
        events.Pending(null, null);
        Assert.IsFalse(events.Reader.TryRead(out _), "Unchanged polls and failed reads do not notify again.");
        events.Pending([ask with { Revision = "1" }], [new("s2", "permission", 1)]);
        Assert.AreEqual(new MobilePushNotice("s1", "answer"), Read(events));
        Assert.AreEqual(new MobilePushNotice("s2", "approval"), Read(events));
        events.Pending([ask with { Revision = "1" }], [new("s2", "permission", 2)]);
        Assert.IsFalse(events.Reader.TryRead(out _), "The same first permission, even with more queued, is not new.");
        events.Pending([], [new("s2", "next-permission", 1)]);
        Assert.AreEqual(new MobilePushNotice("s2", "approval"), Read(events));
        events.Pending([ask], []);
        Assert.AreEqual(new MobilePushNotice("s1", "answer"), Read(events), "A new request after none is told of.");
        events.Observe(Turn(AgentActivityPhase.Started, "turn-2"));
        events.Pending([ask with { Immediate = true }], []);
        Assert.AreEqual(new MobilePushNotice("s1", "answer"), Read(events), "An in-turn question is actionable immediately.");
        events.Observe(Turn(AgentActivityPhase.Failed, "turn-2"));
        Assert.AreEqual(new MobilePushNotice("s1", "failed"), Read(events));
        events.Observe(Turn(AgentActivityPhase.Canceled, "turn-3"));
        Assert.IsFalse(events.Reader.TryRead(out _), "Stopping a turn is not a completion alert.");
    }

    [TestMethod]
    public void ARuntimeWithoutTurnActivities_NotifiesTheEndOfEachPromptOnce()
    {
        var events = new MobilePushEvents();
        var provider = new ModelProviderId("test");
        AgentEvent Prompt() => new AgentContentCompletedEvent(provider, "s1", DateTimeOffset.UtcNow, null, AgentContentKind.User, "u", null, "Write a poem");
        AgentEvent Idle() => new AgentSessionUpdateEvent(provider, "s1", DateTimeOffset.UtcNow, null, AgentSessionUpdateKind.Idle, null);

        events.Observe(Idle());
        Assert.IsFalse(events.Reader.TryRead(out _), "An idle session that ran no prompt finished nothing.");
        events.Observe(Prompt());
        var ask = new PluginAskSummary("s1", "ask", "0", "pending", false);
        events.Pending([ask], []);
        Assert.IsFalse(events.Reader.TryRead(out _), "An ordinary ask waits for the end of the prompt's turn.");
        events.Observe(Idle());
        events.Observe(Idle());
        Assert.AreEqual(new MobilePushNotice("s1", "completed"), Read(events));
        Assert.IsFalse(events.Reader.TryRead(out _), "A second idle ends no other turn.");

        events.Observe(Prompt());
        events.Observe(new AgentErrorEvent(provider, "s1", DateTimeOffset.UtcNow, "The provider is unavailable.", new HttpRequestException("down")));
        events.Observe(Idle());
        Assert.AreEqual(new MobilePushNotice("s1", "failed"), Read(events));
        Assert.IsFalse(events.Reader.TryRead(out _), "The idle after the error ends no other turn.");

        events.Observe(Prompt());
        events.Observe(new AgentErrorEvent(provider, "s1", DateTimeOffset.UtcNow, "Run cancelled before the assistant response completed.", new OperationCanceledException()));
        events.Observe(Idle());
        Assert.IsFalse(events.Reader.TryRead(out _), "A stopped run is no alert.");
    }

    [TestMethod]
    public void NamedRuns_HandleOutOfOrderEvents_EarlyFailures_OverlappingQueuedRuns_AndTimeouts()
    {
        var events = new MobilePushEvents();
        var provider = new ModelProviderId("test");
        var ask = new PluginAskSummary("s1", "ask", "0", "pending", false);
        AgentEvent Prompt(string runId) => new AgentContentCompletedEvent(provider, "s1", DateTimeOffset.UtcNow, new AgentRunId(runId), AgentContentKind.User, "u-" + runId, null, "Go");
        AgentEvent Idle(string runId) => new AgentSessionUpdateEvent(provider, "s1", DateTimeOffset.UtcNow, new AgentRunId(runId), AgentSessionUpdateKind.Idle, null);

        // Fast turn where Idle reaches the plugin before User: notifies once and does not leave the session stuck running.
        events.Observe(Idle("run-1"));
        events.Observe(Prompt("run-1"));
        Assert.AreEqual(new MobilePushNotice("s1", "completed"), Read(events));
        events.Pending([ask], []);
        Assert.AreEqual(new MobilePushNotice("s1", "answer"), Read(events), "A late User event for an ended run must not suppress asks.");
        events.Pending([], []);

        // Fast cancellation where Error(OCE) reaches the plugin before User: no alert, not stuck running.
        events.Observe(new AgentErrorEvent(provider, "s1", DateTimeOffset.UtcNow, "Run cancelled.", new OperationCanceledException(), new AgentRunId("run-2")));
        events.Observe(Prompt("run-2"));
        Assert.IsFalse(events.Reader.TryRead(out _));
        events.Pending([ask], []);
        Assert.AreEqual(new MobilePushNotice("s1", "answer"), Read(events));
        events.Pending([], []);

        // Early run failure before User is emitted, followed by a nameless runtime follow-up error: one failed alert.
        events.Observe(new AgentErrorEvent(provider, "s1", DateTimeOffset.UtcNow, "The worktree no longer exists.", new InvalidOperationException("gone"), new AgentRunId("run-3")));
        events.Observe(new AgentErrorEvent(provider, "s1", DateTimeOffset.UtcNow, "The worktree no longer exists.", new InvalidOperationException("gone")));
        Assert.AreEqual(new MobilePushNotice("s1", "failed"), Read(events));
        Assert.IsFalse(events.Reader.TryRead(out _), "Follow-up runtime error does not double-notify.");

        // Out-of-order nameless follow-up error before the run's own error: still notifies failed once.
        events.Observe(Prompt("run-4"));
        events.Observe(new AgentErrorEvent(provider, "s1", DateTimeOffset.UtcNow, "Upstream failed.", new HttpRequestException("down")));
        Assert.IsFalse(events.Reader.TryRead(out _), "Only the named error knows how the run ended.");
        events.Observe(new AgentErrorEvent(provider, "s1", DateTimeOffset.UtcNow, "Upstream failed.", new HttpRequestException("down"), new AgentRunId("run-4")));
        Assert.AreEqual(new MobilePushNotice("s1", "failed"), Read(events));
        Assert.IsFalse(events.Reader.TryRead(out _));

        // Next queued run starts before the previous run's Idle arrives: the previous Idle does not clear the new running state.
        events.Observe(Prompt("run-5"));
        events.Observe(Prompt("run-6"));
        events.Observe(Idle("run-5"));
        Assert.AreEqual(new MobilePushNotice("s1", "completed"), Read(events));
        events.Pending([ask], []);
        Assert.IsFalse(events.Reader.TryRead(out _), "run-6 is still running so its ordinary ask still waits.");
        events.Observe(Idle("run-6"));
        Assert.AreEqual(new MobilePushNotice("s1", "completed"), Read(events));
        events.Pending([ask], []);
        Assert.AreEqual(new MobilePushNotice("s1", "answer"), Read(events));
        events.Pending([], []);

        // HTTP timeout and classified provider failures whose text mentions "cancel" are failures, not user cancellations.
        events.Observe(Prompt("run-7"));
        events.Observe(new AgentErrorEvent(provider, "s1", DateTimeOffset.UtcNow,
            "The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.",
            new TaskCanceledException("timeout", new TimeoutException()), new AgentRunId("run-7")));
        Assert.AreEqual(new MobilePushNotice("s1", "failed"), Read(events));

        events.Observe(Prompt("run-8"));
        events.Observe(new AgentErrorEvent(provider, "s1", DateTimeOffset.UtcNow,
            "Your subscription has been cancelled.", (Exception?)null, new AgentRunId("run-8"))
        {
            Failure = new AgentFailureInfo(AgentFailureKind.QuotaExhausted),
        });
        Assert.AreEqual(new MobilePushNotice("s1", "failed"), Read(events));

        // Shutdown clears active turn state without sending a completion alert.
        events.Observe(Prompt("run-9"));
        events.Observe(new AgentSessionUpdateEvent(provider, "s1", DateTimeOffset.UtcNow, null, AgentSessionUpdateKind.Shutdown, null));
        Assert.IsFalse(events.Reader.TryRead(out _));
        events.Pending([ask], []);
        Assert.AreEqual(new MobilePushNotice("s1", "answer"), Read(events));
    }

    [TestMethod]
    public void ADelayedRuntimeFailureCannotEndTheNextQueuedRun()
    {
        var events = new MobilePushEvents();
        var provider = new ModelProviderId("test");
        var failure = new HttpRequestException("down");
        var next = new AgentRunId("next");
        events.Observe(new AgentErrorEvent(provider, "s1", DateTimeOffset.UtcNow, failure.Message, failure, new AgentRunId("first")));
        Assert.AreEqual(new MobilePushNotice("s1", "failed"), Read(events));
        events.Observe(new AgentContentCompletedEvent(provider, "s1", DateTimeOffset.UtcNow, next, AgentContentKind.User, "u", null, "Go"));
        events.Observe(new AgentErrorEvent(provider, "s1", DateTimeOffset.UtcNow, failure.Message, failure));
        events.Pending([new("s1", "ask", "0", "pending", false)], []);
        Assert.IsFalse(events.Reader.TryRead(out _), "The previous send's nameless error cannot fail the next run or release its ask.");
        events.Observe(new AgentSessionUpdateEvent(provider, "s1", DateTimeOffset.UtcNow, next, AgentSessionUpdateKind.Idle, null));
        Assert.AreEqual(new MobilePushNotice("s1", "completed"), Read(events));
    }

    [TestMethod]
    public void LatePromptsAcrossQueuedRunsDoNotHideOrReleaseAsks()
    {
        var events = new MobilePushEvents();
        var provider = new ModelProviderId("test");
        var ask = new PluginAskSummary("s1", "ask", "0", "pending", false);
        var start = DateTimeOffset.UnixEpoch;
        var first = new AgentContentCompletedEvent(provider, "s1", start, new AgentRunId("first"), AgentContentKind.User, "u1", null, "Go");
        var firstEnd = new AgentSessionUpdateEvent(provider, "s1", start.AddSeconds(1), first.RunId, AgentSessionUpdateKind.Idle, null);
        var second = new AgentContentCompletedEvent(provider, "s1", start.AddSeconds(2), new AgentRunId("second"), AgentContentKind.User, "u2", null, "Go again");
        var secondEnd = new AgentSessionUpdateEvent(provider, "s1", start.AddSeconds(3), second.RunId, AgentSessionUpdateKind.Idle, null);

        events.Observe(second);
        events.Observe(first);
        events.Observe(firstEnd);
        Assert.AreEqual(new MobilePushNotice("s1", "completed"), Read(events));
        events.Pending([ask], []);
        Assert.IsFalse(events.Reader.TryRead(out _), "The second run is still running even if the first prompt reached the plugin later.");
        events.Observe(secondEnd);
        Assert.AreEqual(new MobilePushNotice("s1", "completed"), Read(events));

        events.Reset();
        events.Observe(firstEnd);
        events.Observe(second);
        events.Observe(secondEnd);
        events.Observe(first);
        Assert.AreEqual("completed", Read(events).Kind);
        Assert.AreEqual("completed", Read(events).Kind);
        events.Pending([ask], []);
        Assert.AreEqual("answer", Read(events).Kind, "A prompt delayed past both ends must not leave the session running.");

        events.Reset();
        events.Observe(first);
        events.Observe(second);
        events.Observe(secondEnd);
        Assert.AreEqual("completed", Read(events).Kind);
        events.Pending([ask], []);
        Assert.AreEqual("answer", Read(events).Kind, "A missing end of an earlier turn cannot block asks after the next turn finishes.");
    }

    [TestMethod]
    public void SubscriptionsCannotMakeTheHostCallArbitraryOrRedirectedEndpoints()
    {
        foreach (var endpoint in new[] { "http://fcm.googleapis.com/a", "https://127.0.0.1/a", "https://localhost/a", "https://fcm.googleapis.com.evil.test/a",
            "https://user@fcm.googleapis.com/a", "https://fcm.googleapis.com:444/a", "https://fcm.googleapis.com/a#fragment", "https://evil.test/a", "not a URL" })
            Assert.IsFalse(MobilePush.ValidEndpoint(endpoint), endpoint);
        foreach (var endpoint in new[] { "https://fcm.googleapis.com/a", "https://web.push.apple.com/a", "https://updates.push.services.mozilla.com/a", "https://wns2.notify.windows.com/a" })
            Assert.IsTrue(MobilePush.ValidEndpoint(endpoint), endpoint);
        Assert.IsFalse(MobilePush.ValidKeys("bad", "bad"));
        Assert.IsFalse(MobilePush.ValidKeys(Base64Url.EncodeToString(new byte[65]), Base64Url.EncodeToString(new byte[16])));
    }

    [TestMethod]
    public async Task SubscriptionsAndIdentitySurviveRestart_EncryptedMessagesOpenTheSession_AndResetStopsDelivery()
    {
        var state = new MobileSettingsTests.MemoryState();
        var access = await MobileAccess.LoadAsync(state, default);
        var phone = await SignInAsync(access);
        using var receiver = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var subscription = Subscription(receiver);
        string publicKey;
        using (var first = await MobilePush.LoadAsync(state, access, default))
        {
            publicKey = first.PublicKey;
            Assert.IsFalse(await first.SubscribeAsync("invalid", subscription, default));
            Assert.IsTrue(await first.SubscribeAsync(phone, subscription, default));
            Assert.IsFalse(state.AllText.Contains(phone, StringComparison.Ordinal), "The phone's sign-in key is never persisted.");
        }

        var delivery = new Delivery();
        using var restarted = await MobilePush.LoadAsync(state, access, default, delivery);
        Assert.AreEqual(publicKey, restarted.PublicKey);
        var alta = new FakeAlta().Answer("session status s1", FakeAlta.Status("s1", "p1", "personal"));
        var sessions = new MobileSessions(alta, new FakeSpaces(), new MobileLive());
        await restarted.SendAsync(new("s1", "completed"), sessions, default);
        Assert.AreEqual(1, delivery.Requests.Count);
        var sent = delivery.Requests[0];
        StringAssert.StartsWith(sent.Authorization!, "vapid ");
        AssertVapid(sent.Authorization!, publicKey, "https://fcm.googleapis.com");
        Assert.AreEqual("aes128gcm", sent.Encoding);
        Assert.AreEqual("600", sent.Ttl);
        var decoded = JsonNode.Parse(Decrypt(sent.Body, receiver, Base64Url.DecodeFromChars((string)subscription["keys"]!["auth"]!)))!;
        Assert.AreEqual("s1", (string?)decoded["sessionId"]);
        Assert.AreEqual("completed", (string?)decoded["kind"]);
        Assert.AreEqual(2, decoded.AsObject().Count, "No conversation, title or commands leave the computer.");

        var child = FakeAlta.Status("c1", "p1", "personal");
        child["parentSessionId"] = "s1";
        alta.Answer("session status c1", child);
        await restarted.SendAsync(new("c1", "completed"), sessions, default);
        await restarted.SendAsync(new("c1", "failed"), sessions, default);
        Assert.AreEqual(1, delivery.Requests.Count, "A sub-agent reports the end of its turn to its parent only.");
        await restarted.SendAsync(new("c1", "answer"), sessions, default);
        Assert.AreEqual(2, delivery.Requests.Count, "A sub-agent's question still needs the person.");

        await access.ResetAsync(default);
        await restarted.SendAsync(new("s1", "answer"), sessions, default);
        Assert.AreEqual(2, delivery.Requests.Count, "Reset immediately revokes notifications, including saved subscriptions.");
    }

    [TestMethod]
    public async Task HiddenSessionsAreNotPushed_ExpiredSubscriptionsAreRemoved_AndUnsubscribeOnlyAffectsItsPhone()
    {
        var state = new MobileSettingsTests.MemoryState();
        var access = await MobileAccess.LoadAsync(state, default);
        var phone = await SignInAsync(access);
        var second = await SignInAsync(access);
        using var receiver = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var delivery = new Delivery { Status = HttpStatusCode.Gone };
        using var push = await MobilePush.LoadAsync(state, access, default, delivery);
        Assert.IsTrue(await push.SubscribeAsync(phone, Subscription(receiver), default));
        Assert.IsTrue(await push.SubscribeAsync(second, Subscription(receiver, "second"), default));
        var alta = new FakeAlta().Answer("session status s1", FakeAlta.Status("s1", "p1", "private"))
            .Answer("session status old", FakeAlta.Status("old", "p1", "private", state: "archived"));
        var spaces = new FakeSpaces("personal");
        var sessions = new MobileSessions(alta, spaces, new MobileLive());
        await push.SendAsync(new("s1", "approval"), sessions, default);
        Assert.AreEqual(0, delivery.Requests.Count, "Space restrictions apply to push as well as the page.");
        spaces.Assigned = [];
        await push.SendAsync(new("old", "completed"), sessions, default);
        Assert.AreEqual(0, delivery.Requests.Count, "An archived session tells nothing, though the page reads it.");
        spaces.Assigned = ["personal"];
        await push.UnsubscribeAsync(phone, default);
        spaces.Assigned = [];
        await push.SendAsync(new("s1", "approval"), sessions, default);
        Assert.AreEqual(1, delivery.Requests.Count);
        StringAssert.EndsWith(delivery.Requests[0].Endpoint, "/second");
        await push.SendAsync(new("s1", "approval"), sessions, default);
        Assert.AreEqual(1, delivery.Requests.Count, "A 410 removes the expired subscription.");
        var saved = await state.ReadJsonAsync<MobilePushFile>(PluginStateScope.User, MobilePush.FileName);
        Assert.AreEqual(0, saved!.Phones.Count);
    }

    // Independent RFC 8292 check: the token is an ES256 JWT for the origin of the push service, signed by the key the phone subscribed with.
    private static void AssertVapid(string authorization, string publicKey, string audience)
    {
        var parameters = authorization["vapid ".Length..].Split(", ").Select(static part => part.Split('=', 2)).ToDictionary(static part => part[0], static part => part[1]);
        Assert.AreEqual(publicKey, parameters["k"]);
        var parts = parameters["t"].Split('.');
        Assert.AreEqual(3, parts.Length);
        var header = JsonNode.Parse(Base64Url.DecodeFromChars(parts[0]))!;
        Assert.AreEqual("ES256", (string?)header["alg"]);
        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(parts[1]))!;
        Assert.AreEqual(audience, (string?)claims["aud"]);
        Assert.AreEqual("https://codealta.io", (string?)claims["sub"]);
        var expires = DateTimeOffset.FromUnixTimeSeconds((long)claims["exp"]!);
        Assert.IsTrue(expires > DateTimeOffset.UtcNow && expires <= DateTimeOffset.UtcNow.AddHours(24), "RFC 8292 allows at most 24 hours.");
        var key = Base64Url.DecodeFromChars(publicKey);
        using var verifier = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = key[1..33], Y = key[33..] } });
        Assert.IsTrue(verifier.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256));
    }

    private static AgentActivityEvent Turn(AgentActivityPhase phase, string id = "turn-1")
        => new(new ModelProviderId("test"), "s1", DateTimeOffset.UtcNow, null, AgentActivityKind.Turn, phase, id, null, null, null);

    private static MobilePushNotice Read(MobilePushEvents events)
    {
        Assert.IsTrue(events.Reader.TryRead(out var notice));
        return notice;
    }

    internal static async Task<string> SignInAsync(MobileAccess access)
        => (await access.SignInAsync(await access.PairAsync(default), default))!;

    internal static JsonObject Subscription(ECDiffieHellman receiver, string path = "first")
    {
        var point = receiver.ExportParameters(false).Q;
        return new JsonObject
        {
            ["endpoint"] = "https://fcm.googleapis.com/" + path,
            ["keys"] = new JsonObject { ["p256dh"] = Base64Url.EncodeToString([4, .. point.X!, .. point.Y!]), ["auth"] = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)) },
        };
    }

    // Independent RFC 8291 receiver: verifies that the delivered payload really is decryptable by the subscribed phone.
    private static string Decrypt(byte[] record, ECDiffieHellman receiver, byte[] auth)
    {
        var serverPoint = record[21..(21 + record[20])];
        using var server = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = serverPoint[1..33], Y = serverPoint[33..] } });
        var point = receiver.ExportParameters(false).Q;
        var secret = receiver.DeriveRawSecretAgreement(server.PublicKey);
        byte[] info = [.. Encoding.ASCII.GetBytes("WebPush: info\0"), 4, .. point.X!, .. point.Y!, .. serverPoint];
        var material = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, auth, info);
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, material, 16, record[..16], Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, material, 12, record[..16], Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));
        var start = 21 + record[20];
        var plaintext = new byte[record.Length - start - 16];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, record.AsSpan(start, plaintext.Length), record.AsSpan(record.Length - 16), plaintext);
        var delimiter = plaintext.Length - 1;
        while (plaintext[delimiter] == 0) delimiter--;
        Assert.AreEqual(2, plaintext[delimiter]);
        return Encoding.UTF8.GetString(plaintext.AsSpan(0, delimiter));
    }

    private sealed record Sent(string Endpoint, string? Authorization, string Encoding, string Ttl, byte[] Body);

    private sealed class Delivery : HttpMessageHandler
    {
        internal List<Sent> Requests { get; } = [];
        internal HttpStatusCode Status { get; init; } = HttpStatusCode.Created;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new(request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), request.Content!.Headers.ContentEncoding.Single(),
                request.Headers.GetValues("TTL").Single(), await request.Content.ReadAsByteArrayAsync(cancellationToken)));
            return new HttpResponseMessage(Status);
        }
    }
}
