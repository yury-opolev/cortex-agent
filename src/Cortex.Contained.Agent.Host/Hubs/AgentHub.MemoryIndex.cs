using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR;

namespace Cortex.Contained.Agent.Host.Hubs;

/// <summary><see cref="IMemoryHub.GetMemoryIndex"/> (Recall page "What Emma knows about") and the index clear of the wholesale memory paths.</summary>
public sealed partial class AgentHub
{
    /// <inheritdoc />
    public Task<MemoryIndexViewDto> GetMemoryIndex() =>
        this.MemoryIndexControl.GetAsync(Context.ConnectionAborted);

    private MemoryIndex.MemoryIndexControlService MemoryIndexControl =>
        this.memoryIndex ?? throw new HubException("The memory index is not available on this agent.");

    // Deleting or replacing memories wholesale drops the topic map; the next nightly run rebuilds it.
    private async Task ClearMemoryIndexAsync(string reason)
    {
        if (this.memoryIndex is not null)
        {
            await this.memoryIndex.ClearAsync(reason, Context.ConnectionAborted).ConfigureAwait(false);
        }
    }
}
