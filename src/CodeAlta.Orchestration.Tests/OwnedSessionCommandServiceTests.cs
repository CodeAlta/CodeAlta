using System.Collections.Frozen;
using System.Reflection;
using System.Runtime.CompilerServices;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Skills;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;

namespace CodeAlta.Orchestration.Tests;

/// <summary>
/// Source-audit gated real-host fixtures. No discovery initializer, shared runtime, event reader,
/// environment substitution, provider probe, or test-only production route.
/// </summary>
[TestClass]
public sealed class OwnedSessionCommandServiceTests
{
    [TestMethod]
    public Task ProjectReferencesReachProviderOnceAndReplayCannotChangeScope() => Fixture.RunAsync(async f =>
    {
        var project = await f.Observe(f.Host.ProjectCatalog.GetByPathAsync(f.ProjectRoot));
        Assert.IsNotNull(project);
        var path = Path.Combine(f.ProjectRoot, "reference.txt");
        File.WriteAllText(path, "disposable\nreference");
        var scope = new OwnedProjectReferenceScope(project.Id, project.ProjectPath);
        var search = await f.Observe(f.Host.Commands.SearchReferencesAsync(scope, f.SessionId, "reference", CancellationToken.None));
        // The index is built in the background: a caller asks again while the folder is still being read.
        // A deadline, not a count of attempts: a loaded machine reads the folder later, never differently.
        var indexing = System.Diagnostics.Stopwatch.StartNew();
        while (search.Status == "indexing" && indexing.Elapsed < TestTime.Seconds(30))
        {
            await Task.Delay(50);
            search = await f.Observe(f.Host.Commands.SearchReferencesAsync(scope, f.SessionId, "reference", CancellationToken.None));
        }
        Assert.AreEqual("ok", search.Status);
        Assert.AreEqual("reference.txt", search.Items.Single().Path);
        Assert.AreEqual("resolved", (await f.Observe(f.Host.Commands.ObserveReferencesAsync(scope, f.SessionId, "@reference.txt:1-2", CancellationToken.None))).Items.Single().Status);
        Assert.AreEqual("resolved", (await f.Observe(f.Host.Commands.ObserveReferencesAsync(scope, null, "@reference.txt", CancellationToken.None))).Items.Single().Status);
        Assert.AreEqual("scope_missing", (await f.Observe(f.Host.Commands.ObserveReferencesAsync(scope with { ProjectPath = Path.GetTempPath() }, f.SessionId, "@reference.txt", CancellationToken.None))).Status);
        Assert.IsFalse(f.Provider.PreparationStarted.Task.IsCompleted, "Metadata search must not prepare a provider session.");
        Assert.AreEqual("scope_missing", (await f.Observe(f.Host.Commands.SearchReferencesAsync(
            scope with { ProjectPath = Path.GetTempPath() }, f.SessionId, "reference", CancellationToken.None))).Status);
        var request = new OwnedTextSendRequest("reference-send", f.SessionId, "Inspect @reference.txt:1-2 @@literal @missing") { References = scope };
        var admission = f.AdmitSend(request);
        Assert.IsNotNull(admission.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, admission.Receipt, "reference send");
        Assert.IsInstanceOfType<AgentInputItem.File>(f.Provider.FirstSendOptions!.Input.Items[1]);
        var file = (AgentInputItem.File)f.Provider.FirstSendOptions.Input.Items[1];
        Assert.AreEqual(path, file.Path);
        Assert.AreEqual(new AgentLineRange(1, 2), file.LineRange);
        File.Delete(path);
        Assert.AreSame(admission.Receipt, f.AdmitSend(request).Receipt);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSend(request with { References = null }).Kind);
        // A retry is the same send only with the same provenance: a prompt of the user is not one the host sent.
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSend(request with { Provenance = AgentPromptProvenance.UserReview }).Kind);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(admission.Receipt.Completion)).Outcome);
        Assert.AreSame(admission.Receipt, f.AdmitSend(request).Receipt);
        project.Archived = true;
        await f.Observe(f.Host.ProjectCatalog.SaveAsync(project));
        Assert.AreEqual("scope_missing", (await f.Observe(f.Host.Commands.ObserveReferencesAsync(scope, f.SessionId, "@reference.txt", CancellationToken.None))).Status);
        Assert.AreEqual("scope_missing", (await f.Observe(f.Host.Commands.SearchReferencesAsync(scope, f.SessionId, "reference", CancellationToken.None))).Status);
        var archived = f.AdmitSend(request with { ClientRequestId = "archived-reference" });
        Assert.IsNotNull(archived.Receipt);
        Assert.AreEqual(OwnedSessionCommandOutcome.Failed, (await f.Observe(archived.Receipt.Completion)).Outcome);
        Assert.IsNull(f.Provider.SecondSendOptions);
    });

    [TestMethod]
    public Task DeleteRefusesActiveOwnedRunWithoutLosingJournal() => Fixture.RunAsync(async f =>
    {
        var receipt = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, receipt, "send");
        var project = await f.Observe(f.Host.ProjectCatalog.GetByPathAsync(f.ProjectRoot));
        Assert.IsNotNull(project);
        Assert.AreEqual("busy", await f.Observe(f.Host.Commands.DeleteCatalogSessionAsync(
            f.SessionId, project.Id, f.ProjectRoot, "Owned fixture")));
        Assert.AreEqual("session_in_use", await f.Observe(f.Host.Commands.DeleteCatalogProjectAsync(
            project.Id, f.ProjectRoot, project.DisplayName, project.Archived)));
        // A run in one project does not keep another project from being deleted.
        var idle = await f.Observe(f.Host.ProjectCatalog.UpsertFromPathAsync(
            Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(f.ProjectRoot)!, "idle-project")).FullName));
        Assert.AreEqual("ok", await f.Observe(f.Host.Commands.DeleteCatalogProjectAsync(
            idle.Id, idle.ProjectPath, idle.DisplayName, idle.Archived)));
        Assert.IsNull(await f.Observe(f.Host.ProjectCatalog.GetByIdAsync(idle.Id)));
        Assert.IsNotNull(await f.Observe(f.Host.SessionViewCatalog.JournalStore.CreateSessionStore().GetSessionAsync(f.SessionId)));
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(receipt.Completion)).Outcome);
    });

    [TestMethod]
    public Task ADeletionAnswered_LeavesTheNextOneFree() => Fixture.RunAsync(async f =>
    {
        // The window deletes a project again as soon as it is told that the name was wrong: the deletion that answered must
        // no longer hold the others back, or the next one is told that a deletion goes on.
        var project = await f.Observe(f.Host.ProjectCatalog.GetByPathAsync(f.ProjectRoot));
        Assert.IsNotNull(project);
        var answers = new List<string>();
        for (var attempt = 0; attempt < 200; attempt++)
        {
            answers.Add(await f.Observe(f.Host.Commands.DeleteCatalogProjectAsync(project.Id, f.ProjectRoot, "Wrong project", project.Archived)));
            answers.Add(await f.Observe(f.Host.Commands.DeleteCatalogSessionAsync("missing-session", project.Id, f.ProjectRoot, "Missing")));
        }

        Assert.IsFalse(answers.Contains("busy"), string.Join(", ", answers.Distinct()));
    });

    [TestMethod]
    public Task SelectionWithoutModel_KeepsTheSessionModelInsteadOfSendingNone() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        // A prompt choice that names no model and no effort.
        var selection = new OwnedSessionSelection(choices.Current.ProviderKey, "plan", null, null);
        var admission = f.AdmitSend(new OwnedTextSendRequest("default-model-send", f.SessionId, "input") { Selection = selection });
        Assert.IsNotNull(admission.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, admission.Receipt, "default model send");
        Assert.AreEqual("fixture-model", f.Provider.Options!.Model);
        var runtime = await f.Observe(f.Host.RuntimeService.GetCurrentStateAsync(f.SessionId));
        Assert.AreEqual("plan", runtime.Entry!.AgentPromptId);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(admission.Receipt.Completion)).Outcome);
    });

    [TestMethod]
    public Task SelectionChoices_ListEveryModelOfALargeInventoryAndASendRunsWithALateOne() => Fixture.RunAsync(async f =>
    {
        // Azure OpenAI lists 475 models in one page: the ones after the 128th were once left out, and refused at Send.
        f.Provider.ExposeSelectionModels = true;
        f.Provider.ExtraSelectionModels = 471;
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        Assert.HasCount(475, choices.Models);
        Assert.AreEqual("listed-470", choices.Models[^1].Id);
        var selection = new OwnedSessionSelection(choices.Current.ProviderKey, "default", "listed-420", null);
        Assert.IsTrue(OwnedSessionCommandService.IsValidSelection(choices, selection));
        var admission = f.AdmitSend(new OwnedTextSendRequest("late-model-send", f.SessionId, "input") { Selection = selection });
        Assert.IsNotNull(admission.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, admission.Receipt, "send with a model listed after the 128th");
        Assert.AreEqual("listed-420", f.Provider.Options!.Model);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(admission.Receipt.Completion)).Outcome);
    });

    [TestMethod]
    public Task SelectionChoices_ListEveryAgentPromptOfALargeCatalogAndASendRunsWithALateOne() => Fixture.RunAsync(async f =>
    {
        // A pack of agent prompts can bring a space past 64 of them: the ones after the 64th were once left out of the
        // Agent picker of the composer and of a new session, and refused at Send.
        var folder = Path.Combine(f.GlobalRoot, "prompts", "agents");
        Directory.CreateDirectory(folder);
        for (var i = 0; i < 80; i++)
            File.WriteAllText(Path.Combine(folder, $"pack-{i:D2}.prompt.md"), $"---\nname: Pack {i:D2}\n---\nAgent {i}.\n");
        File.WriteAllText(Path.Combine(folder, "zz-late.prompt.md"), "---\nname: Zz Late\n---\nLate agent.\n");

        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        Assert.IsGreaterThan(64, choices.Prompts.Count);
        CollectionAssert.Contains(choices.Prompts.Select(static prompt => prompt.Id).ToArray(), "zz-late");
        var drafts = await f.Observe(f.Host.Commands.GetDraftPromptsAsync(null, null));
        Assert.IsNotNull(drafts);
        CollectionAssert.Contains(drafts.Prompts.Select(static prompt => prompt.Id).ToArray(), "zz-late");

        var selection = new OwnedSessionSelection(choices.Current.ProviderKey, "zz-late", null, null);
        Assert.IsTrue(OwnedSessionCommandService.IsValidSelection(choices, selection));
        var admission = f.AdmitSend(new OwnedTextSendRequest("late-prompt-send", f.SessionId, "input") { Selection = selection });
        Assert.IsNotNull(admission.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, admission.Receipt, "send with an agent prompt listed after the 64th");
        var runtime = await f.Observe(f.Host.RuntimeService.GetCurrentStateAsync(f.SessionId));
        Assert.AreEqual("zz-late", runtime.Entry!.AgentPromptId);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(admission.Receipt.Completion)).Outcome);
    });

    [TestMethod]
    public Task SelectionOfAModelWithoutEfforts_TakesTheEffortItIsGiven() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        Assert.IsEmpty(choices.Models.Single(model => model.Id == "fixture-model").Efforts, "The model reports no effort.");
        // What the window sends when another prompt is chosen for a session that holds an effort for such a model
        // (one the alta tool, an automation or a work item gave it): the effort goes with it, and is passed on.
        var selection = new OwnedSessionSelection(choices.Current.ProviderKey, "plan", "fixture-model", AgentReasoningEffort.Low);
        Assert.IsTrue(OwnedSessionCommandService.IsValidSelection(choices, selection));
        var admission = f.AdmitSend(new OwnedTextSendRequest("effort-without-a-list", f.SessionId, "input") { Selection = selection });
        Assert.IsNotNull(admission.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, admission.Receipt, "send with an effort the model does not list");
        Assert.AreEqual("fixture-model", f.Provider.Options!.Model);
        Assert.AreEqual(AgentReasoningEffort.Low, f.Provider.Options.ReasoningEffort);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(admission.Receipt.Completion)).Outcome);
        // The session holds it from then on, and what it holds is a selection it can be sent with again.
        var held = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(held);
        Assert.AreEqual(AgentReasoningEffort.Low, held.Current.ReasoningEffort);
        Assert.IsTrue(OwnedSessionCommandService.IsValidSelection(held, held.Current));
    });

    [TestMethod]
    public Task SessionWithoutModel_StartsWithAModelOfItsProvider() => Fixture.RunAsync(async f =>
    {
        // The provider is configured with a model that is not the first one it lists, and with an effort that model lacks.
        var configured = f.Provider.Descriptor with { DefaultModelId = "selected-model", DefaultReasoningEffort = AgentReasoningEffort.Low };
        f.Host.ModelProviderRegistry.RegisterOrReplace(configured, f.Provider.CreateRuntime);
        f.Provider.ExposeSelectionModels = true;
        var project = await f.Observe(f.Host.ProjectCatalog.GetByPathAsync(f.ProjectRoot));
        var created = await f.Observe(f.Host.Commands.CreateDraftSessionAsync(project,
            configured with { DefaultModelId = null, DefaultReasoningEffort = null }, "No model"));
        Assert.IsNull(created.ModelId);

        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(created.SessionId));
        Assert.IsNotNull(choices);
        Assert.AreEqual("selected-model", choices.Current.ModelId);
        Assert.AreEqual(AgentReasoningEffort.High, choices.Current.ReasoningEffort);
        Assert.IsTrue(OwnedSessionCommandService.IsValidSelection(choices, choices.Current));
        Assert.AreEqual(AgentReasoningEffort.High, choices.Models.Single(model => model.Id == "selected-model").StartEffort);
        Assert.IsNull(choices.Models.Single(model => model.Id == "fixture-model").StartEffort);
        // A provider that says a model has no effort but those it lists is told apart from one that says nothing.
        Assert.IsTrue(choices.Models.Single(model => model.Id == "text-model").EffortsComplete);
        Assert.IsFalse(choices.Models.Single(model => model.Id == "fixture-model").EffortsComplete);

        // A send that selects nothing reaches the provider with what the session was shown to start with. The
        // session is attached again with that model, which ends the attachment its creation made.
        f.Provider.ReleaseAbort.TrySetResult();
        var admission = f.AdmitSend(new OwnedTextSendRequest("no-model-send", created.SessionId, "input"));
        Assert.IsNotNull(admission.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, admission.Receipt, "send without a model");
        Assert.AreEqual("selected-model", f.Provider.Options!.Model);
        Assert.AreEqual(AgentReasoningEffort.High, f.Provider.Options.ReasoningEffort);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(admission.Receipt.Completion)).Outcome);
    });

    [TestMethod]
    public Task SessionWithoutModel_TakesTheFirstListedModelWhenTheConfiguredOneIsNotListed() => Fixture.RunAsync(async f =>
    {
        var configured = f.Provider.Descriptor with { DefaultModelId = "retired-model" };
        f.Host.ModelProviderRegistry.RegisterOrReplace(configured, f.Provider.CreateRuntime);
        f.Provider.ExposeSelectionModels = true;
        var project = await f.Observe(f.Host.ProjectCatalog.GetByPathAsync(f.ProjectRoot));
        var created = await f.Observe(f.Host.Commands.CreateDraftSessionAsync(project, configured with { DefaultModelId = null }, "No model"));
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(created.SessionId));
        Assert.IsNotNull(choices);
        Assert.AreEqual(choices.Models[0].Id, choices.Current.ModelId);
        Assert.IsNull(choices.Current.ReasoningEffort, "The first model reports no effort.");
    });

    [TestMethod]
    public Task SessionChoices_KeepASavedModelTheProviderDoesNotList() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        var project = await f.Observe(f.Host.ProjectCatalog.GetByPathAsync(f.ProjectRoot));
        var created = await f.Observe(f.Host.Commands.CreateDraftSessionAsync(project,
            f.Provider.Descriptor with { DefaultModelId = "retired-model", DefaultReasoningEffort = AgentReasoningEffort.Medium }, "Retired"));
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(created.SessionId));
        Assert.IsNotNull(choices);
        // Shown as it is saved, and not a selection the provider offers.
        Assert.AreEqual("retired-model", choices.Current.ModelId);
        Assert.AreEqual(AgentReasoningEffort.Medium, choices.Current.ReasoningEffort);
        Assert.IsFalse(choices.Models.Any(model => model.Id == "retired-model"));
        Assert.IsFalse(OwnedSessionCommandService.IsValidSelection(choices, choices.Current));
    });

    [TestMethod]
    public Task ASessionSandboxedByItsModel_KeepsTheSandbox_WhenASendAttachesItWithAnotherModel() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        f.Provider.ReleaseAbort.TrySetResult();
        File.WriteAllText(Path.Combine(f.GlobalRoot, "config.toml"),
            $"[providers.{f.Provider.Descriptor.ProviderId.Value}]\ntype = \"openai-chat\"\n\n[providers.{f.Provider.Descriptor.ProviderId.Value}.model_overrides.fixture-model]\nsandbox = \"strict\"\n");
        Assert.AreEqual(new CodeAlta.Sandbox.SandboxChoice("strict", CodeAlta.Sandbox.SandboxScope.Model),
            (await f.Observe(f.Host.RuntimeService.GetSessionSandboxAsync(f.SessionId))).Choice);

        // The session asks for a model of its provider that nothing sandboxes, as `alta session queue --model` would.
        var send = f.AdmitSend(new OwnedTextSendRequest("other-model-send", f.SessionId, "input")
            { Selection = new(f.Provider.Descriptor.ProviderId.Value, "default", "selected-model", AgentReasoningEffort.High) });
        Assert.IsNotNull(send.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send.Receipt, "send with another model");
        Assert.AreEqual("selected-model", f.Provider.Options!.Model);
        Assert.AreEqual(new CodeAlta.Sandbox.SandboxChoice("strict", CodeAlta.Sandbox.SandboxScope.Session),
            (await f.Observe(f.Host.RuntimeService.GetSessionSandboxAsync(f.SessionId))).Choice, "the sandbox of its model became its own");
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(send.Receipt.Completion);
    });

    [TestMethod]
    public Task NamedSession_KeepsItsNameWhenASendAttachesItAgain() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        // The attachment made at creation ends when a send attaches the session with another model.
        f.Provider.ReleaseAbort.TrySetResult();
        var project = await f.Observe(f.Host.ProjectCatalog.GetByPathAsync(f.ProjectRoot));
        Assert.IsNotNull(project);
        var named = await f.Observe(f.Host.Commands.CreateDraftSessionAsync(project, f.Provider.Descriptor, "Nightly review"));
        var unnamed = await f.Observe(f.Host.Commands.CreateDraftSessionAsync(project, f.Provider.Descriptor, null));

        var first = f.AdmitSend(new OwnedTextSendRequest("named-send", named.SessionId, "input")
            { Selection = new(f.Provider.Descriptor.ProviderId.Value, "default", "selected-model", AgentReasoningEffort.High) });
        Assert.IsNotNull(first.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, first.Receipt, "named send");
        Assert.AreEqual("selected-model", f.Provider.Options!.Model);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(first.Receipt.Completion)).Outcome);
        Assert.AreEqual("Nightly review", await TitleAsync(named.SessionId));

        // A rename is a name too, and it stays when the next send attaches the session again.
        Assert.IsTrue(await f.Observe(f.Host.Commands.RenameSessionAsync(unnamed.SessionId, project.Id, f.ProjectRoot, "Renamed")));
        var second = f.AdmitSend(new OwnedTextSendRequest("renamed-send", unnamed.SessionId, "input")
            { Selection = new(f.Provider.Descriptor.ProviderId.Value, "default", "selected-model", AgentReasoningEffort.High) });
        Assert.IsNotNull(second.Receipt);
        await f.ObserveReadiness(f.Provider.SecondSendStarted.Task, second.Receipt, "renamed send");
        f.Provider.ReleaseSecondSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(second.Receipt.Completion)).Outcome);
        Assert.AreEqual("Renamed", await TitleAsync(unnamed.SessionId));

        async Task<string?> TitleAsync(string sessionId)
        {
            var metadata = await f.Observe(f.Host.SessionViewCatalog.JournalStore.CreateSessionStore().GetSessionAsync(sessionId));
            Assert.IsNotNull(metadata);
            return (metadata.Details as RawApiSessionMetadataDetails)?.Title;
        }
    });

    [TestMethod]
    public Task UnnamedSession_KeepsTheTitleItWasCreatedWithWhenASendAttachesItAgain() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        f.Provider.ReleaseAbort.TrySetResult();
        var project = await f.Observe(f.Host.ProjectCatalog.GetByPathAsync(f.ProjectRoot));
        Assert.IsNotNull(project);
        var unnamed = await f.Observe(f.Host.Commands.CreateDraftSessionAsync(project, f.Provider.Descriptor, null));
        Assert.AreEqual(project.DisplayName, unnamed.Title);
        var send = f.AdmitSend(new OwnedTextSendRequest("unnamed-send", unnamed.SessionId, "input")
            { Selection = new(f.Provider.Descriptor.ProviderId.Value, "default", "selected-model", AgentReasoningEffort.High) });
        Assert.IsNotNull(send.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send.Receipt, "unnamed send");
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Receipt.Completion)).Outcome);
        var metadata = await f.Observe(f.Host.SessionViewCatalog.JournalStore.CreateSessionStore().GetSessionAsync(unnamed.SessionId));
        Assert.IsNotNull(metadata);
        // The first line of its summary is not written as its title: it would be taken for the name of the session.
        Assert.AreEqual(project.DisplayName, (metadata.Details as RawApiSessionMetadataDetails)?.Title);
    });

    [TestMethod]
    public Task PromptSuggestion_IsTakenByASessionWithoutParent_AndKeptUntilTheNextRun() => Fixture.RunAsync(async f =>
    {
        async Task<string?> SuggestionAsync() => (await f.Observe(f.Host.RuntimeService.GetCurrentStateAsync(f.SessionId))).Entry!.PromptSuggestion;

        var first = f.AdmitSend(new OwnedTextSendRequest("suggested-send", f.SessionId, "input"));
        Assert.IsNotNull(first.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, first.Receipt, "first send");
        Assert.IsTrue(f.Provider.Options!.PromptSuggestions, "A session somebody writes in takes suggestions.");
        StringAssert.StartsWith(f.Provider.Options.PromptSuggestionInstructions, "Next prompt suggestion:");
        Assert.IsTrue(f.Provider.Options.PromptSuggestionsEnabled!(), "On by default.");
        Assert.IsNull(await SuggestionAsync());
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(first.Receipt.Completion)).Outcome);

        // What the provider suggests once the turn ended is the state of the session, until a run starts.
        f.Provider.RecordIdle("marker");
        f.Provider.Suggest("go ahead");
        Assert.AreEqual("go ahead", await SuggestionAsync());
        f.Provider.RecordRun("later-run", "marker");
        Assert.IsNull(await SuggestionAsync());
        f.Provider.RecordIdle("marker");
        f.Provider.Suggest("run the tests");
        Assert.AreEqual("run the tests", await SuggestionAsync());

        // One that reaches the runtime while a run goes on is not kept through it.
        f.Provider.RecordRun("last-run", "marker");
        f.Provider.Suggest("too late");
        Assert.IsNull(await SuggestionAsync());
        f.Provider.RecordIdle("marker");
        Assert.IsNull(await SuggestionAsync());
    });

    [TestMethod]
    public Task SelectedConfiguration_ReachesProviderAndRetriesKeepExactSettings() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        Assert.IsTrue(choices.Prompts.Any(p => p.Id == "default"));
        Assert.IsTrue(choices.Models.Any(m => m.Id == "selected-model"));
        Assert.IsTrue(choices.Prompts.Any(p => p.Id == "plan"));
        var selection = new OwnedSessionSelection(choices.Current.ProviderKey, "plan", "selected-model", AgentReasoningEffort.High);
        var request = new OwnedTextSendRequest("selection-send", f.SessionId, "selected input") { Selection = selection };
        var admission = f.AdmitSend(request);
        Assert.IsNotNull(admission.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, admission.Receipt, "selected send");
        Assert.AreEqual("selected-model", f.Provider.Options!.Model);
        Assert.AreEqual(AgentReasoningEffort.High, f.Provider.Options.ReasoningEffort);
        var runtime = await f.Observe(f.Host.RuntimeService.GetCurrentStateAsync(f.SessionId));
        Assert.AreEqual("plan", runtime.Entry!.AgentPromptId);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict,
            f.AdmitSend(request with { Selection = selection with { ReasoningEffort = null } }).Kind);
        Assert.AreSame(admission.Receipt, f.AdmitSend(request).Receipt);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Busy,
            f.AdmitSend(request with { ClientRequestId = "concurrent-selection" }).Kind);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(admission.Receipt.Completion)).Outcome);
        await f.Observe(f.Host.RuntimeService.SetActiveSessionAgentPromptIdAsync(f.SessionId, "default"));
        var next = f.AdmitSend(request with { ClientRequestId = "next-selected-send" });
        Assert.IsNotNull(next.Receipt);
        await f.ObserveReadiness(f.Provider.SecondSendStarted.Task, next.Receipt, "next selected send");
        f.Provider.ReleaseSecondSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(next.Receipt.Completion)).Outcome);
        runtime = await f.Observe(f.Host.RuntimeService.GetCurrentStateAsync(f.SessionId));
        Assert.AreEqual("plan", runtime.Entry!.AgentPromptId, "Explicit next-send selection takes precedence over an older pending prompt.");
        Assert.IsNull(runtime.Entry.PendingAgentPromptId);
    });

    [TestMethod]
    [DataRow("send", "describe")]
    [DataRow("abort", "describe")]
    [DataRow("shutdown", "describe")]
    [DataRow("send", "")]
    [DataRow("abort", "")]
    [DataRow("shutdown", "")]
    public Task ImageSend_FreezesBytesAndTitleAndReplaysWithoutSavingAgain(string completion, string text) => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        await f.Observe(f.Host.ModelProviderInitializationService.RefreshProviderAsync(f.Provider.Descriptor.ProviderId));
        var bytes = OwnedPromptImageTests.Png(1, 1);
        var project = await f.Observe(f.Host.ProjectCatalog.GetByPathAsync(f.ProjectRoot));
        Assert.IsNotNull(project);
        var images = new[] { new OwnedPromptImage("Exact title", "image/png", Convert.ToBase64String(bytes)),
            new OwnedPromptImage("Second title", "image/png", Convert.ToBase64String(OwnedPromptImageTests.Png(2, 1))) };
        var request = new OwnedTextSendRequest("image-original", f.SessionId, text)
        {
            Selection = new(f.Provider.Descriptor.ProviderId.Value, "default", "image-model", null), Images = images,
            References = new(project.Id, project.ProjectPath),
        };
        Assert.ThrowsExactly<ArgumentException>(() => f.AdmitSend(request with { Text = " \r\n\t" }));
        Assert.ThrowsExactly<ArgumentException>(() => f.AdmitSend(request with { Text = "", Images = [] }));
        var admission = f.AdmitSend(request);
        Assert.IsNotNull(admission.Receipt);
        images[0] = images[0] with { Title = "changed after admission" };
        await f.ObserveReadiness(f.Provider.SendStarted.Task, admission.Receipt, "image send");
        var typedImages = f.Provider.Input!.Items.OfType<AgentInputItem.LocalImage>().ToArray();
        var typedText = f.Provider.Input.Items.OfType<AgentInputItem.Text>().ToArray();
        Assert.HasCount(text.Length == 0 ? 0 : 1, typedText, "Image-only inputs must not add dummy or empty text items.");
        Assert.HasCount(2, typedImages);
        Assert.AreEqual("Second title", typedImages[1].DisplayName);
        CollectionAssert.AreEqual(OwnedPromptImageTests.Png(2, 1), await File.ReadAllBytesAsync(typedImages[1].Path));
        var input = typedImages[0];
        Assert.AreEqual("Exact title", input.DisplayName);
        Assert.AreEqual("image/png", input.MediaType);
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(input.Path));
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSend(request).Kind);
        images[0] = images[0] with { Title = "Exact title" };
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSend(request with { Images = images.Reverse().ToArray() }).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSend(request with { Images = [images[0] with { Base64 = images[1].Base64 }, images[1]] }).Kind);
        Assert.AreSame(admission.Receipt, f.AdmitSend(request).Receipt);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSend(request with { Text = text.Length == 0 ? "describe" : "" }).Kind);
        Assert.HasCount(2, Directory.GetFiles(Path.GetDirectoryName(input.Path)!));
        var disposal = completion == "shutdown" ? f.BeginDisposal() : null;
        var abort = completion == "abort" ? f.Accept(f.AdmitAbort(new("abort-image-original", admission.Receipt.OperationId))) : null;
        if (completion != "send")
        {
            await f.ObserveReadiness(f.Provider.SendCancelled.Task, admission.Receipt, "image cancellation");
            Assert.IsFalse(admission.Receipt.Completion.IsCompleted);
            Assert.AreEqual(0, f.Provider.EarlyDisposals);
        }
        f.Provider.ReleaseAll();
        if (disposal is not null) await f.Observe(disposal);
        if (abort is not null) await f.Observe(abort.Completion);
        Assert.AreEqual(completion == "send" ? OwnedSessionCommandOutcome.Completed : OwnedSessionCommandOutcome.Cancelled,
            (await f.Observe(admission.Receipt.Completion)).Outcome);
        CollectionAssert.AreEqual(bytes, await File.ReadAllBytesAsync(input.Path), "Successfully saved copies stay session-owned after cancellation/shutdown.");
    });

    [TestMethod]
    public Task FileSend_SavesFilesForAModelWithoutImagesAndConvertsDocuments() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        await f.Observe(f.Host.ModelProviderInitializationService.RefreshProviderAsync(f.Provider.Descriptor.ProviderId));
        var converted = new List<string>();
        f.Host.Commands.Documents = new AttachedDocumentConverter("dotnet", (start, _, _) =>
        {
            var arguments = start.ArgumentList.ToArray();
            var source = arguments[Array.IndexOf(arguments, "--") + 1];
            converted.Add(Path.GetFileName(source));
            File.WriteAllText(arguments[Array.IndexOf(arguments, "--output") + 1], "# Converted " + Path.GetExtension(source));
            return Task.FromResult(0);
        });
        var project = await f.Observe(f.Host.ProjectCatalog.GetByPathAsync(f.ProjectRoot));
        Assert.IsNotNull(project);
        byte[] text = "hello\n"u8.ToArray(), pdf = "%PDF-1.4\n%%EOF\n"u8.ToArray(), docx = [0x50, 0x4B, 0x03, 0x04, 1, 2, 3], binary = [0, 1, 2, 3];
        var request = new OwnedTextSendRequest("file-original", f.SessionId, "read these")
        {
            // A model without image input takes files.
            Selection = new(f.Provider.Descriptor.ProviderId.Value, "default", "text-model", null),
            References = new(project.Id, project.ProjectPath),
            Images = [new("notes.txt", "text/plain", Convert.ToBase64String(text)), new("scan", "application/pdf", Convert.ToBase64String(pdf)),
                new("plan.docx", "application/octet-stream", Convert.ToBase64String(docx)), new("data.bin", "application/octet-stream", Convert.ToBase64String(binary))],
        };
        Assert.ThrowsExactly<ArgumentException>(() => f.AdmitSend(request with { Images = [new("a/b.txt", "text/plain", Convert.ToBase64String(text))] }));
        Assert.ThrowsExactly<ArgumentException>(() => f.AdmitSend(request with { Images = [new("empty.txt", "text/plain", "")] }));
        var admission = f.AdmitSend(request);
        Assert.IsNotNull(admission.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, admission.Receipt, "file send");
        Assert.AreEqual("file-original", f.Provider.Input!.ClientRequestId, "The message records the identity of its Send.");
        var files = f.Provider.Input!.Items.OfType<AgentInputItem.LocalFile>().ToArray();
        CollectionAssert.AreEqual(new[] { "notes.txt", "scan", "plan.docx", "data.bin" }, files.Select(static file => file.DisplayName).ToArray());
        CollectionAssert.AreEqual(new[] { "text/plain", "application/pdf", "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "application/octet-stream" },
            files.Select(static file => file.MediaType).ToArray(), "The media type is the one the content shows, not the one the page saw.");
        CollectionAssert.AreEqual(new[] { ".txt", ".pdf", ".docx", ".bin" }, files.Select(static file => Path.GetExtension(file.Path)).ToArray(),
            "A PDF without an extension is saved as one: the converter reads a document by its extension.");
        CollectionAssert.AreEqual(pdf, await File.ReadAllBytesAsync(files[1].Path));
        Assert.HasCount(0, f.Provider.Input.Items.OfType<AgentInputItem.LocalImage>());
        // The PDF for a model that reads none, and the Word document; the text and the binary file are not converted.
        CollectionAssert.AreEqual(new[] { Path.GetFileName(files[1].Path), Path.GetFileName(files[2].Path) }, converted);
        Assert.AreEqual("# Converted .pdf", await File.ReadAllTextAsync(files[1].Path + ".md"));
        Assert.IsFalse(File.Exists(files[0].Path + ".md"));
        f.Provider.ReleaseAll();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(admission.Receipt.Completion)).Outcome);
    });

    [TestMethod]
    public void NeedsConversion_ConvertsOfficeDocumentsAlwaysAndPdfsForModelsWithoutPdfInput()
    {
        var reader = new AgentModelInfo("reader", Capabilities: new Dictionary<string, object?> { ["supportsPdfInput"] = true });
        var text = new AgentModelInfo("text", Capabilities: new Dictionary<string, object?> { ["supportsPdfInput"] = false });
        Assert.IsFalse(OwnedSessionCommandService.NeedsConversion("application/pdf", reader));
        Assert.IsTrue(OwnedSessionCommandService.NeedsConversion("application/pdf", text));
        Assert.IsTrue(OwnedSessionCommandService.NeedsConversion("application/pdf", null));
        Assert.IsTrue(OwnedSessionCommandService.NeedsConversion("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", reader));
        Assert.IsFalse(OwnedSessionCommandService.NeedsConversion("text/plain", null));
        Assert.IsFalse(OwnedSessionCommandService.NeedsConversion("application/octet-stream", null));
    }

    [TestMethod]
    [DataRow("fixture-model", true, "describe")]
    [DataRow("text-model", true, "describe")]
    [DataRow("image-model", false, "describe")]
    [DataRow("fixture-model", true, "")]
    [DataRow("text-model", true, "")]
    [DataRow("image-model", false, "")]
    public Task ImageSend_RefusesUnknownUnsupportedAndUnobservedModelsWithoutProbe(string model, bool observeModels, string text) => Fixture.RunAsync(async f =>
    {
        if (observeModels)
        {
            f.Provider.ExposeSelectionModels = true;
            await f.Observe(f.Host.ModelProviderInitializationService.RefreshProviderAsync(f.Provider.Descriptor.ProviderId));
        }
        var project = await f.Observe(f.Host.ProjectCatalog.GetByPathAsync(f.ProjectRoot));
        Assert.IsNotNull(project);
        var request = new OwnedTextSendRequest("image-refused", f.SessionId, text)
        {
            Selection = new(f.Provider.Descriptor.ProviderId.Value, "default", model, null),
            References = new(project.Id, project.ProjectPath),
            Images = [new("Image 1", "image/png", Convert.ToBase64String(OwnedPromptImageTests.Png(1, 1)))],
        };
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        Assert.ThrowsExactly<OperationCanceledException>(() => f.Host.Commands.AdmitSend(request, canceled.Token));
        var admission = f.AdmitSend(request);
        Assert.IsNotNull(admission.Receipt);
        Assert.AreEqual("preparation_failed", (await f.Observe(admission.Receipt.Completion)).Code);
        Assert.IsNull(f.Provider.Input);
        Assert.AreEqual(observeModels, f.Provider.ProbeStarted.Task.IsCompleted);
        Assert.AreSame(admission.Receipt, f.AdmitSend(request).Receipt);
        Assert.HasCount(0, Directory.GetFiles(Directory.GetParent(f.ProjectRoot)!.FullName, "*.png", SearchOption.AllDirectories));
    });

    [TestMethod]
    public Task ImageReceipts_MakeRoomWithSettledOnesAndDoNotConsumeTextCapacity() => Fixture.RunAsync(async f =>
    {
        var request = new OwnedTextSendRequest("bounded-image-0", f.SessionId, "describe")
        {
            Selection = new(f.Provider.Descriptor.ProviderId.Value, "default", "unobserved", null),
            Images = [new("Image 1", "image/png", Convert.ToBase64String(OwnedPromptImageTests.Png(1, 1)))],
        };
        OwnedSessionCommandReceipt? first = null, last = null;
        for (var index = 0; index < OwnedSessionCommandService.MaximumImageReceipts; index++)
        {
            var admission = f.AdmitSend(request with { ClientRequestId = "bounded-image-" + index });
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Accepted, admission.Kind);
            first ??= admission.Receipt;
            last = admission.Receipt;
            Assert.AreEqual("preparation_failed", (await f.Observe(admission.Receipt!.Completion)).Code);
        }

        // The images of a send stay with its receipt, and the owner keeps few of them: one more takes the place
        // of the oldest settled one, which is not run again when its key comes back.
        Assert.AreSame(first, f.AdmitSend(request).Receipt);
        var next = f.Accept(f.AdmitSend(request with { ClientRequestId = "one-more" }));
        Assert.AreEqual("preparation_failed", (await f.Observe(next.Completion)).Code);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Expired, f.AdmitSend(request).Kind);
        Assert.AreSame(last, f.AdmitSend(request with { ClientRequestId = "bounded-image-" + (OwnedSessionCommandService.MaximumImageReceipts - 1) }).Receipt);
        Assert.AreSame(next, f.AdmitSend(request with { ClientRequestId = "one-more" }).Receipt);
        var empty = new List<OwnedPromptImage>();
        var plain = new OwnedTextSendRequest("text-after-image-capacity", f.SessionId, "text only");
        var text = f.Accept(f.AdmitSend(plain with { Images = empty }));
        f.Provider.ReleaseAll();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(text.Completion)).Outcome);
        empty.Add(request.Images![0]);
        Assert.AreSame(text, f.AdmitSend(plain).Receipt, "Changing an empty list must not turn a text receipt into an image receipt.");
    });

    [TestMethod]
    public void SelectedConfiguration_RejectsUnknownProviderPromptModelAndEffort()
    {
        var selection = new OwnedSessionSelection("provider", "default", "model", AgentReasoningEffort.High);
        var choices = new OwnedSelectionChoices(selection, [new("default", "Default")],
            [new("model", "Model", [AgentReasoningEffort.High])]);
        Assert.IsTrue(OwnedSessionCommandService.IsValidSelection(choices, selection));
        Assert.IsFalse(OwnedSessionCommandService.IsValidSelection(choices, selection with { ProviderKey = "other" }));
        Assert.IsFalse(OwnedSessionCommandService.IsValidSelection(choices, selection with { AgentPromptId = "missing" }));
        Assert.IsFalse(OwnedSessionCommandService.IsValidSelection(choices, selection with { ModelId = "missing" }));
        Assert.IsFalse(OwnedSessionCommandService.IsValidSelection(choices, selection with { ReasoningEffort = AgentReasoningEffort.Low }));
        Assert.IsFalse(OwnedSessionCommandService.IsValidSelection(choices, selection with { ModelId = null }));
        Assert.IsTrue(OwnedSessionCommandService.IsValidSelection(choices, selection with { ModelId = null, ReasoningEffort = null }));

        // A model that reports no effort takes the one it is given, or none: its provider did not say which it has.
        var plain = new OwnedSelectionChoices(selection, [new("default", "Default")],
            [new("model", "Model", [AgentReasoningEffort.High]), new("plain", "Plain", [])]);
        Assert.IsTrue(OwnedSessionCommandService.IsValidSelection(plain, selection with { ModelId = "plain", ReasoningEffort = null }));
        Assert.IsTrue(OwnedSessionCommandService.IsValidSelection(plain, selection with { ModelId = "plain", ReasoningEffort = AgentReasoningEffort.Low }));
        Assert.IsFalse(OwnedSessionCommandService.IsValidSelection(plain, selection with { ModelId = "plain", ReasoningEffort = AgentReasoningEffort.Persistent }));
        Assert.IsFalse(OwnedSessionCommandService.IsValidSelection(plain, selection with { ReasoningEffort = AgentReasoningEffort.Low }), "A model that lists its efforts takes one of them.");
    }

    [TestMethod]
    public void PermissionMode_IsOneOfTheModesTheProviderOffersASession()
    {
        var selection = new OwnedSessionSelection("provider", "default", "model", null);
        var choices = new OwnedSelectionChoices(selection, [new("default", "Default")], [new("model", "Model", [])])
            { PermissionModes = ["default", "acceptEdits"] };
        Assert.IsTrue(OwnedSessionCommandService.IsValidSelection(choices, selection), "No mode keeps the one of the session.");
        Assert.IsTrue(OwnedSessionCommandService.IsValidSelection(choices, selection with { PermissionMode = "acceptEdits" }));
        Assert.IsTrue(OwnedSessionCommandService.IsValidSelection(choices, selection with { PermissionMode = OwnedSessionSelection.ProviderPermissionMode }));
        Assert.IsFalse(OwnedSessionCommandService.IsValidSelection(choices, selection with { PermissionMode = "plan" }));
        Assert.IsFalse(OwnedSessionCommandService.IsValidSelection(choices, selection with { PermissionMode = "AcceptEdits" }));
        Assert.IsFalse(OwnedSessionCommandService.IsValidSelection(choices, selection with { PermissionMode = "unknown" }));

        // A provider without modes is only sent back to its own.
        var none = choices with { PermissionModes = [] };
        Assert.IsFalse(OwnedSessionCommandService.IsValidSelection(none, selection with { PermissionMode = "default" }));
        Assert.IsTrue(OwnedSessionCommandService.IsValidSelection(none, selection with { PermissionMode = OwnedSessionSelection.ProviderPermissionMode }));
    }

    [TestMethod]
    public Task ChosenPermissionMode_IsGivenToTheAttachedSessionWithoutAttachingItAgain_AndKept() => Fixture.RunAsync(async f =>
    {
        f.Host.ModelProviderRegistry.RegisterOrReplace(
            f.Provider.Descriptor with { PermissionModes = ["default", "acceptEdits", "plan"], DefaultPermissionMode = "plan" }, f.Provider.CreateRuntime);
        f.Provider.ExposeSelectionModels = true;
        f.Provider.ReleaseAll();
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        // The plan mode stays one of the configuration of the provider, which a session without a mode of its own keeps.
        CollectionAssert.AreEqual(new[] { "default", "acceptEdits" }, choices.PermissionModes.ToArray());
        Assert.AreEqual("plan", choices.DefaultPermissionMode);
        Assert.IsNull(choices.Current.PermissionMode);
        var current = choices.Current;

        // Each send ends with the idle state of its run, as a provider tells it: the attachment is then free to change.
        async Task<OwnedSessionCommandResult> SendAsync(string requestId, OwnedSessionSelection? selection)
        {
            var result = await f.Observe(f.Accept(f.AdmitSend(new OwnedTextSendRequest(requestId, f.SessionId, "input") { Selection = selection })).Completion);
            if (result.Outcome != OwnedSessionCommandOutcome.Completed) return result;
            var marker = Guid.NewGuid().ToString("N");
            f.Provider.RecordIdle(marker);
            using var timeout = new CancellationTokenSource(TestDeadlines.Hang);
            await f.Track(Committed());
            return result;

            async Task Committed()
            {
                await foreach (var value in f.Host.RuntimeService.StreamEventsAsync(timeout.Token))
                    if (value is SessionAgentEvent { Event: AgentSessionUpdateEvent update }
                        && update.Kind == AgentSessionUpdateKind.Idle && update.Message == marker) return;
                Assert.Fail("Runtime closed before the idle event committed.");
            }
        }

        async Task<string?> CurrentModeAsync() => (await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId)))!.Current.PermissionMode;

        // The first send attaches the session in the chosen mode.
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await SendAsync("attach", current with { PermissionMode = "acceptEdits" })).Outcome);
        Assert.AreEqual("acceptEdits", f.Provider.Options!.PermissionMode);
        var attachments = f.Provider.Creates + f.Provider.Resumes;
        Assert.AreEqual("acceptEdits", await CurrentModeAsync());

        // A send that chooses nothing keeps it; one that chooses another gives it to the running attachment.
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await SendAsync("keep", null)).Outcome);
        Assert.AreEqual("acceptEdits", f.Provider.SessionPermissionMode);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await SendAsync("switch", current with { PermissionMode = "default" })).Outcome);
        Assert.AreEqual("default", f.Provider.SessionPermissionMode);
        Assert.AreEqual("default", await CurrentModeAsync());

        // The mode of the provider is chosen by its reserved value; plan is refused before anything changes.
        Assert.AreEqual(OwnedSessionCommandOutcome.Failed, (await SendAsync("plan", current with { PermissionMode = "plan" })).Outcome);
        Assert.AreEqual("default", f.Provider.SessionPermissionMode);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed,
            (await SendAsync("provider", current with { PermissionMode = OwnedSessionSelection.ProviderPermissionMode })).Outcome);
        Assert.IsNull(f.Provider.SessionPermissionMode);
        Assert.IsNull(await CurrentModeAsync());
        Assert.AreEqual(attachments, f.Provider.Creates + f.Provider.Resumes, "A change of mode does not attach the session again.");
        Assert.AreEqual(0, f.Provider.Aborts);
    });

    [TestMethod]
    public void PermissionPolicy_FollowsTheMode_AndTheHostWhenThereIsNone()
    {
        Assert.AreEqual(SessionPermissionPolicy.Approve, SessionPermissionModes.Policy("bypassPermissions", reviewByDefault: true));
        Assert.AreEqual(SessionPermissionPolicy.AcceptEdits, SessionPermissionModes.Policy(" acceptEdits ", reviewByDefault: false));
        Assert.AreEqual(SessionPermissionPolicy.Review, SessionPermissionModes.Policy("default", reviewByDefault: false));
        // A mode of a provider that decides more by itself still has what it asks reviewed.
        foreach (var mode in new[] { "auto", "dontAsk", "plan", "unknown" })
            Assert.AreEqual(SessionPermissionPolicy.Review, SessionPermissionModes.Policy(mode, reviewByDefault: false), mode);
        // No mode: the policy of the host, which the mode named for it says.
        Assert.AreEqual(SessionPermissionPolicy.Approve, SessionPermissionModes.Policy(null, reviewByDefault: false));
        Assert.AreEqual(SessionPermissionPolicy.Review, SessionPermissionModes.Policy(" ", reviewByDefault: true));
        Assert.AreEqual("bypassPermissions", SessionPermissionModes.Default(reviewByDefault: false));
        Assert.AreEqual("default", SessionPermissionModes.Default(reviewByDefault: true));
    }

    [TestMethod]
    public async Task DefaultPermissionHandler_AnswersWithThePolicyOfTheSession()
    {
        // The host denies by itself; the policy of each session comes first.
        await using var permissions = new SessionPermissionService(static () => false)
        {
            SessionPolicy = static sessionId => sessionId switch
            {
                "all" => SessionPermissionPolicy.Approve,
                "edits" => SessionPermissionPolicy.AcceptEdits,
                _ => SessionPermissionPolicy.Review,
            },
        };
        var provider = new ModelProviderId("fixture");
        AgentPermissionRequest Command(string sessionId) => new AgentCommandPermissionRequest(provider, sessionId, DateTimeOffset.UtcNow,
            null, "interaction", null, "command", "folder", null, null, null, null, null);
        AgentPermissionRequest Change(string sessionId) => new AgentFileChangePermissionRequest(provider, sessionId, DateTimeOffset.UtcNow,
            null, "interaction", "folder", null);
        async Task<AgentPermissionDecisionKind> Answer(AgentPermissionRequest request)
            => (await permissions.OwnedDefaultPermissionHandler(request, CancellationToken.None)).Kind;

        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, await Answer(Command("all")));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, await Answer(Change("all")));
        // File changes are approved, commands are not: these sessions have no live attachment to review them on.
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, await Answer(Change("edits")));
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, await Answer(Command("edits")));
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, await Answer(Command("ask")));
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, await Answer(Change("ask")));
    }

    [TestMethod]
    public Task SessionPermissionModes_AProviderWithoutModesOffersThoseOfTheHost_AndBypassesByDefault() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        CollectionAssert.AreEqual(new[] { "default", "acceptEdits", "bypassPermissions" }, choices.PermissionModes.ToArray());
        Assert.AreEqual("bypassPermissions", choices.DefaultPermissionMode);
        Assert.IsNull(choices.Current.PermissionMode);

        // A session without a mode: what its run asks is approved, and nothing waits for the user.
        f.Provider.RequestPerSendPermission = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        Assert.AreEqual(SessionPermissionPolicy.Approve, f.Host.RuntimeService.GetPermissionPolicy(f.SessionId));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Observe(f.Track(f.Provider.SendPermission!))).Kind);
        Assert.HasCount(0, (await f.Observe(f.Host.RuntimeService.Permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask())).Entries);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
    }, sessionPermissionModes: true);

    [TestMethod]
    public Task SessionPermissionModes_ASessionThatAsksFirstIsReviewed_WhileTheHostBypasses() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);

        // The send chooses the mode: what its run asks waits for the user, whatever the host does by default.
        f.Provider.RequestPerSendPermission = true;
        var send = f.Accept(f.AdmitSend(new OwnedTextSendRequest("ask", f.SessionId, "input")
            { Selection = choices.Current with { PermissionMode = SessionPermissionModes.Ask } }));
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        Assert.AreEqual(SessionPermissionPolicy.Review, f.Host.RuntimeService.GetPermissionPolicy(f.SessionId));
        var pending = f.Track(f.Provider.SendPermission!);
        var permissions = f.Host.RuntimeService.Permissions;
        var entry = (await f.Observe(permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask())).Entries.Single();
        Assert.AreEqual("inert fixture command", entry.Request.Command);
        Assert.IsFalse(pending.IsCompleted);
        Assert.IsTrue(await f.Observe(permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Observe(pending)).Kind);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
        Assert.AreEqual("default", (await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId)))!.Current.PermissionMode);
    }, sessionPermissionModes: true);

    [TestMethod]
    public Task SessionPermissionModes_ASessionThatBypassesIsApproved_WhileTheHostAsks() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        f.ReviewByDefault = true;
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);

        // The send bypasses permissions: it has no owned execution, and its default decision approves, whatever the
        // host does by default.
        f.Provider.RequestPerSendPermission = true;
        var send = f.Accept(f.AdmitSend(new OwnedTextSendRequest("bypass", f.SessionId, "input")
            { Selection = choices.Current with { PermissionMode = SessionPermissionModes.Bypass } }));
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        Assert.AreEqual(SessionPermissionPolicy.Approve, f.Host.RuntimeService.GetPermissionPolicy(f.SessionId));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Observe(f.Track(f.Provider.SendPermission!))).Kind);
        Assert.HasCount(0, (await f.Observe(f.Host.RuntimeService.Permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask())).Entries);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
    }, sessionPermissionModes: true);

    [TestMethod]
    public Task SessionPermissionModes_AModeChosenWhileATurnRuns_AnswersWhatWaits_AndWhatComesNext() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        var permissions = f.Host.RuntimeService.Permissions;

        // The session asks first: a command and a file change of its running turn wait for the user.
        f.Provider.RequestPerSendPermission = true;
        var send = f.Accept(f.AdmitSend(new OwnedTextSendRequest("ask", f.SessionId, "input")
            { Selection = choices.Current with { PermissionMode = SessionPermissionModes.Ask } }));
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var command = f.Track(f.Provider.SendPermission!);
        var change = f.Track(f.Provider.FirstSendOptions!.OnPermissionRequest!(new AgentFileChangePermissionRequest(f.Provider.Descriptor.ProviderId,
            f.SessionId, DateTimeOffset.UtcNow, null, "owned-change", f.Provider.Options!.WorkingDirectory, null), CancellationToken.None));
        async Task<IReadOnlyList<SessionOwnedPermissionSnapshot>> WaitingAsync(int count)
        {
            for (var attempt = 0; attempt < 2000; attempt++)
            {
                var page = await f.Observe(permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask());
                if (page.Entries.Count == count) return page.Entries;
                await Task.Delay(5);
            }

            Assert.Fail($"{count} requests did not wait for the user.");
            throw new InvalidOperationException("Unreachable.");
        }

        await WaitingAsync(2);

        // Accept edits, chosen while the turn runs: the file change that waits is allowed, the command still waits.
        var edits = await f.Observe(f.Host.Commands.SetPermissionModeAsync(f.SessionId, SessionPermissionModes.AcceptEdits));
        Assert.AreEqual(new OwnedPermissionModeResult("ok", SessionPermissionModes.AcceptEdits), edits);
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Observe(change)).Kind);
        Assert.IsFalse(command.IsCompleted);
        Assert.AreEqual("inert fixture command", (await WaitingAsync(1)).Single().Request.Command);

        // Bypass: the command is allowed too, and what the turn asks next is allowed without waiting.
        Assert.AreEqual("ok", (await f.Observe(f.Host.Commands.SetPermissionModeAsync(f.SessionId, SessionPermissionModes.Bypass))).Status);
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Observe(command)).Kind);
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce,
            (await f.Observe(f.Track(f.Provider.FirstSendOptions!.OnPermissionRequest!(f.Provider.CommandRequest(), CancellationToken.None)))).Kind);
        await WaitingAsync(0);

        // A mode the provider does not offer is refused, and the session keeps its own.
        Assert.AreEqual(new OwnedPermissionModeResult("invalid_mode", null),
            await f.Observe(f.Host.Commands.SetPermissionModeAsync(f.SessionId, "plan")));
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
        Assert.AreEqual(SessionPermissionModes.Bypass, (await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId)))!.Current.PermissionMode);
    }, sessionPermissionModes: true);

    [TestMethod]
    public Task SessionPermissionModes_AModeThatAsksChosenWhileATurnRuns_ReviewsWhatTheTurnAsksNext() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        var permissions = f.Host.RuntimeService.Permissions;

        // The turn starts in Bypass: it has no review of its own, and what it asks is allowed.
        f.Provider.RequestPerSendPermission = true;
        var send = f.Accept(f.AdmitSend(new OwnedTextSendRequest("bypass", f.SessionId, "input")
            { Selection = choices.Current with { PermissionMode = SessionPermissionModes.Bypass } }));
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Observe(f.Track(f.Provider.SendPermission!))).Kind);

        // Ask, chosen while it runs: what it asks next waits for the user on the card of the session.
        Assert.AreEqual("ok", (await f.Observe(f.Host.Commands.SetPermissionModeAsync(f.SessionId, SessionPermissionModes.Ask))).Status);
        var next = f.Track(f.Provider.FirstSendOptions!.OnPermissionRequest!(f.Provider.CommandRequest(), CancellationToken.None));
        SessionOwnedPermissionSnapshot? entry = null;
        for (var attempt = 0; attempt < 2000 && entry is null; attempt++)
        {
            entry = (await f.Observe(permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask())).Entries.SingleOrDefault();
            if (entry is null) await Task.Delay(5);
        }

        Assert.IsNotNull(entry, "The request did not wait for the user.");
        Assert.IsFalse(next.IsCompleted);
        Assert.IsTrue(await f.Observe(permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.Deny, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Observe(next)).Kind);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
    }, sessionPermissionModes: true);

    [TestMethod]
    public Task SessionPermissionModes_ATurnTheOwnerDidNotSendAsksOnTheCardOfItsSession() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        f.Provider.ReleaseAll();
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        var permissions = f.Host.RuntimeService.Permissions;

        // The host bypasses permissions; the session asks first.
        var send = f.Accept(f.AdmitSend(new OwnedTextSendRequest("ask", f.SessionId, "input")
            { Selection = choices.Current with { PermissionMode = SessionPermissionModes.Ask } }));
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
        Assert.AreEqual(SessionPermissionPolicy.Review, f.Host.RuntimeService.GetPermissionPolicy(f.SessionId));

        // A request that belongs to no send of the owner (a prompt the host queued, a send of another session) reaches
        // the handler of the session: it waits for the user as a request of a send does, and takes the answer.
        async Task<SessionOwnedPermissionSnapshot> WaitingAsync()
        {
            for (var attempt = 0; attempt < 2000; attempt++)
            {
                var page = await f.Observe(permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask());
                if (page.Entries.Count == 1) return page.Entries[0];
                await Task.Delay(5);
            }

            Assert.Fail("The request did not wait for the user.");
            throw new InvalidOperationException("Unreachable.");
        }

        var allowed = f.Permission(f.Provider.Options!.OnPermissionRequest);
        var entry = await WaitingAsync();
        Assert.IsFalse(allowed.IsCompleted);
        Assert.AreEqual("inert fixture command", entry.Request.Command);
        CollectionAssert.AreEqual(new[] { f.SessionId }, (await f.Observe(permissions.ListWaitingSessionsAsync().AsTask())).ToArray());
        // What the host lists to other machines and to its servers as waiting for a person: a command to allow too, not only a question.
        CollectionAssert.AreEqual(new[] { f.SessionId }, (await f.Observe(f.Host.ListSessionsWaitingForPersonAsync().AsTask())).ToArray());
        Assert.IsTrue(await f.Observe(permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Observe(allowed)).Kind);

        var denied = f.Permission(f.Provider.Options!.OnPermissionRequest);
        var next = await WaitingAsync();
        Assert.AreNotEqual(entry.Handle.OperationId, next.Handle.OperationId, "Each request has a review of its own.");
        Assert.IsTrue(await f.Observe(permissions.ResolveOwnedCommandAsync(next.Handle, AgentPermissionDecisionKind.Deny, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Observe(denied)).Kind);

        // A request whose turn is stopped waits for nobody, and nothing is left of an answered review.
        using var stopped = new CancellationTokenSource();
        var cancelled = f.Track(f.Provider.Options!.OnPermissionRequest(f.Provider.CommandRequest(), stopped.Token));
        await WaitingAsync();
        await stopped.CancelAsync();
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await f.Observe(cancelled)).Kind);
        Assert.HasCount(0, (await f.Observe(permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask())).Entries);
        Assert.HasCount(0, await f.Observe(permissions.ListWaitingSessionsAsync().AsTask()));
    }, sessionPermissionModes: true);

    [TestMethod]
    public Task ManagedPolicy_TurnsOffBypass_ForEverySession_AndNarrowsTheOneThatRunsInIt() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        f.Provider.ReleaseAll();
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        var runtime = f.Host.RuntimeService;
        var provider = choices.Current.ProviderKey;
        var send = f.Accept(f.AdmitSend(new OwnedTextSendRequest("bypass", f.SessionId, "input")
            { Selection = choices.Current with { PermissionMode = SessionPermissionModes.Bypass } }));
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
        Assert.AreEqual(SessionPermissionPolicy.Approve, runtime.GetPermissionPolicy(f.SessionId));

        // The organization turns Bypass off: the session that runs in it is narrowed at once.
        runtime.ManagedPolicies.Set("copilot:test", new ManagedPolicy { Source = "GitHub Copilot", BypassPermissionsDisabled = true });
        for (var attempt = 0; attempt < 400 && runtime.GetEffectivePermissionMode(f.SessionId) != SessionPermissionModes.AcceptEdits; attempt++) await Task.Delay(5);
        Assert.AreEqual(SessionPermissionModes.AcceptEdits, runtime.GetEffectivePermissionMode(f.SessionId));
        Assert.AreEqual(SessionPermissionPolicy.AcceptEdits, runtime.GetPermissionPolicy(f.SessionId));

        // It is offered to no session any more, and choosing it is refused.
        var governed = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        CollectionAssert.DoesNotContain(governed!.PermissionModes.ToArray(), SessionPermissionModes.Bypass);
        CollectionAssert.DoesNotContain(f.Host.Commands.GetNewSessionPermissionModes(provider).Modes.ToArray(), SessionPermissionModes.Bypass);
        Assert.AreEqual("invalid_mode", (await f.Observe(f.Host.Commands.SetPermissionModeAsync(f.SessionId, SessionPermissionModes.Bypass))).Status);

        // Neither the host's own approval nor a session another one creates bypasses permissions.
        f.ReviewByDefault = false;
        Assert.AreEqual(SessionPermissionModes.Ask, runtime.GetNewSessionPermissionMode(provider));
        f.ReviewByDefault = true;
        Assert.AreEqual(SessionPermissionModes.AcceptEdits, runtime.GetCreatedSessionPermissionMode(f.SessionId, provider));

        // Once the policy is lifted, the mode is offered again; the narrowed session keeps the mode it was given.
        runtime.ManagedPolicies.Remove("copilot:test");
        CollectionAssert.Contains(f.Host.Commands.GetNewSessionPermissionModes(provider).Modes.ToArray(), SessionPermissionModes.Bypass);
        Assert.AreEqual(SessionPermissionModes.AcceptEdits, runtime.GetEffectivePermissionMode(f.SessionId));
    }, sessionPermissionModes: true);

    [TestMethod]
    [DataRow("copilot-sdk", "assisted")]
    [DataRow("copilot", "default")]
    [DataRow("openai-responses", "default")]
    [DataRow("anthropic", "default")]
    [DataRow("codex-cli", "default")]
    [DataRow("claude-code", "default")]
    public Task ManagedPolicy_AssistedDefaultRequiresProviderSupport(string type, string expected) => Fixture.RunAsync(async f =>
    {
        var descriptor = f.Provider.Descriptor with { ProviderType = type, PermissionModes = type switch
        {
            "copilot-sdk" => ["default", "acceptEdits", "assisted", "bypassPermissions"],
            "claude-code" => ["default", "acceptEdits", "auto", "bypassPermissions"],
            _ => [],
        } };
        f.Host.ModelProviderRegistry.RegisterOrReplace(descriptor, f.Provider.CreateRuntime);
        f.Host.RuntimeService.ManagedPolicies.Set("organization", new ManagedPolicy { DefaultPermissionMode = "assisted" });
        var choices = f.Host.Commands.GetNewSessionPermissionModes(descriptor.ProviderId.Value);
        Assert.AreEqual(expected, choices.DefaultMode);
        Assert.AreEqual(type == "copilot-sdk", choices.Modes.Contains("assisted"));
        f.Provider.ReleaseAll();
        var send = f.Accept(f.AdmitSend(new OwnedTextSendRequest("attach", f.SessionId, "input")));
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
        Assert.AreEqual(expected, f.Provider.Options!.PermissionMode);
    }, sessionPermissionModes: true);

    [TestMethod]
    public Task ManagedPolicy_GivesAnExplicitMode_ToAProviderWithModesOfItsOwn_ThatWouldStartInItsOwnSettings() => Fixture.RunAsync(async f =>
    {
        // Claude Code given no mode starts in the one of its own settings, which may be Bypass.
        f.Host.ModelProviderRegistry.RegisterOrReplace(
            f.Provider.Descriptor with { PermissionModes = ["default", "acceptEdits", "plan", "auto", "dontAsk", "bypassPermissions"] }, f.Provider.CreateRuntime);
        f.Provider.ExposeSelectionModels = true;
        f.Provider.ReleaseAll();
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        var send = f.Accept(f.AdmitSend(new OwnedTextSendRequest("attach", f.SessionId, "input") { Selection = choices.Current }));
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
        Assert.IsNull(f.Provider.Options!.PermissionMode, "no policy: the provider decides");

        f.Host.RuntimeService.ManagedPolicies.Set("copilot:test", new ManagedPolicy { BypassPermissionsDisabled = true });
        for (var attempt = 0; attempt < 400 && f.Provider.SessionPermissionMode is null; attempt++) await Task.Delay(5);
        Assert.AreEqual(SessionPermissionModes.Ask, f.Provider.SessionPermissionMode, "the attached session is given the mode the host runs it in");
    }, sessionPermissionModes: true);

    [TestMethod]
    public Task ManagedPolicy_ThatNowRequiresTheSandbox_ReleasesTheAttachmentOfASessionItSandboxes() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        f.Provider.ReleaseAll();
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        var send = f.Accept(f.AdmitSend(new OwnedTextSendRequest("bypass", f.SessionId, "input")
            { Selection = choices.Current with { PermissionMode = SessionPermissionModes.Bypass } }));
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
        var runtime = f.Host.RuntimeService;
        Assert.AreEqual(SessionPermissionModes.Bypass, runtime.GetEffectivePermissionMode(f.SessionId), "attached");

        // A provider may run its own tools in a process started outside the sandbox: the attachment goes, and the next
        // send starts it again inside.
        runtime.ManagedPolicies.Set("copilot:test", new ManagedPolicy { SandboxRequired = true, SandboxUnavailableBlocks = true });
        for (var attempt = 0; attempt < 400 && runtime.GetEffectivePermissionMode(f.SessionId) != SessionPermissionModes.Ask; attempt++) await Task.Delay(5);
        Assert.AreEqual(SessionPermissionModes.Ask, runtime.GetEffectivePermissionMode(f.SessionId), "a session that is not attached is taken to ask");
    }, sessionPermissionModes: true);

    [TestMethod]
    public Task ManagedPolicy_ThatMustBeReadAgain_LetsNoSessionSendUntilItIs() => Fixture.RunAsync(async f =>
    {
        f.Provider.ReleaseAll();
        var policies = f.Host.RuntimeService.ManagedPolicies;
        policies.Set("copilot:test", new ManagedPolicy { Source = "GitHub Copilot", BypassPermissionsDisabled = true, FreshPolicyMissing = true });

        var refused = f.Accept(f.AdmitSend(new OwnedTextSendRequest("refused", f.SessionId, "input")));
        var result = await f.Observe(refused.Completion);
        Assert.AreEqual(OwnedSessionCommandOutcome.Cancelled, result.Outcome);
        Assert.AreEqual(OwnedSessionCommandService.ManagedPolicyRefusedCode, result.Code);
        StringAssert.Contains(result.Message, "GitHub Copilot");

        policies.Set("copilot:test", new ManagedPolicy { Source = "GitHub Copilot", BypassPermissionsDisabled = true });
        var sent = f.Accept(f.AdmitSend(new OwnedTextSendRequest("sent", f.SessionId, "input")));
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(sent.Completion)).Outcome);
    }, sessionPermissionModes: true);

    [TestMethod]
    public Task SessionPermissionModes_ASessionAnotherOneCreatesDoesNotAsk_UnlessItTakesTheModeOfItsCreator() => Fixture.RunAsync(async f =>
    {
        f.Provider.ExposeSelectionModels = true;
        f.Provider.ReleaseAll();
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        var runtime = f.Host.RuntimeService;
        var provider = choices.Current.ProviderKey;
        SessionViewDescriptor Other(string? permissionMode) => new()
        {
            SessionId = "other", ProviderId = provider, ProviderKey = provider, WorkingDirectory = f.ProjectRoot, Kind = SessionViewKind.ProjectSession, PermissionMode = permissionMode,
        };

        // The creator asks first, in a host that bypasses permissions.
        var send = f.Accept(f.AdmitSend(new OwnedTextSendRequest("ask", f.SessionId, "input")
            { Selection = choices.Current with { PermissionMode = SessionPermissionModes.Ask } }));
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
        Assert.AreEqual(SessionPermissionPolicy.Review, runtime.GetPermissionPolicy(f.SessionId));

        // By default a session it creates does not ask: it needs no mode where the host bypasses, and is given the
        // mode that bypasses where the host asks. It hands a prompt to any session.
        Assert.IsNull(runtime.GetCreatedSessionPermissionMode(f.SessionId, provider));
        f.ReviewByDefault = true;
        Assert.AreEqual(SessionPermissionModes.Bypass, runtime.GetCreatedSessionPermissionMode(f.SessionId, provider));
        Assert.IsTrue(runtime.AcceptsPromptFrom(f.SessionId, Other(SessionPermissionModes.Bypass)));
        // A session that no session creates has the mode of the host.
        Assert.IsNull(runtime.GetCreatedSessionPermissionMode(null, provider));
        Assert.IsNull(runtime.GetCreatedSessionPermissionMode("nobody", provider));

        // When the user chose so, it asks what its creator asks: the mode is saved with it, whatever the host does.
        f.InheritPermissions = true;
        Assert.AreEqual(SessionPermissionModes.Ask, runtime.GetCreatedSessionPermissionMode(f.SessionId, provider));
        f.ReviewByDefault = false;
        Assert.AreEqual(SessionPermissionModes.Ask, runtime.GetCreatedSessionPermissionMode(f.SessionId, provider));
        // And its creator does not hand a prompt to a session that asks less than it does.
        Assert.IsFalse(runtime.AcceptsPromptFrom(f.SessionId, Other(SessionPermissionModes.Bypass)));
        Assert.IsFalse(runtime.AcceptsPromptFrom(f.SessionId, Other(SessionPermissionModes.AcceptEdits)));
        Assert.IsFalse(runtime.AcceptsPromptFrom(f.SessionId, Other(null)), "A session without a mode bypasses, as the host does.");
        Assert.IsTrue(runtime.AcceptsPromptFrom(f.SessionId, Other(SessionPermissionModes.Ask)));
        Assert.IsTrue(runtime.AcceptsPromptFrom(null, Other(SessionPermissionModes.Bypass)), "A caller that is no session.");
        f.ReviewByDefault = true;
        Assert.IsTrue(runtime.AcceptsPromptFrom(f.SessionId, Other(null)));
    }, sessionPermissionModes: true);

    [TestMethod]
    public Task SessionPermissionModes_ASessionThatTakesTheModeOfItsCreator_KeepsAModeOfTheProviderItHasToo() => Fixture.RunAsync(async f =>
    {
        f.Host.ModelProviderRegistry.RegisterOrReplace(
            f.Provider.Descriptor with { PermissionModes = ["default", "acceptEdits", "plan", "auto", "dontAsk", "bypassPermissions"] }, f.Provider.CreateRuntime);
        var other = new ControlledProvider("other-fixture");
        other.ReleaseAll();
        f.Host.ModelProviderRegistry.RegisterOrReplace(other.Descriptor, other.CreateRuntime);
        f.Provider.ExposeSelectionModels = true;
        f.Provider.ReleaseAll();
        var choices = await f.Observe(f.Host.Commands.GetSelectionChoicesAsync(f.SessionId));
        Assert.IsNotNull(choices);
        var runtime = f.Host.RuntimeService;
        var provider = choices.Current.ProviderKey;
        var send = f.Accept(f.AdmitSend(new OwnedTextSendRequest("auto", f.SessionId, "input")
            { Selection = choices.Current with { PermissionMode = "auto" } }));
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
        f.InheritPermissions = true;
        f.ReviewByDefault = true;

        // The creator decides in auto: a session of the same provider decides in auto too, not in Ask first.
        Assert.AreEqual("auto", runtime.GetCreatedSessionPermissionMode(f.SessionId, provider));
        // A provider without that mode asks first: the host reviews what it asks, as for its creator.
        Assert.AreEqual(SessionPermissionModes.Ask, runtime.GetCreatedSessionPermissionMode(f.SessionId, other.Descriptor.ProviderId.Value));

        Assert.AreEqual("ok", (await f.Observe(f.Host.Commands.SetPermissionModeAsync(f.SessionId, "dontAsk", CancellationToken.None))).Status);
        Assert.AreEqual("dontAsk", runtime.GetCreatedSessionPermissionMode(f.SessionId, provider));

        // A mode of the host is given as before.
        Assert.AreEqual("ok", (await f.Observe(f.Host.Commands.SetPermissionModeAsync(f.SessionId, SessionPermissionModes.AcceptEdits, CancellationToken.None))).Status);
        Assert.AreEqual(SessionPermissionModes.AcceptEdits, runtime.GetCreatedSessionPermissionMode(f.SessionId, provider));
        // And the two still count as asking the same: the creator hands its work to a session in either.
        SessionViewDescriptor Other(string? permissionMode) => new()
        {
            SessionId = "other", ProviderId = provider, ProviderKey = provider, WorkingDirectory = f.ProjectRoot, Kind = SessionViewKind.ProjectSession, PermissionMode = permissionMode,
        };
        Assert.AreEqual("ok", (await f.Observe(f.Host.Commands.SetPermissionModeAsync(f.SessionId, "auto", CancellationToken.None))).Status);
        Assert.IsTrue(runtime.AcceptsPromptFrom(f.SessionId, Other("auto")));
        Assert.IsTrue(runtime.AcceptsPromptFrom(f.SessionId, Other(SessionPermissionModes.Ask)));
    }, sessionPermissionModes: true);

    [TestMethod]
    public Task DifferentProviderSelection_IsAdmittedThenFailsPreparationWithoutReplacingSource() => Fixture.RunAsync(async f =>
    {
        // This helper completes a real owned Send and commits the fake idle event; it does not compact.
        await f.PrepareCompact();
        var before = await f.Observe(f.Host.RuntimeService.GetCurrentStateAsync(f.SessionId));
        Assert.IsNotNull(before.Entry);
        Assert.IsNull(before.Entry.ActiveRunId);
        var sourceCounts = (f.Provider.Creates, f.Provider.Resumes, f.Provider.Sends,
            f.Provider.Aborts, f.Provider.RuntimeStops, f.Provider.RuntimeDisposals, f.Provider.SessionDisposals);
        var target = new ControlledProvider("other-fixture");
        target.ReleaseAll(); // Even an unexpected target invocation must remain drainable on assertion failure.
        f.Host.ModelProviderRegistry.RegisterOrReplace(target.Descriptor, target.CreateRuntime);
        f.Provider.ExposeSelectionModels = true;
        var releaseChoices = f.NewGate();
        f.Provider.ProbeDependency = releaseChoices.Task;
        var selection = new OwnedSessionSelection(target.Descriptor.ProviderId.Value, "default", "fixture-model", null);
        var request = new OwnedTextSendRequest("different-provider", f.SessionId, "  immutable input\r\n ") { Selection = selection };
        var receipt = f.Accept(f.AdmitSend(request));
        await f.ObserveReadiness(f.Provider.ProbeStarted.Task, receipt, "current-provider choices");
        Assert.IsFalse(receipt.Completion.IsCompleted);

        using var waiterCancellation = new CancellationTokenSource();
        var waiter = CanceledWaiterAsync();
        waiterCancellation.Cancel();
        await f.Observe(waiter);
        Assert.IsFalse(receipt.Completion.IsCompleted, "Canceling observation does not settle preparation or release its slot.");
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Busy,
            f.AdmitSend(request with { ClientRequestId = "replacement-while-pending" }).Kind);
        CheckRetainedRequest();
        await CheckSourceAsync();

        releaseChoices.TrySetResult();
        var result = await f.Observe(receipt.Completion);
        Assert.AreEqual(OwnedSessionCommandOutcome.Failed, result.Outcome);
        Assert.AreEqual("preparation_failed", result.Code, "This is an admitted preparation failure, not a pre-admission refusal.");
        CheckRetainedRequest();
        await CheckSourceAsync();

        async Task CanceledWaiterAsync()
        {
            try { await receipt.Completion.WaitAsync(waiterCancellation.Token); Assert.Fail("Expected canceled observation."); }
            catch (OperationCanceledException) when (waiterCancellation.IsCancellationRequested) { }
        }

        void CheckRetainedRequest()
        {
            var replay = f.AdmitSend(request);
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Replay, replay.Kind);
            Assert.AreSame(receipt, replay.Receipt);
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSend(request with { Text = "changed input" }).Kind);
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict,
                f.AdmitSend(request with { Selection = selection with { ProviderKey = f.Provider.Descriptor.ProviderId.Value } }).Kind);
            Assert.AreEqual("different-provider", request.ClientRequestId);
            Assert.AreEqual("  immutable input\r\n ", request.Text);
            Assert.AreEqual(selection, request.Selection);
        }

        async Task CheckSourceAsync()
        {
            var current = await f.Observe(f.Host.RuntimeService.GetCurrentStateAsync(f.SessionId));
            Assert.AreEqual(before, current, "Runtime/attachment identity, transition state and source configuration must remain unchanged.");
            Assert.AreEqual(sourceCounts, (f.Provider.Creates, f.Provider.Resumes, f.Provider.Sends,
                f.Provider.Aborts, f.Provider.RuntimeStops, f.Provider.RuntimeDisposals, f.Provider.SessionDisposals));
            Assert.AreEqual((0, 0, 0, 0, 0, 0, 0, 0), (target.RuntimeStarts, target.Creates, target.Resumes, target.Sends,
                target.Aborts, target.RuntimeStops, target.RuntimeDisposals, target.SessionDisposals));
        }
    });

    [TestMethod]
    public void PluginEnvironment_UsesExplicitSnapshotWithoutAmbientFallback()
    {
        var options = new CodeAltaHostOptions
        {
            PluginEnvironment = FrozenDictionary<string, string?>.Empty,
        };
        var operationOptions = CodeAltaHost.CreatePluginOperationOptions(
            options,
            new CatalogOptions { GlobalRoot = @"Q:\owned-global" },
            new ProjectDescriptor { Id = "literal-project", ProjectPath = @"Q:\owned-project" });
        Assert.AreEqual(0, operationOptions.Environment.Count);
        Assert.AreEqual("literal-project", operationOptions.ProjectId);
        Assert.AreEqual(@"Q:\owned-project", operationOptions.ProjectPath);
    }

    [TestMethod]
    public void PluginEnvironment_CopiesUsingCaseInsensitiveKeys()
    {
        var supplied = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["MiXeD"] = "before",
            ["NullValue"] = null,
        };
        var operationOptions = CodeAltaHost.CreatePluginOperationOptions(
            new CodeAltaHostOptions { PluginEnvironment = supplied },
            new CatalogOptions { GlobalRoot = @"Q:\owned-global" },
            new ProjectDescriptor { Id = "literal-project", ProjectPath = @"Q:\owned-project" });
        supplied["MiXeD"] = "after";
        supplied["added"] = "later";
        Assert.AreNotSame(supplied, operationOptions.Environment);
        Assert.AreEqual(2, operationOptions.Environment.Count);
        Assert.AreEqual("before", operationOptions.Environment["mixed"]);
        Assert.IsTrue(operationOptions.Environment.TryGetValue("nullvalue", out var nullValue));
        Assert.IsNull(nullValue);
        Assert.IsFalse(operationOptions.Environment.ContainsKey("added"));
    }

    [TestMethod]
    public void BuiltInRoot_RejectsNonAbsolutePaths()
    {
        Assert.Throws<ArgumentNullException>(() => new BuiltInCodeAltaSkillRootProvider(null!));
        foreach (var path in new[] { "", " ", "relative", "../relative", "C:relative", "\\rooted" })
            Assert.Throws<ArgumentException>(() => new BuiltInCodeAltaSkillRootProvider(path));
    }

    [TestMethod]
    public async Task BuiltInRoot_ReturnsExplicitRootWithUnchangedIdentityAndPrecedence()
    {
        var root = Path.DirectorySeparatorChar == '\\' ? @"Q:\owned-skills" : "/owned-skills";
        var provider = new BuiltInCodeAltaSkillRootProvider(root);
        var roots = await provider.GetRootsAsync(new SkillDiscoveryContext());
        Assert.HasCount(1, roots);
        Assert.AreEqual(Path.GetFullPath(root), roots[0].RootPath);
        Assert.AreEqual("builtin:codealta", roots[0].SourceId);
        Assert.AreEqual(SkillSourceKind.Builtin, roots[0].SourceKind);
        Assert.AreEqual(SkillScopeKind.Builtin, roots[0].Scope);
        Assert.AreEqual(SkillRootPrecedence.Builtin, roots[0].Precedence);
    }

    [TestMethod]
    public void BuiltInRoot_ValidatesContextAndCancellationWithoutDiscovery()
    {
        var provider = new BuiltInCodeAltaSkillRootProvider();
        Assert.Throws<ArgumentNullException>(() => provider.GetRootsAsync(null!));
        Assert.Throws<OperationCanceledException>(() => provider.GetRootsAsync(new SkillDiscoveryContext(), new CancellationToken(true)));
    }

    [TestMethod]
    public Task AdmitSend_UsesRealHostRuntimeAndRegisteredSessionProvider() => Fixture.RunAsync(async f =>
    {
        var receipt = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, receipt, "send");
        Assert.AreEqual(f.SessionId, f.Provider.LastSessionId);
        Assert.AreEqual(1, f.Provider.RuntimeStarts);
        Assert.AreEqual(1, f.Provider.Sends);
        Assert.AreEqual(f.ProjectRoot, f.Provider.Options!.WorkingDirectory);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(receipt.Completion)).Outcome);
    });

    [TestMethod]
    public Task AdmitSend_ReturnsReceiptBeforeProviderCompletion() => Fixture.RunAsync(async f =>
    {
        var receipt = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, receipt, "send");
        Assert.IsFalse(receipt.Completion.IsCompleted);
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(receipt.Completion);
    });

    [TestMethod]
    public Task DurableHeader_ResumesDuringOwnedPreparation() => Fixture.RunAsync(async f =>
    {
        Assert.AreEqual(0, f.Provider.Resumes);
        var receipt = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, receipt, "send");
        Assert.AreEqual(1, f.Provider.Resumes);
        Assert.AreEqual(0, f.Provider.Creates);
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(receipt.Completion);
    });

    [TestMethod]
    public Task ResumeNotFound_UsesExistingStartFallback() => Fixture.RunAsync(async f =>
    {
        f.Provider.ResumeNotFound = true;
        var receipt = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, receipt, "send");
        Assert.AreEqual(1, f.Provider.Resumes);
        Assert.AreEqual(1, f.Provider.Creates);
        Assert.AreEqual(f.SessionId, f.Provider.LastSessionId);
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(receipt.Completion);
    });

    [TestMethod]
    public Task AdmissionCancellation_DoesNotCancelAcceptedExecution() => Fixture.RunAsync(async f =>
    {
        using var caller = new CancellationTokenSource();
        var request = new OwnedTextSendRequest("send", f.SessionId, "text");
        var receipt = f.Accept(f.AdmitSend(request, caller.Token));
        var cancellation = f.Track(caller.CancelAsync());
        await f.Observe(cancellation);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, receipt, "send");
        Assert.IsFalse(f.Provider.SendToken.IsCancellationRequested);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(receipt.Completion)).Outcome);
        Assert.Throws<OperationCanceledException>(() => f.AdmitSend(request with { ClientRequestId = "cancelled" }, caller.Token));
    });

    [TestMethod]
    public Task Retry_ReturnsSameReceiptAndRejectsConflictingPayload() => Fixture.RunAsync(async f =>
    {
        Assert.Throws<ArgumentException>(() => f.AdmitSend(new("leading", " " + f.SessionId, "text")));
        Assert.Throws<ArgumentException>(() => f.AdmitSend(new("trailing", f.SessionId + " ", "text")));
        var receipt = f.Send();
        var retry = f.AdmitSend(new("send", f.SessionId.ToUpperInvariant(), "text"));
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Replay, retry.Kind);
        Assert.AreSame(receipt, retry.Receipt);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSend(new("send", f.SessionId, "different")).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitAbort(new("send", receipt.OperationId)).Kind);
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(receipt.Completion);
        Assert.AreSame(receipt, f.AdmitSend(new("send", f.SessionId, "text")).Receipt);
    });

    [TestMethod]
    public Task ReceiptCapacity_MakesRoomWithSettledReceiptsAndNeverRunsAnExpiredKeyAgain() => Fixture.RunAsync(async f =>
    {
        Assert.AreEqual(2, f.Host.Commands.ReceiptCapacity);
        var first = f.Send("first");
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(first.Completion);
        var second = f.Send("second");
        await f.ObserveReadiness(f.Provider.SecondSendStarted.Task, second, "second send");
        Assert.IsTrue(f.Host.Commands.HasCapacity, "A settled receipt is room for a new command.");

        // A command that is refused for another reason takes nobody's place: the first receipt still answers its retry.
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Busy, f.AdmitSend(new("busy", f.SessionId, "text")).Kind);
        Assert.AreSame(first, f.AdmitSend(new("first", f.SessionId, "text")).Receipt);

        // A new command takes the place of the oldest settled receipt. Its key stays known: it is not run again,
        // whatever comes with it.
        var late = f.Abort(first, "late");
        Assert.AreEqual("already_terminal", (await f.Observe(late.Completion)).Code);
        var expired = f.AdmitSend(new("first", f.SessionId, "text"));
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Expired, expired.Kind);
        Assert.IsNull(expired.Receipt);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Expired, f.AdmitSend(new("first", f.SessionId, "other text")).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Expired, f.AdmitAbort(new("first", second.OperationId)).Kind);
        Assert.AreEqual(2, f.Provider.Sends);
        // Nothing of a send whose receipt made room is left to abort.
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.UnknownTarget, f.AdmitAbort(new("too-late", first.OperationId)).Kind);

        // A pending command is never forgotten: once every kept receipt is pending, a new command is refused.
        var abort = f.Abort(second);
        await f.ObserveReadiness(f.Provider.AbortStarted.Task, abort, "abort");
        Assert.IsFalse(f.Host.Commands.HasCapacity);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Capacity, f.AdmitAbort(new("full", second.OperationId)).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Capacity, f.AdmitSend(new("full-send", f.SessionId, "text")).Kind);
        Assert.AreSame(second, f.AdmitSend(new("second", f.SessionId, "text")).Receipt);
        Assert.AreSame(abort, f.AdmitAbort(new("abort", second.OperationId)).Receipt);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Expired, f.AdmitAbort(new("late", first.OperationId)).Kind);

        // Once they settle, commands are accepted again, for as long as the host runs.
        f.Provider.ReleaseAll();
        await f.Observe(abort.Completion);
        await f.Observe(second.Completion);
        for (var index = 0; index < 6; index++)
        {
            var next = f.Send("next-" + index);
            Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(next.Completion)).Outcome);
        }

        Assert.AreEqual(8, f.Provider.Sends);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Expired, f.AdmitSend(new("second", f.SessionId, "text")).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Expired, f.AdmitSend(new("next-0", f.SessionId, "text")).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Replay, f.AdmitSend(new("next-5", f.SessionId, "text")).Kind);
        Assert.AreEqual(8, f.Provider.Sends);
    }, capacity: 2);

    [TestMethod]
    public void ExpiredKeys_RememberTheMostRecentOnes()
    {
        var keys = new OwnedSessionCommandService.ExpiredKeys(3);
        foreach (var key in new[] { "a", "b", "c", "b" }) keys.Add(key);
        Assert.AreEqual(3, keys.Count);
        Assert.IsTrue(keys.Contains("a") && keys.Contains("b") && keys.Contains("c"));
        Assert.IsFalse(keys.Contains("A"), "Keys are compared as they are written.");

        // One more than it keeps: the oldest one is no longer known.
        keys.Add("d");
        Assert.AreEqual(3, keys.Count);
        Assert.IsFalse(keys.Contains("a"));
        Assert.IsTrue(keys.Contains("b") && keys.Contains("c") && keys.Contains("d"));
        Assert.ThrowsExactly<ArgumentNullException>(() => keys.Add(null!));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new OwnedSessionCommandService.ExpiredKeys(0));
    }

    [TestMethod]
    public Task ConcurrentAdmission_ReservesBeforeLookupAndAllowsOneActiveSend() => Fixture.RunAsync(async f =>
    {
        Assert.Throws<ArgumentException>(() => f.AdmitSend(new("alias", "\t" + f.SessionId + "\n", "text")));
        var launch = f.NewGate();
        async Task<OwnedSessionCommandAdmission> Admit(string id)
        {
            await launch.Task.ConfigureAwait(false);
            return f.AdmitSend(new(id, f.SessionId, "text"));
        }
        var first = f.Track(Admit("first"));
        var second = f.Track(Admit("second"));
        launch.TrySetResult();
        var a = await f.Observe(first);
        var b = await f.Observe(second);
        var accepted = a.Kind == OwnedSessionCommandAdmissionKind.Accepted ? a : b;
        var rejected = ReferenceEquals(accepted, a) ? b : a;
        var receipt = f.Accept(accepted);
        Assert.Throws<ArgumentException>(() => f.AdmitSend(new("active-alias", f.SessionId + " ", "text")));
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Busy, rejected.Kind);
        // The source fixture, not this provider barrier, proves reservation precedes lookup.
        await f.ObserveReadiness(f.Provider.SendStarted.Task, receipt, "send");
        Assert.AreEqual(1, f.Provider.Sends);
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(receipt.Completion);
    });

    [TestMethod]
    public Task CapturedRequest_DoesNotExposeMutableDescriptorOrOptions() => Fixture.RunAsync(async f =>
    {
        var request = new OwnedTextSendRequest("send", f.SessionId, "captured");
        var receipt = f.Accept(f.AdmitSend(request));
        request = request with { Text = "replacement", SessionId = "different" };
        await f.ObserveReadiness(f.Provider.SendStarted.Task, receipt, "send");
        Assert.AreEqual(f.SessionId, receipt.SessionId);
        Assert.AreEqual("captured", f.Provider.Input!.Items.OfType<AgentInputItem.Text>().Single().Value);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSend(request).Kind);
        Assert.AreEqual("fixture-model", f.Provider.Options!.Model);
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(receipt.Completion);
    });

    [TestMethod]
    public Task Abort_BeforeExecutionDoesNotStartProviderWork() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        var abort = f.Abort(send);
        f.Provider.ReleasePreparation.TrySetResult();
        f.Provider.ReleaseAbort.TrySetResult();
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(abort.Completion);
        Assert.AreEqual(OwnedSessionCommandOutcome.Cancelled, (await f.Observe(send.Completion)).Outcome);
        Assert.AreEqual(0, f.Provider.Sends);
    }, holdPreparation: true);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task Abort_DuringCreationWaitsForAttachmentAndCallsActualAbort(bool reviewPermissions) => Fixture.RunAsync(async f =>
    {
        f.Provider.RequestPreparationPermission = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.PreparationStarted.Task, send, "preparation");
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, f.Provider.PreparationDecision);
        var abort = f.Abort(send);
        Assert.IsFalse(abort.Completion.IsCompleted);
        Assert.AreEqual(0, f.Provider.Aborts);
        f.Provider.ReleasePreparation.TrySetResult();
        await f.ObserveReadiness(f.Provider.AbortStarted.Task, abort, "abort");
        Assert.AreEqual(1, f.Provider.Aborts);
        Assert.AreEqual(0, f.Provider.Sends);
        f.Provider.ReleaseAbort.TrySetResult();
        await f.Observe(abort.Completion);
        await f.Observe(send.Completion);
    }, holdPreparation: true, reviewPermissions: reviewPermissions);

    [TestMethod]
    public Task Abort_DuringSendUsesReservedRuntimeRoute() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var abort = f.Abort(send);
        await f.ObserveReadiness(f.Provider.AbortStarted.Task, abort, "abort");
        Assert.IsFalse(send.Completion.IsCompleted);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Busy, f.AdmitSend(new("next", f.SessionId, "text")).Kind);
        f.Provider.ReleaseAbort.TrySetResult();
        // Entering the abort route does not mean cancellation has reached the provider's send token.
        await f.ObserveReadiness(f.Provider.SendCancelled.Task, send, "send cancellation");
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(abort.Completion);
        Assert.AreEqual(OwnedSessionCommandOutcome.Cancelled, (await f.Observe(send.Completion)).Outcome);
    });

    [TestMethod]
    public Task Abort_RetriesShareControlAndCannotReachNextSend() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var abort = f.Abort(send);
        var alias = f.Abort(send, "alias");
        Assert.AreSame(abort, f.AdmitAbort(new("abort", send.OperationId)).Receipt);
        await f.ObserveReadiness(f.Provider.AbortStarted.Task, abort, "abort");
        Assert.AreEqual(1, f.Provider.Aborts);
        f.Provider.ReleaseAbort.TrySetResult();
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(abort.Completion);
        await f.Observe(alias.Completion);
        await f.Observe(send.Completion);
        var next = f.Send("next");
        await f.ObserveReadiness(f.Provider.SecondSendStarted.Task, next, "second send");
        var late = f.Abort(send, "late");
        Assert.AreEqual("already_terminal", (await f.Observe(late.Completion)).Code);
        Assert.AreEqual(1, f.Provider.Aborts);
        f.Provider.ReleaseSecondSend.TrySetResult();
        await f.Observe(next.Completion);
    });

    [TestMethod]
    public Task PreparationFailure_DoesNotCallMissingEntryAbort() => Fixture.RunAsync(async f =>
    {
        f.Provider.FailPreparation = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.PreparationStarted.Task, send, "preparation");
        var abort = f.Abort(send);
        f.Provider.ReleasePreparation.TrySetResult();
        Assert.AreEqual("not_attached", (await f.Observe(abort.Completion)).Code);
        Assert.AreEqual("preparation_failed", (await f.Observe(send.Completion)).Code);
        Assert.AreEqual(0, f.Provider.Aborts);
    }, holdPreparation: true);

    [TestMethod]
    public Task Dispose_JoinsPreparationSendAndControlBeforeDependencies() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.PreparationStarted.Task, send, "preparation");
        var disposal = f.BeginDisposal();
        Assert.IsFalse(disposal.IsCompleted);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Closed, f.AdmitSend(new("closed", f.SessionId, "text")).Kind);
        Assert.AreEqual(0, f.Provider.RuntimeDisposals);
        f.Provider.ReleasePreparation.TrySetResult();
        await f.ObserveReadiness(f.Provider.AbortStarted.Task, send, "disposal abort");
        Assert.IsFalse(disposal.IsCompleted);
        Assert.AreEqual(0, f.Provider.RuntimeDisposals);
        f.Provider.ReleaseAbort.TrySetResult();
        await f.Observe(send.Completion);
        await f.Observe(disposal);
        Assert.AreEqual(1, f.Provider.RuntimeDisposals);
        Assert.AreEqual(0, f.Provider.EarlyDisposals);
    }, capacity: 1, holdPreparation: true);

    [TestMethod]
    public Task Dispose_HasNothingToAbortForASendWhoseSessionWasDetached() => Fixture.RunAsync(async f =>
    {
        // The send is prepared, which attaches its session, and is held just before it reaches the runtime.
        var starting = f.NewGate();
        f.Host.Commands.SendStarting = (_, cancellation) =>
        {
            starting.TrySetResult();
            return Task.Delay(Timeout.Infinite, cancellation);
        };
        var send = f.Send();
        await f.ObserveReadiness(starting.Task, send, "send starting");
        f.Provider.ReleaseAll();
        Assert.IsTrue(await f.Observe(f.Host.RuntimeService.DetachRuntimeSessionAsync(f.SessionId)));
        var aborts = f.Provider.Aborts;
        // The control of the send finds its session detached, with no run left: the disposal does not fail on it.
        await f.Observe(f.Host.Commands.DisposeAsync().AsTask());
        Assert.AreEqual(OwnedSessionCommandOutcome.Cancelled, (await f.Observe(send.Completion)).Outcome);
        Assert.AreEqual(aborts, f.Provider.Aborts);
        // Anyone else who aborts the session is still told that it is not attached.
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Host.RuntimeService.AbortAsync(f.SessionId).WithinAsync(TestDeadlines.Hang));
    });

    [TestMethod]
    public Task Dispose_HasNothingToAbortForASendWhoseSessionIsBeingDetached() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        // The detach cancels the send, aborts it, and waits for it.
        var closing = f.Track(f.Host.RuntimeService.DetachRuntimeSessionAsync(f.SessionId));
        await f.Observe(f.Provider.SendCancelled.Task);
        await f.Observe(f.Provider.AbortStarted.Task);
        Assert.IsFalse(closing.IsCompleted);
        // The control of the send finds the attachment retiring, which ends its runs itself: the disposal joins the
        // send and does not fail on it.
        var disposal = f.Track(f.Host.Commands.DisposeAsync().AsTask());
        Assert.IsFalse(disposal.IsCompleted);
        f.Provider.ReleaseAll();
        Assert.IsTrue(await f.Observe(closing));
        await f.Observe(disposal);
        Assert.IsTrue(send.Completion.IsCompleted);
        Assert.AreEqual(1, f.Provider.Aborts);
    });

    [TestMethod]
    public Task ProviderFault_IsObservedAndRetainedInReceipt() => Fixture.RunAsync(async f =>
    {
        f.Provider.FailSend = true;
        var receipt = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, receipt, "send");
        f.Provider.ReleaseSend.TrySetResult();
        var result = await f.Observe(receipt.Completion);
        Assert.AreEqual(OwnedSessionCommandOutcome.Failed, result.Outcome);
        Assert.AreEqual("send_failed", result.Code);
        Assert.AreSame(receipt, f.AdmitSend(new("send", f.SessionId, "text")).Receipt);
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task Interactions_DenyPermissionAndCancelUserInput(bool reviewPermissions) => Fixture.RunAsync(async f =>
    {
        f.Provider.RequestInteractions = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, f.Provider.PermissionDecision);
        Assert.IsTrue(f.Provider.InputCancelled);
        Assert.IsTrue(f.Provider.Options!.Tools is null || f.Provider.Options.Tools.Count == 0);
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(send.Completion);
    }, reviewPermissions: reviewPermissions);

    [TestMethod]
    public Task OwnedPermission_DefaultAndPreparationRemainDenied() => Fixture.RunAsync(async f =>
    {
        f.Provider.RequestPreparationPermission = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, f.Provider.PreparationDecision);
        // The send reviews nothing: its default decision, fixed when it started, denies.
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Observe(f.Permission(f.Provider.FirstSendOptions!.OnPermissionRequest!))).Kind);
        Assert.IsNull(f.Provider.FirstSendOptions.RunLifecycle);
        var denied = f.Permission(f.Provider.Options!.OnPermissionRequest);
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Observe(denied)).Kind);
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(send.Completion);
    });

    [TestMethod]
    public Task OwnedPermission_OptInUsesActualPerSendCallbackWithNullRunAndNoneToken() => Fixture.RunAsync(async f =>
    {
        f.Provider.RequestPreparationPermission = true;
        f.Provider.RequestPerSendPermission = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, f.Provider.PreparationDecision);
        Assert.IsNotNull(f.Provider.FirstSendOptions!.OnPermissionRequest);
        var pending = f.Track(f.Provider.SendPermission!);
        var handle = await f.PendingHandle();
        Assert.IsNull(handle.RunId);
        Assert.AreEqual(f.SessionId, handle.SessionId);
        Assert.IsFalse(await f.Observe(f.Host.RuntimeService.Permissions.ResolveAsync(handle, AgentPermissionDecisionKind.AllowForSession).AsTask()));
        Assert.IsTrue(await f.Observe(f.Host.RuntimeService.Permissions.ResolveAsync(handle, AgentPermissionDecisionKind.AllowOnce).AsTask()));
        // Decision is inert data: this fake never executes a tool, shell or model turn.
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Observe(pending)).Kind);
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Observe(f.Permission(f.Provider.Options!.OnPermissionRequest))).Kind);
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(send.Completion);
    }, reviewPermissions: true);

    [TestMethod]
    public Task OwnedPermission_PublicOwnedReviewUsesActualReceiptRuntimeAndAttachment() => Fixture.RunAsync(async f =>
    {
        f.Provider.RequestPerSendPermission = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var pending = f.Track(f.Provider.SendPermission!);
        var permissions = f.Host.RuntimeService.Permissions;
        var page = await f.Observe(permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask());
        var current = await f.Observe(f.Host.RuntimeService.GetCurrentStateAsync(f.SessionId, CancellationToken.None));
        Assert.HasCount(1, page.Entries);
        Assert.IsFalse(page.HasMore);
        Assert.IsNotNull(current.Entry);
        var entry = page.Entries.Single();
        Assert.AreEqual(send.OperationId, entry.Handle.OperationId);
        Assert.AreEqual(current.RuntimeInstanceId, entry.Handle.RuntimeInstanceId);
        Assert.AreNotEqual(Guid.Empty, entry.Handle.RuntimeInstanceId);
        Assert.AreEqual(current.Entry.AttachmentGeneration, entry.Handle.AttachmentGeneration);
        Assert.IsTrue(entry.Handle.AttachmentGeneration > 0);
        Assert.AreEqual(f.SessionId, entry.Handle.Attempt.SessionId);
        Assert.IsNull(entry.Handle.Attempt.RunId); // Do not invent a run from the separate current-runtime observation.
        Assert.AreEqual("owned-permission", entry.Handle.Attempt.InteractionId);
        Assert.AreNotEqual(Guid.Empty, entry.Handle.Attempt.AttemptId);
        Assert.AreEqual(entry.Handle.Attempt, entry.Request.Handle);
        Assert.AreEqual(f.Provider.Descriptor.ProviderId, entry.Request.ProviderId);
        Assert.AreEqual("commandExecution", entry.Request.Kind);
        Assert.AreEqual("inert fixture command", entry.Request.Command);
        Assert.AreEqual(f.ProjectRoot, entry.Request.WorkingDirectory);
        Assert.AreEqual("fixture", entry.Request.Reason);
        Assert.IsNull(entry.Request.GrantRoot);
        Assert.IsFalse(pending.IsCompleted);
        Assert.IsTrue(await f.Observe(permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask()));
        // AllowOnce is inert decision data here: the unchanged fake cannot execute a tool or model turn.
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Observe(pending)).Kind);
        Assert.IsFalse(await f.Observe(permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask()));
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
        Assert.HasCount(0, (await f.Observe(permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask())).Entries);
    }, reviewPermissions: true);

    // What the user says with a denial reaches the request with the denial, in one answer: sent after it, as a prompt, it
    // reached the model one request late, after the model had answered the bare denial (#489).
    [TestMethod]
    public Task OwnedPermission_DeniedWithWords_GivesTheRequestTheDenialAndTheWordsTogether() => Fixture.RunAsync(async f =>
    {
        f.Provider.RequestPerSendPermission = true;
        f.Provider.RequestedDenialTakesFeedback = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var pending = f.Track(f.Provider.SendPermission!);
        var permissions = f.Host.RuntimeService.Permissions;
        var entry = (await f.Observe(permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask())).Entries.Single();
        Assert.IsTrue(entry.Request.DenialTakesFeedback, "the review knows the request takes the words");

        // Words go with a denial only, and within the limit: the request keeps waiting, for an answer that is sent another way.
        Assert.IsFalse(await f.Observe(permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.AllowOnce, "run it in tmp", CancellationToken.None).AsTask()));
        Assert.IsFalse(await f.Observe(permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.Deny, new string('x', SessionPermissionService.UserFeedbackLimit + 1), CancellationToken.None).AsTask()));
        Assert.IsFalse(pending.IsCompleted);

        Assert.IsTrue(await f.Observe(permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.Deny, "  run it in tmp instead \n", CancellationToken.None).AsTask()));
        var decision = await f.Observe(pending);
        Assert.AreEqual((AgentPermissionDecisionKind.Deny, AgentPermissionDecisionSource.User, "run it in tmp instead"), (decision.Kind, decision.Source, decision.UserFeedback));
        Assert.AreEqual("The user denied this action in CodeAlta. The user said: run it in tmp instead", decision.DescribeDenial());
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
    }, reviewPermissions: true);

    // A request whose answer carries no text (an ACP agent, Codex) refuses the words rather than lose them: the window
    // sends them as a prompt.
    [TestMethod]
    public Task OwnedPermission_ThatTakesNoWords_RefusesADenialWithWords_AndStillWaits() => Fixture.RunAsync(async f =>
    {
        f.Provider.RequestPerSendPermission = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var pending = f.Track(f.Provider.SendPermission!);
        var permissions = f.Host.RuntimeService.Permissions;
        var entry = (await f.Observe(permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask())).Entries.Single();
        Assert.IsFalse(entry.Request.DenialTakesFeedback);

        Assert.IsFalse(await f.Observe(permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.Deny, "run it in tmp instead", CancellationToken.None).AsTask()));
        Assert.IsFalse(pending.IsCompleted);
        Assert.IsTrue(await f.Observe(permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.Deny, "  ", CancellationToken.None).AsTask()), "blank words are no words");
        Assert.IsNull((await f.Observe(pending)).UserFeedback);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
    }, reviewPermissions: true);

    [TestMethod]
    public Task OwnedPermission_TooLongToShowInFull_WaitsForTheUserShortened() => Fixture.RunAsync(async f =>
    {
        // A long heredoc, with a long reason: the request is shown cut, says so, and waits for the user instead of
        // being denied unseen.
        f.Provider.RequestedCommand = "cat > notes.md <<'EOF'\n" + new string('x', 20_000) + "\nEOF";
        f.Provider.RequestedReason = new string('r', 5_000);
        f.Provider.RequestPerSendPermission = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var pending = f.Track(f.Provider.SendPermission!);
        var permissions = f.Host.RuntimeService.Permissions;
        var entry = (await f.Observe(permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask())).Entries.Single();
        Assert.IsTrue(entry.Request.Shortened);
        Assert.AreEqual(SessionPermissionService.OwnedCommandLimit, entry.Request.Command!.Length);
        StringAssert.StartsWith(entry.Request.Command, "cat > notes.md <<'EOF'\nxxx");
        Assert.AreEqual(SessionPermissionService.OwnedReasonLimit, entry.Request.Reason!.Length);
        Assert.IsFalse(pending.IsCompleted);
        Assert.IsTrue(await f.Observe(permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.Deny, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Observe(pending)).Kind);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
    }, reviewPermissions: true);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task OwnedPermission_SendReturnCancelsPendingAndOldDelegateCannotJoinReusedCoordinator(bool failSend) => Fixture.RunAsync(async f =>
    {
        f.Provider.FailSend = failSend;
        var first = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, first, "first send");
        var old = f.Provider.FirstSendOptions!.OnPermissionRequest!;
        var pending = f.Permission(old);
        var oldHandle = await f.PendingHandle();
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(first.Completion);
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await f.Observe(pending)).Kind);
        f.Provider.FailSend = false;
        var second = f.Send("second");
        await f.ObserveReadiness(f.Provider.SecondSendStarted.Task, second, "second send");
        Assert.AreEqual(1, f.Provider.Resumes, "The actual coordinator must be reused.");
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Observe(f.Permission(old))).Kind);
        var current = f.Permission(f.Provider.SecondSendOptions!.OnPermissionRequest!);
        var handle = await f.PendingHandle();
        Assert.AreNotEqual(oldHandle.AttemptId, handle.AttemptId);
        Assert.IsFalse(await f.Observe(f.Host.RuntimeService.Permissions.ResolveAsync(oldHandle, AgentPermissionDecisionKind.AllowOnce).AsTask()));
        await f.Observe(f.Host.RuntimeService.Permissions.CancelAsync(handle).AsTask());
        await f.Observe(current);
        f.Provider.ReleaseSecondSend.TrySetResult();
        await f.Observe(second.Completion);
    }, reviewPermissions: true);

    [TestMethod]
    public Task OwnedPermission_AbortStartsWhileProviderCancellationCallbackIsHeld() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var pending = f.Permission(f.Provider.FirstSendOptions!.OnPermissionRequest!);
        await f.PendingHandle();
        f.Provider.AbortDependency = pending;
        var entered = f.NewGate();
        var release = f.NewGate();
        var registration = f.Provider.SendToken.Register(() =>
        {
            entered.TrySetResult();
            if (!release.Task.Wait(TestDeadlines.Hang)) throw new TimeoutException("Held provider cancellation expired.");
        });
        try
        {
            var abort = f.Abort(send);
            await f.Observe(entered.Task);
            Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await f.Observe(pending)).Kind);
            await f.ObserveReadiness(f.Provider.AbortStarted.Task, abort, "independent abort");
            release.TrySetResult();
            f.Provider.ReleaseAbort.TrySetResult();
            f.Provider.ReleaseSend.TrySetResult();
            await f.Observe(abort.Completion);
            await f.Observe(send.Completion);
        }
        finally { release.TrySetResult(); registration.Dispose(); }
    }, reviewPermissions: true);

    [TestMethod]
    public Task OwnedPermission_AbortCancelsBeforeDependentProviderJoin() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var pending = f.Permission(f.Provider.FirstSendOptions!.OnPermissionRequest!);
        await f.PendingHandle();
        f.Provider.AbortDependency = pending;
        var abort = f.Abort(send);
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await f.Observe(pending)).Kind);
        await f.ObserveReadiness(f.Provider.AbortStarted.Task, abort, "abort after permission");
        f.Provider.ReleaseAbort.TrySetResult();
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(abort.Completion);
        await f.Observe(send.Completion);
    }, reviewPermissions: true);

    [TestMethod]
    public Task OwnedPermission_DetachCancelsBeforeRetirementJoins() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var callback = f.Provider.FirstSendOptions!.OnPermissionRequest!;
        var pending = f.Permission(callback);
        await f.PendingHandle();
        f.Provider.AbortDependency = pending;
        var detach = f.Track(f.Host.RuntimeService.DetachRuntimeSessionAsync(f.SessionId));
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await f.Observe(pending)).Kind);
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Observe(f.Permission(callback))).Kind);
        f.Provider.ReleaseAbort.TrySetResult();
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(detach);
        await f.Observe(send.Completion);
    }, reviewPermissions: true);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task OwnedPermission_ShutdownCancelsBeforeDependentJoins(bool directRuntime) => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var callback = f.Provider.FirstSendOptions!.OnPermissionRequest!;
        var pending = f.Permission(callback);
        await f.PendingHandle();
        f.Provider.AbortDependency = pending;
        var disposal = directRuntime ? f.Track(f.Host.RuntimeService.DisposeAsync().AsTask()) : f.BeginDisposal();
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await f.Observe(pending)).Kind);
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Observe(f.Permission(callback))).Kind);
        f.Provider.ReleaseAbort.TrySetResult();
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(send.Completion);
        await f.Observe(disposal);
    }, reviewPermissions: true);

    [TestMethod]
    public Task OwnedPermission_CommandShutdownDoesNotDisposeTrustedTuiPermissions() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var pending = f.Permission(f.Provider.FirstSendOptions!.OnPermissionRequest!);
        await f.PendingHandle();
        f.Provider.AbortDependency = pending;
        var disposal = f.Track(f.Host.Commands.DisposeAsync().AsTask());
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await f.Observe(pending)).Kind);
        f.Provider.ReleaseAbort.TrySetResult();
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(send.Completion);
        await f.Observe(disposal);
        var tui = await f.Observe(f.Host.RuntimeService.Permissions.RegisterAsync(f.SessionId, f.Provider.CommandRequest(), false, CancellationToken.None));
        _ = f.Track(tui.Completion);
        Assert.IsTrue(await f.Observe(f.Host.RuntimeService.Permissions.ResolveAsync(tui.Snapshot.Handle, AgentPermissionDecisionKind.AllowForSession).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowForSession, (await f.Observe(tui.Completion)).Kind);
    }, reviewPermissions: true);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task SkillSend_GivesEachNamedSkillOnceBeforeTheTypedText_WhenTheComposerAsks(bool skills) => Fixture.RunAsync(async f =>
    {
        // The skill is named twice, and once more in code and in a link; the two thousand other names are no skills.
        var typed = "/fixture-builtin and /unknown-skill, then /FIXTURE-builtin again, `/fixture-builtin` [x](/fixture-builtin)"
            + string.Concat(Enumerable.Range(0, 2000).Select(static index => $" /u{index}"));
        var admission = f.AdmitSend(new OwnedTextSendRequest("skill-send", f.SessionId, typed) { Skills = skills });
        Assert.IsNotNull(admission.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, admission.Receipt, "skill send");
        var items = f.Provider.Input!.Items;
        var notes = items.OfType<AgentInputItem.HostContext>().Where(static item => item.Kind == AgentInputItem.HostContext.SkillKind).ToArray();
        Assert.HasCount(skills ? 1 : 0, notes);
        if (skills)
        {
            Assert.AreSame(notes[0], items[0], "The content of a skill goes before the text of the prompt.");
            StringAssert.Contains(notes[0].Value, "<skill_content name=\"fixture-builtin\"");
        }
        Assert.AreEqual(typed, items.OfType<AgentInputItem.Text>().Single().Value);
        // A retry of the send is the same send only with the same choice.
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSend(new OwnedTextSendRequest("skill-send", f.SessionId, typed) { Skills = !skills }).Kind);
        f.Provider.ReleaseAll();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(admission.Receipt.Completion)).Outcome);
    });

    [TestMethod]
    public Task SkillSend_GivesTheSkillsTheComposerIsOffered_AndNoOther() => Fixture.RunAsync(async f =>
    {
        // Beside the skill of the fixture: one of another space, one turned off, and one of the project of the session.
        var builtin = Path.Combine(Path.GetDirectoryName(f.GlobalRoot)!, "builtin");
        foreach (var (folder, name) in new[] { (builtin, "elsewhere"), (builtin, "turned-off"), (Path.Combine(f.ProjectRoot, ".alta", "skills"), "of-project") })
        {
            Directory.CreateDirectory(Path.Combine(folder, name));
            File.WriteAllText(Path.Combine(folder, name, "SKILL.md"), $"---\nname: {name}\ndescription: The {name} skill.\n---\nText of {name}.\n");
        }
        File.WriteAllText(Path.Combine(f.GlobalRoot, "config.toml"), "[skills]\ndisabled = [\"turned-off\"]\n\n[skills.spaces]\nelsewhere = [\"business\"]\n");

        var project = await f.Observe(f.Host.ProjectCatalog.GetByPathAsync(f.ProjectRoot, CancellationToken.None));
        var offered = (await f.Observe(f.Host.RuntimeService.ListPromptSkillsAsync(project, null))).Select(static skill => skill.Name).ToArray();
        CollectionAssert.AreEqual(new[] { "fixture-builtin", "of-project" }, offered);
        // A chat has no project: it is not offered the skills of one.
        CollectionAssert.AreEqual(new[] { "fixture-builtin" }, (await f.Observe(f.Host.RuntimeService.ListPromptSkillsAsync(null, null))).Select(static skill => skill.Name).ToArray());

        var admission = f.AdmitSend(new OwnedTextSendRequest("offered-send", f.SessionId, "/elsewhere /turned-off /of-project /fixture-builtin") { Skills = true });
        Assert.IsNotNull(admission.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, admission.Receipt, "offered send");
        var given = f.Provider.Input!.Items.OfType<AgentInputItem.HostContext>().Where(static item => item.Kind == AgentInputItem.HostContext.SkillKind)
            .Select(static item => System.Text.RegularExpressions.Regex.Match(item.Value, "<skill_content name=\"([^\"]+)\"").Groups[1].Value).ToArray();
        CollectionAssert.AreEquivalent(offered, given, "A send gives what the composer is offered, and nothing else.");
        f.Provider.ReleaseAll();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(admission.Receipt.Completion)).Outcome);
    });

    [TestMethod]
    public Task SkillSend_AnotherNameOfASkill_GivesThatSkill_AndLeadsNowhereElse() => Fixture.RunAsync(async f =>
    {
        // The host gives other names for skills, as the command of a type of artifact is one. A name that is the name
        // of a skill, that leads to no skill a prompt can name, or that a prompt cannot write, is none.
        f.Host.RuntimeService.PromptSkillAliases = static (_, _) =>
        [
            new("page", "fixture-builtin", "Page", "A page."), new("fixture-builtin", "fixture-builtin", "Itself", "The name of a skill."),
            new("nowhere", "no-such-skill", "Nowhere", "Leads to no skill."), new("two words", "fixture-builtin", "No name", "Not a name of a prompt."),
        ];
        var project = await f.Observe(f.Host.ProjectCatalog.GetByPathAsync(f.ProjectRoot, CancellationToken.None));
        CollectionAssert.AreEqual(new[] { "page" }, f.Host.RuntimeService.PromptSkillAliasesOf(project, await f.Observe(f.Host.RuntimeService.ListPromptSkillsAsync(project, null))).Select(static alias => alias.Name).ToArray());

        // Named by its other name, once: the skill is given as when it is named by its own, and the text stays what was typed.
        const string Typed = "/page for the quarter, /PAGE again, and /nowhere";
        var admission = f.AdmitSend(new OwnedTextSendRequest("alias-send", f.SessionId, Typed) { Skills = true });
        Assert.IsNotNull(admission.Receipt);
        await f.ObserveReadiness(f.Provider.SendStarted.Task, admission.Receipt, "alias send");
        var items = f.Provider.Input!.Items;
        var notes = items.OfType<AgentInputItem.HostContext>().Where(static item => item.Kind == AgentInputItem.HostContext.SkillKind).ToArray();
        Assert.HasCount(1, notes);
        StringAssert.Contains(notes[0].Value, "<skill_content name=\"fixture-builtin\"");
        // The note says the name the message uses, which a history then shows as the skill it gave.
        StringAssert.Contains(notes[0].Value, PromptSkillHistory.CalledAs("page"));
        Assert.AreEqual(Typed, items.OfType<AgentInputItem.Text>().Single().Value);
        f.Provider.ReleaseAll();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(admission.Receipt.Completion)).Outcome);
    });

    [TestMethod]
    public Task SkillSteer_GivesTheNamedSkillBeforeTheTypedText() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var request = await f.SteerRequest() with { Text = "/fixture-builtin now", Skills = true };
        var steer = f.Accept(f.AdmitSteer(request));
        await f.ObserveReadiness(f.Provider.SteerStarted.Task, steer, "steer");
        var items = f.Provider.SteerOptions!.Input.Items;
        Assert.HasCount(2, items);
        Assert.AreEqual(AgentInputItem.HostContext.SkillKind, ((AgentInputItem.HostContext)items[0]).Kind);
        Assert.AreEqual("/fixture-builtin now", ((AgentInputItem.Text)items[1]).Value);
        f.Provider.ReleaseSteer.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(steer.Completion)).Outcome);
        f.Provider.ReleaseAll();
        await f.Observe(send.Completion);
    });

    [TestMethod]
    public Task OwnedSteer_AlongsideSendPreservesExactReplayAndIndependentSlot() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var request = await f.SteerRequest();
        using var caller = new CancellationTokenSource();
        var steer = f.Accept(f.AdmitSteer(request, caller.Token));
        await f.ObserveReadiness(f.Provider.SteerStarted.Task, steer, "steer");
        caller.Cancel();
        Assert.IsFalse(f.Provider.SteerToken.IsCancellationRequested);
        Assert.IsFalse(send.Completion.IsCompleted);
        Assert.AreSame(steer, f.AdmitSteer(request).Receipt);
        foreach (var changed in new[] { request with { Text = "changed" }, request with { SessionId = "different-session" },
            request with { ExpectedRunId = "later" }, request with { ExpectedRuntimeInstanceId = Guid.NewGuid() },
            request with { ExpectedAttachmentGeneration = request.ExpectedAttachmentGeneration + 1 } })
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSteer(changed).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSend(new(request.ClientRequestId, f.SessionId, request.Text)).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Busy, f.AdmitSteer(request with { ClientRequestId = "other" }).Kind);
        f.Provider.ReleaseSteer.TrySetResult();
        var result = await f.Observe(steer.Completion);
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, result.Outcome);
        Assert.AreEqual(request.ExpectedRunId, result.RunId!.Value.Value);
        Assert.AreEqual(request.ExpectedRunId, f.Provider.SteerOptions!.ExpectedRunId!.Value.Value);
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Observe(f.Permission(f.Provider.FirstSendOptions!.OnPermissionRequest!))).Kind);
    });

    // A turn that runs on the model, and a steer aimed at it.
    private static async Task<(OwnedSessionCommandReceipt Send, OwnedTextSteerRequest Request)> RunningOn(Fixture f, string model)
    {
        f.Provider.ExposeSelectionModels = true;
        await f.Observe(f.Host.ModelProviderInitializationService.RefreshProviderAsync(f.Provider.Descriptor.ProviderId));
        var send = f.Accept(f.AdmitSend(new("send", f.SessionId, "text") { Selection = new(f.Provider.Descriptor.ProviderId.Value, "default", model, null) }));
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        return (send, await f.SteerRequest());
    }

    [TestMethod]
    public Task ImageSteer_SavesTheImageAndGivesItAfterTheText() => Fixture.RunAsync(async f =>
    {
        var (send, request) = await RunningOn(f, "image-model");
        var png = OwnedPromptImageTests.Png(1, 1);
        var steer = f.Accept(f.AdmitSteer(request with { Text = "look at this", Images = [new("Shot", "image/png", Convert.ToBase64String(png))] }));
        await f.ObserveReadiness(f.Provider.SteerStarted.Task, steer, "steer");
        var items = f.Provider.SteerOptions!.Input.Items;
        var image = items.OfType<AgentInputItem.LocalImage>().Single();
        Assert.AreEqual("Shot", image.DisplayName);
        CollectionAssert.AreEqual(png, await File.ReadAllBytesAsync(image.Path));
        Assert.HasCount(2, items);
        Assert.AreEqual("look at this", ((AgentInputItem.Text)items[0]).Value);
        Assert.AreEqual(image, items[^1]);
        f.Provider.ReleaseSteer.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(steer.Completion)).Outcome);
        f.Provider.ReleaseAll();
        await f.Observe(send.Completion);
    });

    [TestMethod]
    public Task ImageSteer_FailsForAModelWithoutImagesAndStillTakesFiles() => Fixture.RunAsync(async f =>
    {
        var (send, request) = await RunningOn(f, "text-model");
        var refused = f.Accept(f.AdmitSteer(request with { Images = [new("Shot", "image/png", Convert.ToBase64String(OwnedPromptImageTests.Png(1, 1)))] }));
        var result = await f.Observe(refused.Completion);
        Assert.AreEqual(OwnedSessionCommandOutcome.Failed, result.Outcome);
        Assert.AreEqual(OwnedSessionCommandService.ImageUnsupportedCode, result.Code);
        Assert.IsFalse(f.Provider.SteerStarted.Task.IsCompleted, "Nothing reached the turn.");
        // A file goes to any model.
        var file = f.Accept(f.AdmitSteer(request with { ClientRequestId = "file", Images = [new("notes.txt", "text/plain", Convert.ToBase64String("hello\n"u8.ToArray()))] }));
        await f.ObserveReadiness(f.Provider.SteerStarted.Task, file, "file steer");
        Assert.AreEqual("notes.txt", f.Provider.SteerOptions!.Input.Items.OfType<AgentInputItem.LocalFile>().Single().DisplayName);
        f.Provider.ReleaseSteer.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(file.Completion)).Outcome);
        f.Provider.ReleaseAll();
        await f.Observe(send.Completion);
    });

    [TestMethod]
    public Task ImageSteer_UsesTheRunningModelNotTheOneChosenForTheNextSend() => Fixture.RunAsync(async f =>
    {
        var (send, request) = await RunningOn(f, "text-model");
        var runtime = f.Host.RuntimeService;
        var session = await f.Observe(runtime.ResolveOwnedSessionAsync(f.SessionId, CancellationToken.None));
        Assert.IsNotNull(session);
        session.ModelId = "image-model";
        await f.Observe(runtime.SetActiveSessionModelAsync(f.SessionId, session.ModelId, null));
        await f.Observe(runtime.PersistSessionLocalStateAsync(session));
        Assert.AreEqual("text-model", (await f.Observe(runtime.GetCurrentStateAsync(f.SessionId))).Entry!.ModelId);
        f.Provider.ReleaseSteer.TrySetResult();

        var steer = f.Accept(f.AdmitSteer(request with { Images = [new("Shot", "image/png", Convert.ToBase64String(OwnedPromptImageTests.Png(1, 1)))] }));
        Assert.AreEqual(OwnedSessionCommandService.ImageUnsupportedCode, (await f.Observe(steer.Completion)).Code);
        Assert.IsFalse(f.Provider.SteerStarted.Task.IsCompleted);
        f.Provider.ReleaseAll();
        await f.Observe(send.Completion);
    });

    [TestMethod]
    public Task ImageSteer_ReplaysByContentAndNeedsText() => Fixture.RunAsync(async f =>
    {
        var (send, request) = await RunningOn(f, "image-model");
        var png = Convert.ToBase64String(OwnedPromptImageTests.Png(1, 1));
        var withImage = request with { Images = [new("Shot", "image/png", png)] };
        var steer = f.Accept(f.AdmitSteer(withImage));
        Assert.AreSame(steer, f.AdmitSteer(request with { Images = [new("Shot", "image/png", png)] }).Receipt, "The same images in another list are the same steering.");
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSteer(request with { Images = [new("Other", "image/png", png)] }).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSteer(request).Kind);
        Assert.ThrowsExactly<ArgumentException>(() => f.AdmitSteer(withImage with { ClientRequestId = "empty", Text = " " }));
        Assert.ThrowsExactly<ArgumentException>(() => f.AdmitSteer(withImage with { ClientRequestId = "long", Text = new string('x', 32769) }));
        Assert.ThrowsExactly<ArgumentException>(() => f.AdmitSteer(request with { ClientRequestId = "null-attachment", Attachments = [null!] }));
        await f.ObserveReadiness(f.Provider.SteerStarted.Task, steer, "steer");
        f.Provider.ReleaseSteer.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(steer.Completion)).Outcome);
        f.Provider.ReleaseAll();
        await f.Observe(send.Completion);
    });

    [TestMethod]
    public Task ImageSteer_EmptyListsCannotChangeTheReceiptAndSteersShareTheImageLimit() => Fixture.RunAsync(async f =>
    {
        var (send, request) = await RunningOn(f, "text-model");
        var images = new List<OwnedPromptImage>();
        var plain = f.Accept(f.AdmitSteer(request with { Images = images }));
        images.Add(new("Shot", "image/png", Convert.ToBase64String(OwnedPromptImageTests.Png(1, 1))));
        f.Provider.ReleaseSteer.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(plain.Completion)).Outcome);
        Assert.AreSame(plain, f.AdmitSteer(request).Receipt);

        var first = request with { ClientRequestId = "bounded-steer-0", Images = images };
        for (var index = 0; index <= OwnedSessionCommandService.MaximumImageReceipts; index++)
        {
            var steer = f.Accept(f.AdmitSteer(first with { ClientRequestId = "bounded-steer-" + index }));
            Assert.AreEqual(OwnedSessionCommandService.ImageUnsupportedCode, (await f.Observe(steer.Completion)).Code);
        }
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Expired, f.AdmitSteer(first).Kind);
        Assert.AreSame(plain, f.AdmitSteer(request).Receipt);
        f.Provider.ReleaseAll();
        await f.Observe(send.Completion);
    });

    [TestMethod]
    public Task ImageSteer_DeletesSavedCopyWhenTurnEndsBeforeDelivery() => Fixture.RunAsync(async f =>
    {
        var (send, request) = await RunningOn(f, "image-model");
        var png = Convert.ToBase64String(OwnedPromptImageTests.Png(1, 1));
        var steer = f.Accept(f.AdmitSteer(request with { Images = [new("Shot", "image/png", png)] }));
        await f.ObserveReadiness(f.Provider.SteerStarted.Task, steer, "captured attachment");
        Assert.IsTrue(File.Exists(f.Provider.SteerOptions!.Input.Items.OfType<AgentInputItem.LocalImage>().Single().Path));
        f.Provider.CurrentRun = "later-run";
        f.Provider.ReleaseSteer.TrySetResult();
        var result = await f.Observe(steer.Completion);
        Assert.AreEqual(OwnedSessionCommandOutcome.Failed, result.Outcome);
        Assert.AreEqual("steer_failed", result.Code);
        var leftover = Directory.Exists(f.Host.CatalogOptions.SessionsRoot)
            ? Directory.GetFiles(f.Host.CatalogOptions.SessionsRoot, "*.png", SearchOption.AllDirectories)
            : [];
        Assert.IsEmpty(leftover, "A steer that failed before reaching the run must not leave orphaned image copies behind.");
        f.Provider.ReleaseAll();
        await f.Observe(send.Completion);
    });

    [TestMethod]
    public Task OwnedSteer_IsTakenBackByItsClientRequestId_WhileTheRunHoldsIt() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var request = await f.SteerRequest();
        var steer = f.Accept(f.AdmitSteer(request));
        await f.ObserveReadiness(f.Provider.SteerStarted.Task, steer, "steer");
        // The desktop deleted its steering prompt, and the run gave it to the model at the next tool result: the run
        // held it under no identifier the desktop knew.
        Assert.AreEqual(request.ClientRequestId, f.Provider.SteerOptions!.WithdrawalId);
        Assert.AreEqual(request.ClientRequestId, f.Provider.SteerOptions.Input.ClientRequestId, "The timeline identifies the consumed steer, not another one with the same text.");
        // A steer on its way to the run is waited for: taken back before it arrives, it would arrive afterwards.
        var early = f.Track(f.Host.Commands.TryWithdrawSteerAsync(f.SessionId, request.ClientRequestId));
        Assert.IsFalse(early.IsCompleted);
        f.Provider.ReleaseSteer.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(steer.Completion)).Outcome);
        Assert.AreEqual("withdrawn", await f.Observe(early));
        Assert.AreEqual("taken", await f.Observe(f.Host.Commands.TryWithdrawSteerAsync(f.SessionId, request.ClientRequestId)), "It was taken back already.");
        Assert.AreEqual("taken", await f.Observe(f.Host.Commands.TryWithdrawSteerAsync(f.SessionId, "unknown")));
        Assert.AreEqual("unavailable", await f.Observe(f.Host.Commands.TryWithdrawSteerAsync("missing-session", request.ClientRequestId)));
        f.Provider.ReleaseAll();
        await f.Observe(send.Completion);
    });

    [TestMethod]
    public Task OwnedSteer_IsAdmittedWhileAnotherSessionHoldsTheCatalogReservation() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var request = await f.SteerRequest();
        // An archive, a deletion, a move or a provider change of another session holds every session while it runs.
        // The steering of a running session was refused as busy all that time, and the desktop kept its row
        // "Steering…" while the turn went on.
        using (f.HoldCatalogReservation())
        {
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Busy, f.AdmitSend(new("reserved-send", f.SessionId, "text")).Kind);
            var steer = f.Accept(f.AdmitSteer(request));
            await f.ObserveReadiness(f.Provider.SteerStarted.Task, steer, "steer");
            f.Provider.ReleaseSteer.TrySetResult();
            var result = await f.Observe(steer.Completion);
            Assert.AreEqual(OwnedSessionCommandOutcome.Completed, result.Outcome);
            Assert.AreEqual(request.ExpectedRunId, result.RunId!.Value.Value);
        }
        // The retirement of this very session still holds its steering.
        using (f.HoldCatalogReservation(retiring: f.SessionId))
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Busy, f.AdmitSteer(request with { ClientRequestId = "retiring" }).Kind);
        f.Provider.ReleaseSend.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(send.Completion)).Outcome);
    });

    [TestMethod]
    public Task AbortRun_IsAdmittedWhileAnotherSessionHoldsTheCatalogReservation() => Fixture.RunAsync(async f =>
    {
        f.Provider.SupportExactAbort = true;
        f.Provider.HoldExactAbort = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "exact send");
        var request = await f.AbortRunRequest();
        // The retirement of this very session holds it.
        using (f.HoldCatalogReservation(retiring: f.SessionId))
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Busy, f.AdmitAbortRun(request with { ClientRequestId = "retiring" }).Kind);
        // An archive of another tree retires its attachments one after the other: the stop button of a running
        // session was refused as busy all that time.
        using (f.HoldCatalogReservation())
        {
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Busy, f.AdmitSend(new("reserved-send", f.SessionId, "text")).Kind);
            var abort = f.Accept(f.AdmitAbortRun(request));
            await f.ObserveReadiness(f.Provider.ExactAbortStarted.Task, abort, "exact cancellation");
            f.Provider.ReleaseExactAbort.TrySetResult();
            Assert.AreEqual("cancellation_signalled", (await f.Observe(abort.Completion)).Code);
        }
        f.Provider.ReleaseAll();
        await f.Observe(send.Completion);
    });

    [TestMethod]
    public Task OwnedSteer_ProviderBoundaryRejectsLaterRun_AndWrongReturnedRunFails() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var request = await f.SteerRequest();
        var steer = f.Accept(f.AdmitSteer(request));
        await f.ObserveReadiness(f.Provider.SteerStarted.Task, steer, "captured attachment");
        // The fake's mutation-boundary check mirrors AgentSession's state-gate check, after capture.
        f.Provider.CurrentRun = "later-run";
        f.Provider.ReleaseSteer.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Failed, (await f.Observe(steer.Completion)).Outcome);
        Assert.AreEqual(0, f.Provider.SteerDeliveries);
        f.Provider.CurrentRun = request.ExpectedRunId;
        f.Provider.WrongSteerResult = true;
        var wrong = f.Accept(f.AdmitSteer(request with { ClientRequestId = "wrong-return" }));
        Assert.AreEqual(OwnedSessionCommandOutcome.Failed, (await f.Observe(wrong.Completion)).Outcome);
    });

    [TestMethod]
    public Task OwnedSteer_CapacityAndPreCancellationDoNotDispatch() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var request = await f.SteerRequest();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => f.AdmitSteer(request, cancelled.Token));
        var steer = f.Accept(f.AdmitSteer(request));
        await f.ObserveReadiness(f.Provider.SteerStarted.Task, steer, "steer");
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Capacity, f.AdmitSteer(request with { ClientRequestId = "over" }).Kind);
        Assert.AreSame(steer, f.AdmitSteer(request).Receipt);
        // Once it has settled, the steer makes room for the next one, and is not delivered a second time.
        f.Provider.ReleaseSteer.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(steer.Completion)).Outcome);
        var next = f.Accept(f.AdmitSteer(request with { ClientRequestId = "next" }));
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(next.Completion)).Outcome);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Expired, f.AdmitSteer(request).Kind);
        Assert.AreSame(next, f.AdmitSteer(request with { ClientRequestId = "next" }).Receipt);
        Assert.AreEqual(2, f.Provider.SteerDeliveries);
    }, capacity: 2);

    [TestMethod]
    public Task OwnedSteer_ShutdownSignalsBeforeJoiningAndRetainsNoncooperativeWork() => Fixture.RunAsync(async f =>
    {
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var request = await f.SteerRequest();
        var steer = f.Accept(f.AdmitSteer(request));
        await f.ObserveReadiness(f.Provider.SteerStarted.Task, steer, "steer");
        var disposal = f.BeginDisposal();
        var sendCancelled = f.ObserveReadiness(f.Provider.SendCancelled.Task, send, "send cancellation");
        var steerCancelled = f.ObserveReadiness(f.Provider.SteerCancelled.Task, steer, "steer cancellation");
        await sendCancelled;
        await steerCancelled;
        Assert.IsTrue(f.Provider.SendToken.IsCancellationRequested);
        Assert.IsTrue(f.Provider.SteerToken.IsCancellationRequested);
        Assert.IsFalse(disposal.IsCompleted);
        Assert.IsFalse(steer.Completion.IsCompleted);
        Assert.AreEqual(0, f.Provider.EarlyDisposals);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Closed, f.AdmitSteer(request with { ClientRequestId = "closed" }).Kind);
        f.Provider.ReleaseAll();
        await f.Observe(disposal);
        Assert.AreEqual(OwnedSessionCommandOutcome.Cancelled, (await f.Observe(steer.Completion)).Outcome);
        Assert.AreEqual(0, f.Provider.EarlyDisposals);
    });

    [TestMethod]
    public Task OwnedCompact_ExactReplayCapacityCallerCancellationAndOutcomes() => Fixture.RunAsync(async f =>
    {
        f.Provider.SupportIdleCompaction = true;
        f.Provider.HoldCompact = true;
        var request = await f.PrepareCompact();
        using var caller = new CancellationTokenSource();
        var compact = f.Accept(f.AdmitCompact(request, caller.Token));
        await f.ObserveReadiness(f.Provider.CompactStarted.Task, compact, "compaction");
        caller.Cancel();
        Assert.IsFalse(f.Provider.CompactToken.IsCancellationRequested);
        Assert.AreSame(compact, f.AdmitCompact(request).Receipt);
        foreach (var changed in new[] { request with { SessionId = "different" }, request with { ExpectedRuntimeInstanceId = Guid.NewGuid() },
            request with { ExpectedAttachmentGeneration = request.ExpectedAttachmentGeneration + 1 } })
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitCompact(changed).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSend(new(request.ClientRequestId, request.SessionId, "text")).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Busy, f.AdmitCompact(request with { ClientRequestId = "busy" }).Kind);
        f.Provider.ReleaseCompact.TrySetResult();
        Assert.AreEqual(OwnedSessionCommandOutcome.Completed, (await f.Observe(compact.Completion)).Outcome);
        f.Provider.CompactOutcome = new(false, "private provider message");
        var unsuccessful = f.Accept(f.AdmitCompact(request with { ClientRequestId = "unsuccessful" }));
        var result = await f.Observe(unsuccessful.Completion);
        Assert.AreEqual(OwnedSessionCommandOutcome.Failed, result.Outcome);
        Assert.AreEqual("compact_unsuccessful", result.Code);
        f.Provider.FailCompact = true;
        var failed = f.Accept(f.AdmitCompact(request with { ClientRequestId = "failure" }));
        Assert.AreEqual("compact_failed", (await f.Observe(failed.Completion)).Code);
        // The owner is full of settled receipts: the oldest one, the send that prepared the session, makes room.
        var again = f.Accept(f.AdmitCompact(request with { ClientRequestId = "again" }));
        Assert.AreEqual("compact_failed", (await f.Observe(again.Completion)).Code);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Expired, f.AdmitSend(new("send", f.SessionId, "text")).Kind);
        Assert.AreSame(compact, f.AdmitCompact(request).Receipt);
        // Then the first compaction, which is not attempted a second time.
        var compactions = f.Provider.Compactions;
        var once = f.Accept(f.AdmitCompact(request with { ClientRequestId = "once-more" }));
        Assert.AreEqual("compact_failed", (await f.Observe(once.Completion)).Code);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Expired, f.AdmitCompact(request).Kind);
        Assert.AreEqual(compactions + 1, f.Provider.Compactions);
    }, capacity: 4);

    [TestMethod]
    public Task OwnedCompact_ActualHubGateRefusesWhileSendIsHeld() => Fixture.RunAsync(async f =>
    {
        f.Provider.SupportIdleCompaction = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        // This fake has not reported its run yet: runtime null is eligibility, not provider idleness.
        var state = await f.Observe(f.Host.RuntimeService.GetCurrentStateAsync(f.SessionId));
        var compact = f.Accept(f.AdmitCompact(new("compact", f.SessionId, state.RuntimeInstanceId, state.Entry!.AttachmentGeneration)));
        var result = await f.Observe(compact.Completion);
        Assert.AreEqual("compact_busy", result.Code);
        Assert.AreEqual(0, f.Provider.Compactions);
        Assert.IsFalse(f.Provider.CompactEntered.Task.IsCompleted);
        Assert.IsFalse(send.Completion.IsCompleted);
    });

    [TestMethod]
    public Task OwnedCompact_ProviderBoundaryRefusesRunStartedAfterCapture() => Fixture.RunAsync(async f =>
    {
        f.Provider.SupportIdleCompaction = true;
        f.Provider.HoldCompactAdmission = true;
        var request = await f.PrepareCompact();
        var compact = f.Accept(f.AdmitCompact(request));
        await f.ObserveReadiness(f.Provider.CompactEntered.Task, compact, "provider idle check");
        f.Provider.RecordRun("later-run", Guid.NewGuid().ToString("N"));
        f.Provider.ReleaseCompactAdmission.TrySetResult();
        Assert.AreEqual("compact_busy", (await f.Observe(compact.Completion)).Code);
        Assert.AreEqual(0, f.Provider.Compactions);
    });

    [TestMethod]
    public Task OwnedCompact_UnsupportedNeverFallsBack() => Fixture.RunAsync(async f =>
    {
        var request = await f.PrepareCompact(); // Default fake deliberately does not implement the capability.
        var compact = f.Accept(f.AdmitCompact(request));
        Assert.AreEqual("compact_unsupported", (await f.Observe(compact.Completion)).Code);
        Assert.AreEqual(0, f.Provider.Compactions);
    });

    [TestMethod]
    public Task OwnedCompact_ShutdownSignalsAndJoinsOriginalWork() => Fixture.RunAsync(async f =>
    {
        f.Provider.SupportIdleCompaction = true;
        f.Provider.HoldCompact = true;
        var request = await f.PrepareCompact();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => f.AdmitCompact(request, cancelled.Token));
        var compact = f.Accept(f.AdmitCompact(request));
        await f.ObserveReadiness(f.Provider.CompactStarted.Task, compact, "compaction");
        var disposal = f.BeginDisposal();
        await f.ObserveReadiness(f.Provider.CompactCancelled.Task, compact, "compact cancellation");
        Assert.IsFalse(disposal.IsCompleted);
        Assert.IsFalse(compact.Completion.IsCompleted);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Closed, f.AdmitCompact(request with { ClientRequestId = "closed" }).Kind);
        f.Provider.ReleaseAll();
        await f.Observe(disposal);
        Assert.AreEqual(OwnedSessionCommandOutcome.Cancelled, (await f.Observe(compact.Completion)).Outcome);
        Assert.AreEqual(0, f.Provider.EarlyDisposals);
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task OwnedRunLifecycle_ActualSendWiringCancelsMatchingAndNullRunWithoutTouchingTrustedOrLater(bool includeRun) => Fixture.RunAsync(async f =>
    {
        f.Provider.SupportRunLifecycle = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "bound send");
        var options = f.Provider.FirstSendOptions!;
        Assert.IsNotNull(options.RunLifecycle);
        Assert.AreEqual(1, f.Provider.RunBindings);
        var permissions = f.Host.RuntimeService.Permissions;
        var request = f.Provider.CommandRequest() with { RunId = includeRun ? new AgentRunId("owned-run-1") : null };
        var pending = f.Track(options.OnPermissionRequest!(request, CancellationToken.None));
        var page = await f.Observe(permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask());
        var handle = page.Entries.Single().Handle;
        var mismatch = f.Track(options.OnPermissionRequest!(request with { RunId = new("different-run") }, CancellationToken.None));
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Observe(mismatch)).Kind);
        var trusted = await f.Observe(permissions.RegisterAsync(f.SessionId, request with { InteractionId = "trusted" }, false, CancellationToken.None));
        _ = f.Track(trusted.Completion);
        var cancellation = f.Track(f.Provider.CancelBoundRun());
        Assert.IsTrue(f.Provider.BoundRunToken.IsCancellationRequested);
        Assert.IsFalse(await f.Observe(permissions.ResolveOwnedCommandAsync(handle, AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask()));
        Assert.HasCount(0, (await f.Observe(permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask())).Entries);
        await f.Observe(cancellation);
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await f.Observe(pending)).Kind);
        Assert.IsFalse(trusted.Completion.IsCompleted);
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(send.Completion);
        Assert.AreEqual(1, f.Provider.RunClosures);
        Assert.AreEqual(AgentPermissionDecisionKind.Deny, (await f.Observe(f.Permission(options.OnPermissionRequest!))).Kind);
        var later = f.Send("later");
        await f.ObserveReadiness(f.Provider.SecondSendStarted.Task, later, "later binding");
        var current = f.Permission(f.Provider.SecondSendOptions!.OnPermissionRequest!);
        var currentPage = await f.Observe(permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask());
        Assert.IsTrue(await f.Observe(permissions.ResolveOwnedCommandAsync(currentPage.Entries.Single().Handle, AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Observe(current)).Kind);
        // Already accepted decision is not revoked by subsequent run cancellation.
        await f.Observe(f.Track(f.Provider.CancelBoundRun()));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Observe(current)).Kind);
        Assert.IsTrue(await f.Observe(permissions.CancelAsync(trusted.Snapshot.Handle).AsTask()));
        await f.Observe(trusted.Completion);
        f.Provider.ReleaseAll();
        await f.Observe(later.Completion);
    }, reviewPermissions: true);

    [TestMethod]
    public Task AbortRun_ReplayConflictsIndependentSlotAndSharedCapacity() => Fixture.RunAsync(async f =>
    {
        f.Provider.SupportExactAbort = true;
        f.Provider.HoldExactAbort = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "exact send");
        var steerRequest = await f.SteerRequest();
        var steer = f.Accept(f.AdmitSteer(steerRequest));
        await f.ObserveReadiness(f.Provider.SteerStarted.Task, steer, "independent steer");
        var request = await f.AbortRunRequest();
        using var caller = new CancellationTokenSource();
        var abort = f.Accept(f.AdmitAbortRun(request, caller.Token));
        await f.ObserveReadiness(f.Provider.ExactAbortStarted.Task, abort, "exact cancellation");
        var cancellation = f.Track(caller.CancelAsync());
        await f.Observe(cancellation);
        Assert.IsFalse(abort.Completion.IsCompleted);
        Assert.IsFalse(f.Provider.ExactCallerCancelled.Task.IsCompleted, "Accepted caller cancellation must not cancel the owned execution.");
        Assert.AreSame(abort, f.AdmitAbortRun(request).Receipt);
        foreach (var changed in new[] { request with { SessionId = "other" }, request with { ExpectedRuntimeInstanceId = Guid.NewGuid() },
            request with { ExpectedAttachmentGeneration = request.ExpectedAttachmentGeneration + 1 }, request with { ExpectedRunId = "other" } })
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitAbortRun(changed).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitAbort(new(request.ClientRequestId, send.OperationId)).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSend(new(request.ClientRequestId, f.SessionId, "other kind")).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitSteer(steerRequest with { ClientRequestId = request.ClientRequestId }).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Conflict, f.AdmitCompact(new(request.ClientRequestId, f.SessionId,
            request.ExpectedRuntimeInstanceId, request.ExpectedAttachmentGeneration)).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Busy, f.AdmitAbortRun(request with { ClientRequestId = "busy" }).Kind);
        f.Provider.ReleaseExactAbort.TrySetResult();
        Assert.AreEqual("cancellation_signalled", (await f.Observe(abort.Completion)).Code);
        var stale = f.Accept(f.AdmitAbortRun(request with { ClientRequestId = "stale", ExpectedRunId = "not-active" }));
        Assert.AreEqual("abort_run_not_active", (await f.Observe(stale.Completion)).Code);
        // The send and the steer are pending, the two cancellations have settled: the older one makes room.
        var more = f.Accept(f.AdmitAbortRun(request with { ClientRequestId = "more", ExpectedRunId = "not-active" }));
        Assert.AreEqual("abort_run_not_active", (await f.Observe(more.Completion)).Code);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Expired, f.AdmitAbortRun(request).Kind);
        Assert.AreSame(stale, f.AdmitAbortRun(request with { ClientRequestId = "stale", ExpectedRunId = "not-active" }).Receipt);
        Assert.AreEqual(1, f.Provider.ExactTraversals);
        Assert.AreEqual(1, f.Provider.ExactAdmissions);
        f.Provider.ReleaseAll();
        await f.Observe(send.Completion);
        await f.Observe(steer.Completion);
        await f.Observe(f.BeginDisposal());
        // A closed owner still answers the keys it knows: the kept ones with their receipt, the others as expired.
        Assert.AreSame(more, f.AdmitAbortRun(request with { ClientRequestId = "more", ExpectedRunId = "not-active" }).Receipt);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Expired, f.AdmitAbortRun(request).Kind);
        Assert.AreEqual(OwnedSessionCommandAdmissionKind.Closed, f.AdmitAbortRun(request with { ClientRequestId = "closed" }).Kind);
    }, capacity: 4);

    [TestMethod]
    public Task AbortRun_ValidationPreCancellationAndUnsupportedDoNotInvalidate() => Fixture.RunAsync(async f =>
    {
        f.Provider.SupportRunLifecycle = true; // Legacy session deliberately lacks the exact capability.
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "legacy send");
        var request = await f.AbortRunRequest();
        foreach (var invalid in new[] { request with { ClientRequestId = "\ud800" }, request with { SessionId = " x" },
            request with { ExpectedRunId = "\udfff" }, request with { ExpectedRunId = new string('r', 257) },
            request with { ExpectedRuntimeInstanceId = Guid.Empty }, request with { ExpectedAttachmentGeneration = 0 } })
            Assert.Throws<ArgumentException>(() => f.AdmitAbortRun(invalid));
        using var caller = new CancellationTokenSource();
        await f.Observe(f.Track(caller.CancelAsync()));
        Assert.Throws<OperationCanceledException>(() => f.AdmitAbortRun(request, caller.Token));
        var pending = f.Permission(f.Provider.FirstSendOptions!.OnPermissionRequest!);
        var page = await f.Observe(f.Host.RuntimeService.Permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask());
        var handle = page.Entries.Single().Handle;
        var abort = f.Accept(f.AdmitAbortRun(request));
        Assert.AreEqual("abort_run_unsupported", (await f.Observe(abort.Completion)).Code);
        Assert.AreEqual(0, f.Provider.Aborts);
        Assert.IsFalse(f.Provider.BoundRunToken.IsCancellationRequested);
        Assert.IsTrue(await f.Observe(f.Host.RuntimeService.Permissions.ResolveOwnedCommandAsync(handle,
            AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Observe(pending)).Kind);
    }, reviewPermissions: true);

    [TestMethod]
    public Task AbortRun_StaleALeavesBReviewsAndMatchingBCancelsOnlyBoundAuthority() => Fixture.RunAsync(async f =>
    {
        f.Provider.SupportExactAbort = true;
        var a = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, a, "run A");
        var requestA = await f.AbortRunRequest();
        f.Provider.ReleaseSend.TrySetResult();
        await f.Observe(a.Completion);
        var b = f.Send("send-b");
        await f.ObserveReadiness(f.Provider.SecondSendStarted.Task, b, "run B");
        var permissions = f.Host.RuntimeService.Permissions;
        var handler = f.Provider.SecondSendOptions!.OnPermissionRequest!;
        var command = f.Provider.CommandRequest();
        var matching = f.Track(handler(command with { RunId = new("owned-run-2"), InteractionId = "matching" }, CancellationToken.None));
        var nullRun = f.Track(handler(command with { InteractionId = "null-run" }, CancellationToken.None));
        var accepted = f.Track(handler(command with { InteractionId = "already-accepted" }, CancellationToken.None));
        var trusted = await f.Observe(permissions.RegisterAsync(f.SessionId, command with { InteractionId = "trusted-abort-run" }, false, CancellationToken.None));
        _ = f.Track(trusted.Completion);
        var stale = f.Accept(f.AdmitAbortRun(requestA));
        Assert.AreEqual("abort_run_not_active", (await f.Observe(stale.Completion)).Code);
        Assert.IsFalse(matching.IsCompleted);
        Assert.IsFalse(nullRun.IsCompleted);
        var page = await f.Observe(permissions.ListOwnedCommandsAsync(f.SessionId, CancellationToken.None).AsTask());
        Assert.HasCount(3, page.Entries);
        var acceptedHandle = page.Entries.Single(entry => entry.Handle.Attempt.InteractionId == "already-accepted").Handle;
        Assert.IsTrue(await f.Observe(permissions.ResolveOwnedCommandAsync(acceptedHandle, AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Observe(accepted)).Kind);
        var abort = f.Accept(f.AdmitAbortRun(requestA with { ClientRequestId = "cancel-b", ExpectedRunId = "owned-run-2" }));
        Assert.AreEqual("cancellation_signalled", (await f.Observe(abort.Completion)).Code);
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await f.Observe(matching)).Kind);
        Assert.AreEqual(AgentPermissionDecisionKind.Cancel, (await f.Observe(nullRun)).Kind);
        foreach (var entry in page.Entries)
            Assert.IsFalse(await f.Observe(permissions.ResolveOwnedCommandAsync(entry.Handle, AgentPermissionDecisionKind.AllowOnce, CancellationToken.None).AsTask()));
        Assert.AreEqual(AgentPermissionDecisionKind.AllowOnce, (await f.Observe(accepted)).Kind);
        Assert.IsFalse(trusted.Completion.IsCompleted);
        Assert.IsTrue(await f.Observe(permissions.CancelAsync(trusted.Snapshot.Handle).AsTask()));
        await f.Observe(trusted.Completion);
        Assert.AreEqual(1, f.Provider.ExactTraversals);
    }, reviewPermissions: true);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task AbortRun_CapturedTraversalSurvivesRetirementOrOwnerShutdown(bool shutdown) => Fixture.RunAsync(async f =>
    {
        f.Provider.SupportExactAbort = true;
        f.Provider.HoldExactAbort = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var request = await f.AbortRunRequest();
        var abort = f.Accept(f.AdmitAbortRun(request));
        await f.ObserveReadiness(f.Provider.ExactAbortStarted.Task, abort, "traversal");
        var closing = f.Track(shutdown ? f.Host.Commands.DisposeAsync().AsTask()
            : f.Host.RuntimeService.DetachRuntimeSessionAsync(f.SessionId));
        await f.Observe(f.Provider.ExactCallerCancelled.Task);
        Assert.IsFalse(abort.Completion.IsCompleted);
        Assert.IsFalse(closing.IsCompleted);
        Assert.AreEqual(0, f.Provider.EarlyDisposals);
        if (shutdown) Assert.AreSame(closing, f.Host.Commands.DisposeAsync().AsTask());
        else
        {
            var refused = f.Track(f.Host.RuntimeService.AbortRunOwnedCommandAsync(request, CancellationToken.None));
            Assert.IsNull(await f.Observe(refused));
        }
        f.Provider.ReleaseAll();
        Assert.AreEqual("cancellation_signalled", (await f.Observe(abort.Completion)).Code);
        await f.Observe(closing);
        Assert.AreEqual(0, f.Provider.EarlyDisposals);
        Assert.AreEqual(1, f.Provider.Resumes);
    });

    [TestMethod]
    public Task AbortRun_FailureAfterSignallingIsBoundedAndReplayDoesNotRepeat() => Fixture.RunAsync(async f =>
    {
        f.Provider.SupportExactAbort = true;
        f.Provider.FailExactAbort = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var request = await f.AbortRunRequest();
        var abort = f.Accept(f.AdmitAbortRun(request));
        var result = await f.Observe(abort.Completion);
        Assert.AreEqual(OwnedSessionCommandOutcome.Failed, result.Outcome);
        Assert.AreEqual("abort_run_failed", result.Code);
        Assert.IsTrue(f.Provider.BoundRunToken.IsCancellationRequested);
        Assert.AreSame(abort, f.AdmitAbortRun(request).Receipt);
        Assert.AreEqual(1, f.Provider.ExactTraversals);
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task AbortRun_RetirementOrShutdownAfterCaptureBeforeProviderAdmissionNeverRecaptures(bool shutdown) => Fixture.RunAsync(async f =>
    {
        f.Provider.SupportExactAbort = true;
        f.Provider.HoldExactAdmission = true;
        var send = f.Send();
        await f.ObserveReadiness(f.Provider.SendStarted.Task, send, "send");
        var request = await f.AbortRunRequest();
        var abort = f.Accept(f.AdmitAbortRun(request));
        await f.ObserveReadiness(f.Provider.ExactEntered.Task, abort, "captured provider entry");
        var closing = f.Track(shutdown ? f.Host.Commands.DisposeAsync().AsTask()
            : f.Host.RuntimeService.DetachRuntimeSessionAsync(f.SessionId));
        await f.Observe(f.Provider.ExactCallerCancelled.Task);
        Assert.IsFalse(closing.IsCompleted);
        Assert.IsFalse(abort.Completion.IsCompleted);
        Assert.AreEqual(0, f.Provider.ExactAdmissions);
        Assert.AreEqual(0, f.Provider.EarlyDisposals);
        Assert.AreSame(abort, f.AdmitAbortRun(request).Receipt);
        if (shutdown)
        {
            Assert.AreSame(closing, f.Host.Commands.DisposeAsync().AsTask());
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Closed, f.AdmitAbortRun(request with { ClientRequestId = "closed-before-admission" }).Kind);
        }
        else
            Assert.IsNull(await f.Observe(f.Track(f.Host.RuntimeService.AbortRunOwnedCommandAsync(request, CancellationToken.None))));
        f.Provider.ReleaseAll();
        var result = await f.Observe(abort.Completion);
        Assert.AreEqual(OwnedSessionCommandOutcome.Failed, result.Outcome);
        Assert.AreEqual("abort_run_failed", result.Code);
        await f.Observe(closing);
        Assert.AreSame(abort, f.AdmitAbortRun(request).Receipt);
        Assert.AreEqual(0, f.Provider.ExactAdmissions);
        Assert.AreEqual(1, f.Provider.Resumes);
        Assert.AreEqual(0, f.Provider.EarlyDisposals);
    });

    // Constructed only inside a selected real-route test. All gates and tasks are instance-owned.
    private sealed class Fixture
    {
        private readonly object _gate = new();
        private readonly List<Task> _tasks = [];
        private readonly List<Task> _observers = [];
        private readonly List<Exception> _observedFaults = [];
        private readonly List<TaskCompletionSource> _gates = [];
        private readonly List<Exception> _failures = [];
        private readonly List<Task> _cleanupWaits = [];
        private readonly List<Task<bool>> _cleanupWorkers = [];
        private static readonly TimeSpan BodyTimeout = TestTime.Seconds(60);
        private Task? _setup;
        private Task? _body;
        private Task? _disposal;
        private volatile CodeAltaHost? _host;
        private volatile bool _cleaning;
        private bool _ownsRoot;
        // The settings of the user in a host whose sessions have a permission mode: read when they are needed.
        internal volatile bool ReviewByDefault;
        internal volatile bool InheritPermissions;
        private readonly string _root = Path.Combine(Path.GetTempPath(), "CodeAlta-owned-" + Guid.NewGuid().ToString("N"));
        internal string SessionId { get; } = Guid.CreateVersion7().ToString();
        internal string ProjectRoot => Path.Combine(_root, "project");
        internal string GlobalRoot => Path.Combine(_root, "global");
        internal ControlledProvider Provider { get; } = new();
        internal CodeAltaHost Host => _host ?? throw new InvalidOperationException("Host setup has not completed.");

        internal static async Task RunAsync(Func<Fixture, Task> body, int capacity = 256, bool holdPreparation = false, bool reviewPermissions = false,
            bool sessionPermissionModes = false)
        {
            var fixture = new Fixture();
            try
            {
                fixture._setup = fixture.Track(fixture.SetupAsync(capacity, holdPreparation, reviewPermissions, sessionPermissionModes));
                await fixture.Observe(fixture._setup);
                var launch = fixture.NewGate();
                fixture._body = fixture.Track(fixture.RunBodyAsync(body, launch.Task));
                launch.TrySetResult();
                // The body is a sequence of steps, each observed within its own five seconds: one step's budget
                // would fail a body of several steps on a loaded machine and close the host under its last step.
                await fixture.Track(fixture._body.WithinAsync(BodyTimeout));
            }
            catch (Exception ex)
            {
                fixture._failures.Add(ex);
            }
            finally
            {
                await fixture.CleanupAsync();
            }
            if (fixture._failures.Count > 0)
            {
                var failure = new AggregateException("Owned fixture failures; roots retained at " + fixture._root, fixture._failures);
                failure.Data["RetainedFixture"] = fixture;
                throw failure;
            }
        }

        private async Task RunBodyAsync(Func<Fixture, Task> body, Task launch)
        {
            await launch.ConfigureAwait(false);
            await Track(body(this)).ConfigureAwait(false);
        }

        private async Task SetupAsync(int capacity, bool holdPreparation, bool reviewPermissions, bool sessionPermissionModes)
        {
            // Parent must admit these runtime I/O routes only after auditing this complete fixture.
            // Check existing ancestry before side effects; this is not a reparse-race sandbox.
            RejectReparseAncestors(Path.GetDirectoryName(_root)!);
            if (Directory.Exists(_root) || File.Exists(_root))
                throw new InvalidOperationException("The new fixture root already exists.");
            Directory.CreateDirectory(_root);
            _ownsRoot = true;
            var home = Path.Combine(_root, "home");
            var global = Path.Combine(_root, "global");
            var builtin = Path.Combine(_root, "builtin");
            foreach (var directory in new[] { home, global, ProjectRoot, builtin }) Directory.CreateDirectory(directory);
            // Only builtin exists as a skill root; other configured skill directories remain absent.
            var git = Path.Combine(builtin, ".git");
            Directory.CreateDirectory(git);
            File.WriteAllText(Path.Combine(git, "config"), "[core]\nignorecase = true\nexcludesfile = fixture.ignore\n");
            File.WriteAllText(Path.Combine(git, "fixture.ignore"), "");
            var skill = Path.Combine(builtin, "fixture-builtin");
            Directory.CreateDirectory(skill);
            File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: fixture-builtin\ndescription: Owned fixture skill.\n---\nFixture text only.\n");
            var catalogOptions = new CatalogOptions { GlobalRoot = global };
            var projectTask = Track(new ProjectCatalog(catalogOptions).UpsertFromPathAsync(ProjectRoot, CancellationToken.None));
            var project = await projectTask.ConfigureAwait(false);
            var session = new SessionViewDescriptor
            {
                SessionId = SessionId,
                Kind = SessionViewKind.ProjectSession,
                ProjectRef = project.Id,
                ProviderId = Provider.Descriptor.ProviderId.Value,
                ProviderKey = Provider.Descriptor.ProviderId.Value,
                WorkingDirectory = ProjectRoot,
                Title = "Owned fixture",
                ModelId = "fixture-model",
                AgentPromptId = "default",
                CreatedAt = new DateTimeOffset(2026, 9, 8, 0, 0, 0, TimeSpan.Zero),
            };
            var journal = new SessionViewJournalStore(catalogOptions);
            var header = Track(journal.EnsureHeaderAsync(session, CancellationToken.None));
            await header.ConfigureAwait(false);
            // Header/state cache writes only update rows; a genuine summary creates the row.
            var store = journal.CreateSessionStore();
            Provider.JournalStore = store;
            var summary = Track(store.UpsertSessionAsync(new AgentSessionSummary
            {
                SessionId = session.SessionId,
                ProviderId = Provider.Descriptor.ProviderId,
                ProviderKey = Provider.Descriptor.ProviderId.Value,
                WorkingDirectory = session.WorkingDirectory,
                Title = session.Title,
                CreatedAt = session.CreatedAt,
                UpdatedAt = session.CreatedAt,
                ModelId = session.ModelId,
                ReasoningEffort = session.ReasoningEffort,
                AgentPromptId = session.AgentPromptId,
            }, CancellationToken.None));
            await summary.ConfigureAwait(false);
            var state = Track(journal.AppendStateAsync(session, new SessionViewLocalState
            {
                ProviderKey = session.ProviderKey,
                ModelId = session.ModelId,
                ReasoningEffort = session.ReasoningEffort,
                AgentPromptId = session.AgentPromptId,
            }, CancellationToken.None));
            await state.ConfigureAwait(false);
            var readback = Track(store.GetSessionAsync(SessionId, CancellationToken.None));
            var metadata = await readback.ConfigureAwait(false);
            Assert.IsNotNull(metadata);
            Assert.AreEqual(session.SessionId, metadata.SessionId);
            Assert.AreEqual(session.WorkingDirectory, metadata.WorkspacePath);
            Assert.AreEqual(session.CreatedAt, metadata.CreatedAt);
            Assert.AreEqual(session.ProviderKey, metadata.ProviderKey);
            Assert.AreEqual(session.ModelId, metadata.ModelId);
            Assert.AreEqual(session.ReasoningEffort, metadata.ReasoningEffort);
            Assert.AreEqual(session.AgentPromptId, metadata.AgentPromptId);
            Assert.IsNotNull(metadata.ViewState);
            Assert.AreEqual(session.ProviderKey, metadata.ViewState.ProviderKey);
            Assert.AreEqual(session.ModelId, metadata.ViewState.ModelId);
            Assert.AreEqual(session.ReasoningEffort, metadata.ViewState.ReasoningEffort);
            Assert.AreEqual(session.AgentPromptId, metadata.ViewState.AgentPromptId);
            if (!holdPreparation) Provider.ReleasePreparation.TrySetResult();
            var creation = Track(CodeAltaHost.CreateAsync(new CodeAltaHostOptions
            {
                GlobalRoot = global,
                CurrentProjectPath = ProjectRoot,
                DiscoveryScope = new SessionDiscoveryScope(home, _root),
                BuiltInSkillRoot = builtin,
                OwnedCommandReceiptCapacity = capacity,
                ReviewOwnedCommandPermissions = reviewPermissions,
                // The host of the desktop: it approves by itself, and the mode of a session comes first.
                AutoApproveOwnedPermissions = sessionPermissionModes,
                SessionPermissionModes = sessionPermissionModes,
                // Like the desktop, the host of the fixture shows what the model suggests.
                ShowsPromptSuggestions = true,
                ReviewOwnedPermissionsPolicy = sessionPermissionModes ? () => ReviewByDefault : null,
                InheritPermissionModePolicy = () => InheritPermissions,
                PluginEnvironment = FrozenDictionary<string, string?>.Empty,
                StartPlugins = false,
                OwnsLogging = false,
                IsHeadless = true,
                ConfigureModelProviders = registry => registry.RegisterOrReplace(Provider.Descriptor, Provider.CreateRuntime),
            }, CancellationToken.None));
            _host = await creation.ConfigureAwait(false);
            // A setup observer may already have timed out. Never publish an unowned late host.
            if (_cleaning) await BeginDisposal().ConfigureAwait(false);
        }

        private static void RejectReparseAncestors(string root)
        {
            for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Fixture ancestry contains a reparse node.");
        }

        internal OwnedSessionCommandAdmission AdmitSend(OwnedTextSendRequest request, CancellationToken cancellationToken = default)
            => RetainAdmission(Host.Commands.AdmitSend(request, cancellationToken));

        internal OwnedSessionCommandAdmission AdmitAbort(OwnedAbortRequest request)
            => RetainAdmission(Host.Commands.AdmitAbort(request));

        internal OwnedSessionCommandAdmission AdmitSteer(OwnedTextSteerRequest request, CancellationToken cancellationToken = default)
            => RetainAdmission(Host.Commands.AdmitSteer(request, cancellationToken));

        internal OwnedSessionCommandAdmission AdmitCompact(OwnedCompactRequest request, CancellationToken cancellationToken = default)
            => RetainAdmission(Host.Commands.AdmitCompact(request, cancellationToken));

        internal OwnedSessionCommandAdmission AdmitAbortRun(OwnedAbortRunRequest request, CancellationToken cancellationToken = default)
            => RetainAdmission(Host.Commands.AdmitAbortRun(request, cancellationToken));

        // Holds the catalog-mutation reservation as an archive, a deletion, a move or a provider change of another session
        // does while it runs (every session), or as the retirement of one session does (retiring: that session only).
        internal IDisposable HoldCatalogReservation(string? retiring = null)
        {
            var commands = typeof(OwnedSessionCommandService);
            var gate = commands.GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Host.Commands)!;
            var reservation = commands.GetField("_deleteWork", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var retired = commands.GetField("_retiringSessionId", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                reservation.SetValue(Host.Commands, held.Task);
                retired.SetValue(Host.Commands, retiring);
            }
            return new Release(() =>
            {
                lock (gate)
                {
                    reservation.SetValue(Host.Commands, null);
                    retired.SetValue(Host.Commands, null);
                }
                held.TrySetResult("ok");
            });
        }

        private sealed class Release(Action release) : IDisposable
        {
            public void Dispose() => release();
        }

        internal async Task<OwnedAbortRunRequest> AbortRunRequest()
        {
            var state = await Observe(Host.RuntimeService.GetCurrentStateAsync(SessionId));
            return new("abort-run", SessionId, state.RuntimeInstanceId, state.Entry!.AttachmentGeneration, "owned-run-1");
        }

        internal async Task<OwnedCompactRequest> PrepareCompact()
        {
            var send = Send();
            await ObserveReadiness(Provider.SendStarted.Task, send, "send");
            Provider.ReleaseSend.TrySetResult();
            await Observe(send.Completion);
            var marker = Guid.NewGuid().ToString("N");
            Provider.RecordIdle(marker);
            using var timeout = new CancellationTokenSource(TestDeadlines.Hang);
            await Track(Committed());
            var state = await Observe(Host.RuntimeService.GetCurrentStateAsync(SessionId));
            Assert.IsNull(state.Entry!.ActiveRunId);
            return new("compact", SessionId, state.RuntimeInstanceId, state.Entry.AttachmentGeneration);
            async Task Committed()
            {
                await foreach (var value in Host.RuntimeService.StreamEventsAsync(timeout.Token))
                    if (value is SessionAgentEvent { Event: AgentSessionUpdateEvent update }
                        && update.Kind == AgentSessionUpdateKind.Idle && update.Message == marker) return;
                Assert.Fail("Runtime closed before the exact fake idle event committed.");
            }
        }

        internal async Task<OwnedTextSteerRequest> SteerRequest()
        {
            var marker = Guid.NewGuid().ToString("N");
            Provider.RecordRun("owned-run-1", marker);
            // Display is only a commit-readiness signal, never target authority. Join the complete
            // observation (including iterator disposal) before releasing its timeout source.
            using var timeout = new CancellationTokenSource(TestDeadlines.Hang);
            await Track(Committed());
            var state = await Observe(Host.RuntimeService.GetCurrentStateAsync(SessionId));
            return new("steer", SessionId, state.RuntimeInstanceId, state.Entry!.AttachmentGeneration, "owned-run-1", "exact steer text");
            async Task Committed()
            {
                await foreach (var replacement in Host.RuntimeService.Display.ObserveAsync(timeout.Token))
                {
                    if (replacement.Snapshot.Sessions.Any(session => session.SessionId == SessionId
                        && session.Text.Any(text => text.ContentId == marker && text.Text == "inert steering readiness"))) return;
                }
                Assert.Fail("Display closed before the fake run event committed.");
            }
        }

        private OwnedSessionCommandAdmission RetainAdmission(OwnedSessionCommandAdmission admission)
        {
            // Retain even an unexpectedly accepted receipt before any rejection/replay assertion.
            if (admission.Receipt is not null) Track(admission.Receipt.Completion);
            return admission;
        }

        internal OwnedSessionCommandReceipt Send(string id = "send") => Accept(AdmitSend(new(id, SessionId, "text")));
        internal Task<AgentPermissionDecision> Permission(AgentPermissionRequestHandler handler)
            => Track(handler(Provider.CommandRequest(), CancellationToken.None));

        internal async Task<SessionPermissionHandle> PendingHandle()
        {
            var pending = await Observe(Host.RuntimeService.Permissions.ListAsync().AsTask());
            return pending.Single().Handle;
        }
        internal OwnedSessionCommandReceipt Abort(OwnedSessionCommandReceipt send, string id = "abort")
            => Accept(AdmitAbort(new(id, send.OperationId)));

        internal OwnedSessionCommandReceipt Accept(OwnedSessionCommandAdmission admission)
        {
            if (admission.Receipt is not null) Track(admission.Receipt.Completion);
            Assert.AreEqual(OwnedSessionCommandAdmissionKind.Accepted, admission.Kind);
            Assert.IsNotNull(admission.Receipt);
            return admission.Receipt;
        }

        internal TaskCompletionSource NewGate()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                _gates.Add(gate);
                if (_cleaning) gate.TrySetResult();
            }
            return gate;
        }

        internal Task Track(Task task)
        {
            lock (_gate)
            {
                _tasks.Add(task);
                _observers.Add(ObserveFaultAsync(task));
            }
            return task;
        }

        internal Task<T> Track<T>(Task<T> task)
        {
            Track((Task)task);
            return task;
        }

        private async Task ObserveFaultAsync(Task task)
        {
            try { await task.ConfigureAwait(false); }
            catch (Exception ex) { lock (_gate) _observedFaults.Add(ex); }
        }

        internal Task Observe(Task task) => Track(Track(task).WithinAsync(TestDeadlines.Hang));
        internal Task<T> Observe<T>(Task<T> task) => Track(Track(task).WithinAsync(TestDeadlines.Hang));

        internal Task ObserveReadiness(Task readiness, OwnedSessionCommandReceipt receipt, string stage)
            => Track(ObserveReadinessAsync(readiness, receipt, stage));

        private async Task ObserveReadinessAsync(Task readiness, OwnedSessionCommandReceipt receipt, string stage)
        {
            // Notifications are not executable work: failed preparation may never signal them.
            // Retain the actual race and bounded observer, but not the bare notification.
            var completion = Track(receipt.Completion);
            var race = Track(Task.WhenAny(readiness, completion));
            var wait = Track(race.WithinAsync(TestDeadlines.Hang));
            try { await wait.ConfigureAwait(false); }
            catch (TimeoutException) { throw new TimeoutException($"Provider readiness timed out at {stage}."); }
            if (readiness.IsCompletedSuccessfully) return;
            // Receipt contracts expose stable results, never raw owner exception details.
            Assert.IsTrue(completion.IsCompletedSuccessfully, $"No successful readiness or receipt result at {stage}.");
            var result = await completion.ConfigureAwait(false);
            Assert.Fail($"Receipt completed before provider readiness at {stage}: Outcome={result.Outcome}; Code={result.Code}.");
        }

        internal Task BeginDisposal()
        {
            lock (_gate) return _disposal ??= Track(Host.DisposeAsync().AsTask());
        }

        private async Task CleanupAsync()
        {
            _cleaning = true;
            Provider.ReleaseAll();
            lock (_gate) foreach (var gate in _gates) gate.TrySetResult();
            var confirmed = true;
            if (_setup is not null) confirmed &= await DrainBatchAsync([_setup]).ConfigureAwait(false);
            var finalWork = new List<Task>();
            if (_host is not null) finalWork.Add(BeginDisposal());
            if (_body is not null) finalWork.Add(_body);
            confirmed &= await DrainBatchAsync(finalWork).ConfigureAwait(false);
            Task[] tasks;
            lock (_gate) tasks = [.. _tasks, .. _observers];
            confirmed &= await DrainBatchAsync(tasks).ConfigureAwait(false);
            lock (_gate)
                foreach (var fault in _observedFaults)
                    if (!_failures.Contains(fault)) _failures.Add(fault);
            if (confirmed && _failures.Count == 0 && _ownsRoot)
            {
                try
                {
                    if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
                }
                catch (Exception ex) { _failures.Add(ex); }
            }
        }

        private async Task<bool> DrainBatchAsync(IEnumerable<Task> tasks)
        {
            // Start independent observations together; cleanup does not grow _observers.
            var workers = tasks.Distinct().Select(DrainAsync).ToArray();
            _cleanupWorkers.AddRange(workers);
            var confirmed = true;
            foreach (var worker in workers) confirmed &= await worker.ConfigureAwait(false);
            return confirmed;
        }

        private async Task<bool> DrainAsync(Task task)
        {
            // Each task has its own timeout, not one already-expired shared cleanup token.
            var observer = task.WithinAsync(TestDeadlines.Hang);
            lock (_gate) _cleanupWaits.Add(observer);
            try { await observer.ConfigureAwait(false); return true; }
            catch (Exception ex)
            {
                lock (_gate) _failures.Add(ex);
                // A faulted disposal does not prove that dependencies terminated all their work.
                return false;
            }
        }
    }

    private sealed class ControlledProvider
    {
        public IAgentSessionJournalStore? JournalStore { get; set; }
        private int _runtimeStarts, _resumes, _creates, _sends, _aborts, _runtimeDisposals, _earlyDisposals, _active;
        private int _runtimeStops, _sessionDisposals;
        internal ControlledProvider(string providerId = "owned-fixture")
            => Descriptor = new(new ModelProviderId(providerId), "Owned fixture") { DefaultModelId = "fixture-model" };
        internal bool ResumeNotFound { get; set; }
        internal bool FailPreparation { get; set; }
        internal bool FailSend { get; set; }
        internal bool RequestInteractions { get; set; }
        internal bool RequestPreparationPermission { get; set; }
        internal bool RequestPerSendPermission { get; set; }
        internal string? CurrentRun { get; set; }
        internal bool WrongSteerResult { get; set; }
        internal bool SupportIdleCompaction { get; set; }
        internal bool HoldCompactAdmission { get; set; }
        internal bool HoldCompact { get; set; }
        internal bool FailCompact { get; set; }
        internal AgentCompactionOutcome CompactOutcome { get; set; } = new(true, "inert completed compaction");
        internal CancellationToken CompactToken { get; private set; }
        private int _compactions;
        internal int Compactions => Volatile.Read(ref _compactions);
        internal TaskCompletionSource CompactEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseCompactAdmission { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CompactStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource CompactCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseCompact { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal AgentSteerOptions? SteerOptions { get; private set; }
        internal CancellationToken SteerToken { get; private set; }
        internal int SteerDeliveries { get; private set; }
        private readonly HashSet<string> _heldSteers = new(StringComparer.Ordinal);
        private Action<AgentEvent>? _handler;
        internal void RecordRun(string run, string marker)
        {
            CurrentRun = run;
            _handler!(new AgentSessionUpdateEvent(Descriptor.ProviderId, LastSessionId!, DateTimeOffset.UtcNow,
                new AgentRunId(run), AgentSessionUpdateKind.Warning, "inert recorded run"));
            _handler!(new AgentContentCompletedEvent(Descriptor.ProviderId, LastSessionId!, DateTimeOffset.UtcNow,
                new AgentRunId(run), AgentContentKind.Notice, marker, null, "inert steering readiness"));
        }
        internal void Suggest(string suggestion)
            => _handler!(new AgentPromptSuggestionEvent(Descriptor.ProviderId, LastSessionId!, DateTimeOffset.UtcNow, suggestion));
        internal void RecordIdle(string marker)
        {
            CurrentRun = null;
            _handler!(new AgentSessionUpdateEvent(Descriptor.ProviderId, LastSessionId!, DateTimeOffset.UtcNow, null, AgentSessionUpdateKind.Idle, marker));
        }
        internal TaskCompletionSource SteerStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SteerCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SendCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseSteer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<AgentPermissionDecision>? SendPermission { get; private set; }
        internal bool SupportRunLifecycle { get; set; }
        internal bool SupportExactAbort { get; set; }
        internal bool HoldExactAbort { get; set; }
        internal bool HoldExactAdmission { get; set; }
        internal bool FailExactAbort { get; set; }
        internal int ExactTraversals;
        internal int ExactAdmissions;
        internal TaskCompletionSource ExactEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseExactAdmission { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ExactAbortStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ExactCallerCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseExactAbort { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int RunBindings { get; private set; }
        internal int RunClosures { get; private set; }
        internal CancellationToken BoundRunToken { get; private set; }
        private CancellationTokenSource? _boundRunSource;
        private Task _boundRunCancellation = Task.CompletedTask;
        internal Task CancelBoundRun() => _boundRunCancellation = _boundRunSource!.CancelAsync();
        internal AgentPermissionDecisionKind? PreparationDecision { get; private set; }
        internal AgentSendOptions? FirstSendOptions { get; private set; }
        internal AgentSendOptions? SecondSendOptions { get; private set; }
        internal Task? AbortDependency { get; set; }
        internal string RequestedCommand { get; set; } = "inert fixture command";
        internal string RequestedReason { get; set; } = "fixture";
        internal bool RequestedDenialTakesFeedback { get; set; }
        internal AgentCommandPermissionRequest CommandRequest() => new(Descriptor.ProviderId, LastSessionId!, DateTimeOffset.UtcNow,
            null, "owned-permission", null, RequestedCommand, Options!.WorkingDirectory, null, RequestedReason, null, null, null) { DenialTakesFeedback = RequestedDenialTakesFeedback };
        internal TaskCompletionSource PreparationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleasePreparation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource SecondSendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseSecondSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource AbortStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseAbort { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int RuntimeStarts => Volatile.Read(ref _runtimeStarts);
        internal int Resumes => Volatile.Read(ref _resumes);
        internal int Creates => Volatile.Read(ref _creates);
        internal int Sends => Volatile.Read(ref _sends);
        internal int Aborts => Volatile.Read(ref _aborts);
        internal int RuntimeDisposals => Volatile.Read(ref _runtimeDisposals);
        internal int RuntimeStops => Volatile.Read(ref _runtimeStops);
        internal int SessionDisposals => Volatile.Read(ref _sessionDisposals);
        internal int EarlyDisposals => Volatile.Read(ref _earlyDisposals);
        internal string? LastSessionId { get; private set; }
        internal AgentSessionCreateOptions? Options { get; private set; }
        internal string? SessionPermissionMode { get; private set; }
        internal AgentInput? Input { get; private set; }
        internal CancellationToken SendToken { get; private set; }
        internal AgentPermissionDecisionKind? PermissionDecision { get; private set; }
        internal bool InputCancelled { get; private set; }
        public ModelProviderDescriptor Descriptor { get; }
        public Task StartAsync(CancellationToken cancellationToken = default) { Interlocked.Increment(ref _runtimeStarts); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken = default) { Interlocked.Increment(ref _runtimeStops); return Task.CompletedTask; }
        internal bool ExposeSelectionModels { get; set; }
        // More models listed after the fixture ones, as a provider with a large inventory (Azure OpenAI) reports.
        internal int ExtraSelectionModels { get; set; }
        internal Task? ProbeDependency { get; set; }
        internal TaskCompletionSource ProbeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
        {
            if (!ExposeSelectionModels) throw new InvalidOperationException("Unexpected provider probe.");
            ProbeStarted.TrySetResult();
            if (ProbeDependency is { } dependency) await dependency.ConfigureAwait(false);
            return new ModelProviderProbeResult { ProviderId = Descriptor.ProviderId,
                Models = [new("fixture-model"), new("selected-model", SupportedReasoningEfforts: [AgentReasoningEffort.High]),
                    new("image-model", Capabilities: new Dictionary<string, object?> { ["supportsImageInput"] = true }),
                    new("text-model", Capabilities: new Dictionary<string, object?> { ["supportsImageInput"] = false,
                        [AgentReasoningEffortCapability.CompleteListKey] = true }),
                    .. Enumerable.Range(0, ExtraSelectionModels).Select(static index => new AgentModelInfo($"listed-{index:D3}"))] };
        }
        public IModelProviderTurnExecutor CreateTurnExecutor() => throw new InvalidOperationException("Unexpected turn-executor route.");
        internal IModelProviderRuntime CreateRuntime() => new Runtime(this);

        public Task<IAgentSession> CreateSessionAsync(AgentSessionCreateOptions options, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _creates);
            return PrepareAsync(options.SessionId ?? throw new InvalidOperationException("Missing preserved session ID."), options);
        }

        public Task<IAgentSession> ResumeSessionAsync(string sessionId, AgentSessionResumeOptions options, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _resumes);
            if (ResumeNotFound) throw new KeyNotFoundException("Controlled resume miss.");
            return PrepareAsync(sessionId, options);
        }

        private async Task<IAgentSession> PrepareAsync(string sessionId, AgentSessionCreateOptions options)
        {
            Interlocked.Increment(ref _active);
            try
            {
                LastSessionId = sessionId;
                Options = options;
                SessionPermissionMode = options.PermissionMode;
                if (RequestPreparationPermission)
                    PreparationDecision = (await options.OnPermissionRequest(CommandRequest(), CancellationToken.None).ConfigureAwait(false)).Kind;
                PreparationStarted.TrySetResult();
                await ReleasePreparation.Task.ConfigureAwait(false);
                if (FailPreparation) throw new InvalidOperationException("Controlled preparation failure.");
                return SupportExactAbort ? new ExactSession(this, sessionId)
                    : SupportIdleCompaction ? new CompactSession(this, sessionId) : new Session(this, sessionId);
            }
            finally { Interlocked.Decrement(ref _active); }
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _runtimeDisposals);
            if (Volatile.Read(ref _active) != 0) Interlocked.Increment(ref _earlyDisposals);
            return ValueTask.CompletedTask;
        }

        internal void ReleaseAll()
        {
            ReleasePreparation.TrySetResult();
            ReleaseSend.TrySetResult();
            ReleaseSecondSend.TrySetResult();
            ReleaseAbort.TrySetResult();
            ReleaseSteer.TrySetResult();
            ReleaseCompactAdmission.TrySetResult();
            ReleaseCompact.TrySetResult();
            ReleaseExactAbort.TrySetResult();
            ReleaseExactAdmission.TrySetResult();
        }

        // A fresh runtime for every real registry factory call, including resume-fallback creation.
        private sealed class Runtime(ControlledProvider owner) : IModelProviderSessionRuntime
        {
            public ModelProviderDescriptor Descriptor => owner.Descriptor;
            public Task StartAsync(CancellationToken cancellationToken = default) => owner.StartAsync(cancellationToken);
            public Task StopAsync(CancellationToken cancellationToken = default) => owner.StopAsync(cancellationToken);
            public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default) => owner.ProbeAsync(cancellationToken);
            public IModelProviderTurnExecutor CreateTurnExecutor() => owner.CreateTurnExecutor();
            public Task<IAgentSession> CreateSessionAsync(AgentSessionCreateOptions options, CancellationToken cancellationToken = default)
                => owner.CreateSessionAsync(options, cancellationToken);
            public Task<IAgentSession> ResumeSessionAsync(string sessionId, AgentSessionResumeOptions options, CancellationToken cancellationToken = default)
                => owner.ResumeSessionAsync(sessionId, options, cancellationToken);
            public ValueTask DisposeAsync() => owner.DisposeAsync();
        }

        private class Session(ControlledProvider owner, string sessionId) : IAgentSession, IAgentPermissionModeProvider, IAgentSessionTitleProvider
        {
            public async Task RenameAsync(string title, CancellationToken cancellationToken = default)
            {
                var store = owner.JournalStore;
                Assert.IsNotNull(store);
                var summary = await store.GetSessionSummaryAsync(sessionId, cancellationToken);
                Assert.IsNotNull(summary);
                await store.UpsertSessionAsync(summary with { Title = title, TitleSource = AgentSessionTitleSource.User }, cancellationToken);
            }

            public AgentSessionTitleMode TitleMode { get; private set; } = AgentSessionTitles.DefaultMode;
            public void SetTitleMode(AgentSessionTitleMode mode) => TitleMode = mode;
            public Task ReleaseTitleAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public ModelProviderId ProviderId => owner.Descriptor.ProviderId;
            public string? PermissionMode => owner.SessionPermissionMode;
            public void SetPermissionMode(string? permissionMode) => owner.SessionPermissionMode = permissionMode;
            public string SessionId => sessionId;
            public string? WorkspacePath => owner.Options?.WorkingDirectory;
            public async IAsyncEnumerable<AgentEvent> StreamEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                await Task.CompletedTask.ConfigureAwait(false);
                yield break;
            }
            public IDisposable Subscribe(Action<AgentEvent> handler)
            {
                owner._handler = handler;
                return new Subscription(() => owner._handler = null);
            }
            public virtual async Task<AgentRunId> SendAsync(AgentSendOptions options, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref owner._active);
                CancellationTokenSource? runSource = null;
                AgentRunId? boundRun = null;
                try
                {
                    var send = Interlocked.Increment(ref owner._sends);
                    owner.Input = options.Input;
                    owner.SendToken = cancellationToken;
                    using var cancellationReadiness = cancellationToken.Register(() => owner.SendCancelled.TrySetResult());
                    if (send == 1) owner.FirstSendOptions = options;
                    else owner.SecondSendOptions = options;
                    if (owner.SupportRunLifecycle)
                    {
                        runSource = new CancellationTokenSource();
                        owner._boundRunSource = runSource;
                        owner._boundRunCancellation = Task.CompletedTask;
                        owner.BoundRunToken = runSource.Token;
                        boundRun = new AgentRunId("owned-run-" + send);
                        await options.RunLifecycle!.StartedAsync(boundRun.Value, runSource.Token).ConfigureAwait(false);
                        owner.RunBindings++;
                    }
                    if (owner.RequestInteractions)
                    {
                        var permission = owner.Options!.OnPermissionRequest(new AgentGenericPermissionRequest(ProviderId, SessionId, DateTimeOffset.UtcNow, null, "permission", "fixture", default), cancellationToken);
                        owner.PermissionDecision = (await permission.ConfigureAwait(false)).Kind;
                        var input = owner.Options.OnUserInputRequest!(new AgentUserInputRequest(ProviderId, SessionId, DateTimeOffset.UtcNow, null, "input", new AgentUserInputForm([])), cancellationToken);
                        try { await input.ConfigureAwait(false); }
                        catch (OperationCanceledException) { owner.InputCancelled = true; }
                    }
                    if (owner.RequestPerSendPermission)
                        owner.SendPermission = (options.OnPermissionRequest ?? owner.Options!.OnPermissionRequest)(owner.CommandRequest(), CancellationToken.None);
                    (send == 1 ? owner.SendStarted : owner.SecondSendStarted).TrySetResult();
                    if (owner.SendPermission is { } sendPermission)
                        owner.PermissionDecision = (await sendPermission.ConfigureAwait(false)).Kind;
                    await (send == 1 ? owner.ReleaseSend.Task : owner.ReleaseSecondSend.Task).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (owner.FailSend) throw new InvalidOperationException("Controlled provider fault.");
                    return new AgentRunId("owned-run-" + send);
                }
                finally
                {
                    try
                    {
                        if (boundRun is { } run)
                        {
                            try
                            {
                                await options.RunLifecycle!.ClosingAsync(run).ConfigureAwait(false);
                                owner.RunClosures++;
                            }
                            finally { await owner._boundRunCancellation.ConfigureAwait(false); }
                        }
                    }
                    finally { runSource?.Dispose(); Interlocked.Decrement(ref owner._active); }
                }
            }
            public virtual async Task AbortAsync(CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref owner._active);
                try
                {
                    Interlocked.Increment(ref owner._aborts);
                    if (owner.AbortDependency is { } dependency) await dependency.ConfigureAwait(false);
                    owner.AbortStarted.TrySetResult();
                    await owner.ReleaseAbort.Task.ConfigureAwait(false);
                }
                finally { Interlocked.Decrement(ref owner._active); }
            }
            public async Task<AgentRunId> SteerAsync(AgentSteerOptions options, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref owner._active);
                try
                {
                    owner.SteerOptions = options;
                    owner.SteerToken = cancellationToken;
                    using var cancellationReadiness = cancellationToken.Register(() => owner.SteerCancelled.TrySetResult());
                    owner.SteerStarted.TrySetResult();
                    await owner.ReleaseSteer.Task.ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (options.ExpectedRunId?.Value != owner.CurrentRun || owner.CurrentRun is null)
                        throw new InvalidOperationException("Exact run no longer active.");
                    owner.SteerDeliveries++;
                    if (options.WithdrawalId is { } withdrawalId) lock (owner._heldSteers) owner._heldSteers.Add(withdrawalId);
                    return new AgentRunId(owner.WrongSteerResult ? "wrong-returned-run" : owner.CurrentRun);
                }
                finally { Interlocked.Decrement(ref owner._active); }
            }
            // The run holds what was steered until the test gives it to the model.
            public Task<bool> TryWithdrawSteerAsync(string withdrawalId, CancellationToken cancellationToken = default)
            {
                lock (owner._heldSteers) return Task.FromResult(owner._heldSteers.Remove(withdrawalId));
            }
            public Task CompactAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected compaction.");
            public Task<IReadOnlyList<AgentEvent>> GetHistoryAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AgentEvent>>([]);
            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref owner._sessionDisposals);
                if (Volatile.Read(ref owner._active) != 0) Interlocked.Increment(ref owner._earlyDisposals);
                return ValueTask.CompletedTask;
            }
        }

        // Each send owns its original source/worker. No mutable latest-CTS cleanup or real tools.
        private sealed class ExactSession : Session, IAgentTargetedAbortProvider
        {
            private readonly object _gate = new();
            private readonly ControlledProvider _owner;
            private ExactRun? _run;
            internal ExactSession(ControlledProvider owner, string sessionId) : base(owner, sessionId) => _owner = owner;
            public override async Task<AgentRunId> SendAsync(AgentSendOptions options, CancellationToken cancellationToken = default)
            {
                var owner = _owner;
                Interlocked.Increment(ref owner._active);
                var number = Interlocked.Increment(ref owner._sends);
                var run = new ExactRun(owner, new("owned-run-" + number));
                lock (_gate) _run = run;
                owner.BoundRunToken = run.Source.Token;
                if (number == 1) owner.FirstSendOptions = options; else owner.SecondSendOptions = options;
                var forwarding = cancellationToken.Register(() =>
                {
                    owner.SendCancelled.TrySetResult();
                    run.Signal();
                });
                try
                {
                    if (options.RunLifecycle is { } lifecycle)
                    {
                        await lifecycle.StartedAsync(run.Id, run.Source.Token);
                        owner.RunBindings++;
                    }
                    (number == 1 ? owner.SendStarted : owner.SecondSendStarted).TrySetResult();
                    await (number == 1 ? owner.ReleaseSend.Task : owner.ReleaseSecondSend.Task);
                    return run.Id;
                }
                finally
                {
                    lock (_gate) run.Closing = true;
                    var closing = options.RunLifecycle?.ClosingAsync(run.Id) ?? Task.CompletedTask;
                    var registrationDisposal = forwarding.DisposeAsync().AsTask();
                    try { await Task.WhenAll(closing, registrationDisposal); }
                    finally
                    {
                        owner.RunClosures++;
                        lock (_gate) { run.SignalGate.TrySetResult(false); _run = null; }
                        try { await run.Work; }
                        finally
                        {
                            await run.Registration.DisposeAsync();
                            run.Source.Dispose();
                            Interlocked.Decrement(ref owner._active);
                        }
                    }
                }
            }
            public async Task<AgentTargetedAbortOutcome> AbortRunAsync(AgentRunId expectedRunId, CancellationToken cancellationToken = default)
            {
                var owner = _owner;
                Interlocked.Increment(ref owner._active);
                try
                {
                    await using var registration = cancellationToken.Register(() => owner.ExactCallerCancelled.TrySetResult());
                    owner.ExactEntered.TrySetResult();
                    if (owner.HoldExactAdmission) await owner.ReleaseExactAdmission.Task;
                    ExactRun run;
                    lock (_gate)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (_run is not { Closing: false } current || current.Id != expectedRunId)
                            return AgentTargetedAbortOutcome.TargetNotActive;
                        run = current;
                        owner.ExactAdmissions++;
                        run.Signal();
                    }
                    await run.Work;
                    if (owner.FailExactAbort) throw new InvalidOperationException("Private failure after signalling.");
                    return AgentTargetedAbortOutcome.CancellationSignalled;
                }
                finally { Interlocked.Decrement(ref owner._active); }
            }
            public override async Task AbortAsync(CancellationToken cancellationToken = default)
            {
                var owner = _owner;
                ExactRun? run;
                lock (_gate) { run = _run; run?.Signal(); }
                owner.AbortStarted.TrySetResult();
                if (run is not null) await run.Work;
            }
            private sealed class ExactRun
            {
                internal ExactRun(ControlledProvider owner, AgentRunId id)
                {
                    Id = id;
                    if (owner.HoldExactAbort)
                        Registration = Source.Token.Register(() =>
                        {
                            owner.ExactAbortStarted.TrySetResult();
                            owner.ReleaseExactAbort.Task.GetAwaiter().GetResult();
                        });
                    Work = CancelAsync(owner);
                }
                internal AgentRunId Id { get; }
                internal CancellationTokenSource Source { get; } = new();
                internal TaskCompletionSource<bool> SignalGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
                internal Task Work { get; }
                internal CancellationTokenRegistration Registration { get; }
                internal bool Closing { get; set; }
                internal void Signal() => SignalGate.TrySetResult(true);
                private async Task CancelAsync(ControlledProvider owner)
                {
                    if (!await SignalGate.Task) return;
                    Interlocked.Increment(ref owner.ExactTraversals);
                    var traversal = Source.CancelAsync();
                    if (!owner.HoldExactAbort) owner.ExactAbortStarted.TrySetResult();
                    await traversal;
                }
            }
        }

        private sealed class CompactSession : Session, IAgentIdleCompactionProvider
        {
            private readonly ControlledProvider _owner;
            internal CompactSession(ControlledProvider owner, string sessionId) : base(owner, sessionId) => _owner = owner;

            public async Task<AgentCompactionOutcome?> TryCompactWhenIdleAsync(CancellationToken cancellationToken = default)
            {
                var owner = _owner;
                Interlocked.Increment(ref owner._active);
                try
                {
                    owner.CompactToken = cancellationToken;
                    using var readiness = cancellationToken.Register(() => owner.CompactCancelled.TrySetResult());
                    owner.CompactEntered.TrySetResult();
                    if (owner.HoldCompactAdmission) await owner.ReleaseCompactAdmission.Task.ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (owner.CurrentRun is not null) return null;
                    Interlocked.Increment(ref owner._compactions);
                    owner.CompactStarted.TrySetResult();
                    if (owner.HoldCompact) await owner.ReleaseCompact.Task.ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (owner.FailCompact) throw new InvalidOperationException("Private fixture provider failure.");
                    return owner.CompactOutcome;
                }
                finally { Interlocked.Decrement(ref owner._active); }
            }
        }

        private sealed class Subscription(Action dispose) : IDisposable
        {
            public void Dispose() => dispose();
        }
    }
}
