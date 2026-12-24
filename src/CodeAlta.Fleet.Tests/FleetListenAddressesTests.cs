using System.Net;
using System.Net.NetworkInformation;
using CodeAlta.Fleet.Channels;
using CodeAlta.Fleet.Identity;

namespace CodeAlta.Fleet.Tests;

[TestClass]
public sealed class FleetListenAddressesTests
{
    private static readonly IPEndPoint EveryNetwork = new(IPAddress.Any, 2587);

    [TestMethod]
    [DataRow("wg0", "wg0", NetworkInterfaceType.Unknown, "10.8.0.2")]
    [DataRow("OpenVPN Data Channel Offload", "OpenVPN Data Channel Offload", (NetworkInterfaceType)53, "10.8.0.2")]
    [DataRow("Ethernet 3", "TAP-Windows Adapter V9", NetworkInterfaceType.Ethernet, "10.8.0.2")]
    [DataRow("ipip1", "ipip1", NetworkInterfaceType.Tunnel, "10.8.0.2")]
    [DataRow("Office L2TP", "Office L2TP", NetworkInterfaceType.Ppp, "10.8.0.2")]
    [DataRow("Office L2TP", "Office L2TP", NetworkInterfaceType.Ppp, "172.31.0.2")]
    [DataRow("Office L2TP", "Office L2TP", NetworkInterfaceType.Ppp, "192.168.9.2")]
    public void vpn_address_comes_first(string name, string description, NetworkInterfaceType type, string address)
    {
        var described = FleetListenAddresses.DescribeListener(EveryNetwork, "desk",
            [Network("eth0", NetworkInterfaceType.Ethernet, "192.168.1.5"), new(name, description, type, [IPAddress.Parse(address)])]);

        CollectionAssert.AreEqual(new[] { $"{address}:2587", "desk:2587", "192.168.1.5:2587", "127.0.0.1:2587" }, described.Addresses.ToArray());
        Assert.IsTrue(described.OnVpn);
    }

    [TestMethod]
    [DataRow("eth1", NetworkInterfaceType.Ethernet, "10.8.0.2")]
    [DataRow("wlan0", NetworkInterfaceType.Wireless80211, "10.8.0.2")]
    [DataRow("docker0", NetworkInterfaceType.Ethernet, "172.17.0.1")]
    [DataRow("vEthernet (WSL)", NetworkInterfaceType.Ethernet, "172.20.0.1")]
    [DataRow("bridge100", NetworkInterfaceType.Unknown, "192.168.64.1")]
    [DataRow("flannel-wg", NetworkInterfaceType.Unknown, "10.42.0.1")]
    [DataRow("cilium_wg0", NetworkInterfaceType.Unknown, "10.42.0.1")]
    [DataRow("wireguard.cali", NetworkInterfaceType.Unknown, "10.42.0.1")]
    [DataRow("tunl0", NetworkInterfaceType.Tunnel, "10.42.0.1")]
    [DataRow("wwan0", NetworkInterfaceType.Unknown, "10.100.3.4")]
    [DataRow("ppp0", NetworkInterfaceType.Ppp, "203.0.113.9")]
    public void lan_container_and_vm_adapters_never_lead(string name, NetworkInterfaceType type, string address)
    {
        var described = FleetListenAddresses.DescribeListener(EveryNetwork, "desk", [Network(name, type, address)]);

        CollectionAssert.AreEqual(new[] { "desk:2587", $"{address}:2587", "127.0.0.1:2587" }, described.Addresses.ToArray());
        Assert.IsFalse(described.OnVpn);
    }

    [TestMethod]
    [DataRow("127.0.0.1", "127.0.0.1:2587")]
    [DataRow("::ffff:127.0.0.1", "127.0.0.1:2587")]
    [DataRow("::1", "[::1]:2587")]
    [DataRow("192.168.1.5", "192.168.1.5:2587")]
    public void loopback_listener_names_no_vpn(string bound, string expected)
    {
        var described = FleetListenAddresses.DescribeListener(new IPEndPoint(IPAddress.Parse(bound), 2587), "desk",
            [Network("wg0", NetworkInterfaceType.Unknown, "10.8.0.2")]);

        CollectionAssert.AreEqual(new[] { expected }, described.Addresses.ToArray());
        Assert.IsFalse(described.OnVpn);
    }

    [TestMethod]
    public void ipv6_addresses_are_listed_for_an_ipv6_listener_only_and_never_lead()
    {
        FleetListenNetwork[] networks = [Network("wg0", NetworkInterfaceType.Unknown, "fe80::1", "fd00::2")];

        var ipv6 = FleetListenAddresses.DescribeListener(new IPEndPoint(IPAddress.IPv6Any, 2587), "desk", networks);
        var ipv4 = FleetListenAddresses.DescribeListener(EveryNetwork, "desk", networks);

        CollectionAssert.AreEqual(new[] { "desk:2587", "[fd00::2]:2587", "127.0.0.1:2587" }, ipv6.Addresses.ToArray());
        Assert.IsFalse(ipv6.OnVpn);
        CollectionAssert.AreEqual(new[] { "desk:2587", "127.0.0.1:2587" }, ipv4.Addresses.ToArray());
    }

    [TestMethod]
    public void only_addresses_valid_for_a_pairing_link_are_named_up_to_its_limit()
    {
        var many = Enumerable.Range(1, PairingPayload.MaxAddresses + 1).Select(static last => $"192.168.1.{last}").ToArray();

        var described = FleetListenAddresses.DescribeListener(EveryNetwork, "not a host", [Network("eth0", NetworkInterfaceType.Ethernet, many)]);

        CollectionAssert.AreEqual(many.Take(PairingPayload.MaxAddresses).Select(static address => $"{address}:2587").ToArray(), described.Addresses.ToArray());
    }

    [TestMethod]
    public void this_machine_is_named_among_the_addresses_of_its_real_networks()
    {
        CollectionAssert.Contains(FleetListenAddresses.Describe(EveryNetwork).ToArray(), $"{Dns.GetHostName()}:2587");
        Assert.ThrowsExactly<ArgumentNullException>(() => FleetListenAddresses.DescribeListener(null!));
    }

    private static FleetListenNetwork Network(string name, NetworkInterfaceType type, params string[] addresses)
        => new(name, name, type, [.. addresses.Select(IPAddress.Parse)]);
}
