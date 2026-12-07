using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.MemoryIndex;

/// <summary>
/// Agent-side facade behind <c>IMemoryHub.GetMemoryIndex</c> and the wholesale memory paths that clear the index (keeps
/// <c>AgentHub</c> thin). Clears are best effort: the memories are already gone, and the next night replaces the index.
/// </summary>
public sealed partial class MemoryIndexControlService
{
    private readonly IMemoryIndexStore store;
    private readonly TimeProvider time;
    private readonly ILogger<MemoryIndexControlService> logger;
    private readonly IStorageState? storage;

    /// <summary>Creates the service.</summary>
    public MemoryIndexControlService(IMemoryIndexStore store, TimeProvider time, ILogger<MemoryIndexControlService> logger, IStorageState? storage = null)
    {
        this.store = store;
        this.time = time;
        this.logger = logger;
        this.storage = storage;
    }

    /// <summary>The live index; empty (version 0) when nothing is built or it was cleared.</summary>
    public async Task<MemoryIndexViewDto> GetAsync(CancellationToken cancellationToken)
    {
        if (this.storage is { CanServeWithoutWaiting: false })
        {
            return new MemoryIndexViewDto { Available = false };
        }

        var latest = await this.store.GetLatestMemoryIndexAsync(cancellationToken).ConfigureAwait(false);
        return latest is null || latest.IsMarker
            ? new MemoryIndexViewDto { Available = true }
            : new MemoryIndexViewDto
            {
                Available = true,
                Version = latest.Version,
                Content = latest.Content,
                MemoryCount = latest.MemoryCount,
                BuiltAt = latest.BuiltAt,
            };
    }

    /// <summary>Clears the index for <paramref name="reason"/> (a <see cref="MemoryIndexClearReasons"/> value); returns the built versions deleted, 0 on failure.</summary>
    public async Task<int> ClearAsync(string reason, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        try
        {
            return await this.store.ClearMemoryIndexAsync(reason, this.time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var errorType = ex.GetType().Name;
            this.LogClearFailed(reason, errorType);
            return 0;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[memory-index] clear ({Reason}) failed: {ErrorType}; the next nightly build replaces the index")]
    private partial void LogClearFailed(string reason, string errorType);
}
