using System.Text.Json;
using CodeAlta.Browser.Discovery;
using CodeAlta.Browser.Drivers;
using CodeAlta.Browser.Tools;
using CodeAlta.Plugin.Browser;

namespace CodeAlta.Browser.Tests;

[TestClass]
public sealed class ContainedBrowserDiagnosticsTests
{
    private static readonly TimeSpan BrowserStart = TimeSpan.FromMinutes(2);

    private static BrowserPluginHost Host(BrowserPluginTests.TempFolder folder) => new(folder.Path) { HasUser = false, StartTimeout = BrowserStart };

    [TestMethod]
    public async Task ContainedBrowser_FailingBrowserStubSurfacesStderrAndExitCode()
    {
        using var folder = new BrowserPluginTests.TempFolder();
        var host = Host(folder);
        await using var pool = new BrowserPool(host);
        var (program, stubArgs) = OperatingSystem.IsWindows()
            ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"), new[] { "/d", "/c", $"(for /l %i in (1,1,32) do @echo {new string('v', 512)}) 1>&2 & echo FATAL: Socket path too long 1>&2 & exit /b 42" })
            : ("/bin/sh", new[] { "-c", "i=0; while [ $i -lt 512 ]; do printf verbose-browser-startup >&2; i=$((i+1)); done; echo 'FATAL: Socket path too long' >&2; exit 42" });

        var target = new BrowserTarget(new InstalledBrowser("chrome", "Chrome", BrowserEngine.Chromium, program, null, null, []),
            BrowserProfileSpec.Isolated, true) { Sandboxed = true };
        var options = new BrowserContextOptions { Sandboxed = true, Isolated = true, Proxy = "127.0.0.1:8000" };

        var projectDir = Directory.CreateDirectory(Path.Combine(folder.Path, "project")).FullName;
        var homeDir = Directory.CreateDirectory(Path.Combine(folder.Path, "home")).FullName;
        var dataDir = Directory.CreateDirectory(Path.Combine(folder.Path, "data")).FullName;
        var binDir = Directory.CreateDirectory(Path.Combine(folder.Path, "bin")).FullName;
        var container = new Core.Processes.BrowserContainer(folder.Path, async (launch, token) =>
        {
            var toRelay = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
            var relayInput = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, toRelay.ClientSafePipeHandle);
            var fromRelay = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
            var hostOutput = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, fromRelay.ClientSafePipeHandle);
            var errWrite = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
            var errRead = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, errWrite.ClientSafePipeHandle);
            var cts = new CancellationTokenSource();

            var workerTask = Task.Run(async () =>
            {
                try { await Sandbox.Worker.SandboxWorker.RunAsync(relayInput, fromRelay, errWrite, cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                finally
                {
                    errWrite.Dispose();
                    fromRelay.Dispose();
                }
            });

            var policy = Sandbox.SandboxPolicyBuilder.Browser(
                Sandbox.SandboxProfiles.Resolve("strict", []),
                new Sandbox.SandboxSessionFolders { WorkingDirectory = projectDir },
                new Sandbox.SandboxHost { DataRoot = dataDir, HomeDirectory = homeDir, Environment = new Dictionary<string, string>() },
                new Core.Processes.BrowserContainerLaunch(Path.Combine(binDir, "chrome"),
                    [], false, launch.Profile, launch.Uploads, launch.Proxy));

            var fakeProcess = new PipeSandboxProcess(toRelay, hostOutput, errRead, workerTask, cts, relayInput);
            var relayLaunch = launch with { Executable = program, Arguments = stubArgs };
            return await Sandbox.Worker.BrowserRelay.StartAsync(new SingleProcessSandboxBackend(fakeProcess), policy, "relay", relayLaunch, token).ConfigureAwait(false);
        }, (_, _, _, _) => throw new AssertFailedException());

        var uploads = Path.Combine(pool.TemporaryRoot, "failing-stub", "uploads");
        var failure = await Assert.ThrowsExactlyAsync<BrowserToolException>(() => pool.OpenContainedAsync(target, options, container, uploads, default));
        Assert.AreEqual("launch-failed", failure.Code);
        StringAssert.Contains(failure.Message, "Browser exited with code 42.");
        StringAssert.Contains(failure.Message, "FATAL: Socket path too long");
        Assert.IsFalse(failure.Message.Contains("Check mxc and proxy support", StringComparison.Ordinal), failure.Message);
        Assert.IsFalse(Directory.Exists(uploads));
    }

    [TestMethod]
    public async Task ContainedBrowser_ContextRefusalIsNotReportedAsACrash()
    {
        using var folder = new BrowserPluginTests.TempFolder();
        await using var pool = new BrowserPool(Host(folder));
        var target = new BrowserTarget(new InstalledBrowser("chrome", "Chrome", BrowserEngine.Chromium, "test-browser", null, null, []),
            BrowserProfileSpec.Isolated, true) { Sandboxed = true };
        var options = new BrowserContextOptions { Sandboxed = true, Isolated = true, Proxy = "127.0.0.1:8000" };
        var requests = new System.IO.Pipelines.Pipe();
        var replies = new System.IO.Pipelines.Pipe();
        using var owner = new MemoryStream();
        var killed = false;
        var relay = new Core.Processes.BrowserRelayProcess(requests.Writer.AsStream(), replies.Reader.AsStream(), () => killed = true, owner)
        {
            ReadDiagnostics = (_, _) => Task.FromResult(new Core.Processes.BrowserRelayDiagnostics(null, killed ? 137 : null)),
        };
        var container = new Core.Processes.BrowserContainer(folder.Path, (_, _) => Task.FromResult(relay), (_, _, _, _) => throw new AssertFailedException());
        var uploads = Path.Combine(pool.TemporaryRoot, "refusal", "uploads");
        var launch = pool.OpenContainedAsync(target, options, container, uploads, default);
        var reader = new Core.Processes.BrowserPipeReader(requests.Reader.AsStream());
        foreach (var method in new[] { "Browser.getVersion", "Target.setDiscoverTargets", "Target.createBrowserContext" })
        {
            using var request = JsonDocument.Parse(await reader.ReadAsync(default).AsTask().WithinAsync(BrowserStart));
            Assert.AreEqual(method, request.RootElement.GetProperty("method").GetString());
            var id = request.RootElement.GetProperty("id").GetInt64();
            var response = method switch
            {
                "Browser.getVersion" => """ "result":{"product":"Chrome/1","userAgent":"test","protocolVersion":"1","revision":"1","jsVersion":"1"} """,
                "Target.setDiscoverTargets" => """ "result":{} """,
                _ => """ "error":{"code":-32000,"message":"context refused"} """,
            };
            await replies.Writer.WriteAsync(System.Text.Encoding.UTF8.GetBytes($$"""{"id":{{id}},{{response}}}""" + "\0"));
        }

        var failure = await Assert.ThrowsExactlyAsync<BrowserToolException>(() => launch.WithinAsync(BrowserStart));
        StringAssert.Contains(failure.Message, "context refused");
        Assert.IsFalse(failure.Message.Contains("Container exited", StringComparison.Ordinal));
        Assert.IsFalse(failure.Message.Contains("default profile", StringComparison.Ordinal));
        Assert.IsFalse(owner.CanWrite);
        Assert.IsFalse(Directory.Exists(uploads));
    }

    [TestMethod]
    public void ContainedBrowser_LaunchFailureFormattingGivesActionableHintsOnlyWhenAppropriate()
    {
        var withBrowserStderr = BrowserPool.FormatContainedLaunchFailure("Chrome", firefox: false, containerStarted: true, timedOut: false,
            TimeSpan.FromSeconds(30), "pipe closed", new Core.Processes.BrowserRelayDiagnostics("Browser exited with code 134 (SIGABRT).\nFATAL: bad socket", 0));
        StringAssert.Contains(withBrowserStderr, "SIGABRT");
        StringAssert.Contains(withBrowserStderr, "FATAL: bad socket");
        Assert.IsFalse(withBrowserStderr.Contains("Check mxc and proxy support", StringComparison.Ordinal), withBrowserStderr);

        var withContainerExitOnly = BrowserPool.FormatContainedLaunchFailure("Chrome", firefox: false, containerStarted: true, timedOut: false,
            TimeSpan.FromSeconds(30), "pipe closed", new Core.Processes.BrowserRelayDiagnostics(null, 137));
        StringAssert.Contains(withContainerExitOnly, "Container exited with code 137");
        Assert.IsFalse(withContainerExitOnly.Contains("Check mxc and proxy support", StringComparison.Ordinal), withContainerExitOnly);

        var containerStartFailed = BrowserPool.FormatContainedLaunchFailure("Chrome", firefox: false, containerStarted: false, timedOut: false,
            TimeSpan.FromSeconds(30), "mxc unavailable", null);
        StringAssert.Contains(containerStartFailed, "Check mxc and proxy support");
        StringAssert.Contains(containerStartFailed, "mxc unavailable");

        var realFailure = BrowserPool.FormatContainedLaunchFailure("Chrome", false, true, false,
            TimeSpan.FromSeconds(30), "Authorization: Bearer abc123", new Core.Processes.BrowserRelayDiagnostics("FATAL: https://user:pass@example.org/?token=xyz", 1));
        Assert.IsFalse(realFailure.Contains("abc123", StringComparison.Ordinal));
        Assert.IsFalse(realFailure.Contains("user:pass", StringComparison.Ordinal));
        Assert.IsFalse(realFailure.Contains("xyz", StringComparison.Ordinal));
        Assert.IsFalse(realFailure.Contains("default profile", StringComparison.Ordinal));
        StringAssert.Contains(realFailure, "Container exited with code 1.");

        var refused = BrowserPool.FormatContainedLaunchFailure("Edge", false, true, false,
            TimeSpan.FromSeconds(30), "pipe closed", new Core.Processes.BrowserRelayDiagnostics(
                "DevTools remote debugging requires a non-default data directory. Specify this using --user-data-dir.\nBrowser exited with code 0.", 0));
        Assert.AreEqual(OperatingSystem.IsWindows(), refused.Contains("Try Chrome for Testing or Firefox", StringComparison.Ordinal));

        var silentExit = BrowserPool.FormatContainedLaunchFailure("Chrome", false, true, false,
            TimeSpan.FromSeconds(30), "pipe closed", new Core.Processes.BrowserRelayDiagnostics("Browser exited with code 0.", 0));
        Assert.AreEqual(OperatingSystem.IsWindows(), silentExit.Contains("default profile", StringComparison.Ordinal));

        var timedOut = BrowserPool.FormatContainedLaunchFailure("Firefox", firefox: true, containerStarted: true, timedOut: true,
            TimeSpan.FromSeconds(30), "canceled", new Core.Processes.BrowserRelayDiagnostics(null, 137));
        StringAssert.Contains(timedOut, "Timed out after 30 s.");
        Assert.IsFalse(timedOut.Contains("Container exited with code 137", StringComparison.Ordinal), "timeout kill exit code must not be reported as a container crash");
    }

    private sealed class SingleProcessSandboxBackend(Sandbox.ISandboxProcess process) : Sandbox.ISandboxBackend
    {
        public Sandbox.SandboxAvailability GetAvailability() => new(true, "fake", null, null, new HashSet<Sandbox.SandboxNetwork> { Sandbox.SandboxNetwork.Off, Sandbox.SandboxNetwork.Hosts, Sandbox.SandboxNetwork.On });

        public Task<Sandbox.ISandboxProcess> StartAsync(Sandbox.SandboxPolicy policy, string commandLine, string? proxyEndpoint, CancellationToken cancellationToken)
            => Task.FromResult(process);
    }

    private sealed class PipeSandboxProcess(Stream input, Stream output, Stream error, Task workerTask, CancellationTokenSource cts, IDisposable extra) : Sandbox.ISandboxProcess
    {
        public int Id => 1;
        public Stream StandardInput { get; } = input;
        public Stream StandardOutput { get; } = output;
        public Stream StandardError { get; } = error;
        public async Task<int> WaitForExitAsync(CancellationToken cancellationToken)
        {
            await workerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }
        public void Kill() => cts.Cancel();
        public async ValueTask DisposeAsync()
        {
            await cts.CancelAsync().ConfigureAwait(false);
            StandardInput.Dispose();
            try { await workerTask.WithinAsync(TestTime.Seconds(5)).ConfigureAwait(false); }
            finally
            {
                StandardOutput.Dispose();
                StandardError.Dispose();
                extra.Dispose();
                cts.Dispose();
            }
        }
    }
}
