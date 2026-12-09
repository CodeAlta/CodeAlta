using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CodeAlta.Core.Processes;

/// <summary>
/// The sockets of TCP that listen on Windows with their processes, read from the table the system keeps
/// (<c>GetExtendedTcpTable</c>): what <c>netstat -ano</c> prints, without starting it, which takes seconds on some computers.
/// </summary>
internal static class WindowsTcpListeners
{
    private const int InsufficientBuffer = 122;
    private const int Ipv4 = 2;
    private const int Ipv6 = 23;
    // TCP_TABLE_OWNER_PID_LISTENER.
    private const int ListenersWithProcess = 3;
    // MIB_TCPROW_OWNER_PID: state, local address, local port, remote address, remote port, process: six 32-bit values.
    private const int Ipv4Row = 24;
    // MIB_TCP6ROW_OWNER_PID: local address (16), scope, local port, remote address (16), scope, remote port, state, process.
    private const int Ipv6Row = 56;

    /// <summary>Lists the listening sockets of both families; null when the system does not give its table.</summary>
    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<PortListener>? List()
    {
        if (Table(Ipv4) is not { } v4 || Table(Ipv6) is not { } v6) return null;
        var listeners = new List<PortListener>();
        Read(v4, Ipv4Row, addressOffset: 4, addressLength: 4, portOffset: 8, processOffset: 20, listeners);
        Read(v6, Ipv6Row, addressOffset: 0, addressLength: 16, portOffset: 20, processOffset: 52, listeners);
        return listeners;
    }

    /// <summary>
    /// Reads the rows of a table: a count of 32 bits, then the rows. The port is in the first two bytes of its field, the
    /// high byte first, and the address in the order of the network.
    /// </summary>
    internal static void Read(ReadOnlySpan<byte> table, int rowLength, int addressOffset, int addressLength, int portOffset, int processOffset, List<PortListener> listeners)
    {
        if (table.Length < 4) return;
        var count = BinaryPrimitives.ReadInt32LittleEndian(table);
        for (var index = 0; index < count && 4 + (index + 1) * rowLength <= table.Length; index++)
        {
            var row = table.Slice(4 + index * rowLength, rowLength);
            var address = new IPAddress(row.Slice(addressOffset, addressLength));
            var port = BinaryPrimitives.ReadUInt16BigEndian(row[portOffset..]);
            var process = BinaryPrimitives.ReadInt32LittleEndian(row[processOffset..]);
            if (port == 0 || process <= 0) continue;
            // As netstat writes an address: one of IPv6 in brackets.
            var listener = new PortListener(process, addressLength == 16 ? $"[{address}]" : address.ToString(), port);
            if (!listeners.Contains(listener)) listeners.Add(listener);
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[]? Table(int family)
    {
        var size = 0;
        // The size the table needs, then the table: it may have grown between the two, so asked again a few times.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var buffer = new byte[size];
            var result = GetExtendedTcpTable(buffer, ref size, sort: 0, family, ListenersWithProcess, 0);
            if (result == 0) return buffer;
            if (result != InsufficientBuffer) return null;
        }

        return null;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int GetExtendedTcpTable([Out] byte[] table, ref int size, int sort, int family, int tableClass, int reserved);
}
