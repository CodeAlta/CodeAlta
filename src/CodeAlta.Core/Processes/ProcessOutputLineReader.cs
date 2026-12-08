using System.Threading.Channels;

namespace CodeAlta.Core.Processes;

/// <summary>
/// Reads the lines a process writes to one of its outputs, ahead of the consumer that takes them.
/// </summary>
/// <remarks>
/// The lines are read a few ahead of the consumer (the pipe makes the process wait beyond that) and handed over in
/// order; the end of the output, and an error of a read after the lines read before it, come as they would from the
/// stream. A wait for a line can be cancelled and loses no line, which a cancelled read of the stream would. The outputs
/// of a process started by .NET are read asynchronously, so a read that waits holds no thread. A stream whose reads
/// block (the pipes of a sandboxed process on Windows) is read on a thread of its own instead: its read would hold a
/// thread of the pool for as long as the process runs.
/// </remarks>
public sealed class ProcessOutputLineReader : IDisposable
{
    /// <summary>How many lines are read ahead of the consumer, unless a caller says otherwise.</summary>
    public const int ReadAheadLines = 16;

    private readonly Channel<string> _lines;

    private ProcessOutputLineReader(Channel<string> lines, bool usesDedicatedThread)
    {
        _lines = lines;
        UsesDedicatedThread = usesDedicatedThread;
    }

    /// <summary>Gets whether a thread of its own reads the lines.</summary>
    public bool UsesDedicatedThread { get; }

    /// <summary>Starts reading the lines of an output asynchronously.</summary>
    /// <param name="reader">The output.</param>
    /// <returns>The reader of its lines.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reader"/> is null.</exception>
    public static ProcessOutputLineReader Start(StreamReader reader) => Start(reader, ReadAheadLines);

    /// <summary>Starts reading the lines of an output asynchronously.</summary>
    /// <param name="reader">The output.</param>
    /// <param name="readAheadLines">How many lines are read ahead of the consumer.</param>
    /// <returns>The reader of its lines.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reader"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="readAheadLines"/> is less than 1.</exception>
    public static ProcessOutputLineReader Start(StreamReader reader, int readAheadLines)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var lines = Lines(readAheadLines);
        // On a task of its own: a read that completes at once would otherwise fill the read-ahead before this returns.
        _ = Task.Run(() => PumpAsync(reader, lines.Writer));
        return new ProcessOutputLineReader(lines, false);
    }

    /// <summary>Starts reading the lines of an output whose reads block, on a thread of its own.</summary>
    /// <param name="reader">The output.</param>
    /// <param name="threadName">The name of the thread.</param>
    /// <returns>The reader of its lines.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reader"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="threadName"/> is null or blank.</exception>
    public static ProcessOutputLineReader StartOnThread(StreamReader reader, string threadName)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadName);
        var lines = Lines(ReadAheadLines);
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

    /// <summary>
    /// Starts reading the lines of an output that is not one of a process .NET started: on Windows its reads block, so a
    /// thread of its own reads it there; elsewhere it is read asynchronously.
    /// </summary>
    /// <param name="reader">The output.</param>
    /// <param name="threadName">The name of the thread, where there is one.</param>
    /// <returns>The reader of its lines.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="reader"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="threadName"/> is null or blank.</exception>
    public static ProcessOutputLineReader StartForBlockingStream(StreamReader reader, string threadName)
        => OperatingSystem.IsWindows() ? StartOnThread(reader, threadName) : Start(reader);

    /// <summary>Reads the next line, or <see langword="null" /> at the end of the output.</summary>
    /// <param name="cancellationToken">Ends the wait; no line is lost.</param>
    /// <returns>The line, or null at the end.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        // Once the lines read before it are taken, the wait throws what the read of the output threw.
        while (await _lines.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_lines.Reader.TryRead(out var line))
            {
                return line;
            }
        }

        return null;
    }

    /// <summary>
    /// Hands no more lines over: a read gets the lines already read, then the end. The reading ends at the next line it
    /// reads, at the end of the output, or when the stream is closed.
    /// </summary>
    public void Dispose() => _lines.Writer.TryComplete();

    private static Channel<string> Lines(int readAheadLines)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(readAheadLines, 1);
        return Channel.CreateBounded<string>(new BoundedChannelOptions(readAheadLines)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true,
        });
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
