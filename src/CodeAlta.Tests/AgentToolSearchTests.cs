using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Tests;

[TestClass]
public sealed class AgentToolSearchTests
{
    [TestMethod]
    [DataRow("roslynk diagnostics find references", 5, "get_diagnostics find_references")]
    [DataRow("open_solution get_diagnostics get_callers", 3, "open_solution get_diagnostics get_callers")]
    [DataRow("roslynk load_solution get_diagnostics find_references find_callers C# symbol interface implementations", 5,
        "get_diagnostics find_references get_callers find_implementations")]
    public async Task Search_FindsTheRequestedOperationsAcrossServers(string query, int top, string expected)
    {
        var hits = await SearchAsync(query, Catalog());
        foreach (var name in expected.Split(' '))
        {
            Assert.Contains("mcp__roslynk__" + name, hits.Take(top), string.Join(", ", hits));
        }
    }

    [TestMethod]
    [DataRow("lookupUserID")]
    [DataRow("LOOKUP_USER_ID")]
    [DataRow("Lookup-User-Id")]
    [DataRow("lookup.user/id")]
    [DataRow("LookupUserID")]
    [DataRow("resolve_ali")]
    [DataRow("resolve_alias")]
    [DataRow("MCP__DIRECTORY__RESOLVE_ALIAS")]
    public async Task Search_RecognizesScriptNamesAndProviderAliases(string query)
    {
        var hits = await SearchAsync(query,
            Tool("mcp__directory__resolve_alias", "Resolve an account.", scriptName: "lookupUserID"),
            Tool("lookup_user_id_history", "History of lookupUserID and resolve_alias."),
            Tool("help", "Directory: mcp__directory__resolve_alias lookupUserID."));
        Assert.AreEqual("mcp__directory__resolve_alias", hits.FirstOrDefault(), string.Join(", ", hits));
    }

    [TestMethod]
    public async Task Search_PrefersLiteralNamesEvenWhenTheirPartsAreOtherTools()
    {
        var hits = await SearchAsync("Get_Diagnostics find_references",
            Tool("getdiagnostics", "Find references. Get diagnostics via get_diagnostics."), Tool("get", "Find references and diagnostics."),
            Tool("mcp__roslynk__get_diagnostics", "Compiler errors."), Tool("find_references", "Locate usages."));
        CollectionAssert.AreEquivalent(new[] { "mcp__roslynk__get_diagnostics", "find_references" }, hits.Take(2).ToArray());
    }

    [TestMethod]
    public async Task Search_RespectsAnExplicitNameAtTheEndOfALongQuery()
    {
        var query = string.Join(' ', Enumerable.Range(100, 50)) + " get_diagnostics";
        var hits = await SearchAsync(query, Tool("get_diagnostics", "Compiler errors."), Tool("help", query));
        Assert.AreEqual("get_diagnostics", hits.FirstOrDefault());
    }

    [TestMethod]
    public async Task Search_PrefersAnExactNameThenAPrefixToRepeatedMentions()
    {
        var hits = await SearchAsync("lookup", Tool("help", "Lookup lookup lookup lookup lookup lookup."),
            Tool("lookupUser", "Find a user."), Tool("lookup", "Find an account."));
        CollectionAssert.AreEqual(new[] { "lookup", "lookupUser", "help" }, hits);
    }

    [TestMethod]
    public async Task Search_FindsGroupMetadataAndBreaksTiesByLengthThenOrdinalName()
    {
        var tools = new[] { "zz", "aaa", "aa" }.Select(name => Tool(name, "Read a value.", "directory", "Employee accounts.")).ToArray();
        foreach (var query in new[] { "directory", "employee" })
        {
            CollectionAssert.AreEqual(new[] { "aa", "zz", "aaa" }, await SearchAsync(query, tools));
        }
    }

    [TestMethod]
    public async Task Search_NormalizesDescriptionLengthAndRewardsRareTerms()
    {
        var hits = await SearchAsync("project telemetry", Tool("brief", "Project."),
            Tool("long", "Project details with a complete list of all the files and their owners."),
            Tool("other", "Project."), Tool("metrics", "Telemetry."));
        CollectionAssert.AreEqual(new[] { "metrics", "brief", "other", "long" }, hits);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("  ")]
    [DataRow("x C# ! __ -- ./")]
    public async Task Search_IgnoresEmptyAndSingleCharacterTerms(string query)
        => Assert.IsEmpty(await SearchAsync(query, Tool("x", "C# ! __ -- ./")));

    [TestMethod]
    public async Task Search_MatchesPrefixesOfIdentifierParts()
        => CollectionAssert.AreEqual(new[] { "get_diagnostics" }, await SearchAsync("diag", Tool("get_diagnostics", "Compiler errors.")));

    [TestMethod]
    public async Task Search_MatchesTwoLetterWordsButNotInsideOtherWords()
        => CollectionAssert.AreEqual(new[] { "findByID" }, await SearchAsync("id", Tool("findByID", "Lookup."), Tool("hidden", "Valid.")));

    private static AgentToolDefinition[] Catalog()
    {
        const string Summary = "Roslynk — C# semantic analysis: open_solution, find_references, get_diagnostics, get_callers, find_implementations";
        static AgentToolDefinition Roslynk(string name, string description)
            => Tool("mcp__roslynk__" + name, description, "roslynk", Summary, name);

        // Model the benchmark's server sizes and many unrelated uses of "get" without a live MCP connection.
        string[] operations = ["get", "get_recent", "get_user", "get_user_by_id", "list", "create", "delete", "update", "search", "hide"];
        string[] resources = ["posts", "likes", "members", "followers", "bookmarks", "lists", "messages", "spaces", "media", "communities"];
        var social = from operation in operations
                     from resource in resources
                     select Tool($"mcp__xapi__{operation}_{resource}", $"Manage {resource} on the social network.", "xapi");
        string[] analysis =
        [
            "close_solution", "list_projects", "get_document", "get_symbol", "get_type_hierarchy", "get_definition",
            "get_code_fixes", "get_callees", "get_members", "find_overrides", "find_symbols", "find_usages",
            "find_tests", "rename_symbol", "extract_method", "format_document", "build_project",
        ];

        return
        [
            Roslynk("open_solution", "Open a solution or project."),
            Roslynk("get_diagnostics", "Compiler errors and warnings."),
            Roslynk("get_callers", "List incoming calls."),
            Roslynk("find_references", "Locate uses of a symbol."),
            Roslynk("find_implementations", "List concrete types implementing an interface."),
            Roslynk("multi_query", "Find references, implementations, callers and diagnostics for a symbol across a loaded solution in one batch."),
            Roslynk("find_dead_code", "Find a symbol without references in the solution. Check interface implementations and diagnostics before removal."),
            Roslynk("find_reads", "Find read references to a symbol across the solution. See get_diagnostics for compiler diagnostics."),
            Roslynk("find_writes", "Find write references to a symbol across the solution. See get_callers and get_diagnostics."),
            Roslynk("apply_code_fix", "Apply a fix for diagnostics on a symbol. Call open_solution and get_diagnostics first."),
            Roslynk("change_signature", "Update a symbol, its references and interface implementations across the solution."),
            .. analysis.Select(name => Roslynk(name, "Inspect or edit code in the loaded solution.")),
            .. social,
            Tool("mcp__xapi__get_users_me", "Get the current user.", "xapi", "Social network posts and messages."),
            Tool("mcp__xapi__find_posts", "Find posts by text or author, including references to other posts.", "xapi"),
            Tool("mcp__xapi__get_posts_reposted_by", "Get users who reposted a post.", "xapi"),
        ];
    }

    private static AgentToolDefinition Tool(string name, string description, string? group = null, string? summary = null, string? scriptName = null)
        => new(new AgentToolSpec(name, description, default) { Deferred = true, Group = group, GroupDescription = summary, ScriptName = scriptName },
            static (_, _) => throw new InvalidOperationException());

    private static async Task<string[]> SearchAsync(string query, params AgentToolDefinition[] tools)
    {
        var runTools = new AgentRunTools();
        runTools.Add(tools);
        var search = AgentToolSearch.Create(static (_, _) => ValueTask.FromResult<IReadOnlyList<AgentToolSearchHit>>([]));
        var invocation = new AgentToolInvocation(new ModelProviderId("test"), "session", "call", search.Spec.Name, JsonSerializer.SerializeToElement(new { query })) { RunTools = runTools };
        var result = await search.Handler(invocation, CancellationToken.None);
        Assert.AreEqual(!string.IsNullOrWhiteSpace(query), result.Success);
        return result.Items.OfType<AgentToolResultItem.ToolReference>().Select(static item => item.ToolName).ToArray();
    }
}
