using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.OpenAI;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Tests;

/// <summary>
/// Set CODEALTA_TEST_CODEX_SUBSCRIPTION_ROOT and CODEALTA_TEST_CODEX_MODEL to select a signed-in
/// state root and an exact model id. CODEALTA_TEST_CODEX_PERSISTENT=catalog only lists models;
/// "turn" also permits one inference. The subscription does not accept max_output_tokens.
/// </summary>
[TestClass]
public sealed class CodexPersistentLiveProbeTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Live_Persistent_IsAdvertisedAndAccepted()
    {
        var mode = Environment.GetEnvironmentVariable("CODEALTA_TEST_CODEX_PERSISTENT");
        var root = Environment.GetEnvironmentVariable("CODEALTA_TEST_CODEX_SUBSCRIPTION_ROOT");
        var modelId = Environment.GetEnvironmentVariable("CODEALTA_TEST_CODEX_MODEL");
        if (mode is not ("catalog" or "turn") || string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(modelId))
        {
            Assert.Inconclusive("Set the Codex subscription root, exact model and CODEALTA_TEST_CODEX_PERSISTENT=catalog or turn.");
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TestTime.Seconds(30));
        using var http = new HttpClient(new ProbeHandler(mode == "turn"));
        var options = new OpenAIProviderOptions
        {
            ProviderKey = "codex",
            StateRootPath = root,
            CodexSubscriptionHttpClient = http,
            CodexSubscription = new OpenAICodexSubscriptionOptions
            {
                Experimental = true,
                ModelDiscovery = "codex_endpoint",
                ResponseTransport = "http",
                WebSearch = OpenAICodexWebSearchMode.Disabled,
            },
        };
        var provider = new ModelProviderRuntimeDescriptor
        {
            ProtocolFamily = "codex",
            ProviderKey = "codex",
            DisplayName = "Codex",
            TransportKind = AgentTransportKind.OpenAIResponses,
        };
        var models = await OpenAIProviderSdkFactory.ListModelsAsync(options, provider, timeout.Token);
        var model = models.SingleOrDefault(item => item.Id == modelId);
        Assert.IsNotNull(model, "The selected model is not in the live catalog.");
        Assert.IsTrue(model.SupportedReasoningEfforts?.Contains(AgentReasoningEffort.Persistent) == true,
            "The selected model does not advertise persistent.");
        if (mode == "catalog") return;

        var request = new AgentTurnRequest
        {
            Provider = provider,
            ProviderId = new ModelProviderId("codex"),
            SessionId = "persistent-probe",
            RunId = new AgentRunId("probe"),
            ModelId = model.Id,
            ModelInfo = model,
            ReasoningEffort = AgentReasoningEffort.Persistent,
            OmitReasoningSummaries = true,
            SystemMessage = "Give only the requested word.",
            Conversation = [new AgentConversationMessage(AgentConversationRole.User, [new AgentMessagePart.Text("Reply only: OK")])],
            Tools = [],
            State = new AgentSessionState { SessionId = "persistent-probe", ProtocolFamily = "codex", ProviderKey = "codex", UpdatedAt = DateTimeOffset.UtcNow },
        };
        var response = await new OpenAIResponsesTurnExecutor(options).ExecuteTurnAsync(request, static (_, _) => ValueTask.CompletedTask, timeout.Token);
        var answer = string.Concat(response.AssistantMessage.Parts.OfType<AgentMessagePart.Text>().Select(part => part.Value));
        Assert.AreEqual("OK", answer.Trim());
    }

    // Reject retries before they reach the network, including a replay after an authentication refresh.
    private sealed class ProbeHandler(bool allowTurn) : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
    {
        private int _remaining = allowTurn ? 1 : 0;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get)
            {
                Assert.AreEqual(HttpMethod.Post, request.Method);
                Assert.IsTrue(Interlocked.Decrement(ref _remaining) >= 0, "Inference budget exhausted.");
                using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
                Assert.AreEqual("disabled", body.RootElement.GetProperty("reasoning").GetProperty("effort").GetString());
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }
}
