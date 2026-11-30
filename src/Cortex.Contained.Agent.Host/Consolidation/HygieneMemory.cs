using Cortex.Contained.Agent.Host.Memory;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>A memory as the hygiene step sees it (content stays in memory; never logged or put in events).</summary>
/// <param name="MemoryId">Memory id.</param>
/// <param name="Content">Memory text.</param>
/// <param name="CreatedAt">Creation time.</param>
/// <param name="UpdatedAt">Last write time.</param>
/// <param name="Sources">Source references (<see cref="MemorySources"/>).</param>
public sealed record HygieneMemory(string MemoryId, string Content, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, IReadOnlyList<string> Sources)
{
    /// <summary>True when the owner created or edited the memory in the Bridge (never invalidated).</summary>
    public bool OwnerEdited => this.Sources.Any(s => s.StartsWith(MemorySources.OwnerEditPrefix, StringComparison.Ordinal));

    /// <summary>The owner-local date of <see cref="UpdatedAt"/> (the time-bound anchor).</summary>
    public DateOnly UpdatedLocalDate(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(this.UpdatedAt, zone).DateTime);
}

/// <summary>Where the hygiene step reads memories from.</summary>
public interface IHygieneMemorySource
{
    /// <summary>Every memory.</summary>
    Task<IReadOnlyList<HygieneMemory>> ListAllAsync(CancellationToken cancellationToken);

    /// <summary>Up to <paramref name="limit"/> other memories with cosine similarity ≥ <paramref name="minScore"/>.</summary>
    Task<IReadOnlyList<HygieneMemory>> FindNeighboursAsync(HygieneMemory memory, float minScore, int limit, CancellationToken cancellationToken);
}

/// <summary><see cref="IHygieneMemorySource"/> over the memory management listing and dense similarity search.</summary>
public sealed class MemoryHygieneSource : IHygieneMemorySource
{
    private const int PageSize = 50;
    private readonly IMemoryManagementService management;
    private readonly IMemoryService memories;

    /// <summary>Creates the source.</summary>
    public MemoryHygieneSource(IMemoryManagementService management, IMemoryService memories)
    {
        this.management = management;
        this.memories = memories;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<HygieneMemory>> ListAllAsync(CancellationToken cancellationToken)
    {
        var all = new List<HygieneMemory>();
        var offset = 0;
        while (true)
        {
            var page = await this.management.ListAsync(PageSize, offset, cancellationToken).ConfigureAwait(false);
            if (page.Items.Count == 0)
            {
                break;
            }

            all.AddRange(page.Items.Select(item => new HygieneMemory(item.MemoryId, item.Content, item.CreatedAt, item.UpdatedAt, [.. item.Sources.Select(s => s.Ref)])));
            offset += page.Items.Count;
            if (offset >= page.TotalCount)
            {
                break;
            }
        }

        return all;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<HygieneMemory>> FindNeighboursAsync(HygieneMemory memory, float minScore, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(memory);
        var similar = await this.memories.FindSimilarAsync(memory.Content, limit + 1, minScore, cancellationToken).ConfigureAwait(false);
        return [.. similar
            .Where(s => !string.Equals(s.MemoryId, memory.MemoryId, StringComparison.Ordinal))
            .Take(limit)
            .Select(s => new HygieneMemory(s.MemoryId, s.Content, s.CreatedAt, s.UpdatedAt, s.Sources))];
    }
}
