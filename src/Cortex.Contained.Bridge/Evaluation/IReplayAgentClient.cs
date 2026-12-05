using Cortex.Contained.Bridge.Hub;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Bridge.Evaluation;

/// <summary>The agent calls the replay evaluation endpoints make (a seam over <see cref="HubClient"/> for tests).</summary>
public interface IReplayAgentClient
{
    Task<ReplayEvaluationDto> GetAsync(CancellationToken cancellationToken);

    Task<ReplayEvaluationDto> FindAsync(ReplayFindRequestDto request, CancellationToken cancellationToken);

    Task<ReplayCommandResultDto> ControlAsync(ReplayCommandDto command, CancellationToken cancellationToken);

    Task<ReplayPairDto> GetPairAsync(ReplayPairRequestDto request, CancellationToken cancellationToken);

    Task<ReplayEvaluationDto> ChooseAsync(ReplayChoiceDto choice, CancellationToken cancellationToken);

    Task<ReplaySimulationDto> GetSimulationAsync(ReplaySimulationRequestDto request, CancellationToken cancellationToken);
}

/// <summary>Adapts a connected <see cref="HubClient"/> to <see cref="IReplayAgentClient"/>.</summary>
public sealed class HubReplayAgentClient(HubClient client) : IReplayAgentClient
{
    /// <summary>The adapter for <paramref name="client"/>, or null when it is missing or disconnected.</summary>
    public static IReplayAgentClient? For(HubClient? client) => client is { IsConnected: true } ? new HubReplayAgentClient(client) : null;

    public Task<ReplayEvaluationDto> GetAsync(CancellationToken cancellationToken) => client.GetReplayEvaluationAsync(cancellationToken);

    public Task<ReplayEvaluationDto> FindAsync(ReplayFindRequestDto request, CancellationToken cancellationToken) => client.FindReplaySessionsAsync(request, cancellationToken);

    public Task<ReplayCommandResultDto> ControlAsync(ReplayCommandDto command, CancellationToken cancellationToken) => client.ControlReplayEvaluationAsync(command, cancellationToken);

    public Task<ReplayPairDto> GetPairAsync(ReplayPairRequestDto request, CancellationToken cancellationToken) => client.GetReplayPairAsync(request, cancellationToken);

    public Task<ReplayEvaluationDto> ChooseAsync(ReplayChoiceDto choice, CancellationToken cancellationToken) => client.SubmitReplayChoiceAsync(choice, cancellationToken);

        public Task<ReplaySimulationDto> GetSimulationAsync(ReplaySimulationRequestDto request, CancellationToken cancellationToken) => client.GetReplaySimulationAsync(request, cancellationToken);
}
