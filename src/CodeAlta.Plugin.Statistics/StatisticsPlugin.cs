using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using CodeAlta.Agent;
using CodeAlta.Plugin.Statistics.Facts;
using CodeAlta.Plugins.Abstractions;
using XenoAtom.CommandLine;
using Command = XenoAtom.CommandLine.Command;

namespace CodeAlta.Plugin.Statistics;

/// <summary>
/// Built-in plugin that projects per-turn and session statistics as transient timeline cards and, in CodeAlta Desktop, keeps
/// the statistics of every session up to date in the application database: the history of the sessions the user chose to read,
/// and the flow of the sessions that write now. <c>alta statistics</c> reads them.
/// </summary>
[Plugin("statistics", DisplayName = "Statistics", Description = "Projects transient per-turn and session statistics from normalized agent events, and keeps the statistics of every session.")]
public sealed partial class StatisticsPlugin : PluginBase
{
    private const string ProjectionName = "statistics";
    private const string RenderTarget = "codealta.statistics.turn.v1";
    private readonly ConcurrentDictionary<string, PluginDerivedSessionEvent> _turnProjectionCache = new(StringComparer.Ordinal);
    private readonly Func<PluginDerivedSessionEvent, StatisticsPresentation, PluginDerivedSessionEvent>? _decorateProjection;

    /// <summary>Initializes a Statistics backend without terminal presentation.</summary>
    public StatisticsPlugin()
    {
    }

    // Decoration is deferred to each existing cache candidate, not contribution enumeration.
    internal StatisticsPlugin(Func<PluginDerivedSessionEvent, StatisticsPresentation, PluginDerivedSessionEvent> decorateProjection)
    {
        ArgumentNullException.ThrowIfNull(decorateProjection);
        _decorateProjection = decorateProjection;
    }

    /// <inheritdoc />
    public override IEnumerable<PluginSessionEventProjectionContribution> GetSessionEventProjections()
    {
        yield return new PluginSessionEventProjectionContribution
        {
            Name = ProjectionName,
            ProjectAsync = ProjectAsync,
        };
    }

    /// <inheritdoc />
    public override IEnumerable<PluginAltaCommandContribution> GetAltaCommands()
    {
        yield return new PluginAltaCommandContribution
        {
            Path = "statistics",
            Description = "The statistics of the sessions: summary, series, top, session, status, history, and the estimate of the size of a text.",
            Policy = new PluginAltaCommandPolicy
            {
                RequiresInProcessRuntime = false,
                IsMutating = true,
                SupportsCatalogOnlyContext = true,
            },
            CreateCommandNode = context => StatisticsCommands.Create(this, context),
        };
    }

    internal static Command CreateEstimateCommand(PluginAltaCommandContext context)
    {
        string? text = null;
        var command = new Command("estimate", "Estimate UTF-8 bytes and approximate tokens for text.")
        {
            new CommandUsage(),
            new HelpOption(),
        };
        command.Add("<text>", "Text to estimate.", value => text = value);
        command.Add((_, _) =>
        {
            var value = text ?? string.Empty;
            var bytes = ByteCount(value);
            WriteAltaRecord(context.Stdout, new
            {
                type = "alta.statistics.estimate",
                version = 1,
                correlationId = context.CorrelationId,
                pluginRuntimeKey = context.Plugin.RuntimeKey,
                bytes,
                formattedBytes = FormatBytes(bytes),
                estimatedTokens = EstimateTokens(value),
                characterCount = value.Length,
            });
            return new ValueTask<int>(0);
        });
        return command;
    }

    private ValueTask<IReadOnlyList<PluginDerivedSessionEvent>> ProjectAsync(
        PluginSessionEventProjectionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Events.Count == 0)
        {
            return ValueTask.FromResult<IReadOnlyList<PluginDerivedSessionEvent>>([]);
        }

        var turns = PendingTurnBuilder.BuildTurns(context.Events).ToArray();
        if (turns.Length == 0)
        {
            return ValueTask.FromResult<IReadOnlyList<PluginDerivedSessionEvent>>([]);
        }

        var projected = new List<PluginDerivedSessionEvent>(turns.Length);
        foreach (var turn in turns.Where(static item => item.IsComplete))
        {
            projected.Add(GetOrCreateProjection(context.SessionId, turn));
        }

        return ValueTask.FromResult<IReadOnlyList<PluginDerivedSessionEvent>>(projected);
    }

    private PluginDerivedSessionEvent GetOrCreateProjection(string sessionId, PendingTurn turn)
    {
        var cacheKey = FormattableString.Invariant($"{sessionId}:{turn.Key}:{turn.Fingerprint}");
        return _turnProjectionCache.GetOrAdd(cacheKey, _ => CreateProjection(sessionId, turn));
    }

    private PluginDerivedSessionEvent CreateProjection(string sessionId, PendingTurn turn)
    {
        var statistics = TurnStatisticsBuilder.BuildTurn(turn.Key, turn.SessionId, turn.RunId, turn.Events);
        var projection = new PluginDerivedSessionEvent
        {
            EventId = $"statistics:{EscapeEventId(sessionId)}:{EscapeEventId(turn.Key)}",
            Timestamp = turn.Timestamp,
            Markdown = StatisticsMarkdownRenderer.RenderTurnSummary(statistics),
            DetailSections =
            [
                DetailSection(StatisticsMarkdownRenderer.RenderTurnDetails(statistics)),
            ],
            RenderTarget = RenderTarget,
            Payload = new
            {
                statistics.Key,
                statistics.SessionId,
                statistics.RunId,
                statistics.Duration,
                statistics.GeneratedOutputTokensPerSecond,
                statistics.FirstTokenLatency,
                GenerationDuration = statistics.Generation is { } generation ? TimeSpan.FromTicks(generation.Sample.DurationTicks) : (TimeSpan?)null,
                EstimatedSpeed = statistics.GeneratedOutputTokensPerSecond is not null && statistics.Generation?.ReportedTokens is null,
                ToolCalls = statistics.Tools.Count,
                statistics.ReportedOperationCount,
                statistics.ReportedCosts,
                statistics.ReportedInputTokens,
                statistics.ReportedFreshInputTokens,
                statistics.ReportedOutputTokens,
                statistics.ReportedReasoningTokens,
                statistics.EstimatedInputTokens,
                statistics.EstimatedOutputTokens,
                ToolInputCharacters = statistics.ToolInput.Characters,
                GeneratedOutputCharacters = statistics.GeneratedOutput.Characters,
                statistics.CompactionCount,
                statistics.CompactionDuration,
                Status = "ready",
            },
        };
        if (_decorateProjection is null)
        {
            return projection;
        }

        return _decorateProjection(projection, new StatisticsPresentation(
            StatisticsMarkdownRenderer.TurnStatisticsTitle,
            () => StatisticsMarkdownRenderer.RenderTurnSummarySuffix(statistics),
            () => StatisticsMarkdownRenderer.RenderMetricTable(statistics),
            () => StatisticsMarkdownRenderer.RenderUsageTable(statistics),
            () => StatisticsMarkdownRenderer.RenderToolBucketTable(statistics)));
    }

    // CodeAlta Desktop shows the HTML form, which ends with the way to the statistics of the session; CodeAlta TUI and Copy keep the Markdown.
    private static PluginDerivedSessionEventDetailSection DetailSection(string markdown)
        => new()
        {
            Header = "Detailed statistics",
            Markdown = markdown,
            Html = LinkedDetailsHtml(markdown),
        };

    /// <summary>
    /// Estimates token count using CodeAlta's current approximation rule.
    /// </summary>
    /// <param name="characterCount">The character count.</param>
    /// <returns>The estimated token count.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="characterCount"/> is negative.</exception>
    public static long EstimateTokensFromCharacters(long characterCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(characterCount);
        return (characterCount + 3) / 4;
    }

    /// <summary>
    /// Estimates token count using CodeAlta's shared token-estimation heuristic.
    /// </summary>
    /// <param name="text">The text to estimate.</param>
    /// <returns>The estimated token count.</returns>
    public static long EstimateTokens(string? text)
        => TokenEstimator.Estimate(text);

    /// <summary>
    /// Formats a byte count with compact binary units.
    /// </summary>
    /// <param name="bytes">The byte count.</param>
    /// <returns>The formatted byte count.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="bytes"/> is negative.</exception>
    public static string FormatBytes(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (bytes < 1024)
        {
            return FormattableString.Invariant($"{bytes} B");
        }

        var value = bytes / 1024d;
        if (value < 1024d)
        {
            return FormattableString.Invariant($"{value:0.#} KB");
        }

        value /= 1024d;
        return FormattableString.Invariant($"{value:0.#} MB");
    }

    /// <summary>
    /// Formats a duration for compact timeline display.
    /// </summary>
    /// <param name="duration">The duration.</param>
    /// <returns>The formatted duration.</returns>
    public static string FormatDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        return duration.TotalSeconds < 1
            ? FormattableString.Invariant($"{duration.TotalMilliseconds:0} ms")
            : duration.TotalMinutes < 1
                ? FormattableString.Invariant($"{duration.TotalSeconds:0.0}s")
                : duration.TotalHours < 1
                    ? FormattableString.Invariant($"{(int)duration.TotalMinutes}m {duration.Seconds}s")
                    : FormattableString.Invariant($"{(int)duration.TotalHours}h {duration.Minutes}m {duration.Seconds}s");
    }

    private static string EscapeEventId(string value)
        => string.IsNullOrWhiteSpace(value)
            ? "unknown"
            : string.Create(value.Length, value, static (span, source) =>
            {
                for (var index = 0; index < source.Length; index++)
                {
                    var ch = source[index];
                    span[index] = char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_';
                }
            });

    private static void WriteAltaRecord(TextWriter writer, object record)
    {
        writer.Write(JsonSerializer.Serialize(record, JsonSerializerOptions.Web));
        writer.WriteLine();
    }

    private static long ByteCount(string? text)
        => string.IsNullOrEmpty(text) ? 0 : Encoding.UTF8.GetByteCount(text);

    private static bool IsTerminalPhase(AgentActivityPhase phase)
        => phase is AgentActivityPhase.Completed or AgentActivityPhase.Failed or AgentActivityPhase.Canceled;

    private static bool IsToolActivity(AgentActivityKind kind)
        => kind is not AgentActivityKind.Turn and not AgentActivityKind.Compaction;

    private static bool IsToolOutputKind(AgentContentKind kind)
        => kind is AgentContentKind.CommandOutput or AgentContentKind.FileChangeOutput or AgentContentKind.ToolOutput;

    private static string ToolBucketName(AgentActivityKind kind, string? name)
        => Facts.StatisticsToolBuckets.Bucket(kind, name);

    private sealed class TurnStatisticsBuilder
    {
        private readonly Dictionary<string, TurnBuilder> _turns = new(StringComparer.Ordinal);
        private TurnBuilder? _fallbackTurn;
        private TurnBuilder? _lastTurn;
        private int _fallbackOrdinal;

        public static IReadOnlyList<TurnStatistics> BuildTurns(IReadOnlyList<AgentEvent> events)
        {
            ArgumentNullException.ThrowIfNull(events);
            var builder = new TurnStatisticsBuilder();
            foreach (var @event in events.OrderBy(static item => item.Timestamp))
            {
                builder.Add(@event);
            }

            return builder._turns.Values
                .Select(static item => item.Build())
                .OrderBy(static item => item.StartedAt ?? item.FirstEventAt ?? DateTimeOffset.MinValue)
                .ToArray();
        }

        public static TurnStatistics BuildTurn(string key, string sessionId, string? runId, IReadOnlyList<AgentEvent> events)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
            ArgumentNullException.ThrowIfNull(events);

            var turn = new TurnBuilder(key, sessionId, runId);
            foreach (var @event in events.OrderBy(static item => item.Timestamp))
            {
                turn.Add(@event);
            }

            return turn.Build();
        }

        private void Add(AgentEvent @event)
        {
            var turn = GetTurn(@event);
            turn.Add(@event);
        }

        private TurnBuilder GetTurn(AgentEvent @event)
        {
            if (@event.RunId is { } runId)
            {
                var key = "run-" + runId.Value;
                _lastTurn = GetOrCreate(key, @event.SessionId, runId.Value);
                return _lastTurn;
            }

            if (ShouldAttachRunlessEventToLatestTurn(@event) && _lastTurn is not null)
            {
                return _lastTurn;
            }

            if (_fallbackTurn is null || StartsFallbackTurn(@event, _fallbackTurn))
            {
                var key = FormattableString.Invariant($"session-{@event.SessionId}-turn-{++_fallbackOrdinal}");
                _fallbackTurn = GetOrCreate(key, @event.SessionId, null);
            }

            _lastTurn = _fallbackTurn;
            return _lastTurn;
        }

        private TurnBuilder GetOrCreate(string key, string sessionId, string? runId)
        {
            if (_turns.TryGetValue(key, out var turn))
            {
                return turn;
            }

            turn = new TurnBuilder(key, sessionId, runId);
            _turns.Add(key, turn);
            return turn;
        }

        private static bool StartsFallbackTurn(AgentEvent @event, TurnBuilder current)
            => @event is AgentActivityEvent { Kind: AgentActivityKind.Turn, Phase: AgentActivityPhase.Started } && current.HasEvents;
    }

    private sealed class PendingTurnBuilder
    {
        private readonly Dictionary<string, PendingTurnAccumulator> _turns = new(StringComparer.Ordinal);
        private PendingTurnAccumulator? _fallbackTurn;
        private PendingTurnAccumulator? _lastTurn;
        private int _fallbackOrdinal;

        public static IReadOnlyList<PendingTurn> BuildTurns(IReadOnlyList<AgentEvent> events)
        {
            ArgumentNullException.ThrowIfNull(events);
            var builder = new PendingTurnBuilder();
            foreach (var @event in events.OrderBy(static item => item.Timestamp))
            {
                builder.Add(@event);
            }

            return builder._turns.Values
                .Select(static item => item.Build())
                .OrderBy(static item => item.Timestamp)
                .ToArray();
        }

        private void Add(AgentEvent @event)
        {
            var turn = GetTurn(@event);
            turn.Add(@event);
        }

        private PendingTurnAccumulator GetTurn(AgentEvent @event)
        {
            if (@event.RunId is { } runId)
            {
                var key = "run-" + runId.Value;
                _lastTurn = GetOrCreate(key, @event.SessionId, runId.Value);
                return _lastTurn;
            }

            if (ShouldAttachRunlessEventToLatestTurn(@event) && _lastTurn is not null)
            {
                return _lastTurn;
            }

            if (_fallbackTurn is null || StartsFallbackTurn(@event, _fallbackTurn))
            {
                var key = FormattableString.Invariant($"session-{@event.SessionId}-turn-{++_fallbackOrdinal}");
                _fallbackTurn = GetOrCreate(key, @event.SessionId, null);
            }

            _lastTurn = _fallbackTurn;
            return _lastTurn;
        }

        private PendingTurnAccumulator GetOrCreate(string key, string sessionId, string? runId)
        {
            if (_turns.TryGetValue(key, out var turn))
            {
                return turn;
            }

            turn = new PendingTurnAccumulator(key, sessionId, runId);
            _turns.Add(key, turn);
            return turn;
        }

        private static bool StartsFallbackTurn(AgentEvent @event, PendingTurnAccumulator current)
            => @event is AgentActivityEvent { Kind: AgentActivityKind.Turn, Phase: AgentActivityPhase.Started } && current.HasEvents;
    }

    private static bool ShouldAttachRunlessEventToLatestTurn(AgentEvent @event)
        => @event.RunId is null && @event is AgentSessionUpdateEvent or AgentErrorEvent;

    private sealed class PendingTurnAccumulator(string key, string sessionId, string? runId)
    {
        private readonly List<AgentEvent> _events = [];
        private HashCode _fingerprint = new();
        private DateTimeOffset? _startedAt;
        private DateTimeOffset? _endedAt;
        private DateTimeOffset? _firstEventAt;
        private DateTimeOffset? _lastEventAt;

        public bool HasEvents => _events.Count > 0;

        public void Add(AgentEvent @event)
        {
            _events.Add(@event);
            _firstEventAt = Min(_firstEventAt, @event.Timestamp);
            _lastEventAt = Max(_lastEventAt, @event.Timestamp);
            AddFingerprint(@event);

            switch (@event)
            {
                case AgentActivityEvent { Kind: AgentActivityKind.Turn, Phase: AgentActivityPhase.Started } activity:
                    _startedAt = Min(_startedAt, activity.Timestamp);
                    break;
                case AgentActivityEvent { Kind: AgentActivityKind.Turn } activity when IsTerminalPhase(activity.Phase):
                    _endedAt = Max(_endedAt, activity.Timestamp);
                    break;
                case AgentSessionUpdateEvent { Kind: AgentSessionUpdateKind.Idle or AgentSessionUpdateKind.Shutdown } update:
                    _endedAt = Max(_endedAt, update.Timestamp);
                    break;
                case AgentErrorEvent error:
                    _endedAt = Max(_endedAt, error.Timestamp);
                    break;
            }
        }

        public PendingTurn Build()
            => new(
                key,
                sessionId,
                runId,
                _endedAt is not null,
                _endedAt ?? _lastEventAt ?? _startedAt ?? _firstEventAt ?? DateTimeOffset.UtcNow,
                _fingerprint.ToHashCode().ToString("x8", CultureInfo.InvariantCulture),
                _events.ToArray());

        private void AddFingerprint(AgentEvent @event)
        {
            _fingerprint.Add(@event.GetType().FullName, StringComparer.Ordinal);
            _fingerprint.Add(@event.Timestamp.UtcTicks);
            _fingerprint.Add(@event.RunId?.Value, StringComparer.Ordinal);
            switch (@event)
            {
                case AgentContentDeltaEvent delta:
                    _fingerprint.Add(delta.Kind);
                    _fingerprint.Add(delta.ContentId, StringComparer.Ordinal);
                    _fingerprint.Add(delta.ParentActivityId, StringComparer.Ordinal);
                    _fingerprint.Add(delta.Delta, StringComparer.Ordinal);
                    break;
                case AgentContentCompletedEvent completed:
                    _fingerprint.Add(completed.Kind);
                    _fingerprint.Add(completed.ContentId, StringComparer.Ordinal);
                    _fingerprint.Add(completed.ParentActivityId, StringComparer.Ordinal);
                    _fingerprint.Add(completed.Content, StringComparer.Ordinal);
                    break;
                case AgentActivityEvent activity:
                    _fingerprint.Add(activity.Kind);
                    _fingerprint.Add(activity.Phase);
                    _fingerprint.Add(activity.ActivityId, StringComparer.Ordinal);
                    _fingerprint.Add(activity.ParentActivityId, StringComparer.Ordinal);
                    _fingerprint.Add(activity.Name, StringComparer.Ordinal);
                    _fingerprint.Add(activity.Message, StringComparer.Ordinal);
                    _fingerprint.Add(activity.Details?.GetRawText(), StringComparer.Ordinal);
                    break;
                case AgentSessionUpdateEvent update:
                    _fingerprint.Add(update.Kind);
                    _fingerprint.Add(update.Message, StringComparer.Ordinal);
                    _fingerprint.Add(update.Generation);
                    _fingerprint.Add(update.Usage?.LastOperation);
                    _fingerprint.Add(update.Details?.GetRawText(), StringComparer.Ordinal);
                    break;
            }
        }

        private static DateTimeOffset? Min(DateTimeOffset? left, DateTimeOffset right)
            => left is null || right < left.Value ? right : left;

        private static DateTimeOffset? Max(DateTimeOffset? left, DateTimeOffset right)
            => left is null || right > left.Value ? right : left;
    }

    private sealed record PendingTurn(
        string Key,
        string SessionId,
        string? RunId,
        bool IsComplete,
        DateTimeOffset Timestamp,
        string Fingerprint,
        IReadOnlyList<AgentEvent> Events);

    private sealed class TurnBuilder(string key, string sessionId, string? runId)
    {
        private readonly Dictionary<string, ContentBuilder> _content = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ToolCallBuilder> _tools = new(StringComparer.Ordinal);
        private readonly List<DateTimeOffset> _modelOutputTimestamps = [];
        private readonly List<DateTimeOffset> _assistantDeltaTimestamps = [];
        private readonly List<DateTimeOffset> _reasoningDeltaTimestamps = [];
        private AgentGenerationClock _stream = new(null);
        private TurnGeneration? _generation;
        private readonly CompactionStatisticsBuilder _compactions = new();
        private readonly StringBuilder _planSnapshotText = new();
        private readonly ProviderUsageAccumulator _providerUsage = new();
        private AgentSystemPromptStatistics? _systemPromptStatistics;

        public bool HasEvents { get; private set; }

        public void Add(AgentEvent @event)
        {
            HasEvents = true;
            FirstEventAt = Min(FirstEventAt, @event.Timestamp);
            LastEventAt = Max(LastEventAt, @event.Timestamp);
            ProviderId = @event.ProviderId.Value;

            switch (@event)
            {
                case AgentContentDeltaEvent delta:
                    AddDelta(delta);
                    break;
                case AgentContentCompletedEvent completed:
                    AddCompleted(completed);
                    break;
                case AgentActivityEvent activity:
                    _stream.Interrupt();
                    AddActivity(activity);
                    break;
                case AgentSystemPromptEvent systemPrompt:
                    _systemPromptStatistics = systemPrompt.Statistics;
                    MessageCounts.SystemPrompt++;
                    break;
                case AgentSessionUpdateEvent update:
                    if (update.Kind == AgentSessionUpdateKind.UsageUpdated)
                    {
                        _providerUsage.Add(update.Usage?.LastOperation);
                        if (!string.Equals(update.Usage?.LastOperation?.Initiator, "compaction", StringComparison.OrdinalIgnoreCase))
                        {
                            // The durable sample replaces the transient deltas when both are in the projection.
                            _generation = TurnGeneration.Append(_generation, update.Generation ?? _stream.Sample, update.Usage?.LastOperation?.OutputTokens);
                            _stream = new(null);
                        }
                    }

                    _stream.Interrupt();
                    _compactions.Add(update);

                    if (update.Kind is AgentSessionUpdateKind.Idle or AgentSessionUpdateKind.Shutdown)
                    {
                        IsComplete = true;
                        EndedAt = update.Timestamp;
                    }

                    MessageCounts.SessionUpdate++;
                    break;
                case AgentPlanSnapshotEvent plan:
                    MessageCounts.Plan++;
                    AppendPlanSnapshot(plan.Snapshot);
                    _modelOutputTimestamps.Add(plan.Timestamp);
                    break;
                case AgentErrorEvent:
                    MessageCounts.Error++;
                    IsComplete = true;
                    EndedAt = @event.Timestamp;
                    break;
            }
        }

        public string Key { get; } = key;

        public string SessionId { get; } = sessionId;

        public string? RunId { get; } = runId;

        public string? ProviderId { get; private set; }

        public DateTimeOffset? FirstEventAt { get; private set; }

        public DateTimeOffset? LastEventAt { get; private set; }

        public DateTimeOffset? StartedAt { get; private set; }

        public DateTimeOffset? EndedAt { get; private set; }

        public DateTimeOffset? FirstAssistantAt { get; private set; }

        public DateTimeOffset? FirstReasoningAt { get; private set; }

        public bool IsComplete { get; private set; }

        public MessageCounts MessageCounts { get; } = new();

        public TurnStatistics Build()
        {
            var contents = _content.Values.Select(static item => item.Build()).ToArray();
            var tools = _tools.Values
                .Select(item => item.Build(ContentStats.For(contents.Where(content => IsOwnedToolOutput(content, item.ActivityId)))))
                .OrderBy(static item => item.StartedAt ?? item.EndedAt ?? DateTimeOffset.MinValue)
                .ToArray();
            var assistant = ContentStats.For(contents, AgentContentKind.Assistant);
            var reasoning = ContentStats.For(contents, AgentContentKind.Reasoning);
            var reasoningSummary = ContentStats.For(contents, AgentContentKind.ReasoningSummary);
            var plan = ContentStats.Sum(ContentStats.For(contents, AgentContentKind.Plan, AgentContentKind.Notice), ContentStats.ForText(_planSnapshotText.ToString()));
            var prompt = ContentStats.For(contents, AgentContentKind.User);
            var toolInput = ContentStats.Sum(tools.Select(static item => item.Input));
            var generatedReasoningSummary = reasoning.Characters > 0 || reasoning.Bytes > 0 || reasoning.EstimatedTokens > 0
                ? ContentStats.Empty
                : reasoningSummary;
            var unownedToolOutput = ContentStats.For(contents.Where(content =>
                IsToolOutputKind(content.Kind) &&
                !_tools.ContainsKey(content.ContentId) &&
                (string.IsNullOrWhiteSpace(content.ParentActivityId) || !_tools.ContainsKey(content.ParentActivityId))));
            var toolOutput = ContentStats.Sum(tools.Select(static item => item.Output), unownedToolOutput);
            var generatedOutput = ContentStats.Sum(assistant, reasoning, generatedReasoningSummary, plan, toolInput);
            var outputChars = generatedOutput.Characters;
            var estimatedInputTokens = prompt.EstimatedTokens + (_systemPromptStatistics?.SystemApproxTokens ?? 0) + (_systemPromptStatistics?.DeveloperApproxTokens ?? 0);
            var estimatedOutputTokens = generatedOutput.EstimatedTokens;
            var compactions = _compactions.Build();
            var toolIntervals = tools
                .Where(static item => item.StartedAt is not null && item.EndedAt is not null && item.EndedAt >= item.StartedAt)
                .Select(static item => new TimeInterval(item.StartedAt!.Value, item.EndedAt!.Value))
                .ToArray();
            var outputIntervals = BuildOutputIntervals(_modelOutputTimestamps);
            var duration = ResolveDuration();
            var toolSpan = MergeIntervals(toolIntervals);
            var modelOutputSpan = MergeIntervals(outputIntervals);
            var thinkingTime = duration - toolSpan - modelOutputSpan;
            if (thinkingTime < TimeSpan.Zero)
            {
                thinkingTime = TimeSpan.Zero;
            }

            var providerUsage = _providerUsage.Build();
            return new TurnStatistics(
                Key,
                SessionId,
                RunId,
                ProviderId,
                FirstEventAt,
                LastEventAt,
                StartedAt,
                EndedAt,
                IsComplete,
                duration,
                FirstAssistantAt - StartedAt,
                FirstReasoningAt - StartedAt,
                thinkingTime,
                LongestGap(BuildInterestingTimestamps()),
                toolSpan,
                tools.Sum(static item => item.Duration?.Ticks ?? 0) is var ticks ? TimeSpan.FromTicks(ticks) : TimeSpan.Zero,
                ResolveStreamDuration(_assistantDeltaTimestamps, StartedAt ?? FirstEventAt),
                ResolveStreamDuration(_reasoningDeltaTimestamps, StartedAt ?? FirstEventAt),
                TurnGeneration.Append(_generation, _stream.Sample, null),
                prompt,
                assistant,
                reasoning,
                reasoningSummary,
                plan,
                toolInput,
                toolOutput,
                generatedOutput,
                compactions.Count,
                compactions.Duration,
                MessageCounts.Clone(),
                tools,
                BuildBuckets(tools),
                providerUsage.OperationCount,
                providerUsage.Costs,
                providerUsage.InputTokens,
                providerUsage.FreshInputTokens,
                providerUsage.OutputTokens,
                providerUsage.CachedInputTokens,
                providerUsage.CacheReadTokens,
                providerUsage.CacheWriteTokens,
                providerUsage.ReasoningTokens,
                providerUsage.DurationMs,
                _systemPromptStatistics?.SystemApproxTokens,
                _systemPromptStatistics?.DeveloperApproxTokens,
                estimatedInputTokens,
                estimatedOutputTokens);
        }

        private void AddDelta(AgentContentDeltaEvent delta)
        {
            _stream.Observe(delta.Kind, delta.ContentId, delta.Delta.Length, delta.Timestamp);
            var content = GetContent(delta.Kind, delta.ContentId, delta.ParentActivityId);
            content.AddDelta(delta.Delta);
            AddContentMessageCount(delta.Kind);
            if (IsModelGeneratedContent(delta.Kind))
            {
                _modelOutputTimestamps.Add(delta.Timestamp);
                AddGeneratedOutputTimestamp(delta.Kind, delta.Timestamp);
            }
        }

        private void AddCompleted(AgentContentCompletedEvent completed)
        {
            var content = GetContent(completed.Kind, completed.ContentId, completed.ParentActivityId);
            var hadDeltas = content.HasDeltas;
            content.SetCompleted(completed.Content);
            AddContentMessageCount(completed.Kind);
            if (IsModelGeneratedContent(completed.Kind))
            {
                _modelOutputTimestamps.Add(completed.Timestamp);
                if (!hadDeltas)
                {
                    AddGeneratedOutputTimestamp(completed.Kind, completed.Timestamp);
                }
            }
        }

        private void AddGeneratedOutputTimestamp(AgentContentKind kind, DateTimeOffset timestamp)
        {
            if (kind == AgentContentKind.Assistant)
            {
                FirstAssistantAt = Min(FirstAssistantAt, timestamp);
                _assistantDeltaTimestamps.Add(timestamp);
            }
            else if (kind == AgentContentKind.Reasoning)
            {
                FirstReasoningAt = Min(FirstReasoningAt, timestamp);
                _reasoningDeltaTimestamps.Add(timestamp);
            }
        }

        private static bool IsModelGeneratedContent(AgentContentKind kind)
            => kind is AgentContentKind.Assistant or AgentContentKind.Reasoning or AgentContentKind.ReasoningSummary or AgentContentKind.Plan or AgentContentKind.Notice;

        private static bool IsOwnedToolOutput(ContentStatistics content, string activityId)
            => IsToolOutputKind(content.Kind) &&
               (string.Equals(content.ParentActivityId, activityId, StringComparison.Ordinal) ||
                string.Equals(content.ContentId, activityId, StringComparison.Ordinal));

        private void AddActivity(AgentActivityEvent activity)
        {
            if (activity.Kind == AgentActivityKind.Turn)
            {
                if (activity.Phase == AgentActivityPhase.Started)
                {
                    StartedAt = Min(StartedAt, activity.Timestamp);
                }
                else if (IsTerminalPhase(activity.Phase))
                {
                    EndedAt = Max(EndedAt, activity.Timestamp);
                    IsComplete = true;
                }

                return;
            }

            if (activity.Kind == AgentActivityKind.Compaction)
            {
                _compactions.Add(activity);
                return;
            }

            if (IsToolActivity(activity.Kind))
            {
                if (GetTool(activity).Add(activity))
                {
                    _modelOutputTimestamps.Add(activity.Timestamp);
                }
            }
        }

        private void AppendPlanSnapshot(AgentPlanSnapshot snapshot)
        {
            if (!string.IsNullOrWhiteSpace(snapshot.Explanation))
            {
                AppendPlanText(snapshot.Explanation);
            }

            if (snapshot.Steps is not null)
            {
                foreach (var step in snapshot.Steps)
                {
                    AppendPlanText(step.Text);
                }
            }
        }

        private void AppendPlanText(string text)
        {
            if (_planSnapshotText.Length > 0)
            {
                _planSnapshotText.AppendLine();
            }

            _planSnapshotText.Append(text);
        }

        private ContentBuilder GetContent(AgentContentKind kind, string contentId, string? parentActivityId)
        {
            var key = FormattableString.Invariant($"{kind}:{contentId}");
            if (!_content.TryGetValue(key, out var content))
            {
                content = new ContentBuilder(kind, contentId, parentActivityId);
                _content.Add(key, content);
            }

            return content;
        }

        private ToolCallBuilder GetTool(AgentActivityEvent activity)
        {
            if (!_tools.TryGetValue(activity.ActivityId, out var tool))
            {
                tool = new ToolCallBuilder(activity.ActivityId, activity.Kind, activity.Name);
                _tools.Add(activity.ActivityId, tool);
            }

            return tool;
        }

        private void AddContentMessageCount(AgentContentKind kind)
        {
            switch (kind)
            {
                case AgentContentKind.User:
                    MessageCounts.User++;
                    break;
                case AgentContentKind.Assistant:
                    MessageCounts.Assistant++;
                    break;
                case AgentContentKind.Reasoning:
                    MessageCounts.Reasoning++;
                    break;
                case AgentContentKind.ReasoningSummary:
                    MessageCounts.ReasoningSummary++;
                    break;
                case AgentContentKind.Plan:
                    MessageCounts.Plan++;
                    break;
                case AgentContentKind.Notice:
                    MessageCounts.Notice++;
                    break;
                default:
                    if (IsToolOutputKind(kind))
                    {
                        MessageCounts.ToolOutput++;
                    }

                    break;
            }
        }

        private TimeSpan ResolveDuration()
        {
            var start = StartedAt ?? FirstEventAt;
            var end = EndedAt ?? LastEventAt;
            return start is not null && end is not null && end >= start ? end.Value - start.Value : TimeSpan.Zero;
        }

        private IReadOnlyList<DateTimeOffset> BuildInterestingTimestamps()
        {
            var values = new List<DateTimeOffset>();
            if (StartedAt is { } started)
            {
                values.Add(started);
            }

            values.AddRange(_modelOutputTimestamps);
            values.AddRange(_tools.Values.SelectMany(static tool => tool.Timestamps));
            if (EndedAt is { } ended)
            {
                values.Add(ended);
            }

            return values.Order().ToArray();
        }

        private static IReadOnlyList<TimeInterval> BuildOutputIntervals(IReadOnlyList<DateTimeOffset> timestamps)
        {
            if (timestamps.Count == 0)
            {
                return [];
            }

            return timestamps
                .Order()
                .Select(static timestamp => new TimeInterval(timestamp, timestamp.AddMilliseconds(250)))
                .ToArray();
        }

        private static TimeSpan MergeIntervals(IReadOnlyList<TimeInterval> intervals)
        {
            if (intervals.Count == 0)
            {
                return TimeSpan.Zero;
            }

            var ordered = intervals.OrderBy(static item => item.Start).ToArray();
            var total = TimeSpan.Zero;
            var start = ordered[0].Start;
            var end = ordered[0].End;
            foreach (var interval in ordered.Skip(1))
            {
                if (interval.Start <= end)
                {
                    if (interval.End > end)
                    {
                        end = interval.End;
                    }
                }
                else
                {
                    total += end - start;
                    start = interval.Start;
                    end = interval.End;
                }
            }

            return total + (end - start);
        }

        private static TimeSpan LongestGap(IReadOnlyList<DateTimeOffset> timestamps)
        {
            var longest = TimeSpan.Zero;
            for (var index = 1; index < timestamps.Count; index++)
            {
                var gap = timestamps[index] - timestamps[index - 1];
                if (gap > longest)
                {
                    longest = gap;
                }
            }

            return longest;
        }

        private static TimeSpan? ResolveStreamDuration(IReadOnlyList<DateTimeOffset> timestamps, DateTimeOffset? fallbackStart)
        {
            if (timestamps.Count == 0)
            {
                return null;
            }

            var ordered = timestamps.Order().ToArray();
            var start = timestamps.Count > 1 ? ordered[0] : fallbackStart;
            if (start is null)
            {
                return null;
            }

            var duration = ordered[^1] - start.Value;
            return duration > TimeSpan.Zero ? duration : null;
        }

        private static IReadOnlyList<ToolBucketStatistics> BuildBuckets(IReadOnlyList<ToolCallStatistics> tools)
            => tools
                .GroupBy(static tool => tool.Bucket, StringComparer.OrdinalIgnoreCase)
                .Select(static group => new ToolBucketStatistics(
                    group.Key,
                    group.Count(),
                    group.Count(static item => item.Failed),
                    group.Count(static item => item.Canceled),
                    TimeSpan.FromTicks(group.Sum(static item => item.Duration?.Ticks ?? 0)),
                    group.Sum(static item => item.Input.Characters),
                    group.Sum(static item => item.Output.Characters)))
                .OrderByDescending(static item => item.CallCount)
                .ThenBy(static item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

        private static DateTimeOffset? Min(DateTimeOffset? left, DateTimeOffset right)
            => left is null || right < left.Value ? right : left;

        private static DateTimeOffset? Max(DateTimeOffset? left, DateTimeOffset right)
            => left is null || right > left.Value ? right : left;
    }

    private sealed class ContentBuilder(AgentContentKind kind, string contentId, string? parentActivityId)
    {
        private readonly StringBuilder _deltas = new();
        private string? _completed;

        public void AddDelta(string delta)
            => _deltas.Append(delta);

        public bool HasDeltas => _deltas.Length > 0;

        public void SetCompleted(string completed)
            => _completed = completed;

        public ContentStatistics Build()
        {
            var text = _completed ?? _deltas.ToString();
            return new ContentStatistics(kind, contentId, parentActivityId, text.Length, ByteCount(text), EstimateTokens(text));
        }
    }

    private sealed class ToolCallBuilder(string activityId, AgentActivityKind kind, string? name)
    {
        private const string ToolPartSeparator = "\n\n";
        private DateTimeOffset? _startedAt;
        private DateTimeOffset? _endedAt;
        private AgentActivityPhase _lastPhase;
        private readonly List<string> _inputParts = [];
        private readonly List<string> _outputParts = [];
        private readonly HashSet<string> _seenInputParts = new(StringComparer.Ordinal);
        private readonly HashSet<string> _seenOutputParts = new(StringComparer.Ordinal);

        public string ActivityId { get; } = activityId;

        public IReadOnlyList<DateTimeOffset> Timestamps => _timestamps;

        private readonly List<DateTimeOffset> _timestamps = [];

        public bool Add(AgentActivityEvent activity)
        {
            _timestamps.Add(activity.Timestamp);
            _lastPhase = activity.Phase;
            if (activity.Phase is AgentActivityPhase.Requested or AgentActivityPhase.Started)
            {
                _startedAt = _startedAt is null || activity.Timestamp < _startedAt.Value ? activity.Timestamp : _startedAt;
            }

            if (IsTerminalPhase(activity.Phase))
            {
                _endedAt = _endedAt is null || activity.Timestamp > _endedAt.Value ? activity.Timestamp : _endedAt;
                _startedAt ??= activity.Timestamp;
            }

            var input = ResolveToolInput(activity);
            if (!string.IsNullOrWhiteSpace(input) && _seenInputParts.Add(input))
            {
                _inputParts.Add(input);
            }

            var output = ResolveToolOutput(activity);
            if (!string.IsNullOrWhiteSpace(output) && _seenOutputParts.Add(output))
            {
                _outputParts.Add(output);
            }

            return !string.IsNullOrWhiteSpace(input);
        }

        public ToolCallStatistics Build(ContentStats contentOutput)
        {
            var input = ContentStats.ForText(string.Join(ToolPartSeparator, _inputParts));
            var activityOutput = ContentStats.ForText(string.Join(ToolPartSeparator, _outputParts));
            var output = contentOutput.Characters > 0 || contentOutput.Bytes > 0 ? contentOutput : activityOutput;
            return new ToolCallStatistics(
                ActivityId,
                kind,
                string.IsNullOrWhiteSpace(name) ? kind.ToString() : name.Trim(),
                ToolBucketName(kind, name),
                _startedAt,
                _endedAt,
                _startedAt is not null && _endedAt is not null && _endedAt >= _startedAt ? _endedAt - _startedAt : null,
                Failed: _lastPhase == AgentActivityPhase.Failed,
                Canceled: _lastPhase == AgentActivityPhase.Canceled,
                Input: input,
                Output: output);
        }

        private static string? ResolveToolInput(AgentActivityEvent activity)
        {
            var parts = new List<string>();
            if (activity.Details is { ValueKind: JsonValueKind.Object } details)
            {
                AppendString(parts, details, "command");
                AppendString(parts, details, "toolName");
                AppendString(parts, details, "mcpToolName");
                AppendString(parts, details, "tool");
                AppendString(parts, details, "name");
                AppendRaw(parts, details, "arguments");
                AppendRaw(parts, details, "input");
                AppendString(parts, details, "cwd", static value => $"cwd: {value}");
                AppendString(parts, details, "query");
                AppendString(parts, details, "prompt");
                AppendString(parts, details, "path");
                AppendString(parts, details, "server", static value => $"server: {value}");
                AppendString(parts, details, "mcpServerName", static value => $"server: {value}");
                AppendString(parts, details, "agentDescription");
            }

            if (parts.Count == 0)
            {
                if (activity.Kind is AgentActivityKind.WebSearch or AgentActivityKind.ImageGeneration && !string.IsNullOrWhiteSpace(activity.Message))
                {
                    parts.Add(activity.Message);
                }
                else if (activity.Kind == AgentActivityKind.CommandExecution && !string.IsNullOrWhiteSpace(activity.Name))
                {
                    parts.Add(activity.Name);
                }
            }

            return parts.Count == 0
                ? null
                : string.Join(ToolPartSeparator, parts.Where(static item => !string.IsNullOrWhiteSpace(item)).Distinct(StringComparer.Ordinal));
        }

        private static string? ResolveToolOutput(AgentActivityEvent activity)
        {
            if (activity.Details is { ValueKind: JsonValueKind.Object } details)
            {
                if (TryGetString(details, "aggregatedOutput", out var aggregatedOutput))
                {
                    return aggregatedOutput;
                }

                if (TryResolveNestedString(details, out var nestedOutput, "result", "content") ||
                    TryResolveNestedString(details, out nestedOutput, "error", "message") ||
                    TryResolveNestedString(details, out nestedOutput, "output", "body") ||
                    TryResolveNestedString(details, out nestedOutput, "result", "detailedContent"))
                {
                    return nestedOutput;
                }
            }

            return activity.Kind == AgentActivityKind.CommandExecution || IsTerminalPhase(activity.Phase)
                ? activity.Message
                : null;
        }

        private static void AppendRaw(List<string> parts, JsonElement details, string propertyName)
        {
            if (details.TryGetProperty(propertyName, out var value))
            {
                var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    parts.Add(text);
                }
            }
        }

        private static void AppendString(List<string> parts, JsonElement details, string propertyName, Func<string, string>? formatter = null)
        {
            if (TryGetString(details, propertyName, out var value))
            {
                parts.Add(formatter?.Invoke(value) ?? value);
            }
        }

        private static bool TryGetString(JsonElement details, string propertyName, out string value)
        {
            value = string.Empty;
            if (!details.TryGetProperty(propertyName, out var property))
            {
                return false;
            }

            value = property.ValueKind == JsonValueKind.String ? property.GetString() ?? string.Empty : property.GetRawText();
            return !string.IsNullOrWhiteSpace(value);
        }

        private static bool TryResolveNestedString(JsonElement root, out string? value, params string[] path)
        {
            value = null;
            var current = root;
            foreach (var segment in path)
            {
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
                {
                    return false;
                }
            }

            value = current.ValueKind == JsonValueKind.String ? current.GetString() : current.GetRawText();
            return !string.IsNullOrWhiteSpace(value);
        }
    }

    private sealed class CompactionStatisticsBuilder
    {
        private readonly Dictionary<string, DateTimeOffset> _activityStarts = new(StringComparer.Ordinal);
        private int _activityCount;
        private TimeSpan _activityDuration;
        private DateTimeOffset? _sessionStartedAt;
        private int _sessionCount;
        private TimeSpan _sessionDuration;

        public void Add(AgentActivityEvent activity)
        {
            if (activity.Kind != AgentActivityKind.Compaction)
            {
                return;
            }

            if (activity.Phase is AgentActivityPhase.Requested or AgentActivityPhase.Started)
            {
                _activityStarts[activity.ActivityId] = activity.Timestamp;
                return;
            }

            if (!IsTerminalPhase(activity.Phase))
            {
                return;
            }

            _activityCount++;
            if (_activityStarts.Remove(activity.ActivityId, out var startedAt) && activity.Timestamp >= startedAt)
            {
                _activityDuration += activity.Timestamp - startedAt;
            }
        }

        public void Add(AgentSessionUpdateEvent update)
        {
            if (update.Kind == AgentSessionUpdateKind.CompactionStarted)
            {
                _sessionStartedAt = update.Timestamp;
            }
            else if (update.Kind == AgentSessionUpdateKind.CompactionCompleted)
            {
                _sessionCount++;
                if (_sessionStartedAt is { } startedAt && update.Timestamp >= startedAt)
                {
                    _sessionDuration += update.Timestamp - startedAt;
                }

                _sessionStartedAt = null;
            }
        }

        public CompactionStatistics Build()
            => _sessionCount > 0
                ? new CompactionStatistics(_sessionCount, _sessionDuration)
                : new CompactionStatistics(_activityCount, _activityDuration);
    }

    private sealed record CompactionStatistics(int Count, TimeSpan Duration);

    private sealed record TimeInterval(DateTimeOffset Start, DateTimeOffset End);

    private sealed record ContentStatistics(AgentContentKind Kind, string ContentId, string? ParentActivityId, long Characters, long Bytes, long EstimatedTokens);

    private sealed record ContentStats(long Characters, long Bytes, long EstimatedTokens)
    {
        public static ContentStats Empty { get; } = new(0, 0, 0);

        public static ContentStats For(IReadOnlyList<ContentStatistics> contents, params AgentContentKind[] kinds)
            => For((IEnumerable<ContentStatistics>)contents, kinds);

        public static ContentStats For(IEnumerable<ContentStatistics> contents, params AgentContentKind[] kinds)
        {
            var kindSet = kinds.ToHashSet();
            var matching = contents.Where(item => kindSet.Contains(item.Kind)).ToArray();
            return new ContentStats(
                matching.Sum(static item => item.Characters),
                matching.Sum(static item => item.Bytes),
                matching.Sum(static item => item.EstimatedTokens));
        }

        public static ContentStats For(IEnumerable<ContentStatistics> contents)
        {
            var values = contents.ToArray();
            return new ContentStats(
                values.Sum(static item => item.Characters),
                values.Sum(static item => item.Bytes),
                values.Sum(static item => item.EstimatedTokens));
        }

        public static ContentStats ForText(string? text)
        {
            var characters = text?.Length ?? 0;
            return new ContentStats(characters, ByteCount(text), EstimateTokens(text));
        }

        public static ContentStats Sum(params ContentStats[] stats)
            => Sum((IEnumerable<ContentStats>)stats);

        public static ContentStats Sum(IEnumerable<ContentStats> stats, params ContentStats[] additional)
            => Sum(stats.Concat(additional));

        public static ContentStats Sum(IEnumerable<ContentStats> stats)
        {
            var values = stats.ToArray();
            return new ContentStats(
                values.Sum(static item => item.Characters),
                values.Sum(static item => item.Bytes),
                values.Sum(static item => item.EstimatedTokens));
        }
    }

    private sealed class MessageCounts
    {
        public int User { get; set; }

        public int Assistant { get; set; }

        public int Reasoning { get; set; }

        public int ReasoningSummary { get; set; }

        public int Plan { get; set; }

        public int Notice { get; set; }

        public int ToolOutput { get; set; }

        public int Error { get; set; }

        public int SystemPrompt { get; set; }

        public int SessionUpdate { get; set; }

        public MessageCounts Clone()
            => (MessageCounts)MemberwiseClone();
    }

    private sealed record ToolCallStatistics(
        string ActivityId,
        AgentActivityKind Kind,
        string Name,
        string Bucket,
        DateTimeOffset? StartedAt,
        DateTimeOffset? EndedAt,
        TimeSpan? Duration,
        bool Failed,
        bool Canceled,
        ContentStats Input,
        ContentStats Output);

    private sealed record ToolBucketStatistics(
        string Name,
        int CallCount,
        int FailedCount,
        int CanceledCount,
        TimeSpan TotalDuration,
        long InputCharacters,
        long OutputCharacters);

    private sealed record ProviderUsageSnapshot(
        int OperationCount,
        IReadOnlyList<ProviderCost> Costs,
        long? InputTokens,
        long? FreshInputTokens,
        long? OutputTokens,
        long? CachedInputTokens,
        long? CacheReadTokens,
        long? CacheWriteTokens,
        long? ReasoningTokens,
        double? DurationMs);

    private sealed record ProviderCost(string Unit, double Amount);

    private sealed class ProviderUsageAccumulator
    {
        private int _operationCount;
        private long? _inputTokens;
        private long? _freshInputTokens;
        private long? _outputTokens;
        private long? _cachedInputTokens;
        private long? _cacheReadTokens;
        private long? _cacheWriteTokens;
        private long? _reasoningTokens;
        private double? _durationMs;
        private readonly Dictionary<string, double> _costs = new(StringComparer.Ordinal);
        private double? _lastCost;
        private double? _lastCostDuration;

        public void Add(AgentOperationUsageSnapshot? usage)
        {
            if (usage is null || !HasUsageData(usage))
            {
                return;
            }

            _operationCount++;
            // The input of an operation holds what the cache read and wrote.
            var input = AgentInputTokenUsage.From(usage);
            Add(ref _inputTokens, input?.Total);
            Add(ref _freshInputTokens, usage.InputTokens is null ? null : input?.Uncached);
            Add(ref _outputTokens, usage.OutputTokens);
            Add(ref _cachedInputTokens, usage.CachedInputTokens);
            Add(ref _cacheReadTokens, usage.CacheReadTokens);
            Add(ref _cacheWriteTokens, usage.CacheWriteTokens);
            Add(ref _reasoningTokens, usage.ReasoningTokens);
            // A provider that reports the cost and the duration of a whole turn repeats them: the same pair twice in a
            // turn is one. A cost without a duration is the cost of its request (e.g. Copilot AI credits), so equal
            // requests add up.
            var repeatedTurnCost = usage.Cost is not null && usage.DurationMs is not null &&
                                   _lastCost == usage.Cost && _lastCostDuration == usage.DurationMs;
            if (!repeatedTurnCost)
            {
                Add(ref _durationMs, usage.DurationMs);
                if (usage.Cost is { } cost && double.IsFinite(cost) && cost >= 0)
                {
                    var unit = Facts.CostUnits.Of(usage.CostUnit);
                    _costs[unit] = _costs.GetValueOrDefault(unit) + cost;
                }
            }

            if (usage.Cost is not null)
            {
                _lastCost = usage.Cost;
                _lastCostDuration = usage.DurationMs;
            }
        }

        public ProviderUsageSnapshot Build()
            => new(
                _operationCount,
                [.. _costs.OrderBy(static item => item.Key, StringComparer.Ordinal).Select(static item => new ProviderCost(item.Key, item.Value))],
                _inputTokens,
                _freshInputTokens,
                _outputTokens,
                _cachedInputTokens,
                _cacheReadTokens,
                _cacheWriteTokens,
                _reasoningTokens,
                _durationMs);

        private static bool HasUsageData(AgentOperationUsageSnapshot usage)
            => usage.InputTokens is not null ||
               usage.OutputTokens is not null ||
               usage.CachedInputTokens is not null ||
               usage.CacheReadTokens is not null ||
               usage.CacheWriteTokens is not null ||
               usage.ReasoningTokens is not null ||
               HasCost(usage) ||
               usage.DurationMs is not null;

        private static bool HasCost(AgentOperationUsageSnapshot usage)
            => usage.Cost is { } cost && double.IsFinite(cost) && cost >= 0;

        private static void Add(ref long? target, long? value)
        {
            if (value is null)
            {
                return;
            }

            target = (target ?? 0) + value.Value;
        }

        private static void Add(ref double? target, double? value)
        {
            if (value is null)
            {
                return;
            }

            target = (target ?? 0) + value.Value;
        }
    }

    private sealed record TurnStatistics(
        string Key,
        string SessionId,
        string? RunId,
        string? ProviderId,
        DateTimeOffset? FirstEventAt,
        DateTimeOffset? LastEventAt,
        DateTimeOffset? StartedAt,
        DateTimeOffset? EndedAt,
        bool IsComplete,
        TimeSpan Duration,
        TimeSpan? FirstAssistantLatency,
        TimeSpan? FirstReasoningLatency,
        TimeSpan ThinkingTime,
        TimeSpan LongestGap,
        TimeSpan ToolSpan,
        TimeSpan TotalToolTime,
        TimeSpan? AssistantOutputDuration,
        TimeSpan? ReasoningOutputDuration,
        TurnGeneration? Generation,
        ContentStats Prompt,
        ContentStats Assistant,
        ContentStats Reasoning,
        ContentStats ReasoningSummary,
        ContentStats Plan,
        ContentStats ToolInput,
        ContentStats ToolOutput,
        ContentStats GeneratedOutput,
        int CompactionCount,
        TimeSpan CompactionDuration,
        MessageCounts MessageCounts,
        IReadOnlyList<ToolCallStatistics> Tools,
        IReadOnlyList<ToolBucketStatistics> Buckets,
        int ReportedOperationCount,
        IReadOnlyList<ProviderCost> ReportedCosts,
        long? ReportedInputTokens,
        long? ReportedFreshInputTokens,
        long? ReportedOutputTokens,
        long? ReportedCachedInputTokens,
        long? ReportedCacheReadTokens,
        long? ReportedCacheWriteTokens,
        long? ReportedReasoningTokens,
        double? ReportedDurationMs,
        int? SystemPromptTokens,
        int? DeveloperPromptTokens,
        long EstimatedInputTokens,
        long EstimatedOutputTokens)
    {
        public long DisplayInputTokens => ReportedInputTokens ?? EstimatedInputTokens;

        public long DisplayOutputTokens => ReportedOutputTokens ?? EstimatedOutputTokens;

        public long? ReportedNonReasoningOutputTokens =>
            ReportedOutputTokens is { } outputTokens && ReportedReasoningTokens is { } reasoningTokens
                ? Math.Max(0, outputTokens - reasoningTokens)
                : null;

        public long ObservedReasoningOutputTokens =>
            Reasoning.EstimatedTokens > 0 ? Reasoning.EstimatedTokens : ReasoningSummary.EstimatedTokens;

        public long ObservedNonReasoningOutputTokens =>
            ContentStats.Sum(Assistant, Plan, ToolInput).EstimatedTokens;

        public long ObservedGeneratedOutputTokens =>
            ObservedNonReasoningOutputTokens + ObservedReasoningOutputTokens;

        public long? ProviderObservedOutputDeltaTokens =>
            ReportedOutputTokens is { } outputTokens
                ? outputTokens - ObservedGeneratedOutputTokens
                : null;

        public long? ProviderObservedReasoningDeltaTokens =>
            ReportedReasoningTokens is { } reasoningTokens
                ? reasoningTokens - ObservedReasoningOutputTokens
                : null;

        public bool HasReportedUsage => ReportedInputTokens is not null || ReportedOutputTokens is not null || ReportedReasoningTokens is not null || ReportedCosts.Count > 0;

        public double? AssistantTokensPerSecond => Rate(Assistant.EstimatedTokens, AssistantOutputDuration);

        public double? ReasoningTokensPerSecond => Rate(Reasoning.EstimatedTokens, ReasoningOutputDuration);

        public TimeSpan? FirstTokenLatency => Generation?.Sample.FirstTokenLatencyTicks is { } ticks ? TimeSpan.FromTicks(ticks) : null;

        public double? GeneratedOutputTokensPerSecond => Generation is { } generation ? generation.Sample.Rate(generation.ReportedTokens) : null;

        private static double? Rate(long tokens, TimeSpan? duration)
            => tokens <= 0 || duration is null || duration.Value.TotalSeconds <= 0 ? null : tokens / duration.Value.TotalSeconds;
    }

    private sealed record SessionStatistics(
        int TurnCount,
        TimeSpan TotalDuration,
        TimeSpan TotalThinkingTime,
        TimeSpan TotalToolTime,
        long TotalInputTokens,
        long TotalOutputTokens,
        long TotalAssistantCharacters,
        long TotalReasoningCharacters,
        long TotalToolOutputCharacters)
    {
        public static SessionStatistics FromTurns(IReadOnlyList<TurnStatistics> turns)
            => new(
                turns.Count(static item => item.IsComplete),
                TimeSpan.FromTicks(turns.Sum(static item => item.Duration.Ticks)),
                TimeSpan.FromTicks(turns.Sum(static item => item.ThinkingTime.Ticks)),
                TimeSpan.FromTicks(turns.Sum(static item => item.TotalToolTime.Ticks)),
                turns.Sum(static item => item.DisplayInputTokens),
                turns.Sum(static item => item.DisplayOutputTokens),
                turns.Sum(static item => item.Assistant.Characters),
                turns.Sum(static item => item.Reasoning.Characters),
                turns.Sum(static item => item.ToolOutput.Characters));
    }

    private static class StatisticsMarkdownRenderer
    {
        internal const string TurnStatisticsTitle = "Turn statistics";

        public static string RenderTurnSummary(TurnStatistics turn)
        {
            var builder = new StringBuilder();
            builder.Append("**")
                .Append(TurnStatisticsTitle)
                .Append("**")
                .Append(RenderTurnSummarySuffix(turn));
            return builder.ToString();
        }

        internal static string RenderTurnSummarySuffix(TurnStatistics turn)
        {
            var inputTokenSource = turn.ReportedInputTokens is not null ? "provider aggregate" : "estimated heuristic";
            var builder = new StringBuilder();
            builder.Append(" · ")
                .Append(FormatDuration(turn.Duration))
                .Append(" · tokens ")
                .Append(FormatNumber(turn.DisplayInputTokens))
                .Append(" in (")
                .Append(inputTokenSource)
                .Append(") / ");
            if (turn.ReportedOutputTokens is { } reportedOutputTokens)
            {
                builder.Append(FormatNumber(reportedOutputTokens))
                    .Append(" out (provider aggregate; ≈")
                    .Append(FormatNumber(turn.EstimatedOutputTokens))
                    .Append(" observed generated)");
            }
            else
            {
                builder.Append("≈")
                    .Append(FormatNumber(turn.EstimatedOutputTokens))
                    .Append(" out (estimated generated)");
            }

            if (turn.GeneratedOutputTokensPerSecond is not null)
                builder.Append(" · ").Append(FormatGenerationRate(turn));
            if (turn.FirstTokenLatency is { } ttft)
                builder.Append(" · TTFT ").Append(FormatDuration(ttft));

            builder.Append(" · tools ")
                .Append(turn.Tools.Count)
                .Append(" calls / ")
                .Append(FormatDuration(turn.TotalToolTime));

            if (turn.CompactionCount > 0)
            {
                builder.Append(" · compactions ")
                    .Append(turn.CompactionCount.ToString(CultureInfo.InvariantCulture))
                    .Append(" / ")
                    .Append(FormatDuration(turn.CompactionDuration));
            }

            foreach (var cost in turn.ReportedCosts)
            {
                builder.Append(" · cost ")
                    .Append(FormatCost(cost.Amount))
                    .Append(' ')
                    .Append(EscapeMarkdown(cost.Unit));
            }

            return builder.ToString();
        }

        public static string RenderTurnDetails(TurnStatistics turn)
        {
            var builder = new StringBuilder();
            builder.Append(RenderMetricTable(turn));

            var usageTable = RenderUsageTable(turn);
            if (!string.IsNullOrWhiteSpace(usageTable))
            {
                builder.AppendLine().AppendLine().Append(usageTable);
            }

            var toolBucketTable = RenderToolBucketTable(turn);
            if (!string.IsNullOrWhiteSpace(toolBucketTable))
            {
                builder.AppendLine().AppendLine().Append(toolBucketTable);
            }

            return builder.ToString();
        }

        public static string RenderMetricTable(TurnStatistics turn)
        {
            var builder = new StringBuilder();
            builder.AppendLine("| Metric | Value |")
                .AppendLine("| --- | ---: |")
                .Append("| Prompt | ").Append(FormatSize(turn.Prompt)).AppendLine(" |")
                .Append("| Assistant | ").Append(FormatSize(turn.Assistant)).AppendLine(" |")
                .Append("| Reasoning | ").Append(FormatSize(turn.Reasoning)).AppendLine(" |")
                .Append("| Reasoning summary | ").Append(FormatSize(turn.ReasoningSummary)).AppendLine(" |")
                .Append("| Plan/notice | ").Append(FormatSize(turn.Plan)).AppendLine(" |")
                .Append("| Tool input (observed model generated) | ").Append(FormatSize(turn.ToolInput)).AppendLine(" |")
                .Append("| Observed generated output | ").Append(FormatSize(turn.GeneratedOutput)).AppendLine(" |")
                .Append("| Tool output | ").Append(FormatSize(turn.ToolOutput)).AppendLine(" |")
                .Append("| Compactions | ").Append(turn.CompactionCount.ToString(CultureInfo.InvariantCulture)).Append(" / ").Append(FormatDuration(turn.CompactionDuration)).AppendLine(" |")
                .Append("| First assistant content | ").Append(FormatOptionalDuration(turn.FirstAssistantLatency)).AppendLine(" |")
                .Append("| First reasoning content | ").Append(FormatOptionalDuration(turn.FirstReasoningLatency)).AppendLine(" |")
                .Append("| Thinking time | ").Append(FormatDuration(turn.ThinkingTime)).AppendLine(" |")
                .Append("| Longest gap | ").Append(FormatDuration(turn.LongestGap)).AppendLine(" |")
                .Append("| Assistant speed | ").Append(FormatRate(turn.AssistantTokensPerSecond)).AppendLine(" |")
                .Append("| Reasoning speed | ").Append(FormatRate(turn.ReasoningTokensPerSecond)).AppendLine(" |")
                .Append("| TTFT | ").Append(FormatOptionalDuration(turn.FirstTokenLatency)).AppendLine(" |")
                .Append("| Generated output speed | ").Append(FormatGenerationRate(turn));
            if (turn.GeneratedOutputTokensPerSecond is not null)
                builder.Append(turn.Generation?.ReportedTokens is not null ? " (provider output)" : " (estimated output)");
            builder.AppendLine(" |");

            return builder.ToString();
        }

        public static string RenderUsageTable(TurnStatistics turn)
        {
            if (!turn.HasReportedUsage && turn.SystemPromptTokens is null && turn.DeveloperPromptTokens is null)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            builder.AppendLine("| Usage | Value |").AppendLine("| --- | ---: |");
            AppendTokenLine(builder, "Provider operations", turn.ReportedOperationCount > 0 ? turn.ReportedOperationCount : null);
            foreach (var cost in turn.ReportedCosts)
            {
                AppendCostLine(builder, cost);
            }
            AppendTokenLine(builder, "Input total (provider aggregate)", turn.ReportedInputTokens);
            AppendTokenLine(builder, "Fresh input (provider aggregate)", turn.ReportedFreshInputTokens);
            AppendTokenLine(builder, "Cached input (provider aggregate)", turn.ReportedCachedInputTokens);
            AppendTokenLine(builder, "Cache read (provider aggregate)", turn.ReportedCacheReadTokens);
            AppendTokenLine(builder, "Cache write (provider aggregate)", turn.ReportedCacheWriteTokens);
            AppendTokenLine(builder, "Output total (provider aggregate)", turn.ReportedOutputTokens);
            AppendTokenLine(builder, "Non-reasoning output (provider aggregate)", turn.ReportedNonReasoningOutputTokens);
            AppendTokenLine(builder, "Reasoning output (provider aggregate)", turn.ReportedReasoningTokens);
            AppendTokenLine(builder, "Observed generated estimate", turn.ObservedGeneratedOutputTokens > 0 ? turn.ObservedGeneratedOutputTokens : null);
            AppendTokenLine(builder, "Observed non-reasoning estimate", turn.ObservedNonReasoningOutputTokens > 0 ? turn.ObservedNonReasoningOutputTokens : null);
            AppendTokenLine(builder, "Observed reasoning estimate", turn.ObservedReasoningOutputTokens > 0 ? turn.ObservedReasoningOutputTokens : null);
            AppendSignedTokenLine(builder, "Provider minus observed output", turn.ProviderObservedOutputDeltaTokens);
            AppendSignedTokenLine(builder, "Provider minus observed reasoning", turn.ProviderObservedReasoningDeltaTokens);
            AppendTokenLine(builder, "System prompt", turn.SystemPromptTokens);
            AppendTokenLine(builder, "Developer prompt", turn.DeveloperPromptTokens);
            return builder.ToString();
        }

        public static string RenderToolBucketTable(TurnStatistics turn)
        {
            if (turn.Buckets.Count == 0)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            builder.AppendLine("| Tool bucket | Calls | Fail | Cancel | Duration | Input | Output |")
                .AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: |");
            foreach (var bucket in turn.Buckets)
            {
                builder.Append("| ").Append(EscapeMarkdown(bucket.Name))
                    .Append(" | ").Append(bucket.CallCount.ToString(CultureInfo.InvariantCulture))
                    .Append(" | ").Append(bucket.FailedCount.ToString(CultureInfo.InvariantCulture))
                    .Append(" | ").Append(bucket.CanceledCount.ToString(CultureInfo.InvariantCulture))
                    .Append(" | ").Append(FormatDuration(bucket.TotalDuration))
                    .Append(" | ").Append(FormatNumber(bucket.InputCharacters)).Append(" chars")
                    .Append(" | ").Append(FormatNumber(bucket.OutputCharacters)).Append(" chars |")
                    .AppendLine();
            }

            return builder.ToString();
        }

        private static void AppendTokenLine(StringBuilder builder, string label, long? value)
        {
            if (value is not null)
            {
                builder.Append("| ").Append(label).Append(" | ").Append(FormatNumber(value.Value)).AppendLine(" |");
            }
        }

        private static void AppendCostLine(StringBuilder builder, ProviderCost cost)
            => builder.Append("| Cost (provider aggregate, ")
                .Append(EscapeMarkdown(cost.Unit))
                .Append(") | ")
                .Append(FormatCost(cost.Amount))
                .AppendLine(" |");

        private static void AppendSignedTokenLine(StringBuilder builder, string label, long? value)
        {
            if (value is null || value.Value == 0)
            {
                return;
            }

            builder.Append("| ").Append(label).Append(" | ");
            if (value.Value > 0)
            {
                builder.Append('+');
            }

            builder.Append(FormatNumber(value.Value)).AppendLine(" |");
        }

        private static string FormatSize(ContentStats stats)
            => FormattableString.Invariant($"{FormatNumber(stats.Characters)} chars / {FormatBytes(stats.Bytes)} / ≈{FormatNumber(stats.EstimatedTokens)} tokens");

        private static string FormatOptionalDuration(TimeSpan? duration)
            => duration is null ? "n/a" : FormatDuration(duration.Value);

        private static string FormatGenerationRate(TurnStatistics turn) => turn.GeneratedOutputTokensPerSecond is { } rate
            ? FormattableString.Invariant($"{(turn.Generation?.ReportedTokens is null ? "≈" : "")}{rate:0.#} tok/s") : "n/a";

        private static string FormatRate(double? rate)
            => rate is null || rate <= 0 ? "n/a" : FormattableString.Invariant($"≈{rate:0.#} tokens/s");

        private static string FormatNumber(long value)
            => value.ToString("N0", CultureInfo.InvariantCulture);

        private static string FormatCost(double value)
            => Math.Round(value, 10).ToString("R", CultureInfo.InvariantCulture);

        private static string EscapeMarkdown(string text)
            => text.Replace("|", "\\|", StringComparison.Ordinal);
    }
}
