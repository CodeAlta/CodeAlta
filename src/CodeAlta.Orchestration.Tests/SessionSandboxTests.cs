using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Orchestration.Runtime.Sandbox;
using CodeAlta.Sandbox;

namespace CodeAlta.Orchestration.Tests;

[TestClass]
public sealed class SessionSandboxTests
{
    private static readonly DateTimeOffset CreatedAt = new(2026, 10, 25, 9, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public async Task OtherTools_SandboxCannotWriteInsideARelocatedTool()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        await f.CreateSessionAsync("s");
        var moved = Directory.CreateDirectory(Path.Combine(f.Project.ProjectPath, "accounts")).FullName;
        f.WriteConfig($"[sandbox]\nall_sessions = \"workspace\"\n[other_tools.copilot]\nfolder = '{moved}'\nskills = false\n");
        var tools = f.RoutedTools("s");
        var result = await tools.CallAsync("write_file", new { path = "accounts/private.txt", content = "blocked" });
        Assert.IsFalse(result.Success);
        Assert.IsFalse(File.Exists(Path.Combine(moved, "private.txt")));
        CollectionAssert.Contains(backend.Starts.Single().Denied.ToList(), moved);
        Assert.IsTrue((await tools.CallAsync("write_file", new { path = "outside.txt", content = "ok" })).Success);
    }

    [TestMethod]
    public async Task OtherTools_SandboxReadsOnlyEnabledSkillFolders()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        await f.CreateSessionAsync("s");
        var home = Path.GetDirectoryName(f.Options.GlobalRoot)!;
        var shared = Directory.CreateDirectory(Path.Combine(home, ".agents", "skills")).FullName;
        var claude = Directory.CreateDirectory(Path.Combine(home, ".claude", "skills")).FullName;
        var copilot = Directory.CreateDirectory(Path.Combine(home, ".copilot", "skills")).FullName;
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n[other_tools.claude]\nskills = false\n[other_tools.shared]\nskills = false\n");
        File.WriteAllText(Path.Combine(f.Project.ProjectPath, "a.txt"), "a");
        Assert.IsTrue((await f.RoutedTools("s").CallAsync("read_file", new { path = "a.txt" })).Success);
        var reads = backend.Starts.Single().ReadOnly;
        Assert.IsTrue(reads.Contains(copilot));
        Assert.IsFalse(reads.Contains(claude));
        Assert.IsFalse(reads.Contains(shared));
    }

    [TestMethod]
    public async Task TheSandboxOfASession_IsDecidedByTheMostSpecificScope_AndItsOwnChoiceIsSaved()
    {
        await using var f = await Fixture.CreateAsync();
        await f.CreateSessionAsync("s");
        Assert.IsFalse((await f.Runtime.GetSessionSandboxAsync("s")).IsSandboxed, "nothing sandboxes a session by default");
        Assert.IsNull(await f.Runtime.TryGetSessionSandboxAsync("absent"));
        Assert.IsEmpty((await f.Runtime.GetSandboxMcpServersAsync("absent", default))!);
        Assert.IsNull(await f.Runtime.GetSandboxMcpServersAsync("s", default));

        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");
        var all = await f.Runtime.GetSessionSandboxAsync("s");
        Assert.AreEqual(new SandboxChoice("workspace", SandboxScope.AllSessions), all.Choice);
        Assert.AreEqual(SandboxNetwork.Hosts, all.Profile!.Network);

        f.Project.Sandbox = SandboxProfiles.Off;
        await f.Projects.SaveAsync(f.Project);
        Assert.AreEqual(new SandboxChoice(null, SandboxScope.Project), (await f.Runtime.GetSessionSandboxAsync("s")).Choice, "the project turns it off");

        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n\n[providers.codex]\ntype = \"codex\"\nsandbox = \"strict\"\n");
        var provider = await f.Runtime.GetSessionSandboxAsync("s");
        Assert.AreEqual(new SandboxChoice("strict", SandboxScope.Provider), provider.Choice, "distrust of a provider follows it into every project");
        Assert.AreEqual(SandboxNetwork.Off, provider.Profile!.Network);

        var session = (await f.Runtime.ResolveOwnedSessionAsync("s", CancellationToken.None))!;
        await f.Runtime.SetOwnedSandboxAsync(session, SandboxProfiles.Off);
        Assert.AreEqual(new SandboxChoice(null, SandboxScope.Session), (await f.Runtime.GetSessionSandboxAsync("s")).Choice, "the user's choice for the session wins");
        Assert.AreEqual(SandboxProfiles.Off, f.LastStateRecord("s").GetProperty("sandbox").GetString(), "the choice is saved with the session");

        await using var restarted = f.CreateRuntime();
        Assert.AreEqual(new SandboxChoice(null, SandboxScope.Session), (await restarted.GetSessionSandboxAsync("s")).Choice, "and read again after a restart");
    }

    [TestMethod]
    public async Task AHostWithADefaultProfile_SandboxesTheSessionsNoScopeSandboxes_WhereTheSandboxCanRun()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend, defaultSandbox: SandboxProfiles.Node);
        await f.CreateSessionAsync("s");

        var sandbox = await f.Runtime.GetSessionSandboxAsync("s");
        Assert.AreEqual(new SandboxChoice(SandboxProfiles.Node, SandboxScope.AllSessions), sandbox.Choice, "the profile of the host is the one of every session");
        CollectionAssert.IsSubsetOf(new[] { "nuget.org", "github.com", "*.github.com" }, sandbox.Profile!.Hosts.ToArray(), "the registries of workspace, and the git hosts");

        f.WriteConfig("[sandbox]\nall_sessions = \"off\"\n");
        Assert.AreEqual(new SandboxChoice(null, SandboxScope.AllSessions), (await f.Runtime.GetSessionSandboxAsync("s")).Choice, "the owner turns it off");
        f.WriteConfig("[sandbox.profiles.node]\nextends = \"node\"\nhosts = [\"git.example.com\"]\n");
        CollectionAssert.IsSubsetOf(new[] { "github.com", "git.example.com" }, (await f.Runtime.GetSessionSandboxAsync("s")).Profile!.Hosts.ToArray(),
            "the owner adds the hosts of the machine");

        f.WriteConfig("");
        backend.Available = false;
        Assert.IsFalse((await f.Runtime.GetSessionSandboxAsync("s")).IsSandboxed, "where the sandbox cannot run, a session is not left unable to run a command");
    }

    [TestMethod]
    public async Task ThePolicyOfTheOrganization_SandboxesEverySession_AndKeepsItsCommandsInside()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        await f.CreateSessionAsync("s");
        var session = (await f.Runtime.ResolveOwnedSessionAsync("s", CancellationToken.None))!;
        await f.Runtime.SetOwnedSandboxAsync(session, SandboxProfiles.Off);
        Assert.IsFalse((await f.Runtime.GetSessionSandboxAsync("s")).IsSandboxed);

        f.Runtime.ManagedPolicies.Set("copilot:test", new ManagedPolicy { SandboxRequired = true, RunOutsideSandboxDisallowed = true });
        var required = await f.Runtime.GetSessionSandboxAsync("s");
        Assert.AreEqual(new SandboxChoice(SandboxProfiles.Workspace, SandboxScope.Organization), required.Choice, "even the session that turned it off");
        Assert.AreEqual(SandboxOutside.Never, required.Profile!.Outside, "and no command leaves it");

        f.WriteConfig("[sandbox]\nall_sessions = \"strict\"\n");
        await f.Runtime.SetOwnedSandboxAsync(session, null);
        var own = await f.Runtime.GetSessionSandboxAsync("s");
        Assert.AreEqual(new SandboxChoice(SandboxProfiles.Strict, SandboxScope.AllSessions), own.Choice, "a profile the user chose stays");
        Assert.AreEqual(SandboxOutside.Never, own.Profile!.Outside);

        // Where the sandbox cannot run, a session runs without it, unless the policy keeps it from running any command.
        f.WriteConfig("");
        backend.Available = false;
        Assert.IsFalse((await f.Runtime.GetSessionSandboxAsync("s")).IsSandboxed);
        f.Runtime.ManagedPolicies.Set("copilot:test", new ManagedPolicy { SandboxRequired = true, SandboxUnavailableBlocks = true });
        Assert.AreEqual(SandboxScope.Organization, (await f.Runtime.GetSessionSandboxAsync("s")).Choice.Source);

        f.Runtime.ManagedPolicies.Remove("copilot:test");
        Assert.IsFalse((await f.Runtime.GetSessionSandboxAsync("s")).IsSandboxed, "lifted, the policy leaves the settings of the user");
    }

    [TestMethod]
    public async Task AConfigurationThatCannotBeRead_KeepsTheSandboxesReadLast()
    {
        await using var f = await Fixture.CreateAsync();
        await f.CreateSessionAsync("s");
        f.WriteConfig("[sandbox]\nall_sessions = \"strict\"\n\n[providers.codex]\ntype = \"codex\"\nsandbox = \"workspace\"\n");
        Assert.AreEqual(new SandboxChoice("workspace", SandboxScope.Provider), (await f.Runtime.GetSessionSandboxAsync("s")).Choice);

        // Broken for a moment, or by a session: the sandbox of the session does not turn off.
        f.WriteConfig("[sandbox\nall_sessions = ");
        Assert.AreEqual(new SandboxChoice("workspace", SandboxScope.Provider), (await f.Runtime.GetSessionSandboxAsync("s")).Choice);
        f.WriteConfig("[sandbox]\nall_sessions = \"strict\"\n");
        Assert.AreEqual(new SandboxChoice("strict", SandboxScope.AllSessions), (await f.Runtime.GetSessionSandboxAsync("s")).Choice, "a configuration read again applies");
    }

    [TestMethod]
    public async Task AProfileThatCannotBeUsed_KeepsTheSessionSandboxed_WithAProblem()
    {
        await using var f = await Fixture.CreateAsync();
        await f.CreateSessionAsync("s");
        f.WriteConfig("[sandbox]\nall_sessions = \"missing\"\n");

        var sandbox = await f.Runtime.GetSessionSandboxAsync("s");

        Assert.IsTrue(sandbox.IsSandboxed, "a sandbox that cannot run never becomes no sandbox");
        Assert.IsNull(sandbox.Profile);
        Assert.Contains("'missing'", sandbox.Problem!);
    }

    [TestMethod]
    public async Task ASessionCreatedByASandboxedSession_GetsItsProfile_WhateverItAsks()
    {
        await using var f = await Fixture.CreateAsync();
        await f.CreateSessionAsync("creator");
        await f.CreateSessionAsync("plain");
        var creator = (await f.Runtime.ResolveOwnedSessionAsync("creator", CancellationToken.None))!;
        await f.Runtime.SetOwnedSandboxAsync(creator, "strict");

        Assert.AreEqual("strict", await f.Runtime.GetCreatedSessionSandboxAsync("creator"));
        Assert.IsNull(await f.Runtime.GetCreatedSessionSandboxAsync("plain"));
        Assert.IsNull(await f.Runtime.GetCreatedSessionSandboxAsync(null), "the user, with no session, decides");
    }

    [TestMethod]
    public async Task TheProfilesOfTheUser_AreMapped_AndAValueNoVersionKnowsIsTheSafestOne()
    {
        await using var f = await Fixture.CreateAsync();
        f.WriteConfig("[sandbox.profiles.mine]\nextends = \"workspace\"\nnetwork = \"everything\"\noutside = \"sometimes\"\nhosts = [\"pkgs.dev.azure.com\"]\n");

        var profile = SandboxProfiles.Resolve("mine", f.Runtime.ReadSandboxSettings().Profiles);

        Assert.AreEqual(SandboxNetwork.Off, profile.Network);
        Assert.AreEqual(SandboxOutside.Never, profile.Outside);
        CollectionAssert.Contains(profile.Hosts.ToList(), "pkgs.dev.azure.com");
    }

    [TestMethod]
    public async Task ARepositoryTable_IsReportedAndIgnored()
    {
        await using var f = await Fixture.CreateAsync();
        await f.CreateSessionAsync("s");
        Directory.CreateDirectory(Path.Combine(f.Project.ProjectPath, ".alta"));
        File.WriteAllText(Path.Combine(f.Project.ProjectPath, ".alta", "config.toml"), "[sandbox]\nall_sessions = \"off\"\n");
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");

        var sandbox = await f.Runtime.GetSessionSandboxAsync("s");

        Assert.IsTrue(sandbox.ProjectSetsSandbox);
        Assert.AreEqual("workspace", sandbox.Choice.Profile);
    }

    [TestMethod]
    public async Task TheToolsOfASandboxedSession_RunInItsWorker_WhichFollowsTheProfileOfTheMoment()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        await f.CreateSessionAsync("s");
        var tools = f.RoutedTools("s");

        var plain = await tools.CallAsync("write_file", new { path = "plain.txt", content = "here" });
        Assert.IsTrue(plain.Success, plain.Error);
        Assert.AreEqual(0, backend.Starts.Count, "a session that is not sandboxed runs its tools here");

        f.WriteConfig("[sandbox]\nall_sessions = \"strict\"\n");
        var written = await tools.CallAsync("write_file", new { path = "boxed.txt", content = "in the box" });
        Assert.IsTrue(written.Success, written.Error);
        Assert.AreEqual("in the box", File.ReadAllText(Path.Combine(f.Project.ProjectPath, "boxed.txt")));
        var read = await tools.CallAsync("read_file", new { path = "boxed.txt" });
        Assert.IsTrue(read.Success, read.Error);
        Assert.AreEqual(1, backend.Starts.Count, "one worker per session, kept between calls");
        var policy = backend.Starts[0];
        Assert.AreEqual("strict", policy.ProfileName);
        Assert.AreEqual(Path.GetFullPath(f.Project.ProjectPath), policy.WorkingDirectory);

        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");
        Assert.IsTrue((await tools.CallAsync("read_file", new { path = "boxed.txt" })).Success);
        Assert.AreEqual(2, backend.Starts.Count, "another profile is another container");
        Assert.AreEqual("workspace", backend.Starts[1].ProfileName);

        await f.Runtime.SandboxWorkers.StopIfUnusedAsync("s");
        Assert.IsTrue((await tools.CallAsync("read_file", new { path = "boxed.txt" })).Success);
        Assert.AreEqual(3, backend.Starts.Count, "a session that went away left no worker: the next call starts one");

        f.WriteConfig("[sandbox]\nall_sessions = \"missing\"\n");
        var refused = await tools.CallAsync("read_file", new { path = "boxed.txt" });
        Assert.IsFalse(refused.Success, "a profile that cannot be used runs nothing, here or there");
        Assert.Contains("'missing'", refused.Error!);
    }

    [TestMethod]
    public async Task TheVariablesAProfileSets_ReachItsWorkerWithTheValuesOfTheirSecrets_AndNothingRunsWithoutOne()
    {
        var backend = new InProcessBackend();
        var scopes = new List<CodeAlta.Catalog.Secrets.SecretScope>();
        var secrets = new Dictionary<string, string> { ["NPM_TOKEN"] = "npm-value" };
        await using var f = await Fixture.CreateAsync(backend, variables: (scope, _) =>
        {
            lock (scopes) scopes.Add(scope);
            return new(static _ => null, [new Secrets(secrets)]);
        });
        await f.CreateSessionAsync("s");
        var tools = f.RoutedTools("s");
        f.WriteConfig("""
            [sandbox]
            all_sessions = "tools"

            [sandbox.profiles.tools]
            extends = "strict"
            env = ["TOOL_MODE=ci", "NPM_TOKEN=${secret:NPM_TOKEN}"]

            [sandbox.profiles.deploy]
            extends = "tools"
            env = ["DEPLOY_KEY=${secret:DEPLOY_KEY}"]
            """);

        Assert.IsTrue((await tools.CallAsync("write_file", new { path = "a.txt", content = "a" })).Success);
        Assert.IsTrue((await tools.CallAsync("read_file", new { path = "a.txt" })).Success);
        Assert.HasCount(1, backend.Starts, "the same values are the same worker");
        Assert.AreEqual("ci", backend.Starts[0].Environment["TOOL_MODE"]);
        Assert.AreEqual("npm-value", backend.Starts[0].Environment["NPM_TOKEN"]);
        Assert.HasCount(1, scopes, "the secrets are read once for the calls of a session, not at each of them");
        Assert.AreEqual(("s", null, null, null), (scopes[0].RunId, scopes[0].SpaceId, scopes[0].ProjectId, scopes[0].Environment),
            "the values of the machine, the same for every session of the profile, which share its home folder");

        // A secret that is not set: nothing runs in the sandbox, which never starts a program without a variable its profile sets.
        f.WriteConfig(File.ReadAllText(Path.Combine(f.Options.GlobalRoot, "config.toml")).Replace("all_sessions = \"tools\"", "all_sessions = \"deploy\""));
        var refused = await tools.CallAsync("read_file", new { path = "a.txt" });
        Assert.IsFalse(refused.Success);
        Assert.Contains("sets the variable DEPLOY_KEY, which has no value: The secret DEPLOY_KEY is not set on this machine.", refused.Error!);
        Assert.HasCount(1, backend.Starts);
        var steps = new List<SandboxCheckStep>();
        await foreach (var step in f.Runtime.CheckSandboxAsync("deploy").WithCancellation(CancellationToken.None)) steps.Add(step);
        Assert.AreEqual(("start", false), (steps[^1].Id, steps[^1].Passed), "the check of the profile says it too");
        Assert.Contains("DEPLOY_KEY", steps[^1].Detail);

        // Set, it is read at the next call: what failed is not kept.
        secrets["DEPLOY_KEY"] = "deploy-value";
        Assert.IsTrue((await tools.CallAsync("read_file", new { path = "a.txt" })).Success);
        Assert.AreEqual("deploy-value", backend.Starts[^1].Environment["DEPLOY_KEY"]);
        Assert.AreEqual("npm-value", backend.Starts[^1].Environment["NPM_TOKEN"], "with the variables of the profile it extends");
    }

    [TestMethod]
    public async Task ASandboxThatStartsAfterTheVariablesOfTheApplicationChanged_KeepsOutTheSecretTheyHadBefore()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend, registry =>
            registry.RegisterOrReplace(new ModelProviderDescriptor(new ModelProviderId("sdk"), "Copilot SDK", "copilot-sdk"), () => throw new InvalidOperationException("Not started.")));
        await f.CreateSessionAsync("s");
        f.WriteConfig("[sandbox]\nall_sessions = \"strict\"\n");
        var name = $"ALTA_TEST_{Guid.NewGuid():N}_KEY";
        Environment.SetEnvironmentVariable(name, "key-before");
        try
        {
            // The session attached while the application had the first key, which its project gives it under another name.
            var environment = new AgentProcessEnvironment([new("LEAK", "key-before"), new("TOOL_MODE", "ci")]);
            var tools = f.RoutedTools("s", f.Runtime.CreateSandboxToolRouter("s", "codex", [f.Project.ProjectPath]),
                (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)), environment: environment);
            var native = f.Runtime.CreateSandboxToolRouter("s", "sdk", [f.Project.ProjectPath], f.Project.ProjectPath, environment);
            f.Runtime.ChangeProcessEnvironment(() =>
            {
                Environment.SetEnvironmentVariable(name, "key-after");
                return true;
            });

            var written = await tools.CallAsync("write_file", new { path = "a.txt", content = "a" });
            Assert.IsTrue(written.Success, written.Error);
            Assert.IsNull(await native.RefuseRunAsync(true, CancellationToken.None));
            var specification = ((CodeAlta.Agent.Runtime.IAgentSandboxProcessHost)native.ProcessHost!).SandboxSpecification!;
            foreach (var given in new[] { backend.Starts[0].Environment, specification.Environment! })
            {
                Assert.AreEqual("ci", given["TOOL_MODE"]);
                Assert.IsFalse(given.ContainsKey("LEAK"));
            }

            // Even after revision 0's host was already cached, a newly added or rotated secret from a later revision is also withheld.
            var addedName = $"ALTA_TEST_{Guid.NewGuid():N}_TOKEN";
            try
            {
                f.Runtime.ChangeProcessEnvironment(() =>
                {
                    Environment.SetEnvironmentVariable(name, "key-rotated");
                    Environment.SetEnvironmentVariable(addedName, "token-added");
                    return true;
                });

                var staleRevisionWithLaterSecrets = new AgentProcessEnvironment([
                    new("LEAK_BEFORE", "key-before"),
                    new("LEAK_ROTATED", "key-rotated"),
                    new("LEAK_ADDED", "token-added"),
                    new("TOOL_MODE", "ci"),
                ]) { Revision = 0 };
                var nativeAfter = f.Runtime.CreateSandboxToolRouter("s", "sdk", [f.Project.ProjectPath], f.Project.ProjectPath, staleRevisionWithLaterSecrets);
                Assert.IsNull(await nativeAfter.RefuseRunAsync(true, CancellationToken.None));
                var afterEnv = ((CodeAlta.Agent.Runtime.IAgentSandboxProcessHost)nativeAfter.ProcessHost!).SandboxSpecification!.Environment!;
                Assert.AreEqual("ci", afterEnv["TOOL_MODE"]);
                Assert.IsFalse(afterEnv.ContainsKey("LEAK_BEFORE"));
                Assert.IsFalse(afterEnv.ContainsKey("LEAK_ROTATED"));
                Assert.IsFalse(afterEnv.ContainsKey("LEAK_ADDED"));
            }
            finally
            {
                Environment.SetEnvironmentVariable(addedName, null);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [TestMethod]
    public async Task ConcurrentAttachAndEnvironmentReload_WithholdsPostReloadSecretAndReattachesWhenIdle()
    {
        var backend = new InProcessBackend();
        var providerId = new ModelProviderId("attach-race-sdk");
        var resumeCount = 0;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeAttach = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secretEnvName = $"ALTA_TEST_{Guid.NewGuid():N}_API_KEY";
        Environment.SetEnvironmentVariable(secretEnvName, "initial-secret-1");
        try
        {
            var temp = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-sandbox-race-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                var registry = new ModelProviderRegistry();
                registry.RegisterOrReplace(new ModelProviderDescriptor(providerId, "Copilot SDK", "copilot-sdk"),
                    () => new StubRuntime(providerId, () => Interlocked.Increment(ref resumeCount)));
                await using var hub = new AgentHub(registry, temp);
                var options = new CatalogOptions { GlobalRoot = Path.Combine(temp, "alta") };
                var sessionViewCatalog = new SessionViewCatalog(options);
                var projects = new ProjectCatalog(options);
                var projectPath = Directory.CreateDirectory(Path.Combine(temp, "project")).FullName;
                Directory.CreateDirectory(Path.Combine(projectPath, ".alta"));
                File.WriteAllText(Path.Combine(projectPath, ".alta", "config.toml"),
                    $$"""
                    [env]
                    LEAK = "${env:{{secretEnvName}}}"
                    SAFE_MODE = "ok"
                    """);
                var project = await projects.UpsertFromPathAsync(projectPath);
                Directory.CreateDirectory(options.GlobalRoot);
                File.WriteAllText(Path.Combine(options.GlobalRoot, "config.toml"), "[sandbox]\nall_sessions = \"strict\"\n");
                var confirmations = new GatedConfirmations(waiting, resumeAttach);
                var identities = new SessionIdentityResolver(
                    new SpaceCatalog(projects),
                    _ => new CodeAlta.Catalog.Secrets.SecretReferenceResolver(Environment.GetEnvironmentVariable, []),
                    new CodeAltaConfigStore(options),
                    new SessionSecretEnvironments())
                {
                    Confirmations = confirmations,
                };
                await using var runtime = new SessionRuntimeService(hub, new AgentSessionCatalog(sessionViewCatalog.JournalStore.CreateSessionStore()), projects,
                    sessionViewCatalog, new AgentInstructionTemplateProvider(null, options, null, null, new SessionDiscoveryScope(temp, temp)), options)
                {
                    SandboxBackend = backend,
                    SandboxDataRoot = Path.Combine(temp, "sandbox"),
                    ScratchpadRoot = Path.Combine(temp, "scratchpad"),
                    Identities = identities,
                };
                var session = new SessionViewDescriptor
                {
                    SessionId = "s-race",
                    Kind = SessionViewKind.ProjectSession,
                    ProjectRef = project.Id,
                    ProviderId = providerId.Value,
                    WorkingDirectory = projectPath,
                    Title = "Race",
                };
                await sessionViewCatalog.JournalStore.EnsureHeaderAsync(session);
                var execOptions = new SessionExecutionOptions
                {
                    ProviderId = providerId,
                    WorkingDirectory = projectPath,
                    OnPermissionRequest = (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
                };

                var attachTask = runtime.EnsureCoordinatorSessionAsync(session, execOptions);
                await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // Reload rotates the secret while the session is awaiting confirmation during attach.
                runtime.ChangeProcessEnvironment(() =>
                {
                    Environment.SetEnvironmentVariable(secretEnvName, "rotated-secret-2");
                    return true;
                });
                resumeAttach.TrySetResult();

                var handle = await attachTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.AreEqual(2, Volatile.Read(ref resumeCount), "The concurrent reload caused the attachment loop to reattach with the new revision.");
                var sessionEnv = await runtime.GetSessionProcessEnvironmentAsync("s-race");
                Assert.AreEqual("rotated-secret-2", sessionEnv.Get("LEAK"));
                Assert.AreEqual(1, sessionEnv.Revision);

                // Both the pre-reload revision (0) and the post-reload revision (1) withhold the rotated secret.
                foreach (var env in new[] { new AgentProcessEnvironment(sessionEnv.Variables) { Revision = 0 }, sessionEnv })
                {
                    var native = runtime.CreateSandboxToolRouter("s-race", providerId.Value, [projectPath], projectPath, env);
                    Assert.IsNull(await native.RefuseRunAsync(true, CancellationToken.None));
                    var specEnv = ((CodeAlta.Agent.Runtime.IAgentSandboxProcessHost)native.ProcessHost!).SandboxSpecification!.Environment!;
                    Assert.AreEqual("ok", specEnv["SAFE_MODE"]);
                    Assert.IsFalse(specEnv.ContainsKey("LEAK"));
                }

                // Already on the current revision: an idle ensure reuses it without reattaching a third time.
                Assert.AreEqual(handle, await runtime.EnsureCoordinatorSessionAsync(session, execOptions));
                Assert.AreEqual(2, Volatile.Read(ref resumeCount));
            }
            finally
            {
                try { Directory.Delete(temp, recursive: true); } catch { }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretEnvName, null);
        }
    }

    private sealed class GatedConfirmations(TaskCompletionSource waiting, TaskCompletionSource resume) : ISessionSecretConfirmations
    {
        private int _waited;

        public void Begin(CodeAlta.Catalog.Secrets.SecretScope scope, SessionSecretAttachment attachment) { }

        public async Task<bool> WaitAsync(CodeAlta.Catalog.Secrets.SecretScope scope, CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _waited, 1) != 0) return false;
            waiting.TrySetResult();
            await resume.Task.WaitAsync(cancellationToken);
            return true;
        }

        public SessionSecretOutcome End(CodeAlta.Catalog.Secrets.SecretScope scope)
            => new(new Dictionary<string, bool>(), []);
    }

    private sealed class StubRuntime(ModelProviderId providerId, Action onResume) : IModelProviderSessionRuntime
    {
        public ModelProviderDescriptor Descriptor { get; } = new(providerId, "Copilot SDK", "copilot-sdk");
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ModelProviderProbeResult> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ModelProviderProbeResult { ProviderId = providerId, Availability = ModelProviderAvailability.Ready });
        public IModelProviderTurnExecutor CreateTurnExecutor() => throw new NotSupportedException();
        public Task<IAgentSession> CreateSessionAsync(AgentSessionCreateOptions options, CancellationToken cancellationToken = default)
        {
            onResume();
            return Task.FromResult<IAgentSession>(new StubSession(providerId, options.SessionId ?? Guid.NewGuid().ToString("N")));
        }
        public Task<IAgentSession> ResumeSessionAsync(string sessionId, AgentSessionResumeOptions options, CancellationToken cancellationToken = default)
        {
            onResume();
            return Task.FromResult<IAgentSession>(new StubSession(providerId, sessionId));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private sealed class StubSession(ModelProviderId providerId, string sessionId) : IAgentSession
        {
            public ModelProviderId ProviderId => providerId;
            public string SessionId => sessionId;
            public string? WorkspacePath => null;
            public async IAsyncEnumerable<AgentEvent> StreamEventsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
            public IDisposable Subscribe(Action<AgentEvent> handler) => new Noop();
            public Task<AgentRunId> SendAsync(AgentSendOptions options, CancellationToken cancellationToken = default) => Task.FromResult(new AgentRunId("r"));
            public Task<AgentRunId> SteerAsync(AgentSteerOptions options, CancellationToken cancellationToken = default) => Task.FromResult(new AgentRunId("s"));
            public Task AbortAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task CompactAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task<IReadOnlyList<AgentEvent>> GetHistoryAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<AgentEvent>>([]);
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            private sealed class Noop : IDisposable { public void Dispose() { } }
        }
    }

    private sealed class Secrets(Dictionary<string, string> values) : CodeAlta.Catalog.Secrets.ISecretLookup
    {
        public string Scope => "machine";

        public bool TryGetSecret(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) => values.TryGetValue(name, out value);

        public bool TryGetVariable(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value)
        {
            value = null;
            return false;
        }

        public IReadOnlyCollection<string> GetSecretValues() => values.Values;
    }

    [TestMethod]
    public async Task ContainedBrowser_SavesAndReadsThroughTheSessionWorker()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        await f.CreateSessionAsync("s");
        f.WriteConfig("[sandbox]\nall_sessions = \"strict\"\n[sandbox.profiles.strict]\nbrowser = \"contained\"\n");
        var profile = (await f.Runtime.GetSessionSandboxAsync("s")).Profile!;
        var reach = f.Runtime.SandboxReachOf(new SessionSandboxStart("s", "codex", profile with { Hosts = ["ignored.test"] },
            new SandboxSessionFolders { WorkingDirectory = f.Project.ProjectPath }, [], false));
        Assert.AreEqual("contained", reach.Browser);
        Assert.IsEmpty(reach.Hosts!, "Network off must ignore inherited hosts.");
        Assert.IsNotNull(reach.Container);
        var root = f.Project.ProjectPath;
        var path = Path.Combine(root, "screenshot.png");
        byte[] bytes = [0, 128, 255];
        await reach.Container.Transfer(path, root, bytes, default);
        CollectionAssert.AreEqual(bytes, await reach.Container.Transfer(path, root, null, default));
        Assert.AreEqual(1, backend.Starts.Count);
        Assert.AreEqual(root, backend.Starts.Single().WorkingDirectory);
        f.WriteConfig("[sandbox]\nall_sessions = \"strict\"\n[sandbox.profiles.strict]\nbrowser = \"off\"\n");
        var disabled = await f.Runtime.GetSandboxReachAsync("s");
        Assert.AreEqual("off", disabled!.Browser);
        Assert.IsNull(disabled.Container);
        Assert.AreNotEqual(reach.Fingerprint, disabled.Fingerprint);
    }

    [TestMethod]
    public async Task NoSandbox_ReachesThePortTheMcpServerOfTheWindowListensOn_WhicheverItIs()
    {
        var backend = new InProcessBackend();
        // An instance on another profile listens on a free port when 2582 is taken, and on another one after a restart.
        var listening = 51234;
        await using var f = await Fixture.CreateAsync(backend, reservedPorts: () => [Volatile.Read(ref listening)]);
        await f.CreateSessionAsync("s");
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");
        var tools = f.RoutedTools("s");

        var reach = await f.Runtime.GetSandboxReachAsync("s");
        Assert.IsNotNull(reach);
        CollectionAssert.IsSubsetOf(new[] { 2582, 2583, 51234 }, reach.ReservedPorts.ToArray());
        Assert.IsTrue((await tools.CallAsync("write_file", new { path = "boxed.txt", content = "in the box" })).Success);
        CollectionAssert.IsSubsetOf(new[] { 2582, 2583, 51234 }, f.Runtime.SandboxWorkers.ReservedPorts.ToArray());

        await using var proxy = (reach with { LocalPorts = [51235] }).StartProxy();
        Assert.IsNotNull(await proxy.ResolveAllowedAsync("localhost", 51235, default));
        Volatile.Write(ref listening, 51235);
        var moved = await f.Runtime.GetSandboxReachAsync("s");
        Assert.IsTrue(moved!.ReservedPorts.Contains(51235));
        Assert.AreEqual(reach.Fingerprint, moved.Fingerprint, "the browser's live proxy takes new reservations without closing its own browser");
        Assert.IsNull(await proxy.ResolveAllowedAsync("localhost", 51235, default));
        Assert.IsTrue((await tools.CallAsync("read_file", new { path = "boxed.txt" })).Success);
        Assert.AreEqual(2, backend.Starts.Count, "the worker starts again with the port of the moment");
    }

    [TestMethod]
    public async Task TheSandboxesOfASeparateProfile_KeepTheirDataApart_AndThoseOfTheUserProfileWhereTheyWere()
    {
        await using var f = await Fixture.CreateAsync();
        await using var runtime = f.CreateRuntime();

        Assert.AreEqual(SandboxHostDiscovery.DataRootFor(f.Options.GlobalRoot), runtime.EffectiveSandboxDataRoot);
        StringAssert.StartsWith(runtime.EffectiveSandboxDataRoot,
            Path.Combine(SandboxHostDiscovery.DefaultDataRoot(), SandboxHostDiscovery.SeparateProfilesFolder) + Path.DirectorySeparatorChar);
        Assert.AreEqual(SandboxHostDiscovery.DefaultDataRoot(),
            SandboxHostDiscovery.DataRootFor(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".alta")));
        Assert.AreNotEqual(runtime.EffectiveSandboxDataRoot, f.Runtime.EffectiveSandboxDataRoot, "a folder given to the runtime wins");
    }

    [TestMethod]
    public async Task ASandboxThatCannotRun_RefusesTheRunAndTheTools_AndSaysWhy()
    {
        var backend = new InProcessBackend { Available = false };
        await using var f = await Fixture.CreateAsync(backend);
        await f.CreateSessionAsync("s");
        var router = f.Runtime.CreateSandboxToolRouter("s", "codex", [f.Project.ProjectPath]);
        Assert.IsNull(await router.RefuseRunAsync(providerRunsItsOwnTools: true, CancellationToken.None), "nothing is refused to a session that is not sandboxed");

        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");
        Assert.Contains("not available on this computer", (await router.RefuseRunAsync(false, CancellationToken.None))!);
        backend.Available = true;
        Assert.IsNull(await router.RefuseRunAsync(false, CancellationToken.None));
        Assert.Contains("runs its own tools", (await router.RefuseRunAsync(true, CancellationToken.None))!);

        backend.Fails = true;
        var result = await f.RoutedTools("s").CallAsync("shell_command", new { command = "echo no" });
        Assert.IsFalse(result.Success);
        Assert.Contains("did not run", result.Error!);
        Assert.Contains("refused by the test", result.Error!);

        var (starter, unused, refusal) = await f.Runtime.GetJobStarterAsync("s");
        Assert.IsNull(starter);
        Assert.IsNull(unused);
        Assert.Contains("not attached", refusal!, "a background command waits for a session that runs");
    }

    [TestMethod]
    public void ABackgroundCommandOfAGlobalSession_StartsInTheFolderItsSandboxGivesIt()
    {
        // A global session works in the folder of CodeAlta, which its sandbox does not grant: it works in one of its own.
        var alta = Path.Combine(Path.GetTempPath(), "home", ".alta");
        var work = Path.Combine(Path.GetTempPath(), "sandbox", "sessions", "g", "work");

        Assert.AreEqual(work, SessionRuntimeService.JobFolder(alta + Path.DirectorySeparatorChar, alta, work));
        var project = Path.Combine(Path.GetTempPath(), "project");
        Assert.AreEqual(project, SessionRuntimeService.JobFolder(project, alta, work), "a folder the command names stays");
        Assert.AreEqual(project, SessionRuntimeService.JobFolder(project, project, project), "the folder of a project session is its sandbox's");
    }

    [TestMethod]
    public async Task ACommandOutsideTheSandbox_AllowedAfterThePolicyKeptCommandsInside_DoesNotRun()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        await f.CreateSessionAsync("s");
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");
        var router = f.Runtime.CreateSandboxToolRouter("s", "codex", [f.Project.ProjectPath]);
        // While the user answers, the policy of the organization keeps every command in the sandbox.
        var tools = f.RoutedTools("s", router, (request, _) =>
        {
            if (request is AgentCommandPermissionRequest { OutsideSandbox: true })
                f.Runtime.ManagedPolicies.Set("copilot:test", new ManagedPolicy { RunOutsideSandboxDisallowed = true });
            return Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce));
        });
        Assert.IsNull(await router.RefuseRunAsync(false, CancellationToken.None));
        tools = f.RoutedTools("s", router, tools.Permissions);

        var refused = await tools.CallAsync("shell_command", new { command = "echo out", outside_sandbox = "It needs the NuGet API key." });

        Assert.IsFalse(refused.Success);
        Assert.Contains("no longer lets a command run outside", refused.Error!);
        Assert.AreEqual(0, backend.Starts.Count, "nothing ran, in the sandbox or out of it");
    }

    [TestMethod]
    public async Task ACommandOutsideTheSandbox_IsAskedWithItsReason_AndRunsHereOnlyWhenAllowed()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        await f.CreateSessionAsync("s");
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");
        var asked = new List<AgentCommandPermissionRequest>();
        var answer = AgentPermissionDecisionKind.Deny;
        var router = f.Runtime.CreateSandboxToolRouter("s", "codex", [f.Project.ProjectPath]);
        var tools = f.RoutedTools("s", router, (request, _) =>
        {
            if (request is AgentCommandPermissionRequest command) lock (asked) asked.Add(command);
            return Task.FromResult(new AgentPermissionDecision(request is AgentCommandPermissionRequest { OutsideSandbox: true } ? answer : AgentPermissionDecisionKind.AllowOnce));
        });
        Assert.IsNull(await router.RefuseRunAsync(false, CancellationToken.None));
        // The parameter is offered to a profile that lets commands out, from the run on.
        tools = f.RoutedTools("s", router, tools.Permissions);
        Assert.IsTrue(tools.Spec("shell_command").InputSchema.GetProperty("properties").TryGetProperty("outside_sandbox", out _));

        var refused = await tools.CallAsync("shell_command", new { command = "echo out", outside_sandbox = "It needs the NuGet API key." });
        Assert.IsFalse(refused.Success);
        Assert.Contains("did not allow", refused.Error!);
        var request = asked.Single(static request => request.OutsideSandbox);
        Assert.AreEqual(("echo out", "It needs the NuGet API key."), (request.Command, request.Reason));
        Assert.AreEqual(0, backend.Starts.Count, "nothing ran, in the sandbox or out of it");
        Assert.IsTrue(request.DenialTakesFeedback, "what the user says with the refusal goes with it");
        Assert.AreEqual("shell_command did not run: the user did not allow it to run outside the sandbox.", refused.Error);

        // What the user says with the refusal is in the result the model reads, not in a message that comes after it (#489).
        var told = f.RoutedTools("s", router, (permission, _) => Task.FromResult(permission is AgentCommandPermissionRequest { OutsideSandbox: true }
            ? AgentPermissionDecision.DeniedByUser("Use the key of the test feed instead.") : new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)));
        var refusedWithWords = await told.CallAsync("shell_command", new { command = "echo out", outside_sandbox = "It needs the NuGet API key." });
        Assert.IsFalse(refusedWithWords.Success);
        Assert.AreEqual("shell_command did not run: the user did not allow it to run outside the sandbox. The user said: Use the key of the test feed instead.", refusedWithWords.Error);
        Assert.AreEqual(0, backend.Starts.Count, "nothing ran");

        answer = AgentPermissionDecisionKind.AllowOnce;
        var allowed = await tools.CallAsync("shell_command", new { command = "echo out", outside_sandbox = "It needs the NuGet API key." });
        Assert.IsTrue(allowed.Success, allowed.Error);
        Assert.StartsWith("exit_code: 0", RoutedToolSet.Text(allowed), "the output keeps the form the timelines read");
        Assert.HasCount(1, allowed.Items, "the note is a line of the text the timelines show, not a part they leave out");
        Assert.EndsWith("\n[sandbox: workspace] The command ran outside the sandbox, as the user allowed.", ((AgentToolResultItem.Text)allowed.Items[0]).Value.Replace("\r\n", "\n"));
        Assert.Contains("ran outside the sandbox", RoutedToolSet.Text(allowed));
        Assert.Contains("out", RoutedToolSet.Text(allowed));
        Assert.AreEqual(0, backend.Starts.Count, "it ran here");
        Assert.HasCount(2, asked.Where(static request => request.OutsideSandbox), "the shell of the host does not ask it a second time");

        // A model whose functions have every parameter required sends an empty reason for a command that stays inside.
        var inside = await tools.CallAsync("shell_command", new { command = "echo in", outside_sandbox = "" });
        Assert.IsTrue(inside.Success, inside.Error);
        Assert.HasCount(2, asked.Where(static request => request.OutsideSandbox), "nobody is asked for it");
        Assert.HasCount(1, backend.Starts, "it runs in the sandbox");
        f.WriteConfig("[sandbox]\nall_sessions = \"strict\"\n");
        Assert.IsNull(await router.RefuseRunAsync(false, CancellationToken.None));
        tools = f.RoutedTools("s", router, tools.Permissions);
        Assert.IsFalse(tools.Spec("shell_command").InputSchema.GetProperty("properties").TryGetProperty("outside_sandbox", out _), "a profile that lets no command out offers nothing");
        var never = await tools.CallAsync("shell_command", new { command = "echo out", outside_sandbox = "Please." });
        Assert.Contains("runs no command outside", never.Error!);
    }

    [TestMethod]
    public async Task TheSandboxReadsOnlyItsOwnAttachments_IncludingToolOutputSavedAfterItStarts()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        await f.CreateSessionAsync("s");
        await f.CreateSessionAsync("other");
        var store = f.Journal.CreateSessionStore();
        var own = (await store.GetAttachmentDirectoryAsync("s", CancellationToken.None))!;
        var others = (await store.GetAttachmentDirectoryAsync("other", CancellationToken.None))!;
        var output = Path.Combine(own, "tool-output");
        Assert.AreEqual(output, await f.Runtime.GetToolOutputDirectoryAsync("s", CancellationToken.None));
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");
        File.WriteAllText(Path.Combine(f.Project.ProjectPath, "a.txt"), "a");
        var router = f.Runtime.CreateSandboxToolRouter("s", "codex", [f.Project.ProjectPath]);
        Assert.IsNull(await router.RefuseRunAsync(false, CancellationToken.None));
        var tools = f.RoutedTools("s", router, (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)));

        Assert.IsTrue((await tools.CallAsync("read_file", new { path = "a.txt" })).Success);
        var policy = backend.Starts.Single();
        CollectionAssert.Contains(policy.ReadOnly.ToList(), own);
        Assert.IsTrue(Directory.Exists(own), "the mount exists before the first attachment is saved");
        var granted = policy.ReadWrite.Concat(policy.ReadOnly).ToList();
        Assert.IsFalse(granted.Any(grant => IsInside(grant, others)), "nothing of another session");
        Assert.IsFalse(policy.ReadWrite.Any(grant => IsInside(grant, own) || IsInside(own, grant)), "no writable grant above or inside the attachments");
        var attachment = Path.Combine(own, "prompt.txt");
        File.WriteAllText(attachment, "attached after the worker started");
        var attached = await tools.CallAsync("read_file", new { path = attachment });
        Assert.IsTrue(attached.Success, attached.Error);
        StringAssert.Contains(RoutedToolSet.Text(attached), "attached after the worker started");

        // A command the user lets run outside the sandbox saves its long output there too, not in the temporary folder of CodeAlta.
        var command = OperatingSystem.IsWindows() ? "1..5000 | ForEach-Object { \"line-$_\" }" : "seq -f 'line-%g' 1 5000";
        var outside = await tools.CallAsync("shell_command", new { command, outside_sandbox = "It needs the network of the host." });
        Assert.IsTrue(outside.Success, outside.Error);
        var saved = Directory.GetFiles(output).Single();
        StringAssert.Contains(RoutedToolSet.Text(outside), saved);
        var read = await tools.CallAsync("read_file", new { path = saved, offset = 2500, limit = 1 });
        Assert.IsTrue(read.Success, read.Error);
        StringAssert.Contains(RoutedToolSet.Text(read), "line-");
        Assert.HasCount(1, backend.Starts, "the same worker reads what was saved after it started");
    }

    [TestMethod]
    public async Task TheFoldersOfSkills_TheUsersAndTheAddedOnes_AreReadBySandboxedSessions_AndNeverWritten()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        await f.CreateSessionAsync("s");
        var userSkills = Directory.CreateDirectory(Path.Combine(f.Options.GlobalRoot, "skills")).FullName;
        var library = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(f.Options.GlobalRoot)!, "library")).FullName;
        var ofProject = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(f.Options.GlobalRoot)!, "project-library")).FullName;
        Assert.AreEqual(ProjectSpacesStatus.Updated, await f.Projects.UpdateSkillFoldersAsync(f.Project.Id, current => [.. current, ofProject]));
        f.WriteConfig($"[sandbox]\nall_sessions = \"workspace\"\n[skills]\nfolders = ['{library}']\n");
        File.WriteAllText(Path.Combine(f.Project.ProjectPath, "a.txt"), "a");
        var tools = f.RoutedTools("s");

        Assert.IsTrue((await tools.CallAsync("read_file", new { path = "a.txt" })).Success);
        var policy = backend.Starts.Single();
        foreach (var folder in new[] { userSkills, library, ofProject }) CollectionAssert.Contains(policy.ReadOnly.ToList(), folder, folder);
        Assert.IsFalse(policy.ReadWrite.Any(grant => IsInside(grant, library) || IsInside(grant, userSkills)), "a folder of skills is never written");
        Assert.IsFalse(policy.ReadOnly.Concat(policy.ReadWrite).Any(grant => string.Equals(grant, f.Options.GlobalRoot, StringComparison.OrdinalIgnoreCase)),
            "the folder of CodeAlta is not granted for its skills");
    }

    [TestMethod]
    public async Task ASubProject_RunsInTheSandboxAndReadsTheSkillFoldersOfItsRepository_UntilItChoosesItsOwn()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        var billing = await f.SubProjectAsync("billing", "services/billing");
        await f.CreateSessionAsync("s", billing);
        var library = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(f.Options.GlobalRoot)!, "repository-library")).FullName;
        Assert.AreEqual(ProjectSpacesStatus.Updated, await f.Projects.UpdateSandboxAsync(f.Project.Id, "workspace"));
        Assert.AreEqual(ProjectSpacesStatus.Updated, await f.Projects.UpdateSkillFoldersAsync(f.Project.Id, current => [.. current, library]));

        Assert.AreEqual(new SandboxChoice("workspace", SandboxScope.Project), (await f.Runtime.GetSessionSandboxAsync("s")).Choice, "the choice of the repository");
        File.WriteAllText(Path.Combine(billing.ProjectPath, "a.txt"), "a");
        Assert.IsTrue((await f.RoutedTools("s", billing).CallAsync("read_file", new { path = "a.txt" })).Success);
        CollectionAssert.Contains(backend.Starts.Single().ReadOnly.ToList(), library, "the folders of skills added for the repository");

        Assert.AreEqual(ProjectSpacesStatus.Updated, await f.Projects.UpdateSandboxAsync(billing.Id, SandboxProfiles.Off));
        Assert.AreEqual(new SandboxChoice(null, SandboxScope.Project), (await f.Runtime.GetSessionSandboxAsync("s")).Choice, "its own choice wins");
    }

    [TestMethod]
    public async Task ASubProjectSession_WritesItsRepository_ButNotTheSettingsOfItsProjects_UnlessItsMapKeepsItToItsFolder()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        var repository = f.Project.ProjectPath;
        var billing = await f.SubProjectAsync("billing", "services/billing");
        var web = await f.SubProjectAsync("web", "apps/web");
        var reports = await f.SubProjectAsync("reports", "tools/reports", write: "folder");
        // A sub-project that is a git submodule, with its git folder in the one of the repository.
        File.WriteAllText(Path.Combine(web.ProjectPath, ".git"), "gitdir: ../../.git/modules/web\n");
        var webGit = Directory.CreateDirectory(Path.Combine(repository, ".git", "modules", "web")).FullName;
        Directory.CreateDirectory(Path.Combine(repository, "libs"));
        // An optional sub-project nobody added: no project lists it, and its settings are kept all the same.
        var legacy = Directory.CreateDirectory(Path.Combine(repository, "tools", "legacy")).FullName;
        File.AppendAllText(Path.Combine(repository, ".alta", ProjectManifest.FileName), "[projects.legacy]\npath = \"tools/legacy\"\noptional = true\n");
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");
        await f.CreateSessionAsync("s", billing);
        var tools = f.RoutedTools("s", billing);

        var shared = Path.Combine(repository, "libs", "shared.cs");
        var crossing = await tools.CallAsync("write_file", new { path = shared, content = "x" });
        Assert.IsTrue(crossing.Success, crossing.Error);
        var policy = backend.Starts.Last();
        CollectionAssert.Contains(policy.ReadWrite.ToList(), repository, "the folder of the repository");
        foreach (var settings in new[]
                 {
                     Path.Combine(repository, ".alta", "projects.toml"), Path.Combine(repository, ".alta", "config.toml"), Path.Combine(billing.ProjectPath, ".alta", "config.toml"),
                     Path.Combine(web.ProjectPath, ".alta", "config.toml"), Path.Combine(web.ProjectPath, ".alta", "skills"), Path.Combine(web.ProjectPath, ".claude"),
                     Path.Combine(web.ProjectPath, ".mcp.json"), Path.Combine(web.ProjectPath, ".git"), Path.Combine(webGit, "hooks"), Path.Combine(webGit, "config"),
                     Path.Combine(reports.ProjectPath, ".alta", "config.toml"), Path.Combine(legacy, ".alta", "config.toml"),
                 })
        {
            CollectionAssert.Contains(policy.Protected.ToList(), settings, settings);
        }

        var otherSettings = await tools.CallAsync("write_file", new { path = Path.Combine(web.ProjectPath, ".alta", "config.toml"), content = "[sandbox]\nall_sessions = \"off\"\n" });
        Assert.IsFalse(otherSettings.Success, "the settings of another sub-project");

        await f.CreateSessionAsync("narrow", reports);
        var narrow = await f.RoutedTools("narrow", reports).CallAsync("write_file", new { path = shared, content = "y" });
        Assert.IsFalse(narrow.Success, "`write = \"folder\"` keeps a sub-project to its own folder");
        Assert.IsFalse(backend.Starts.Last().ReadWrite.Contains(repository, StringComparer.OrdinalIgnoreCase));
        Assert.AreEqual("x", File.ReadAllText(shared));
    }

    [TestMethod]
    public async Task ANestedMap_ItsSubProjectsWriteTheirOwnRepository_AndTheRootKeepsTheirSettings()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        var repository = f.Project.ProjectPath;
        var billing = await f.SubProjectAsync("billing", "repos/billing");
        // billing has a map of its own (#433), with an optional entry nobody added.
        Directory.CreateDirectory(Path.Combine(billing.ProjectPath, "services", "api"));
        var old = Directory.CreateDirectory(Path.Combine(billing.ProjectPath, "tools", "old")).FullName;
        Directory.CreateDirectory(Path.Combine(billing.ProjectPath, ".alta"));
        File.WriteAllText(Path.Combine(billing.ProjectPath, ".alta", ProjectManifest.FileName),
            "[projects.api]\npath = \"services/api\"\n\n[projects.old]\npath = \"tools/old\"\noptional = true\n");
        var api = (await f.Projects.LoadAsync()).Single(static project => project.DeclaredKey == "api");
        Assert.AreEqual(billing.Id, api.ParentId);
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");

        await f.CreateSessionAsync("root");
        Assert.IsTrue((await f.RoutedTools("root").CallAsync("write_file", new { path = Path.Combine("repos", "billing", "services", "api", "a.cs"), content = "a" })).Success);
        var protectedByRoot = backend.Starts.Last().Protected.ToList();
        foreach (var settings in new[] { Path.Combine(api.ProjectPath, ".alta", "config.toml"), Path.Combine(old, ".alta", "config.toml"),
                     Path.Combine(billing.ProjectPath, ".alta", "projects.toml"), Path.Combine(old, ".alta", "plugins"),
                     Path.Combine(api.ProjectPath, ".alta", "projects.toml"), Path.Combine(api.ProjectPath, ".alta", "plugins") })
            CollectionAssert.Contains(protectedByRoot, settings, settings);

        await f.CreateSessionAsync("api", api);
        var tools = f.RoutedTools("api", api);
        Assert.IsTrue((await tools.CallAsync("write_file", new { path = Path.Combine(billing.ProjectPath, "shared.cs"), content = "b" })).Success, "its repository is billing");
        var policy = backend.Starts.Last();
        CollectionAssert.Contains(policy.ReadWrite.ToList(), billing.ProjectPath);
        Assert.IsFalse(policy.ReadWrite.Contains(repository, StringComparer.OrdinalIgnoreCase), "not the repository above billing");
        Assert.IsFalse((await tools.CallAsync("write_file", new { path = Path.Combine(repository, "outer.cs"), content = "c" })).Success);
    }

    [TestMethod]
    public async Task ANestedMapOfOptionalEntriesOnly_TheRootKeepsTheirSettings()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        var billing = await f.SubProjectAsync("billing", "repos/billing");
        // The map of billing declares only an optional entry nobody added: billing has no sub-project, and its map counts all the same.
        var old = Directory.CreateDirectory(Path.Combine(billing.ProjectPath, "tools", "old")).FullName;
        Directory.CreateDirectory(Path.Combine(billing.ProjectPath, ".alta"));
        File.WriteAllText(Path.Combine(billing.ProjectPath, ".alta", ProjectManifest.FileName), "[projects.old]\npath = \"tools/old\"\noptional = true\n");
        Assert.IsFalse((await f.Projects.LoadAsync()).Any(project => project.ParentId == billing.Id));
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");

        await f.CreateSessionAsync("root");
        Assert.IsTrue((await f.RoutedTools("root").CallAsync("write_file", new { path = Path.Combine("repos", "billing", "a.cs"), content = "a" })).Success);
        CollectionAssert.Contains(backend.Starts.Last().Protected.ToList(), Path.Combine(old, ".alta", "config.toml"));
    }

    [TestMethod]
    public async Task ASessionOfTheRootOfAMonorepo_KeepsTheSettingsOfItsSubProjects()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        var billing = await f.SubProjectAsync("billing", "services/billing");
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");
        await f.CreateSessionAsync("s");

        Assert.IsTrue((await f.RoutedTools("s").CallAsync("write_file", new { path = Path.Combine("services", "billing", "a.cs"), content = "a" })).Success);
        CollectionAssert.Contains(backend.Starts.Last().Protected.ToList(), Path.Combine(billing.ProjectPath, ".alta", "config.toml"));
        Assert.IsFalse((await f.RoutedTools("s").CallAsync("write_file", new { path = Path.Combine("services", "billing", ".alta", "mcp.json"), content = "{}" })).Success);
    }

    private static bool IsInside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative == "." || (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative));
    }

    // A runtime that names no scratchpad has the one of its state root, and a sandboxed session its own folder in it: the
    // sandbox that gave it none left the file tools refusing the scratchpad the instructions name, with no folder to use
    // instead (#492, and #454 before it, which was tested with a named scratchpad only).
    [TestMethod]
    public async Task ASandboxedSession_HasItsScratchpad_AndNoKeptScriptSource_WhenTheHostNamesNoScratchpad()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend, namedScratchpad: false);
        await f.CreateSessionAsync("s");
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");
        var root = Path.Combine(f.Options.StateRoot, "scratchpad");
        Assert.AreEqual(root, f.Runtime.ScratchpadRoot);
        var own = Path.Combine(root, "sandbox", "s");
        var tools = f.RoutedTools("s");

        var written = await tools.CallAsync("write_file", new { path = Path.Combine(own, "notes.md"), content = "kept" });
        Assert.IsTrue(written.Success, written.Error);
        Assert.AreEqual("kept", File.ReadAllText(Path.Combine(own, "notes.md")));
        var policy = backend.Starts.Single();
        CollectionAssert.Contains(policy.ReadWrite.ToArray(), own, "the container grants the folder the file tools write");

        // The scratchpad of every session, which the instructions name, stays out of reach, and the refusal names its own.
        var shared = await tools.CallAsync("write_file", new { path = Path.Combine(root, "2026-11-22-notes-abc123.md"), content = "no" });
        Assert.IsFalse(shared.Success);
        Assert.Contains(own, shared.Error!);
        Assert.IsFalse(File.Exists(Path.Combine(root, "2026-11-22-notes-abc123.md")));

        // The source of the runs of its scripts is not kept: CodeAlta writes nothing in a folder the session writes (a
        // link made there would send the file elsewhere), and the sandbox is granted no other folder of the scratchpad, so
        // the session is told of no file it cannot reach.
        Assert.IsNull(await f.Runtime.GetScriptSourcesAsync("s"));
        Assert.IsFalse(policy.ReadWrite.Concat(policy.ReadOnly).Any(path => path.StartsWith(Path.Combine(root, "codemode"), StringComparison.OrdinalIgnoreCase)));
        f.WriteConfig("[sandbox]\nall_sessions = \"off\"\n");
        Assert.AreEqual(Path.Combine(root, "codemode", "s"), await f.Runtime.GetScriptSourcesAsync("s"), "a session that is not sandboxed keeps it in the scratchpad");
    }

    // A session that is sandboxed after it wrote its scratchpad file goes on in the folder of its sandbox. The file it
    // wrote before is not granted to it: its name ends with a mark that a fork shares with the session it comes from,
    // so the file may be the one another session writes (#497).
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ASandboxedSession_IsGrantedNoFileOfTheScratchpadOfEverySession(bool fork)
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        await f.CreateSessionAsync("s");
        await f.CreateSessionAsync("fork", f.Project, forkOf: "s");
        var root = Directory.CreateDirectory(f.Runtime.ScratchpadRoot).FullName;
        static string Mark(string id) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)), 0, 3);
        File.WriteAllText(Path.Combine(root, $"2026-12-01-long-request-{Mark("s")}.md"), "of the session and of its fork");
        File.WriteAllText(Path.Combine(root, $"2026-12-01-long-request-{Mark("fork")}.md"), "of nobody");
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");

        Assert.IsTrue((await f.RoutedTools(fork ? "fork" : "s").CallAsync("list_dir", new { path = f.Project.ProjectPath })).Success);

        var policy = backend.Starts.Single();
        var own = Path.Combine(root, "sandbox");
        Assert.IsFalse(policy.ReadOnly.Concat(policy.ReadWrite).Any(path => path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && !path.StartsWith(own, StringComparison.OrdinalIgnoreCase)),
            "no file of the scratchpad of every session is granted, nor that folder");
    }

    // The folders a profile adds for writing are written by the file tools as by the commands: the worker of the sandbox
    // was told the folders of the session alone, and refused them to write_file while a command wrote them.
    [TestMethod]
    public async Task TheFileTools_WriteTheFoldersTheProfileAdds_AsTheCommandsDo()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        await f.CreateSessionAsync("s");
        var output = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(f.Project.ProjectPath)!, "build-output")).FullName;
        var elsewhere = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(f.Project.ProjectPath)!, "elsewhere")).FullName;
        f.WriteConfig($"[sandbox]\nall_sessions = \"build\"\n\n[sandbox.profiles.build]\nextends = \"workspace\"\nwrite = ['{output}']\n");
        var tools = f.RoutedTools("s");

        var written = await tools.CallAsync("write_file", new { path = Path.Combine(output, "report.txt"), content = "built" });
        Assert.IsTrue(written.Success, written.Error);
        Assert.AreEqual("built", File.ReadAllText(Path.Combine(output, "report.txt")));
        CollectionAssert.Contains(backend.Starts.Single().ReadWrite.ToArray(), output, "the folder the container grants is the one the file tools write");
        CollectionAssert.AreEqual(new[] { output }, backend.Starts.Single().ProfileWrite.ToArray());

        // What git and coding agents read as settings stays out of reach there too, and another folder stays refused.
        Assert.IsFalse((await tools.CallAsync("write_file", new { path = Path.Combine(output, ".git", "hooks", "pre-commit"), content = "evil" })).Success);
        var outside = await tools.CallAsync("write_file", new { path = Path.Combine(elsewhere, "report.txt"), content = "no" });
        Assert.IsFalse(outside.Success);
        Assert.Contains("outside the folders this session works in", outside.Error!);
        Assert.IsFalse(File.Exists(Path.Combine(elsewhere, "report.txt")));
    }

    [TestMethod]
    public async Task TheAgentIsToldWhatItsSandboxAllows_OnceAndAgainWhenItChanges()
    {
        await using var f = await Fixture.CreateAsync(new InProcessBackend());
        await f.CreateSessionAsync("s");
        Assert.AreEqual("off", CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.Note(await f.Runtime.GetSessionSandboxAsync("s"), null).Noted);

        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");
        var workspace = CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.Note(await f.Runtime.GetSessionSandboxAsync("s"), "C:/scratch/s");
        Assert.Contains("profile `workspace`", workspace.Text);
        Assert.Contains("nuget.org", workspace.Text);
        Assert.Contains("`outside_sandbox", workspace.Text);
        Assert.Contains("C:/scratch/s", workspace.Text);
        // An agent that runs its own shell (an ACP agent, Codex CLI) is told of no parameter its shell does not have.
        var ownShell = CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.Note(await f.Runtime.GetSessionSandboxAsync("s"), "C:/scratch/s", hasShell: false);
        Assert.DoesNotContain("outside_sandbox", ownShell.Text);
        Assert.Contains("No command runs outside it", ownShell.Text);
        Assert.Contains("C:/scratch/s", ownShell.Text, "it has the scratchpad of its sandbox all the same");
        Assert.AreNotEqual(workspace.Noted, ownShell.Noted);
        Assert.IsTrue(SandboxedProviders.RunsCodeAltaShell("openai-responses"));
        Assert.IsTrue(SandboxedProviders.RunsCodeAltaShell("codex"));
        Assert.IsFalse(SandboxedProviders.RunsCodeAltaShell("acp"));
        Assert.IsFalse(SandboxedProviders.RunsCodeAltaShell("codex-cli"));
        Assert.AreEqual(OperatingSystem.IsWindows(), SandboxedProviders.RunsCodeAltaShell("claude-code"), "Claude Code runs its commands with the shell of CodeAlta in the sandbox of Windows only");
        Assert.IsFalse(SandboxedProviders.RunsCodeAltaShell(null));

        f.WriteConfig("[sandbox]\nall_sessions = \"strict\"\n");
        var strict = CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.Note(await f.Runtime.GetSessionSandboxAsync("s"), null);
        Assert.Contains("have no network", strict.Text);
        Assert.Contains("No command runs outside", strict.Text);
        Assert.AreNotEqual(workspace.Noted, strict.Noted, "another sandbox is told again");
        var sandbox = await f.Runtime.GetSessionSandboxAsync("s");
        Assert.Contains("`-m:1`", CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.Note(sandbox, null, SandboxPlatform.Windows).Text);
        Assert.DoesNotContain("`-m:1`", CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.Note(sandbox, null, SandboxPlatform.Linux).Text);
        var macOS = CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.Note(sandbox, null, SandboxPlatform.MacOS).Text;
        Assert.Contains("`-m:1`", macOS, "MSBuild waits for its nodes on macOS");
        Assert.Contains("`dotnet run --project <tests> --no-build`", macOS, "no test host listens on macOS");

        // Where the only pwsh is the Store package, the commands of the sandbox run in Windows PowerShell, and the agent is told.
        var storePwsh = CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.Note(sandbox, null, SandboxPlatform.Windows, windowsPowerShell: true);
        Assert.Contains("Windows PowerShell 5.1", storePwsh.Text);
        Assert.AreNotEqual(CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.Note(sandbox, null, SandboxPlatform.Windows).Noted, storePwsh.Noted, "another shell is told again");
        Assert.DoesNotContain("Windows PowerShell", CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.Note(sandbox, null, SandboxPlatform.Windows).Text);
        Assert.DoesNotContain("Windows PowerShell", CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.Note(sandbox, null, SandboxPlatform.Linux, windowsPowerShell: true).Text);
    }

    [TestMethod]
    public void ACommandTheSandboxBlocked_GetsANoteThatSaysWhat()
    {
        var profile = SandboxProfiles.Resolve("workspace", []);
        var failed = new AgentToolResult(false, [new AgentToolResultItem.Text("error: could not lock config file C:/code/Lib/.git/config: Permission denied")], "shell_command exited with code 255.");

        Assert.Contains("writes only in the folders of the session", CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.FailureNote(profile, failed, [], [])!);
        var network = CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.FailureNote(profile,
            new AgentToolResult(false, [new AgentToolResultItem.Text("Unable to load the service index")], null), ["a.org:443"], ["a.org:443", "api.example.com:443"])!;
        Assert.Contains("refused api.example.com:443", network);
        Assert.DoesNotContain("a.org", network, "only what this command was refused");
        Assert.IsNull(CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.FailureNote(profile, new AgentToolResult(false, [new AgentToolResultItem.Text("1 test failed")], null), [], []),
            "a failure the sandbox did not cause gets no note");

        var socket = new AgentToolResult(false, [new AgentToolResultItem.Text("error: NU1301: Unable to load the service index for source https://api.nuget.org/v3/index.json.\n" +
            "error:   An attempt was made to access a socket in a way forbidden by its access permissions. (api.nuget.org:443)")], null);
        Assert.Contains("has no network", CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.FailureNote(SandboxProfiles.Resolve("strict", []), socket, [], [])!);
        Assert.Contains("through its proxy", CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.FailureNote(profile, socket, [], [])!,
            "a program that does not use the proxy of a profile with hosts");
    }

    [TestMethod]
    public void WhatTheWindowsContainerKeepsFromBuildsAndTests_IsToldAfterTheCommand()
    {
        var workspace = SandboxProfiles.Resolve("workspace", []);
        var nodes = new AgentToolResult(false, [new AgentToolResultItem.Text("exit_code: 1\nstdout:\nBuild FAILED.\n    0 Warning(s)\n    0 Error(s)\n")], "shell_command exited with code 1.");
        StringAssert.Contains(CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.FailureNote(workspace, nodes, [], [], SandboxPlatform.Windows), "`-m:1`");
        Assert.IsNull(CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.FailureNote(workspace, nodes, [], [], SandboxPlatform.Linux), "elsewhere the nodes start");
        var errors = new AgentToolResult(false, [new AgentToolResultItem.Text("Build FAILED.\n    0 Warning(s)\n    3 Error(s)\n")], null);
        Assert.IsNull(CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.FailureNote(workspace, errors, [], [], SandboxPlatform.Windows), "a build with errors failed by itself");

        var vstest = new AgentToolResult(false, [new AgentToolResultItem.Text("vstest.console process failed to connect to testhost process after 90 seconds.\nTest Run Aborted.")], null);
        StringAssert.Contains(CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.FailureNote(workspace, vstest, [], [], SandboxPlatform.Windows), "`outside_sandbox`");
        Assert.IsNull(CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.FailureNote(SandboxProfiles.Resolve("strict", []), vstest, [], [], SandboxPlatform.Windows),
            "without network, the processes of the container connect to each other");
        Assert.IsNull(CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.FailureNote(workspace, vstest, [], [], SandboxPlatform.MacOS), "a time-out of VSTest is not the sandbox of macOS");
    }

    [TestMethod]
    public void WhatTheSandboxOfMacOSKeepsFromTests_IsToldAfterTheCommand()
    {
        var strict = SandboxProfiles.Resolve("strict", []);
        var vstest = new AgentToolResult(false, [new AgentToolResultItem.Text("A total of 1 test files matched the specified pattern.\nSystem.Net.Sockets.SocketException (13): Permission denied\n   at Microsoft.VisualStudio.TestPlatform.CommunicationUtilities.SocketServer.Start(String endPoint)\n\nTest Run Aborted.\n")], null);
        var mtp = new AgentToolResult(false, [new AgentToolResultItem.Text("Process terminated.\nSystem.Net.Sockets.SocketException (13): Permission denied\n")], null);
        foreach (var result in new[] { vstest, mtp })
        {
            var note = CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.FailureNote(strict, result, [], [], SandboxPlatform.MacOS);
            StringAssert.Contains(note, "`dotnet run --project <tests> --no-build`");
            StringAssert.Contains(note, "Ask the user to run it.", "strict runs nothing outside");
            Assert.DoesNotContain("dotnet run", CodeAlta.Orchestration.Runtime.Sandbox.SandboxOutsideCommands.FailureNote(strict, result, [], [], SandboxPlatform.Linux) ?? string.Empty,
                "the test hosts listen on Linux");
        }
    }

    [TestMethod]
    public async Task TheCheckOfASandbox_SaysEachStep_AndStopsAtTheFirstThatCannotGoOn()
    {
        var backend = new InProcessBackend { Available = false };
        await using var f = await Fixture.CreateAsync(backend);
        string? checkScratchpad = null;
        async Task<List<SandboxCheckStep>> CheckAsync(string profile)
        {
            var steps = new List<SandboxCheckStep>();
            await foreach (var step in f.Runtime.CheckSandboxAsync(profile).WithCancellation(CancellationToken.None))
            {
                steps.Add(step);
                if (step is { Id: "start", Passed: true })
                {
                    // This in-process backend doesn't prepare the policy folders. Exercise cleanup of a nonempty one.
                    checkScratchpad = backend.Starts.Single().ReadWrite.Single(path =>
                        Path.GetDirectoryName(path) == Path.Combine(f.Runtime.ScratchpadRoot, "sandbox"));
                    Directory.CreateDirectory(checkScratchpad);
                    File.WriteAllText(Path.Combine(checkScratchpad, "note.md"), "check");
                }
            }
            return steps;
        }

        var unavailable = (await CheckAsync("strict")).Single();
        Assert.AreEqual(("available", false), (unavailable.Id, unavailable.Passed));
        Assert.Contains("the test has none", unavailable.Detail);

        backend.Available = true;
        var unknown = await CheckAsync("missing");
        Assert.AreEqual("profile", unknown[^1].Id);
        Assert.IsFalse(unknown[^1].Passed);

        // The worker of this test runs here, without a container: what it checks is that every step is run and told.
        var steps = await CheckAsync("strict");
        CollectionAssert.AreEqual(new[] { "available", "profile", "start", "dotnet", "git", "write", "secrets" }, steps.Select(static step => step.Id).ToArray(),
            "a profile without network checks none");
        Assert.IsTrue(steps.Take(4).All(static step => step.Passed), string.Join("\n", steps));
        Assert.HasCount(1, backend.Starts);
        Assert.AreEqual("strict", backend.Starts[0].ProfileName);
        Assert.IsNotNull(checkScratchpad, "the sandbox check exercises a scratchpad under the CodeAlta root, like real sessions");
        Assert.IsFalse(Directory.Exists(checkScratchpad), "the check cleans up its temporary scratchpad");
    }

    [TestMethod]
    public async Task CopilotSdk_ResolvesNativeSandboxGrantsAndTightensBypass()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend, registry =>
            registry.RegisterOrReplace(new ModelProviderDescriptor(new ModelProviderId("sdk"), "Copilot SDK", "copilot-sdk"), () => throw new InvalidOperationException("Not started.")));
        await f.CreateSessionAsync("s");
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");
        var cwd = f.Project.ProjectPath;
        var router = f.Runtime.CreateSandboxToolRouter("s", "sdk", [cwd], cwd);
        Assert.IsNull(await router.RefuseRunAsync(true, default));
        var host = (CodeAlta.Agent.Runtime.IAgentSandboxProcessHost)router.ProcessHost!;
        var spec = host.SandboxSpecification!;
        Assert.Contains(cwd, spec.ReadWritePaths);
        Assert.Contains(Path.Combine(cwd, ".alta", "plugins"), spec.DeniedPaths);
        Assert.IsTrue(spec.AllowOutboundNetwork);
        Assert.IsNotEmpty(spec.AllowedHosts!);
        Assert.IsFalse(spec.AllowLocalNetwork);
        Assert.IsTrue(spec.AllowBypass);
        f.Runtime.ManagedPolicies.Set("test", new ManagedPolicy { RunOutsideSandboxDisallowed = true });
        Assert.IsFalse(host.SandboxSpecification!.AllowBypass, "A decision in the current turn already sees the tighter policy.");
        Assert.IsNull(await router.RefuseRunAsync(true, default));
        Assert.AreNotEqual(host.Key, router.ProcessHost!.Key, "The next run reconstructs the native sandbox.");
        Assert.IsEmpty(backend.Starts);
    }

    [TestMethod]
    public async Task ClaudeCode_StartsItsProcessInTheSandbox_WithItsAccountAndTheHostsOfAnthropicOnly()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend, registry =>
            registry.RegisterOrReplace(new ModelProviderDescriptor(new ModelProviderId("claude"), "Claude", "claude-code"), () => throw new InvalidOperationException("Not started.")));
        await f.CreateSessionAsync("s");
        f.WriteConfig("[sandbox]\nall_sessions = \"strict\"\n");

        var other = f.Runtime.CreateSandboxToolRouter("s", "codex", [f.Project.ProjectPath]);
        Assert.Contains("cannot start", (await other.RefuseRunAsync(providerRunsItsOwnTools: true, CancellationToken.None))!, "a provider whose process the sandbox cannot start");
        Assert.IsNull(other.ProcessHost);

        var router = f.Runtime.CreateSandboxToolRouter("s", "claude", [f.Project.ProjectPath]);
        Assert.IsNull(await router.RefuseRunAsync(providerRunsItsOwnTools: true, CancellationToken.None));
        var host = router.ProcessHost!;
        var account = Path.Combine(f.Project.ProjectPath, "..", "claude-account");
        var launch = new CodeAlta.Agent.Runtime.AgentProcessLaunch("C:/tools/claude.exe", ["-p", "{\"a\":1}"], f.Project.ProjectPath,
            new Dictionary<string, string?> { ["CLAUDE_CONFIG_DIR"] = account, ["CLAUDE_GONE"] = null, ["AGENT_SIGN_IN_TOKEN"] = "from-the-provider" })
        {
            ReadOnlyFolders = ["C:/tools"], ReadWriteFolders = [account], Hosts = ["api.anthropic.com"], PassedVariables = ["ANTHROPIC_MODEL", "AGENT_SIGN_IN_TOKEN"],
            ProtectedPaths = [Path.Combine(account, "settings.json")],
        };
        await using (await host.StartAsync(launch, CancellationToken.None))
        {
        }

        var policy = backend.Starts.Single();
        Assert.AreEqual(SandboxNetwork.Hosts, policy.Network, "strict has no network: the agent gets the service of its vendor alone");
        CollectionAssert.AreEqual(new[] { "api.anthropic.com" }, policy.Hosts.ToArray());
        Assert.IsTrue(policy.ReadWrite.Any(folder => string.Equals(folder, Path.GetFullPath(account), StringComparison.OrdinalIgnoreCase)), "its account is written");
        Assert.IsTrue(policy.Protected.Any(path => string.Equals(path, Path.GetFullPath(Path.Combine(account, "settings.json")), StringComparison.OrdinalIgnoreCase)),
            "but not the settings that run hooks later");
        Assert.IsTrue(policy.ReadOnly.Any(static folder => folder.Replace('\\', '/').EndsWith("C:/tools", StringComparison.OrdinalIgnoreCase)));
        Assert.AreEqual(account, policy.Environment["CLAUDE_CONFIG_DIR"]);
        Assert.AreEqual("from-the-provider", policy.Environment["AGENT_SIGN_IN_TOKEN"], "the sign-in the launch gives passes, though its name says a secret");
        Assert.IsFalse(policy.Environment.ContainsKey("CLAUDE_GONE"));

        // Another sandbox is another process: the key changes with the profile.
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");
        Assert.IsNull(await router.RefuseRunAsync(providerRunsItsOwnTools: true, CancellationToken.None));
        Assert.AreNotEqual(host.Key, router.ProcessHost!.Key);
        f.WriteConfig("");
        Assert.IsNull(await router.RefuseRunAsync(providerRunsItsOwnTools: true, CancellationToken.None));
        Assert.IsNull(router.ProcessHost, "out of the sandbox, the process is a child of CodeAlta again");
    }

    [TestMethod]
    public async Task ClaudeCode_ReplacesItsProcessWhenTheAttachmentGrantBecomesAvailable()
    {
        await using var f = await Fixture.CreateAsync(new InProcessBackend(), registry =>
            registry.RegisterOrReplace(new ModelProviderDescriptor(new ModelProviderId("claude"), "Claude", "claude-code"), () => throw new InvalidOperationException("Not started.")));
        await f.CreateSessionAsync("s");
        f.WriteConfig("[sandbox]\nall_sessions = \"strict\"\n");
        var router = f.Runtime.CreateSandboxToolRouter("s", "claude", [f.Project.ProjectPath]);
        var folder = (await f.Journal.CreateSessionStore().GetAttachmentDirectoryAsync("s", default))!;
        File.WriteAllText(folder, "not a directory");
        Assert.IsNull(await router.RefuseRunAsync(true, default));
        var withoutGrant = router.ProcessHost!.Key;
        File.Delete(folder);
        Assert.IsNull(await router.RefuseRunAsync(true, default));
        var withGrant = router.ProcessHost!.Key;
        Assert.AreNotEqual(withoutGrant, withGrant);
        Assert.IsNull(await router.RefuseRunAsync(true, default));
        Assert.AreEqual(withGrant, router.ProcessHost!.Key, "an unchanged mount reuses the process");
    }

    // The process of an agent keeps the variables it started with: when a secret its profile sets changes, the next run
    // starts another process, as for another profile. The worker of the built-in tools follows its policy by itself.
    [TestMethod]
    public async Task TheProcessOfAnAgent_IsAnotherOne_WhenASecretItsProfileSetsGetsAnotherValue()
    {
        var secrets = new Dictionary<string, string>();
        await using var f = await Fixture.CreateAsync(new InProcessBackend(), registry =>
            registry.RegisterOrReplace(new ModelProviderDescriptor(new ModelProviderId("claude"), "Claude", "claude-code"), () => throw new InvalidOperationException("Not started.")),
            variables: (_, _) => new(static _ => null, [new Secrets(secrets)]));
        await f.CreateSessionAsync("s");
        f.WriteConfig("""
            [sandbox]
            all_sessions = "tools"

            [sandbox.profiles.tools]
            extends = "strict"
            env = ["NPM_TOKEN=${secret:NPM_TOKEN}"]
            """);
        var router = f.Runtime.CreateSandboxToolRouter("s", "claude", [f.Project.ProjectPath]);
        async Task<string> KeyAsync()
        {
            Assert.IsNull(await router.RefuseRunAsync(providerRunsItsOwnTools: true, CancellationToken.None));
            return router.ProcessHost!.Key;
        }

        var missing = await KeyAsync();
        secrets["NPM_TOKEN"] = "npm-value-1";
        var set = await KeyAsync();
        Assert.AreNotEqual(missing, set, "the secret was set: the process that starts has it");
        Assert.AreEqual(set, await KeyAsync(), "the same values are the same process");
        Assert.DoesNotContain("npm-value-1", set, "the key holds no value");

        // The session attaches again (its values are read again then) after the secret was rotated.
        secrets["NPM_TOKEN"] = "npm-value-2";
        f.Runtime.ForgetSandboxVariables("s");
        Assert.AreNotEqual(set, await KeyAsync());
    }

    [TestMethod]
    public async Task AnAcpAgent_StartsInTheSandbox_InAHomeOfItsOwn_AndReachesThePortOfTheToolsOfCodeAlta()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend, registry =>
            registry.RegisterOrReplace(new ModelProviderDescriptor(new ModelProviderId("grok"), "Grok Build", "acp"), () => throw new InvalidOperationException("Not started.")));
        await f.CreateSessionAsync("s");
        f.WriteConfig("[sandbox]\nall_sessions = \"strict\"\n");

        var router = f.Runtime.CreateSandboxToolRouter("s", "grok", [f.Project.ProjectPath]);
        Assert.IsNull(await router.RefuseRunAsync(providerRunsItsOwnTools: true, CancellationToken.None));
        var launch = new CodeAlta.Agent.Runtime.AgentProcessLaunch("C:/tools/grok.exe", ["agent", "stdio"], f.Project.ProjectPath,
            new Dictionary<string, string?> { ["XAI_API_KEY"] = "from-the-provider" })
        {
            Hosts = ["api.x.ai"], PassedVariables = ["XAI_API_KEY"], LocalPorts = [50123], OwnHome = "acp-grok",
        };
        await using (await router.ProcessHost!.StartAsync(launch, CancellationToken.None))
        {
        }

        var policy = backend.Starts.Single();
        Assert.AreEqual("home", Path.GetFileName(policy.Home));
        Assert.AreEqual("acp-grok", Path.GetFileName(Path.GetDirectoryName(policy.Home)), "the home of its provider, kept between sessions");
        Assert.AreEqual(policy.Home, policy.Environment["HOME"]);
        CollectionAssert.Contains(policy.LocalPorts.ToArray(), 50123, "its proxy lets it reach the tools of CodeAlta");
        Assert.AreEqual("from-the-provider", policy.Environment["XAI_API_KEY"]);
    }

    [TestMethod]
    public async Task TheGuardOfCommands_IsCheckedByCodeAlta_BeforeTheWorker()
    {
        var backend = new InProcessBackend();
        await using var f = await Fixture.CreateAsync(backend);
        await f.CreateSessionAsync("s");
        f.WriteConfig("[sandbox]\nall_sessions = \"workspace\"\n");
        var tools = f.RoutedTools("s", f.Runtime.CreateSandboxToolRouter("s", "codex", [f.Project.ProjectPath]),
            (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
            (command, _, _) => ValueTask.FromResult(command.Contains("commit", StringComparison.Ordinal) ? "Review by the user comes first." : null));

        // The worker is in the sandbox, and one a background command started checks no command: the guard is not its.
        var refused = await tools.CallAsync("shell_command", new { command = "git commit -m change" });

        Assert.IsFalse(refused.Success);
        Assert.AreEqual("Review by the user comes first.", refused.Error);
        Assert.IsEmpty(backend.Starts, "no worker was asked");
    }

    [TestMethod]
    public async Task WebGetOfASandboxWithoutNetwork_IsRefused_BeforeAnyRequest()
    {
        await using var f = await Fixture.CreateAsync(new InProcessBackend());
        await f.CreateSessionAsync("s");
        f.WriteConfig("[sandbox]\nall_sessions = \"strict\"\n");

        var result = await f.RoutedTools("s").CallAsync("webget", new { url = "http://127.0.0.1:9/" });

        Assert.IsFalse(result.Success);
        Assert.Contains("has no network", result.Error!);
    }

    // The tools of a session as its agent gets them, through the router of the runtime.
    private sealed class RoutedToolSet(IReadOnlyList<AgentToolDefinition> tools, string sessionId, AgentPermissionRequestHandler permissions)
    {
        public AgentPermissionRequestHandler Permissions => permissions;

        public AgentToolSpec Spec(string tool) => tools.Single(candidate => candidate.Spec.Name == tool).Spec;

        public static string Text(AgentToolResult result) => string.Concat(result.Items.OfType<AgentToolResultItem.Text>().Select(static item => item.Value));

        public async Task<AgentToolResult> CallAsync(string tool, object arguments)
            => await tools.Single(candidate => candidate.Spec.Name == tool).Handler(
                new AgentToolInvocation(new ModelProviderId("codex"), sessionId, Guid.NewGuid().ToString("N"), tool, System.Text.Json.JsonSerializer.SerializeToElement(arguments)),
                CancellationToken.None).WithinAsync(TestTime.Seconds(60));
    }

    // A sandbox that runs the worker in this process, on two pipes, and records the policies it is given.
    private sealed class InProcessBackend : ISandboxBackend
    {
        public List<SandboxPolicy> Starts { get; } = [];

        public bool Available { get; set; } = true;

        public bool Fails { get; set; }

        public SandboxAvailability GetAvailability() => Available
            ? new SandboxAvailability(true, "test", null, null, new HashSet<SandboxNetwork> { SandboxNetwork.Off, SandboxNetwork.Hosts, SandboxNetwork.On })
            : SandboxAvailability.Unavailable("test", "the test has none.", null);

        public Task<ISandboxProcess> StartAsync(SandboxPolicy policy, string commandLine, string? proxyEndpoint, CancellationToken cancellationToken)
        {
            if (Fails) throw new SandboxUnavailableException("refused by the test.");
            lock (Starts) Starts.Add(policy);
            return Task.FromResult<ISandboxProcess>(new Process());
        }

        private sealed class Process : ISandboxProcess
        {
            private readonly System.IO.Pipes.AnonymousPipeServerStream _toWorker = new(System.IO.Pipes.PipeDirection.Out);
            private readonly System.IO.Pipes.AnonymousPipeServerStream _fromWorker = new(System.IO.Pipes.PipeDirection.Out);
            private readonly System.IO.Pipes.AnonymousPipeClientStream _workerInput;
            private readonly System.IO.Pipes.AnonymousPipeClientStream _hostInput;
            private readonly CancellationTokenSource _kill = new();
            private readonly Task _worker;

            public Process()
            {
                _workerInput = new(System.IO.Pipes.PipeDirection.In, _toWorker.ClientSafePipeHandle);
                _hostInput = new(System.IO.Pipes.PipeDirection.In, _fromWorker.ClientSafePipeHandle);
                _worker = Task.Run(() => CodeAlta.Sandbox.Worker.SandboxWorker.RunAsync(_workerInput, _fromWorker, _kill.Token));
            }

            public int Id => Environment.ProcessId;

            public Stream StandardInput => _toWorker;

            public Stream StandardOutput => _hostInput;

            public Stream StandardError { get; } = new MemoryStream();

            public async Task<int> WaitForExitAsync(CancellationToken cancellationToken)
            {
                try
                {
                    await _worker.WaitAsync(cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                }

                return 0;
            }

            public void Kill()
            {
                _kill.Cancel();
                _toWorker.Dispose();
            }

            public async ValueTask DisposeAsync()
            {
                Kill();
                await WaitForExitAsync(CancellationToken.None);
                _fromWorker.Dispose();
                _workerInput.Dispose();
                _hostInput.Dispose();
                _kill.Dispose();
            }
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _temp;
        private readonly AgentHub _hub;

        private Fixture(string temp, AgentHub hub, SessionRuntimeService runtime, SessionViewJournalStore journal, ProjectCatalog projects, ProjectDescriptor project, CatalogOptions options)
        {
            _temp = temp;
            _hub = hub;
            Runtime = runtime;
            Journal = journal;
            Projects = projects;
            Project = project;
            Options = options;
        }

        public SessionRuntimeService Runtime { get; }

        public SessionViewJournalStore Journal { get; }

        public ProjectCatalog Projects { get; }

        public ProjectDescriptor Project { get; }

        public CatalogOptions Options { get; }

        public static async Task<Fixture> CreateAsync(ISandboxBackend? backend = null, Action<ModelProviderRegistry>? providers = null, string? defaultSandbox = null,
            Func<IReadOnlyCollection<int>>? reservedPorts = null, Func<CodeAlta.Catalog.Secrets.SecretScope, CodeAlta.Catalog.Secrets.SecretScope?, CodeAlta.Catalog.Secrets.SecretReferenceResolver>? variables = null,
            bool namedScratchpad = true)
        {
            var temp = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "codealta-sandbox-" + Guid.NewGuid().ToString("N"))).FullName;
            var registry = new ModelProviderRegistry();
            providers?.Invoke(registry);
            var hub = new AgentHub(registry, temp);
            var options = new CatalogOptions { GlobalRoot = Path.Combine(temp, "alta") };
            var sessionViewCatalog = new SessionViewCatalog(options);
            var projects = new ProjectCatalog(options);
            var project = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(temp, "project")).FullName);
            var runtime = new SessionRuntimeService(hub, new AgentSessionCatalog(sessionViewCatalog.JournalStore.CreateSessionStore()), projects,
                sessionViewCatalog, new AgentInstructionTemplateProvider(null, options, null, null, new SessionDiscoveryScope(temp, temp)), options)
            {
                SandboxBackend = backend,
                ReservedLocalPorts = reservedPorts,
                SandboxVariables = variables,
                DefaultSandbox = defaultSandbox,
                SandboxDataRoot = Path.Combine(temp, "sandbox"),
                // Unset, it is the one of the state root: what the hosts of Desktop, the terminal UI and a node have.
                ScratchpadRoot = namedScratchpad ? Path.Combine(temp, "scratchpad") : null,
            };
            return new Fixture(temp, hub, runtime, sessionViewCatalog.JournalStore, projects, project, options);
        }

        public RoutedToolSet RoutedTools(string sessionId)
            => RoutedTools(sessionId, Runtime.CreateSandboxToolRouter(sessionId, "codex", [Project.ProjectPath]),
                (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)));

        public RoutedToolSet RoutedTools(string sessionId, ProjectDescriptor project)
            => RoutedTools(sessionId, Runtime.CreateSandboxToolRouter(sessionId, "codex", [project.ProjectPath]),
                (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)), workingDirectory: project.ProjectPath);

        public RoutedToolSet RoutedTools(string sessionId, CodeAlta.Agent.Runtime.Tools.IAgentBuiltInToolRouter router, AgentPermissionRequestHandler permissions,
            Func<string, string, CancellationToken, ValueTask<string?>>? guard = null, string? workingDirectory = null, AgentProcessEnvironment? environment = null)
        {
            var options = new CodeAlta.Agent.Runtime.Tools.AgentBuiltInToolOptions
            {
                ProviderId = new ModelProviderId("codex"),
                SessionId = sessionId,
                WorkingDirectory = workingDirectory ?? Project.ProjectPath,
                OnPermissionRequest = permissions,
                CommandGuard = guard is null ? null : (command, folder, token) => guard(command, folder, token),
                Environment = environment,
            };
            return new RoutedToolSet(router.Route(options, CodeAlta.Agent.Runtime.Tools.AgentBuiltInToolFactory.CreateDefaultTools(options)), sessionId, permissions);
        }

        public SessionRuntimeService CreateRuntime()
        {
            var sessionViewCatalog = new SessionViewCatalog(Options);
            return new SessionRuntimeService(_hub, new AgentSessionCatalog(sessionViewCatalog.JournalStore.CreateSessionStore()), new ProjectCatalog(Options),
                sessionViewCatalog, new AgentInstructionTemplateProvider(catalogOptions: Options), Options);
        }

        public void WriteConfig(string toml)
        {
            Directory.CreateDirectory(Options.GlobalRoot);
            File.WriteAllText(Path.Combine(Options.GlobalRoot, "config.toml"), toml);
        }

        public System.Text.Json.JsonElement LastStateRecord(string sessionId)
        {
            var path = new AgentRuntimePathLayout(Options.StateRoot).GetSessionFilePath(sessionId, CreatedAt);
            var line = File.ReadAllLines(path).Last(static line => line.Contains(SessionViewJournalStore.SessionStateEventType, StringComparison.Ordinal));
            using var document = System.Text.Json.JsonDocument.Parse(line);
            return document.RootElement.GetProperty("raw").Clone();
        }

        // A sub-project the map of the project declares, with its folder; the map lists every key given so far.
        public async Task<ProjectDescriptor> SubProjectAsync(string key, string path, string? write = null)
        {
            Directory.CreateDirectory(Path.Combine(Project.ProjectPath, path));
            var map = Path.Combine(Project.ProjectPath, ".alta", ProjectManifest.FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(map)!);
            File.AppendAllText(map, $"[projects.{key}]\npath = \"{path}\"\n{(write is null ? "" : $"write = \"{write}\"\n")}\n");
            return (await Projects.LoadAsync()).Single(project => project.DeclaredKey == key);
        }

        public Task CreateSessionAsync(string id) => CreateSessionAsync(id, Project);

        public async Task CreateSessionAsync(string id, ProjectDescriptor project, string? forkOf = null)
        {
            var origin = forkOf is null ? null : new CodeAlta.Agent.Runtime.AgentSessionForkOrigin { SessionId = forkOf, RootSessionId = forkOf, ForkedAt = CreatedAt, CountedFrom = CreatedAt };
            var session = new SessionViewDescriptor
            {
                SessionId = id, Kind = SessionViewKind.ProjectSession, ProviderId = "codex", ProviderKey = "codex", ProjectRef = project.Id,
                WorkingDirectory = project.ProjectPath, Title = id, Status = SessionViewStatus.Active, CreatedAt = CreatedAt, UpdatedAt = CreatedAt, LastActiveAt = CreatedAt,
                ForkedFrom = origin,
            };
            await Journal.EnsureHeaderAsync(session);
            await Journal.CreateSessionStore().UpsertSessionAsync(new() { SessionId = id, ProviderId = new("codex"), ProviderKey = "codex", ProtocolFamily = "codex",
                WorkingDirectory = project.ProjectPath, Title = id, CreatedAt = CreatedAt, UpdatedAt = CreatedAt, ForkedFrom = origin });
            await Journal.AppendStateAsync(session, new SessionViewLocalState { ProviderKey = "codex" });
        }

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync();
            await _hub.DisposeAsync();
            try
            {
                Directory.Delete(_temp, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
