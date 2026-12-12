using System.Collections.Concurrent;
using System.Threading.Channels;

namespace CodeAlta.Orchestration.Runtime;

public sealed partial class OwnedSessionCommandService
{
    // The original runtime event stream has a single reader. Forward only this fork's sanitized text
    // without blocking its actor; the settled journal supplies the complete answer even if the UI falls behind.
    private readonly ConcurrentDictionary<string, ChannelWriter<string>> _sideAnswers = new(StringComparer.Ordinal);

    /// <summary>Runs a side turn through the same command preparation, tool contributors and permissions as its source.</summary>
    public async Task<string> AskSideQuestionAsync(string sourceId, string? forkId, IReadOnlyList<(string Question, string Answer)> thread,
        string question, Func<string, CancellationToken, ValueTask> onFork, Func<string, CancellationToken, ValueTask> onText, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onFork);
        ArgumentNullException.ThrowIfNull(onText);
        var source = await _runtime.TryGetResumableSessionAsync(sourceId, cancellationToken).ConfigureAwait(false) ?? throw new KeyNotFoundException(sourceId);
        if (forkId is null && !_runtime.UsesSideFork(source))
            return await _runtime.AskSideQuestionAsync(sourceId, thread, question, onText, cancellationToken).ConfigureAwait(false);

        var (fork, prompt) = await _runtime.PrepareSideForkAsync(source, forkId, question, cancellationToken).ConfigureAwait(false);
        await onFork(fork.SessionId, cancellationToken).ConfigureAwait(false);
        var text = Channel.CreateBounded<string>(64);
        if (!_sideAnswers.TryAdd(fork.SessionId, text.Writer)) throw new InvalidOperationException("The side conversation is already running.");
        var stream = StreamAsync();
        try
        {
            var admission = AdmitSend(new OwnedTextSendRequest(Guid.NewGuid().ToString("N"), fork.SessionId, prompt), cancellationToken);
            if (admission is not { Kind: OwnedSessionCommandAdmissionKind.Accepted, Receipt: { } receipt })
                throw new InvalidOperationException($"The side conversation cannot start: {admission.Kind}.");
            var sent = await receipt.Completion.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (sent.RunId is null) throw new InvalidOperationException(sent.Message ?? sent.Code);
            var outcome = await _runtime.ReadSettledOutcomeAsync(fork, sent.RunId, cancellationToken).ConfigureAwait(false);
            return outcome.FinalMessage ?? throw new InvalidOperationException(outcome.FailureMessage ?? "The side conversation ended without an answer.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await _runtime.AbortTreeAsync(fork.SessionId, "side question stopped", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _sideAnswers.TryRemove(fork.SessionId, out _);
            text.Writer.TryComplete();
            await stream.ConfigureAwait(false);
        }

        async Task StreamAsync()
        {
            await foreach (var delta in text.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                await onText(delta, cancellationToken).ConfigureAwait(false);
        }
    }
}
