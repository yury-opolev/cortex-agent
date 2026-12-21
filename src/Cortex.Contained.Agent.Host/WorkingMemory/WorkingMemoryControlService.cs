using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>Agent-side facade behind <c>IWorkingMemoryHub</c> (keeps <c>AgentHub</c> thin): owner view and clear.</summary>
public sealed class WorkingMemoryControlService
{
    private readonly IWorkingMemoryStore store;
    private readonly IWorkingMemoryRuntime runtime;
    private readonly Func<WorkingMemoryOptions> effective;
    private readonly TimeProvider time;
    private readonly IStorageState? storage;

    /// <summary>Creates the service.</summary>
    public WorkingMemoryControlService(
        IWorkingMemoryStore store,
        IWorkingMemoryRuntime runtime,
        Func<WorkingMemoryOptions> effective,
        TimeProvider time,
        IStorageState? storage = null)
    {
        this.store = store;
        this.runtime = runtime;
        this.effective = effective;
        this.time = time;
        this.storage = storage;
    }

    /// <summary>The latest working memory with, per thread, whether Emma currently sees it.</summary>
    public async Task<WorkingMemoryViewDto> GetAsync(CancellationToken cancellationToken)
    {
        var options = this.effective();
        if (this.storage is { CanServeWithoutWaiting: false })
        {
            return new WorkingMemoryViewDto { Available = false, MaxThreads = options.MaxThreads, ThreadTtlHours = options.ThreadTtlHours };
        }

        var latest = await this.store.GetLatestWorkingMemoryAsync(cancellationToken).ConfigureAwait(false);
        var threads = latest?.Threads ?? [];
        var shown = WorkingMemoryRenderer.Visible(threads, this.time.GetUtcNow(), options.MaxThreads, options.ThreadTtlHours)
            .Select(t => t.Id)
            .ToHashSet(StringComparer.Ordinal);
        return new WorkingMemoryViewDto
        {
            Available = true,
            Version = latest?.Version ?? 0,
            UpdatedAt = latest?.UpdatedAt,
            MaxThreads = options.MaxThreads,
            ThreadTtlHours = options.ThreadTtlHours,
            Threads = [.. threads.Select(t => new WorkingMemoryThreadDto
            {
                Id = t.Id,
                Title = t.Title,
                State = t.State,
                Channels = t.Channels,
                StartedAt = t.StartedAt,
                TouchedAt = t.TouchedAt,
                Refs = t.Refs,
                Shown = shown.Contains(t.Id),
            })],
        };
    }

    /// <summary>Deletes all versions (owner "Clear").</summary>
    public async Task<WorkingMemoryClearResultDto> ClearAsync(CancellationToken cancellationToken) =>
        new() { DeletedVersions = await this.runtime.ClearAsync("owner", cancellationToken).ConfigureAwait(false) };
}
