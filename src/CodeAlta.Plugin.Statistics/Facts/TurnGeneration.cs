using CodeAlta.Agent;

namespace CodeAlta.Plugin.Statistics.Facts;

/// <summary>First request latency and matched tokens/time for a turn. Shared by the card and the history reducer.</summary>
internal readonly record struct TurnGeneration(AgentGenerationSample Sample, long? ReportedTokens)
{
    internal static TurnGeneration? Append(TurnGeneration? previous, AgentGenerationSample? request, long? reportedTokens)
    {
        if (request is not { } sample) return previous;
        // TTFT belongs to the first request with output, even if its deltas arrived too close together for a rate.
        var total = previous ?? new TurnGeneration(new(sample.FirstTokenLatencyTicks, 0, 0), null);
        if (sample.DurationTicks < AgentGenerationSample.MinimumRateTicks) return total;

        // A missing report from any eligible request makes the whole rate an estimate. Requests without
        // a measured interval (including tool-call-only requests) contribute neither tokens nor time.
        var reported = reportedTokens is >= 0 && (total.Sample.DurationTicks == 0 || total.ReportedTokens is not null)
            ? (total.ReportedTokens ?? 0) + reportedTokens : null;
        return new(total.Sample with { DurationTicks = total.Sample.DurationTicks + sample.DurationTicks,
            Characters = total.Sample.Characters + sample.Characters }, reported);
    }
}
