using System.Globalization;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Verdict of <see cref="OutboundPolicy.EvaluateAsync"/>.</summary>
/// <param name="Allowed">The send may proceed.</param>
/// <param name="Reason">A <see cref="SuppressReasons"/> value when refused.</param>
/// <param name="Message">Agent-facing explanation when refused.</param>
public sealed record PolicyVerdict(bool Allowed, string? Reason, string? Message)
{
    /// <summary>Allowed.</summary>
    public static PolicyVerdict Allow { get; } = new(true, null, null);

    /// <summary>Refused for <paramref name="reason"/>.</summary>
    public static PolicyVerdict Reject(string reason, string message) => new(false, reason, message);
}

/// <summary>
/// Gate for policy-gated kinds (proactive, greeting, followup — spec A4): dedup within <c>dedupWindowMinutes</c> in
/// the same scope, durable sliding rate caps (counted over <c>Outbox.CreatedAt</c>, so they survive restart), and the
/// per-channel circuit breaker. Over a cap nothing is queued for later.
/// </summary>
internal sealed class OutboundPolicy
{
    private readonly IOutboxStore store;
    private readonly Func<OutboxOptions> options;
    private readonly TimeProvider time;

    public OutboundPolicy(IOutboxStore store, ChannelCircuitBreaker breaker, Func<OutboxOptions> options, TimeProvider time)
    {
        this.store = store;
        this.Breaker = breaker;
        this.options = options;
        this.time = time;
    }

    /// <summary>The breaker every outcome feeds (replies included).</summary>
    public ChannelCircuitBreaker Breaker { get; }

    /// <summary>Checks <paramref name="row"/> (not yet stored) against dedup, caps and the breaker, in that order.</summary>
    public async Task<PolicyVerdict> EvaluateAsync(OutboxRow row, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!row.Kind.IsPolicyGated())
        {
            return PolicyVerdict.Allow;
        }

        var settings = this.options();
        var now = this.time.GetUtcNow();
        if (row.ContentHash is { } hash && row.DedupScope is { } scope
            && await this.store.FindOutboxDuplicateAsync(row.ChannelId, hash, scope, now - TimeSpan.FromMinutes(settings.DedupWindowMinutes), cancellationToken).ConfigureAwait(false) is { } duplicate)
        {
            return PolicyVerdict.Reject(SuppressReasons.Dedup, string.Create(CultureInfo.InvariantCulture, $"Duplicate of a message sent {duplicate.CreatedAt:HH:mm} UTC ({duplicate.Id}); not resent."));
        }

        if (row.RunId is { } runId
            && await this.store.CountProactiveOutboxAsync(new OutboxCountScope(RunId: runId), now.AddDays(-1), cancellationToken).ConfigureAwait(false) >= settings.ProactivePerRun)
        {
            return PolicyVerdict.Reject(SuppressReasons.Rate, string.Create(CultureInfo.InvariantCulture, $"Rate limit: at most {settings.ProactivePerRun} proactive messages per run; not sent."));
        }

        var hourAgo = now.AddHours(-1);
        if (await this.store.CountProactiveOutboxAsync(new OutboxCountScope(ChannelId: row.ChannelId), hourAgo, cancellationToken).ConfigureAwait(false) >= settings.ProactivePerChannelPerHour)
        {
            return PolicyVerdict.Reject(SuppressReasons.Rate, string.Create(CultureInfo.InvariantCulture, $"Rate limit: at most {settings.ProactivePerChannelPerHour} proactive messages per hour to {row.ChannelId}; not sent."));
        }

        if (await this.store.CountProactiveOutboxAsync(new OutboxCountScope(), hourAgo, cancellationToken).ConfigureAwait(false) >= settings.ProactiveGlobalPerHour)
        {
            return PolicyVerdict.Reject(SuppressReasons.Rate, string.Create(CultureInfo.InvariantCulture, $"Rate limit: at most {settings.ProactiveGlobalPerHour} proactive messages per hour; not sent."));
        }

        // Last, so a cap refusal never consumes the half-open probe.
        var breaker = this.Breaker.TryAcquire(row.ChannelId);
        return breaker.Allowed
            ? PolicyVerdict.Allow
            : PolicyVerdict.Reject(SuppressReasons.Breaker, string.Create(CultureInfo.InvariantCulture, $"Channel {row.ChannelId} unavailable until {breaker.OpenUntil:HH:mm} UTC after repeated delivery failures; not sent."));
    }
}
