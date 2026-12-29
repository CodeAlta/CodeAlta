using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Catalog;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Plugin.Mcp;
using ModelContextProtocol.Authentication;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class McpServersRpcTests
{
    private const string Epoch = "epoch-1";

    [TestMethod]
    public async Task WithoutAnOwnedHost_EveryOperationIsUnavailable_AndAnotherEpochIsRefused()
    {
        var unavailable = new McpServersService();
        Assert.AreEqual("unavailable", (await unavailable.ListAsync(new(Epoch, null), default)).Status);
        Assert.AreEqual("unavailable", (await unavailable.SaveAsync(new(Epoch, null, "Global", null, null, Stdio("docs")), default)).Status);
        Assert.AreEqual("unavailable", (await unavailable.RemoveAsync(new(Epoch, null, "Global", "docs"), default)).Status);
        Assert.AreEqual("unavailable", (await unavailable.SetEnabledAsync(new(Epoch, null, "Global", "docs", false), default)).Status);

        using var fixture = await Fixture.CreateAsync();
        Assert.AreEqual("stale_epoch", (await fixture.Service.ListAsync(new("another", null), default)).Status);
        Assert.AreEqual("stale_epoch", (await fixture.Service.ListAsync(new(null, null), default)).Status);
        Assert.AreEqual("stale_epoch", (await fixture.Service.SaveAsync(new("another", null, "Global", null, null, Stdio("docs")), default)).Status);
        Assert.AreEqual("stale_epoch", (await fixture.Service.RemoveAsync(new("another", null, "Global", "docs"), default)).Status);
        Assert.AreEqual("stale_epoch", (await fixture.Service.SetEnabledAsync(new("another", null, "Global", "docs", false), default)).Status);
        Assert.IsFalse(File.Exists(fixture.GlobalJson), "Refused requests must not write.");
    }

    [TestMethod]
    public async Task List_ReturnsBothScopesWithPolicyAndNeverEchoesSecretValues()
    {
        using var fixture = await Fixture.CreateAsync();
        File.WriteAllText(fixture.GlobalJson, """
            {"mcpServers":{
              "shared":{"command":"global-tool"},
              "docs":{"command":"npx","args":["-y","--token","ARG_SECRET"],"cwd":"tools","env":{"API_TOKEN":"ENV_SECRET","MODE":"fast","EMPTY":""}},
              "https://KEY_SECRET.invalid/":{"command":"hidden"}}}
            """);
        File.WriteAllText(fixture.ProjectJson, """
            {"mcpServers":{
              "shared":{"command":"project-tool"},
              "remote":{"type":"http","url":"https://example.invalid/mcp?api_key=URL_SECRET","headers":{"Authorization":"Bearer HEADER_SECRET"}}}}
            """);
        File.WriteAllText(fixture.GlobalPolicy, "[plugins.mcp.servers.docs]\nenabled = false\ndisabled_tools = [\"search\"]\n");

        var global = await fixture.Service.ListAsync(new(Epoch, null), default);
        Assert.AreEqual("ok", global.Status);
        Assert.AreEqual("ok", global.GlobalConfigState);
        Assert.IsNull(global.ProjectConfigState);
        Assert.IsTrue(global.McpEnabled);
        Assert.AreEqual(1, global.Omitted, "A key that is not an opaque identifier is counted, not listed.");
        CollectionAssert.AreEqual(new[] { "docs", "shared" }, global.Servers.Select(server => server.Key).ToArray());
        var docs = global.Servers[0];
        Assert.AreEqual("Global", docs.Scope);
        Assert.AreEqual("Stdio", docs.Transport);
        Assert.AreEqual("npx", docs.Command);
        Assert.AreEqual("tools", docs.WorkingDirectory);
        Assert.IsFalse(docs.Enabled);
        Assert.IsTrue(docs.ArgumentsRedacted);
        Assert.HasCount(3, docs.Arguments);
        Assert.AreEqual("--token", docs.Arguments[1]);
        CollectionAssert.AreEqual(new[] { "search" }, docs.DisabledTools.ToArray());
        CollectionAssert.AreEqual(new[] { "API_TOKEN", "EMPTY", "MODE" }, docs.Environment.Select(value => value.Name).ToArray());
        Assert.IsTrue(docs.Environment[0].HasValue);
        Assert.IsFalse(docs.Environment[1].HasValue);

        var scoped = await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default);
        Assert.AreEqual("ok", scoped.Status);
        Assert.AreEqual(fixture.Project.Id, scoped.ProjectId);
        Assert.AreEqual("ok", scoped.ProjectConfigState);
        Assert.HasCount(4, scoped.Servers);
        var overriding = scoped.Servers.Single(server => server is { Key: "shared", Scope: "Project" });
        Assert.IsTrue(overriding.OverridesGlobal);
        Assert.IsFalse(overriding.Shadowed);
        Assert.IsTrue(scoped.Servers.Single(server => server is { Key: "shared", Scope: "Global" }).Shadowed);
        var remote = scoped.Servers.Single(server => server.Key == "remote");
        Assert.AreEqual("Http", remote.Transport);
        Assert.IsTrue(remote.UrlRedacted);
        StringAssert.StartsWith(remote.Url, "https://example.invalid/mcp?api_key=");
        Assert.AreEqual("Authorization", remote.Headers.Single().Name);
        Assert.IsTrue(remote.Headers.Single().HasValue);

        var wire = JsonSerializer.Serialize(scoped, DesktopJsonContext.Default.McpServersListResponse);
        foreach (var secret in new[] { "ARG_SECRET", "ENV_SECRET", "URL_SECRET", "HEADER_SECRET", "KEY_SECRET", fixture.Home })
            Assert.IsFalse(wire.Contains(secret, StringComparison.Ordinal), secret);
        foreach (var directory in new[] { Path.GetDirectoryName(fixture.GlobalJson)!, fixture.ProjectPath })
            Assert.IsFalse(Directory.EnumerateFiles(directory).Any(file => Path.GetFileName(file).Contains("write-test", StringComparison.Ordinal)), "Listing must not probe writability.");
    }

    [TestMethod]
    public async Task SubProjectListsRepositoryDefinitionsAndWritesOnlyUnlockedProjectPolicy()
    {
        using var fixture = await Fixture.CreateAsync();
        Directory.CreateDirectory(Path.Combine(fixture.ProjectPath, "app"));
        File.WriteAllText(ProjectManifest.PathOf(fixture.ProjectPath), "[projects.app]\npath = \"app\"\n");
        var child = (await fixture.Projects.LoadAsync()).Single(project => project.DeclaredKey == "app");
        File.WriteAllText(fixture.ProjectJson, """{"mcpServers":{"shared":{"command":"test"}}}""");
        File.WriteAllText(fixture.ProjectPolicy, "[plugins.mcp.servers.shared]\ndisabled_tools = [\"write\"]");
        var response = await fixture.Service.ListAsync(new(Epoch, child.Id), default);
        var shared = response.Servers.Single(server => server.Key == "shared");
        Assert.AreEqual(("Project", "project"), (shared.Scope, shared.InheritedFrom));
        Assert.AreEqual("project", shared.Tools.Single(tool => tool.Name == "write").DisabledByRepository);
        Assert.AreEqual("repository_locked", (await fixture.Service.SetToolEnabledAsync(new(Epoch, child.Id, "Project", "shared", "write", true, shared.Origin), default)).Status);
        Assert.AreEqual("read_only", (await fixture.Service.SaveAsync(new(Epoch, child.Id, "Project", "shared", "Project", Stdio("renamed"), shared.Origin), default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.RemoveAsync(new(Epoch, child.Id, "Project", "shared", shared.Origin), default)).Status);
        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, child.Id, "Project", "shared", false, shared.Origin), default)).Status);
        Assert.IsFalse((await fixture.Service.ListAsync(new(Epoch, child.Id), default)).Servers.Single(server => server.Key == "shared").Enabled);
        Assert.IsTrue((await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default)).Servers.Single(server => server.Key == "shared").Enabled);
        var localJson = Path.Combine(child.ProjectPath, ".alta", "mcp.json");
        Assert.IsFalse(File.Exists(localJson));
        // A local definition with the same key and file format still has its own identity.
        File.WriteAllText(localJson, """{"mcpServers":{"shared":{"command":"local"}}}""");
        var rows = (await fixture.Service.ListAsync(new(Epoch, child.Id), default)).Servers.Where(server => server.Key == "shared").ToArray();
        Assert.HasCount(2, rows);
        Assert.IsTrue(rows.Single(server => server.Origin == shared.Origin).Shadowed);
        Assert.IsFalse(rows.Single(server => server.Origin == "CodeAlta").Shadowed);
        Assert.AreEqual("invalid", (await fixture.Service.RemoveAsync(new(Epoch, child.Id, "Project", "shared", shared.Origin), default)).Status);
        Assert.AreEqual("local", Server(localJson, "shared")["command"]!.ToString());
    }

    [TestMethod]
    public async Task Save_AddsAndUpdatesADefinition_KeepingStoredSecretsTheFormNeverReceived()
    {
        using var fixture = await Fixture.CreateAsync();
        var added = await fixture.Service.SaveAsync(new(Epoch, null, "Global", null, null, new("docs", "Stdio", "npx",
            ["-y", "--token", "ARG_SECRET"], null, null, [new("API_TOKEN", "ENV_SECRET"), new("MODE", "fast")], null, true)), default);
        Assert.AreEqual("ok", added.Status, added.Message);
        var stored = Server(fixture.GlobalJson, "docs");
        Assert.AreEqual("npx", (string?)stored["command"]);
        Assert.AreEqual("ENV_SECRET", (string?)stored["env"]!["API_TOKEN"]);
        Assert.IsFalse(File.Exists(fixture.GlobalPolicy), "An enabled server needs no policy entry.");

        var listed = (await fixture.Service.ListAsync(new(Epoch, null), default)).Servers.Single();
        Assert.IsTrue(listed.Enabled);
        Assert.IsTrue(listed.ArgumentsRedacted);
        Assert.IsFalse(listed.Arguments.Contains("ARG_SECRET"));

        // The form sends the redacted argument back untouched, keeps one variable and changes the other.
        var updated = await fixture.Service.SaveAsync(new(Epoch, null, "Global", "docs", "Global", new("docs", "Stdio", "node",
            [.. listed.Arguments, "--verbose"], "tools", null, [new("API_TOKEN", null), new("MODE", "slow")], null, true)), default);
        Assert.AreEqual("ok", updated.Status, updated.Message);
        stored = Server(fixture.GlobalJson, "docs");
        Assert.AreEqual("node", (string?)stored["command"]);
        Assert.AreEqual("tools", (string?)stored["cwd"]);
        CollectionAssert.AreEqual(new[] { "-y", "--token", "ARG_SECRET", "--verbose" }, stored["args"]!.AsArray().Select(value => (string?)value).ToArray());
        Assert.AreEqual("ENV_SECRET", (string?)stored["env"]!["API_TOKEN"]);
        Assert.AreEqual("slow", (string?)stored["env"]!["MODE"]);

        var before = File.ReadAllText(fixture.GlobalJson);
        var refusals = new[]
        {
            await fixture.Service.SaveAsync(new(Epoch, null, "Global", "docs", "Global", Stdio("docs") with { Environment = [new("NEW_TOKEN", null)] }), default),
            await fixture.Service.SaveAsync(new(Epoch, null, "Global", "docs", "Global", Stdio("bad key")), default),
            await fixture.Service.SaveAsync(new(Epoch, null, "Global", "docs", "Global", Stdio("docs") with { Transport = "Pipe" }), default),
            await fixture.Service.SaveAsync(new(Epoch, null, "Global", "docs", "Global", Stdio("docs") with { Command = " " }), default),
            await fixture.Service.SaveAsync(new(Epoch, null, "Global", "docs", "Global", Stdio("docs") with { Environment = [new("A", "1"), new("A", "2")] }), default),
            await fixture.Service.SaveAsync(new(Epoch, null, "Everywhere", "docs", "Global", Stdio("docs")), default),
            await fixture.Service.SaveAsync(new(Epoch, null, "Project", null, null, Stdio("local")), default),
            await fixture.Service.SaveAsync(new(Epoch, null, "Global", null, null, null), default),
        };
        foreach (var refusal in refusals)
        {
            Assert.AreEqual("invalid", refusal.Status);
            Assert.IsFalse(string.IsNullOrWhiteSpace(refusal.Message));
            Assert.IsTrue(refusal.Message!.Length <= 512);
        }

        Assert.AreEqual("not_found", (await fixture.Service.SaveAsync(new(Epoch, null, "Global", "ghost", "Global", Stdio("ghost")), default)).Status);
        Assert.AreEqual("conflict", (await fixture.Service.SaveAsync(new(Epoch, null, "Global", null, null, Stdio("docs")), default)).Status,
            "Adding a server must not replace the one that already uses the key.");
        Assert.AreEqual(before, File.ReadAllText(fixture.GlobalJson), "Refused saves must not write.");
    }

    [TestMethod]
    public async Task Save_RenamesMovesBetweenScopesAndWritesEnablementPolicy()
    {
        using var fixture = await Fixture.CreateAsync();
        var project = fixture.Project.Id;
        var remote = new McpServerEdit("remote", "Http", null, null, null, "https://example.invalid/mcp?api_key=URL_SECRET", null,
            [new("Authorization", "Bearer HEADER_SECRET")], false);
        Assert.AreEqual("ok", (await fixture.Service.SaveAsync(new(Epoch, project, "Project", null, null, remote), default)).Status);
        Assert.AreEqual("ok", (await fixture.Service.SaveAsync(new(Epoch, project, "Global", null, null, Stdio("other")), default)).Status);
        Assert.AreEqual("https://example.invalid/mcp?api_key=URL_SECRET", (string?)Server(fixture.ProjectJson, "remote")["url"]);
        StringAssert.Contains(File.ReadAllText(fixture.ProjectPolicy), "remote", "A disabled server is written to the policy of its scope.");

        var listed = (await fixture.Service.ListAsync(new(Epoch, project), default)).Servers.Single(server => server.Key == "remote");
        Assert.IsFalse(listed.Enabled);
        Assert.IsTrue(listed.UrlRedacted);

        // Renaming with the redacted URL and a kept header leaves both secrets in the file.
        var renamed = await fixture.Service.SaveAsync(new(Epoch, project, "Project", "remote", "Project",
            remote with { Key = "renamed", Url = listed.Url, Headers = [new("Authorization", null)], Enabled = true }), default);
        Assert.AreEqual("ok", renamed.Status, renamed.Message);
        Assert.IsNull(Servers(fixture.ProjectJson)["remote"]);
        var stored = Server(fixture.ProjectJson, "renamed");
        Assert.AreEqual("https://example.invalid/mcp?api_key=URL_SECRET", (string?)stored["url"]);
        Assert.AreEqual("Bearer HEADER_SECRET", (string?)stored["headers"]!["Authorization"]);

        Assert.AreEqual("conflict", (await fixture.Service.SaveAsync(new(Epoch, project, "Global", "renamed", "Project",
            remote with { Key = "other", Url = listed.Url, Headers = [] }), default)).Status, "Moving must not replace another definition.");

        var moved = await fixture.Service.SaveAsync(new(Epoch, project, "Global", "renamed", "Project",
            remote with { Key = "renamed", Url = listed.Url, Headers = [new("Authorization", null)], Enabled = true }), default);
        Assert.AreEqual("ok", moved.Status, moved.Message);
        Assert.IsNull(Servers(fixture.ProjectJson)["renamed"]);
        Assert.AreEqual("Bearer HEADER_SECRET", (string?)Server(fixture.GlobalJson, "renamed")["headers"]!["Authorization"]);
        var after = await fixture.Service.ListAsync(new(Epoch, project), default);
        CollectionAssert.AreEqual(new[] { "other", "renamed" }, after.Servers.Select(server => server.Key).ToArray());
        Assert.IsTrue(after.Servers.All(server => server is { Scope: "Global", Enabled: true }));
    }

    [TestMethod]
    public async Task RemoveAndSetEnabled_ChangeOnlyTheNamedDefinition()
    {
        using var fixture = await Fixture.CreateAsync();
        File.WriteAllText(fixture.GlobalJson, """{"mcpServers":{"docs":{"command":"npx"},"other":{"command":"node"}}}""");

        Assert.AreEqual("not_found", (await fixture.Service.SetEnabledAsync(new(Epoch, null, "Global", "ghost", false), default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.SetEnabledAsync(new(Epoch, null, "Global", "bad key", false), default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.SetEnabledAsync(new(Epoch, null, "Project", "docs", false), default)).Status);
        Assert.IsFalse(File.Exists(fixture.GlobalPolicy));

        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, null, "Global", "docs", false), default)).Status);
        var listed = await fixture.Service.ListAsync(new(Epoch, null), default);
        Assert.IsFalse(listed.Servers.Single(server => server.Key == "docs").Enabled);
        Assert.IsTrue(listed.Servers.Single(server => server.Key == "other").Enabled);
        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, null, "Global", "docs", true), default)).Status);
        Assert.IsTrue((await fixture.Service.ListAsync(new(Epoch, null), default)).Servers.All(server => server.Enabled));

        Assert.AreEqual("not_found", (await fixture.Service.RemoveAsync(new(Epoch, null, "Global", "ghost"), default)).Status);
        Assert.AreEqual("ok", (await fixture.Service.RemoveAsync(new(Epoch, null, "Global", "docs"), default)).Status);
        Assert.IsNull(Servers(fixture.GlobalJson)["docs"]);
        Assert.IsNotNull(Servers(fixture.GlobalJson)["other"]);
        Assert.AreEqual("other", (await fixture.Service.ListAsync(new(Epoch, null), default)).Servers.Single().Key);
        Assert.AreEqual("not_found", (await fixture.Service.RemoveAsync(new(Epoch, null, "Global", "docs"), default)).Status);
    }

    [TestMethod]
    public async Task SetEnabledAndSave_SayWhenThePolicyOfTheProjectDecidesForAServerOfTheUser()
    {
        using var fixture = await Fixture.CreateAsync();
        var project = fixture.Project.Id;
        File.WriteAllText(fixture.GlobalJson, """{"mcpServers":{"docs":{"command":"npx"},"other":{"command":"node"}}}""");
        File.WriteAllText(fixture.ProjectPolicy, "[plugins.mcp.servers.docs]\nenabled = true\n");
        async Task<bool> Enabled(string? projectId, string key) => (await fixture.Service.ListAsync(new(Epoch, projectId), default)).Servers.Single(server => server.Key == key).Enabled;

        // The switch writes the file of the user, where the server is defined; in this project its own file decides, and the page is told.
        Assert.AreEqual("overridden", (await fixture.Service.SetEnabledAsync(new(Epoch, project, "Global", "docs", false), default)).Status);
        StringAssert.Contains(File.ReadAllText(fixture.GlobalPolicy), "enabled = false");
        Assert.IsTrue(await Enabled(project, "docs"), "The server is as it was in the project.");
        Assert.IsFalse(await Enabled(null, "docs"), "It is turned off where no project decides.");
        Assert.AreEqual("[plugins.mcp.servers.docs]\nenabled = true\n", File.ReadAllText(fixture.ProjectPolicy), "The file of the project is not written for a server of the user.");
        // A server the project says nothing of, and the same server without the project: the switch does what it says.
        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, project, "Global", "other", false), default)).Status);
        Assert.IsFalse(await Enabled(project, "other"));
        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, null, "Global", "docs", true), default)).Status);

        // Saving the form with its switch turned off: the definition is saved, and the page is told the same.
        var saved = await fixture.Service.SaveAsync(new(Epoch, project, "Global", "docs", "Global", Stdio("docs") with { Command = "node", Enabled = false }), default);
        Assert.AreEqual("policy_overridden", saved.Status);
        Assert.AreEqual("node", (string?)Server(fixture.GlobalJson, "docs")["command"]);
        Assert.IsTrue(await Enabled(project, "docs"));
        Assert.AreEqual("ok", (await fixture.Service.SaveAsync(new(Epoch, null, "Global", "docs", "Global", Stdio("docs") with { Enabled = true }), default)).Status);
    }

    [TestMethod]
    public async Task List_ReturnsTheToolsLastListed_WithWhatThePolicyTurnsOff_AndTheNamesNoLongerListed()
    {
        using var fixture = await Fixture.CreateAsync();
        File.WriteAllText(fixture.GlobalJson, """{"mcpServers":{"docs":{"command":"npx"},"limited":{"command":"uvx"},"never":{"command":"node"},"shared":{"command":"global-tool"}}}""");
        File.WriteAllText(fixture.ProjectJson, """{"mcpServers":{"shared":{"command":"project-tool"}}}""");
        File.WriteAllText(fixture.GlobalPolicy, """
            [plugins.mcp.servers.docs]
            disabled_tools = ["search", "gone", " padded"]

            [plugins.mcp.servers.limited]
            allowed_tools = ["read"]
            """);
        fixture.ListTools("docs", "search", "lookup", new string('x', 129));
        fixture.ListTools("limited", "read", "write");
        fixture.ListTools("shared", "run");
        var policy = File.ReadAllText(fixture.GlobalPolicy);

        var listing = await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default);

        Assert.AreEqual("ok", listing.Status);
        var docs = listing.Servers.Single(static server => server.Key == "docs");
        Assert.IsNotNull(docs.ToolsListedAt);
        CollectionAssert.AreEqual(
            new[] { new McpServerTool("lookup", "mcp__docs__lookup", "The lookup tool", true, true, false), new McpServerTool("search", "mcp__docs__search", "The search tool", false, true, false),
                new McpServerTool("gone", null, null, false, false, false) },
            docs.Tools.ToArray(), "The listed tools by name, then the name the server does not list: a name its switch could not send back is left out.");
        Assert.AreEqual(1, docs.ToolsOmitted, "A listed tool that is left out is counted.");
        CollectionAssert.AreEqual(new[] { ("read", true, false), ("write", true, true) },
            listing.Servers.Single(static server => server.Key == "limited").Tools.Select(static tool => (tool.Name, tool.Enabled, tool.Excluded)).ToArray(),
            "A tool that allowed_tools leaves out says so: its switch does not change that.");
        var never = listing.Servers.Single(static server => server.Key == "never");
        Assert.IsNull(never.ToolsListedAt);
        Assert.IsEmpty(never.Tools);
        // The tools of a key are those of the definition in effect.
        CollectionAssert.AreEqual(new[] { "run" }, listing.Servers.Single(static server => server is { Key: "shared", Scope: "Project" }).Tools.Select(static tool => tool.Name).ToArray());
        var overridden = listing.Servers.Single(static server => server is { Key: "shared", Scope: "Global" });
        Assert.IsTrue(overridden.Shadowed);
        Assert.IsEmpty(overridden.Tools);
        Assert.IsNull(overridden.ToolsListedAt);
        Assert.AreEqual(policy, File.ReadAllText(fixture.GlobalPolicy), "Listing writes nothing.");
    }

    [TestMethod]
    public async Task List_CountsTheToolsPastItsLimits_AndNeverTakesAListedToolForANameOfThePolicyAlone()
    {
        using var fixture = await Fixture.CreateAsync();
        File.WriteAllText(fixture.GlobalJson, """{"mcpServers":{"many":{"command":"npx"}}}""");
        var listed = Enumerable.Range(0, McpServersService.MaximumTools + 2).Select(static index => $"tool-{index:000}").ToArray();
        fixture.ListTools("many", listed);
        // The policy turns off the last listed tool, which is past the limit of the listing, and more names than are shown.
        var gone = Enumerable.Range(0, 130).Select(static index => $"gone-{index:000}").ToArray();
        File.WriteAllText(fixture.GlobalPolicy, $"[plugins.mcp.servers.many]\ndisabled_tools = [{string.Join(", ", gone.Prepend(listed[^1]).Select(static name => $"\"{name}\""))}]\n");

        var server = (await fixture.Service.ListAsync(new(Epoch, null), default)).Servers.Single();

        Assert.AreEqual(McpServersService.MaximumTools, server.Tools.Count(static tool => tool.Listed));
        Assert.IsFalse(server.Tools.Any(tool => tool.Name == listed[^1]), "A listed tool past the limit is counted, not shown as a name the server does not list.");
        Assert.AreEqual(128, server.Tools.Count(static tool => !tool.Listed));
        Assert.AreEqual(2 + 2, server.ToolsOmitted, "Two listed tools and two names of the policy are left out, and counted.");
    }

    [TestMethod]
    public async Task SetToolEnabled_WritesOrRemovesTheToolInDisabledToolsOfTheScope()
    {
        Assert.AreEqual("unavailable", (await new McpServersService().SetToolEnabledAsync(new(Epoch, null, "Global", "docs", "search", false), default)).Status);
        using var fixture = await Fixture.CreateAsync();
        var project = fixture.Project.Id;
        File.WriteAllText(fixture.GlobalJson, """{"mcpServers":{"docs":{"command":"npx"},"other":{"command":"node"}}}""");
        Assert.AreEqual("stale_epoch", (await fixture.Service.SetToolEnabledAsync(new("another", null, "Global", "docs", "search", false), default)).Status);
        Assert.AreEqual("not_found", (await fixture.Service.SetToolEnabledAsync(new(Epoch, null, "Global", "ghost", "search", false), default)).Status);
        foreach (var tool in new[] { null, "", " search", "search ", "sea\nrch", new string('x', 129) })
            Assert.AreEqual("invalid", (await fixture.Service.SetToolEnabledAsync(new(Epoch, null, "Global", "docs", tool, false), default)).Status, tool);
        Assert.AreEqual("invalid", (await fixture.Service.SetToolEnabledAsync(new(Epoch, null, "Project", "docs", "search", false), default)).Status, "The project scope needs a project.");
        Assert.IsFalse(File.Exists(fixture.GlobalPolicy), "Refused requests must not write.");

        async Task<string[]> Off(string? projectId, string key, string scope)
            => [.. (await fixture.Service.ListAsync(new(Epoch, projectId), default)).Servers.Single(server => server.Key == key && server.Scope == scope).Tools
                .Where(static tool => !tool.Enabled).Select(static tool => tool.Name)];

        // A tool that was never listed can be turned off by its name: it is then listed as a name of the policy.
        Assert.AreEqual("ok", (await fixture.Service.SetToolEnabledAsync(new(Epoch, null, "Global", "docs", "search", false), default)).Status);
        Assert.AreEqual("ok", (await fixture.Service.SetToolEnabledAsync(new(Epoch, null, "Global", "docs", "fetch page", false), default)).Status);
        StringAssert.Contains(File.ReadAllText(fixture.GlobalPolicy), """disabled_tools = ["search", "fetch page"]""");
        CollectionAssert.AreEqual(new[] { "search", "fetch page" }, await Off(null, "docs", "Global"));
        Assert.IsEmpty(await Off(null, "other", "Global"));
        Assert.AreEqual("ok", (await fixture.Service.SetToolEnabledAsync(new(Epoch, null, "Global", "docs", "search", true), default)).Status);
        CollectionAssert.AreEqual(new[] { "fetch page" }, await Off(null, "docs", "Global"));
        Assert.AreEqual("ok", (await fixture.Service.SetToolEnabledAsync(new(Epoch, null, "Global", "docs", "fetch page", true), default)).Status);
        Assert.IsFalse(File.ReadAllText(fixture.GlobalPolicy).Contains("disabled_tools", StringComparison.Ordinal), "The last tool turned on again leaves no list.");

        // A server of the project whose key the policy of the user already filters: the list of the project replaces that
        // one as a whole, so it starts from it, and stays, empty, when the last tool is turned on again.
        File.WriteAllText(fixture.ProjectJson, """{"mcpServers":{"docs":{"command":"project-docs"}}}""");
        File.WriteAllText(fixture.GlobalPolicy, "[plugins.mcp.servers.docs]\ndisabled_tools = [\"search\"]\n");
        Assert.AreEqual("ok", (await fixture.Service.SetToolEnabledAsync(new(Epoch, project, "Project", "docs", "fetch", false), default)).Status);
        CollectionAssert.AreEqual(new[] { "search", "fetch" }, await Off(project, "docs", "Project"), "Turning one tool off leaves the others off.");
        Assert.AreEqual("ok", (await fixture.Service.SetToolEnabledAsync(new(Epoch, project, "Project", "docs", "search", true), default)).Status);
        Assert.AreEqual("ok", (await fixture.Service.SetToolEnabledAsync(new(Epoch, project, "Project", "docs", "fetch", true), default)).Status);
        Assert.IsEmpty(await Off(project, "docs", "Project"), "Every tool is on in the project.");
        StringAssert.Contains(File.ReadAllText(fixture.ProjectPolicy), "disabled_tools = []");
        Assert.AreEqual("[plugins.mcp.servers.docs]\ndisabled_tools = [\"search\"]\n", File.ReadAllText(fixture.GlobalPolicy), "The policy of the user is as it was.");

        // The list of the project decides for a server of the user too: the page is told that its switch changed nothing.
        File.WriteAllText(fixture.ProjectPolicy, "[plugins.mcp.servers.other]\ndisabled_tools = [\"kept\"]\n");
        Assert.AreEqual("overridden", (await fixture.Service.SetToolEnabledAsync(new(Epoch, project, "Global", "other", "run", false), default)).Status);
        CollectionAssert.AreEqual(new[] { "kept" }, await Off(project, "other", "Global"));

        File.WriteAllText(fixture.GlobalPolicy, "[plugins.mcp\nSECRET_POLICY");
        Assert.AreEqual("config_invalid", (await fixture.Service.SetToolEnabledAsync(new(Epoch, null, "Global", "docs", "search", false), default)).Status);
        Assert.AreEqual("[plugins.mcp\nSECRET_POLICY", File.ReadAllText(fixture.GlobalPolicy));
    }

    [TestMethod]
    public async Task Test_ListsTheToolsOfTheServer_WhichTheListingThenReturns()
    {
        using var fixture = await Fixture.CreateAsync();
        File.WriteAllText(fixture.GlobalJson, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["tiny"] = new { command = "dotnet", args = new[] { Path.Combine(AppContext.BaseDirectory, "CodeAlta.Tests.TinyMcpServer.dll") } },
            },
        }));
        Assert.IsNull((await fixture.Service.ListAsync(new(Epoch, null), default)).Servers.Single().ToolsListedAt);

        var tested = await fixture.Service.TestAsync(new(Epoch, null, "Global", "tiny"), default).WithinAsync(TestTime.Seconds(60));

        Assert.AreEqual("ok", tested.Status, tested.Detail);
        Assert.IsNull(tested.Detail);
        var server = (await fixture.Service.ListAsync(new(Epoch, null), default)).Servers.Single();
        Assert.IsNotNull(server.ToolsListedAt);
        Assert.AreEqual(tested.Tools, server.Tools.Count);
        Assert.IsTrue(server.Tools.Any(static tool => tool is { Name: "echo", Alias: "mcp__tiny__echo", Enabled: true, Listed: true, Excluded: false }));
    }

    [TestMethod]
    public async Task Test_StartsTheServerWithTheSecretsOfTheHost_AVaultIncluded_AndMasksWhatAFailureSays()
    {
        using var fixture = await Fixture.CreateAsync();
        File.WriteAllText(fixture.GlobalJson, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["tiny"] = new
                {
                    command = "dotnet", args = new[] { Path.Combine(AppContext.BaseDirectory, "CodeAlta.Tests.TinyMcpServer.dll") },
                    env = new Dictionary<string, string> { ["MCP_TEST_EXTRA_TOOL"] = "${secret:VAULT_TOOL}" },
                },
            },
        }));
        new CodeAlta.Catalog.Secrets.LocalSecretStore(Path.Combine(fixture.Home, ".alta")).Bind("VAULT_TOOL", "personal", "op://Private/Item/credential", "Private › Item › credential", "tests");

        // A host without vaults cannot give the server its secret: the test says which one, and lists nothing.
        var without = await fixture.Service.TestAsync(new(Epoch, null, "Global", "tiny"), default).WithinAsync(TestTime.Seconds(60));
        Assert.AreEqual("test_failed", without.Status);
        StringAssert.Contains(without.Detail, "VAULT_TOOL");

        // With the secrets of the host, as a session has them: the server starts, and the host masks the value from then on.
        var masker = new CodeAlta.Agent.Runtime.AgentSecretMasker(static () => []);
        var vault = new OneVault("VAULT_TOOL", "from_the_vault");
        var secrets = new McpHostSecrets(masker.Retain, vault, masker.MaskText);
        var service = new McpServersService(fixture.Projects, Epoch, fixture.Home, secrets);
        var tested = await service.TestAsync(new(Epoch, null, "Global", "tiny"), default).WithinAsync(TestTime.Seconds(60));
        Assert.AreEqual("ok", tested.Status, tested.Detail);
        Assert.IsTrue((await service.ListAsync(new(Epoch, null), default)).Servers.Single().Tools.Any(static tool => tool.Name == "from_the_vault"));
        Assert.IsTrue(masker.Contains("the value from_the_vault"), "The value the server was given is told to the masking of the host.");
        StringAssert.StartsWith(vault.Uses.Last(), "MCP server tiny of ", "The vault is asked for the use of this server.");

        // What a failure says is masked before the page gets it.
        var failing = fixture.WithTest((key, _, _) => Task.FromResult(new McpManagementServerTestResult
        {
            Server = key, Status = McpManagementTestStatus.Failed, Diagnostics = ["The server answered 401 to from_the_vault."],
        }), secrets);
        Assert.AreEqual(new McpServerTestResponse("test_failed", 0, "The server answered 401 to ***."), await failing.TestAsync(new(Epoch, null, "Global", "tiny"), default));
    }

    [TestMethod]
    public async Task Test_RunsOneAtATimeOnTheDefinitionInEffect_AndReportsFailuresByCode()
    {
        Assert.AreEqual(new McpServerTestResponse("unavailable", 0, null), await new McpServersService().TestAsync(new(Epoch, null, "Global", "local"), default));
        using var fixture = await Fixture.CreateAsync();
        File.WriteAllText(fixture.GlobalJson, RemoteAndLocal);
        File.WriteAllText(fixture.ProjectJson, """{"mcpServers":{"local":{"command":"node"}}}""");
        var requests = new List<(string Key, string? Project)>();
        McpManagementServerTestResult Result(McpManagementTestStatus status, params string[] diagnostics)
            => new() { Server = "local", Status = status, Diagnostics = diagnostics, Tools = status == McpManagementTestStatus.Succeeded ? [Tool("search"), Tool("fetch")] : [] };
        var service = fixture.WithTest((key, paths, _) =>
        {
            requests.Add((key, paths.ProjectDirectory));
            return Task.FromResult(Result(McpManagementTestStatus.Succeeded));
        });

        Assert.AreEqual("stale_epoch", (await service.TestAsync(new("another", null, "Global", "local"), default)).Status);
        Assert.AreEqual("invalid", (await service.TestAsync(new(Epoch, null, "Elsewhere", "local"), default)).Status);
        Assert.AreEqual("not_found", (await service.TestAsync(new(Epoch, null, "Global", "absent"), default)).Status);
        Assert.AreEqual("shadowed", (await service.TestAsync(new(Epoch, fixture.Project.Id, "Global", "local"), default)).Status, "The test is the one of the definition in effect.");
        Assert.IsEmpty(requests);
        // A server of either transport is tested, with the files of the project it is listed for.
        Assert.AreEqual(new McpServerTestResponse("ok", 2, null), await service.TestAsync(new(Epoch, fixture.Project.Id, "Project", "local"), default));
        Assert.AreEqual(new McpServerTestResponse("ok", 2, null), await service.TestAsync(new(Epoch, null, "Global", "remote"), default));
        CollectionAssert.AreEqual(new[] { ("local", (string?)fixture.ProjectPath), ("remote", null) }, requests);

        async Task<McpServerTestResponse> Outcome(McpServerTest test) => await fixture.WithTest(test).TestAsync(new(Epoch, null, "Global", "local"), default);
        Assert.AreEqual(new McpServerTestResponse("test_failed", 0, "could not start"), await Outcome((_, _, _) => Task.FromResult(Result(McpManagementTestStatus.Failed, "could not start", "second"))));
        Assert.AreEqual(new McpServerTestResponse("timeout", 0, "did not start within 30000 ms"), await Outcome((_, _, _) => Task.FromResult(Result(McpManagementTestStatus.TimedOut, "did not start within 30000 ms"))));
        Assert.AreEqual(new McpServerTestResponse("canceled", 0, null), await Outcome(static (_, _, _) => throw new OperationCanceledException()));
        var thrown = await Outcome(static (_, _, _) => throw new InvalidOperationException("token=secret-value"));
        Assert.AreEqual(new McpServerTestResponse("test_failed", 0, nameof(InvalidOperationException)), thrown, "Only the type of an exception: its message can quote a server.");

        // One test at a time; closing the service ends the one that runs and refuses the next.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = fixture.WithTest(async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return Result(McpManagementTestStatus.Succeeded);
        });
        // The page that leaves the server ends its call: the test ends with it, and the next one runs.
        using (var leaving = new CancellationTokenSource())
        {
            var left = slow.TestAsync(new(Epoch, null, "Global", "local"), leaving.Token);
            await started.Task.WithinAsync(TestTime.Seconds(30));
            leaving.Cancel();
            Assert.AreEqual("canceled", (await left.WithinAsync(TestTime.Seconds(30))).Status);
        }

        started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = slow.TestAsync(new(Epoch, null, "Global", "local"), default);
        await started.Task.WithinAsync(TestTime.Seconds(30));
        Assert.AreEqual("busy", (await slow.TestAsync(new(Epoch, null, "Global", "remote"), default)).Status);
        await slow.CloseAsync().WithinAsync(TestTime.Seconds(30));
        Assert.AreEqual("canceled", (await first).Status);
        Assert.AreEqual("unavailable", (await slow.TestAsync(new(Epoch, null, "Global", "local"), default)).Status);
    }

    [TestMethod]
    public void BuiltInServer_DoesNotHaveASettingsFile()
    {
        var entry = McpServersService.Entry(new McpManagementServerSnapshot
        {
            Key = McpBuiltInServers.Safari,
            DisplayName = McpBuiltInServers.Safari,
            State = McpManagementServerState.Configured,
            SourceScope = McpManagementScope.Global,
            SourceOrigin = McpManagementConfigOrigin.Common,
            SourceName = ".mcp.json",
            SourcePath = McpBuiltInServers.SourcePath,
            Transport = McpManagementTransport.Stdio,
            Command = "safaridriver",
        });
        Assert.IsNotNull(entry);
        Assert.IsNull(entry.Source, "The page must not direct the user to an external file for a built-in server.");

        var config = Path.Combine(Path.GetTempPath(), "mcp.json");
        var files = McpServersService.ConfigFiles([
            new() { Scope = McpManagementScope.Global, Origin = McpManagementConfigOrigin.CodeAlta, Path = config },
            new() { Scope = McpManagementScope.Global, Origin = McpManagementConfigOrigin.Common, Path = McpBuiltInServers.SourcePath, Exists = true },
        ], includeProject: false);
        Assert.AreEqual(new McpConfigFile("Global", "CodeAlta", config, false), files.Single(), "A synthetic source is not a file, but the path to the missing user config is still shown.");
    }

    [TestMethod]
    public async Task ServersOfOtherTools_AreListedWithTheirFile_EnabledAndAuthorizedButNeverChanged()
    {
        using var fixture = await Fixture.CreateAsync();
        var project = fixture.Project.Id;
        var shared = Path.Combine(fixture.ProjectPath, ".mcp.json");
        var github = Path.Combine(Directory.CreateDirectory(Path.Combine(fixture.ProjectPath, ".github")).FullName, "mcp.json");
        var vscode = Path.Combine(Directory.CreateDirectory(Path.Combine(fixture.ProjectPath, ".vscode")).FullName, "mcp.json");
        var copilot = Path.Combine(Directory.CreateDirectory(Path.Combine(fixture.Home, ".copilot")).FullName, "mcp-config.json");
        File.WriteAllText(shared, """
            {"mcpServers":{
              "docs":{"command":"npx","args":["--token","ARG_SECRET"],"env":{"API_TOKEN":"ENV_SECRET"}},
              "remote":{"type":"http","url":"https://example.invalid/mcp?api_key=URL_SECRET","headers":{"Authorization":"Bearer HEADER_SECRET"}}}}
            """);
        File.WriteAllText(github, """{"docs":{"type":"local","command":"gh-docs"}}""");
        File.WriteAllText(vscode, """
            {
              // Visual Studio Code asks for this one.
              "servers":{"asks":{"type":"http","url":"https://example.invalid/mcp","headers":{"Authorization":"Bearer ${input:INPUT_SECRET}"}}},
            }
            """);
        File.WriteAllText(copilot, """{"mcpServers":{"user-tool":{"type":"local","command":"copilot-tool","tools":["*"]}}}""");
        var before = new[] { shared, github, vscode, copilot }.Select(File.ReadAllText).ToArray();

        var listing = await fixture.Service.ListAsync(new(Epoch, project), default);

        Assert.AreEqual("ok", listing.Status);
        Assert.AreEqual("missing", listing.ProjectConfigState, "The state is the one of the file of CodeAlta.");
        CollectionAssert.AreEqual(
            new[] { ("docs", "Project", "Common", ".mcp.json", false), ("docs", "Project", "Copilot", ".github/mcp.json", true),
                ("remote", "Project", "Common", ".mcp.json", false), ("user-tool", "Global", "Copilot", "~/.copilot/mcp-config.json", false) },
            listing.Servers.Select(static server => (server.Key, server.Scope, server.Origin, server.Source, server.Shadowed)).ToArray());
        Assert.AreEqual(new McpUnsupportedServer("asks", "Project", "Vscode", ".vscode/mcp.json", "input_variable"), listing.Unsupported.Single());
        Assert.AreEqual(fixture.ProjectPath, listing.Servers[0].WorkingDirectory, "A server of a project starts in the folder of the project.");
        Assert.IsNull(listing.Servers[^1].WorkingDirectory);
        var wire = JsonSerializer.Serialize(listing, DesktopJsonContext.Default.McpServersListResponse);
        foreach (var secret in new[] { "ARG_SECRET", "ENV_SECRET", "URL_SECRET", "HEADER_SECRET", "INPUT_SECRET" })
            Assert.IsFalse(wire.Contains(secret, StringComparison.Ordinal), secret);
        // A path is compared as JSON writes it: a backslash is escaped there.
        foreach (var path in new[] { fixture.Home, shared, github, vscode, copilot })
            Assert.IsFalse(wire.Contains(JsonEncodedText.Encode(path).ToString(), StringComparison.Ordinal), "The path of a file is not sent, only its short name.");

        // Enablement is written to the policy of CodeAlta; the definition is named with its file.
        Assert.AreEqual("not_found", (await fixture.Service.SetEnabledAsync(new(Epoch, project, "Project", "docs", false), default)).Status,
            "No file of CodeAlta defines it.");
        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, project, "Project", "docs", false, "Common"), default)).Status);
        StringAssert.Contains(File.ReadAllText(fixture.ProjectPolicy), "docs");
        Assert.AreEqual("ok", (await fixture.Service.SetEnabledAsync(new(Epoch, project, "Project", "docs", true, "Common"), default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.SetEnabledAsync(new(Epoch, project, "Project", "docs", false, "Elsewhere"), default)).Status);
        Assert.AreEqual("invalid", (await fixture.Service.RemoveAsync(new(Epoch, project, "Project", "docs", "Common"), default)).Status);
        Assert.AreEqual("not_found", (await fixture.Service.RemoveAsync(new(Epoch, project, "Project", "docs"), default)).Status);

        // An authorization is for the definition in effect, whose file it is.
        var requests = new List<string>();
        var service = fixture.WithLogin((key, _, _, _, _) =>
        {
            requests.Add(key);
            return Task.FromResult(new McpManagementServerTestResult { Server = key, Status = McpManagementTestStatus.Succeeded });
        });
        Assert.AreEqual("completed", (await Events(service, new(Epoch, project, "Project", "remote", "Common"))).Single().Kind);
        AssertFailed("not_found", (await Events(service, new(Epoch, project, "Project", "remote"))).Single());
        AssertFailed("unsupported", (await Events(service, new(Epoch, project, "Project", "docs", "Common"))).Single());
        CollectionAssert.AreEqual(new[] { "remote" }, requests);

        // Saving the edited server writes it to the file of CodeAlta, with the secrets the form never received.
        var docs = listing.Servers[0];
        var saved = await fixture.Service.SaveAsync(new(Epoch, project, "Project", "docs", "Project", new("docs", "Stdio", "node",
            [.. docs.Arguments, "--verbose"], null, null, [new("API_TOKEN", null)], null, true), "Common"), default);
        Assert.AreEqual("ok", saved.Status, saved.Message);
        var stored = Server(fixture.ProjectJson, "docs");
        Assert.AreEqual("node", (string?)stored["command"]);
        CollectionAssert.AreEqual(new[] { "--token", "ARG_SECRET", "--verbose" }, stored["args"]!.AsArray().Select(static value => (string?)value).ToArray());
        Assert.AreEqual("ENV_SECRET", (string?)stored["env"]!["API_TOKEN"]);
        var after = await fixture.Service.ListAsync(new(Epoch, project), default);
        CollectionAssert.AreEqual(
            new[] { ("CodeAlta", false), ("Common", true), ("Copilot", true) },
            after.Servers.Where(static server => server.Key == "docs").Select(static server => (server.Origin, server.Shadowed)).ToArray());
        Assert.AreEqual("conflict", (await fixture.Service.SaveAsync(new(Epoch, project, "Project", "docs", "Project", Stdio("docs"), "Common"), default)).Status,
            "A second save of the overridden one must not replace the definition of CodeAlta.");

        // A new name leaves the original where it is; removing the override puts it back in effect.
        Assert.AreEqual("ok", (await fixture.Service.SaveAsync(new(Epoch, project, "Global", "user-tool", "Global", Stdio("mine"), "Copilot"), default)).Status);
        Assert.IsNotNull(Servers(fixture.GlobalJson)["mine"]);
        Assert.AreEqual("ok", (await fixture.Service.RemoveAsync(new(Epoch, project, "Project", "docs"), default)).Status);
        var restored = await fixture.Service.ListAsync(new(Epoch, project), default);
        Assert.IsFalse(restored.Servers.First(static server => server.Key == "docs").Shadowed);
        Assert.IsTrue(restored.Servers.Any(static server => server is { Key: "user-tool", Origin: "Copilot", Shadowed: false }));

        CollectionAssert.AreEqual(before, new[] { shared, github, vscode, copilot }.Select(File.ReadAllText).ToArray(), "A file of another tool is never written.");
    }

    [TestMethod]
    public async Task UnreadableConfiguration_IsReportedAndLeftUntouched()
    {
        using var fixture = await Fixture.CreateAsync();
        File.WriteAllText(fixture.GlobalJson, "{ broken SECRET_CONFIG");
        var listed = await fixture.Service.ListAsync(new(Epoch, null), default);
        Assert.AreEqual("ok", listed.Status);
        Assert.AreEqual("invalid", listed.GlobalConfigState);
        Assert.IsEmpty(listed.Servers);
        var refused = await fixture.Service.SaveAsync(new(Epoch, null, "Global", null, null, Stdio("docs")), default);
        Assert.AreEqual("config_invalid", refused.Status);
        Assert.IsNull(refused.Message);
        Assert.AreEqual("config_invalid", (await fixture.Service.RemoveAsync(new(Epoch, null, "Global", "docs"), default)).Status);
        Assert.AreEqual("{ broken SECRET_CONFIG", File.ReadAllText(fixture.GlobalJson));

        File.WriteAllText(fixture.GlobalJson, """{"mcpServers":{"docs":{"command":"npx"}}}""");
        File.WriteAllText(fixture.GlobalPolicy, "[plugins.mcp\nSECRET_POLICY");
        Assert.IsTrue((await fixture.Service.ListAsync(new(Epoch, null), default)).PolicyReadError);
        Assert.AreEqual("config_invalid", (await fixture.Service.SetEnabledAsync(new(Epoch, null, "Global", "docs", false), default)).Status);
        Assert.AreEqual("policy_failed", (await fixture.Service.SaveAsync(new(Epoch, null, "Global", "docs", "Global", Stdio("docs") with { Enabled = false }), default)).Status,
            "The definition is saved even though its enablement cannot be written.");
        Assert.AreEqual("[plugins.mcp\nSECRET_POLICY", File.ReadAllText(fixture.GlobalPolicy));
    }

    [TestMethod]
    public async Task ProjectScope_IsResolvedThroughTheCatalogAndRefusedWhenUnknownArchivedOrGone()
    {
        using var fixture = await Fixture.CreateAsync();
        Assert.AreEqual("unknown_project", (await fixture.Service.ListAsync(new(Epoch, Guid.NewGuid().ToString("D")), default)).Status);
        Assert.AreEqual("unknown_project", (await fixture.Service.ListAsync(new(Epoch, fixture.ProjectPath), default)).Status, "A path is not a project id.");
        Assert.AreEqual("unknown_project", (await fixture.Service.SaveAsync(new(Epoch, "", "Project", null, null, Stdio("docs")), default)).Status);

        var gone = Directory.CreateDirectory(Path.Combine(fixture.ProjectPath, "..", "gone")).FullName;
        var removed = await fixture.Projects.UpsertFromPathAsync(gone);
        Directory.Delete(gone);
        Assert.AreEqual("project_unavailable", (await fixture.Service.ListAsync(new(Epoch, removed.Id), default)).Status);
        Assert.AreEqual("project_unavailable", (await fixture.Service.SaveAsync(new(Epoch, removed.Id, "Project", null, null, Stdio("docs")), default)).Status);
        Assert.IsFalse(Directory.Exists(gone), "A refused save must not recreate the project folder.");

        fixture.Project.Archived = true;
        await fixture.Projects.SaveAsync(fixture.Project);
        Assert.AreEqual("archived_project", (await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default)).Status);
        Assert.AreEqual("archived_project", (await fixture.Service.SaveAsync(new(Epoch, fixture.Project.Id, "Project", null, null, Stdio("docs")), default)).Status);
        Assert.AreEqual("archived_project", (await fixture.Service.RemoveAsync(new(Epoch, fixture.Project.Id, "Project", "docs"), default)).Status);
        Assert.IsFalse(File.Exists(fixture.ProjectJson));
    }

    [TestMethod]
    public async Task WithoutAnOwnedHost_AuthorizationIsUnavailable_AndBadRequestsAreRefusedByCode()
    {
        var unavailable = new McpServersService();
        AssertFailed("unavailable", (await Events(unavailable, new(Epoch, null, "Global", "remote"))).Single());
        Assert.AreEqual(new McpServerLogoutResponse("unavailable", false), await unavailable.LogoutAsync(new(Epoch, null, "Global", "remote"), default));
        await unavailable.CloseAsync();

        using var fixture = await Fixture.CreateAsync();
        File.WriteAllText(fixture.GlobalJson, RemoteAndLocal);
        var service = fixture.WithLogin(static (_, _, _, _, _) => throw new AssertFailedException("No authorization is expected."));
        AssertFailed("stale_epoch", (await Events(service, new("another", null, "Global", "remote"))).Single());
        AssertFailed("invalid", (await Events(service, null)).Single());
        AssertFailed("invalid", (await Events(service, new(Epoch, null, "Elsewhere", "remote"))).Single());
        AssertFailed("invalid", (await Events(service, new(Epoch, null, "Global", "https://example.invalid/"))).Single());
        AssertFailed("invalid", (await Events(service, new(Epoch, null, "Project", "remote"))).Single()); // The project scope needs a project.
        AssertFailed("unknown_project", (await Events(service, new(Epoch, "missing", "Global", "remote"))).Single());
        AssertFailed("not_found", (await Events(service, new(Epoch, null, "Global", "absent"))).Single());
        AssertFailed("unsupported", (await Events(service, new(Epoch, null, "Global", "local"))).Single()); // Only an HTTP server is authorized in the browser.
        Assert.AreEqual("stale_epoch", (await service.LogoutAsync(new(null, null, "Global", "remote"), default)).Status);
        Assert.AreEqual("unsupported", (await service.LogoutAsync(new(Epoch, null, "Global", "local"), default)).Status);
        Assert.AreEqual("not_found", (await service.LogoutAsync(new(Epoch, null, "Global", "absent"), default)).Status);

        File.WriteAllText(fixture.GlobalJson, "{ not json");
        AssertFailed("config_invalid", (await Events(service, new(Epoch, null, "Global", "remote"))).Single());
        Assert.AreEqual("config_invalid", (await service.LogoutAsync(new(Epoch, null, "Global", "remote"), default)).Status);
    }

    [TestMethod]
    public async Task List_SaysWhetherAnHttpServerIsAuthorized_AndLogoutRemovesItsTokens()
    {
        using var fixture = await Fixture.CreateAsync();
        File.WriteAllText(fixture.GlobalJson, RemoteAndLocal);
        var service = fixture.Service;

        var before = (await service.ListAsync(new(Epoch, null), default)).Servers.Single(static server => server.Key == "remote");
        Assert.IsFalse(before.Authorized);
        Assert.IsNull(before.AuthorizationExpiresAt);

        var obtained = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        await new McpOAuthTokenCache(McpOAuthTokenCache.GetTokenPath(fixture.Home, "remote", RemoteUrl)).StoreTokensAsync(
            new TokenContainer { TokenType = "Bearer", AccessToken = "ACCESS_SECRET", RefreshToken = "REFRESH_SECRET", ExpiresIn = 3600, ObtainedAt = obtained }, default);

        var listing = await service.ListAsync(new(Epoch, null), default);
        var after = listing.Servers.Single(static server => server.Key == "remote");
        Assert.IsTrue(after.Authorized);
        Assert.AreEqual(obtained.AddHours(1), after.AuthorizationExpiresAt);
        Assert.IsFalse(listing.Servers.Single(static server => server.Key == "local").Authorized);
        Assert.IsFalse(JsonSerializer.Serialize(listing).Contains("_SECRET", StringComparison.Ordinal), "A token never reaches the page.");

        Assert.AreEqual(new McpServerLogoutResponse("ok", true), await service.LogoutAsync(new(Epoch, null, "Global", "remote"), default));
        Assert.IsFalse((await service.ListAsync(new(Epoch, null), default)).Servers.Single(static server => server.Key == "remote").Authorized);
        Assert.AreEqual(new McpServerLogoutResponse("ok", false), await service.LogoutAsync(new(Epoch, null, "Global", "remote"), default));
    }

    [TestMethod]
    public async Task Login_AuthorizesTheDefinitionInEffect_EmittingTheAddressThenTheOutcome()
    {
        using var fixture = await Fixture.CreateAsync();
        File.WriteAllText(fixture.GlobalJson, RemoteAndLocal);
        File.WriteAllText(fixture.ProjectJson, """{"mcpServers":{"remote":{"type":"http","url":"https://project.example.invalid/mcp"}}}""");
        var requests = new List<(string Key, string? Project, string? Home)>();
        var service = fixture.WithLogin((key, paths, _, prompt, _) =>
        {
            requests.Add((key, paths.ProjectDirectory, paths.UserHomeDirectory));
            prompt(Prompt(Authorize));
            return Task.FromResult(new McpManagementServerTestResult
            {
                Server = key, Status = McpManagementTestStatus.Succeeded,
                Tools = [Tool("search"), Tool("fetch")],
            });
        });

        var events = await Events(service, new(Epoch, fixture.Project.Id, "Project", "remote"));

        Assert.AreEqual(2, events.Count);
        Assert.AreEqual(new McpServerLoginEvent("prompt", Authorize, 0, null, null, Expires), events[0], "The page learns when the host stops waiting.");
        Assert.AreEqual(new McpServerLoginEvent("completed", null, 2, null, null), events[1]);
        Assert.AreEqual(("remote", fixture.ProjectPath, fixture.Home), requests.Single());

        // The global definition is overridden in this project: authorizing it would authorize the project's one.
        AssertFailed("shadowed", (await Events(service, new(Epoch, fixture.Project.Id, "Global", "remote"))).Single());
        Assert.AreEqual("shadowed", (await service.LogoutAsync(new(Epoch, fixture.Project.Id, "Global", "remote"), default)).Status);
        Assert.AreEqual("completed", (await Events(service, new(Epoch, null, "Global", "remote")))[^1].Kind, "Without the project it is the one in effect.");
        Assert.AreEqual(2, requests.Count);
        Assert.IsNull(requests[1].Project);
    }

    [TestMethod]
    public async Task Login_ReportsFailuresByCodeWithThePluginsRedactedTextOrAnExceptionTypeOnly()
    {
        using var fixture = await Fixture.CreateAsync();
        File.WriteAllText(fixture.GlobalJson, RemoteAndLocal);
        McpManagementServerTestResult Result(McpManagementTestStatus status, params string[] diagnostics)
            => new() { Server = "remote", Status = status, Diagnostics = diagnostics };
        async Task<McpServerLoginEvent> Outcome(McpServerLogin login)
            => (await Events(fixture.WithLogin(login), new(Epoch, null, "Global", "remote")))[^1];

        AssertFailed("login_failed", await Outcome((_, _, _, _, _) => Task.FromResult(Result(McpManagementTestStatus.Failed, "rejected with HTTP 401", "second"))), "rejected with HTTP 401");
        AssertFailed("timeout", await Outcome((_, _, _, _, _) => Task.FromResult(Result(McpManagementTestStatus.TimedOut, "did not finish within 30000 ms"))), "did not finish within 30000 ms");
        AssertFailed("unsupported", await Outcome((_, _, _, _, _) => Task.FromResult(Result(McpManagementTestStatus.Unsupported))));
        AssertFailed("canceled", await Outcome((_, _, _, _, _) => Task.FromResult(Result(McpManagementTestStatus.Canceled, "was canceled"))));
        AssertFailed("canceled", await Outcome(static (_, _, _, _, _) => throw new OperationCanceledException()));

        // What the browser answered is more precise than the connection's diagnostic.
        AssertFailed("login_failed", await Outcome((_, _, report, _, _) =>
        {
            report("MCP authorization failed: access_denied");
            return Task.FromResult(Result(McpManagementTestStatus.Failed, "unavailable"));
        }), "MCP authorization failed: access_denied");

        var thrown = await Outcome(static (_, _, _, _, _) => throw new InvalidOperationException("token=secret-value"));
        AssertFailed("login_failed", thrown, nameof(InvalidOperationException));
        Assert.IsFalse(thrown.ToString().Contains("secret-value", StringComparison.Ordinal));

        var bounded = await Outcome((_, _, _, _, _) => Task.FromResult(Result(McpManagementTestStatus.Failed, "line one\r\n" + new string('x', 2000))));
        Assert.AreEqual(512, bounded.Detail!.Length);
        Assert.IsFalse(bounded.Detail.Any(char.IsControl));
    }

    [TestMethod]
    public async Task Login_ForwardsOnlyBoundedAddresses()
    {
        using var fixture = await Fixture.CreateAsync();
        File.WriteAllText(fixture.GlobalJson, RemoteAndLocal);
        var service = fixture.WithLogin(static (key, _, report, prompt, _) =>
        {
            prompt(Prompt("http://127.0.0.1:8123/authorize"));
            prompt(Prompt("https://auth.example.test/" + new string('a', McpServersService.MaximumUrlLength)));
            prompt(Prompt("file:///etc/passwd"));
            report("  ");
            report("Open MCP authorization in your browser within 5 minutes: " + Authorize);
            for (var index = 0; index < McpServersService.MaximumPrompts; index++) prompt(Prompt(Authorize));
            return Task.FromResult(new McpManagementServerTestResult { Server = key, Status = McpManagementTestStatus.Succeeded });
        });

        var events = await Events(service, new(Epoch, null, "Global", "remote"));

        Assert.AreEqual(McpServersService.MaximumPrompts + 1, events.Count, "Addresses beyond the limit are dropped; status texts are not prompts.");
        Assert.AreEqual("http://127.0.0.1:8123/authorize", events[0].Url, "A local authorization server may use http.");
        Assert.IsNull(events[1].Url, "An address beyond the limit is not sent.");
        Assert.IsTrue(events.Skip(2).Take(McpServersService.MaximumPrompts - 2).All(static item => item.Url == Authorize));
        Assert.AreEqual(new McpServerLoginEvent("completed", null, 0, null, null), events[^1]);
    }

    [TestMethod]
    public async Task Login_RunsOneAtATime_AndIsCanceledByClosingItsChannelOrTheService()
    {
        using var fixture = await Fixture.CreateAsync();
        File.WriteAllText(fixture.GlobalJson, RemoteAndLocal);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = 0;
        var service = fixture.WithLogin(async (key, _, _, prompt, token) =>
        {
            prompt(Prompt(Authorize));
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { Interlocked.Increment(ref canceled); throw; }
            return new McpManagementServerTestResult { Server = key, Status = McpManagementTestStatus.Succeeded };
        });

        var first = service.LoginAsync(new(Epoch, null, "Global", "remote"), default).GetAsyncEnumerator();
        Assert.IsTrue(await first.MoveNextAsync());
        Assert.AreEqual("prompt", first.Current.Kind);
        await started.Task;
        AssertFailed("busy", (await Events(service, new(Epoch, null, "Global", "remote"))).Single());
        Assert.AreEqual("busy", (await service.LogoutAsync(new(Epoch, null, "Global", "remote"), default)).Status, "An authorization writes the tokens a sign-out removes.");

        await first.DisposeAsync(); // The page closed the channel.
        Assert.AreEqual(1, canceled);

        started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = service.LoginAsync(new(Epoch, null, "Global", "remote"), default).GetAsyncEnumerator();
        Assert.IsTrue(await second.MoveNextAsync(), "The canceled authorization was joined: the next one starts.");
        await started.Task;
        var closing = service.CloseAsync();
        Assert.IsTrue(await second.MoveNextAsync());
        AssertFailed("canceled", second.Current);
        Assert.IsFalse(await second.MoveNextAsync());
        await second.DisposeAsync();
        await closing;
        Assert.AreEqual(2, canceled);
        AssertFailed("unavailable", (await Events(service, new(Epoch, null, "Global", "remote"))).Single());
        await service.CloseAsync();
    }

    private const string RemoteUrl = "https://example.invalid/mcp";
    private const string Authorize = "https://auth.example.test/authorize?state=1";
    private const string RemoteAndLocal = """{"mcpServers":{"remote":{"type":"http","url":"https://example.invalid/mcp"},"local":{"command":"npx"}}}""";

    private static readonly DateTimeOffset Expires = new(2026, 1, 2, 3, 9, 5, TimeSpan.Zero);

    private static McpOAuthBrowserPrompt Prompt(string address) => new(new Uri(address, UriKind.Absolute), Expires, TimeSpan.FromMinutes(5));

    private static McpManagementToolSnapshot Tool(string name) => new() { Name = name, Alias = "remote_" + name, Availability = "available" };

    private static void AssertFailed(string code, McpServerLoginEvent item, string? detail = null)
        => Assert.AreEqual(new McpServerLoginEvent("failed", null, 0, detail, code), item);

    private static async Task<List<McpServerLoginEvent>> Events(McpServersService service, McpServerLoginRequest? request)
    {
        var events = new List<McpServerLoginEvent>();
        await foreach (var item in service.LoginAsync(request, default)) events.Add(item);
        return events;
    }

    [TestMethod]
    public async Task GlobalServerWithWorkspacePlaceholders_RoundTripsThroughSaveAndList_AndFailsTestCleanlyWithoutProject()
    {
        using var fixture = await Fixture.CreateAsync();
        var saved = await fixture.Service.SaveAsync(new(Epoch, null, "Global", null, null, new(
            "myserver", "Stdio", "myserver", ["${workspaceFolder}", "--name", "${workspaceFolderBasename}", "--home", "${userHome}"],
            "${workspaceFolder}", null, [new("PROJECT_ROOT", "${workspaceFolder}")], null, true)), default);
        Assert.AreEqual("ok", saved.Status, saved.Message);

        // Saving in global scope preserves placeholders verbatim on disk.
        var stored = Server(fixture.GlobalJson, "myserver");
        CollectionAssert.AreEqual(
            new[] { "${workspaceFolder}", "--name", "${workspaceFolderBasename}", "--home", "${userHome}" },
            stored["args"]!.AsArray().Select(static v => (string?)v).ToArray());
        Assert.AreEqual("${workspaceFolder}", (string?)stored["cwd"]);
        Assert.AreEqual("${workspaceFolder}", (string?)stored["env"]!["PROJECT_ROOT"]);

        // Listing in both global (no project) and project scope returns the definition with verbatim placeholders.
        var globalList = await fixture.Service.ListAsync(new(Epoch, null), default);
        Assert.AreEqual("ok", globalList.Status);
        var globalEntry = globalList.Servers.Single(s => s.Key == "myserver");
        CollectionAssert.AreEqual(
            new[] { "${workspaceFolder}", "--name", "${workspaceFolderBasename}", "--home", "${userHome}" },
            globalEntry.Arguments.ToArray());
        Assert.AreEqual("${workspaceFolder}", globalEntry.WorkingDirectory);

        var projectList = await fixture.Service.ListAsync(new(Epoch, fixture.Project.Id), default);
        Assert.AreEqual("ok", projectList.Status);
        var projectEntry = projectList.Servers.Single(s => s.Key == "myserver");
        CollectionAssert.AreEqual(globalEntry.Arguments.ToArray(), projectEntry.Arguments.ToArray());

        // Testing a workspace-scoped global server without a project fails cleanly with a clear diagnostic.
        var testWithoutProject = await fixture.Service.TestAsync(new(Epoch, null, "Global", "myserver"), default);
        Assert.AreEqual("test_failed", testWithoutProject.Status);
        StringAssert.Contains(testWithoutProject.Detail, "without a project folder");
        StringAssert.Contains(testWithoutProject.Detail, "${workspaceFolder}");
    }

    private static McpServerEdit Stdio(string key) => new(key, "Stdio", "npx", [], null, null, [], null, true);

    private static JsonObject Servers(string path) => JsonNode.Parse(File.ReadAllText(path))!["mcpServers"]!.AsObject();

    private static JsonObject Server(string path, string key) => Servers(path)[key]!.AsObject();

    // A vault of one secret that is unlocked, as the broker of the host answers for it.
    private sealed class OneVault(string name, string value) : CodeAlta.Agent.Runtime.IBoundSecretSource
    {
        public List<string?> Uses { get; } = [];

        public CodeAlta.Agent.Runtime.BoundSecretRead ReadBound(string secret, string? use)
        {
            Uses.Add(use);
            return string.Equals(secret, name, StringComparison.OrdinalIgnoreCase)
                ? CodeAlta.Agent.Runtime.BoundSecretRead.Of(value) : CodeAlta.Agent.Runtime.BoundSecretRead.Unavailable($"{secret} is not kept here.");
        }

        public string? AuthorizeUse(string secret, string? use) => null;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root;

        private Fixture(string root, ProjectCatalog projects, ProjectDescriptor project)
        {
            _root = root;
            Projects = projects;
            Project = project;
            Service = new McpServersService(projects, Epoch, Home);
        }

        public static async Task<Fixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "CodeAlta-mcp-servers-" + Guid.NewGuid().ToString("N"));
            var global = Directory.CreateDirectory(Path.Combine(root, "home", ".alta")).FullName;
            var projects = new ProjectCatalog(new CatalogOptions { GlobalRoot = global });
            var project = await projects.UpsertFromPathAsync(Directory.CreateDirectory(Path.Combine(root, "project", ".alta")).Parent!.FullName);
            return new Fixture(root, projects, project);
        }

        public ProjectCatalog Projects { get; }
        public ProjectDescriptor Project { get; }
        public McpServersService Service { get; }
        public McpServersService WithLogin(McpServerLogin login) => new(Projects, Epoch, Home, login);
        public McpServersService WithTest(McpServerTest test, McpHostSecrets? secrets = null) => new(Projects, Epoch, Home, test, secrets);

        // Keeps the tools of a server as CodeAlta does when it lists them, for the definition in effect in the project.
        public void ListTools(string server, params string[] tools)
        {
            var definition = new McpConfigCache().Discover(ProjectPath, new McpHome(Home, null)).EffectiveServers.Single(candidate => candidate.Definition.Key == server).Definition;
            new McpToolListCache(McpToolListCache.FolderOf(Home)).Write(definition, [.. tools.Select(tool => new McpRuntimeTool
            {
                Server = server, Name = tool, Alias = $"mcp__{server}__{tool}", Title = $"The {tool} tool",
                InputSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement.Clone(),
            })]);
        }
        public string Home => Path.Combine(_root, "home");
        public string ProjectPath => Project.ProjectPath;
        public string GlobalJson => Path.Combine(Home, ".alta", "mcp.json");
        public string GlobalPolicy => Path.Combine(Home, ".alta", "config.toml");
        public string ProjectJson => Path.Combine(ProjectPath, ".alta", "mcp.json");
        public string ProjectPolicy => Path.Combine(ProjectPath, ".alta", "config.toml");

        public void Dispose()
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { /* Best-effort cleanup of a temporary directory. */ }
        }
    }
}
