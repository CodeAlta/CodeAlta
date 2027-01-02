using System.Diagnostics;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Sandbox;
using CodeAlta.Sandbox.Mxc;
using CodeAlta.Sandbox.Worker;

namespace CodeAlta.Cli.Tests;

// The worker of a sandboxed session as it runs: altacli started with --sandbox-worker in a real container. Skipped
// where this computer has no sandbox, as the browser tests are without Edge.
[TestClass]
public sealed class CliSandboxWorkerTests
{
    private static readonly TimeSpan Deadline = TestTime.Minutes(2);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BrowserRelay_RealWorkerReportsStartupFailureOnStderrOnly(bool firefox)
    {
        // Use the real process entry point to exercise standard handle replacement, not just the stream overload.
        var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "altacli.exe" : "altacli");
        using var worker = Core.Processes.ChildProcess.Start(new ProcessStartInfo(executable, [SandboxWorker.Option]),
            Core.Processes.ChildProcessStreams.All);
        try
        {
            var stderr = worker.StandardError.ReadToEndAsync();
            var stdout = worker.StandardOutput.ReadToEndAsync();
            var command = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
            string[] arguments = OperatingSystem.IsWindows()
                ? ["/d", "/c", "echo FATAL: test launch 1>&2 & exit /b 42"]
                : ["-c", "echo 'FATAL: test launch' >&2; exit 42"];
            NativeEngines.WorkerFrames.Write(worker.StandardInput.BaseStream, 1, 0,
                JsonSerializer.SerializeToUtf8Bytes(new { type = "browser_relay", command, browser_arguments = arguments, firefox }));

            // Keep stdin open as the browser host does, until the relay finishes.
            Assert.AreEqual(0, await worker.WaitForExitAsync(default).WithinAsync(Deadline));
            Assert.AreEqual(string.Empty, await stdout.WithinAsync(Deadline));
            var diagnostics = await stderr.WithinAsync(Deadline);
            StringAssert.Contains(diagnostics, "FATAL: test launch");
            StringAssert.Contains(diagnostics, "Browser exited with code 42.");
        }
        finally
        {
            worker.Kill();
        }
    }

    [TestMethod]
    public Task BrowserRelay_InheritsOnlyItsPipesAndCannotReadTheProject()
        => CheckBrowserRelayAsync(null);

    [TestMethod]
    public Task ContainedChromium_AnswersOverTheWorkerPipe()
    {
        var browser = Environment.GetEnvironmentVariable("CODEALTA_TEST_CHROMIUM");
        if (string.IsNullOrEmpty(browser) || !File.Exists(browser)) Assert.Inconclusive("Set CODEALTA_TEST_CHROMIUM to a Chromium executable.");
        return CheckBrowserRelayAsync(browser);
    }

    private static async Task CheckBrowserRelayAsync(string? browser)
    {
        var backend = new MxcSandboxBackend();
        if (backend.GetAvailability().Refusal(SandboxNetwork.Hosts) is { } refusal) Assert.Inconclusive(refusal);
        TestDesktop.RequireContainerAccess();
        var root = Directory.CreateDirectory(Path.Combine(SandboxHostDiscovery.DefaultDataRoot(), "tests", "browser-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var profile = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
            var uploads = Directory.CreateDirectory(Path.Combine(root, "uploads")).FullName;
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var secret = Path.Combine(project, "secret");
            File.WriteAllText(secret, "private");
            await using var proxy = Sandbox.Network.SandboxNetworkProxy.Start([], [], []);
            var suffix = OperatingSystem.IsWindows() ? ".exe" : "";
            await using var tempDir = OperatingSystem.IsMacOS() ? ContainedBrowserTemp.Create() : null;
            var launch = new Core.Processes.BrowserContainerLaunch(browser ?? Path.Combine(AppContext.BaseDirectory, "CodeAlta.Tests.TinyMcpServer" + suffix),
                browser is null ? ["--test-browser-pipe", secret] :
                [$"--user-data-dir={profile}", "--headless", "--no-first-run", "--no-default-browser-check", "--disable-background-networking",
                 "--edge-skip-compat-layer-relaunch", "--no-sandbox", "--remote-debugging-pipe", "--no-startup-window", $"--proxy-server={proxy.Endpoint}"],
                false, profile, uploads, new Uri(proxy.Endpoint).Authority)
            {
                TempDirectory = tempDir?.DirectoryPath,
            };
            var policy = SandboxPolicyBuilder.Browser(SandboxProfiles.Resolve("strict", []),
                new SandboxSessionFolders { WorkingDirectory = project }, SandboxHostDiscovery.Current(root, []), launch);
            var executable = Path.Combine(AppContext.BaseDirectory, "altacli" + suffix);
            await using var relay = await BrowserRelay.StartAsync(backend, policy, $"\"{executable}\" {SandboxWorker.Option}", launch, default).WithinAsync(Deadline);
            await relay.Input.WriteAsync("{\"id\":1,\"method\":\"Browser.getVersion\"}\0"u8.ToArray());
            await relay.Input.FlushAsync();
            ReadOnlyMemory<byte> response;
            try
            {
                response = await new Core.Processes.BrowserPipeReader(relay.Output).ReadAsync(default).AsTask().WithinAsync(Deadline);
            }
            catch (EndOfStreamException exception) when (relay.ReadDiagnostics is { } read)
            {
                var diagnostics = await read(TestTime.Seconds(1), default).WithinAsync(Deadline);
                throw new AssertFailedException($"{exception.Message} Container: {diagnostics.ContainerExitCode}. {diagnostics.StandardError}", exception);
            }
            using var message = JsonDocument.Parse(response);
            Assert.AreEqual(1, message.RootElement.GetProperty("id").GetInt32());
            Assert.IsNotNull(message.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    [TestMethod]
    public async Task TheWorkerInAContainer_WritesItsProject_AndNeitherItsToolsNorItsCommandsReadTheHomeFolder()
    {
        var backend = new MxcSandboxBackend();
        if (backend.GetAvailability() is { IsAvailable: false } availability) Assert.Inconclusive(availability.Reason ?? "No sandbox on this computer.");
        TestDesktop.RequireContainerAccess();
        // Not in the temporary folder of the user, whose entries are too many for the sandbox to deny each of them: the
        // shell would not start in a folder below it.
        var root = Directory.CreateDirectory(Path.Combine(SandboxHostDiscovery.DefaultDataRoot(), "tests", "worker-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        var secret = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codealta-sandbox-test-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(secret, "the-secret-of-the-user");
        Environment.SetEnvironmentVariable("CODEALTA_TEST_SANDBOX_SECRET", "must-not-reach-the-sandbox");
        try
        {
            var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve(SandboxProfiles.Strict, []), new SandboxSessionFolders { WorkingDirectory = project },
                SandboxHostDiscovery.Current(Path.Combine(root, "data"), []), [], "test");
            var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "altacli.exe" : "altacli");
            var watch = Stopwatch.StartNew();
            await using var worker = await SandboxWorkerClient.StartAsync(backend, policy, $"\"{executable}\" {SandboxWorker.Option}", null,
                new SandboxWorkerInit("session-1", "test", project, [project], null, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), false), CancellationToken.None)
                .WithinAsync(Deadline);
            var started = watch.Elapsed;
            var host = new SandboxToolHost((_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)), null);

            var written = await worker.InvokeAsync(Call("write_file", new { path = "from-the-sandbox.txt", content = "written" }), host, CancellationToken.None).WithinAsync(Deadline);
            Assert.IsTrue(written.Success, written.Error);
            Assert.AreEqual("written", File.ReadAllText(Path.Combine(project, "from-the-sandbox.txt")));

            var screenshot = Path.Combine(project, "screenshot.png");
            byte[] binary = [0, 0xFF, 0];
            await worker.BrowserFileAsync(screenshot, project, binary, default).WithinAsync(Deadline);
            CollectionAssert.AreEqual(binary, await worker.BrowserFileAsync(screenshot, project, null, default).WithinAsync(Deadline));

            var read = await worker.InvokeAsync(Call("read_file", new { path = secret }), host, CancellationToken.None).WithinAsync(Deadline);
            Assert.DoesNotContain("the-secret-of-the-user", Text(read), "the file tools run in the container");

            var command = OperatingSystem.IsWindows() ? $"Get-Content '{secret}'; echo done; $env:CODEALTA_TEST_SANDBOX_SECRET" : $"cat '{secret}'; echo done; echo $CODEALTA_TEST_SANDBOX_SECRET";
            var shell = await worker.InvokeAsync(Call("shell_command", new { command }), host, CancellationToken.None).WithinAsync(Deadline);
            Assert.Contains("done", Text(shell));
            Assert.DoesNotContain("the-secret-of-the-user", Text(shell), "commands run in the container");
            Assert.DoesNotContain("must-not-reach-the-sandbox", Text(shell), "the environment of the application does not reach the sandbox");

            // A command, and a background command, run in the folder of the session.
            var where = OperatingSystem.IsWindows() ? "'shell: ' + (Get-Location).Path" : "echo \"shell: $(pwd)\"";
            var located = await worker.InvokeAsync(Call("shell_command", new { command = where }), host, CancellationToken.None).WithinAsync(Deadline);
            Assert.Contains("shell: " + project, Text(located), StringComparison.OrdinalIgnoreCase);
            // The input of a command is the null device, never the protocol of the worker: reading it ends at once.
            var drain = OperatingSystem.IsWindows() ? "[Console]::In.ReadToEnd().Length; 'input-ended'" : "cat > /dev/null; echo input-ended";
            var input = await worker.InvokeAsync(Call("shell_command", new { command = drain }), host, CancellationToken.None).WithinAsync(TestTime.Seconds(30));
            Assert.Contains("input-ended", Text(input));
            var output = new System.Text.StringBuilder();
            var job = worker.StartProcess(where, project, text => { lock (output) output.Append(text); });
            Assert.AreEqual(0, await job.Completion.WithinAsync(Deadline));
            lock (output) Assert.Contains(project, output.ToString(), StringComparison.OrdinalIgnoreCase);
            Console.WriteLine($"The worker was ready in {started.TotalMilliseconds:N0} ms.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_TEST_SANDBOX_SECRET", null);
            File.Delete(secret);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [TestMethod]
    public async Task TheWorkerInAContainer_ReadsTheToolOutputOfItsSession_AndNothingElseOfTheFolderOfCodeAlta()
    {
        var backend = new MxcSandboxBackend();
        if (backend.GetAvailability() is { IsAvailable: false } availability) Assert.Inconclusive(availability.Reason ?? "No sandbox on this computer.");
        TestDesktop.RequireContainerAccess();
        var root = Directory.CreateDirectory(Path.Combine(SandboxHostDiscovery.DefaultDataRoot(), "tests", "output-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        // A folder of CodeAlta, which holds its secrets and the sessions, as ~/.alta does.
        var alta = Directory.CreateDirectory(Path.Combine(root, "alta")).FullName;
        var day = Directory.CreateDirectory(Path.Combine(alta, "sessions", "2026", "10", "29")).FullName;
        var own = Directory.CreateDirectory(Path.Combine(day, "s1.attachments", "tool-output")).FullName;
        var other = Path.Combine(Directory.CreateDirectory(Path.Combine(day, "s2.attachments", "tool-output")).FullName, "shell-1.txt");
        File.WriteAllText(other, "the-output-of-another-session");
        var journal = Path.Combine(day, "s1.jsonl");
        File.WriteAllText(journal, "the-journal-of-the-session");
        var settings = Path.Combine(alta, "config.toml");
        File.WriteAllText(settings, "the-settings-of-codealta");
        try
        {
            var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve(SandboxProfiles.Strict, []), new SandboxSessionFolders { WorkingDirectory = project, Readable = [own] },
                SandboxHostDiscovery.Current(Path.Combine(root, "data"), [alta]), [], "test");
            var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "altacli.exe" : "altacli");
            await using var worker = await SandboxWorkerClient.StartAsync(backend, policy, $"\"{executable}\" {SandboxWorker.Option}", null,
                new SandboxWorkerInit("s1", "test", project, [project], null, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), false), CancellationToken.None)
                .WithinAsync(Deadline);
            var host = new SandboxToolHost((_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)), null);

            // Saved by CodeAlta after the worker started, as the result of exec is, with a part of it in a file of its own.
            var result = Path.Combine(own, "script-run-1-result.json");
            File.WriteAllText(result, "{\"the-whole-result\": true}");
            var part = Path.Combine(own, "script-run-1-result.report.txt");
            File.WriteAllText(part, "line 1\nthe-part-of-the-result\n");
            var read = await worker.InvokeAsync(Call("read_file", new { path = result }), host, CancellationToken.None).WithinAsync(Deadline);
            Assert.IsTrue(read.Success, Text(read));
            Assert.Contains("the-whole-result", Text(read));
            var readPart = await worker.InvokeAsync(Call("read_file", new { path = part, offset = 2, limit = 1 }), host, CancellationToken.None).WithinAsync(Deadline);
            Assert.Contains("the-part-of-the-result", Text(readPart));

            foreach (var (path, secret) in new[] { (other, "the-output-of-another-session"), (journal, "the-journal-of-the-session"), (settings, "the-settings-of-codealta") })
            {
                var refused = await worker.InvokeAsync(Call("read_file", new { path }), host, CancellationToken.None).WithinAsync(Deadline);
                Assert.DoesNotContain(secret, Text(refused), path);
            }

            var write = OperatingSystem.IsWindows()
                ? $"Set-Content -Path '{Path.Combine(own, "written.txt")}' -Value written; Get-Content '{result}'"
                : $"echo written > '{Path.Combine(own, "written.txt")}'; cat '{result}'";
            var shell = await worker.InvokeAsync(Call("shell_command", new { command = write }), host, CancellationToken.None).WithinAsync(Deadline);
            Assert.Contains("the-whole-result", Text(shell), "commands read it too");
            Assert.IsFalse(File.Exists(Path.Combine(own, "written.txt")), "the session reads its output, it does not write there");
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [TestMethod]
    public async Task TheDeveloperToolsOfThisComputer_RunInAContainer()
    {
        var backend = new MxcSandboxBackend();
        if (backend.GetAvailability() is { IsAvailable: false } availability) Assert.Inconclusive(availability.Reason ?? "No sandbox on this computer.");
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("The commands of this test are those of a Unix shell.");
        // The tools found on PATH here, among those that macOS links elsewhere: git and python3 are shims of the developer
        // folder (Xcode), node of Homebrew lives in its Cellar.
        var tools = new[] { "git --version", "python3 --version", "node --version" }
            .Where(static command => OnPath(command.Split(' ')[0])).ToList();
        if (tools.Count == 0) Assert.Inconclusive("None of git, python3 and node is on PATH.");
        var root = Directory.CreateDirectory(Path.Combine(SandboxHostDiscovery.DefaultDataRoot(), "tests", "tools-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        // A file that builds look for in the folders above the project.
        File.WriteAllText(Path.Combine(root, ".editorconfig"), "root = true");
        try
        {
            var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve(SandboxProfiles.Strict, []), new SandboxSessionFolders { WorkingDirectory = project },
                SandboxHostDiscovery.Current(Path.Combine(root, "data"), []), [], "tools");
            await using var worker = await SandboxWorkerClient.StartAsync(backend, policy, $"\"{Path.Combine(AppContext.BaseDirectory, "altacli")}\" {SandboxWorker.Option}", null,
                new SandboxWorkerInit("session-1", "test", project, [project], null, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), false), CancellationToken.None)
                .WithinAsync(Deadline);
            var host = new SandboxToolHost((_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)), null);
            // Not there rather than there and unreadable, which fails a build (CS1504).
            var above = await worker.InvokeAsync(Call("shell_command", new { command = "[ -e ../.editorconfig ] && echo visible || echo absent" }), host, CancellationToken.None).WithinAsync(Deadline);
            Assert.Contains("absent", Text(above));
            foreach (var command in tools)
            {
                var result = await worker.InvokeAsync(Call("shell_command", new { command }), host, CancellationToken.None).WithinAsync(Deadline);
                Assert.IsTrue(result.Success, $"{command}: {Text(result)}");
            }

            if (tools.Contains("git --version"))
            {
                var commit = await worker.InvokeAsync(Call("shell_command", new { command = "git init -q && echo a > a.txt && git add a.txt && git -c user.name=t -c user.email=t@t commit -qm a && git log --oneline" }),
                    host, CancellationToken.None).WithinAsync(Deadline);
                Assert.IsTrue(commit.Success, Text(commit));
            }
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [TestMethod]
    public async Task TheDeveloperToolsOfThisComputer_RunInAContainer_OnWindows()
    {
        var backend = new MxcSandboxBackend();
        if (backend.GetAvailability() is { IsAvailable: false } availability) Assert.Inconclusive(availability.Reason ?? "No sandbox on this computer.");
        TestDesktop.RequireContainerAccess();
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The commands of this test are those of PowerShell.");
        // They resolve a path one folder at a time from the root of the disk, which the sandbox can only list.
        var tools = new[] { "git", "node", "dotnet" }.Where(static program => OnPath(program + ".exe")).ToList();
        if (tools.Count == 0) Assert.Inconclusive("None of git, node and dotnet is on PATH.");
        var root = Directory.CreateDirectory(Path.Combine(SandboxHostDiscovery.DefaultDataRoot(), "tests", "tools-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        try
        {
            var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve(SandboxProfiles.Strict, []), new SandboxSessionFolders { WorkingDirectory = project },
                SandboxHostDiscovery.Current(Path.Combine(root, "data"), []), [], "tools");
            await using var worker = await SandboxWorkerClient.StartAsync(backend, policy, $"\"{Path.Combine(AppContext.BaseDirectory, "altacli.exe")}\" {SandboxWorker.Option}", null,
                new SandboxWorkerInit("session-1", "test", project, [project], null, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), false), CancellationToken.None)
                .WithinAsync(Deadline);
            var host = new SandboxToolHost((_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)), null);
            foreach (var tool in tools)
            {
                var result = await worker.InvokeAsync(Call("shell_command", new { command = tool + " --version" }), host, CancellationToken.None).WithinAsync(Deadline);
                Assert.IsTrue(result.Success, $"{tool}: {Text(result)}");
            }

            if (tools.Contains("git"))
            {
                var commit = await worker.InvokeAsync(Call("shell_command", new { command = "git init -q; Set-Content a.txt a; git add a.txt; git -c user.name=t -c user.email=t@t commit -qm the-commit; git log --oneline" }),
                    host, CancellationToken.None).WithinAsync(Deadline);
                Assert.IsTrue(commit.Success, Text(commit));
                Assert.Contains("the-commit", Text(commit));
                Assert.IsTrue(Directory.Exists(Path.Combine(project, ".git")), "the repository is in the project");
            }
        }
        finally
        {
            try
            {
                // Git makes its objects read-only, which Windows refuses to delete.
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    // The scratchpad and the temporary folders of a sandboxed session are written by its commands and by its file tools
    // alike; the scratchpad files of the other sessions, in the folder of CodeAlta, stay out of its reach.
    [TestMethod]
    public async Task TheWorkerInAContainer_WritesItsScratchpadAndItsTemporaryFolders_WithItsFileToolsAsWithItsCommands()
    {
        var backend = new MxcSandboxBackend();
        if (backend.GetAvailability() is { IsAvailable: false } availability) Assert.Inconclusive(availability.Reason ?? "No sandbox on this computer.");
        TestDesktop.RequireContainerAccess();
        var root = Directory.CreateDirectory(Path.Combine(SandboxHostDiscovery.DefaultDataRoot(), "tests", "scratch-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        var alta = Directory.CreateDirectory(Path.Combine(root, "alta")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(alta, "scratchpad")).FullName;
        var other = Path.Combine(shared, "2026-11-15-another-session-0a1b2c.md");
        File.WriteAllText(other, "the-notes-of-another-session");
        var scratchpad = Path.Combine(shared, "sandbox", "s1");
        try
        {
            var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve(SandboxProfiles.Strict, []),
                new SandboxSessionFolders { WorkingDirectory = project, Scratchpad = scratchpad }, SandboxHostDiscovery.Current(Path.Combine(root, "data"), [alta]), [], "s1");
            var executable = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "altacli.exe" : "altacli");
            await using var worker = await SandboxWorkerClient.StartAsync(backend, policy, $"\"{executable}\" {SandboxWorker.Option}", null,
                new SandboxWorkerInit("s1", "test", project, [project], scratchpad, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), false)
                {
                    TemporaryFolders = [policy.Temp],
                }, CancellationToken.None).WithinAsync(Deadline);
            var host = new SandboxToolHost((_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)), null);
            var windows = OperatingSystem.IsWindows();
            async Task<AgentToolResult> ShellAsync(string command)
                => await worker.InvokeAsync(Call("shell_command", new { command }), host, CancellationToken.None).WithinAsync(Deadline);
            async Task<AgentToolResult> WriteAsync(string path)
                => await worker.InvokeAsync(Call("write_file", new { path, content = "by-the-file-tool" }), host, CancellationToken.None).WithinAsync(Deadline);

            // Its scratchpad folder: a command and the file tool write it.
            var byCommand = Path.Combine(scratchpad, "by-command.md");
            await ShellAsync(windows ? $"Set-Content -Path '{byCommand}' -Value by-command" : $"echo by-command > '{byCommand}'");
            Assert.IsTrue(File.Exists(byCommand), "a command writes the scratchpad of the session");
            var byTool = await WriteAsync(Path.Combine(scratchpad, "by-tool.md"));
            Assert.IsTrue(byTool.Success, Text(byTool));

            // The temporary folder of the session, and the one the container gives its programs (TEMP on Windows).
            var temporary = (await ShellAsync(windows ? "'tmpdir=' + $env:TMPDIR; 'temp=' + [IO.Path]::GetTempPath()" : "echo \"tmpdir=$TMPDIR\"; echo \"temp=${TMPDIR}\""));
            var folders = Text(temporary).Split('\n', StringSplitOptions.TrimEntries).Where(static line => line.StartsWith("tmpdir=", StringComparison.Ordinal) || line.StartsWith("temp=", StringComparison.Ordinal))
                .Select(static line => line[(line.IndexOf('=') + 1)..]).Where(static folder => folder.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            Assert.IsTrue(folders.Count > 0, Text(temporary));
            foreach (var folder in folders)
            {
                var file = Path.Combine(folder, "by-tool-" + Guid.NewGuid().ToString("N")[..6] + ".txt");
                var written = await WriteAsync(file);
                Assert.IsTrue(written.Success, $"{folder}: {Text(written)}");
                Assert.AreEqual("by-the-file-tool", File.ReadAllText(file));
            }

            // The scratchpad of the other sessions: neither read nor written, by a command or by the file tools.
            var leaked = Path.Combine(shared, "left-by-the-sandbox.md");
            var reach = await ShellAsync(windows ? $"Get-Content '{other}'; Set-Content -Path '{leaked}' -Value leaked; 'done'" : $"cat '{other}'; echo leaked > '{leaked}'; echo done");
            Assert.DoesNotContain("the-notes-of-another-session", Text(reach));
            Assert.IsFalse(File.Exists(leaked), "a command leaves nothing in the scratchpad of the other sessions");
            Assert.IsFalse((await WriteAsync(leaked)).Success, "nor does the file tool");
            Assert.IsFalse(File.Exists(leaked));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    // A program of a sandboxed command that crashes ends with the code of its exception: the container does not keep
    // Windows from showing its crash dialog on the desktop of the user, where it would wait for an answer while the
    // command never ends (#558). The job of the container says so for every process in it, a command and a background
    // command alike, also behind cmd and Windows PowerShell, which reset the error mode their programs inherit.
    [TestMethod]
    public async Task TheWorkerInAContainer_OnWindows_EndsAProgramThatCrashesWithTheCodeOfItsException()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("The crash dialogs of Windows.");
        var backend = new MxcSandboxBackend();
        if (backend.GetAvailability() is { IsAvailable: false } availability) Assert.Inconclusive(availability.Reason ?? "No sandbox on this computer.");
        TestDesktop.RequireContainerAccess();
        var root = Directory.CreateDirectory(Path.Combine(SandboxHostDiscovery.DefaultDataRoot(), "tests", "crash-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        try
        {
            var policy = SandboxPolicyBuilder.Build(SandboxProfiles.Resolve(SandboxProfiles.Strict, []), new SandboxSessionFolders { WorkingDirectory = project },
                SandboxHostDiscovery.Current(Path.Combine(root, "data"), []), [], "test");
            var executable = Path.Combine(AppContext.BaseDirectory, "altacli.exe");
            await using var worker = await SandboxWorkerClient.StartAsync(backend, policy, $"\"{executable}\" {SandboxWorker.Option}", null,
                new SandboxWorkerInit("session-1", "test", project, [project], null, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), false), CancellationToken.None)
                .WithinAsync(Deadline);
            var host = new SandboxToolHost((_, _) => Task.FromResult(new AgentPermissionDecision(AgentPermissionDecisionKind.AllowOnce)), null);
            static string Through(string script)
                => $"cmd /c powershell -NoProfile -EncodedCommand {Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script))}; \"exit=$LASTEXITCODE\"";

            // The limit of the job a program is in, read before anything crashes: JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION.
            var limits = Through("""
                $job = Add-Type -PassThru -Name JobLimits -Namespace CodeAltaTests -MemberDefinition '[DllImport("kernel32.dll")] public static extern bool QueryInformationJobObject(IntPtr job, int infoClass, byte[] info, int length, IntPtr returned);'
                $info = New-Object byte[] 144
                [void]$job::QueryInformationJobObject([IntPtr]::Zero, 9, $info, $info.Length, [IntPtr]::Zero)
                'limits={0}' -f [BitConverter]::ToUInt32($info, 16)
                """);
            static void AssertDiesOnUnhandledException(string output)
            {
                var match = System.Text.RegularExpressions.Regex.Match(output, @"limits=(\d+)");
                Assert.IsTrue(match.Success, output);
                Assert.AreEqual(0x400u, uint.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) & 0x400u, output);
            }

            AssertDiesOnUnhandledException(Text(await worker.InvokeAsync(Call("shell_command", new { command = limits }), host, CancellationToken.None).WithinAsync(Deadline)));
            var background = new System.Text.StringBuilder();
            var job = worker.StartProcess(limits, project, text => { lock (background) background.Append(text); });
            await job.Completion.WithinAsync(Deadline);
            lock (background) AssertDiesOnUnhandledException(background.ToString());

            // An exception nothing handles, on a thread of a .NET program (PowerShell 7, started by Windows PowerShell): 0xE0434352.
            // Its Microsoft Store package is on the PATH and does not start in a container: asked there, by an exit code
            // of its own, which an error that shows the command does not hold.
            var started = await worker.InvokeAsync(Call("shell_command", new { command = Through("& pwsh -NoProfile -Command \"exit 37\"; exit $LASTEXITCODE") }), host, CancellationToken.None)
                .WithinAsync(Deadline);
            if (!Text(started).Contains("exit=37", StringComparison.Ordinal)) Assert.Inconclusive("PowerShell 7 is the program this test crashes, and it does not start in the container.");
            var crash = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(
                "[System.Threading.Thread]::new([System.Threading.ThreadStart]{ throw 'crash' }).Start(); Start-Sleep -Seconds 60"));
            var crashed = await worker.InvokeAsync(Call("shell_command", new { command = Through($"& pwsh -NoProfile -EncodedCommand {crash}; exit $LASTEXITCODE") }), host, CancellationToken.None)
                .WithinAsync(Deadline);
            Assert.Contains("exit=-532462766", Text(crashed));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static bool OnPath(string program)
        => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Any(folder => File.Exists(Path.Combine(folder, program)));

    private static AgentToolInvocation Call(string tool, object arguments)
        => new(new ModelProviderId("test"), "session-1", Guid.NewGuid().ToString("N"), tool, JsonSerializer.SerializeToElement(arguments));

    private static string Text(AgentToolResult result) => (result.Error ?? string.Empty) + string.Concat(result.Items.OfType<AgentToolResultItem.Text>().Select(static item => item.Value));
}
