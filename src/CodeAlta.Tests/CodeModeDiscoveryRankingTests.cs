using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent;
using CodeAlta.CodeMode;
using CodeAlta.LiveTool.Scripts;
using CodeAlta.Orchestration.Runtime.Scripts;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CodeModeDiscoveryRankingTests
{
    [TestMethod]
    [DataRow("findSymbolReferences", "mcp.roslynk.findSymbolReferences")]
    [DataRow("find_symbol_references", "mcp.roslynk.findSymbolReferences")]
    [DataRow("findsymbolreferences", "mcp.roslynk.findSymbolReferences")]
    [DataRow("find symbol ref", "mcp.roslynk.findSymbolReferences")]
    [DataRow("findSymbolRef", "mcp.roslynk.findSymbolReferences")]
    [DataRow("c# symbol references", "mcp.roslynk.findSymbolReferences")]
    [DataRow("roslynk/FindReferences", "mcp.roslynk.findSymbolReferences")]
    [DataRow("roslynk:definition", "mcp.roslynk.GoToDefinition")]
    [DataRow("github.pull-requests", "mcp.github.list_pull_requests")]
    [DataRow("filesystem read file", "mcp.filesystem.read_file")]
    [DataRow("tools.readFile", "tools.read_file")]
    [DataRow("alta.session.create", "alta.session.create")]
    [DataRow("sub-agent", "agent")]
    [DataRow("workflow:triage-backlog", "workflow:triage-backlog")]
    [DataRow("include_declarations", "mcp.roslynk.findSymbolReferences")]
    [DataRow("overridden members", "mcp.roslynk.findSymbolReferences")]
    [DataRow("milestone", "workflow:triage-backlog")]
    public async Task Search_RanksIdentifiersAndArgumentsAcrossTheCatalog(string query, string expected)
    {
        var hits = await SearchAsync(Catalog(), query);
        Assert.AreEqual(expected, hits[0].GetProperty("path").GetString(), hits.ToString());
        CollectionAssert.AreEqual(new[] { "path", "description" }, hits[0].EnumerateObject().Select(p => p.Name).ToArray());
    }

    [TestMethod]
    public async Task Search_FindsServerSummariesButNotPrivateInstructions()
    {
        var discovery = Catalog();
        var hits = await SearchAsync(discovery, "semantic");
        Assert.HasCount(3, hits.EnumerateArray().ToArray());
        foreach (var hit in hits.EnumerateArray())
        {
            StringAssert.StartsWith(hit.GetProperty("path").GetString(), "mcp.roslynk.");
            Assert.DoesNotContain("private-marker", hit.GetProperty("description").GetString()!);
        }

        foreach (var query in new[] { "atlas", "refactoring" })
        {
            var matches = await SearchAsync(discovery, query);
            Assert.HasCount(3, matches.EnumerateArray().ToArray());
            foreach (var hit in matches.EnumerateArray()) StringAssert.StartsWith(hit.GetProperty("path").GetString(), "mcp.roslynk.");
        }
        Assert.AreEqual(JsonValueKind.String, (await SearchAsync(discovery, "privatemarker")).ValueKind);
    }

    [TestMethod]
    public async Task Search_RecoversFromTyposWithNearestLeafAndColdServerGuidance()
    {
        var hint = (await SearchAsync(Catalog(), "referneces")).GetString()!;
        StringAssert.Contains(hint, "Did you mean?");
        StringAssert.Contains(hint, "mcp.roslynk.findSymbolReferences");
        StringAssert.Contains(hint, """codemode.help({ path: "mcp" })""");
        StringAssert.Contains(hint, "cold-server");
        StringAssert.Contains(hint, """alta.mcp.tool.search({ server: "<id>" })""");
        Assert.DoesNotContain("Only the tools of active", hint);
    }

    [TestMethod]
    public async Task Search_PrefersAnExactLeafToAPrefixOrRepeatedDescriptionWords()
    {
        var api = new CodeModeApi([new("tools.lookupUser"), new("tools.lookup"),
            new("tools.fallback") { Description = "Lookup lookup lookup lookup lookup lookup.", InputSchemaJson = "not-json" }]);
        var hits = await SearchAsync(new CodeModeDiscovery(() => api), "lookup");
        Assert.AreEqual("tools.lookup", hits[0].GetProperty("path").GetString());
        Assert.AreEqual("tools.lookupUser", hits[1].GetProperty("path").GetString());
        Assert.AreEqual("tools.fallback", hits[2].GetProperty("path").GetString());
    }

    [TestMethod]
    public async Task Search_RanksTiesByBrevityThenOrdinalPathRegardlessOfCatalogOrder()
    {
        var api = new CodeModeApi([new("mcp.zz.lookup"), new("mcp.aaa.lookup"), new("mcp.aa.lookup")]);
        var hits = await SearchAsync(new CodeModeDiscovery(() => api), "lookup");
        CollectionAssert.AreEqual(new[] { "mcp.aa.lookup", "mcp.zz.lookup", "mcp.aaa.lookup" },
            hits.EnumerateArray().Select(hit => hit.GetProperty("path").GetString()).ToArray());
    }

    private static CodeModeDiscovery Catalog()
    {
        var schema = JsonElement.Parse("""
            {"type":"object","properties":{"includeDeclarations":{"type":"boolean","description":"Include overridden members."}}}
            """);
        var tools = new ToolScriptBinding(new CodeModeEchoTools(
            new AgentToolSpec("refs", "Find references to a C# symbol.", schema) { Group = "roslynk", ScriptName = "findSymbolReferences" },
            new AgentToolSpec("def", "Navigate to a declaration.", default) { Group = "roslynk", ScriptName = "GoToDefinition" },
            new AgentToolSpec("symbols", "Find symbols in the workspace.", default) { Group = "roslynk", ScriptName = "findSymbols" },
            new AgentToolSpec("prs", "List pull requests.", default) { Group = "github", ScriptName = "list_pull_requests" },
            new AgentToolSpec("issues", "Find issues with references to a symbol.", default) { Group = "github", ScriptName = "find_issues" },
            new AgentToolSpec("read", "Read a file.", default) { Group = "filesystem", ScriptName = "read_file" },
            new AgentToolSpec("read_file", "Read a file.", default)), []);
        var metadata = new CodeModeMcpMetadata(new Dictionary<string, CodeModeMcpServerMetadata>
        {
            ["roslynk"] = new("roslynk", "C# semantic analysis", "private-marker") { Title = "Atlas", Description = "Refactoring tools" },
        }, ["cold-server"]);
        var api = new CodeModeApi([.. tools.Functions, .. CodeModeDiscovery.Functions, .. CodeModeAgentBinding.Functions,
            new("alta.session.create") { Description = "Create a session." }, new("alta.session.send") { Description = "Send a prompt." }]);
        var script = new CodeModeLibraryScript("triage-backlog", CodeModeScriptScope.Project, "triage.js", "hash", CodeModeSource.Prepare("""
            export const meta = { name: "triage-backlog", description: "Prioritize issues.", params: { milestone: { type: "string" } } };
            return args;
            """));
        return new CodeModeDiscovery(() => api, () => [script], tools, metadata);
    }

    private static async Task<JsonElement> SearchAsync(CodeModeDiscovery discovery, string query)
    {
        var args = new JsonObject { ["query"] = query };
        var result = await discovery.InvokeAsync(new CodeModeCall(1, "codemode.search", args.ToJsonString(), null, null), CancellationToken.None);
        Assert.IsTrue(result.Succeeded, result.Error?.Message);
        return JsonElement.Parse(result.ValueJson!);
    }
}
