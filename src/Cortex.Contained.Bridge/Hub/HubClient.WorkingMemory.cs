using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR.Client;

namespace Cortex.Contained.Bridge.Hub;

/// <summary>Working memory and experiment switches (<see cref="IWorkingMemoryHub"/>).</summary>
public sealed partial class HubClient
{
    /// <summary>The latest working memory.</summary>
    public async Task<WorkingMemoryViewDto> GetWorkingMemoryAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<WorkingMemoryViewDto>(nameof(IAgentHub.GetWorkingMemory), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes all working-memory versions.</summary>
    public async Task<WorkingMemoryClearResultDto> ClearWorkingMemoryAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<WorkingMemoryClearResultDto>(nameof(IAgentHub.ClearWorkingMemory), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The effective experiment switches.</summary>
    public async Task<ExperimentSettingsDto> GetExperimentSettingsAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<ExperimentSettingsDto>(nameof(IAgentHub.GetExperimentSettings), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Changes the experiment switches.</summary>
    public async Task<ExperimentSettingsUpdateResultDto> SetExperimentSettingsAsync(ExperimentSettingsPatchDto patch, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<ExperimentSettingsUpdateResultDto>(nameof(IAgentHub.SetExperimentSettings), patch, cancellationToken).ConfigureAwait(false);
    }
}
