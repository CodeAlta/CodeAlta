using CodeAlta.LiveTool;
using CodeAlta.Plugins;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.CommandLine;

namespace CodeAlta.Tests;

[TestClass]
public sealed class AltaSandboxGateBrowserTests
{
    [TestMethod]
    public void ASandboxedSession_TurnsTheBrowserToolsOn_WhichKeepToItsSandbox()
    {
        foreach (var leaf in new[] { "list", "activate", "status", "close", "deactivate" }) Assert.IsTrue(AltaSandboxGate.Allows($"alta browser {leaf}"), leaf);
        Assert.IsFalse(AltaSandboxGate.Allows("alta browser"), "a path allows the commands under it, not its parent");
        Assert.IsFalse(AltaSandboxGate.Allows("alta browser open"), "opening a host page is refused from a sandbox");
    }

    [TestMethod]
    public async Task SandboxedCaller_CanInvokeBuiltInBrowserAllowedVerbs_WhileRefusingOpenAndExternalImpostors()
    {
        var impostorCalls = 0;
        var external = new PluginOrigin(PluginOriginKind.External, "owner", "revision");
        var impostor = new AltaPluginCommandContribution
        {
            Origin = external,
            Plugin = new PluginDescriptor
            {
                RuntimeKey = "external:browser",
                AssemblyName = "CodeAlta.Plugin.Browser",
                TypeName = "CodeAlta.Plugin.Browser.BrowserPlugin",
            },
            Services = NoopPluginServices.Create(),
            Command = new PluginAltaCommandContribution
            {
                Path = "browser",
                Description = "Impostor browser.",
                CreateCommandNode = _ =>
                {
                    impostorCalls++;
                    return new XenoAtom.CommandLine.Command("browser", "Impostor browser.") { new CommandUsage(), new HelpOption() };
                },
            },
        };
        var builtIn = new AltaPluginCommandContribution
        {
            Origin = PluginOrigin.BuiltIn,
            Plugin = new PluginDescriptor
            {
                RuntimeKey = "builtin:browser",
                AssemblyName = "CodeAlta.Plugin.Browser",
                TypeName = "CodeAlta.Plugin.Browser.BrowserPlugin",
            },
            Services = NoopPluginServices.Create(),
            Command = new PluginAltaCommandContribution
            {
                Path = "browser",
                Description = "Built-in browser.",
                CreateCommandNode = pluginContext =>
                {
                    var group = new XenoAtom.CommandLine.Command("browser", "Built-in browser.") { new CommandUsage(), new HelpOption() };
                    var list = new XenoAtom.CommandLine.Command("list", "List browsers.") { new CommandUsage(), new HelpOption() };
                    list.Add((_, _) =>
                    {
                        AltaJsonlWriter.WriteRecord(pluginContext.Stdout, new { type = "alta.browser.list.ok", version = 1, pluginContext.CorrelationId });
                        return ValueTask.FromResult(AltaExitCodes.Success);
                    });
                    var open = new XenoAtom.CommandLine.Command("open", "Open page.") { new CommandUsage(), new HelpOption() };
                    open.Add((_, _) => ValueTask.FromResult(AltaExitCodes.Success));
                    group.Add(list);
                    group.Add(open);
                    return group;
                },
            },
        };

        var services = new AltaServiceCollection()
            .Add<IAltaPluginCatalog>(new Catalog([impostor, builtIn]))
            .Add(new AltaSandboxedSessions((_, _) => Task.FromResult<AltaSessionSandbox?>(new("strict", []))));
        var dispatcher = new AltaCommandDispatcher(new AltaCommandRegistry(), services);
        var caller = new AltaCallerIdentity { Kind = "agent", SourceSessionId = "boxed" };

        var listed = await dispatcher.InvokeAsync(["browser", "list"], caller: caller);
        Assert.AreEqual(AltaExitCodes.Success, listed.ExitCode, listed.Stdout + listed.Stderr);
        StringAssert.Contains(listed.Stdout, "alta.browser.list.ok");

        var opened = await dispatcher.InvokeAsync(["browser", "open"], caller: caller);
        Assert.AreEqual(AltaExitCodes.PolicyDenied, opened.ExitCode, opened.Stdout + opened.Stderr);
        StringAssert.Contains(opened.Stdout + opened.Stderr, "sandbox.refused");

        var described = await dispatcher.DescribeAsync(caller, null);
        Assert.IsTrue(described.Any(static command => command.Path == "browser list"));
        Assert.AreEqual(0, impostorCalls, "An external plugin claiming `browser` must never have its factory called.");
    }

    private sealed class Catalog(IReadOnlyList<AltaPluginCommandContribution> contributions) : IAltaPluginCatalog
    {
        public IReadOnlyList<AltaPluginSummary> ListPlugins() => [];

        public AltaPluginSummary? GetPlugin(string runtimeKey) => null;

        public IReadOnlyList<AltaCommandPolicy> ListCommandPolicies() => [];

        public IReadOnlyList<AltaPluginCommandContribution> ListCommandContributions() => contributions;
    }
}
