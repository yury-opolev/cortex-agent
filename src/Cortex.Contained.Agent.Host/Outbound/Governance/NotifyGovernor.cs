namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>One governed send, as the governor sees it.</summary>
/// <param name="Kind">Wire kind (<c>proactive</c> / <c>followup</c>).</param>
/// <param name="ChannelId">Target channel.</param>
/// <param name="Text">Outgoing text (topic mutes match on it).</param>
/// <param name="ProducerKey">See <see cref="NotifyProducer.Key"/>.</param>
/// <param name="TaskId">Scheduled task id, when any.</param>
/// <param name="Urgent">Urgent (explicit, urgent task, or timer).</param>
/// <param name="UrgentReason">A <see cref="UrgentReasons"/> value when urgent.</param>
/// <param name="ExpiresAt">Producer-requested expiry; null = <c>queueTtlHours</c>.</param>
/// <param name="OwnerRequested">The owner asked for it (directed reply, or a session timer they set): never queued, capped or counted as urgent.</param>
/// <param name="MutesApply">Mute rules still suppress an <paramref name="OwnerRequested"/> send (session-timer cues); a directed reply ignores mutes.</param>
public sealed record NotifyRequest(string Kind, string ChannelId, string Text, string ProducerKey, string? TaskId, bool Urgent, string? UrgentReason, DateTimeOffset? ExpiresAt, bool OwnerRequested = false, bool MutesApply = false);

/// <summary>Everything the decision depends on besides the request.</summary>
/// <param name="Now">Current instant.</param>
/// <param name="Zone">Owner zone.</param>
/// <param name="Settings">Effective settings.</param>
/// <param name="SentToday">Budget rows since owner-local midnight.</param>
/// <param name="SentLastMinute">Budget rows in the last 60 seconds.</param>
/// <param name="UrgentToday">Urgent rows since owner-local midnight.</param>
/// <param name="ActiveMutes">Mute rules (inactive ones are ignored).</param>
public sealed record NotifyContext(DateTimeOffset Now, TimeZoneInfo Zone, NotifySettings Settings, int SentToday, int SentLastMinute, int UrgentToday, IReadOnlyList<MuteRule> ActiveMutes);

/// <summary>A governance decision.</summary>
public abstract record NotifyDecision
{
    /// <summary>The send asked to be urgent but the daily urgent quota was used.</summary>
    public bool UrgentQuotaExceeded { get; init; }
}

/// <summary>Hand the send to the outbox now.</summary>
/// <param name="Urgent">Sent as urgent (counts toward the urgent quota).</param>
public sealed record SendNow(bool Urgent) : NotifyDecision
{
    /// <summary>Why it was sent outside the normal rules (<see cref="NotifyReasons.OwnerRequested"/>); null for an ordinary send.</summary>
    public string? Reason { get; init; }
}

/// <summary>Queue for the digest released at <paramref name="ReleaseAt"/>.</summary>
/// <param name="ReleaseAt">Release time.</param>
/// <param name="Reason">A <see cref="NotifyReasons"/> value.</param>
/// <param name="ExpiresAt">Dropped (never digested) after this.</param>
public sealed record QueueForDigest(DateTimeOffset ReleaseAt, string Reason, DateTimeOffset ExpiresAt) : NotifyDecision;

/// <summary>Not sent and not queued: the burst or daily cap is used. The producer is told (tool error) or the send is dropped.</summary>
/// <param name="Reason"><see cref="NotifyReasons.BurstLimit"/> or <see cref="NotifyReasons.DailyBudget"/>.</param>
public sealed record RejectNotification(string Reason) : NotifyDecision;

/// <summary>Do not send.</summary>
/// <param name="Reason"><see cref="NotifyReasons.Muted"/> or <see cref="NotifyReasons.Expired"/>.</param>
/// <param name="RuleId">The mute rule, when muted.</param>
public sealed record SuppressNotification(string Reason, string? RuleId) : NotifyDecision
{
    /// <summary>For <see cref="NotifyReasons.Expired"/>: when it would have been released.</summary>
    public DateTimeOffset? ReleaseAt { get; init; }
}

/// <summary>Queue and suppression reasons (events, metrics, tool texts).</summary>
public static class NotifyReasons
{
    /// <summary>Outside active hours.</summary>
    public const string QuietHours = "quiet_hours";

    /// <summary>More than the burst cap sent in the last minute.</summary>
    public const string BurstLimit = "burst_limit";

    /// <summary>Daily budget used.</summary>
    public const string DailyBudget = "daily_budget";

    /// <summary>The owner asked for this message in a directed turn (never queued or capped).</summary>
    public const string OwnerRequested = "owner_requested";

    /// <summary>A mute rule matched.</summary>
    public const string Muted = "muted";

    /// <summary>Would expire before it can be delivered.</summary>
    public const string Expired = "expired";
}

/// <summary><c>send_message.urgentReason</c> values.</summary>
public static class UrgentReasons
{
    /// <summary>The owner asked to be told at this time.</summary>
    public const string OwnerRequestedTime = "owner_requested_time";

    /// <summary>Useless later.</summary>
    public const string TimeCritical = "time_critical";

    /// <summary>Safety.</summary>
    public const string Safety = "safety";

    /// <summary>True for a known reason.</summary>
    public static bool IsValid(string? value) => value is OwnerRequestedTime or TimeCritical or Safety;
}

/// <summary>
/// The pure governance decision (spec §2.3, amended 2026-11-30). First match wins: kill switch → send; mute → suppress
/// (an owner-requested send ignores mutes unless <see cref="NotifyRequest.MutesApply"/>); owner-requested → send;
/// urgent with quota left → send; quiet hours → queue until the next active start; burst cap or daily budget used →
/// reject (not queued); else send. A queue whose release is not before the item's expiry is suppressed as expired.
/// </summary>
public static class NotifyGovernor
{
    /// <summary>Decides what happens to <paramref name="request"/>.</summary>
    public static NotifyDecision Decide(NotifyRequest request, NotifyContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var settings = context.Settings;
        if (!settings.Enabled)
        {
            return new SendNow(request.Urgent);
        }

        var now = context.Now;
        if (!request.OwnerRequested || request.MutesApply)
        {
            var mute = context.ActiveMutes.FirstOrDefault(rule => rule.IsActive(now) && MuteMatcher.Matches(rule, request.ProducerKey, request.Text));
            if (mute is not null)
            {
                return new SuppressNotification(NotifyReasons.Muted, mute.Id);
            }
        }

        if (request.OwnerRequested)
        {
            return new SendNow(Urgent: false) { Reason = NotifyReasons.OwnerRequested };
        }

        var quotaExceeded = false;
        if (request.Urgent)
        {
            if (context.UrgentToday < settings.UrgentPerDay)
            {
                return new SendNow(Urgent: true);
            }

            quotaExceeded = true;
        }

        DateTimeOffset releaseAt;
        string reason;
        if (!ActiveHours.IsActive(now, context.Zone, settings.ActiveStart, settings.ActiveEnd))
        {
            releaseAt = ActiveHours.NextStart(now, context.Zone, settings.ActiveStart, settings.ActiveEnd);
            reason = NotifyReasons.QuietHours;
        }
        else if (context.SentLastMinute >= settings.BurstPerMinute)
        {
            return new RejectNotification(NotifyReasons.BurstLimit) { UrgentQuotaExceeded = quotaExceeded };
        }
        else if (context.SentToday >= settings.DailyBudget)
        {
            return new RejectNotification(NotifyReasons.DailyBudget) { UrgentQuotaExceeded = quotaExceeded };
        }
        else
        {
            return new SendNow(Urgent: false) { UrgentQuotaExceeded = quotaExceeded };
        }

        // The default lifetime starts at the release: a send queued for tomorrow morning must not expire before it.
        var expiresAt = request.ExpiresAt ?? (releaseAt > now ? releaseAt : now).AddHours(settings.QueueTtlHours);
        return request.ExpiresAt is not null && releaseAt >= expiresAt
            ? new SuppressNotification(NotifyReasons.Expired, null) { ReleaseAt = releaseAt, UrgentQuotaExceeded = quotaExceeded }
            : new QueueForDigest(releaseAt, reason, expiresAt) { UrgentQuotaExceeded = quotaExceeded };
    }
}
