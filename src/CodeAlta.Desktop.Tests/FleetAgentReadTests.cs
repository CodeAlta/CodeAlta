using CodeAlta.Fleet.Client;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;
using CodeAlta.Orchestration.Runtime;
using CodeAlta.Sandbox;

namespace CodeAlta.Desktop.Tests;

[TestClass]
public sealed class FleetAgentReadTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task NodeChecksAgentSpaceAndCurrentSandbox_BeforeReadsAndTakeBacks()
    {
        var token = TestContext.CancellationToken;
        await using var fixture = await FleetNodeFixture.StartWithReadsAsync(token);
        var machine = await fixture.PairViewerAsync(token);
        await using var client = await FleetNodeClient.ConnectAsync(machine, fixture.ViewerIdentity, token);
        var provider = fixture.Host.ModelProviderRegistry.ListProviders().Single(static provider => provider.IsEnabled);
        var session = await fixture.Host.Commands.CreateDraftSessionAsync(null, provider, "An unsandboxed session");
        var read = new FleetSessionReadParams("session.status", session.SessionId);
        var free = new FleetAgentReadScope("default", new FleetAgentFloor(SessionPermissionModes.Bypass, null, null));
        var confinement = FleetSandboxFloors.ToWire(SandboxConfinement.Of(SandboxProfiles.Resolve(SandboxProfiles.Workspace, [])));
        var confined = free with { Floor = free.Floor with { Sandbox = confinement.Profile, Confinement = confinement } };

        Assert.AreEqual(0, (await client.ReadSessionAsync(read, token)).ExitCode, "The device itself may read it.");
        await RefusedAsync(read with { AgentScope = free }, FleetNodeErrorCodes.AgentSessionsOff);
        fixture.Service.AgentSessions.WritePolicy(new FleetAgentPolicyInfo(["default", "other"]));
        Assert.AreEqual(0, (await client.ReadSessionAsync(read with { AgentScope = free }, token)).ExitCode);
        foreach (var command in new[] { read, new FleetSessionReadParams("session.unqueue", session.SessionId) { Arguments = ["item"] } })
        {
            await RefusedAsync(command with { AgentScope = free with { SpaceId = "other" } }, FleetNodeErrorCodes.AgentRequestDenied);
            await RefusedAsync(command with { AgentScope = confined }, FleetNodeErrorCodes.AgentRequestDenied);
        }

        async Task RefusedAsync(FleetSessionReadParams request, string code)
        {
            var refusal = await Assert.ThrowsExactlyAsync<FleetException>(() => client.ReadSessionAsync(request, token));
            Assert.AreEqual(code, refusal.Error.Code, refusal.Message);
        }
    }
}
