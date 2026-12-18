using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog;

namespace CodeAlta.Cli.Tests;

/// <summary>The plugins and the MCP servers a configuration marks required, and the MCP settings a run reads.</summary>
[TestClass]
public sealed class CliRequiredTests
{
    [TestMethod]
    public async Task OtherTools_DiscoveryHomeIgnoresProviderAndProcessVariablesAndAProfileReadsNothing()
    {
        using var root = new CliTestRoot();
        root.Variables["COPILOT_HOME"] = Path.Combine(root.Root, "not-used");
        root.Variables["CLAUDE_CONFIG_DIR"] = Path.Combine(root.Root, "not-used");
        Directory.CreateDirectory(root.Profile);
        var moved = Directory.CreateDirectory(Path.Combine(root.Home, "moved")).FullName;
        File.WriteAllText(Path.Combine(moved, "mcp-config.json"), """{ "mcpServers": { "moved-server": { "command": "node" } } }""");
        var options = root.Environment(new FakeProvider());
        Assert.AreEqual(Agent.OtherToolEnvironment.Empty, options.ToolEnvironment);
        var config = "[other_tools.copilot]\nfolder = '~/moved'\n";
        File.WriteAllText(Path.Combine(root.Profile, "config.toml"), config);
        var visible = await root.RunWithEnvironmentAsync(options, ["alta", "mcp", "list"]);
        Assert.AreEqual(0, visible.ExitCode, visible.Stderr);
        StringAssert.Contains(visible.Stdout, "moved-server");
        root.Variables["CODEALTA_HOME"] = root.Profile;
        var isolated = await root.RunAsync(new FakeProvider(), ["alta", "mcp", "list"]);
        Assert.AreEqual(0, isolated.ExitCode, isolated.Stderr);
        Assert.IsFalse(isolated.Stdout.Contains("moved-server", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task RequiredMcpServer_ThatCannotStart_StopsTheRunWithExitCode2()
    {
        using var root = new CliTestRoot();
        // A server of the profile that never starts: the run checks the required ones before the first turn.
        Directory.CreateDirectory(root.Profile);
        File.WriteAllText(Path.Combine(root.Profile, "mcp.json"), """{ "mcpServers": { "docs": { "command": "codealta-no-such-command" } } }""");
        var provider = new FakeProvider();

        var ghost = await root.RunAsync(provider, ["run", "--format", "jsonl", "-c", "plugins.mcp.servers.ghost.required=true", "hello"]);
        Assert.AreEqual(CliExitCodes.InvalidUsage, ghost.ExitCode, ghost.Stderr);
        var failure = Result(ghost).GetProperty("failure");
        Assert.AreEqual("required_unavailable", failure.GetProperty("kind").GetString());
        StringAssert.Contains(failure.GetProperty("message").GetString(), "'ghost'");
        StringAssert.Contains(failure.GetProperty("message").GetString(), "server_not_found");
        Assert.AreEqual(0, provider.Requests.Count, "No session ran.");

        // -c reaches the MCP policy: the server is turned off by the run, and a required server that is off fails.
        var off = await root.RunAsync(provider, ["run", "-c", "plugins.mcp.servers.docs.required=true", "-c", "plugins.mcp.servers.docs.enabled=false", "hello"]);
        Assert.AreEqual(CliExitCodes.InvalidUsage, off.ExitCode, off.Stderr);
        StringAssert.Contains(off.Stderr, "server_disabled");
        Assert.AreEqual(string.Empty, off.Stdout);

        var broken = await root.RunAsync(provider, ["run", "-c", "plugins.mcp.servers.docs.required=true", "hello"]);
        Assert.AreEqual(CliExitCodes.InvalidUsage, broken.ExitCode, broken.Stderr);
        StringAssert.Contains(broken.Stderr, "'docs'");

        // --no-mcp starts no server, and checks none.
        var noMcp = await root.RunAsync(provider, ["run", "--no-mcp", "-c", "plugins.mcp.servers.ghost.required=true", "hello"]);
        Assert.AreEqual(CliExitCodes.Completed, noMcp.ExitCode, noMcp.Stderr);
    }

    [TestMethod]
    public async Task RequiredPlugin_ThatDoesNotStart_StopsTheRunWithExitCode2()
    {
        using var root = new CliTestRoot();
        var provider = new FakeProvider();

        var missing = await root.RunAsync(provider, ["run", "--no-mcp", "-c", "plugins.codealta-no-such-plugin.required=true", "hello"]);
        Assert.AreEqual(CliExitCodes.InvalidUsage, missing.ExitCode, missing.Stderr);
        StringAssert.Contains(missing.Stderr, "'codealta-no-such-plugin'");

        var git = await root.RunAsync(provider, ["run", "--no-mcp", "-c", "plugins.git.required=true", "hello"]);
        Assert.AreEqual(CliExitCodes.Completed, git.ExitCode, git.Stderr);
        CollectionAssert.Contains(root.LastPlugins, "Git");

        // The same overlays control actual startup, not just the check after it.
        var off = await root.RunAsync(provider, ["run", "--no-mcp", "-c", "plugins.git.required=true", "-c", "plugins.git.enabled=false", "hello"]);
        Assert.AreEqual(CliExitCodes.InvalidUsage, off.ExitCode, off.Stderr);
        StringAssert.Contains(off.Stderr, "'git'");

        // A command that runs no session does not check: altacli alta mcp is how a required server is looked at.
        var alta = await root.RunAsync(provider, ["alta", "--no-mcp", "-c", "plugins.codealta-no-such-plugin.required=true", "session", "list"]);
        Assert.AreEqual(0, alta.ExitCode, alta.Stderr);
    }

    [TestMethod]
    public async Task ARequiredInheritedSourceIsNotSatisfiedByTheBuiltInOfTheSameName()
    {
        using var root = new CliTestRoot();
        var provider = new FakeProvider();
        var repository = root.ProjectRoot;
        var child = Directory.CreateDirectory(Path.Combine(repository, "app")).FullName;
        var environment = root.Environment(provider) with { CurrentDirectory = child };
        await new ProjectCatalog(new CatalogOptions { GlobalRoot = root.Profile }).UpsertFromPathAsync(repository);
        var config = Directory.CreateDirectory(Path.Combine(repository, ".alta")).FullName;
        File.WriteAllText(ProjectManifest.PathOf(repository), "[projects.app]\npath = \"app\"\n");
        File.WriteAllText(Path.Combine(config, "config.toml"), """
            [plugin_sources.git]
            git = "https://example.org/team/git"
            [plugins.git]
            required = true
            """);

        var run = await root.RunWithEnvironmentAsync(environment, ["run", "--no-mcp", "--format", "jsonl", "hello"]);
        Assert.AreEqual(2, run.ExitCode, run.Stderr);
        var failure = Result(run).GetProperty("failure");
        Assert.AreEqual("required_unavailable", failure.GetProperty("kind").GetString());
        StringAssert.Contains(failure.GetProperty("message").GetString(), "'git'");
        Assert.AreEqual(0, provider.Requests.Count);

        // A nearer policy can remove the requirement. The optional claim remains inert.
        var own = Directory.CreateDirectory(Path.Combine(child, ".alta")).FullName;
        File.WriteAllText(Path.Combine(own, "config.toml"), "[plugins.git]\nrequired = false\n");
        var optional = await root.RunWithEnvironmentAsync(environment, ["run", "--no-mcp", "hello"]);
        Assert.AreEqual(0, optional.ExitCode, optional.Stderr);
        CollectionAssert.Contains(root.LastPlugins, "Git");
    }

    [TestMethod]
    public async Task PendingSourceIsOptionalUntilRequiredByTheRunOrAcp()
    {
        using var root = new CliTestRoot();
        var provider = new FakeProvider();
        var config = Directory.CreateDirectory(Path.Combine(root.ProjectRoot, ".alta")).FullName;
        File.WriteAllText(Path.Combine(config, "config.toml"), "[plugin_sources.pending]\ngit = \"https://example.org/team/pending\"\n");
        var optional = await root.RunAsync(provider, ["run", "--no-mcp", "hello"]);
        Assert.AreEqual(0, optional.ExitCode, optional.Stderr);
        var run = await root.RunAsync(provider, ["run", "--no-mcp", "-c", "plugins.pending.required=true", "hello"]);
        Assert.AreEqual(2, run.ExitCode, run.Stderr);
        StringAssert.Contains(run.Stderr, "'pending'");

        using var errors = new StringWriter();
        var streams = new CliStreams { Stdin = TextReader.Null, StdinStream = Stream.Null, Stdout = Stream.Null, Stderr = errors };
        var exit = await CliApplication.RunAsync(["acp", "--no-mcp", "-c", "plugins.pending.required=true"], streams, root.Environment(provider), default);
        Assert.AreEqual(2, exit, errors.ToString());
        StringAssert.Contains(errors.ToString(), "'pending'");
        Assert.IsFalse(Directory.Exists(Path.Combine(root.Profile, "external-plugins")));
    }

    [TestMethod]
    public async Task AltaMcpCommands_WriteNoConfigurationFile()
    {
        using var root = new CliTestRoot();
        Directory.CreateDirectory(root.Profile);
        File.WriteAllText(Path.Combine(root.Profile, "mcp.json"), """{ "mcpServers": { "docs": { "command": "codealta-no-such-command" } } }""");
        var mcpJson = File.ReadAllText(Path.Combine(root.Profile, "mcp.json"));

        var disable = await root.RunAsync(new FakeProvider(), ["alta", "mcp", "server", "disable", "docs", "--global"]);
        var add = await root.RunAsync(new FakeProvider(), ["alta", "mcp", "server", "add", "other", "--command", "x", "--scope", "global"]);

        StringAssert.Contains(disable.Stdout, "read-only", disable.Stdout + disable.Stderr);
        StringAssert.Contains(add.Stdout, "read-only", add.Stdout + add.Stderr);
        Assert.IsFalse(File.Exists(Path.Combine(root.Profile, "config.toml")));
        Assert.AreEqual(mcpJson, File.ReadAllText(Path.Combine(root.Profile, "mcp.json")));
    }

    [TestMethod]
    public async Task Profile_UsesTheMcpServersOfTheProfile_AndNoneOfTheHome()
    {
        using var root = new CliTestRoot();
        // The servers of ~/.alta and those of another tool in the home: a separate profile reads none of them.
        Directory.CreateDirectory(root.Profile);
        File.WriteAllText(Path.Combine(root.Profile, "mcp.json"), """{ "mcpServers": { "home-server": { "command": "codealta-no-such-command" } } }""");
        Directory.CreateDirectory(Path.Combine(root.Home, ".copilot"));
        File.WriteAllText(Path.Combine(root.Home, ".copilot", "mcp-config.json"), """{ "mcpServers": { "copilot-server": { "command": "codealta-no-such-command" } } }""");
        var profile = Directory.CreateDirectory(Path.Combine(root.Root, "bench-profile")).FullName;
        var tinyServer = Path.Combine(AppContext.BaseDirectory, "CodeAlta.Tests.TinyMcpServer.dll");
        File.WriteAllText(Path.Combine(profile, "mcp.json"), JsonSerializer.Serialize(new { mcpServers = new { tiny = new { command = "dotnet", args = new[] { tinyServer } } } }));

        var visible = await root.RunAsync(new FakeProvider(), ["alta", "mcp", "list"]);
        Assert.AreEqual(0, visible.ExitCode, visible.Stderr);
        StringAssert.Contains(visible.Stdout, "home-server");
        StringAssert.Contains(visible.Stdout, "copilot-server", "The visible mode reads the configurations of other tools of the home.");

        var separate = await root.RunAsync(new FakeProvider(), ["alta", "--profile", profile, "mcp", "list"]);
        Assert.AreEqual(0, separate.ExitCode, separate.Stderr);
        StringAssert.Contains(separate.Stdout, "\"tiny\"");
        Assert.IsFalse(separate.Stdout.Contains("home-server", StringComparison.Ordinal), separate.Stdout);
        Assert.IsFalse(separate.Stdout.Contains("copilot-server", StringComparison.Ordinal), separate.Stdout);
        Assert.IsFalse(separate.Stdout.Contains(JsonSerializer.Serialize(root.Home)[1..^1], StringComparison.OrdinalIgnoreCase), "No file of the home is a source: " + separate.Stdout);

        // The server of the profile starts (dotnet is found on the PATH of the process), and what it caches is the profile's.
        var provider = new FakeProvider();
        var run = await root.RunWithEnvironmentAsync(root.Environment(provider) with { PluginEnvironment = null },
            ["run", "--profile", profile, "-c", "plugins.mcp.servers.tiny.required=true", "hello"]);
        Assert.AreEqual(CliExitCodes.Completed, run.ExitCode, run.Stderr);
        Assert.IsTrue(CliTestRoot.Files(profile).Any(static file => file.StartsWith("cache/mcp/tools/", StringComparison.Ordinal)), string.Join(", ", CliTestRoot.Files(profile)));
        Assert.IsFalse(Directory.Exists(Path.Combine(root.Profile, "cache")), "Nothing is cached in ~/.alta.");
    }

    [TestMethod]
    public async Task DirectExposureAndRequired_WorkWithoutCodeMode_AndAcrossParallelFreshFolders()
    {
        using var root = new CliTestRoot();
        var tinyServer = Path.Combine(AppContext.BaseDirectory, "CodeAlta.Tests.TinyMcpServer.dll");
        var folderA = Directory.CreateDirectory(Path.Combine(root.Root, "proj-a")).FullName;
        var folderB = Directory.CreateDirectory(Path.Combine(root.Root, "proj-b")).FullName;
        var mcpJson = JsonSerializer.Serialize(new { mcpServers = new { probe = new { command = "dotnet", args = new[] { tinyServer } } } });
        File.WriteAllText(Path.Combine(folderA, ".mcp.json"), mcpJson);
        File.WriteAllText(Path.Combine(folderB, ".mcp.json"), mcpJson);

        // Exact Issue #678 scenario: --code-mode=off, --disable-tools alta,web, direct_exposure="all", required=true, discover_in_prompt=false.
        var providerA = new FakeProvider();
        providerA.Turns.Enqueue(FakeProvider.CallTool("mcp__probe__echo", """{"text":"from-a"}"""));
        providerA.Turns.Enqueue((request, _, _) =>
        {
            var toolResult = request.Conversation.SelectMany(static m => m.Parts).OfType<AgentMessagePart.ToolResult>().Single();
            var value = string.Concat(toolResult.Result.Items.OfType<AgentToolResultItem.Text>().Select(static t => t.Value));
            return Task.FromResult(FakeProvider.Answer(value));
        });

        var runA = await root.RunWithEnvironmentAsync(
            root.Environment(providerA) with { CurrentDirectory = folderA, PluginEnvironment = null },
            [
                "run", "--isolated", "--no-skills", "--no-sub-sessions", "--disable-tools", "alta,web",
                "--code-mode=off",
                "-c", "plugins.mcp.servers.probe.direct_exposure=\"all\"",
                "-c", "plugins.mcp.servers.probe.required=true",
                "-c", "plugins.mcp.discover_in_prompt=false",
                "get secret",
            ]);
        Assert.AreEqual(CliExitCodes.Completed, runA.ExitCode, runA.Stderr);
        Assert.AreEqual("echo:from-a", runA.Stdout.Trim());
        var firstTurnA = providerA.Requests.First();
        Assert.IsTrue(firstTurnA.Tools.Any(static t => t.Spec.Name == "mcp__probe__echo" && t.Spec.Exposure == AgentToolExposure.Direct && !t.Spec.Deferred));
        Assert.IsFalse(firstTurnA.Tools.Any(static t => t.Spec.Name is "exec" or "alta"));

        // Parallel runs in two folders with the same server key (`probe`) sharing ~/.alta cache do not clobber each other.
        var provider1 = new FakeProvider();
        var provider2 = new FakeProvider();
        var task1 = root.RunWithEnvironmentAsync(
            root.Environment(provider1) with { CurrentDirectory = folderA, PluginEnvironment = null },
            [
                "run", "--isolated", "--no-skills", "--no-sub-sessions", "--disable-tools", "alta,web",
                "--code-mode=on",
                "-c", "plugins.mcp.servers.probe.direct_exposure=\"all\"",
                "-c", "plugins.mcp.servers.probe.required=true",
                "-c", "plugins.mcp.discover_in_prompt=false",
                "parallel-a",
            ]);
        var task2 = root.RunWithEnvironmentAsync(
            root.Environment(provider2) with { CurrentDirectory = folderB, PluginEnvironment = null },
            [
                "run", "--isolated", "--no-skills", "--no-sub-sessions", "--disable-tools", "alta,web",
                "--code-mode=on",
                "-c", "plugins.mcp.servers.probe.direct_exposure=\"all\"",
                "-c", "plugins.mcp.servers.probe.required=true",
                "-c", "plugins.mcp.discover_in_prompt=false",
                "parallel-b",
            ]);
        var results = await Task.WhenAll(task1, task2);
        Assert.AreEqual(CliExitCodes.Completed, results[0].ExitCode, results[0].Stderr);
        Assert.AreEqual(CliExitCodes.Completed, results[1].ExitCode, results[1].Stderr);
        Assert.IsTrue(provider1.Requests.First().Tools.Any(static t => t.Spec.Name == "mcp__probe__echo" && t.Spec.Exposure == AgentToolExposure.Direct));
        Assert.IsTrue(provider2.Requests.First().Tools.Any(static t => t.Spec.Name == "mcp__probe__echo" && t.Spec.Exposure == AgentToolExposure.Direct));
    }

    [TestMethod]
    public async Task ActivateMcpFlag_AndPolicyActivate_ExposeDirectToolsFromColdCacheWithoutCodeMode()
    {
        using var root = new CliTestRoot();
        var tinyServer = Path.Combine(AppContext.BaseDirectory, "CodeAlta.Tests.TinyMcpServer.dll");
        File.WriteAllText(Path.Combine(root.ProjectRoot, ".mcp.json"),
            JsonSerializer.Serialize(new { mcpServers = new { probe = new { command = "dotnet", args = new[] { tinyServer } } } }));

        // 1. Policy activate = true on a cold cache without required=true and without direct_exposure.
        var policyProvider = new FakeProvider();
        policyProvider.Turns.Enqueue(FakeProvider.CallTool("mcp__probe__echo", """{"text":"policy"}"""));
        policyProvider.Turns.Enqueue((request, _, _) =>
        {
            var toolResult = request.Conversation.SelectMany(static m => m.Parts).OfType<AgentMessagePart.ToolResult>().Single();
            var value = string.Concat(toolResult.Result.Items.OfType<AgentToolResultItem.Text>().Select(static t => t.Value));
            return Task.FromResult(FakeProvider.Answer(value));
        });
        var policyRun = await root.RunWithEnvironmentAsync(
            root.Environment(policyProvider) with { PluginEnvironment = null },
            [
                "run", "--isolated", "--no-skills", "--no-sub-sessions", "--disable-tools", "alta,web",
                "--code-mode", "off",
                "-c", "plugins.mcp.servers.probe.activate=true",
                "policy prompt",
            ]);
        Assert.AreEqual(CliExitCodes.Completed, policyRun.ExitCode, policyRun.Stderr);
        Assert.AreEqual("echo:policy", policyRun.Stdout.Trim());
        var policyFirstTurn = policyProvider.Requests.First();
        Assert.IsTrue(policyFirstTurn.Tools.Any(static t => t.Spec.Name == "mcp__probe__echo" && t.Spec.Exposure == AgentToolExposure.Direct && !t.Spec.Deferred));
        Assert.IsFalse(policyFirstTurn.Tools.Any(static t => t.Spec.Name is "exec" or "alta"));
        // Verify `--code-mode off` (space separated) did NOT swallow `off` into the prompt.
        var userText = string.Concat(policyFirstTurn.Conversation.First(static m => m.Role == AgentConversationRole.User).Parts.OfType<AgentMessagePart.Text>().Select(static p => p.Value));
        Assert.AreEqual("policy prompt", userText);

        // 2. --activate-mcp probe on a fresh profile (cold cache) with --code-mode off.
        var freshProfile = Directory.CreateDirectory(Path.Combine(root.Root, "fresh-profile")).FullName;
        var flagProvider = new FakeProvider();
        var flagRun = await root.RunWithEnvironmentAsync(
            root.Environment(flagProvider) with { PluginEnvironment = null },
            [
                "run", "--profile", freshProfile, "--no-skills", "--no-sub-sessions", "--disable-tools", "alta,web",
                "--code-mode", "off",
                "--activate-mcp", "probe",
                "flag prompt",
            ]);
        Assert.AreEqual(CliExitCodes.Completed, flagRun.ExitCode, flagRun.Stderr);
        var flagFirstTurn = flagProvider.Requests.First();
        Assert.IsTrue(flagFirstTurn.Tools.Any(static t => t.Spec.Name == "mcp__probe__echo" && t.Spec.Exposure == AgentToolExposure.Direct && !t.Spec.Deferred));
        Assert.IsFalse(flagFirstTurn.Tools.Any(static t => t.Spec.Name is "exec" or "alta"));

        // 3. --activate-mcp validation and failure modes.
        var unknown = await root.RunAsync(new FakeProvider(), ["run", "--format", "jsonl", "--activate-mcp", "ghost", "hello"]);
        Assert.AreEqual(CliExitCodes.InvalidUsage, unknown.ExitCode, unknown.Stderr);
        Assert.AreEqual("required_unavailable", Result(unknown).GetProperty("failure").GetProperty("kind").GetString());
        StringAssert.Contains(Result(unknown).GetProperty("failure").GetProperty("message").GetString(), "--activate-mcp");

        var conflict = await root.RunAsync(new FakeProvider(), ["run", "--no-mcp", "--activate-mcp", "probe", "hello"]);
        Assert.AreEqual(CliExitCodes.InvalidUsage, conflict.ExitCode, conflict.Stderr);
        StringAssert.Contains(conflict.Stderr, "--activate-mcp");

        var blank = await root.RunAsync(new FakeProvider(), ["run", "--activate-mcp", ",", "hello"]);
        Assert.AreEqual(CliExitCodes.InvalidUsage, blank.ExitCode, blank.Stderr);
        var missing = await root.RunAsync(new FakeProvider(), ["run", "--format", "jsonl", "--activate-mcp"]);
        Assert.AreEqual(CliExitCodes.InvalidUsage, missing.ExitCode, missing.Stderr);
        Assert.AreEqual("invalid_usage", Result(missing).GetProperty("failure").GetProperty("kind").GetString());
    }

    [TestMethod]
    public async Task ActivateMcp_UsesTheSessionSandboxAndChecksTheActualConnection()
    {
        using var root = new CliTestRoot();
        var log = Path.Combine(root.Root, "server.log");
        var tinyServer = Path.Combine(AppContext.BaseDirectory, "CodeAlta.Tests.TinyMcpServer.dll");
        var server = new { command = "dotnet", args = new[] { tinyServer }, env = new { MCP_TEST_LOG = log } };
        File.WriteAllText(Path.Combine(root.ProjectRoot, ".mcp.json"), JsonSerializer.Serialize(new { mcpServers = new { probe = server } }));
        var provider = new FakeProvider();
        var environment = root.Environment(provider) with { PluginEnvironment = null };
        var blocked = await root.RunWithEnvironmentAsync(environment,
            ["run", "--sandbox", "strict", "--activate-mcp", "probe", "--format", "jsonl", "hello"]);
        Assert.IsFalse(File.Exists(log), "Even the startup check must not start a server outside the sandbox allowlist.");
        Assert.AreEqual(CliExitCodes.InvalidUsage, blocked.ExitCode, blocked.Stderr);
        StringAssert.Contains(Result(blocked).GetProperty("failure").GetProperty("message").GetString(), "sandbox");
        Assert.AreEqual(0, provider.Requests.Count);

        var otherSpace = await root.RunWithEnvironmentAsync(environment,
            ["run", "--activate-mcp", "probe", "-c", "plugins.mcp.servers.probe.spaces=['other']", "hello"]);
        Assert.IsFalse(File.Exists(log));
        Assert.AreEqual(CliExitCodes.InvalidUsage, otherSpace.ExitCode, otherSpace.Stderr);
        StringAssert.Contains(otherSpace.Stderr, "server_not_in_space");

        var sessionId = Guid.CreateVersion7().ToString();
        var allowed = await root.RunWithEnvironmentAsync(environment,
            ["run", "--session-id", sessionId, "--activate-mcp", " probe,probe ", "--activate-mcp=probe", "--code-mode", "off", "hello"]);
        Assert.AreEqual(CliExitCodes.Completed, allowed.ExitCode, allowed.Stderr);
        Assert.AreEqual(1, File.ReadLines(log).Count(static line => line == "LIST"));
        Assert.AreEqual(1, provider.Requests.Single().Tools.Count(static tool => tool.Spec.Name == "mcp__probe__echo"));

        // A resume uses the original project's definition, not the current folder's. The flag isn't journaled.
        var elsewhere = environment with { CurrentDirectory = Directory.CreateDirectory(Path.Combine(root.Root, "elsewhere")).FullName };
        var resumed = await root.RunWithEnvironmentAsync(elsewhere, ["run", "--resume", sessionId, "--code-mode", "off", "again"]);
        Assert.AreEqual(CliExitCodes.Completed, resumed.ExitCode, resumed.Stderr);
        Assert.IsFalse(provider.Requests.Last().Tools.Any(static tool => tool.Spec.Name == "mcp__probe__echo"));
        var only = await root.RunWithEnvironmentAsync(elsewhere, ["run", "--resume", sessionId, "--activate-mcp", "probe", "--code-mode", "only", "hello"]);
        Assert.AreEqual(CliExitCodes.Completed, only.ExitCode, only.Stderr);
        Assert.AreEqual(2, File.ReadLines(log).Count(static line => line == "LIST"));
        Assert.IsTrue(provider.Requests.Last().Tools.Any(static tool => tool.Spec.Name == "exec"));
        Assert.IsFalse(provider.Requests.Last().Tools.Any(static tool => tool.Spec.Name == "mcp__probe__echo"));
    }

    [TestMethod]
    public async Task CodeModeOption_AcceptsSpaceSeparatedValue_AndRejectsInvalidOrMissingValues()
    {
        using var root = new CliTestRoot();

        // --code-mode off (with space) disables exec and preserves the prompt intact.
        var offProvider = new FakeProvider();
        var off = await root.RunAsync(offProvider, ["run", "--no-mcp", "--ephemeral", "--code-mode", "off", "hello world"]);
        Assert.AreEqual(CliExitCodes.Completed, off.ExitCode, off.Stderr);
        var offTurn = offProvider.Requests.First();
        Assert.IsFalse(offTurn.Tools.Any(static t => t.Spec.Name == "exec"));
        var offPrompt = string.Concat(offTurn.Conversation.First(static m => m.Role == AgentConversationRole.User).Parts.OfType<AgentMessagePart.Text>().Select(static p => p.Value));
        Assert.AreEqual("hello world", offPrompt);

        // --code-mode on (with space) enables exec and preserves the prompt intact.
        var onProvider = new FakeProvider();
        var on = await root.RunAsync(onProvider, ["run", "--no-mcp", "--ephemeral", "--code-mode", "on", "hello world"]);
        Assert.AreEqual(CliExitCodes.Completed, on.ExitCode, on.Stderr);
        var onTurn = onProvider.Requests.First();
        Assert.IsTrue(onTurn.Tools.Any(static t => t.Spec.Name == "exec"));
        var onPrompt = string.Concat(onTurn.Conversation.First(static m => m.Role == AgentConversationRole.User).Parts.OfType<AgentMessagePart.Text>().Select(static p => p.Value));
        Assert.AreEqual("hello world", onPrompt);

        // --code-mode with an invalid mode fails fast with exit code 2 (does not silently default to "on" and leak into prompt).
        var invalidProvider = new FakeProvider();
        var invalid = await root.RunAsync(invalidProvider, ["run", "--no-mcp", "--ephemeral", "--code-mode", "bogus", "hello"]);
        Assert.AreEqual(CliExitCodes.InvalidUsage, invalid.ExitCode, invalid.Stderr);
        StringAssert.Contains(invalid.Stderr, "'bogus' is not a mode of Code Mode");
        Assert.AreEqual(0, invalidProvider.Requests.Count);

        // --code-mode without a value fails fast with exit code 2.
        var missing = await root.RunAsync(new FakeProvider(), ["run", "--no-mcp", "--ephemeral", "--code-mode"]);
        Assert.AreEqual(CliExitCodes.InvalidUsage, missing.ExitCode, missing.Stderr);

        using var errors = new StringWriter();
        var streams = new CliStreams { Stdin = TextReader.Null, StdinStream = Stream.Null, Stdout = Stream.Null, Stderr = errors };
        var acp = await CliApplication.RunAsync(["acp", "--code-mode", "bogus"], streams, root.Environment(new FakeProvider()), default);
        Assert.AreEqual(CliExitCodes.InvalidUsage, acp, errors.ToString());
        StringAssert.Contains(errors.ToString(), "'bogus' is not a mode of Code Mode");
    }

    private static JsonElement Result(CliRun run)
    {
        var last = JsonDocument.Parse(run.Lines[^1]).RootElement;
        Assert.AreEqual("_codealta/result", last.GetProperty("method").GetString());
        return last.GetProperty("params");
    }
}
