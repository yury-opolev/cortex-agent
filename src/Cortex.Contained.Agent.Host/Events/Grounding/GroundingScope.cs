namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>Which runs' evidence may back a delivery (spec §2.2).</summary>
/// <param name="RunIds">The sending run (and any other run named explicitly).</param>
public sealed record GroundingScope(IReadOnlyList<string> RunIds)
{
    /// <summary>A follow-up: the runs of this subagent count too.</summary>
    public string? SubagentTaskId { get; init; }

    /// <summary>A reply: the runs of this conversation channel since <see cref="ChannelSince"/> count too.</summary>
    public string? ChannelId { get; init; }

    /// <summary>Start of the reply lookback.</summary>
    public DateTimeOffset? ChannelSince { get; init; }
}

/// <summary>The evidence of a scope at check time.</summary>
/// <param name="Items">Tool-result evidence, newest first.</param>
/// <param name="Owner">Owner-stated values of the scope's runs.</param>
/// <param name="Partial">Some of the scope's evidence was evicted, failed to extract, or never reached this process.</param>
public sealed record EvidenceSnapshot(IReadOnlyList<EvidenceItem> Items, IReadOnlyList<EvidenceValue> Owner, bool Partial);
