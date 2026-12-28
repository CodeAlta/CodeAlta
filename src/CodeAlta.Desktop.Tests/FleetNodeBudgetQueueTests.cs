using System.Collections.Concurrent;
using CodeAlta.Fleet.Client;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Server;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// The budgets of a node and the prompts its node API queues or steers (<c>doc/fleet/observability.md</c>, budgets and alerts): a
/// queued prompt starts a turn later, and the node admits it to its budgets then, as a send; one a budget refuses never reaches the
/// model. A steer goes into the turn that runs, which its own admission let in: it is not admitted again.
/// </summary>
[TestClass]
public sealed class FleetNodeBudgetQueueTests
{
    private static readonly TimeSpan Patience = TestTime.Seconds(30);

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ASendHeldAtABudget_MakesItsSessionWait_AndIsSentOnceAdmittedAfterARestart()
    {
        var token = TestContext.CancellationToken;
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await FleetNodeFixture.StartAsync(token, null, async (run, held, cancellation) =>
        {
            held();
            await never.Task.WaitAsync(cancellation).ConfigureAwait(false);
            return FleetBudgetAdmission.Admitted;
        });
        await using var client = await FleetNodeClient.ConnectAsync(await fixture.PairViewerAsync(token), fixture.ViewerIdentity, token);
        var project = await fixture.Host.ProjectCatalog.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(fixture.Root, "held-project")).FullName);
        var created = await client.CreateSessionAsync(new FleetCreateSessionParams(Title: "Report", ProjectId: project.Id), "create-held", token);
        Assert.AreEqual(FleetBudgetCommandStatuses.Held, (await client.SendAsync(created.SessionId, "The held work.", retryKey: "send-held", cancellationToken: token)).Status);

        var choices = await client.GetSessionProviderChoicesAsync(created.SessionId, token);
        var heldSwitch = await client.SelectSessionProviderAsync(new(created.SessionId, choices.RuntimeInstanceId!.Value,
            choices.AttachmentGeneration, choices.ProviderKey!, choices.Revision!, "other"), "held-switch", token);
        Assert.AreEqual("queue_pending", heldSwitch.Status);

        // The send waits for a person: its session says so, and does not move meanwhile.
        CollectionAssert.Contains((await fixture.Host.ListSessionsWaitingForPersonAsync()).ToList(), created.SessionId);
        Assert.AreEqual("waiting", (await fixture.Service.MoveSender.PreviewAsync(created.SessionId, token)).Busy, "a session whose send waits does not move");

        // The node restarts while it waits: the send is not lost, and goes once the budgets admit it.
        var restarted = new FleetNodeService(new FleetNodeServiceOptions
        {
            Host = fixture.Host, Identity = fixture.NodeIdentity, TrustedDevices = new CodeAlta.Fleet.Identity.TrustedDeviceStore(Path.Combine(fixture.Root, "restarted"),
                TimeProvider.System), Name = "test-node", Version = "1.0.0",
            AdmitBudget = (_, _, _) => Task.FromResult(FleetBudgetAdmission.Admitted),
        });
        restarted.ResumeHeldSends();
        try
        {
            var deadline = DateTime.UtcNow + Patience;
            while (!fixture.Provider.Prompts.Any(static prompt => prompt.Contains("The held work.", StringComparison.Ordinal)) && DateTime.UtcNow < deadline)
                await Task.Delay(50, token);
            Assert.IsTrue(fixture.Provider.Prompts.Any(static prompt => prompt.Contains("The held work.", StringComparison.Ordinal)), "the held send survives a restart");
            // Forgotten once its run started: the session waits no more.
            while ((await fixture.Host.ListSessionsWaitingForPersonAsync()).Contains(created.SessionId) && DateTime.UtcNow < deadline) await Task.Delay(50, token);
            Assert.IsFalse((await fixture.Host.ListSessionsWaitingForPersonAsync()).Contains(created.SessionId), "sent, the session waits no more");
        }
        finally
        {
            await restarted.DisposeAsync();
        }
    }

    // A power loss cut the last record of the journal, which may be the prompt of the held send: too large for a page, it
    // is left out by the page that meets it, and that page has older ones. The search does not know that the prompt was
    // not sent, and the send stays held rather than be made twice (#533).
    [TestMethod]
    public async Task ARestart_KeepsAHeldPromptHeld_WhenTheLastRecordOfTheJournalIsCutAndTooLargeForAPage()
    {
        var token = TestContext.CancellationToken;
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await FleetNodeFixture.StartAsync(token, null, async (run, held, cancellation) =>
        {
            held();
            await never.Task.WaitAsync(cancellation).ConfigureAwait(false);
            return FleetBudgetAdmission.Admitted;
        });
        await using var client = await FleetNodeClient.ConnectAsync(await fixture.PairViewerAsync(token), fixture.ViewerIdentity, token);
        var created = await client.CreateSessionAsync(new FleetCreateSessionParams(Title: "Report"), "create-cut", token);
        Assert.AreEqual(FleetBudgetCommandStatuses.Held, (await client.SendAsync(created.SessionId, "The held work.", retryKey: "send-cut", cancellationToken: token)).Status);

        // More whole records than a page holds, then a record without its line end, larger than a page reads.
        var journal = Directory.EnumerateFiles(fixture.Root, "*.jsonl", SearchOption.AllDirectories)
            .Single(path => Path.GetFileName(path).Contains(created.SessionId, StringComparison.Ordinal));
        var provider = new CodeAlta.Agent.ModelProviderId("provider");
        var records = new System.Text.StringBuilder();
        for (var index = 0; index < 250; index++)
        {
            records.Append(CodeAlta.Agent.AgentJsonExtensions.ToJson(new CodeAlta.Agent.AgentContentCompletedEvent(provider, created.SessionId, DateTimeOffset.UtcNow,
                new("run-filler"), CodeAlta.Agent.AgentContentKind.Assistant, "filler:" + index, null, "Filler " + index))).Append('\n');
        }

        var prompt = CodeAlta.Agent.AgentJsonExtensions.ToJson(new CodeAlta.Agent.AgentContentCompletedEvent(provider, created.SessionId, DateTimeOffset.UtcNow,
            new("run-cut"), CodeAlta.Agent.AgentContentKind.User, "user:run-cut", null, new string('x', 400 * 1024)));
        await File.AppendAllTextAsync(journal, records + prompt[..^8], token);
        var page = await fixture.Host.WorkspaceReads.ReadHistoryTailPageAsync(created.SessionId, null, token);
        Assert.IsTrue(page.TailOmitted, "the cut record is left out");
        Assert.IsNotNull(page.Next, "and the page has older ones");

        var restarted = new FleetNodeService(new FleetNodeServiceOptions
        {
            Host = fixture.Host, Identity = fixture.NodeIdentity, TrustedDevices = new CodeAlta.Fleet.Identity.TrustedDeviceStore(Path.Combine(fixture.Root, "restarted"),
                TimeProvider.System), Name = "test-node", Version = "1.0.0",
            AdmitBudget = (_, _, _) => Task.FromResult(FleetBudgetAdmission.Admitted),
        });
        restarted.ResumeHeldSends();
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), token);
            Assert.IsFalse(fixture.Provider.Prompts.Any(static prompt => prompt.Contains("The held work.", StringComparison.Ordinal)), "a send that may have been made is not made again");
            CollectionAssert.Contains((await fixture.Host.ListSessionsWaitingForPersonAsync()).ToList(), created.SessionId, "it stays held");
        }
        finally
        {
            await restarted.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task TheHeldFirstPromptOfANewSession_AsksTheSameHoldAfterARestart()
    {
        var token = TestContext.CancellationToken;
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new ConcurrentQueue<FleetNodeBudgetRun>();
        await using var fixture = await FleetNodeFixture.StartAsync(token, null, async (run, held, cancellation) =>
        {
            first.Enqueue(run);
            held();
            await never.Task.WaitAsync(cancellation).ConfigureAwait(false);
            return FleetBudgetAdmission.Admitted;
        });
        await using var client = await FleetNodeClient.ConnectAsync(await fixture.PairViewerAsync(token), fixture.ViewerIdentity, token);
        var created = await client.CreateSessionAsync(new FleetCreateSessionParams(Title: "Report", Prompt: "The first held work."), "create-first-held", token);
        Assert.AreEqual(FleetBudgetCommandStatuses.Held, created.Send?.Status);
        var asked = first.Single();
        Assert.AreEqual(created.SessionId, asked.RunId, "the first run of a session is admitted as the session");

        // After a restart the same run asks the same hold: the person who continues it continues this one, not another.
        var resumed = new ConcurrentQueue<FleetNodeBudgetRun>();
        var restarted = new FleetNodeService(new FleetNodeServiceOptions
        {
            Host = fixture.Host, Identity = fixture.NodeIdentity, TrustedDevices = new CodeAlta.Fleet.Identity.TrustedDeviceStore(Path.Combine(fixture.Root, "restarted"),
                TimeProvider.System), Name = "test-node", Version = "1.0.0",
            AdmitBudget = (run, _, _) => { resumed.Enqueue(run); return Task.FromResult(FleetBudgetAdmission.Admitted); },
        });
        restarted.ResumeHeldSends();
        try
        {
            await WaitUntilAsync(() => fixture.Provider.Prompts.Any(static prompt => prompt.Contains("The first held work.", StringComparison.Ordinal)), token);
            var again = resumed.Single();
            Assert.AreEqual((asked.RunId, asked.Nonce), (again.RunId, again.Nonce), "the restart asks the hold the first start asked");
        }
        finally
        {
            await restarted.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task ARestart_DoesNotSendAHeldPromptAgain_WhoseRunStartedLongAgoInTheJournal()
    {
        var token = TestContext.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await FleetNodeFixture.StartAsync(token, null, async (_, held, cancellation) =>
        {
            held();
            await release.Task.WaitAsync(cancellation).ConfigureAwait(false);
            return FleetBudgetAdmission.Admitted;
        });
        await using var client = await FleetNodeClient.ConnectAsync(await fixture.PairViewerAsync(token), fixture.ViewerIdentity, token);
        var created = await client.CreateSessionAsync(new FleetCreateSessionParams(Title: "Report"), "create-long", token);
        Assert.AreEqual(FleetBudgetCommandStatuses.Held, (await client.SendAsync(created.SessionId, "The work sent long ago.", retryKey: "send-long", cancellationToken: token)).Status);
        var file = Path.Combine(fixture.Host.CatalogOptions.FleetRoot, "held-sends.json");
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Host.Commands.SendStarting = (_, cancellation) => { reached.TrySetResult(); return unblock.Task.WaitAsync(cancellation); };
        release.SetResult();
        await reached.Task.WithinAsync(Patience, token);
        var whileStarting = File.ReadAllText(file);
        unblock.SetResult();
        fixture.Host.Commands.SendStarting = null;
        await WaitUntilAsync(() => fixture.Provider.Prompts.Any(static prompt => prompt.Contains("The work sent long ago.", StringComparison.Ordinal)), token);

        // Many turns after it, with long answers: its prompt is far back in the journal, more pages back than a short search reads.
        const int Turns = 40;
        for (var index = 0; index < Turns; index++)
        {
            fixture.Provider.Turns.Enqueue((_, _) => Task.FromResult(ScriptedFleetProvider.Answer(new string((char)('a' + index % 26), 30_000))));
            await WaitUntilAsync(async () => (await client.GetSessionStateAsync(created.SessionId, token)).ActiveRunId is null, token);
            var sent = await client.SendAsync(created.SessionId, $"Filler {index}.", retryKey: $"filler-{index}", cancellationToken: token);
            for (var attempt = 0; sent.Status == "busy" && attempt < 200; attempt++)
            {
                await Task.Delay(50, token);
                sent = await client.SendAsync(created.SessionId, $"Filler {index}.", retryKey: $"filler-{index}", cancellationToken: token);
            }

            var expected = index + 2;
            await WaitUntilAsync(() => fixture.Provider.Prompts.Count >= expected, token,
                () => Task.FromResult($"sent {index}: {sent.Status} {sent.Code}; prompts {fixture.Provider.Prompts.Count}"));
        }

        await WaitUntilAsync(async () => (await client.GetSessionStateAsync(created.SessionId, token)).ActiveRunId is null, token);

        // Its prompt is more pages back in the journal than a short search reads.
        var (sentBefore, pages) = await JournaledAsync(fixture, created.SessionId, "send-long", token);
        Assert.AreEqual(1, sentBefore);
        Assert.IsTrue(pages > 16, $"the prompt is {pages} pages back");

        // The node ended after the run of the held prompt started but before it forgot it: a fresh process, with no receipt of the
        // first, finds it in the journal.
        await fixture.RestartHostAsync(token);
        File.WriteAllText(file, whileStarting);
        fixture.Service.ResumeHeldSends();
        await Task.Delay(TimeSpan.FromSeconds(3), token);
        Assert.AreEqual(1, (await JournaledAsync(fixture, created.SessionId, "send-long", token)).Count, "a send is made once");
    }

    // How many prompts of a session the journal holds with a retry key, and how many pages back from its end the first is.
    private static async Task<(int Count, int Pages)> JournaledAsync(FleetNodeFixture fixture, string sessionId, string retryKey, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                CodeAlta.Agent.Runtime.AgentSessionHistoryCursor? cursor = null;
                var (count, pages, at) = (0, 0, 0);
                while (true)
                {
                    var read = await fixture.Host.WorkspaceReads.ReadHistoryTailPageAsync(sessionId, cursor, token);
                    pages++;
                    foreach (var entry in read.Entries)
                    {
                        if (entry.Event is CodeAlta.Agent.AgentContentCompletedEvent { Kind: CodeAlta.Agent.AgentContentKind.User } user
                            && CodeAlta.Orchestration.Runtime.PromptImageHistory.ReadClientRequestId(user.Details)?.EndsWith(":" + retryKey, StringComparison.Ordinal) == true)
                        {
                            count++;
                            at = pages;
                        }
                    }

                    if (read.Next is not { } next) return (count, at);
                    cursor = next;
                }
            }
            catch (CodeAlta.Agent.Runtime.AgentSessionHistoryException) when (attempt < 50)
            {
                // The journal was written meanwhile: read again from its end.
                await Task.Delay(100, token);
            }
        }
    }

    [TestMethod]
    public async Task AHeldSend_IsKeptUntilItsRunStarts_AndARestartAfterItStartedDoesNotSendItAgain()
    {
        var token = TestContext.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await FleetNodeFixture.StartAsync(token, null, async (_, held, cancellation) =>
        {
            held();
            await release.Task.WaitAsync(cancellation).ConfigureAwait(false);
            return FleetBudgetAdmission.Admitted;
        });
        await using var client = await FleetNodeClient.ConnectAsync(await fixture.PairViewerAsync(token), fixture.ViewerIdentity, token);
        var created = await client.CreateSessionAsync(new FleetCreateSessionParams(Title: "Report"), "create-crash", token);
        Assert.AreEqual(FleetBudgetCommandStatuses.Held, (await client.SendAsync(created.SessionId, "The work of the crash window.", retryKey: "send-crash", cancellationToken: token)).Status);
        var file = Path.Combine(fixture.Host.CatalogOptions.FleetRoot, "held-sends.json");

        // Admitted, the send reaches the runtime, which has not started its run yet: a process that ended here would lose it.
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Host.Commands.SendStarting = (_, cancellation) => { reached.TrySetResult(); return unblock.Task.WaitAsync(cancellation); };
        release.SetResult();
        await reached.Task.WithinAsync(Patience, token);
        var whileStarting = File.ReadAllText(file);
        StringAssert.Contains(whileStarting, "send-crash", "a held send is kept until its run starts");

        unblock.SetResult();
        fixture.Host.Commands.SendStarting = null;
        await WaitUntilAsync(() => fixture.Provider.Prompts.Any(static prompt => prompt.Contains("The work of the crash window.", StringComparison.Ordinal)), token);
        await WaitUntilAsync(() => !File.ReadAllText(file).Contains("send-crash", StringComparison.Ordinal), token);

        // A process that ended after the run started but before it forgot the send: its next start finds the prompt in the journal.
        File.WriteAllText(file, whileStarting);
        var admitted = 0;
        var restarted = new FleetNodeService(new FleetNodeServiceOptions
        {
            Host = fixture.Host, Identity = fixture.NodeIdentity, TrustedDevices = new CodeAlta.Fleet.Identity.TrustedDeviceStore(Path.Combine(fixture.Root, "restarted"),
                TimeProvider.System), Name = "test-node", Version = "1.0.0",
            AdmitBudget = (_, _, _) => { Interlocked.Increment(ref admitted); return Task.FromResult(FleetBudgetAdmission.Admitted); },
        });
        restarted.ResumeHeldSends();
        try
        {
            await WaitUntilAsync(() => !File.ReadAllText(file).Contains("send-crash", StringComparison.Ordinal), token);
            await Task.Delay(TimeSpan.FromMilliseconds(300), token);
            Assert.AreEqual(1, fixture.Provider.Prompts.Count(static prompt => prompt.Contains("The work of the crash window.", StringComparison.Ordinal)), "a send is made once");
            Assert.AreEqual(0, Volatile.Read(ref admitted), "a send already made is not admitted again");
        }
        finally
        {
            await restarted.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task TheSendsHeldWhenTheNodeStopped_WaitUntilItsBudgetsAndPoliciesAreWired()
    {
        var token = TestContext.CancellationToken;
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await FleetNodeFixture.StartAsync(token, null, async (_, held, cancellation) =>
        {
            held();
            await never.Task.WaitAsync(cancellation).ConfigureAwait(false);
            return FleetBudgetAdmission.Admitted;
        });
        await using var client = await FleetNodeClient.ConnectAsync(await fixture.PairViewerAsync(token), fixture.ViewerIdentity, token);
        var created = await client.CreateSessionAsync(new FleetCreateSessionParams(Title: "Report"), "create-wired", token);
        Assert.AreEqual(FleetBudgetCommandStatuses.Held, (await client.SendAsync(created.SessionId, "The work that waits for its budgets.", retryKey: "send-wired", cancellationToken: token)).Status);

        // The node starts again: its budgets and policies are set once its servers are started, after the service. Until then
        // what admits a run is not the budgets yet (here: admits all), and nothing held may be sent by it.
        var admitted = 0;
        var restarted = new FleetNodeService(new FleetNodeServiceOptions
        {
            Host = fixture.Host, Identity = fixture.NodeIdentity, TrustedDevices = new CodeAlta.Fleet.Identity.TrustedDeviceStore(Path.Combine(fixture.Root, "restarted"),
                TimeProvider.System), Name = "test-node", Version = "1.0.0",
            AdmitBudget = (_, _, _) => { Interlocked.Increment(ref admitted); return Task.FromResult(FleetBudgetAdmission.Admitted); },
        });
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), token);
            Assert.AreEqual(0, Volatile.Read(ref admitted), "a held send is not taken again before the budgets and policies are wired");
            Assert.IsFalse(fixture.Provider.Prompts.Any(static prompt => prompt.Contains("The work that waits for its budgets.", StringComparison.Ordinal)));
            CollectionAssert.Contains((await fixture.Host.ListSessionsWaitingForPersonAsync()).ToList(), created.SessionId, "its session still waits for a person");

            // Wired: the sends held are taken again, through the budgets.
            restarted.ResumeHeldSends();
            restarted.ResumeHeldSends();
            await WaitUntilAsync(() => fixture.Provider.Prompts.Any(static prompt => prompt.Contains("The work that waits for its budgets.", StringComparison.Ordinal)), token);
            Assert.AreEqual(1, Volatile.Read(ref admitted), "taken again once");
        }
        finally
        {
            await restarted.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task TheFirstPromptOfASessionInAnEnvironment_IsAdmittedToTheBudgetsToo()
    {
        var token = TestContext.CancellationToken;
        var admitted = new ConcurrentQueue<FleetNodeBudgetRun>();
        await using var fixture = await FleetNodeFixture.StartAsync(token, null, (run, _, _) =>
        {
            admitted.Enqueue(run);
            return Task.FromResult(new FleetBudgetAdmission("The budget 'Home' is reached: the run does not start.", []));
        }, null, false, (environment, _, _, _) => Task.FromResult(new CodeAlta.Orchestration.Runtime.EnvironmentAdmissionResult(null,
            new CodeAlta.Orchestration.Runtime.EnvironmentAdmission(environment, "env-1", 1, null))));
        await using var client = await FleetNodeClient.ConnectAsync(await fixture.PairViewerAsync(token), fixture.ViewerIdentity, token);
        var created = await client.CreateSessionAsync(new FleetCreateSessionParams(Title: "Deploy", Prompt: "Deploy the release.") { Environment = "production" }, "create-env", token);

        // Admitted to its environment, the session's first prompt still goes through the budgets: one that stops it is never sent.
        var deadline = DateTime.UtcNow + Patience;
        while (admitted.IsEmpty && DateTime.UtcNow < deadline) await Task.Delay(50, token);
        Assert.AreEqual(created.SessionId, admitted.SingleOrDefault()?.RunId, "the budgets admit the first run of a session in an environment");
        await Task.Delay(TimeSpan.FromMilliseconds(300), token);
        Assert.IsFalse(fixture.Provider.Prompts.Any(static prompt => prompt.Contains("Deploy the release.", StringComparison.Ordinal)), "a prompt a budget stops never reaches the model");
    }

    [TestMethod]
    public async Task AQueuedPrompt_IsAdmittedToTheBudgetsWhenItsTurnStarts_AndASteerIsPartOfTheRunningTurn()
    {
        var token = TestContext.CancellationToken;
        var admitted = new ConcurrentQueue<FleetNodeBudgetRun>();
        var refuse = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var hold = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var letQueued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await FleetNodeFixture.StartAsync(token, null, async (run, held, _) =>
        {
            admitted.Enqueue(run);
            if (refuse.ContainsKey(run.RunId)) return new FleetBudgetAdmission("The budget 'Home' is reached: the run does not start.", []);
            if (hold.ContainsKey(run.RunId))
            {
                held();
                await letQueued.Task.ConfigureAwait(false);
            }

            return FleetBudgetAdmission.Admitted;
        });
        await using var client = await FleetNodeClient.ConnectAsync(await fixture.PairViewerAsync(token), fixture.ViewerIdentity, token);
        var created = await client.CreateSessionAsync(new FleetCreateSessionParams(Title: "Report"), "create-1", token);

        // A turn that runs until the test lets it end.
        var running = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        fixture.Provider.Turns.Enqueue(ScriptedFleetProvider.WaitThenReply(running.Task, "First.", started));
        Assert.AreEqual("accepted", (await client.SendAsync(created.SessionId, "first", retryKey: "send-1", cancellationToken: token)).Status);
        await started.Task.WithinAsync(Patience, token);
        Assert.AreEqual(1, admitted.Count, "the send was admitted before its turn");

        // A steer into the running turn is part of it: no admission of its own.
        var state = await client.GetSessionStateAsync(created.SessionId, token);
        var steered = await client.SteerAsync(new FleetSteerParams(created.SessionId, "also this", state.RuntimeInstanceId, state.AttachmentGeneration!.Value, state.ActiveRunId!),
            "steer-1", token);
        Assert.AreEqual("accepted", steered.Status);
        Assert.AreEqual(1, admitted.Count, "a steer is not admitted again");

        // Two queued prompts: nothing is admitted while the turn runs; each is admitted when its turn would start.
        var refused = await client.QueueAsync(created.SessionId, "refused follow-up", "queue-1", token);
        var held = await client.QueueAsync(created.SessionId, "held follow-up", "queue-2", token);
        refuse[refused.QueueItemId!] = true;
        hold[held.QueueItemId!] = true;
        Assert.AreEqual(1, admitted.Count, "a prompt is admitted when its turn starts, not when it is queued");
        running.SetResult();

        async Task<string> Describe()
        {
            var history = await client.ReadHistoryAsync(new FleetHistoryParams(created.SessionId), token);
            return "admitted: " + string.Join(", ", admitted.Select(static run => run.RunId)) + " ;; prompts: " + string.Join(" | ", fixture.Provider.Prompts)
                + " ;; history: " + string.Join(" | ", history.Entries.Select(static entry => $"{entry.Type}/{entry.Kind}: {entry.Text}"));
        }

        await WaitUntilAsync(() => admitted.Any(run => run.RunId == held.QueueItemId), token, Describe);
        var runs = admitted.ToArray();
        Assert.AreEqual((refused.QueueItemId, held.QueueItemId), (runs[1].RunId, runs[2].RunId), "the queue is admitted in order, a refused prompt first");
        Assert.AreEqual("Report", runs[2].Title, "a queued run is named by its session");
        await Task.Delay(TimeSpan.FromMilliseconds(300), token);
        Assert.IsFalse(fixture.Provider.Prompts.Any(static prompt => prompt.Contains("refused follow-up", StringComparison.Ordinal)), "a refused prompt never reaches the model");
        Assert.IsFalse(fixture.Provider.Prompts.Any(static prompt => prompt.Contains("held follow-up", StringComparison.Ordinal)), "a held prompt waits");

        letQueued.SetResult();
        await WaitUntilAsync(() => fixture.Provider.Prompts.Any(static prompt => prompt.Contains("held follow-up", StringComparison.Ordinal)), token, Describe);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, CancellationToken token)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("It did not get there in time.");
            await Task.Delay(50, token);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken token, Func<Task<string>>? describe = null)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("It did not get there in time. " + (describe is null ? string.Empty : await describe()));
            await Task.Delay(50, token);
        }
    }
}
