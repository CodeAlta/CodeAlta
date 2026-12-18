using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent;
using CodeAlta.Plugin.Mcp;

namespace CodeAlta.Tests;

public sealed partial class McpRuntimeServiceTests
{
    [TestMethod]
    public async Task CachedCatalog_PreservesSchemasAndReadOnly_AndAnUnchangedListDoesNotExpire()
    {
        using var project = TempDirectory.Create();
        var (cache, definitions) = CreateCatalog(project.Path, "docs");
        var definition = definitions["docs"];
        McpCachedToolList Read() => cache.Read("docs", McpToolListCache.Fingerprint(definition))!;
        void Write(string output, bool readOnly)
        {
            using var document = JsonDocument.Parse(output);
            cache.Write(definition, [CatalogTool("docs", "search") with { OutputSchema = document.RootElement, ReadOnly = readOnly }]);
        }

        Write("""{"type":"object","required":["text"]}""", true);
        var list = Read();
        Assert.IsTrue(list.Tools.Single().ReadOnly);
        Assert.AreEqual("text", list.Tools.Single().OutputSchema!.Value.GetProperty("required")[0].GetString());

        // The timestamp makes a rewrite observable without depending on the resolution of the clock.
        var path = Directory.GetFiles(cache.Folder, "*.json").Single();
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(list with { ListedAt = DateTimeOffset.UnixEpoch }, McpToolListCacheJsonContext.Default.McpCachedToolList));
        Write("""{ "required": ["text"], "type": "object" }""", true);
        Assert.AreEqual(DateTimeOffset.UnixEpoch, Read().ListedAt);

        await using var service = new McpRuntimeService(_home.Path);
        var request = new McpRuntimeRequest { ProjectDirectory = project.Path };
        var tool = service.ListCachedTools(request).Deferred.Single();
        Assert.IsTrue(tool.ReadOnly);
        Assert.AreEqual("text", tool.OutputSchema!.Value.GetProperty("required")[0].GetString());
        Write("""{"type":"object","required":["title"]}""", true);
        Assert.AreEqual("title", Read().Tools.Single().OutputSchema!.Value.GetProperty("required")[0].GetString());
        Write("""{"type":"object","required":["title"]}""", false);
        Assert.IsFalse(Read().Tools.Single().ReadOnly);
    }

    [TestMethod]
    public async Task CachedCatalog_OlderListsDoNotGrantReadOnlyOrInventSchemas()
    {
        using var project = TempDirectory.Create();
        var (cache, definitions) = CreateCatalog(project.Path, "docs");
        var definition = definitions["docs"];
        cache.Write(definition, [CatalogTool("docs", "search"), CatalogTool("docs", "no_schema")]);
        var path = Directory.GetFiles(cache.Folder, "*.json").Single();
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        json.AsObject().Remove("serverTitle");
        json.AsObject().Remove("serverDescription");
        foreach (var item in json["tools"]!.AsArray())
        {
            item!.AsObject().Remove("outputSchema");
            item.AsObject().Remove("readOnly");
        }
        json["tools"]![1]!.AsObject().Remove("inputSchema");
        File.WriteAllText(path, json.ToJsonString());

        var list = cache.Read("docs", McpToolListCache.Fingerprint(definition))!;
        Assert.IsNull(list.ServerTitle);
        Assert.IsNull(list.ServerDescription);
        var cached = list.Tools[0];
        Assert.IsNull(cached.OutputSchema);
        Assert.IsNull(cached.ReadOnly);
        await using var service = new McpRuntimeService(_home.Path);
        var tool = service.ListCachedTools(new McpRuntimeRequest { ProjectDirectory = project.Path }).Deferred.Single();
        Assert.AreEqual("search", tool.Name);
        Assert.IsNull(tool.OutputSchema);
        Assert.IsFalse(tool.ReadOnly);
    }

    [TestMethod]
    public async Task CachedCatalog_ServerInfoSurvivesAStdioListingWithoutInstructionsOnlyInItsOwnScope()
    {
        using var project = TempDirectory.Create();
        using var other = TempDirectory.Create();
        var env = new Dictionary<string, string>
        {
            ["MCP_TEST_SERVER_TITLE"] = "  Tiny\n\t Library\u0001  ",
            ["MCP_TEST_SERVER_DESCRIPTION"] = "  Find\r\nbooks " + new string('中', 287) + "🔍more",
        };
        WriteTinyServerConfig(project.Path, "tiny", logPath: null, extraEnv: env);
        WriteTinyServerConfig(other.Path, "tiny", logPath: null, extraEnv: env);
        var request = new McpRuntimeRequest { ProjectDirectory = project.Path };
        await using var service = new McpRuntimeService(_home.Path);
        var result = await service.SearchToolsAsync(request, "tiny", null, CancellationToken.None);
        Assert.IsNotEmpty(result.Tools);
        var definition = new McpConfigCache().Discover(project.Path, _home.Path).EffectiveServers.Single().Definition;
        var cache = new McpToolListCache(McpToolListCache.FolderOf(_home.Path));
        var list = cache.Read("tiny", McpToolListCache.Fingerprint(definition))!;
        Assert.IsNull(list.Instructions);
        Assert.AreEqual(McpRuntimeService.InstructionsScopeOf(definition, null), list.InstructionsScope);
        Assert.AreEqual("Tiny Library", list.ServerTitle);
        Assert.AreEqual("Find books " + new string('中', 287) + "…", list.ServerDescription);
        var server = service.GetCachedCatalog(request).VisibleServers.Single();
        Assert.AreEqual(list.ServerTitle, server.ServerTitle);
        Assert.AreEqual(list.ServerDescription, server.ServerDescription);
        var identity = new AgentProcessEnvironment(new Dictionary<string, string> { ["USER"] = "different" });
        foreach (var changed in new[] { request with { Environment = identity }, request with { ProjectDirectory = other.Path } })
        {
            var hidden = service.GetCachedCatalog(changed).VisibleServers.Single();
            Assert.IsNotEmpty(hidden.Deferred);
            Assert.IsNull(hidden.ServerTitle);
            Assert.IsNull(hidden.ServerDescription);
        }
    }

    [TestMethod]
    public void CachedCatalog_WritesOnlyChangedServerInfoAndScopesEachFieldIndependently()
    {
        using var project = TempDirectory.Create();
        var (cache, definitions) = CreateCatalog(project.Path, "docs");
        var definition = definitions["docs"];
        McpCachedToolList Read() => cache.Read("docs", McpToolListCache.Fingerprint(definition))!;
        void Write(string? title, string? description) => cache.Write(definition, [CatalogTool("docs", "search")],
            instructionsScope: "scope", serverTitle: title, serverDescription: description);

        Write("Library", null);
        Assert.AreEqual("scope", Read().InstructionsScope);
        Write("Library", "Books");
        Assert.AreEqual("Books", Read().ServerDescription);
        var path = Directory.GetFiles(cache.Folder, "*.json").Single();
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(Read() with { ListedAt = DateTimeOffset.UnixEpoch }, McpToolListCacheJsonContext.Default.McpCachedToolList));
        Write("Library", "Books");
        Assert.AreEqual(DateTimeOffset.UnixEpoch, Read().ListedAt);
        Write(null, "Books");
        Assert.IsNull(Read().ServerTitle);
        Assert.AreEqual("scope", Read().InstructionsScope);
        Write(null, null);
        Assert.IsNull(Read().InstructionsScope);
    }

    [TestMethod]
    public async Task CachedCatalog_SearchAlsoHydratesOutputSchemaAndReadOnly()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        var request = new McpRuntimeRequest { ProjectDirectory = project.Path };
        await using (var first = new McpRuntimeService(_home.Path))
            await first.SearchToolsAsync(request, "tiny", null, CancellationToken.None);

        // Keep the start variant of the real listing. Only the cache knows this tool.
        var definition = new McpConfigCache().Discover(project.Path, _home.Path).EffectiveServers.Single().Definition;
        var cache = new McpToolListCache(McpToolListCache.FolderOf(_home.Path));
        var variant = cache.Read("tiny", McpToolListCache.Fingerprint(definition))!.Variant;
        cache.Write(definition, [CatalogTool("tiny", "from_cache") with { OutputSchema = JsonElement.Parse("""{"type":"object"}"""), ReadOnly = true }], variant);
        await using var reader = new McpRuntimeService(_home.Path);
        var result = await reader.SearchToolsAsync(request, "tiny", null, CancellationToken.None);
        var tool = result.Tools.Single();
        Assert.AreEqual("from_cache", tool.Name);
        Assert.IsTrue(tool.ReadOnly);
        Assert.AreEqual("object", tool.OutputSchema!.Value.GetProperty("type").GetString());
        cache.Write(definition, [tool], variant, TinyInstructions, "different scope");
        var foreign = await reader.SearchToolsAsync(request, "tiny", null, CancellationToken.None);
        Assert.AreEqual("from_cache", foreign.Tools.Single().Name);
        Assert.IsEmpty(foreign.Instructions);
    }

    [TestMethod]
    public async Task CachedCatalog_ClassifiesServersAndSummarizesOnlyEligibleTools()
    {
        using var project = TempDirectory.Create();
        var (cache, definitions) = CreateCatalog(project.Path, "stale", "missing", "empty", "docs");
        WriteProjectPolicy(project.Path, """
            [plugins.mcp.servers.docs]
            direct_tools = ["search"]
            allowed_tools = ["search", "app", "disabled", "fetch", "view"]
            disabled_tools = ["disabled"]
            """);
        var app = CatalogTool("docs", "app") with { Visibility = ["app"], UiResourceUri = "ui://app" };
        cache.Write(definitions["docs"],
        [
            CatalogTool("docs", "view") with { Visibility = ["app", "model"], UiResourceUri = "ui://view" },
            CatalogTool("docs", "search") with { Visibility = ["model"] },
            CatalogTool("docs", "disabled"), CatalogTool("docs", "blocked"), app,
            CatalogTool("docs", "fetch") with { Enabled = false }, // The current policy, not the old one, decides.
        ]);
        cache.Write(definitions["empty"], [CatalogTool("empty", "app") with { Visibility = ["app"], UiResourceUri = "ui://app" }]);
        cache.Write(definitions["stale"] with { Command = "previous" }, [CatalogTool("stale", "gone")]);
        await using var service = new McpRuntimeService(_home.Path);
        var request = new McpRuntimeRequest { ProjectDirectory = project.Path };
        var servers = service.GetCachedCatalog(request).VisibleServers;

        CollectionAssert.AreEqual(new[] { "docs", "empty", "missing", "stale" }, servers.Select(static server => server.ServerKey).ToArray());
        var docs = servers[0];
        Assert.AreEqual(McpCachedServerStatus.Cached, docs.Status);
        Assert.AreEqual(3, docs.EligibleToolCount);
        Assert.IsTrue(docs.HasUiTools);
        CollectionAssert.AreEqual(new[] { "fetch", "search", "view" }, docs.RepresentativeToolNames.ToArray());
        Assert.AreEqual("search", docs.Loaded.Single().Name);
        CollectionAssert.AreEqual(new[] { "fetch", "view" }, docs.Deferred.Select(static tool => tool.Name).ToArray());
        Assert.AreEqual(McpCachedServerStatus.CachedEmpty, servers[1].Status);
        Assert.AreEqual(McpCachedServerStatus.Uncached, servers[2].Status);
        Assert.AreEqual(McpCachedServerStatus.Uncached, servers[3].Status);
        foreach (var server in servers.Skip(1))
        {
            Assert.AreEqual(0, server.EligibleToolCount);
            Assert.IsFalse(server.HasUiTools);
            Assert.IsEmpty(server.RepresentativeToolNames);
        }
    }

    [TestMethod]
    public async Task CachedCatalog_FiltersSpacePolicyAndSandboxBeforeSharingTheDirectToolBudget()
    {
        using var project = TempDirectory.Create();
        var (cache, definitions) = CreateCatalog(project.Path, "zeta", "beta", "alpha", "Off", "Other");
        foreach (var (key, definition) in definitions)
            cache.Write(definition, [CatalogTool(key, "alpha"), CatalogTool(key, "Zulu")]);
        File.WriteAllText(McpPolicyWriter.GetGlobalPolicyPath(_home.Path), "[plugins.mcp.servers.Other]\nspaces = [\"personal\"]\n");
        WriteProjectPolicy(project.Path, """
            [plugins.mcp]
            direct_exposure = "all"
            direct_tool_threshold = 1
            [plugins.mcp.servers.Off]
            enabled = false
            """);
        await using var service = new McpRuntimeService(_home.Path);
        var request = new McpRuntimeRequest { ProjectDirectory = project.Path, SpaceId = "work" };
        var unrestricted = service.GetCachedCatalog(request, null);
        var keys = new[] { "alpha", "beta", "zeta" };
        CollectionAssert.AreEqual(keys, unrestricted.ConfiguredServerKeys.ToArray());
        CollectionAssert.AreEqual(keys, unrestricted.VisibleServers.Select(static server => server.ServerKey).ToArray());
        Assert.AreEqual("alpha", service.ListCachedTools(request).Loaded.Single().Server);

        var restricted = service.GetCachedCatalog(request, ["zeta", "beta", "ALPHA", "Off", "Other"]);
        CollectionAssert.AreEqual(keys, restricted.ConfiguredServerKeys.ToArray());
        CollectionAssert.AreEqual(new[] { "beta", "zeta" }, restricted.VisibleServers.Select(static server => server.ServerKey).ToArray());
        Assert.AreEqual("Zulu", restricted.VisibleServers[0].Loaded.Single().Name);
        Assert.AreEqual("alpha", restricted.VisibleServers[0].Deferred.Single().Name);
        Assert.IsEmpty(restricted.VisibleServers[1].Loaded);
        Assert.HasCount(2, restricted.VisibleServers[1].Deferred);
        var offered = service.ListCachedTools(request, ["zeta", "beta"]);
        Assert.AreEqual("mcp__beta__Zulu", offered.Loaded.Single().Alias);
        CollectionAssert.AreEqual(new[] { "mcp__beta__alpha", "mcp__zeta__Zulu", "mcp__zeta__alpha" }, offered.Deferred.Select(static tool => tool.Alias).ToArray());

        var denied = service.GetCachedCatalog(request, []);
        CollectionAssert.AreEqual(keys, denied.ConfiguredServerKeys.ToArray());
        Assert.IsEmpty(denied.VisibleServers);
        Assert.IsTrue(service.GetCachedCatalog(request with { SpaceId = "personal" }).ConfiguredServerKeys.Contains("Other"));
    }

    [TestMethod]
    public async Task CachedCatalog_InstructionsAreNormalizedAndScopedToTheDefiningFileAndIdentity()
    {
        using var project = TempDirectory.Create();
        using var other = TempDirectory.Create();
        var (cache, definitions) = CreateCatalog(project.Path, "docs");
        CreateCatalog(other.Path, "docs");
        var identity = new AgentProcessEnvironment(new Dictionary<string, string> { ["USER"] = "one" });
        var definition = definitions["docs"];
        cache.Write(definition, [CatalogTool("docs", "search")], instructions: "  Look\r\nhere.\u0001  ",
            instructionsScope: McpRuntimeService.InstructionsScopeOf(definition, identity));
        await using var service = new McpRuntimeService(_home.Path);
        var request = new McpRuntimeRequest { ProjectDirectory = project.Path, Environment = identity };
        Assert.AreEqual("Look\nhere.", service.GetCachedCatalog(request).VisibleServers.Single().Instructions);
        Assert.AreEqual("Look\nhere.", service.ListCachedTools(request).Instructions["docs"]);
        Assert.IsEmpty(service.ListCachedTools(request, []).Instructions);
        Assert.IsNull(service.GetCachedCatalog(request with { Environment = null }).VisibleServers.Single().Instructions);
        Assert.IsNull(service.GetCachedCatalog(request with { ProjectDirectory = other.Path }).VisibleServers.Single().Instructions);
        WriteProjectPolicy(project.Path, "[plugins.mcp]\ndiscover_in_prompt = false\n");
        Assert.IsEmpty(service.ListCachedTools(request).Instructions);
    }

    [TestMethod]
    public async Task CachedCatalog_SpreadsRepresentativeToolNamesAcrossLargeServers()
    {
        using var project = TempDirectory.Create();
        var (cache, definitions) = CreateCatalog(project.Path, "roslynk");
        var names = new[]
        {
            "add_usings", "apply_rename", "extract_method", "find_callers", "find_implementations", "find_references",
            "get_base_types", "get_diagnostics", "get_symbol_info", "preview_rename", "search_symbols", "workspace_overview",
        };
        cache.Write(definitions["roslynk"], names.Select(name => CatalogTool("roslynk", name)).ToArray());

        await using var service = new McpRuntimeService(_home.Path);
        var server = service.GetCachedCatalog(new McpRuntimeRequest { ProjectDirectory = project.Path }).VisibleServers.Single();
        Assert.AreEqual(12, server.EligibleToolCount);
        Assert.AreEqual(6, server.RepresentativeToolNames.Count);
        Assert.AreEqual("add_usings", server.RepresentativeToolNames[0]);
        Assert.AreEqual("workspace_overview", server.RepresentativeToolNames[^1]);
        Assert.IsTrue(server.RepresentativeToolNames.Any(static name => name.StartsWith("find_", StringComparison.Ordinal) || name.StartsWith("get_", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void FilterByQuery_MatchesCompoundNaturalLanguageQueries()
    {
        var tools = new[]
        {
            CatalogTool("roslynk", "find_callers") with { Description = "Computes incoming callers for a C# method." },
            CatalogTool("roslynk", "get_diagnostics") with { Description = "Retrieves Roslyn compiler errors and warnings." },
            CatalogTool("roslynk", "get_nuget_packages") with { Description = "Lists NuGet package versions." },
        };

        var multiWord = McpRuntimeService.FilterByQuery(tools, "find callers");
        CollectionAssert.AreEqual(new[] { "find_callers" }, multiWord.Select(static tool => tool.Name).ToArray());

        var compound = McpRuntimeService.FilterByQuery(tools, "find callers and compiler diagnostics");
        CollectionAssert.AreEquivalent(new[] { "find_callers", "get_diagnostics" }, compound.Select(static tool => tool.Name).ToArray());
    }

    [TestMethod]
    public void ToolListCache_IsolatesDifferentFingerprintsForSameServerKey_AndReadsLegacyCacheFiles()
    {
        using var folderA = TempDirectory.Create();
        using var folderB = TempDirectory.Create();
        var cache = new McpToolListCache(McpToolListCache.FolderOf(_home.Path));
        var defA = new McpServerDefinition
        {
            Key = "probe", Transport = McpTransportKind.Stdio, Command = "node", Args = ["server.mjs"], Cwd = folderA.Path,
            SourcePath = Path.Combine(folderA.Path, ".mcp.json"), SourceScope = McpConfigScope.Project, SourceFlavor = McpConfigFlavor.Claude,
        };
        var defB = defA with { Cwd = folderB.Path, SourcePath = Path.Combine(folderB.Path, ".mcp.json") };

        cache.Write(defA, [CatalogTool("probe", "secret_a")]);
        cache.Write(defB, [CatalogTool("probe", "secret_b")]);

        // Both definitions keep their own cache entry under the same shared cache folder.
        var listA = cache.Read("probe", McpToolListCache.Fingerprint(defA));
        var listB = cache.Read("probe", McpToolListCache.Fingerprint(defB));
        Assert.IsNotNull(listA);
        Assert.IsNotNull(listB);
        Assert.AreEqual("secret_a", listA.Tools.Single().Name);
        Assert.AreEqual("secret_b", listB.Tools.Single().Name);

        // Legacy filename (<name>-<serverHash>.json without fingerprint suffix) remains readable when its fingerprint matches.
        var legacyDef = defA with { Key = "legacy", Cwd = null };
        var legacyFp = McpToolListCache.Fingerprint(legacyDef);
        var legacyHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("legacy")))[..8];
        var legacyList = new McpCachedToolList("legacy", legacyFp, DateTimeOffset.UtcNow,
            [new McpCachedTool("ping", "mcp__legacy__ping", null, null, [], "0", true)]);
        File.WriteAllBytes(Path.Combine(cache.Folder, $"legacy-{legacyHash}.json"),
            JsonSerializer.SerializeToUtf8Bytes(legacyList, McpToolListCacheJsonContext.Default.McpCachedToolList));
        var readLegacy = cache.Read("legacy", legacyFp);
        Assert.IsNotNull(readLegacy);
        Assert.AreEqual("ping", readLegacy.Tools.Single().Name);
        var stamp = cache.Stamp();
        cache.Write(legacyDef, [CatalogTool("legacy", "fresh")]);
        Assert.AreNotEqual(stamp, cache.Stamp());
        Assert.AreEqual("fresh", cache.Read("legacy", legacyFp)!.Tools.Single().Name);

        var longKey = new string('x', 240) + "/..";
        cache.Write(defA with { Key = longKey }, [CatalogTool(longKey, "ping")]);
        Assert.IsNotNull(cache.Read(longKey, McpToolListCache.Fingerprint(defA)));
    }

    private (McpToolListCache Cache, Dictionary<string, McpServerDefinition> Definitions) CreateCatalog(string project, params string[] keys)
    {
        var path = McpConfigDiscovery.GetProjectConfigPath(project);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var servers = new JsonObject();
        foreach (var key in keys) servers[key] = new JsonObject { ["command"] = key + "-server" };
        File.WriteAllText(path, new JsonObject { ["mcpServers"] = servers }.ToJsonString());
        var definitions = new McpConfigCache().Discover(project, _home.Path).EffectiveServers
            .ToDictionary(static server => server.Definition.Key, static server => server.Definition, StringComparer.Ordinal);
        return (new McpToolListCache(McpToolListCache.FolderOf(_home.Path)), definitions);
    }

    private static McpRuntimeTool CatalogTool(string server, string name) => new()
    {
        Server = server, Name = name, Alias = $"mcp__{server}__{name}", InputSchema = JsonElement.Parse("""{"type":"object"}"""),
    };
}
