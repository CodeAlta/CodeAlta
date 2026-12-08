using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Agent;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>What the host told the model about memory with a user message.</summary>
/// <param name="Mode">The memory mode the session changed to (<c>read_write</c>, <c>read_only</c> or <c>off</c>); null when the message carries no change of mode.</param>
/// <param name="Recalled">The number of memories the host recalled for the message; 0 when it recalled none.</param>
public sealed record PromptMemoryNote(string? Mode, int Recalled);

/// <summary>
/// Reads what a persisted user message says of memory: the notes of kind <see cref="ModeKind"/> (a change of the memory
/// mode of the session) and <see cref="RecallKind"/> (memories recalled for the turn) the host put with its text.
/// </summary>
public static partial class PromptMemoryHistory
{
    /// <summary>The kind of the note of a change of memory mode.</summary>
    public const string ModeKind = "memory";

    /// <summary>The kind of the note of the memories recalled for a turn.</summary>
    public const string RecallKind = "memory-recall";

    /// <summary>Most recalled memories counted in one message.</summary>
    public const int MaximumRecalled = 32;

    /// <summary>Reads the memory notes given with a user message.</summary>
    /// <param name="details">The details of a completed user content event: its recorded input.</param>
    /// <returns>What the notes say, or null when the message has none. The content of a recalled memory is never returned.</returns>
    public static PromptMemoryNote? ReadNote(JsonElement? details)
    {
        if (details is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        string? mode = null;
        var recalled = 0;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("$type", out var type) || !type.ValueEquals("hostContext")
                || !item.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String
                || !item.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String) continue;
            if (kind.ValueEquals(ModeKind))
            {
                if (ModeText().Match(value.GetString()!) is { Success: true } match) mode = match.Groups["mode"].Value;
            }
            else if (kind.ValueEquals(RecallKind))
            {
                recalled = Math.Min(MaximumRecalled, recalled + RecalledItem().Count(value.GetString()!));
            }
        }

        return mode is null && recalled == 0 ? null : new PromptMemoryNote(mode, recalled);
    }

    /// <summary>
    /// Removes host-injected memory and memory-recall <c>hostContext</c> items from a recorded <c>AgentInput</c>
    /// details payload so recalled memory text never crosses the history wire projection.
    /// </summary>
    public static JsonElement? StripMemoryHostContext(JsonElement? details)
    {
        if (details is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return details;
        }

        var hasMemoryItem = false;
        foreach (var item in items.EnumerateArray())
        {
            if (IsMemoryHostContextItem(item))
            {
                hasMemoryItem = true;
                break;
            }
        }

        if (!hasMemoryItem) return details;

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.NameEquals("items"))
                {
                    writer.WritePropertyName("items");
                    writer.WriteStartArray();
                    foreach (var item in items.EnumerateArray())
                    {
                        if (!IsMemoryHostContextItem(item))
                        {
                            item.WriteTo(writer);
                        }
                    }

                    writer.WriteEndArray();
                }
                else
                {
                    prop.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.ToArray());
        return doc.RootElement.Clone();
    }

    private static bool IsMemoryHostContextItem(JsonElement item)
        => item.ValueKind == JsonValueKind.Object
            && item.TryGetProperty("$type", out var type) && type.ValueEquals("hostContext")
            && item.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String
            && (kind.ValueEquals(ModeKind) || kind.ValueEquals(RecallKind));

    // The mode a note of a change names (MemoryPromptHelper.BuildModeChangeNote).
    [GeneratedRegex(@"Memory mode: (?<mode>read_write|read_only|off)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ModeText();

    // One recalled memory: a line that starts with its id (and optional legacy scope/type tag) followed by ` — `
    // (MemoryPromptHelper.BuildAutoRecallNote). A line of the body of a memory that only looks like a list item is not one.
    [GeneratedRegex(@"^- `[A-Za-z0-9_-]{1,80}`(?: \((?:user|space|project)/(?:user|feedback|project|reference)\))? — ", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex RecalledItem();
}
