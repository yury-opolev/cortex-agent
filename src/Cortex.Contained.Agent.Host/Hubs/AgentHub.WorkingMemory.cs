using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR;

namespace Cortex.Contained.Agent.Host.Hubs;

/// <summary><see cref="IWorkingMemoryHub"/>: the Bridge "On Emma's mind" card.</summary>
public sealed partial class AgentHub
{
    /// <inheritdoc />
    public Task<WorkingMemoryViewDto> GetWorkingMemory() =>
        this.WorkingMemoryControl.GetAsync(Context.ConnectionAborted);

    /// <inheritdoc />
    public Task<WorkingMemoryClearResultDto> ClearWorkingMemory() =>
        this.WorkingMemoryControl.ClearAsync(Context.ConnectionAborted);

    private WorkingMemory.WorkingMemoryControlService WorkingMemoryControl =>
        this.workingMemoryControl ?? throw new HubException("Working memory is not available on this agent.");
}
