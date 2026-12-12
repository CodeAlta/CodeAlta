using System.Runtime.CompilerServices;
using System.Threading.Channels;
using CodeAlta.Orchestration.Runtime;
using NeoAstra.Rpc;

namespace CodeAlta.Desktop.Rpc;

/// <summary>
/// The side questions of the composer (<c>/ask</c>): a question about a session, answered by its model from its
/// conversation, while it runs or not. Each cached thread lives in a separate hidden session.
/// </summary>
[NeoRpcService("sideQuestion", Version = 1)]
internal sealed class SideQuestionService
{
    internal const int MaximumQuestionLength = 16_384;
    internal const int MaximumThreadTurns = 20;
    /// <summary>The most an earlier answer of a thread may hold: the page cuts a longer one before it sends it.</summary>
    internal const int MaximumAnswerLength = 131_072;
    private readonly Func<string, IReadOnlyList<(string Question, string Answer)>, string, Func<string, CancellationToken, ValueTask>, CancellationToken, Task<string>> _ask;
    private readonly string _epoch;

    /// <summary>Creates the service on the runtime of the sessions.</summary>
    internal SideQuestionService(SessionRuntimeService runtime, OwnedSessionCommandService commands, string epoch)
        : this((runtime ?? throw new ArgumentNullException(nameof(runtime))).AskSideQuestionAsync, epoch)
    {
        _runtime = runtime;
        _commands = commands;
    }

    private readonly SessionRuntimeService? _runtime;
    private readonly OwnedSessionCommandService? _commands;

    /// <summary>Opens, shows, deletes or unlinks a thread, always relative to its source.</summary>
    [NeoRpcMethod("threads")]
    public async Task<SideThreadResponse> ThreadsAsync(SideThreadRequest request, CancellationToken cancellationToken)
    {
        if (_runtime is null || request is null || string.IsNullOrWhiteSpace(request.SessionId) || request.SessionId.Length > 256
            || request.ForkId?.Length > 256 || !IsValid(request.Thread)) return new("invalid_request");
        if (request.ExpectedHostEpoch != _epoch) return new("stale_epoch");
        try
        {
            switch (request.Action)
            {
                case "list":
                    var threads = await _runtime.ReadSideThreadsAsync(request.SessionId, cancellationToken).ConfigureAwait(false);
                    return new("ok", Threads: threads.Select(thread => new SideThreadRow(thread.ForkId, thread.UpdatedAt,
                        thread.Turns.Select(turn => new SideQuestionTurn(turn.Question, turn.Answer)).ToArray())).ToArray());
                case "show":
                    var id = await _runtime.ShowSideForkAsync(request.SessionId, request.ForkId,
                        request.Thread?.Select(turn => new SideTurn(turn.Question, turn.Answer)).ToArray() ?? [], cancellationToken).ConfigureAwait(false);
                    return new("ok", id);
                case "open" when request.ForkId is not null:
                    await _runtime.OpenSideForkAsync(request.SessionId, request.ForkId, cancellationToken).ConfigureAwait(false);
                    return new("ok");
                case "delete" when request.ForkId is not null:
                    await _runtime.DeleteSideForkAsync(request.SessionId, request.ForkId, cancellationToken).ConfigureAwait(false);
                    return new("ok");
                case "close" when request.ForkId is not null:
                    await _runtime.WhenSettledAsync(request.ForkId, cancellationToken).ConfigureAwait(false);
                    var shown = await _runtime.TryGetRecoverableSessionAsync(request.ForkId, cancellationToken).ConfigureAwait(false);
                    if (shown is { SideForkOpened: 0 } && shown.ForkedFrom?.SessionId == request.SessionId)
                    {
                        var archive = await _runtime.SetSessionArchivedAsync(request.ForkId, true, false, cancellationToken).ConfigureAwait(false);
                        return new(archive.Status);
                    }
                    return new("ok");
                case "independent" when request.ForkId is not null:
                    await _runtime.MakeSideForkIndependentAsync(request.SessionId, request.ForkId, cancellationToken).ConfigureAwait(false);
                    return new("ok");
                default: return new("invalid_request");
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or KeyNotFoundException)
        {
            return new("failed");
        }
    }

    /// <summary>Creates the service on what answers: the session, the earlier turns of the thread, the question, what receives the text as it streams.</summary>
    internal SideQuestionService(Func<string, IReadOnlyList<(string Question, string Answer)>, string, Func<string, CancellationToken, ValueTask>, CancellationToken, Task<string>> ask, string epoch)
    {
        ArgumentNullException.ThrowIfNull(ask);
        ArgumentException.ThrowIfNullOrWhiteSpace(epoch);
        _ask = ask;
        _epoch = epoch;
    }

    /// <summary>
    /// Asks a question, with the earlier turns of its side thread if it follows up, and streams its answer: <c>text</c>
    /// events as it is written, then <c>done</c> with the whole answer, or one <c>error</c>. Closing the stream stops the request.
    /// </summary>
    [NeoRpcMethod("ask")]
    public NeoRpcChannel<SideQuestionEvent> Ask(SideQuestionRequest request, CancellationToken cancellationToken)
        => new(AskAsync(request, cancellationToken), DesktopJsonContext.Default.SideQuestionEvent);

    internal async IAsyncEnumerable<SideQuestionEvent> AskAsync(SideQuestionRequest? request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.SessionId) || request.SessionId.Length > 256 || request.ForkId?.Length > 256
            || string.IsNullOrWhiteSpace(request.Question) || request.Question.Length > MaximumQuestionLength || !IsValid(request.Thread))
        {
            yield return SideQuestionEvent.Error("invalid_request", null);
            yield break;
        }

        if (request.ExpectedHostEpoch != _epoch)
        {
            yield return SideQuestionEvent.Error("stale_epoch", null);
            yield break;
        }

        var events = Channel.CreateBounded<SideQuestionEvent>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var thread = request.Thread is null ? [] : request.Thread.Select(static turn => (turn.Question.Trim(), turn.Answer)).ToArray();
        var work = RunAsync(request.SessionId, request.ForkId, thread, request.Question, events.Writer, stop.Token);
        try
        {
            await foreach (var @event in events.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return @event;
        }
        finally
        {
            // The page closed the stream (Esc) or the window went away: the request stops.
            await stop.CancelAsync().ConfigureAwait(false);
            await work.ConfigureAwait(false);
        }
    }

    // At most 20 turns, each with a question that fits the length of a question and an answer that fits the length of an answer.
    private static bool IsValid(IReadOnlyList<SideQuestionTurn?>? thread)
        => thread is null || thread.Count <= MaximumThreadTurns && thread.All(static turn => turn is not null
            && !string.IsNullOrWhiteSpace(turn.Question) && turn.Question.Length <= MaximumQuestionLength
            && turn.Answer is not null && turn.Answer.Length <= MaximumAnswerLength);

    private async Task RunAsync(string sessionId, string? forkId, IReadOnlyList<(string Question, string Answer)> thread, string question,
        ChannelWriter<SideQuestionEvent> events, CancellationToken cancellationToken)
    {
        try
        {
            SideQuestionEvent? terminal;
            try
            {
                ValueTask Text(string text, CancellationToken _) => events.WriteAsync(SideQuestionEvent.Text(text), cancellationToken);
                var answer = _commands is null
                    ? await _ask(sessionId, thread, question.Trim(), Text, cancellationToken).ConfigureAwait(false)
                    : await _commands.AskSideQuestionAsync(sessionId, forkId, thread, question.Trim(),
                        (id, token) => events.WriteAsync(new SideQuestionEvent("fork", id, null), token), Text, cancellationToken).ConfigureAwait(false);
                terminal = SideQuestionEvent.Done(answer);
            }
            catch (KeyNotFoundException exception) { terminal = SideQuestionEvent.Error("missing_session", exception.Message); }
            catch (NotSupportedException exception) { terminal = SideQuestionEvent.Error("unsupported", exception.Message); }
            catch (ObjectDisposedException) { terminal = SideQuestionEvent.Error("closed", null); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { terminal = null; }
            catch (Exception exception) { terminal = SideQuestionEvent.Error("failed", exception.Message); }
            if (terminal is not null) await events.WriteAsync(terminal, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The reader closed while the bounded stream was full.
        }
        finally { events.TryComplete(); }
    }
}

/// <summary>A side question about a session.</summary>
/// <param name="Thread">The earlier turns of its side thread, the oldest first, when it follows up; null or empty for a new thread.</param>
internal sealed record SideQuestionRequest(string ExpectedHostEpoch, string SessionId, string Question,
    IReadOnlyList<SideQuestionTurn>? Thread = null, string? ForkId = null);

internal sealed record SideThreadRequest(string ExpectedHostEpoch, string SessionId, string Action, string? ForkId, IReadOnlyList<SideQuestionTurn>? Thread);
internal sealed record SideThreadResponse(string Status, string? ForkId = null, IReadOnlyList<SideThreadRow>? Threads = null);
internal sealed record SideThreadRow(string ForkId, DateTimeOffset UpdatedAt, IReadOnlyList<SideQuestionTurn> Turns);

/// <summary>An earlier turn of a side thread: its question and the answer it got.</summary>
internal sealed record SideQuestionTurn(string Question, string Answer);

/// <summary>An event of the answer of a side question.</summary>
/// <param name="Kind"><c>text</c> (a part of the answer as it streams), <c>done</c> (the whole answer) or <c>error</c>.</param>
/// <param name="Value">The text of a part, the whole answer, or what failed.</param>
/// <param name="Status">For an error: <c>invalid_request</c>, <c>stale_epoch</c>, <c>missing_session</c>, <c>unsupported</c>, <c>closed</c> or <c>failed</c>.</param>
internal sealed record SideQuestionEvent(string Kind, string? Value, string? Status)
{
    internal static SideQuestionEvent Text(string value) => new("text", value, null);
    internal static SideQuestionEvent Done(string value) => new("done", value, null);
    internal static SideQuestionEvent Error(string status, string? message) => new("error", message, status);
}
