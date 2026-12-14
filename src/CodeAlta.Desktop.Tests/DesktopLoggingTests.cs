using CodeAlta.Desktop;
using NeoAstra;
using XenoAtom.Logging;

namespace CodeAlta.Desktop.Tests;

[TestClass]
[DoNotParallelize]
public sealed class DesktopLoggingTests
{
    private static DesktopLaunchOptions Launch(string root)
        => new(root, Path.Combine(root, "catalog"), new(root, null, null, null));

    [TestMethod]
    public void Startup_InitializesLoggingBeforeHostWorkAndFlushesToDesktopRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-desktop-logging-" + Guid.NewGuid().ToString("N"));
        var previousError = Console.Error;
        using var error = new StringWriter();
        Assert.IsFalse(LogManager.IsInitialized);
        try
        {
            Console.SetError(error);
            Assert.AreEqual(0, DesktopApplication.Run(Launch(root), _ =>
            {
                Assert.IsTrue(LogManager.IsInitialized);
                LogManager.GetLogger("CodeAlta.Desktop.Test").Info("desktop logging regression");
                return 0;
            }));
            Assert.IsFalse(LogManager.IsInitialized);
            var logs = Directory.GetFiles(Path.Combine(root, "logs"));
            Assert.IsTrue(logs.Any(path => File.ReadAllText(path).Contains("desktop logging regression", StringComparison.Ordinal)));
            Assert.AreEqual(string.Empty, error.ToString());
        }
        finally
        {
            LogManager.Shutdown();
            Console.SetError(previousError);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void Startup_WritesTheDebugLevelOfTheLoggersADeveloperNames()
    {
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-desktop-logging-" + Guid.NewGuid().ToString("N"));
        var previous = Environment.GetEnvironmentVariable("CODEALTA_DEBUG_LOGGERS");
        Assert.IsFalse(LogManager.IsInitialized);
        try
        {
            Environment.SetEnvironmentVariable("CODEALTA_DEBUG_LOGGERS", "CodeAlta.ClaudeCode.Protocol");
            Assert.AreEqual(0, DesktopApplication.Run(Launch(root), _ =>
            {
                LogManager.GetLogger("CodeAlta.ClaudeCode.Protocol").Debug("protocol line of the regression");
                LogManager.GetLogger("CodeAlta.Desktop.Test").Debug("other debug line of the regression");
                return 0;
            }));
            var text = string.Concat(Directory.GetFiles(Path.Combine(root, "logs")).Select(File.ReadAllText));
            StringAssert.Contains(text, "protocol line of the regression");
            Assert.IsFalse(text.Contains("other debug line of the regression", StringComparison.Ordinal), "Only the loggers named are written at the Debug level.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEALTA_DEBUG_LOGGERS", previous);
            LogManager.Shutdown();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void DebugLoggers_AreTheNamesOfTheList()
    {
        CollectionAssert.AreEqual(Array.Empty<string>(), DesktopLogging.DebugLoggers(null).ToArray());
        CollectionAssert.AreEqual(Array.Empty<string>(), DesktopLogging.DebugLoggers("  ").ToArray());
        CollectionAssert.AreEqual(new[] { "CodeAlta.ClaudeCode.Protocol", "CodeAlta.Desktop" },
            DesktopLogging.DebugLoggers(" CodeAlta.ClaudeCode.Protocol ; CodeAlta.Desktop,,CodeAlta.ClaudeCode.Protocol").ToArray());
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    public void Startup_DoesNotReplaceOrShutDownAnExistingLogger(int result)
    {
        Assert.IsFalse(LogManager.IsInitialized);
        LogManager.InitializeForAsync(new LogManagerConfig());
        try
        {
            Assert.AreEqual(result, DesktopApplication.Run(Launch("unused-existing-logger-root"), _ => result));
            Assert.IsTrue(LogManager.IsInitialized);
            var failure = new InvalidOperationException("borrowed logging failure");
            Assert.AreSame(failure, Assert.ThrowsExactly<InvalidOperationException>(() =>
                DesktopApplication.Run(Launch("unused-existing-logger-root"), _ => throw failure)));
            Assert.IsTrue(LogManager.IsInitialized);
        }
        finally { LogManager.Shutdown(); }
    }

    [TestMethod]
    public void Startup_ThrownNativeFailureIsPersistedBeforeRethrowWithoutClosingLogging()
    {
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-desktop-logging-" + Guid.NewGuid().ToString("N"));
        var failure = new NeoAstraNativeLibraryException("Could not load libneoastra_native.so",
            new DllNotFoundException("libwebkitgtk-6.0.so.4 and libjavascriptcoregtk-6.0.so.1: cannot open shared object file"));
        var previousError = Console.Error;
        using var error = new StringWriter();
        Assert.IsFalse(LogManager.IsInitialized);
        try
        {
            Console.SetError(error);
            var caught = Assert.ThrowsExactly<NeoAstraNativeLibraryException>(() => DesktopApplication.Run(Launch(root), _ => throw failure));
            Assert.AreSame(failure, caught, "Reporting must not swallow or replace the startup exception.");
            Assert.IsTrue(LogManager.IsInitialized, "A thrown run does not prove retained callbacks have stopped.");
            // Read before any fixture shutdown: an async log merely queued at return is not sufficient.
            var text = ReadLogs(root);
            StringAssert.Contains(text, "Could not load libneoastra_native.so");
            StringAssert.Contains(text, "System.DllNotFoundException");
            StringAssert.Contains(text, "libwebkitgtk-6.0.so.4");
            StringAssert.Contains(text, "libjavascriptcoregtk-6.0.so.1");
            StringAssert.Contains(error.ToString(), "libwebkitgtk-6.0.so.4");
            StringAssert.Contains(error.ToString(), "libjavascriptcoregtk-6.0.so.1");
        }
        finally
        {
            LogManager.Shutdown();
            Console.SetError(previousError);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void Startup_FailedResultPersistsQueuedFailureAndExitCodeBeforeReturning()
    {
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-desktop-logging-" + Guid.NewGuid().ToString("N"));
        var previousError = Console.Error;
        using var error = new StringWriter();
        Assert.IsFalse(LogManager.IsInitialized);
        try
        {
            Console.SetError(error);
            Assert.AreEqual(17, DesktopApplication.Run(Launch(root), _ =>
            {
                // Models an inner startup boundary which already reported its exception and returned failure.
                LogManager.GetLogger("CodeAlta.Desktop.Test").Info("preceding startup diagnostic");
                DesktopLogging.ReportFailure(new DllNotFoundException("missing native dependency"), "native startup failed");
                return 17;
            }));
            Assert.IsTrue(LogManager.IsInitialized);
            var text = ReadLogs(root);
            StringAssert.Contains(text, "preceding startup diagnostic");
            StringAssert.Contains(text, "native startup failed");
            StringAssert.Contains(text, "missing native dependency");
            StringAssert.Contains(text, "exit code 17");
            StringAssert.Contains(error.ToString(), "exit code 17");
            StringAssert.Contains(error.ToString(), "System.DllNotFoundException: missing native dependency");
        }
        finally
        {
            LogManager.Shutdown();
            Console.SetError(previousError);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void UnconfirmedShutdown_KeepsLoggerAvailableForRetainedWork(bool throws)
    {
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-desktop-logging-" + Guid.NewGuid().ToString("N"));
        Assert.IsFalse(LogManager.IsInitialized);
        try
        {
            Action? retainedCallback = null;
            var failure = new InvalidOperationException("unconfirmed startup failure");
            int Run(DesktopLaunchOptions _)
            {
                var logger = LogManager.GetLogger("CodeAlta.Desktop.Test");
                retainedCallback = () => logger.Warn("retained work can still log");
                if (throws) throw failure;
                return 1;
            }
            if (throws)
                Assert.AreSame(failure, Assert.ThrowsExactly<InvalidOperationException>(() => DesktopApplication.Run(Launch(root), Run)));
            else Assert.AreEqual(1, DesktopApplication.Run(Launch(root), Run));
            Assert.IsTrue(LogManager.IsInitialized);
            StringAssert.Contains(ReadLogs(root), throws ? "unconfirmed startup failure" : "exit code 1");
            retainedCallback!();
            LogManager.Shutdown(); // Only the fixture retires the retained callback and its logger.
            StringAssert.Contains(ReadLogs(root), "retained work can still log");
        }
        finally
        {
            LogManager.Shutdown();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void CommandLine_StartupFailureStillReturnsOneWithPersistedInnerException()
    {
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-desktop-logging-" + Guid.NewGuid().ToString("N"));
        var catalog = Directory.CreateTempSubdirectory("codealta-test-catalog-");
        var previousError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.IsFalse(LogManager.IsInitialized);
        try
        {
            Console.SetError(error);
            var failure = new NeoAstraNativeLibraryException("native startup unavailable", new DllNotFoundException("missing WebKitGTK dependency"));
            var copy = catalog.FullName;
            var result = DesktopCommandLine.Run(["--data-root", root, "--catalog-root", copy, "--allow-catalog-cache", "--allow-owned-host",
                "--project-root", copy, "--discovery-home", copy, "--instruction-root", copy, "--builtin-skill-root", copy], output, error,
                options => DesktopApplication.Run(options, _ => throw failure));
            Assert.AreEqual(1, result);
            Assert.AreEqual(string.Empty, output.ToString());
            StringAssert.Contains(error.ToString(), "missing WebKitGTK dependency");
            StringAssert.Contains(ReadLogs(root), "missing WebKitGTK dependency");
            Assert.IsTrue(LogManager.IsInitialized);
        }
        finally
        {
            LogManager.Shutdown();
            Console.SetError(previousError);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            catalog.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void FlushPending_PreservesCaptureAndWriterForLaterDiagnosticsWithoutExposingMarkers()
    {
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-desktop-logging-" + Guid.NewGuid().ToString("N"));
        Assert.IsFalse(LogManager.IsInitialized);
        try
        {
            var capture = DesktopLogging.Initialize(root, out var flushPending)!;
            var logger = LogManager.GetLogger("CodeAlta.Desktop.Test");
            logger.Warn("before failure boundary");
            flushPending!();
            Assert.IsTrue(LogManager.IsInitialized);
            StringAssert.Contains(ReadLogs(root), "before failure boundary");
            Assert.HasCount(1, capture.Snapshot().Rows);
            logger.Warn("after failure boundary");
            flushPending();
            StringAssert.Contains(ReadLogs(root), "after failure boundary");
            Assert.HasCount(2, capture.Snapshot().Rows);
            Assert.IsFalse(ReadLogs(root).Contains("CodeAlta.Desktop.LogFlush", StringComparison.Ordinal));
        }
        finally
        {
            LogManager.Shutdown();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void AFailureReportedAfterTheLogEnded_IsWrittenToStandardError_AndNeverThrows()
    {
        // The handlers of unhandled exceptions and of unobserved tasks stay for the life of the process: a finalizer
        // that reports a task after the log ended must not throw there, which would end the process.
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-desktop-logging-" + Guid.NewGuid().ToString("N"));
        var previousError = Console.Error;
        using var error = new StringWriter();
        Assert.IsFalse(LogManager.IsInitialized);
        try
        {
            Assert.IsNotNull(DesktopLogging.Initialize(root));
            LogManager.Shutdown();
            Console.SetError(error);

            DesktopLogging.ReportUnobservedTask(new AggregateException(new InvalidOperationException("late task failure")));
            DesktopLogging.ReportFailure(new InvalidOperationException("late failure"), "Late failure.");

            StringAssert.Contains(error.ToString(), "late task failure");
            StringAssert.Contains(error.ToString(), "Late failure.");
        }
        finally
        {
            Console.SetError(previousError);
            LogManager.Shutdown();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void Initialize_RotatesExistingNonEmptyLogOnStartup()
    {
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-desktop-logging-" + Guid.NewGuid().ToString("N"));
        Assert.IsFalse(LogManager.IsInitialized);
        try
        {
            Assert.IsNotNull(DesktopLogging.Initialize(root, out var firstFlush));
            LogManager.GetLogger("CodeAlta.Desktop").Warn("previous run force exit diagnostic");
            firstFlush!();
            LogManager.Shutdown();

            Assert.IsNotNull(DesktopLogging.Initialize(root, out var secondFlush));
            LogManager.GetLogger("CodeAlta.Desktop").Warn("second run started");
            secondFlush!();
            LogManager.Shutdown();

            var files = Directory.GetFiles(Path.Combine(root, "logs"), "codealta*.log");
            Assert.IsGreaterThanOrEqualTo(2, files.Length, "Restarting should archive the previous run's codealta.log.");
            var current = File.ReadAllText(Path.Combine(root, "logs", "codealta.log"));
            StringAssert.Contains(current, "second run started");
            Assert.IsFalse(current.Contains("previous run force exit diagnostic", StringComparison.Ordinal));
            var archived = string.Concat(files.Where(path => !string.Equals(Path.GetFileName(path), "codealta.log", StringComparison.OrdinalIgnoreCase))
                .Select(File.ReadAllText));
            StringAssert.Contains(archived, "previous run force exit diagnostic");
        }
        finally
        {
            LogManager.Shutdown();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void Initialize_FallsBackToAppendModeWhenExistingLogCannotBeRenamed()
    {
        var root = Path.Combine(Path.GetTempPath(), "CodeAlta-desktop-logging-" + Guid.NewGuid().ToString("N"));
        Assert.IsFalse(LogManager.IsInitialized);
        try
        {
            var logsDir = Path.Combine(root, "logs");
            Directory.CreateDirectory(logsDir);
            var logPath = Path.Combine(logsDir, "codealta.log");
            using (var seed = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                // Seed above the 10 MiB rolling threshold to verify fallback disables rolling and still appends.
                seed.SetLength(10L * 1024 * 1024 + 64);
            }

            // Hold codealta.log open allowing concurrent reads/writes but denying rename/delete on Windows.
            using (var readerLock = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                Assert.IsNotNull(DesktopLogging.Initialize(root, out var flush));
                LogManager.GetLogger("CodeAlta.Desktop").Warn("appended while locked");
                flush!();
                LogManager.Shutdown();
            }

            using var verifyStream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            verifyStream.Seek(Math.Max(0, verifyStream.Length - 8192), SeekOrigin.Begin);
            using var reader = new StreamReader(verifyStream);
            var tail = reader.ReadToEnd();
            StringAssert.Contains(tail, "appended while locked");
            if (OperatingSystem.IsWindows())
            {
                StringAssert.Contains(tail, "Startup log rotation could not archive the previous codealta.log");
            }
        }
        finally
        {
            LogManager.Shutdown();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static string ReadLogs(string root)
        => string.Concat(Directory.GetFiles(Path.Combine(root, "logs")).Select(path =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }));
}
