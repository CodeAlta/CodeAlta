using System.Text.Json;
using CodeAlta.Plugin.Mcp;

namespace CodeAlta.Tests;

// What the MCP window of a session shows: the servers it uses, the tools it has and the ones it could activate.
[TestClass]
public sealed class McpSessionViewTests
{
    [TestMethod]
    public async Task DescribeSession_ShowsTheToolsListedBefore_AndWhatTheSessionActivated()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(Path.Combine(project.Path, ".alta", "mcp.json"), """
            { "mcpServers": { "docs": { "command": "docs-server" }, "git": { "command": "git-server" }, "web": { "url": "https://example.test/mcp" }, "off": { "command": "off-server" } } }
            """);
        File.WriteAllText(Path.Combine(project.Path, ".alta", "config.toml"), """
            [plugins.mcp.servers.git]
            disabled_tools = ["blame"]

            [plugins.mcp.servers.off]
            enabled = false
            """);
        // The lists CodeAlta keeps of the tools of docs and git; web was never listed.
        var definitions = new McpConfigCache().Discover(project.Path, new McpHome(home.Path, null)).EffectiveServers.ToDictionary(static server => server.Definition.Key, static server => server.Definition);
        var cache = new McpToolListCache(McpToolListCache.FolderOf(home.Path));
        cache.Write(definitions["docs"], [Tool("docs", "search", "Searches the documentation"), Tool("docs", "fetch", null), Tool("docs", "view", null, ["app"])]);
        cache.Write(definitions["git"], [Tool("git", "log", "Shows the history"), Tool("git", "blame", null)]);

        await using var plugin = new McpPlugin(createPresentation: null, home.Path);
        var scope = McpActivationState.ResolveScopeKey("session-a", project.Path);
        plugin.ActivationState.ActivateServers(scope, ["docs"]);
        plugin.ActivationState.ActivateTools(scope, [("git", "log")]);
        plugin.ActivationState.UpdateToolCounts(scope, new Dictionary<string, int>(StringComparer.Ordinal) { ["docs"] = 2, ["git"] = 1 });
        var snapshot = new McpManagementService(home.Path).RefreshSnapshot(new McpManagementRequest { ProjectDirectory = project.Path });

        var servers = plugin.DescribeSession(snapshot, "session-a").ToDictionary(static server => server.Server.Key);

        CollectionAssert.AreEqual(new[] { "docs", "git", "off", "web" }, plugin.DescribeSession(snapshot, "session-a").Select(static server => server.Server.Key).ToArray());
        // The whole server: every tool of the model, not the one only its view calls.
        Assert.IsTrue(servers["docs"].Activated);
        Assert.AreEqual(2, servers["docs"].ActiveToolCount);
        CollectionAssert.AreEqual(new[] { "fetch:True", "search:True" }, servers["docs"].Tools.Select(static tool => $"{tool.Name}:{tool.Active}").ToArray());
        Assert.AreEqual("Searches the documentation", servers["docs"].Tools.Single(static tool => tool.Name == "search").Description);
        Assert.AreEqual("query", servers["docs"].Tools[0].Arguments.Single().Name);
        Assert.IsNotNull(servers["docs"].ListedAt);
        // One tool of a server: the server is used, not activated; a tool the policy turns off is neither enabled nor active.
        Assert.IsFalse(servers["git"].Activated);
        Assert.IsTrue(servers["git"].InUse);
        CollectionAssert.AreEqual(new[] { "blame:False:False", "log:True:True" }, servers["git"].Tools.Select(static tool => $"{tool.Name}:{tool.Enabled}:{tool.Active}").ToArray());
        Assert.IsFalse(servers["web"].InUse);
        Assert.IsNull(servers["web"].ListedAt);
        Assert.AreEqual(0, servers["web"].Tools.Count);
        Assert.AreEqual(McpManagementServerState.Disabled, servers["off"].Server.State);

        // Another session activated nothing; without the plugin, nothing is activated either.
        Assert.IsFalse(plugin.DescribeSession(snapshot, "session-b").Any(static server => server.InUse || server.Tools.Any(static tool => tool.Active)));
        var described = McpPlugin.DescribeServers(snapshot, home.Path);
        Assert.IsFalse(described.Any(static server => server.InUse));
        Assert.AreEqual(2, described.Single(static server => server.Server.Key == "docs").Tools.Count);
    }

    [TestMethod]
    public async Task DescribeSession_TracksUsedAndEagerTools_WithoutPromotingExplicitActivations()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(Path.Combine(project.Path, ".alta", "mcp.json"), """
            { "mcpServers": { "roslynk": { "command": "roslynk-server" } } }
            """);
        File.WriteAllText(Path.Combine(project.Path, ".alta", "config.toml"), """
            [plugins.mcp.servers.roslynk]
            disabled_tools = ["blocked"]
            """);
        var definitions = new McpConfigCache().Discover(project.Path, new McpHome(home.Path, null)).EffectiveServers
            .ToDictionary(static server => server.Definition.Key, static server => server.Definition);
        var cache = new McpToolListCache(McpToolListCache.FolderOf(home.Path));
        cache.Write(definitions["roslynk"], [
            Tool("roslynk", "apply_patch", "Applies a patch"),
            Tool("roslynk", "find_dead_code", "Finds unused code"),
            Tool("roslynk", "extract_method", "Extracts a method"),
            Tool("roslynk", "blocked", "Turned off by policy"),
        ]);

        await using var plugin = new McpPlugin(createPresentation: null, home.Path);
        var scope = McpActivationState.ResolveScopeKey("session-a", project.Path);
        plugin.ActivationState.RecordUsedTool(scope, "roslynk", "apply_patch");
        plugin.ActivationState.RecordUsedTool(scope, "roslynk", "blocked");
        plugin.ActivationState.SetEagerTools(scope, [("roslynk", "find_dead_code")]);

        // Recording usage or eager tools must NOT mutate explicit activations used by OnBeforeAgentRunAsync.
        Assert.IsEmpty(plugin.ActivationState.GetUsedServers(scope));
        Assert.IsEmpty(plugin.ActivationState.GetActiveServers(scope));
        Assert.IsEmpty(plugin.ActivationState.GetActiveTools(scope));

        var snapshot = new McpManagementService(home.Path).RefreshSnapshot(new McpManagementRequest { ProjectDirectory = project.Path });
        var server = plugin.DescribeSession(snapshot, "session-a").Single();
        Assert.IsFalse(server.Activated);
        Assert.IsTrue(server.InUse);
        Assert.AreEqual(2, server.ActiveToolCount);
        CollectionAssert.AreEqual(
            new[] { "apply_patch:True:True:True", "blocked:False:False:False", "extract_method:True:False:False", "find_dead_code:True:True:False" },
            server.Tools.Select(static tool => $"{tool.Name}:{tool.Enabled}:{tool.Active}:{tool.Used}").ToArray());

        // Composer status reflects the active/used tools for session-a, while session-b stays untouched.
        var statusA = plugin.CreateStatus(snapshot, "session-a");
        Assert.IsNotNull(statusA);
        Assert.AreEqual(CodeAlta.Plugins.Abstractions.PluginStatusTone.Success, statusA.Tone);
        StringAssert.Contains(statusA.Text, "active tools 2");
        var tested = snapshot with { Summary = snapshot.Summary with { TotalToolCount = 4, ExposedToolCount = 3 } };
        StringAssert.Contains(plugin.CreateStatus(tested, "session-a")!.Text, "active tools 2");
        var statusB = plugin.CreateStatus(snapshot, "session-b");
        Assert.IsNotNull(statusB);
        Assert.AreEqual(CodeAlta.Plugins.Abstractions.PluginStatusTone.Info, statusB.Tone);
        StringAssert.Contains(statusB.Text, "tools not loaded");

        // Clearing eager tools keeps used tools active and drops the no-longer-eager tool.
        plugin.ActivationState.SetEagerTools(scope, []);
        var afterClear = plugin.DescribeSession(snapshot, "session-a").Single();
        Assert.AreEqual(1, afterClear.ActiveToolCount);
        Assert.IsFalse(afterClear.Tools.Single(static t => t.Name == "find_dead_code").Active);
        Assert.IsTrue(afterClear.Tools.Single(static t => t.Name == "apply_patch").Used);
    }

    [TestMethod]
    public async Task DescribeSession_MergesPersistedObservedActivity_ForReloadedSessions()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(Path.Combine(project.Path, ".alta", "mcp.json"), """
            { "mcpServers": { "docs": { "command": "docs-server" }, "roslynk": { "command": "roslynk-server" }, "uncached": { "command": "uncached-server" } } }
            """);
        var definitions = new McpConfigCache().Discover(project.Path, new McpHome(home.Path, null)).EffectiveServers
            .ToDictionary(static server => server.Definition.Key, static server => server.Definition);
        var cache = new McpToolListCache(McpToolListCache.FolderOf(home.Path));
        cache.Write(definitions["docs"], [Tool("docs", "search", null), Tool("docs", "fetch", null)]);
        cache.Write(definitions["roslynk"], [Tool("roslynk", "apply_patch", null), Tool("roslynk", "find_dead_code", null), Tool("roslynk", "extract_method", null)]);

        var observed = new McpSessionObservedActivity(
            LoadedTools: ["mcp:docs"],
            DeferredLoadedToolNames: ["mcp__roslynk__find_dead_code"],
            CalledToolNames: ["mcp__roslynk__apply_patch", "mcp:uncached/ping"]);

        await using var plugin = new McpPlugin(createPresentation: null, home.Path);
        var snapshot = new McpManagementService(home.Path).RefreshSnapshot(new McpManagementRequest { ProjectDirectory = project.Path });
        var servers = plugin.DescribeSession(snapshot, "reloaded-session", observed).ToDictionary(static server => server.Server.Key);

        Assert.IsTrue(servers["docs"].Activated);
        Assert.IsTrue(servers["docs"].InUse);
        Assert.AreEqual(2, servers["docs"].ActiveToolCount);
        Assert.IsTrue(servers["docs"].Tools.All(static tool => tool.Active && !tool.Used));

        Assert.IsFalse(servers["roslynk"].Activated);
        Assert.IsTrue(servers["roslynk"].InUse);
        Assert.AreEqual(2, servers["roslynk"].ActiveToolCount);
        CollectionAssert.AreEqual(
            new[] { "apply_patch:True:True", "extract_method:False:False", "find_dead_code:True:False" },
            servers["roslynk"].Tools.Select(static tool => $"{tool.Name}:{tool.Active}:{tool.Used}").ToArray());

        Assert.IsFalse(servers["uncached"].Activated);
        Assert.IsTrue(servers["uncached"].InUse);
        Assert.AreEqual(1, servers["uncached"].ActiveToolCount);

        var status = plugin.CreateStatus(snapshot, "reloaded-session", observed);
        Assert.IsNotNull(status);
        Assert.AreEqual(CodeAlta.Plugins.Abstractions.PluginStatusTone.Success, status.Tone);
        StringAssert.Contains(status.Text, "active tools 5");
    }

    [TestMethod]
    public async Task UncachedAliases_UseRuntimeServerSuffixesAndDoNotDoubleCountRawNames()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(Path.Combine(project.Path, ".alta", "mcp.json"), """
            { "mcpServers": { "foo-bar": { "command": "a" }, "foo_bar": { "command": "b" }, "docs": { "command": "c" } } }
            """);
        await using var plugin = new McpPlugin(null, home.Path);
        var scope = McpActivationState.ResolveScopeKey("session", project.Path);
        plugin.ActivationState.RecordUsedTool(scope, "docs", "get-page");
        var snapshot = new McpManagementService(home.Path).RefreshSnapshot(new McpManagementRequest { ProjectDirectory = project.Path });
        var suffix = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("foo-bar"u8).AsSpan(0, 4));
        var observed = new McpSessionObservedActivity([], [], [$"mcp__foo_bar_h{suffix}__ping", "mcp__docs__get_page"]);
        var servers = plugin.DescribeSession(snapshot, "session", observed).ToDictionary(static server => server.Server.Key);
        Assert.AreEqual(1, servers["foo-bar"].ActiveToolCount);
        Assert.IsFalse(servers["foo_bar"].InUse);
        Assert.AreEqual(1, servers["docs"].ActiveToolCount);
    }

    [TestMethod]
    public void AToolOfAServer_CarriesTheVersionTheServerGivesOfItself_ForAPinOfAnAutomation()
    {
        var home = new McpHome(Path.GetTempPath(), null);
        Assert.AreEqual("1.4.2", McpPlugin.CreateAgentTool(Tool("k8s", "restart_pod", "Restarts a pod.") with { ServerVersion = "1.4.2" }, null, home, null).Spec.Version);
        Assert.IsNull(McpPlugin.CreateAgentTool(Tool("k8s", "restart_pod", "Restarts a pod."), null, home, null).Spec.Version, "a server that gives none");
    }

    private static McpRuntimeTool Tool(string server, string name, string? description, IReadOnlyList<string>? visibility = null)
        => new()
        {
            Server = server, Name = name, Alias = $"mcp__{server}__{name}", Description = description, Visibility = visibility,
            InputSchema = JsonDocument.Parse("""{"type":"object","properties":{"query":{"type":"string","description":"What to look for"}}}""").RootElement.Clone(),
        };

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory(string path) => Path = path;

        public string Path { get; }

        public static TempDirectory Create()
            => new(Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CodeAlta.McpSessionViewTests." + Guid.NewGuid().ToString("N"))).FullName);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { /* Best-effort cleanup of a temporary directory. */ }
        }
    }
}
