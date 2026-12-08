using System.Threading.Channels;

namespace CodeAlta.Agent.Runtime.Tools;

/// <summary>
/// Reads the lines a child process writes to one of its redirected outputs.
/// </summary>
/// <remarks>
/// The lines are read at most <see cref="ReadAheadLines"/> ahead of the consumer (the pipe makes the process wait beyond
/// that) and handed over in order; the end of the output, and an error of a read after the lines read before it, come
/// as they would from the stream. A wait for a line can be cancelled and loses no line, which a cancelled read of the
/// stream would. The outputs of a process started by .NET are read asynchronously, so a pending read holds no thread. A
/// stream whose reads block (the pipes of a sandboxed process on Windows) is read on a thread of its own instead: its
/// read would hold a thread of the pool for as long as the process runs.
/// </remarks>
internal sealed class ProcessOutputLineReader : IDisposable
{
    internal const int ReadAheadLines = 16;

    private readonly Channel<string> _lines;

    private ProcessOutputLineReader(Channel<string> lines, bool usesDedicatedThread)
    {
        _lines = lines;
        UsesDedicatedThread = usesDedicatedThread;
    }

    /// <summary>Gets whether a thread of its own reads the lines.</summary>
    public bool UsesDedicatedThread { get; }

    /// <summary>Starts reading the lines of an output whose reads may block, on a thread of its own on Windows.</summary>
    public static ProcessOutputLineReader Start(StreamReader reader, string threadName)
        => Start(reader, threadName, OperatingSystem.IsWindows());

    /// <summary>Starts reading the lines of an output, on a thread of its own when asked and asynchronously otherwise.</summary>
    public static ProcessOutputLineReader Start(StreamReader reader, string threadName, bool dedicatedThread)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadName);
        var lines = Channel.CreateBounded<string>(new BoundedChannelOptions(ReadAheadLines)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        });
        if (!dedicatedThread)
        {
            _ = Task.Run(() => PumpAsync(reader, lines.Writer));
            return new ProcessOutputLineReader(lines, false);
        }

        var thread = new Thread(static state =>
        {
            var (source, target) = ((StreamReader, ChannelWriter<string>))state!;
            Pump(source, target);
        })
        {
            IsBackground = true,
            Name = threadName,
        };
        thread.Start((reader, lines.Writer));
        return new ProcessOutputLineReader(lines, true);
    }

    /// <summary>Reads the next line, or <see langword="null" /> at the end of the output.</summary>
    public ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) => ReadHandedOverLineAsync(_lines.Reader, cancellationToken);

    /// <summary>
    /// Hands no more lines over: a read gets the lines already read, then the end. The reading ends at the next line it
    /// reads, at the end of the output, or when the stream is closed.
    /// </summary>
    public void Dispose() => _lines.Writer.TryComplete();

    private static async ValueTask<string?> ReadHandedOverLineAsync(ChannelReader<string> lines, CancellationToken cancellationToken)
    {
        // Once the lines read before it are taken, the wait throws what the read of the thread threw.
        while (await lines.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (lines.TryRead(out var line))
            {
                return line;
            }
        }

        return null;
    }

    private static async Task PumpAsync(StreamReader reader, ChannelWriter<string> lines)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                while (!lines.TryWrite(line))
                {
                    // The consumer is that many lines behind: wait for it. Once disposed it takes no more.
                    if (!await lines.WaitToWriteAsync().ConfigureAwait(false))
                    {
                        return;
                    }
                }
            }

            lines.TryComplete();
        }
        catch (Exception ex)
        {
            lines.TryComplete(ex);
        }
    }

    private static void Pump(StreamReader reader, ChannelWriter<string> lines)
    {
        try
        {
            while (reader.ReadLine() is { } line)
            {
                while (!lines.TryWrite(line))
                {
                    // The consumer is that many lines behind: wait for it. Once disposed it takes no more.
                    if (!lines.WaitToWriteAsync().AsTask().GetAwaiter().GetResult())
                    {
                        return;
                    }
                }
            }

            lines.TryComplete();
        }
        catch (Exception ex)
        {
            lines.TryComplete(ex);
        }
    }
}
