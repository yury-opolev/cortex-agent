using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR;

namespace Cortex.Contained.Agent.Host.Hubs;

/// <summary><see cref="IConsolidationHub"/>: the Bridge "Proposed rule changes" card and nightly settings.</summary>
public sealed partial class AgentHub
{
    /// <inheritdoc />
    public Task<IReadOnlyList<RuleProposalDto>> ListRuleProposals(string? state)
    {
        if (state is not (null or "pending" or "recent"))
        {
            throw new HubException("state must be pending or recent.");
        }

        return this.ConsolidationControl.ListProposalsAsync(state, Context.ConnectionAborted);
    }

    /// <inheritdoc />
    public Task<RuleProposalDecisionResultDto> DecideRuleProposal(string proposalId, string decision)
    {
        if (!Events.EventIds.IsProposalId(proposalId))
        {
            throw new HubException("proposalId is invalid.");
        }

        if (decision is not ("approve" or "reject"))
        {
            throw new HubException("decision must be approve or reject.");
        }

        return this.ConsolidationControl.DecideAsync(proposalId, decision, Context.ConnectionAborted);
    }

    /// <inheritdoc />
    public Task<ConsolidationSettingsDto> GetConsolidationSettings() =>
        this.ConsolidationControl.GetSettingsAsync(Context.ConnectionAborted);

    /// <inheritdoc />
    public Task<ConsolidationSettingsUpdateResultDto> SetConsolidationSettings(ConsolidationSettingsPatchDto patch)
    {
        if (patch is null)
        {
            throw new HubException("patch is required.");
        }

        return this.ConsolidationControl.UpdateSettingsAsync(patch, Context.ConnectionAborted);
    }

    /// <inheritdoc />
    public Task<ConsolidationRunNowResultDto> RunConsolidationNow() =>
        Task.FromResult(this.ConsolidationControl.RunNow());

    private Consolidation.ConsolidationControlService ConsolidationControl =>
        this.consolidationControl ?? throw new HubException("Nightly consolidation is not available on this agent.");
}
