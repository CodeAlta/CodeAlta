using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent;
using CodeAlta.Agent.Claude;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Tests;

/// <summary>
/// Calls the turn executor of the Claude Code provider the way the session of CodeAlta does, one model call
/// at a time, to state what it sends to the CLI and when it starts another process.
/// </summary>
[TestClass]
public sealed class ClaudeCodeTurnExecutorTests
{
    private static readonly TimeSpan Timeout = TestTime.Seconds(20);

    [TestMethod]
    public async Task ConversationOfAnotherProvider_IsGivenAsContextWithTheFirstPrompt()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var request = CreateRequest(
        [
            User("what is in a.txt?"),
            new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("It holds one line.")]),
            User("and b.txt?"),
        ]);

        var response = await ExecuteAsync(executor, request);

        var process = cli.Last;
        Assert.IsNull(process.ResumedSessionId, "The CLI has no transcript for a conversation it did not take part in.");
        var sent = ClaudeCodeFakeProcess.UserText(process.UserMessages.Single());
        StringAssert.Contains(sent, "<codealta_previous_conversation>");
        StringAssert.Contains(sent, "what is in a.txt?");
        StringAssert.Contains(sent, "It holds one line.");
        StringAssert.EndsWith(sent, "and b.txt?");

        // What the session records lets the next process resume instead of starting over.
        var state = ClaudeCodeProviderState.Read(new AgentSessionState { SessionId = "session-1", ProviderState = response.ProviderState, UpdatedAt = DateTimeOffset.UtcNow });
        Assert.IsNotNull(state);
        Assert.AreEqual(process.SessionId, state.SessionId);
        Assert.AreEqual(2, state.Users);
        Assert.AreEqual(2, state.Assistants);
        Assert.AreEqual(process.SessionId, response.ProviderSessionId);
    }

    [TestMethod]
    public async Task ConversationOfAnotherProvider_EndingWithPromptsNotAnswered_IsSentThemAsOnePrompt()
    {
        // A run of another provider failed before it answered, and the next prompt follows it (a fallback): the CLI
        // answers both at once instead of the first, then the second as if it came after an answer.
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var request = CreateRequest([User("reply ok"), User("[CodeAlta fallback] continue")]);

        await ExecuteAsync(executor, request);

        StringAssert.EndsWith(ClaudeCodeFakeProcess.UserText(cli.Last.UserMessages.Single()), "reply ok\n[CodeAlta fallback] continue");
    }

    [TestMethod]
    public async Task LaterTurns_SendOnlyTheNewUserMessages()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]));
        var conversation = new List<AgentConversationMessage> { User("one"), first.AssistantMessage, User("two"), User("three") };

        await ExecuteAsync(executor, CreateRequest(conversation, first));

        Assert.AreEqual(1, cli.Processes.Count, "The process of a session is kept between its turns.");
        CollectionAssert.AreEqual(
            new[] { "one", "two", "three" },
            cli.Last.UserMessages.Select(ClaudeCodeFakeProcess.UserText).ToArray());
    }

    [TestMethod]
    public async Task SessionReadAgainWithoutItsConversation_ResumesTheTranscript_WithoutReadingIt()
    {
        var cli = new ClaudeCodeFakeCli();
        AgentTurnResponse first;
        await using (var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions()))
        {
            first = await ExecuteAsync(executor, CreateRequest([User("one")]));
        }

        // The application was started again: the session gives the CLI its new prompt, and the conversation it did not read.
        var loads = 0;
        var resumedState = CreateRequest([], first).State;
        var earlier = new AgentEarlierConversation(resumedState, _ =>
        {
            loads++;
            return Task.FromResult<IReadOnlyList<AgentConversationMessage>>([User("one"), first.AssistantMessage]);
        });
        await using (var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions()))
        {
            var second = await ExecuteAsync(executor, CreateRequest([User("two")], first) with { EarlierConversation = earlier });
            Assert.AreEqual(first.ProviderSessionId, cli.Last.ResumedSessionId);
            Assert.AreEqual("two", ClaudeCodeFakeProcess.UserText(cli.Last.UserMessages.Single()));

            var third = await ExecuteAsync(executor, CreateRequest([User("two"), second.AssistantMessage, User("three")], second) with { EarlierConversation = earlier });
            Assert.AreEqual("three", ClaudeCodeFakeProcess.UserText(cli.Last.UserMessages.Last()));
            var state = ClaudeCodeProviderState.Read(new AgentSessionState { SessionId = "session-1", ProviderState = third.ProviderState, UpdatedAt = DateTimeOffset.UtcNow });
            Assert.IsNotNull(state);
            Assert.AreEqual(3, state.Users, "The messages not read count as the state counted them.");
            Assert.AreEqual(3, state.Assistants);
        }

        Assert.AreEqual(0, loads, "The CLI holds the conversation: it is not read.");
    }

    [TestMethod]
    public async Task SessionReadAgainWithoutItsConversation_ReadsIt_WhenTheCliHoldsNone()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var earlier = new AgentEarlierConversation(
            CreateRequest([]).State,
            _ => Task.FromResult<IReadOnlyList<AgentConversationMessage>>(
                [User("what is in a.txt?"), new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("It holds one line.")])]));

        await ExecuteAsync(executor, CreateRequest([User("and b.txt?")]) with { EarlierConversation = earlier });

        Assert.IsNull(cli.Last.ResumedSessionId);
        var sent = ClaudeCodeFakeProcess.UserText(cli.Last.UserMessages.Single());
        StringAssert.Contains(sent, "<codealta_previous_conversation>");
        StringAssert.Contains(sent, "It holds one line.");
        StringAssert.EndsWith(sent, "and b.txt?");
        Assert.IsNotNull(earlier.Messages);
    }

    [TestMethod]
    public async Task TurnTheCliStartsByItself_IsReadByTheRunStartedForIt()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = executor.OnProviderTurn("session-1", () => asked.TrySetResult());
        var first = await ExecuteAsync(executor, CreateRequest([User("run it in the background")]));
        Assert.IsNull(executor.GetPendingProviderTurn("session-1"), "A turn that answers a prompt is not one the CLI started by itself.");

        // The background command of the first turn ends: Claude Code starts a turn by itself, with a tool call.
        var process = cli.Last;
        EmitOwnTurn(process);
        await asked.Task.WithinAsync(Timeout);
        var notice = executor.GetPendingProviderTurn("session-1");
        Assert.AreEqual("Claude Code started a turn by itself: Background command \"Run the tests\" completed (exit code 0)", notice);

        // The run that is started for it records that message as its prompt. The CLI is not sent it.
        executor.AttachRun(new AgentProviderRunContext("session-1", new AgentRunId("run-2"), AllowAsync, null, ProviderInitiated: true));
        var conversation = new List<AgentConversationMessage> { User("run it in the background"), first.AssistantMessage, User(notice!) };
        var second = await ExecuteAsync(executor, CreateRequest(conversation, first));

        var call = second.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual("toolu_bg", call.CallId);
        var tool = executor.ResolveTool("session-1", call, null);
        Assert.IsNotNull(tool, "The tool call of the turn is run by the run that shows it.");
        var result = await tool.Handler(new AgentToolInvocation(new ModelProviderId("claude-code"), "session-1", call.CallId, call.Name, call.Arguments), CancellationToken.None).WithinAsync(Timeout);
        Assert.AreEqual("done", result.Items.OfType<AgentToolResultItem.Text>().Single().Value);

        conversation.AddRange([second.AssistantMessage, new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(call.CallId, result)])]);
        var third = await ExecuteAsync(executor, CreateRequest(conversation, second));

        Assert.AreEqual("The background command finished.", third.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.IsFalse(third.RequiresProviderFollowUp);
        Assert.AreEqual(1, process.UserMessages.Count);
        Assert.IsNull(executor.GetPendingProviderTurn("session-1"), "The turn was read: no other run is started for it.");

        // The next prompt is answered as before, by the same process.
        cli.OnUserMessage = static (fake, user) =>
        {
            fake.EmitTextTurn("msg_2", "second answer", user);
            return Task.CompletedTask;
        };
        executor.AttachRun(new AgentProviderRunContext("session-1", new AgentRunId("run-3"), AllowAsync, null));
        conversation.AddRange([third.AssistantMessage, User("second question")]);
        var fourth = await ExecuteAsync(executor, CreateRequest(conversation, third));

        Assert.AreEqual("second answer", fourth.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.AreSame(process, cli.Last);
        CollectionAssert.AreEqual(
            new[] { "run it in the background", "second question" },
            process.UserMessages.Select(ClaudeCodeFakeProcess.UserText).ToArray());
    }

    [TestMethod]
    public async Task TurnTheCliStartsByItself_IsReadWithTheNextPrompt_WhenNoRunWasStartedForIt()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var first = await ExecuteAsync(executor, CreateRequest([User("run it in the background")]));
        var process = cli.Last;
        EmitOwnTurn(process);
        cli.OnUserMessage = static (fake, user) =>
        {
            fake.EmitTextTurn("msg_2", "second answer", user);
            return Task.CompletedTask;
        };

        // The process answers a request only after it wrote the lines above: they were all read by then.
        await process.McpAsync("ping");
        executor.AttachRun(new AgentProviderRunContext("session-1", new AgentRunId("run-2"), AllowAsync, null));
        var conversation = new List<AgentConversationMessage> { User("run it in the background"), first.AssistantMessage, User("second question") };
        var second = await ExecuteAsync(executor, CreateRequest(conversation, first));

        // What the CLI did by itself comes first, and is not taken for the answer to the prompt.
        var call = second.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single();
        Assert.AreEqual("toolu_bg", call.CallId);
        Assert.IsNotNull(executor.ResolveTool("session-1", call, null));
        conversation.AddRange([second.AssistantMessage, new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(call.CallId, new AgentToolResult(true, [new AgentToolResultItem.Text("done")]))])]);
        var third = await ExecuteAsync(executor, CreateRequest(conversation, second));

        Assert.AreEqual("The background command finished.", third.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.IsTrue(third.RequiresProviderFollowUp, "The turn of the prompt follows.");

        conversation.Add(third.AssistantMessage);
        var fourth = await ExecuteAsync(executor, CreateRequest(conversation, third));

        Assert.AreEqual("second answer", fourth.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.IsFalse(fourth.RequiresProviderFollowUp);
        Assert.AreSame(process, cli.Last);
        Assert.IsNull(executor.GetPendingProviderTurn("session-1"));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PromptSentWhileATurnOfTheCliRuns_IsAnsweredByItsOwnTurn(bool turnOfTheCliFails)
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var first = await ExecuteAsync(executor, CreateRequest([User("run it in the background")]));

        // The CLI is in a turn it started by itself when the prompt is sent: it queues the prompt and ends its turn
        // with a result that names no message.
        var process = cli.Last;
        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "session_state_changed", ["state"] = "running", ["session_id"] = process.SessionId });
        if (!turnOfTheCliFails)
        {
            process.EmitAssistant("msg_bg", new JsonArray(ClaudeCodeFakeProcess.TextBlock("The background command finished.")));
        }
        else
        {
            process.EmitStreamEvent(new JsonObject { ["type"] = "message_start", ["message"] = new JsonObject { ["id"] = "msg_bg" } });
        }

        cli.OnUserMessage = (fake, user) =>
        {
            fake.Emit(new JsonObject
            {
                ["type"] = "result",
                ["subtype"] = turnOfTheCliFails ? "error_during_execution" : "success",
                ["is_error"] = turnOfTheCliFails,
                ["result"] = turnOfTheCliFails ? "The request failed." : "The background command finished.",
                ["session_id"] = fake.SessionId,
                ["origin"] = new JsonObject { ["kind"] = "task-notification" },
            });
            fake.EmitTextTurn("msg_2", "second answer", user);
            return Task.CompletedTask;
        };
        await process.McpAsync("ping");
        executor.AttachRun(new AgentProviderRunContext("session-1", new AgentRunId("run-2"), AllowAsync, null));
        var conversation = new List<AgentConversationMessage> { User("run it in the background"), first.AssistantMessage, User("second question") };
        var response = await ExecuteAsync(executor, CreateRequest(conversation, first));

        if (!turnOfTheCliFails)
        {
            Assert.AreEqual("The background command finished.", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
            Assert.IsTrue(response.RequiresProviderFollowUp);
            conversation.Add(response.AssistantMessage);
            response = await ExecuteAsync(executor, CreateRequest(conversation, response));
        }

        // The failure of a turn nobody asked for is not the failure of the prompt.
        Assert.AreEqual("second answer", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.IsFalse(response.RequiresProviderFollowUp);
        Assert.IsNull(executor.GetPendingProviderTurn("session-1"));
    }

    [TestMethod]
    public async Task RunStartedForATurnOfTheCli_HasNothingToRead_WhenAnotherRunReadIt()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]));

        executor.AttachRun(new AgentProviderRunContext("session-1", new AgentRunId("run-2"), AllowAsync, null, ProviderInitiated: true));
        var second = await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("Claude Code started a turn by itself.")], first));

        // It ends at once instead of waiting for a turn that will not come, and sends nothing to the CLI.
        Assert.IsFalse(second.RequiresProviderFollowUp);
        Assert.AreEqual(1, second.AssistantMessage.Parts.Count);
        Assert.AreEqual(1, cli.Last.UserMessages.Count);
    }

    [TestMethod]
    public async Task ChangeOfModel_RestartsTheCliAndResumesTheConversation()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]) with { ModelId = "sonnet" });
        var conversation = new List<AgentConversationMessage> { User("one"), first.AssistantMessage, User("two") };

        await ExecuteAsync(executor, CreateRequest(conversation, first) with { ModelId = "opus", ReasoningEffort = AgentReasoningEffort.Max });

        Assert.AreEqual(2, cli.Processes.Count);
        var (before, after) = (cli.Processes[0], cli.Processes[1]);
        Assert.IsTrue(before.IsDisposed);
        Assert.AreEqual(before.SessionId, after.ResumedSessionId);
        CollectionAssert.IsSubsetOf(new[] { "--model", "opus", "--effort", "max" }, after.Launch.Arguments.ToArray());
        Assert.AreEqual("two", ClaudeCodeFakeProcess.UserText(after.UserMessages.Single()));
    }

    [TestMethod]
    public async Task Effort_IsOnlyGivenToAModelThatSupportsIt()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var request = CreateRequest([User("one")]) with { ReasoningEffort = AgentReasoningEffort.High };

        await ExecuteAsync(executor, request with { SessionId = "without", ModelId = "haiku", ModelInfo = new AgentModelInfo("haiku") });
        Assert.IsFalse(cli.Last.Launch.Arguments.Contains("--effort"));

        await ExecuteAsync(executor, request with { SessionId = "other-levels", ModelId = "sonnet", ModelInfo = new AgentModelInfo("sonnet", SupportedReasoningEfforts: [AgentReasoningEffort.Low]) });
        Assert.IsFalse(cli.Last.Launch.Arguments.Contains("--effort"));

        await ExecuteAsync(executor, request with { SessionId = "with", ModelId = "opus", ModelInfo = new AgentModelInfo("opus", SupportedReasoningEfforts: [AgentReasoningEffort.High]) });
        CollectionAssert.IsSubsetOf(new[] { "--effort", "high" }, cli.Last.Launch.Arguments.ToArray());

        // A model the CLI did not list (a full model name the user typed) is given what was asked.
        await ExecuteAsync(executor, request with { SessionId = "unlisted", ModelId = "claude-custom-9" });
        CollectionAssert.IsSubsetOf(new[] { "--effort", "high" }, cli.Last.Launch.Arguments.ToArray());
    }

    [TestMethod]
    public async Task ContextSize_RunsThe1MFormOfTheModel_OrTurns1MOff()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var opus = new AgentModelInfo("opus") { ContextSizes = [ClaudeCodeModelCatalog.StandardContextSize, ClaudeCodeModelCatalog.ExtendedContextSize] };
        var request = CreateRequest([User("one")]) with { ModelId = "opus", ModelInfo = opus };

        await ExecuteAsync(executor, request with { SessionId = "default" });
        CollectionAssert.IsSubsetOf(new[] { "--model", "opus" }, cli.Last.Launch.Arguments.ToArray());
        Assert.IsFalse(cli.Last.Launch.Environment.ContainsKey(ClaudeCodeLauncher.DisableExtendedContextVariable));

        await ExecuteAsync(executor, request with { SessionId = "extended", ContextSize = 1_000_000 });
        CollectionAssert.IsSubsetOf(new[] { "--model", "opus[1m]" }, cli.Last.Launch.Arguments.ToArray());

        await ExecuteAsync(executor, request with { SessionId = "standard", ContextSize = 200_000 });
        CollectionAssert.IsSubsetOf(new[] { "--model", "opus" }, cli.Last.Launch.Arguments.ToArray());
        Assert.AreEqual("1", cli.Last.Launch.Environment[ClaudeCodeLauncher.DisableExtendedContextVariable]);

        // Another size changes nothing.
        await ExecuteAsync(executor, request with { SessionId = "other", ContextSize = 500_000 });
        CollectionAssert.IsSubsetOf(new[] { "--model", "opus" }, cli.Last.Launch.Arguments.ToArray());
        Assert.IsFalse(cli.Last.Launch.Environment.ContainsKey(ClaudeCodeLauncher.DisableExtendedContextVariable));
    }

    [TestMethod]
    public async Task FastMode_IsAppliedToTheRunningCli_OnlyWhenItDiffersFromItsState()
    {
        var cli = new ClaudeCodeFakeCli { FastModeState = "off" };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var conversation = new List<AgentConversationMessage> { User("one") };
        var previous = await ExecuteAsync(executor, CreateRequest(conversation));
        var process = cli.Last;
        Assert.AreEqual(0, process.FastModeRequests.Count, "A session that chose nothing leaves the CLI as its settings put it.");

        async Task SendAsync(string text, bool? fastMode)
        {
            conversation.AddRange([previous.AssistantMessage, User(text)]);
            previous = await ExecuteAsync(executor, CreateRequest(conversation, previous) with { FastMode = fastMode });
        }

        await SendAsync("two", false);
        Assert.AreEqual(0, process.FastModeRequests.Count, "The CLI already runs at standard speed.");
        await SendAsync("three", true);
        await SendAsync("four", true);
        await SendAsync("five", false);
        Assert.AreSame(process, cli.Last, "The CLI is switched, not started again.");
        CollectionAssert.AreEqual(new[] { true, false }, process.FastModeRequests.ToArray());
    }

    [TestMethod]
    [DataRow("off", "off", true, 2)]
    [DataRow("off", "cooldown", true, 1)]
    [DataRow("on", "on", false, 2)]
    [DataRow("on", "off", false, 1)]
    [DataRow("off", "on", null, 0)]
    public async Task FastMode_FollowsTheCliStateReportedAfterATurn(
        string initialState, string resultState, bool? choice, int applies)
    {
        var cli = new ClaudeCodeFakeCli { FastModeState = initialState, ResultFastModeState = resultState };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var conversation = new List<AgentConversationMessage> { User("one") };
        var previous = await ExecuteAsync(executor, CreateRequest(conversation) with { FastMode = choice });
        var process = cli.Last;

        conversation.AddRange([previous.AssistantMessage, User("two")]);
        await ExecuteAsync(executor, CreateRequest(conversation, previous) with { FastMode = choice });

        Assert.AreSame(process, cli.Last);
        Assert.AreEqual(applies, process.FastModeRequests.Count,
            "Reapply a choice the CLI changed itself; cooldown is still on, and an unchosen session sends nothing.");
        Assert.IsTrue(process.FastModeRequests.All(value => value == choice));
    }

    [TestMethod]
    [DataRow("fast", true)]
    [DataRow("standard", false)]
    [DataRow(null, null)]
    public async Task TheSpeedAnAnswerRanAt_IsReported(string? speed, bool? reported)
    {
        var cli = new ClaudeCodeFakeCli
        {
            OnUserMessage = (process, user) =>
            {
                var usage = CacheUsage(read: 2000, write: 300, write1h: 300, write5m: 0);
                if (speed is not null) usage["speed"] = speed;
                process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.TextBlock("one")), usage: usage);
                process.EmitResult("one", user);
                return Task.CompletedTask;
            },
        };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());

        var response = await ExecuteAsync(executor, CreateRequest([User("one")]));

        Assert.AreEqual(reported, response.Usage!.LastOperation!.FastMode);
    }

    [TestMethod]
    public async Task ANotificationOfTheCli_IsAWarningOfTheTurn()
    {
        var cli = new ClaudeCodeFakeCli
        {
            OnUserMessage = static (process, user) =>
            {
                // What Claude Code 2.1.309 writes when a fast request is refused for want of usage credits and run again at
                // standard speed.
                process.Emit(new JsonObject
                {
                    ["type"] = "system", ["subtype"] = "notification", ["key"] = "fast-mode-overage-rejected",
                    ["text"] = "Fast mode disabled · Out of usage credits", ["priority"] = "immediate", ["color"] = "error",
                });
                var usage = CacheUsage(read: 2000, write: 300, write1h: 300, write5m: 0);
                usage["speed"] = "standard";
                process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.TextBlock("one")), usage: usage);
                process.EmitResult("one", user);
                return Task.CompletedTask;
            },
        };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var updates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(
            CreateRequest([User("one")]) with { FastMode = true },
            static (_, _) => ValueTask.CompletedTask,
            (update, _) =>
            {
                updates.Add(update);
                return ValueTask.CompletedTask;
            }).WithinAsync(Timeout);

        Assert.IsTrue(updates.Any(static update => update.Kind == AgentSessionUpdateKind.Warning && update.Message == "Claude Code: Fast mode disabled · Out of usage credits"));
        Assert.IsFalse(response.Usage!.LastOperation!.FastMode, "the answer ran at standard speed");
    }

    [TestMethod]
    public async Task FastMode_ThatTheCliRefuses_IsAWarningOfTheTurn()
    {
        var cli = new ClaudeCodeFakeCli { FastModeState = "off", RefuseFlagSettings = true };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var updates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(
            CreateRequest([User("one")]) with { FastMode = true },
            static (_, _) => ValueTask.CompletedTask,
            (update, _) =>
            {
                updates.Add(update);
                return ValueTask.CompletedTask;
            }).WithinAsync(Timeout);

        Assert.AreEqual(1, cli.Last.FastModeRequests.Count);
        Assert.IsTrue(updates.Any(static update => update.Kind == AgentSessionUpdateKind.Warning && update.Message?.Contains("fast mode on", StringComparison.Ordinal) == true));
        Assert.IsNotEmpty(response.AssistantMessage.Parts, "The turn runs all the same, at the speed of the settings.");
    }

    [TestMethod]
    public async Task PermissionModeOfTheTurn_StartsTheCliInsteadOfTheOneOfTheProvider()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = "claude-code",
            TransportFactory = cli,
            LocateTranscript = cli.LocateTranscript,
            ResolveCli = cli.CreateOptions().ResolveCli,
            IdleTimeout = TimeSpan.Zero,
            PermissionMode = "acceptEdits",
        });
        var request = CreateRequest([User("one")]);

        await ExecuteAsync(executor, request with { SessionId = "own", PermissionMode = " dontAsk " });
        CollectionAssert.IsSubsetOf(new[] { "--permission-mode", "dontAsk" }, cli.Last.Launch.Arguments.ToArray());
        Assert.AreEqual(1, cli.Last.Launch.Arguments.Count(static argument => argument == "--permission-mode"));

        await ExecuteAsync(executor, request with { SessionId = "provider" });
        CollectionAssert.IsSubsetOf(new[] { "--permission-mode", "acceptEdits" }, cli.Last.Launch.Arguments.ToArray());
        Assert.AreEqual(0, cli.Last.PermissionModeRequests.Count, "The CLI started in the mode of the turn.");
    }

    [TestMethod]
    [DataRow("auto", true)]
    [DataRow("dontAsk", true)]
    [DataRow("default", false)]
    [DataRow("acceptEdits", false)]
    [DataRow("bypassPermissions", false)]
    public async Task RefuseInScript_RefusesWhatChanges_OnlyInTheModesWhereTheCliDecides(string mode, bool refused)
    {
        await using var executor = new ClaudeCodeTurnExecutor(new ClaudeCodeFakeCli().CreateOptions());
        IAgentProviderScriptTools tools = executor;
        var request = CreateRequest([User("one")]) with { PermissionMode = mode };
        Assert.IsNull(tools.RefuseInScript(request.SessionId, "write_file"), "No turn ran yet.");

        await ExecuteAsync(executor, request);

        foreach (var tool in new[] { "write_file", "replace_in_file", "delete_file_or_dir", "rename_file_or_dir", "apply_patch", "shell_command" })
        {
            Assert.AreEqual(refused, tools.RefuseInScript(request.SessionId, tool) is not null, tool);
        }

        foreach (var tool in new[] { "read_file", "grep", "list_dir", "alta", "some_plugin_tool" })
        {
            Assert.IsNull(tools.RefuseInScript(request.SessionId, tool), tool);
        }
    }

    [TestMethod]
    public async Task RefuseInScript_NamesTheToolToUse_AndFollowsAModeChosenSince()
    {
        await using var executor = new ClaudeCodeTurnExecutor(new ClaudeCodeFakeCli().CreateOptions());
        IAgentProviderScriptTools tools = executor;
        var request = CreateRequest([User("one")]) with { PermissionMode = "auto" };
        await ExecuteAsync(executor, request);

        StringAssert.Contains(tools.RefuseInScript(request.SessionId, "replace_in_file"), "Edit");
        StringAssert.Contains(tools.RefuseInScript(request.SessionId, "shell_command"), "Bash");

        // The session takes the mode whether or not a CLI still runs to be told.
        await ((IAgentProviderPermissionMode)executor).SetRunningPermissionModeAsync(request.SessionId, "bypassPermissions", CancellationToken.None);
        Assert.IsNull(tools.RefuseInScript(request.SessionId, "replace_in_file"), "A mode chosen since applies at once.");
    }

    [TestMethod]
    public async Task RefuseInScript_FollowsTheModeOfTheProvider_AndLeavesASessionWithoutAMode()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var configured = new ClaudeCodeTurnExecutor(new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = "claude-code",
            TransportFactory = cli,
            LocateTranscript = cli.LocateTranscript,
            ResolveCli = cli.CreateOptions().ResolveCli,
            IdleTimeout = TimeSpan.Zero,
            PermissionMode = "auto",
        });
        var request = CreateRequest([User("one")]);
        await ExecuteAsync(configured, request);
        Assert.IsNotNull(configured.RefuseInScript(request.SessionId, "write_file"));

        // Without a mode, the policy of the host answers what a script does, as before.
        await using var unconfigured = new ClaudeCodeTurnExecutor(new ClaudeCodeFakeCli { SettingsPermissionMode = "auto" }.CreateOptions());
        await ExecuteAsync(unconfigured, request);
        Assert.IsNull(unconfigured.RefuseInScript(request.SessionId, "write_file"));
    }

    [TestMethod]
    [DataRow("auto", true)]
    [DataRow("dontAsk", true)]
    [DataRow("bypassPermissions", false)]
    [DataRow("acceptEdits", false)]
    [DataRow("default", false)]
    [DataRow(null, false)]
    public async Task AppendSystemPrompt_LeavesChangesToItsOwnTools_OnlyWhereScriptsAreRefused(string? mode, bool told)
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        await ExecuteAsync(executor, CreateRequest([User("one")]) with { PermissionMode = mode, Tools = [Tool("alta"), Tool("exec"), Tool("wait")] });
        var prompt = cli.Last.InitializeRequest.GetProperty("appendSystemPrompt").GetString()!;
        Assert.AreEqual(told, prompt.Contains("Scripts of `exec`", StringComparison.Ordinal), "Elsewhere scripts stay the efficient way to batch edits.");
    }

    [TestMethod]
    public async Task AppendSystemPrompt_SaysNothingOfScripts_WithoutExec()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        await ExecuteAsync(executor, CreateRequest([User("one")]) with { PermissionMode = "auto", Tools = [Tool("alta")] });
        Assert.DoesNotContain("Scripts of `exec`", cli.Last.InitializeRequest.GetProperty("appendSystemPrompt").GetString()!);
    }

    [TestMethod]
    public async Task AModeChosenLater_TellsTheConversationAtItsNextPrompt_BothWays()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        AgentToolDefinition[] tools = [Tool("alta"), Tool("exec"), Tool("wait")];
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]) with { PermissionMode = "bypassPermissions", Tools = tools });
        Assert.DoesNotContain("Scripts of `exec`", cli.Last.InitializeRequest.GetProperty("appendSystemPrompt").GetString()!);

        var second = await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two")], first) with { PermissionMode = "auto", Tools = tools });
        StringAssert.Contains(ClaudeCodeFakeProcess.UserText(cli.Last.UserMessages[^1]), "Scripts of `exec`", "Auto: the scripts leave changes to its own tools.");

        await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two"), second.AssistantMessage, User("three")], second) with { PermissionMode = "bypassPermissions", Tools = tools });
        var back = ClaudeCodeFakeProcess.UserText(cli.Last.UserMessages[^1]);
        StringAssert.Contains(back, "<codealta_instructions_update>", "Back in Bypass: the conversation is told to drop that instruction.");
        Assert.DoesNotContain("Scripts of `exec`", back);
    }

    [TestMethod]
    public async Task PermissionMode_IsSentBeforeEachTurn_WhileRemoteControlIsOn()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var conversation = new List<AgentConversationMessage> { User("one") };
        var previous = await ExecuteAsync(executor, CreateRequest(conversation) with { PermissionMode = "acceptEdits" });
        var process = cli.Last;

        async Task SendAsync(string text)
        {
            conversation.AddRange([previous.AssistantMessage, User(text)]);
            previous = await ExecuteAsync(executor, CreateRequest(conversation, previous) with { PermissionMode = "acceptEdits" });
        }

        // The CLI is in the mode of the turn: nothing is asked of it.
        await SendAsync("two");
        Assert.AreEqual(0, process.PermissionModeRequests.Count);

        // From claude.ai the mode can be changed where CodeAlta does not see it: a turn of CodeAlta puts the CLI in
        // its own mode again.
        Assert.AreEqual(AgentRemoteControlStatus.Connected,
            (await executor.SetRemoteControlAsync(CreateRequest(conversation), enabled: true, null, CancellationToken.None).WithinAsync(Timeout)).Status);
        await SendAsync("three");
        await SendAsync("four");

        Assert.AreSame(process, cli.Last, "The CLI is switched, not started again: the bridge stays.");
        CollectionAssert.AreEqual(new[] { "acceptEdits", "acceptEdits" }, process.PermissionModeRequests.ToArray());
    }

    [TestMethod]
    public async Task PermissionModeChosenDuringOrBetweenTurns_SwitchesTheCli_AndARefusalDoesNotStartItAgain()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new ClaudeCodeFakeCli
        {
            OnUserMessage = async (process, message) =>
            {
                started.TrySetResult();
                await held.Task.ConfigureAwait(false);
                process.EmitTextTurn("msg_1", "ok", message);
            },
        };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        // The agent session reaches it through the interface of the providers that take a mode at once.
        IAgentProviderPermissionMode modes = executor;
        var request = CreateRequest([User("one")]);
        Assert.IsFalse(await modes.SetRunningPermissionModeAsync(request.SessionId, "acceptEdits", CancellationToken.None), "No turn runs yet.");
        var turn = ExecuteAsync(executor, request);
        await started.Task.WithinAsync(TestTime.Seconds(10));
        var process = cli.Last;

        // The turn runs: its CLI is switched at once.
        Assert.IsTrue(await modes.SetRunningPermissionModeAsync(request.SessionId, "acceptEdits", CancellationToken.None));
        Assert.AreEqual("acceptEdits", process.PermissionMode);

        // A CLI not launched in bypass refuses to be put in it: it is not started again, which would end the turn.
        Assert.IsFalse(await modes.SetRunningPermissionModeAsync(request.SessionId, "bypassPermissions", CancellationToken.None));
        held.SetResult();
        await turn;
        Assert.AreEqual(1, cli.Processes.Count);
        Assert.AreEqual("acceptEdits", process.PermissionMode);

        // Between turns, the CLI that waits is switched at once too: a turn it starts by itself follows the mode.
        Assert.IsTrue(await modes.SetRunningPermissionModeAsync(request.SessionId, "default", CancellationToken.None));
        Assert.AreEqual("default", process.PermissionMode);
        Assert.AreEqual(1, cli.Processes.Count);
    }

    [TestMethod]
    public async Task SegmentOfATurnThatRuns_DoesNotStartTheCliAgain_ForAModeItRefused()
    {
        // The turn of the CLI is read in two segments: a tool call, then the answer.
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = static (process, user) =>
        {
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Read", new JsonObject { ["file_path"] = "a.txt" })));
            process.EmitToolResult("toolu_1", "content");
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("the answer")));
            process.EmitResult("the answer", user);
            return Task.CompletedTask;
        };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]));
        var call = first.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single();
        var toolMessage = new AgentConversationMessage(
            AgentConversationRole.Tool,
            [new AgentMessagePart.ToolResult(call.CallId, new AgentToolResult(true, [new AgentToolResultItem.Text("content")]))]);
        var process = cli.Last;

        // Bypass is chosen meanwhile: the CLI, not launched in it, refuses it. The next segment of the same turn
        // requests it, and reads the process that runs the turn instead of starting another one, which would end it.
        Assert.IsFalse(await executor.SetRunningPermissionModeAsync("session-1", "bypassPermissions", CancellationToken.None));
        var second = await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, toolMessage], first) with { PermissionMode = "bypassPermissions" });

        Assert.AreEqual("the answer", second.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.AreEqual(1, cli.Processes.Count);
        Assert.AreSame(process, cli.Last);
        Assert.AreEqual(1, process.UserMessages.Count);
    }

    [TestMethod]
    public async Task ChangeOfPermissionMode_SwitchesTheRunningCliWithoutARestart()
    {
        var cli = new ClaudeCodeFakeCli { SettingsPermissionMode = "auto" };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var conversation = new List<AgentConversationMessage> { User("one") };
        var previous = await ExecuteAsync(executor, CreateRequest(conversation));
        var process = cli.Last;
        Assert.IsNull(process.LaunchPermissionMode, "A session that asks for no mode leaves the one of the user's settings.");

        async Task SendAsync(string text, string? permissionMode)
        {
            conversation.AddRange([previous.AssistantMessage, User(text)]);
            previous = await ExecuteAsync(executor, CreateRequest(conversation, previous) with { PermissionMode = permissionMode });
        }

        await SendAsync("two", "acceptEdits");
        Assert.AreEqual("acceptEdits", process.PermissionMode);
        await SendAsync("three", "acceptEdits");
        CollectionAssert.AreEqual(new[] { "acceptEdits" }, process.PermissionModeRequests.ToArray(), "A CLI in the mode is not asked again.");

        // No mode is the one the CLI said it started in, from the settings of the user.
        await SendAsync("four", null);
        Assert.AreEqual("auto", process.PermissionMode);
        CollectionAssert.AreEqual(new[] { "acceptEdits", "auto" }, process.PermissionModeRequests.ToArray());

        Assert.AreEqual(1, cli.Processes.Count, "The mode is switched in the running CLI.");
        CollectionAssert.AreEqual(new[] { "one", "two", "three", "four" }, process.UserMessages.Select(ClaudeCodeFakeProcess.UserText).ToArray());
    }

    [TestMethod]
    public async Task SwitchOfPermissionModeGivenUpBeforeItsAnswer_IsNotTakenForTheModeOfTheCli()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var conversation = new List<AgentConversationMessage> { User("one") };
        var first = await ExecuteAsync(executor, CreateRequest(conversation));
        var process = cli.Last;
        conversation.AddRange([first.AssistantMessage, User("two")]);

        // The CLI takes the mode, and the turn is stopped before its answer arrives.
        cli.AnswerPermissionModeSwitch = false;
        using var stop = new CancellationTokenSource();
        var stopped = executor.ExecuteTurnAsync(CreateRequest(conversation, first) with { PermissionMode = "acceptEdits" }, static (_, _) => ValueTask.CompletedTask, stop.Token);
        for (var attempt = 0; attempt < 500 && process.PermissionModeRequests.Count == 0; attempt++)
        {
            await Task.Delay(10);
        }

        stop.Cancel();
        try
        {
            await stopped.WithinAsync(Timeout);
            Assert.Fail("The stopped turn did not end.");
        }
        catch (OperationCanceledException)
        {
        }

        Assert.AreEqual("acceptEdits", process.PermissionMode);

        // Back in the mode it was, with the next prompt: the CLI is asked again rather than assumed to have stayed there.
        cli.AnswerPermissionModeSwitch = true;
        conversation.Add(User("three"));
        await ExecuteAsync(executor, CreateRequest(conversation, first) with { PermissionMode = "default" });

        Assert.AreEqual("default", process.PermissionMode);
        CollectionAssert.AreEqual(new[] { "acceptEdits", "default" }, process.PermissionModeRequests.ToArray());
    }

    [TestMethod]
    public async Task PromptSentFromClaudeAi_IsThePromptOfTheTurnItStarts()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = executor.OnProviderTurn("session-1", () => asked.TrySetResult());
        await ExecuteAsync(executor, CreateRequest([User("hello")]));
        Assert.IsNull(executor.GetPendingProviderTurn("session-1"), "The CLI replays the prompts of this side too: they start no turn of their own.");

        // What Claude Code 2.1.295 writes for a prompt sent from claude.ai, then the turn it runs by itself.
        var process = cli.Last;
        process.Emit(new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject { ["role"] = "user", ["content"] = "Run the tests" },
            ["session_id"] = process.SessionId,
            ["parent_tool_use_id"] = null,
            ["uuid"] = "80335cc4-287a-4cfc-b7ae-329dc864db72",
            ["isReplay"] = true,
            ["origin"] = new JsonObject { ["kind"] = "human" },
        });
        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "session_state_changed", ["state"] = "running", ["session_id"] = process.SessionId });
        process.EmitAssistant("msg_remote", new JsonArray(ClaudeCodeFakeProcess.TextBlock("The tests pass.")));
        process.EmitResult("The tests pass.");
        await asked.Task.WithinAsync(Timeout);

        Assert.AreEqual("Run the tests", executor.GetPendingProviderTurn("session-1"), "The run that shows the turn records the prompt as it was sent.");
    }

    [TestMethod]
    public async Task RemoteControl_StartsTheCliWhenNoneRuns_AndConnectsItAgainWithItsLinkAfterARestart()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var conversation = new List<AgentConversationMessage>();

        // Nothing runs yet: the CLI is started for Remote Control alone, without a turn.
        var state = await executor.SetRemoteControlAsync(CreateRequest(conversation), enabled: true, "My session", CancellationToken.None).WithinAsync(Timeout);

        Assert.AreEqual(new AgentRemoteControl(AgentRemoteControlStatus.Connected, "https://claude.ai/code/session_1"), state);
        var first = cli.Last;
        var asked = first.RemoteControlRequests.Single();
        Assert.AreEqual("My session", asked.GetProperty("name").GetString());
        Assert.IsFalse(asked.TryGetProperty("reattach_session_id", out _), "A first connection has no link to keep.");
        Assert.IsTrue(asked.GetProperty("keep_session_on_exit").GetBoolean(), "A process that ends does not archive the claude.ai session.");
        Assert.AreEqual(0, first.UserMessages.Count);

        // A turn with another effort starts the CLI again: the new process is connected with the same link.
        conversation.Add(User("one"));
        await ExecuteAsync(executor, CreateRequest(conversation) with { ReasoningEffort = AgentReasoningEffort.Low });

        Assert.AreEqual(2, cli.Processes.Count);
        Assert.IsTrue(first.IsDisposed);
        Assert.AreEqual("cse_1", cli.Last.RemoteControlRequests.Single().GetProperty("reattach_session_id").GetString());
        Assert.IsTrue(cli.Last.RemoteControlRequests.Single().GetProperty("keep_session_on_exit").GetBoolean());
        Assert.AreEqual(new AgentRemoteControl(AgentRemoteControlStatus.Connected, "https://claude.ai/code/session_1"), executor.GetRemoteControl("session-1"));
    }

    [TestMethod]
    public async Task RemoteControl_EnabledDuringTemporarySkillOverride_ConnectsOnRegularModelWithoutAnotherPrompt()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cli = new ClaudeCodeFakeCli
        {
            OnUserMessage = async (process, message) =>
            {
                started.TrySetResult();
                await held.Task.ConfigureAwait(false);
                process.EmitTextTurn("msg_1", "skill ok", message);
            },
        };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var conversation = new List<AgentConversationMessage> { User("run skill") };

        // Start a temporary skill turn on haiku while no regular process exists yet.
        var skillRequest = CreateRequest(conversation) with { ModelId = "haiku", IsTemporaryModelOverride = true };
        var turn = ExecuteAsync(executor, skillRequest);
        await started.Task.WithinAsync(Timeout);
        var temporaryProcess = cli.Last;
        CollectionAssert.IsSubsetOf(new[] { "--model", "haiku" }, temporaryProcess.Launch.Arguments.ToArray());

        // Enable Remote Control with the session's regular model (opus) while the temporary skill turn holds the gate.
        var regularRequest = CreateRequest(conversation) with { ModelId = "opus", IsTemporaryModelOverride = false };
        var enableState = await executor.SetRemoteControlAsync(regularRequest, enabled: true, "Regular session", CancellationToken.None).WithinAsync(Timeout);
        Assert.AreEqual(AgentRemoteControlStatus.Connecting, enableState.Status);
        Assert.AreEqual(0, temporaryProcess.RemoteControlRequests.Count, "Remote Control must never connect to the temporary skill process.");

        // Release the temporary skill turn; without sending another prompt, Remote Control must connect on the regular opus process.
        held.SetResult();
        await turn;

        Assert.IsTrue(
            await WaitUntilAsync(() => executor.GetRemoteControl("session-1").Status == AgentRemoteControlStatus.Connected),
            "Deferred Remote Control enable must connect automatically once the temporary skill turn finishes.");
        Assert.IsTrue(temporaryProcess.IsDisposed, "Temporary skill process must be disposed.");
        Assert.AreEqual(0, temporaryProcess.RemoteControlRequests.Count);
        Assert.AreEqual(2, cli.Processes.Count);
        CollectionAssert.IsSubsetOf(new[] { "--model", "opus" }, cli.Last.Launch.Arguments.ToArray());
        Assert.AreEqual(1, cli.Last.RemoteControlRequests.Count);
    }

    [TestMethod]
    public async Task RemoteControl_KeepsTheCliRunningUntilItIsTurnedOff()
    {
        var cli = new ClaudeCodeFakeCli();
        var options = cli.CreateOptions();
        await using var executor = new ClaudeCodeTurnExecutor(new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = options.ProviderKey,
            TransportFactory = cli,
            LocateTranscript = cli.LocateTranscript,
            ResolveCli = options.ResolveCli,
            IdleTimeout = TimeSpan.FromMilliseconds(100),
        });
        var changes = new List<AgentRemoteControl>();
        using var registration = executor.OnRemoteControlChanged("session-1", change => { lock (changes) changes.Add(change); });

        await executor.SetRemoteControlAsync(CreateRequest([]), enabled: true, null, CancellationToken.None).WithinAsync(Timeout);
        await Task.Delay(600);
        Assert.IsFalse(cli.Last.IsDisposed, "The bridge ends with the process: an idle process is kept while Remote Control is on.");

        var off = await executor.SetRemoteControlAsync(CreateRequest([]), enabled: false, null, CancellationToken.None).WithinAsync(Timeout);

        Assert.AreEqual(AgentRemoteControl.Off, off);
        Assert.IsFalse(cli.Last.RemoteControlOn);
        Assert.IsTrue(await WaitUntilAsync(() => cli.Last.IsDisposed), "Turned off, the idle process is closed again.");
        lock (changes)
        {
            CollectionAssert.AreEqual(
                new[] { AgentRemoteControlStatus.Connecting, AgentRemoteControlStatus.Connected, AgentRemoteControlStatus.Off },
                changes.Select(static change => change.Status).ToArray());
        }
    }

    [TestMethod]
    [DataRow(false, null, "not available")]
    [DataRow(true, "Remote Control initialization failed", "Remote Control initialization failed")]
    public async Task RemoteControl_TheCliCannotConnect_IsAFailureThatSaysWhy(bool available, string? refusal, string expected)
    {
        var cli = new ClaudeCodeFakeCli { RemoteControlAvailable = available, RemoteControlError = refusal };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());

        var state = await executor.SetRemoteControlAsync(CreateRequest([]), enabled: true, null, CancellationToken.None).WithinAsync(Timeout);

        Assert.AreEqual(AgentRemoteControlStatus.Failed, state.Status);
        StringAssert.Contains(state.Error, expected);
        StringAssert.Contains(state.Error, "claude.ai login");
    }

    [TestMethod]
    public async Task RemoteControl_FollowsTheBridge_AndAnswersTheWorkSecretWithNothing()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        await executor.SetRemoteControlAsync(CreateRequest([]), enabled: true, null, CancellationToken.None).WithinAsync(Timeout);
        var process = cli.Last;

        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "bridge_state", ["state"] = "reconnecting", ["session_id"] = process.SessionId });
        Assert.IsTrue(await WaitUntilAsync(() => executor.GetRemoteControl("session-1").Status == AgentRemoteControlStatus.Connecting));
        Assert.AreEqual("https://claude.ai/code/session_1", executor.GetRemoteControl("session-1").SessionUrl, "The link stays while the bridge connects again.");
        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "bridge_state", ["state"] = "connected", ["session_id"] = process.SessionId });
        Assert.IsTrue(await WaitUntilAsync(() => executor.GetRemoteControl("session-1").Status == AgentRemoteControlStatus.Connected));

        var secret = await process.RequestAsync(new JsonObject { ["subtype"] = "remote_control_work_secret" });
        Assert.AreEqual("success", secret.GetProperty("subtype").GetString());
    }

    [TestMethod]
    public async Task RemoteControl_FailsWhenTheCliStopsByItself_AndIsConnectedAgainByTheNextProcess()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        await executor.SetRemoteControlAsync(CreateRequest([]), enabled: true, null, CancellationToken.None).WithinAsync(Timeout);

        cli.Last.Exit(1);

        Assert.IsTrue(await WaitUntilAsync(() => executor.GetRemoteControl("session-1").Status == AgentRemoteControlStatus.Failed),
            "A bridge that ended with its process is not shown as connected.");
        StringAssert.Contains(executor.GetRemoteControl("session-1").Error, "Claude Code stopped");

        await ExecuteAsync(executor, CreateRequest([User("one")]));

        Assert.AreEqual(2, cli.Processes.Count);
        Assert.AreEqual("cse_1", cli.Last.RemoteControlRequests.Single().GetProperty("reattach_session_id").GetString());
        Assert.AreEqual(new AgentRemoteControl(AgentRemoteControlStatus.Connected, "https://claude.ai/code/session_1"), executor.GetRemoteControl("session-1"));
    }

    [TestMethod]
    public async Task RemoteControl_ThatFailed_DoesNotKeepTheCliRunning()
    {
        var cli = new ClaudeCodeFakeCli { RemoteControlError = "Remote Control initialization failed" };
        var options = cli.CreateOptions();
        await using var executor = new ClaudeCodeTurnExecutor(new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = options.ProviderKey,
            TransportFactory = cli,
            LocateTranscript = cli.LocateTranscript,
            ResolveCli = options.ResolveCli,
            IdleTimeout = TimeSpan.FromMilliseconds(100),
        });

        var state = await executor.SetRemoteControlAsync(CreateRequest([]), enabled: true, null, CancellationToken.None).WithinAsync(Timeout);

        Assert.AreEqual(AgentRemoteControlStatus.Failed, state.Status);
        Assert.IsTrue(await WaitUntilAsync(() => cli.Last.IsDisposed), "No bridge runs: the idle process is closed.");
        Assert.AreEqual(state, executor.GetRemoteControl("session-1"), "The failure stays shown once its process is closed.");
    }

    [TestMethod]
    public async Task RemoteControl_TurnedOffWhileItConnects_LeavesTheBridgeOff()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        await ExecuteAsync(executor, CreateRequest([User("one")]));
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cli.RemoteControlAnswer = answer.Task;

        var on = executor.SetRemoteControlAsync(CreateRequest([]), enabled: true, null, CancellationToken.None);
        Assert.IsTrue(await WaitUntilAsync(() => cli.Last.RemoteControlRequests.Count == 1));
        var off = await executor.SetRemoteControlAsync(CreateRequest([]), enabled: false, null, CancellationToken.None).WithinAsync(Timeout);
        answer.SetResult();
        await on.WithinAsync(Timeout);

        Assert.AreEqual(AgentRemoteControl.Off, off);
        Assert.AreEqual(AgentRemoteControl.Off, executor.GetRemoteControl("session-1"));
        Assert.IsTrue(await WaitUntilAsync(() => !cli.Last.RemoteControlOn), "A bridge connected after it was turned off is turned off again.");

        // The bridge that was turned off is not taken up again by the next connection.
        cli.RemoteControlAnswer = null;
        await executor.SetRemoteControlAsync(CreateRequest([]), enabled: true, null, CancellationToken.None).WithinAsync(Timeout);
        Assert.IsFalse(cli.Last.RemoteControlRequests[^1].TryGetProperty("reattach_session_id", out _));
    }

    [TestMethod]
    public async Task RemoteControl_RequestCancelledWhileTheCliAnswers_IsNotLeftConnecting()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        await ExecuteAsync(executor, CreateRequest([User("one")]));
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cli.RemoteControlAnswer = answer.Task;

        // The caller gives up (the window's request timed out): the CLI still connects, and says so.
        using var caller = new CancellationTokenSource();
        var on = executor.SetRemoteControlAsync(CreateRequest([]), enabled: true, null, caller.Token);
        Assert.IsTrue(await WaitUntilAsync(() => cli.Last.RemoteControlRequests.Count == 1));
        await caller.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => on.WithinAsync(Timeout));
        Assert.AreEqual(AgentRemoteControlStatus.Connecting, executor.GetRemoteControl("session-1").Status);
        answer.SetResult();

        Assert.IsTrue(await WaitUntilAsync(() => executor.GetRemoteControl("session-1").Status == AgentRemoteControlStatus.Connected));
        Assert.AreEqual("https://claude.ai/code/session_1", executor.GetRemoteControl("session-1").SessionUrl);
    }

    [TestMethod]
    public async Task RemoteControl_RequestCancelledWhileTheCliStarts_SaysNothingConnects()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cli.InitializeAnswer = started.Task;

        using var caller = new CancellationTokenSource();
        var on = executor.SetRemoteControlAsync(CreateRequest([]), enabled: true, null, caller.Token);
        Assert.IsTrue(await WaitUntilAsync(() => cli.Processes.Count == 1 && executor.GetRemoteControl("session-1").Status == AgentRemoteControlStatus.Connecting));
        await caller.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => on.WithinAsync(Timeout));
        started.SetResult();

        var state = executor.GetRemoteControl("session-1");
        Assert.AreEqual(AgentRemoteControlStatus.Failed, state.Status, "Nothing connects it before the next prompt: it does not show as connecting.");
        StringAssert.Contains(state.Error, "Try again");
        Assert.IsTrue(await WaitUntilAsync(() => cli.Processes[0].IsDisposed), "A process given up before it was ready is not kept.");

        // Try again starts one, and connects it.
        cli.InitializeAnswer = null;
        Assert.AreEqual(AgentRemoteControlStatus.Connected, (await executor.SetRemoteControlAsync(CreateRequest([]), enabled: true, null, CancellationToken.None).WithinAsync(Timeout)).Status);
        Assert.AreEqual(2, cli.Processes.Count);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(10);
        }

        return condition();
    }

    [TestMethod]
    public async Task PermissionModeTheCliRefuses_RestartsItInThatMode()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]));
        var conversation = new List<AgentConversationMessage> { User("one"), first.AssistantMessage, User("two") };

        // Claude Code is only put in that mode by its command line.
        var second = await ExecuteAsync(executor, CreateRequest(conversation, first) with { PermissionMode = "bypassPermissions" });

        Assert.AreEqual(2, cli.Processes.Count);
        var (before, after) = (cli.Processes[0], cli.Processes[1]);
        CollectionAssert.AreEqual(new[] { "bypassPermissions" }, before.PermissionModeRequests.ToArray());
        Assert.IsTrue(before.IsDisposed);
        Assert.AreEqual(before.SessionId, after.ResumedSessionId);
        Assert.AreEqual("bypassPermissions", after.LaunchPermissionMode);
        Assert.AreEqual("two", ClaudeCodeFakeProcess.UserText(after.UserMessages.Single()));

        // That process leaves it without a restart, for the mode the settings gave the first one.
        conversation.AddRange([second.AssistantMessage, User("three")]);
        await ExecuteAsync(executor, CreateRequest(conversation, second));

        Assert.AreEqual(2, cli.Processes.Count);
        Assert.AreEqual("default", after.PermissionMode);
    }

    [TestMethod]
    public async Task SessionThatNoLongerAsksForAMode_RestartsInTheSettingsOfTheUser_WhenTheirModeIsNotKnown()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]) with { PermissionMode = "acceptEdits" });
        var conversation = new List<AgentConversationMessage> { User("one"), first.AssistantMessage, User("two") };

        await ExecuteAsync(executor, CreateRequest(conversation, first));

        Assert.AreEqual(2, cli.Processes.Count, "No process started in the mode of the settings told which one it is.");
        Assert.AreEqual("acceptEdits", cli.Processes[0].LaunchPermissionMode);
        Assert.IsNull(cli.Processes[1].LaunchPermissionMode);
        Assert.AreEqual(cli.Processes[0].SessionId, cli.Processes[1].ResumedSessionId);
    }

    [TestMethod]
    public async Task CliWithoutTheReasoningDisplayOption_IsStartedWithoutIt()
    {
        var cli = new ClaudeCodeFakeCli { RefuseReasoningDisplay = true };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());

        var first = await ExecuteAsync(executor, CreateRequest([User("one")]));

        Assert.AreEqual(2, cli.Processes.Count);
        CollectionAssert.IsSubsetOf(new[] { "--thinking-display", "summarized" }, cli.Processes[0].Launch.Arguments.ToArray());
        Assert.IsFalse(cli.Processes[1].Launch.Arguments.Contains("--thinking-display"));
        Assert.AreEqual(cli.Processes[0].SessionId, cli.Processes[1].SessionId, "The conversation is the one that was being started.");
        Assert.AreEqual("ok", first.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);

        // The session remembers: a later restart does not try the option again.
        await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two")], first) with { ModelId = "opus" });
        Assert.AreEqual(3, cli.Processes.Count);
        Assert.IsFalse(cli.Last.Launch.Arguments.Contains("--thinking-display"));
    }

    [TestMethod]
    public async Task IdleSession_ClosesItsProcessAndResumesWithTheNextTurn()
    {
        var cli = new ClaudeCodeFakeCli();
        var options = cli.CreateOptions();
        await using var executor = new ClaudeCodeTurnExecutor(new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = options.ProviderKey,
            TransportFactory = cli,
            LocateTranscript = cli.LocateTranscript,
            ResolveCli = options.ResolveCli,
            GetEnvironmentVariable = options.GetEnvironmentVariable,
            IdleTimeout = TimeSpan.FromMilliseconds(50),
        });
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]));
        var idle = cli.Last;
        for (var attempt = 0; attempt < 200 && !idle.IsDisposed; attempt++)
        {
            await Task.Delay(25);
        }

        Assert.IsTrue(idle.IsDisposed, "The process of an idle session is not kept forever.");

        await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two")], first));

        Assert.AreEqual(idle.SessionId, cli.Last.ResumedSessionId);
    }

    [TestMethod]
    public async Task IdleSession_KeepsAProcessWhoseBackgroundCommandStillRuns()
    {
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = static (process, user) =>
        {
            process.Emit(new JsonObject
            {
                ["type"] = "system",
                ["subtype"] = "background_tasks_changed",
                ["tasks"] = new JsonArray(new JsonObject { ["task_id"] = "b1", ["task_type"] = "local_bash", ["description"] = "Run the tests" }),
                ["session_id"] = process.SessionId,
            });
            process.EmitTextTurn("msg_1", "started", user);
            return Task.CompletedTask;
        };
        var options = cli.CreateOptions();
        await using var executor = new ClaudeCodeTurnExecutor(new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = options.ProviderKey,
            TransportFactory = cli,
            LocateTranscript = cli.LocateTranscript,
            ResolveCli = options.ResolveCli,
            GetEnvironmentVariable = options.GetEnvironmentVariable,
            IdleTimeout = TimeSpan.FromMilliseconds(50),
        });
        await ExecuteAsync(executor, CreateRequest([User("run it in the background")]));
        var process = cli.Last;

        // Closing the process would end the command, and the turn its end starts.
        await Task.Delay(500);
        Assert.IsFalse(process.IsDisposed);

        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "background_tasks_changed", ["tasks"] = new JsonArray(), ["session_id"] = process.SessionId });
        for (var attempt = 0; attempt < 200 && !process.IsDisposed; attempt++)
        {
            await Task.Delay(25);
        }

        Assert.IsTrue(process.IsDisposed, "Once nothing runs any more, the process of an idle session is closed.");
    }

    [TestMethod]
    public async Task ToolRegisteredDuringARun_IsAnnouncedToTheCli()
    {
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = async (process, user) =>
        {
            // The CLI lists the tools when it connects to the server, as the real one does.
            await process.McpAsync("initialize", new JsonObject { ["protocolVersion"] = "2025-11-25" });
            await process.RequestAsync(new JsonObject
            {
                ["subtype"] = "mcp_message",
                ["server_name"] = "codealta",
                ["message"] = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" },
            });
            await process.McpAsync("tools/list");
            process.EmitTextTurn("msg_1", "ok", user);
        };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]) with { Tools = [Tool("alta"), Tool("first_tool")] });

        cli.OnUserMessage = static (process, user) =>
        {
            process.EmitTextTurn("msg_2", "ok", user);
            return Task.CompletedTask;
        };
        await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two")], first) with
        {
            Tools =
            [
                Tool("alta"), Tool("first_tool"), Tool("exec"), Tool("mcp__tracker__update", group: "tracker"),
                Tool("mcp__tracker__find", group: "tracker", deferred: true),
                Tool("script_only", exposure: AgentToolExposure.Scripts), Tool("tool_search", search: true),
            ],
        });

        Assert.AreEqual(1, ListChanges(cli.Last));
        var tools = (await cli.Last.McpAsync("tools/list")).GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
        CollectionAssert.AreEqual(new[] { "alta", "exec", "first_tool", "mcp__tracker__find", "mcp__tracker__update" },
            tools.Select(static tool => tool.GetProperty("name").GetString()).ToArray());

        // The gateway, Code Mode and explicitly eager MCP tools stay loaded. The CLI decides when to load
        // deferred MCP tools and ordinary plugins, using its own ToolSearch, never CodeAlta's search tool.
        CollectionAssert.AreEqual(new[] { "alta", "exec", "mcp__tracker__update" }, tools.Where(static tool => tool.TryGetProperty("_meta", out var meta)
            && meta.GetProperty("anthropic/alwaysLoad").GetBoolean()).Select(static tool => tool.GetProperty("name").GetString()).ToArray());
        Assert.IsTrue(tools.Where(static tool => tool.GetProperty("name").GetString() is "first_tool" or "mcp__tracker__find").All(static tool => !tool.TryGetProperty("_meta", out _)));
    }

    [TestMethod]
    public async Task NativeToolSearch_IsEnabledByDefault_AndHonorsAnExplicitOptOut()
    {
        await using var runtime = new ClaudeCodeModelProviderRuntime(new ClaudeCodeFakeCli().CreateOptions());
        var provider = runtime.RuntimeDescriptor;
        var request = CreateRequest([User("hello")]);
        Assert.IsTrue(AgentToolDeferral.IsSupported(provider, null));
        var executor = (IModelProviderToolDeferral)runtime.CreateTurnExecutor();
        Assert.IsTrue(executor.DefersTools(request));
        var disabled = provider with { Profile = provider.Profile! with { SupportsToolDeferral = false } };
        Assert.IsFalse(AgentToolDeferral.IsSupported(disabled, null));
        Assert.IsFalse(executor.DefersTools(request with { Provider = disabled }));
    }

    [TestMethod]
    public async Task SandboxRestart_ListsTheNewToolsAtStartup_AndOnlyAnnouncesLaterChanges()
    {
        var cli = new ClaudeCodeFakeCli { ListsToolsAtStart = true };
        var sandbox = new Sandbox(cli);
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]) with
        {
            Tools = [Tool("shell_command"), Tool("before_sandbox")],
        });
        var before = cli.Last;
        var second = await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two")], first) with
        {
            ProcessHost = sandbox, Tools = [Tool("shell_command"), Tool("lookup", group: "tracker", deferred: true)],
        });

        var restarted = cli.Last;
        Assert.AreEqual(before.SessionId, restarted.ResumedSessionId);
        CollectionAssert.AreEqual(OperatingSystem.IsWindows() ? new[] { "lookup", "shell_command" } : new[] { "lookup" },
            await restarted.ToolsListedAtStart.WithinAsync(Timeout));
        Assert.AreEqual(0, ListChanges(restarted), "The new process already listed its tools while connecting.");

        await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two"), second.AssistantMessage, User("three")], second) with
        {
            ProcessHost = sandbox, Tools = [Tool("shell_command"), Tool("lookup", group: "tracker")],
        });
        Assert.AreSame(restarted, cli.Last);
        Assert.AreEqual(1, ListChanges(restarted));
    }

    // Route the hosted transport's standard streams to the same fake CLI as the non-sandboxed turn.
    private sealed class Sandbox(ClaudeCodeFakeCli cli) : IAgentProcessHost
    {
        public string Key => "sandbox";

        public Task<IAgentHostedProcess> StartAsync(AgentProcessLaunch launch, CancellationToken cancellationToken)
            => Task.FromResult<IAgentHostedProcess>(new Process(cli.Start(new ClaudeCodeLaunch(
                launch.FileName, launch.Arguments, launch.WorkingDirectory, launch.Environment))));

        private sealed class Process : IAgentHostedProcess
        {
            public Process(IClaudeCodeTransport transport)
            {
                var input = new Pipe();
                var output = new Pipe();
                StandardInput = input.Writer.AsStream();
                StandardOutput = output.Reader.AsStream();
                Exited = RunAsync(transport, input.Reader.AsStream(), output.Writer.AsStream());
            }

            public int Id => 1;
            public Stream StandardInput { get; }
            public Stream StandardOutput { get; }
            public Stream StandardError => Stream.Null;
            public Task<int> Exited { get; }

            private static async Task<int> RunAsync(IClaudeCodeTransport transport, Stream input, Stream output)
            {
                var writing = WriteOutputAsync(transport, output);
                await using (transport)
                using (var reader = new StreamReader(input))
                {
                    while (await reader.ReadLineAsync() is { } line)
                        await transport.WriteLineAsync(Encoding.UTF8.GetBytes(line), CancellationToken.None);
                }

                await writing;
                return 0;
            }

            private static async Task WriteOutputAsync(IClaudeCodeTransport transport, Stream output)
            {
                await using var writer = new StreamWriter(output) { AutoFlush = true };
                while (await transport.ReadLineAsync(CancellationToken.None) is { } line)
                    await writer.WriteLineAsync(line);
            }

            public void Kill() => StandardInput.Close();

            public async ValueTask DisposeAsync()
            {
                Kill();
                await Exited;
                await StandardOutput.DisposeAsync();
            }
        }
    }

    [TestMethod]
    public async Task DetachedExec_IsRefusedBeforeStartingAScript()
    {
        using var root = TestTempDirectory.Create();
        var cli = new ClaudeCodeFakeCli();
        await using var tools = new ExposureTools(root.Path);
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var request = CreateRequest([User("one")]) with { Tools = [tools.Exec] };
        await ExecuteAsync(executor, request);

        var result = await cli.Last.CallMcpToolAsync("exec", new JsonObject { ["code"] = "return 7;" });

        Assert.IsTrue(result.GetProperty("isError").GetBoolean());
        StringAssert.Contains(result.GetProperty("content")[0].GetProperty("text").GetString(), "outside a turn of its session");
        Assert.IsEmpty(tools.Runs.List(request.SessionId));
    }

    [TestMethod]
    public async Task ToolsChanged_FollowsTheListedDefinition_NotTheOrderOrTheHandler()
    {
        var cli = new ClaudeCodeFakeCli { ListsToolsAtStart = true };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var conversation = new List<AgentConversationMessage>();
        AgentTurnResponse? previous = null;
        async Task<JsonElement> SendAsync(int expectedChanges, params AgentToolDefinition[] tools)
        {
            conversation.Add(User("next"));
            previous = await ExecuteAsync(executor, CreateRequest(conversation.ToArray(), previous) with { Tools = tools });
            conversation.Add(previous.AssistantMessage);
            Assert.AreEqual(expectedChanges, ListChanges(cli.Last));
            return (await cli.Last.McpAsync("tools/list")).GetProperty("result").GetProperty("tools")[1];
        }

        var deferred = Tool("lookup", group: "tracker", deferred: true);
        var listed = await SendAsync(0, deferred, Tool("alta"));
        Assert.IsFalse(listed.TryGetProperty("_meta", out _));
        await SendAsync(0, Tool("alta"), deferred with { Handler = static (_, _) => throw new InvalidOperationException() });
        var direct = deferred with { Spec = deferred.Spec with { Deferred = false } };
        listed = await SendAsync(1, Tool("alta"), direct);
        Assert.IsTrue(listed.GetProperty("_meta").GetProperty("anthropic/alwaysLoad").GetBoolean());

        var edited = direct with { Spec = direct.Spec with { Description = direct.Spec.Description.Replace("tool", "verb", StringComparison.Ordinal) } };
        listed = await SendAsync(2, edited, Tool("alta"));
        Assert.AreEqual(edited.Spec.Description, listed.GetProperty("description").GetString());
        var schema = JsonElement.Parse("""{"type":"object","properties":{"id":{"type":"number"}}}""");
        var changed = edited with { Spec = edited.Spec with { InputSchema = schema } };
        listed = await SendAsync(3, changed, Tool("alta"));
        Assert.IsTrue(JsonElement.DeepEquals(schema, listed.GetProperty("inputSchema")));
        await SendAsync(3, Tool("alta"), changed, Tool("tool_search", search: true));
    }

    internal static int ListChanges(ClaudeCodeFakeProcess process)
        => process.Received.Count(static message => message.GetProperty("type").GetString() == "control_request" &&
            message.GetProperty("request").GetProperty("subtype").GetString() == "mcp_message" &&
            message.GetProperty("request").GetProperty("message").GetProperty("method").GetString() == "notifications/tools/list_changed");

    [TestMethod]
    [DataRow(30)]
    [DataRow(200)]
    [DataRow(500)]
    public async Task ToolsList_ContainsEveryDeferredTool_InStableOrdinalOrder(int count)
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var schema = JsonElement.Parse("""{"type":"object","properties":{"query":{"type":"string","description":"Symbol name."}},"required":["query"]}""");
        var names = Enumerable.Range(1, count).Select(static i => $"mcp__index__lookup_{i}").ToArray();
        var tools = names.Select(name => Tool(name, group: "index", deferred: true, schema: schema)).ToArray();
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]) with { Tools = tools });
        var response = await cli.Last.McpAsync("tools/list");
        var result = response.GetProperty("result");
        var listed = result.GetProperty("tools").EnumerateArray().ToArray();
        CollectionAssert.AreEqual(names.Order(StringComparer.Ordinal).ToArray(), listed.Select(static tool => tool.GetProperty("name").GetString()).ToArray());
        Assert.IsTrue(listed.All(static tool => !tool.TryGetProperty("_meta", out _)));
        Console.WriteLine($"{count} deferred tools: tools/list result {Encoding.UTF8.GetByteCount(result.GetRawText())} bytes; JSON-RPC response {Encoding.UTF8.GetByteCount(response.GetRawText())} bytes.");

        await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two")], first) with { Tools = [.. tools.Reverse()] });
        Assert.AreEqual(0, ListChanges(cli.Last));
        Assert.AreEqual(result.GetRawText(), (await cli.Last.McpAsync("tools/list")).GetProperty("result").GetRawText());
    }

    // Claude Code merges the choice at the root of an MCP tool schema only behind a gate of its own
    // (tengu_mcp_normalize_root_combinators) and otherwise skips the tool: "its input schema uses top-level anyOf, which
    // the Anthropic API does not accept". CodeAlta lists the tool merged, so the CLI has it either way.
    [TestMethod]
    public async Task AToolWithAChoiceAtTheRootOfItsSchema_IsListedMerged()
    {
        var cli = new ClaudeCodeFakeCli();
        JsonElement listed = default;
        cli.OnUserMessage = async (process, user) =>
        {
            await process.McpAsync("initialize", new JsonObject { ["protocolVersion"] = "2025-11-25" });
            listed = (await process.McpAsync("tools/list")).GetProperty("result").GetProperty("tools").Clone();
            process.EmitTextTurn("msg_1", "ok", user);
        };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        using var schema = JsonDocument.Parse(AgentToolRootChoicesTests.ChoiceSchema);
        var tool = new AgentToolDefinition(
            new AgentToolSpec("mcp__tracker__findIssue", "Finds an issue.", schema.RootElement.Clone()),
            static (_, _) => Task.FromResult(new AgentToolResult(true, [])));

        var first = await ExecuteAsync(executor, CreateRequest([User("one")]) with { Tools = [Tool("alta"), tool] });

        var findIssue = listed.EnumerateArray().Single(static item => item.GetProperty("name").GetString() == "mcp__tracker__findIssue");
        var merged = findIssue.GetProperty("inputSchema");
        AgentToolRootChoicesTests.AssertMergedChoice(merged);

        await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two")], first) with
        {
            Tools = [Tool("alta"), tool with { Spec = tool.Spec with { InputSchema = merged } }],
        });
        Assert.AreEqual(0, ListChanges(cli.Last), "A server returning the merged schema already did not change what the CLI sees.");
    }

    [TestMethod]
    public async Task ToolsOfTheFirstRequest_AreTheOnesTheCliListsWhenItStarts()
    {
        var cli = new ClaudeCodeFakeCli { ListsToolsAtStart = true };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());

        await ExecuteAsync(executor, CreateRequest([User("one")]) with { Tools = [Tool("alta"), Tool("take_snapshot")] });

        // The first request of the model has them: they do not arrive with a later notification.
        CollectionAssert.AreEqual(new[] { "alta", "take_snapshot" }, await cli.Last.ToolsListedAtStart.WithinAsync(Timeout));
        Assert.IsFalse(cli.Last.Received.Any(static message =>
            message.GetProperty("type").GetString() == "control_request" &&
            message.GetProperty("request").GetProperty("subtype").GetString() == "mcp_message"));
    }

    [TestMethod]
    public async Task InstructionsThatChangeBetweenTwoPrompts_AreGivenWithTheNextPrompt()
    {
        const string Brief = "# Agent Prompt\n\nYou are the Default agent.\n\nBe brief.\n\n# Runtime Context\n\n- Platform: test";
        const string Plan = "# Agent Prompt\n\nYou are the Plan agent.\n\nPlan only.\n\n# Runtime Context\n\n- Platform: test";
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]) with { DeveloperInstructions = Brief });
        var process = cli.Last;
        StringAssert.Contains(process.InitializeRequest.GetProperty("appendSystemPrompt").GetString(), "Be brief.");

        var second = await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two")], first) with { DeveloperInstructions = Brief });

        Assert.AreEqual("two", ClaudeCodeFakeProcess.UserText(process.UserMessages[1]), "The same instructions are not given twice.");

        // Claude Code keeps the system prompt a conversation started with, also when it is resumed. Another agent
        // prompt, an activated skill or tools that were turned on reach it with the prompt that follows them.
        var third = await ExecuteAsync(
            executor,
            CreateRequest([User("one"), first.AssistantMessage, User("two"), second.AssistantMessage, User("three")], second) with { DeveloperInstructions = Plan });

        Assert.AreSame(process, cli.Last, "The process is kept: starting another one would change nothing.");
        var blocks = process.UserMessages[2].GetProperty("message").GetProperty("content").EnumerateArray().Select(static block => block.GetProperty("text").GetString()!).ToArray();
        Assert.AreEqual(2, blocks.Length);
        StringAssert.StartsWith(blocks[0], "<codealta_instructions_update>");
        StringAssert.Contains(blocks[0], "You are the Plan agent.");
        StringAssert.Contains(blocks[0], "Plan only.");
        StringAssert.Contains(blocks[0], "Be brief.", "What no longer applies is named.");
        Assert.IsFalse(blocks[0].Contains("Platform: test", StringComparison.Ordinal), "What did not change is not repeated.");
        Assert.IsFalse(blocks[0].Contains("driven by CodeAlta", StringComparison.Ordinal));
        Assert.AreEqual("three", blocks[1], "The prompt of the user stays the last block.");

        await ExecuteAsync(
            executor,
            CreateRequest([User("one"), first.AssistantMessage, User("two"), second.AssistantMessage, User("three"), third.AssistantMessage, User("four")], third) with { DeveloperInstructions = Plan });

        Assert.AreEqual("four", ClaudeCodeFakeProcess.UserText(process.UserMessages[3]));
    }

    [TestMethod]
    public async Task InstructionsOfAResumedConversation_AreGivenAgainOnlyWhenTheyChanged()
    {
        var cli = new ClaudeCodeFakeCli();
        AgentTurnResponse first;
        await using (var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions()))
        {
            first = await ExecuteAsync(executor, CreateRequest([User("one")]) with { DeveloperInstructions = "Be brief." });
        }

        // The application was started again: what the conversation was told is known by its state alone.
        AgentTurnResponse second;
        await using (var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions()))
        {
            second = await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two")], first) with { DeveloperInstructions = "Be brief." });
            Assert.IsNotNull(cli.Last.ResumedSessionId);
            Assert.AreEqual("two", ClaudeCodeFakeProcess.UserText(cli.Last.UserMessages.Single()));
        }

        await using (var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions()))
        {
            await ExecuteAsync(
                executor,
                CreateRequest([User("one"), first.AssistantMessage, User("two"), second.AssistantMessage, User("three")], second) with { DeveloperInstructions = "Plan only." });

            // Without the text the conversation was given, all the instructions are given again.
            var sent = ClaudeCodeFakeProcess.UserText(cli.Last.UserMessages.Single());
            StringAssert.StartsWith(sent, "<codealta_instructions_update>");
            StringAssert.Contains(sent, "replaces all the instructions of CodeAlta");
            StringAssert.Contains(sent, "driven by CodeAlta");
            StringAssert.Contains(sent, "Plan only.");
            StringAssert.EndsWith(sent, "three");
        }
    }

    [TestMethod]
    public async Task InstructionsThatChangeDuringARun_WaitForTheNextPrompt()
    {
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = static (process, user) =>
        {
            process.EmitInit();
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Read", new JsonObject { ["file_path"] = "a.txt" })));
            process.EmitToolResult("toolu_1", "content");
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("done")));
            process.EmitResult("done", user);
            return Task.CompletedTask;
        };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]) with { DeveloperInstructions = "Be brief." });
        var call = first.AssistantMessage.Parts.OfType<AgentMessagePart.ToolCall>().Single();
        var toolMessage = new AgentConversationMessage(
            AgentConversationRole.Tool,
            [new AgentMessagePart.ToolResult(call.CallId, new AgentToolResult(true, [new AgentToolResultItem.Text("content")]))]);

        // The CLI is in the middle of its turn: nothing is sent to it for instructions only the next prompt needs.
        var second = await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, toolMessage], first) with { DeveloperInstructions = "Changed meanwhile." });

        Assert.AreEqual(1, cli.Processes.Count);
        Assert.AreEqual(1, cli.Last.UserMessages.Count);
        Assert.AreEqual("done", second.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    public async Task ResultWithoutTheMessagesOfTheTurn_StillEndsTheTurn()
    {
        // A CLI that predates the message lifecycle does not name the user messages a result answers.
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = static (process, _) =>
        {
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.TextBlock("plain")));
            process.Emit(new JsonObject { ["type"] = "result", ["subtype"] = "success", ["is_error"] = false, ["result"] = "plain", ["session_id"] = process.SessionId });
            return Task.CompletedTask;
        };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());

        var response = await ExecuteAsync(executor, CreateRequest([User("one")]));

        Assert.AreEqual("plain", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        Assert.IsFalse(response.RequiresProviderFollowUp);
    }

    [TestMethod]
    public async Task OutputOfACommandOfTheCli_IsTheAnswer()
    {
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = static (process, user) =>
        {
            // `/context` and similar commands write no assistant message.
            process.EmitResult("Context: 12% used", user);
            return Task.CompletedTask;
        };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());

        var response = await ExecuteAsync(executor, CreateRequest([User("/context")]));

        Assert.AreEqual("Context: 12% used", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
    }

    [TestMethod]
    public async Task TheTwoWindowsOfThePlan_AreReportedTogether_WhenTheCliSendsThem()
    {
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = static (process, user) =>
        {
            process.EmitInit();
            process.EmitStreamEvent(new JsonObject { ["type"] = "message_start", ["message"] = new JsonObject { ["id"] = "msg_1" } });
            process.EmitTextStream("msg_1", 0, "an", "swer");
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.TextBlock("answer")));
            process.EmitMessageStop();
            process.Emit(new JsonObject
            {
                ["type"] = "rate_limit_event",
                ["rate_limit_info"] = new JsonObject
                {
                    ["status"] = "allowed", ["rateLimitType"] = "seven_day", ["utilization"] = 0.52, ["resetsAt"] = 1_800_500_000,
                    ["unifiedWindows"] = new JsonObject
                    {
                        ["five_hour"] = new JsonObject { ["utilization"] = 0.06, ["resetsAt"] = 1_800_000_000 },
                        ["seven_day"] = new JsonObject { ["utilization"] = 0.52, ["resetsAt"] = 1_800_500_000 },
                    },
                },
            });
            process.EmitResult("answer", user);
            return Task.CompletedTask;
        };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());

        var response = await executor.ExecuteTurnAsync(CreateRequest([User("one")]), static (_, _) => ValueTask.CompletedTask, static (_, _) => ValueTask.CompletedTask).WithinAsync(Timeout);

        // The five hours first and the week second, whichever of them is the one that limits now.
        var limits = response.Usage!.RateLimits!;
        Assert.AreEqual(new AgentRateLimitWindow(6, DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), 300), limits.Primary);
        Assert.AreEqual(new AgentRateLimitWindow(52, DateTimeOffset.FromUnixTimeSeconds(1_800_500_000), 7 * 24 * 60), limits.Secondary);
        Assert.AreEqual("seven_day", limits.Name);
    }

    [TestMethod]
    public async Task ReasoningAndLimits_AreReported()
    {
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = static (process, user) =>
        {
            process.EmitInit();
            process.EmitStreamEvent(new JsonObject { ["type"] = "message_start", ["message"] = new JsonObject { ["id"] = "msg_1" } });
            process.EmitStreamEvent(new JsonObject { ["type"] = "content_block_start", ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "thinking" } });
            process.EmitStreamEvent(new JsonObject { ["type"] = "content_block_delta", ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "thinking_delta", ["thinking"] = "let me see" } });
            process.EmitAssistant("msg_1", new JsonArray(new JsonObject { ["type"] = "thinking", ["thinking"] = "let me see", ["signature"] = "sig" }));
            process.EmitTextStream("msg_1", 1, "an", "swer");
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.TextBlock("answer")));
            process.EmitMessageStop();
            process.Emit(new JsonObject
            {
                ["type"] = "rate_limit_event",
                ["rate_limit_info"] = new JsonObject { ["status"] = "allowed_warning", ["rateLimitType"] = "five_hour", ["utilization"] = 0.91, ["resetsAt"] = 1_800_000_000 },
            });
            process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "api_retry", ["attempt"] = 1, ["max_retries"] = 10, ["retry_delay_ms"] = 1500, ["error"] = "server_error" });
            process.EmitResult("answer", user);
            return Task.CompletedTask;
        };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var deltas = new List<AgentTurnDelta>();
        var updates = new List<AgentTurnSessionUpdate>();

        var response = await executor.ExecuteTurnAsync(
            CreateRequest([User("one")]),
            (delta, _) =>
            {
                deltas.Add(delta);
                return ValueTask.CompletedTask;
            },
            (update, _) =>
            {
                updates.Add(update);
                return ValueTask.CompletedTask;
            }).WithinAsync(Timeout);

        var reasoning = response.AssistantMessage.Parts.OfType<AgentMessagePart.Reasoning>().Single();
        Assert.AreEqual("let me see", reasoning.Value);
        Assert.IsNull(reasoning.ProtectedData, "The signature belongs to the conversation of the CLI.");
        Assert.AreEqual("answer", response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Single().Value);
        CollectionAssert.AreEqual(new[] { AgentContentKind.Reasoning, AgentContentKind.Assistant, AgentContentKind.Assistant }, deltas.Select(static delta => delta.Kind).ToArray());
        CollectionAssert.AreEqual(response.AssistantPartContentIds!.ToArray(), new[] { deltas[0].ContentId, deltas[1].ContentId });

        Assert.AreEqual(91, response.Usage!.RateLimits!.Primary!.UsedPercent);
        Assert.AreEqual(300, response.Usage.RateLimits.Primary.WindowDurationMinutes, "A window the CLI names says how long it is.");
        Assert.IsNull(response.Usage.RateLimits.Secondary);
        Assert.AreEqual(0.01, response.Usage.LastOperation!.Cost);
        // The input holds what was read from and written to the cache with the 100 tokens that were not cached, as
        // for every provider.
        Assert.AreEqual(2400, response.Usage.LastOperation.InputTokens);
        Assert.AreEqual(new AgentInputTokenUsage(2400, 100, 2000, 300), AgentInputTokenUsage.From(response.Usage.LastOperation));
        Assert.AreEqual(2000, response.Usage.LastOperation.CacheReadTokens);
        Assert.AreEqual(300, response.Usage.LastOperation.CacheWriteTokens);
        Assert.AreEqual(2000, response.Usage.LastOperation.CachedInputTokens);
        Assert.AreEqual(12, response.Usage.LastOperation.OutputTokens);
        Assert.AreEqual(2412, response.Usage.Window!.CurrentTokens);
        Assert.IsTrue(updates.Any(static update => update.Kind == AgentSessionUpdateKind.Warning && update.Message.Contains("nearly reached", StringComparison.Ordinal)));
        Assert.IsTrue(updates.Any(static update => update.Kind == AgentSessionUpdateKind.Reconnecting && update.Message.Contains("retry 1/10", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task PromptCache_ExpiresAfterTheLifetimeTheRequestWroteItFor()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());

        // Claude Code writes the cache for an hour.
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]));
        AssertCacheLifetime(TimeSpan.FromHours(1), first.Usage!);

        // A request that wrote it for five minutes keeps it five minutes.
        cli.OnUserMessage = static (process, user) =>
        {
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("two")), usage: CacheUsage(read: 2000, write: 300, write1h: 0, write5m: 300));
            process.EmitResult("two", user);
            return Task.CompletedTask;
        };
        var second = await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two")], first));
        AssertCacheLifetime(TimeSpan.FromMinutes(5), second.Usage!);

        // A request that only read it refreshes it for the lifetime it was written for.
        cli.OnUserMessage = static (process, user) =>
        {
            process.EmitAssistant("msg_3", new JsonArray(ClaudeCodeFakeProcess.TextBlock("three")), usage: CacheUsage(read: 2300, write: 0, write1h: 0, write5m: 0));
            process.EmitResult("three", user);
            return Task.CompletedTask;
        };
        var third = await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two"), second.AssistantMessage, User("three")], second));
        AssertCacheLifetime(TimeSpan.FromMinutes(5), third.Usage!);

        // A request that neither read nor wrote it has no cache.
        cli.OnUserMessage = static (process, user) =>
        {
            process.EmitAssistant("msg_4", new JsonArray(ClaudeCodeFakeProcess.TextBlock("four")), usage: new JsonObject { ["input_tokens"] = 40, ["output_tokens"] = 1 });
            process.EmitResult("four", user);
            return Task.CompletedTask;
        };
        var fourth = await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two"), second.AssistantMessage, User("three"), third.AssistantMessage, User("four")], third));
        Assert.IsNull(fourth.Usage!.PromptCacheExpiresAt);
    }

    [TestMethod]
    public async Task PromptCache_OfOnlyTotalsLastsTheHourOfClaudeCode()
    {
        var cli = new ClaudeCodeFakeCli();
        cli.OnUserMessage = static (process, user) =>
        {
            // A subagent caches another prefix, for five minutes: that is not the cache of the session.
            process.EmitAssistant("msg_sub", new JsonArray(ClaudeCodeFakeProcess.TextBlock("sub")), parentToolUseId: "toolu_task", usage: CacheUsage(read: 0, write: 500, write1h: 0, write5m: 500));
            process.EmitAssistant("msg_1", new JsonArray(ClaudeCodeFakeProcess.TextBlock("one")), usage: new JsonObject
            {
                ["input_tokens"] = 100,
                ["cache_read_input_tokens"] = 2000,
                ["cache_creation_input_tokens"] = 300,
                ["output_tokens"] = 1,
            });
            process.EmitResult("one", user);
            return Task.CompletedTask;
        };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());

        var response = await ExecuteAsync(executor, CreateRequest([User("one")]));

        AssertCacheLifetime(TimeSpan.FromHours(1), response.Usage!);
    }

    [TestMethod]
    public async Task SignIn_ItsEndIsInTheUsage_AndASessionWarnsOnceInItsLastDays()
    {
        var weeksAway = DateTimeOffset.UtcNow.AddDays(30);
        var cli = new ClaudeCodeFakeCli { CredentialExpiresAt = weeksAway.ToString("O", System.Globalization.CultureInfo.InvariantCulture) };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var updates = new List<AgentTurnSessionUpdate>();
        Task<AgentTurnResponse> Run(AgentTurnRequest request) => executor.ExecuteTurnAsync(
            request,
            static (_, _) => ValueTask.CompletedTask,
            (update, _) =>
            {
                updates.Add(update);
                return ValueTask.CompletedTask;
            }).WithinAsync(Timeout);

        // Weeks away: the usage says it, nothing warns.
        var first = await Run(CreateRequest([User("one")]));
        Assert.AreEqual(weeksAway, first.Usage!.SignInExpiresAt);
        Assert.IsFalse(updates.Any(static update => update.Message?.Contains("sign-in", StringComparison.Ordinal) == true));

        // In its last days: one warning, which says how to sign in again; the next turn does not repeat it.
        var soon = DateTimeOffset.UtcNow.AddHours(30);
        cli.CredentialExpiresAt = soon.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var second = await Run(CreateRequest([User("one"), first.AssistantMessage, User("two")], first));
        var third = await Run(CreateRequest([User("one"), first.AssistantMessage, User("two"), second.AssistantMessage, User("three")], second));

        var warning = updates.Single(static update => update.Kind == AgentSessionUpdateKind.Warning && update.Message?.Contains("sign-in", StringComparison.Ordinal) == true);
        StringAssert.Contains(warning.Message, "ends in 29 hours");
        StringAssert.Contains(warning.Message, "/login");
        Assert.AreEqual(soon, third.Usage!.SignInExpiresAt);

        // A CLI that does not say it (an API key, an older CLI): the usage says nothing of it.
        cli.CredentialExpiresAt = null;
        var fourth = await Run(CreateRequest([User("one"), first.AssistantMessage, User("two"), second.AssistantMessage, User("three"), third.AssistantMessage, User("four")], third));
        Assert.IsNull(fourth.Usage!.SignInExpiresAt);
    }

    [TestMethod]
    public void SignIn_TheMessageOfItsEnd_SaysWhenAndHow()
    {
        var options = new ClaudeCodeFakeCli().CreateOptions();
        var end = new DateTimeOffset(2026, 11, 24, 3, 1, 0, TimeSpan.Zero);
        StringAssert.Contains(ClaudeCodeSession.SignInEndMessage(options, end, TimeSpan.FromDays(2.5)), "ends in 2 days");
        StringAssert.Contains(ClaudeCodeSession.SignInEndMessage(options, end, TimeSpan.FromMinutes(20)), "ends in 20 minutes");
        StringAssert.Contains(ClaudeCodeSession.SignInEndMessage(options, end, TimeSpan.FromMinutes(-5)), "ended on");
    }

    private static JsonObject CacheUsage(long read, long write, long write1h, long write5m) => new()
    {
        ["input_tokens"] = 10,
        ["cache_read_input_tokens"] = read,
        ["cache_creation_input_tokens"] = write,
        ["cache_creation"] = new JsonObject { ["ephemeral_1h_input_tokens"] = write1h, ["ephemeral_5m_input_tokens"] = write5m },
        ["output_tokens"] = 1,
    };

    // The expiry is taken when the message ends, the time of the usage just after it.
    private static void AssertCacheLifetime(TimeSpan lifetime, AgentSessionUsage usage)
    {
        var expiresAt = usage.PromptCacheExpiresAt ?? throw new AssertFailedException("The usage has no expiry of the prompt cache.");
        var left = expiresAt - usage.UpdatedAt;
        Assert.IsTrue(left <= lifetime && left > lifetime - TimeSpan.FromSeconds(30), $"Expected about {lifetime}, got {left}.");
    }

    [TestMethod]
    public async Task CostOfATurn_IsReportedOnceWithItsAnswer()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var first = await ExecuteAsync(executor, CreateRequest([User("one")]));
        Assert.AreEqual(0.01, first.Usage!.LastOperation!.Cost);
        Assert.AreEqual(42, first.Usage.LastOperation.DurationMs);

        // The first request of the next turn calls a tool: the turn has no cost yet.
        cli.OnUserMessage = static (process, _) =>
        {
            process.EmitAssistant("msg_2", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_1", "Bash", new JsonObject { ["command"] = "ls" })));
            process.EmitMessageStop("tool_use");
            return Task.CompletedTask;
        };
        var second = await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two")], first));

        Assert.IsInstanceOfType<AgentMessagePart.ToolCall>(second.AssistantMessage.Parts.Single());
        Assert.IsNull(second.Usage!.LastOperation!.Cost);
        Assert.IsNull(second.Usage.LastOperation.DurationMs);
    }

    [TestMethod]
    public async Task CostOfATurn_IsWhatTheConversationCostSinceTheTurnBefore()
    {
        // The CLI reports the cost of the whole conversation with each result, also after it resumed it.
        var cli = new ClaudeCodeFakeCli();
        AgentTurnResponse first, second, third;
        await using (var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions()))
        {
            first = await ExecuteAsync(executor, CreateRequest([User("one")]));
            second = await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two")], first));
        }

        Assert.AreEqual(0.01, first.Usage!.LastOperation!.Cost!.Value, 1e-9);
        Assert.AreEqual(0.01, second.Usage!.LastOperation!.Cost!.Value, 1e-9, "Not the 0.02 the conversation cost so far.");

        // The application was started again: the total the turn is counted from is in the state of the session.
        await using (var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions()))
        {
            third = await ExecuteAsync(executor, CreateRequest([User("one"), first.AssistantMessage, User("two"), second.AssistantMessage, User("three")], second));
        }

        Assert.IsNotNull(cli.Last.ResumedSessionId);
        Assert.AreEqual(0.01, third.Usage!.LastOperation!.Cost!.Value, 1e-9);

        // A session saved before that total was kept: its next turn has no cost rather than the cost of all of them.
        var legacy = JsonNode.Parse(third.ProviderState!.Value.GetRawText())!.AsObject();
        Assert.IsTrue(legacy.Remove("cost"));
        var saved = third with { ProviderState = JsonDocument.Parse(legacy.ToJsonString()).RootElement.Clone() };
        await using (var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions()))
        {
            var conversation = new List<AgentConversationMessage> { User("one"), first.AssistantMessage, User("two"), second.AssistantMessage, User("three"), third.AssistantMessage, User("four") };
            var fourth = await ExecuteAsync(executor, CreateRequest(conversation, saved));
            Assert.IsNull(fourth.Usage!.LastOperation!.Cost);

            conversation.AddRange([fourth.AssistantMessage, User("five")]);
            var fifth = await ExecuteAsync(executor, CreateRequest(conversation, fourth));
            Assert.AreEqual(0.01, fifth.Usage!.LastOperation!.Cost!.Value, 1e-9);
        }
    }

    [TestMethod]
    public async Task ContextWindow_IsTheOneOfTheModelThatAnswered()
    {
        // A result names every model the conversation used, a subagent's included, whatever the order.
        var cli = new ClaudeCodeFakeCli
        {
            ModelUsage = static () => new JsonObject
            {
                ["claude-test-1"] = new JsonObject { ["contextWindow"] = 200000 },
                ["claude-other-9"] = new JsonObject { ["contextWindow"] = 1000000 },
            },
        };
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());

        var first = await ExecuteAsync(executor, CreateRequest([User("one")]));

        Assert.AreEqual("claude-test-1", first.Usage!.LastOperation!.Model);
        Assert.AreEqual(200_000, first.Usage.Window!.TokenLimit);
    }

    [TestMethod]
    public async Task SummaryRequestOfALocalCompaction_IsRefused()
    {
        var cli = new ClaudeCodeFakeCli();
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        var request = CreateRequest([User("Summarize this conversation.")]) with { RunId = new AgentRunId("compaction-summary:1") };

        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask));

        Assert.AreEqual(0, cli.Processes.Count, "The context of a Claude Code session is the CLI's to summarize.");
    }

    [TestMethod]
    public async Task DisposedSession_StopsItsProcess()
    {
        var cli = new ClaudeCodeFakeCli();
        var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());
        await ExecuteAsync(executor, CreateRequest([User("one")]));
        await ExecuteAsync(executor, CreateRequest([User("one")]) with { SessionId = "session-2" });

        await ((IAgentProviderSessionCleanup)executor).DisposeProviderSessionAsync("session-1");

        Assert.IsTrue(cli.Processes[0].IsDisposed);
        Assert.IsFalse(cli.Processes[1].IsDisposed, "Each session has its own process.");

        await executor.DisposeAsync();
        Assert.IsTrue(cli.Processes[1].IsDisposed);
    }

    [TestMethod]
    public async Task ProcessesOfTheSessions_AreCodeAltasOwn_UntilTheyAreClosed()
    {
        var cli = new ClaudeCodeFakeCli();
        var next = 7000;
        cli.AssignProcessId = () => Interlocked.Increment(ref next);
        await using var executor = new ClaudeCodeTurnExecutor(cli.CreateOptions());

        await ExecuteAsync(executor, CreateRequest([User("one")]));

        // What the registry of live sessions of the CLI has for this process is not another process that holds the conversation.
        CollectionAssert.AreEqual(new[] { cli.Last.ProcessId!.Value }, executor.OwnProcesses.Snapshot().ToArray());
        await executor.DisposeProviderSessionAsync("session-1");
        Assert.AreEqual(0, executor.OwnProcesses.Snapshot().Count);
    }

    [TestMethod]
    public async Task ProcessesOfTheSessions_AreCodeAltasOwn_ForEveryExecutorOfTheSameProvider()
    {
        // Each attached session has a runtime of its own; the registry of live sessions is read from another one.
        var cli = new ClaudeCodeFakeCli();
        cli.AssignProcessId = static () => 7200;
        var options = cli.CreateOptions();
        await using var attached = new ClaudeCodeTurnExecutor(options);
        await using var reader = new ClaudeCodeTurnExecutor(options);

        await ExecuteAsync(attached, CreateRequest([User("one")]));
        cli.HoldConversation(7200, cli.Last.SessionId, entrypoint: "sdk-cli");

        Assert.AreEqual(ClaudeCodeSessionHoldStatus.None, reader.LiveSessions.FindHolder(cli.Last.SessionId).Status);
        await attached.DisposeProviderSessionAsync("session-1");
        Assert.AreEqual(ClaudeCodeSessionHoldStatus.Held, reader.LiveSessions.FindHolder(cli.Last.SessionId).Status,
            "Once closed, a process that still has the identifier is not CodeAlta's.");
    }

    [TestMethod]
    public async Task ProcessesOfTheSessions_AreCodeAltasOwn_AfterTheProviderIsRegisteredAgain()
    {
        // Settings saved register the provider again with new options; a session that was working keeps the runtime of
        // the former ones, while the conversation is described by a runtime of the new ones.
        var cli = new ClaudeCodeFakeCli();
        cli.AssignProcessId = static () => 7300;
        await using var registry = new ModelProviderRegistry();
        await using var attached = new ClaudeCodeTurnExecutor(cli.CreateOptions(providerProcesses: registry.ProviderProcesses));
        await using var reader = new ClaudeCodeTurnExecutor(cli.CreateOptions(providerProcesses: registry.ProviderProcesses));

        await ExecuteAsync(attached, CreateRequest([User("one")]));
        cli.HoldConversation(7300, cli.Last.SessionId, entrypoint: "sdk-cli");

        Assert.AreEqual(ClaudeCodeSessionHoldStatus.None, reader.LiveSessions.FindHolder(cli.Last.SessionId).Status);
        await attached.DisposeProviderSessionAsync("session-1");
        Assert.AreEqual(ClaudeCodeSessionHoldStatus.Held, reader.LiveSessions.FindHolder(cli.Last.SessionId).Status);
    }

    [TestMethod]
    public async Task RegistryOfLiveSessions_IsTheOneOfTheConfigurationFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-claude-config-" + Guid.NewGuid().ToString("N"));
        var options = new ClaudeCodeFakeCli().CreateOptions();
        await using var executor = new ClaudeCodeTurnExecutor(new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = options.ProviderKey,
            GetEnvironmentVariable = name => name == ClaudeCodeProjectFolders.ConfigDirectoryVariable ? root : null,
        });

        Assert.AreEqual(Path.Combine(root, "sessions"), executor.LiveSessions.RegistryFolder);
    }

    [TestMethod]
    public async Task AccountFolderOfTheProvider_IsTheOneItsRegistryAndTranscriptsAreReadFrom()
    {
        // The CLI of a provider with an account folder of its own is started with CLAUDE_CONFIG_DIR set to it: that is
        // where it writes the registry and the transcripts, not the folder of the environment.
        using var directory = TestTempDirectory.Create();
        var account = Path.Combine(directory.Path, "claude-work");
        var cli = new ClaudeCodeFakeCli { ConfigRoot = Path.Combine(directory.Path, "claude") };
        var options = cli.CreateOptions(configDirectory: account);
        await using var executor = new ClaudeCodeTurnExecutor(new ClaudeCodeModelProviderRuntimeOptions
        {
            ProviderKey = options.ProviderKey,
            ConfigDirectory = account,
            TransportFactory = cli,
            ResolveCli = options.ResolveCli,
            GetEnvironmentVariable = options.GetEnvironmentVariable,
            ProcessProbe = cli.Probe,
            IdleTimeout = TimeSpan.Zero,
        });
        Assert.AreEqual(Path.Combine(account, "sessions"), executor.LiveSessions.RegistryFolder);

        var transcript = new ClaudeCodeExternalTurnsTests.Transcript(
            Path.Combine(ClaudeCodeProjectFolders.GetProjectFolder(account, directory.Path), "c1.jsonl"), "c1", directory.Path);
        transcript.Write(
            transcript.User("u1", null, "one", "sdk-cli"),
            transcript.Assistant("a1", "u1", "msg_1", ClaudeCodeExternalTurnsTests.Text("Answer."), "sdk-cli"),
            transcript.User("u2", "a1", "From VS Code."),
            transcript.Assistant("a2", "u2", "msg_2", ClaudeCodeExternalTurnsTests.Text("Answered there.")));
        var recorded = new ClaudeCodeProviderState("c1", 1, 1, Leaf: "a1", Anchor: "a1").ToJson();
        var state = new AgentSessionState { SessionId = "session-1", ProviderState = recorded, UpdatedAt = DateTimeOffset.UtcNow };

        var read = await executor.ReadExternalTurnsAsync(state, directory.Path, CancellationToken.None).WithinAsync(Timeout);
        Assert.AreEqual(AgentExternalTurnsStatus.Read, read.Status);
        Assert.AreEqual(1, read.Turns.Count);

        // The next turn finds the transcript there, and resumes the conversation instead of starting it again.
        var request = CreateRequest([User("one"), new(AgentConversationRole.Assistant, [new AgentMessagePart.Text("Answer.")]), User("two")]) with
        {
            WorkingDirectory = directory.Path,
            State = state,
        };
        await ExecuteAsync(executor, request);
        Assert.AreEqual("c1", cli.Last.ResumedSessionId);
    }

    private static Task<AgentTurnResponse> ExecuteAsync(ClaudeCodeTurnExecutor executor, AgentTurnRequest request)
        => executor.ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask).WithinAsync(Timeout);

    private static Task<AgentPermissionDecision> AllowAsync(AgentPermissionRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));

    // What Claude Code 2.1.292 writes when a background command ends while no turn runs: it says which one, then
    // runs a turn that no user message started and whose result names none.
    private static void EmitOwnTurn(ClaudeCodeFakeProcess process)
    {
        process.Emit(new JsonObject
        {
            ["type"] = "system",
            ["subtype"] = "task_notification",
            ["task_id"] = "b1",
            ["status"] = "completed",
            ["summary"] = "Background command \"Run the tests\" completed (exit code 0)",
            ["session_id"] = process.SessionId,
        });
        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "background_tasks_changed", ["tasks"] = new JsonArray(), ["session_id"] = process.SessionId });
        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "session_state_changed", ["state"] = "running", ["session_id"] = process.SessionId });
        process.EmitAssistant("msg_bg", new JsonArray(ClaudeCodeFakeProcess.ToolUseBlock("toolu_bg", "Read", new JsonObject { ["file_path"] = "/tmp/out" })));
        process.EmitToolResult("toolu_bg", "done");
        process.EmitAssistant("msg_bg2", new JsonArray(ClaudeCodeFakeProcess.TextBlock("The background command finished.")));
        process.Emit(new JsonObject
        {
            ["type"] = "result",
            ["subtype"] = "success",
            ["is_error"] = false,
            ["result"] = "The background command finished.",
            ["session_id"] = process.SessionId,
            ["origin"] = new JsonObject { ["kind"] = "task-notification", ["producer"] = "session-task" },
        });
        process.Emit(new JsonObject { ["type"] = "system", ["subtype"] = "session_state_changed", ["state"] = "idle", ["session_id"] = process.SessionId });
    }

    private static AgentConversationMessage User(string text)
        => new(AgentConversationRole.User, [new AgentMessagePart.Text(text)]);

    private static AgentToolDefinition Tool(string name, string? group = null, bool deferred = false, bool search = false,
        AgentToolExposure exposure = AgentToolExposure.Direct, JsonElement? schema = null)
        => new(
            new AgentToolSpec(name, $"The tool {name}.", schema ?? JsonElement.Parse("""{"type":"object"}"""))
            {
                Group = group, Deferred = deferred, SearchesDeferredTools = search, Exposure = exposure,
            },
            static (_, _) => Task.FromResult(new AgentToolResult(true, [])));

    private static AgentTurnRequest CreateRequest(IReadOnlyList<AgentConversationMessage> conversation, AgentTurnResponse? previous = null)
        => new()
        {
            Provider = new ModelProviderRuntimeDescriptor
            {
                ProtocolFamily = ClaudeCodeModelProviderRuntime.ProtocolFamily,
                ProviderKey = "claude-code",
                DisplayName = "Claude Code",
                TransportKind = AgentTransportKind.ClaudeCodeCli,
            },
            ProviderId = new ModelProviderId("claude-code"),
            SessionId = "session-1",
            RunId = new AgentRunId("run-1"),
            WorkingDirectory = Path.GetTempPath(),
            Conversation = conversation,
            Tools = [],
            State = new AgentSessionState
            {
                SessionId = "session-1",
                ProviderSessionId = previous?.ProviderSessionId,
                ProviderState = previous?.ProviderState,
                UpdatedAt = DateTimeOffset.UtcNow,
            },
        };
}
