namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Proactivity governance defaults, bound from <c>Agent:Notify</c> (YAML <c>agent.notify</c>).</summary>
public sealed class NotifyOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "Agent:Notify";

    /// <summary>False = no governance (outbox caps still apply); queued items are released as one digest.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The owner's active window, in the owner zone (<c>History:TimeZone</c>).</summary>
    public NotifyActiveHoursOptions ActiveHours { get; set; } = new();

    /// <summary>Governed sends + digests per owner-local day.</summary>
    public int DailyBudget { get; set; } = 240;

    /// <summary>Governed sends + digests per rolling minute; over it a send is rejected.</summary>
    public int BurstPerMinute { get; set; } = 12;

    /// <summary>Urgent sends per owner-local day.</summary>
    public int UrgentPerDay { get; set; } = 6;

    /// <summary>Default lifetime of a queued item.</summary>
    public int QueueTtlHours { get; set; } = 18;

    /// <summary>Characters per digest item.</summary>
    public int DigestItemChars { get; set; } = 400;

    /// <summary>Characters per digest.</summary>
    public int DigestMaxChars { get; set; } = 3000;

    /// <summary>Digest channel; null = channel of the most recent owner message.</summary>
    public string? DefaultChannel { get; set; }

    /// <summary>Release tick.</summary>
    public int ReleaseTickSeconds { get; set; } = 60;

    /// <summary>Settled queue rows older than this are pruned.</summary>
    public int RetentionDays { get; set; } = 30;
}

/// <summary><c>Agent:Notify:ActiveHours</c>.</summary>
public sealed class NotifyActiveHoursOptions
{
    /// <summary>Start of the active window, <c>HH:mm</c>.</summary>
    public string Start { get; set; } = "08:00";

    /// <summary>End of the active window, <c>HH:mm</c> (before <see cref="Start"/> = overnight window).</summary>
    public string End { get; set; } = "22:00";
}
