using System.Collections.Concurrent;
using CodeAlta.Agent;

namespace CodeAlta.Orchestration.Runtime;

/// <content>What a session is told of the artifact the user has open beside it.</content>
public sealed partial class SessionRuntimeService
{
    // What each session was last told, so that a run is told only what changed. Kept in memory: a session that comes
    // back after a restart is told again, which is harmless.
    private readonly ConcurrentDictionary<string, string> _artifactViewNoted = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets or sets what says which artifact the user has open beside a session, by the id of the session: a short
    /// text for the agent, or null when none is open. A host that shows no artifact leaves it null. The text is a note
    /// of a message, never part of the instructions, whose text stays the same for the cache of the provider.
    /// </summary>
    public Func<string, string?>? ArtifactViewContext { get; set; }

    /// <summary>The note a session is given when the artifact it was told of is no longer shown.</summary>
    internal const string ArtifactViewClosedText = "<artifact-view-context>The artifact that was open beside this session is no longer shown.</artifact-view-context>";

    // The note of the artifact shown beside a session, added to what a run sends when it differs from what the session
    // was told; `noted` is what the session then knows (empty for "none"), null when nothing is told.
    private AgentSendOptions WithArtifactViewNote(string sessionId, AgentSendOptions options, out string? noted)
    {
        noted = null;
        string? shown;
        try
        {
            shown = ArtifactViewContext?.Invoke(sessionId);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            // What cannot be read now is not told: the run goes on without the note.
            return options;
        }

        _artifactViewNoted.TryGetValue(sessionId, out var told);
        if (string.Equals(shown, told, StringComparison.Ordinal)) return options;
        noted = shown ?? string.Empty;
        return options.WithInput(new AgentInput([.. options.Input.Items, new AgentInputItem.HostContext("artifact", shown ?? ArtifactViewClosedText)]));
    }

    // The note was sent with a run: the next one tells it again only when it changed.
    private void ArtifactViewNoted(string sessionId, string? noted)
    {
        if (noted is null) return;
        if (noted.Length == 0) _artifactViewNoted.TryRemove(sessionId, out _);
        else _artifactViewNoted[sessionId] = noted;
    }

    // A session that is gone was told nothing that is kept.
    private void ForgetArtifactViewNote(string sessionId) => _artifactViewNoted.TryRemove(sessionId, out _);

    /// <summary>The note the next run of a session would carry about the artifact beside it; null when there is none to tell.</summary>
    internal string? PeekArtifactViewNote(string sessionId)
    {
        var options = WithArtifactViewNote(sessionId, new AgentSendOptions { Input = new AgentInput([]) }, out var noted);
        return noted is null ? null : options.Input.Items.OfType<AgentInputItem.HostContext>().LastOrDefault()?.Value;
    }
}
