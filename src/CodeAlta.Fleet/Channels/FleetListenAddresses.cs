using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using CodeAlta.Fleet.Identity;

namespace CodeAlta.Fleet.Channels;

/// <summary>
/// The addresses a pairing link names for a listener of direct channels: those another computer can reach, the address of a
/// connected VPN first, then this machine's name and its other addresses, then loopback for the owner's local control. A node
/// (<c>altanode</c>) and a desktop that other computers pair with describe their listener the same way.
/// </summary>
public static class FleetListenAddresses
{
    // @law: a VPN has a name of its owner's choice, so the adapters that look like one are named: macOS VM bridges, the tunnels of container networks, mobile broadband.
    private static readonly string[] NotVpnNames = ["bridge", "flannel", "cilium", "wireguard.cali", "tunl", "ww"];

    private static readonly IPNetwork[] PrivateNetworks = [IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16"), IPNetwork.Parse("fc00::/7")];

    // @law: IF_TYPE_PROP_VIRTUAL, which .NET does not name: the adapters of WireGuard and OpenVPN on Windows.
    private const NetworkInterfaceType WindowsVirtualAdapter = (NetworkInterfaceType)53;

    /// <summary>
    /// Describes where a listener is reached: loopback when it listens there; otherwise its address on a connected VPN, this
    /// machine's name and its addresses on the networks that are up, then loopback.
    /// </summary>
    /// <param name="endPoint">The end point the listener is bound to.</param>
    /// <returns>The addresses as <c>host:port</c>, valid for a pairing link, at most <see cref="PairingPayload.MaxAddresses"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endPoint"/> is null.</exception>
    public static IReadOnlyList<string> Describe(IPEndPoint endPoint) => DescribeListener(endPoint).Addresses;

    /// <summary>Describes where a listener is reached, as <see cref="Describe"/> does, and whether a connected VPN comes first.</summary>
    /// <param name="endPoint">The end point the listener is bound to.</param>
    /// <returns>The addresses, and whether the first is on a VPN; never so for a listener bound to one address.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endPoint"/> is null.</exception>
    public static FleetListenerDescription DescribeListener(IPEndPoint endPoint)
    {
        ArgumentNullException.ThrowIfNull(endPoint);
        return DescribeListener(endPoint, Dns.GetHostName(), ReadNetworks());
    }

    internal static FleetListenerDescription DescribeListener(IPEndPoint endPoint, string host, IReadOnlyList<FleetListenNetwork> networks)
    {
        var port = endPoint.Port;
        var bound = endPoint.Address.IsIPv4MappedToIPv6 ? endPoint.Address.MapToIPv4() : endPoint.Address;
        if (!bound.Equals(IPAddress.Any) && !bound.Equals(IPAddress.IPv6Any)) return new(Valid([FleetDirectConnector.Format(bound, port)]), false);

        bool Usable(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork
            || bound.Equals(IPAddress.IPv6Any) && address.AddressFamily == AddressFamily.InterNetworkV6 && !address.IsIPv6LinkLocal;
        var vpn = networks.Where(IsVpn).SelectMany(static network => network.Addresses)
            .Where(Usable)
            .Select(address => FleetDirectConnector.Format(address, port)).ToArray();
        var others = networks.SelectMany(static network => network.Addresses)
            .Where(Usable)
            .Select(address => FleetDirectConnector.Format(address, port));
        return new(Valid([.. vpn, $"{host}:{port}", .. others, FleetDirectConnector.Format(IPAddress.Loopback, port)]), vpn.Length > 0);
    }

    private static string[] Valid(IEnumerable<string> addresses)
        => [.. addresses.Distinct(StringComparer.OrdinalIgnoreCase).Where(PairingPayload.IsValidAddress).Take(PairingPayload.MaxAddresses)];

    private static bool IsVpn(FleetListenNetwork network) => network.Type switch
    {
        NetworkInterfaceType.Unknown or NetworkInterfaceType.Tunnel or WindowsVirtualAdapter
            => !NotVpnNames.Any(name => network.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)),
        // @law: the connection to an Internet provider (PPPoE) is of this type too, with a public address.
        NetworkInterfaceType.Ppp => network.Addresses.Any(static address => PrivateNetworks.Any(range => range.Contains(address))),
        NetworkInterfaceType.Ethernet => network.Description.StartsWith("TAP-Windows", StringComparison.Ordinal),
        _ => false,
    };

    private static List<FleetListenNetwork> ReadNetworks()
    {
        var networks = new List<FleetListenNetwork>();
        try
        {
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (network.OperationalStatus != OperationalStatus.Up || network.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                networks.Add(new(network.Name, network.Description, network.NetworkInterfaceType,
                    [.. network.GetIPProperties().UnicastAddresses.Select(static unicast => unicast.Address)]));
            }
        }
        catch (NetworkInformationException)
        {
            // Without the list of networks, the name of the machine stays.
        }

        return networks;
    }
}

/// <summary>Where a listener is reached.</summary>
/// <param name="Addresses">The addresses as <c>host:port</c>, those of a connected VPN first.</param>
/// <param name="OnVpn">Whether the first address is one on a VPN this machine is connected to.</param>
public sealed record FleetListenerDescription(IReadOnlyList<string> Addresses, bool OnVpn);

internal sealed record FleetListenNetwork(string Name, string Description, NetworkInterfaceType Type, IReadOnlyList<IPAddress> Addresses);
