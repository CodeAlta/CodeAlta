using CodeAlta.Agent;
using CodeAlta.Agent.Runtime;

namespace CodeAlta.Orchestration.Runtime;

public sealed partial class SessionRuntimeService
{
    /// <summary>
    /// Answers a side question about a session with its provider and its model, from the conversation its journal holds,
    /// while it runs or not. No CodeAlta session is created, attached or written, and the question and its answer are
    /// not added to its history. Provider-side retention follows the provider's own policy.
    /// </summary>
    /// <param name="sessionId">The session the question is about.</param>
    /// <param name="question">The question.</param>
    /// <param name="onText">Receives the text of the answer as it streams.</param>
    /// <param name="cancellationToken">Stops the request.</param>
    /// <returns>The whole answer.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> or <paramref name="question"/> is blank.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="onText"/> is null.</exception>
    /// <exception cref="KeyNotFoundException">No such session, or its provider is not configured.</exception>
    /// <exception cref="NotSupportedException">The provider of the session runs an agent of its own, or the session is confidential.</exception>
    /// <exception cref="InvalidOperationException">Neither the session nor its provider names a model.</exception>
    /// <exception cref="IOException">The journal cannot be read.</exception>
    /// <exception cref="ObjectDisposedException">The runtime has closed.</exception>
    /// <exception cref="OperationCanceledException">The request was stopped.</exception>
    public Task<string> AskSideQuestionAsync(string sessionId, string question, Func<string, CancellationToken, ValueTask> onText,
        CancellationToken cancellationToken = default)
        => AskSideQuestionAsync(sessionId, [], question, onText, cancellationToken);

    /// <summary>
    /// Answers a follow-up of a side thread about a session as <see cref="AskSideQuestionAsync(string, string, Func{string, CancellationToken, ValueTask}, CancellationToken)"/>
    /// does, with the earlier turns of the thread in view. The conversation of the session is read again for each turn.
    /// </summary>
    /// <param name="sessionId">The session the question is about.</param>
    /// <param name="thread">The earlier questions of the thread and their answers, the oldest first; empty for a new thread.</param>
    /// <param name="question">The question.</param>
    /// <param name="onText">Receives the text of the answer as it streams.</param>
    /// <param name="cancellationToken">Stops the request.</param>
    /// <returns>The whole answer.</returns>
    public async Task<string> AskSideQuestionAsync(string sessionId, IReadOnlyList<(string Question, string Answer)> thread, string question,
        Func<string, CancellationToken, ValueTask> onText, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        ArgumentNullException.ThrowIfNull(onText);
        return await AdmitAsync(() => AskSideQuestionBodyAsync(sessionId, thread, question, onText, cancellationToken), cancellationToken)
            .WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the model of a provider one thing about files of this computer, in one request without tools that belongs to
    /// no session: the model gets the system message and the prompt, and nothing of a session, of a project or of the
    /// user. No CodeAlta session is created or written. Provider-side retention follows the provider's own policy.
    /// </summary>
    /// <param name="providerKey">The provider: whoever calls this has shown the user that it receives the prompt.</param>
    /// <param name="modelId">The model; null for the default model of the provider.</param>
    /// <param name="reasoningEffort">The reasoning effort, or null.</param>
    /// <param name="purpose">What the request is for, in a word: it starts the identifier the provider sees.</param>
    /// <param name="systemMessage">What the model is told it does.</param>
    /// <param name="prompt">The prompt.</param>
    /// <param name="folder">
    /// The folder the prompt holds files of; null when it holds none. Every folder above it that is a project decides,
    /// and the repository of a worktree of git with its checkout: one that is pseudonymized refuses the request.
    /// </param>
    /// <param name="cancellationToken">Stops the request.</param>
    /// <returns>The whole answer.</returns>
    /// <exception cref="ArgumentException"><paramref name="providerKey"/>, <paramref name="purpose"/>, <paramref name="systemMessage"/> or <paramref name="prompt"/> is blank.</exception>
    /// <exception cref="KeyNotFoundException">The provider is not configured.</exception>
    /// <exception cref="NotSupportedException">
    /// The provider runs an agent of its own and no turn it does not keep; or a project the folder is in is
    /// pseudonymized, or its configuration cannot be read: the request would send its files outside the boundary of
    /// its sessions.
    /// </exception>
    /// <exception cref="InvalidOperationException">Neither the caller nor the provider names a model.</exception>
    /// <exception cref="ObjectDisposedException">The runtime has closed.</exception>
    /// <exception cref="OperationCanceledException">The request was stopped.</exception>
    public async Task<string> AskWithoutSessionAsync(string providerKey, string? modelId, AgentReasoningEffort? reasoningEffort, string purpose,
        string systemMessage, string prompt, string? folder, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        ArgumentException.ThrowIfNullOrWhiteSpace(systemMessage);
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        return await AdmitAsync(() =>
        {
            // As a side question refuses a confidential session: what is asked here goes through no pseudonymization.
            if (folder is not null && !SendsAsItIs(folder))
                throw new NotSupportedException("The project of these files is pseudonymized, or its configuration cannot be read: the request would send them without pseudonymization, so it is not asked.");
            // A folder of its own, with nothing in it: a provider that needs a folder to run in finds no project there.
            var runsIn = Directory.CreateDirectory(Path.Combine(_catalogOptions.GlobalRoot, "cache", "requests-without-session")).FullName;
            return _agentHub.AskWithoutSessionAsync(providerKey, modelId, reasoningEffort, runsIn, purpose, systemMessage, _ => prompt,
                static (_, _) => ValueTask.CompletedTask, cancellationToken);
        }, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    // Whether the files of a folder may be sent as they are: no folder above it is a project that is pseudonymized, or
    // whose configuration cannot be read. A sub-project, its repository and a project that holds both are all folders
    // above it; the checkout of a worktree of git also answers for the repository it is a worktree of, whose
    // configuration its sessions read.
    private bool SendsAsItIs(string folder)
    {
        for (var current = Path.GetFullPath(folder); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if (_configStore.ReadProjectPseudonymized(current) != false) return false;
            if (MainRepositoryOf(current) is { } main && _configStore.ReadProjectPseudonymized(main) != false) return false;
        }

        return true;
    }

    // The repository a folder is a worktree of: its `.git` is then a file that names a folder under
    // `<repository>/.git/worktrees/`. Null for any other folder.
    private static string? MainRepositoryOf(string folder)
    {
        try
        {
            var link = new FileInfo(Path.Combine(folder, ".git"));
            if (!link.Exists || link.Length > 4096) return null;
            var text = File.ReadAllText(link.FullName).Trim();
            if (!text.StartsWith("gitdir:", StringComparison.Ordinal)) return null;
            var named = Path.GetFullPath(text["gitdir:".Length..].Trim(), folder).Replace('\\', '/');
            var marker = named.LastIndexOf("/.git/worktrees/", StringComparison.OrdinalIgnoreCase);
            return marker <= 0 ? null : Path.GetFullPath(named[..marker]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task<string> AskSideQuestionBodyAsync(string sessionId, IReadOnlyList<(string Question, string Answer)> thread, string question,
        Func<string, CancellationToken, ValueTask> onText, CancellationToken cancellationToken)
    {
        var session = await TryGetResumableSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"No session '{sessionId}'.");
        // A side question sends the conversation of the session in one request of its own, outside the boundary of the session.
        if (await IsConfidentialAsync(session, cancellationToken).ConfigureAwait(false))
            throw new NotSupportedException("This session is confidential: a side question would send its conversation without pseudonymization, so it is not asked.");
        var providerKey = string.IsNullOrWhiteSpace(session.ProviderKey) ? session.ProviderId : session.ProviderKey;
        if (string.IsNullOrWhiteSpace(providerKey)) throw new KeyNotFoundException($"The session '{sessionId}' names no provider.");
        Exception? historyError = null;
        var history = await TryReadStoredHistoryOwnedBodyAsync(session, ex => historyError = ex, cancellationToken).ConfigureAwait(false)
            ?? throw new IOException($"The history of session '{sessionId}' could not be read.", historyError);
        var conversation = AgentSession.ReadConversation(history);
        var folder = string.IsNullOrWhiteSpace(session.WorktreeDirectory) ? session.WorkingDirectory : session.WorktreeDirectory;
        return await _agentHub.AskSideQuestionAsync(providerKey, session.ModelId, session.ReasoningEffort, folder, conversation, thread, question,
            onText, cancellationToken).ConfigureAwait(false);
    }
}
