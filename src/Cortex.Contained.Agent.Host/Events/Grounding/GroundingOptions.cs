namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>Evidence-grounding settings, bound from <c>Agent:Grounding</c> (YAML <c>agent.grounding</c>; spec §7).</summary>
public sealed class GroundingOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "Agent:Grounding";

    /// <summary>Master switch: evidence capture, labels and the system-prompt note.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Label proactive sends, transfer greetings, follow-ups and (through their items) digests.</summary>
    public bool Proactive { get; set; } = true;

    /// <summary>Label directed replies too (recorded on <c>delivery_attempted(via=reply)</c>; state-tail line).</summary>
    public bool Replies { get; set; }

    /// <summary>Replies may be grounded by the same conversation's runs of the last this many minutes.</summary>
    public int ReplyLookbackMinutes { get; set; } = 120;

    /// <summary>Spans stored per delivery; further values are counted only.</summary>
    public int MaxSpans { get; set; } = GroundingMatcher.DefaultMaxSpans;

    /// <summary>Characters of one tool result read for evidence (the full body, before context truncation).</summary>
    public int MaxEvidenceBytes { get; set; } = 1_048_576;

    /// <summary>Values kept per tool result.</summary>
    public int MaxValuesPerResult { get; set; } = 500;

    /// <summary>Values kept per run (newest results kept).</summary>
    public int MaxValuesPerRun { get; set; } = 2_000;

    /// <summary>A run's evidence is dropped this long after its last use.</summary>
    public int CacheTtlHours { get; set; } = 6;

    /// <summary>Runs kept at most (least recently used dropped first).</summary>
    public int CacheMaxRuns { get; set; } = 256;
}
