using System.Text.Json;
using System.Text.RegularExpressions;
using CodeAlta.Agent;

namespace CodeAlta.Orchestration.Runtime;

/// <summary>
/// Reads which skills a persisted user message gave the model: the notes of kind
/// <see cref="AgentInputItem.HostContext.SkillKind"/> the host put before its text, one per <c>/name</c> it expanded.
/// </summary>
public static partial class PromptSkillHistory
{
    /// <summary>Most skills read from one message.</summary>
    public const int MaximumSkills = 32;

    /// <summary>
    /// Says, in the note of a skill, the other name the message calls it by (the command of a type of artifact, such
    /// as <c>/page</c>): the model reads that name in the text, and <see cref="ReadSkills"/> gives it back.
    /// </summary>
    /// <param name="name">The name, without its slash.</param>
    /// <returns>The sentence.</returns>
    public static string CalledAs(string name) => $"The message names it as `/{name}`.";

    /// <summary>Lists the names of the skills given with a user message, in their order.</summary>
    /// <param name="details">The details of a completed user content event: its recorded input.</param>
    /// <returns>
    /// The names, possibly empty; a note whose content names no skill is left out. A skill the message calls by another
    /// name is followed by that name, which is what the text of the message shows.
    /// </returns>
    public static IReadOnlyList<string> ReadSkills(JsonElement? details)
    {
        if (details is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return [];
        var names = new List<string>();
        // (The notes are counted, not the names: a skill the message calls by another name gives two.)
        var notes = 0;
        foreach (var item in items.EnumerateArray())
        {
            if (notes == MaximumSkills) break;
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("$type", out var type) || !type.ValueEquals("hostContext")
                || !item.TryGetProperty("kind", out var kind) || !kind.ValueEquals(AgentInputItem.HostContext.SkillKind)
                || !item.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.String) continue;
            var note = value.GetString()!;
            var match = SkillName().Match(note);
            if (!match.Success) continue;
            notes++;
            names.Add(match.Groups["name"].Value);
            // (What the host wrote before the content of the skill: the content itself is not read for this.)
            if (OtherName().Match(note, 0, match.Index) is { Success: true } called) names.Add(called.Groups["name"].Value);
        }

        return names;
    }

    // The name the content of a skill begins with (SkillCatalog writes it so).
    [GeneratedRegex(@"<skill_content name=""(?<name>[^""\s<>]{1,128})""", RegexOptions.CultureInvariant)]
    private static partial Regex SkillName();

    // The other name the message calls the skill by (CalledAs).
    [GeneratedRegex(@"The message names it as `/(?<name>[^`\s<>""]{1,128})`\.", RegexOptions.CultureInvariant)]
    private static partial Regex OtherName();
}
