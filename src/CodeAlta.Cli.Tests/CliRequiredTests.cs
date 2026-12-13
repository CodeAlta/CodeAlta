using System.Text.Json;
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
        // A server of the profile that never starts: the run checks the required ones before its session.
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

    private static JsonElement Result(CliRun run)
    {
        var last = JsonDocument.Parse(run.Lines[^1]).RootElement;
        Assert.AreEqual("_codealta/result", last.GetProperty("method").GetString());
        return last.GetProperty("params");
    }
}
