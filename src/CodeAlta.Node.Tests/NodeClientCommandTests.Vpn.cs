using System.Net;
using System.Net.NetworkInformation;
using CodeAlta.Fleet.Channels;
using CodeAlta.Fleet.Identity;
using CodeAlta.Plugins.Abstractions;

namespace CodeAlta.Node.Tests;

public sealed partial class NodeClientCommandTests
{
    private static readonly FleetListenNetwork Lan = new("eth0", "eth0", NetworkInterfaceType.Ethernet, [IPAddress.Parse("192.168.1.5")]);
    private static readonly FleetListenNetwork Vpn = new("wg0", "wg0", NetworkInterfaceType.Unknown, [IPAddress.Parse("10.8.0.2")]);

    [TestMethod]
    public async Task PairOnAVpn_ListsItsAddressFirst()
    {
        using var root = new NodeTestRoot();
        await RunListeningOnAllAsync(root, () => [Lan, Vpn], async () =>
            CollectionAssert.AreEqual(new[] { "10.8.0.2", "box", "192.168.1.5", "127.0.0.1" }, await ReadPairingHostsAsync(root)));
    }

    [TestMethod]
    public async Task PairAfterAVpnConnected_NamesIt()
    {
        using var root = new NodeTestRoot();
        IReadOnlyList<FleetListenNetwork> networks = [Lan];
        await RunListeningOnAllAsync(root, () => Volatile.Read(ref networks), async () =>
        {
            CollectionAssert.AreEqual(new[] { "box", "192.168.1.5", "127.0.0.1" }, await ReadPairingHostsAsync(root));

            Volatile.Write(ref networks, [Lan, Vpn]);

            CollectionAssert.AreEqual(new[] { "10.8.0.2", "box", "192.168.1.5", "127.0.0.1" }, await ReadPairingHostsAsync(root));
        });
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PairingPrefersTailscaleRegardlessOfAdapterOrder(bool tailscaleFirst)
    {
        var endPoint = new IPEndPoint(IPAddress.Any, 2587);
        // macOS does not identify Tailscale in the adapter name.
        var tailscale = new FleetListenNetwork("utun4", "utun4", NetworkInterfaceType.Unknown, [IPAddress.Parse("100.64.0.7")]);
        var addresses = FleetListenAddresses.DescribeListener(endPoint, "box", tailscaleFirst ? [tailscale, Vpn, Lan] : [Lan, Vpn, tailscale]).Addresses;
        var network = new PairingNetwork(new("box.tail.example", [IPAddress.Parse("100.64.0.7"), IPAddress.Parse("fd7a::7")]));

        var preferred = await NodeFleet.DescribePairingAddressesAsync(endPoint, addresses, network, TestContext.CancellationToken);

        CollectionAssert.AreEqual(new[] { "box.tail.example:2587", "100.64.0.7:2587" }, preferred.Take(2).ToArray());
        Assert.AreEqual(1, preferred.Count(static address => address == "100.64.0.7:2587"));
        Assert.IsFalse(preferred.Contains("[fd7a::7]:2587"), "an IPv4 listener cannot offer IPv6");
        Assert.AreEqual(1, network.Reads);
        network.Presence = null;
        CollectionAssert.AreEqual(addresses.ToArray(),
            (await NodeFleet.DescribePairingAddressesAsync(endPoint, addresses, network, TestContext.CancellationToken)).ToArray(), "a disconnected network is not retained");
    }

    [TestMethod]
    public async Task PairingPrivateNetwork_UsesUsableIPv6OnlyOnDualStackListeners()
    {
        var network = new PairingNetwork(new("box.tail.example", [IPAddress.Parse("fe80::7"), IPAddress.Parse("fd7a::7")]));
        var addresses = new[] { "box:2587", "[fd00::2]:2587" };
        var preferred = await NodeFleet.DescribePairingAddressesAsync(new(IPAddress.IPv6Any, 2587), addresses, network, TestContext.CancellationToken);
        CollectionAssert.AreEqual(new[] { "box.tail.example:2587", "[fd7a::7]:2587", "box:2587", "[fd00::2]:2587" }, preferred.ToArray());
        CollectionAssert.AreEqual(addresses,
            (await NodeFleet.DescribePairingAddressesAsync(new(IPAddress.Any, 2587), addresses, network, TestContext.CancellationToken)).ToArray());
    }

    [TestMethod]
    [DataRow("127.0.0.1")]
    [DataRow("::1")]
    [DataRow("192.168.1.5")]
    public async Task PairingForABoundAddress_DoesNotAdvertiseOtherNetworks(string bound)
    {
        var endPoint = new IPEndPoint(IPAddress.Parse(bound), 2587);
        var addresses = FleetListenAddresses.Describe(endPoint);
        var network = new PairingNetwork(new("box.tail.example", [IPAddress.Parse("100.64.0.7")]));
        CollectionAssert.AreEqual(addresses.ToArray(),
            (await NodeFleet.DescribePairingAddressesAsync(endPoint, addresses, network, TestContext.CancellationToken)).ToArray());
        Assert.AreEqual(0, network.Reads);
    }

    private sealed class PairingNetwork(PrivateNetworkPresence? presence) : IPluginPrivateNetworkService, IPrivateNetworkProvider
    {
        public PrivateNetworkPresence? Presence { get; set; } = presence;
        public int Reads { get; private set; }
        public IReadOnlyList<IPrivateNetworkProvider> Providers => [this];
        public string Id => "tailscale";
        public string DisplayName => "Tailscale";
        public PrivateNetworkCapabilities Capabilities => PrivateNetworkCapabilities.Presence;

        public ValueTask<PrivateNetworkPresence?> FindThisComputerAsync(CancellationToken cancellationToken)
        {
            Reads++;
            return ValueTask.FromResult(Presence);
        }
    }

    private async Task RunListeningOnAllAsync(NodeTestRoot root, Func<IReadOnlyList<FleetListenNetwork>> networks, Func<Task> whileRunning)
    {
        var token = TestContext.CancellationToken;
        var started = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = new CapturingWriter();
        var node = new NodeApplication(new CapturingWriter(), error)
        {
            InitializeLogging = false,
            ConfigureHost = options => root.Isolate(options) with
            {
                DescribeListener = endPoint => FleetListenAddresses.DescribeListener(new IPEndPoint(IPAddress.Any, endPoint.Port), "box", networks()).Addresses,
            },
            Started = (_, stop) => started.TrySetResult(stop),
        };
        var running = node.RunAsync(["run", "--data-root", root.DataRoot, "--port", "0", "--name", "test-node"]);
        var stop = await started.Task.WithinAsync(Patience, token);
        try
        {
            await whileRunning();
        }
        finally
        {
            stop();
        }

        Assert.AreEqual(NodeExitCodes.Success, await running.WithinAsync(Patience, token), error.Text);
    }

    private async Task<string[]> ReadPairingHostsAsync(NodeTestRoot root)
    {
        var token = TestContext.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var output = new CapturingWriter();
        var error = new CapturingWriter();
        var client = new NodeApplication(output, error) { InitializeLogging = false, ClientStop = stop.Token, ServiceEnvironment = static () => null };
        var pairing = client.RunAsync(["pair", "--data-root", root.DataRoot, "--minutes", "1"]);
        var link = await WaitForAsync(() => output.Text.Contains("Waiting...", StringComparison.Ordinal) ? LinkPattern().Match(output.Text).Value : null, pairing, error, token);
        await stop.CancelAsync();
        await pairing.WithinAsync(Patience, token);
        return [.. PairingPayload.Parse(link, DateTimeOffset.UtcNow).Addresses.Select(static address => address[..address.LastIndexOf(':')])];
    }
}
