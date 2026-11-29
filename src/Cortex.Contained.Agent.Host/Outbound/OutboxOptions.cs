using System.Diagnostics.CodeAnalysis;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Outbound gateway settings, bound from <c>Agent:Outbox</c> (spec C2).</summary>
public sealed class OutboxOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "Agent:Outbox";

    private static readonly int[] DefaultBackoffSeconds = [2, 10, 30];

    /// <summary>False = passthrough (direct send + legacy recording; kill switch).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long to wait for a client result or a Bridge report.</summary>
    public int AckTimeoutSeconds { get; set; } = 30;

    /// <summary>Expiry of reply/segment/notice/task rows.</summary>
    public int ReplyExpirySeconds { get; set; } = 120;

    /// <summary>Expiry of proactive/greeting/followup rows.</summary>
    public int ProactiveExpirySeconds { get; set; } = 600;

    /// <summary>Expiry of voice rows (stale speech).</summary>
    public int VoiceExpirySeconds { get; set; } = 60;

    /// <summary>Dispatch attempts before a transient failure becomes terminal.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>Backoff per attempt; null = <c>[2, 10, 30]</c> (the binder appends to initialised arrays).</summary>
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "Bound from configuration; null selects the defaults.")]
    public int[]? RetryBackoffSeconds { get; set; }

    /// <summary>Dedup window for policy-gated kinds.</summary>
    public int DedupWindowMinutes { get; set; } = 10;

    /// <summary>Policy-gated sends per run.</summary>
    public int ProactivePerRun { get; set; } = 3;

    /// <summary>Policy-gated sends per channel per hour.</summary>
    public int ProactivePerChannelPerHour { get; set; } = 12;

    /// <summary>Policy-gated sends per hour overall.</summary>
    public int ProactiveGlobalPerHour { get; set; } = 30;

    /// <summary>Per-channel circuit breaker.</summary>
    public OutboxBreakerOptions Breaker { get; set; } = new();

    /// <summary>Sweeper tick.</summary>
    public int SweepIntervalSeconds { get; set; } = 5;

    /// <summary>Settled rows older than this are pruned (delivery events stay).</summary>
    public int RetentionDays { get; set; } = 30;

    /// <summary>Lifetime of a new row of <paramref name="kind"/>.</summary>
    public TimeSpan ExpiryFor(OutboundKind kind, bool isVoice) => TimeSpan.FromSeconds(
        isVoice ? this.VoiceExpirySeconds
        : kind.IsPolicyGated() || kind == OutboundKind.Digest ? this.ProactiveExpirySeconds
        : this.ReplyExpirySeconds);

    /// <summary>Delay before retrying after attempt number <paramref name="attempt"/> (1-based; clamps to the last step).</summary>
    public TimeSpan BackoffFor(int attempt)
    {
        var steps = this.RetryBackoffSeconds is { Length: > 0 } configured ? configured : DefaultBackoffSeconds;
        return TimeSpan.FromSeconds(steps[Math.Clamp(attempt - 1, 0, steps.Length - 1)]);
    }
}

/// <summary>Circuit breaker settings (<c>Agent:Outbox:Breaker</c>).</summary>
public sealed class OutboxBreakerOptions
{
    /// <summary>Consecutive failed/ambiguous outcomes that open the breaker.</summary>
    public int FailureThreshold { get; set; } = 5;

    /// <summary>First open period.</summary>
    public int OpenSeconds { get; set; } = 120;

    /// <summary>Cap for the doubling open period.</summary>
    public int MaxOpenSeconds { get; set; } = 1800;
}
