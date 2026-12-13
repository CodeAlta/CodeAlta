namespace CodeAlta.Agent.Runtime.Compaction;

internal static class AgentCompactionChunker
{
    public static IReadOnlyList<IReadOnlyList<AgentConversationMessage>> CreateChunks(
        IReadOnlyList<AgentConversationMessage> messages,
        int maxInputTokens,
        Func<IReadOnlyList<AgentConversationMessage>, long> estimateChunkTokens)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(estimateChunkTokens);

        if (messages.Count == 0)
        {
            return [];
        }

        var normalizedMessages = ExpandOversizedTextMessages(messages, maxInputTokens, estimateChunkTokens);
        var normalizedUnits = AgentCompactionCanonicalizer.Normalize(normalizedMessages);
        var chunks = new List<IReadOnlyList<AgentConversationMessage>>();
        var currentChunk = new List<AgentCompactionUnit>();

        foreach (var unit in normalizedUnits)
        {
            currentChunk.Add(unit);
            if (currentChunk.Count == 1)
            {
                continue;
            }

            if (estimateChunkTokens(FlattenUnits(currentChunk)) <= maxInputTokens)
            {
                continue;
            }

            currentChunk.RemoveAt(currentChunk.Count - 1);
            chunks.Add(FlattenUnits(currentChunk));
            currentChunk = [unit];
        }

        if (currentChunk.Count > 0)
        {
            chunks.Add(FlattenUnits(currentChunk));
        }

        return chunks;
    }

    public static IReadOnlyList<IReadOnlyList<AgentConversationMessage>> TrySplitForRetry(
        IReadOnlyList<AgentConversationMessage> messages,
        int maxInputTokens,
        Func<IReadOnlyList<AgentConversationMessage>, long> estimateChunkTokens)
    {
        var chunks = CreateChunks(messages, maxInputTokens, estimateChunkTokens);
        if (chunks.Count > 1)
        {
            return chunks;
        }

        var normalizedUnits = AgentCompactionCanonicalizer.Normalize(messages);
        if (normalizedUnits.Count > 1)
        {
            var midpoint = normalizedUnits.Count / 2;
            return
            [
                FlattenUnits(normalizedUnits.Take(midpoint).ToList()),
                FlattenUnits(normalizedUnits.Skip(midpoint).ToList()),
            ];
        }

        if (messages.Count == 1 && TryGetSplittableText(messages[0], out var text))
        {
            var trimmed = text.Trim();
            if (trimmed.Length >= 2)
            {
                var splitMessages = SplitMessage(messages[0], trimmed, (trimmed.Length + 1) / 2);
                if (splitMessages.Count > 1)
                {
                    return splitMessages.Select(static part => (IReadOnlyList<AgentConversationMessage>)[part]).ToArray();
                }
            }
        }

        return [];
    }

    private static IReadOnlyList<AgentConversationMessage> ExpandOversizedTextMessages(
        IReadOnlyList<AgentConversationMessage> messages,
        int maxInputTokens,
        Func<IReadOnlyList<AgentConversationMessage>, long> estimateChunkTokens)
    {
        if (maxInputTokens <= 0)
        {
            return messages;
        }

        var maxChunkCharacters = Math.Max((int)Math.Min((long)maxInputTokens * 4, int.MaxValue), 256);
        var expanded = new List<AgentConversationMessage>(messages.Count);
        foreach (var message in messages)
        {
            if (!TrySplitMessage(message, maxInputTokens, maxChunkCharacters, messages.Count == 1, estimateChunkTokens, out var splitMessages))
            {
                expanded.Add(message);
                continue;
            }

            expanded.AddRange(splitMessages);
        }

        return expanded;
    }

    private static IReadOnlyList<AgentConversationMessage> FlattenUnits(IReadOnlyList<AgentCompactionUnit> units)
        => units.SelectMany(static unit => unit.SourceMessages).ToArray();

    private static bool TrySplitMessage(
        AgentConversationMessage message,
        int maxInputTokens,
        int maxChunkCharacters,
        bool checkSerializedEstimate,
        Func<IReadOnlyList<AgentConversationMessage>, long> estimateChunkTokens,
        out IReadOnlyList<AgentConversationMessage> splitMessages)
    {
        if (!TryGetSplittableText(message, out var text))
        {
            splitMessages = [];
            return false;
        }

        var chunkCharacters = maxChunkCharacters;
        if (text.Length <= chunkCharacters && text.Length >= 2)
        {
            var estimated = AgentTokenEstimator.EstimateTextTokens(text);
            if (checkSerializedEstimate)
            {
                estimated = Math.Max(estimated, estimateChunkTokens([message]));
            }

            if (estimated > maxInputTokens)
            {
                var trimmed = text.Trim();
                if (trimmed.Length >= 2)
                {
                    text = trimmed;
                    chunkCharacters = (int)Math.Clamp((long)text.Length * maxInputTokens / estimated, 1L, (text.Length + 1) / 2);
                }
            }
        }

        if (text.Length <= chunkCharacters)
        {
            splitMessages = [];
            return false;
        }

        splitMessages = SplitMessage(message, text, chunkCharacters);
        return splitMessages.Count > 1;
    }

    private static bool TryGetSplittableText(
        AgentConversationMessage message,
        out string text)
    {
        if (message.Parts.Count != 1)
        {
            text = string.Empty;
            return false;
        }

        switch (message.Parts[0])
        {
            case AgentMessagePart.Text textPart when !string.IsNullOrWhiteSpace(textPart.Value):
                text = textPart.Value;
                return true;
            // Never split protected reasoning: stripping ProtectedData would expose text the serializer omits.
            case AgentMessagePart.Reasoning reasoning when string.IsNullOrWhiteSpace(reasoning.ProtectedData)
                && !string.IsNullOrWhiteSpace(reasoning.Value):
                text = reasoning.Value!;
                return true;
            default:
                text = string.Empty;
                return false;
        }
    }

    private static IReadOnlyList<AgentConversationMessage> SplitMessage(
        AgentConversationMessage message,
        string value,
        int maxChunkCharacters)
    {
        var parts = new List<AgentConversationMessage>();
        var start = 0;
        while (start < value.Length)
        {
            var length = Math.Min(maxChunkCharacters, value.Length - start);
            var end = start + length;
            if (end < value.Length)
            {
                var breakIndex = value.LastIndexOfAny(['\n', '\r', ' ', '\t'], end - 1, length);
                if (breakIndex > start + (length / 2))
                {
                    end = breakIndex + 1;
                }
            }

            var chunk = value[start..end].Trim();
            if (!string.IsNullOrWhiteSpace(chunk))
            {
                AgentMessagePart part = message.Parts[0] is AgentMessagePart.Text text
                    ? text with { Value = chunk }
                    : new AgentMessagePart.Reasoning(chunk, ProtectedData: null);
                parts.Add(new AgentConversationMessage(message.Role, [part]));
            }

            start = end;
        }

        return parts;
    }
}
