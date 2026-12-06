namespace CodeAlta.Agent;

/// <summary>Observed output of one provider request. Timing covers consecutive deltas of the same stream.</summary>
/// <param name="FirstTokenLatencyTicks">Time from this request's start to its first text or reasoning delta; null without a known start.</param>
/// <param name="DurationTicks">Sum of observed streaming intervals in TimeSpan ticks.</param>
/// <param name="Characters">Number of streamed UTF-16 code units.</param>
public readonly record struct AgentGenerationSample(long? FirstTokenLatencyTicks, long DurationTicks, long Characters)
{
    /// <summary>Shorter streaming intervals may be buffered chunks delivered together, not a meaningful speed measurement.</summary>
    public const long MinimumRateTicks = 200 * TimeSpan.TicksPerMillisecond;

    /// <summary>Approximate output at four characters per token.</summary>
    public long EstimateTokens() => (Characters + 3) / 4;

    /// <summary>Tokens per second of observed generation, or null without a sufficiently long interval.</summary>
    public double? Rate(long? reportedTokens) => DurationTicks >= MinimumRateTicks
        ? (reportedTokens ?? EstimateTokens()) * (double)TimeSpan.TicksPerSecond / DurationTicks : null;
}

/// <summary>Bounded timing state of one provider request; does not retain or tokenize output text.</summary>
/// <param name="requestStartedAt">When the provider request started; null when replaying transient deltas without a request start.</param>
public sealed class AgentGenerationClock(DateTimeOffset? requestStartedAt)
{
    private string? _content;
    private AgentContentKind _kind;
    private DateTimeOffset _last;

    /// <summary>The sample so far; absent until a model text delta arrived.</summary>
    public AgentGenerationSample? Sample { get; private set; }

    /// <summary>Ends the current interval before unrelated provider activity.</summary>
    public void Interrupt() => _content = null;

    /// <summary>Records a delta at its source time, never bridging content changes or interruptions.</summary>
    public void Observe(AgentContentKind kind, string contentId, int characters, DateTimeOffset at)
    {
        if (kind is not (AgentContentKind.Assistant or AgentContentKind.Reasoning or AgentContentKind.ReasoningSummary))
        {
            Interrupt();
            return;
        }

        if (characters <= 0) return;
        var sample = Sample ?? new AgentGenerationSample(requestStartedAt is { } start && at >= start ? (at - start).Ticks : null, 0, 0);
        var ticks = _content == contentId && _kind == kind ? Math.Max(0, (at - _last).Ticks) : 0;
        Sample = sample with { DurationTicks = sample.DurationTicks + ticks, Characters = sample.Characters + characters };
        _content = contentId;
        _kind = kind;
        _last = at;
    }
}
