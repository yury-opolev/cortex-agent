using System.Diagnostics;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>Labels a delivered text against a scope's evidence.</summary>
public interface IGroundingChecker
{
    /// <summary>Extracts the values of <paramref name="text"/> (relative dates resolved at <paramref name="at"/>) and labels them.</summary>
    GroundingResult Check(string text, GroundingScope scope, DateTimeOffset at);
}

/// <summary>
/// <see cref="IGroundingChecker"/> over <see cref="IEvidenceValueCache"/> (spec §5): extraction + snapshot + match,
/// timed and counted. Logs carry counts and timings only — never values or text.
/// </summary>
public sealed partial class GroundingChecker : IGroundingChecker
{
    private readonly IEvidenceValueCache cache;
    private readonly Func<GroundingOptions> options;
    private readonly TimeZoneInfo zone;
    private readonly ILogger<GroundingChecker> logger;
    private readonly GroundingMetrics? metrics;

    /// <summary>Creates the checker; <paramref name="zone"/> is the owner's zone.</summary>
    public GroundingChecker(IEvidenceValueCache cache, Func<GroundingOptions> options, TimeZoneInfo zone, ILogger<GroundingChecker> logger, GroundingMetrics? metrics = null)
    {
        this.cache = cache;
        this.options = options;
        this.zone = zone;
        this.logger = logger;
        this.metrics = metrics;
    }

    /// <inheritdoc />
    public GroundingResult Check(string text, GroundingScope scope, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(scope);
        var started = Stopwatch.GetTimestamp();
        var extraction = ValueExtractor.Extract(text, new ExtractionContext(this.zone, at));
        var snapshot = this.cache.Snapshot(scope);
        var result = GroundingMatcher.Match(text, extraction.Values, snapshot.Owner, snapshot.Items, this.options().MaxSpans, snapshot.Partial || extraction.TimedOut);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        this.metrics?.CheckDuration(elapsed);
        this.metrics?.Values(result);
        if (extraction.TimedOut)
        {
            this.metrics?.ExtractFailure("timeout");
        }

        this.LogChecked(result.Grounded, result.Owner, result.Ungrounded, result.Unchecked, snapshot.Items.Count, elapsed);
        return result;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Grounding: {Grounded} grounded, {Owner} owner, {Ungrounded} not found, {UncheckedCount} unchecked against {Evidence} result(s) in {ElapsedMs:F1} ms")]
    private partial void LogChecked(int grounded, int owner, int ungrounded, int uncheckedCount, int evidence, double elapsedMs);
}
