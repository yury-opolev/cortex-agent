using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR.Client;

namespace Cortex.Contained.Bridge.Hub;

/// <summary>The read-only memory index (<see cref="IMemoryHub.GetMemoryIndex"/>).</summary>
public sealed partial class HubClient : Cortex.Contained.Bridge.Tenants.IMemoryIndexClient
{
    /// <summary>The agent's live memory index (empty when none is built).</summary>
    public async Task<MemoryIndexViewDto> GetMemoryIndexAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<MemoryIndexViewDto>(nameof(IAgentHub.GetMemoryIndex), cancellationToken).ConfigureAwait(false);
    }
}
