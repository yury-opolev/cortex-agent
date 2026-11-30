namespace Cortex.Contained.Contracts.Hub;

/// <summary>Effective proactivity-governance settings of one agent (the Bridge "Notifications" card).</summary>
public sealed record NotifySettingsDto
{
    /// <summary>Governance on.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Start of the active window, <c>HH:mm</c> (owner zone).</summary>
    public string ActiveStart { get; init; } = "08:00";

    /// <summary>End of the active window, <c>HH:mm</c>.</summary>
    public string ActiveEnd { get; init; } = "22:00";

    /// <summary>Governed sends + digests per owner-local day.</summary>
    public int DailyBudget { get; init; } = 240;

    /// <summary>Governed sends + digests per rolling minute; over it a send is rejected.</summary>
    public int BurstPerMinute { get; init; } = 12;

    /// <summary>Urgent sends per owner-local day.</summary>
    public int UrgentPerDay { get; init; } = 6;

    /// <summary>Digest channel; empty = channel of the most recent owner message.</summary>
    public string DefaultChannel { get; init; } = string.Empty;

    /// <summary>Owner zone used for every window (read-only, from <c>History:TimeZone</c>).</summary>
    public string TimeZone { get; init; } = string.Empty;
}

/// <summary>A settings change; null members are unchanged, <see cref="ResetToDefaults"/> drops every override first.</summary>
public sealed record NotifySettingsPatchDto
{
    /// <summary>Drop every persisted override before applying the other members.</summary>
    public bool ResetToDefaults { get; init; }

    /// <summary>Governance on/off.</summary>
    public bool? Enabled { get; init; }

    /// <summary><c>HH:mm</c>.</summary>
    public string? ActiveStart { get; init; }

    /// <summary><c>HH:mm</c>.</summary>
    public string? ActiveEnd { get; init; }

    /// <summary>1–1000.</summary>
    public int? DailyBudget { get; init; }

    /// <summary>1–1000, at most the daily budget.</summary>
    public int? BurstPerMinute { get; init; }

    /// <summary>0–100.</summary>
    public int? UrgentPerDay { get; init; }

    /// <summary>Channel id; empty string = most recent conversation.</summary>
    public string? DefaultChannel { get; init; }
}

/// <summary>Outcome of <c>SetNotifySettings</c>.</summary>
public sealed record NotifySettingsUpdateResultDto
{
    /// <summary>False when validation failed; nothing was persisted.</summary>
    public bool Applied { get; init; }

    /// <summary>Validation errors.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];

    /// <summary>The effective settings after the call.</summary>
    public required NotifySettingsDto Settings { get; init; }
}

/// <summary>Governance status (counts only).</summary>
public sealed record NotifyStatusDto
{
    /// <summary>Governance on.</summary>
    public bool Enabled { get; init; }

    /// <summary>Outside active hours now.</summary>
    public bool QuietNow { get; init; }

    /// <summary><c>HH:mm</c>.</summary>
    public string ActiveStart { get; init; } = string.Empty;

    /// <summary><c>HH:mm</c>.</summary>
    public string ActiveEnd { get; init; } = string.Empty;

    /// <summary>Queued items.</summary>
    public int Queued { get; init; }

    /// <summary>Next digest time, when anything is queued.</summary>
    public DateTimeOffset? NextDigestAt { get; init; }

    /// <summary>Budget used today.</summary>
    public int SentToday { get; init; }

    /// <summary>Daily budget.</summary>
    public int DailyBudget { get; init; }

    /// <summary>Budget used in the last 60 seconds.</summary>
    public int SentLastMinute { get; init; }

    /// <summary>Burst cap per minute.</summary>
    public int BurstPerMinute { get; init; }

    /// <summary>Urgent sends today.</summary>
    public int UrgentToday { get; init; }

    /// <summary>Urgent quota.</summary>
    public int UrgentPerDay { get; init; }

    /// <summary>Active mute rules.</summary>
    public int ActiveMutes { get; init; }

    /// <summary>Owner zone.</summary>
    public string TimeZone { get; init; } = string.Empty;
}

/// <summary>One mute rule (no message text).</summary>
public sealed record MuteRuleDto
{
    /// <summary><c>mr_…</c>.</summary>
    public required string Id { get; init; }

    /// <summary><c>task</c>, <c>producer</c> or <c>topic</c>.</summary>
    public required string KeyType { get; init; }

    /// <summary>Task id, producer or keywords.</summary>
    public required string KeyValue { get; init; }

    /// <summary>Task description / producer label.</summary>
    public string? Label { get; init; }

    /// <summary><c>chat</c> or <c>bridge</c>.</summary>
    public required string CreatedBy { get; init; }

    /// <summary>Creation time.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Expiry; null = forever.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Suppressed sends.</summary>
    public int HitCount { get; init; }

    /// <summary>Last suppression.</summary>
    public DateTimeOffset? LastHitAt { get; init; }

    /// <summary>Not expired.</summary>
    public bool Active { get; init; }
}

/// <summary>Body of <c>AddMuteRule</c>.</summary>
public sealed record MuteRuleCreateDto
{
    /// <summary><c>task</c>, <c>producer</c> or <c>topic</c>.</summary>
    public string? KeyType { get; init; }

    /// <summary>Task id, producer (<c>timer</c>, <c>subagent:{id}</c>) or 1–3 keywords.</summary>
    public string? KeyValue { get; init; }

    /// <summary><c>today</c>, <c>week</c> or <c>forever</c> (default).</summary>
    public string? Duration { get; init; }
}

/// <summary>Outcome of <c>ReleaseNotifyQueue</c>.</summary>
public sealed record NotifyReleaseResultDto
{
    /// <summary>Items delivered in the digest.</summary>
    public int Digested { get; init; }

    /// <summary>Items dropped as expired.</summary>
    public int Expired { get; init; }

    /// <summary>The digest's outbox row.</summary>
    public string? DigestOutboxId { get; init; }
}
