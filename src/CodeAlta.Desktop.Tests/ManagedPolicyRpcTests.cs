using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Hosting;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class ManagedPolicyRpcTests
{
    [TestMethod]
    public void Project_SendsUntruncatedDetailsOnlyForTheRequestedProvider()
    {
        var keys = Enumerable.Range(0, 40).Select(i => new string('x', 129) + i).ToArray();
        var policy = new ManagedPolicy { SandboxRequired = true, ManagedKeys = keys };
        var work = new CopilotPolicySnapshot("work", "github.com", "me", ["server"], DateTimeOffset.UtcNow, "ready", true, false,
            keys, [.. keys.Select(key => new CopilotPolicyEntry(key, "false", null, false))]);
        var status = new CopilotManagedPolicyStatus("ready") { Snapshots = [work, work with { ProviderKey = "other", Account = "another" }] };
        Assert.IsNull(ManagedPolicyService.Project(policy, status).Copilot!.Details);
        var response = ManagedPolicyService.Project(policy, status, "work");
        var contract = DesktopJsonContext.Default.ManagedPolicyResponse;
        var roundTrip = JsonSerializer.Deserialize(JsonSerializer.Serialize(response, contract), contract)!;
        Assert.IsTrue(roundTrip.SandboxRequired);
        Assert.HasCount(keys.Length, roundTrip.ManagedKeys);
        var details = roundTrip.Copilot!.Details!;
        Assert.AreEqual("me", details.Account);
        Assert.HasCount(keys.Length, details.Entries);
        Assert.AreEqual("false", details.Entries.Last().Json);
        Assert.IsFalse(details.Entries.Last().Enforced);
    }
}
