using System.Text.Json;
using System.Text.Json.Nodes;
using CodeAlta.Agent;
using CodeAlta.Catalog;
using CodeAlta.CodeMode;
using CodeAlta.LiveTool;
using CodeAlta.LiveTool.Scripts;
using CodeAlta.Orchestration.Runtime.Scripts;

namespace CodeAlta.Tests;

[TestClass]
public sealed class CodeModeNamespaceMetadataTests
{
    [TestMethod]
    public async Task Discovery_UsesResolvedPathsAndRawUiToolNames_AndScopesInstructionsToOneServer()
    {
        var tools = new ToolScriptBinding(new CodeModeEchoTools(
            new AgentToolSpec("panel", "Dashboard", default) { Group = "my-server", ScriptName = "get-item" },
            new AgentToolSpec("plain", "Details", default) { Group = "my-server", ScriptName = "get_item" },
            new AgentToolSpec("other", "Other", default) { Group = "my_server", ScriptName = "get-item" }), []);
        var metadata = new CodeModeMcpMetadata(new Dictionary<string, CodeModeMcpServerMetadata>
        {
            ["my-server"] = new("my-server", "Interactive reports\nSecond line", "Panel instructions", new HashSet<string> { "get-item" }),
            ["my_server"] = new("my_server", "Other reports", "Other instructions") { Title = "Finance", Description = "Track revenue" },
            ["absent"] = new("absent", "Not bound"),
        }, ["zeta", "alpha"]);
        var api = new CodeModeApi(tools.Functions);
        var discovery = new CodeModeDiscovery(() => api, null, tools, metadata);
        var panel = tools.Functions.Single(f => f.Description == "Dashboard").Path;
        var plain = tools.Functions.Single(f => f.Description == "Details").Path;
        var other = tools.Functions.Single(f => f.Description == "Other").Path;
        var prefix = panel[..panel.LastIndexOf('.')];
        var directory = await TextAsync(discovery, "help", "mcp");
        StringAssert.Contains(directory, prefix + " (2 tools) — Interactive reports");
        StringAssert.Contains(directory, other[..other.LastIndexOf('.')] + " (1 tool) — Finance — Track revenue — Other reports");
        StringAssert.Contains(directory, """codemode.help({ path: "mcp.<server>" }) for full server instructions""");
        Assert.DoesNotContain("Second line", directory);
        Assert.DoesNotContain("Panel instructions", directory);
        Assert.DoesNotContain("Not bound", directory);
        StringAssert.Contains(directory, "alpha, zeta");
        StringAssert.Contains(directory, """alta.mcp.tool.search({ server: "<id>" })""");

        var help = await TextAsync(discovery, "help", prefix);
        StringAssert.Contains(help, "Panel instructions");
        Assert.IsTrue(help.IndexOf("Panel instructions", StringComparison.Ordinal) < help.IndexOf(panel, StringComparison.Ordinal));
        Assert.DoesNotContain("Other instructions", help);
        StringAssert.Contains(help, panel + " — Dashboard [UI view:");
        Assert.DoesNotContain("[UI view:", await TextAsync(discovery, "help", plain));
        foreach (var path in new[] { panel, prefix })
        {
            var declaration = await TextAsync(discovery, "describe", path);
            StringAssert.Contains(declaration, "[UI view:");
            StringAssert.Contains(declaration, "alta mcp tool call");
            StringAssert.Contains(declaration, "from the MCP server");
            StringAssert.Contains(declaration, "Panel instructions");
            Assert.DoesNotContain("Other instructions", declaration);
        }
        var otherDeclaration = await TextAsync(discovery, "describe", other);
        Assert.DoesNotContain("[UI view:", otherDeclaration);
        Assert.DoesNotContain("Panel instructions", otherDeclaration);
        StringAssert.Contains(otherDeclaration, "Other instructions");
        Assert.DoesNotContain("Panel instructions", await TextAsync(discovery, "describe", "mcp"));
        var result = await discovery.InvokeAsync(new CodeModeCall(1, "codemode.search", """{"query":"dashboard"}""", null, null), CancellationToken.None);
        Assert.AreEqual(panel, JsonElement.Parse(result.ValueJson!)[0].GetProperty("path").GetString());
    }

    [TestMethod]
    public async Task Describe_BoundsInstructionsByUtf8BytesAndPointsToHelpAtALineBoundary()
    {
        var tools = new ToolScriptBinding(new CodeModeEchoTools(new AgentToolSpec("read", "Details", default) { Group = "large" }), []);
        var instructions = "First line\n" + new string('中', 700) + "\nLast line";
        var metadata = new CodeModeMcpMetadata(new Dictionary<string, CodeModeMcpServerMetadata>
        {
            ["large"] = new("large", Instructions: instructions),
        }, []);
        var api = new CodeModeApi(tools.Functions);
        var discovery = new CodeModeDiscovery(() => api, null, tools, metadata);
        var declaration = await TextAsync(discovery, "describe", "mcp.large.read");
        StringAssert.Contains(declaration, "First line\n… call codemode.help({ path: \"mcp.large\" }) for full instructions.");
        Assert.DoesNotContain("中", declaration);
        Assert.DoesNotContain("Last line", declaration);
        StringAssert.Contains(await TextAsync(discovery, "help", "mcp.large"), instructions);
    }

    [TestMethod]
    public async Task Help_BoundsMultibyteInstructionsAndStillListsTheToolsOfLargeServers()
    {
        var tools = new ToolScriptBinding(new CodeModeEchoTools([.. Enumerable.Range(1, 16).Select(i => new AgentToolSpec("tool" + i, "Example", default) { Group = "large" })]), []);
        var metadata = new CodeModeMcpMetadata(new Dictionary<string, CodeModeMcpServerMetadata>
        {
            ["large"] = new("large", Instructions: "中" + string.Concat(Enumerable.Repeat("🔍", 3000)) + "end-marker"),
        }, []);
        var api = new CodeModeApi(tools.Functions);
        var help = await TextAsync(new CodeModeDiscovery(() => api, null, tools, metadata), "help", "mcp.large");
        StringAssert.Contains(help, "中🔍");
        StringAssert.Contains(help, "instructions truncated");
        Assert.DoesNotContain("end-marker", help);
        Assert.DoesNotContain("�", help);
        Assert.AreEqual(2047, help.Count(char.IsHighSurrogate));
        Assert.AreEqual(16, help.Split('\n').Count(line => line.StartsWith("mcp.large.tool", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Exec_ReadsTheDirectoryOncePerRunEvenWithoutALibrary_AndFallsBackOnReadErrors()
    {
        using var root = TestTempDirectory.Create();
        await using var runs = new CodeModeRunRegistry(null);
        var registry = new AltaCommandRegistry();
        var dispatcher = new AltaCommandDispatcher(registry, new AltaServiceCollection().Add(new CatalogOptions { GlobalRoot = root.Path }).Add(registry));
        var requests = new List<CodeModeMcpMetadataRequest>();
        var session = new CodeModeSessionTools(new CodeModeToolOptions { Runs = runs, Cache = new CodeModeScriptCache() }, () => "on")
            .WithSpaces((id, _) => Task.FromResult<SpaceFilter?>(new SpaceFilter(SpaceAssignments.Empty, "space-" + id)))
            .WithMcpMetadata((request, _) =>
            {
                requests.Add(request);
                return request.SessionId switch
                {
                    "bad" => throw new InvalidDataException(),
                    "denied" => throw new UnauthorizedAccessException(),
                    "gone" => throw new IOException(),
                    _ => ValueTask.FromResult(CodeModeMcpMetadata.Empty with { UncachedServers = ["uncached-" + request.SpaceId] }),
                };
            });
        Directory.CreateDirectory(Path.Combine(root.Path, ".git"));
        var exec = session.Create(dispatcher, new AltaSessionToolOptions { WorkingDirectory = root.Path }, [], null, null).Single(t => t.Spec.Name == "exec");
        Assert.IsEmpty(requests);
        Assert.DoesNotContain("uncached-space", exec.Spec.Description);
        StringAssert.Contains(exec.Spec.Description, "alta.mcp.tool.search");
        var args = new JsonObject { ["code"] = "return (await codemode.help({path:'mcp'})) + (await codemode.help({path:'mcp'}));" };
        foreach (var id in new[] { "first", "second", "bad", "denied", "gone" })
        {
            var invocation = new AgentToolInvocation(new ModelProviderId("provider"), id, "call", "exec", JsonElement.Parse(args.ToJsonString())) { Tools = new CodeModeEchoTools() };
            var result = await exec.Handler(invocation, CancellationToken.None);
            var text = string.Join('\n', result.Items.OfType<AgentToolResultItem.Text>().Select(t => t.Value));
            Assert.IsTrue(result.Success, text);
            StringAssert.Contains(text, "No MCP tools");
            if (id is "first" or "second")
            {
                StringAssert.Contains(text, "uncached-space-" + id);
            }
            else
            {
                Assert.DoesNotContain("uncached-space", text);
            }

            Assert.AreEqual(new CodeModeMcpMetadataRequest(id, root.Path, "space-" + id), requests[^1]);
        }

        Assert.HasCount(5, requests);
    }

    private static async Task<string> TextAsync(CodeModeDiscovery discovery, string method, string path)
    {
        var args = new JsonObject { ["path"] = path };
        var result = await discovery.InvokeAsync(new CodeModeCall(1, "codemode." + method, args.ToJsonString(), null, null), CancellationToken.None);
        Assert.IsTrue(result.Succeeded, result.Error?.Message);
        return JsonElement.Parse(result.ValueJson!).GetString()!;
    }
}
