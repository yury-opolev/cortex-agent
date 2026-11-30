namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>What a concrete value in a text states (evidence grounding spec §3).</summary>
public enum GroundingValueKind
{
    /// <summary>A duration; the value is in minutes.</summary>
    Duration,

    /// <summary>A clock time; the value is minutes since midnight in the owner's zone.</summary>
    ClockTime,

    /// <summary>A calendar date; the value is <see cref="DateOnly.DayNumber"/>.</summary>
    CalendarDate,

    /// <summary>A measured quantity; the value is in the base unit named by the value's unit.</summary>
    Quantity,

    /// <summary>A percentage; the value is the number before the sign.</summary>
    Percent,

    /// <summary>A bare number (at least 10, or with decimals).</summary>
    Number,

    /// <summary>A quoted string or an identifier such as a flight number; compared case-insensitively.</summary>
    Name,
}

/// <summary>The label of one value (spec §2.3).</summary>
public enum GroundingStatus
{
    /// <summary>Found in a tool result of the scope.</summary>
    Grounded,

    /// <summary>Stated by the owner in the triggering message or task.</summary>
    Owner,

    /// <summary>Not found (unverified, not necessarily wrong).</summary>
    Ungrounded,

    /// <summary>Not labelled: a name without a match, or the evidence was incomplete.</summary>
    Unchecked,
}
