using System.Globalization;
using System.Text;
using CodeAlta.Catalog.Logging;
using XenoAtom.Logging;

namespace CodeAlta.Desktop;

// Owned only by the desktop logger configuration. Never reads the rolling files.
internal sealed class DesktopLogCapture
{
    internal const int MaximumRows = 1000;
    internal const int MaximumStoredBytes = 1024 * 1024;
    internal const int MaximumTextChars = 2048;
    private readonly object _gate = new();
    private readonly Queue<(long Sequence, DesktopLogLine Line)> _rows = new();
    private readonly Queue<(string Token, long Boundary)> _grants = new();
    internal string CaptureId { get; } = Guid.NewGuid().ToString("D");

    /// <summary>Gets the levels of the log this capture belongs to; null for a capture of its own, as in tests.</summary>
    internal DesktopLogLevels? Levels { get; set; }
    private int _bytes;
    private long _sequence;
    private long _evictedThrough;
    private long _clearedThrough;
    private long _lastError;
    private long _seenThrough;

    /// <summary>The same masker for incoming reports and the rows written by the log.</summary>
    internal CodeAlta.Agent.Runtime.AgentSecretMasker? Masker { get; init; }

    /// <summary>Occurs when <see cref="HasUnseenError"/> changes, on the thread that wrote or read the log.</summary>
    internal event Action? UnseenErrorChanged;

    /// <summary>Whether an error was written since the user last looked at the log: the window marks its settings with it.</summary>
    internal bool HasUnseenError { get { lock (_gate) return _lastError > _seenThrough; } }

    /// <summary>Acknowledge only what the window was given, never a later error.</summary>
    internal void MarkSeen(string captureId, string boundary, string grant)
    {
        bool changed;
        lock (_gate)
        {
            if (!TryBoundary(captureId, boundary, grant, out var end) || end <= _seenThrough) return;
            changed = _lastError > _seenThrough && _lastError <= end;
            _seenThrough = end;
        }

        if (changed) UnseenErrorChanged?.Invoke();
    }

    private bool TryBoundary(string captureId, string boundary, string grant, out long end)
    {
        if (!long.TryParse(boundary, NumberStyles.None, CultureInfo.InvariantCulture, out end)
            || end <= 0 || boundary != end.ToString(CultureInfo.InvariantCulture) || captureId != CaptureId) return false;
        foreach (var item in _grants)
            if (item.Token == grant && item.Boundary == end) return true;
        return false;
    }

    internal void Append(string timestamp, string level, string logger, ReadOnlySpan<char> text)
    {
        // The rolling file includes the marker. In the viewer it is translated with the other truncated rows.
        var shortened = logger == Rpc.BootService.PageLoggerName && text.EndsWith(Rpc.BootService.TruncatedSuffix, StringComparison.Ordinal);
        if (shortened) text = text[..^Rpc.BootService.TruncatedSuffix.Length];
        var length = Math.Min(text.Length, MaximumTextChars);
        if (length > 0 && length < text.Length && char.IsHighSurrogate(text[length - 1])) length--;
        var line = new DesktopLogLine(Bound(timestamp, 48), Bound(level, 32), Bound(logger, 128), text[..length].ToString(), shortened || length < text.Length, LogFeatures.Of(logger));
        var bytes = Size(line);
        var changed = false;
        lock (_gate)
        {
            while (_rows.Count >= MaximumRows || _bytes + bytes > MaximumStoredBytes)
            {
                var removed = _rows.Dequeue();
                _bytes -= Size(removed.Line);
                _evictedThrough = removed.Sequence;
            }
            _rows.Enqueue((++_sequence, line));
            _bytes += bytes;
            if (level is nameof(LogLevel.Error) or nameof(LogLevel.Fatal))
            {
                changed = _lastError <= _seenThrough;
                _lastError = _sequence;
            }
        }

        if (changed) UnseenErrorChanged?.Invoke();
    }

    internal (DesktopLogLine[] Rows, long Omitted) Snapshot()
    {
        lock (_gate) return (_rows.Select(row => row.Line).ToArray(), Math.Max(0, _evictedThrough - _clearedThrough));
    }

    internal (DesktopLogLine[] Rows, long Omitted, string Boundary, string Grant) IssueSnapshot()
    {
        lock (_gate)
        {
            var token = Guid.NewGuid().ToString("D");
            if (_grants.Count == 32) _grants.Dequeue();
            _grants.Enqueue((token, _sequence));
            return (_rows.Select(row => row.Line).ToArray(), Math.Max(0, _evictedThrough - _clearedThrough),
                _sequence.ToString(CultureInfo.InvariantCulture), token);
        }
    }

    internal (string Status, int ClearedRows, long CoveredOmitted) Clear(string captureId, string boundary, string grant, string confirmation)
    {
        lock (_gate)
        {
            if (confirmation != "CLEAR CAPTURED LOGS" || !TryBoundary(captureId, boundary, grant, out var end)) return ("invalid_request", 0, 0);
            if (end <= _clearedThrough || end > _sequence) return ("stale_snapshot", 0, 0);
            var coveredOmitted = Math.Max(0, Math.Min(_evictedThrough, end) - _clearedThrough);
            var removed = 0;
            while (_rows.TryPeek(out var row) && row.Sequence <= end)
            {
                _rows.Dequeue();
                _bytes -= Size(row.Line);
                removed++;
            }
            _clearedThrough = end;
            return ("cleared", removed, coveredOmitted);
        }
    }

    private static int Size(DesktopLogLine line) => Encoding.UTF8.GetByteCount(line.Text) + Encoding.UTF8.GetByteCount(line.Logger)
        + Encoding.UTF8.GetByteCount(line.Timestamp) + Encoding.UTF8.GetByteCount(line.Level) + line.Feature.Length + 64;
    internal static string Bound(string text, int maximum)
    {
        var length = Math.Min(text.Length, maximum);
        if (length > 0 && length < text.Length && char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length];
    }
}

/// <summary>One captured message.</summary>
/// <param name="Feature">The id of the feature of its logger (<see cref="LogFeatures"/>).</param>
internal sealed record DesktopLogLine(string Timestamp, string Level, string Logger, string Text, bool TextTruncated, string Feature);

internal sealed class DesktopCaptureLogWriter(DesktopLogCapture capture) : LogWriter
{
    protected override void Log(LogMessage message)
    {
        // The exception follows the message on the same row, as in the terminal log view.
        var text = message.Exception is { } exception ? $"{message.Text} | {exception}" : message.Text.ToString();
        capture.Append(message.Timestamp.ToString("O"), message.Level.ToString(), message.Logger.Name, capture.Masker?.MaskText(text) ?? text);
    }
}
