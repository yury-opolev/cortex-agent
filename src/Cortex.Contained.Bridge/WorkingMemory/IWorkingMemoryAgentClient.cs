using Cortex.Contained.Bridge.Hub;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Bridge.WorkingMemory;

/// <summary>The agent calls the working-memory endpoints make (a seam over <see cref="HubClient"/> for tests).</summary>
public interface IWorkingMemoryAgentClient
{
    /// <summary>Owner view.</summary>
    Task<WorkingMemoryViewDto> GetAsync(CancellationToken cancellationToken);

    /// <summary>Clear.</summary>
    Task<WorkingMemoryClearResultDto> ClearAsync(CancellationToken cancellationToken);

    /// <summary>Effective switches.</summary>
    Task<ExperimentSettingsDto> GetExperimentsAsync(CancellationToken cancellationToken);

    /// <summary>Switch change.</summary>
    Task<ExperimentSettingsUpdateResultDto> UpdateExperimentsAsync(ExperimentSettingsPatchDto patch, CancellationToken cancellationToken);
}

/// <summary>Adapts a connected <see cref="HubClient"/> to <see cref="IWorkingMemoryAgentClient"/>.</summary>
public sealed class HubWorkingMemoryAgentClient(HubClient client) : IWorkingMemoryAgentClient
{
    /// <summary>The adapter for <paramref name="client"/>, or null when it is missing or disconnected.</summary>
    public static IWorkingMemoryAgentClient? For(HubClient? client) => client is { IsConnected: true } ? new HubWorkingMemoryAgentClient(client) : null;

    /// <inheritdoc />
    public Task<WorkingMemoryViewDto> GetAsync(CancellationToken cancellationToken) => client.GetWorkingMemoryAsync(cancellationToken);

    /// <inheritdoc />
    public Task<WorkingMemoryClearResultDto> ClearAsync(CancellationToken cancellationToken) => client.ClearWorkingMemoryAsync(cancellationToken);

    /// <inheritdoc />
    public Task<ExperimentSettingsDto> GetExperimentsAsync(CancellationToken cancellationToken) => client.GetExperimentSettingsAsync(cancellationToken);

    /// <inheritdoc />
    public Task<ExperimentSettingsUpdateResultDto> UpdateExperimentsAsync(ExperimentSettingsPatchDto patch, CancellationToken cancellationToken) => client.SetExperimentSettingsAsync(patch, cancellationToken);
}
