using System.Net;
using System.Net.NetworkInformation;
using CodeAlta.Fleet.Channels;
using CodeAlta.Fleet.Identity;

namespace CodeAlta.Node.Tests;

public sealed partial class NodeClientCommandTests
{
    private static readonly FleetListenNetwork Lan = new("eth0", "eth0", NetworkInterfaceType.Ethernet, [IPAddress.Parse("192.168.1.5")]);
    private static readonly FleetListenNetwork Vpn = new("wg0", "wg0", NetworkInterfaceType.Unknown, [IPAddress.Parse("10.8.0.2")]);

    [TestMethod]
    public async Task pair_on_a_vpn_lists_its_address_first()
    {
        using var root = new NodeTestRoot();
        await RunListeningOnAllAsync(root, () => [Lan, Vpn], async () =>
            CollectionAssert.AreEqual(new[] { "10.8.0.2", "box", "192.168.1.5", "127.0.0.1" }, await ReadPairingHostsAsync(root)));
    }

    [TestMethod]
    public async Task pair_after_a_vpn_connected_names_it()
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
