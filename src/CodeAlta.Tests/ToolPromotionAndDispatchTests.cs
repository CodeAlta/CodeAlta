using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;
using CodeAlta.Agent.Runtime.Tools;
using CodeAlta.LiveTool;
using static CodeAlta.Tests.AgentToolDeferralTests;

namespace CodeAlta.Tests;

[TestClass]
public sealed class ToolPromotionAndDispatchTests
{
    [TestMethod]
    public void DiscoveryAndPromotion_OnlyChangeEligibleRegistrations()
    {
        var run = new AgentRunTools();
        var deferred = Tool("late", deferred: true);
        var direct = Tool("ready");
        var hidden = Tool("hidden", deferred: true);
        run.Add([deferred, direct]);
        CollectionAssert.AreEqual(new[] { "hidden" }, run.AddScriptTools([hidden, deferred, direct, hidden]).ToArray());
        Assert.IsNull(run.TakeLoaded());
        Assert.IsTrue(run.Contains("hidden"));
        Assert.IsFalse(run.IsDirect("hidden"));
        Assert.IsFalse(run.IsDeferred("hidden"));
        Assert.IsTrue(run.IsDeferred("late"));
        Assert.IsFalse(run.IsDirect("late"));
        Assert.IsTrue(run.IsDirect("ready"));
        Assert.IsFalse(run.IsDirect("missing"));
        Assert.AreEqual(AgentToolExposure.Scripts, run.FindPending("hidden")!.Spec.Exposure);
        Assert.IsEmpty(run.Promote([hidden, deferred], static existing => existing.Group == "other"));
        CollectionAssert.AreEqual(new[] { "hidden", "late", "missing" },
            run.Promote([hidden, deferred, Tool("missing"), direct], static existing => existing.Group == "mcp").ToArray());
        Assert.IsEmpty(run.GetDeferredTools());
        Assert.IsTrue(run.IsDirect("hidden"));
        Assert.IsTrue(run.IsDirect("late"));
        Assert.IsEmpty(run.AddScriptTools([hidden]));
        Assert.IsEmpty(run.Promote([deferred]));
        var updates = run.Take()!;
        Assert.HasCount(4, updates);
        Assert.IsTrue(updates.All(static tool => tool.Spec.Exposure == AgentToolExposure.Direct && !tool.Spec.Deferred));
        run.KeepLoaded(["mcp:fixture/late"]);
        Assert.AreEqual("mcp:fixture/late", run.TakeLoaded()!.Single());
    }

    [TestMethod]
    public void Promotion_RespectsTheRegisteredAliasAndOwner()
    {
        var prefix = new string('a', 64);
        var owner = Guid.NewGuid();
        var deferred = Tool(prefix + "original", deferred: true);
        var owned = deferred with { PluginOwner = owner };
        var map = AgentToolBridge.CreateDefinitionMap([owned, Tool(prefix + "second"), Tool("foreign", deferred: true)]);
        var run = new AgentRunTools(map, static (token, tool) => tool with { PluginOwner = token }, static name => name == "disabled");
        var plugin = run.ForPlugin(owner)!;
        Assert.IsTrue(run.IsDeferred(prefix));
        Assert.IsTrue(run.IsDirect(prefix[..62] + "_2"));
        Assert.IsEmpty(plugin.Promote([Tool("foreign"), Tool(prefix + "otherGroup"), Tool("disabled")]));
        Assert.IsEmpty(plugin.Set([Tool("foreign")]));
        Assert.IsEmpty(run.ForPlugin(Guid.NewGuid())!.Promote([deferred]));
        Assert.IsNull(plugin.ForPlugin(Guid.NewGuid()));
        Assert.IsEmpty(plugin.AddScriptTools([deferred, Tool("disabled")]));
        Assert.IsFalse(run.Contains("disabled"));
        Assert.IsNull(run.FindPending("disabled"));
        Assert.HasCount(1, plugin.Promote([deferred]));
        Assert.IsTrue(run.IsDirect(prefix));
        Assert.IsTrue(run.IsDeferred("foreign"));
        Assert.AreEqual(owner, run.Take()!.Single().PluginOwner);
    }

    [TestMethod]
    public async Task IndexedSearch_NeverReportsScriptToolsAsAlreadyLoaded()
    {
        var search = AgentToolSearch.Create(static (_, _) => ValueTask.FromResult<IReadOnlyList<AgentToolSearchHit>>([new("hidden", "Symbol lookup")]));
        var run = new AgentRunTools();
        run.AddScriptTools([Tool("hidden")]);
        var result = await search.Handler(new AgentToolInvocation(new ModelProviderId("test"), "session", "query", search.Spec.Name,
            JsonSerializer.SerializeToElement(new { query = "symbol" })) { RunTools = run }, default);
        Assert.DoesNotContain("hidden", result.Items.OfType<AgentToolResultItem.Text>().Single().Value);
    }

    [TestMethod]
    public async Task HeadlessSearch_FindsDeferredToolsFromTheRunAlone()
    {
        var dispatcher = new AltaCommandDispatcher(new AltaCommandRegistry(), new AltaServiceCollection());
        var tools = HeadlessAltaTools.CreateSessionTools(dispatcher, null)(new("session", null, Environment.CurrentDirectory, "test"));
        var search = tools.Single(static tool => tool.Spec.SearchesDeferredTools);
        var run = new AgentRunTools();
        run.Add([Tool("lookup", deferred: true, "Search symbol definitions")]);
        var result = await search.Handler(new AgentToolInvocation(new ModelProviderId("test"), "session", "query", search.Spec.Name,
            JsonSerializer.SerializeToElement(new { query = "symbol" })) { RunTools = run }, default);
        Assert.AreEqual("lookup", result.Items.OfType<AgentToolResultItem.ToolReference>().Single().ToolName);
    }
}

public sealed partial class AgentSessionTests
{
    [TestMethod]
    public async Task ScriptOnlyTools_RejectDirectCallsAndStayOutOfSuggestions_ButWorkInScripts()
    {
        using var temp = TestTempDirectory.Create();
        var invocations = 0;
        var hidden = new AgentToolDefinition(
            new AgentToolSpec("hidden_probe", "Scripts only", Json("{}")) { Exposure = AgentToolExposure.Scripts },
            (_, _) =>
            {
                invocations++;
                return Task.FromResult(new AgentToolResult(true, [new AgentToolResultItem.Text("nested")]));
            });
        var script = ScriptTool((tools, token) => tools.InvokeAsync(new AgentNestedToolCall("hidden_probe", Json("{}")), token));
        var (session, results) = await StartHookedSessionAsync(temp, new RecordingInterceptor(),
            [.. ToolCall("1", "hidden_probe", "{}"), .. ToolCall("2", "unknown", "{}"),
             .. ToolCall("3", "deferred_probe", "{}"), .. ToolCall("4", "script", "{}")],
            tools: [hidden, AgentToolDeferralTests.Tool("deferred_probe", deferred: true), script]);
        await using (session)
        {
            await session.SendAsync(new() { Input = AgentInput.Text("Call tools") });
        }

        Assert.IsFalse(results[0].Success);
        StringAssert.Contains(results[0].Error, "exec");
        Assert.DoesNotContain("hidden_probe", results[1].Error!);
        StringAssert.Contains(results[1].Error, "deferred_probe");
        Assert.IsTrue(results[2].Success);
        Assert.IsTrue(results[3].Success);
        Assert.AreEqual(1, invocations);
    }
}
