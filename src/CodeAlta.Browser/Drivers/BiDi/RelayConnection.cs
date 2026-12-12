using System.Buffers;
using WebDriverBiDi.Protocol;

namespace CodeAlta.Browser.Drivers.BiDi;

/// <summary>WebDriverBiDi transport without a listening socket on the host.</summary>
internal sealed class RelayConnection(BrowserPipe pipe) : Connection
{
    public override ConnectionKind ConnectionKind => ConnectionKind.Pipes;

    private volatile bool _started;

    protected override bool IsConnectionOpen => _started && !pipe.Closed;

    protected override Task StartConnectionAsync(CancellationToken cancellationToken)
    {
        _started = true;
        return Task.CompletedTask;
    }

    protected override Task StopConnectionAsync(CancellationToken cancellationToken)
    {
        pipe.Abort();
        return Task.CompletedTask;
    }

    protected override Task SendConnectionDataAsync(ReadOnlyMemory<byte> messageBuffer, CancellationToken cancellationToken)
        => pipe.SendAsync(messageBuffer, cancellationToken);

    protected override async Task ReceiveDataAsync()
    {
        try
        {
            while (!ConnectionCancellationToken.IsCancellationRequested)
            {
                var message = await pipe.ReceiveAsync(ConnectionCancellationToken).ConfigureAwait(false);
                var owner = MemoryPool<byte>.Shared.Rent(message.Length);
                message.CopyTo(owner.Memory);
                await NotifyDataReceivedObserverAsync(owner, message.Length).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            pipe.Abort();
            if (!ConnectionCancellationToken.IsCancellationRequested)
                await NotifyRemoteDisconnectedObserversAsync().ConfigureAwait(false);
        }
    }

    protected override ValueTask DisposeAsyncCore()
    {
        pipe.Abort();
        return ValueTask.CompletedTask;
    }
}
