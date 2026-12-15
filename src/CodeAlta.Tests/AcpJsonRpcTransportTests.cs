using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using CodeAlta.Acp;

namespace CodeAlta.Tests;

[TestClass]
public sealed class AcpJsonRpcTransportTests
{
    [TestMethod]
    public async Task SendRequestAsync_WritesEnvelope_AndCorrelatesResponse()
    {
        var pipe = new Pipe();
        var clientInput = new MemoryStream();

        await using var transport = new AcpJsonRpcTransport(
            pipe.Reader.AsStream(),
            clientInput,
            AcpClient.CreateJsonSerializerOptions());

        var requestTask = transport.SendRequestAsync<InitializeRequest, InitializeResponse>(
            "initialize",
            new InitializeRequest
            {
                ClientInfo = new Implementation { Name = "test", Version = "1.0.0" },
                ClientCapabilities = new ClientCapabilities
                {
                    Auth = new AuthCapabilities(),
                    Fs = new FileSystemCapabilities(),
                },
                ProtocolVersion = new ProtocolVersion { Value = JsonSerializer.SerializeToElement("1") }
            });

        var response = """
                       {"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"1","agentCapabilities":{"auth":{},"mcpCapabilities":{"http":true,"sse":false},"promptCapabilities":{},"sessionCapabilities":{}}}}
                       """ + "\n";
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(response));
        await pipe.Writer.CompleteAsync();

        var result = await requestTask.ConfigureAwait(false);

        Assert.AreEqual("1", result.ProtocolVersion.Value.GetString());
        clientInput.Position = 0;
        var written = Encoding.UTF8.GetString(clientInput.ToArray());
        StringAssert.Contains(written, @"""jsonrpc"":""2.0""");
        StringAssert.Contains(written, @"""method"":""initialize""");
        StringAssert.Contains(written, @"""id"":1");
    }

    [TestMethod]
    public async Task StreamAsync_ReceivesServerNotificationAndRequest()
    {
        var serverOutput = new MemoryStream();
        var clientInput = new MemoryStream();

        var payload = """
                      {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"session-1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Hello"}}}}
                      {"jsonrpc":"2.0","id":42,"method":"session/request_permission","params":{"sessionId":"session-1","toolCall":{"toolCallId":"tool-1","kind":"shell","title":"Run command","status":"pending"},"options":[]}}
                      """ + "\n";
        serverOutput.Write(Encoding.UTF8.GetBytes(payload));
        serverOutput.Position = 0;

        await using var transport = new AcpJsonRpcTransport(
            serverOutput,
            clientInput,
            AcpClient.CreateJsonSerializerOptions());

        using var cancellationTokenSource = new CancellationTokenSource(TestTime.Seconds(2));
        var notification = await transport.Messages.ReadAsync(cancellationTokenSource.Token).ConfigureAwait(false);
        var request = await transport.Messages.ReadAsync(cancellationTokenSource.Token).ConfigureAwait(false);

        Assert.AreEqual("session/update", notification.Method);
        Assert.IsNull(notification.RequestId);
        Assert.AreEqual("session/request_permission", request.Method);
        Assert.IsNotNull(request.RequestId);
    }

    [TestMethod]
    public async Task SendResponseAsync_WritesRawRequestId()
    {
        var serverOutput = new MemoryStream();
        var clientInput = new MemoryStream();

        await using var transport = new AcpJsonRpcTransport(
            serverOutput,
            clientInput,
            AcpClient.CreateJsonSerializerOptions());

        await transport.SendResponseAsync(
            new RequestId { Value = JsonSerializer.SerializeToElement(99) },
            new RequestPermissionResponse
            {
                Outcome = new RequestPermissionOutcome
                {
                    Value = JsonSerializer.SerializeToElement(new { outcome = "allow_once" })
                }
            });

        clientInput.Position = 0;
        var written = Encoding.UTF8.GetString(clientInput.ToArray());
        StringAssert.Contains(written, @"""id"":99");
        StringAssert.Contains(written, @"""outcome"":{""outcome"":""allow_once""}");
        Assert.IsFalse(written.Contains(@"""id"":{"), written);
        Assert.IsFalse(written.Contains(@"""value"""), written);
    }

    [TestMethod]
    public async Task DisposeAsync_CancelsPendingRequests()
    {
        var pipe = new Pipe();
        var clientInput = new MemoryStream();

        await using var transport = new AcpJsonRpcTransport(
            pipe.Reader.AsStream(),
            clientInput,
            AcpClient.CreateJsonSerializerOptions());

        var requestTask = transport.SendRequestAsync<InitializeRequest, InitializeResponse>(
            "initialize",
            new InitializeRequest
            {
                ClientInfo = new Implementation { Name = "test", Version = "1.0.0" },
                ClientCapabilities = new ClientCapabilities
                {
                    Auth = new AuthCapabilities(),
                    Fs = new FileSystemCapabilities(),
                },
                ProtocolVersion = new ProtocolVersion { Value = JsonSerializer.SerializeToElement("1") }
            });

        await transport.DisposeAsync();

        await Assert.ThrowsExactlyAsync<AcpConnectionClosedException>(() => requestTask).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task EndOfOutput_FailsPendingRequestsWithTheDescriptionOfTheExit()
    {
        var pipe = new Pipe();
        var reader = new StreamReader(pipe.Reader.AsStream());
        await using var transport = new AcpJsonRpcTransport(
            reader.ReadLineAsync,
            new MemoryStream(),
            AcpClient.CreateJsonSerializerOptions(),
            logger: null,
            describeClose: static () => "The ACP agent 'fake' exited with code 3.");

        var requestTask = transport.SendRequestAsync<InitializeRequest, InitializeResponse>("initialize", CreateInitializeRequest());
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("starting the agent...\n"));
        await pipe.Writer.CompleteAsync();

        var error = await Assert.ThrowsExactlyAsync<AcpConnectionClosedException>(() => requestTask).ConfigureAwait(false);
        Assert.AreEqual("The ACP agent 'fake' exited with code 3.", error.Message);
        await transport.Completion.WithinAsync(TestTime.Seconds(5)).ConfigureAwait(false);
        await Assert.ThrowsExactlyAsync<AcpConnectionClosedException>(
                () => transport.SendRequestAsync<InitializeRequest, InitializeResponse>("initialize", CreateInitializeRequest()))
            .ConfigureAwait(false);
    }

    [TestMethod]
    public async Task SendRequestAsync_TimesOutAndAsksTheAgentToCancel()
    {
        var pipe = new Pipe();
        var clientInput = new MemoryStream();
        await using var transport = new AcpJsonRpcTransport(pipe.Reader.AsStream(), clientInput, AcpClient.CreateJsonSerializerOptions());

        await Assert.ThrowsExactlyAsync<TimeoutException>(
                () => transport.SendRequestAsync<InitializeRequest, InitializeResponse>(
                    "initialize",
                    CreateInitializeRequest(),
                    TimeSpan.FromMilliseconds(50)))
            .ConfigureAwait(false);

        var written = Encoding.UTF8.GetString(clientInput.ToArray());
        StringAssert.Contains(written, @"""method"":""$/cancel_request""");
        StringAssert.Contains(written, @"""requestId"":1");
        await pipe.Writer.CompleteAsync();
    }

    [TestMethod]
    public async Task SendRequestAsync_CorrelatesAResponseWhoseIdIsAString()
    {
        var pipe = new Pipe();
        await using var transport = new AcpJsonRpcTransport(pipe.Reader.AsStream(), new MemoryStream(), AcpClient.CreateJsonSerializerOptions());

        var requestTask = transport.SendRequestAsync<InitializeRequest, InitializeResponse>("initialize", CreateInitializeRequest());
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(
            """{"jsonrpc":"2.0","id":"1","result":{"protocolVersion":1,"agentCapabilities":{}}}""" + "\n"));

        var result = await requestTask.WithinAsync(TestTime.Seconds(5)).ConfigureAwait(false);
        Assert.AreEqual(1, result.ProtocolVersion.Value.GetInt32());
        await pipe.Writer.CompleteAsync();
    }

    [TestMethod]
    public async Task SendErrorResponseAsync_WritesAJsonRpcError()
    {
        var clientInput = new MemoryStream();
        await using var transport = new AcpJsonRpcTransport(new MemoryStream(), clientInput, AcpClient.CreateJsonSerializerOptions());

        await transport.SendErrorResponseAsync(new RequestId { Value = JsonSerializer.SerializeToElement(7) }, -32601, "Method not found");

        var written = Encoding.UTF8.GetString(clientInput.ToArray());
        StringAssert.Contains(written, @"""id"":7");
        StringAssert.Contains(written, @"""error"":{""code"":-32601,""message"":""Method not found""}");
    }

    [TestMethod]
    public async Task StartAsync_ReportsTheExitAndTheStandardErrorOfAnAgentThatFails()
    {
        var options = new AcpClientOptions
        {
            ProcessOptions = new AcpProcessOptions
            {
                FileName = "dotnet",
                Arguments = ["this-assembly-does-not-exist.dll"],
            },
            ClientInfo = new Implementation { Name = "test", Version = "1.0.0" },
            ClientCapabilities = new ClientCapabilities(),
            InitializeTimeout = TimeSpan.FromSeconds(60),
        };

        var error = await Assert.ThrowsExactlyAsync<AcpConnectionClosedException>(() => AcpClient.StartAsync(options)).ConfigureAwait(false);

        StringAssert.Contains(error.Message, "'dotnet' exited with code");
        var lines = error.Message.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.IsGreaterThan(1, lines.Length, error.Message);
    }

    [TestMethod]
    public async Task SendNotificationAsync_CancelsPromptlyWhenOutputStreamBlocks()
    {
        var pipe = new Pipe();
        using var releaseWrite = new ManualResetEventSlim(false);
        using var blockedOutput = new BlockingWriteStream(releaseWrite, blockSynchronously: false);
        await using var transport = new AcpJsonRpcTransport(pipe.Reader.AsStream(), blockedOutput, AcpClient.CreateJsonSerializerOptions());
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)); // not a limit
            await Assert.ThrowsAsync<OperationCanceledException>(
                    () => transport.SendNotificationAsync("session/cancel", new CancelNotification { SessionId = new SessionId { Value = "s1" } }, timeout.Token))
                .WithinAsync(TestTime.Seconds(5))
                .ConfigureAwait(false);
        }
        finally
        {
            releaseWrite.Set();
            await pipe.Writer.CompleteAsync();
        }
    }

    [TestMethod]
    public async Task SendRequestAsync_TranslatesWritePhaseTimeoutToTimeoutExceptionWhenStreamBlocksSynchronously()
    {
        var pipe = new Pipe();
        using var releaseWrite = new ManualResetEventSlim(false);
        using var blockedOutput = new BlockingWriteStream(releaseWrite, blockSynchronously: true);
        await using var transport = new AcpJsonRpcTransport(pipe.Reader.AsStream(), blockedOutput, AcpClient.CreateJsonSerializerOptions());
        try
        {
            await Assert.ThrowsAsync<TimeoutException>(
                    () => transport.SendRequestAsync<InitializeRequest, InitializeResponse>(
                        "initialize",
                        CreateInitializeRequest(),
                        timeout: TimeSpan.FromMilliseconds(100), // not a limit
                        cancellationToken: CancellationToken.None))
                .WithinAsync(TestTime.Seconds(5))
                .ConfigureAwait(false);
        }
        finally
        {
            releaseWrite.Set();
            await pipe.Writer.CompleteAsync();
        }
    }

    [TestMethod]
    public async Task ConnectAsync_HostedProcess_DisposesPromptlyWhenStandardOutputBlocksIgnoringCancellation()
    {
        var initializeResponse = """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentCapabilities":{}}}""" + "\n";
        using var initializeWritten = new ManualResetEventSlim(false);
        using var blockingReadStarted = new ManualResetEventSlim(false);
        using var releaseRead = new ManualResetEventSlim(false);
        using var stdout = new SynchronizedLineThenBlockingReadStream(initializeResponse, initializeWritten, blockingReadStarted, releaseRead);
        using var stdin = new SignalingWriteStream(initializeWritten);
        using var stderr = new MemoryStream();
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hosted = new AcpHostedProcess("fake-hosted", stdout, stdin, stderr, exited.Task, () =>
        {
            exited.TrySetResult(0);
            return ValueTask.CompletedTask;
        });

        var client = await AcpClient.ConnectAsync(
                hosted,
                CreateInitializeRequest(),
                messageHandler: null,
                initializeTimeout: TestTime.Seconds(5))
            .WithinAsync(TestTime.Seconds(5))
            .ConfigureAwait(false);

        try
        {
            Assert.IsTrue(blockingReadStarted.Wait(TestTime.Seconds(5)), "The hosted output reader should enter its blocking read.");
            // DisposeAsync must complete without waiting on releaseRead even if a descendant holds stdout open.
            await client.DisposeAsync().AsTask().WithinAsync(TestTime.Seconds(5)).ConfigureAwait(false);
        }
        finally
        {
            releaseRead.Set();
        }
    }

    [TestMethod]
    public async Task WriteFailure_FaultsConnectionAndCompletesTransport()
    {
        var pipe = new Pipe();
        using var failingOutput = new FailingWriteStream();
        await using var transport = new AcpJsonRpcTransport(pipe.Reader.AsStream(), failingOutput, AcpClient.CreateJsonSerializerOptions());
        try
        {
            // Exercise SendRequestAsync (which registers a pending response TCS) to confirm no unobserved fault escapes.
            await Assert.ThrowsExactlyAsync<AcpConnectionClosedException>(
                    () => transport.SendRequestAsync<InitializeRequest, InitializeResponse>(
                        "initialize",
                        CreateInitializeRequest(),
                        timeout: TestTime.Seconds(5),
                        cancellationToken: CancellationToken.None))
                .WithinAsync(TestTime.Seconds(5))
                .ConfigureAwait(false);

            await transport.Completion.WithinAsync(TestTime.Seconds(5)).ConfigureAwait(false);
            await Assert.ThrowsAsync<AcpConnectionClosedException>(
                    () => transport.SendNotificationAsync("session/cancel", new CancelNotification { SessionId = new SessionId { Value = "s1" } }, CancellationToken.None))
                .WithinAsync(TestTime.Seconds(5))
                .ConfigureAwait(false);
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
        }
    }

    [TestMethod]
    public async Task WriteFailure_ReportsDescribeCloseMessageAsAcpConnectionClosedException()
    {
        var pipe = new Pipe();
        using var failingOutput = new FailingWriteStream();
        await using var transport = new AcpJsonRpcTransport(
            async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
                return null;
            },
            failingOutput,
            AcpClient.CreateJsonSerializerOptions(),
            logger: null,
            describeClose: static () => "The ACP agent 'dotnet' exited with code 1.\nThe file does not exist.");
        try
        {
            var error = await Assert.ThrowsExactlyAsync<AcpConnectionClosedException>(
                    () => transport.SendRequestAsync<InitializeRequest, InitializeResponse>(
                        "initialize",
                        CreateInitializeRequest(),
                        timeout: TestTime.Seconds(5),
                        cancellationToken: CancellationToken.None))
                .WithinAsync(TestTime.Seconds(5))
                .ConfigureAwait(false);

            StringAssert.Contains(error.Message, "'dotnet' exited with code 1");
            StringAssert.Contains(error.Message, "The file does not exist.");
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
        }
    }

    private sealed class FailingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("Broken pipe");
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(new IOException("Broken pipe"));
    }

    private sealed class BlockingWriteStream(ManualResetEventSlim release, bool blockSynchronously) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => release.Wait();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (blockSynchronously)
            {
                release.Wait();
                return ValueTask.CompletedTask;
            }

            return new(Task.Run(() => release.Wait()));
        }
    }

    private sealed class SignalingWriteStream(ManualResetEventSlim written) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, count);
            if (count > 0) written.Set();
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            base.Write(buffer);
            if (!buffer.IsEmpty) written.Set();
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            base.Write(buffer.Span);
            if (!buffer.IsEmpty) written.Set();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SynchronizedLineThenBlockingReadStream(
        string firstLine,
        ManualResetEventSlim waitForWrite,
        ManualResetEventSlim blockingReadStarted,
        ManualResetEventSlim release) : Stream
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(firstLine);
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _bytes.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset < _bytes.Length)
            {
                waitForWrite.Wait();
                var copy = Math.Min(count, _bytes.Length - _offset);
                Array.Copy(_bytes, _offset, buffer, offset, copy);
                _offset += copy;
                return copy;
            }

            blockingReadStarted.Set();
            release.Wait();
            return 0;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(Task.Run(() =>
            {
                if (_offset < _bytes.Length)
                {
                    waitForWrite.Wait();
                    var copy = Math.Min(buffer.Length, _bytes.Length - _offset);
                    _bytes.AsSpan(_offset, copy).CopyTo(buffer.Span);
                    _offset += copy;
                    return copy;
                }

                blockingReadStarted.Set();
                release.Wait();
                return 0;
            }));
    }

    private static InitializeRequest CreateInitializeRequest()
        => new()
        {
            ClientInfo = new Implementation { Name = "test", Version = "1.0.0" },
            ClientCapabilities = new ClientCapabilities(),
            ProtocolVersion = new ProtocolVersion { Value = JsonSerializer.SerializeToElement(1) }
        };
}
