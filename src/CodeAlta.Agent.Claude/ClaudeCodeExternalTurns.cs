using CodeAlta.Agent.Runtime;

namespace CodeAlta.Agent.Claude;

/// <summary>
/// Reads the turns added to the transcript of a Claude Code conversation outside CodeAlta (in VS Code, or by the CLI in
/// a terminal) since the session recorded it: the turns after the entry its provider state names, from where the last
/// read stopped.
/// </summary>
internal static class ClaudeCodeExternalTurns
{
    private const string TranscriptExtension = ".jsonl";

    /// <summary>Reads the turns made outside CodeAlta.</summary>
    /// <param name="configRoot">The configuration folder of the CLI (<c>~/.claude</c>).</param>
    /// <param name="state">The state the session recorded last.</param>
    /// <param name="workingDirectory">The folder the session works in: the CLI keeps the transcript in the folder named after it.</param>
    /// <param name="cancellationToken">Stops the read.</param>
    /// <returns>What was found.</returns>
    /// <remarks>
    /// The transcript is looked for only where the CLI started in <paramref name="workingDirectory"/> looks for it with
    /// <c>--resume</c>: one it does not find there is not the conversation the next turn resumes.
    /// <para>
    /// The CLI may not write the entry of the leaf the session recorded: the result of a tool under the identifier it
    /// streamed, or the last answer of a turn, which it sometimes leaves out altogether. When nothing in the transcript
    /// holds that leaf, the turns are followed from the last assistant entry the session recorded
    /// (<see cref="ClaudeCodeProviderState.Anchor"/>); the results of the calls of that entry, which the session holds
    /// already, are left out. If the last answer was never written, its preceding entry in the same turn can be used
    /// instead. The last read's position is not evidence that the conversation continued from that answer.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="state"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="configRoot"/> or <paramref name="workingDirectory"/> is empty.</exception>
    /// <exception cref="OperationCanceledException">The read was stopped.</exception>
    public static AgentExternalTurns Read(string configRoot, AgentSessionState state, string workingDirectory, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        return Read(configRoot, ClaudeCodeProviderState.Read(state), workingDirectory, cancellationToken);
    }

    /// <summary>Reads the turns made outside CodeAlta after the point a provider state names.</summary>
    /// <param name="configRoot">The configuration folder of the CLI (<c>~/.claude</c>).</param>
    /// <param name="state">The provider state, or null when the session has none of this provider.</param>
    /// <param name="workingDirectory">The folder the session works in.</param>
    /// <param name="cancellationToken">Stops the read.</param>
    /// <returns>What was found.</returns>
    /// <exception cref="ArgumentException"><paramref name="configRoot"/> or <paramref name="workingDirectory"/> is empty.</exception>
    /// <exception cref="OperationCanceledException">The read was stopped.</exception>
    public static AgentExternalTurns Read(string configRoot, ClaudeCodeProviderState? state, string workingDirectory, CancellationToken cancellationToken)
        => Read(configRoot, state, workingDirectory, null, cancellationToken);

    /// <summary>
    /// Reads the turns made outside CodeAlta after the point a provider state names, from the latest position of the
    /// transcript <paramref name="positions"/> knows, and records there where this read stopped.
    /// </summary>
    /// <param name="configRoot">The configuration folder of the CLI (<c>~/.claude</c>).</param>
    /// <param name="state">The provider state, or null when the session has none of this provider.</param>
    /// <param name="workingDirectory">The folder the session works in.</param>
    /// <param name="positions">Where the reads of this process stopped, or null.</param>
    /// <param name="cancellationToken">Stops the read.</param>
    /// <returns>What was found.</returns>
    /// <exception cref="ArgumentException"><paramref name="configRoot"/> or <paramref name="workingDirectory"/> is empty.</exception>
    /// <exception cref="OperationCanceledException">The read was stopped.</exception>
    public static AgentExternalTurns Read(
        string configRoot,
        ClaudeCodeProviderState? state,
        string workingDirectory,
        ClaudeCodeTranscriptPositions? positions,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        // A state recorded before entries were followed has no point to follow from: what comes after it is not known.
        if (state is not { Leaf: { } leaf } persisted || !IsFileName(persisted.SessionId))
        {
            return AgentExternalTurns.None;
        }

        var path = Path.Combine(ClaudeCodeProjectFolders.GetProjectFolder(configRoot, workingDirectory), persisted.SessionId + TranscriptExtension);
        var position = positions?.Choose(persisted.SessionId, persisted.Position, leaf) ?? persisted.Position;
        var result = ClaudeCodeTranscriptReader.ReadAfter(path, leaf, position, cancellationToken);
        var fromAnchor = false;
        var fromBeforeAnswer = false;
        if (persisted.UnwrittenAnswer is { } unwritten && result.Status == ClaudeCodeTranscriptReadStatus.Read &&
            result.Turns is [{ } leading, ..] && leading is { TriggerText: null, Compaction: null } &&
            !leading.Messages.Any(static message => message.Role == AgentConversationRole.User) &&
            (string.Equals(leading.FirstUuid, unwritten, StringComparison.Ordinal) ||
             string.Equals(leading.LastUuid, unwritten, StringComparison.Ordinal)))
        {
            // The session already holds this answer. If the CLI flushed it since the last read, follow from it
            // rather than adding it to the journal as an answer made outside CodeAlta.
            var late = ClaudeCodeTranscriptReader.ReadAfter(path, unwritten, null, cancellationToken, requireWrittenEntry: true);
            if (late.Status == ClaudeCodeTranscriptReadStatus.Read && string.Equals(late.Leaf, result.Leaf, StringComparison.Ordinal))
            {
                result = late;
                persisted = persisted with { Leaf = unwritten, Anchor = unwritten, UnwrittenAnswer = null };
            }
        }

        if (result.Status == ClaudeCodeTranscriptReadStatus.LeafNotFound && persisted.UnwrittenAnswer is null &&
            persisted.Anchor is { } anchor && !string.Equals(anchor, leaf, StringComparison.Ordinal))
        {
            var anchored = ClaudeCodeTranscriptReader.ReadAfter(path, anchor, position, cancellationToken);
            if (anchored.Status is ClaudeCodeTranscriptReadStatus.Read or ClaudeCodeTranscriptReadStatus.Unchanged or ClaudeCodeTranscriptReadStatus.CannotFollow)
            {
                result = anchored;
                fromAnchor = true;
            }
        }

        // The entry before this answer was sent or seen in the same turn. A generic read position can be from a
        // previous turn, and an entrypoint identifies a kind of client, not the session that sent the prompt.
        if (result.Status == ClaudeCodeTranscriptReadStatus.LeafNotFound && persisted.BeforeAnswer is { } before &&
            string.Equals(leaf, persisted.Anchor, StringComparison.Ordinal) &&
            !WasReadAt(persisted.Position, leaf) && !WasReadAt(position, leaf))
        {
            var followed = ClaudeCodeTranscriptReader.ReadAfter(path, before, null, cancellationToken, requireWrittenEntry: true);
            if (followed.Status == ClaudeCodeTranscriptReadStatus.Read && DoesNotReplayPartialAnswer(followed.Turns))
            {
                result = followed;
                persisted = persisted with { Leaf = before, Anchor = before, BeforeAnswer = null, UnwrittenAnswer = leaf };
                fromBeforeAnswer = true;
            }
        }

        positions?.Note(persisted.SessionId, result.Position);
        switch (result.Status)
        {
            case ClaudeCodeTranscriptReadStatus.Missing:
                return AgentExternalTurns.Missing;
            case ClaudeCodeTranscriptReadStatus.Unchanged when !fromAnchor:
                return AgentExternalTurns.Unchanged;
            case ClaudeCodeTranscriptReadStatus.CannotFollow or ClaudeCodeTranscriptReadStatus.LeafNotFound:
                // Nothing is appended: the conversation goes on from where the transcript is now, and what is written
                // after this point is followed from there.
                return new AgentExternalTurns(
                    AgentExternalTurnsStatus.CannotFollow,
                    [],
                    (_, _, _) => Follow(persisted, result, 0, 0).ToJson());
        }

        var turns = new List<AgentExternalTurn>(result.Turns.Count);
        var entries = new List<string>(result.Turns.Count);
        foreach (var turn in result.Turns)
        {
            IReadOnlyList<AgentConversationMessage> messages = turn.Messages;
            if ((fromAnchor || fromBeforeAnswer) && turns.Count == 0 && turn.Compaction is null &&
                messages.FirstOrDefault()?.Role is AgentConversationRole.Tool)
            {
                // The results of the calls of the anchor: the session recorded a result for each of them already.
                messages = [.. messages.SkipWhile(static message => message.Role is AgentConversationRole.Tool)];
            }

            if (turn.Compaction is null && messages.Count == 0 && turn.TriggerText is null)
            {
                continue;
            }

            turns.Add(new AgentExternalTurn(
                messages,
                ToOrigin(turn.Origin),
                turn.Entrypoint,
                turn.Timestamp,
                IsCompaction: turn.Compaction is not null,
                turn.TriggerText));
            entries.Add(turn.LastUuid);
        }

        return new AgentExternalTurns(
            AgentExternalTurnsStatus.Read,
            turns,
            (written, users, assistants) =>
            {
                ArgumentOutOfRangeException.ThrowIfNegative(written);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(written, turns.Count);
                if (written < turns.Count)
                {
                    // Between two turns: the point a fork or a rewind of the session at the next one resumes at. What
                    // the conversation cost is known only for the whole read.
                    return (persisted with
                    {
                        Users = persisted.Users + users,
                        Assistants = persisted.Assistants + assistants,
                        Leaf = written == 0 ? persisted.Leaf : entries[written - 1],
                        Anchor = written == 0 ? persisted.Anchor : entries[written - 1],
                        BeforeAnswer = null,
                        UnwrittenAnswer = written == 0 ? persisted.UnwrittenAnswer : null,
                    }).ToJson();
                }

                return Follow(persisted, result, users, assistants).ToJson();
            });
    }

    private static bool WasReadAt(ClaudeCodeTranscriptPosition? position, string leaf)
        => position is not null && (string.Equals(position.Leaf, leaf, StringComparison.Ordinal) || string.Equals(position.Tail, leaf, StringComparison.Ordinal));

    // An assistant before the next prompt may be another block of the answer the journal already holds. With no
    // boundary there is no way to tell how much of that answer the CLI wrote; keep the cannot-follow notice.
    private static bool DoesNotReplayPartialAnswer(IReadOnlyList<ClaudeCodeTranscriptTurn> turns)
        => turns is not [{ Compaction: null, TriggerText: null } leading, ..] ||
           leading.Messages.FirstOrDefault()?.Role == AgentConversationRole.User ||
           !leading.Messages.Any(static message => message.Role == AgentConversationRole.Assistant);

    /// <summary>
    /// Reads the turns of a conversation Claude Code brought from the cloud into a new transcript (<c>--teleport</c>), to
    /// add them to the session that ran in the cloud: the turns made there, marked as made in the cloud.
    /// </summary>
    /// <param name="configRoot">The configuration folder of the CLI.</param>
    /// <param name="conversationId">The conversation the teleport wrote (its <c>--session-id</c>).</param>
    /// <param name="workingDirectory">The folder the teleport ran in, which the next turns resume in.</param>
    /// <param name="users">The user messages the session holds already.</param>
    /// <param name="assistants">The assistant messages the session holds already.</param>
    /// <param name="fromTerminal">
    /// Whether the conversation was brought back in a terminal, where turns may follow: the state then stops at the
    /// continuation entry, so that the next catch-up adds them. Otherwise it records the end of the file, so that what
    /// the bring-back itself wrote there (a local command) is never added.
    /// </param>
    /// <param name="cancellationToken">Stops the read.</param>
    /// <returns>
    /// The turns with <see cref="AgentExternalTurnsStatus.Read"/>; <see cref="AgentExternalTurnsStatus.Missing"/> when the
    /// transcript is not there, or has no continuation entry yet.
    /// </returns>
    /// <exception cref="ArgumentException">An argument is empty, or <paramref name="conversationId"/> is not an identifier of the CLI.</exception>
    /// <exception cref="OperationCanceledException">The read was stopped.</exception>
    public static AgentExternalTurns ReadBroughtBack(string configRoot, string conversationId, string workingDirectory, int users, int assistants,
        bool fromTerminal, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        if (!ClaudeCodeConversationLinks.IsConversationId(conversationId))
        {
            throw new ArgumentException("A conversation of the Claude Code CLI is named by a GUID.", nameof(conversationId));
        }

        var path = Path.Combine(ClaudeCodeProjectFolders.GetProjectFolder(configRoot, workingDirectory), conversationId + TranscriptExtension);
        var result = ClaudeCodeTranscriptReader.ReadTeleported(path, cancellationToken);
        // Claude Code writes its continuation entry once the conversation of the cloud is whole: a transcript without it
        // is one it is still writing, or left unfinished, and is not brought back.
        if (result.Status == ClaudeCodeTranscriptReadStatus.Missing || !result.ContinuationFound)
        {
            return AgentExternalTurns.Missing;
        }

        var turns = new List<AgentExternalTurn>(result.Turns.Count);
        var entries = new List<string>(result.Turns.Count);
        foreach (var turn in result.Turns)
        {
            if (turn.Compaction is null && turn.Messages.Count == 0 && turn.TriggerText is null)
            {
                continue;
            }

            turns.Add(new AgentExternalTurn(turn.Messages, AgentExternalTurnOrigin.Cloud, turn.Entrypoint, turn.Timestamp,
                IsCompaction: turn.Compaction is not null, turn.TriggerText));
            entries.Add(turn.LastUuid);
        }

        // The conversation was never given the instructions of CodeAlta: its first prompt here gives them all.
        var seed = new ClaudeCodeProviderState(conversationId, users, assistants, Imported: true);
        return new AgentExternalTurns(
            AgentExternalTurnsStatus.Read,
            turns,
            (written, writtenUsers, writtenAssistants) =>
            {
                ArgumentOutOfRangeException.ThrowIfNegative(written);
                ArgumentOutOfRangeException.ThrowIfGreaterThan(written, turns.Count);
                var counted = seed with { Users = seed.Users + writtenUsers, Assistants = seed.Assistants + writtenAssistants, Cost = result.TotalCostUsd };
                if (written < turns.Count)
                {
                    return (counted with { Leaf = written == 0 ? null : entries[written - 1], Anchor = written == 0 ? null : entries[written - 1] }).ToJson();
                }

                // In a terminal the conversation may have gone on after the continuation entry: it is followed from there.
                var end = fromTerminal && result.ContinuationFound
                    ? counted with { Leaf = result.ContinuationParent, Anchor = result.ContinuationParent }
                    : counted with { Leaf = result.Leaf, Anchor = result.Leaf, Position = result.Position };
                return end.ToJson();
            });
    }

    // The state after the whole read: the counts of what was written added, the leaf and the position of the read, and
    // the cost of the conversation as the transcript last wrote it. A read without a cost (the CLI often writes none)
    // keeps the cost recorded: a CLI that resumes the conversation counts from the last cost the transcript has.
    private static ClaudeCodeProviderState Follow(ClaudeCodeProviderState persisted, ClaudeCodeTranscriptReadResult result, int users, int assistants)
        => persisted with
        {
            Users = persisted.Users + users,
            Assistants = persisted.Assistants + assistants,
            Leaf = result.Leaf ?? persisted.Leaf,
            Anchor = result.Leaf ?? persisted.Anchor,
            Position = result.Position ?? persisted.Position,
            Cost = result.TotalCostUsd ?? persisted.Cost,
            BeforeAnswer = null,
            UnwrittenAnswer = result.Status is ClaudeCodeTranscriptReadStatus.CannotFollow or ClaudeCodeTranscriptReadStatus.LeafNotFound
                ? null
                : persisted.UnwrittenAnswer,
        };

    internal static AgentExternalTurnOrigin ToOrigin(ClaudeCodeTranscriptOrigin origin)
        => origin switch
        {
            ClaudeCodeTranscriptOrigin.VsCode => AgentExternalTurnOrigin.VsCode,
            ClaudeCodeTranscriptOrigin.Terminal => AgentExternalTurnOrigin.Terminal,
            ClaudeCodeTranscriptOrigin.Unknown => AgentExternalTurnOrigin.Unknown,
            _ => AgentExternalTurnOrigin.OtherApplication,
        };

    private static bool IsFileName(string cliSessionId)
        => !cliSessionId.Contains("..", StringComparison.Ordinal) &&
           cliSessionId.AsSpan().IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
           cliSessionId.AsSpan().IndexOfAny('/', '\\') < 0;
}
