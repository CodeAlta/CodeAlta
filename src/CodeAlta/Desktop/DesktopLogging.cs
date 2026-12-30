using CodeAlta.Agent.Runtime;
using CodeAlta.Catalog.Logging;
using XenoAtom.Logging;
using XenoAtom.Logging.Formatters;
using XenoAtom.Logging.Writers;

namespace CodeAlta.Desktop;

internal static class DesktopLogging
{
    private const string FailureLoggerName = "CodeAlta.Desktop.Startup";
    internal const int RetainedLogFileCountLimit = 20;

    internal static DesktopLogCapture? Initialize(string dataRoot)
        => Initialize(dataRoot, null, out _);

    internal static DesktopLogCapture? Initialize(string dataRoot, out Action? flushPending)
        => Initialize(dataRoot, null, out flushPending);

    /// <summary>Starts the log of the application: a file under <paramref name="dataRoot"/> and the rows of the log viewer.</summary>
    /// <param name="dataRoot">The folder of the data of the window.</param>
    /// <param name="settings">Reads the levels of the features (<c>[logging]</c>); null for the defaults.</param>
    /// <param name="flushPending">Writes what is waiting in the queue to the file; null when the log was started elsewhere.</param>
    /// <returns>The rows of the log viewer; null when the log was started elsewhere.</returns>
    internal static DesktopLogCapture? Initialize(string dataRoot, Func<LoggingSettings>? settings, out Action? flushPending)
        => Initialize(dataRoot, settings, masker: null, out flushPending);

    /// <summary>Starts the log of the application, with the secrets of the machine masked in its file and its rows.</summary>
    /// <param name="dataRoot">The folder of the data of the window.</param>
    /// <param name="settings">Reads the levels of the features (<c>[logging]</c>); null for the defaults.</param>
    /// <param name="masker">Masks the secrets of the machine; null masks nothing.</param>
    /// <param name="flushPending">Writes what is waiting in the queue to the file; null when the log was started elsewhere.</param>
    /// <returns>The rows of the log viewer; null when the log was started elsewhere.</returns>
    internal static DesktopLogCapture? Initialize(string dataRoot, Func<LoggingSettings>? settings, AgentSecretMasker? masker, out Action? flushPending)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        flushPending = null;
        if (LogManager.IsInitialized) return null;
        var directory = Path.Combine(dataRoot, "logs");
        Directory.CreateDirectory(directory);
        var config = new LogManagerConfig
        {
            ErrorHandler = static failure => Console.Error.WriteLine($"[CodeAlta desktop logging] {failure.Exception.Message}"),
        };
        config.RootLogger.MinimumLevel = LogLevel.Warn;
        var capture = new DesktopLogCapture();
        config.RootLogger.Writers.Add(new DesktopCaptureLogWriter(capture) { Masker = masker });
        var logPath = Path.Combine(directory, "codealta.log");
        LogFormatter formatter = masker is null ? StandardLogFormatter.Instance : new AgentSecretMaskingLogFormatter(StandardLogFormatter.Instance, masker);
        var file = CreateFileWriter(logPath, formatter, out var rotationFailure);
        config.RootLogger.Writers.Add(file);
        // The levels of the features come from [logging]; a developer also looks closer at some loggers, for instance
        // what the Claude Code CLI sends (CODEALTA_DEBUG_LOGGERS=CodeAlta.ClaudeCode.Protocol): they are written at the
        // Debug level whatever the level of their feature.
        capture.Levels = new DesktopLogLevels(config, DebugLoggers(Environment.GetEnvironmentVariable("CODEALTA_DEBUG_LOGGERS")));
        capture.Levels.Apply(ReadSettings(settings));
        // A failure ending the run must not be dropped if retained work has filled the ordinary queue.
        config.GetLoggerConfig(FailureLoggerName).OverflowMode = LoggerOverflowMode.Block;

        // XenoAtom.Logging has no non-disposing queue flush. A private marker passes through the same
        // async queue after the preceding diagnostics, then flushes the file without retiring its writers.
        var flush = new PendingLogFlush(file);
        var flushConfig = config.GetLoggerConfig(PendingLogFlush.LoggerName);
        flushConfig.MinimumLevel = LogLevel.Fatal;
        flushConfig.IncludeParentWriters = false; // The marker is not a diagnostic or a captured row.
        flushConfig.OverflowMode = LoggerOverflowMode.Block;
        flushConfig.Writers.Add(flush);
        LogManager.InitializeForAsync(config);
        if (rotationFailure is not null)
        {
            LogManager.GetLogger("CodeAlta.Desktop").Warn(rotationFailure,
                "Startup log rotation could not archive the previous codealta.log; continuing in append mode.");
        }
        flushPending = flush.Wait;
        // An exception no code catches, or a task whose failure nobody awaits, is written down: otherwise a part of
        // the application that stopped working leaves nothing to investigate.
        AppDomain.CurrentDomain.UnhandledException += static (_, args) =>
            ReportFailure(args.ExceptionObject as Exception, $"Unhandled exception (terminating: {args.IsTerminating}).");
        TaskScheduler.UnobservedTaskException += static (_, args) => ReportUnobservedTask(args.Exception);
        return capture;
    }

    // Perform startup archival before constructing FileLogWriter so a locked file on Windows never triggers
    // FileLogWriter's throwing constructor path (which would leak an undisposed FileStream). When the existing
    // file cannot be renamed, disable size/interval rolling so appends still succeed even past 10 MiB.
    private static FileLogWriter CreateFileWriter(string logPath, LogFormatter formatter, out Exception? rotationFailure)
    {
        rotationFailure = TryRotateExistingLogOnStartup(logPath, RetainedLogFileCountLimit);
        var rollingAvailable = rotationFailure is null;
        return new FileLogWriter(new FileLogWriterOptions(logPath)
        {
            Formatter = formatter,
            AutoFlush = true,
            FileSizeLimitBytes = rollingAvailable ? 10L * 1024 * 1024 : null,
            RollingInterval = rollingAvailable ? FileRollingInterval.Daily : FileRollingInterval.None,
            RetainedFileCountLimit = RetainedLogFileCountLimit,
            RollOnStartup = false,
            FailureMode = FileLogWriterFailureMode.Ignore,
        });
    }

    private static Exception? TryRotateExistingLogOnStartup(string logPath, int retainedFileCountLimit)
    {
        try
        {
            var info = new FileInfo(logPath);
            if (!info.Exists || info.Length == 0)
            {
                return null;
            }

            var directory = info.DirectoryName!;
            var prefix = Path.GetFileNameWithoutExtension(logPath);
            var extension = Path.GetExtension(logPath);
            var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", System.Globalization.CultureInfo.InvariantCulture);
            var moved = false;
            for (var sequence = 0L; ; sequence++)
            {
                var suffix = sequence == 0 ? stamp : $"{stamp}.{sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
                var archivePath = Path.Combine(directory, $"{prefix}.{suffix}{extension}");
                try
                {
                    File.Move(logPath, archivePath, overwrite: false);
                    moved = true;
                    break;
                }
                catch (FileNotFoundException)
                {
                    return null;
                }
                catch (IOException) when (File.Exists(archivePath))
                {
                }
            }

            if (moved && retainedFileCountLimit > 0)
            {
                PruneOldArchivesBestEffort(directory, prefix, extension, retainedFileCountLimit);
            }

            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return exception;
        }
    }

    private static void PruneOldArchivesBestEffort(string directory, string prefix, string extension, int retainedFileCountLimit)
    {
        try
        {
            var archives = Directory.GetFiles(directory, $"{prefix}.*{extension}")
                .OrderByDescending(static path => path, StringComparer.OrdinalIgnoreCase)
                .Skip(retainedFileCountLimit);
            foreach (var archive in archives)
            {
                try { File.Delete(archive); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    // The log starts before anything else: settings that cannot be read leave the defaults, and say so once it runs.
    private static LoggingSettings ReadSettings(Func<LoggingSettings>? settings)
    {
        try { return settings?.Invoke() ?? LoggingSettings.Default; }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"[CodeAlta desktop logging] The log levels could not be read: {exception.Message}");
            return LoggingSettings.Default;
        }
    }

    /// <summary>Reports the full failure, including native loader inner exceptions, to the log and stderr.</summary>
    internal static void ReportFailure(Exception? failure, string message)
    {
        TryLog(FailureLoggerName, failure, message);
        Console.Error.WriteLine(failure is null ? message : $"{message}{Environment.NewLine}{failure}");
    }

    /// <summary>Reports a task whose failure nothing observed: to the log, or to stderr once the log has ended.</summary>
    internal static void ReportUnobservedTask(AggregateException failure)
    {
        const string Message = "A task failed and nothing observed its exception.";
        if (!TryLog("CodeAlta.Desktop", failure, Message)) Console.Error.WriteLine($"{Message}{Environment.NewLine}{failure}");
    }

    // The handlers of the process outlive the log, and a finalizer reports unobserved tasks: XenoAtom.Logging throws
    // once the log has ended, and an exception there would end the process.
    private static bool TryLog(string logger, Exception? failure, string message)
    {
        if (!LogManager.IsInitialized) return false;
        try
        {
            LogManager.GetLogger(logger).Error(failure, message);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false; // The log ended in between.
        }
    }

    /// <summary>The names of the loggers to write at the Debug level, from a list separated by commas or semicolons.</summary>
    internal static IReadOnlyList<string> DebugLoggers(string? value)
        => string.IsNullOrWhiteSpace(value) ? []
            : value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();

    private sealed class PendingLogFlush(FileLogWriter file) : LogWriter
    {
        internal const string LoggerName = "CodeAlta.Desktop.LogFlush";

        internal void Wait()
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LogManager.GetLogger(LoggerName).Fatal(completion, string.Empty);
            if (!completion.Task.Wait(TimeSpan.FromSeconds(5)))
                Console.Error.WriteLine("[CodeAlta desktop logging] Pending diagnostics could not be flushed within five seconds; logging remains available.");
        }

        protected override void Log(LogMessage message)
        {
            if (message.Attachment is not TaskCompletionSource completion) return;
            file.Flush();
            completion.TrySetResult();
        }
    }
}

/// <summary>
/// The levels of the log while it runs: those of the features, which the user changes in Settings, and the loggers a
/// developer names in <c>CODEALTA_DEBUG_LOGGERS</c>, which stay at Debug or more.
/// </summary>
internal sealed class DesktopLogLevels(LogManagerConfig config, IReadOnlyList<string> debugLoggers)
{
    private readonly Lock _gate = new();
    private LoggingSettings _current = LoggingSettings.Default;

    /// <summary>Gets the settings the log runs with.</summary>
    internal LoggingSettings Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>Sets the levels of every feature; the loggers already created take them at once.</summary>
    /// <param name="settings">The settings.</param>
    internal void Apply(LoggingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            settings.ApplyTo(config);
            foreach (var name in debugLoggers)
            {
                var level = settings.LevelOf(LogFeatures.Of(name));
                config.SetLogLevel(name, level < LogLevel.Debug ? level : LogLevel.Debug);
            }

            if (LogManager.IsInitialized) config.ApplyChanges();
            _current = settings;
        }
    }
}
