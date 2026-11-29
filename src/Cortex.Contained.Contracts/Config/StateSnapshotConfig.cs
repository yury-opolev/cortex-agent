using System.ComponentModel.DataAnnotations;

namespace Cortex.Contained.Contracts.Config;

/// <summary>
/// Per-call state snapshot (context compiler part A): the user-role <c>&lt;state_snapshot&gt;</c> appended
/// after the conversation. Bound from <c>Agent:StateSnapshot</c>.
/// </summary>
public sealed class StateSnapshotConfig
{
    /// <summary>Kill switch. Off = no tail and no note (the data does not move back into the system prompt).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Total tail cap in characters (~500 tokens). Whole sections are dropped above it.</summary>
    [Range(200, 20_000)]
    public int MaxChars { get; set; } = 2000;

    /// <summary>Look-back window for deliveries, fired tasks and finished subagents.</summary>
    [Range(1, 168)]
    public int RecentHours { get; set; } = 12;

    /// <summary>Look-ahead window for upcoming scheduled tasks.</summary>
    [Range(1, 168)]
    public int DueSoonHours { get; set; } = 12;

    /// <summary>Lines per section before <c>(+N more)</c>.</summary>
    [Range(1, 50)]
    public int MaxItemsPerSection { get; set; } = 8;
}
