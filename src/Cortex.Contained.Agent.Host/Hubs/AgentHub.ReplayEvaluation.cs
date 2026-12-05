using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR;

namespace Cortex.Contained.Agent.Host.Hubs;

/// <summary><see cref="IReplayEvaluationHub"/>: the replay evaluation of ambient mode.</summary>
public sealed partial class AgentHub
{
    /// <inheritdoc />
    public Task<ReplayEvaluationDto> GetReplayEvaluation() => Task.FromResult(Unlocked(() => this.Replay.Status()));

    /// <inheritdoc />
    public async Task<ReplayEvaluationDto> FindReplaySessions(ReplayFindRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        try
        {
            return await this.Replay.FindAsync(request, this.Context.ConnectionAborted).ConfigureAwait(false);
        }
        catch (StorageLockedException)
        {
            throw new HubException("The storage key has not arrived from the Bridge yet.");
        }
    }

    /// <inheritdoc />
    public async Task<ReplayCommandResultDto> ControlReplayEvaluation(ReplayCommandDto command)
    {
        ArgumentNullException.ThrowIfNull(command);
        try
        {
            return await this.Replay.ControlAsync(command, this.Context.ConnectionAborted).ConfigureAwait(false);
        }
        catch (StorageLockedException)
        {
            throw new HubException("The storage key has not arrived from the Bridge yet.");
        }
    }

    /// <inheritdoc />
    public Task<ReplayPairDto> GetReplayPair(ReplayPairRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.FromResult(Unlocked(() => this.Replay.Pair(request)));
    }

    /// <inheritdoc />
    public Task<ReplayEvaluationDto> SubmitReplayChoice(ReplayChoiceDto choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        try
        {
            return Task.FromResult(Unlocked(() => this.Replay.Choose(choice)));
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new HubException(ex.Message.Split(" (Parameter", StringSplitOptions.None)[0]);
        }
        catch (InvalidOperationException ex)
        {
            throw new HubException(ex.Message);
        }
    }

    /// <inheritdoc />
    public Task<ReplaySimulationDto> GetReplaySimulation(ReplaySimulationRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.FromResult(Unlocked(() => this.Replay.Simulation(request)));
    }

    private Evaluation.Replay.ReplayEvaluationApi Replay =>
        this.replayEvaluation ?? throw new HubException("The replay evaluation is not available on this agent.");
}
