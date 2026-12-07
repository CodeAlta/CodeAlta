using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Memory;
using CodeAlta.CodeMode;
using CodeAlta.Hosting;
using CodeAlta.LiveTool;
using CodeAlta.LiveTool.Scripts;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Memory;

namespace CodeAlta.Tests;

[TestClass]
public sealed class MemoryLiveToolAndCodeModeTests
{
    private static readonly string TestProjectId = Guid.CreateVersion7().ToString("D");

    private static async Task<(SessionRuntimeService Runtime, AltaCommandDispatcher Dispatcher, AltaScriptBinding Binding, string ProjectDir)> CreateHarnessAsync(string rootPath)
    {
        var globalRoot = Path.Combine(rootPath, "global");
        var stateRoot = Path.Combine(rootPath, "state");
        var projectDir = Path.Combine(rootPath, "repo");
        Directory.CreateDirectory(globalRoot);
        Directory.CreateDirectory(stateRoot);
        Directory.CreateDirectory(projectDir);

        var catalogOptions = new CatalogOptions { GlobalRoot = globalRoot, StateRoot = stateRoot };
        var projectCatalog = new ProjectCatalog(catalogOptions);
        var sessionViewCatalog = new SessionViewCatalog(catalogOptions);
        var hub = new AgentHub(new ModelProviderRegistry());
        var agentSessionCatalog = new AgentSessionCatalog(sessionViewCatalog.JournalStore.CreateSessionStore());
        var templates = new AgentInstructionTemplateProvider(catalogOptions: catalogOptions);

        var runtime = new SessionRuntimeService(hub, agentSessionCatalog, projectCatalog, sessionViewCatalog, templates, catalogOptions);
        await projectCatalog.SaveAsync(new ProjectDescriptor
        {
            Id = TestProjectId,
            Slug = "repo",
            Name = "repo",
            DisplayName = "Repo",
            ProjectPath = projectDir,
        }, "test", CancellationToken.None);

        var registry = new AltaCommandRegistry();
        var services = new AltaServiceCollection()
            .Add(catalogOptions)
            .Add(projectCatalog)
            .Add(sessionViewCatalog)
            .Add(new SpaceCatalog(projectCatalog))
            .Add(runtime)
            .Add(registry);
        var dispatcher = new AltaCommandDispatcher(registry, services);
        var binding = new AltaScriptBinding(dispatcher.Describe(AltaCallerIdentity.Cli, projectDir), runsCommandLines: true);
        return (runtime, dispatcher, binding, projectDir);
    }

    [TestMethod]
    public async Task CodeMode_AltaMemoryNamespace_DescribesAndExecutesFullCrudEndToEnd()
    {
        using var temp = TestTempDirectory.Create();
        var (runtime, dispatcher, binding, projectDir) = await CreateHarnessAsync(temp.Path);
        await using (runtime)
        {
            // 1. Verify Code Mode exposes typed declarations for all `alta.memory.*` commands.
            var api = new CodeModeApi(binding.Functions);
            var paths = binding.Functions.Select(static f => f.Path).ToHashSet(StringComparer.Ordinal);
            Assert.IsTrue(paths.Contains("alta.memory.list"));
            Assert.IsTrue(paths.Contains("alta.memory.read"));
            Assert.IsTrue(paths.Contains("alta.memory.search"));
            Assert.IsTrue(paths.Contains("alta.memory.save"));
            Assert.IsTrue(paths.Contains("alta.memory.delete"));
            Assert.IsTrue(paths.Contains("alta.memory.promote"));
            StringAssert.Contains(api.Declarations, "memory: {");

            // 2. Execute a real Code Mode JS script that saves, lists, reads, searches, and deletes a memory!
            var caller = AltaCallerIdentity.Host with { SourceProjectId = TestProjectId, ScriptRunId = "run-mem-1" };
            var host = new CodeModeHost(api, new CodeModeScriptCache());
            var result = await host.RunAsync(CodeModeSource.Prepare("""
                const saved = await alta.memory.save({
                  scope: "project",
                  type: "feedback",
                  name: "Prefer Debug build",
                  description: "Always compile with -c Debug when Release is running",
                  stdin: "On Windows the Release binary is locked while Desktop runs."
                });
                const listed = await alta.memory.list({ scope: "project" });
                const read = await alta.memory.read({ id: saved.id, scope: "project" });
                const found = await alta.memory.search({ query: "Release binary locked" });
                const deleted = await alta.memory.delete({ id: saved.id, scope: "project" });
                return { saved, listCount: listed.length, readBody: read.body, foundCount: found.length, trashed: deleted.trashed };
                """),
                new AltaScriptCallHandler(dispatcher, binding, caller, projectDir));

            Assert.AreEqual(CodeModeRunStatus.Completed, result.Status, result.Error?.Message);
            using var doc = JsonDocument.Parse(result.ValueJson!);
            Assert.AreEqual(false, doc.RootElement.GetProperty("saved").GetProperty("pending").GetBoolean());
            Assert.IsTrue(doc.RootElement.GetProperty("listCount").GetInt32() >= 2); // item + summary
            StringAssert.Contains(doc.RootElement.GetProperty("readBody").GetString(), "Release binary is locked");
            Assert.IsTrue(doc.RootElement.GetProperty("foundCount").GetInt32() >= 2); // hit + summary
            Assert.IsTrue(doc.RootElement.GetProperty("trashed").GetBoolean());
        }
    }

    [TestMethod]
    public void AltaSandboxGate_AllowsOnlyExplicitMemoryVerbsAndRefusesDeleteAndPromote()
    {
        Assert.IsTrue(AltaSandboxGate.Allows("alta memory list"));
        Assert.IsTrue(AltaSandboxGate.Allows("alta memory read"));
        Assert.IsTrue(AltaSandboxGate.Allows("alta memory search"));
        Assert.IsTrue(AltaSandboxGate.Allows("alta memory save"));

        Assert.IsFalse(AltaSandboxGate.Allows("alta memory delete"), "Sandboxed sessions must not delete memories.");
        Assert.IsFalse(AltaSandboxGate.Allows("alta memory promote"), "Sandboxed sessions must not promote memories.");
    }

    [TestMethod]
    public async Task PromptSnapshot_StaysByteIdenticalAcrossSavesAndRefreshesOnlyOnCompaction()
    {
        using var temp = TestTempDirectory.Create();
        var (runtime, _, _, projectDir) = await CreateHarnessAsync(temp.Path);
        await using (runtime)
        {
            var project = new ProjectDescriptor { Id = TestProjectId, Slug = "repo", DisplayName = "Repo", ProjectPath = projectDir };
            var session = new SessionViewDescriptor
            {
                SessionId = "sess-cache-1",
                ProviderId = "codex",
                ProviderKey = "codex",
                ProjectRef = TestProjectId,
                WorkingDirectory = projectDir,
                Kind = SessionViewKind.ProjectSession,
                CreatedAt = DateTimeOffset.UtcNow,
            };

            var snap1 = await runtime.EnsureSessionMemorySnapshotAsync(session, project, "codex", "gpt-5", CancellationToken.None);
            Assert.IsNotNull(snap1);
            StringAssert.Contains(snap1, "No memories are stored yet");

            // Save a new memory mid-session: snapshot MUST remain byte-identical!
            var principal = await runtime.ResolveSessionMemoryPrincipalAsync(session, project, CancellationToken.None);
            var saved = await runtime.MemoryStore.SaveAsync(principal, new MemorySaveRequest(
                MemoryScope.Project, null, MemoryType.Project, "Freeze Friday", "Deploy freeze", "Freeze begins 2026-12-11."));
            Assert.IsTrue(saved.Succeeded);

            var snap2 = await runtime.EnsureSessionMemorySnapshotAsync(session, project, "codex", "gpt-5", CancellationToken.None);
            Assert.AreEqual(snap1, snap2, "Prompt memory snapshot must remain byte-identical across mid-session saves.");

            // Compaction clears the snapshot -> next window sees the new memory!
            await runtime.ClearSessionMemorySnapshotAsync(session, CancellationToken.None);
            var snap3 = await runtime.EnsureSessionMemorySnapshotAsync(session, project, "codex", "gpt-5", CancellationToken.None);
            Assert.AreNotEqual(snap1, snap3);
            StringAssert.Contains(snap3!, "Freeze Friday");
        }
    }

    [TestMethod]
    public void MemoryPromptHelper_EmitsCodeModeGuidanceAndHonestOffNote()
    {
        var codeModeOnly = MemoryPromptHelper.BuildMemoryIndexSection(MemoryMode.ReadWrite, "- [project/feedback] `fb1` — Title: Desc", codeMode: "only");
        Assert.IsNotNull(codeModeOnly);
        StringAssert.Contains(codeModeOnly, "alta.memory.list");
        StringAssert.Contains(codeModeOnly, "alta.memory.save");
        StringAssert.Contains(codeModeOnly, "codemode.describe");

        var codeModeOn = MemoryPromptHelper.BuildMemoryIndexSection(MemoryMode.ReadWrite, "- [project/feedback] `fb1` — Title: Desc", codeMode: "on");
        Assert.IsNotNull(codeModeOn);
        StringAssert.Contains(codeModeOn, "alta memory list");
        StringAssert.Contains(codeModeOn, "alta.memory.save");

        var offNote = MemoryPromptHelper.BuildModeChangeNote(MemoryMode.Off);
        StringAssert.Contains(offNote, "already included in earlier turns remains in provider conversation history");
    }

    [TestMethod]
    public async Task ClaudeMemoryImporter_PreviewsAndImportsIdempotentlySkippingSecrets()
    {
        using var temp = TestTempDirectory.Create();
        var claudeMemDir = Path.Combine(temp.Path, "claude-mem");
        Directory.CreateDirectory(claudeMemDir);

        File.WriteAllText(Path.Combine(claudeMemDir, "MEMORY.md"), "# Index\n");
        File.WriteAllText(Path.Combine(claudeMemDir, "feedback_tests.md"), """
            ---
            name: Run no-build tests
            description: Pass --no-build after dotnet build
            type: feedback
            ---
            Always pass --no-build so frontend RPC generation does not race.
            """);
        File.WriteAllText(Path.Combine(claudeMemDir, "leaked.md"), "token = ghp_" + new string('X', 36));

        var store = new MemoryStore(Path.Combine(temp.Path, "memory"));
        var person = new MemoryPrincipal { IsPerson = true, SpaceId = "personal", ProjectKey = "repo-key" };

        var preview = await ClaudeMemoryImporter.PreviewAsync(store, person, claudeMemDir);
        Assert.IsTrue(preview.Found);
        Assert.AreEqual(2, preview.CandidateCount);
        Assert.AreEqual(1, preview.NewCount);
        Assert.AreEqual(1, preview.RejectedCount);

        var imported = await ClaudeMemoryImporter.ImportAsync(store, person, claudeMemDir);
        Assert.IsTrue(imported.Succeeded, imported.ErrorMessage);
        Assert.AreEqual(1, imported.ImportedCount);
        Assert.AreEqual(1, imported.RejectedCount);

        // Second run is idempotent!
        var second = await ClaudeMemoryImporter.ImportAsync(store, person, claudeMemDir);
        Assert.AreEqual(0, second.ImportedCount);
        Assert.AreEqual(1, second.SkippedDuplicateCount);
    }
}
