using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR.Client;

namespace Cortex.Contained.Bridge.Hub;

/// <summary>"Proposed rule changes" calls into the agent (<see cref="IConsolidationHub"/>).</summary>
public sealed partial class HubClient
{
    /// <summary>Pending proposals (<c>pending</c>/null) or recent decisions (<c>recent</c>).</summary>
    public async Task<IReadOnlyList<RuleProposalDto>> ListRuleProposalsAsync(string? state, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<IReadOnlyList<RuleProposalDto>>(nameof(IAgentHub.ListRuleProposals), state, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Approves or rejects a proposal.</summary>
    public async Task<RuleProposalDecisionResultDto> DecideRuleProposalAsync(string proposalId, string decision, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<RuleProposalDecisionResultDto>(nameof(IAgentHub.DecideRuleProposal), proposalId, decision, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Effective nightly settings.</summary>
    public async Task<ConsolidationSettingsDto> GetConsolidationSettingsAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<ConsolidationSettingsDto>(nameof(IAgentHub.GetConsolidationSettings), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Validates, persists and applies a nightly settings change.</summary>
    public async Task<ConsolidationSettingsUpdateResultDto> SetConsolidationSettingsAsync(ConsolidationSettingsPatchDto patch, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<ConsolidationSettingsUpdateResultDto>(nameof(IAgentHub.SetConsolidationSettings), patch, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts a manual run.</summary>
    public async Task<ConsolidationRunNowResultDto> RunConsolidationNowAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<ConsolidationRunNowResultDto>(nameof(IAgentHub.RunConsolidationNow), cancellationToken).ConfigureAwait(false);
    }
}
