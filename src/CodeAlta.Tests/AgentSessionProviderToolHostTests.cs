using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Tests;

/// <summary>
/// A provider that runs tools itself (an agent CLI) gives the session the definition that runs each of its
/// tool calls, and compacts the context it keeps.
/// </summary>
[TestClass]
public sealed class AgentSessionProviderToolHostTests
{
    [TestMethod]
    public async Task AProviderThatRunsItsOwnTools_KeepsTheToolsOfCodeAlta_WhenAToolTakesOverTheOthers()
    {
        using var directory = TestTempDirectory.Create();
        var provider = new ToolHostProvider { Responses = [new AgentMessagePart.Text("done")] };
        AgentToolDefinition Tool(string name, bool takesOver = false) => new(
            new AgentToolSpec(name, "A tool of the session.", JsonSerializer.SerializeToElement(new { type = "object" }))
            {
                Exposure = takesOver ? AgentToolExposure.Model : AgentToolExposure.Direct,
                ScriptsTakeOver = takesOver,
            },
            static (_, _) => Task.FromResult(new AgentToolResult(true, [])));
        await using var session = await provider.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            Tools = [Tool("alta"), Tool("exec", takesOver: true)],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("go"), EnableUserInputTool = false });

        // Code Mode's `only` is `on` for an agent CLI: it keeps its own shell and sub-agents whatever it is offered, and
        // without `alta` it delegated through them (the evaluation's Claude Code runs).
        var offered = provider.LastRequest!.Tools.Select(static tool => tool.Spec.Name).ToArray();
        CollectionAssert.Contains(offered, "alta");
        CollectionAssert.Contains(offered, "exec");
    }

    [TestMethod]
    public async Task ToolCallOfTheProvider_IsRunByTheDefinitionTheProviderResolves()
    {
        using var directory = TestTempDirectory.Create();
        var file = Path.Combine(directory.Path, "note.txt");
        await File.WriteAllTextAsync(file, "before\n");
        var provider = new ToolHostProvider
        {
            Responses =
            [
                Call("call-1", "Edit", new { file_path = file }),
                Call("call-2", "host_tool", new { }),
                new AgentMessagePart.Text("done"),
            ],
            // The provider "runs" its own tool: here it edits the file as the CLI would.
            OnProviderTool = async call =>
            {
                await File.WriteAllTextAsync(file, "after\n");
                return new AgentToolResult(true, [new AgentToolResultItem.Text($"ran {call.Name}")]);
            },
        };
        var hostToolCalls = 0;
        var events = new List<AgentEvent>();
        await using var session = await provider.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec("host_tool", "A tool of the session.", JsonSerializer.SerializeToElement(new { type = "object" })),
                    (_, _) =>
                    {
                        hostToolCalls++;
                        return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("host ran")]));
                    }),
            ],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        session.Subscribe(events.Add);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("go"), EnableUserInputTool = false });

        // The run gave its handlers before the first turn.
        Assert.IsNotNull(provider.Run);
        Assert.AreEqual(session.SessionId, provider.Run.SessionId);
        Assert.IsNull(provider.Run.OnUserInputRequest, "A run that does not ask questions gives no way to ask.");

        // A tool the session does not know is run by what the provider resolved, and its file change is shown.
        var edit = events.OfType<AgentActivityEvent>().Single(static e => e.ActivityId == "call-1" && e.Phase == AgentActivityPhase.Completed);
        Assert.AreEqual("Edit", edit.Name);
        StringAssert.Contains(edit.Details!.Value.GetProperty("diff").GetString(), "+after");
        Assert.AreEqual(Path.GetFullPath(file), edit.Details.Value.GetProperty("modifiedFiles")[0].GetString());
        Assert.AreEqual("ran Edit", events.OfType<AgentContentCompletedEvent>().First(static e => e.Kind == AgentContentKind.ToolOutput).Content);

        // A tool of the session stays the session's when the provider resolves nothing for it.
        Assert.AreEqual(1, hostToolCalls);
        CollectionAssert.AreEqual(new[] { "call-1", "call-2" }, provider.Resolved.Select(static call => call.CallId).ToArray());
        Assert.IsTrue(provider.Resolved[1].HadRegisteredTool);
        Assert.IsFalse(provider.Resolved[0].HadRegisteredTool);
    }

    [TestMethod]
    public async Task ToolCallsTheProviderRunsAtTheSameTime_AreEachShownFromWhenTheyStart()
    {
        using var directory = TestTempDirectory.Create();
        var results = new[] { "call-1", "call-2", "call-3" }.ToDictionary(
            static id => id,
            static _ => new TaskCompletionSource<AgentToolResult>(TaskCreationOptions.RunContinuationsAsynchronously));
        var secondStarts = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new ToolHostProvider
        {
            // One message of the model makes three calls: the provider runs the first two at the same time.
            Messages =
            [
                [Call("call-1", "Agent", new { }), Call("call-2", "Agent", new { }), Call("call-3", "Bash", new { })],
                [new AgentMessagePart.Text("done")],
            ],
            OnProviderToolWithToken = (call, cancellationToken) => results[call.CallId].Task.WaitAsync(cancellationToken),
            // The first call runs at once, the second when the provider says so, and the provider never says
            // when the third starts.
            Started = call => call.CallId switch
            {
                "call-1" => Task.CompletedTask,
                "call-2" => secondStarts.Task,
                _ => new TaskCompletionSource().Task,
            },
        };
        var events = new EventLog();
        await using var session = await provider.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        session.Subscribe(events.Add);

        var run = session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("go"), EnableUserInputTool = false });

        await events.WaitForAsync("call-1", AgentActivityPhase.Started);
        Assert.IsFalse(events.Has("call-2", AgentActivityPhase.Started), "A call the provider has not started is not shown as running.");

        // The second call starts while the first still runs, and ends before it.
        secondStarts.SetResult();
        await events.WaitForAsync("call-2", AgentActivityPhase.Started);
        Assert.IsFalse(events.Has("call-1", AgentActivityPhase.Completed));
        results["call-2"].SetResult(new AgentToolResult(true, [new AgentToolResultItem.Text("two")]));
        await events.WaitForAsync("call-2", AgentActivityPhase.Completed);
        Assert.IsFalse(events.Has("call-1", AgentActivityPhase.Completed));

        // A call whose start the provider does not tell starts when the calls before it ended, as it always did.
        Assert.IsFalse(events.Has("call-3", AgentActivityPhase.Started));
        results["call-1"].SetResult(new AgentToolResult(true, [new AgentToolResultItem.Text("one")]));
        await events.WaitForAsync("call-3", AgentActivityPhase.Started);
        results["call-3"].SetResult(new AgentToolResult(true, [new AgentToolResultItem.Text("three")]));
        await run.WithinAsync(TestTime.Seconds(20));

        // The model is called again once every call of the message has its result, each recorded with its call.
        Assert.AreEqual(2, provider.Turns);
        var outputs = events.Snapshot().OfType<AgentContentCompletedEvent>().Where(static e => e.Kind == AgentContentKind.ToolOutput)
            .ToDictionary(static e => e.ParentActivityId!, static e => e.Content);
        Assert.AreEqual("one", outputs["call-1"]);
        Assert.AreEqual("two", outputs["call-2"]);
        Assert.AreEqual("three", outputs["call-3"]);
        var toolResults = provider.LastRequest!.Conversation
            .SelectMany(static message => message.Parts).OfType<AgentMessagePart.ToolResult>().Select(static result => result.CallId).ToArray();
        CollectionAssert.AreEquivalent(new[] { "call-1", "call-2", "call-3" }, toolResults);
    }

    [TestMethod]
    public async Task AbortWhileToolCallsRunAtTheSameTime_EndsThemAllWithTheRun()
    {
        using var directory = TestTempDirectory.Create();
        var cancelled = 0;
        var provider = new ToolHostProvider
        {
            Messages = [[Call("call-1", "Agent", new { }), Call("call-2", "Agent", new { })]],
            Started = static _ => Task.CompletedTask,
        };
        provider.OnProviderToolWithToken = async (_, cancellationToken) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref cancelled);
                throw;
            }

            return new AgentToolResult(true, []);
        };
        var events = new EventLog();
        await using var session = await provider.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        session.Subscribe(events.Add);

        var run = session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("go"), EnableUserInputTool = false });
        await events.WaitForAsync("call-1", AgentActivityPhase.Started);
        await events.WaitForAsync("call-2", AgentActivityPhase.Started);

        await session.AbortAsync().WithinAsync(TestTime.Seconds(20));

        await Assert.ThrowsAsync<OperationCanceledException>(() => run.WithinAsync(TestTime.Seconds(20)));
        Assert.AreEqual(2, Volatile.Read(ref cancelled), "No call is left running when the run ends.");
    }

    // A model that calls a tool it was not given (DeepSeek called `replace_file_or_dir`, a mix of two tool names) is told
    // so in the result of that call, with the tools it has, and goes on: the run does not fail.
    [TestMethod]
    public async Task UnknownToolCall_GivesTheModelAnError_AndTheRunGoesOn()
    {
        using var directory = TestTempDirectory.Create();
        var provider = new ToolHostProvider { Responses = [Call("call-1", "nobody_runs_this", new { }), new AgentMessagePart.Text("done")] };
        await using var session = await provider.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec("read_file", "Reads a file.", JsonSerializer.SerializeToElement(new { type = "object" })),
                    static (_, _) => Task.FromResult(new AgentToolResult(true, []))),
            ],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("go") });

        Assert.AreEqual(2, provider.Turns, "The model is asked again with the result of its call.");
        var result = provider.LastRequest!.Conversation
            .SelectMany(static message => message.Parts).OfType<AgentMessagePart.ToolResult>().Single(static part => part.CallId == "call-1").Result;
        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Error, "nobody_runs_this");
        StringAssert.Contains(result.Error, "read_file");
    }

    [TestMethod]
    public async Task ManualCompaction_IsDoneByAProviderThatKeepsTheContext()
    {
        using var directory = TestTempDirectory.Create();
        var provider = new ToolHostProvider
        {
            Responses = [new AgentMessagePart.Text("hello")],
            Compaction = new AgentCompactionOutcome(true, "The provider compacted its context.", PreCompactionTokens: 900, PostCompactionTokens: 100),
        };
        var events = new List<AgentEvent>();
        await using var session = await provider.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("go") });
        session.Subscribe(events.Add);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync();

        Assert.AreSame(provider.Compaction, outcome);
        Assert.AreEqual(1, provider.CompactionRequests, "No summary is asked of the model: the provider compacts.");
        Assert.AreEqual(1, provider.Turns);
        var updates = events.OfType<AgentSessionUpdateEvent>().ToArray();
        CollectionAssert.AreEqual(
            new[] { AgentSessionUpdateKind.CompactionStarted, AgentSessionUpdateKind.CompactionCompleted },
            updates.Select(static update => update.Kind).ToArray());
        Assert.AreEqual("The provider compacted its context.", updates[1].Message);
        Assert.AreEqual(100, updates[1].Usage!.Window!.CurrentTokens);

        // The journal keeps every message: the conversation of the session is not rewritten.
        var history = await session.GetHistoryAsync();
        Assert.IsTrue(history.OfType<AgentContentCompletedEvent>().Any(static e => e.Kind == AgentContentKind.Assistant && e.Content == "hello"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CompactionWithoutAMeasurement_DropsThePreCompactionEstimate(bool manual)
    {
        using var directory = TestTempDirectory.Create();
        var provider = new ToolHostProvider
        {
            Responses = [new AgentMessagePart.Text("ok")],
            Compaction = new AgentCompactionOutcome(true, "Compacted"),
            CompactOnSecondTurn = !manual,
            Usage = request => request.Conversation.Count == 1
                ? new AgentSessionUsage(Window: new AgentWindowUsageSnapshot(48_000, 1_000_000, 2, "Active context window"),
                    Scope: AgentUsageScope.CurrentWindow, Source: AgentUsageSource.ProviderUsage)
                : null,
        };
        await using var session = await provider.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        var events = new List<AgentEvent>();
        session.Subscribe(events.Add);
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("first") });
        Assert.AreEqual(48_000L, events.OfType<AgentSessionUpdateEvent>().Last(e => e.Usage?.Window is not null).Usage!.CurrentTokens);
        if (manual) await session.CompactAsync();
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("second") });
        var window = events.OfType<AgentSessionUpdateEvent>().Last(e => e.Usage?.Window is not null).Usage!.Window!;
        Assert.AreEqual("Estimated active context", window.Label);
        Assert.IsLessThan(48_000L, window.CurrentTokens!.Value);
        Assert.AreEqual(1_000_000L, window.TokenLimit);
    }

    [TestMethod]
    public async Task FailedProviderCompaction_IsReportedWithoutFailingTheSession()
    {
        using var directory = TestTempDirectory.Create();
        var provider = new ToolHostProvider { Responses = [new AgentMessagePart.Text("hello")], CompactionFailure = new InvalidOperationException("The CLI is gone.") };
        var events = new List<AgentEvent>();
        await using var session = await provider.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        session.Subscribe(events.Add);

        var outcome = await ((IAgentCompactionOutcomeProvider)session).CompactWithOutcomeAsync();

        Assert.IsNotNull(outcome);
        Assert.IsFalse(outcome.Success);
        Assert.AreEqual("The CLI is gone.", outcome.Message);
        Assert.AreEqual(AgentSessionUpdateKind.Warning, events.OfType<AgentSessionUpdateEvent>().Last().Kind);
    }

    [TestMethod]
    public async Task ContextUsage_StaysTheProvidersAfterATurnWithAnImage()
    {
        // A 1x1 PNG, as a tool that takes a picture returns one.
        const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";
        using var directory = TestTempDirectory.Create();
        var provider = new ToolHostProvider
        {
            Responses = [Call("call-1", "take_picture", new { }), new AgentMessagePart.Text("done")],
            OnProviderTool = static _ => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Image(Png, "image/png")])),
            // What the provider counted holds its own prompt and tools, which the session knows nothing of.
            Usage = static request => new AgentSessionUsage(
                Window: new AgentWindowUsageSnapshot(CurrentTokens: 39_000, TokenLimit: 1_000_000, MessageCount: request.Conversation.Count, Label: "Active context window"),
                Scope: AgentUsageScope.CurrentWindow,
                Source: AgentUsageSource.ProviderUsage,
                UpdatedAt: DateTimeOffset.UtcNow),
        };
        var events = new List<AgentEvent>();
        await using var session = await provider.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        session.Subscribe(events.Add);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("go"), EnableUserInputTool = false });

        // The image leaves the conversation the session would send again once the run ended. A provider that
        // keeps the context still has it: its count is not replaced by an estimate of what the session holds.
        var usage = events.OfType<AgentSessionUpdateEvent>().Last(static update => update.Usage?.Window is not null).Usage!;
        Assert.IsTrue(usage.CurrentTokens >= 39_000, $"Expected the count of the provider, got {usage.CurrentTokens}.");
        Assert.AreEqual(1_000_000L, usage.TokenLimit);
    }

    [TestMethod]
    public async Task ContextUsage_GoesDownWhenTheProviderTrimsTheContextItKeeps()
    {
        using var directory = TestTempDirectory.Create();
        var counts = new Queue<long>([57_000, 44_000]);
        var provider = new ToolHostProvider
        {
            Responses = [new AgentMessagePart.Text("one"), new AgentMessagePart.Text("two")],
            // A CLI clears old tool results and compacts by itself: its second request reads less than its first.
            Usage = request => new AgentSessionUsage(
                Window: new AgentWindowUsageSnapshot(CurrentTokens: counts.Dequeue(), TokenLimit: 200_000, MessageCount: request.Conversation.Count, Label: "Active context window"),
                Scope: AgentUsageScope.CurrentWindow,
                Source: AgentUsageSource.ProviderUsage,
                UpdatedAt: DateTimeOffset.UtcNow),
        };
        var events = new List<AgentEvent>();
        await using var session = await provider.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        session.Subscribe(events.Add);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("first"), EnableUserInputTool = false });
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("second"), EnableUserInputTool = false });

        // A smaller count is not the count of a part of the context, as it is for a provider that is sent the
        // conversation again: it is what the provider holds now.
        var usage = events.OfType<AgentSessionUpdateEvent>().Last(static update => update.Usage?.Window is not null).Usage!;
        Assert.IsTrue(usage.CurrentTokens is >= 44_000 and < 50_000, $"Expected the count of the provider, got {usage.CurrentTokens}.");
    }

    [TestMethod]
    public async Task ToolCallUpdatedWhileRunning_UpdatesActivityConversationReplayAndLoadedSkills()
    {
        using var directory = TestTempDirectory.Create();
        var stateRoot = Path.Combine(directory.Path, ".sessions");
        var realArguments = JsonSerializer.SerializeToElement(new { args = new[] { "skill", "activate", "demo-skill" } });
        AgentMessagePart.ToolCall? updatedCall = null;
        Action<AgentMessagePart.ToolCall>? subscriber = null;
        var skillTranscript =
            """{"type":"alta.result","version":1,"exitCode":0}""" + "\n" +
            """{"type":"alta.skill.activated","name":"demo-skill","payload":"<skill_content name=\"demo-skill\">Use demo skill</skill_content>"}""";

        var provider = new ToolHostProvider
        {
            Responses =
            [
                Call("call-1", "alta", new { }),
                new AgentMessagePart.Text("done"),
            ],
            GetCurrent = (_, call) => updatedCall is not null && call.CallId == "call-1" ? updatedCall : null,
            SubscribeUpdates = (_, call, onUpdated) =>
            {
                if (call.CallId != "call-1") return null;
                subscriber = onUpdated;
                return new ActionDisposable(() => subscriber = null);
            },
        };
        var events = new List<AgentEvent>();
        string sessionId;
        await using (var runtime = new AgentRuntime(provider.Descriptor.ProviderId, "Fixture", new AgentRuntimeOptions
        {
            StateRootPath = stateRoot,
            Providers = [provider.CreateProviderRegistration()],
        }))
        {
            await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
            {
                ProviderKey = "tool-host-fixture",
                WorkingDirectory = directory.Path,
                Tools =
                [
                    new AgentToolDefinition(
                        new AgentToolSpec("alta", "CodeAlta gateway.", JsonSerializer.SerializeToElement(new { type = "object" })),
                        (_, _) =>
                        {
                            updatedCall = new AgentMessagePart.ToolCall("call-1", "alta", realArguments);
                            subscriber?.Invoke(updatedCall);
                            return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text(skillTranscript)]));
                        }),
                ],
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });
            sessionId = session.SessionId;
            session.Subscribe(events.Add);
            await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("activate"), EnableUserInputTool = false });

            // The live progressed and completed activity events carry the real arguments while keeping ActivityKind
            // consistent with Requested (ToolCall) so live projections never orphan a non-terminal row.
            var progressed = events.OfType<AgentActivityEvent>().Single(static e => e.ActivityId == "call-1" && e.Phase == AgentActivityPhase.Progressed);
            Assert.AreEqual(AgentActivityKind.ToolCall, progressed.Kind);
            Assert.AreEqual(realArguments.GetRawText(), progressed.Details!.Value.GetProperty("arguments").GetRawText());

            var completed = events.OfType<AgentActivityEvent>().Single(static e => e.ActivityId == "call-1" && e.Phase == AgentActivityPhase.Completed);
            Assert.AreEqual(AgentActivityKind.ToolCall, completed.Kind);
            Assert.AreEqual(realArguments.GetRawText(), completed.Details!.Value.GetProperty("arguments").GetRawText());

            var output = events.OfType<AgentContentCompletedEvent>().Single(static e => e.Kind == AgentContentKind.ToolOutput && e.ParentActivityId == "call-1");
            Assert.AreEqual(realArguments.GetRawText(), output.Details!.Value.GetProperty("arguments").GetRawText());

            // The next turn's conversation already holds the refined arguments instead of {}.
            var replayedCall = provider.LastRequest!.Conversation
                .SelectMany(static message => message.Parts)
                .OfType<AgentMessagePart.ToolCall>()
                .Single(static part => part.CallId == "call-1");
            Assert.AreEqual(realArguments.GetRawText(), replayedCall.Arguments.GetRawText());

            // LoadedSkills recorded the activated skill even though the initial tool call had {}.
            var state = await runtime.SessionStore.GetStateAsync(provider.RuntimeDescriptor.ProtocolFamily, "tool-host-fixture", sessionId);
            Assert.IsNotNull(state);
            Assert.IsTrue(state.LoadedSkills.Any(static skill => skill.Name == "demo-skill"), "LoadedSkills must include skills activated after arguments arrive.");
        }

        // Reloading the session from disk replays local.toolCallUpdate into the conversation.
        var reloadProvider = new ToolHostProvider { Responses = [new AgentMessagePart.Text("next")] };
        await using var reloadRuntime = new AgentRuntime(reloadProvider.Descriptor.ProviderId, "Fixture", new AgentRuntimeOptions
        {
            StateRootPath = stateRoot,
            Providers = [reloadProvider.CreateProviderRegistration()],
        });
        await using var reloaded = await reloadRuntime.ResumeSessionAsync(sessionId, new AgentSessionResumeOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        await reloaded.SendAsync(new AgentSendOptions { Input = AgentInput.Text("follow up"), EnableUserInputTool = false });

        var reloadedCall = reloadProvider.LastRequest!.Conversation
            .SelectMany(static message => message.Parts)
            .OfType<AgentMessagePart.ToolCall>()
            .Single(static part => part.CallId == "call-1");
        Assert.AreEqual(realArguments.GetRawText(), reloadedCall.Arguments.GetRawText());
    }

    [TestMethod]
    public async Task UnmatchedProviderMcpToolCall_RunsWithActiveRunTools_EmitsOwnerActivity_AndCancelsOnAbort()
    {
        using var directory = TestTempDirectory.Create();
        var sawNestedTools = false;
        var sawRunTools = false;
        AgentToolResult? duringRun = null;
        var helperTool = new AgentToolDefinition(
            new AgentToolSpec("helper_tool", "Helper tool.", JsonSerializer.SerializeToElement(new { type = "object" })),
            static (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("helper ok")])));
        var execTool = new AgentToolDefinition(
            new AgentToolSpec("exec", "Runs scripts.", JsonSerializer.SerializeToElement(new { type = "object" })),
            async (invocation, ct) =>
            {
                sawNestedTools = invocation.Tools is not null;
                sawRunTools = invocation.RunTools is not null;
                var nested = await invocation.Tools!.InvokeAsync(
                    new AgentNestedToolCall("helper_tool", JsonSerializer.SerializeToElement(new { })),
                    ct);
                return new AgentToolResult(nested.Success, nested.Items);
            });

        ToolHostProvider? provider = null;
        provider = new ToolHostProvider
        {
            Responses =
            [
                Call("ext-1", "agent_tool", new { }),
                new AgentMessagePart.Text("done"),
            ],
            OnProviderTool = async _ =>
            {
                duringRun = await provider!.Run!.RunUnmatchedToolAsync!(
                    execTool,
                    JsonSerializer.SerializeToElement(new { code = "return 1;" }),
                    CancellationToken.None);
                return new AgentToolResult(true, [new AgentToolResultItem.Text("ext done")]);
            },
        };

        var events = new List<AgentEvent>();
        await using var session = await provider.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            Tools = [execTool, helperTool],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        session.Subscribe(events.Add);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("run"), EnableUserInputTool = false });

        Assert.IsNotNull(duringRun);
        Assert.IsTrue(duringRun.Success);
        Assert.IsTrue(sawNestedTools, "Unmatched MCP call during an active run must receive the session's NestedToolInvoker.");
        Assert.IsTrue(sawRunTools, "Unmatched MCP call during an active run must receive RunTools.");

        // Synthetic parent activity owns the nested helper call without inventing a conversation message.
        var nestedActivity = events.OfType<AgentActivityEvent>().First(static e => e.Name == "helper_tool");
        Assert.IsNotNull(nestedActivity.ParentActivityId);
        Assert.IsTrue(events.OfType<AgentActivityEvent>().Any(e => e.ActivityId == nestedActivity.ParentActivityId && e.Phase == AgentActivityPhase.Started));
        Assert.IsTrue(events.OfType<AgentActivityEvent>().Any(e => e.ActivityId == nestedActivity.ParentActivityId && e.Phase == AgentActivityPhase.Completed));
        Assert.IsFalse(provider.LastRequest!.Conversation.SelectMany(static m => m.Parts).OfType<AgentMessagePart.ToolCall>().Any(c => c.CallId == nestedActivity.ParentActivityId));

        // After the run ends, out-of-turn calls receive null so detached handling (and exec's guard) applies.
        var afterRun = await provider.Run!.RunUnmatchedToolAsync!(
            execTool,
            JsonSerializer.SerializeToElement(new { code = "return 2;" }),
            CancellationToken.None);
        Assert.IsNull(afterRun);

        // Aborting an active run cancels a blocked unmatched fallback handler even when the MCP token is not cancelled.
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingTool = new AgentToolDefinition(
            new AgentToolSpec("exec", "Blocks.", JsonSerializer.SerializeToElement(new { type = "object" })),
            async (_, ct) =>
            {
                handlerStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    handlerCancelled.TrySetResult();
                    throw;
                }

                return new AgentToolResult(true, []);
            });
        ToolHostProvider? abortProvider = null;
        Task<AgentToolResult?>? fallbackTask = null;
        abortProvider = new ToolHostProvider
        {
            Responses = [Call("ext-abort", "agent_tool", new { })],
            OnProviderToolWithToken = async (_, ct) =>
            {
                fallbackTask = abortProvider!.Run!.RunUnmatchedToolAsync!(
                    blockingTool,
                    JsonSerializer.SerializeToElement(new { code = "wait" }),
                    CancellationToken.None);
                await Task.Delay(Timeout.Infinite, ct);
                return new AgentToolResult(true, []);
            },
        };
        await using var abortSession = await abortProvider.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            Tools = [blockingTool],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        var runTask = abortSession.SendAsync(new AgentSendOptions { Input = AgentInput.Text("abort me"), EnableUserInputTool = false });
        await handlerStarted.Task.WithinAsync(TestTime.Seconds(10));
        await abortSession.AbortAsync().WithinAsync(TestTime.Seconds(10));
        await Assert.ThrowsAsync<OperationCanceledException>(() => runTask.WithinAsync(TestTime.Seconds(10)));
        await handlerCancelled.Task.WithinAsync(TestTime.Seconds(10));
        var fallbackResult = await fallbackTask!.WithinAsync(TestTime.Seconds(10));
        Assert.IsNotNull(fallbackResult);
        Assert.IsFalse(fallbackResult.Success);
    }

    [TestMethod]
    public async Task ToolCallUpdatedWithSecret_MasksLiveConversationAndJournal()
    {
        using var directory = TestTempDirectory.Create();
        const string secret = "super-secret-token-987654";
        var masker = new AgentSecretMasker(() => [secret]);
        var realArguments = JsonSerializer.SerializeToElement(new { args = new[] { "note", secret } });
        AgentMessagePart.ToolCall? updatedCall = null;
        Action<AgentMessagePart.ToolCall>? subscriber = null;

        var provider = new ToolHostProvider
        {
            Responses =
            [
                Call("call-secret", "alta", new { }),
                new AgentMessagePart.Text("done"),
            ],
            GetCurrent = (_, call) => updatedCall is not null && call.CallId == "call-secret" ? updatedCall : null,
            SubscribeUpdates = (_, call, onUpdated) =>
            {
                if (call.CallId != "call-secret") return null;
                subscriber = onUpdated;
                return new ActionDisposable(() => subscriber = null);
            },
        };

        var events = new List<AgentEvent>();
        await using var runtime = new AgentRuntime(provider.Descriptor.ProviderId, "Fixture", new AgentRuntimeOptions
        {
            StateRootPath = Path.Combine(directory.Path, ".sessions"),
            SecretMasker = masker,
            Providers = [provider.CreateProviderRegistration()],
        });
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            Tools =
            [
                new AgentToolDefinition(
                    new AgentToolSpec("alta", "CodeAlta gateway.", JsonSerializer.SerializeToElement(new { type = "object" })),
                    (_, _) =>
                    {
                        updatedCall = new AgentMessagePart.ToolCall("call-secret", "alta", realArguments);
                        subscriber?.Invoke(updatedCall);
                        return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("ok")]));
                    }),
            ],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        session.Subscribe(events.Add);

        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("run"), EnableUserInputTool = false });

        var nextTurnCall = provider.LastRequest!.Conversation
            .SelectMany(static m => m.Parts)
            .OfType<AgentMessagePart.ToolCall>()
            .Single(static c => c.CallId == "call-secret");
        Assert.IsFalse(nextTurnCall.Arguments.GetRawText().Contains(secret, StringComparison.Ordinal), "Live conversation must mask secrets in late tool arguments.");
        StringAssert.Contains(nextTurnCall.Arguments.GetRawText(), AgentSecretMasker.Mask);

        var rawUpdate = events.OfType<AgentRawEvent>().Single(static e => e.BackendEventType == "local.toolCallUpdate");
        Assert.IsFalse(rawUpdate.Raw.GetRawText().Contains(secret, StringComparison.Ordinal), "Journal update event must mask secrets.");
    }

    [TestMethod]
    public async Task ToolCallUpdatedThenAborted_ReplaysRefinedArgumentsOnResume()
    {
        using var directory = TestTempDirectory.Create();
        var stateRoot = Path.Combine(directory.Path, ".sessions");
        var realArguments = JsonSerializer.SerializeToElement(new { args = new[] { "session", "list" } });
        AgentMessagePart.ToolCall? updatedCall = null;
        Action<AgentMessagePart.ToolCall>? subscriber = null;
        var progressedSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var provider = new ToolHostProvider
        {
            Responses = [Call("call-abort", "alta", new { })],
            GetCurrent = (_, call) => updatedCall is not null && call.CallId == "call-abort" ? updatedCall : null,
            SubscribeUpdates = (_, call, onUpdated) =>
            {
                if (call.CallId != "call-abort") return null;
                subscriber = onUpdated;
                return new ActionDisposable(() => subscriber = null);
            },
        };

        string sessionId;
        await using (var runtime = new AgentRuntime(provider.Descriptor.ProviderId, "Fixture", new AgentRuntimeOptions
        {
            StateRootPath = stateRoot,
            Providers = [provider.CreateProviderRegistration()],
        }))
        {
            await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
            {
                ProviderKey = "tool-host-fixture",
                WorkingDirectory = directory.Path,
                Tools =
                [
                    new AgentToolDefinition(
                        new AgentToolSpec("alta", "CodeAlta gateway.", JsonSerializer.SerializeToElement(new { type = "object" })),
                        async (_, ct) =>
                        {
                            updatedCall = new AgentMessagePart.ToolCall("call-abort", "alta", realArguments);
                            subscriber?.Invoke(updatedCall);
                            await Task.Delay(Timeout.Infinite, ct);
                            return new AgentToolResult(true, []);
                        }),
                ],
                OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            });
            sessionId = session.SessionId;
            session.Subscribe(evt =>
            {
                if (evt is AgentActivityEvent { ActivityId: "call-abort", Phase: AgentActivityPhase.Progressed })
                {
                    progressedSeen.TrySetResult();
                }
            });

            var run = session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("start"), EnableUserInputTool = false });
            await progressedSeen.Task.WithinAsync(TestTime.Seconds(10));
            await session.AbortAsync().WithinAsync(TestTime.Seconds(10));
            await Assert.ThrowsAsync<OperationCanceledException>(() => run.WithinAsync(TestTime.Seconds(10)));
        }

        var reloadProvider = new ToolHostProvider { Responses = [new AgentMessagePart.Text("resumed")] };
        await using var reloadRuntime = new AgentRuntime(reloadProvider.Descriptor.ProviderId, "Fixture", new AgentRuntimeOptions
        {
            StateRootPath = stateRoot,
            Providers = [reloadProvider.CreateProviderRegistration()],
        });
        await using var reloaded = await reloadRuntime.ResumeSessionAsync(sessionId, new AgentSessionResumeOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        await reloaded.SendAsync(new AgentSendOptions { Input = AgentInput.Text("continue"), EnableUserInputTool = false });

        var replayedCall = reloadProvider.LastRequest!.Conversation
            .SelectMany(static m => m.Parts)
            .OfType<AgentMessagePart.ToolCall>()
            .Single(static c => c.CallId == "call-abort");
        Assert.AreEqual(realArguments.GetRawText(), replayedCall.Arguments.GetRawText(), "Interrupted call must still replay its persisted refined arguments.");
    }

    [TestMethod]
    public async Task UnmatchedFallback_AbortedBeforeDispatch_DoesNotRunDetached_AndInternalTimeoutEmitsFailedActivity()
    {
        using var directory = TestTempDirectory.Create();

        // 1. If a run is aborted before fallback dispatch, RunUnmatchedToolAsync returns an interrupted failure
        //    (never null, which would let HarnessToolCallBridge fall through and execute the handler detached).
        var detachedRuns = 0;
        var safeTool = new AgentToolDefinition(
            new AgentToolSpec("alta", "Gateway.", JsonSerializer.SerializeToElement(new { type = "object" })),
            (_, _) =>
            {
                detachedRuns++;
                return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("must not run")]));
            });
        var toolStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abortProvider = new ToolHostProvider
        {
            Responses = [Call("ext-wait", "agent_tool", new { })],
            OnProviderToolWithToken = async (_, ct) =>
            {
                toolStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return new AgentToolResult(true, []);
            },
        };
        await using (var abortSession = await abortProvider.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            Tools = [safeTool],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }))
        {
            var run = abortSession.SendAsync(new AgentSendOptions { Input = AgentInput.Text("go"), EnableUserInputTool = false });
            await toolStarted.Task.WithinAsync(TestTime.Seconds(10));
            await abortSession.AbortAsync().WithinAsync(TestTime.Seconds(10));
            await Assert.ThrowsAsync<OperationCanceledException>(() => run.WithinAsync(TestTime.Seconds(10)));

            var bridge = new CodeAlta.Agent.Harness.HarnessToolCallBridge();
            var result = await bridge.CallFromMcpAsync(
                new CodeAlta.Agent.Harness.HarnessMcpToolCall("alta", JsonSerializer.SerializeToElement(new { args = new[] { "status" } }), null),
                name => name == "alta" ? safeTool : null,
                abortProvider.Descriptor.ProviderId,
                abortSession.SessionId,
                abortProvider.Run!.RunUnmatchedToolAsync,
                CancellationToken.None);
            Assert.IsFalse(result.Success);
            Assert.AreEqual(0, detachedRuns, "Aborted run must not fall through to detached tool execution.");
        }

        // 2. An unmatched tool whose internal timeout throws OperationCanceledException while neither token is cancelled
        //    must still emit a terminal Failed activity and ToolOutput rather than leaving its synthetic activity open.
        var timingOutTool = new AgentToolDefinition(
            new AgentToolSpec("exec", "Times out.", JsonSerializer.SerializeToElement(new { type = "object" })),
            static (_, _) => Task.FromException<AgentToolResult>(new OperationCanceledException("internal timeout")));
        ToolHostProvider? timeoutProvider = null;
        AgentToolResult? timeoutResult = null;
        timeoutProvider = new ToolHostProvider
        {
            Responses = [Call("ext-timeout", "agent_tool", new { }), new AgentMessagePart.Text("done")],
            OnProviderTool = async _ =>
            {
                timeoutResult = await timeoutProvider!.Run!.RunUnmatchedToolAsync!(
                    timingOutTool,
                    JsonSerializer.SerializeToElement(new { code = "timeout" }),
                    CancellationToken.None);
                return new AgentToolResult(true, [new AgentToolResultItem.Text("ext ok")]);
            },
        };
        var events = new List<AgentEvent>();
        await using (var timeoutSession = await timeoutProvider.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = "tool-host-fixture",
            WorkingDirectory = directory.Path,
            Tools = [timingOutTool],
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        }))
        {
            timeoutSession.Subscribe(events.Add);
            await timeoutSession.SendAsync(new AgentSendOptions { Input = AgentInput.Text("go"), EnableUserInputTool = false });
        }

        Assert.IsNotNull(timeoutResult);
        Assert.IsFalse(timeoutResult.Success);
        var syntheticStart = events.OfType<AgentActivityEvent>().Single(static e => e.Name == "exec" && e.Phase == AgentActivityPhase.Started);
        Assert.IsTrue(events.OfType<AgentActivityEvent>().Any(e => e.ActivityId == syntheticStart.ActivityId && e.Phase == AgentActivityPhase.Failed));
        Assert.IsTrue(events.OfType<AgentContentCompletedEvent>().Any(e => e.Kind == AgentContentKind.ToolOutput && e.ParentActivityId == syntheticStart.ActivityId));
    }

    private static AgentMessagePart Call(string id, string name, object arguments)
        => new AgentMessagePart.ToolCall(id, name, JsonSerializer.SerializeToElement(arguments));

    private sealed class ActionDisposable(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    // The events of a session, which calls that run at the same time write from several threads.
    private sealed class EventLog
    {
        private readonly List<AgentEvent> _events = [];

        public void Add(AgentEvent @event)
        {
            lock (_events)
            {
                _events.Add(@event);
            }
        }

        public AgentEvent[] Snapshot()
        {
            lock (_events)
            {
                return [.. _events];
            }
        }

        public bool Has(string callId, AgentActivityPhase phase)
            => Snapshot().OfType<AgentActivityEvent>().Any(e => e.ActivityId == callId && e.Phase == phase);

        public async Task WaitForAsync(string callId, AgentActivityPhase phase)
        {
            using var timeout = new CancellationTokenSource(TestTime.Seconds(20));
            while (!Has(callId, phase))
            {
                await Task.Delay(10, timeout.Token);
            }
        }
    }

    // Answers each model call with the next part, and runs the tools the session does not have.
    private sealed class ToolHostProvider : IAgentModelProviderRuntime, IModelProviderTurnExecutor, IAgentProviderToolHost, IAgentProviderCompaction
    {
        public IReadOnlyList<AgentMessagePart> Responses { get; init; } = [];
        // The messages of the model when one of them holds several parts: they replace Responses.
        public IReadOnlyList<AgentMessagePart[]>? Messages { get; init; }
        public Func<AgentMessagePart.ToolCall, Task<AgentToolResult>>? OnProviderTool { get; init; }
        public Func<AgentMessagePart.ToolCall, CancellationToken, Task<AgentToolResult>>? OnProviderToolWithToken { get; set; }
        // When the provider starts a call; nothing is said of a call when it is not set.
        public Func<AgentMessagePart.ToolCall, Task?>? Started { get; init; }
        public Func<string, AgentMessagePart.ToolCall, AgentMessagePart.ToolCall?>? GetCurrent { get; init; }
        public Func<string, AgentMessagePart.ToolCall, Action<AgentMessagePart.ToolCall>, IDisposable?>? SubscribeUpdates { get; init; }
        public AgentTurnRequest? LastRequest { get; private set; }
        public Func<AgentTurnRequest, AgentSessionUsage?>? Usage { get; init; }
        public AgentCompactionOutcome? Compaction { get; init; }
        public bool CompactOnSecondTurn { get; init; }
        public Exception? CompactionFailure { get; init; }
        public AgentProviderRunContext? Run { get; private set; }
        public List<(string CallId, bool HadRegisteredTool)> Resolved { get; } = [];
        public int Turns { get; private set; }
        public int CompactionRequests { get; private set; }

        public ModelProviderDescriptor Descriptor { get; } = new(new ModelProviderId("tool-host-fixture"), "Tool host fixture") { DefaultModelId = "fixture" };
        public ModelProviderRuntimeDescriptor RuntimeDescriptor { get; } = new()
        {
            ProtocolFamily = "test", ProviderKey = "tool-host-fixture", DisplayName = "Tool host fixture", TransportKind = AgentTransportKind.ClaudeCodeCli,
        };
        public IModelProviderModelCatalog? ModelCatalog => null;
        public AgentRuntimeProviderRegistration CreateProviderRegistration() => new() { Provider = RuntimeDescriptor, TurnExecutor = this };
        public IModelProviderTurnExecutor CreateTurnExecutor() => this;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ModelProviderProbeResult { ProviderId = Descriptor.ProviderId, Availability = ModelProviderAvailability.Ready });
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<AgentTurnResponse> ExecuteTurnAsync(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate, CancellationToken cancellationToken = default)
        {
            AgentMessagePart[] parts = Messages is { } messages
                ? messages[Math.Min(Turns, messages.Count - 1)]
                : [Responses[Math.Min(Turns, Responses.Count - 1)]];
            Turns++;
            LastRequest = request;
            return Task.FromResult(new AgentTurnResponse
            {
                AssistantMessage = new AgentConversationMessage(AgentConversationRole.Assistant, parts),
                Usage = Usage?.Invoke(request),
            });
        }

        public async Task<AgentTurnResponse> ExecuteTurnAsync(AgentTurnRequest request, Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate,
            Func<AgentTurnSessionUpdate, CancellationToken, ValueTask> onSessionUpdate, CancellationToken cancellationToken)
        {
            if (CompactOnSecondTurn && Turns == 1)
            {
                await onSessionUpdate(new AgentTurnSessionUpdate { Kind = AgentSessionUpdateKind.CompactionCompleted, Message = "Compacted" }, cancellationToken);
            }

            return await ExecuteTurnAsync(request, onUpdate, cancellationToken);
        }

        public void AttachRun(AgentProviderRunContext context) => Run = context;

        public AgentToolDefinition? ResolveTool(string sessionId, AgentMessagePart.ToolCall toolCall, AgentToolDefinition? registered)
        {
            Resolved.Add((toolCall.CallId, registered is not null));
            if (registered is not null || (OnProviderTool is null && OnProviderToolWithToken is null))
            {
                return null;
            }

            return new AgentToolDefinition(
                new AgentToolSpec(toolCall.Name, "A tool of the provider.", JsonSerializer.SerializeToElement(new { type = "object" })),
                (_, cancellationToken) => OnProviderToolWithToken is { } run ? run(toolCall, cancellationToken) : OnProviderTool!(toolCall));
        }

        public Task? WhenToolStarts(string sessionId, AgentMessagePart.ToolCall toolCall) => Started?.Invoke(toolCall);

        public AgentMessagePart.ToolCall? GetCurrentToolCall(string sessionId, AgentMessagePart.ToolCall toolCall)
            => GetCurrent?.Invoke(sessionId, toolCall);

        public IDisposable? SubscribeToolCallUpdates(string sessionId, AgentMessagePart.ToolCall toolCall, Action<AgentMessagePart.ToolCall> onUpdated)
            => SubscribeUpdates?.Invoke(sessionId, toolCall, onUpdated);

        public Task<AgentCompactionOutcome> CompactAsync(AgentTurnRequest request, CancellationToken cancellationToken)
        {
            CompactionRequests++;
            return CompactionFailure is not null ? Task.FromException<AgentCompactionOutcome>(CompactionFailure) : Task.FromResult(Compaction!);
        }
    }
}
