using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Hosting;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Orchestration.Tests;

/// <summary>
/// A headless host that leaves the shared state of the global root as it is: what it writes, sessions in a folder
/// outside the project catalog and their resume from another process, identifiers chosen by the caller, and the
/// private database such a host runs with.
/// </summary>
[TestClass]
public sealed class HeadlessHostStateTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AHostReportsDeveloperModeOnlyWhenExplicit(bool developer)
    {
        await using var root = new HeadlessTestRoot();
        await using var host = await CodeAltaHost.CreateAsync(new CodeAltaHostOptions
        {
            GlobalRoot = root.GlobalRoot,
            StateRoot = root.StateRoot,
            CurrentProjectPath = root.ProjectRoot,
            DiscoveryScope = new SessionDiscoveryScope(root.Home, root.Root),
            BuiltInSkillRoot = root.BuiltInSkillRoot,
            McpPorts = root.McpPorts,
            ReadsUserHome = false,
            OwnsLogging = false,
            IsHeadless = true,
            IsDeveloper = developer,
            ReadOnlyGlobalState = true,
            ApplicationDatabase = root.CreateDatabase().Database,
            PluginFrontend = PluginFrontends.Cli,
            PluginBuiltIns =
            [
                new BuiltInPluginDefinition
                {
                    Id = "state-probe", DisplayName = "State Probe", Frontends = PluginFrontends.Cli,
                    PluginType = typeof(StateProbePlugin), Factory = static () => new StateProbePlugin(),
                },
            ],
        });

        var context = host.PluginRuntime.ActivePlugins.Single().RuntimeContext;
        Assert.AreEqual(developer, context.Host.IsDeveloper, "a separate state root does not set the flag");

        var state = context.Services.State;
        await state.WriteJsonAsync(PluginStateScope.User, "value", 1);
        await state.WriteJsonAsync(PluginStateScope.Instance, "value", 2);
        Assert.AreEqual(1, await state.ReadJsonAsync<int>(PluginStateScope.User, "value"));
        Assert.AreEqual(2, await state.ReadJsonAsync<int>(PluginStateScope.Instance, "value"));
        Assert.AreEqual(Path.Combine(root.GlobalRoot, "plugin-data", "builtin_state-probe"), state.GetDirectory(PluginStateScope.User));
        Assert.AreEqual(Path.Combine(root.StateRoot, "plugin-data", "builtin_state-probe"), state.GetDirectory(PluginStateScope.Instance));
    }

    /// <summary>A built-in plugin used to check the host's runtime context.</summary>
    [Plugin("state-probe", Frontends = PluginFrontends.Cli)]
    public sealed class StateProbePlugin : PluginBase;

    [TestMethod]
    public async Task ReadOnlyGlobalState_WithItsOwnStateRoot_WritesNothingUnderTheGlobalRoot()
    {
        await using var root = new HeadlessTestRoot();
        File.WriteAllText(Path.Combine(root.GlobalRoot, "config.toml"), "[sessions]\n");
        var before = HeadlessTestRoot.Snapshot(root.GlobalRoot);
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true, separateStateRoot: true, scratchpadRoot: Path.Combine(root.Root, "scratch"));

        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, HeadlessTestRoot.Options(provider, root.ProjectRoot), "Read-only");
        await host.RuntimeService.SendAsync(session, HeadlessTestRoot.Options(provider, root.ProjectRoot), new AgentSendOptions { Input = AgentInput.Text("hello") });
        await host.DisposeAsync();

        CollectionAssert.AreEquivalent(before.ToArray(), HeadlessTestRoot.Snapshot(root.GlobalRoot).ToArray(),
            "Nothing is written under the global root: " + string.Join(", ", HeadlessTestRoot.Snapshot(root.GlobalRoot).Keys.Except(before.Keys)));
        Assert.IsTrue(Directory.EnumerateFiles(Path.Combine(root.StateRoot, "sessions"), session.SessionId + ".jsonl", SearchOption.AllDirectories).Any(),
            "The journal is written under the state root.");
    }

    [TestMethod]
    public async Task ReadOnlyGlobalState_SharingTheGlobalRoot_WritesOnlyTheJournalsOfItsSessions()
    {
        await using var root = new HeadlessTestRoot();
        File.WriteAllText(Path.Combine(root.GlobalRoot, "config.toml"), "[sessions]\n");
        var before = HeadlessTestRoot.Snapshot(root.GlobalRoot);
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true, scratchpadRoot: Path.Combine(root.Root, "scratch"));

        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, HeadlessTestRoot.Options(provider, root.ProjectRoot), "Visible");
        await host.RuntimeService.SendAsync(session, HeadlessTestRoot.Options(provider, root.ProjectRoot), new AgentSendOptions { Input = AgentInput.Text("hello") });
        await host.DisposeAsync();

        var after = HeadlessTestRoot.Snapshot(root.GlobalRoot);
        var written = after.Where(file => !before.TryGetValue(file.Key, out var old) || old != file.Value).Select(static file => file.Key).ToArray();
        Assert.IsTrue(written.Length > 0);
        Assert.IsTrue(written.All(static path => path.StartsWith("sessions" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)),
            "Only the journals are written: " + string.Join(", ", written));
        Assert.IsFalse(Directory.Exists(Path.Combine(root.GlobalRoot, "projects")), "No project is registered.");
        Assert.IsFalse(File.Exists(Path.Combine(root.GlobalRoot, "AGENTS.md")), "The coordinator instructions are not written.");
    }

    [TestMethod]
    public async Task SessionOfAFolderOutsideTheCatalog_IsResumedByIdFromAnotherHostWithAFreshDatabase()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var first = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        Assert.IsNull(await first.ProjectCatalog.GetByPathAsync(root.ProjectRoot), "The folder is no project of the catalog.");
        var created = await first.RuntimeService.CreateProjectSessionAsync(first.CurrentProject, HeadlessTestRoot.Options(provider, root.ProjectRoot), "Uncataloged");
        await first.RuntimeService.SendAsync(created, HeadlessTestRoot.Options(provider, root.ProjectRoot), new AgentSendOptions { Input = AgentInput.Text("first") });
        await first.DisposeAsync();

        var second = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        // The listings leave it out as before: no project of the catalog has its folder.
        Assert.IsNull(await second.RuntimeService.TryGetRecoverableSessionAsync(created.SessionId));
        var resumed = await second.RuntimeService.TryGetResumableSessionAsync(created.SessionId);

        Assert.IsNotNull(resumed);
        Assert.AreEqual(created.SessionId, resumed.SessionId);
        Assert.AreEqual(SessionViewKind.ProjectSession, resumed.Kind);
        Assert.IsNotNull(resumed.ProjectRef);
        var transient = await second.ProjectCatalog.GetByIdAsync(resumed.ProjectRef);
        Assert.IsNotNull(transient, "The folder has a transient project of the catalog of this host.");
        Assert.AreEqual(Path.GetFullPath(root.ProjectRoot).TrimEnd(Path.DirectorySeparatorChar), transient.ProjectPath);
        Assert.IsNull(transient.SourcePath, "A transient project has no file.");

        await second.RuntimeService.SendAsync(resumed, HeadlessTestRoot.Options(provider, root.ProjectRoot), new AgentSendOptions { Input = AgentInput.Text("second") });
        var history = await second.RuntimeService.TryReadStoredHistoryAsync(resumed, null);
        Assert.IsNotNull(history);
        var prompts = history.OfType<AgentContentCompletedEvent>().Where(static item => item.Kind == AgentContentKind.User).Select(static item => item.Content).ToArray();
        CollectionAssert.AreEqual(new[] { "first", "second" }, prompts, "The second prompt continues the same journal.");
        Assert.IsFalse(Directory.Exists(Path.Combine(root.GlobalRoot, "projects")));
    }

    [TestMethod]
    public async Task ExplicitSessionId_NamesTheSessionAndItsJournal_AndIsRefusedWhenTaken()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var id = Guid.NewGuid().ToString("D").ToUpperInvariant();

        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, HeadlessTestRoot.Options(provider, root.ProjectRoot),
            "Chosen id", parentSessionId: null, createdBy: null, worktreeDirectory: null, spaceId: null, sessionId: id);

        Assert.AreEqual(id.ToLowerInvariant(), session.SessionId, "The identifier is kept, in lower case.");
        Assert.IsTrue(Directory.EnumerateFiles(Path.Combine(root.GlobalRoot, "sessions"), session.SessionId + ".jsonl", SearchOption.AllDirectories).Any());
        await Assert.ThrowsExactlyAsync<SessionIdConflictException>(() => host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject,
            HeadlessTestRoot.Options(provider, root.ProjectRoot), "Again", null, null, null, null, sessionId: id));
        await Assert.ThrowsExactlyAsync<SessionIdConflictException>(() => host.RuntimeService.CreateGlobalSessionAsync(
            HeadlessTestRoot.Options(provider, root.GlobalRoot), "Again", null, null, null, sessionId: id));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject,
            HeadlessTestRoot.Options(provider, root.ProjectRoot), "Invalid", null, null, null, null, sessionId: "not-a-session-id"));
        Assert.IsFalse(SessionRuntimeService.TryNormalizeSessionId("{" + Guid.NewGuid() + "}", out _));
        Assert.IsFalse(SessionRuntimeService.TryNormalizeSessionId(Guid.Empty.ToString(), out _));
    }

    [TestMethod]
    public async Task ExplicitSessionId_OfAJournalAnotherProcessWrote_IsRefused()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var first = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        var created = await first.RuntimeService.CreateProjectSessionAsync(first.CurrentProject, HeadlessTestRoot.Options(provider, root.ProjectRoot), "First");
        await first.DisposeAsync();

        // A fresh private database knows nothing of it: the journal decides.
        var second = await root.CreateHostAsync(provider, readOnlyGlobalState: true);
        await Assert.ThrowsExactlyAsync<SessionIdConflictException>(() => second.RuntimeService.CreateProjectSessionAsync(second.CurrentProject,
            HeadlessTestRoot.Options(provider, root.ProjectRoot), "Again", null, null, null, null, sessionId: created.SessionId));
    }

    [TestMethod]
    public async Task ScratchpadRoot_IsTheFolderTheSessionContextNames()
    {
        await using var root = new HeadlessTestRoot();
        var scratchpad = Path.Combine(root.Root, "cli-scratchpad");
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true, scratchpadRoot: scratchpad);

        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, HeadlessTestRoot.Options(provider, root.ProjectRoot), "Scratchpad");
        await host.RuntimeService.SendAsync(session, HeadlessTestRoot.Options(provider, root.ProjectRoot), new AgentSendOptions { Input = AgentInput.Text("hello") });

        Assert.IsTrue(provider.Requests.TryPeek(out var request));
        var instructions = request.SystemMessage + "\n" + request.DeveloperInstructions + "\n" + request.SessionInstructions;
        StringAssert.Contains(request.SessionInstructions, Path.Combine(scratchpad, "<yyyy-mm-dd>-<short-name>-"));
        Assert.IsFalse(instructions.Contains(Path.Combine(root.GlobalRoot, "scratchpad"), StringComparison.OrdinalIgnoreCase));
    }

    // A host that names no scratchpad (CodeAlta Desktop, the terminal UI, a node) has the one of its state root, for the
    // instructions and for the runtime alike: the runtime that had none gave a sandboxed session no scratchpad of its own
    // and kept no source of its scripts, while the instructions named the folder (#492).
    [TestMethod]
    public async Task ScratchpadRoot_Unset_IsTheFolderOfTheStateRoot_ForTheInstructionsAndTheRuntime()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, separateStateRoot: true);
        var scratchpad = Path.Combine(root.StateRoot, "scratchpad");

        Assert.AreEqual(scratchpad, host.RuntimeService.ScratchpadRoot);
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, HeadlessTestRoot.Options(provider, root.ProjectRoot), "Scratchpad");
        await host.RuntimeService.SendAsync(session, HeadlessTestRoot.Options(provider, root.ProjectRoot), new AgentSendOptions { Input = AgentInput.Text("hello") });
        Assert.IsTrue(provider.Requests.TryPeek(out var request));
        StringAssert.Contains(request.SessionInstructions, Path.Combine(scratchpad, "<yyyy-mm-dd>-<short-name>-"));

        // The folders of a session there: the one its sandbox would write, and the sources of the runs of its scripts.
        Assert.AreEqual(Path.Combine(scratchpad, "sandbox", session.SessionId), host.RuntimeService.SandboxScratchpadOf(session.SessionId));
        Assert.AreEqual(Path.Combine(scratchpad, "codemode", session.SessionId), await host.RuntimeService.GetScriptSourcesAsync(session.SessionId));
        Assert.AreEqual(Path.Combine(scratchpad, "codemode"), host.RuntimeService.ScriptSourcesRoot);
    }

    // A sandboxed session writes a scratchpad folder of its own and reaches no other folder of the scratchpad: its
    // instructions name its scratchpad file there, and not in the folder of every session, which its tools refuse (#497).
    // A session whose sandbox is turned on after it was attached keeps its instructions: the note of its next run says
    // where its scratchpad file is.
    [TestMethod]
    public async Task ScratchpadFile_OfASandboxedSession_IsInTheFolderItsSandboxWrites()
    {
        await using var root = new HeadlessTestRoot();
        var provider = new ScriptedTurnProvider();
        var host = await root.CreateHostAsync(provider, separateStateRoot: true, sandboxBackend: new AvailableSandbox());
        var options = HeadlessTestRoot.Options(provider, root.ProjectRoot);
        var shared = Path.Combine(root.StateRoot, "scratchpad", "<yyyy-mm-dd>-<short-name>-");
        static string Text(AgentTurnRequest request)
            => string.Join("\n", request.Conversation.SelectMany(static message => message.Parts.OfType<AgentMessagePart.Text>()).Select(static part => part.Value));

        // Attached before any sandbox: its file is in the scratchpad of every session.
        var later = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Sandboxed later");
        await host.RuntimeService.SendAsync(later, options, new AgentSendOptions { Input = AgentInput.Text("hello") });
        var before = provider.Requests.Last();
        StringAssert.Contains(before.SessionInstructions, $"- Scratchpad file: `{shared}");
        Assert.DoesNotContain("the scratchpad folder", Text(before));

        // The settings now sandbox every session.
        File.WriteAllText(Path.Combine(root.GlobalRoot, "config.toml"), "[sandbox]\nall_sessions = \"strict\"\n");
        await host.RuntimeService.SendAsync(later, options, new AgentSendOptions { Input = AgentInput.Text("again") });
        var after = provider.Requests.Last();
        Assert.AreEqual(before.SessionInstructions, after.SessionInstructions, "The instructions of an attached session stay as they are.");
        StringAssert.Contains(Text(after), $"the scratchpad folder `{host.RuntimeService.SandboxScratchpadOf(later.SessionId)}` (the scratchpad file of this session is in this folder");

        var sandboxed = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, options, "Sandboxed");
        await host.RuntimeService.SendAsync(sandboxed, options, new AgentSendOptions { Input = AgentInput.Text("hello") });
        var first = provider.Requests.Last();
        var own = host.RuntimeService.SandboxScratchpadOf(sandboxed.SessionId);
        StringAssert.Contains(first.SessionInstructions, $"- Scratchpad file: `{Path.Combine(own, "<yyyy-mm-dd>-<short-name>-")}");
        Assert.DoesNotContain(shared, first.SessionInstructions!);
        StringAssert.Contains(Text(first), $"the scratchpad folder `{own}` (the scratchpad file of this session is in this folder");
    }

    // Every host keeps its sandboxes away from the MCP servers of the CodeAlta Desktop instances of the user, as they
    // record their ports: a host that had to ask for them (the terminal UI, a node) did not (#492).
    [TestMethod]
    public async Task ReservedPorts_AreTheRecordedMcpPorts_AndThoseOfTheHost_ReadAsTheyAreNow()
    {
        await using var root = new HeadlessTestRoot();
        var own = new List<int> { 41001 };
        var host = await root.CreateHostAsync(new ScriptedTurnProvider(), reservedPorts: () => own);

        CollectionAssert.AreEquivalent(new[] { 2582, 2583, 41001 }, host.RuntimeService.CurrentReservedPorts().ToArray());

        // A Desktop instance that starts later, on a free port: read at the next start of a sandbox.
        root.McpPorts.Publish(41002);
        own.Add(41003);
        CollectionAssert.AreEquivalent(new[] { 2582, 2583, 41001, 41002, 41003 }, host.RuntimeService.CurrentReservedPorts().ToArray());
        root.McpPorts.Withdraw();

        // A host with no listener of its own keeps away from the recorded ones too.
        await using var other = new HeadlessTestRoot();
        var bare = await other.CreateHostAsync(new ScriptedTurnProvider());
        CollectionAssert.AreEquivalent(new[] { 2582, 2583 }, bare.RuntimeService.CurrentReservedPorts().ToArray());
        other.McpPorts.Publish(41004);
        CollectionAssert.AreEquivalent(new[] { 2582, 2583, 41004 }, bare.RuntimeService.CurrentReservedPorts().ToArray());
        other.McpPorts.Withdraw();
    }

    [TestMethod]
    public async Task Config_OfTheHost_IsWhatItsStoresRead_WithItsOverlays_AndNoWrite()
    {
        await using var root = new HeadlessTestRoot();
        File.WriteAllText(Path.Combine(root.GlobalRoot, "config.toml"), "[tools]\ndisabled = [\"grep\"]\n");
        var provider = new ScriptedTurnProvider();
        var config = new CodeAltaConfigOptions
        {
            Overlays = [CodeAltaConfigOverlay.FromAssignment("tools.disabled=[\"list_dir\"]")],
            ReadOnly = true,
        };
        var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true, config: config);

        Assert.AreSame(config, host.CatalogOptions.Config);
        CollectionAssert.AreEquivalent(new[] { "list_dir" }, host.RuntimeService.ConfigStore.LoadGlobalDisabledTools().ToArray(), "The overlay wins over the file.");
        var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, HeadlessTestRoot.Options(provider, root.ProjectRoot), "Overlay");
        await host.RuntimeService.SendAsync(session, HeadlessTestRoot.Options(provider, root.ProjectRoot), new AgentSendOptions { Input = AgentInput.Text("hello") });
        Assert.IsTrue(provider.Requests.TryPeek(out var request));
        CollectionAssert.DoesNotContain(request.Tools.Select(static tool => tool.Spec.Name).ToArray(), "list_dir");
        Assert.AreEqual("[tools]\ndisabled = [\"grep\"]\n", File.ReadAllText(Path.Combine(root.GlobalRoot, "config.toml")));
    }

    [TestMethod]
    public async Task ListsSkills_Off_ListsNoSkillInThePrompt()
    {
        await using var root = new HeadlessTestRoot();
        var skill = Path.Combine(root.GlobalRoot, "skills", "zebra-skill");
        Directory.CreateDirectory(skill);
        File.WriteAllText(Path.Combine(skill, "SKILL.md"), "---\nname: zebra-skill\ndescription: Paints zebras in stripes.\n---\n\nPaint.\n");

        foreach (var listsSkills in new[] { true, false })
        {
            var provider = new ScriptedTurnProvider();
            var host = await root.CreateHostAsync(provider, readOnlyGlobalState: true, listsSkills: listsSkills);
            var session = await host.RuntimeService.CreateProjectSessionAsync(host.CurrentProject, HeadlessTestRoot.Options(provider, root.ProjectRoot), "Skills");
            await host.RuntimeService.SendAsync(session, HeadlessTestRoot.Options(provider, root.ProjectRoot), new AgentSendOptions { Input = AgentInput.Text("hello") });

            Assert.IsTrue(provider.Requests.TryPeek(out var request));
            var instructions = request.SystemMessage + "\n" + request.DeveloperInstructions;
            Assert.AreEqual(listsSkills, instructions.Contains("zebra-skill", StringComparison.Ordinal), $"Lists skills: {listsSkills}.");
        }
    }

    [TestMethod]
    public async Task PrivateDatabase_LivesInAFolderOfItsOwn_DeletedWithIt()
    {
        var databases = Path.Combine(Path.GetTempPath(), "CodeAlta-private-db-" + Guid.NewGuid().ToString("N"));
        try
        {
            var database = PrivateApplicationDatabase.Create(databases);
            StringAssert.StartsWith(Path.GetFileName(database.Directory), Environment.ProcessId + "-");
            await database.Database.WriteAsync("test", static (_, _) => ValueTask.CompletedTask, CancellationToken.None);
            Assert.IsTrue(File.Exists(database.Database.DatabasePath));
            Assert.AreEqual(0, PrivateApplicationDatabase.SweepLeftovers(databases), "The folder of this process is never swept.");

            await database.DisposeAsync();

            Assert.IsFalse(Directory.Exists(database.Directory));
        }
        finally
        {
            if (Directory.Exists(databases)) Directory.Delete(databases, recursive: true);
        }
    }

    [TestMethod]
    public void PrivateDatabase_SweepDeletesTheFoldersOfProcessesThatAreGone()
    {
        var databases = Path.Combine(Path.GetTempPath(), "CodeAlta-private-db-" + Guid.NewGuid().ToString("N"));
        try
        {
            // A folder whose owner file nobody holds, and a folder that is not one of a private database.
            var leftover = Path.Combine(databases, $"{int.MaxValue}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(leftover);
            File.WriteAllText(Path.Combine(leftover, "owner.lock"), string.Empty);
            File.WriteAllText(Path.Combine(leftover, "alta.sqlite3"), string.Empty);
            var other = Path.Combine(databases, "kept");
            Directory.CreateDirectory(other);

            Assert.AreEqual(1, PrivateApplicationDatabase.SweepLeftovers(databases));

            Assert.IsFalse(Directory.Exists(leftover));
            Assert.IsTrue(Directory.Exists(other));
        }
        finally
        {
            if (Directory.Exists(databases)) Directory.Delete(databases, recursive: true);
        }
    }
}
