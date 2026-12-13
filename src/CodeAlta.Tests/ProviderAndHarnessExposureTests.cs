using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Copilot;
using CodeAlta.Agent.GoogleGenAI;
using CodeAlta.Agent.Mistral;
using CodeAlta.Agent.OpenAI;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Xai;
using CodeAlta.Catalog;
using CodeAlta.CodeMode;
using CodeAlta.LiveTool;
using CodeAlta.LiveTool.Scripts;
using CodeAlta.Orchestration.Runtime.Scripts;

namespace CodeAlta.Tests;

[TestClass]
public sealed class ProviderAndHarnessExposureTests
{
    [TestMethod]
    [DataRow("openai-chat")]
    [DataRow("llama.cpp-chat")]
    [DataRow("llama.cpp-responses")]
    [DataRow("gemini")]
    [DataRow("mistral-chat")]
    [DataRow("mistral-responses")]
    [DataRow("xai")]
    [DataRow("copilot")]
    [DataRow("codex")]
    public async Task NonDeferringProviders_OnlyReachScriptToolsThroughExec(string key)
    {
        using var root = TestTempDirectory.Create();
        await using var provider = Provider(key);
        // Even a model name that enables native search on the platform API does not enable it here.
        Assert.IsFalse(AgentToolDeferral.IsSupported(provider.RuntimeDescriptor, "gpt-6.2"));
        var executor = new RecordingExecutor(provider.CreateTurnExecutor());
        await using var tools = new ExposureTools(root.Path);
        await tools.SendAsync(provider, [tools.Exec, ExposureTools.Lookup], executor);

        Assert.HasCount(2, executor.Requests);
        foreach (var request in executor.Requests)
        {
            Assert.IsFalse(executor.DefersTools(request));
            Assert.IsTrue(request.Tools.Any(static tool => tool.Spec.Name == "exec"));
            Assert.IsFalse(request.Tools.Any(static tool => tool.Spec.Exposure == AgentToolExposure.Scripts || tool.Spec.Name == ExposureTools.Lookup.Spec.Name));
        }

        var result = executor.Requests[1].Conversation.SelectMany(static message => message.Parts).OfType<AgentMessagePart.ToolResult>().Single().Result;
        Assert.IsTrue(result.Success, result.Error);
        StringAssert.Contains(result.Items.OfType<AgentToolResultItem.Text>().Single().Value, "found through exec");
    }

    private static IAgentModelProviderRuntime Provider(string key)
    {
        var local = new Uri("http://127.0.0.1:8080/v1");
        return key switch
        {
            "openai-chat" or "llama.cpp-chat" => new OpenAIChatModelProviderRuntime(new()
            {
                Providers = { new OpenAIProviderOptions { ProviderKey = key, BaseUri = key == "openai-chat" ? null : local } },
            }),
            "llama.cpp-responses" or "codex" => new OpenAIResponsesModelProviderRuntime(new()
            {
                Providers = { new OpenAIProviderOptions
                {
                    ProviderKey = key,
                    BaseUri = key == "codex" ? null : local,
                    CodexSubscription = key == "codex" ? new() : null,
                } },
            }),
            "gemini" => new GoogleGenAIModelProviderRuntime(new()
            {
                Providers = { new GoogleGenAIProviderOptions { ProviderKey = key, ApiKey = "test-key" } },
            }),
            "mistral-chat" or "mistral-responses" => new MistralModelProviderRuntime(new()
            {
                Providers = { new MistralProviderOptions
                {
                    ProviderKey = key, ApiKey = "test-key",
                    Api = key == "mistral-chat" ? MistralApi.ChatCompletions : MistralApi.Responses,
                } },
            }),
            "xai" => new XaiDirectModelProviderRuntime(new() { Providers = { new XaiProviderOptions { ProviderKey = key } } }),
            "copilot" => new CopilotDirectModelProviderRuntime(new() { Providers = { new CopilotDirectProviderOptions { ProviderKey = key } } }),
            _ => throw new ArgumentOutOfRangeException(nameof(key)),
        };
    }

    // Record the requests at the provider boundary, using the provider's actual deferral policy but no network.
    private sealed class RecordingExecutor(IModelProviderTurnExecutor provider) : IModelProviderTurnExecutor, IModelProviderToolDeferral
    {
        public List<AgentTurnRequest> Requests { get; } = [];

        public bool DefersTools(AgentTurnRequest request)
            => provider is IModelProviderToolDeferral deferral && deferral.DefersTools(request);

        public Task<AgentTurnResponse> ExecuteTurnAsync(AgentTurnRequest request,
            Func<AgentTurnDelta, CancellationToken, ValueTask> onUpdate, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            AgentMessagePart part = Requests.Count == 1
                ? new AgentMessagePart.ToolCall("call-1", "exec", JsonSerializer.SerializeToElement(new { code = ExposureTools.Script }))
                : new AgentMessagePart.Text("done");
            return Task.FromResult(new AgentTurnResponse { AssistantMessage = new(AgentConversationRole.Assistant, [part]) });
        }
    }
}

// Use the actual session exec handler and its nested tool invoker for both direct and bridged calls.
internal sealed class ExposureTools : IAsyncDisposable
{
    public const string Script = """
        const hits = await codemode.search({ query: "lookup" });
        if (!hits.some(hit => hit.path === "mcp.tracker.lookup")) throw new Error("not listed");
        return await mcp.tracker.lookup({});
        """;

    public static AgentToolDefinition Lookup { get; } = new(
        new AgentToolSpec("mcp__tracker__lookup", "Lookup an issue.", JsonElement.Parse("""{"type":"object","properties":{}}"""))
        {
            Group = "tracker", ScriptName = "lookup", Exposure = AgentToolExposure.Scripts,
        },
        static (invocation, _) => Task.FromResult(new AgentToolResult(true,
            [new AgentToolResultItem.Text(invocation.ParentToolCallId is null ? "direct call" : "found through exec")])));

    private readonly string _root;
    public CodeModeRunRegistry Runs { get; } = new(null);
    public AgentToolDefinition Exec { get; }

    public ExposureTools(string root)
    {
        _root = root;
        var registry = new AltaCommandRegistry();
        var dispatcher = new AltaCommandDispatcher(registry, new AltaServiceCollection().Add(new CatalogOptions { GlobalRoot = root }).Add(registry));
        Exec = CodeModeToolFactory.Create(dispatcher, new AltaSessionToolOptions { CallerKind = "agent", WorkingDirectory = root },
            new CodeModeToolOptions { Runs = Runs, Cache = new CodeModeScriptCache(), OfSessions = true }).Single();
    }

    public async Task SendAsync(IAgentModelProviderRuntime provider, IReadOnlyList<AgentToolDefinition> tools, IModelProviderTurnExecutor? executor = null)
    {
        var descriptor = provider.RuntimeDescriptor;
        await using var runtime = new AgentRuntime(provider.Descriptor.ProviderId, descriptor.DisplayName, new AgentRuntimeOptions
        {
            StateRootPath = Path.Combine(_root, ".sessions"),
            Providers = [new AgentRuntimeProviderRegistration { Provider = descriptor, TurnExecutor = executor ?? provider.CreateTurnExecutor() }],
        });
        await using var session = await runtime.CreateSessionAsync(new AgentSessionCreateOptions
        {
            ProviderKey = descriptor.ProviderKey,
            Model = "gpt-6.2",
            WorkingDirectory = _root,
            Tools = tools,
            OnPermissionRequest = static (_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)),
        });
        await session.SendAsync(new AgentSendOptions { Input = AgentInput.Text("look up"), EnableUserInputTool = false }).WithinAsync(TestTime.Seconds(30));
    }

    public ValueTask DisposeAsync() => Runs.DisposeAsync();
}
