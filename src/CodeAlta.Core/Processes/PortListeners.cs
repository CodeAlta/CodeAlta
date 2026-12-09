using System.Globalization;
using System.Net;

namespace CodeAlta.Core.Processes;

/// <summary>A socket of this computer that listens: the address it is bound to, its port and its process.</summary>
/// <param name="ProcessId">The process of the socket.</param>
/// <param name="Address">The address as the system shows it: <c>*</c>, <c>0.0.0.0</c> or <c>[::]</c> for all of them, or one address.</param>
/// <param name="Port">The port.</param>
public sealed record PortListener(int ProcessId, string Address, int Port);

/// <summary>
/// The sockets of TCP that listen on this computer and their processes, as <c>lsof</c> tells on macOS and Linux, and on
/// Windows the table of the system (<see cref="WindowsTcpListeners"/>), or <c>netstat</c> when it gives none.
/// </summary>
/// <remarks>Nothing is remembered: a port can change hands at any time.</remarks>
public static class PortListeners
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    /// <summary>Lists the sockets of TCP that listen on this computer, of one port or of all.</summary>
    /// <param name="port">The port, or null for every port.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>The sockets; none when the system does not say.</returns>
    public static async Task<IReadOnlyList<PortListener>> ListAsync(int? port, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            if (WindowsTcpListeners.List() is { } listed) return [.. listed.Where(item => port is null || item.Port == port)];
            var table = await ProcessOutput.ReadAsync("netstat", ["-ano"], Timeout, cancellationToken).ConfigureAwait(false);
            return table is null ? [] : [.. ParseNetstat(table).Where(item => port is null || item.Port == port)];
        }

        string[] arguments = port is { } one ? ["-nP", $"-iTCP:{one.ToString(CultureInfo.InvariantCulture)}", "-sTCP:LISTEN", "-Fpnt"] : ["-nP", "-iTCP", "-sTCP:LISTEN", "-Fpnt"];
        var listening = await ProcessOutput.ReadAsync("lsof", arguments, Timeout, cancellationToken).ConfigureAwait(false);
        return listening is null ? [] : ParseLsof(listening);
    }

    /// <summary>
    /// The process that answers a page at a host and a port: the only one of the sockets bound where the page connects.
    /// Several processes there (one on all the addresses and one on the loopback, or two families) make the answer
    /// depend on the system and on the address the browser tries first: none is named, and neither is CodeAlta itself,
    /// which is never the server of a page of a project.
    /// </summary>
    /// <param name="listeners">The sockets that listen.</param>
    /// <param name="host">The host of the page: <c>localhost</c> or an address of the loopback.</param>
    /// <param name="port">The port of the page.</param>
    /// <param name="ownProcessId">The process of CodeAlta.</param>
    /// <returns>The process, or null.</returns>
    public static int? OwnerOf(IEnumerable<PortListener> listeners, string host, int port, int ownProcessId)
    {
        int? owner = null;
        foreach (var listener in listeners)
        {
            if (listener.Port != port || !Reaches(listener.Address, host) || listener.ProcessId == owner) continue;
            if (owner is not null || listener.ProcessId == ownProcessId) return null;
            owner = listener.ProcessId;
        }

        return owner;
    }

    /// <summary>Whether the system counts a reachable socket for which the process listing has no matching entry.</summary>
    public static bool HasUnidentifiedListener(IReadOnlyList<PortListener> listeners, IEnumerable<IPEndPoint> endpoints, string host, int port)
        => endpoints.Where(endpoint => endpoint.Port == port && Reaches(endpoint.Address.ToString(), host)).GroupBy(static endpoint => endpoint.Address)
            .Any(group => group.Count() > listeners.Count(listener => listener.Port == port && IsAt(listener.Address, group.Key)));

    /// <summary>
    /// Whether a page at a host connects to a socket bound to an address: a socket of all the addresses, of either
    /// family since a socket of IPv6 can take the connections of IPv4, or of the very address of the page, where
    /// <c>localhost</c> is <c>127.0.0.1</c> or <c>::1</c>.
    /// </summary>
    /// <param name="bound">The address the socket is bound to, as the system shows it.</param>
    /// <param name="host">The host of the page.</param>
    /// <returns>True when the page connects to the socket.</returns>
    public static bool Reaches(string bound, string host)
    {
        var listener = bound.Trim('[', ']');
        if (listener is "*" or "0.0.0.0" or "::") return true;
        if (!IPAddress.TryParse(listener, out var address)) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var page = host.Trim('[', ']');
        if (string.Equals(page, "localhost", StringComparison.OrdinalIgnoreCase)) return address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback);
        if (!IPAddress.TryParse(page, out var target)) return false;
        if (target.IsIPv4MappedToIPv6) target = target.MapToIPv4();
        return address.Equals(target);
    }

    /// <summary>
    /// The listening sockets of the output of <c>lsof -nP -iTCP -sTCP:LISTEN -Fpnt</c>. It writes <c>*</c> for a socket of
    /// all the addresses of either family: the type of the socket says which, and the address is given as Windows
    /// writes it, <c>0.0.0.0</c> or <c>[::]</c>.
    /// </summary>
    internal static IReadOnlyList<PortListener> ParseLsof(string output)
    {
        var listeners = new List<PortListener>();
        var pid = 0;
        var type = "";
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('p')) (pid, type) = (int.TryParse(line.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0, "");
            else if (line.StartsWith('f')) type = "";
            else if (line.StartsWith('t')) type = line[1..];
            else if (line.StartsWith('n') && pid > 0 && SplitAddress(line[1..]) is { } address)
            {
                var host = address.Host != "*" ? address.Host : type == "IPv4" ? "0.0.0.0" : type == "IPv6" ? "[::]" : "*";
                if (!listeners.Contains(new PortListener(pid, host, address.Port))) listeners.Add(new PortListener(pid, host, address.Port));
            }
        }

        return listeners;
    }

    /// <summary>Whether a socket bound to an address, as the system shows it, is the one the system counts at an address.</summary>
    /// <param name="bound">The address the socket is bound to: <c>*</c> for all the addresses of a family the system did not tell.</param>
    /// <param name="address">The address.</param>
    /// <returns>True when it is.</returns>
    public static bool IsAt(string bound, IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(bound);
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var listener = bound.Trim('[', ']');
        if (listener == "*") return address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);
        if (!IPAddress.TryParse(listener, out var at)) return false;
        if (at.IsIPv4MappedToIPv6) at = at.MapToIPv4();
        return at.Equals(address);
    }

    /// <summary>
    /// The listening sockets of TCP of the output of <c>netstat -ano</c> on Windows. The words of its state are those of
    /// the language of the system, so a socket that listens is told by the address of its other end, which is none:
    /// <c>0.0.0.0:0</c> or <c>[::]:0</c>.
    /// </summary>
    internal static IReadOnlyList<PortListener> ParseNetstat(string output)
    {
        var listeners = new List<PortListener>();
        foreach (var raw in output.Split('\n'))
        {
            var columns = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (columns.Length < 4 || !string.Equals(columns[0], "TCP", StringComparison.OrdinalIgnoreCase) || columns[2] is not ("0.0.0.0:0" or "[::]:0")) continue;
            if (!int.TryParse(columns[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0 || SplitAddress(columns[1]) is not { } address) continue;
            var listener = new PortListener(pid, address.Host, address.Port);
            if (!listeners.Contains(listener)) listeners.Add(listener);
        }

        return listeners;
    }

    /// <summary>The host and the port of an address such as <c>127.0.0.1:5173</c>, <c>[::1]:5173</c> or <c>*:5173</c>.</summary>
    internal static (string Host, int Port)? SplitAddress(string address)
    {
        var colon = address.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(address.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is <= 0 or > 65535) return null;
        return (address[..colon], port);
    }
}
