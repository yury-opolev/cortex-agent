namespace Cortex.Contained.Agent.Host.MemoryIndex;

/// <summary>Drops the memory index when memories were deleted (keeps the erasure and review code independent of the index service).</summary>
public interface IMemoryIndexClearer
{
    /// <summary>Clears the index for <paramref name="reason"/> (a <see cref="MemoryIndexClearReasons"/> value); best effort, returns the built versions deleted.</summary>
    Task<int> ClearAsync(string reason, CancellationToken cancellationToken);
}
