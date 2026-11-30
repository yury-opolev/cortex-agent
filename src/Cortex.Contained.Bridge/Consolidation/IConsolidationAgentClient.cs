using Cortex.Contained.Bridge.Hub;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Bridge.Consolidation;

/// <summary>The agent calls the consolidation endpoints make (a seam over <see cref="HubClient"/> for tests).</summary>
public interface IConsolidationAgentClient
{
    /// <summary>Proposals.</summary>
    Task<IReadOnlyList<RuleProposalDto>> ListProposalsAsync(string? state, CancellationToken cancellationToken);

    /// <summary>Approve/reject.</summary>
    Task<RuleProposalDecisionResultDto> DecideAsync(string proposalId, string decision, CancellationToken cancellationToken);

    /// <summary>Effective settings.</summary>
    Task<ConsolidationSettingsDto> GetSettingsAsync(CancellationToken cancellationToken);

    /// <summary>Settings change.</summary>
    Task<ConsolidationSettingsUpdateResultDto> UpdateSettingsAsync(ConsolidationSettingsPatchDto patch, CancellationToken cancellationToken);

    /// <summary>Manual run.</summary>
    Task<ConsolidationRunNowResultDto> RunNowAsync(CancellationToken cancellationToken);
}

/// <summary>Adapts a connected <see cref="HubClient"/> to <see cref="IConsolidationAgentClient"/>.</summary>
public sealed class HubConsolidationAgentClient(HubClient client) : IConsolidationAgentClient
{
    /// <summary>The adapter for <paramref name="client"/>, or null when it is missing or disconnected.</summary>
    public static IConsolidationAgentClient? For(HubClient? client) => client is { IsConnected: true } ? new HubConsolidationAgentClient(client) : null;

    /// <inheritdoc />
    public Task<IReadOnlyList<RuleProposalDto>> ListProposalsAsync(string? state, CancellationToken cancellationToken) => client.ListRuleProposalsAsync(state, cancellationToken);

    /// <inheritdoc />
    public Task<RuleProposalDecisionResultDto> DecideAsync(string proposalId, string decision, CancellationToken cancellationToken) => client.DecideRuleProposalAsync(proposalId, decision, cancellationToken);

    /// <inheritdoc />
    public Task<ConsolidationSettingsDto> GetSettingsAsync(CancellationToken cancellationToken) => client.GetConsolidationSettingsAsync(cancellationToken);

    /// <inheritdoc />
    public Task<ConsolidationSettingsUpdateResultDto> UpdateSettingsAsync(ConsolidationSettingsPatchDto patch, CancellationToken cancellationToken) => client.SetConsolidationSettingsAsync(patch, cancellationToken);

    /// <inheritdoc />
    public Task<ConsolidationRunNowResultDto> RunNowAsync(CancellationToken cancellationToken) => client.RunConsolidationNowAsync(cancellationToken);
}
