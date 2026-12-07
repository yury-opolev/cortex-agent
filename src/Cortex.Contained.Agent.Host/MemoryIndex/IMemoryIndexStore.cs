namespace Cortex.Contained.Agent.Host.MemoryIndex;

/// <summary>Memory-index versions in the encrypted <c>messages.db</c> (implemented by <c>MessageStore</c>).</summary>
public interface IMemoryIndexStore
{
    /// <summary>The newest version (possibly an empty clear marker), or null when none was ever written.</summary>
    Task<MemoryIndexVersion?> GetLatestMemoryIndexAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Writes <paramref name="version"/> when the newest stored version is <paramref name="expectedVersion"/> (0 = none);
    /// <paramref name="version"/>.Version must be <paramref name="expectedVersion"/> + 1. False on a conflict (nothing written).
    /// Keeps the newest 7 versions and appends a content-free <c>memory_index_updated</c> event in the same transaction.
    /// </summary>
    Task<bool> TryWriteMemoryIndexAsync(MemoryIndexVersion version, int expectedVersion, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes every version and writes an empty marker (the next version number) so an in-flight build conflicts; returns
    /// how many non-marker versions were deleted. A content-free <c>memory_index_cleared</c> event is appended only when one was.
    /// </summary>
    Task<int> ClearMemoryIndexAsync(string reason, DateTimeOffset now, CancellationToken cancellationToken);
}
