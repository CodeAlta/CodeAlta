using System.Text.Json.Nodes;
using CodeAlta.Catalog;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Plugins.Tests;

[TestClass]
public sealed class ExternalPluginLifecycleTests
{
    private const string Url = ExternalPluginRepository.Url;
    private const string Id = "tools";
    private const string Plugin = """
        #:include helper.cs
        using CodeAlta.Plugins.Abstractions;

        [Plugin("first")]
        public sealed class First : PluginBase
        {
            public override IEnumerable<PluginCommandContribution> GetCommands()
            {
                yield return Command.Shell(Helper.Name, "A command.", static (_, _) => ValueTask.FromResult(PluginCommandResult.Handled));
            }
        }

        [Plugin("second")]
        public sealed class Second : PluginBase { }
        """;

    private static string Commit(ExternalPluginRepository repo, string name = "first", string source = Plugin)
    {
        repo.Write("plugin.cs", source);
        repo.Write("helper.cs", $"internal static class Helper {{ public const string Name = \"{name}\"; }}");
        repo.Write("assets/module.js", name);
        return repo.Commit();
    }

    private static PluginRuntimeManagerOptions Options(ExternalPluginRepository repo)
        => repo.Options with { IsHeadless = true, GitOverride = repo.Client, Frontend = PluginFrontends.Desktop };

    private static CodeAltaConfigStore Config(ExternalPluginRepository repo) => new(new CatalogOptions { GlobalRoot = repo.Profile });
    private static PluginSourceOwner Owner(ExternalPluginRepository repo) => Config(repo).LoadGlobalPluginSources().Owner;
    private static ExternalPluginManager Manager(PluginRuntimeManager runtime) => new(runtime, () => 1, () => true);

    private static async Task<ExternalPluginPreview> Prepare(ExternalPluginManager manager, PluginSourceOwner owner, string? commit = null)
        => await manager.PrepareAsync(owner, [new(Id, new(Url, commit: commit))], CancellationToken.None);

    private static async Task<ExternalPluginResult> Install(ExternalPluginManager manager, PluginSourceOwner owner, string? commit = null)
        => (await manager.ApplyConfirmedAsync((await Prepare(manager, owner, commit)).Token, CancellationToken.None)).Single();

    private static string Describe(ExternalPluginResult result)
        => $"{result.Build?.StandardOutput}\n{result.Build?.StandardError}\n{string.Join("\n", (result.Diagnostics ?? []).Select(d => d.Message))}";

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task RealMultiFileBuildKeepsSnapshotImmutableAndRestartIsGitFree()
    {
        using var repo = new ExternalPluginRepository();
        Commit(repo);
        var options = Options(repo);
        SourcePluginPackage package;
        await using (var runtime = new PluginRuntimeManager())
        {
            await runtime.StartAsync(options);
            using var manager = Manager(runtime);
            var preview = await Prepare(manager, Owner(repo));
            Assert.AreEqual(3, preview.Entries.Single().Delta.Added);
            Assert.IsFalse(Directory.Exists(Path.Combine(repo.Profile, "external-plugins", "packages")));
            Assert.IsEmpty(runtime.ActivePlugins);
            var result = (await manager.ApplyConfirmedAsync(preview.Token, CancellationToken.None)).Single();
            Assert.AreEqual(ExternalPluginOutcome.Running, result.Outcome, Describe(result));
            package = result.Runtime!.Package;
            Assert.HasCount(2, runtime.ActivePlugins);
            Assert.IsTrue(File.Exists(Path.Combine(package.Root.RootPath, "Directory.Build.props")));
            Assert.StartsWith(Path.Combine(repo.Profile, "cache", "plugins", "build"), result.Build!.OutputAssemblyPath!);
            var approval = new ExternalPluginApprovalStore(repo.Profile).Read().Values.Single();
            Assert.AreEqual(preview.Entries.Single().Digest, approval.Verify(repo.Client, repo.Declaration(Id), CancellationToken.None).Digest);
        }
        repo.ClearCache();
        repo.ResetCounts();
        await using var restarted = new PluginRuntimeManager();
        var startup = await restarted.StartAsync(options);
        Assert.IsTrue(startup.BuildResults.Single().Succeeded, startup.BuildResults.Single().StandardOutput);
        Assert.HasCount(2, restarted.ActivePlugins);
        Assert.IsTrue(restarted.ActivePlugins.All(plugin => package.Matches(plugin.SourcePackage)));
        Assert.IsEmpty(repo.Fetches);
        Assert.IsEmpty(repo.Advertisements);
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task CachedManifestAndOutputMustBothBeIntactAndBelongToThisGeneration()
    {
        using var repo = new ExternalPluginRepository();
        Commit(repo);
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(Options(repo));
        using var manager = Manager(runtime);
        var installed = await Install(manager, Owner(repo));
        Assert.AreEqual(ExternalPluginOutcome.Running, installed.Outcome, Describe(installed));
        var package = installed.Runtime!.Package;
        var path = Path.Combine(ExternalPluginOutput.Root(package), "manifest.json");
        var cached = await runtime.BuildPackageAsync(package);
        Assert.IsTrue(cached.Build!.IsUpToDate, cached.Build.StandardOutput);
        var manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var key = manifest.Single(pair => pair.Key.Equals("OutputAssemblyPath", StringComparison.OrdinalIgnoreCase)).Key;
        manifest[key] = typeof(ExternalPluginLifecycleTests).Assembly.Location;
        File.WriteAllText(path, manifest.ToJsonString());
        var rebuilt = (await runtime.BuildPackageAsync(package)).Build!;
        Assert.IsTrue(rebuilt.Succeeded && !rebuilt.IsUpToDate, rebuilt.StandardOutput);
        Assert.AreNotEqual(cached.Build.OutputAssemblyPath, rebuilt.OutputAssemblyPath);
        File.WriteAllText(rebuilt.OutputAssemblyPath!, "not the built assembly");
        var repaired = (await runtime.ReloadPackageAsync(package)).Status;
        Assert.AreEqual(PluginPackageState.Running, repaired.State);
        Assert.IsFalse(repaired.Build!.IsUpToDate);
        Assert.AreNotEqual(rebuilt.OutputAssemblyPath, repaired.Build.OutputAssemblyPath);
        File.WriteAllText(path, "{");
        Assert.IsFalse((await runtime.BuildPackageAsync(package)).Build!.IsUpToDate);
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task OnlySuccessfulCompilationPublishesAndActivationFailureIsNotRolledBack()
    {
        using var repo = new ExternalPluginRepository();
        var first = Commit(repo);
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(Options(repo));
        using var manager = Manager(runtime);
        var initial = await Install(manager, Owner(repo), first);
        Assert.AreEqual(ExternalPluginOutcome.Running, initial.Outcome, Describe(initial));
        var original = initial.Runtime!.Package;
        var module = Path.Combine(original.PackageDirectory, "assets", "module.js");
        var owner = Owner(repo);
        var old = runtime.ActivePlugins.ToArray();
        var notified = new List<string>();
        runtime.Changed += (_, e) => notified.AddRange(e.PackageIds);
        var broken = Commit(repo, "broken", "#error candidate");
        var failed = await Install(manager, owner, broken);
        Assert.AreEqual(ExternalPluginOutcome.BuildFailed, failed.Outcome);
        Assert.IsTrue(failed.Build!.Diagnostics.Count > 0);
        Assert.AreEqual(owner, Owner(repo));
        CollectionAssert.AreEqual(old, runtime.ActivePlugins.ToArray());
        Assert.AreEqual("first", File.ReadAllText(module));
        Assert.AreEqual(original.Origin, runtime.GetPackages().Single().Package.Origin);
        Assert.IsEmpty(notified);

        var second = Commit(repo, "replacement");
        var replaced = await Install(manager, owner, second);
        Assert.AreEqual(ExternalPluginOutcome.Running, replaced.Outcome, Describe(replaced));
        Assert.HasCount(2, runtime.ActivePlugins);
        Assert.IsTrue(old.All(plugin => plugin.State == PluginRuntimeState.Deactivated));
        Assert.IsTrue(runtime.ActivePlugins.All(plugin => plugin.Origin == replaced.Runtime!.Package.Origin));
        Assert.AreEqual("replacement", runtime.Registry.GetSnapshot().Select(r => r.Contribution).OfType<PluginCommandContribution>().Single().Name);
        Assert.AreEqual(Id, notified.Single());
        Assert.IsFalse(File.Exists(module));
        var noStart = Commit(repo, "failed", """
            using CodeAlta.Plugins.Abstractions;
            [Plugin("first")]
            public sealed class Broken : PluginBase
            {
                public Broken() => throw new InvalidOperationException("cannot start");
            }
            """);
        var activation = await Install(manager, Owner(repo), noStart);
        Assert.AreEqual(ExternalPluginOutcome.StartFailed, activation.Outcome, Describe(activation));
        Assert.IsTrue(activation.Build!.Succeeded);
        Assert.IsEmpty(runtime.ActivePlugins);
        Assert.AreEqual(noStart, repo.Declaration(Id).Spec!.Commit);
        Assert.AreEqual(replaced.Runtime!.Package.Origin.Generation, activation.PreviousGeneration);
        Assert.IsTrue(Directory.Exists(replaced.Runtime.Package.PackageDirectory));
        await manager.RemoveSourceAsync(Owner(repo), Id, default);
        Assert.IsFalse(Directory.Exists(replaced.Runtime.Package.PackageDirectory));
        Assert.IsFalse(Directory.Exists(activation.Runtime!.Package.PackageDirectory));
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task RefreshRevokesTamperDriftAndManualRemovalAndRepairNeverDiffsAgainstTamperedBytes()
    {
        using var repo = new ExternalPluginRepository();
        var commit = Commit(repo);
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(Options(repo));
        using var manager = Manager(runtime);
        var initial = await Install(manager, Owner(repo), commit);
        var package = initial.Runtime!.Package;
        var module = Path.Combine(package.PackageDirectory, "assets", "module.js");
        var config = File.ReadAllText(Owner(repo).ConfigPath);
        PluginInventoryEntry Entry() => runtime.GetInventory()!.Find(PluginScope.Global, Id)!;
        File.WriteAllText(module, "modified");
        Assert.AreEqual(ExternalPluginAdmission.Modified, Entry().Admission);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () => await runtime.BuildPackageAsync(package));
        await runtime.RefreshPackagesAsync();
        Assert.IsEmpty(runtime.ActivePlugins);
        var repair = await Prepare(manager, Owner(repo), commit);
        Assert.IsTrue(repair.Entries.Single().BaselineUnavailable);
        Assert.AreEqual(3, repair.Entries.Single().Delta.Added);
        manager.Cancel(repair.Token);
        File.WriteAllText(module, "first");
        var extra = Path.Combine(package.PackageDirectory, "extra");
        File.WriteAllText(extra, "x");
        Assert.AreEqual(ExternalPluginAdmission.Modified, Entry().Admission);
        File.Delete(extra);
        var sibling = Directory.CreateDirectory(Path.Combine(package.Root.RootPath, "sibling"));
        Assert.AreEqual(ExternalPluginAdmission.Modified, Entry().Admission);
        sibling.Delete();
        await runtime.RefreshPackagesAsync();
        Assert.HasCount(2, runtime.ActivePlugins);
        repo.Configure(config + "\nbranch = \"main\"\n");
        await runtime.RefreshPackagesAsync();
        Assert.IsEmpty(runtime.ActivePlugins);
        Assert.AreEqual(ExternalPluginAdmission.ConfiguredRevisionChanged, Entry().Admission);
        repo.Configure(config);
        await runtime.RefreshPackagesAsync();
        Assert.HasCount(2, runtime.ActivePlugins);
        repo.Configure("");
        await runtime.RefreshPackagesAsync();
        Assert.IsEmpty(runtime.ActivePlugins);
        Assert.IsEmpty(runtime.GetInventory()!.Entries);
        Assert.IsEmpty(runtime.Registry.GetSnapshot());
    }

    [TestMethod]
    public async Task DisabledAndOtherProjectInstallsDoNotBuildOrDirtyTeamConfig()
    {
        using var repo = new ExternalPluginRepository();
        var commit = Commit(repo);
        repo.Configure("[plugins.tools]\nenabled = false\n");
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(Options(repo));
        using var manager = Manager(runtime);
        var disabled = await Install(manager, Owner(repo));
        Assert.AreEqual(ExternalPluginOutcome.Disabled, disabled.Outcome);
        Assert.IsNull(disabled.Build);
        var project = Directory.CreateDirectory(Path.Combine(repo.Profile, "other")).FullName;
        var store = Config(repo);
        var owner = store.LoadProjectPluginSources(project).Owner;
        store.SavePluginSources(owner, [new(Id, new(Url, commit: commit))]);
        owner = store.LoadProjectPluginSources(project).Owner;
        var team = await Install(manager, owner, commit);
        Assert.AreEqual(ExternalPluginOutcome.NotStarted, team.Outcome);
        Assert.IsNull(team.Build);
        Assert.AreEqual(owner, store.LoadProjectPluginSources(project).Owner);
        Assert.HasCount(2, new ExternalPluginApprovalStore(repo.Profile).Read());
        Assert.IsFalse(Directory.Exists(Path.Combine(repo.Profile, "cache", "plugins", "build")));
        Assert.IsEmpty(runtime.ActivePlugins);
        Assert.AreEqual(ExternalPluginOutcome.Forgotten, (await manager.ForgetApprovalAsync(owner, Id, default)).Outcome);
        Assert.AreEqual(owner, store.LoadProjectPluginSources(project).Owner);
        Assert.IsTrue(Directory.Exists(disabled.Runtime!.Package.PackageDirectory));
    }

    [TestMethod]
    public async Task DamagedOrFutureApprovalCannotStartPublishOrRevoke()
    {
        using var repo = new ExternalPluginRepository();
        Commit(repo);
        repo.Configure($"[plugin_sources.tools]\ngit = \"{Url}\"\n");
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(Options(repo));
        using var manager = Manager(runtime);
        var owner = Owner(repo);
        Assert.AreEqual(ExternalPluginAdmission.ApprovalRequired, runtime.GetInventory()!.Entries.Single().Admission);
        var root = Directory.CreateDirectory(Path.Combine(repo.Profile, "external-plugins"));
        var path = Path.Combine(root.FullName, "state.json");
        foreach (var text in new[] { "{", """{"schemaVersion":2,"approvals":[]}""" })
        {
            File.WriteAllText(path, text);
            Assert.AreEqual(ExternalPluginAdmission.DamagedState, runtime.GetInventory()!.Entries.Single().Admission);
            await Assert.ThrowsExactlyAsync<ExternalPluginException>(() => Prepare(manager, owner));
            Assert.AreEqual(ExternalPluginOutcome.RevocationIncomplete, (await manager.RemoveSourceAsync(owner, Id, default)).Outcome);
            Assert.AreEqual(owner, Owner(repo));
            Assert.AreEqual(text, File.ReadAllText(path));
        }
        Assert.IsEmpty(repo.Fetches);
        Assert.IsEmpty(runtime.ActivePlugins);
    }

    [TestMethod]
    public async Task ProductionAdmissionUsesOnlyHostIdentityAndRejectsMissingGeneration()
    {
        using var repo = new ExternalPluginRepository();
        Commit(repo);
        repo.Configure($"[plugin_sources.tools]\ngit = \"{Url}\"\n");
        var snapshot = await repo.Client.AcquireAsync(new(Url), default);
        var approval = await repo.ApproveAsync(Id, repo.Options.CreateGit(), snapshot);
        Assert.AreEqual(ExternalPluginAdmission.Verified, PluginInventory.Resolve(repo.Options).Entries.Single().Admission);
        Assert.AreEqual(ExternalPluginAdmission.ConfiguredRevisionChanged, PluginInventory.Resolve(Options(repo)).Entries.Single().Admission);
        Directory.Delete(ExternalPluginGenerations.Folder(repo.Profile, approval.Generation), true);
        Assert.AreEqual(ExternalPluginAdmission.Modified, PluginInventory.Resolve(repo.Options).Entries.Single().Admission);
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task PartialActivationAndFailingStartupReportTheSurvivingKey()
    {
        using var repo = new ExternalPluginRepository();
        Commit(repo, source: """
            using CodeAlta.Plugins.Abstractions;
            [Plugin("first")]
            public sealed class First : PluginBase
            {
                public override IEnumerable<PluginStartupContribution> GetStartupContributions()
                {
                    yield return Startup.Hook("test", static (_, _) => throw new InvalidOperationException("startup"));
                }
            }
            [Plugin("second")]
            public sealed class Second : PluginBase
            {
                public override ValueTask OnActivatedAsync(CancellationToken cancellationToken = default) => throw new InvalidOperationException("activation");
            }
            """);
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(Options(repo));
        using var manager = Manager(runtime);
        var result = await Install(manager, Owner(repo));
        Assert.AreEqual(ExternalPluginOutcome.RunningWithDiagnostics, result.Outcome, Describe(result));
        Assert.AreEqual("plugin:first", result.Runtime!.Plugins.Single().RuntimeKey);
        Assert.IsTrue(result.Diagnostics!.Any(d => d.Source == PluginRuntimeDiagnosticSource.Activation));
        Assert.IsTrue(result.Diagnostics!.Any(d => d.Source == PluginRuntimeDiagnosticSource.Callback));
        // A missing session and a confined session are NOT host-startup authorization.
        Assert.IsEmpty((await runtime.Adapter.RunStartupAsync(runtime.ActivePlugins, [])).Diagnostics);
        Assert.IsEmpty((await runtime.Adapter.RunStartupAsync(runtime.ActivePlugins, [], new() { SessionId = "boxed" })).Diagnostics);
    }

    [TestMethod]
    public async Task SafeModeAndReadOnlyHostsCannotStartAnInstallation()
    {
        using var repo = new ExternalPluginRepository();
        Commit(repo);
        await using var safe = new PluginRuntimeManager();
        await safe.StartAsync(Options(repo) with { SafeMode = true });
        using var installer = Manager(safe);
        var result = await Install(installer, Owner(repo));
        Assert.AreEqual(ExternalPluginOutcome.NotStarted, result.Outcome);
        Assert.IsNull(result.Build);
        Assert.IsEmpty(safe.ActivePlugins);
        await using var readOnly = new PluginRuntimeManager();
        await readOnly.StartAsync(Options(repo) with { SafeMode = true, ReadOnlyGlobalState = true });
        using var restricted = Manager(readOnly);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => Prepare(restricted, Owner(repo)));
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestMethod]
    public async Task ReviewsAreSingleUseAndBindingIncludesPolicyEpochDeadlineConfigTargetAndStagedBytes()
    {
        using var repo = new ExternalPluginRepository();
        Commit(repo);
        repo.Configure("[plugins.tools]\nenabled = false\n");
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(Options(repo));
        var epoch = 0;
        var authorized = true;
        var clock = new Clock();
        using var manager = new ExternalPluginManager(runtime, () => epoch, () => authorized, clock);
        var owner = Owner(repo);
        async Task Reject(Action change)
        {
            var preview = await Prepare(manager, owner);
            change();
            await Assert.ThrowsExactlyAsync<ExternalPluginException>(() => manager.ApplyConfirmedAsync(preview.Token, default));
            await Assert.ThrowsExactlyAsync<ExternalPluginException>(() => manager.ApplyConfirmedAsync(preview.Token, default));
            Assert.IsEmpty(new ExternalPluginApprovalStore(repo.Profile).Read());
        }

        await Reject(() => epoch++);
        await Reject(() => clock.Now = clock.Now.AddHours(1));
        await Reject(() => Commit(repo, "changed"));
        await Reject(() => File.AppendAllText(Directory.EnumerateFiles(Path.Combine(repo.Profile, "external-plugins", "staging"),
            "module.js", SearchOption.AllDirectories).Single(), "changed"));
        var denied = await Prepare(manager, owner);
        authorized = false;
        repo.ResetCounts();
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => manager.ApplyConfirmedAsync(denied.Token, default));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => manager.InspectAsync(new(Url), true, default));
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => manager.CheckUpdatesAsync(null, _ => true, default));
        Assert.IsEmpty(repo.Advertisements);
        authorized = true;
        await Reject(() => File.AppendAllText(owner.ConfigPath, "# concurrent edit\n"));
        Assert.IsTrue(File.ReadAllText(owner.ConfigPath).Contains("# concurrent edit", StringComparison.Ordinal));
        var installed = await Prepare(manager, Owner(repo));
        await manager.ApplyConfirmedAsync(installed.Token, default);
        await Assert.ThrowsExactlyAsync<ExternalPluginException>(() => manager.ApplyConfirmedAsync(installed.Token, default));
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task SimultaneousHostsHoldOldAssetsUntilRefreshAndForgetRevokesWithoutEditing()
    {
        using var repo = new ExternalPluginRepository();
        Commit(repo);
        repo.Configure("[plugins.tools]\nrequired = true\ncolor = \"blue\"\n");
        await using var a = new PluginRuntimeManager();
        await using var b = new PluginRuntimeManager();
        await a.StartAsync(Options(repo));
        using var manager = Manager(a);
        var original = await Install(manager, Owner(repo));
        await b.StartAsync(Options(repo));
        using var other = Manager(b);
        var root = original.Runtime!.Package.Root.RootPath;
        var owner = Owner(repo);
        Commit(repo, "second");
        var firstReview = await Prepare(manager, owner);
        var secondReview = await Prepare(other, owner);
        var installed = (await manager.ApplyConfirmedAsync(firstReview.Token, default)).Single();
        Assert.AreEqual(ExternalPluginOutcome.Running, installed.Outcome, Describe(installed));
        await Assert.ThrowsExactlyAsync<ExternalPluginException>(() => other.ApplyConfirmedAsync(secondReview.Token, default));
        Assert.AreEqual("first", File.ReadAllText(Path.Combine(root, Id, "assets", "module.js")));
        Assert.IsTrue(b.ActivePlugins.All(plugin => plugin.Origin == original.Runtime.Package.Origin));
        await b.RefreshPackagesAsync();
        Assert.IsFalse(Directory.Exists(root));
        Assert.HasCount(2, b.ActivePlugins);
        Assert.IsTrue(b.ActivePlugins.All(plugin => plugin.Origin == installed.Runtime!.Package.Origin));
        var forgotten = await manager.ForgetApprovalAsync(owner, Id, default);
        Assert.AreEqual(ExternalPluginOutcome.Forgotten, forgotten.Outcome);
        StringAssert.Contains(forgotten.Warning!, "Required");
        Assert.AreEqual(owner, Owner(repo));
        Assert.IsEmpty(a.ActivePlugins);
        Assert.AreEqual(ExternalPluginAdmission.ApprovalRequired, a.GetInventory()!.Entries.Single().Admission);
        Assert.IsTrue(Directory.Exists(installed.Runtime!.Package.PackageDirectory));
        await b.RefreshPackagesAsync();
        Assert.IsEmpty(b.ActivePlugins);
        Assert.IsFalse(Directory.Exists(installed.Runtime.Package.PackageDirectory));
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task DisableRetainsTrustAndRemovePreservesSettingsAndWarnsAboutShadowedFallback()
    {
        using var repo = new ExternalPluginRepository();
        Commit(repo);
        var parent = Directory.CreateDirectory(Path.Combine(repo.Profile, "parent")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(parent, "child")).FullName;
        var local = Directory.CreateDirectory(Path.Combine(parent, ".alta", "plugins", Id)).FullName;
        var file = Path.Combine(local, "plugin.cs");
        File.WriteAllText(file, "// ancestor");
        var directory = Directory.CreateDirectory(Path.Combine(project, ".alta")).FullName;
        var path = Path.Combine(directory, "config.toml");
        File.WriteAllText(path, "[plugins.tools]\nrequired = true\ncolor = \"blue\"\nenabled = false\n");
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(Options(repo) with { ProjectContext = new() { ProjectPath = project, InheritedRoots = [parent] } });
        using var manager = Manager(runtime);
        PluginSourceOwner Current() => Config(repo).LoadProjectPluginSources(project).Owner;
        var install = await Install(manager, Current());
        Assert.AreEqual(ExternalPluginOutcome.Disabled, install.Outcome);
        Assert.IsNotNull(Config(repo).LoadProjectPluginSources(project).Declarations.Single().Spec!.Commit);
        var disabled = File.ReadAllText(path);
        File.WriteAllText(path, disabled.Replace("enabled = false", "enabled = true", StringComparison.Ordinal));
        await runtime.RefreshPackagesAsync();
        Assert.HasCount(2, runtime.ActivePlugins);
        File.WriteAllText(path, disabled);
        await runtime.RefreshPackagesAsync();
        Assert.IsEmpty(runtime.ActivePlugins);
        Assert.AreEqual(ExternalPluginAdmission.Verified, runtime.GetInventory()!.Entries.Single().Admission);
        Assert.IsTrue(Directory.Exists(install.Runtime!.Package.PackageDirectory));
        var result = await manager.RemoveSourceAsync(Current(), Id, default);
        Assert.AreEqual(ExternalPluginOutcome.Removed, result.Outcome);
        StringAssert.Contains(result.Warning!, "shadowed");
        StringAssert.Contains(result.Warning!, "Required");
        StringAssert.Contains(File.ReadAllText(path), "color = \"blue\"");
        Assert.AreEqual("// ancestor", File.ReadAllText(file));
        Assert.IsTrue(runtime.GetInventory()!.Entries.Single().Root.Inherited);
        Assert.IsEmpty(new ExternalPluginApprovalStore(repo.Profile).Read());
        Assert.IsFalse(Directory.Exists(install.Runtime.Package.PackageDirectory));
    }

    [TestMethod]
    public async Task PublicationNeverClaimsAnExistingDestinationForCleanup()
    {
        using var repo = new ExternalPluginRepository();
        Commit(repo);
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(Options(repo));
        using var manager = Manager(runtime);
        var review = await Prepare(manager, Owner(repo));
        var staging = Directory.EnumerateDirectories(Path.Combine(repo.Profile, "external-plugins", "staging")).Single();
        var generation = Path.GetFileName(Directory.EnumerateDirectories(staging).Single());
        var root = Directory.CreateDirectory(ExternalPluginGenerations.Folder(repo.Profile, generation)).FullName;
        var file = Path.Combine(root, "unrelated.txt");
        File.WriteAllText(file, "keep");
        await Assert.ThrowsExactlyAsync<ExternalPluginException>(() => manager.ApplyConfirmedAsync(review.Token, default));
        ExternalPluginGenerations.CollectDeferred(repo.Profile);
        Assert.AreEqual("keep", File.ReadAllText(file));
        Assert.IsEmpty(new ExternalPluginApprovalStore(repo.Profile).Read());
    }

    [TestMethod]
    public async Task InterruptionBetweenWritesBlocksOldTrustAndRequiresExplicitRepairOrRemovalRetry()
    {
        using var repo = new ExternalPluginRepository();
        var first = Commit(repo);
        repo.Configure("[plugins.tools]\nenabled = false\n");
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(Options(repo));
        using var manager = Manager(runtime);
        await Install(manager, Owner(repo), first);
        var before = File.ReadAllText(Owner(repo).ConfigPath);
        using var crashing = new ExternalPluginManager(runtime, () => 1, () => true)
        {
            AfterConfigWrite = () => throw new IOException("injected crash"),
        };
        var second = Commit(repo, "new");
        var result = await Install(crashing, Owner(repo), second);
        Assert.AreEqual(ExternalPluginOutcome.Interrupted, result.Outcome);
        Assert.AreEqual(first, new ExternalPluginApprovalStore(repo.Profile).Read().Values.Single().Commit);
        Assert.AreEqual(second, repo.Declaration(Id).Spec!.Commit);
        Assert.AreEqual(ExternalPluginAdmission.Interrupted, runtime.GetInventory()!.Entries.Single().Admission);
        var after = File.ReadAllText(Owner(repo).ConfigPath);
        repo.Configure(before);
        Assert.AreEqual(ExternalPluginAdmission.Interrupted, runtime.GetInventory()!.Entries.Single().Admission);
        repo.Configure(after);
        var owner = Owner(repo);
        Assert.AreEqual(ExternalPluginOutcome.Disabled, (await Install(manager, owner, second)).Outcome);
        Assert.AreEqual(owner, Owner(repo));
        Assert.AreEqual(ExternalPluginAdmission.Verified, runtime.GetInventory()!.Entries.Single().Admission);
        Assert.AreEqual(ExternalPluginOutcome.RevocationIncomplete, (await crashing.RemoveSourceAsync(owner, Id, default)).Outcome);
        Assert.IsEmpty(runtime.GetInventory()!.Entries);
        Assert.AreEqual(ExternalPluginOutcome.Removed, (await manager.RemoveSourceAsync(Owner(repo), Id, default)).Outcome);
        Assert.IsEmpty(new ExternalPluginApprovalStore(repo.Profile).Read());
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task CancellationBeforePublicationApprovesNothingButAfterConfigFinishesActivation()
    {
        using var repo = new ExternalPluginRepository();
        Commit(repo);
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(Options(repo));
        using var cancel = new CancellationTokenSource();
        using var manager = new ExternalPluginManager(runtime, () => 1, () =>
        {
            var directory = Path.Combine(repo.Profile, "cache", "plugins", "build");
            if (Directory.Exists(directory) && Directory.EnumerateFiles(directory, "manifest.json", SearchOption.AllDirectories).Any())
                cancel.Cancel();
            return true;
        });
        var owner = Owner(repo);
        var preview = await Prepare(manager, owner);
        await Assert.ThrowsAsync<OperationCanceledException>(() => manager.ApplyConfirmedAsync(preview.Token, cancel.Token));
        Assert.AreEqual(owner, Owner(repo));
        Assert.IsEmpty(runtime.ActivePlugins);
        Assert.IsEmpty(new ExternalPluginApprovalStore(repo.Profile).Read());
        using var after = new CancellationTokenSource();
        using var publishing = new ExternalPluginManager(runtime, () => 1, () => true) { AfterConfigWrite = after.Cancel };
        var confirmed = await Prepare(publishing, owner);
        var result = (await publishing.ApplyConfirmedAsync(confirmed.Token, after.Token)).Single();
        Assert.IsTrue(after.IsCancellationRequested);
        Assert.AreEqual(ExternalPluginOutcome.Running, result.Outcome, Describe(result));
        Assert.HasCount(2, runtime.ActivePlugins);
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task BatchPersistsOnlySuccessfulSelectionsInOneConfigChangeAndReportsEachEntry()
    {
        using var repo = new ExternalPluginRepository();
        repo.Write("good/plugin.cs", Plugin);
        repo.Write("good/helper.cs", "internal static class Helper { public const string Name = \"good\"; }");
        repo.Write("bad/plugin.cs", "#error bad");
        repo.Commit();
        await using var runtime = new PluginRuntimeManager();
        await runtime.StartAsync(Options(repo));
        var writes = 0;
        using var manager = new ExternalPluginManager(runtime, () => 1, () => true) { AfterConfigWrite = () => writes++ };
        var preview = await manager.PrepareAsync(Owner(repo), [new("bad", new(Url, "bad")), new(Id, new(Url, "good"))], default);
        var results = await manager.ApplyConfirmedAsync(preview.Token, default);
        Assert.AreEqual(ExternalPluginOutcome.BuildFailed, results[0].Outcome);
        Assert.AreEqual(ExternalPluginOutcome.Running, results[1].Outcome, Describe(results[1]));
        Assert.AreEqual(1, writes);
        Assert.AreEqual(Id, Config(repo).LoadGlobalPluginSources().Declarations.Single().PackageId);
        Assert.HasCount(1, new ExternalPluginApprovalStore(repo.Profile).Read());
        var report = Directory.EnumerateFiles(Path.Combine(repo.Profile, "external-plugins", "outcomes")).Single();
        Assert.HasCount(2, JsonNode.Parse(File.ReadAllText(report))!.AsArray());
    }
}
