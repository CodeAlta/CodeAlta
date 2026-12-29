using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Plugin.Mcp;
using CodeAlta.Plugins.Abstractions;
using ModelContextProtocol.Authentication;
using XenoAtom.CommandLine;

namespace CodeAlta.Tests;

[TestClass]
public sealed partial class McpRuntimeServiceTests
{
    // Global MCP configuration, policy and OAuth tokens resolve under this home, never the developer's real ~/.alta.
    private readonly TempDirectory _home = TempDirectory.Create();

    [TestCleanup]
    public void DisposeHome() => _home.Dispose();

    [TestMethod]
    public async Task SearchDescribeAndCall_UseStdioAndApplyToolPolicy()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp]
            max_tool_output_chars = 12

            [plugins.mcp.servers.tiny]
            disabled_tools = ["disabled"]
            """);
        await using var service = new McpRuntimeService(_home.Path);
        var request = new McpRuntimeRequest { ProjectDirectory = project.Path };

        var search = await service.SearchToolsAsync(request, serverFilter: null, query: null, CancellationToken.None);
        var disabledDiagnostics = new List<McpRuntimeDiagnostic>();
        var disabled = await service.DescribeToolAsync(request, "tiny", "disabled", disabledDiagnostics, CancellationToken.None);
        var callDiagnostics = new List<McpRuntimeDiagnostic>();
        var call = await service.CallToolAsync(
            request,
            "tiny",
            "echo",
            new Dictionary<string, object?> { ["text"] = JsonDocument.Parse("\"hello\"").RootElement.Clone() },
            callDiagnostics,
            CancellationToken.None);
        var secretDiagnostics = new List<McpRuntimeDiagnostic>();
        var secret = await service.CallToolAsync(request, "tiny", "secret", new Dictionary<string, object?>(), secretDiagnostics, CancellationToken.None);

        Assert.AreEqual(0, search.Diagnostics.Count);
        CollectionAssert.Contains(search.Tools.Select(static tool => tool.Name).ToArray(), "echo");
        CollectionAssert.DoesNotContain(search.Tools.Select(static tool => tool.Name).ToArray(), "disabled");
        Assert.IsNull(disabled);
        Assert.AreEqual("tool_disabled", disabledDiagnostics.Single().Code);
        Assert.IsNotNull(call);
        Assert.AreEqual("echo", call.Name);
        Assert.AreEqual("mcp__tiny__echo", call.Alias);
        Assert.AreEqual("echo:hello", call.ContentText);
        Assert.IsNotNull(secret);
        Assert.AreEqual("[redacted]", secret.ContentText);
        Assert.AreEqual(0, callDiagnostics.Count);
        Assert.AreEqual(0, secretDiagnostics.Count);
    }

    [TestMethod]
    public async Task SearchDescribeAndCall_ApplyAllowedToolsPolicy()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp.servers.tiny]
            allowed_tools = ["echo"]
            """);
        await using var service = new McpRuntimeService(_home.Path);
        var request = new McpRuntimeRequest { ProjectDirectory = project.Path };

        var search = await service.SearchToolsAsync(request, serverFilter: "tiny", query: null, CancellationToken.None);
        var describeDiagnostics = new List<McpRuntimeDiagnostic>();
        var describedSecret = await service.DescribeToolAsync(request, "tiny", "secret", describeDiagnostics, CancellationToken.None);
        var callDiagnostics = new List<McpRuntimeDiagnostic>();
        var calledSecret = await service.CallToolAsync(request, "tiny", "secret", new Dictionary<string, object?>(), callDiagnostics, CancellationToken.None);
        var allowedDiagnostics = new List<McpRuntimeDiagnostic>();
        var allowedCall = await service.CallToolAsync(
            request,
            "tiny",
            "echo",
            new Dictionary<string, object?> { ["text"] = JsonDocument.Parse("\"ok\"").RootElement.Clone() },
            allowedDiagnostics,
            CancellationToken.None);

        Assert.AreEqual(0, search.Diagnostics.Count, string.Join(Environment.NewLine, search.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        CollectionAssert.AreEqual(new[] { "echo" }, search.Tools.Select(static tool => tool.Name).ToArray());
        Assert.IsNull(describedSecret);
        Assert.AreEqual("tool_disabled", describeDiagnostics.Single().Code);
        StringAssert.Contains(describeDiagnostics.Single().Message, "allowed_tools");
        Assert.IsNull(calledSecret);
        Assert.AreEqual("tool_disabled", callDiagnostics.Single().Code);
        Assert.IsNotNull(allowedCall);
        Assert.AreEqual("echo:ok", allowedCall.ContentText);
        Assert.AreEqual(0, allowedDiagnostics.Count);
    }

    [TestMethod]
    public async Task ListDirectTools_AppliesDirectExposurePolicy()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp]
            direct_exposure = "allowlist"

            [plugins.mcp.servers.tiny]
            direct_tools = ["echo"]
            disabled_tools = ["secret"]
            """);
        await using var service = new McpRuntimeService(_home.Path);

        var direct = await service.ListDirectToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, CancellationToken.None);

        Assert.AreEqual(0, direct.Diagnostics.Count, string.Join(Environment.NewLine, direct.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        CollectionAssert.AreEqual(new[] { "mcp__tiny__echo" }, direct.Tools.Select(static tool => tool.Alias).ToArray());
    }

    [TestMethod]
    public async Task ListDirectTools_AutoUsesExplicitDirectToolsWhenOverThreshold()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp]
            direct_exposure = "auto"
            direct_tool_threshold = 1

            [plugins.mcp.servers.tiny]
            direct_tools = ["echo"]
            """);
        await using var service = new McpRuntimeService(_home.Path);

        var direct = await service.ListDirectToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, CancellationToken.None);

        Assert.AreEqual(0, direct.Diagnostics.Count, string.Join(Environment.NewLine, direct.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        CollectionAssert.AreEqual(new[] { "echo" }, direct.Tools.Select(static tool => tool.Name).ToArray());
    }

    [TestMethod]
    public async Task PluginBeforeAgentRun_ExposesAndInvokesDirectMcpTool()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp]
            direct_exposure = "allowlist"

            [plugins.mcp.servers.tiny]
            direct_tools = ["echo"]
            allowed_tools = ["echo"]
            """);
        var plugin = new McpPlugin(createPresentation: null, _home.Path);
        var inactiveContext = new PluginBeforeAgentRunContext
        {
            Plugin = CreatePluginDescriptor(),
            Services = NoopPluginServices.Create(),
            ProjectPath = project.Path,
        };

        Assert.IsNull(await plugin.OnBeforeAgentRunAsync(inactiveContext, CancellationToken.None));

        var contribution = plugin.GetAltaCommands().Single();
        var stdout = new StringWriter(CultureInfo.InvariantCulture);
        var stderr = new StringWriter(CultureInfo.InvariantCulture);
        var app = new CommandApp("alta", "test") { contribution.CreateCommandNode(CreateAltaContext(stdout, stderr, project.Path)) };
        var activateExitCode = await app.RunAsync(["mcp", "activate", "tiny"], new CommandRunConfig { Out = TextWriter.Null, Error = stderr });
        Assert.AreEqual(0, activateExitCode, stderr.ToString());
        using (var activateRecord = JsonDocument.Parse(stdout.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Last()))
        {
            Assert.AreEqual("alta.mcp.activate", activateRecord.RootElement.GetProperty("type").GetString());
            Assert.AreEqual(1, activateRecord.RootElement.GetProperty("activeToolCount").GetInt32());
            Assert.AreEqual(0, activateRecord.RootElement.GetProperty("diagnosticCount").GetInt32());
            // From a terminal there is no running turn to take the tools: they come with the next agent run.
            Assert.AreEqual("next_run", activateRecord.RootElement.GetProperty("toolsAvailable").GetString());
            Assert.AreEqual(0, activateRecord.RootElement.GetProperty("registeredToolCount").GetInt32());
            Assert.IsTrue(activateRecord.RootElement.GetProperty("nextTurnRequired").GetBoolean());
            StringAssert.Contains(activateRecord.RootElement.GetProperty("note").GetString()!, "next agent run");
        }

        var context = new PluginBeforeAgentRunContext
        {
            Plugin = CreatePluginDescriptor(),
            Services = NoopPluginServices.Create(),
            ProjectPath = project.Path,
        };

        var before = await plugin.OnBeforeAgentRunAsync(context, CancellationToken.None);

        Assert.IsNotNull(before);
        var tool = before.AdditionalTools.Single();
        Assert.AreEqual("mcp__tiny__echo", tool.Spec.Name);
        Assert.AreEqual("object", tool.Spec.InputSchema.GetProperty("type").GetString());
        Assert.IsTrue(tool.Spec.InputSchema.GetProperty("properties").TryGetProperty("text", out _));
        using var arguments = JsonDocument.Parse("{\"text\":\"hi\"}");
        var result = await tool.Handler(
            new AgentToolInvocation(new ModelProviderId("test"), "session", "call", tool.Spec.Name, arguments.RootElement.Clone()),
            CancellationToken.None);
        Assert.IsTrue(result.Success, result.Error);
        Assert.AreEqual("echo:hi", Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value);

        var prompt = await plugin.GetSystemPromptContributions().Single().Content(
            new PluginSystemPromptContext
            {
                HasAlta = true,
                Plugin = CreatePluginDescriptor(),
                Services = NoopPluginServices.Create(),
                ProjectPath = project.Path,
            },
            CancellationToken.None);
        Assert.IsNotNull(prompt);
        StringAssert.Contains(prompt, "- Active: `tiny`");
        Assert.DoesNotContain("- Inactive:", prompt);
        StringAssert.Contains(prompt, "alta mcp activate <id>/<tool>");
    }

    [TestMethod]
    public async Task PluginStatus_CountsTheToolsOfTheServersASessionActivated()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp]
            direct_exposure = "allowlist"

            [plugins.mcp.servers.tiny]
            direct_tools = ["echo"]
            allowed_tools = ["echo"]
            """);
        var plugin = new McpPlugin(createPresentation: null, _home.Path);
        McpManagementSnapshot Snapshot() => new McpManagementService(_home.Path).RefreshSnapshot(new McpManagementRequest { ProjectDirectory = project.Path, ProbeWritability = false });
        var before = plugin.CreateStatus(Snapshot(), "session-a");

        var stdout = new StringWriter(CultureInfo.InvariantCulture);
        var stderr = new StringWriter(CultureInfo.InvariantCulture);
        var app = new CommandApp("alta", "test") { plugin.GetAltaCommands().Single().CreateCommandNode(CreateAltaContext(stdout, stderr, project.Path, "session-a")) };
        Assert.AreEqual(0, await app.RunAsync(["mcp", "activate", "tiny"], new CommandRunConfig { Out = TextWriter.Null, Error = stderr }), stderr.ToString());
        var active = plugin.CreateStatus(Snapshot(), "session-a");
        var other = plugin.CreateStatus(Snapshot(), "session-b");

        // A host shows this per session: only the session that activated the server counts its tools.
        Assert.IsNotNull(before);
        Assert.AreEqual(PluginStatusTone.Info, before.Tone);
        StringAssert.EndsWith(before.Text, "tools not loaded");
        Assert.IsNotNull(active);
        Assert.AreEqual("MCP", active.Label);
        Assert.AreEqual(PluginStatusTone.Success, active.Tone);
        StringAssert.EndsWith(active.Text, "active tools 1");
        Assert.AreEqual(before, other);
    }

    // A schema that OpenAI strict mode cannot express (an open map, a required name without its property) is sent as
    // it is: no provider refuses it, OpenAI sends it non-strict, and the model fills the real arguments.
    [TestMethod]
    public async Task PluginBeforeAgentRun_SendsTheSchemaOfAnMcpToolAsItIs()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(
            project.Path,
            "atlassian",
            logPath: null,
            extraEnv: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["MCP_TEST_INCOMPATIBLE_TOOL"] = "1",
            });
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp]
            direct_exposure = "allowlist"

            [plugins.mcp.servers.atlassian]
            direct_tools = ["editJiraIssue"]
            allowed_tools = ["editJiraIssue"]
            """);
        var plugin = new McpPlugin(createPresentation: null, _home.Path);
        var contribution = plugin.GetAltaCommands().Single();
        var stdout = new StringWriter(CultureInfo.InvariantCulture);
        var stderr = new StringWriter(CultureInfo.InvariantCulture);
        var app = new CommandApp("alta", "test") { contribution.CreateCommandNode(CreateAltaContext(stdout, stderr, project.Path)) };
        var activateExitCode = await app.RunAsync(["mcp", "activate", "atlassian"], new CommandRunConfig { Out = TextWriter.Null, Error = stderr });
        Assert.AreEqual(0, activateExitCode, stderr.ToString());

        var before = await plugin.OnBeforeAgentRunAsync(
            new PluginBeforeAgentRunContext
            {
                Plugin = CreatePluginDescriptor(),
                Services = NoopPluginServices.Create(),
                ProjectPath = project.Path,
            },
            CancellationToken.None);

        Assert.IsNotNull(before);
        var tool = before.AdditionalTools.Single();
        Assert.AreEqual("mcp__atlassian__editJiraIssue", tool.Spec.Name);
        var schema = tool.Spec.InputSchema;
        Assert.IsFalse(schema.TryGetProperty("properties", out _), schema.GetRawText());
        Assert.AreEqual("fields", schema.GetProperty("required").EnumerateArray().Single().GetString());
        var map = schema.GetProperty("additionalProperties");
        Assert.AreEqual("object", map.GetProperty("type").GetString());
        Assert.AreEqual(JsonValueKind.True, map.GetProperty("additionalProperties").ValueKind);

        using var arguments = JsonDocument.Parse("""
            { "fields": { "summary": "Updated" } }
            """);
        var result = await tool.Handler(
            new AgentToolInvocation(new ModelProviderId("test"), "session", "call", tool.Spec.Name, arguments.RootElement.Clone()),
            CancellationToken.None);
        Assert.IsTrue(result.Success, result.Error);
        var text = Assert.IsInstanceOfType<AgentToolResultItem.Text>(result.Items.Single()).Value;
        StringAssert.Contains(text, "jira:");
        StringAssert.Contains(text, "\"fields\":{\"summary\":\"Updated\"}");

        using var invalidArguments = JsonDocument.Parse("""[ "not", "an", "object" ]""");
        var invalidResult = await tool.Handler(
            new AgentToolInvocation(new ModelProviderId("test"), "session", "call", tool.Spec.Name, invalidArguments.RootElement.Clone()),
            CancellationToken.None);
        Assert.IsFalse(invalidResult.Success);
        StringAssert.Contains(invalidResult.Error, "must be a JSON object");
    }

    [TestMethod]
    public async Task OAuthBrowserAuthorization_RejectsCallbackStateMismatchAndHandlesPreflight()
    {
        var port = GetFreeLoopbackPort();
        var redirectUri = new Uri($"http://127.0.0.1:{port}/mcp/oauth/callback", UriKind.Absolute);
        var messages = new List<string>();
        var authorization = new McpOAuthBrowserAuthorization(messages.Add, openBrowser: false);
        using var cancellation = new CancellationTokenSource(TestTime.Seconds(10));
        var authorizeTask = authorization.AuthorizeAsync(
            new AuthorizationCallbackContext
            {
                AuthorizationUri = new Uri("https://auth.example.test/authorize?state=expected-state", UriKind.Absolute),
                RedirectUri = redirectUri,
            },
            cancellation.Token);
        using var http = new HttpClient();
        using var preflight = new HttpRequestMessage(HttpMethod.Options, redirectUri)
        {
            Headers = { { "Origin", "https://auth.example.test" }, { "Access-Control-Request-Private-Network", "true" } },
        };

        var preflightResponse = await http.SendAsync(preflight, cancellation.Token);
        var callbackResponse = await http.GetAsync(new Uri(redirectUri.AbsoluteUri + "?code=oauth-code-secret&state=wrong-state", UriKind.Absolute), cancellation.Token);
        var code = await authorizeTask.WaitAsync(cancellation.Token);

        Assert.AreEqual(HttpStatusCode.NoContent, preflightResponse.StatusCode);
        Assert.AreEqual("true", preflightResponse.Headers.GetValues("Access-Control-Allow-Private-Network").Single());
        Assert.AreEqual(HttpStatusCode.OK, callbackResponse.StatusCode);
        Assert.IsNull(code);
        Assert.IsTrue(messages.Any(static message => message.Contains("state did not match", StringComparison.Ordinal)));
        Assert.IsFalse(string.Join(Environment.NewLine, messages).Contains("oauth-code-secret", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task Activate_UsesCallerSourceSessionForNextRunScope()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        var plugin = new McpPlugin(createPresentation: null, _home.Path);
        var contribution = plugin.GetAltaCommands().Single();
        var stdout = new StringWriter(CultureInfo.InvariantCulture);
        var stderr = new StringWriter(CultureInfo.InvariantCulture);
        var app = new CommandApp("alta", "test") { contribution.CreateCommandNode(CreateAltaContext(stdout, stderr, project.Path, sourceSessionId: "session-a")) };

        var activateExitCode = await app.RunAsync(["mcp", "activate", "tiny"], new CommandRunConfig { Out = TextWriter.Null, Error = stderr });

        Assert.AreEqual(0, activateExitCode, stderr.ToString());
        var otherSession = await plugin.OnBeforeAgentRunAsync(
            new PluginBeforeAgentRunContext
            {
                Plugin = CreatePluginDescriptor(),
                Services = NoopPluginServices.Create(),
                ProjectPath = project.Path,
                SessionId = "session-b",
            },
            CancellationToken.None);
        Assert.IsNull(otherSession, "Activation from an agent caller must not fall back to the project scope for a different session.");

        var sameSession = await plugin.OnBeforeAgentRunAsync(
            new PluginBeforeAgentRunContext
            {
                Plugin = CreatePluginDescriptor(),
                Services = NoopPluginServices.Create(),
                ProjectPath = project.Path,
                SessionId = "session-a",
            },
            CancellationToken.None);
        Assert.IsNotNull(sameSession);
        Assert.IsTrue(sameSession.AdditionalTools.Any(static tool => tool.Spec.Name == "mcp__tiny__echo"));

        var prompt = await plugin.GetSystemPromptContributions().Single().Content(
            new PluginSystemPromptContext
            {
                HasAlta = true,
                Plugin = CreatePluginDescriptor(),
                Services = NoopPluginServices.Create(),
                ProjectPath = project.Path,
                SessionId = "session-a",
            },
            CancellationToken.None);
        Assert.IsNotNull(prompt);
        StringAssert.Contains(prompt, "- Active: `tiny`");
        Assert.DoesNotContain("- Inactive:", prompt);
        StringAssert.Contains(prompt, "alta mcp activate <id>/<tool>");
    }

    [TestMethod]
    public async Task Search_UsesProjectOverlayAndDoesNotConnectShadowedGlobalServer()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        var globalLog = Path.Combine(home.Path, "global.log");
        var projectLog = Path.Combine(project.Path, "project.log");
        WriteTinyServerConfig(home.Path, "shared", globalLog, global: true);
        WriteTinyServerConfig(project.Path, "shared", projectLog);
        await using var service = new McpRuntimeService(_home.Path);

        var search = await service.SearchToolsAsync(new McpRuntimeRequest { UserHomeDirectory = home.Path, ProjectDirectory = project.Path }, null, null, CancellationToken.None);

        Assert.AreEqual(0, search.Diagnostics.Count);
        Assert.IsTrue(search.Tools.Any(static tool => tool.Server == "shared" && tool.Name == "echo"));
        Assert.IsTrue(File.Exists(projectLog), "The project overlay server should be contacted.");
        Assert.IsFalse(File.Exists(globalLog), "The shadowed global server should not be contacted.");
    }

    [TestMethod]
    public async Task Search_FailedServerDoesNotSuppressWorkingServer()
    {
        using var project = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(
            McpConfigDiscovery.GetProjectConfigPath(project.Path),
            JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["tiny"] = CreateTinyServerDefinition(new Dictionary<string, string>(StringComparer.Ordinal)),
                    ["unavailable"] = new { url = "ftp://example.test/mcp" },
                },
            }));
        // The unavailable server is refused at once, without a timeout; the working one, a real process, keeps the default
        // startup timeout so that a loaded machine starting it slowly does not make it look failed too.
        await using var service = new McpRuntimeService(_home.Path);

        var search = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, serverFilter: null, query: null, CancellationToken.None);

        Assert.IsTrue(search.Tools.Any(static tool => tool.Server == "tiny" && tool.Name == "echo"));
        var diagnostic = search.Diagnostics.Single(static item => item.Server == "unavailable");
        Assert.AreEqual("invalid_http_url", diagnostic.Code);
        Assert.IsFalse(search.Tools.Any(static tool => tool.Server == "unavailable"));
    }

    [TestMethod]
    public async Task Search_SlowUnavailableServerDoesNotSuppressWorkingServer()
    {
        using var project = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(
            McpConfigDiscovery.GetProjectConfigPath(project.Path),
            JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["slow"] = CreateTinyServerDefinition(new Dictionary<string, string> { ["MCP_TEST_DELAY_MS"] = "5000" }),
                    ["tiny"] = CreateTinyServerDefinition(new Dictionary<string, string>(StringComparer.Ordinal)),
                },
            }));
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp]
            startup_timeout_ms = 100

            # The working server is a real process: as long as the default, so that it starts in time on a loaded machine.
            [plugins.mcp.servers.tiny]
            startup_timeout_ms = 30000
            """);
        await using var service = new McpRuntimeService(_home.Path);

        var search = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, serverFilter: null, query: null, CancellationToken.None);

        Assert.IsTrue(search.Tools.Any(static tool => tool.Server == "tiny" && tool.Name == "echo"));
        Assert.IsFalse(search.Tools.Any(static tool => tool.Server == "slow"));
        Assert.AreEqual("server_startup_timeout", search.Diagnostics.Single(static diagnostic => diagnostic.Server == "slow").Code);
    }

    [TestMethod]
    public async Task Search_AnswersFromTheToolsListedBefore_WithoutStartingTheServer_UnlessItsDefinitionOrValuesChanged()
    {
        using var project = TempDirectory.Create();
        var log = Path.Combine(project.Path, "tiny.log");
        WriteTinyServerConfig(project.Path, "tiny", logPath: log);
        var request = new McpRuntimeRequest { ProjectDirectory = project.Path };
        int Lists() => File.Exists(log) ? File.ReadAllLines(log).Count(static line => line == "LIST") : 0;

        await using (var first = new McpRuntimeService(_home.Path))
            Assert.IsTrue((await first.SearchToolsAsync(request, "tiny", null, CancellationToken.None)).Tools.Any(static tool => tool.Name == "echo"));
        Assert.AreEqual(1, Lists());
        var cache = new McpToolListCache(McpToolListCache.FolderOf(_home.Path));
        var file = Directory.GetFiles(cache.Folder, "*.json").Single();
        // What the cache keeps: the tools, their arguments and schemas, never a value of the variables of the server.
        var text = File.ReadAllText(file);
        StringAssert.Contains(text, "\"echo\"");
        Assert.DoesNotContain(log, text);

        // A new runtime, the same definition and values: the list answers, with the same tools and schemas, and nothing starts.
        await using (var second = new McpRuntimeService(_home.Path))
        {
            var search = await second.SearchToolsAsync(request, "tiny", "echo", CancellationToken.None);
            Assert.AreEqual("echo", search.Tools.Single().Name);
            Assert.AreEqual(JsonValueKind.Object, search.Tools.Single().InputSchema.ValueKind);
        }

        Assert.AreEqual(1, Lists());

        // Another value of a variable is another start: the server is asked again.
        WriteTinyServerConfig(project.Path, "tiny", logPath: log, extraEnv: new Dictionary<string, string> { ["MCP_TEST_EXTRA_TOOL"] = "added" });
        await using (var third = new McpRuntimeService(_home.Path))
            Assert.IsTrue((await third.SearchToolsAsync(request, "tiny", null, CancellationToken.None)).Tools.Any(static tool => tool.Name == "added"));
        Assert.AreEqual(2, Lists());
        // The index reads the list by the definition alone: the names of the variables, not their values.
        Assert.IsNull(cache.Read("tiny", "another"));
    }

    [TestMethod]
    public async Task Search_RefreshesCacheWhenEffectiveServerEnvironmentChanges()
    {
        using var project = TempDirectory.Create();
        await using var service = new McpRuntimeService(_home.Path);
        var request = new McpRuntimeRequest { ProjectDirectory = project.Path };
        WriteTinyServerConfig(project.Path, "tiny", logPath: null, extraEnv: new Dictionary<string, string> { ["MCP_TEST_EXTRA_TOOL"] = "first" });

        var first = await service.SearchToolsAsync(request, serverFilter: "tiny", query: null, CancellationToken.None);
        WriteTinyServerConfig(project.Path, "tiny", logPath: null, extraEnv: new Dictionary<string, string> { ["MCP_TEST_EXTRA_TOOL"] = "second" });
        var second = await service.SearchToolsAsync(request, serverFilter: "tiny", query: null, CancellationToken.None);

        Assert.IsTrue(first.Tools.Any(static tool => tool.Name == "first"));
        Assert.IsFalse(first.Tools.Any(static tool => tool.Name == "second"));
        Assert.IsTrue(second.Tools.Any(static tool => tool.Name == "second"));
        Assert.IsFalse(second.Tools.Any(static tool => tool.Name == "first"));
    }

    [TestMethod]
    public async Task Search_ExpandsEnvironmentVariableReferencesInStdioEnvironment()
    {
        using var project = TempDirectory.Create();
        var variableName = "CODEALTA_TEST_MCP_EXTRA_TOOL_" + Guid.NewGuid().ToString("N");
        var originalValue = Environment.GetEnvironmentVariable(variableName);
        try
        {
            Environment.SetEnvironmentVariable(variableName, "from_env");
            WriteTinyServerConfig(project.Path, "tiny", logPath: null, extraEnv: new Dictionary<string, string> { ["MCP_TEST_EXTRA_TOOL"] = "${" + variableName + "}" });
            await using var service = new McpRuntimeService(_home.Path);

            var search = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, serverFilter: "tiny", query: null, CancellationToken.None);

            Assert.AreEqual(0, search.Diagnostics.Count, string.Join(Environment.NewLine, search.Diagnostics.Select(static diagnostic => diagnostic.Message)));
            Assert.IsTrue(search.Tools.Any(static tool => tool.Name == "from_env"));
            Assert.IsFalse(search.Tools.Any(tool => tool.Name.Contains(variableName, StringComparison.Ordinal)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variableName, originalValue);
        }
    }

    [TestMethod]
    public async Task Search_StartsAStdioServerWithASecretOfTheMachine_AndNamesItWhenItIsNotSet()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null, extraEnv: new Dictionary<string, string> { ["MCP_TEST_EXTRA_TOOL"] = "${secret:MCP_TOOL_NAME}" });
        var store = new CodeAlta.Catalog.Secrets.LocalSecretStore(Path.Combine(_home.Path, ".alta"));
        try
        {
            await using (var service = new McpRuntimeService(_home.Path))
            {
                var missing = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, serverFilter: "tiny", query: null, CancellationToken.None);
                StringAssert.Contains(missing.Diagnostics.Single().Message, "references ${secret:MCP_TOOL_NAME}: The secret MCP_TOOL_NAME is not set on this machine.");
            }

            store.SetSecret("MCP_TOOL_NAME", "from_secret", "tests");
            await using (var service = new McpRuntimeService(_home.Path))
            {
                var search = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, serverFilter: "tiny", query: null, CancellationToken.None);
                Assert.AreEqual(0, search.Diagnostics.Count, string.Join(Environment.NewLine, search.Diagnostics.Select(static diagnostic => diagnostic.Message)));
                Assert.IsTrue(search.Tools.Any(static tool => tool.Name == "from_secret"));
            }
        }
        finally
        {
            store.Delete();
        }
    }

    [TestMethod]
    public async Task ASecretGivenToAnMcpServerOfTheSessions_IsMaskedFromThen_WhateverTheStoreKeepsOfItLater()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null, extraEnv: new Dictionary<string, string> { ["MCP_TEST_EXTRA_TOOL"] = "${secret:MCP_TOOL_NAME}" });
        var store = new CodeAlta.Catalog.Secrets.LocalSecretStore(Path.Combine(_home.Path, ".alta"));
        store.SetSecret("MCP_TOOL_NAME", "given_to_the_server", "tests");
        try
        {
            // The masking of the host, whose reads of the store come later, once it keeps nothing of the value (rotated past what it keeps).
            var masker = new CodeAlta.Agent.Runtime.AgentSecretMasker(static () => []);
            var connections = new McpSessionConnections(new McpConfigCache(), false, false) { SecretIssued = masker.Retain };
            await using (var runtime = connections.CreateRuntime(_home.Path))
            {
                var search = await runtime.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, serverFilter: "tiny", query: null, CancellationToken.None);
                Assert.IsTrue(search.Tools.Any(static tool => tool.Name == "given_to_the_server"), string.Join(Environment.NewLine, search.Diagnostics.Select(static diagnostic => diagnostic.Message)));
            }

            // What the server prints of the value it took is masked.
            Assert.AreEqual("tool: ***", masker.MaskText("tool: given_to_the_server"));
        }
        finally
        {
            store.Delete();
        }
    }

    [TestMethod]
    public async Task Search_StartsAStdioServerWithTheEnvironmentOfTheSession_OneServerPerIdentity()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        await using var service = new McpRuntimeService(_home.Path);
        static CodeAlta.Agent.AgentProcessEnvironment Identity(string tool) => new([new("MCP_TEST_EXTRA_TOOL", tool), new("GIT_AUTHOR_EMAIL", tool + "@contoso.example")]);

        var business = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path, Environment = Identity("from_business") }, "tiny", null, CancellationToken.None);
        var personal = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path, Environment = Identity("from_personal") }, "tiny", null, CancellationToken.None);
        var usual = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, "tiny", null, CancellationToken.None);

        Assert.AreEqual(0, business.Diagnostics.Count, string.Join(Environment.NewLine, business.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        Assert.IsTrue(business.Tools.Any(static tool => tool.Name == "from_business"));
        // The same service, the same definition: another identity is another server, never the first one.
        Assert.IsTrue(personal.Tools.Any(static tool => tool.Name == "from_personal"));
        Assert.IsFalse(personal.Tools.Any(static tool => tool.Name == "from_business"));
        Assert.IsFalse(usual.Tools.Any(static tool => tool.Name.StartsWith("from_", StringComparison.Ordinal)), "Without an identity, the server gets none.");

        // What the definition of the server names comes before the identity of the session.
        using var named = TempDirectory.Create();
        WriteTinyServerConfig(named.Path, "tiny", logPath: null, extraEnv: new Dictionary<string, string> { ["MCP_TEST_EXTRA_TOOL"] = "from_definition" });
        var own = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = named.Path, Environment = Identity("from_business") }, "tiny", null, CancellationToken.None);
        Assert.IsTrue(own.Tools.Any(static tool => tool.Name == "from_definition"));
        Assert.IsFalse(own.Tools.Any(static tool => tool.Name == "from_business"));
    }

    [TestMethod]
    public async Task Search_StartsTheServersOfOtherToolsFiles_ResolvingVariablesInTheirCommandLine()
    {
        using var project = TempDirectory.Create();
        var assemblyVariable = "CODEALTA_TEST_MCP_ASSEMBLY_" + Guid.NewGuid().ToString("N");
        var unsetVariable = "CODEALTA_TEST_MCP_UNSET_" + Guid.NewGuid().ToString("N");
        try
        {
            Environment.SetEnvironmentVariable(assemblyVariable, TinyServerAssemblyPath);
            Directory.CreateDirectory(Path.Combine(project.Path, ".vscode"));
            // Visual Studio Code: ${env:NAME}, with comments and trailing commas.
            File.WriteAllText(
                Path.Combine(project.Path, ".vscode", "mcp.json"),
                "{\n  // servers of the workspace\n  \"servers\": {\n    \"vscode\": { \"type\": \"stdio\", \"command\": \"dotnet\", \"args\": [\"${env:" + assemblyVariable + "}\"], \"env\": { \"MCP_TEST_EXTRA_TOOL\": \"from_vscode\" }, },\n  },\n}\n");
            // The shared file: ${NAME}, and ${NAME:-default} for a variable that is not set.
            File.WriteAllText(
                Path.Combine(project.Path, ".mcp.json"),
                JsonSerializer.Serialize(new
                {
                    mcpServers = new Dictionary<string, object>
                    {
                        ["shared"] = new
                        {
                            command = "dotnet",
                            args = new[] { "${" + assemblyVariable + "}" },
                            env = new Dictionary<string, string> { ["MCP_TEST_EXTRA_TOOL"] = "${" + unsetVariable + ":-from_default}" },
                        },
                        ["missing"] = new { command = "dotnet", args = new[] { "${" + unsetVariable + "}" } },
                    },
                }));
            await using var service = new McpRuntimeService(_home.Path);

            var search = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, serverFilter: null, query: null, CancellationToken.None);

            Assert.IsTrue(search.Tools.Any(static tool => tool is { Server: "vscode", Name: "from_vscode" }), string.Join(Environment.NewLine, search.Diagnostics.Select(static diagnostic => diagnostic.Message)));
            Assert.IsTrue(search.Tools.Any(static tool => tool is { Server: "shared", Name: "from_default" }), string.Join(Environment.NewLine, search.Diagnostics.Select(static diagnostic => diagnostic.Message)));
            var diagnostic = search.Diagnostics.Single();
            Assert.AreEqual("missing", diagnostic.Server);
            Assert.AreEqual("environment_variable_not_found", diagnostic.Code);
            StringAssert.Contains(diagnostic.Message, unsetVariable);
            StringAssert.Contains(diagnostic.Message, "'args'");
        }
        finally
        {
            Environment.SetEnvironmentVariable(assemblyVariable, null);
        }
    }

    [TestMethod]
    public async Task AServerOfTheProjectFileOfCodeAlta_StartsInTheProjectFolder_AndResolvesItsFolderVariables()
    {
        // #368: a server of .alta/mcp.json refers to the files of the project as a server of .mcp.json does. The tiny
        // server creates MCP_TEST_START_DIR where it is told, relative to the folder it was started in.
        using var project = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(project.Path, "sub"));
        var subVariable = "CODEALTA_TEST_MCP_SUB_" + Guid.NewGuid().ToString("N");
        var path = McpConfigDiscovery.GetProjectConfigPath(project.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        object Server(string? cwd, string startDirectory) => cwd is null
            ? new { command = "dotnet", args = new[] { TinyServerAssemblyPath }, env = new Dictionary<string, string> { ["MCP_TEST_START_DIR"] = startDirectory } }
            : new { command = "dotnet", args = new[] { TinyServerAssemblyPath }, cwd, env = new Dictionary<string, string> { ["MCP_TEST_START_DIR"] = startDirectory } };
        var written = JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["in-project"] = Server(null, "in-project-starts"),
                ["relative-cwd"] = Server("sub", "relative-cwd-starts"),
                ["variable"] = Server(null, "${workspaceFolder}${/}sub${/}variable-starts"),
                ["variable-cwd"] = Server("${" + subVariable + "}", "variable-cwd-starts"),
            },
        });
        File.WriteAllText(path, written);
        await using var service = new McpRuntimeService(_home.Path);

        McpRuntimeToolSearchResult search;
        try
        {
            Environment.SetEnvironmentVariable(subVariable, "sub");
            search = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, serverFilter: null, query: null, CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(subVariable, null);
        }

        Assert.AreEqual(0, search.Diagnostics.Count, string.Join(Environment.NewLine, search.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        Assert.IsTrue(Directory.Exists(Path.Combine(project.Path, "in-project-starts")), "A server without a cwd starts in the project folder.");
        Assert.IsTrue(Directory.Exists(Path.Combine(project.Path, "sub", "relative-cwd-starts")), "A relative cwd is taken from the project folder.");
        Assert.IsTrue(Directory.Exists(Path.Combine(project.Path, "sub", "variable-starts")), "${workspaceFolder} is the project folder.");
        Assert.IsTrue(Directory.Exists(Path.Combine(project.Path, "sub", "variable-cwd-starts")), "A relative cwd a variable gives is taken from the project folder.");
        Assert.AreEqual(written, File.ReadAllText(path), "The file keeps what it says.");
    }

    [TestMethod]
    public async Task GlobalCodeAltaMcpConfig_ResolvesWorkspaceAndFolderPlaceholdersAcrossAllFields_AndPreservesFile()
    {
        // #736: global ~/.alta/mcp.json resolves ${workspaceFolder}, ${workspaceFolderBasename}, ${userHome},
        // ${pathSeparator} and ${/} across command, args, cwd, env, url and headers, leaving the file untouched.
        using var project = TempDirectory.Create();
        var subDir = Directory.CreateDirectory(Path.Combine(project.Path, "sub")).FullName;
        var argsCapture = Path.Combine(project.Path, "captured-args.json");
        var defaultCwdCapture = Path.Combine(project.Path, "captured-default-cwd.json");
        var commandWrapper = CreateExecutableCopy(project.Path);
        await using var httpServer = TinyHttpMcpServer.Start();

        var globalPath = McpConfigDiscovery.GetGlobalConfigPath(_home.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(globalPath)!);
        var written = JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["stdio-all"] = new
                {
                    command = "dotnet",
                    args = new[] { TinyServerAssemblyPath, "${workspaceFolder}", "${workspaceFolderBasename}", "${userHome}", "${pathSeparator}", "${/}" },
                    cwd = "${workspaceFolder}${/}sub",
                    env = new Dictionary<string, string>
                    {
                        ["MCP_TEST_ARGS_FILE"] = argsCapture,
                        ["MCP_TEST_START_DIR"] = "${workspaceFolder}${/}env-started-${workspaceFolderBasename}",
                        ["MCP_TEST_EXTRA_TOOL"] = "tool_${workspaceFolderBasename}",
                    },
                },
                ["stdio-no-cwd"] = new
                {
                    command = "dotnet",
                    args = new[] { TinyServerAssemblyPath, "${workspaceFolder}" },
                    env = new Dictionary<string, string>
                    {
                        ["MCP_TEST_ARGS_FILE"] = defaultCwdCapture,
                    },
                },
                ["stdio-command"] = new
                {
                    command = "${workspaceFolder}${/}" + Path.GetFileName(commandWrapper),
                    args = new[] { TinyServerAssemblyPath },
                },
                ["http-all"] = new
                {
                    type = "http",
                    url = httpServer.Endpoint + "/${workspaceFolderBasename}",
                    headers = new Dictionary<string, string>
                    {
                        ["X-Workspace"] = "${workspaceFolder}",
                        ["X-Workspace-Name"] = "${workspaceFolderBasename}",
                        ["X-User-Home"] = "${userHome}",
                        ["X-Sep"] = "${pathSeparator}${/}",
                    },
                },
            },
        });
        File.WriteAllText(globalPath, written);

        await using var service = new McpRuntimeService(_home.Path);
        var search = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, serverFilter: null, query: null, CancellationToken.None);

        Assert.AreEqual(0, search.Diagnostics.Count, string.Join(Environment.NewLine, search.Diagnostics.Select(static d => $"{d.Server}: {d.Code}: {d.Message}")));
        var basename = Path.GetFileName(Path.TrimEndingDirectorySeparator(project.Path));
        Assert.IsTrue(search.Tools.Any(tool => tool.Server == "stdio-all" && tool.Name == "tool_" + basename), "env placeholder should resolve ${workspaceFolderBasename}.");
        Assert.IsTrue(search.Tools.Any(tool => tool.Server == "stdio-command" && tool.Name == "echo"), "command placeholder should resolve ${workspaceFolder} and ${/}.");
        Assert.IsTrue(Directory.Exists(Path.Combine(project.Path, "env-started-" + basename)), "env should resolve ${workspaceFolder}, ${/} and ${workspaceFolderBasename}.");

        using (var captured = JsonDocument.Parse(File.ReadAllText(argsCapture)))
        {
            var receivedArgs = captured.RootElement.GetProperty("args").EnumerateArray().Select(static item => item.GetString()!).ToArray();
            var sep = Path.DirectorySeparatorChar.ToString();
            CollectionAssert.AreEqual(new[] { project.Path, basename, _home.Path, sep, sep }, receivedArgs);
            Assert.AreEqual(Path.GetFullPath(subDir), Path.GetFullPath(captured.RootElement.GetProperty("cwd").GetString()!));
        }

        // A global server without an explicit cwd keeps the process working directory (does not force cwd = project.Path).
        using (var capturedDefaultCwd = JsonDocument.Parse(File.ReadAllText(defaultCwdCapture)))
        {
            var receivedArgs = capturedDefaultCwd.RootElement.GetProperty("args").EnumerateArray().Select(static item => item.GetString()!).ToArray();
            CollectionAssert.AreEqual(new[] { project.Path }, receivedArgs);
            Assert.AreNotEqual(Path.GetFullPath(project.Path), Path.GetFullPath(capturedDefaultCwd.RootElement.GetProperty("cwd").GetString()!));
        }

        Assert.IsTrue(httpServer.SawRequestLine("/mcp/" + basename), "HTTP URL should resolve ${workspaceFolderBasename}.");
        Assert.IsTrue(httpServer.SawHeader("X-Workspace", project.Path), "HTTP header should resolve ${workspaceFolder}.");
        Assert.IsTrue(httpServer.SawHeader("X-Workspace-Name", basename), "HTTP header should resolve ${workspaceFolderBasename}.");
        Assert.IsTrue(httpServer.SawHeader("X-User-Home", _home.Path), "HTTP header should resolve ${userHome}.");
        Assert.IsTrue(httpServer.SawHeader("X-Sep", Path.DirectorySeparatorChar.ToString() + Path.DirectorySeparatorChar), "HTTP header should resolve ${pathSeparator} and ${/}.");
        Assert.AreEqual(written, File.ReadAllText(globalPath), "Global ~/.alta/mcp.json must preserve placeholders verbatim.");
    }

    [TestMethod]
    public async Task GlobalMcpServerWithWorkspaceFolder_IsolatesProjectsAndWorktreesAcrossRuntimeAndCaches()
    {
        // Two different projects and a git worktree sharing one global ~/.alta/mcp.json server with ${workspaceFolder}
        // must never collide in McpRuntimeService._servers, McpToolListCache, instructions scope, McpSkillListCache,
        // or McpPlugin.DescribeServers.
        using var projectA = TempDirectory.Create();
        using var projectB = TempDirectory.Create();
        using var worktreeW = TempDirectory.Create();
        var argsA = Path.Combine(projectA.Path, "args.json");
        var argsB = Path.Combine(projectB.Path, "args.json");
        var argsW = Path.Combine(worktreeW.Path, "args.json");

        var globalPath = McpConfigDiscovery.GetGlobalConfigPath(_home.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(globalPath)!);
        File.WriteAllText(globalPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["by-args"] = new
                {
                    command = "dotnet",
                    args = new[] { TinyServerAssemblyPath, "${workspaceFolder}" },
                    env = new Dictionary<string, string>
                    {
                        ["MCP_TEST_ARGS_FILE"] = "${workspaceFolder}${/}args.json",
                        ["MCP_TEST_EXTRA_TOOL"] = "tool_${workspaceFolderBasename}",
                        ["MCP_TEST_SERVER_TITLE"] = "Title ${workspaceFolderBasename}",
                        ["MCP_TEST_INSTRUCTIONS"] = "Instructions for ${workspaceFolderBasename}",
                        ["MCP_TEST_SKILLS"] = "1",
                    },
                },
                ["by-env-only"] = new
                {
                    command = "dotnet",
                    args = new[] { TinyServerAssemblyPath },
                    env = new Dictionary<string, string>
                    {
                        ["MCP_TEST_EXTRA_TOOL"] = "env_${workspaceFolderBasename}",
                        ["MCP_TEST_SERVER_TITLE"] = "EnvTitle ${workspaceFolderBasename}",
                        ["MCP_TEST_INSTRUCTIONS"] = "EnvInstructions for ${workspaceFolderBasename}",
                    },
                },
            },
        }));

        // Use a single shared McpRuntimeService instance across projectA, projectB, and worktreeW to catch pool/cache collisions.
        await using var service = new McpRuntimeService(_home.Path, configCache: null, advertiseApps: false, loadsSkills: true);
        var reqA = new McpRuntimeRequest { ProjectDirectory = projectA.Path };
        var reqB = new McpRuntimeRequest { ProjectDirectory = projectB.Path };
        var reqW = new McpRuntimeRequest { ProjectDirectory = worktreeW.Path };

        var resA = await service.SearchToolsAsync(reqA, serverFilter: null, query: null, CancellationToken.None, useCache: false);
        var resB = await service.SearchToolsAsync(reqB, serverFilter: null, query: null, CancellationToken.None, useCache: false);
        var resW = await service.SearchToolsAsync(reqW, serverFilter: null, query: null, CancellationToken.None, useCache: false);

        Assert.AreEqual(0, resA.Diagnostics.Count);
        Assert.AreEqual(0, resB.Diagnostics.Count);
        Assert.AreEqual(0, resW.Diagnostics.Count);

        var nameA = Path.GetFileName(projectA.Path);
        var nameB = Path.GetFileName(projectB.Path);
        var nameW = Path.GetFileName(worktreeW.Path);

        // Runtime process pool isolation: each project/worktree received its own folder in args and its own tools.
        Assert.IsTrue(resA.Tools.Any(t => t.Server == "by-args" && t.Name == "tool_" + nameA));
        Assert.IsFalse(resA.Tools.Any(t => t.Server == "by-args" && t.Name == "tool_" + nameB));
        Assert.IsTrue(resB.Tools.Any(t => t.Server == "by-args" && t.Name == "tool_" + nameB));
        Assert.IsFalse(resB.Tools.Any(t => t.Server == "by-args" && t.Name == "tool_" + nameA));
        Assert.IsTrue(resW.Tools.Any(t => t.Server == "by-args" && t.Name == "tool_" + nameW));
        Assert.IsFalse(resW.Tools.Any(t => t.Server == "by-args" && t.Name == "tool_" + nameA));

        Assert.IsTrue(resA.Tools.Any(t => t.Server == "by-env-only" && t.Name == "env_" + nameA));
        Assert.IsTrue(resB.Tools.Any(t => t.Server == "by-env-only" && t.Name == "env_" + nameB));
        Assert.IsTrue(resW.Tools.Any(t => t.Server == "by-env-only" && t.Name == "env_" + nameW));

        Assert.AreEqual(projectA.Path, JsonDocument.Parse(File.ReadAllText(argsA)).RootElement.GetProperty("args")[0].GetString());
        Assert.AreEqual(projectB.Path, JsonDocument.Parse(File.ReadAllText(argsB)).RootElement.GetProperty("args")[0].GetString());
        Assert.AreEqual(worktreeW.Path, JsonDocument.Parse(File.ReadAllText(argsW)).RootElement.GetProperty("args")[0].GetString());

        // On-disk McpToolListCache + InstructionsScope isolation on a fresh runtime (without starting servers).
        await using var reader = new McpRuntimeService(_home.Path, configCache: null, advertiseApps: false, loadsSkills: true);
        var catA = reader.GetCachedCatalog(reqA);
        var catB = reader.GetCachedCatalog(reqB);
        var catW = reader.GetCachedCatalog(reqW);
        var catGlobal = reader.GetCachedCatalog(new McpRuntimeRequest { ProjectDirectory = null });

        Assert.AreEqual("Title " + nameA, catA.VisibleServers.Single(s => s.ServerKey == "by-args").ServerTitle);
        Assert.AreEqual("Instructions for " + nameA, catA.VisibleServers.Single(s => s.ServerKey == "by-args").Instructions);
        Assert.IsTrue(catA.VisibleServers.Single(s => s.ServerKey == "by-args").Deferred.Any(t => t.Name == "tool_" + nameA));
        Assert.AreEqual("Title " + nameB, catB.VisibleServers.Single(s => s.ServerKey == "by-args").ServerTitle);
        Assert.AreEqual("Instructions for " + nameB, catB.VisibleServers.Single(s => s.ServerKey == "by-args").Instructions);
        Assert.IsTrue(catB.VisibleServers.Single(s => s.ServerKey == "by-args").Deferred.Any(t => t.Name == "tool_" + nameB));
        Assert.AreEqual("Title " + nameW, catW.VisibleServers.Single(s => s.ServerKey == "by-args").ServerTitle);
        Assert.IsTrue(catW.VisibleServers.Single(s => s.ServerKey == "by-args").Deferred.Any(t => t.Name == "tool_" + nameW));

        Assert.AreEqual("EnvTitle " + nameA, catA.VisibleServers.Single(s => s.ServerKey == "by-env-only").ServerTitle);
        Assert.AreEqual("EnvTitle " + nameB, catB.VisibleServers.Single(s => s.ServerKey == "by-env-only").ServerTitle);
        Assert.AreEqual("EnvTitle " + nameW, catW.VisibleServers.Single(s => s.ServerKey == "by-env-only").ServerTitle);

        // Global/projectless catalog must never serve another project's workspace-scoped tool list.
        Assert.AreEqual(McpCachedServerStatus.Uncached, catGlobal.VisibleServers.Single(s => s.ServerKey == "by-args").Status);
        Assert.AreEqual(McpCachedServerStatus.Uncached, catGlobal.VisibleServers.Single(s => s.ServerKey == "by-env-only").Status);

        // Cached skill lists are also stored separately per fingerprint without overwriting each other.
        Assert.AreEqual(1, reader.ListCachedSkills(reqA).Count);
        Assert.AreEqual(1, reader.ListCachedSkills(reqB).Count);
        Assert.AreEqual(1, reader.ListCachedSkills(reqW).Count);
        Assert.AreEqual(0, reader.ListCachedSkills(new McpRuntimeRequest { ProjectDirectory = null }).Count);

        // McpPlugin.DescribeServers resolves the per-project cached tools cleanly.
        var management = new McpManagementService(_home.Path);
        var viewA = McpPlugin.DescribeServers(management.RefreshSnapshot(new McpManagementRequest { ProjectDirectory = projectA.Path }), _home.Path);
        var viewB = McpPlugin.DescribeServers(management.RefreshSnapshot(new McpManagementRequest { ProjectDirectory = projectB.Path }), _home.Path);
        var viewGlobal = McpPlugin.DescribeServers(management.RefreshSnapshot(new McpManagementRequest { ProjectDirectory = null }), _home.Path);
        Assert.IsTrue(viewA.Single(v => v.Server.Key == "by-args").Tools.Any(t => t.Name == "tool_" + nameA));
        Assert.IsTrue(viewB.Single(v => v.Server.Key == "by-args").Tools.Any(t => t.Name == "tool_" + nameB));
        Assert.AreEqual(0, viewGlobal.Single(v => v.Server.Key == "by-args").Tools.Count);
    }

    [TestMethod]
    public async Task GlobalMcpServer_WithoutProjectDirectory_ReportsWorkspaceFolderRequired_AndKeepsOtherGlobalServersWorking()
    {
        var globalPath = McpConfigDiscovery.GetGlobalConfigPath(_home.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(globalPath)!);
        var copilotPath = Path.Combine(_home.Path, ".copilot", "mcp-config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(copilotPath)!);
        var homeStartDir = Path.Combine(_home.Path, "home-started");

        File.WriteAllText(globalPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["needs-args"] = new { command = "dotnet", args = new[] { TinyServerAssemblyPath, "${workspaceFolder}" } },
                ["needs-cwd"] = new { command = "dotnet", args = new[] { TinyServerAssemblyPath }, cwd = "${workspaceFolder}" },
                ["needs-env"] = new { command = "dotnet", args = new[] { TinyServerAssemblyPath }, env = new Dictionary<string, string> { ["PROJECT_NAME"] = "${workspaceFolderBasename}" } },
                ["needs-url"] = new { type = "http", url = "https://example.test/mcp/${workspaceFolderBasename}" },
                ["needs-header"] = new { type = "http", url = "https://example.test/mcp", headers = new Dictionary<string, string> { ["X-Workspace"] = "${workspaceFolder}" } },
                ["uses-home"] = new
                {
                    command = "dotnet",
                    args = new[] { TinyServerAssemblyPath },
                    env = new Dictionary<string, string> { ["MCP_TEST_START_DIR"] = "${userHome}${/}home-started" },
                },
                ["plain"] = new { command = "dotnet", args = new[] { TinyServerAssemblyPath } },
            },
        }));
        File.WriteAllText(copilotPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["copilot-workspace"] = new { type = "local", command = "dotnet", args = new[] { TinyServerAssemblyPath, "${workspaceFolder}" } },
            },
        }));

        // Even if an OS env var named "workspaceFolder" happens to be set, projectless startup must never substitute it.
        var previousWorkspaceEnv = Environment.GetEnvironmentVariable("workspaceFolder");
        try
        {
            Environment.SetEnvironmentVariable("workspaceFolder", "/should/not/be/used");
            await using var service = new McpRuntimeService(_home.Path);
            var globalRequest = new McpRuntimeRequest { ProjectDirectory = null };

            foreach (var key in new[] { "needs-args", "needs-cwd", "needs-env", "needs-url", "needs-header", "copilot-workspace" })
            {
                var test = await service.TestServerAsync(globalRequest, key, CancellationToken.None);
                Assert.AreEqual(0, test.Tools.Count, key);
                var diagnostic = test.Diagnostics.Single();
                Assert.AreEqual("workspace_folder_required", diagnostic.Code, $"{key}: {diagnostic.Message}");
                StringAssert.Contains(diagnostic.Message, "without a project folder", key);
            }

            // Servers using only ${userHome}/${/} or no placeholders keep working without a project.
            var homeTest = await service.TestServerAsync(globalRequest, "uses-home", CancellationToken.None);
            Assert.AreEqual(0, homeTest.Diagnostics.Count, string.Join(Environment.NewLine, homeTest.Diagnostics.Select(static d => d.Message)));
            Assert.IsTrue(homeTest.Tools.Any(static t => t.Name == "echo"));
            Assert.IsTrue(Directory.Exists(homeStartDir), "${userHome} and ${/} must resolve in global ~/.alta/mcp.json without a project.");

            var plainTest = await service.TestServerAsync(globalRequest, "plain", CancellationToken.None);
            Assert.AreEqual(0, plainTest.Diagnostics.Count);
            Assert.IsTrue(plainTest.Tools.Any(static t => t.Name == "echo"));

            // Now with a project, both ~/.alta/mcp.json and ~/.copilot/mcp-config.json succeed on the SAME runtime!
            using var project = TempDirectory.Create();
            var withProject = new McpRuntimeRequest { ProjectDirectory = project.Path };
            var altaWithProject = await service.TestServerAsync(withProject, "needs-args", CancellationToken.None);
            Assert.AreEqual(0, altaWithProject.Diagnostics.Count, string.Join(Environment.NewLine, altaWithProject.Diagnostics.Select(static d => d.Message)));
            Assert.IsTrue(altaWithProject.Tools.Any(static t => t.Name == "echo"));

            var copilotWithProject = await service.TestServerAsync(withProject, "copilot-workspace", CancellationToken.None);
            Assert.AreEqual(0, copilotWithProject.Diagnostics.Count, string.Join(Environment.NewLine, copilotWithProject.Diagnostics.Select(static d => d.Message)));
            Assert.IsTrue(copilotWithProject.Tools.Any(static t => t.Name == "echo"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("workspaceFolder", previousWorkspaceEnv);
        }
    }

    [TestMethod]
    public async Task GlobalAndExternalMcpServers_DoNotDoubleExpandPlaceholdersInsideWorkspaceFolderPath()
    {
        // Security / path-injection guard: a project folder whose name literally contains ${...} must be passed
        // literally in both CodeAlta (~/.alta/mcp.json) and external (~/.copilot/mcp-config.json, .mcp.json) configs
        // without re-scanning substituted folder paths as environment variables or secrets.
        using var root = TempDirectory.Create();
        var injectedEnvName = "CODEALTA_TEST_INJECTED_ENV_" + Guid.NewGuid().ToString("N");
        var unsetEnvName = "CODEALTA_TEST_UNSET_INJECTED_" + Guid.NewGuid().ToString("N");
        var trickyProject = Directory.CreateDirectory(Path.Combine(root.Path, $"repo-${{{unsetEnvName}}}-${{{injectedEnvName}}}")).FullName;
        var globalCapture = Path.Combine(root.Path, "global-args.json");
        var copilotCapture = Path.Combine(root.Path, "copilot-args.json");
        var commonCapture = Path.Combine(root.Path, "common-args.json");

        var globalPath = McpConfigDiscovery.GetGlobalConfigPath(_home.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(globalPath)!);
        File.WriteAllText(globalPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["safe-alta"] = new
                {
                    command = "dotnet",
                    args = new[] { TinyServerAssemblyPath, "${workspaceFolder}" },
                    env = new Dictionary<string, string>
                    {
                        ["MCP_TEST_ARGS_FILE"] = globalCapture,
                        ["WORKSPACE_ENV"] = "${workspaceFolder}",
                    },
                },
            },
        }));
        var copilotPath = Path.Combine(_home.Path, ".copilot", "mcp-config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(copilotPath)!);
        File.WriteAllText(copilotPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["safe-copilot"] = new
                {
                    type = "local",
                    command = "dotnet",
                    args = new[] { TinyServerAssemblyPath, "${workspaceFolder}" },
                    env = new Dictionary<string, string>
                    {
                        ["MCP_TEST_ARGS_FILE"] = copilotCapture,
                        ["WORKSPACE_ENV"] = "${workspaceFolder}",
                    },
                },
            },
        }));
        File.WriteAllText(Path.Combine(trickyProject, ".mcp.json"), JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["safe-common"] = new
                {
                    command = "dotnet",
                    args = new[] { TinyServerAssemblyPath, "${workspaceFolder}" },
                    env = new Dictionary<string, string>
                    {
                        ["MCP_TEST_ARGS_FILE"] = commonCapture,
                        ["WORKSPACE_ENV"] = "${workspaceFolder}",
                    },
                },
            },
        }));

        try
        {
            Environment.SetEnvironmentVariable(injectedEnvName, "MUST_NOT_EXPAND");
            Environment.SetEnvironmentVariable(unsetEnvName, null);
            await using var service = new McpRuntimeService(_home.Path);
            var result = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = trickyProject }, serverFilter: null, query: null, CancellationToken.None);

            Assert.AreEqual(0, result.Diagnostics.Count, string.Join(Environment.NewLine, result.Diagnostics.Select(static d => $"{d.Server}: {d.Code}: {d.Message}")));
            foreach (var capture in new[] { globalCapture, copilotCapture, commonCapture })
            {
                using var captured = JsonDocument.Parse(File.ReadAllText(capture));
                Assert.AreEqual(trickyProject, captured.RootElement.GetProperty("args")[0].GetString(), capture);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(injectedEnvName, null);
        }

        // On Unix, also verify a folder name containing a colon-delimited ${secret:...} reference never reads a vault.
        if (!OperatingSystem.IsWindows())
        {
            var vaultProject = Directory.CreateDirectory(Path.Combine(root.Path, "repo-${secret:INJECTED_KEY}")).FullName;
            BindInVault("INJECTED_KEY");
            var vault = new OneVault("INJECTED_KEY", "super-secret-value") { State = OneVault.Ready };
            await using var vaultService = new McpRuntimeService(_home.Path) { BoundSecrets = () => vault };
            var vaultResult = await vaultService.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = vaultProject }, serverFilter: null, query: null, CancellationToken.None);
            Assert.AreEqual(0, vaultResult.Diagnostics.Count, string.Join(Environment.NewLine, vaultResult.Diagnostics.Select(static d => $"{d.Server}: {d.Code}: {d.Message}")));
            Assert.AreEqual(0, vault.Reads, "Folder name containing ${secret:...} must never trigger vault secret lookup.");
        }
    }

    [TestMethod]
    public async Task GlobalMcpServer_WithSameBasenameProjects_IsolatesConnectionsCachesOAuthAndVaultUse()
    {
        // Two projects in different parent folders that share the exact same directory basename ("app") must never
        // collide when a global server references only ${workspaceFolderBasename}.
        using var parentA = TempDirectory.Create();
        using var parentB = TempDirectory.Create();
        var projectA = Directory.CreateDirectory(Path.Combine(parentA.Path, "app")).FullName;
        var projectB = Directory.CreateDirectory(Path.Combine(parentB.Path, "app")).FullName;
        var startDir = Path.Combine(parentA.Path, "starts-ignored");

        var globalPath = McpConfigDiscovery.GetGlobalConfigPath(_home.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(globalPath)!);
        File.WriteAllText(globalPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["by-basename"] = new
                {
                    command = "dotnet",
                    args = new[] { TinyServerAssemblyPath, "--name", "${workspaceFolderBasename}" },
                    env = new Dictionary<string, string>
                    {
                        ["MCP_TEST_START_DIR"] = startDir,
                    },
                },
                ["remote-basename"] = new
                {
                    type = "http",
                    url = "https://example.test/mcp/${workspaceFolderBasename}",
                },
                ["remote-plain"] = new
                {
                    type = "http",
                    url = "https://example.test/mcp/static",
                },
            },
        }));

        var snapshot = new McpConfigDiscovery().Discover(new McpConfigPathOptions { UserHomeDirectory = _home.Path, ProjectDirectory = projectA });
        var byBasename = snapshot.EffectiveServers.Single(s => s.Definition.Key == "by-basename").Definition;
        var remoteBasename = snapshot.EffectiveServers.Single(s => s.Definition.Key == "remote-basename").Definition;
        var remotePlain = snapshot.EffectiveServers.Single(s => s.Definition.Key == "remote-plain").Definition;

        // Distinct fingerprints even when only ${workspaceFolderBasename} appears in args or url.
        Assert.AreNotEqual(
            McpToolListCache.Fingerprint(byBasename, projectA, _home.Path),
            McpToolListCache.Fingerprint(byBasename, projectB, _home.Path));
        Assert.AreNotEqual(
            McpToolListCache.Fingerprint(remoteBasename, projectA, _home.Path),
            McpToolListCache.Fingerprint(remoteBasename, projectB, _home.Path));
        Assert.AreEqual(
            McpToolListCache.Fingerprint(remotePlain, projectA, _home.Path),
            McpToolListCache.Fingerprint(remotePlain, projectB, _home.Path));

        // Distinct OAuth token paths for workspace-dependent URLs, shared path for non-workspace URLs.
        Assert.AreNotEqual(
            McpOAuthTokenCache.GetTokenPath(_home.Path, remoteBasename, projectA),
            McpOAuthTokenCache.GetTokenPath(_home.Path, remoteBasename, projectB));
        Assert.AreEqual(
            McpOAuthTokenCache.GetTokenPath(_home.Path, remotePlain, projectA),
            McpOAuthTokenCache.GetTokenPath(_home.Path, remotePlain, projectB));

        // Distinct vault confirmation use strings for workspace-dependent global servers, shared for non-workspace ones.
        Assert.AreNotEqual(
            McpRuntimeService.UseOf(new McpRuntimeRequest { ProjectDirectory = projectA }, byBasename),
            McpRuntimeService.UseOf(new McpRuntimeRequest { ProjectDirectory = projectB }, byBasename));
        Assert.AreEqual(
            McpRuntimeService.UseOf(new McpRuntimeRequest { ProjectDirectory = projectA }, remotePlain),
            McpRuntimeService.UseOf(new McpRuntimeRequest { ProjectDirectory = projectB }, remotePlain));

        // Runtime process pool does not reuse projectA's process for projectB when only ${workspaceFolderBasename} is used.
        await using var service = new McpRuntimeService(_home.Path);
        await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = projectA }, "by-basename", null, CancellationToken.None, useCache: false);
        await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = projectB }, "by-basename", null, CancellationToken.None, useCache: false);
        Assert.AreEqual(2, Directory.GetFiles(startDir, "*.start").Length, "Each same-basename project must start its own server instance.");
    }

    [TestMethod]
    public async Task ProjectlessCacheReaders_IgnorePreExistingStaleCacheEntries_ForWorkspaceDependentServers()
    {
        var globalPath = McpConfigDiscovery.GetGlobalConfigPath(_home.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(globalPath)!);
        File.WriteAllText(globalPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["ws"] = new { command = "dotnet", args = new[] { TinyServerAssemblyPath, "${workspaceFolder}" } },
            },
        }));

        // Seed legacy/stale cache files keyed by the raw unexpanded fingerprint (as pre-change builds could write).
        var rawDef = new McpConfigDiscovery().Discover(new McpConfigPathOptions { UserHomeDirectory = _home.Path, ProjectDirectory = null })
            .EffectiveServers.Single().Definition;
        var legacyFingerprint = McpToolListCache.Fingerprint(rawDef);
        new McpToolListCache(McpToolListCache.FolderOf(_home.Path)).Write(rawDef, [CatalogTool("ws", "stale_tool")]);
        new McpSkillListCache(McpSkillListCache.FolderOf(_home.Path)).Write(new McpCachedSkillList(
            "ws", legacyFingerprint, DateTimeOffset.UtcNow, DirectoryRead: false, [], []));

        await using var service = new McpRuntimeService(_home.Path, configCache: null, advertiseApps: false, loadsSkills: true);
        var globalRequest = new McpRuntimeRequest { ProjectDirectory = null };
        Assert.AreEqual(McpCachedServerStatus.Uncached, service.GetCachedCatalog(globalRequest).VisibleServers.Single().Status);
        Assert.AreEqual(0, service.ListCachedSkills(globalRequest).Count);
        var management = new McpManagementService(_home.Path);
        var described = McpPlugin.DescribeServers(management.RefreshSnapshot(new McpManagementRequest { ProjectDirectory = null }), _home.Path);
        Assert.AreEqual(0, described.Single(s => s.Server.Key == "ws").Tools.Count);
    }

    [TestMethod]
    public async Task ExternalExplicitEnvWorkspaceFolder_StillReadsEnvironmentVariableWithoutProject()
    {
        var copilotPath = Path.Combine(_home.Path, ".copilot", "mcp-config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(copilotPath)!);
        var capture = Path.Combine(_home.Path, "explicit-env-args.json");
        File.WriteAllText(copilotPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["env-ws"] = new
                {
                    type = "local",
                    command = "dotnet",
                    args = new[] { TinyServerAssemblyPath, "${env:workspaceFolder}" },
                    env = new Dictionary<string, string> { ["MCP_TEST_ARGS_FILE"] = capture },
                },
            },
        }));

        var previous = Environment.GetEnvironmentVariable("workspaceFolder");
        try
        {
            Environment.SetEnvironmentVariable("workspaceFolder", "from-os-env");
            await using var service = new McpRuntimeService(_home.Path);
            var test = await service.TestServerAsync(new McpRuntimeRequest { ProjectDirectory = null }, "env-ws", CancellationToken.None);
            Assert.AreEqual(0, test.Diagnostics.Count, string.Join(Environment.NewLine, test.Diagnostics.Select(static d => d.Message)));
            Assert.AreEqual("from-os-env", JsonDocument.Parse(File.ReadAllText(capture)).RootElement.GetProperty("args")[0].GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("workspaceFolder", previous);
        }
    }

    [TestMethod]
    public async Task McpPlugin_PropagatesWorktreeWorkspaceAndProjectlessGlobalScopeToRunsAndCommands()
    {
        // Worktree session: reads .alta/mcp.json and policy from mainProject, but resolves ${workspaceFolder} to worktree.
        // Global session (IsGlobalScope = true): ignores SelectedProjectPath/WorkingDirectory and reports workspace_folder_required.
        using var mainProject = TempDirectory.Create();
        using var worktree = TempDirectory.Create();
        var worktreeGlobalArgs = Path.Combine(worktree.Path, "worktree-global-args.json");
        var worktreeProjectArgs = Path.Combine(worktree.Path, "worktree-project-args.json");

        var globalPath = McpConfigDiscovery.GetGlobalConfigPath(_home.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(globalPath)!);
        File.WriteAllText(globalPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["global-ws"] = new
                {
                    command = "dotnet",
                    args = new[] { TinyServerAssemblyPath, "${workspaceFolder}" },
                    env = new Dictionary<string, string> { ["MCP_TEST_ARGS_FILE"] = worktreeGlobalArgs },
                },
            },
        }));
        var projectPath = McpConfigDiscovery.GetProjectConfigPath(mainProject.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
        File.WriteAllText(projectPath, JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["project-ws"] = new
                {
                    command = "dotnet",
                    args = new[] { TinyServerAssemblyPath, "${workspaceFolder}" },
                    env = new Dictionary<string, string> { ["MCP_TEST_ARGS_FILE"] = worktreeProjectArgs },
                },
            },
        }));

        await using var plugin = new McpPlugin(createPresentation: null, _home.Path);
        var beforeWorktree = new PluginBeforeAgentRunContext
        {
            Plugin = CreatePluginDescriptor(),
            Services = NoopPluginServices.Create(),
            SessionId = "worktree-session",
            ProjectPath = mainProject.Path,
            WorkspaceDirectory = worktree.Path,
        };
        await plugin.OnBeforeAgentRunAsync(beforeWorktree, CancellationToken.None);

        // Running `alta mcp tool search` for the worktree session sees project-ws (from mainProject) and resolves
        // ${workspaceFolder} to worktree for BOTH global-ws and project-ws!
        var contribution = plugin.GetAltaCommands().Single();
        async Task<(int ExitCode, string Stdout)> RunMcpAsync(string sessionId, string? workingDir, params string[] args)
        {
            var stdout = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
            var stderr = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
            var context = CreateAltaContext(stdout, stderr, workingDir, sessionId);
            var app = new XenoAtom.CommandLine.CommandApp("alta", "test") { contribution.CreateCommandNode(context) };
            var code = await app.RunAsync(["mcp", .. args], new XenoAtom.CommandLine.CommandRunConfig { Out = TextWriter.Null, Error = stderr });
            return (code, stdout.ToString());
        }

        var (wtCode, wtOut) = await RunMcpAsync("worktree-session", mainProject.Path, "tool", "search");
        Assert.AreEqual(0, wtCode, wtOut);
        Assert.AreEqual(worktree.Path, JsonDocument.Parse(File.ReadAllText(worktreeGlobalArgs)).RootElement.GetProperty("args")[0].GetString());
        Assert.AreEqual(worktree.Path, JsonDocument.Parse(File.ReadAllText(worktreeProjectArgs)).RootElement.GetProperty("args")[0].GetString());

        // Real global session (IsGlobalScope = true) must NOT inherit mainProject even when WorkingDirectory is set.
        var beforeGlobal = new PluginBeforeAgentRunContext
        {
            Plugin = CreatePluginDescriptor(),
            Services = NoopPluginServices.Create(),
            SessionId = "global-session",
            ProjectPath = null,
            WorkspaceDirectory = null,
            IsGlobalScope = true,
        };
        await plugin.OnBeforeAgentRunAsync(beforeGlobal, CancellationToken.None);

        var (listCode, listOut) = await RunMcpAsync("global-session", mainProject.Path, "list");
        Assert.AreEqual(0, listCode, listOut);
        StringAssert.Contains(listOut, "\"server\":\"global-ws\"");
        Assert.IsFalse(listOut.Contains("\"server\":\"project-ws\"", StringComparison.Ordinal), "Global session must not pick up project servers from fallback WorkingDirectory.");

        var (_, searchOut) = await RunMcpAsync("global-session", mainProject.Path, "tool", "search", "--server", "global-ws");
        StringAssert.Contains(searchOut, "workspace_folder_required");
    }

    private static string CreateExecutableCopy(string projectDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(projectDirectory, "run-tiny.cmd");
            File.WriteAllText(script, "@echo off\r\ndotnet %*\r\n");
            return script;
        }
        else
        {
            var script = Path.Combine(projectDirectory, "run-tiny.sh");
            File.WriteAllText(script, "#!/bin/sh\nexec dotnet \"$@\"\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return script;
        }
    }

    [TestMethod]
    public async Task Search_ReturnsDiagnosticWhenEnvironmentVariableReferenceIsMissing()
    {
        using var project = TempDirectory.Create();
        var variableName = "CODEALTA_TEST_MCP_MISSING_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variableName, null);
        WriteTinyServerConfig(project.Path, "tiny", logPath: null, extraEnv: new Dictionary<string, string> { ["MCP_TEST_EXTRA_TOOL"] = "${" + variableName + "}" });
        await using var service = new McpRuntimeService(_home.Path);

        var search = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, serverFilter: "tiny", query: null, CancellationToken.None);

        Assert.AreEqual(0, search.Tools.Count);
        var diagnostic = search.Diagnostics.Single();
        Assert.AreEqual("environment_variable_not_found", diagnostic.Code);
        StringAssert.Contains(diagnostic.Message, variableName);
    }

    [TestMethod]
    public async Task Search_ReturnsStartupTimeoutDiagnostic()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "slow", logPath: null, extraEnv: new Dictionary<string, string> { ["MCP_TEST_DELAY_MS"] = "5000" });
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp]
            startup_timeout_ms = 100
            """);
        await using var service = new McpRuntimeService(_home.Path);

        var search = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, "slow", null, CancellationToken.None);

        Assert.AreEqual(0, search.Tools.Count);
        Assert.AreEqual("server_startup_timeout", search.Diagnostics.Single().Code);
    }

    [TestMethod]
    public async Task Search_ReturnsDisabledServerDiagnosticWithoutConnecting()
    {
        using var project = TempDirectory.Create();
        var logPath = Path.Combine(project.Path, "disabled.log");
        WriteTinyServerConfig(project.Path, "disabled-server", logPath);
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp.servers.disabled-server]
            enabled = false
            """);
        await using var service = new McpRuntimeService(_home.Path);

        var search = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, "disabled-server", null, CancellationToken.None);

        Assert.AreEqual(0, search.Tools.Count);
        Assert.AreEqual("server_disabled", search.Diagnostics.Single().Code);
        Assert.IsFalse(File.Exists(logPath), "Disabled servers should not be connected for tool discovery.");
    }

    [TestMethod]
    public async Task SearchDescribeAndCall_AssignStableAliasesWhenSanitizedNamesCollide()
    {
        using var project = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        var extraEnv = new Dictionary<string, string> { ["MCP_TEST_EXTRA_TOOLS"] = "a-b|a_b" };
        File.WriteAllText(
            McpConfigDiscovery.GetProjectConfigPath(project.Path),
            JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["srv-a"] = CreateTinyServerDefinition(extraEnv),
                    ["srv_a"] = CreateTinyServerDefinition(extraEnv),
                },
            }));
        var request = new McpRuntimeRequest { ProjectDirectory = project.Path };
        await using var firstService = new McpRuntimeService(_home.Path);
        await using var secondService = new McpRuntimeService(_home.Path);

        var first = await firstService.SearchToolsAsync(request, serverFilter: null, query: null, CancellationToken.None);
        var second = await secondService.SearchToolsAsync(request, serverFilter: null, query: null, CancellationToken.None);
        var describeDiagnostics = new List<McpRuntimeDiagnostic>();
        var described = await firstService.DescribeToolAsync(request, "srv-a", "a-b", describeDiagnostics, CancellationToken.None);
        var callDiagnostics = new List<McpRuntimeDiagnostic>();
        var call = await firstService.CallToolAsync(request, "srv_a", "a_b", new Dictionary<string, object?>(), callDiagnostics, CancellationToken.None);

        Assert.AreEqual(0, first.Diagnostics.Count, string.Join(Environment.NewLine, first.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        Assert.AreEqual(0, second.Diagnostics.Count, string.Join(Environment.NewLine, second.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        CollectionAssert.AreEqual(
            first.Tools.Select(static tool => tool.Alias).OrderBy(static alias => alias, StringComparer.Ordinal).ToArray(),
            second.Tools.Select(static tool => tool.Alias).OrderBy(static alias => alias, StringComparer.Ordinal).ToArray(),
            "Collision suffixes must be deterministic across runtime instances.");
        Assert.AreEqual(first.Tools.Count, first.Tools.Select(static tool => tool.Alias).Distinct(StringComparer.Ordinal).Count(), "Every qualified alias should be unique after suffixing collisions.");
        var aliasByTool = first.Tools.ToDictionary(static tool => (tool.Server, tool.Name), static tool => tool.Alias);
        Assert.AreNotEqual("mcp__srv_a__echo", aliasByTool[("srv-a", "echo")]);
        Assert.AreNotEqual("mcp__srv_a__echo", aliasByTool[("srv_a", "echo")]);
        Assert.AreNotEqual(aliasByTool[("srv-a", "echo")], aliasByTool[("srv_a", "echo")]);
        Assert.AreNotEqual("mcp__srv_a__a_b", aliasByTool[("srv-a", "a-b")]);
        Assert.AreNotEqual("mcp__srv_a__a_b", aliasByTool[("srv-a", "a_b")]);
        Assert.AreNotEqual(aliasByTool[("srv-a", "a-b")], aliasByTool[("srv-a", "a_b")]);
        Assert.IsTrue(aliasByTool[("srv-a", "a-b")].Contains("_h", StringComparison.Ordinal));
        Assert.IsNotNull(described);
        Assert.AreEqual("a-b", described.Name, "Raw tool names should remain available for describe routing.");
        Assert.AreEqual(aliasByTool[("srv-a", "a-b")], described.Alias);
        Assert.AreEqual(0, describeDiagnostics.Count);
        Assert.IsNotNull(call);
        Assert.AreEqual("a_b", call.Name, "Raw tool names should remain available for call routing.");
        Assert.AreEqual("extra:a_b", call.ContentText);
        Assert.AreEqual(aliasByTool[("srv_a", "a_b")], call.Alias);
        Assert.AreEqual(0, callDiagnostics.Count);
    }

    [TestMethod]
    public async Task CallTool_ConvertsRichResultsAndTruncatesOutput()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null, extraEnv: new Dictionary<string, string> { ["MCP_TEST_RICH_TOOLS"] = "1" });
        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp]
            max_tool_output_chars = 1000
            """);
        var request = new McpRuntimeRequest { ProjectDirectory = project.Path };
        await using var service = new McpRuntimeService(_home.Path);

        var richDiagnostics = new List<McpRuntimeDiagnostic>();
        var rich = await service.CallToolAsync(request, "tiny", "rich", new Dictionary<string, object?>(), richDiagnostics, CancellationToken.None);
        var errorDiagnostics = new List<McpRuntimeDiagnostic>();
        var error = await service.CallToolAsync(request, "tiny", "error", new Dictionary<string, object?>(), errorDiagnostics, CancellationToken.None);

        Assert.IsNotNull(rich);
        Assert.IsFalse(rich.IsError);
        Assert.IsFalse(rich.Truncated);
        Assert.AreEqual("alpha", rich.ContentText);
        Assert.AreEqual("ok", rich.StructuredContent?.GetProperty("visible").GetString());
        Assert.AreEqual("[redacted]", rich.StructuredContent?.GetProperty("apiToken").GetString());
        // The image is kept for the model; a command's output names it and does not hold its bytes.
        var image = rich.Content.Single(static block => block.Type == "image");
        Assert.AreEqual("image/png", image.MimeType);
        StringAssert.StartsWith(image.Summary, "image (image/png, ");
        StringAssert.StartsWith(image.ImageBase64, "iVBORw0KGgo");
        Assert.IsFalse(System.Text.Json.JsonSerializer.Serialize(rich).Contains("iVBORw0KGgo", StringComparison.Ordinal));
        Assert.IsTrue(rich.Content.Any(static block => block.Type == "audio" && block.MimeType == "audio/wav" && block.Summary!.Contains("audio content omitted", StringComparison.Ordinal)));
        Assert.IsTrue(rich.Content.Any(static block => block.Type == "resource_link" && block.Summary!.Contains("resource link:", StringComparison.Ordinal)));
        Assert.IsTrue(rich.Content.Any(static block => block.Type == "resource" && block.Summary!.Contains("embedded resource omitted", StringComparison.Ordinal)));
        Assert.AreEqual(0, richDiagnostics.Count);
        Assert.IsNotNull(error);
        Assert.IsTrue(error.IsError);
        Assert.AreEqual("failure text", error.ContentText);
        Assert.AreEqual(0, errorDiagnostics.Count);

        WriteProjectPolicy(
            project.Path,
            """
            [plugins.mcp]
            max_tool_output_chars = 8
            """);
        await using var truncatingService = new McpRuntimeService(_home.Path);
        var truncationDiagnostics = new List<McpRuntimeDiagnostic>();
        var truncated = await truncatingService.CallToolAsync(request, "tiny", "long", new Dictionary<string, object?>(), truncationDiagnostics, CancellationToken.None);

        Assert.IsNotNull(truncated);
        Assert.AreEqual("abcdefgh", truncated.ContentText);
        Assert.IsTrue(truncated.Truncated);
        Assert.IsNull(truncated.StructuredContent, "Structured content should be omitted when the output budget has already been consumed.");
        Assert.AreEqual(0, truncationDiagnostics.Count);
    }

    [TestMethod]
    public async Task Search_StdioServerStderrDoesNotImplyFailure()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null, extraEnv: new Dictionary<string, string> { ["MCP_TEST_STDERR"] = "diagnostic stderr from test server" });
        await using var service = new McpRuntimeService(_home.Path);

        var search = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, "tiny", null, CancellationToken.None);

        Assert.AreEqual(0, search.Diagnostics.Count, string.Join(Environment.NewLine, search.Diagnostics.Select(static diagnostic => diagnostic.Message)));
        Assert.IsTrue(search.Tools.Any(static tool => tool.Name == "echo"));
    }

    [TestMethod]
    public async Task PluginCommand_ToolCallInvokesConfiguredStdioServer()
    {
        using var project = TempDirectory.Create();
        WriteTinyServerConfig(project.Path, "tiny", logPath: null);
        var plugin = new McpPlugin(createPresentation: null, _home.Path);
        var contribution = plugin.GetAltaCommands().Single();
        var stdout = new StringWriter(CultureInfo.InvariantCulture);
        var stderr = new StringWriter(CultureInfo.InvariantCulture);
        var app = new CommandApp("alta", "test") { contribution.CreateCommandNode(CreateAltaContext(stdout, stderr, project.Path)) };

        var exitCode = await app.RunAsync(
            ["mcp", "tool", "call", "--server", "tiny", "--tool", "echo", "--arguments", "{\"text\":\"hi\"}"],
            new CommandRunConfig { Out = TextWriter.Null, Error = stderr });

        Assert.AreEqual(0, exitCode, stderr.ToString());
        var output = stdout.ToString();
        StringAssert.Contains(output, "\"type\":\"alta.mcp.tool.call\"");
        StringAssert.Contains(output, "\"server\":\"tiny\"");
        StringAssert.Contains(output, "\"tool\":\"echo\"");
        StringAssert.Contains(output, "echo:hi");
    }

    [TestMethod]
    public async Task HttpServer_SearchDescribeCallAndPluginCommandUseStaticHeaders()
    {
        using var project = TempDirectory.Create();
        await using var server = TinyHttpMcpServer.Start(requiredHeaderName: "Authorization", requiredHeaderValue: "Bearer secret-token-value");
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(
            McpConfigDiscovery.GetProjectConfigPath(project.Path),
            JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["remote"] = new
                    {
                        url = server.Endpoint,
                        headers = new Dictionary<string, string> { ["Authorization"] = "Bearer secret-token-value" },
                    },
                },
            }));
        await using var service = new McpRuntimeService(_home.Path);
        var request = new McpRuntimeRequest { ProjectDirectory = project.Path };

        var search = await service.SearchToolsAsync(request, "remote", null, CancellationToken.None);
        var describeDiagnostics = new List<McpRuntimeDiagnostic>();
        var describe = await service.DescribeToolAsync(request, "remote", "echo", describeDiagnostics, CancellationToken.None);
        var callDiagnostics = new List<McpRuntimeDiagnostic>();
        var call = await service.CallToolAsync(
            request,
            "remote",
            "echo",
            new Dictionary<string, object?> { ["text"] = JsonDocument.Parse("\"hi\"").RootElement.Clone() },
            callDiagnostics,
            CancellationToken.None);
        var plugin = new McpPlugin(createPresentation: null, _home.Path);
        var contribution = plugin.GetAltaCommands().Single();
        var stdout = new StringWriter(CultureInfo.InvariantCulture);
        var stderr = new StringWriter(CultureInfo.InvariantCulture);
        var app = new CommandApp("alta", "test") { contribution.CreateCommandNode(CreateAltaContext(stdout, stderr, project.Path)) };

        var exitCode = await app.RunAsync(["mcp", "tool", "search", "--server", "remote"], new CommandRunConfig { Out = TextWriter.Null, Error = stderr });

        Assert.AreEqual(0, search.Diagnostics.Count, string.Join(Environment.NewLine, search.Diagnostics.Select(static diagnostic => diagnostic.Message)) + Environment.NewLine + server.ErrorSummary);
        Assert.IsTrue(search.Tools.Any(static tool => tool.Server == "remote" && tool.Name == "echo" && tool.Alias == "mcp__remote__echo"));
        Assert.IsNotNull(describe);
        Assert.AreEqual("echo", describe.Name);
        Assert.AreEqual(0, describeDiagnostics.Count);
        Assert.IsNotNull(call);
        Assert.AreEqual("http:hi", call.ContentText);
        Assert.AreEqual(0, callDiagnostics.Count);
        Assert.IsTrue(server.SawHeader("Authorization", "Bearer secret-token-value"), "Configured static HTTP headers should be sent to the MCP server.");
        Assert.AreEqual(0, exitCode, stderr.ToString());
        StringAssert.Contains(stdout.ToString(), "\"type\":\"alta.mcp.tool\"");
        StringAssert.Contains(stdout.ToString(), "\"server\":\"remote\"");
        Assert.IsFalse(stdout.ToString().Contains("secret-token-value", StringComparison.Ordinal), "CLI diagnostics must not echo configured header values.");
    }

    [TestMethod]
    public async Task HttpServer_ExpandsEnvironmentVariableReferencesInHeaders()
    {
        using var project = TempDirectory.Create();
        await using var server = TinyHttpMcpServer.Start(requiredHeaderName: "Authorization", requiredHeaderValue: "Bearer secret-token-value");
        var variableName = "CODEALTA_TEST_MCP_HTTP_TOKEN_" + Guid.NewGuid().ToString("N");
        var originalValue = Environment.GetEnvironmentVariable(variableName);
        try
        {
            Environment.SetEnvironmentVariable(variableName, "secret-token-value");
            Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
            File.WriteAllText(
                McpConfigDiscovery.GetProjectConfigPath(project.Path),
                JsonSerializer.Serialize(new
                {
                    mcpServers = new Dictionary<string, object>
                    {
                        ["remote"] = new
                        {
                            url = server.Endpoint,
                            headers = new Dictionary<string, string> { ["Authorization"] = "Bearer ${" + variableName + "}" },
                        },
                    },
                }));
            await using var service = new McpRuntimeService(_home.Path);

            var search = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, "remote", null, CancellationToken.None);

            Assert.AreEqual(0, search.Diagnostics.Count, string.Join(Environment.NewLine, search.Diagnostics.Select(static diagnostic => diagnostic.Message)) + Environment.NewLine + server.ErrorSummary);
            Assert.IsTrue(search.Tools.Any(static tool => tool.Name == "echo"));
            Assert.IsTrue(server.SawHeader("Authorization", "Bearer secret-token-value"), "Environment variable references in HTTP headers should be expanded before connecting.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(variableName, originalValue);
        }
    }

    [TestMethod]
    public async Task HttpServer_UsesCachedOAuthBearerTokenWithoutOpeningBrowser()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        await using var server = TinyHttpMcpServer.Start(requiredHeaderName: "Authorization", requiredHeaderValue: "Bearer expected-token");
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(
            McpConfigDiscovery.GetProjectConfigPath(project.Path),
            JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["remote"] = new
                    {
                        url = server.Endpoint,
                        auth = new { type = "oauth" },
                    },
                },
            }));
        var tokenPath = McpOAuthTokenCache.GetTokenPath(home.Path, "remote", server.Endpoint);
        Directory.CreateDirectory(Path.GetDirectoryName(tokenPath)!);
        File.WriteAllText(
            tokenPath,
            $$"""
            {"access_token":"expected-token","token_type":"Bearer","expires_in":3600,"obtained_at":"{{DateTimeOffset.UtcNow:O}}"}
            """);
        await using var service = new McpRuntimeService(_home.Path);

        var search = await service.SearchToolsAsync(
            new McpRuntimeRequest
            {
                ProjectDirectory = project.Path,
                UserHomeDirectory = home.Path,
                OAuthStatus = _ => Assert.Fail("Non-interactive MCP discovery must not request browser OAuth progress."),
            },
            "remote",
            null,
            CancellationToken.None);

        Assert.AreEqual(0, search.Diagnostics.Count, string.Join(Environment.NewLine, search.Diagnostics.Select(static diagnostic => diagnostic.Message)) + Environment.NewLine + server.ErrorSummary);
        Assert.IsTrue(search.Tools.Any(static tool => tool.Name == "echo"));
        Assert.IsTrue(server.SawHeader("Authorization", "Bearer expected-token"), "Cached OAuth tokens should be sent as bearer authorization for non-interactive discovery.");
    }

    [TestMethod]
    public async Task HttpServer_RefreshesAnExpiredOAuthTokenWithTheClientItWasIssuedTo()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        await using var server = InvalidOAuthHttpMcpServer.StartAuthorizing();
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(
            McpConfigDiscovery.GetProjectConfigPath(project.Path),
            JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["remote"] = new { url = server.Endpoint, auth = new { type = "oauth" } },
                },
            }));
        // A sign-in of an earlier process, with a client registered dynamically, whose access token has expired.
        var cache = new McpOAuthTokenCache(McpOAuthTokenCache.GetTokenPath(home.Path, "remote", server.Endpoint));
        await cache.StoreTokensAsync(new TokenContainer
        {
            TokenType = "Bearer",
            AccessToken = "expired-token",
            RefreshToken = "refresh-token-value",
            ExpiresIn = 3600,
            ObtainedAt = DateTimeOffset.UtcNow.AddHours(-2),
            ClientId = "registered-client",
            TokenEndpointAuthMethod = "none",
            AuthorizationServer = server.Issuer,
        }, CancellationToken.None);

        McpRuntimeToolSearchResult search;
        await using (var service = new McpRuntimeService(_home.Path))
        {
            search = await service.SearchToolsAsync(
                new McpRuntimeRequest
                {
                    ProjectDirectory = project.Path,
                    UserHomeDirectory = home.Path,
                    OAuthStatus = _ => Assert.Fail("A refresh needs no browser sign-in."),
                },
                "remote",
                null,
                CancellationToken.None);
        }

        Assert.AreEqual(0, search.Diagnostics.Count, string.Join(Environment.NewLine, search.Diagnostics.Select(static diagnostic => diagnostic.Message)) + Environment.NewLine + server.ErrorSummary);
        Assert.IsTrue(search.Tools.Any(static tool => tool.Name == "echo"));
        Assert.AreEqual(0, server.RegistrationRequestCount, "The client of the cached tokens is used again, not registered anew.");
        Assert.AreEqual(0, server.AuthorizationRequestCount);
        var refresh = server.TokenRequests.Single();
        Assert.AreEqual("refresh_token", refresh["grant_type"]);
        Assert.AreEqual("refresh-token-value", refresh["refresh_token"]);
        Assert.AreEqual("registered-client", refresh["client_id"]);
        var refreshed = await cache.GetTokensAsync(CancellationToken.None);
        Assert.IsNotNull(refreshed);
        Assert.AreEqual(server.IssuedToken, refreshed.AccessToken);
        Assert.AreEqual("refresh-token-value", refreshed.RefreshToken, "A refresh answer without a new refresh token keeps the previous one.");
        Assert.AreEqual("registered-client", refreshed.ClientId, "The next process can refresh again.");
        Assert.AreEqual(server.Issuer, refreshed.AuthorizationServer);
    }

    [TestMethod]
    public async Task HttpServer_DoesNotReuseUnexpiredOAuthTokenOfDifferentConfiguredClientId()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        await using var server = TinyHttpMcpServer.Start();
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(
            McpConfigDiscovery.GetProjectConfigPath(project.Path),
            JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["remote"] = new { url = server.Endpoint, auth = new { type = "oauth", clientId = "client-b" } },
                },
            }));
        var cache = new McpOAuthTokenCache(McpOAuthTokenCache.GetTokenPath(home.Path, "remote", server.Endpoint));
        await cache.StoreTokensAsync(new TokenContainer
        {
            TokenType = "Bearer",
            AccessToken = "client-a-token",
            RefreshToken = "client-a-refresh",
            ExpiresIn = 3600,
            ObtainedAt = DateTimeOffset.UtcNow,
            ClientId = "client-a",
            TokenEndpointAuthMethod = "none",
        }, CancellationToken.None);

        await using var service = new McpRuntimeService(_home.Path);
        _ = await service.SearchToolsAsync(
            new McpRuntimeRequest
            {
                ProjectDirectory = project.Path,
                UserHomeDirectory = home.Path,
            },
            "remote",
            null,
            CancellationToken.None);

        Assert.IsFalse(server.SawHeader("Authorization", "Bearer client-a-token"), "Switching clientId must not send an unexpired token issued to a different client.");
    }

    [TestMethod]
    [DoNotParallelize] // Forces finalization and listens for unobserved task exceptions across the process.
    public async Task HttpServer_OAuthLoginInvalidTokenDoesNotPublishUnobservedTaskException()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        await using var server = InvalidOAuthHttpMcpServer.Start();
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(
            McpConfigDiscovery.GetProjectConfigPath(project.Path),
            JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["remote"] = new
                    {
                        url = server.Endpoint,
                        auth = new
                        {
                            type = "oauth",
                            client_id = "codealta-test-client",
                            dynamic_client_registration = false,
                        },
                    },
                },
            }));
        var unobserved = new List<Exception>();
        void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            unobserved.Add(e.Exception);
            e.SetObserved();
        }

        using var http = new HttpClient();
        var authorizationCallbacks = new List<Task>();
        var authorizationCallbacksLock = new object();
        void ReportPrompt(McpOAuthBrowserPrompt prompt)
        {
            var authorizationUri = prompt.AuthorizationUri;
            var callback = Task.Run(async () =>
            {
                using var response = await http.GetAsync(authorizationUri).ConfigureAwait(false);
            });
            lock (authorizationCallbacksLock)
            {
                authorizationCallbacks.Add(callback);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        McpRuntimeServerTestResult result;
        try
        {
            await using (var service = new McpRuntimeService(_home.Path))
            {
                result = await service.TestServerAsync(
                    new McpRuntimeRequest
                    {
                        ProjectDirectory = project.Path,
                        UserHomeDirectory = home.Path,
                        ForceOAuth = true,
                        AllowOAuthBrowserLogin = true,
                        OpenOAuthBrowser = false,
                        OAuthPrompt = ReportPrompt,
                    },
                    "remote",
                    CancellationToken.None);
            }

            Task[] callbacks;
            lock (authorizationCallbacksLock)
            {
                callbacks = authorizationCallbacks.ToArray();
            }

            await Task.WhenAll(callbacks).WithinAsync(TestTime.Seconds(10));
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        }

        Assert.AreEqual(0, result.Tools.Count);
        Assert.AreEqual("server_authentication_failed", result.Diagnostics.Single().Code, result.Diagnostics.Single().Message);
        Assert.IsTrue(server.AuthorizationRequestCount > 0, server.ErrorSummary);
        Assert.AreEqual(0, unobserved.Count, string.Join(Environment.NewLine, unobserved.Select(static exception => exception.ToString())));
    }

    [TestMethod]
    public async Task HttpServer_OAuthLoginWaitsForTheBrowserBeyondTheDiscoverProbe()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        await using var server = InvalidOAuthHttpMcpServer.StartAuthorizing();
        WriteOAuthServerConfig(project.Path, server.Endpoint);
        using var http = new HttpClient();
        var prompts = new List<McpOAuthBrowserPrompt>();
        Task? browser = null;
        var startedAt = DateTimeOffset.UtcNow;

        McpRuntimeServerTestResult result;
        await using (var service = new McpRuntimeService(_home.Path))
        {
            result = await service.TestServerAsync(
                new McpRuntimeRequest
                {
                    ProjectDirectory = project.Path,
                    UserHomeDirectory = home.Path,
                    ForceOAuth = true,
                    AllowOAuthBrowserLogin = true,
                    OpenOAuthBrowser = false,
                    OAuthPrompt = prompt =>
                    {
                        prompts.Add(prompt);
                        // A person signs in for longer than the SDK's 5-second server/discover probe.
                        browser = Task.Run(async () =>
                        {
                            await Task.Delay(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
                            using var response = await http.GetAsync(prompt.AuthorizationUri).ConfigureAwait(false);
                        });
                    },
                },
                "remote",
                CancellationToken.None);
        }

        await browser!.WithinAsync(TestTime.Seconds(10));
        Assert.AreEqual(0, result.Diagnostics.Count, string.Join(Environment.NewLine, result.Diagnostics.Select(static diagnostic => diagnostic.Message)) + server.ErrorSummary);
        Assert.AreEqual("echo", result.Tools.Single().Name);
        var reported = prompts.Single();
        Assert.AreEqual(McpOAuthBrowserAuthorization.DefaultTimeout, reported.Timeout);
        Assert.IsTrue(reported.ExpiresAt >= startedAt + reported.Timeout && reported.ExpiresAt <= DateTimeOffset.UtcNow + reported.Timeout, "The deadline counts from when the address is reported.");
    }

    [TestMethod]
    public async Task HttpServer_OAuthLoginTimesOutWhenTheBrowserDoesNotReturn()
    {
        using var home = TempDirectory.Create();
        using var project = TempDirectory.Create();
        await using var server = InvalidOAuthHttpMcpServer.StartAuthorizing();
        WriteOAuthServerConfig(project.Path, server.Endpoint);
        var messages = new List<string>();

        McpRuntimeServerTestResult result;
        await using (var service = new McpRuntimeService(_home.Path))
        {
            result = await service.TestServerAsync(
                new McpRuntimeRequest
                {
                    ProjectDirectory = project.Path,
                    UserHomeDirectory = home.Path,
                    ForceOAuth = true,
                    AllowOAuthBrowserLogin = true,
                    OpenOAuthBrowser = false,
                    OAuthStatus = messages.Add,
                    OAuthBrowserTimeout = TimeSpan.FromSeconds(1),
                },
                "remote",
                CancellationToken.None);
        }

        var diagnostic = result.Diagnostics.Single();
        Assert.AreEqual("oauth_login_timeout", diagnostic.Code, diagnostic.Message);
        Assert.AreEqual("MCP authorization timed out: the browser did not return to CodeAlta within 1 second.", diagnostic.Message);
        StringAssert.StartsWith(messages[0], "Open MCP authorization in your browser within 1 second: http://127.0.0.1:");
        Assert.AreEqual(diagnostic.Message, messages[^1]);
    }

    [TestMethod]
    public void OAuthBrowserAuthorization_FormatsTheTimeLeftWithTheAddressLast()
    {
        var prompt = new McpOAuthBrowserPrompt(new Uri("https://auth.example.test/authorize?state=1"), DateTimeOffset.UnixEpoch, TimeSpan.FromMinutes(5));

        Assert.AreEqual("Open MCP authorization in your browser within 5 minutes: https://auth.example.test/authorize?state=1", McpOAuthBrowserAuthorization.FormatPrompt(prompt));
        Assert.AreEqual("1 minute", McpOAuthBrowserAuthorization.FormatDuration(TimeSpan.FromMinutes(1)));
        Assert.AreEqual("90 seconds", McpOAuthBrowserAuthorization.FormatDuration(TimeSpan.FromSeconds(90)));
        Assert.AreEqual("1 second", McpOAuthBrowserAuthorization.FormatDuration(TimeSpan.FromMilliseconds(200)));
    }

    private static void WriteOAuthServerConfig(string projectPath, string endpoint)
    {
        Directory.CreateDirectory(Path.Combine(projectPath, ".alta"));
        File.WriteAllText(
            McpConfigDiscovery.GetProjectConfigPath(projectPath),
            JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["remote"] = new
                    {
                        url = endpoint,
                        auth = new { type = "oauth", client_id = "codealta-test-client", dynamic_client_registration = false },
                    },
                },
            }));
    }

    [TestMethod]
    [DoNotParallelize] // Forces finalization and listens for unobserved task exceptions across the process.
    public async Task HttpServer_ValidationAndAuthenticationDiagnosticsAreRedacted()
    {
        using var project = TempDirectory.Create();
        Directory.CreateDirectory(Path.Combine(project.Path, ".alta"));
        File.WriteAllText(
            McpConfigDiscovery.GetProjectConfigPath(project.Path),
            """
            { "mcpServers": { "remote": { "url": "ftp://example.test/mcp?token=secret-value", "headers": { "Authorization": "Bearer secret-token-value" } } } }
            """);
        await using var service = new McpRuntimeService(_home.Path);

        var invalid = await service.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, "remote", null, CancellationToken.None);

        Assert.AreEqual(0, invalid.Tools.Count);
        Assert.AreEqual("invalid_http_url", invalid.Diagnostics.Single().Code);
        Assert.IsFalse(invalid.Diagnostics.Single().Message.Contains("secret-value", StringComparison.Ordinal));
        Assert.IsFalse(invalid.Diagnostics.Single().Message.Contains("secret-token-value", StringComparison.Ordinal));

        await using var authServer = TinyHttpMcpServer.Start(requiredHeaderName: "Authorization", requiredHeaderValue: "Bearer expected-token");
        File.WriteAllText(
            McpConfigDiscovery.GetProjectConfigPath(project.Path),
            JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["remote"] = new
                    {
                        url = authServer.Endpoint + "?token=secret-value",
                        headers = new Dictionary<string, string> { ["Authorization"] = "Bearer wrong-secret-token-value" },
                    },
                },
            }));
        var unobserved = new List<Exception>();
        void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            unobserved.Add(e.Exception);
            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        McpRuntimeToolSearchResult unauthorized;
        try
        {
            await using (var authService = new McpRuntimeService(_home.Path))
            {
                unauthorized = await authService.SearchToolsAsync(new McpRuntimeRequest { ProjectDirectory = project.Path }, "remote", null, CancellationToken.None);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        }

        Assert.AreEqual(0, unauthorized.Tools.Count);
        Assert.AreEqual("server_authentication_failed", unauthorized.Diagnostics.Single().Code);
        Assert.IsFalse(unauthorized.Diagnostics.Single().Message.Contains("secret-value", StringComparison.Ordinal));
        Assert.IsFalse(unauthorized.Diagnostics.Single().Message.Contains("wrong-secret-token-value", StringComparison.Ordinal));
        Assert.AreEqual(0, unobserved.Count, string.Join(Environment.NewLine, unobserved.Select(static exception => exception.ToString())));
    }

    private static void WriteTinyServerConfig(string root, string server, string? logPath, bool global = false, IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        var path = global ? McpConfigDiscovery.GetGlobalConfigPath(root) : McpConfigDiscovery.GetProjectConfigPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            env["MCP_TEST_LOG"] = logPath;
        }

        if (extraEnv is not null)
        {
            foreach (var (key, value) in extraEnv)
            {
                env[key] = value;
            }
        }

        var definition = new
        {
            mcpServers = new Dictionary<string, object>
            {
                [server] = CreateTinyServerDefinition(env),
            },
        };
        File.WriteAllText(path, JsonSerializer.Serialize(definition));
    }

    private static object CreateTinyServerDefinition(IReadOnlyDictionary<string, string> env)
        => new
        {
            command = "dotnet",
            args = new[] { TinyServerAssemblyPath },
            env,
        };

    private static void WriteProjectPolicy(string projectPath, string content)
    {
        var path = McpPolicyWriter.GetProjectPolicyPath(projectPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static PluginAltaCommandContext CreateAltaContext(TextWriter stdout, TextWriter stderr, string? projectPath, string? sourceSessionId = null)
        => new()
        {
            Plugin = CreatePluginDescriptor(),
            Services = NoopPluginServices.Create(),
            Scope = PluginScope.Global,
            CorrelationId = "corr-1",
            WorkingDirectory = projectPath,
            SourceSessionId = sourceSessionId,
            Stdin = TextReader.Null,
            Stdout = stdout,
            Stderr = stderr,
        };

    private static PluginDescriptor CreatePluginDescriptor()
        => new()
        {
            RuntimeKey = "mcp",
            TypeName = typeof(McpPlugin).FullName!,
            AssemblyName = typeof(McpPlugin).Assembly.GetName().Name!,
            DisplayName = "MCP",
        };

    private static string TinyServerAssemblyPath
        => Path.Combine(AppContext.BaseDirectory, "CodeAlta.Tests.TinyMcpServer.dll");

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory()
            => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CodeAlta.McpRuntimeServiceTests." + Guid.NewGuid().ToString("N"));

        public string Path { get; }

        public static TempDirectory Create()
        {
            var directory = new TempDirectory();
            Directory.CreateDirectory(directory.Path);
            return directory;
        }

        public void Dispose()
        {
            if (!Directory.Exists(Path))
            {
                return;
            }

            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    // An OAuth-protected MCP server whose token is refused, or, when it accepts the tokens it issues, one that
    // answers 401 to the first anonymous request as a real authorization server does (Polaris for example). It
    // registers a new public client at each dynamic registration request.
    private sealed class InvalidOAuthHttpMcpServer : IAsyncDisposable
    {
        private const string InvalidToken = "invalid-token";
        private const string ValidToken = "valid-token";
        private readonly bool _acceptIssuedToken;
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _shutdown = new();
        private readonly Task _acceptLoop;
        private readonly object _syncRoot = new();
        private readonly List<string> _errors = [];
        private readonly List<IReadOnlyDictionary<string, string>> _tokenRequests = [];
        private int _authorizationRequestCount;
        private int _registrationRequestCount;

        private InvalidOAuthHttpMcpServer(bool acceptIssuedToken)
        {
            _acceptIssuedToken = acceptIssuedToken;
            var port = GetFreeLoopbackPort();
            BaseUri = new Uri($"http://127.0.0.1:{port}/", UriKind.Absolute);
            Endpoint = new Uri(BaseUri, "mcp").ToString();
            _listener.Prefixes.Add(BaseUri.ToString());
            _listener.Start();
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public string Endpoint { get; }

        public int AuthorizationRequestCount => Volatile.Read(ref _authorizationRequestCount);

        public int RegistrationRequestCount => Volatile.Read(ref _registrationRequestCount);

        /// <summary>The access token the token endpoint issues, which the MCP endpoint of an authorizing server accepts.</summary>
        public string IssuedToken => _acceptIssuedToken ? ValidToken : InvalidToken;

        /// <summary>The authorization server the protected-resource metadata names.</summary>
        public string Issuer => BaseUri.GetLeftPart(UriPartial.Authority);

        /// <summary>The form fields of each request to the token endpoint, in order.</summary>
        public IReadOnlyList<IReadOnlyDictionary<string, string>> TokenRequests
        {
            get
            {
                lock (_syncRoot)
                {
                    return [.. _tokenRequests];
                }
            }
        }

        private Uri BaseUri { get; }

        public static InvalidOAuthHttpMcpServer Start()
            => new(acceptIssuedToken: false);

        public static InvalidOAuthHttpMcpServer StartAuthorizing()
            => new(acceptIssuedToken: true);

        public string ErrorSummary
        {
            get
            {
                lock (_syncRoot)
                {
                    return string.Join(Environment.NewLine, _errors);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _shutdown.CancelAsync();
            _listener.Stop();
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (HttpListenerException)
            {
            }

            _listener.Close();
            _shutdown.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_shutdown.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (HttpListenerException) when (_shutdown.IsCancellationRequested)
                {
                    break;
                }
                catch (ObjectDisposedException) when (_shutdown.IsCancellationRequested)
                {
                    break;
                }

                await HandleRequestAsync(context, _shutdown.Token).ConfigureAwait(false);
            }
        }

        private async Task HandleRequestAsync(HttpListenerContext context, CancellationToken cancellationToken)
        {
            try
            {
                var path = context.Request.Url?.AbsolutePath ?? string.Empty;
                if (string.Equals(path, "/mcp", StringComparison.Ordinal) && _acceptIssuedToken)
                {
                    await WriteAuthorizedMcpResponseAsync(context, cancellationToken).ConfigureAwait(false);
                }
                else if (string.Equals(path, "/mcp", StringComparison.Ordinal))
                {
                    await WriteMcpAuthenticationFailureAsync(context, cancellationToken).ConfigureAwait(false);
                }
                else if (path.StartsWith("/.well-known/oauth-protected-resource", StringComparison.Ordinal))
                {
                    await WriteJsonAsync(
                        context,
                        200,
                        JsonSerializer.Serialize(new
                        {
                            resource = Endpoint,
                            authorization_servers = new[] { Issuer },
                        }),
                        cancellationToken).ConfigureAwait(false);
                }
                else if (string.Equals(path, "/.well-known/oauth-authorization-server", StringComparison.Ordinal))
                {
                    await WriteJsonAsync(
                        context,
                        200,
                        JsonSerializer.Serialize(new
                        {
                            issuer = BaseUri.GetLeftPart(UriPartial.Authority),
                            authorization_endpoint = new Uri(BaseUri, "authorize").ToString(),
                            token_endpoint = new Uri(BaseUri, "token").ToString(),
                            registration_endpoint = new Uri(BaseUri, "register").ToString(),
                            response_types_supported = new[] { "code" },
                            grant_types_supported = new[] { "authorization_code", "refresh_token" },
                            token_endpoint_auth_methods_supported = new[] { "none" },
                            code_challenge_methods_supported = new[] { "S256" },
                        }),
                        cancellationToken).ConfigureAwait(false);
                }
                else if (string.Equals(path, "/authorize", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _authorizationRequestCount);
                    WriteAuthorizationRedirect(context);
                }
                else if (string.Equals(path, "/register", StringComparison.Ordinal))
                {
                    var registration = Interlocked.Increment(ref _registrationRequestCount);
                    await WriteJsonAsync(
                        context,
                        201,
                        JsonSerializer.Serialize(new
                        {
                            client_id = "registered-client-" + registration.ToString(CultureInfo.InvariantCulture),
                            token_endpoint_auth_method = "none",
                        }),
                        cancellationToken).ConfigureAwait(false);
                }
                else if (string.Equals(path, "/token", StringComparison.Ordinal))
                {
                    using (var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8))
                    {
                        var form = ParseForm(await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false));
                        lock (_syncRoot)
                        {
                            _tokenRequests.Add(form);
                        }
                    }

                    await WriteJsonAsync(
                        context,
                        200,
                        JsonSerializer.Serialize(new
                        {
                            access_token = IssuedToken,
                            token_type = "Bearer",
                            expires_in = 3600,
                        }),
                        cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await WriteJsonAsync(context, 404, "{}", cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not ObjectDisposedException && ex is not HttpListenerException)
            {
                lock (_syncRoot)
                {
                    _errors.Add(ex.ToString());
                }

                TryClose(context);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or HttpListenerException)
            {
                TryClose(context);
            }
        }

        private async Task WriteAuthorizedMcpResponseAsync(HttpListenerContext context, CancellationToken cancellationToken)
        {
            if (!string.Equals(context.Request.Headers["Authorization"], "Bearer " + ValidToken, StringComparison.Ordinal))
            {
                context.Response.Headers["WWW-Authenticate"] = "Bearer resource_metadata=\"" + new Uri(BaseUri, ".well-known/oauth-protected-resource") + "\"";
                await WriteJsonAsync(context, 401, "{\"error\":\"unauthorized\"}", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!string.Equals(context.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonAsync(context, 405, "{}", cancellationToken).ConfigureAwait(false);
                return;
            }

            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            var response = TinyHttpMcpServer.CreateJsonRpcResponse(await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false), out var isNotification);
            context.Response.Headers["mcp-session-id"] = "codealta-test-session";
            await WriteJsonAsync(context, isNotification ? 202 : 200, response, cancellationToken).ConfigureAwait(false);
        }

        private async Task WriteMcpAuthenticationFailureAsync(HttpListenerContext context, CancellationToken cancellationToken)
        {
            if (string.Equals(context.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrEmpty(context.Request.Headers["Authorization"]))
            {
                await WriteJsonAsync(context, 404, "{}", cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!string.Equals(context.Request.Headers["Authorization"], "Bearer " + InvalidToken, StringComparison.Ordinal))
            {
                context.Response.Headers["WWW-Authenticate"] = "Bearer resource_metadata=\"" + new Uri(BaseUri, ".well-known/oauth-protected-resource") + "\"";
                await WriteJsonAsync(context, 401, "{\"error\":\"unauthorized\"}", cancellationToken).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(context, 401, "{\"error\":\"invalid_token\",\"error_description\":\"Missing or invalid access token\"}", cancellationToken).ConfigureAwait(false);
        }

        private void WriteAuthorizationRedirect(HttpListenerContext context)
        {
            var redirectUri = context.Request.QueryString["redirect_uri"];
            if (string.IsNullOrWhiteSpace(redirectUri))
            {
                context.Response.StatusCode = 400;
                context.Response.Close();
                return;
            }

            var state = context.Request.QueryString["state"];
            var separator = redirectUri.Contains('?', StringComparison.Ordinal) ? '&' : '?';
            var location = redirectUri + separator + "code=oauth-code";
            if (!string.IsNullOrEmpty(state))
            {
                location += "&state=" + WebUtility.UrlEncode(state);
            }

            location += "&iss=" + WebUtility.UrlEncode(BaseUri.GetLeftPart(UriPartial.Authority));

            context.Response.StatusCode = 302;
            context.Response.RedirectLocation = location;
            context.Response.Close();
        }

        private static async Task WriteJsonAsync(HttpListenerContext context, int statusCode, string body, CancellationToken cancellationToken)
        {
            var bodyBytes = Encoding.UTF8.GetBytes(body);
            context.Response.StatusCode = statusCode;
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bodyBytes.Length;
            await context.Response.OutputStream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
            context.Response.Close();
        }

        private static Dictionary<string, string> ParseForm(string body)
        {
            var form = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=', StringComparison.Ordinal);
                var key = separator < 0 ? pair : pair[..separator];
                var value = separator < 0 ? string.Empty : pair[(separator + 1)..];
                form[WebUtility.UrlDecode(key)] = WebUtility.UrlDecode(value);
            }

            return form;
        }

        private static void TryClose(HttpListenerContext context)
        {
            try
            {
                context.Response.Close();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
