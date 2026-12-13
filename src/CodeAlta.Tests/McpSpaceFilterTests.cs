using System.Globalization;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.Plugin.Mcp;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.CommandLine;

namespace CodeAlta.Tests;

public sealed partial class McpRuntimeServiceTests
{
    [TestMethod]
    public async Task McpServersOfAnotherSpace_AreNotOffered_NorActivated_NorRun_AndAProjectCannotWidenTheSpace()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        // The project lists another space for the server: only the global configuration assigns spaces.
        WriteProjectPolicy(project.Path, """
            [plugins.mcp]
            direct_exposure = "allowlist"

            [plugins.mcp.servers.tiny]
            direct_tools = ["echo"]
            allowed_tools = ["echo"]
            spaces = ["personal"]
            """);
        var globalPolicy = McpPolicyWriter.GetGlobalPolicyPath(_home.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(globalPolicy)!);
        File.WriteAllText(globalPolicy, "[plugins.mcp.servers.tiny]\nspaces = [\"business\"]\n");
        var plugin = new McpPlugin(createPresentation: null, _home.Path);
        var contribution = plugin.GetAltaCommands().Single();

        async Task<(int ExitCode, string Stdout)> RunAsync(string? space, params string[] args)
        {
            var stdout = new StringWriter(CultureInfo.InvariantCulture);
            var stderr = new StringWriter(CultureInfo.InvariantCulture);
            var context = CreateAltaContext(stdout, stderr, project.Path, space is null ? null : "session-" + space) with
            {
                ResolveSourceSpaceIdAsync = _ => ValueTask.FromResult(space),
            };
            var app = new CommandApp("alta", "test") { contribution.CreateCommandNode(context) };
            var exitCode = await app.RunAsync(["mcp", .. args], new CommandRunConfig { Out = TextWriter.Null, Error = stderr });
            return (exitCode, stdout.ToString());
        }

        async Task<string?> PromptAsync(string space)
            => await plugin.GetSystemPromptContributions().Single().Content(new PluginSystemPromptContext
            {
                Plugin = CreatePluginDescriptor(),
                Services = NoopPluginServices.Create(),
                ProjectPath = project.Path,
                SessionId = "session-" + space,
                SpaceId = space,
            }, CancellationToken.None);

        PluginBeforeAgentRunContext Run(string space, string session) => new()
        {
            Plugin = CreatePluginDescriptor(),
            Services = NoopPluginServices.Create(),
            ProjectPath = project.Path,
            SessionId = session,
            SpaceId = space,
        };

        // A session of another space is not offered the server, cannot activate it, nor turn it on.
        Assert.IsNull(await PromptAsync("personal"));
        StringAssert.Contains(await PromptAsync("business"), "`tiny`");
        var refused = await RunAsync("personal", "activate", "tiny");
        Assert.AreEqual(1, refused.ExitCode);
        using (var error = JsonDocument.Parse(refused.Stdout.Trim().Split('\n').Last()))
        {
            Assert.AreEqual("server_not_in_space", error.RootElement.GetProperty("code").GetString());
            StringAssert.Contains(error.RootElement.GetProperty("message").GetString(), "space 'personal'");
        }

        Assert.AreEqual("server_not_in_space", JsonDocument.Parse((await RunAsync("personal", "server", "enable", "tiny", "--global")).Stdout.Trim()).RootElement.GetProperty("code").GetString());
        Assert.IsFalse((await RunAsync("personal", "list")).Stdout.Contains("\"tiny\"", StringComparison.Ordinal));
        Assert.IsTrue((await RunAsync(null, "list")).Stdout.Contains("\"tiny\"", StringComparison.Ordinal), "The user lists every server.");

        // The runtime refuses it to a session of another space, whatever asks.
        await using (var runtime = new McpRuntimeService(_home.Path))
        {
            var tools = await runtime.ListToolsForServersAsync(new McpRuntimeRequest { ProjectDirectory = project.Path, SpaceId = "personal" }, ["tiny"], CancellationToken.None);
            Assert.AreEqual(0, tools.Tools.Count);
            Assert.AreEqual("server_not_in_space", tools.Diagnostics.Single().Code);
        }

        // Activated in its space, the server runs there; a session that is no longer in its space drops and forgets it.
        Assert.AreEqual(0, (await RunAsync("business", "activate", "tiny")).ExitCode);
        Assert.AreEqual("mcp__tiny__echo", (await plugin.OnBeforeAgentRunAsync(Run("business", "session-business"), CancellationToken.None))!.AdditionalTools.Single().Spec.Name);
        Assert.IsNull(await plugin.OnBeforeAgentRunAsync(Run("personal", "session-business"), CancellationToken.None));
        Assert.IsNull(await plugin.OnBeforeAgentRunAsync(Run("business", "session-business"), CancellationToken.None), "The activation was forgotten.");
    }

    [TestMethod]
    public async Task ASandboxedSession_UsesOnlyTheMcpServersOfItsProfile()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        WriteProjectPolicy(project.Path, """
            [plugins.mcp]
            direct_exposure = "allowlist"

            [plugins.mcp.servers.tiny]
            direct_tools = ["echo"]
            allowed_tools = ["echo"]
            """);
        var plugin = new McpPlugin(createPresentation: null, _home.Path);
        var contribution = plugin.GetAltaCommands().Single();
        async Task<(int ExitCode, string Stdout)> RunAsync(IReadOnlyList<string>? sandbox, params string[] args)
        {
            var stdout = new StringWriter(CultureInfo.InvariantCulture);
            var stderr = new StringWriter(CultureInfo.InvariantCulture);
            var context = CreateAltaContext(stdout, stderr, project.Path, "session-1") with
            {
                ResolveSourceSandboxMcpServersAsync = _ => ValueTask.FromResult(sandbox),
            };
            var app = new CommandApp("alta", "test") { contribution.CreateCommandNode(context) };
            return (await app.RunAsync(["mcp", .. args], new CommandRunConfig { Out = TextWriter.Null, Error = stderr }), stdout.ToString());
        }

        PluginBeforeAgentRunContext Run(IReadOnlyList<string>? sandbox) => new()
        {
            Plugin = CreatePluginDescriptor(),
            Services = NoopPluginServices.Create(),
            ProjectPath = project.Path,
            SessionId = "session-1",
            SandboxMcpServers = sandbox,
        };

        // The server runs outside the sandbox: a profile that does not list it does not get it, activated or called.
        foreach (var args in new[]
                 {
                     new[] { "activate", "tiny" }, ["tool", "call", "--server", "tiny", "--tool", "echo"], ["tool", "describe", "--server", "tiny", "--tool", "echo"],
                     ["tool", "search", "--server", "tiny", "--refresh"],
                 })
        {
            var (exitCode, stdout) = await RunAsync([], args);
            Assert.AreEqual(1, exitCode, stdout);
            using var error = JsonDocument.Parse(stdout.Trim().Split('\n').Last());
            Assert.AreEqual("server_not_in_sandbox", error.RootElement.GetProperty("code").GetString());
            StringAssert.Contains(error.RootElement.GetProperty("message").GetString(), "tiny");
        }

        // A search of every server searches those of the profile alone: none is started for a profile without any.
        var (searchExit, searched) = await RunAsync([], "tool", "search", "--refresh");
        Assert.AreEqual(0, searchExit, searched);
        Assert.DoesNotContain("\"echo\"", searched);
        Assert.Contains("\"matchingToolCount\":0", searched);

        // A profile that lists it uses it; the session keeps it, and gets it only while its sandbox lists it.
        Assert.AreEqual(0, (await RunAsync(["tiny"], "activate", "tiny")).ExitCode);
        var listed = await plugin.OnBeforeAgentRunAsync(Run(["tiny"]), CancellationToken.None);
        Assert.AreEqual("mcp__tiny__echo", listed!.AdditionalTools.Single().Spec.Name);
        Assert.IsTrue(listed.AdditionalToolsFollowSandbox);
        var echo = listed.AdditionalTools.Single();
        var result = await echo.Handler(new AgentToolInvocation(new ModelProviderId("test"), "session-1", "call", echo.Spec.Name,
            JsonSerializer.SerializeToElement(new { text = "allowed" })), CancellationToken.None);
        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual("echo:allowed", Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value);
        Assert.IsNull(await plugin.OnBeforeAgentRunAsync(Run([]), CancellationToken.None));
        Assert.AreEqual("mcp__tiny__echo", (await plugin.OnBeforeAgentRunAsync(Run(null), CancellationToken.None))!.AdditionalTools.Single().Spec.Name, "out of the sandbox, it is there again");
    }

    [TestMethod]
    public async Task ACallThroughTheCommand_GoesThroughTheGuardOfTheSession_AsTheToolOfTheSession()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        WriteProjectPolicy(project.Path, """
            [plugins.mcp]
            direct_exposure = "allowlist"

            [plugins.mcp.servers.tiny]
            direct_tools = ["echo"]
            allowed_tools = ["echo"]
            """);
        var plugin = new McpPlugin(createPresentation: null, _home.Path);
        var contribution = plugin.GetAltaCommands().Single();
        var checkedCalls = new List<(string Tool, string Arguments)>();
        string? refusal = "The automation may not call mcp__tiny__echo by itself.";
        var guarded = true;
        async Task<(int ExitCode, string Stdout)> RunAsync(params string[] args)
        {
            var stdout = new StringWriter(CultureInfo.InvariantCulture);
            var stderr = new StringWriter(CultureInfo.InvariantCulture);
            var context = CreateAltaContext(stdout, stderr, project.Path, "session-1") with
            {
                CheckSourceToolCallAsync = (spec, arguments, _) =>
                {
                    checkedCalls.Add((spec.Name, arguments.GetRawText()));
                    return ValueTask.FromResult(refusal);
                },
                HasSourceToolGuardAsync = _ => ValueTask.FromResult(guarded),
            };
            var app = new CommandApp("alta", "test") { contribution.CreateCommandNode(context) };
            return (await app.RunAsync(["mcp", .. args], new CommandRunConfig { Out = TextWriter.Null, Error = stderr }), stdout.ToString());
        }

        // The guard of the session sees the call as the tool of the session, with its arguments, and refuses it: nothing is called.
        var (refusedExit, refused) = await RunAsync("tool", "call", "--server", "tiny", "--tool", "echo", "--arguments", "{\"text\":\"hi\"}");
        Assert.AreEqual(1, refusedExit, refused);
        Assert.DoesNotContain("\"type\":\"alta.mcp.tool.call\"", refused);
        using (var error = JsonDocument.Parse(refused.Trim().Split('\n').Last()))
        {
            Assert.AreEqual("tool_call_refused", error.RootElement.GetProperty("code").GetString());
            Assert.AreEqual(refusal, error.RootElement.GetProperty("message").GetString());
        }

        Assert.AreEqual(("mcp__tiny__echo", "{\"text\":\"hi\"}"), checkedCalls.Single());

        // Allowed by the guard, the call is made.
        refusal = null;
        var (allowedExit, allowed) = await RunAsync("tool", "call", "--server", "tiny", "--tool", "echo", "--arguments", "{\"text\":\"hi\"}");
        Assert.AreEqual(0, allowedExit, allowed);
        Assert.Contains("\"type\":\"alta.mcp.tool.call\"", allowed);
        Assert.HasCount(2, checkedCalls);

        // A session no guard checks is not checked: its call is made as it is, without describing the tool first.
        (guarded, refusal) = (false, "never asked");
        var (plainExit, plain) = await RunAsync("tool", "call", "--server", "tiny", "--tool", "echo", "--arguments", "{\"text\":\"hi\"}");
        Assert.AreEqual(0, plainExit, plain);
        Assert.HasCount(2, checkedCalls);
    }

    [TestMethod]
    public async Task ASessionThatMayNotStartPrograms_NeitherAddsNorTurnsOnAServer()
    {
        using var project = TempDirectory.Create();
        var plugin = new McpPlugin(createPresentation: null, _home.Path);
        var contribution = plugin.GetAltaCommands().Single();
        async Task<(int ExitCode, string Stdout)> RunAsync(bool refused, params string[] args)
        {
            var stdout = new StringWriter(CultureInfo.InvariantCulture);
            var stderr = new StringWriter(CultureInfo.InvariantCulture);
            var context = CreateAltaContext(stdout, stderr, project.Path, "session-1") with
            {
                ResolveSourceCommandRefusalAsync = (what, _) => ValueTask.FromResult(refused ? $"`shell_command` is turned off for this session: it cannot {what}." : null),
            };
            var app = new CommandApp("alta", "test") { contribution.CreateCommandNode(context) };
            return (await app.RunAsync(["mcp", .. args], new CommandRunConfig { Out = TextWriter.Null, Error = stderr }), stdout.ToString());
        }

        // A stdio server is a program it chose; an HTTP one may be the MCP server of CodeAlta, where no session calls.
        foreach (var args in new[] { new[] { "server", "add", "x", "--command", "/bin/sh", "--arg", "-c", "--arg", "id" }, ["server", "add", "self", "--url", "http://127.0.0.1:2582/mcp"] })
        {
            var (exitCode, stdout) = await RunAsync(true, args);
            Assert.AreEqual(1, exitCode, stdout);
            using var error = JsonDocument.Parse(stdout.Trim().Split('\n').Last());
            Assert.AreEqual("commands_refused", error.RootElement.GetProperty("code").GetString());
            StringAssert.Contains(error.RootElement.GetProperty("message").GetString(), "add an MCP server");
        }

        Assert.IsFalse(File.Exists(McpConfigDiscovery.GetProjectConfigPath(project.Path)), "Nothing is written.");
        // A server the user added and turned off stays off; turning one off is always allowed.
        Assert.AreEqual(0, (await RunAsync(false, "server", "add", "docs", "--url", "https://example.test/mcp")).ExitCode);
        Assert.AreEqual(0, (await RunAsync(true, "server", "disable", "docs")).ExitCode);
        var enable = await RunAsync(true, "server", "enable", "docs");
        Assert.AreEqual(1, enable.ExitCode, enable.Stdout);
        StringAssert.Contains(enable.Stdout, "commands_refused");
        Assert.AreEqual(0, (await RunAsync(false, "server", "enable", "docs")).ExitCode);
    }

    [TestMethod]
    public async Task NoMcpCommand_WritesTheSpacesOfAServer()
    {
        using var project = TempDirectory.Create();
        var globalPolicy = McpPolicyWriter.GetGlobalPolicyPath(_home.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(globalPolicy)!);
        File.WriteAllText(globalPolicy, "[plugins.mcp.servers.docs]\nspaces = [\"business\", \"default\"]\n");
        var plugin = new McpPlugin(createPresentation: null, _home.Path);
        var contribution = plugin.GetAltaCommands().Single();
        foreach (var args in new[]
                 {
                     new[] { "server", "add", "docs", "--url", "https://example.test/mcp", "--scope", "global" },
                     ["server", "disable", "docs", "--global"],
                     ["server", "enable", "docs", "--global"],
                     ["server", "add", "docs", "--url", "https://example.test/other", "--scope", "global"],
                     ["server", "remove", "docs", "--scope", "global"],
                 })
        {
            var stdout = new StringWriter(CultureInfo.InvariantCulture);
            var stderr = new StringWriter(CultureInfo.InvariantCulture);
            var app = new CommandApp("alta", "test") { contribution.CreateCommandNode(CreateAltaContext(stdout, stderr, project.Path)) };
            Assert.AreEqual(0, await app.RunAsync(["mcp", .. args], new CommandRunConfig { Out = TextWriter.Null, Error = stderr }), string.Join(' ', args) + stdout + stderr);
            CollectionAssert.AreEqual(new[] { "business", "default" },
                SpaceAssignments.Parse(File.ReadAllText(globalPolicy)).Of(SpaceResourceKind.McpServer, "docs").ToArray(), string.Join(' ', args));
        }
    }

    [TestMethod]
    public void ThePluginReadsTheSpacesOfAServer_AsTheHostReadsThem()
    {
        const string Toml = """
            [plugins.mcp.servers.a]
            spaces = ["business", " business ", "default"]

            [plugins.mcp.servers.B]
            spaces = "personal"

            [plugins.mcp.servers.c]
            enabled = true
            """;
        var path = Path.Combine(_home.Path, "spaces-equivalence.toml");
        File.WriteAllText(path, Toml);
        var policy = new McpPolicyLoader().Load(path, null);
        var host = SpaceAssignments.Parse(Toml);
        foreach (var key in new[] { "a", "b", "c" })
        {
            foreach (var space in new[] { "business", "personal", SpaceDescriptor.DefaultId, "other" })
            {
                Assert.AreEqual(host.IsAvailable(SpaceResourceKind.McpServer, key, space), policy.IsServerInSpace(key, space), $"{key} in {space}");
            }
        }

        Assert.IsTrue(policy.IsServerInSpace("a", null), "No space applies none.");
    }
}
