using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace CodeAlta.Agent.Runtime;

/// <summary>Resolves audio references for one request, without storing recordings in the conversation.</summary>
internal static class AgentAudioInputs
{
    internal const long MaximumInlineDataUrlBytes = 50L * 1024 * 1024;
    internal const int MaximumDurationSeconds = 20 * 60;
    internal const long MaximumCombinedHydratedBytes = 64L * 1024 * 1024;
    private const int BytesPerSecond = 24_000 * 2; // Mono PCM16 after decoding.

    internal static bool AcceptsAudio(AgentModelInfo? model, AgentProviderProfile? profile)
        => profile?.SupportsAudioInput == true && AgentAudioInputCapability.Read(model) == true;

    internal static bool IsAudio(AgentInputItem.File file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return file.LineRange is null && AgentAudioMediaTypes.FromFileName(file.Path) is not null;
    }

    // Treat even unsupported audio types as audio at the confidentiality and compaction boundaries.
    internal static bool IsAudio(string? mediaType)
        => mediaType?.TrimStart().StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsAudio(AgentMessagePart part) => part switch
    {
        AgentMessagePart.Uri uri => IsAudio(uri.MediaType),
        AgentMessagePart.Data data => IsAudio(data.MediaType),
        _ => false,
    };

    // Never use a URI, local path or data URL as the display name of an omitted recording.
    internal static string? DisplayName(AgentMessagePart part)
    {
        var name = part switch { AgentMessagePart.Uri uri => uri.Name, AgentMessagePart.Data data => data.Name, _ => null };
        return string.IsNullOrWhiteSpace(name) || name.AsSpan().ContainsAny('/', '\\', ':') ? null : name;
    }

    internal static IReadOnlyList<AgentConversationMessage> Resolve(IReadOnlyList<AgentConversationMessage> messages,
        AgentModelInfo? model, AgentProviderProfile? profile, AgentAudioInputCache? cache, bool asText)
    {
        ArgumentNullException.ThrowIfNull(messages);
        AgentConversationMessage[]? resolved = null;
        var remaining = MaximumCombinedHydratedBytes;
        bool? acceptsAudio = null;
        // Walk backwards so the most recent recording always has first claim on the request budget.
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var message = messages[i];
            AgentMessagePart[]? parts = null;
            for (var j = message.Parts.Count - 1; j >= 0; j--)
            {
                var part = message.Parts[j];
                if (!IsAudio(part)) continue;
                parts ??= message.Parts.ToArray();
                acceptsAudio ??= !asText && AcceptsAudio(model, profile);
                var line = part is AgentMessagePart.Uri uri && Path.IsPathFullyQualified(uri.Value) && !asText
                    ? $"File: {uri.Value}" : $"File: {DisplayName(part) ?? "audio"}";
                parts[j] = asText ? new AgentMessagePart.Text($"{line} (audio omitted in confidential mode)")
                    : !acceptsAudio.Value ? new AgentMessagePart.Text($"{line} (this model does not accept audio input)")
                    : Resolve(part, line, cache, ref remaining);
            }

            if (parts is null) continue;
            resolved ??= messages.ToArray();
            resolved[i] = message with { Parts = parts };
        }

        return resolved ?? messages;
    }

    private static AgentMessagePart Resolve(AgentMessagePart part, string line, AgentAudioInputCache? cache, ref long remaining)
    {
        const string tooLarge = "audio exceeds the 50 MiB encoded data URL limit";
        const string overBudget = "audio omitted to keep newer recordings within the combined 64 MiB decoded audio limit";
        var reference = part as AgentMessagePart.Uri;
        var data = part as AgentMessagePart.Data;
        var type = AgentAudioMediaTypes.Normalize(reference?.MediaType ?? data?.MediaType);
        if (type is null) return Note("unsupported audio format");
        var maximumBase64 = MaximumInlineDataUrlBytes - $"data:{type};base64,".Length;
        var name = reference?.Name ?? data?.Name;
        byte[] bytes;
        (long Length, long Ticks) stamp = default;
        if (reference is not null)
        {
            if (!Path.IsPathFullyQualified(reference.Value)) return Note("not a local audio file");
            try
            {
                var info = new FileInfo(reference.Value);
                if (!info.Exists) return Note("the file no longer exists");
                stamp = (info.Length, info.LastWriteTimeUtc.Ticks);
                if (stamp.Length > maximumBase64 / 4 * 3) return Note(tooLarge);
                if (cache?.TryGet(reference, stamp, out var known) == true)
                {
                    if (known.HydratedBytes > remaining) return Note(overBudget);
                    remaining -= known.HydratedBytes;
                    return known.Data;
                }

                // Bound the read even if the file grows between the stat and the open.
                using var stream = new FileStream(reference.Value, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length != stamp.Length) return Note("the audio file changed while being read");
                bytes = new byte[(int)stamp.Length];
                stream.ReadExactly(bytes);
                name ??= info.Name;
            }
            catch (Exception exception) when (IsFileError(exception))
            {
                return Note("the audio file could not be read");
            }
        }
        else
        {
            if (data!.Base64Data.Length > maximumBase64) return Note(tooLarge);
            try { bytes = Convert.FromBase64String(data.Base64Data); }
            catch (FormatException) { return Note("invalid audio data"); }
        }

        if (AgentAudioMediaTypes.TryDetect(bytes, reference?.Value ?? name) != type) return Note("invalid or mismatched audio format");
        var seconds = AgentAudioMediaTypes.TryEstimateWavDurationSeconds(bytes, out var measured) ? measured : MaximumDurationSeconds;
        if (seconds > MaximumDurationSeconds) return Note("audio exceeds the 20 minute recording limit");
        var hydrated = (long)Math.Ceiling(seconds * BytesPerSecond);
        if (hydrated > remaining) return Note(overBudget);
        remaining -= hydrated;
        var result = new AgentMessagePart.Data(data?.Base64Data ?? Convert.ToBase64String(bytes), type, name);
        if (reference is not null) cache?.Set(reference, stamp, result, hydrated);
        return result;

        AgentMessagePart.Text Note(string reason) => new($"{line} ({reason})");
    }

    internal static bool IsFileError(Exception exception)
        => exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException;
}

/// <summary>Reuses validated and encoded recordings across requests of a run until their files change.</summary>
internal sealed class AgentAudioInputCache
{
    internal sealed record Entry((long Length, long Ticks) Stamp, AgentMessagePart.Data Data, long HydratedBytes);
    private readonly ConcurrentDictionary<AgentMessagePart.Uri, Entry> _parts = new();

    internal bool TryGet(AgentMessagePart.Uri reference, (long, long) stamp, [NotNullWhen(true)] out Entry? entry)
        => _parts.TryGetValue(reference, out entry) && entry.Stamp == stamp;

    internal void Set(AgentMessagePart.Uri reference, (long, long) stamp, AgentMessagePart.Data data, long hydratedBytes)
        => _parts[reference] = new Entry(stamp, data, hydratedBytes);

    internal void Clear() => _parts.Clear();
}
