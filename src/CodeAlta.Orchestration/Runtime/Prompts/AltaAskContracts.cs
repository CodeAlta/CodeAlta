using System.Text;
using CodeAlta.Orchestration.Runtime.Prompts;

namespace CodeAlta.LiveTool;

/// <summary>
/// Describes a user-facing ask queued by an agent for the current CodeAlta session.
/// </summary>
public sealed record AltaAskRequest
{
    /// <summary>
    /// Gets what the user reviews while answering: a file or the changes of a checkout. Only <c>alta review request</c>
    /// sets it; an ask of <c>alta ask</c> has questions only.
    /// </summary>
    public AltaReviewTarget? Review { get; init; }

    /// <summary>Gets the questions to present to the user; a request with a <see cref="Review"/> may have none.</summary>
    public IReadOnlyList<AltaAskQuestion> Questions { get; init; } = [];
}

/// <summary>What an agent asks the user to review, as <c>alta review request</c> describes it.</summary>
public sealed record AltaReviewTarget
{
    /// <summary>Gets the target: <c>file</c>, <c>changes</c> or <c>branch</c>.</summary>
    public string? Kind { get; init; }

    /// <summary>Gets the file of a <c>file</c> target, relative to the checkout folder with <c>/</c>; null otherwise.</summary>
    public string? Path { get; init; }

    /// <summary>Gets a short title for the review; null when the agent gave none.</summary>
    public string? Title { get; init; }

    /// <summary>Gets a message for the user, shown above the review; null when there is none.</summary>
    public string? Message { get; init; }

    /// <summary>Gets the project the review is of; set by the host.</summary>
    public string? ProjectId { get; init; }

    /// <summary>Gets the worktree the review is of, fully qualified; null for the project folder. Set by the host.</summary>
    public string? Checkout { get; init; }
}

/// <summary>
/// Describes one question in an <see cref="AltaAskRequest"/>.
/// </summary>
public sealed record AltaAskQuestion
{
    /// <summary>Gets the short tab/display title.</summary>
    public string? Title { get; init; }

    /// <summary>Gets the question text.</summary>
    public string? Question { get; init; }

    /// <summary>Gets optional explanatory text.</summary>
    public string? Description { get; init; }

    /// <summary>Gets optional fixed choices.</summary>
    public IReadOnlyList<AltaAskChoice> Choices { get; init; } = [];

    /// <summary>Gets whether the user may select more than one choice.</summary>
    public bool AllowMultiSelect { get; init; }

    /// <summary>Gets whether the provider allows this question to be left unanswered.</summary>
    public bool IsOptional { get; init; }

    /// <summary>Gets the text field configuration. A choice question accepts text even without it.</summary>
    public AltaAskFreeform? Freeform { get; init; }
}

/// <summary>
/// Describes a selectable answer choice.
/// </summary>
public sealed record AltaAskChoice
{
    /// <summary>Gets the choice title shown to the user and returned in answer Markdown.</summary>
    public string? Title { get; init; }

    /// <summary>Gets optional choice explanatory text.</summary>
    public string? Description { get; init; }
}

/// <summary>
/// Describes a freeform answer field.
/// </summary>
public sealed record AltaAskFreeform
{
    /// <summary>Gets the optional freeform field title.</summary>
    public string? Title { get; init; }

    /// <summary>Gets optional placeholder text.</summary>
    public string? Placeholder { get; init; }
}

/// <summary>
/// Describes one answered ask question.
/// </summary>
public sealed record AltaAskAnswer
{
    /// <summary>Gets the zero-based question index.</summary>
    public int QuestionIndex { get; init; }

    /// <summary>Gets selected zero-based choice indexes, empty for a text-only answer.</summary>
    public IReadOnlyList<int> SelectedChoiceIndexes { get; init; } = [];

    /// <summary>Gets optional freeform answer text.</summary>
    public string? FreeformText { get; init; }
}

/// <summary>
/// Describes a queued ask instance.
/// </summary>
public sealed record AltaQueuedAsk
{
    /// <summary>Gets the immutable response attempt identity issued by the queue owner; null for unqueued presentation-only values.</summary>
    public AltaAskResponseHandle? ResponseHandle { get; init; }

    /// <summary>Gets the response ownership state at the time this snapshot was captured.</summary>
    public AltaAskResponseState ResponseState { get; init; }

    /// <summary>Gets the generated ask id.</summary>
    public required string AskId { get; init; }

    /// <summary>Gets the target source session id.</summary>
    public required string SessionId { get; init; }

    /// <summary>Gets the queued ask request.</summary>
    public required AltaAskRequest Request { get; init; }

    /// <summary>Gets the caller identity that queued the ask.</summary>
    public required AltaCallerIdentity Caller { get; init; }

    /// <summary>Gets when the ask was queued.</summary>
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>
/// Result returned after queueing an ask.
/// </summary>
public sealed record AltaAskQueueResult
{
    /// <summary>Gets the generated ask id.</summary>
    public required string AskId { get; init; }

    /// <summary>Gets the target source session id.</summary>
    public required string SessionId { get; init; }

    /// <summary>Gets immutable observer-failure summaries. Admission is committed even when this list is nonempty.</summary>
    public IReadOnlyList<string> NotificationErrors { get; init; } = [];
}

/// <summary>Reports an exact pending-head removal and any subsequent invalidation failures.</summary>
public sealed record AltaAskRemovalResult
{
    /// <summary>Gets whether the matching head was removed. This does not indicate prompt submission or runtime admission.</summary>
    public required bool Accepted { get; init; }

    /// <summary>Gets immutable observer-failure summaries. An accepted removal remains committed even when this list is nonempty.</summary>
    public IReadOnlyList<string> NotificationErrors { get; init; } = [];
}

/// <summary>
/// Session-scoped ask queue service used by the live tool and frontend.
/// </summary>
public interface IAltaAskService
{
    /// <summary>Invalidates a session's pending snapshot after a committed change; observers must requery.</summary>
    /// <remarks>
    /// Observers run outside queue ownership, may reenter, and are all attempted even if one throws.
    /// Failures (including observer cancellation) are returned in the mutation result, not thrown as mutation failures.
    /// Notifications may interleave and are not an ordered replay stream or proof that an ask is still pending.
    /// </remarks>
    event EventHandler<AltaAskQueueChangedEventArgs>? QueueChanged;

    /// <summary>Copies a validated ask's nested collections and queues the immutable snapshot for the target session.</summary>
    /// <param name="request">The validated ask request.</param>
    /// <param name="sessionId">The target session id.</param>
    /// <param name="caller">The caller identity.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The queued ask id and target session id.</returns>
    /// <remarks>Session ids are trimmed on admission only. Cancellation is checked under ownership before admission, not after commit. Callers must not mutate input collections during this call.</remarks>
    /// <exception cref="ArgumentNullException">The request, session id, or caller is null.</exception>
    /// <exception cref="ArgumentException">The session id is empty or whitespace.</exception>
    /// <exception cref="OperationCanceledException">Cancellation is observed before admission.</exception>
    Task<AltaAskQueueResult> QueueAsync(AltaAskRequest request, string sessionId, AltaCallerIdentity caller, CancellationToken cancellationToken = default);

    /// <summary>Peeks at the next pending ask for a session without removing it.</summary>
    /// <param name="sessionId">The session id.</param>
    /// <returns>The next immutable queued ask snapshot, or <see langword="null"/> when none is pending.</returns>
    /// <exception cref="ArgumentNullException">The session id is null.</exception>
    /// <exception cref="ArgumentException">The session id is empty or whitespace.</exception>
    AltaQueuedAsk? Peek(string sessionId);

    /// <summary>Gets an immutable point-in-time FIFO snapshot for a session, independent of frontend tabs.</summary>
    /// <param name="sessionId">The session id.</param>
    /// <returns>The pending asks, or an empty snapshot. Subsequent mutations do not change this snapshot.</returns>
    /// <exception cref="ArgumentNullException">The session id is null.</exception>
    /// <exception cref="ArgumentException">The session id is empty or whitespace.</exception>
    IReadOnlyList<AltaQueuedAsk> GetPending(string sessionId);

    /// <summary>Removes an unclaimed pending head only when both session and ask ids match exactly (ordinal, without trimming).</summary>
    /// <param name="sessionId">The session id.</param>
    /// <param name="askId">The expected head's ask id.</param>
    /// <returns>An explicit removal outcome. Stale, wrong-session, non-head, submitting and indeterminate requests leave pending state unchanged and do not notify.</returns>
    /// <remarks>Frontend response cancellation must use the generation-bound <see cref="TryCancelResponse"/> instead.</remarks>
    /// <exception cref="ArgumentNullException">Either id is null.</exception>
    /// <exception cref="ArgumentException">Either id is empty or whitespace.</exception>
    AltaAskRemovalResult TryRemoveHead(string sessionId, string askId);

    /// <summary>Atomically claims a pending response generation, then dispatches and settles it outside queue ownership.</summary>
    /// <remarks>Only positive admission removes the claimed head. Definite non-admission rotates the handle; uncertainty blocks replay. No execution lifetime, persistence or reconnect guarantee is provided.</remarks>
    /// <exception cref="ArgumentNullException">The handle or callback is null.</exception>
    Task<AltaAskResponseResult> RespondAsync(AltaAskResponseHandle handle, Func<Task<SessionPromptResponseResult>> dispatch);

    /// <summary>Cancels only the current unclaimed generation. Stale, foreign, submitting and indeterminate handles are rejected.</summary>
    /// <exception cref="ArgumentNullException">The handle is null.</exception>
    AltaAskRemovalResult TryCancelResponse(AltaAskResponseHandle handle);
}

/// <summary>
/// Event arguments describing an ask queue change.
/// </summary>
public sealed class AltaAskQueueChangedEventArgs : EventArgs
{
    /// <summary>Initializes a new instance of the <see cref="AltaAskQueueChangedEventArgs"/> class.</summary>
    /// <param name="sessionId">The session whose ask queue changed.</param>
    /// <exception cref="ArgumentNullException">The session id is null.</exception>
    /// <exception cref="ArgumentException">The session id is empty or whitespace.</exception>
    public AltaAskQueueChangedEventArgs(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        SessionId = sessionId;
    }

    /// <summary>Gets the session whose ask queue changed.</summary>
    public string SessionId { get; }
}

/// <summary>
/// In-memory FIFO implementation of <see cref="IAltaAskService"/>.
/// </summary>
public sealed partial class AltaAskService : IAltaAskService
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Queue<PendingAsk>> _queues = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public event EventHandler<AltaAskQueueChangedEventArgs>? QueueChanged;

    /// <inheritdoc />
    public Task<AltaAskQueueResult> QueueAsync(AltaAskRequest request, string sessionId, AltaCallerIdentity caller, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(caller);
        cancellationToken.ThrowIfCancellationRequested();

        var queued = new AltaQueuedAsk
        {
            AskId = Guid.CreateVersion7().ToString(),
            SessionId = sessionId.Trim(),
            Request = request with
            {
                Questions = Array.AsReadOnly(request.Questions.Select(static question => question with
                {
                    Choices = Array.AsReadOnly(question.Choices.ToArray()),
                }).ToArray()),
            },
            Caller = caller,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        queued = queued with { ResponseHandle = new AltaAskResponseHandle(queued.SessionId, queued.AskId, 0) };

        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_queues.TryGetValue(queued.SessionId, out var queue))
            {
                queue = new Queue<PendingAsk>();
                _queues.Add(queued.SessionId, queue);
            }

            queue.Enqueue(new PendingAsk(queued));
        }

        var errors = NotifyQueueChanged(queued.SessionId);
        return Task.FromResult(new AltaAskQueueResult { AskId = queued.AskId, SessionId = queued.SessionId, NotificationErrors = errors });
    }

    /// <inheritdoc />
    public AltaQueuedAsk? Peek(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_gate)
        {
            return _queues.TryGetValue(sessionId, out var queue) && queue.Count > 0 ? queue.Peek().Snapshot : null;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<AltaQueuedAsk> GetPending(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        lock (_gate)
        {
            return Array.AsReadOnly(_queues.TryGetValue(sessionId, out var queue) ? queue.Select(static entry => entry.Snapshot).ToArray() : []);
        }
    }

    /// <inheritdoc />
    public AltaAskRemovalResult TryRemoveHead(string sessionId, string askId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(askId);
        lock (_gate)
        {
            if (!_queues.TryGetValue(sessionId, out var queue) || queue.Count == 0
                || !string.Equals(queue.Peek().Snapshot.AskId, askId, StringComparison.Ordinal)
                || queue.Peek().Snapshot.ResponseState != AltaAskResponseState.Pending)
            {
                return new AltaAskRemovalResult { Accepted = false };
            }

            RemoveHeadCore(sessionId);
        }

        return new AltaAskRemovalResult { Accepted = true, NotificationErrors = NotifyQueueChanged(sessionId) };
    }

    /// <summary>
    /// Removes a pending ask of a session wherever it is in the queue, as long as no answer is being submitted for it.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="askId">The ask.</param>
    /// <returns>Whether it was removed.</returns>
    /// <exception cref="ArgumentException"><paramref name="sessionId"/> or <paramref name="askId"/> is blank.</exception>
    public AltaAskRemovalResult TryRemove(string sessionId, string askId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(askId);
        lock (_gate)
        {
            if (!_queues.TryGetValue(sessionId, out var queue)
                || queue.FirstOrDefault(entry => string.Equals(entry.Snapshot.AskId, askId, StringComparison.Ordinal)) is not { } found
                || found.Snapshot.ResponseState != AltaAskResponseState.Pending)
            {
                return new AltaAskRemovalResult { Accepted = false };
            }

            var kept = queue.Where(entry => !ReferenceEquals(entry, found)).ToArray();
            queue.Clear();
            foreach (var entry in kept)
            {
                queue.Enqueue(entry);
            }

            if (queue.Count == 0)
            {
                _queues.Remove(sessionId);
            }
        }

        return new AltaAskRemovalResult { Accepted = true, NotificationErrors = NotifyQueueChanged(sessionId) };
    }

    /// <summary>
    /// Removes a pending ask of a session, as long as no answer is being submitted for it, and gives its place in the
    /// queue to another ask of that session, which keeps its own place when it is the earlier one.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="askId">The ask to remove.</param>
    /// <param name="replacementId">The queued ask that replaces it.</param>
    /// <returns>Whether it was replaced; nothing changes when either ask is not in the queue.</returns>
    internal AltaAskRemovalResult TryReplace(string sessionId, string askId, string replacementId)
    {
        lock (_gate)
        {
            if (!_queues.TryGetValue(sessionId, out var queue)) return new AltaAskRemovalResult { Accepted = false };
            var entries = queue.ToList();
            var replaced = entries.FindIndex(entry => string.Equals(entry.Snapshot.AskId, askId, StringComparison.Ordinal));
            var replacement = entries.FindIndex(entry => string.Equals(entry.Snapshot.AskId, replacementId, StringComparison.Ordinal));
            if (replaced < 0 || replacement < 0 || replaced == replacement
                || entries[replaced].Snapshot.ResponseState != AltaAskResponseState.Pending)
            {
                return new AltaAskRemovalResult { Accepted = false };
            }

            entries[Math.Min(replaced, replacement)] = entries[replacement];
            entries.RemoveAt(Math.Max(replaced, replacement));
            queue.Clear();
            foreach (var entry in entries)
            {
                queue.Enqueue(entry);
            }
        }

        return new AltaAskRemovalResult { Accepted = true, NotificationErrors = NotifyQueueChanged(sessionId) };
    }

    private IReadOnlyList<string> NotifyQueueChanged(string sessionId)
    {
        var observers = QueueChanged;
        if (observers is null)
        {
            return [];
        }

        List<string>? errors = null;
        var args = new AltaAskQueueChangedEventArgs(sessionId);
        foreach (EventHandler<AltaAskQueueChangedEventArgs> observer in observers.GetInvocationList())
        {
            try
            {
                observer(this, args);
            }
            catch (Exception ex)
            {
                // Return diagnostics with the committed outcome; no logger, sink, or frontend belongs to queue ownership.
                (errors ??= []).Add(ex.Message);
            }
        }

        return errors is null ? [] : Array.AsReadOnly(errors.ToArray());
    }
}

/// <summary>
/// Validates and normalizes ask requests.
/// </summary>
public static class AltaAskValidator
{
    /// <summary>Gets the maximum number of questions accepted in one ask.</summary>
    public const int MaxQuestions = 12;

    /// <summary>Gets the maximum number of choices accepted for one question.</summary>
    public const int MaxChoicesPerQuestion = 20;

    /// <summary>Gets the maximum length for short title fields.</summary>
    public const int MaxTitleLength = 120;

    /// <summary>Gets the maximum length for question and description text fields.</summary>
    public const int MaxTextLength = 4000;

    /// <summary>Gets the maximum length for placeholder text fields.</summary>
    public const int MaxPlaceholderLength = 500;

    /// <summary>Gets the longest path of a file to review, in UTF-16 units.</summary>
    public const int MaxReviewPathLength = 1000;

    /// <summary>Validates and normalizes an ask request.</summary>
    /// <param name="request">The request to validate.</param>
    /// <returns>The normalized request.</returns>
    /// <exception cref="ArgumentException">Thrown when the request is invalid.</exception>
    public static AltaAskRequest ValidateAndNormalize(AltaAskRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Questions is null || (request.Questions.Count == 0 && request.Review is null))
        {
            throw new ArgumentException("Ask payload requires at least one question.", nameof(request));
        }

        if (request.Questions.Count > MaxQuestions)
        {
            throw new ArgumentException($"Ask payload contains too many questions; maximum is {MaxQuestions}.", nameof(request));
        }

        var questions = new AltaAskQuestion[request.Questions.Count];
        for (var index = 0; index < request.Questions.Count; index++)
        {
            questions[index] = ValidateQuestion(request.Questions[index], index);
        }

        var review = request.Review is null ? null : ValidateReview(request.Review);
        return new AltaAskRequest { Review = review, Questions = questions };
    }

    /// <summary>Validates the target of a review request.</summary>
    /// <param name="review">The target.</param>
    /// <returns>The normalized target.</returns>
    /// <exception cref="ArgumentException">Thrown when the target is invalid.</exception>
    public static AltaReviewTarget ValidateReview(AltaReviewTarget review)
    {
        ArgumentNullException.ThrowIfNull(review);
        var kind = RequireText(review.Kind, "Review target", 16);
        if (kind is not ("file" or "changes" or "branch"))
        {
            throw new ArgumentException("A review target is `file`, `changes` or `branch`.");
        }

        string? path = null;
        if (kind == "file")
        {
            path = RequireText(review.Path, "File path", MaxReviewPathLength).Replace('\\', '/');
            if (path.Any(char.IsControl) || System.IO.Path.IsPathRooted(path) || path.Contains(':')
                || path.Split('/').Any(static part => part.Length == 0 || part is "." or ".."))
            {
                throw new ArgumentException("The file to review must be a path relative to the checkout, without `..`.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(review.Path))
        {
            throw new ArgumentException("Only a `file` review names a path.");
        }

        var checkout = OptionalText(review.Checkout, "Checkout", 4096);
        if (checkout is not null && (!System.IO.Path.IsPathFullyQualified(checkout) || checkout.Any(char.IsControl)))
        {
            throw new ArgumentException("A checkout is the full path of a worktree.");
        }

        var project = OptionalText(review.ProjectId, "Project", 256);
        if (project is not null && project.Any(char.IsControl))
        {
            throw new ArgumentException("Invalid project.");
        }

        return new AltaReviewTarget
        {
            Kind = kind,
            Path = path,
            Title = OptionalText(review.Title, "Review title", MaxTitleLength),
            Message = OptionalText(review.Message, "Review message", MaxTextLength),
            ProjectId = project,
            Checkout = checkout,
        };
    }

    private static AltaAskQuestion ValidateQuestion(AltaAskQuestion question, int index)
    {
        if (question is null)
        {
            throw new ArgumentException($"Question {index + 1} is required.");
        }

        var title = RequireText(question.Title, $"Question {index + 1} title", MaxTitleLength);
        var text = RequireText(question.Question, $"Question {index + 1} text", MaxTextLength);
        var description = OptionalText(question.Description, $"Question {index + 1} description", MaxTextLength);
        var questionChoices = question.Choices ?? [];
        if (questionChoices.Count == 0 && question.Freeform is null)
        {
            throw new ArgumentException($"Question {index + 1} requires choices or freeform.");
        }

        if (questionChoices.Count > MaxChoicesPerQuestion)
        {
            throw new ArgumentException($"Question {index + 1} contains too many choices; maximum is {MaxChoicesPerQuestion}.");
        }

        var choices = new AltaAskChoice[questionChoices.Count];
        for (var choiceIndex = 0; choiceIndex < questionChoices.Count; choiceIndex++)
        {
            var choice = questionChoices[choiceIndex] ?? throw new ArgumentException($"Question {index + 1} choice {choiceIndex + 1} is required.");
            choices[choiceIndex] = new AltaAskChoice
            {
                Title = RequireText(choice.Title, $"Question {index + 1} choice {choiceIndex + 1} title", MaxTitleLength),
                Description = OptionalText(choice.Description, $"Question {index + 1} choice {choiceIndex + 1} description", MaxTextLength),
            };
        }

        var freeform = question.Freeform is null
            ? null
            : new AltaAskFreeform
            {
                Title = OptionalText(question.Freeform.Title, $"Question {index + 1} freeform title", MaxTitleLength),
                Placeholder = OptionalText(question.Freeform.Placeholder, $"Question {index + 1} freeform placeholder", MaxPlaceholderLength),
            };

        return new AltaAskQuestion
        {
            Title = title,
            Question = text,
            Description = description,
            Choices = choices,
            AllowMultiSelect = question.AllowMultiSelect && choices.Length > 0,
            IsOptional = question.IsOptional,
            Freeform = freeform,
        };
    }

    private static string RequireText(string? value, string field, int maxLength)
    {
        var normalized = OptionalText(value, field, maxLength);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            throw new ArgumentException($"{field} is required.");
        }

        return normalized;
    }

    private static string? OptionalText(string? value, string field, int maxLength)
    {
        if (value is null)
        {
            return null;
        }

        var normalized = value.Trim();
        if (normalized.Length > maxLength)
        {
            throw new ArgumentException($"{field} is too long; maximum is {maxLength} characters.");
        }

        return normalized.Length == 0 ? null : normalized;
    }
}

/// <summary>
/// Formats ask answers as compact Markdown prompt text.
/// </summary>
public static class AltaAskAnswerMarkdownFormatter
{
    /// <summary>Formats ask answers as Markdown without exposing the ask id.</summary>
    /// <param name="request">The original ask request.</param>
    /// <param name="answers">The answers supplied by the user.</param>
    /// <returns>Markdown suitable for a normal user prompt.</returns>
    public static string Format(AltaAskRequest request, IReadOnlyList<AltaAskAnswer> answers)
        => Format(request, answers, review: null);

    /// <summary>Formats the review of a request and the answers to its questions as one Markdown prompt.</summary>
    /// <param name="request">The original request.</param>
    /// <param name="answers">The answers supplied by the user.</param>
    /// <param name="review">The review round the host composed for the request's target; null for a request without one.</param>
    /// <returns>Markdown suitable for a normal user prompt.</returns>
    public static string Format(AltaAskRequest request, IReadOnlyList<AltaAskAnswer> answers, string? review)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(answers);
        var answersByQuestion = answers
            .Where(static answer => answer.QuestionIndex >= 0)
            .GroupBy(static answer => answer.QuestionIndex)
            .ToDictionary(static group => group.Key, static group => group.Last());
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(review))
        {
            builder.AppendLine(review.Trim());
            if (request.Questions.Count == 0)
            {
                return builder.ToString().TrimEnd() + Environment.NewLine;
            }

            builder.AppendLine();
        }
        else
        {
            builder.AppendLine("# Ask response");
            builder.AppendLine();
        }

        builder.AppendLine("## Answers");
        builder.AppendLine();
        for (var index = 0; index < request.Questions.Count; index++)
        {
            var question = request.Questions[index];
            builder.Append(index + 1).Append(". ").AppendLine(EscapeInline(question.Question ?? question.Title ?? $"Question {index + 1}"));
            builder.AppendLine();
            if (answersByQuestion.TryGetValue(index, out var answer))
            {
                AppendAnswer(builder, question, answer);
            }
            else
            {
                builder.AppendLine("No answer provided.");
            }

            if (index + 1 < request.Questions.Count)
            {
                builder.AppendLine();
            }
        }

        return builder.ToString().TrimEnd() + Environment.NewLine;
    }

    private static void AppendAnswer(StringBuilder builder, AltaAskQuestion question, AltaAskAnswer answer)
    {
        var wrote = false;
        foreach (var choiceIndex in answer.SelectedChoiceIndexes.Distinct().Order())
        {
            if ((uint)choiceIndex < (uint)question.Choices.Count)
            {
                builder.AppendLine(EscapeInline(question.Choices[choiceIndex].Title ?? $"Choice {choiceIndex + 1}"));
                wrote = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(answer.FreeformText))
        {
            if (wrote)
            {
                builder.AppendLine();
            }

            AppendFreeform(builder, answer.FreeformText!);
            wrote = true;
        }

        if (!wrote)
        {
            builder.AppendLine("No answer provided.");
        }
    }

    private static void AppendFreeform(StringBuilder builder, string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (RequiresFence(normalized))
        {
            builder.AppendLine("````text");
            builder.AppendLine(normalized.Replace("````", "``` `", StringComparison.Ordinal));
            builder.AppendLine("````");
            return;
        }

        builder.AppendLine(EscapeInline(normalized));
    }

    private static bool RequiresFence(string text)
        => text.Contains('\n') || text.StartsWith('#') || text.StartsWith('>') || text.StartsWith('-') || text.StartsWith('*') || text.StartsWith("```", StringComparison.Ordinal);

    private static string EscapeInline(string text)
        => text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal)
            .Replace("*", "\\*", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal)
            .Replace("]", "\\]", StringComparison.Ordinal);
}

