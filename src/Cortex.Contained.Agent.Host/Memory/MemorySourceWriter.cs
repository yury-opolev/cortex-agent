using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Memory;

/// <summary>Adds sources to a stored memory honouring <see cref="MemorySources.Merge"/>'s kind-aware cap.</summary>
public static class MemorySourceWriter
{
    /// <summary>
    /// Adds <paramref name="added"/> to memory <paramref name="memoryId"/>'s sources. While the union fits under
    /// <see cref="MemorySources.MaxSources"/> this is the store's atomic add; when it would overflow, the memory-mcp
    /// cap would drop the oldest reference whatever its kind, so the list is replaced with the kind-aware
    /// <see cref="MemorySources.Merge"/> instead (a sources-only update: no re-embedding, <c>UpdatedAt</c> untouched;
    /// read-then-write, so a concurrent addition in that instant could be lost). False when there is nothing to
    /// add or the memory does not exist.
    /// </summary>
    public static async Task<bool> AddSourcesKindAwareAsync(this IMemoryService memories, string memoryId, IReadOnlyList<string> added, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(memories);
        ArgumentNullException.ThrowIfNull(added);
        if (added.Count == 0)
        {
            return false;
        }

        var existing = (await memories.GetAsync(memoryId, cancellationToken).ConfigureAwait(false))?.Sources;
        if (existing is not null && existing.Concat(added).Distinct(StringComparer.Ordinal).Count() > MemorySources.MaxSources)
        {
            var merged = MemorySources.Merge(existing, added);
            return await memories.UpdateAsync(memoryId, null, null, null, merged, cancellationToken).ConfigureAwait(false) is not null;
        }

        return await memories.AddSourcesAsync(memoryId, added, MemorySources.MaxSources, cancellationToken).ConfigureAwait(false);
    }
}
