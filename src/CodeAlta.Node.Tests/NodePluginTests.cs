using CodeAlta.Agent;
using CodeAlta.Agent.Harness;
using CodeAlta.Catalog;
using CodeAlta.Fleet.Client;
using CodeAlta.Fleet.Identity;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Hosting;
using CodeAlta.LiveTool;
using CodeAlta.Node.Plugins;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Plugins;

namespace CodeAlta.Node.Tests;

/// <summary>
/// Plugins on CodeAlta Node (#720): agent-side <see cref="AltaPluginWorkshop"/> for unrestricted sessions (with sandbox
/// boundaries kept intact), <c>control.plugins.*</c> Fleet Node API, <see cref="NodePlugins"/>, and <c>altanode plugins</c> CLI.
/// </summary>
[TestClass]
public sealed class NodePluginTests
{
    private static readonly TimeSpan Patience = TestTime.Seconds(30);
    private static readonly TimeSpan BuildPatience = TestTime.Seconds(120);

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task UnrestrictedSession_HasPluginWorkshopCommands_WithoutOpenOrGitReview()
    {
        var token = TestContext.CancellationToken;
        using var root = new NodeTestRoot();
        await using var node = await NodeHost.StartAsync(root.Options() with { StartPlugins = true, SandboxByDefault = false }, token);

        var help = await node.Alta.InvokeAsync(["plugin", "--help"], caller: AltaCallerIdentity.Cli, cancellationToken: token);
        Assert.AreEqual(AltaExitCodes.Success, help.ExitCode, help.Transcript);
        foreach (var expected in new[] { "list", "status", "api", "create", "build", "reload", "refresh" })
            StringAssert.Contains(help.Stdout, expected, help.Stdout);
        Assert.IsFalse(help.Stdout.Contains("\n  open ", StringComparison.Ordinal), "A headless node has no code editor: " + help.Stdout);
        Assert.IsFalse(help.Stdout.Contains("\n  inspect ", StringComparison.Ordinal), "A headless node has no interactive Git review: " + help.Stdout);
        Assert.IsFalse(help.Stdout.Contains("\n  upgrade ", StringComparison.Ordinal), "A headless node has no interactive Git review: " + help.Stdout);
    }

    [TestMethod]
    public async Task NodeWithoutPlugins_DoesNotRegisterPluginWorkshop()
    {
        var token = TestContext.CancellationToken;
        using var root = new NodeTestRoot();
        await using var node = await NodeHost.StartAsync(root.Options() with { StartPlugins = false, SandboxByDefault = false }, token);

        var help = await node.Alta.InvokeAsync(["plugin", "--help"], caller: AltaCallerIdentity.Cli, cancellationToken: token);
        Assert.AreEqual(AltaExitCodes.Success, help.ExitCode, help.Transcript);
        StringAssert.Contains(help.Stdout, "list");
        Assert.IsFalse(help.Stdout.Contains("\n  build ", StringComparison.Ordinal), help.Stdout);
        Assert.IsFalse(help.Stdout.Contains("\n  reload ", StringComparison.Ordinal), help.Stdout);
        Assert.IsFalse(help.Stdout.Contains("\n  create ", StringComparison.Ordinal), help.Stdout);
        var plugins = new NodePlugins(node.Host);
        var listing = await plugins.ListAsync(token);
        Assert.IsFalse(listing.Started);
        Assert.IsTrue(listing.Plugins.All(item => !item.CanToggle && !item.CanBuild));
        var error = await Assert.ThrowsExactlyAsync<FleetException>(() => plugins.SetEnabledAsync("jira", false, token));
        Assert.AreEqual(FleetNodeErrorCodes.PluginsUnavailable, error.Error.Code);
    }

    [TestMethod]
    public async Task SandboxedSession_CannotSeeOrRunPluginWorkshopCommands_AndGetsClearGuidance()
    {
        var token = TestContext.CancellationToken;
        using var root = new NodeTestRoot();
        var provider = new ScriptedNodeProvider();
        await using var node = await NodeHost.StartAsync(root.Options() with
        {
            StartPlugins = true,
            SandboxByDefault = true,
            ConfigureModelProviders = provider.Register,
        }, token);
        var session = await node.Host.Commands.CreateDraftSessionAsync(node.Host.CurrentProject, provider.Descriptor, "Sandboxed");

        var caller = new AltaCallerIdentity { Kind = "agent", SourceSessionId = session.SessionId, SourceProjectId = node.Host.CurrentProject.Id };
        var help = await node.Alta.InvokeAsync(["plugin", "--help"], caller: caller, cancellationToken: token);
        Assert.AreEqual(AltaExitCodes.Success, help.ExitCode, help.Transcript);
        StringAssert.Contains(help.Stdout, "list");
        StringAssert.Contains(help.Stdout, "sandboxed");
        Assert.IsFalse(help.Stdout.Contains("\n  build ", StringComparison.Ordinal), "Sandboxed sessions must not see build: " + help.Stdout);
        Assert.IsFalse(help.Stdout.Contains("\n  reload ", StringComparison.Ordinal), "Sandboxed sessions must not see reload: " + help.Stdout);
        Assert.IsFalse(help.Stdout.Contains("\n  create ", StringComparison.Ordinal), "Sandboxed sessions must not see create: " + help.Stdout);

        Assert.IsFalse(help.Stdout.Contains("\n  refresh ", StringComparison.Ordinal), help.Stdout);
        await AssertWorkshopDeniedAsync(node, caller, null, token);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ReviewedOrShellDisabledNodeSession_CannotRunWorkshopCommands(bool reviewed)
    {
        var token = TestContext.CancellationToken;
        using var root = new NodeTestRoot();
        var provider = new ScriptedNodeProvider();
        await using var node = await NodeHost.StartAsync(root.Options() with
        {
            StartPlugins = true, SandboxByDefault = false, ConfigureModelProviders = provider.Register,
        }, token);
        if (reviewed) FleetSessionDefaults.Write(node.Host.CatalogOptions.FleetRoot, new FleetSessionDefaultsInfo(SessionPermissionModes.Ask));
        else new CodeAltaConfigStore(node.Host.CatalogOptions).SaveGlobalDisabledTools(["shell_command"]);
        var session = await node.Host.Commands.CreateDraftSessionAsync(node.Host.CurrentProject, provider.Descriptor, "Reviewed");
        var caller = new AltaCallerIdentity { Kind = "agent", SourceSessionId = session.SessionId, SourceProjectId = node.Host.CurrentProject.Id };
        await AssertWorkshopDeniedAsync(node, caller, reviewed ? "plugin.buildDenied" : "plugin.shellDisabled", token);
    }

    private static async Task AssertWorkshopDeniedAsync(NodeHost node, AltaCallerIdentity caller, string? code, CancellationToken token)
    {
        foreach (var verb in new[] { "build", "reload", "refresh", "create" })
        {
            string[] args = verb == "refresh" ? ["plugin", verb] : ["plugin", verb, "notes"];
            var result = await node.Alta.InvokeAsync(args, caller: caller, cancellationToken: token);
            Assert.AreNotEqual(AltaExitCodes.Success, result.ExitCode, verb);
            if (code is not null) StringAssert.Contains(result.Stdout + result.Stderr, code);
        }
    }

    [TestMethod]
    public async Task RunningProviderRefusesDisableAndKeepsItsConfiguration()
    {
        var token = TestContext.CancellationToken;
        using var root = new NodeTestRoot();
        var provider = new ScriptedNodeProvider();
        await using var node = await NodeHost.StartAsync(root.Options() with
        {
            StartPlugins = true, SandboxByDefault = false, ConfigureModelProviders = provider.Register,
        }, token);
        var config = node.Host.CatalogOptions.ConfigPath;
        const string original = "[providers.scripted]\ntype = \"codex-cli\"\n";
        File.WriteAllText(config, original);
        // Keep the scripted turn in the host, and associate its key with a real plugin contribution for the stop check.
        await using var endpoints = new LoopbackHarnessToolEndpoints();
        var types = new PluginModelProviderTypes(endpoints);
        types.Attach(node.Host.PluginRuntime.GetModelProviderTypes);
        types.RegisterOrReplace(new ModelProviderRegistry(), new CodeAltaConfigStore(node.Host.CatalogOptions), root.DataRoot, includeDisabled: false);
        var plugins = new NodePlugins(node.Host, types);
        await using var fleet = NodeFleet.Start(node, new NodeListenOptions { Port = 0 }, "test-node", "1.0.0");
        var (client, identity) = await PairClientAsync(root, fleet, "manager", true, token);
        using (identity)
        await using (client)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.Turns.Enqueue(ScriptedNodeProvider.WaitThenReply(gate.Task, "Done.", started));
            var session = await client.CreateSessionAsync(new FleetCreateSessionParams(Title: "Active"), "create", token);
            try
            {
                await client.SendAsync(session.SessionId, "Wait", retryKey: "send", cancellationToken: token);
                await started.Task.WithinAsync(Patience, token);
                var refused = await Assert.ThrowsExactlyAsync<FleetException>(() => plugins.SetEnabledAsync("codex-cli", false, token));
                Assert.AreEqual(FleetNodeErrorCodes.PluginRunning, refused.Error.Code);
                Assert.AreEqual(original, File.ReadAllText(config));
            }
            finally { gate.TrySetResult(); }
        }
    }

    [TestMethod]
    public async Task AmbiguousAndUnverifiedPluginsAndCorruptConfigAreReadOnly()
    {
        var token = TestContext.CancellationToken;
        using var root = new NodeTestRoot();
        var config = Path.Combine(root.DataRoot, "config.toml");
        File.WriteAllText(config, "[plugin_sources.ext]\ngit = \"https://example.org/org/ext\"\n[plugins.jira]\nenabled = false\n");
        foreach (var id in new[] { "ext", "jira" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(root.DataRoot, "plugins", id));
            File.WriteAllText(Path.Combine(directory.FullName, "plugin.cs"), "invalid source");
            var (code, _, _) = await RunCliAsync(["plugins", "enable", id, "--data-root", root.DataRoot], token);
            Assert.AreEqual(NodeExitCodes.Failure, code, id);
        }

        await using var node = await NodeHost.StartAsync(root.Options() with { StartPlugins = true }, token);
        var plugins = new NodePlugins(node.Host);
        var listed = await plugins.ListAsync(token);
        Assert.IsTrue(listed.Plugins.Where(item => item.Id == "jira").All(item => !item.CanToggle));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => plugins.SetEnabledAsync("jira", true, token));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => plugins.SetEnabledAsync("ext", true, token));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => plugins.ReloadAsync("ext", false, token));
        Assert.IsFalse((await plugins.RefreshAsync(token)).Changes.Any(item => item.Id == "ext"));
        const string malformed = "[plugins.";
        File.WriteAllText(config, malformed);
        Assert.IsNotNull((await plugins.ListAsync(token)).Problems);
        await Assert.ThrowsExactlyAsync<FleetException>(() => plugins.SetEnabledAsync("jira", false, token));
        await Assert.ThrowsExactlyAsync<FleetException>(() => plugins.RefreshAsync(token));
        Assert.AreEqual(malformed, File.ReadAllText(config));
    }

    [TestMethod]
    public async Task GlobalAndProjectClaimsNeverSelectEachOtherById()
    {
        var token = TestContext.CancellationToken;
        using var root = new NodeTestRoot();
        var local = Directory.CreateDirectory(Path.Combine(root.DataRoot, "plugins", "same"));
        File.WriteAllText(Path.Combine(local.FullName, "plugin.cs"), "invalid source");
        File.WriteAllText(Path.Combine(root.DataRoot, "config.toml"), "[plugins.same]\nenabled = false\n");
        var project = Directory.CreateDirectory(Path.Combine(root.ProjectRoot, ".alta"));
        File.WriteAllText(Path.Combine(project.FullName, "config.toml"), "[plugin_sources.same]\ngit = \"https://example.org/org/same\"\n");
        await using var node = await NodeHost.StartAsync(root.Options() with { StartPlugins = true }, token);
        var plugins = new NodePlugins(node.Host);
        var matches = (await plugins.ListAsync(token)).Plugins.Where(item => item.Id == "same").ToArray();
        Assert.HasCount(2, matches);
        Assert.IsTrue(matches.All(item => !item.CanToggle && !item.CanBuild));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => plugins.SetEnabledAsync("same", true, token));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => plugins.BuildAsync("same", true, token));
        await Assert.ThrowsExactlyAsync<NotSupportedException>(() => plugins.ReloadAsync("same", true, token));
    }

    [TestMethod]
    public async Task DisabledSourceIsNotBuiltAndAnUnlisteningNodeCannotBeChangedOffline()
    {
        var token = TestContext.CancellationToken;
        using var root = new NodeTestRoot();
        var directory = Directory.CreateDirectory(Path.Combine(root.DataRoot, "plugins", "disabled"));
        File.WriteAllText(Path.Combine(directory.FullName, "plugin.cs"), "invalid source");
        var config = Path.Combine(root.DataRoot, "config.toml");
        const string original = "[plugins.disabled]\nenabled = false\n";
        File.WriteAllText(config, original);
        await using var node = await NodeHost.StartAsync(root.Options() with { StartPlugins = true }, token);
        var plugins = new NodePlugins(node.Host);
        Assert.AreEqual("disabled", (await plugins.BuildAsync("disabled", true, token)).Change);
        Assert.AreEqual("disabled", (await plugins.ReloadAsync("disabled", true, token)).Change);
        Assert.IsEmpty((await plugins.RefreshAsync(token)).Changes);
        Assert.IsNull(node.Host.PluginRuntime.GetPackages().Single().Build);
        var (code, _, _) = await RunCliAsync(["plugins", "enable", "disabled", "--data-root", root.DataRoot], token);
        Assert.AreEqual(NodeExitCodes.Failure, code);
        Assert.AreEqual(original, File.ReadAllText(config));
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task UnrestrictedNodeSession_CreatesBuildsAndReloadsGlobalSourcePlugin()
    {
        var token = TestContext.CancellationToken;
        using var root = new NodeTestRoot();
        await using var node = await NodeHost.StartAsync(root.Options() with { StartPlugins = true, SandboxByDefault = false }, token);

        // Create a global starter plugin via the node's alta plugin workshop.
        var created = await node.Alta.InvokeAsync(["plugin", "create", "hello-node", "--description", "Node test plugin."],
            caller: AltaCallerIdentity.Cli, cancellationToken: token);
        SkipWithoutFileBuilds(node.Host.PluginRuntime);
        Assert.AreEqual(AltaExitCodes.Success, created.ExitCode, created.Transcript);
        StringAssert.Contains(created.Stdout, "\"type\":\"alta.plugin.created\"");
        StringAssert.Contains(created.Stdout, "\"state\":\"running\"", "Starter scaffolded on Node declares headless frontend support and starts immediately: " + created.Stdout);

        var pluginFile = Path.Combine(root.DataRoot, "plugins", "hello-node", "plugin.cs");
        Assert.IsTrue(File.Exists(pluginFile));
        StringAssert.Contains(File.ReadAllText(pluginFile), "PluginFrontends.Cli");

        // Break the source: build fails with diagnostics, while the previous version stays running.
        File.WriteAllText(pluginFile, "this is not valid C#");
        var broken = await node.Alta.InvokeAsync(["plugin", "build", "hello-node"], caller: AltaCallerIdentity.Cli, cancellationToken: token);
        Assert.AreEqual(AltaExitCodes.Failure, broken.ExitCode, broken.Transcript);
        StringAssert.Contains(broken.Stdout, "\"type\":\"alta.plugin.build\"");
        StringAssert.Contains(broken.Stdout, "\"succeeded\":false");

        // Fix the source with a node-compatible plugin and reload.
        File.WriteAllText(pluginFile, ValidNodePluginSource("hello-node", "v2"));
        var reloaded = await node.Alta.InvokeAsync(["plugin", "reload", "hello-node"], caller: AltaCallerIdentity.Cli, cancellationToken: token);
        Assert.AreEqual(AltaExitCodes.Success, reloaded.ExitCode, reloaded.Transcript);
        StringAssert.Contains(reloaded.Stdout, "\"change\":\"reloaded\"");
        StringAssert.Contains(reloaded.Stdout, "\"state\":\"running\"");
    }

    [TestMethod]
    public async Task ControlPlugins_EnforcesPermissions_ReportsGitAndUnsupported_AndTogglesBuiltIns()
    {
        var token = TestContext.CancellationToken;
        using var root = new NodeTestRoot();
        // Add an unapproved Git plugin declaration in global config.toml before starting the node.
        File.WriteAllText(Path.Combine(root.DataRoot, "config.toml"), """
            [plugin_sources.ext-demo]
            git = "https://example.org/org/ext-demo"
            """);

        await using var node = await NodeHost.StartAsync(root.Options() with { StartPlugins = true, SandboxByDefault = false }, token);
        await using var fleet = NodeFleet.Start(node, new NodeListenOptions { Port = 0 }, "test-node", "1.0.0");

        // 1. Non-manager paired device is refused both reads and writes.
        var (viewer, viewerId) = await PairClientAsync(root, fleet, "viewer", manage: false, token);
        using (viewerId)
        await using (viewer)
        {
            var denied = await Assert.ThrowsExactlyAsync<FleetException>(() => viewer.ListPluginsAsync(token));
            Assert.AreEqual(FleetErrorCodes.Forbidden, denied.Error.Code);
            var deniedEnable = await Assert.ThrowsExactlyAsync<FleetException>(() => viewer.SetPluginEnabledAsync("jira", false, token));
            Assert.AreEqual(FleetErrorCodes.Forbidden, deniedEnable.Error.Code);
        }

        // 2. Directly paired manager inspects plugins, sees Git approval_required, and toggles built-ins live.
        var (manager, managerId) = await PairClientAsync(root, fleet, "manager", manage: true, token);
        using (managerId)
        await using (manager)
        {
            var list = await manager.ListPluginsAsync(token);
            Assert.IsTrue(list.Started);
            var git = list.Plugins.Single(static plugin => plugin.Id == "ext-demo");
            Assert.AreEqual("git", git.Origin);
            Assert.AreEqual("approval_required", git.State);
            Assert.IsFalse(git.CanBuild);
            Assert.IsFalse(git.CanToggle);
            StringAssert.Contains(git.Detail, "interactive verification");

            // Cannot bypass interactive verification for unapproved Git plugin.
            var gitEnable = await Assert.ThrowsExactlyAsync<FleetException>(() => manager.SetPluginEnabledAsync("ext-demo", true, token));
            Assert.AreEqual(FleetNodeErrorCodes.PluginReadOnly, gitEnable.Error.Code);
            var gitBuild = await Assert.ThrowsExactlyAsync<FleetException>(() => manager.BuildPluginAsync("ext-demo", false, token));
            Assert.AreEqual(FleetNodeErrorCodes.PluginReadOnly, gitBuild.Error.Code);
            var gitReload = await Assert.ThrowsExactlyAsync<FleetException>(() => manager.ReloadPluginAsync("ext-demo", false, token));
            Assert.AreEqual(FleetNodeErrorCodes.PluginReadOnly, gitReload.Error.Code);

            // Built-in plugin cannot be built from source, unknown plugin returns PluginNotFound, invalid id returns InvalidParams.
            var builtInBuild = await Assert.ThrowsExactlyAsync<FleetException>(() => manager.BuildPluginAsync("jira", false, token));
            Assert.AreEqual(FleetNodeErrorCodes.PluginReadOnly, builtInBuild.Error.Code);
            var missing = await Assert.ThrowsExactlyAsync<FleetException>(() => manager.ReloadPluginAsync("does-not-exist", false, token));
            Assert.AreEqual(FleetNodeErrorCodes.PluginNotFound, missing.Error.Code);
            var invalid = await Assert.ThrowsExactlyAsync<FleetException>(() => manager.SetPluginEnabledAsync("../bad", true, token));
            Assert.AreEqual(FleetErrorCodes.InvalidParams, invalid.Error.Code);

            // Toggle built-in jira off and back on live.
            var jiraBefore = list.Plugins.Single(static plugin => plugin.Id == "jira");
            Assert.IsTrue(jiraBefore.Enabled);
            Assert.AreEqual("running", jiraBefore.State);

            var disabled = await manager.SetPluginEnabledAsync("jira", false, token);
            Assert.AreEqual("stopped", disabled.Change);
            Assert.IsFalse(disabled.Plugin.Enabled);
            Assert.AreEqual("disabled", disabled.Plugin.State);

            var enabled = await manager.SetPluginEnabledAsync("jira", true, token);
            Assert.AreEqual("started", enabled.Change);
            Assert.IsTrue(enabled.Plugin.Enabled);
            Assert.AreEqual("running", enabled.Plugin.State);

            // Shared machine must refuse enabling mobile via control.plugins.enable too.
            await manager.SetPeopleAsync(new FleetNodePeopleChange("person-1", ["view"]), token);
            var mobileRefused = await Assert.ThrowsExactlyAsync<FleetException>(() => manager.SetPluginEnabledAsync("mobile", true, token));
            Assert.AreEqual(FleetNodeErrorCodes.PolicyRefused, mobileRefused.Error.Code);
        }
    }

    [TestMethod]
    public async Task CliPlugins_WorksOfflineForListAndToggle_AndValidatesUsage()
    {
        var token = TestContext.CancellationToken;
        using var root = new NodeTestRoot();
        var pluginDir = Directory.CreateDirectory(Path.Combine(root.DataRoot, "plugins", "my-tool")).FullName;
        File.WriteAllText(Path.Combine(pluginDir, "plugin.cs"), ValidNodePluginSource("my-tool", "v1"));

        File.WriteAllText(Path.Combine(pluginDir, "README.md"), "# Private notes outside plugin metadata");
        var (code, output, error) = await RunCliAsync(["plugins", "--data-root", root.DataRoot], token);
        Assert.AreEqual(NodeExitCodes.Success, code, error);
        StringAssert.Contains(output, "my-tool");
        Assert.IsFalse(output.Contains("Private notes", StringComparison.Ordinal));
        StringAssert.Contains(output, "local");
        StringAssert.Contains(output, "jira");
        StringAssert.Contains(output, "no node that listens runs on this profile");

        (code, output, error) = await RunCliAsync(["plugins", "disable", "my-tool", "--data-root", root.DataRoot], token);
        Assert.AreEqual(NodeExitCodes.Success, code, error);
        StringAssert.Contains(output, "disabled in config.toml");

        (code, output, error) = await RunCliAsync(["plugins", "enable", "my-tool", "--data-root", root.DataRoot], token);
        Assert.AreEqual(NodeExitCodes.Success, code, error);
        StringAssert.Contains(output, "enabled in config.toml");

        // Build/reload/refresh require a running node.
        (code, _, error) = await RunCliAsync(["plugins", "build", "my-tool", "--data-root", root.DataRoot], token);
        Assert.AreEqual(NodeExitCodes.Failure, code);
        StringAssert.Contains(error, "no node runs on this profile");

        // Invalid usage returns exit code 2.
        (code, _, error) = await RunCliAsync(["plugins", "unknown-verb", "--data-root", root.DataRoot], token);
        Assert.AreEqual(NodeExitCodes.InvalidUsage, code);
        (code, _, error) = await RunCliAsync(["plugins", "list", "--force", "--data-root", root.DataRoot], token);
        Assert.AreEqual(NodeExitCodes.InvalidUsage, code);
        (code, _, error) = await RunCliAsync(["plugins", "build", "--data-root", root.DataRoot], token);
        Assert.AreEqual(NodeExitCodes.InvalidUsage, code);
    }

    [TestMethod]
    [TestCategory("RequiresDotNet10FileBuild")]
    public async Task CliPlugins_LiveBuildReloadRefresh_AndUnsupportedFrontendDetection()
    {
        var token = TestContext.CancellationToken;
        using var root = new NodeTestRoot();

        // Write a UI-only plugin (default Frontends = All, not Node/Cli) and a broken local plugin.
        var uiDir = Directory.CreateDirectory(Path.Combine(root.DataRoot, "plugins", "ui-only")).FullName;
        File.WriteAllText(Path.Combine(uiDir, "plugin.cs"), """
            using CodeAlta.Plugins.Abstractions;

            [Plugin("ui-only", DisplayName = "UI Only")]
            public sealed class UiOnlyPlugin : PluginBase { }
            """);

        var brokenDir = Directory.CreateDirectory(Path.Combine(root.DataRoot, "plugins", "demo-node")).FullName;
        var brokenFile = Path.Combine(brokenDir, "plugin.cs");
        File.WriteAllText(brokenFile, "broken C# syntax");

        var started = new TaskCompletionSource<(NodeHost Host, Action Stop)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runError = new CapturingWriter();
        var app = new NodeApplication(new CapturingWriter(), runError)
        {
            InitializeLogging = false,
            ConfigureHost = options => root.Isolate(options) with { StartPlugins = true, SandboxByDefault = false },
            Started = (host, stop) => started.TrySetResult((host, stop)),
        };
        var running = app.RunAsync(["run", "--data-root", root.DataRoot, "--port", "0", "--name", "test-node"]);
        var (nodeHost, stop) = await started.Task.WithinAsync(BuildPatience, token);
        try
        {
            SkipWithoutFileBuilds(nodeHost.Host.PluginRuntime);

            // List shows ui-only as unsupported and demo-node as failed with compiler errors.
            var (code, output, error) = await RunCliAsync(["plugins", "list", "--data-root", root.DataRoot], token);
            Assert.AreEqual(NodeExitCodes.Success, code, error);
            StringAssert.Contains(output, "ui-only");
            StringAssert.Contains(output, "unsupported");
            StringAssert.Contains(output, "PluginFrontends.Node");
            StringAssert.Contains(output, "demo-node");
            StringAssert.Contains(output, "failed");

            // Build fails on broken source and prints compiler error.
            (code, output, error) = await RunCliAsync(["plugins", "build", "demo-node", "--data-root", root.DataRoot], token);
            Assert.AreEqual(NodeExitCodes.Failure, code, output);
            StringAssert.Contains(error, "build_failed");

            // Fix source, build succeeds, then reload starts it.
            File.WriteAllText(brokenFile, ValidNodePluginSource("demo-node", "v1"));
            (code, output, error) = await RunCliAsync(["plugins", "build", "demo-node", "--data-root", root.DataRoot], token);
            Assert.AreEqual(NodeExitCodes.Success, code, error);
            StringAssert.Contains(output, "built");

            (code, output, error) = await RunCliAsync(["plugins", "reload", "demo-node", "--data-root", root.DataRoot], token);
            Assert.AreEqual(NodeExitCodes.Success, code, error);
            StringAssert.Contains(output, "started (running)");

            // Update source and refresh picks it up live.
            File.WriteAllText(brokenFile, ValidNodePluginSource("demo-node", "v2"));
            (code, output, error) = await RunCliAsync(["plugins", "refresh", "--data-root", root.DataRoot], token);
            Assert.AreEqual(NodeExitCodes.Success, code, error);
            StringAssert.Contains(output, "demo-node (global): reloaded (running)");
        }
        finally
        {
            stop();
        }

        Assert.AreEqual(NodeExitCodes.Success, await running.WithinAsync(Patience, token), runError.Text);
    }

    private static string ValidNodePluginSource(string id, string version) => $$"""
        using CodeAlta.Plugins.Abstractions;

        [Plugin("{{id}}", DisplayName = "Demo Node", Description = "Test plugin {{version}}.", Version = "1.0.0", Frontends = PluginFrontends.All | PluginFrontends.Cli)]
        public sealed class DemoNodePlugin : PluginBase { }
        """;

    private static void SkipWithoutFileBuilds(PluginRuntimeManager runtime)
    {
        if (runtime.GetPackages().Any(static package => package.Build is { Succeeded: false } build
                && (build.StandardOutput + build.StandardError).Contains("The project file could not be loaded", StringComparison.OrdinalIgnoreCase)))
        {
            Assert.Inconclusive("The installed .NET SDK did not accept `dotnet build plugin.cs` file-based builds in this environment.");
        }
    }

    private static async Task<(FleetNodeClient Client, DeviceIdentity Identity)> PairClientAsync(NodeTestRoot root, NodeFleet fleet, string name, bool manage, CancellationToken token)
    {
        var (offer, _) = fleet.Service.Pairing.CreateOffer("test-node", fleet.Addresses, TestTime.Minutes(5), manage);
        var fleetDir = Path.Combine(root.Root, name + "-fleet");
        var identity = DeviceIdentity.LoadOrCreate(fleetDir);
        try
        {
            var machine = await FleetNodeClient.PairAsync(offer, identity, name, new PairedMachineStore(fleetDir), token);
            var client = await FleetNodeClient.ConnectAsync(machine, identity, token);
            return (client, identity);
        }
        catch
        {
            identity.Dispose();
            throw;
        }
    }

    private static async Task<(int Code, string Output, string Error)> RunCliAsync(string[] args, CancellationToken token)
    {
        var output = new CapturingWriter();
        var error = new CapturingWriter();
        var code = await new NodeApplication(output, error) { InitializeLogging = false, ClientStop = token }.RunAsync(args);
        return (code, output.Text, error.Text);
    }

    private sealed class CapturingWriter : StringWriter
    {
        public string Text => ToString();
    }
}
