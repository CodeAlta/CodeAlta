using CodeAlta.Agent.Runtime.Images;

namespace CodeAlta.Agent.Runtime.Compaction;

internal static class AgentMediaCompaction
{
    public static bool ContainsPrunableInlineImages(
        IReadOnlyList<AgentConversationMessage> messages,
        Func<AgentConversationMessage, bool>? preserveMessage = null)
    {
        ArgumentNullException.ThrowIfNull(messages);

        foreach (var message in messages)
        {
            if (preserveMessage?.Invoke(message) == true)
            {
                continue;
            }

            foreach (var part in message.Parts)
            {
                if (AgentAudioInputs.IsAudio(part) || part is AgentMessagePart.Data data && IsImage(data.MediaType))
                {
                    return true;
                }

                if (part is AgentMessagePart.ToolResult toolResult && AgentToolResultImages.HasImages(toolResult.Result))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static (int Images, int Audio) CountPrunableMedia(
        IReadOnlyList<AgentConversationMessage> messages,
        int messageCount)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentOutOfRangeException.ThrowIfNegative(messageCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(messageCount, messages.Count);

        var imageCount = 0;
        var audioCount = 0;
        for (var index = 0; index < messageCount; index++)
        {
            foreach (var part in messages[index].Parts)
            {
                if (AgentAudioInputs.IsAudio(part))
                {
                    audioCount++;
                    continue;
                }

                if (part is AgentMessagePart.Data data && IsImage(data.MediaType))
                {
                    imageCount++;
                    continue;
                }

                if (part is AgentMessagePart.ToolResult toolResult && AgentToolResultImages.HasImages(toolResult.Result))
                {
                    foreach (var item in toolResult.Result.Items)
                    {
                        if (AgentToolResultImages.IsImage(item))
                        {
                            imageCount++;
                        }
                    }
                }
            }
        }

        return (imageCount, audioCount);
    }

    public static AgentInlineMediaPruneResult PruneInlineImages(
        IReadOnlyList<AgentConversationMessage> messages,
        Func<AgentConversationMessage, bool>? preserveMessage = null)
    {
        ArgumentNullException.ThrowIfNull(messages);

        AgentConversationMessage[]? rewrittenMessages = null;
        var prunedImageCount = 0;
        var prunedAudioCount = 0;
        var prunedBase64Characters = 0L;

        for (var messageIndex = 0; messageIndex < messages.Count; messageIndex++)
        {
            var message = messages[messageIndex];
            if (preserveMessage?.Invoke(message) == true)
            {
                rewrittenMessages?[messageIndex] = message;
                continue;
            }

            List<AgentMessagePart>? rewrittenParts = null;
            for (var partIndex = 0; partIndex < message.Parts.Count; partIndex++)
            {
                var part = message.Parts[partIndex];
                if (AgentAudioInputs.IsAudio(part))
                {
                    rewrittenParts ??= CopyPriorParts(message.Parts, partIndex);
                    rewrittenParts.Add(new AgentMessagePart.Text(OmittedAudio(part)));
                    prunedAudioCount++;
                    if (part is AgentMessagePart.Data audio) prunedBase64Characters += audio.Base64Data.Length;
                    continue;
                }

                if (part is AgentMessagePart.Data data && IsImage(data.MediaType))
                {
                    rewrittenParts ??= CopyPriorParts(message.Parts, partIndex);
                    rewrittenParts.Add(CreateOmittedImagePlaceholder(data));
                    prunedImageCount++;
                    prunedBase64Characters += data.Base64Data.Length;
                    continue;
                }

                if (part is AgentMessagePart.ToolResult toolResult && AgentToolResultImages.HasImages(toolResult.Result))
                {
                    var items = new List<AgentToolResultItem>(toolResult.Result.Items.Count);
                    foreach (var item in toolResult.Result.Items)
                    {
                        if (!AgentToolResultImages.IsImage(item))
                        {
                            items.Add(item);
                            continue;
                        }

                        items.Add(CreateOmittedImagePlaceholder(item));
                        prunedImageCount++;
                        prunedBase64Characters += item is AgentToolResultItem.Image inline ? inline.Base64Data.Length : 0;
                    }

                    rewrittenParts ??= CopyPriorParts(message.Parts, partIndex);
                    rewrittenParts.Add(toolResult with { Result = toolResult.Result with { Items = items } });
                    continue;
                }

                rewrittenParts?.Add(part);
            }

            if (rewrittenParts is null)
            {
                rewrittenMessages?[messageIndex] = message;
                continue;
            }

            rewrittenMessages ??= CopyPriorMessages(messages, messageIndex);
            rewrittenMessages[messageIndex] = new AgentConversationMessage(message.Role, rewrittenParts);
        }

        return new AgentInlineMediaPruneResult(
            rewrittenMessages ?? messages,
            prunedImageCount,
            prunedAudioCount,
            prunedBase64Characters);
    }

    internal static bool IsAudio(string? mediaType) => AgentAudioInputs.IsAudio(mediaType);

    internal static string OmittedAudio(AgentMessagePart part)
    {
        var type = part is AgentMessagePart.Data data ? data.MediaType : ((AgentMessagePart.Uri)part).MediaType;
        return $"[Audio attachment omitted from retained context: {AgentAudioInputs.DisplayName(part) ?? "audio"}; mediaType={AgentAudioMediaTypes.Normalize(type) ?? "audio/*"}.]";
    }

    public static bool IsImage(string? mediaType)
        => mediaType is not null &&
           mediaType.Trim().StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    private static List<AgentMessagePart> CopyPriorParts(
        IReadOnlyList<AgentMessagePart> parts,
        int count)
    {
        var rewrittenParts = new List<AgentMessagePart>(parts.Count);
        for (var index = 0; index < count; index++)
        {
            rewrittenParts.Add(parts[index]);
        }

        return rewrittenParts;
    }

    private static AgentConversationMessage[] CopyPriorMessages(
        IReadOnlyList<AgentConversationMessage> messages,
        int count)
    {
        var rewrittenMessages = new AgentConversationMessage[messages.Count];
        for (var index = 0; index < count; index++)
        {
            rewrittenMessages[index] = messages[index];
        }

        return rewrittenMessages;
    }

    private static AgentMessagePart.Text CreateOmittedImagePlaceholder(AgentMessagePart.Data data)
    {
        var name = string.IsNullOrWhiteSpace(data.Name) ? "image" : data.Name.Trim();
        var mediaType = string.IsNullOrWhiteSpace(data.MediaType) ? "image/*" : data.MediaType.Trim();
        var byteCount = EstimateDecodedByteCount(data.Base64Data);
        var sizeDescription = byteCount is > 0
            ? $"approximately {byteCount.Value} bytes"
            : $"{data.Base64Data.Length} base64 characters";
        return new AgentMessagePart.Text(
            $"[Image attachment omitted from retained context: {name}; mediaType={mediaType}; originalSize={sizeDescription}.]");
    }

    // The image of a tool result outside the run that read it: the model keeps a line that names it.
    private static AgentToolResultItem.Text CreateOmittedImagePlaceholder(AgentToolResultItem image)
    {
        return new AgentToolResultItem.Text($"[Image omitted from retained context: {AgentToolResultImages.Name(image)}.]");
    }

    private static long? EstimateDecodedByteCount(string base64Data)
    {
        if (string.IsNullOrWhiteSpace(base64Data))
        {
            return 0;
        }

        var length = base64Data.Length;
        while (length > 0 && char.IsWhiteSpace(base64Data[length - 1]))
        {
            length--;
        }

        var padding = 0;
        for (var index = length - 1; index >= 0 && base64Data[index] == '='; index--)
        {
            padding++;
        }

        if (length < padding)
        {
            return null;
        }

        return Math.Max(0, (length * 3L / 4L) - padding);
    }
}

internal sealed record AgentInlineMediaPruneResult(
    IReadOnlyList<AgentConversationMessage> Messages,
    int PrunedImageCount,
    int PrunedAudioCount,
    long PrunedBase64Characters)
{
    public (int Images, int Audio) PrunedMediaCount => (PrunedImageCount, PrunedAudioCount);
}
