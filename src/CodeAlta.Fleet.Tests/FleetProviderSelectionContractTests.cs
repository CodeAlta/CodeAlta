using System.Text.Json;
using CodeAlta.Fleet.NodeApi;

namespace CodeAlta.Fleet.Tests;

/// <summary>The wire contracts of <c>sessions.provider.choices</c> and <c>sessions.provider.select</c>, across versions.</summary>
[TestClass]
public sealed class FleetProviderSelectionContractTests
{
    private static readonly Guid Runtime = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

    [TestMethod]
    public void ProviderChoices_RoundTripsWithOptionalProviderType()
    {
        var choices = new FleetSessionProviderChoices("ok", "s1", Runtime, 2, "claude", "42",
        [
            new FleetSessionProviderChoice("claude", "Claude Workstation") { Type = "claude-code" },
            new FleetSessionProviderChoice("local", "Local LLM"),
        ]);

        var json = JsonSerializer.Serialize(choices, FleetNodeJsonContext.Default.FleetSessionProviderChoices);
        var read = JsonSerializer.Deserialize(json, FleetNodeJsonContext.Default.FleetSessionProviderChoices);

        StringAssert.Contains(json, "\"type\":\"claude-code\"");
        Assert.IsNotNull(read);
        Assert.AreEqual(("ok", "s1", Runtime, 2L, "claude", "42"),
            (read.Status, read.SessionId, read.RuntimeInstanceId, read.AttachmentGeneration, read.ProviderKey, read.Revision));
        Assert.AreEqual(2, read.Providers.Count);
        Assert.AreEqual(("claude", "Claude Workstation", "claude-code"), (read.Providers[0].Key, read.Providers[0].Name, read.Providers[0].Type));
        Assert.AreEqual(("local", "Local LLM", null), (read.Providers[1].Key, read.Providers[1].Name, read.Providers[1].Type));
    }

    [TestMethod]
    public void ProviderChoices_OfANewerNode_IgnoresUnknownMembers()
    {
        var json = $$$"""
            {"status":"ok","sessionId":"s1","runtimeInstanceId":"{{{Runtime}}}","attachmentGeneration":null,"providerKey":"openai","revision":"7",
             "providers":[{"key":"openai","name":"OpenAI","futureFlag":true}],"extra":{"a":1}}
            """;

        var read = JsonSerializer.Deserialize(json, FleetNodeJsonContext.Default.FleetSessionProviderChoices);

        Assert.IsNotNull(read);
        Assert.AreEqual(("ok", "openai", "7"), (read.Status, read.ProviderKey, read.Revision));
        Assert.IsNull(read.AttachmentGeneration);
        Assert.AreEqual(("openai", "OpenAI", null), (read.Providers[0].Key, read.Providers[0].Name, read.Providers[0].Type));
    }

    [TestMethod]
    public void SelectProvider_ParamsAndResult_RoundTrip()
    {
        var request = new FleetSelectProviderParams("s1", Runtime, 3, "openai", "99", "anthropic");
        var requestJson = JsonSerializer.Serialize(request, FleetNodeJsonContext.Default.FleetSelectProviderParams);
        var requestRead = JsonSerializer.Deserialize(requestJson, FleetNodeJsonContext.Default.FleetSelectProviderParams);
        Assert.AreEqual(request, requestRead);

        var result = new FleetSelectProviderResult("ok");
        var resultJson = JsonSerializer.Serialize(result, FleetNodeJsonContext.Default.FleetSelectProviderResult);
        var resultRead = JsonSerializer.Deserialize(resultJson, FleetNodeJsonContext.Default.FleetSelectProviderResult);
        Assert.AreEqual(result, resultRead);
    }
}
