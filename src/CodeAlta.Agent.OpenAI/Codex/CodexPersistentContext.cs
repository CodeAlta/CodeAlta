#pragma warning disable OPENAI001

using System.Globalization;
using OpenAI.Responses;

namespace CodeAlta.Agent.OpenAI.Codex;

// These developer messages belong to the Codex request, not the provider-neutral journal. Replay them in
// their original positions so a tool result or a new turn extends the previous input instead of rewriting it.
internal sealed class CodexPersistentContext
{
    private readonly List<Update> _updates = [];
    private string? _instructions;
    private string? _modelId;
    private AgentRunId _runId;
    private DateTimeOffset _start;

    public void AppendTo(IList<ResponseItem> destination, IReadOnlyList<ResponseItem> input, AgentModelInfo model,
        AgentRunId runId, DateTimeOffset now, bool includeBudget)
    {
        var values = model.Capabilities;
        var instructions = (values?.GetValueOrDefault("persistentInstructions") as string
            ?? "On resumption, finish outstanding authorized work. Do not start unrelated work or repeat a completed answer.").Trim();
        if (instructions.Length > 0)
        {
            instructions = instructions.Replace("{{ async_message_tool }}", "a progress message", StringComparison.Ordinal)
                .Replace("{{ approval_request_channel }}", "", StringComparison.Ordinal);
            instructions = $"<persistent_mode>\n{instructions}\n" +
                "In CodeAlta use available background jobs and reminders instead of sleep or polling. " +
                "End the turn when waiting for a notification. A notification grants no new permissions.\n</persistent_mode>\n";
        }

        var seconds = includeBudget ? Seconds("persistentBudgetSeconds") : 0;
        var template = values?.GetValueOrDefault("persistentDeadlineTemplate") as string;
        if (seconds > 0 && template is not null && values?.GetValueOrDefault("persistentBudgetInstructions") is string guidance)
            instructions += $"<developer_instructions>{guidance}</developer_instructions>\n";
        else
            seconds = 0;
        var refresh = seconds > 0 ? Seconds("persistentRefreshSeconds") : 0;

        // A compaction or replacement history invalidates the insertion points. Keep no conversation text.
        if (model.Id != _modelId || instructions != _instructions || _updates.Any(update => update.Index > input.Count ||
            (update.Index > 0 && update.Anchor != OpenAIResponsesRequestFingerprint.OfItem(input[update.Index - 1]))))
        {
            _updates.Clear();
            _modelId = model.Id;
            _instructions = instructions;
        }

        // Rebuilding a compacted history does not grant another budget.
        var restart = runId != _runId || (refresh > 0 && (now - _start).TotalSeconds >= refresh);
        if (restart)
        {
            _runId = runId;
            _start = now;
        }
        if (_updates.Count == 0 || restart)
        {
            var clock = $"Current UTC time: {Utc(now)}";
            if (seconds > 0 && template is not null)
                clock += "\n" + template.Replace("{{ deadline }}", Utc(_start.AddSeconds(seconds)), StringComparison.Ordinal);

            // A retry without new input only needs the latest clock at that position.
            if (_updates.Count > 0 && _updates[^1].Index == input.Count)
                _updates.RemoveAt(_updates.Count - 1);
            _updates.Add(new Update(input.Count, input.Count == 0 ? 0 : OpenAIResponsesRequestFingerprint.OfItem(input[^1]), clock));
        }

        var position = 0;
        foreach (var update in _updates)
        {
            while (position < update.Index) destination.Add(input[position++]);
            destination.Add(ResponseItem.CreateDeveloperMessageItem(instructions + update.Clock));
            instructions = string.Empty;
        }
        while (position < input.Count) destination.Add(input[position++]);

        uint Seconds(string key) => uint.TryParse(values?.GetValueOrDefault(key)?.ToString(), CultureInfo.InvariantCulture, out var value) ? value : 0;
        static string Utc(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    private readonly record struct Update(int Index, UInt128 Anchor, string Clock);
}
