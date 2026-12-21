using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR.Client;

namespace Cortex.Contained.Bridge.Hub;

/// <summary>Working memory (<see cref="IWorkingMemoryHub"/>).</summary>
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
}
