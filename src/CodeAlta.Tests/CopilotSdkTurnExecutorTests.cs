using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Copilot;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;
using CodeAlta.Plugin.CopilotSdk;
using CodeAlta.Plugins.Abstractions;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using Microsoft.Extensions.AI;

#pragma warning disable MCPSDK001 // Test the exact SDK objects supplied on both create and resume.
namespace CodeAlta.Tests;

[TestClass]
public sealed class CopilotSdkTurnExecutorTests
{
    [TestMethod]
    public async Task Probe_SpawnsStdioWithChosenAccount_AndReportsMissingRuntimeAndMissingLogin()
    {
        await using var f = new Fixture();
        var probe = await f.Runtime.ProbeAsync();
        Assert.AreEqual(ModelProviderAvailability.Ready, probe.Availability);
        CollectionAssert.AreEquivalent(new[] { "images", "codealta-tools", "system-prompt", "resume", "sandbox", "copilot-fusion" }, probe.Capabilities.Select(c => c.Id).ToArray());
        Assert.IsFalse(probe.Capabilities.Single(c => c.Id == "copilot-fusion").Supported);
        Assert.AreEqual("model", probe.Models.Single().Id);
        Assert.IsInstanceOfType<SpawnedStdioRuntimeConnection>(f.Fake.Options!.Runtime);
        var stdio = (SpawnedStdioRuntimeConnection)f.Fake.Options.Runtime!;
        Assert.IsFalse(stdio.Environment!.ContainsKey("GITHUB_TOKEN"), "A token configured in env must not override the selected CLI login.");
        Assert.AreEqual(CopilotClientMode.CodingAgent, f.Fake.Options.Mode);
        Assert.AreEqual(true, f.Fake.Options.GitHub.UseLoggedInUser);
        Assert.IsTrue(f.Fake.ClientDisposed);
        f.Fake.SignedIn = false;
        Assert.AreEqual("copilot-sdk-signed-out", (await f.Runtime.ProbeAsync()).ErrorCategory);
        File.Delete(f.Command);
        Assert.AreEqual("copilot-sdk-not-found", (await f.Runtime.ProbeAsync()).ErrorCategory);
    }

    [TestMethod]
    public async Task Probe_ClassifiesInstallAndQueryFailures_WithoutRpcDetails()
    {
        await using var f = new Fixture();
        f.Fake.StartError = new CopilotRuntimeInstallException("checksum", "Checksum mismatch.");
        Assert.AreEqual("copilot-sdk-not-found", (await f.Runtime.ProbeAsync()).ErrorCategory);
        foreach (var error in new Exception[] { new RemoteRpcException("private detail", -123, Json("\"private detail\"")), new OperationCanceledException(), new IOException("private detail") })
        {
            f.Fake.StartError = error;
            var result = await f.Runtime.ProbeAsync();
            Assert.AreEqual("copilot-sdk-unavailable", result.ErrorCategory);
            Assert.IsFalse(result.StatusMessage!.Contains("private detail", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task ModelOptions_DiscoverOnFirstChange_PersistAcrossRuntimeReload_AndValidateOfferedValues()
    {
        await using var f = new Fixture();
        f.Fake.Models = CopilotSdkModelsTests.RoutingCatalog();
        var options = (IModelProviderModelOptions)f.Runtime;
        Assert.AreEqual("high", (await options.SetModelOptionAsync("fusion", "fusion_tier", "high"))!.Options!.Single().Value);
        Assert.AreEqual("fast", (await options.SetModelOptionAsync("auto", "auto_tier", "fast"))!.Options!.Single().Value);
        Assert.AreEqual("high", (await f.Runtime.ListModelsAsync(f.Runtime.RuntimeDescriptor)).Single(m => m.Id == "fusion").Options!.Single().Value);
        Assert.IsNull(await options.SetModelOptionAsync("missing", "fusion_tier", "max"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => options.SetModelOptionAsync("auto", "fusion_tier", "max"));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => options.SetModelOptionAsync("auto", "auto_tier", "hidden"));
        await using var reloaded = f.NewRuntime();
        var probe = await reloaded.ProbeAsync();
        Assert.IsTrue(probe.Capabilities.Single(c => c.Id == "copilot-fusion").Supported);
        Assert.AreEqual("high", probe.Models.Single(m => m.Id == "fusion").Options!.Single().Value);
        Assert.AreEqual("fast", probe.Models.Single(m => m.Id == "auto").Options!.Single().Value);
        var path = Directory.GetFiles(f.Request.WorkingDirectory!, "model-options*.json", SearchOption.AllDirectories).Single();
        File.WriteAllText(path, "not JSON");
        Assert.AreEqual("standard", (await reloaded.ProbeAsync()).Models.Single(m => m.Id == "fusion").Options!.Single().Value);
    }

    [TestMethod]
    [DataRow("fusion", "fusion_tier", "high")]
    [DataRow("auto", "auto_tier", "new-ID")]
    [DataRow("auto", "auto_tier", "default")]
    public async Task Routing_OnCreateAndResume_AppliesOnlyTheRequestedTier(string model, string optionId, string value)
    {
        await using var f = new Fixture();
        f.Request = f.Request with { ModelId = model.ToUpperInvariant(), ModelInfo = new(model, model) { Options = [new(optionId, "Tier", [new(value)], value)] } };
        await f.NextAsync();
        Assert.IsInstanceOfType<CreateSessionOptions>(f.Fake.Config);
        AssertRouting();
        Assert.IsEmpty(f.Fake.AutoChanges);
        await f.Executor.DisposeProviderSessionAsync("session");
        f.Request = f.Request with { Conversation = [.. f.Request.Conversation, User("resume")] };
        await f.NextAsync();
        Assert.IsInstanceOfType<ResumeSessionOptions>(f.Fake.Config);
        AssertRouting();
        CollectionAssert.AreEqual(value == "default" ? new AutoTier?[] { null } : [], f.Fake.AutoChanges.ToArray());

        void AssertRouting()
        {
            Assert.AreEqual(model == "fusion" ? value : null, f.Fake.Config!.GitHub.Capi?.FusionTier?.Value);
            Assert.AreEqual(model == "auto" && value != "default" ? value : null, f.Fake.Config.GitHub.Capi?.AutoTier?.Value);
            Assert.IsNull(f.Fake.Messages[^1].ResponseSchema);
        }
    }

    [TestMethod]
    public async Task RoutingEvents_ReportModelsAndPhases_WarnWithoutFailingOrDoubleBilling()
    {
        await using var f = new Fixture();
        var usage = new FusionPhaseUsage { CachedTokens = 0, InputTokens = 20, OutputTokens = 10, RequestCount = 1, TotalNanoAiu = 500_000_000 };
        f.Fake.Script = (_, _) =>
        {
            f.Fake.Emit(new SessionModelChangeEvent { Data = new() { PreviousModel = "auto", NewModel = "auto", AutoTier = new("balance") } });
            f.Fake.Emit(new SessionFusionResolvedEvent { Data = new()
            {
                FusionId = "f", TurnId = "t", ContractVersion = 1, SyntheticModel = "fusion", Pattern = FusionPattern.Critique, Policy = "test",
                PrimaryModel = "writer", FallbackModel = "writer", FollowUpModel = "writer", Critics = [new() { PhaseId = "c", Model = "reviewer" }],
            } });
            f.Fake.Emit(new AssistantFusionPhaseStartedEvent { Data = new()
            {
                FusionId = "f", PhaseId = "p", PhaseKind = FusionPhaseKind.Primary, Role = "writer", Model = "writer", Pattern = FusionPattern.Critique, ConversationScope = FusionConversationScope.Root,
            } });
            f.Fake.Emit(new AssistantFusionPhaseCompletedEvent { Data = new()
            {
                FusionId = "f", PhaseId = "p", PhaseKind = FusionPhaseKind.Primary, Role = "writer", Model = "writer", ConversationScope = FusionConversationScope.Root,
                Status = FusionPhaseStatus.Succeeded, Content = "internal draft", DurationMs = 2, Usage = usage,
            } });
            f.Fake.Emit(new AssistantFusionPhaseFailedEvent { Data = new()
            {
                FusionId = "f", PhaseId = "c", PhaseKind = FusionPhaseKind.Critic, Role = "critic", Model = "reviewer", ConversationScope = FusionConversationScope.Review,
                Status = FusionPhaseStatus.Failed, Reason = "timeout", DurationMs = 2, Usage = usage,
            } });
            f.Fake.Emit(new SessionFusionCompletedEvent { Data = new()
            {
                FusionId = "f", TurnId = "t", CommitId = "commit", SyntheticModel = "fusion", FollowUpModel = "writer", Pattern = FusionPattern.Critique, Outcome = "fallback",
                DegradedReason = "no review", DurationMs = 4, CachedTokens = 0, InputTokens = 20, OutputTokens = 10, PhaseCount = 2, RequestCount = 2, TotalNanoAiu = 500_000_000,
            } });
            f.Fake.Emit(new SessionAutoTierSwitchFailedEvent { Data = new() { RequestedAutoTier = new("fast"), Reason = AutoTierSwitchFailureReason.PolicyRejected } });
            f.Fake.Emit(new AssistantUsageEvent { Data = new() { Model = "writer", Cost = 2, CopilotUsage = new() { TotalNanoAiu = 500_000_000 } } });
            f.Fake.Emit(new AssistantMessageEvent { Data = new() { MessageId = "m", Content = "result" } });
            return Task.CompletedTask;
        };
        var reply = await f.NextAsync();
        var operation = reply.Usage!.LastOperation!;
        Assert.AreEqual(("writer", .5, "AI credits"), (operation.Model, operation.Cost, operation.CostUnit));
        Assert.AreEqual("result", ((AgentMessagePart.Text)reply.AssistantMessage.Parts.Single()).Value);
        CollectionAssert.AreEqual(new[]
        {
            "Copilot model: auto (routing: balance).", "Copilot Fusion primary: writer; critics: reviewer.",
            "Fusion primary started (writer).", "Fusion primary completed (writer).",
        }, f.Updates.Where(u => u.Kind == AgentSessionUpdateKind.Info).Select(u => u.Message).ToArray());
        CollectionAssert.AreEqual(new[]
        {
            "Fusion critic failed (reviewer): timeout.", "Copilot Fusion degraded: no review.", "Copilot could not switch routing to fast: policy_rejected.",
        }, f.Updates.Where(u => u.Kind == AgentSessionUpdateKind.Warning).Select(u => u.Message).ToArray());
    }

    [TestMethod]
    public async Task Routing_OnAnOpenSession_SwitchesModelAndTierTogether_OrJustTheTier()
    {
        await using var f = new Fixture();
        f.Fake.Models = CopilotSdkModelsTests.RoutingCatalog();
        await f.Runtime.ProbeAsync();
        f.Request = f.Request with { ModelId = "fusion" };
        await f.NextAsync();
        Assert.AreEqual(FusionTier.Standard, f.Fake.Config!.GitHub.Capi!.FusionTier);
        await using var picker = f.NewRuntime();
        await picker.SetModelOptionAsync("fusion", "fusion_tier", "max");
        await f.NextAsync();
        CollectionAssert.AreEqual(new[] { FusionTier.Max }, f.Fake.FusionChanges.ToArray());
        Assert.IsEmpty(f.Fake.ModelChanges);
        f.Request = f.Request with { ReasoningEffort = AgentReasoningEffort.High };
        await f.NextAsync();
        var change = f.Fake.ModelChanges.Single();
        Assert.AreEqual(("fusion", "high", FusionTier.Max), (change.Model, change.Options.ReasoningEffort, change.Options.FusionTier));
        Assert.IsNull(change.Options.AutoTier);
        Assert.IsFalse(change.Options.ResetAutoTier);

        await picker.SetModelOptionAsync("auto", "auto_tier", "new-ID");
        f.Request = f.Request with { ModelId = "auto" };
        await f.NextAsync();
        change = f.Fake.ModelChanges[^1];
        Assert.AreEqual(("auto", "new-ID"), (change.Model, change.Options.AutoTier?.Value));
        Assert.IsNull(change.Options.FusionTier);
        Assert.IsFalse(change.Options.ResetAutoTier);
        await picker.SetModelOptionAsync("auto", "auto_tier", "fast");
        await f.NextAsync();
        await picker.SetModelOptionAsync("auto", "auto_tier", "default");
        await f.NextAsync();
        await f.NextAsync(); // No redundant switch on an unchanged preference.
        CollectionAssert.AreEqual(new AutoTier?[] { new AutoTier("fast"), null }, f.Fake.AutoChanges.ToArray());
        Assert.HasCount(2, f.Fake.ModelChanges);
        f.Request = f.Request with { ReasoningEffort = null };
        await f.NextAsync();
        Assert.IsTrue(f.Fake.ModelChanges[^1].Options.ResetAutoTier);
        Assert.IsNull(f.Fake.ModelChanges[^1].Options.AutoTier);
        f.Request = f.Request with { ModelId = "fusion" };
        await f.NextAsync();
        Assert.AreEqual(FusionTier.Max, f.Fake.ModelChanges[^1].Options.FusionTier);
    }

    [TestMethod]
    public async Task Stream_UsesDeltasAndFinalFallbacksOnlyOnce_ProjectsRealToolProgressAndUsage()
    {
        await using var f = new Fixture();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Fake.Script = async (_, ct) =>
        {
            f.Fake.Emit(new AssistantReasoningDeltaEvent { Data = new() { ReasoningId = "r", DeltaContent = "think" } });
            f.Fake.Emit(new AssistantReasoningEvent { Data = new() { ReasoningId = "r", Content = "think" } });
            f.Fake.Emit(new AssistantMessageDeltaEvent { Data = new() { MessageId = "m", DeltaContent = "first" } });
            f.Fake.Emit(new AssistantMessageEvent { Data = new() { MessageId = "m", Content = "first" } });
            f.Fake.Emit(new SessionIdleEvent { Data = new() }); // A stale idle doesn't close the correlated send.
            f.Fake.Emit(new ToolExecutionStartEvent { Data = new() { ToolCallId = "s", ToolName = "bash", Arguments = Json("{\"command\":\"echo hello\"}") } });
            await release.Task.WaitAsync(ct);
            f.Fake.Emit(new ToolShellOutputEvent { Data = new() { ToolCallId = "s", Sequence = 1, Text = "hello" } });
            f.Fake.Emit(new ToolExecutionProgressEvent { Data = new() { ToolCallId = "s", ProgressMessage = "done" } });
            f.Fake.Emit(new ToolExecutionCompleteEvent { Data = new() { ToolCallId = "s", Success = true, Result = new() { Content = "ok" } } });
            f.Fake.Emit(new AssistantUsageEvent { Data = new() { Model = "model", InputTokens = 40, CacheReadTokens = 10, OutputTokens = 3, CopilotUsage = new() { TotalNanoAiu = 500_000_000 } } });
            f.Fake.Emit(new SessionUsageInfoEvent { Data = new() { CurrentTokens = 66, MessagesLength = 2, TokenLimit = 4000 } });
            f.Fake.Emit(new SessionCompactionStartEvent { Data = new() });
            f.Fake.Emit(new SessionCompactionCompleteEvent { Data = new() { Success = true } });
            f.Fake.Emit(new AssistantMessageEvent { Data = new() { MessageId = "final", Content = "last" } });
        };
        var segment = await f.NextAsync();
        var call = (AgentMessagePart.ToolCall)segment.AssistantMessage.Parts[^1];
        Assert.AreEqual("shell_command", call.Name);
        Assert.AreEqual("echo hello", call.Arguments.GetProperty("command").GetString());
        CollectionAssert.AreEqual(new[] { "think", "first" }, f.Deltas.Select(d => d.Text).ToArray());
        var progress = new List<string>();
        var definition = f.Executor.ResolveTool("session", call, null)!;
        var result = definition.Handler(new(f.Request.ProviderId, "session", call.CallId, call.Name, call.Arguments) { Progress = (p, _) => { progress.Add(p.Delta); return ValueTask.CompletedTask; } }, f.Timeout);
        release.SetResult();
        f.AppendResult(call, await result.WaitAsync(f.Timeout));
        var end = await f.NextAsync();
        CollectionAssert.AreEqual(new[] { "hello", "done" }, progress);
        Assert.AreEqual("last", ((AgentMessagePart.Text)end.AssistantMessage.Parts.Single()).Value);
        Assert.AreEqual((40L, 10L, 3L, .5), (end.Usage!.LastOperation!.InputTokens, end.Usage.LastOperation.CacheReadTokens, end.Usage.LastOperation.OutputTokens, end.Usage.LastOperation.Cost));
        Assert.AreEqual(66, end.Usage.Window!.CurrentTokens);
        Assert.IsTrue(f.Updates.Any(s => s.Message.Contains("Compacted", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task NativeInvocation_RoundTripsHostResultAndUpdatesToolsBeforeCopilotContinues()
    {
        await using var f = new Fixture();
        var alta = Tool("alta");
        f.Request = f.Request with { Tools = [Tool("read_file"), alta, ExposureTools.Lookup], DisabledTools = new HashSet<string> { "shell_command" } };
        f.Fake.Script = async (_, ct) =>
        {
            var options = f.Fake.Config!;
            var wrapped = (AIFunction)options.Tools.Definitions!.Single();
            Assert.AreEqual("alta", wrapped.Name);
            Assert.AreEqual(true, wrapped.AdditionalProperties["skip_permission"]);
            Assert.IsTrue(JsonElement.DeepEquals(alta.Spec.InputSchema, wrapped.JsonSchema));
            Assert.Contains("builtin:task", options.Tools.ExcludedTools!);
            Assert.Contains("builtin:bash", options.Tools.ExcludedTools!);
            var result = (ToolResultAIContent)(await wrapped.InvokeAsync(new() { Context = new Dictionary<object, object?> { [typeof(ToolInvocation)] = new ToolInvocation { SessionId = "sdk", ToolName = "alta", ToolCallId = "tool1", Arguments = Json("{\"command\":\"activate\"}") } } }, ct))!;
            Assert.AreEqual("activated", result.Result.TextResultForLlm);
            var image = result.Result.BinaryResultsForLlm!.Single();
            Assert.AreEqual((ToolBinaryResultType.Image, "image/png", "AQID"), (image.Type, image.MimeType, image.Data));
            Assert.Contains("browser_click", f.Fake.Updates.Single().Select(t => t.Name));
        };
        var first = await f.NextAsync();
        var call = (AgentMessagePart.ToolCall)first.AssistantMessage.Parts.Single();
        Assert.AreEqual(("tool1", "alta", "activate"), (call.CallId, call.Name, call.Arguments.GetProperty("command").GetString()));
        var registered = f.Executor.ResolveTool("session", call, alta) ?? alta;
        f.AppendResult(call, await registered.Handler(new(f.Request.ProviderId, "session", call.CallId, call.Name, call.Arguments), f.Timeout));
        f.Request = f.Request with { Tools = [alta, Tool("browser_click")], Conversation = [.. f.Request.Conversation, User("also verify it")] };
        await f.NextAsync();
        Assert.AreEqual(("immediate", "also verify it"), (f.Fake.Messages[^1].Mode, f.Fake.Messages[^1].Prompt));
    }

    [TestMethod]
    public async Task BridgedExec_DiscoversAndCallsScriptToolsWithoutExposingThemToCopilot()
    {
        await using var f = new Fixture();
        await using var tools = new ExposureTools(f.Request.WorkingDirectory!);
        string? text = null;
        f.Fake.Script = async (_, ct) =>
        {
            var exec = (AIFunction)f.Fake.Config!.Tools.Definitions!.Single();
            Assert.AreEqual("exec", exec.Name);
            var call = new ToolInvocation
            {
                SessionId = "sdk", ToolName = "exec", ToolCallId = "tool1",
                Arguments = JsonSerializer.SerializeToElement(new { code = ExposureTools.Script }),
            };
            var result = (ToolResultAIContent)(await exec.InvokeAsync(new()
            {
                Context = new Dictionary<object, object?> { [typeof(ToolInvocation)] = call },
            }, ct))!;
            text = result.Result.TextResultForLlm;
            f.Fake.Emit(new AssistantMessageEvent { Data = new() { MessageId = "answer", Content = "done" } });
        };

        await tools.SendAsync(f.Runtime, [tools.Exec, ExposureTools.Lookup]);

        StringAssert.Contains(text, "found through exec");
    }

    [TestMethod]
    public async Task Resume_RebindsCallbacksAndToken_ChangesInstructionsWithoutShowingThemAsUserInput()
    {
        await using var f = new Fixture(token: true);
        f.Request = f.Request with { Tools = [Tool("alta")], Conversation = [new(AgentConversationRole.User, [new AgentMessagePart.Text("hello"), new AgentMessagePart.Data("AQID", "image/png", "photo")])] };
        await f.NextAsync();
        var first = f.Fake.Config!;
        Assert.IsInstanceOfType<CreateSessionOptions>(first);
        Assert.AreEqual(SystemMessageMode.Append, first.SystemMessage!.Mode);
        Assert.IsTrue(first.Instructions.SkipCustomInstructions);
        Assert.IsTrue(first.Events.Streaming);
        Assert.AreEqual("AQID", ((AttachmentBlob)f.Fake.Messages.Single().Attachments!.Single()).Data);
        Assert.AreEqual(false, f.Fake.Options!.GitHub.UseLoggedInUser);
        Assert.AreEqual("test-token", f.Fake.Options.GitHub.Token);
        await f.Executor.DisposeProviderSessionAsync("session");
        f.Request = f.Request with { DeveloperInstructions = "Use fewer words.", Conversation = [User("continue")],
            EarlierConversation = new(f.Request.State, _ => throw new AssertFailedException("A native resume should not load the earlier journal.")) };
        await f.NextAsync();
        Assert.IsInstanceOfType<ResumeSessionOptions>(f.Fake.Config);
        Assert.AreEqual("sdk", f.Fake.ResumeId);
        var resume = f.Fake.Config!;
        Assert.IsNotNull(resume.Permissions.OnRequest);
        Assert.IsNotNull(resume.Hooks.Handlers!.OnPreToolUse);
        Assert.IsNotNull(resume.Hooks.Handlers.OnPostToolUse);
        Assert.IsNotNull(resume.Hooks.Handlers.OnPostToolUseFailure);
        Assert.AreEqual("alta", resume.Tools.Definitions!.Single().Name);
        var refreshed = await resume.GitHub.TokenProvider!(new() { Host = "github.com", Reason = GitHubTokenRequestReason.Initial });
        Assert.AreEqual(28800, refreshed.Token!.ExpiresIn);
        Assert.AreEqual("test-token", refreshed.Token.AccessToken);
        Assert.AreEqual("continue", f.Fake.Messages[^1].DisplayPrompt);
        StringAssert.Contains(f.Fake.Messages[^1].Prompt, "Use fewer words.");
        StringAssert.Contains(f.Fake.Messages[^1].Prompt, "<codealta_instructions_update>");
        Assert.IsTrue((await f.Executor.CompactAsync(f.Request, f.Timeout)).Success);
    }

    [TestMethod]
    [DataRow("default", "manual")]
    [DataRow("acceptEdits", "manual")]
    [DataRow("assisted", "assisted")]
    [DataRow("bypassPermissions", "allow-all")]
    public async Task PermissionMode_IsAppliedOnCreateResumeAndLiveChange(string mode, string sdk)
    {
        await using var f = new Fixture();
        f.Request = f.Request with { PermissionMode = mode };
        await f.NextAsync();
        Assert.AreEqual(sdk, f.Fake.Config!.Permissions.Mode?.Value);
        await f.Executor.DisposeProviderSessionAsync("session");
        f.Request = f.Request with { Conversation = [.. f.Request.Conversation, User("again")] };
        await f.NextAsync();
        Assert.IsInstanceOfType<ResumeSessionOptions>(f.Fake.Config);
        Assert.AreEqual(sdk, f.Fake.Config.Permissions.Mode?.Value);
        Assert.IsTrue(await f.Executor.SetRunningPermissionModeAsync("session", "assisted", f.Timeout));
        Assert.AreEqual(PermissionMode.Assisted, f.Fake.ModeChanges.Single());
    }

    [TestMethod]
    public async Task ManagedPolicyRefusal_OnOpenAndLiveChange_IsNeverAHostApproval()
    {
        await using var f = new Fixture();
        var asked = 0;
        f.Executor.AttachRun(new("session", f.Request.RunId, (p, _) =>
        {
            Assert.IsTrue(p.RequiresUserDecision);
            asked++;
            return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); // Not human.
        }, null));
        f.Request = f.Request with { PermissionMode = "bypassPermissions" };
        f.Fake.ModeResult = new() { Mode = PermissionMode.Manual, Success = false, Reason = "managed_policy" };
        f.Fake.Script = async (_, ct) =>
        {
            var decide = f.Fake.Config!.Permissions.OnRequest!;
            var read = new PermissionRequestRead { Intention = "read notes", Path = "notes" };
            Assert.IsInstanceOfType<PermissionDecisionUserNotAvailable>(await decide(read, new()));
            Assert.IsFalse(await f.Executor.SetRunningPermissionModeAsync("session", "assisted", ct));
            Assert.IsInstanceOfType<PermissionDecisionUserNotAvailable>(await decide(read, new()));
        };
        await f.NextAsync();
        await f.NextAsync();
        Assert.AreEqual(4, asked);
    }

    [TestMethod]
    public async Task RefusedNarrowing_CannotStartInARestoredWiderMode()
    {
        await using var f = new Fixture();
        f.Request = f.Request with { PermissionMode = "assisted" };
        f.Fake.ModeResult = new() { Mode = PermissionMode.AllowAll, Success = false, Reason = "managed_policy" };
        await Assert.ThrowsExactlyAsync<AgentProviderFailureException>(() => f.NextAsync());
        Assert.IsEmpty(f.Fake.Messages);
    }

    [TestMethod]
    public async Task PermissionAssessments_ExplainManualReview_EvenWhenBypassWasRequested()
    {
        await using var f = new Fixture();
        f.Request = f.Request with { PermissionMode = "bypassPermissions" };
        var reviews = new List<string?>();
        f.Executor.AttachRun(new("session", f.Request.RunId, (p, _) =>
        {
            Assert.IsTrue(p.RequiresUserDecision);
            reviews.Add(((AgentGenericPermissionRequest)p).ReviewDescription);
            return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)); // A policy, not a user.
        }, null));
        f.Fake.Script = async (_, _) =>
        {
            foreach (var assessment in new AssistedApprovalAssessment[]
            {
                new AssistedApprovalAssessmentCompleted { Recommendation = new("deny"), Rationale = "The target is unrelated." },
                new AssistedApprovalAssessmentExcluded { Reason = "credential-exposure" },
                new AssistedApprovalAssessmentFailed { Reason = "timeout" },
            })
            {
                var decision = await f.Fake.Config!.Permissions.OnRequest!(new PermissionRequestRead { Path = "notes", Intention = "read" }, new() { AssistedApprovalAssessment = assessment });
                Assert.IsInstanceOfType<PermissionDecisionUserNotAvailable>(decision);
            }
            f.Fake.Emit(new PermissionCompletedEvent { Data = new() { DecisionSource = PermissionDecisionSource.AssistedApproval, RequestId = "p1", Result = new PermissionResultApproved() } });
            f.Fake.Emit(new PermissionCompletedEvent { Data = new() { DecisionSource = PermissionDecisionSource.HumanResponse, RequestId = "p2", Result = new PermissionResultApproved() } });
            f.Fake.Emit(new SessionManagedSettingsEnforcedEvent { Data = new() { Message = "Bypass is disabled.", Action = new("bypass_permissions_blocked"), Setting = "permissions.disableBypassPermissionsMode", FailClosed = false } });
        };
        await f.NextAsync();
        StringAssert.Contains(reviews[0], "The target is unrelated.");
        StringAssert.Contains(reviews[1], "credential-exposure");
        StringAssert.Contains(reviews[2], "review failed: timeout");
        Assert.AreEqual("Copilot Assisted Permissions: approved (p1).", f.Updates.Single(u => u.Kind == AgentSessionUpdateKind.Info).Message);
        StringAssert.Contains(f.Updates.Single(u => u.Kind == AgentSessionUpdateKind.Warning).Message, "Bypass is disabled.");
    }

    [TestMethod]
    public async Task Provenance_OnlyLiveHumanInputCarriesUserAuthority()
    {
        await using var f = new Fixture();
        f.Request = f.Request with { Conversation = [User("human") with { IsInteractiveUserInput = true }] };
        await f.NextAsync();
        Assert.IsTrue(f.Fake.Config!.GitHub.InteractiveUser);
        Assert.AreEqual(MessageSource.User, f.Fake.Messages[^1].Source);
        f.Request = f.Request with { Conversation = [.. f.Request.Conversation, User("automation")] };
        await f.NextAsync();
        Assert.IsFalse(f.Fake.Config.GitHub.InteractiveUser);
        Assert.AreEqual(MessageSource.Automation("run"), f.Fake.Messages[^1].Source);
    }

    [TestMethod]
    public async Task Sandbox_MapsResolvedGrantsAndReopensOnKeyChanges()
    {
        await using var f = new Fixture();
        var spec = new AgentSandboxSpecification(["work"], ["read"], ["deny"], true, ["example.test", "GITHUB.COM"], false, false, false);
        f.Request = f.Request with { ProcessHost = new NativeHost("hosts", spec) };
        await f.NextAsync();
        var sandbox = f.Fake.Config!.Permissions.Sandbox!;
        Assert.IsTrue(sandbox.Enabled);
        Assert.IsTrue(sandbox.SandboxMcpServers);
        Assert.IsFalse(sandbox.AllowBypass);
        Assert.IsFalse(sandbox.AllowDevToolAccess);
        Assert.IsFalse(sandbox.AddCurrentWorkingDirectory);
        Assert.IsFalse(sandbox.AllowTempStorage);
        var fs = sandbox.UserPolicy!.Filesystem!;
        CollectionAssert.AreEqual(new[] { "work" }, fs.ReadwritePaths!.ToArray());
        CollectionAssert.AreEqual(new[] { "read" }, fs.ReadonlyPaths!.ToArray());
        CollectionAssert.AreEqual(new[] { "deny" }, fs.DeniedPaths!.ToArray());
        var network = sandbox.UserPolicy.Network!;
        Assert.IsTrue(network.AllowOutbound);
        Assert.IsFalse(network.AllowLocalNetwork);
        CollectionAssert.AreEquivalent(new[] { "example.test", "github.com", "api.github.com", "api.githubcopilot.com", "*.githubcopilot.com" },
            network.AllowedHosts!.Select(h => h.ToLowerInvariant()).ToArray());
        f.Request = f.Request with { ProcessHost = new NativeHost("strict", spec with { AllowOutboundNetwork = false, AllowedHosts = null }) };
        await f.NextAsync();
        Assert.IsInstanceOfType<ResumeSessionOptions>(f.Fake.Config);
        var restricted = f.Fake.Config.Permissions.Sandbox!.UserPolicy!.Network!;
        Assert.IsFalse(restricted.AllowOutbound);
        Assert.IsNull(restricted.AllowedHosts);
        foreach (var unavailable in new Host[] { new Host("unsupported"), new NativeHost("unresolved", null) })
        {
            f.Request = f.Request with { ProcessHost = unavailable };
            await Assert.ThrowsExactlyAsync<NotSupportedException>(() => f.NextAsync());
        }
    }

    [TestMethod]
    public async Task ManagedSandboxConflict_IsReportedWithoutRemoteErrorData()
    {
        await using var f = new Fixture();
        f.Fake.OpenError = new RemoteRpcException("private detail", -32602, Json("""{"code":"managed_sandbox_policy_conflict","secret":"private detail"}"""));
        var failure = await Assert.ThrowsExactlyAsync<AgentProviderFailureException>(() => f.NextAsync());
        StringAssert.Contains(failure.Message, "managed sandbox policy");
        Assert.DoesNotContain("private detail", failure.ToString());
        Assert.IsEmpty(f.Fake.Messages);
    }

    private class Host(string key) : IAgentProcessHost
    {
        public string Key => key;
        public Task<IAgentHostedProcess> StartAsync(AgentProcessLaunch launch, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class NativeHost(string key, AgentSandboxSpecification? spec) : Host(key), IAgentSandboxProcessHost
    {
        public AgentSandboxSpecification? SandboxSpecification => spec;
    }

    [TestMethod]
    public async Task PermissionModes_RespectManagedApprovalAndHumanProvenance_AndObserveHooks()
    {
        await using var f = new Fixture();
        var interceptor = new Interceptor();
        f.Request = f.Request with { ToolInterceptor = interceptor, WriteGuard = new([f.Request.WorkingDirectory!], [], [], null) };
        var asked = new List<AgentPermissionRequest>();
        f.Executor.AttachRun(new("session", f.Request.RunId, (p, _) => { asked.Add(p); return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce) { Source = AgentPermissionDecisionSource.User }); }, null));
        f.Fake.Script = async (_, ct) =>
        {
            var options = f.Fake.Config!;
            var permission = new PermissionRequestWrite { CanOfferSessionApproval = false, Diff = "+text", FileName = "notes", Intention = "save" };
            var decide = options.Permissions.OnRequest!;
            Assert.AreEqual(PermissionDecisionSource.HumanResponse, (await decide(permission, new())).DecisionContext!.Source);
            foreach (var mode in new[] { "acceptEdits", "bypassPermissions" })
            {
                await f.Executor.SetRunningPermissionModeAsync("session", mode, ct);
                Assert.IsInstanceOfType<PermissionDecisionApproveOnce>(await decide(permission, new()));
                var protectedFile = new PermissionRequestWrite { CanOfferSessionApproval = false, Diff = "+text", FileName = ".git/config", Intention = "change config" };
                Assert.IsInstanceOfType<PermissionDecisionReject>(await decide(protectedFile, new()));
            }
            Assert.HasCount(1, asked);
            var shell = new PermissionRequestShell { Commands = [], FullCommandText = "echo hello", HasWriteFileRedirection = false, CanOfferSessionApproval = false, Intention = "print", PossiblePaths = [], PossibleUrls = [] };
            Assert.IsInstanceOfType<PermissionDecisionApproveOnce>(await decide(shell, new()));
            Assert.HasCount(1, asked, "Bypass approved the shell request without a review.");
            await f.Executor.SetRunningPermissionModeAsync("session", "acceptEdits", ct);
            Assert.AreEqual(PermissionDecisionSource.HumanResponse, (await decide(shell, new())).DecisionContext!.Source);
            Assert.AreEqual("echo hello", ((AgentCommandPermissionRequest)asked[^1]).Command);
            await f.Executor.SetRunningPermissionModeAsync("session", "bypassPermissions", ct);
            permission.ManagedApprovalRequired = true;
            Assert.IsInstanceOfType<PermissionDecisionApproveOnce>(await decide(permission, new()));
            Assert.IsTrue(asked[^1].RequiresUserDecision);
            Assert.IsInstanceOfType<AgentFileChangePermissionRequest>(asked[^1]);
            // An unattended host saying "yes" by default isn't a person's approval.
            f.Executor.AttachRun(new("session", f.Request.RunId, (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)), null));
            Assert.IsInstanceOfType<PermissionDecisionUserNotAvailable>(await decide(permission, new()));
            // User denials carry the canonical CodeAlta denial sentence and any typed reply.
            f.Executor.AttachRun(new("session", f.Request.RunId, (_, _) => Task.FromResult(AgentPermissionDecision.DeniedByUser("use tmp instead")), null));
            var rejectedWithReply = await decide(permission, new()) as PermissionDecisionReject;
            Assert.IsNotNull(rejectedWithReply);
            Assert.AreEqual("The user denied this action in CodeAlta. The user said: use tmp instead", rejectedWithReply.Feedback);
            f.Executor.AttachRun(new("session", f.Request.RunId, (_, _) => Task.FromResult(AgentPermissionDecision.DeniedByUser()), null));
            var rejectedPlain = await decide(permission, new()) as PermissionDecisionReject;
            Assert.IsNotNull(rejectedPlain);
            Assert.AreEqual("The user denied this action in CodeAlta.", rejectedPlain.Feedback);
            var hooks = options.Hooks.Handlers!;
            var denial = await hooks.OnPreToolUse!(new() { ToolName = "bash", ToolCallId = "x", ToolArgs = Json("{\"command\":\"echo hi\"}") }, new());
            Assert.AreEqual("deny", denial!.PermissionDecision);
            await hooks.OnPostToolUse!(new() { ToolName = "view", ToolCallId = "r" }, new());
            await hooks.OnPostToolUseFailure!(new() { ToolName = "bash", ToolCallId = "x", Error = "blocked" }, new());
        };
        await f.NextAsync();
        CollectionAssert.AreEqual(new[] { true, false }, interceptor.Results);
    }

    [TestMethod]
    public async Task Cancellation_AbortsOwnedTurn_AndRpcFailureDoesNotLeakErrorData()
    {
        await using var f = new Fixture();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Fake.Script = (_, ct) => { started.SetResult(); return Task.Delay(Timeout.InfiniteTimeSpan, ct); };
        using var stop = new CancellationTokenSource();
        var active = f.Executor.ExecuteTurnAsync(f.Request, static (_, _) => ValueTask.CompletedTask, stop.Token);
        await started.Task.WaitAsync(f.Timeout);
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await active.WaitAsync(f.Timeout));
        Assert.IsTrue(f.Fake.Aborted);
        Assert.IsTrue(f.Fake.ClientDisposed);
        f.Fake.Script = (_, _) => throw new RemoteRpcException("sensitive raw message", -123, Json("\"secret\""));
        var failure = await Assert.ThrowsExactlyAsync<AgentProviderFailureException>(() => f.NextAsync());
        Assert.AreEqual("Copilot RPC failed (code -123).", failure.Message);
        Assert.IsNull(failure.InnerException);
    }

    [TestMethod]
    public async Task SteerAfterNativeToolCompletes_IsNotLostAtTheOldIdleBoundary()
    {
        await using var f = new Fixture();
        f.Fake.Script = (_, _) =>
        {
            f.Fake.Emit(new ToolExecutionStartEvent { Data = new() { ToolCallId = "native", ToolName = "view" } });
            f.Fake.Emit(new ToolExecutionCompleteEvent { Data = new() { ToolCallId = "native", Success = true } });
            return Task.CompletedTask;
        };
        var first = await f.NextAsync();
        var call = (AgentMessagePart.ToolCall)first.AssistantMessage.Parts.Single();
        var tool = f.Executor.ResolveTool("session", call, null)!;
        f.AppendResult(call, await tool.Handler(new(f.Request.ProviderId, "session", call.CallId, call.Name, call.Arguments), f.Timeout));
        f.Request = f.Request with { Conversation = [.. f.Request.Conversation, User("one more thing")] };
        Assert.IsTrue((await f.NextAsync()).RequiresProviderFollowUp);
        f.Fake.Script = (_, _) => Task.CompletedTask;
        await f.NextAsync();
        Assert.AreEqual("one more thing", f.Fake.Messages.Last().Prompt);
        Assert.HasCount(2, f.Fake.Messages);
    }

    [TestMethod]
    public async Task Standalone_HasNoToolsOrApprovalAndDeletesItsTemporarySession()
    {
        await using var f = new Fixture();
        f.Fake.Script = async (_, _) =>
        {
            Assert.IsInstanceOfType<CreateSessionOptions>(f.Fake.Config);
            Assert.IsEmpty(f.Fake.Config.Tools.Definitions!);
            Assert.IsEmpty(f.Fake.Config.Tools.AvailableTools!);
            Assert.IsInstanceOfType<PermissionDecisionUserNotAvailable>(await f.Fake.Config.Permissions.OnRequest!(new PermissionRequestRead { Intention = "read", Path = "file" }, new()));
            f.Fake.Emit(new AssistantMessageEvent { Data = new() { MessageId = "standalone", Content = "ok" } });
        };
        var response = await f.Executor.ExecuteStandaloneTurnAsync(f.Request with { Tools = [Tool("alta"), Tool("exec")], PermissionMode = "bypassPermissions" }, (_, _) => ValueTask.CompletedTask, f.Timeout);
        Assert.IsNull(response.ProviderState);
        Assert.AreEqual("sdk", f.Fake.DeletedId);
    }

    [TestMethod]
    public async Task SessionError_ClassifiesTheFailureAndEndsTheTurn()
    {
        await using var f = new Fixture();
        f.Fake.Script = (_, _) =>
        {
            f.Fake.Emit(new SessionErrorEvent { Data = new() { ErrorType = "rate_limit", StatusCode = 429, Message = "Too many requests." } });
            return Task.CompletedTask;
        };
        var failure = await Assert.ThrowsExactlyAsync<AgentProviderFailureException>(() => f.NextAsync());
        Assert.AreEqual(AgentFailureKind.RateLimited, failure.Failure.Kind);
        Assert.IsTrue(f.Fake.Aborted);
    }

    private sealed class Interceptor : AgentToolInterceptor
    {
        public List<bool> Results { get; } = [];
        public override ValueTask<AgentToolCallDecision> BeforeToolCallAsync(AgentToolHookCall call, CancellationToken ct) => ValueTask.FromResult(AgentToolCallDecision.Block("blocked"));
        public override ValueTask<AgentToolResult> AfterToolCallAsync(AgentToolHookCall call, AgentToolResult result, CancellationToken ct) { Results.Add(result.Success); return ValueTask.FromResult(result); }
    }

    private static AgentConversationMessage User(string text) => new(AgentConversationRole.User, [new AgentMessagePart.Text(text)]);
    private static JsonElement Json(string json) { using var document = JsonDocument.Parse(json); return document.RootElement.Clone(); }
    private static AgentToolDefinition Tool(string name) => new(new(name, name, Json("{\"type\":\"object\",\"properties\":{\"command\":{\"type\":\"string\"}}}")), (_, _) => Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("activated"), new AgentToolResultItem.Image("AQID", "image/png")])));

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly TestTempDirectory _temp = TestTempDirectory.Create();
        private readonly CancellationTokenSource _stop = new(TestTime.Seconds(10));
        private readonly CopilotRuntimeInstaller _installer;
        public CancellationToken Timeout => _stop.Token;
        public FakeFactory Fake { get; } = new();
        public string Command { get; }
        public CopilotSdkModelProviderRuntime Runtime { get; }
        public CopilotSdkTurnExecutor Executor { get; }
        public AgentTurnRequest Request { get; set; }
        public List<AgentTurnDelta> Deltas { get; } = [];
        public List<AgentTurnSessionUpdate> Updates { get; } = [];
        private readonly PluginProviderSettings _settings;
        public Fixture(bool token = false)
        {
            var key = new ModelProviderId("sdk-test");
            Command = Path.Combine(_temp.Path, "copilot");
            File.WriteAllText(Command, "");
            _installer = new(_temp.Path);
            _settings = new PluginProviderSettings(key.Value, CopilotSdkPlugin.PluginId, new Dictionary<string, object?> { ["command"] = Command, ["auth_source"] = token ? "github-token-env" : "copilot-cli", ["env"] = new Dictionary<string, object?> { ["GITHUB_TOKEN"] = "test-token" } });
            Runtime = NewRuntime();
            Executor = (CopilotSdkTurnExecutor)Runtime.CreateTurnExecutor();
            Request = new() { Provider = Runtime.RuntimeDescriptor, ProviderId = key, SessionId = "session", RunId = new("run"), WorkingDirectory = _temp.Path, DeveloperInstructions = "Be brief.", ModelId = "model", Conversation = [User("hello")], Tools = [], State = new() { SessionId = "session", UpdatedAt = DateTimeOffset.UtcNow } };
        }
        public CopilotSdkModelProviderRuntime NewRuntime() => new(new(new(_settings.ProviderKey), "SDK test", CopilotSdkPlugin.PluginId), new(_settings, _temp.Path, _installer, Fake));
        public async Task<AgentTurnResponse> NextAsync()
        {
            var reply = await Executor.ExecuteTurnAsync(Request, (d, _) => { Deltas.Add(d); return ValueTask.CompletedTask; }, (s, _) => { Updates.Add(s); return ValueTask.CompletedTask; }, Timeout);
            Request = Request with { Conversation = [.. Request.Conversation, reply.AssistantMessage], State = Request.State with { ProviderState = reply.ProviderState } };
            return reply;
        }
        public void AppendResult(AgentMessagePart.ToolCall call, AgentToolResult result) => Request = Request with { Conversation = [.. Request.Conversation, new(AgentConversationRole.Tool, [new AgentMessagePart.ToolResult(call.CallId, result)])] };
        public async ValueTask DisposeAsync() { await Runtime.DisposeAsync(); _installer.Dispose(); _stop.Dispose(); _temp.Dispose(); }
    }

    private sealed class FakeFactory : ICopilotSdkClientFactory, ICopilotSdkClient, ICopilotSdkSession
    {
        public CopilotClientOptions? Options { get; private set; }
        public SessionOptionsBase? Config { get; private set; }
        public string? ResumeId { get; private set; }
        public bool SignedIn { get; set; } = true;
        public Exception? StartError { get; set; }
        public bool ClientDisposed { get; private set; }
        public bool Aborted { get; private set; }
        public string Id => "sdk";
        public PermissionsSetModeResult? ModeResult { get; set; }
        public RemoteRpcException? OpenError { get; set; }
        public PermissionsSetModeResult? PermissionModeResult => ModeResult ?? new() { Success = true, Mode = Config!.Permissions.Mode!.Value };
        public List<PermissionMode> ModeChanges { get; } = [];
        public Task<PermissionsSetModeResult> SetPermissionModeAsync(PermissionMode mode, CancellationToken ct)
        {
            ModeChanges.Add(mode);
            return Task.FromResult(ModeResult ?? new PermissionsSetModeResult { Success = true, Mode = mode });
        }
        public Task<PermissionsCapabilities> GetPermissionCapabilitiesAsync(CancellationToken ct) => Task.FromResult(new PermissionsCapabilities { AssistedApproval = true, BypassPermissions = true });
        public string? DeletedId { get; private set; }
        public List<MessageOptions> Messages { get; } = [];
        public ModelList Models { get; set; } = new() { Models = [new() { Id = "model" }] };
        public List<(string Model, SetModelOptions Options)> ModelChanges { get; } = [];
        public List<FusionTier> FusionChanges { get; } = [];
        public List<AutoTier?> AutoChanges { get; } = [];
        public List<ICollection<AIFunctionDeclaration>> Updates { get; } = [];
        public Func<MessageOptions, CancellationToken, Task> Script { get; set; } = (_, _) => Task.CompletedTask;
        private Action<SessionEvent>? _receive;
        public void Emit(SessionEvent e) => (_receive ?? throw new InvalidOperationException("Not subscribed"))(e);
        public Task<ICopilotSdkClient> StartAsync(CopilotClientOptions options, CancellationToken ct) { if (StartError is not null) throw StartError; Options = options; return Task.FromResult<ICopilotSdkClient>(this); }
        public Task<GetAuthStatusResponse> AuthAsync(CancellationToken ct) => Task.FromResult(new GetAuthStatusResponse { IsAuthenticated = SignedIn });
        public Task<ModelList> ModelsAsync(CancellationToken ct) => Task.FromResult(Models);
        public Task<ICopilotSdkSession> OpenAsync(SessionOptionsBase options, string? resumeId, CancellationToken ct) { if (OpenError is not null) throw OpenError; Config = options; ResumeId = resumeId; return Task.FromResult<ICopilotSdkSession>(this); }
        public Task DeleteAsync(string id, CancellationToken ct) { DeletedId = id; return Task.CompletedTask; }
        public IDisposable Subscribe(Action<SessionEvent> receive) { _receive = receive; return new Subscription(() => _receive = null); }
        private sealed class Subscription(Action release) : IDisposable { public void Dispose() => release(); }
        public Task SendAndWaitAsync(MessageOptions message, CancellationToken ct) { Assert.IsNotNull(_receive); Messages.Add(message); return Script(message, ct); }
        public Task SendAsync(MessageOptions message, CancellationToken ct) { Messages.Add(message); return Task.CompletedTask; }
        public Task SetToolsAsync(ICollection<AIFunctionDeclaration> tools, CancellationToken ct) { Updates.Add(tools); return Task.CompletedTask; }
        public Task SetModelAsync(string model, SetModelOptions options, CancellationToken ct) { ModelChanges.Add((model, options)); return Task.CompletedTask; }
        public Task<ModelSwitchAutoTierResult> SetFusionTierAsync(FusionTier tier, CancellationToken ct) { FusionChanges.Add(tier); return Task.FromResult(new ModelSwitchAutoTierResult()); }
        public Task<ModelSwitchAutoTierResult> SetAutoTierAsync(AutoTier? tier, CancellationToken ct) { AutoChanges.Add(tier); return Task.FromResult(new ModelSwitchAutoTierResult()); }
        public Task<HistoryCompactResult> CompactAsync(string? instructions, CancellationToken ct) => Task.FromResult(new HistoryCompactResult { Success = true });
        public Task AbortAsync(CancellationToken ct) { Aborted = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { ClientDisposed = true; return ValueTask.CompletedTask; }
    }
}
