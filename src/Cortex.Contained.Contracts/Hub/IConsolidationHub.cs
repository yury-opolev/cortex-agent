namespace Cortex.Contained.Contracts.Hub;

/// <summary>Nightly consolidation exposed by the agent (Bridge Settings → "Proposed rule changes"). Part of <see cref="IAgentHub"/>.</summary>
public interface IConsolidationHub
{
    /// <summary>Pending proposals (<paramref name="state"/> null or <c>pending</c>) or the last 20 decisions (<c>recent</c>).</summary>
    Task<IReadOnlyList<RuleProposalDto>> ListRuleProposals(string? state);

    /// <summary>Approves (<c>approve</c>, applies the ops) or rejects (<c>reject</c>) a pending proposal.</summary>
    Task<RuleProposalDecisionResultDto> DecideRuleProposal(string proposalId, string decision);

    /// <summary>Effective settings, pending count and the last run.</summary>
    Task<ConsolidationSettingsDto> GetConsolidationSettings();

    /// <summary>Validates, persists and applies a settings change.</summary>
    Task<ConsolidationSettingsUpdateResultDto> SetConsolidationSettings(ConsolidationSettingsPatchDto patch);

    /// <summary>Starts a manual run (same guards as the nightly one).</summary>
    Task<ConsolidationRunNowResultDto> RunConsolidationNow();
}
