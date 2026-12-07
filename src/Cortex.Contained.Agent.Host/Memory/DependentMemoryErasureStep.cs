using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.MemoryIndex;

namespace Cortex.Contained.Agent.Host.Memory;

/// <summary>
/// Erasure step <see cref="ErasureSteps.DependentMemories"/>: deletes the not-kept curated memories its purge made
/// dependent — those without recorded sources inside the purge's quarantine windows, and those whose recorded
/// sources the purge removed (<see cref="ErasureTask.SourceDependentMemoryIds"/>, still quarantined) — in one
/// batch (<c>DeleteManyAsync</c>: memory rows, content files,
/// vectors and keyword rows with a single FTS optimize and WAL truncate). Only scheduled when the owner
/// chose <see cref="DependentMemoryAction.Delete"/> for that purge; re-running it is idempotent, so a
/// failure stays pending (the memories remain quarantined meanwhile) and resumes on the next maintenance tick.
/// The batch is erased in chunks under the quarantine decision lock, re-reading the kept set per chunk, so a
/// memory the owner keeps while the step runs is spared from every chunk that has not been deleted yet.
/// </summary>
public sealed class DependentMemoryErasureStep(MemoryQuarantine quarantine, IMemoryManagementService memories, IMemoryIndexClearer? memoryIndex = null) : IErasureStep
{
    /// <summary>Memories erased per <see cref="IMemoryManagementService.DeleteManyAsync"/> call.</summary>
    public const int ChunkSize = 250;

    /// <inheritdoc />
    public string Name => ErasureSteps.DependentMemories;

    /// <inheritdoc />
    public async Task<bool> RunAsync(ErasureTask task, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(task);
        var ids = await quarantine.InErasureAsync(task.Id, cancellationToken).ConfigureAwait(false);
        if (task.SourceDependentMemoryIds.Count > 0)
        {
            // Source dependents recorded by the purge, as long as they are still quarantined (not kept, no new source).
            var quarantined = await quarantine.GetQuarantinedIdsAsync(cancellationToken).ConfigureAwait(false);
            ids = ids.Concat(task.SourceDependentMemoryIds.Where(quarantined.Contains)).ToHashSet(StringComparer.Ordinal);
        }

        var deletedAny = false;
        foreach (var chunk in ids.Order(StringComparer.Ordinal).ToList().Chunk(ChunkSize))
        {
            await quarantine.WithDecisionLockAsync(
                async ct =>
                {
                    var stillQuarantined = await quarantine.WithoutKeptAsync(chunk, ct).ConfigureAwait(false);
                    if (stillQuarantined.Count > 0)
                    {
                        await memories.DeleteManyAsync(stillQuarantined, ct).ConfigureAwait(false);
                        deletedAny = true;
                    }

                    return true;
                },
                cancellationToken).ConfigureAwait(false);
        }

        // The memory index keeps topic keywords of the deleted memories; drop it (the next night rebuilds it from scratch).
        if (deletedAny && memoryIndex is not null)
        {
            await memoryIndex.ClearAsync(MemoryIndexClearReasons.HistoryPurge, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }
}
