using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using CodeAlta.Core.Processes;

namespace CodeAlta.Tests;

[TestClass]
public sealed class PortListenersTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task ASocketThisProcessListensOn_IsListedWithThisProcess()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var listed = await PortListeners.ListAsync(port, TestContext.CancellationToken);
        if (listed.Count == 0) Assert.Inconclusive("This computer does not tell who listens on a port (no lsof).");
        CollectionAssert.AreEqual(new[] { new PortListener(Environment.ProcessId, "127.0.0.1", port) }, listed.ToArray());
        Assert.IsTrue((await PortListeners.ListAsync(null, TestContext.CancellationToken)).Contains(new PortListener(Environment.ProcessId, "127.0.0.1", port)));
    }

    [TestMethod]
    public void TheTableOfWindows_IsReadByItsRows_OfEitherFamily()
    {
        // MIB_TCPTABLE_OWNER_PID: a count, then rows of state, local address, local port, remote address, remote port, process.
        var v4 = new byte[4 + 3 * 24];
        BinaryPrimitives.WriteInt32LittleEndian(v4, 3);
        Row4(v4.AsSpan(4), [127, 0, 0, 1], 5173, 4321);
        Row4(v4.AsSpan(4 + 24), [0, 0, 0, 0], 65535, 77);
        Row4(v4.AsSpan(4 + 48), [10, 0, 0, 68], 25851, 0); // no process: the row of a socket that is going away
        // MIB_TCP6TABLE_OWNER_PID: a count, then rows of local address, scope, local port, remote address, scope, remote port, state, process.
        var v6 = new byte[4 + 2 * 56];
        BinaryPrimitives.WriteInt32LittleEndian(v6, 2);
        Row6(v6.AsSpan(4), IPAddress.IPv6Loopback, 5173, 4321);
        Row6(v6.AsSpan(4 + 56), IPAddress.IPv6Any, 25851, 900);

        var listeners = new List<PortListener>();
        WindowsTcpListeners.Read(v4, 24, addressOffset: 4, addressLength: 4, portOffset: 8, processOffset: 20, listeners);
        WindowsTcpListeners.Read(v6, 56, addressOffset: 0, addressLength: 16, portOffset: 20, processOffset: 52, listeners);
        CollectionAssert.AreEqual(new[]
        {
            new PortListener(4321, "127.0.0.1", 5173), new PortListener(77, "0.0.0.0", 65535), new PortListener(4321, "[::1]", 5173), new PortListener(900, "[::]", 25851),
        }, listeners.ToArray());
        // The addresses are those the other lookups understand.
        Assert.IsTrue(PortListeners.Reaches(listeners[2].Address, "localhost") && PortListeners.IsAt(listeners[3].Address, IPAddress.IPv6Any));

        // A table cut short, or a count beyond what is there, reads what is whole and no more.
        listeners.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(v4, 1000);
        WindowsTcpListeners.Read(v4.AsSpan(0, 4 + 24 + 10), 24, 4, 4, 8, 20, listeners);
        Assert.AreEqual(1, listeners.Count);
        WindowsTcpListeners.Read([1, 0], 24, 4, 4, 8, 20, listeners);
        Assert.AreEqual(1, listeners.Count);
    }

    private static void Row4(Span<byte> row, byte[] address, ushort port, int process)
    {
        address.CopyTo(row[4..]);
        BinaryPrimitives.WriteUInt16BigEndian(row[8..], port);
        BinaryPrimitives.WriteInt32LittleEndian(row[20..], process);
    }

    private static void Row6(Span<byte> row, IPAddress address, ushort port, int process)
    {
        address.GetAddressBytes().CopyTo(row);
        BinaryPrimitives.WriteUInt16BigEndian(row[20..], port);
        BinaryPrimitives.WriteInt32LittleEndian(row[52..], process);
    }
}
