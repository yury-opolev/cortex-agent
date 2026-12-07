using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.MemoryIndex;

/// <summary>
/// The memory-index section for one prompt build: the latest stored nightly version, read on every build (a single-row
/// read with no cache, like the digest) so a clear is seen at once. Never waits for the storage key; a failure leaves the
/// section out (content-free warning).
/// </summary>
public sealed partial class MemoryIndexSection
{
    private readonly IMemoryIndexStore store;
    private readonly ILogger<MemoryIndexSection> logger;
    private readonly IStorageState? storage;

    /// <summary>Creates the section source.</summary>
    public MemoryIndexSection(IMemoryIndexStore store, ILogger<MemoryIndexSection> logger, IStorageState? storage = null)
    {
        this.store = store;
        this.logger = logger;
        this.storage = storage;
    }

    /// <summary>The rendered section (<see cref="MemoryIndexRenderer.Render"/>), or empty.</summary>
    public async Task<string> RenderAsync(CancellationToken cancellationToken)
    {
        if (this.storage is { CanServeWithoutWaiting: false })
        {
            return string.Empty;
        }

        try
        {
            var latest = await this.store.GetLatestMemoryIndexAsync(cancellationToken).ConfigureAwait(false);
            return latest is null || latest.IsMarker ? string.Empty : MemoryIndexRenderer.Render(latest.Content);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var errorType = ex.GetType().Name;
            this.LogRenderFailed(errorType);
            return string.Empty;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[memory-index] section left out: {ErrorType}")]
    private partial void LogRenderFailed(string errorType);
}
