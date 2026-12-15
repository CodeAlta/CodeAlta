using System.Buffers;
using System.Text;
using System.Text.Json;

namespace CodeAlta.Agent.Runtime;

/// <summary>
/// MCP and deferred tool activity observed in a session's persisted state and journal.
/// </summary>
/// <param name="LoadedTools">Tool/server references explicitly kept loaded (<see cref="AgentRunTools.KeepLoaded"/>), e.g. <c>mcp:server</c> or <c>mcp:server/tool</c>.</param>
/// <param name="DeferredLoadedToolNames">Tool names loaded into the conversation through tool search (<see cref="AgentToolResultItem.ToolReference"/>).</param>
/// <param name="CalledToolNames">MCP tool aliases (<c>mcp__server__tool</c>) or references (<c>mcp:server/tool</c>) invoked by the session.</param>
public sealed record AgentSessionToolActivity(
    IReadOnlyList<string> LoadedTools,
    IReadOnlyList<string> DeferredLoadedToolNames,
    IReadOnlyList<string> CalledToolNames)
{
    /// <summary>Gets an empty activity snapshot.</summary>
    public static AgentSessionToolActivity Empty { get; } = new([], [], []);
}

// Reads MCP/tool load and invocation records from an already opened session journal in one streaming pass.
// Unrelated records and large payloads are skipped from the start of each line without deserializing them.
internal static class AgentJournalToolActivityReader
{
    private const int ReadBytes = 128 * 1024;
    private const int ActivityHeadBytes = 4096;
    private const int MaxRecordBytes = 4 * 1024 * 1024;
    private const string CodeAltaMcpPrefix = "mcp__codealta__";

    internal static async Task<AgentSessionToolActivity> ReadAsync(
        Stream stream,
        long length,
        IReadOnlyList<string>? stateLoadedTools,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        cancellationToken.ThrowIfCancellationRequested();
        var end = Math.Min(length, stream.Length);
        var scan = new Scan(stateLoadedTools);
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBytes);
        try
        {
            stream.Position = 0;
            var position = 0L;
            while (position < end)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, end - position)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                // UTF-16/UTF-32 BOM: unsupported for streaming UTF-8 scan; return what state already knows.
                if (position == 0 && ((read >= 2 && ((buffer[0] == 0xfe && buffer[1] == 0xff) || (buffer[0] == 0xff && buffer[1] == 0xfe)))
                    || (read >= 4 && buffer[0] == 0 && buffer[1] == 0 && buffer[2] == 0xfe && buffer[3] == 0xff)))
                {
                    return scan.Build();
                }

                scan.Consume(buffer.AsSpan(0, read));
                position += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return scan.Build();
    }

    private sealed class Scan
    {
        private readonly List<string> _loadedTools = [];
        private readonly HashSet<string> _loadedToolSet = new(StringComparer.Ordinal);
        private readonly List<string> _deferredLoaded = [];
        private readonly HashSet<string> _deferredLoadedSet = new(StringComparer.Ordinal);
        private readonly List<string> _calledTools = [];
        private readonly HashSet<string> _calledToolSet = new(StringComparer.Ordinal);
        private readonly HashSet<string> _startedMcpCallIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _altaCallIds = new(StringComparer.Ordinal);

        private byte[] _line = new byte[AgentJournalRecordText.HeadBytes];
        private int _lineLength;
        private int _limit = AgentJournalRecordText.HeadBytes;

        public Scan(IReadOnlyList<string>? stateLoadedTools)
        {
            if (stateLoadedTools is null)
            {
                return;
            }

            foreach (var reference in stateLoadedTools)
            {
                AddUnique(_loadedTools, _loadedToolSet, reference);
            }
        }

        internal AgentSessionToolActivity Build()
            => _loadedTools.Count == 0 && _deferredLoaded.Count == 0 && _calledTools.Count == 0
                ? AgentSessionToolActivity.Empty
                : new AgentSessionToolActivity(_loadedTools, _deferredLoaded, _calledTools);

        // Keep only a bounded prefix across reads. The ordinary path takes a slice of the read buffer.
        // Wait for the newline even when the fields fit in a prefix: the last record can still be in flight.
        internal void Consume(ReadOnlySpan<byte> buffer)
        {
            while (!buffer.IsEmpty)
            {
                var newline = buffer.IndexOf((byte)'\n');
                var part = newline < 0 ? buffer : buffer[..newline];
                if (newline >= 0 && _lineLength == 0)
                {
                    ProcessLine(part);
                }
                else
                {
                    var take = Math.Min(part.Length, Math.Max(0, _limit - _lineLength));
                    if (take > 0) AppendBytes(part[..take]);
                    if (_lineLength == AgentJournalRecordText.HeadBytes && _limit == AgentJournalRecordText.HeadBytes)
                    {
                        _limit = LineLimit(WithoutBom(_line.AsSpan(0, _lineLength)));
                        if (_limit > _lineLength)
                        {
                            AppendBytes(part.Slice(take, Math.Min(part.Length - take, _limit - _lineLength)));
                        }
                    }

                    if (newline < 0) return;
                    if (_limit != 0) ProcessLine(_line.AsSpan(0, _lineLength));
                    _lineLength = 0;
                    _limit = AgentJournalRecordText.HeadBytes;
                }

                buffer = buffer[(newline + 1)..];
            }
        }

        private static ReadOnlySpan<byte> WithoutBom(ReadOnlySpan<byte> line)
            => line.StartsWith(Encoding.UTF8.Preamble) ? line[Encoding.UTF8.Preamble.Length..] : line;

        // The journal writer puts its discriminators first (AgentJournalRecordText). Fast-skip its
        // unrelated large records, but still read fields by name for non-canonical records.
        private int LineLimit(ReadOnlySpan<byte> head)
        {
            if (head.StartsWith("{\"$type\":\"activity\""u8)) return ActivityHeadBytes;
            if (head.StartsWith("{\"$type\":\"raw\",\"backendEventType\":\""u8))
            {
                return head.StartsWith("{\"$type\":\"raw\",\"backendEventType\":\"local.toolLoad\""u8)
                    || head.StartsWith("{\"$type\":\"raw\",\"backendEventType\":\"local.toolMessage\""u8) ? MaxRecordBytes : 0;
            }

            if (head.StartsWith("{\"$type\":\"contentCompleted\",\"kind\":\""u8))
            {
                return _altaCallIds.Count > 0 && head.StartsWith("{\"$type\":\"contentCompleted\",\"kind\":\"ToolOutput\""u8)
                    ? MaxRecordBytes : 0;
            }

            if (head.StartsWith("{\"$type\":\""u8) && !head.StartsWith("{\"$type\":\"raw\""u8)
                && !head.StartsWith("{\"$type\":\"contentCompleted\""u8)) return 0;
            return MaxRecordBytes;
        }

        private void ProcessLine(ReadOnlySpan<byte> line)
        {
            line = WithoutBom(line);
            if (line.IsEmpty || LineLimit(line) == 0) return;
            try
            {
                // Most tool results are ordinary text. Skip them before walking their payload.
                if (line.StartsWith("{\"$type\":\"raw\",\"backendEventType\":\"local.toolMessage\""u8)
                    && line.IndexOf("\"toolReference\""u8) < 0) return;
                var reader = new Utf8JsonReader(line, isFinalBlock: false, state: default);
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return;

                string? type = null, kind = null, phase = null, id = null, name = null, parent = null, backend = null;
                ReadOnlySpan<byte> raw = default, content = default;
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var key = reader.GetString();
                    if (!reader.Read()) break;
                    if (key is "raw" or "content")
                    {
                        var start = (int)reader.TokenStartIndex;
                        if (!reader.TrySkip()) break;
                        var value = line[start..(int)reader.BytesConsumed];
                        if (key == "raw") raw = value;
                        else content = value;
                    }
                    else if (reader.TokenType == JsonTokenType.String)
                    {
                        switch (key)
                        {
                            case "$type": type = reader.GetString(); break;
                            case "kind": kind = reader.GetString(); break;
                            case "phase": phase = reader.GetString(); break;
                            case "activityId": id = reader.GetString(); break;
                            case "name": name = reader.GetString(); break;
                            case "parentActivityId": parent = reader.GetString(); break;
                            case "backendEventType": backend = reader.GetString(); break;
                        }
                    }
                    else if (!reader.TrySkip()) break;

                    if (type == "activity" && kind is not null && phase is not null && name is not null && id is not null) break;
                    if (type == "raw" && backend is not null && !raw.IsEmpty) break;
                    if (type == "contentCompleted" && parent is not null && kind is not null
                        && (!_altaCallIds.Contains(parent) || !content.IsEmpty)) break;
                }

                switch (type)
                {
                    case "raw" when backend == "local.toolLoad" && !raw.IsEmpty:
                        var record = JsonSerializer.Deserialize(raw, AgentJsonSerializerContext.Default.AgentToolLoadRecord);
                        foreach (var reference in record?.References ?? []) AddUnique(_loadedTools, _loadedToolSet, reference);
                        break;
                    case "raw" when backend == "local.toolMessage" && !raw.IsEmpty:
                        var message = JsonSerializer.Deserialize(raw, AgentJsonSerializerContext.Default.AgentConversationMessage);
                        if (message is null) break;
                        foreach (var tool in AgentToolDeferral.LoadedTools([message]))
                        {
                            if (string.IsNullOrWhiteSpace(tool)) continue;
                            var alias = StripCodeAltaMcpPrefix(tool.Trim());
                            if (alias.StartsWith("mcp__", StringComparison.Ordinal)) AddUnique(_deferredLoaded, _deferredLoadedSet, alias);
                        }
                        break;
                    case "activity" when kind is "ToolCall" or "McpToolCall" or "DynamicToolCall":
                        ProcessActivity(phase, id, name);
                        break;
                    case "contentCompleted" when kind == "ToolOutput" && parent is not null && _altaCallIds.Remove(parent)
                        && content.IndexOf("alta.mcp.tool.call"u8) >= 0:
                        var text = new Utf8JsonReader(content);
                        if (text.Read() && text.TokenType == JsonTokenType.String) ProcessToolOutput(text.GetString()!);
                        break;
                }
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                // A malformed record must not hide the rest of the session.
            }
        }

        private void ProcessActivity(string? phase, string? id, string? name)
        {
            if (phase is "Requested" or "Started" && id is not null)
            {
                // Provider call identifiers can be reused in another turn.
                _altaCallIds.Remove(id);
                _startedMcpCallIds.Remove(id);
            }

            if (string.IsNullOrWhiteSpace(name)) return;
            var alias = StripCodeAltaMcpPrefix(name.Trim());
            if (phase == "Started" && !string.IsNullOrEmpty(id))
            {
                if (alias.Equals("alta", StringComparison.OrdinalIgnoreCase)) _altaCallIds.Add(id);
                else if (alias.StartsWith("mcp__", StringComparison.Ordinal)) _startedMcpCallIds.Add(id);
                return;
            }

            if (phase is not ("Completed" or "Failed" or "Canceled")) return;
            var started = id is not null && _startedMcpCallIds.Remove(id);
            if ((phase == "Completed" || phase == "Failed" && started) && alias.StartsWith("mcp__", StringComparison.Ordinal))
            {
                AddUnique(_calledTools, _calledToolSet, alias);
            }
        }

        private void ProcessToolOutput(string output)
        {
            using var lines = new StringReader(output);
            while (lines.ReadLine() is { } line)
            {
                if (!line.Contains("alta.mcp.tool.call", StringComparison.Ordinal)) continue;
                try
                {
                    // Nested calls keep only the first 16K characters of the answer. The command writes its
                    // identity before the (possibly cut) result, so do not require a complete JSON document.
                    var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(line[..Math.Min(line.Length, ActivityHeadBytes)]), isFinalBlock: false, state: default);
                    if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) continue;
                    string? type = null, server = null, tool = null, alias = null;
                    while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                    {
                        var key = reader.GetString();
                        if (!reader.Read()) break;
                        if (reader.TokenType == JsonTokenType.String)
                        {
                            switch (key)
                            {
                                case "type": type = reader.GetString(); break;
                                case "server": server = reader.GetString()?.Trim(); break;
                                case "tool": tool = reader.GetString()?.Trim(); break;
                                case "alias": alias = reader.GetString()?.Trim(); break;
                            }
                        }
                        else if (!reader.TrySkip()) break;
                        if (type is not null && server is not null && tool is not null) break;
                    }

                    if (type != "alta.mcp.tool.call") continue;
                    if (!string.IsNullOrEmpty(server) && !string.IsNullOrEmpty(tool))
                        AddUnique(_calledTools, _calledToolSet, $"mcp:{server}/{tool}");
                    else if (alias?.StartsWith("mcp__", StringComparison.Ordinal) == true)
                        AddUnique(_calledTools, _calledToolSet, alias);
                }
                catch (JsonException)
                {
                    // A non-JSON line mentioning alta.mcp.tool.call must not hide later valid records.
                }
            }
        }

        private void AppendBytes(ReadOnlySpan<byte> bytes)
        {
            var needed = _lineLength + bytes.Length;
            if (needed > _line.Length)
            {
                var next = Math.Max(_line.Length * 2, needed);
                Array.Resize(ref _line, next);
            }

            bytes.CopyTo(_line.AsSpan(_lineLength));
            _lineLength = needed;
        }

        private static string StripCodeAltaMcpPrefix(string name)
            => name.StartsWith(CodeAltaMcpPrefix, StringComparison.Ordinal)
                ? name[CodeAltaMcpPrefix.Length..]
                : name;

        private static void AddUnique(List<string> list, HashSet<string> set, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var trimmed = value.Trim();
            if (set.Add(trimmed))
            {
                list.Add(trimmed);
            }
        }
    }
}
