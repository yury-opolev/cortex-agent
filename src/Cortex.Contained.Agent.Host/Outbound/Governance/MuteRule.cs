namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>One owner mute rule (<c>MuteRules</c> row).</summary>
/// <param name="Id"><c>mr_…</c>.</param>
/// <param name="KeyType">A <see cref="MuteKeyTypes"/> value.</param>
/// <param name="KeyValue">Task id, producer key without the <c>producer:</c> prefix, or space-joined sorted keywords.</param>
public sealed record MuteRule(string Id, string KeyType, string KeyValue)
{
    /// <summary>Task description / producer label / topic text, for the owner (never logged).</summary>
    public string? Label { get; init; }

    /// <summary>A <see cref="MuteCreators"/> value.</summary>
    public string CreatedBy { get; init; } = MuteCreators.Chat;

    /// <summary>The owner's request message row (chat only); nulled by erasure.</summary>
    public long? SourceMessageRowId { get; init; }

    /// <summary>End of the rule; null = forever.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Suppressed sends so far.</summary>
    public int HitCount { get; init; }

    /// <summary>Last suppression.</summary>
    public DateTimeOffset? LastHitAt { get; init; }

    /// <summary>Creation time.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Removal time; null while the rule exists.</summary>
    public DateTimeOffset? RemovedAt { get; init; }

    /// <summary>Not removed and not expired at <paramref name="now"/>.</summary>
    public bool IsActive(DateTimeOffset now) => this.RemovedAt is null && (this.ExpiresAt is null || this.ExpiresAt > now);
}

/// <summary>Mute rule key types.</summary>
public static class MuteKeyTypes
{
    /// <summary>One scheduled task.</summary>
    public const string Task = "task";

    /// <summary>A producer (<c>timer</c>, <c>subagent:{id}</c>).</summary>
    public const string Producer = "producer";

    /// <summary>All keywords present as whole words.</summary>
    public const string Topic = "topic";

    /// <summary>True for a known key type.</summary>
    public static bool IsValid(string? value) => value is Task or Producer or Topic;
}

/// <summary>Who created a rule.</summary>
public static class MuteCreators
{
    /// <summary>The owner in chat, through <c>notify_mute</c>.</summary>
    public const string Chat = "chat";

    /// <summary>The owner in the Bridge.</summary>
    public const string Bridge = "bridge";
}

/// <summary><c>notify_mute.duration</c> values.</summary>
public static class MuteDurations
{
    /// <summary>Until owner-local midnight.</summary>
    public const string Today = "today";

    /// <summary>Seven days.</summary>
    public const string Week = "week";

    /// <summary>No expiry.</summary>
    public const string Forever = "forever";

    /// <summary>True for a known duration (null = forever).</summary>
    public static bool IsValid(string? value) => value is null or Today or Week or Forever;

    /// <summary>The expiry of <paramref name="duration"/> requested at <paramref name="now"/>.</summary>
    public static DateTimeOffset? ExpiresAt(string? duration, DateTimeOffset now, TimeZoneInfo zone) => duration switch
    {
        Today => ActiveHours.NextDayStart(now, zone, TimeOnly.MinValue),
        Week => now.AddDays(7),
        _ => null,
    };
}
