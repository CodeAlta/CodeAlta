using System.Net;
using System.Net.Sockets;
using CodeAlta.Desktop.Fleet;
using CodeAlta.Desktop.Rpc;
using CodeAlta.Desktop.SessionHosts;
using CodeAlta.Fleet.Client;
using CodeAlta.Fleet.Identity;
using CodeAlta.Fleet.NodeApi;
using CodeAlta.Fleet.Protocol;

namespace CodeAlta.Desktop.Tests;

/// <summary>
/// Plugins on the page of a machine (#720): listing, enabling/disabling, building, reloading and refreshing plugins
/// through <c>control.plugins.*</c> on a paired node.
/// </summary>
[TestClass]
public sealed class MachinePluginsTests
{
    private static readonly TimeSpan Patience = TestTime.Seconds(30);

    private static readonly RemoteSessionHostOptions Quick = new()
    {
        MinimumBackoff = TestTime.Milliseconds(50),
        MaximumBackoff = TestTime.Milliseconds(200),
        ListInterval = TestTime.Milliseconds(200),
    };

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Manager_ListsTogglesBuildsReloadsAndRefreshesPlugins_AndValidatesInputs()
    {
        var token = TestContext.CancellationToken;
        var plugins = new RecordingPlugins();
        await using var fixture = await FleetNodeFixture.StartAsync(token, null, null, null, false, null, null, plugins: plugins);
        await using var manager = await PairAsync(fixture, "first", manages: true, token);
        var machine = manager.Fleet.Hosts.Single().MachineId!;

        var listed = await manager.Service.PluginsAsync(new MachineRequest(manager.Epoch, machine), token);
        Assert.AreEqual("ok", listed.Status, listed.Message);
        Assert.IsTrue(listed.Started);
        Assert.AreEqual(2, listed.Plugins.Length);
        var notes = listed.Plugins.Single(static plugin => plugin.Id == "notes");
        Assert.AreEqual("failed", notes.State);
        Assert.AreEqual(1, notes.Errors.Length);

        var built = await manager.Service.BuildPluginAsync(new MachinePluginBuildRequest(manager.Epoch, machine, "notes", Force: true), token);
        Assert.AreEqual("ok", built.Status, built.Message);
        Assert.AreEqual("built", built.Change);

        var reloaded = await manager.Service.ReloadPluginAsync(new MachinePluginBuildRequest(manager.Epoch, machine, "notes", Force: false), token);
        Assert.AreEqual("ok", reloaded.Status, reloaded.Message);
        Assert.AreEqual("reloaded", reloaded.Change);
        Assert.AreEqual("running", reloaded.Plugin?.State);

        var toggled = await manager.Service.SetPluginEnabledAsync(new MachinePluginEnableRequest(manager.Epoch, machine, "git", Enabled: false), token);
        Assert.AreEqual("ok", toggled.Status, toggled.Message);
        Assert.AreEqual("stopped", toggled.Change);
        Assert.IsFalse(toggled.Plugin?.Enabled);

        var refreshed = await manager.Service.RefreshPluginsAsync(new MachineRequest(manager.Epoch, machine), token);
        Assert.AreEqual("ok", refreshed.Status, refreshed.Message);
        Assert.AreEqual(2, refreshed.Unchanged);

        // Invalid inputs never reach the machine.
        var callCount = plugins.Calls.Count;
        Assert.AreEqual("invalid_request", (await manager.Service.SetPluginEnabledAsync(new MachinePluginEnableRequest(manager.Epoch, machine, "../bad", true), token)).Status);
        Assert.AreEqual("stale_epoch", (await manager.Service.BuildPluginAsync(new MachinePluginBuildRequest(Guid.NewGuid().ToString("D"), machine, "notes", false), token)).Status);
        Assert.AreEqual("not_found", (await manager.Service.ReloadPluginAsync(new MachinePluginBuildRequest(manager.Epoch, "unknown", "notes", false), token)).Status);
        Assert.AreEqual(callCount, plugins.Calls.Count);

        // Node error codes pass through cleanly.
        plugins.ThrowOnNext = new FleetException(FleetNodeErrorCodes.PluginRunning, null, "Running provider sessions.");
        var running = await manager.Service.ReloadPluginAsync(new MachinePluginBuildRequest(manager.Epoch, machine, "notes", false), token);
        Assert.AreEqual(FleetNodeErrorCodes.PluginRunning, running.Status);
        StringAssert.Contains(running.Message, "Running provider sessions");
    }

    [TestMethod]
    public async Task NonManagerIsRefused_AndNodeWithoutPluginsReportsUnavailable()
    {
        var token = TestContext.CancellationToken;
        await using (var fixture = await FleetNodeFixture.StartAsync(token, null, null, null, false, null, null, plugins: new RecordingPlugins()))
        {
            await using var viewer = await PairAsync(fixture, "viewer", manages: false, token);
            var machine = viewer.Fleet.Hosts.Single().MachineId!;
            Assert.AreEqual("not_manager", (await viewer.Service.PluginsAsync(new MachineRequest(viewer.Epoch, machine), token)).Status);
            Assert.AreEqual("not_manager", (await viewer.Service.SetPluginEnabledAsync(new MachinePluginEnableRequest(viewer.Epoch, machine, "notes", false), token)).Status);
            Assert.AreEqual("not_manager", (await viewer.Service.ReloadPluginAsync(new MachinePluginBuildRequest(viewer.Epoch, machine, "notes", false), token)).Status);
            Assert.AreEqual("not_manager", (await viewer.Service.RefreshPluginsAsync(new MachineRequest(viewer.Epoch, machine), token)).Status);
        }

        await using (var plain = await FleetNodeFixture.StartAsync(token))
        {
            await using var manager = await PairAsync(plain, "first", manages: true, token);
            var machine = manager.Fleet.Hosts.Single().MachineId!;
            var unavailable = await manager.Service.PluginsAsync(new MachineRequest(manager.Epoch, machine), token);
            Assert.AreEqual(FleetNodeErrorCodes.PluginsUnavailable, unavailable.Status);
        }
    }

    [TestMethod]
    public async Task RelayedManagersCanOnlyListPluginsEvenWhenAlsoPaired()
    {
        var token = TestContext.CancellationToken;
        var plugins = new RecordingPlugins();
        await using var fixture = await FleetNodeFixture.StartAsync(token, null, null, null, false, null, null, plugins: plugins);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var connection = new TcpClient();
        var connect = connection.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, token).AsTask();
        using var accepted = await listener.AcceptTcpClientAsync(token);
        await connect;
        var identity = fixture.ViewerIdentity;
        _ = fixture.Service.ServeRelayedAsync(accepted.GetStream(), new ManagerTrust(identity), token);
        await using var client = await FleetNodeClient.ConnectAsync(connection.GetStream(), fixture.NodeIdentity.Fingerprint, identity, token);
        await CheckReadOnlyAsync();
        var (offer, _) = fixture.Service.Pairing.CreateOffer("test-node", fixture.Addresses, TestTime.Minutes(1), true);
        await FleetNodeClient.PairAsync(offer, identity, "manager", fixture.ViewerMachines, token);
        await CheckReadOnlyAsync();
        CollectionAssert.AreEqual(new[] { "list", "list" }, plugins.Calls);

        async Task CheckReadOnlyAsync()
        {
            Assert.IsTrue((await client.ListPluginsAsync(token)).Started);
            foreach (var action in new Func<Task>[]
            {
                () => client.SetPluginEnabledAsync("git", false, token),
                () => client.BuildPluginAsync("notes", false, token),
                () => client.ReloadPluginAsync("notes", false, token),
                () => client.RefreshPluginsAsync(token),
            })
                Assert.AreEqual(FleetErrorCodes.Forbidden, (await Assert.ThrowsExactlyAsync<FleetException>(action)).Error.Code);
        }
    }

    private sealed class ManagerTrust(DeviceIdentity identity) : IDeviceTrustPolicy
    {
        public TrustedDevice? FindTrusted(DeviceFingerprint fingerprint) => fingerprint == identity.Fingerprint
            ? new TrustedDevice(identity.DeviceId, "manager", fingerprint, DevicePermissions.Manage, DateTimeOffset.UnixEpoch, null)
            : null;

        public bool IsRevoked(DeviceFingerprint fingerprint) => false;
    }

    private static async Task<PairedComputer> PairAsync(FleetNodeFixture fixture, string name, bool manages, CancellationToken cancellationToken)
    {
        var registry = new SessionHostRegistry(new SessionHostRegistryTests.RecordingSessionHost(null));
        var fleet = new DesktopFleet(Path.Combine(fixture.Root, name + "-fleet"), registry.TakeMembership(), name,
            static (machine, identity) => new RemoteSessionHost(machine, cancellation => FleetNodeClient.ConnectAsync(machine, identity, cancellation), Quick,
                localDeviceId: identity.DeviceId));
        var machine = await fleet.PairAsync(fixture.CreatePairingLink(manages), cancellationToken);
        var host = fleet.Find(machine.DeviceId)!;
        var deadline = DateTime.UtcNow + Patience;
        while (host.State != RemoteMachineState.Online)
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"{name} never saw the machine online.");
            await Task.Delay(50, cancellationToken);
        }

        var epoch = Guid.NewGuid().ToString("D");
        return new PairedComputer(fleet, new MachinesService(fleet, epoch), epoch);
    }

    private sealed record PairedComputer(DesktopFleet Fleet, MachinesService Service, string Epoch) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Fleet.DisposeAsync();
    }

    private sealed class RecordingPlugins : IFleetNodePlugins
    {
        private FleetPluginInfo _notes = new("notes", "Notes", "Keeps notes.", "local", "global", true, "failed", CanBuild: true, CanToggle: true)
        {
            Path = "/home/me/.alta/plugins/notes",
            SourceChanged = true,
            Detail = "plugin.cs(5,1): error CS1002: ; expected",
            Errors = ["plugin.cs(5,1): error CS1002: ; expected"],
        };

        private FleetPluginInfo _git = new("git", "Git", "Git CLIs.", "builtin", "builtin", true, "running", CanBuild: false, CanToggle: true);

        public List<string> Calls { get; } = [];

        public Exception? ThrowOnNext { get; set; }

        private void CheckThrow()
        {
            if (ThrowOnNext is { } ex)
            {
                ThrowOnNext = null;
                throw ex;
            }
        }

        public Task<FleetPluginList> ListAsync(CancellationToken cancellationToken)
        {
            CheckThrow();
            Calls.Add("list");
            return Task.FromResult(new FleetPluginList(true, "/home/me/.alta/plugins", [_notes, _git]));
        }

        public Task<FleetPluginChangeResult> SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken)
        {
            CheckThrow();
            Calls.Add($"enable:{id}:{enabled}");
            if (id == "git")
            {
                _git = _git with { Enabled = enabled, State = enabled ? "running" : "disabled" };
                return Task.FromResult(new FleetPluginChangeResult(enabled ? "started" : "stopped", _git));
            }

            _notes = _notes with { Enabled = enabled, State = enabled ? "running" : "disabled", CanBuild = enabled };
            return Task.FromResult(new FleetPluginChangeResult(enabled ? "started" : "stopped", _notes));
        }

        public Task<FleetPluginChangeResult> BuildAsync(string id, bool force, CancellationToken cancellationToken)
        {
            CheckThrow();
            Calls.Add($"build:{id}:{force}");
            return Task.FromResult(new FleetPluginChangeResult("built", _notes));
        }

        public Task<FleetPluginChangeResult> ReloadAsync(string id, bool force, CancellationToken cancellationToken)
        {
            CheckThrow();
            Calls.Add($"reload:{id}:{force}");
            _notes = _notes with { State = "running", SourceChanged = false, Detail = null, Errors = null };
            return Task.FromResult(new FleetPluginChangeResult("reloaded", _notes));
        }

        public Task<FleetPluginRefreshResult> RefreshAsync(CancellationToken cancellationToken)
        {
            CheckThrow();
            Calls.Add("refresh");
            return Task.FromResult(new FleetPluginRefreshResult([], 2));
        }
    }
}
