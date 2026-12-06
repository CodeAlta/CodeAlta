using System.Buffers;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Plugin.Statistics.Facts;

namespace CodeAlta.Plugin.Statistics.Journal;

/// <summary>
/// Reads the payload of the records statistics need with a forward-only JSON reader, keeping only the fields it uses.
/// The envelope of a record (<c>backendId</c>, <c>sessionId</c>, <c>timestamp</c>, <c>runId</c>) is serialized last and is
/// read from the end of the line by <see cref="JournalEnvelope"/>: the payload loop stops where the envelope begins.
/// </summary>
internal sealed class JournalPayloadParser
{
    // The most bytes of a name that is taken out of a command or of an argument: what is longer is a value, not a name.
    private const int MaxProgramLength = 32;
    private const int MaxCommandWordLength = 24;
    private const int MaxSkillNameLength = 64;
    private const int MaxNamedWords = 16;
    private const int MaxNamedWordLength = 256;

    private static ReadOnlySpan<byte> PromptIdSignature => "{\"prompt_id\":\""u8;

    private static ReadOnlySpan<byte> QueuedPromptsKey => ",\"queued_prompts\":"u8;

    private readonly Utf8StringCache _strings;
    private readonly string _home;

    /// <summary>Initializes a parser.</summary>
    /// <param name="strings">The cache of the strings the journal repeats.</param>
    /// <param name="home">The folder of the user, which tells the skills of the user from those of a project; null for the one of this process.</param>
    public JournalPayloadParser(Utf8StringCache strings, string? home = null)
    {
        ArgumentNullException.ThrowIfNull(strings);
        _strings = strings;
        _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    /// <summary>Parses the payload of a record.</summary>
    /// <param name="kind">The kind the start of the line gave.</param>
    /// <param name="line">The bytes of the line, or its first bytes when <paramref name="isFinalBlock"/> is false.</param>
    /// <param name="isFinalBlock">Whether <paramref name="line"/> is the whole line.</param>
    /// <param name="isPromptSeen">Tells whether a prompt provenance entry was already taken; null takes them all.</param>
    /// <returns>The record, without its envelope; <see langword="null"/> when the line is not what its start announced.</returns>
    /// <exception cref="JsonException">The line is not valid JSON.</exception>
    public JournalRecord? Parse(JournalRecordKind kind, ReadOnlySpan<byte> line, bool isFinalBlock, Func<ulong, bool>? isPromptSeen)
    {
        var reader = new Utf8JsonReader(line, isFinalBlock, default);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        return kind switch
        {
            JournalRecordKind.Tool => ParseTool(ref reader),
            JournalRecordKind.UserContent => ParseUserContent(ref reader),
            JournalRecordKind.Content => ParseContent(ref reader),
            JournalRecordKind.Usage => ParseUsage(ref reader),
            JournalRecordKind.ModelChanged => ParseModelChanged(ref reader),
            JournalRecordKind.Compaction => ParseCompaction(ref reader),
            JournalRecordKind.SystemPrompt => ParseSystemPrompt(ref reader),
            JournalRecordKind.Header => ParseHeader(ref reader),
            JournalRecordKind.State => ParseState(ref reader, line, isFinalBlock, isPromptSeen),
            JournalRecordKind.Workflow => ParseWorkflow(ref reader),
            JournalRecordKind.Moved => ParseMoved(ref reader),
            _ => null,
        };
    }

    // ----- tool calls -----

    private ToolRecord? ParseTool(ref Utf8JsonReader reader)
    {
        var record = new ToolRecord();
        var hasPhase = false;
        while (NextTopLevelProperty(ref reader))
        {
            if (reader.ValueTextEquals("kind"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                record.ActivityKind = ParseActivityKind(reader.ValueSpan);
            }
            else if (reader.ValueTextEquals("phase"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                hasPhase = TryParsePhase(reader.ValueSpan, out var phase);
                record.Phase = phase;
            }
            else if (reader.ValueTextEquals("activityId"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                record.ActivityId = ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("name"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                record.Name = ReadString(ref reader) ?? record.Name;
            }
            else if (reader.ValueTextEquals("details"u8))
            {
                if (!reader.Read() || !ParseToolDetails(ref reader, record))
                {
                    break;
                }
            }
            else if (!SkipValue(ref reader))
            {
                break;
            }
        }

        return hasPhase ? record : null;
    }

    private bool ParseToolDetails(ref Utf8JsonReader reader, ToolRecord record)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return SkipCurrent(ref reader);
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("toolName"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                record.Name ??= ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("arguments"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                var start = reader.TokenStartIndex;
                if (!ParseArguments(ref reader, record))
                {
                    return false;
                }

                record.ArgumentBytes = reader.BytesConsumed - start;
            }
            else if (reader.ValueTextEquals("readFiles"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        record.FilesRead++;
                        if (reader.TokenType == JsonTokenType.String && SkillOfReadFile(ref reader, _home) is { } skill)
                        {
                            (record.SkillReads ??= []).Add(skill);
                        }
                        else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && !reader.TrySkip())
                        {
                            return false;
                        }
                    }
                }
                else if (!SkipCurrent(ref reader))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("modifiedFiles"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType == JsonTokenType.String)
                        {
                            (record.ModifiedExtensions ??= []).Add(ExtensionOf(ref reader));
                        }
                        else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && !reader.TrySkip())
                        {
                            return false;
                        }
                    }
                }
                else if (!SkipCurrent(ref reader))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("diff"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                if (reader.TokenType == JsonTokenType.String)
                {
                    JournalDiffCounter.Count(reader.ValueSpan, out var added, out var removed);
                    record.LinesAdded = added;
                    record.LinesRemoved = removed;
                }
                else if (!SkipCurrent(ref reader))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("result"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                var start = reader.TokenStartIndex;
                if (!ParseResult(ref reader, record))
                {
                    return false;
                }

                record.ResultBytes = reader.BytesConsumed - start;
            }
            else if (reader.ValueTextEquals("server"u8) || reader.ValueTextEquals("mcpServerName"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                record.McpServer = ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("mcpToolName"u8) || reader.ValueTextEquals("tool"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                record.McpTool = ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("script"u8))
            {
                // A call a script made: its details name the step, which is not kept.
                record.IsScriptCall = true;
                if (!SkipValue(ref reader))
                {
                    return false;
                }
            }
            else if (!SkipValue(ref reader))
            {
                return false;
            }
        }

        return reader.TokenType == JsonTokenType.EndObject;
    }

    // The arguments of a call: an object, or for a few tools an array of words. Only the fields that name what ran are kept.
    private bool ParseArguments(ref Utf8JsonReader reader, ToolRecord record)
    {
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            return ParseWords(ref reader, record);
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return true;
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("command"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                if (reader.TokenType == JsonTokenType.String)
                {
                    record.ShellProgram = ShellProgramOf(reader.ValueSpan, reader.ValueIsEscaped);
                }
                else if (!SkipCurrent(ref reader))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("args"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                if (reader.TokenType == JsonTokenType.StartArray)
                {
                    if (!ParseWords(ref reader, record))
                    {
                        return false;
                    }
                }
                else if (!SkipCurrent(ref reader))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("skillName"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                record.SkillName = SkillNameOf(ReadString(ref reader));
            }
            else if (reader.ValueTextEquals("skill"u8))
            {
                // The argument of the `Skill` tool of Claude Code; the reducer takes it only for that tool.
                if (!reader.Read())
                {
                    return false;
                }

                record.SkillArgument = SkillNameOf(ReadString(ref reader));
            }
            else if (!SkipValue(ref reader))
            {
                return false;
            }
        }

        return reader.TokenType == JsonTokenType.EndObject;
    }

    // The first two words of an argument list that are not options: "session create" for an `alta session create --project x` call.
    // The words of the commands that name a skill (`skill activate <name>`) or an MCP tool (`mcp tool call --server s --tool t`)
    // are kept too, a few of them, and only to read those names.
    private bool ParseWords(ref Utf8JsonReader reader, ToolRecord record)
    {
        var words = 0;
        string? first = null;
        string? second = null;
        var index = 0;
        var keepsNames = false;
        List<string>? named = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                if (index == 0)
                {
                    var value = reader.ValueSpan;
                    keepsNames = !reader.ValueIsEscaped && (value.SequenceEqual("skill"u8) || value.SequenceEqual("skills"u8)
                        || value.SequenceEqual("skills_activate"u8) || value.SequenceEqual("mcp"u8));
                }

                if (keepsNames && index < MaxNamedWords && reader.ValueSpan.Length <= MaxNamedWordLength)
                {
                    (named ??= []).Add(reader.GetString()!);
                }

                index++;
                if (words < 2)
                {
                    var value = reader.ValueSpan;
                    if (value.IsEmpty || reader.ValueIsEscaped || value.Length > MaxCommandWordLength || !IsCommandWord(value))
                    {
                        // An option, or something that is not a command word (a sentence, a path, a value), ends the command words.
                        words = 2;
                    }
                    else if (words == 0)
                    {
                        first = _strings.Get(value);
                        words = 1;
                    }
                    else
                    {
                        second = _strings.Get(value);
                        words = 2;
                    }
                }
            }
            else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && !reader.TrySkip())
            {
                return false;
            }
        }

        if (first is not null)
        {
            record.AltaCommand = second is null ? first : first + " " + second;
        }

        if (named is not null)
        {
            ReadNamedWords(named, record);
        }

        return reader.TokenType == JsonTokenType.EndArray;
    }

    // The skill an `alta skill activate` names, or the MCP tool an `alta mcp tool call` calls. Options are written as the parser
    // of alta reads them: `--name value`, `--name=value`, `-name`, `--name:value`.
    private static void ReadNamedWords(List<string> words, ToolRecord record)
    {
        if (words is ["skills_activate", ..])
        {
            record.AltaSkill = SkillNameOf(FirstValue(words, 1));
        }
        else if (words is ["skill" or "skills", "activate", ..])
        {
            record.AltaSkill = SkillNameOf(FirstValue(words, 2));
        }
        else if (words is ["mcp", "tool", "call", ..])
        {
            record.AltaMcpServer = McpNameOf(OptionValue(words, "server"));
            record.AltaMcpTool = McpNameOf(OptionValue(words, "tool"));
        }
        else if (words is ["mcp", "skill", "activate", ..])
        {
            // `--server <server> <uri|name>`: a skill of an MCP server, counted under that server (`mcp:acme/code-review`).
            if (McpNameOf(OptionValue(words, "server")) is { } server && McpSkillNameOf(FirstValue(words, 3)) is { } name)
            {
                record.AltaSkill = SkillSources.Scoped(SkillSources.Mcp(server), name);
            }
        }

        // The first word from `start` that is neither an option nor the value of one.
        static string? FirstValue(List<string> words, int start)
        {
            for (var i = start; i < words.Count; i++)
            {
                var word = words[i];
                if (word.StartsWith('-'))
                {
                    if (!word.Contains('=') && !word.Contains(':'))
                    {
                        i++;
                    }

                    continue;
                }

                return word;
            }

            return null;
        }

        static string? OptionValue(List<string> words, string name)
        {
            for (var i = 0; i < words.Count; i++)
            {
                var word = words[i].AsSpan().TrimStart('-');
                if (words[i].Length == word.Length || !word.StartsWith(name, StringComparison.Ordinal))
                {
                    continue;
                }

                var rest = word[name.Length..];
                if (rest.IsEmpty)
                {
                    return i + 1 < words.Count ? words[i + 1] : null;
                }

                if (rest[0] is '=' or ':')
                {
                    return rest[1..].ToString();
                }
            }

            return null;
        }
    }

    // The name of a skill in the files a call read: the folder of a `SKILL.md`, as the catalog of skills names it, after the source
    // its path tells (`user/dotnet-test-fix`).
    private static string? SkillOfReadFile(ref Utf8JsonReader reader, string home)
    {
        var value = reader.ValueSpan;
        if (value.Length < 10 || value.Length > 4096 || !Ascii.EqualsIgnoreCase(value[^8..], "SKILL.md"u8))
        {
            return null;
        }

        var path = reader.GetString();
        if (path is null)
        {
            return null;
        }

        var end = path.Length - "SKILL.md".Length - 1;
        if (end <= 0 || path[end] is not ('/' or '\\'))
        {
            return null;
        }

        var start = path.LastIndexOfAny(['/', '\\'], end - 1) + 1;
        return SkillNameOf(path[start..end]) is { } name ? SkillSources.Scoped(SkillSources.OfPath(path, home), name) : null;
    }

    // The name of a skill of an MCP server: the folder of the `SKILL.md` a `skill://` URI names (`skill://acme/billing/refunds/SKILL.md`
    // is `refunds`), or the word itself when it is not a URI. A URI that does not end with `/SKILL.md` names no skill.
    private static string? McpSkillNameOf(string? word)
    {
        if (word is null)
        {
            return null;
        }

        if (!word.Contains("://", StringComparison.Ordinal))
        {
            return SkillNameOf(word);
        }

        const string Suffix = "/SKILL.md";
        if (!word.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var path = word.AsSpan(0, word.Length - Suffix.Length);
        var start = path.LastIndexOf('/') + 1;
        return SkillNameOf(path[start..].ToString());
    }

    // A bound skill recorded on `system_prompt.agentPromptUsage.boundSkills`: `<source>/<name>` or `<name>`.
    private static string? BoundSkillOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        var slash = trimmed.IndexOf('/');
        if (slash < 0)
        {
            return SkillNameOf(trimmed);
        }

        var source = trimmed[..slash];
        var name = SkillNameOf(trimmed[(slash + 1)..]);
        if (name is null)
        {
            return null;
        }

        return source is SkillSources.Project or SkillSources.User or SkillSources.Builtin or SkillSources.Plugin or SkillSources.ClaudeCode
            ? SkillSources.Scoped(source, name)
            : name;
    }

    // A server or a tool of MCP as their keys are written: letters, digits, `.`, `_` and `-`, at most 64. A `/` would make
    // `server/tool` mean something else.
    private static string? McpNameOf(string? name)
    {
        if (name is not { Length: > 0 and <= MaxSkillNameLength })
        {
            return null;
        }

        foreach (var letter in name)
        {
            if (!(char.IsAsciiLetterOrDigit(letter) || letter is '.' or '_' or '-'))
            {
                return null;
            }
        }

        return name;
    }

    // A word of a command is written as the commands of alta are: a lower-case letter, then lower-case letters, '-' or '_'. A word
    // with a digit is a value (an identifier, a number, a password), as a long one is.
    private static bool IsCommandWord(ReadOnlySpan<byte> value)
    {
        if (value[0] is not (>= (byte)'a' and <= (byte)'z'))
        {
            return false;
        }

        foreach (var letter in value)
        {
            if (letter is not (>= (byte)'a' and <= (byte)'z' or (byte)'-' or (byte)'_'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ParseResult(ref Utf8JsonReader reader, ToolRecord record)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return SkipCurrent(ref reader);
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("success"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                if (reader.TokenType is JsonTokenType.True or JsonTokenType.False)
                {
                    record.Success = reader.GetBoolean();
                }
                else if (!SkipCurrent(ref reader))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("items"u8))
            {
                // The text of an activation holds the payload of the skill, whose `source_kind` says where the skill comes from.
                if (!reader.Read())
                {
                    return false;
                }

                if (reader.TokenType is not (JsonTokenType.StartArray or JsonTokenType.StartObject))
                {
                    continue;
                }

                var depth = reader.CurrentDepth;
                while (true)
                {
                    if (!reader.Read())
                    {
                        return false;
                    }

                    if (reader.TokenType is JsonTokenType.EndArray or JsonTokenType.EndObject && reader.CurrentDepth == depth)
                    {
                        break;
                    }

                    if (reader.TokenType == JsonTokenType.String && record.SkillSourceKind is null)
                    {
                        record.SkillSourceKind = SourceKindOf(reader.ValueSpan);
                    }
                }
            }
            else if (!SkipValue(ref reader))
            {
                return false;
            }
        }

        return reader.TokenType == JsonTokenType.EndObject;
    }

    // The `source_kind` attribute of the payload of a skill, its quote written once or twice escaped (`\"`, `\u0022`, `\\u0022`):
    // `ProjectAlta`, `UserAlta`, `Builtin`...
    private static string? SourceKindOf(ReadOnlySpan<byte> text)
    {
        var at = text.IndexOf("source_kind="u8);
        if (at < 0)
        {
            return null;
        }

        var start = at + "source_kind=".Length;
        while (start < text.Length)
        {
            if (text[start] is (byte)'\\' or (byte)'"')
            {
                start++;
            }
            else if (text[start..].StartsWith("u0022"u8))
            {
                start += 5;
            }
            else
            {
                break;
            }
        }

        var end = start;
        while (end < text.Length && end - start < 24 && IsAsciiLetter(text[end]))
        {
            end++;
        }

        return end > start ? Encoding.ASCII.GetString(text[start..end]) : null;
    }

    // ----- content -----

    private UserContentRecord? ParseUserContent(ref Utf8JsonReader reader)
    {
        var record = new UserContentRecord();
        while (NextTopLevelProperty(ref reader))
        {
            if (reader.ValueTextEquals("content"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                if (reader.TokenType == JsonTokenType.String)
                {
                    record.Chars = JournalTextMetrics.Measure(reader.ValueSpan, reader.ValueIsEscaped, out var words);
                    record.Words = words;
                }
                else if (!SkipCurrent(ref reader))
                {
                    break;
                }
            }
            else if (reader.ValueTextEquals("details"u8))
            {
                if (!reader.Read() || !ParseItems(ref reader, record, _home))
                {
                    break;
                }
            }
            else if (reader.ValueTextEquals("ask_id"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                record.IsAnswer = reader.TokenType == JsonTokenType.String;
            }
            else if (reader.ValueTextEquals("source_session_id"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                record.SourceSessionId = ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("provenance"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                record.Provenance = ReadString(ref reader);
            }
            else if (!SkipValue(ref reader))
            {
                break;
            }
        }

        return record;
    }

    private static bool ParseItems(ref Utf8JsonReader reader, UserContentRecord record, string home)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return SkipCurrent(ref reader);
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (!reader.ValueTextEquals("items"u8))
            {
                if (!SkipValue(ref reader))
                {
                    return false;
                }

                continue;
            }

            if (!reader.Read())
            {
                return false;
            }

            if (reader.TokenType != JsonTokenType.StartArray)
            {
                if (!SkipCurrent(ref reader))
                {
                    return false;
                }

                continue;
            }

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    if (reader.TokenType == JsonTokenType.StartArray && !reader.TrySkip())
                    {
                        return false;
                    }

                    continue;
                }

                // The type of an item is its first property; the rest (a path, a text) is passed over, except the name of a skill.
                var isSkill = false;
                string? name = null;
                string? path = null;
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("path"u8))
                    {
                        if (!reader.Read())
                        {
                            return false;
                        }

                        path = reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length <= 4096 ? reader.GetString() : null;
                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && !reader.TrySkip())
                        {
                            return false;
                        }
                    }
                    else if (reader.ValueTextEquals("name"u8))
                    {
                        if (!reader.Read())
                        {
                            return false;
                        }

                        name = reader.TokenType == JsonTokenType.String && reader.ValueSpan.Length <= MaxSkillNameLength ? reader.GetString() : null;
                        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && !reader.TrySkip())
                        {
                            return false;
                        }
                    }
                    else if (reader.ValueTextEquals("$type"u8))
                    {
                        if (!reader.Read())
                        {
                            return false;
                        }

                        var type = reader.ValueSpan;
                        if (type.SequenceEqual("file"u8))
                        {
                            record.Files++;
                        }
                        else if (type.SequenceEqual("directory"u8))
                        {
                            record.Directories++;
                        }
                        else if (type.SequenceEqual("localImage"u8) || type.SequenceEqual("image"u8) || type.SequenceEqual("remoteImage"u8))
                        {
                            record.Images++;
                        }
                        else if (type.SequenceEqual("skill"u8))
                        {
                            record.Skills++;
                            isSkill = true;
                        }
                    }
                    else if (!SkipValue(ref reader))
                    {
                        return false;
                    }
                }

                if (isSkill && SkillNameOf(name) is { } skill)
                {
                    (record.SkillNames ??= []).Add(SkillSources.Scoped(path is null ? null : SkillSources.OfPath(path, home), skill));
                }
            }
        }

        return reader.TokenType == JsonTokenType.EndObject;
    }

    private ContentRecord? ParseContent(ref Utf8JsonReader reader)
    {
        var record = new ContentRecord();
        var channelKnown = false;
        while (NextTopLevelProperty(ref reader))
        {
            if (reader.ValueTextEquals("kind"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                var kind = reader.ValueSpan;
                channelKnown = true;
                if (kind.SequenceEqual("Assistant"u8))
                {
                    record.Channel = ContentChannel.Assistant;
                }
                else if (kind.SequenceEqual("Reasoning"u8))
                {
                    record.Channel = ContentChannel.Reasoning;
                }
                else if (kind.SequenceEqual("ReasoningSummary"u8))
                {
                    record.Channel = ContentChannel.ReasoningSummary;
                }
                else
                {
                    channelKnown = false;
                }
            }
            else if (reader.ValueTextEquals("content"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                if (reader.TokenType == JsonTokenType.String)
                {
                    // Words are shown for the answers only: the reasoning is counted in characters.
                    if (record.Channel == ContentChannel.Assistant)
                    {
                        record.Chars = JournalTextMetrics.Measure(reader.ValueSpan, reader.ValueIsEscaped, out var words);
                        record.Words = words;
                    }
                    else
                    {
                        record.Chars = JournalTextMetrics.CountChars(reader.ValueSpan, reader.ValueIsEscaped);
                    }
                }
                else if (!SkipCurrent(ref reader))
                {
                    break;
                }
            }
            else if (!SkipValue(ref reader))
            {
                break;
            }
        }

        return channelKnown ? record : null;
    }

    // ----- session updates -----

    private UsageRecord? ParseUsage(ref Utf8JsonReader reader)
    {
        var record = new UsageRecord();
        while (NextTopLevelProperty(ref reader))
        {
            if (reader.ValueTextEquals("generation"u8))
            {
                if (!reader.Read()) break;
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    record.Generation = ReadGeneration(ref reader);
                }
                else if (!SkipCurrent(ref reader)) break;
            }
            else if (reader.ValueTextEquals("usage"u8))
            {
                if (!reader.Read() || !ParseUsageObject(ref reader, record))
                {
                    break;
                }
            }
            else if (!SkipValue(ref reader))
            {
                break;
            }
        }

        return record;
    }

    private static AgentGenerationSample? ReadGeneration(ref Utf8JsonReader reader)
    {
        long? latency = null, ticks = null, characters = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("firstTokenLatencyTicks"u8))
            {
                if (!reader.Read()) break;
                latency = ReadLong(ref reader);
            }
            else if (reader.ValueTextEquals("durationTicks"u8))
            {
                if (!reader.Read()) break;
                ticks = ReadLong(ref reader);
            }
            else if (reader.ValueTextEquals("characters"u8))
            {
                if (!reader.Read()) break;
                characters = ReadLong(ref reader);
            }
            else if (!SkipValue(ref reader)) break;
        }

        return ticks is >= 0 and <= TimeSpan.TicksPerDay * 7 && characters is > 0 and <= int.MaxValue
            ? new(latency is >= 0 and <= TimeSpan.TicksPerDay * 7 ? latency : null, ticks.Value, characters.Value) : null;
    }

    private bool ParseUsageObject(ref Utf8JsonReader reader, UsageRecord record)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return SkipCurrent(ref reader);
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("window"u8))
            {
                if (!reader.Read() || !ParseWindow(ref reader, record))
                {
                    return false;
                }
            }
            else if (reader.ValueTextEquals("lastOperation"u8))
            {
                if (!reader.Read() || !ParseOperation(ref reader, record))
                {
                    return false;
                }
            }
            else if (!SkipValue(ref reader))
            {
                return false;
            }
        }

        return reader.TokenType == JsonTokenType.EndObject;
    }

    private static bool ParseWindow(ref Utf8JsonReader reader, UsageRecord record)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return SkipCurrent(ref reader);
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("currentTokens"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                record.WindowTokens = ReadLong(ref reader);
            }
            else if (reader.ValueTextEquals("tokenLimit"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                record.WindowLimit = ReadLong(ref reader);
            }
            else if (!SkipValue(ref reader))
            {
                return false;
            }
        }

        return reader.TokenType == JsonTokenType.EndObject;
    }

    private bool ParseOperation(ref Utf8JsonReader reader, UsageRecord record)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return SkipCurrent(ref reader);
        }

        string? model = null;
        string? initiator = null;
        string? parentToolCallId = null;
        string? effort = null;
        string? costUnit = null;
        long? input = null, output = null, cacheRead = null, cacheWrite = null, cached = null, reasoning = null;
        double? cost = null, duration = null;
        var any = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            any = true;
            if (reader.ValueTextEquals("model"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                model = ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("inputTokens"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                input = ReadLong(ref reader);
            }
            else if (reader.ValueTextEquals("outputTokens"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                output = ReadLong(ref reader);
            }
            else if (reader.ValueTextEquals("cacheReadTokens"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                cacheRead = ReadLong(ref reader);
            }
            else if (reader.ValueTextEquals("cacheWriteTokens"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                cacheWrite = ReadLong(ref reader);
            }
            else if (reader.ValueTextEquals("cachedInputTokens"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                cached = ReadLong(ref reader);
            }
            else if (reader.ValueTextEquals("reasoningTokens"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                reasoning = ReadLong(ref reader);
            }
            else if (reader.ValueTextEquals("cost"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                cost = ReadDouble(ref reader);
            }
            else if (reader.ValueTextEquals("durationMs"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                duration = ReadDouble(ref reader);
            }
            else if (reader.ValueTextEquals("initiator"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                initiator = ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("parentToolCallId"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                parentToolCallId = ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("reasoningEffort"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                effort = ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("costUnit"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                costUnit = ReadString(ref reader);
            }
            else if (!SkipValue(ref reader))
            {
                return false;
            }
        }

        if (any)
        {
            record.Operation = new AgentOperationUsageSnapshot(
                Model: model,
                InputTokens: input,
                OutputTokens: output,
                CacheReadTokens: cacheRead,
                CacheWriteTokens: cacheWrite,
                CachedInputTokens: cached,
                ReasoningTokens: reasoning,
                Cost: cost,
                DurationMs: duration,
                Initiator: initiator,
                ParentToolCallId: parentToolCallId,
                ReasoningEffort: effort,
                CostUnit: costUnit);
        }

        return reader.TokenType == JsonTokenType.EndObject;
    }

    private ModelChangedRecord? ParseModelChanged(ref Utf8JsonReader reader)
    {
        var record = new ModelChangedRecord();
        while (NextTopLevelProperty(ref reader))
        {
            if (!reader.ValueTextEquals("details"u8))
            {
                if (!SkipValue(ref reader))
                {
                    break;
                }

                continue;
            }

            if (!reader.Read())
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                if (!SkipCurrent(ref reader))
                {
                    break;
                }

                continue;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("providerKey"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    record.ProviderKey = ReadString(ref reader);
                }
                else if (reader.ValueTextEquals("modelId"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    record.ModelId = ReadString(ref reader);
                }
                else if (reader.ValueTextEquals("reasoningEffort"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    record.ReasoningEffort = ReadString(ref reader);
                }
                else if (reader.ValueTextEquals("agentPromptId"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    record.AgentPromptId = ReadString(ref reader);
                }
                else if (!SkipValue(ref reader))
                {
                    return record;
                }
            }
        }

        return record;
    }

    private CompactionRecord? ParseCompaction(ref Utf8JsonReader reader)
    {
        var record = new CompactionRecord();
        while (NextTopLevelProperty(ref reader))
        {
            if (!reader.ValueTextEquals("details"u8))
            {
                if (!SkipValue(ref reader))
                {
                    break;
                }

                continue;
            }

            if (!reader.Read())
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                if (!SkipCurrent(ref reader))
                {
                    break;
                }

                continue;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("trigger"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    record.Trigger = ReadString(ref reader);
                }
                else if (reader.ValueTextEquals("tokensBefore"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    record.TokensBefore = ReadLong(ref reader);
                }
                else if (reader.ValueTextEquals("tokensAfter"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    record.TokensAfter = ReadLong(ref reader);
                }
                else if (!SkipValue(ref reader))
                {
                    return record;
                }
            }
        }

        return record;
    }

    private SystemPromptRecord? ParseSystemPrompt(ref Utf8JsonReader reader)
    {
        var record = new SystemPromptRecord();
        while (NextTopLevelProperty(ref reader))
        {
            if (reader.ValueTextEquals("reason"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                record.Reason = ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("agentPromptId"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                record.AgentPromptId = ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("systemMessage"u8) || reader.ValueTextEquals("developerInstructions"u8))
            {
                var isSystem = reader.ValueTextEquals("systemMessage"u8);
                if (!reader.Read())
                {
                    break;
                }

                if (reader.TokenType == JsonTokenType.String)
                {
                    var chars = JournalTextMetrics.CountChars(reader.ValueSpan, reader.ValueIsEscaped);
                    if (isSystem)
                    {
                        record.SystemChars = chars;
                    }
                    else
                    {
                        record.DeveloperChars = chars;
                    }
                }
                else if (!SkipCurrent(ref reader))
                {
                    break;
                }
            }
            else if (reader.ValueTextEquals("statistics"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    if (!SkipCurrent(ref reader))
                    {
                        break;
                    }

                    continue;
                }

                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("totalApproxTokens"u8))
                    {
                        if (!reader.Read())
                        {
                            return record;
                        }

                        record.ApproxTokens = ReadLong(ref reader) ?? 0;
                    }
                    else if (!SkipValue(ref reader))
                    {
                        return record;
                    }
                }
            }
            else if (reader.ValueTextEquals("agentPromptUsage"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    if (!SkipCurrent(ref reader))
                    {
                        break;
                    }

                    continue;
                }

                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("boundSkills"u8))
                    {
                        if (!reader.Read())
                        {
                            return record;
                        }

                        if (reader.TokenType == JsonTokenType.StartArray)
                        {
                            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                            {
                                if (reader.TokenType == JsonTokenType.String && BoundSkillOf(ReadString(ref reader)) is { } skill)
                                {
                                    (record.BoundSkills ??= []).Add(skill);
                                }
                                else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray && !reader.TrySkip())
                                {
                                    return record;
                                }
                            }
                        }
                        else if (!SkipCurrent(ref reader))
                        {
                            return record;
                        }
                    }
                    else if (!SkipValue(ref reader))
                    {
                        return record;
                    }
                }
            }
            else if (!SkipValue(ref reader))
            {
                break;
            }
        }

        return record;
    }

    // ----- header and state -----

    private HeaderRecord? ParseHeader(ref Utf8JsonReader reader)
    {
        var record = new HeaderRecord();
        while (NextTopLevelProperty(ref reader))
        {
            if (reader.ValueTextEquals("backendEventType"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                record.IsLegacy = reader.ValueTextEquals("codealta.threadHeader"u8);
            }
            else if (reader.ValueTextEquals("raw"u8))
            {
                if (!reader.Read())
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    if (!SkipCurrent(ref reader))
                    {
                        break;
                    }

                    continue;
                }

                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    if (reader.ValueTextEquals("kind"u8))
                    {
                        if (!reader.Read())
                        {
                            return record;
                        }

                        record.SessionKind = ReadString(ref reader);
                    }
                    else if (reader.ValueTextEquals("project_ref"u8))
                    {
                        if (!reader.Read())
                        {
                            return record;
                        }

                        record.ProjectRef = ReadString(ref reader);
                    }
                    else if (reader.ValueTextEquals("space_id"u8))
                    {
                        if (!reader.Read())
                        {
                            return record;
                        }

                        record.SpaceId = ReadString(ref reader);
                    }
                    else if (reader.ValueTextEquals("working_directory"u8))
                    {
                        if (!reader.Read())
                        {
                            return record;
                        }

                        record.FolderKey = SessionFolders.Key(ReadString(ref reader));
                    }
                    else if (reader.ValueTextEquals("parent_session_id"u8))
                    {
                        if (!reader.Read())
                        {
                            return record;
                        }

                        record.ParentSessionId = ReadString(ref reader);
                    }
                    else if (reader.ValueTextEquals("created_by"u8))
                    {
                        if (!reader.Read())
                        {
                            return record;
                        }

                        record.CreatedBy = ParseActor(ref reader);
                    }
                    else if (reader.ValueTextEquals("title"u8))
                    {
                        if (!reader.Read())
                        {
                            return record;
                        }

                        record.Title = ReadString(ref reader);
                    }
                    else if (reader.ValueTextEquals("provider_key"u8))
                    {
                        if (!reader.Read())
                        {
                            return record;
                        }

                        record.ProviderKey = ReadString(ref reader);
                    }
                    else if (reader.ValueTextEquals("created_at"u8))
                    {
                        if (!reader.Read())
                        {
                            return record;
                        }

                        record.CreatedAt = reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out var created)
                            ? created.ToUniversalTime()
                            : null;
                    }
                    else if (reader.ValueTextEquals("forked_from"u8))
                    {
                        if (!reader.Read() || !ParseForkOrigin(ref reader, record))
                        {
                            return record;
                        }
                    }
                    else if (!SkipValue(ref reader))
                    {
                        return record;
                    }
                }
            }
            else if (!SkipValue(ref reader))
            {
                break;
            }
        }

        return record;
    }

    // The move of a session to another machine: its identifier, and the two machines by name and by device id.
    private MoveRecord? ParseMoved(ref Utf8JsonReader reader)
    {
        var record = new MoveRecord();
        while (NextTopLevelProperty(ref reader))
        {
            if (!reader.ValueTextEquals("raw"u8))
            {
                if (!SkipValue(ref reader))
                {
                    break;
                }

                continue;
            }

            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var field = reader.ValueTextEquals("moveId"u8) ? 1 : reader.ValueTextEquals("from"u8) ? 2 : reader.ValueTextEquals("to"u8) ? 3
                    : reader.ValueTextEquals("fromDevice"u8) ? 4 : reader.ValueTextEquals("toDevice"u8) ? 5 : 0;
                if (field == 0)
                {
                    if (!SkipValue(ref reader))
                    {
                        return null;
                    }

                    continue;
                }

                if (!reader.Read())
                {
                    return null;
                }

                var value = ReadString(ref reader);
                if (!SkipCurrent(ref reader))
                {
                    return null;
                }

                switch (field)
                {
                    case 1: record.MoveId = value; break;
                    case 2: record.From = value; break;
                    case 3: record.To = value; break;
                    case 4: record.FromDevice = value; break;
                    default: record.ToDevice = value; break;
                }
            }

            break;
        }

        // A move without its identifier cannot be told from another one: it is not one.
        return string.IsNullOrEmpty(record.MoveId) ? null : record;
    }

    // The lineage of a session that starts with the turns of another one: only the time its own records start at is read.
    private static bool ParseForkOrigin(ref Utf8JsonReader reader, HeaderRecord record)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return SkipCurrent(ref reader);
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("counted_from"u8))
            {
                if (!reader.Read())
                {
                    return false;
                }

                if (reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out var countedFrom))
                {
                    record.CountedFrom = countedFrom.ToUniversalTime();
                }
                else if (!SkipCurrent(ref reader))
                {
                    return false;
                }
            }
            else if (!SkipValue(ref reader))
            {
                return false;
            }
        }

        return reader.TokenType == JsonTokenType.EndObject;
    }

    private StateRecord? ParseState(ref Utf8JsonReader reader, ReadOnlySpan<byte> line, bool isFinalBlock, Func<ulong, bool>? isPromptSeen)
    {
        var record = new StateRecord();
        while (NextTopLevelProperty(ref reader))
        {
            if (!reader.ValueTextEquals("raw"u8))
            {
                if (!SkipValue(ref reader))
                {
                    break;
                }

                continue;
            }

            if (!reader.Read())
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                if (!SkipCurrent(ref reader))
                {
                    break;
                }

                continue;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("provider_key"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    record.ProviderKey = ReadString(ref reader);
                }
                else if (reader.ValueTextEquals("model_id"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    record.ModelId = ReadString(ref reader);
                }
                else if (reader.ValueTextEquals("reasoning_effort"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    record.ReasoningEffort = ReadString(ref reader);
                }
                else if (reader.ValueTextEquals("permission_mode"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    record.PermissionMode = ReadString(ref reader);
                }
                else if (reader.ValueTextEquals("agent_prompt_id"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    record.AgentPromptId = ReadString(ref reader);
                }
                else if (reader.ValueTextEquals("parent_session_id"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    record.ParentSessionId = ReadString(ref reader);
                }
                else if (reader.ValueTextEquals("created_by"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    record.CreatedBy = ParseActor(ref reader);
                }
                else if (reader.ValueTextEquals("prompt_provenance"u8))
                {
                    if (!reader.Read())
                    {
                        return record;
                    }

                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        // The list repeats every prompt of the session in each state record, up to 1.6 MB: it is not
                        // walked token by token. Its entries start with their identifier, which is looked at first.
                        ScanProvenance(line, (int)reader.TokenStartIndex, isPromptSeen, record);
                    }

                    // Nothing statistics read follows the list in the state, and the envelope is read from the end of the line.
                    return record;
                }
                else if (!SkipValue(ref reader))
                {
                    return record;
                }
            }

            break;
        }

        return record;
    }

    private void ScanProvenance(ReadOnlySpan<byte> line, int arrayStart, Func<ulong, bool>? isPromptSeen, StateRecord record)
    {
        var region = line[arrayStart..];
        var end = region.IndexOf(QueuedPromptsKey);
        if (end >= 0)
        {
            region = region[..end];
        }

        var position = 0;
        while (position < region.Length)
        {
            var found = region[position..].IndexOf(PromptIdSignature);
            if (found < 0)
            {
                break;
            }

            var entryStart = position + found;
            var idStart = entryStart + PromptIdSignature.Length;
            var idLength = region[idStart..].IndexOf((byte)'"');
            if (idLength < 0)
            {
                break;
            }

            var hash = JournalHash.Compute(region.Slice(idStart, idLength));
            position = idStart + idLength;
            if (isPromptSeen is not null && isPromptSeen(hash))
            {
                record.ProvenancePassedOver++;
                continue;
            }

            var entry = ParseProvenanceEntry(region[entryStart..]);
            if (entry is null)
            {
                continue;
            }

            entry.IdHash = hash;
            record.Provenance.Add(entry);
        }
    }

    private PromptProvenanceEntry? ParseProvenanceEntry(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json, isFinalBlock: false, default);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        var entry = new PromptProvenanceEntry();
        try
        {
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("kind"u8))
                {
                    if (!reader.Read())
                    {
                        return null;
                    }

                    entry.DispatchKind = ReadString(ref reader);
                }
                else if (reader.ValueTextEquals("run_id"u8))
                {
                    if (!reader.Read())
                    {
                        return null;
                    }

                    entry.RunId = ReadString(ref reader);
                }
                else if (reader.ValueTextEquals("queued"u8))
                {
                    if (!reader.Read())
                    {
                        return null;
                    }

                    entry.Queued = reader.TokenType == JsonTokenType.True;
                }
                else if (reader.ValueTextEquals("submitted_by"u8))
                {
                    if (!reader.Read())
                    {
                        return null;
                    }

                    entry.SubmittedBy = ParseActor(ref reader);
                }
                else if (reader.ValueTextEquals("created_at"u8))
                {
                    if (!reader.Read())
                    {
                        return null;
                    }

                    entry.CreatedAt = reader.TokenType == JsonTokenType.String && reader.TryGetDateTimeOffset(out var created)
                        ? created.ToUniversalTime()
                        : null;
                }
                else if (!SkipValue(ref reader))
                {
                    return null;
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }

        // A reader that stopped at the end of the data before the closing brace read an entry that was cut.
        return reader.TokenType == JsonTokenType.EndObject ? entry : null;
    }

    private JournalActor? ParseActor(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            SkipCurrent(ref reader);
            return null;
        }

        var actor = new JournalActor();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("Kind"u8) || reader.ValueTextEquals("kind"u8))
            {
                if (!reader.Read())
                {
                    return actor;
                }

                actor.Kind = ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("SourceSessionId"u8) || reader.ValueTextEquals("sourceSessionId"u8))
            {
                if (!reader.Read())
                {
                    return actor;
                }

                actor.SourceSessionId = ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("AutomationId"u8) || reader.ValueTextEquals("automationId"u8))
            {
                if (!reader.Read())
                {
                    return actor;
                }

                actor.AutomationId = ReadString(ref reader);
            }
            else if (reader.ValueTextEquals("CorrelationId"u8) || reader.ValueTextEquals("correlationId"u8))
            {
                if (!reader.Read())
                {
                    return actor;
                }

                actor.ScriptRunId = ScriptRunOfCorrelation(ReadString(ref reader));
            }
            else if (!SkipValue(ref reader))
            {
                return actor;
            }
        }

        return actor;
    }

    // A session a script started is correlated with its run: `workflow:<run>` or `workflow:<run>/<step>`.
    private static string? ScriptRunOfCorrelation(string? correlation)
    {
        const string Prefix = "workflow:";
        if (correlation is null || !correlation.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var rest = correlation.AsSpan(Prefix.Length);
        var slash = rest.IndexOf('/');
        var run = slash >= 0 ? rest[..slash] : rest;
        return ScriptNames.IsIdentifier(run) ? run.ToString() : null;
    }

    // ----- runs of scripts -----

    private JournalRecord? ParseWorkflow(ref Utf8JsonReader reader)
    {
        var record = new WorkflowRecord();
        var hasKind = false;
        var sawKind = false;
        string? message = null;
        while (NextTopLevelProperty(ref reader))
        {
            var name = reader.GetString();
            if (!reader.Read())
            {
                break;
            }

            switch (name)
            {
                case "kind":
                    sawKind = reader.TokenType == JsonTokenType.String;
                    if (reader.TokenType == JsonTokenType.String && Enum.TryParse(reader.GetString(), ignoreCase: false, out AgentWorkflowEventKind kind) && Enum.IsDefined(kind))
                    {
                        record.WorkflowKind = kind;
                        hasKind = true;
                    }

                    break;
                case "workflowRunId":
                    record.WorkflowRunId = ReadString(ref reader);
                    break;
                case "title":
                    record.Title = ReadString(ref reader);
                    break;
                case "stepId":
                    record.StepId = ScriptNames.StepOf(ReadString(ref reader));
                    break;
                case "status":
                    record.Status = ScriptNames.StepOf(ReadString(ref reader));
                    break;
                case "message":
                    message = ReadString(ref reader);
                    break;
                case "durationMs":
                    record.DurationMs = ReadLong(ref reader);
                    break;
                case "calls":
                    record.Calls = ReadLong(ref reader);
                    break;
                case "replayed":
                    record.Replayed = reader.TokenType == JsonTokenType.True;
                    break;
                case "resumesRunId":
                    record.ResumesRunId = ReadString(ref reader);
                    break;
                case "scriptName":
                    record.ScriptName = ScriptNames.ScriptOf(ReadString(ref reader));
                    break;
                case "recordsScripts":
                    record.RecordsScripts = reader.TokenType == JsonTokenType.True;
                    break;
            }

            if (!SkipCurrent(ref reader))
            {
                break;
            }
        }

        // The message of an end is text the script or its calls wrote: only the name of its error is kept.
        if (record.WorkflowKind == AgentWorkflowEventKind.RunEnded)
        {
            record.ErrorName = ScriptNames.ErrorOf(message);
        }

        if (!sawKind || string.IsNullOrEmpty(record.WorkflowRunId))
        {
            return null;
        }

        // A kind a later version adds is a record this version does not count, not a damaged one.
        return hasKind ? record : new TouchRecord();
    }

    // ----- helpers -----

    // Moves to the next property of the record that is part of its payload; the envelope that follows it is read elsewhere.
    private static bool NextTopLevelProperty(ref Utf8JsonReader reader)
        => reader.Read() && reader.TokenType == JsonTokenType.PropertyName && !reader.ValueTextEquals("backendId"u8);

    // After a property name: reads its value and, for an object or an array, passes over all of it.
    private static bool SkipValue(ref Utf8JsonReader reader)
        => reader.Read() && SkipCurrent(ref reader);

    private static bool SkipCurrent(ref Utf8JsonReader reader)
        => reader.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray) || reader.TrySkip();

    private string? ReadString(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            return null;
        }

        return reader.ValueIsEscaped ? reader.GetString() : _strings.Get(reader.ValueSpan);
    }

    private static long? ReadLong(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.Number)
        {
            return null;
        }

        if (reader.TryGetInt64(out var value))
        {
            return value;
        }

        return reader.TryGetDouble(out var real) && double.IsFinite(real) ? (long)real : null;
    }

    private static double? ReadDouble(ref Utf8JsonReader reader)
        => reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out var value) && double.IsFinite(value) ? value : null;

    private static bool TryParsePhase(ReadOnlySpan<byte> value, out ToolPhase phase)
    {
        phase = ToolPhase.Started;
        if (value.SequenceEqual("Started"u8))
        {
            return true;
        }

        if (value.SequenceEqual("Completed"u8))
        {
            phase = ToolPhase.Completed;
            return true;
        }

        if (value.SequenceEqual("Failed"u8))
        {
            phase = ToolPhase.Failed;
            return true;
        }

        if (value.SequenceEqual("Canceled"u8))
        {
            phase = ToolPhase.Canceled;
            return true;
        }

        return false;
    }

    private static AgentActivityKind ParseActivityKind(ReadOnlySpan<byte> value)
    {
        if (value.SequenceEqual("ToolCall"u8))
        {
            return AgentActivityKind.ToolCall;
        }

        if (value.SequenceEqual("CommandExecution"u8))
        {
            return AgentActivityKind.CommandExecution;
        }

        if (value.SequenceEqual("FileChange"u8))
        {
            return AgentActivityKind.FileChange;
        }

        if (value.SequenceEqual("McpToolCall"u8))
        {
            return AgentActivityKind.McpToolCall;
        }

        if (value.SequenceEqual("DynamicToolCall"u8))
        {
            return AgentActivityKind.DynamicToolCall;
        }

        if (value.SequenceEqual("CollabAgentToolCall"u8))
        {
            return AgentActivityKind.CollabAgentToolCall;
        }

        if (value.SequenceEqual("WebSearch"u8))
        {
            return AgentActivityKind.WebSearch;
        }

        if (value.SequenceEqual("ImageGeneration"u8))
        {
            return AgentActivityKind.ImageGeneration;
        }

        if (value.SequenceEqual("Skill"u8))
        {
            return AgentActivityKind.Skill;
        }

        return AgentActivityKind.ToolCall;
    }

    // Decode JSON before looking for separators and the extension: an escaped '+' is part of .c++, not a separator.
    // No string of the path is created or interned, and a pooled buffer is cleared before it is returned.
    private string ExtensionOf(ref Utf8JsonReader reader)
    {
        if (!reader.ValueIsEscaped) return ExtensionOf(reader.ValueSpan);

        byte[]? rented = null;
        var size = reader.ValueSpan.Length;
        Span<byte> decoded = size <= 512 ? stackalloc byte[size] : (rented = ArrayPool<byte>.Shared.Rent(size));
        try
        {
            int length;
            try
            {
                length = reader.CopyString(decoded);
            }
            catch (InvalidOperationException)
            {
                // An unmatched escaped surrogate is no usable path, but the rest of the tool record can still be counted.
                return string.Empty;
            }

            return ExtensionOf(decoded[..length]);
        }
        finally
        {
            if (rented is not null) ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    // The extension of a decoded path, lower case, without the dot.
    private string ExtensionOf(ReadOnlySpan<byte> path)
    {
        var lastSeparator = Math.Max(path.LastIndexOf((byte)'/'), path.LastIndexOf((byte)'\\'));
        var name = path[(lastSeparator + 1)..];
        var dot = name.LastIndexOf((byte)'.');
        if (dot <= 0 || dot == name.Length - 1 || name.Length - dot - 1 > 12)
        {
            return string.Empty;
        }

        Span<byte> extension = stackalloc byte[12];
        var tail = name[(dot + 1)..];
        for (var index = 0; index < tail.Length; index++)
        {
            var value = tail[index];
            if (value is >= (byte)'A' and <= (byte)'Z')
            {
                value = (byte)(value + 32);
            }
            else if (!(value is >= (byte)'a' and <= (byte)'z' || value is >= (byte)'0' and <= (byte)'9' || value is (byte)'_' or (byte)'-' or (byte)'+'))
            {
                return string.Empty;
            }

            extension[index] = value;
        }

        return _strings.Get(extension[..tail.Length]);
    }

    // The program a shell command runs: its first word, without quotes, without its directory or its .exe, in lower case.
    private string? ShellProgramOf(ReadOnlySpan<byte> raw, bool isEscaped)
    {
        // Only the start of the command is read, as the shell reads it: the escapes of JSON are undone first. The journals write a
        // quote, an ampersand and every character that is not ASCII as \uXXXX, and a backslash of the command as two: a backslash
        // that stays is one of the command (a path of Windows, or an escape of the shell).
        Span<byte> start = stackalloc byte[160];
        var length = 0;
        var read = 0;
        for (; read < raw.Length && length < start.Length; read++)
        {
            var value = raw[read];
            if (isEscaped && value == (byte)'\\' && read + 1 < raw.Length)
            {
                var next = raw[++read];
                if (next == (byte)'u')
                {
                    if (!TryReadHex4(raw, read + 1, out var code))
                    {
                        return null;
                    }

                    read += 4;
                    if (code >= 0x80)
                    {
                        // Half of a pair is no character by itself: it is kept as one that no program name holds.
                        if (code is >= 0xD800 and <= 0xDFFF)
                        {
                            value = (byte)'?';
                        }
                        else if (new Rune(code).TryEncodeToUtf8(start[length..], out var written))
                        {
                            length += written;
                            continue;
                        }
                        else
                        {
                            // The character does not fit in what is read: the command is cut before it.
                            read -= 5;
                            break;
                        }
                    }
                    else
                    {
                        value = (byte)code;
                    }
                }
                else
                {
                    value = next switch
                    {
                        (byte)'n' or (byte)'t' or (byte)'r' or (byte)'b' or (byte)'f' => (byte)' ',
                        _ => next,
                    };
                }
            }

            // A line end or a tab separates words as a space does.
            start[length++] = value < (byte)' ' ? (byte)' ' : value;
        }

        var text = start[..length];

        // Whether the command goes on beyond what was read: a word or a value that reaches the end is then not known to be whole.
        var cut = read < raw.Length || length == start.Length;
        var begin = 0;
        scoped ReadOnlySpan<byte> word;
        while (true)
        {
            while (begin < text.Length && text[begin] is (byte)' ' or (byte)'(' or (byte)'&' or (byte)';')
            {
                begin++;
            }

            // Whether the word is called, with the call operator of PowerShell: one ampersand before it (`& "C:\Program Files\x.exe"`).
            // Two are the "and" of a shell, which calls nothing.
            var operatorAt = begin - 1;
            while (operatorAt >= 0 && text[operatorAt] == (byte)' ')
            {
                operatorAt--;
            }

            var called = operatorAt >= 0 && text[operatorAt] == (byte)'&' && (operatorAt == 0 || text[operatorAt - 1] != (byte)'&');

            // A quoted program ends at the closing quote (its path may hold spaces); any other word ends at a separator.
            var wordEnd = begin;
            if (begin < text.Length && text[begin] is (byte)'"' or (byte)'\'')
            {
                var quote = text[begin++];
                wordEnd = begin;
                while (wordEnd < text.Length && text[wordEnd] != quote)
                {
                    wordEnd++;
                }

                if (wordEnd == text.Length)
                {
                    return null;
                }

                word = text[begin..wordEnd];

                // A quoted text that starts a command is a value in PowerShell (`"secret" | docker login --password-stdin`) and a
                // program in a POSIX shell. It is taken for a program only when it is called, or when it is written as the path
                // of one and is given something that is not an operator: a text that is piped, redirected, joined or left alone
                // is a value, and a value is never kept.
                if (!called && !IsQuotedProgram(text, word, wordEnd + 1))
                {
                    return null;
                }

                break;
            }

            while (wordEnd < text.Length && text[wordEnd] is not ((byte)' ' or (byte)';' or (byte)'|' or (byte)')' or (byte)'>' or (byte)'<' or (byte)'"' or (byte)'\'' or (byte)'='))
            {
                wordEnd++;
            }

            if (wordEnd == text.Length && cut)
            {
                return null;
            }

            if (wordEnd < text.Length && text[wordEnd] is (byte)'"' or (byte)'\'')
            {
                // The word goes on in a quoted part: it is not whole.
                return null;
            }

            if (wordEnd == text.Length || text[wordEnd] != (byte)'=')
            {
                word = text[begin..wordEnd];
                break;
            }

            // NAME=value before the program (`PGPASSWORD=... psql`, `$env:TOKEN='...'; gh`) sets a variable for it: the value may be
            // a secret, so it is stepped over and never kept. A value whose end cannot be told leaves the command without a program.
            if (!TrySkipAssignedValue(text, wordEnd + 1, cut, out begin))
            {
                return null;
            }
        }

        var slash = Math.Max(word.LastIndexOf((byte)'/'), word.LastIndexOf((byte)'\\'));
        if (slash >= 0)
        {
            word = word[(slash + 1)..];
        }

        if (word.Length > 4 && word[^4..].SequenceEqual(".exe"u8))
        {
            word = word[..^4];
        }

        // The name of a program is short: a longer word (a token, a key) is not one.
        if (word.IsEmpty || word.Length > MaxProgramLength)
        {
            return null;
        }

        Span<byte> lower = stackalloc byte[MaxProgramLength];
        var letters = false;
        for (var index = 0; index < word.Length; index++)
        {
            var value = word[index];
            if (!IsProgramNameByte(value))
            {
                // An expression, a variable, a piece of text: not the name of a program.
                return null;
            }

            letters |= value is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= 0x80;
            lower[index] = value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + 32) : value;
        }

        // A number is a value (`12345678 | Set-Clipboard`), not a program.
        return letters ? _strings.Get(lower[..word.Length]) : null;
    }

    // Whether a quoted text at the start of a command is written as a program is: a path (`C:\...`, `/...`, `./...`, `../...`, `~/...`,
    // `\\server\...`), closed, then a space and something that is not an operator of the shell or the end of the command.
    private static bool IsQuotedProgram(ReadOnlySpan<byte> text, ReadOnlySpan<byte> word, int after)
    {
        var path = word.Length >= 3 && IsAsciiLetter(word[0]) && word[1] == (byte)':' && IsPathSeparator(word[2]);
        if (!path)
        {
            var start = word;
            if (!start.IsEmpty && start[0] == (byte)'~')
            {
                start = start[1..];
            }
            else
            {
                while (!start.IsEmpty && start[0] == (byte)'.' && word.Length - start.Length < 2)
                {
                    start = start[1..];
                }
            }

            path = !start.IsEmpty && IsPathSeparator(start[0]);
        }

        if (!path || after >= text.Length || text[after] != (byte)' ')
        {
            return false;
        }

        while (after < text.Length && text[after] == (byte)' ')
        {
            after++;
        }

        return after < text.Length && text[after] is not ((byte)'|' or (byte)'>' or (byte)'<' or (byte)';' or (byte)'+' or (byte)')' or (byte)',' or (byte)'&' or (byte)'=');
    }

    private static bool IsAsciiLetter(byte value) => value is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z';

    private static bool IsPathSeparator(byte value) => value is (byte)'/' or (byte)'\\';

    // A skill is named with letters, digits, `.`, `_`, `-` and `:` (a plugin and its skill): any other text given as the name of a
    // skill (a sentence, a path, a long text) is not one, and is not kept.
    private static string? SkillNameOf(string? name)
    {
        if (name is not { Length: > 0 and <= MaxSkillNameLength })
        {
            return null;
        }

        foreach (var letter in name)
        {
            if (!(char.IsAsciiLetterOrDigit(letter) || letter is '.' or '_' or '-' or ':'))
            {
                return null;
            }
        }

        return name;
    }

    // Steps over the value of a NAME=value word: a quoted text, or a plain word. False when the value has no end that can be told:
    // a quote that does not close, an escape (the backslash of a POSIX shell, the backtick of PowerShell, a doubled quote: the quote
    // or the space after it is part of the value), a command substitution, a text that goes on after the closing quote, another
    // operator of the shell, a value that goes beyond what was read. An empty value followed by a space is one too: PowerShell
    // allows the space, and the next word is then the value. What follows a value that was not stepped over whole may be a word of
    // it, so the command is then left without a program.
    private static bool TrySkipAssignedValue(ReadOnlySpan<byte> text, int valueStart, bool cut, out int next)
    {
        next = valueStart;
        if (next < text.Length && text[next] is (byte)'"' or (byte)'\'')
        {
            var quote = text[next++];
            while (next < text.Length && text[next] != quote)
            {
                if (quote == (byte)'"' && (text[next] is (byte)'\\' or (byte)'`' || (text[next] == (byte)'$' && next + 1 < text.Length && text[next + 1] is (byte)'(' or (byte)'{')))
                {
                    return false;
                }

                next++;
            }

            if (next == text.Length)
            {
                return false;
            }

            next++;
            return next == text.Length ? !cut : text[next] is (byte)' ' or (byte)';';
        }

        while (next < text.Length && text[next] is not ((byte)' ' or (byte)';'))
        {
            if (text[next] is (byte)'$' or (byte)'`' or (byte)'(' or (byte)')' or (byte)'{' or (byte)'"' or (byte)'\'' or (byte)'\\' or (byte)'|' or (byte)'&' or (byte)'<' or (byte)'>')
            {
                return false;
            }

            next++;
        }

        if (next == text.Length)
        {
            return !cut;
        }

        return next > valueStart || text[next] != (byte)' ';
    }

    private static bool TryReadHex4(ReadOnlySpan<byte> raw, int start, out int code)
    {
        code = 0;
        if (start + 4 > raw.Length)
        {
            return false;
        }

        for (var index = start; index < start + 4; index++)
        {
            var value = raw[index];
            var digit = value is >= (byte)'0' and <= (byte)'9' ? value - '0'
                : value is >= (byte)'a' and <= (byte)'f' ? value - 'a' + 10
                : value is >= (byte)'A' and <= (byte)'F' ? value - 'A' + 10
                : -1;
            if (digit < 0)
            {
                return false;
            }

            code = (code << 4) | digit;
        }

        return true;
    }

    private static bool IsProgramNameByte(byte value)
        => value is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9'
            or (byte)'.' or (byte)'_' or (byte)'-' or (byte)'+' or >= 0x80;
}
