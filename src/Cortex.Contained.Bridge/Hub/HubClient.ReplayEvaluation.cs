using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR.Client;

namespace Cortex.Contained.Bridge.Hub;

/// <summary>The replay evaluation of ambient mode in the agent (<see cref="IReplayEvaluationHub"/>).</summary>
public sealed partial class HubClient
{
    /// <summary>Status, candidates, estimate, progress, calibration progress and the report (ids and numbers only).</summary>
    public async Task<ReplayEvaluationDto> GetReplayEvaluationAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<ReplayEvaluationDto>(nameof(IAgentHub.GetReplayEvaluation), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Finds candidate sessions and keeps them in the agent for confirmation.</summary>
    public async Task<ReplayEvaluationDto> FindReplaySessionsAsync(ReplayFindRequestDto request, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<ReplayEvaluationDto>(nameof(IAgentHub.FindReplaySessions), request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Confirm, start, resume, cancel, simulate or submit the calibration.</summary>
    public async Task<ReplayCommandResultDto> ControlReplayEvaluationAsync(ReplayCommandDto command, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<ReplayCommandResultDto>(nameof(IAgentHub.ControlReplayEvaluation), command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A calibration pair or any judged pair (decrypted text: never cached or logged).</summary>
    public async Task<ReplayPairDto> GetReplayPairAsync(ReplayPairRequestDto request, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<ReplayPairDto>(nameof(IAgentHub.GetReplayPair), request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stores the owner's choice for one calibration pair.</summary>
    public async Task<ReplayEvaluationDto> SubmitReplayChoiceAsync(ReplayChoiceDto choice, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<ReplayEvaluationDto>(nameof(IAgentHub.SubmitReplayChoice), choice, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A closed-loop simulation transcript (decrypted text: never cached or logged).</summary>
    public async Task<ReplaySimulationDto> GetReplaySimulationAsync(ReplaySimulationRequestDto request, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<ReplaySimulationDto>(nameof(IAgentHub.GetReplaySimulation), request, cancellationToken).ConfigureAwait(false);
    }
}
