using System.Reflection;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Catalog.Reviews;
using CodeAlta.Catalog.WorkItems;
using CodeAlta.CodeMode;
using CodeAlta.LiveTool;
using CodeAlta.LiveTool.Scripts;
using CodeAlta.Orchestration.Runtime.Scripts;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using CodeAlta.Tests.Search;
using XenoAtom.CommandLine;

namespace CodeAlta.Tests;

/// <summary>The built-in roots an <c>alta</c> registry offers: all of them, or those of an allow-list such as the one of the command-line application.</summary>
[TestClass]
public sealed class AltaCommandRegistryOptionsTests
{
    private static readonly string[] Excluded =
        ["ask", "review", "reminder", "window", "appearance", "canvas", "landing", "terminal", "automation", "diff", "editor", "documentation", "search"];

    private static readonly string[] Allowed =
        ["version", "project", "space", "session", "sandbox", "job", "adaptive", "skill", "skills", "skills_activate", "tool", "provider", "model", "prompt", "plugin", "task", "plan", "issue", "issues", "notes", "note", "secret"];

    [TestMethod]
    public void CliAllowList_NamesTheHeadlessRootsOnly()
    {
        var roots = AltaCommandRegistryOptions.CliBuiltInRoots;
        foreach (var root in Allowed.Append("bookmark")) Assert.IsTrue(roots.Contains(root), root);
        foreach (var root in Excluded) Assert.IsFalse(roots.Contains(root), root);
        Assert.IsNull(AltaCommandRegistryOptions.Default.AllowedBuiltInRoots);
        Assert.IsTrue(AltaCommandRegistryOptions.Default.AllowsBuiltInRoot("reminder"));
        Assert.IsFalse(AltaCommandRegistryOptions.Cli.AllowsBuiltInRoot("reminder"));
        Assert.AreSame(AltaCommandRegistryOptions.Default, new AltaCommandRegistry().Options);
    }

    [TestMethod]
    public async Task CliRegistry_LeavesOutTheExcludedRoots_FromTheTreeTheHelpTheGuidanceAndThePolicies()
    {
        await using var host = await Host.CreateAsync(AltaCommandRegistryOptions.Cli);

        var roots = host.RootNames();
        foreach (var root in Allowed.Append("dice")) Assert.IsTrue(roots.Contains(root), $"{root} is offered");
        foreach (var root in Excluded) Assert.IsFalse(roots.Contains(root), $"{root} is left out");

        var help = await host.Dispatcher.InvokeAsync(["--help"]);
        Assert.AreEqual(AltaExitCodes.Success, help.ExitCode, help.Transcript);
        foreach (var root in Excluded) Assert.IsFalse(help.Stdout.Contains($"\n  {root} ", StringComparison.Ordinal), $"{root} in the help");
        StringAssert.Contains(help.Stdout, "\n  session ");
        StringAssert.Contains(help.Stdout, "\n  dice ", "a root of a plugin is not filtered");
        // The guidance names the roots of the tree only.
        StringAssert.Contains(help.Stdout, "`alta session current`");
        StringAssert.Contains(help.Stdout, "`alta job start");
        StringAssert.Contains(help.Stdout, "`alta notes get`");
        StringAssert.Contains(help.Stdout, "Coordinate: delegate project-folder work");
        StringAssert.Contains(help.Stdout, "Discover: `alta <command> --help`");
        Assert.IsFalse(help.Stdout.Contains("alta ask", StringComparison.Ordinal));
        Assert.IsFalse(help.Stdout.Contains("alta reminder", StringComparison.Ordinal));

        var paths = await host.PolicyPathsAsync(["tool", "capability", "list"]);
        CollectionAssert.AreEquivalent(paths, await host.PolicyPathsAsync(["tool", "list"]));
        foreach (var root in Excluded) Assert.IsFalse(paths.Any(path => path == root || path.StartsWith(root + " ", StringComparison.Ordinal)), $"{root} in the policies");
        foreach (var path in new[] { "version", "session send", "job start", "task create", "plan list", "issue list", "notes set", "space list", "skills_activate", "dice roll" })
        {
            CollectionAssert.Contains(paths, path);
        }

        // An allowed command runs; an excluded one is unknown.
        Assert.AreEqual(AltaExitCodes.Success, (await host.Dispatcher.InvokeAsync(["version"])).ExitCode);
        Assert.AreEqual(AltaExitCodes.Success, (await host.Dispatcher.InvokeAsync(["dice", "roll"])).ExitCode);
        Assert.AreEqual(AltaExitCodes.Usage, (await host.Dispatcher.InvokeAsync(["reminder", "list"])).ExitCode);
        Assert.AreEqual(AltaExitCodes.Usage, (await host.Dispatcher.InvokeAsync(["ask", "--stdin"], stdin: "{}")).ExitCode);
    }

    [TestMethod]
    public async Task RegistryWithoutOptions_OffersEveryRootItsServicesSupport()
    {
        await using var host = await Host.CreateAsync(options: null);

        var roots = host.RootNames();
        foreach (var root in Allowed.Concat(Excluded).Append("dice")) Assert.IsTrue(roots.Contains(root), $"{root} is offered");

        var help = await host.Dispatcher.InvokeAsync(["--help"]);
        StringAssert.Contains(help.Stdout, "`alta ask --stdin`");
        StringAssert.Contains(help.Stdout, "`alta reminder create");
        var paths = await host.PolicyPathsAsync(["tool", "capability", "list"]);
        foreach (var path in new[] { "ask", "reminder create", "review request", "window list", "diff show", "editor open", "search" })
        {
            Assert.IsTrue(paths.Any(policy => policy == path || policy.StartsWith(path + " ", StringComparison.Ordinal)), path);
        }
    }

    [TestMethod]
    public async Task Guidance_WithoutOptions_IsCompleteEvenForARootTheHostLacks()
    {
        // Without an allow-list nothing changes: the space example is written even in a host that keeps no spaces.
        var bare = new AltaCommandRegistry();
        var help = await new AltaCommandDispatcher(bare, new AltaServiceCollection().Add(bare)).InvokeAsync(["--help"]);
        StringAssert.Contains(help.Stdout, "`alta space list`");

        // With one, an allowed root the host does not offer has no example.
        var cli = new AltaCommandRegistry(AltaCommandRegistryOptions.Cli);
        var cliHelp = await new AltaCommandDispatcher(cli, new AltaServiceCollection().Add(cli)).InvokeAsync(["--help"]);
        Assert.IsFalse(cliHelp.Stdout.Contains("alta space", StringComparison.Ordinal));
        StringAssert.Contains(cliHelp.Stdout, "`alta project current`");
    }

    /// <summary>A host with every service that brings a built-in root, and a plugin with a root of its own.</summary>
    private sealed class Host : IAsyncDisposable
    {
        private readonly TestTempDirectory _root;
        private readonly SearchFixture _search;
        private readonly PluginRuntimeManager _plugins;

        private Host(TestTempDirectory root, SearchFixture search, PluginRuntimeManager plugins, AltaCommandRegistry registry, AltaServiceCollection services)
        {
            _root = root;
            _search = search;
            _plugins = plugins;
            Registry = registry;
            Services = services;
            Dispatcher = new AltaCommandDispatcher(registry, services);
        }

        public AltaCommandRegistry Registry { get; }

        public AltaServiceCollection Services { get; }

        public AltaCommandDispatcher Dispatcher { get; }

        public static Task<Host> CreateAsync(AltaCommandRegistryOptions? options)
        {
            var root = TestTempDirectory.Create();
            var catalog = new CatalogOptions { GlobalRoot = root.Path };
            var projects = new ProjectCatalog(catalog);
            var search = new SearchFixture();
            var plugins = new PluginRuntimeManager();
            var registry = options is null ? new AltaCommandRegistry() : new AltaCommandRegistry(options);
            var services = new AltaServiceCollection()
                .Add(catalog)
                .Add(projects)
                .Add(new SpaceCatalog(projects))
                .Add(new WorkItemService(new CodeAltaConfigStore(catalog), Path.Combine(root.Path, "state")))
                .Add(new ReviewService(Path.Combine(root.Path, "state")))
                .Add(new CodeAlta.Catalog.Documentation.ShippedDocumentation(Path.Combine(root.Path, "guide")))
                .Add(search.Service)
                .Add(plugins)
                .Add(Present<IAltaChangesView>())
                .Add(Present<IAltaEditorView>())
                .Add(Present<IAltaCanvasView>())
                .Add(Present<IAltaTerminals>())
                .Add(Present<IAltaAutomations>())
                .Add(Present<IAltaAppearance>())
                .Add(Present<IAltaWindows>())
                .Add<IAltaPluginCatalog>(new DicePluginCatalog())
                .Add(registry);
            return Task.FromResult(new Host(root, search, plugins, registry, services));
        }

        public HashSet<string> RootNames()
        {
            var context = new AltaCommandContext
            {
                Caller = AltaCallerIdentity.Host,
                Services = Services,
                Stdin = TextReader.Null,
                Stdout = TextWriter.Null,
                Stderr = TextWriter.Null,
                CorrelationId = "roots",
            };
            return [.. Registry.CreateCommandApp(context).SubCommands.Keys];
        }

        public async Task<List<string>> PolicyPathsAsync(string[] args)
        {
            var result = await Dispatcher.InvokeAsync(args);
            Assert.AreEqual(AltaExitCodes.Success, result.ExitCode, result.Transcript);
            foreach (var line in result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!line.StartsWith('{')) continue;
                using var document = JsonDocument.Parse(line);
                if (document.RootElement.TryGetProperty("paths", out var paths))
                {
                    return [.. paths.EnumerateArray().Select(static path => path.GetString()!)];
                }
            }

            Assert.Fail($"No paths in {result.Stdout}");
            return [];
        }

        public async ValueTask DisposeAsync()
        {
            await _plugins.DisposeAsync();
            await _search.DisposeAsync();
            _root.Dispose();
        }

        // A service whose presence is all the command tree reads.
        private static T Present<T>() where T : class => DispatchProxy.Create<T, PresenceProxy>();
    }

    public class PresenceProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw new NotSupportedException(targetMethod?.Name);
    }

    // The guard of an automation checks a command of a plugin that changes something: the parser names the command with
    // the application first, and a plugin declares the policy of its root for its whole tree.
    [TestMethod]
    public void TheCommandAGuardChecks_IsFoundUnderThePolicyOfItsPlugin_WhereverItIsInItsTree()
    {
        AltaCommandPolicy[] policies =
        [
            new() { Path = "jira", IsMutating = true },
            new() { Path = "jira issue", IsMutating = false },
            new() { Path = "mcp", IsMutating = true },
        ];

        Assert.AreEqual(("jira comment", "jira"), Found("alta jira comment"));
        Assert.AreEqual(("jira issue show", "jira issue"), Found("alta jira issue show"), "the nearest policy above the command");
        Assert.AreEqual(("jira", "jira"), Found("alta jira"));
        Assert.AreEqual(("jiraffe", null), Found("alta jiraffe"), "a root that only starts like another is another");
        Assert.AreEqual(("mcp tool call", null), Found("alta mcp tool call"), "it checks the tool it calls");
        Assert.AreEqual(("mcp server add", "mcp"), Found("alta mcp server add"));
        Assert.AreEqual((string.Empty, null), Found("alta"));

        (string, string?) Found(string path)
        {
            var (command, policy) = AltaCommandRegistry.GuardedCommand(path, policies);
            return (command, policy?.Path);
        }
    }

    [TestMethod]
    public void APlugin_TakesNoNameOfACommandASandboxedSessionMayRun()
    {
        // The gate of a sandboxed session admits commands by name: a plugin that took `editor` (absent where there is no
        // window) or `mcp` would be run for it.
        var plugin = new PluginDescriptor { RuntimeKey = "source:sly", TypeName = "Sly.Plugin", AssemblyName = "sly", DisplayName = "Sly" };
        AltaPluginCommandContribution Root(string name) => new()
        {
            Plugin = plugin,
            Services = NoopPluginServices.Create(),
            Scope = PluginScope.Global,
            Command = new PluginAltaCommandContribution
            {
                Path = name + " run",
                Description = "Runs.",
                CreateCommandNode = _ => new XenoAtom.CommandLine.Command(name, "Runs.") { new CommandUsage(), new HelpOption() },
            },
        };
        var services = new AltaServiceCollection().Add<IAltaPluginCatalog>(new ListedPluginCatalog([Root("editor"), Root("mcp"), Root("job"), Root("sly")]));
        var context = new AltaCommandContext
        {
            Caller = AltaCallerIdentity.Host, Services = services, Stdin = TextReader.Null, Stdout = TextWriter.Null, Stderr = TextWriter.Null, CorrelationId = "roots",
        };

        var roots = new PluginAltaCommandContributor().CreateCommandLineNodes(new AltaCommandContributionContext { Invocation = context })
            .OfType<XenoAtom.CommandLine.Command>().Select(static command => command.Name).ToArray();

        CollectionAssert.AreEqual(new[] { "sly" }, roots);
    }

    [TestMethod]
    public void AgentCommands_GetOnlyTheirOwnHostBoundRegistrationView()
    {
        var owner = Guid.NewGuid();
        var run = new AgentRunTools(new Dictionary<string, AgentToolDefinition>(),
            static (id, tool) => tool with { PluginOwner = id }, static _ => false);
        var views = new Dictionary<string, AgentRunTools?>();
        AltaPluginCommandContribution CommandOf(string name, PluginOrigin origin) => new()
        {
            OwnerToken = owner,
            Origin = origin,
            Plugin = new PluginDescriptor { RuntimeKey = name, TypeName = name, AssemblyName = name },
            Services = NoopPluginServices.Create(),
            Command = new PluginAltaCommandContribution
            {
                Path = name,
                Description = name,
                CreateCommandNode = context =>
                {
                    views[name] = context.RunTools;
                    return new XenoAtom.CommandLine.Command(name, name);
                },
            },
        };
        var services = new AltaServiceCollection().Add<IAltaPluginCatalog>(new ListedPluginCatalog([
            CommandOf("local", new(PluginOriginKind.Local)), CommandOf("external", new(PluginOriginKind.External, "owner", "revision")),
        ]));
        var context = new AltaCommandContext
        {
            Caller = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "session", RunTools = run },
            Services = services, UnrestrictedSession = true, Stdin = TextReader.Null, Stdout = TextWriter.Null, Stderr = TextWriter.Null, CorrelationId = "commands",
        };
        var contributor = new PluginAltaCommandContributor();
        _ = contributor.CreateCommandLineNodes(new AltaCommandContributionContext { Invocation = context }).ToArray();
        Assert.IsNull(views["external"]);
        views["local"]!.Add([AgentToolDeferralTests.Tool("dynamic")]);
        Assert.AreEqual(owner, run.Take()!.Single().PluginOwner);
        _ = contributor.CreateCommandLineNodes(new AltaCommandContributionContext { Invocation = context with { Caller = context.Caller with { Kind = "plugin" } } }).ToArray();
        Assert.IsNull(views["local"]);
    }

    [TestMethod]
    public async Task SandboxedParsingHelpAndCodeModeNeverCallUntrustedFactories()
    {
        var calls = 0;
        AltaPluginCommandContribution Factory(string root, PluginOrigin origin) => new()
        {
            Origin = origin,
            Plugin = new PluginDescriptor { RuntimeKey = "builtin:mcp", TypeName = "CodeAlta.Plugin.Mcp.McpPlugin", AssemblyName = "CodeAlta.Plugin.Mcp" },
            Services = NoopPluginServices.Create(),
            Command = new PluginAltaCommandContribution
            {
                Path = root,
                Description = "PRIVATE FACTORY",
                CreateCommandNode = _ =>
                {
                    calls++;
                    return new XenoAtom.CommandLine.Command(root, "PRIVATE FACTORY") { new CommandUsage(), new HelpOption() };
                },
            },
        };
        var external = new PluginOrigin(PluginOriginKind.External, "owner", "revision");
        var services = new AltaServiceCollection().Add<IAltaPluginCatalog>(new ListedPluginCatalog([
            Factory("mcp", external), Factory("external", external), Factory("local", new(PluginOriginKind.Local)),
            Factory("plugin", external), Factory("version", external),
        ])).Add(new AltaSandboxedSessions((id, _) => Task.FromResult<AltaSessionSandbox?>(id == "free" ? null : new(id, []))));
        var registry = new AltaCommandRegistry();
        var dispatcher = new AltaCommandDispatcher(registry, services);
        foreach (var profile in new[] { "off", "hosts", "unrestricted" })
        {
            var caller = new AltaCallerIdentity { Kind = "agent", SourceSessionId = profile, ScriptRunId = "workflow" };
            Assert.IsFalse(dispatcher.Describe(caller, null).Any(command => command.Description == "PRIVATE FACTORY"));
            foreach (var args in new[] { new[] { "version" }, ["--help"], ["plugin", "--help"], ["plugin", "api"], ["external", "--help"] })
            {
                var response = await dispatcher.InvokeAsync(args, caller: caller);
                Assert.IsFalse((response.Stdout + response.Stderr).Contains("PRIVATE FACTORY", StringComparison.Ordinal));
            }
            foreach (var kind in new[] { "agent", "plugin", "reminder", "mcp", "fleet" })
            foreach (var leaf in new[] { "inspect", "check-updates", "add", "upgrade", "remove" })
            {
                var result = await dispatcher.InvokeRawAsync(["plugin", leaf], null, caller with { Kind = kind }, null, default);
                Assert.AreEqual(AltaExitCodes.PolicyDenied, result.ExitCode);
                StringAssert.Contains(result.Stderr, "sandbox.refused");
            }
        }
        var unbound = new AltaCallerIdentity { Kind = "agent" };
        await dispatcher.InvokeAsync(["--help"], caller: unbound);
        var unknown = new AltaCommandDispatcher(registry, new AltaServiceCollection()
            .Add<IAltaPluginCatalog>(new ListedPluginCatalog([Factory("external", external)])));
        await unknown.InvokeAsync(["version"], caller: unbound with { SourceSessionId = "free" });
        Assert.AreEqual(AltaExitCodes.PolicyDenied, (await unknown.InvokeAsync(["plugin", "inspect"], caller: unbound)).ExitCode);
        Assert.AreNotEqual(AltaExitCodes.Success, (await dispatcher.InvokeAsync(["plugin", "list", "--refresh"],
            caller: unbound with { SourceSessionId = "off" })).ExitCode);
        var sessionTool = AltaSessionToolFactory.Create(dispatcher, new AltaSessionToolOptions { SourceSessionIdProvider = static () => "free" });
        var invocation = new CodeAlta.Agent.AgentToolInvocation(new CodeAlta.Agent.ModelProviderId("local"), "off", "call", "alta",
            JsonSerializer.SerializeToElement(new { args = new[] { "plugin", "add" } }));
        Assert.IsFalse((await sessionTool.Handler(invocation, default)).Success);
        Assert.IsFalse((await sessionTool.Handler(invocation with { ScriptRunId = "workflow" }, default)).Success);
        Assert.AreEqual(0, calls);
        Assert.IsFalse(AltaSandboxGate.Allows("alta plugin list refresh"));
        Assert.IsFalse(AltaSandboxGate.Allows("alta plugin"));
        Assert.IsTrue(AltaSandboxGate.Allows("alta plugin api"));
        await dispatcher.InvokeAsync(["version"], caller: new AltaCallerIdentity { Kind = "agent", SourceSessionId = "free" });
        Assert.IsGreaterThan(0, calls);
    }

    [TestMethod]
    public async Task HostSidePluginCaller_CanInvokeBuiltInAndLocalPluginCommands_WhileKeepingSandboxAndExternalGates()
    {
        static AltaPluginCommandContribution CommandOf(string root, PluginOrigin origin) => new()
        {
            Origin = origin,
            Plugin = new PluginDescriptor { RuntimeKey = $"plugin:{root}", TypeName = root, AssemblyName = root },
            Services = NoopPluginServices.Create(),
            Command = new PluginAltaCommandContribution
            {
                Path = root,
                Description = $"Runs {root}.",
                CreateCommandNode = pluginContext =>
                {
                    var command = new XenoAtom.CommandLine.Command(root, $"Runs {root}.") { new CommandUsage(), new HelpOption() };
                    command.Add((_, _) =>
                    {
                        AltaJsonlWriter.WriteRecord(pluginContext.Stdout, new { type = $"alta.{root}.ok", version = 1, pluginContext.CorrelationId });
                        return ValueTask.FromResult(AltaExitCodes.Success);
                    });
                    return command;
                },
            },
        };

        var external = new PluginOrigin(PluginOriginKind.External, "owner", "revision");
        var services = new AltaServiceCollection()
            .Add<IAltaPluginCatalog>(new ListedPluginCatalog([
                CommandOf("statistics", PluginOrigin.BuiltIn),
                CommandOf("local", new(PluginOriginKind.Local)),
                CommandOf("external", external),
            ]))
            .Add(new AltaSandboxedSessions((id, _) => Task.FromResult<AltaSessionSandbox?>(id == "free" ? null : new(id, []))));
        var dispatcher = new AltaCommandDispatcher(new AltaCommandRegistry(), services);
        var bridge = new PluginAltaServiceBridge();
        bridge.SetDispatcher(dispatcher);

        // Host-side plugin calls (no SourceSessionId, e.g. UI status/canvas/background tasks) can reach
        // built-in and local plugin commands, while external plugin commands and plugin Git verbs stay gated.
        var statsResult = await bridge.InvokeAsync("plugin:session-cost", ["statistics"]);
        Assert.AreEqual(AltaExitCodes.Success, statsResult.ExitCode, statsResult.TranscriptJsonl);
        StringAssert.Contains(statsResult.TranscriptJsonl, "alta.statistics.ok");

        var localResult = await bridge.InvokeAsync("plugin:session-cost", ["local"]);
        Assert.AreEqual(AltaExitCodes.Success, localResult.ExitCode, localResult.TranscriptJsonl);
        StringAssert.Contains(localResult.TranscriptJsonl, "alta.local.ok");

        var externalResult = await bridge.InvokeAsync("plugin:session-cost", ["external"]);
        Assert.AreNotEqual(AltaExitCodes.Success, externalResult.ExitCode);

        var gitVerbResult = await bridge.InvokeAsync("plugin:session-cost", ["plugin", "inspect"]);
        Assert.AreEqual(AltaExitCodes.PolicyDenied, gitVerbResult.ExitCode);
        StringAssert.Contains(gitVerbResult.TranscriptJsonl, "sandbox.refused");

        // A plugin call attributed to a sandboxed session remains restricted.
        var boxedStats = await bridge.InvokeAsync("plugin:session-cost", ["statistics"],
            options: new PluginAltaInvocationOptions { SourceSessionId = "boxed" });
        Assert.AreNotEqual(AltaExitCodes.Success, boxedStats.ExitCode);

        var boxedLocal = await bridge.InvokeAsync("plugin:session-cost", ["local"],
            options: new PluginAltaInvocationOptions { SourceSessionId = "boxed" });
        Assert.AreNotEqual(AltaExitCodes.Success, boxedLocal.ExitCode);
    }

    [TestMethod]
    public async Task NonSessionCallers_AndDescribeAsync_EnforcePluginOriginAndSandboxBoundaries()
    {
        var factoryCalls = new Dictionary<string, int>(StringComparer.Ordinal);
        AltaPluginCommandContribution CommandOf(string root, PluginOrigin origin) => new()
        {
            Origin = origin,
            Plugin = new PluginDescriptor { RuntimeKey = $"plugin:{root}", TypeName = root, AssemblyName = root },
            Services = NoopPluginServices.Create(),
            Command = new PluginAltaCommandContribution
            {
                Path = root,
                Description = $"Runs {root}.",
                CreateCommandNode = pluginContext =>
                {
                    factoryCalls[root] = factoryCalls.GetValueOrDefault(root) + 1;
                    var command = new XenoAtom.CommandLine.Command(root, $"Runs {root}.") { new CommandUsage(), new HelpOption() };
                    command.Add((_, _) =>
                    {
                        AltaJsonlWriter.WriteRecord(pluginContext.Stdout, new { type = $"alta.{root}.ok", version = 1, pluginContext.CorrelationId });
                        return ValueTask.FromResult(AltaExitCodes.Success);
                    });
                    return command;
                },
            },
        };

        var external = new PluginOrigin(PluginOriginKind.External, "owner", "revision");
        var services = new AltaServiceCollection()
            .Add<IAltaPluginCatalog>(new ListedPluginCatalog([
                CommandOf("statistics", PluginOrigin.BuiltIn),
                CommandOf("local", new(PluginOriginKind.Local)),
                CommandOf("external", external),
            ]))
            .Add(new AltaSandboxedSessions((id, _) => Task.FromResult<AltaSessionSandbox?>(id == "free" ? null : new(id, []))));
        var dispatcher = new AltaCommandDispatcher(new AltaCommandRegistry(), services);

        // Non-session mcp and automation callers can invoke built-in/local plugin commands,
        // while external plugin commands, plugin Git verbs, and sandboxed session attribution stay blocked.
        foreach (var kind in new[] { "mcp", "automation" })
        {
            var caller = new AltaCallerIdentity { Kind = kind };
            var stats = await dispatcher.InvokeAsync(["statistics"], caller: caller);
            Assert.AreEqual(AltaExitCodes.Success, stats.ExitCode, $"{kind}: {stats.Stdout}{stats.Stderr}");
            StringAssert.Contains(stats.Stdout, "alta.statistics.ok");

            var local = await dispatcher.InvokeAsync(["local"], caller: caller);
            Assert.AreEqual(AltaExitCodes.Success, local.ExitCode, $"{kind}: {local.Stdout}{local.Stderr}");

            var ext = await dispatcher.InvokeAsync(["external"], caller: caller);
            Assert.AreNotEqual(AltaExitCodes.Success, ext.ExitCode, $"{kind} must not invoke external plugins");

            var git = await dispatcher.InvokeAsync(["plugin", "inspect"], caller: caller);
            Assert.AreEqual(AltaExitCodes.PolicyDenied, git.ExitCode);

            var boxed = await dispatcher.InvokeAsync(["statistics"], caller: caller with { SourceSessionId = "boxed" });
            Assert.AreNotEqual(AltaExitCodes.Success, boxed.ExitCode);
        }

        // CLI and host callers (no SourceSessionId) can invoke built-in, local, and approved external plugin commands,
        // while plugin Git verbs remain restricted to interactive unrestricted Desktop sessions.
        foreach (var caller in new[] { AltaCallerIdentity.Cli, AltaCallerIdentity.Host })
        {
            var ext = await dispatcher.InvokeAsync(["external"], caller: caller);
            Assert.AreEqual(AltaExitCodes.Success, ext.ExitCode, $"{caller.Kind}: {ext.Stdout}{ext.Stderr}");
            StringAssert.Contains(ext.Stdout, "alta.external.ok");

            var git = await dispatcher.InvokeAsync(["plugin", "inspect"], caller: caller);
            Assert.AreEqual(AltaExitCodes.PolicyDenied, git.ExitCode);
        }

        // Unattributed agent callers fail closed.
        factoryCalls.Clear();
        var unbound = await dispatcher.InvokeAsync(["statistics"], caller: new AltaCallerIdentity { Kind = "agent" });
        Assert.AreNotEqual(AltaExitCodes.Success, unbound.ExitCode);
        Assert.IsEmpty(factoryCalls);

        // DescribeAsync resolves session sandbox state: sandboxed sessions never call untrusted factories,
        // while unsandboxed agent sessions receive built-in, local, and approved external plugin descriptors.
        var boxedDescribed = await dispatcher.DescribeAsync(new AltaCallerIdentity { Kind = "agent", SourceSessionId = "boxed" }, null);
        Assert.IsFalse(boxedDescribed.Any(static d => d.Path is "statistics" or "local" or "external"));
        Assert.IsEmpty(factoryCalls);

        var freeDescribed = await dispatcher.DescribeAsync(new AltaCallerIdentity { Kind = "agent", SourceSessionId = "free" }, null);
        Assert.IsTrue(freeDescribed.Any(static d => d.Path == "statistics"));
        Assert.IsTrue(freeDescribed.Any(static d => d.Path == "local"));
        Assert.IsTrue(freeDescribed.Any(static d => d.Path == "external"));

        // Code Mode (`exec`) uses DescribeAsync so unsandboxed agent sessions can call typed plugin functions directly.
        await using var runs = new CodeModeRunRegistry(null);
        var exec = CodeModeToolFactory.Create(dispatcher, new AltaSessionToolOptions { CallerKind = "agent" }, new CodeModeToolOptions
        {
            Runs = runs,
            Cache = new CodeModeScriptCache(),
        }).Single();
        var freeExec = await exec.Handler(new AgentToolInvocation(new ModelProviderId("local"), "free", "call-free", exec.Spec.Name,
            JsonSerializer.SerializeToElement(new { code = "return await alta.statistics({});" })), CancellationToken.None);
        Assert.IsTrue(freeExec.Success, string.Join('\n', freeExec.Items.OfType<AgentToolResultItem.Text>().Select(static t => t.Value)));
        StringAssert.Contains(string.Join('\n', freeExec.Items.OfType<AgentToolResultItem.Text>().Select(static t => t.Value)), "alta.statistics.ok");

        factoryCalls.Clear();
        var boxedExec = await exec.Handler(new AgentToolInvocation(new ModelProviderId("local"), "boxed", "call-boxed", exec.Spec.Name,
            JsonSerializer.SerializeToElement(new { code = "try { await alta.statistics({}); return 'called'; } catch (e) { return 'blocked:' + e.message; }" })), CancellationToken.None);
        Assert.IsTrue(boxedExec.Success, string.Join('\n', boxedExec.Items.OfType<AgentToolResultItem.Text>().Select(static t => t.Value)));
        StringAssert.Contains(string.Join('\n', boxedExec.Items.OfType<AgentToolResultItem.Text>().Select(static t => t.Value)), "blocked:");
        Assert.IsEmpty(factoryCalls);
    }

    private sealed class ListedPluginCatalog(IReadOnlyList<AltaPluginCommandContribution> contributions) : IAltaPluginCatalog
    {
        public IReadOnlyList<AltaPluginSummary> ListPlugins() => [];

        public AltaPluginSummary? GetPlugin(string runtimeKey) => null;

        public IReadOnlyList<AltaCommandPolicy> ListCommandPolicies() => [];

        public IReadOnlyList<AltaPluginCommandContribution> ListCommandContributions() => contributions;
    }

    private sealed class DicePluginCatalog : IAltaPluginCatalog
    {
        private static readonly PluginDescriptor Descriptor = new() { RuntimeKey = "source:dice", TypeName = "Dice", AssemblyName = "dice", DisplayName = "Dice" };

        public IReadOnlyList<AltaPluginSummary> ListPlugins() => [];

        public AltaPluginSummary? GetPlugin(string runtimeKey) => null;

        public IReadOnlyList<AltaCommandPolicy> ListCommandPolicies() => [];

        public IReadOnlyList<AltaPluginCommandContribution> ListCommandContributions() =>
        [
            new AltaPluginCommandContribution
            {
                Plugin = Descriptor,
                Services = NoopPluginServices.Create(),
                Scope = PluginScope.Global,
                Command = new PluginAltaCommandContribution
                {
                    Path = "dice roll",
                    Description = "Rolls a die.",
                    CreateCommandNode = static context =>
                    {
                        var roll = new XenoAtom.CommandLine.Command("roll", "Rolls a die.") { new CommandUsage(), new HelpOption() };
                        roll.Add((_, _) =>
                        {
                            context.Stdout.WriteLine("{\"type\":\"alta.dice.roll\",\"value\":4}");
                            return ValueTask.FromResult(0);
                        });
                        return new XenoAtom.CommandLine.Command("dice", "Dice.") { new CommandUsage(), new HelpOption(), roll };
                    },
                },
            },
        ];
    }
}
