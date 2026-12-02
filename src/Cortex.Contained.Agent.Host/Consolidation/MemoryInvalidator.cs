using Cortex.Contained.Agent.Host.Memory;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Deletes one guarded memory.</summary>
public interface IMemoryInvalidator
{
    /// <summary>Deletes the victim (after moving its sources to the survivor); false when it changed meanwhile or is gone.</summary>
    Task<bool> InvalidateAsync(HygieneInvalidation invalidation, CancellationToken cancellationToken);
}

/// <summary>
/// Invalidation = deletion under <see cref="MemoryConsolidationService"/>'s lock (all memory writes are serialized
/// there): re-read the victim and give up if its content changed or it gained an owner edit; union its sources into
/// the survivor (memory-sources rule); delete. No copy of the text is kept anywhere.
/// </summary>
public sealed class MemoryInvalidator : IMemoryInvalidator
{
    private readonly MemoryConsolidationService consolidation;
    private readonly IMemoryService memories;

    /// <summary>Creates the invalidator.</summary>
    public MemoryInvalidator(MemoryConsolidationService consolidation, IMemoryService memories)
    {
        this.consolidation = consolidation;
        this.memories = memories;
    }

    /// <inheritdoc />
    public async Task<bool> InvalidateAsync(HygieneInvalidation invalidation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invalidation);
        var victim = invalidation.Victim;
        await this.consolidation.AcquireConsolidationLockAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await this.memories.GetAsync(victim.MemoryId, cancellationToken).ConfigureAwait(false);
            if (current is null
                || !string.Equals(current.Content, victim.Content, StringComparison.Ordinal)
                || current.UpdatedAt != victim.UpdatedAt
                || current.Sources.Any(s => s.StartsWith(MemorySources.OwnerEditPrefix, StringComparison.Ordinal)))
            {
                return false;
            }

            if (invalidation.Survivor is { } survivor)
            {
                await this.consolidation.AddSourcesAsync(survivor.MemoryId, current.Sources, cancellationToken).ConfigureAwait(false);
            }

            return await this.memories.DeleteAsync(victim.MemoryId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this.consolidation.ReleaseConsolidationLock();
        }
    }
}
