namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>The owner's runtime overrides from the Bridge (<c>notify-settings.json</c>); null members are not overridden.</summary>
public sealed record NotifyOverrides
{
    /// <summary>No overrides.</summary>
    public static NotifyOverrides None { get; } = new();

    /// <summary>Kill switch.</summary>
    public bool? Enabled { get; init; }

    /// <summary><c>HH:mm</c>.</summary>
    public string? ActiveStart { get; init; }

    /// <summary><c>HH:mm</c>.</summary>
    public string? ActiveEnd { get; init; }

    /// <summary>Daily budget.</summary>
    public int? DailyBudget { get; init; }

    /// <summary>Burst cap per minute.</summary>
    public int? BurstPerMinute { get; init; }

    /// <summary>Urgent quota.</summary>
    public int? UrgentPerDay { get; init; }

    /// <summary>Digest channel; an empty string means "most recent conversation" (clears a configured default).</summary>
    public string? DefaultChannel { get; init; }
}
