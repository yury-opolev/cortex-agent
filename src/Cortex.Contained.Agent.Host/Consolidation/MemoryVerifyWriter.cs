using Cortex.Contained.Agent.Host.Memory;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>A content update memory_verify wants to make.</summary>
/// <param name="Seen">The memory as the judge saw it.</param>
/// <param name="NewText">The guarded replacement content.</param>
/// <param name="Refs">The citing owner <c>msg:</c> refs (added as sources).</param>
public sealed record VerifyUpdate(HygieneMemory Seen, string NewText, IReadOnlyList<string> Refs);

/// <summary>How a memory_verify write ended.</summary>
public enum VerifyWriteOutcome
{
    /// <summary>Written.</summary>
    Applied,

    /// <summary>Skipped (guard 6): the memory changed, gained an owner edit, was quarantined or is gone.</summary>
    Stale,
}

/// <summary>Applies memory_verify changes.</summary>
public interface IMemoryVerifyWriter
{
    /// <summary>Replaces the content (id, title and tags kept) and adds the refs as sources, unless stale.</summary>
    Task<VerifyWriteOutcome> UpdateAsync(VerifyUpdate update, CancellationToken cancellationToken);

    /// <summary>Deletes the memory through <see cref="IMemoryInvalidator"/> (reason <see cref="HygieneReasons.Unsupported"/>), unless stale.</summary>
    Task<VerifyWriteOutcome> InvalidateAsync(HygieneMemory seen, CancellationToken cancellationToken);
}

/// <summary>
/// memory_verify writes. An update runs under <see cref="MemoryConsolidationService"/>'s lock (all memory writes are
/// serialized there): re-read, give up if the content or <c>UpdatedAt</c> changed, an owner edit appeared or the memory
/// was quarantined; then replace the content (memory-mcp re-embeds it) and add the citing refs as sources (<c>ev_</c>
/// evicted first). Not marked owner-edited. An invalidation re-reads the same way, then uses the hygiene
/// <see cref="IMemoryInvalidator"/>, which re-checks content and owner edits under the lock.
/// </summary>
public sealed class MemoryVerifyWriter : IMemoryVerifyWriter
{
    private readonly MemoryConsolidationService consolidation;
    private readonly IMemoryService memories;
    private readonly IMemoryInvalidator invalidator;
    private readonly Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined;

    /// <summary>Creates the writer.</summary>
    public MemoryVerifyWriter(
        MemoryConsolidationService consolidation,
        IMemoryService memories,
        IMemoryInvalidator invalidator,
        Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined)
    {
        this.consolidation = consolidation;
        this.memories = memories;
        this.invalidator = invalidator;
        this.quarantined = quarantined;
    }

    /// <inheritdoc />
    public async Task<VerifyWriteOutcome> UpdateAsync(VerifyUpdate update, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        await this.consolidation.AcquireConsolidationLockAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await this.IsUnchangedAsync(update.Seen, cancellationToken).ConfigureAwait(false))
            {
                return VerifyWriteOutcome.Stale;
            }

            var memoryId = update.Seen.MemoryId;
            if (await this.memories.UpdateAsync(memoryId, update.NewText, null, null, null, cancellationToken).ConfigureAwait(false) is null)
            {
                return VerifyWriteOutcome.Stale;
            }

            await this.consolidation.AddSourcesAsync(memoryId, update.Refs, cancellationToken).ConfigureAwait(false);
            return VerifyWriteOutcome.Applied;
        }
        finally
        {
            this.consolidation.ReleaseConsolidationLock();
        }
    }

    /// <inheritdoc />
    public async Task<VerifyWriteOutcome> InvalidateAsync(HygieneMemory seen, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(seen);
        if (!await this.IsUnchangedAsync(seen, cancellationToken).ConfigureAwait(false))
        {
            return VerifyWriteOutcome.Stale;
        }

        var deleted = await this.invalidator.InvalidateAsync(new HygieneInvalidation(seen, HygieneReasons.Unsupported, null), cancellationToken).ConfigureAwait(false);
        return deleted ? VerifyWriteOutcome.Applied : VerifyWriteOutcome.Stale;
    }

    private async Task<bool> IsUnchangedAsync(HygieneMemory seen, CancellationToken cancellationToken)
    {
        var current = await this.memories.GetAsync(seen.MemoryId, cancellationToken).ConfigureAwait(false);
        if (current is null
            || !string.Equals(current.Content, seen.Content, StringComparison.Ordinal)
            || current.UpdatedAt != seen.UpdatedAt
            || current.Sources.Any(s => s.StartsWith(MemorySources.OwnerEditPrefix, StringComparison.Ordinal)))
        {
            return false;
        }

        var quarantinedIds = await this.quarantined(cancellationToken).ConfigureAwait(false);
        return !quarantinedIds.Contains(seen.MemoryId);
    }
}
