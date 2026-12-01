using MemoryMcp.Core.Configuration;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Where memory_verify reads memories from.</summary>
public interface IVerifyMemorySource
{
    /// <summary>Every memory with at least one of <paramref name="messageRefs"/> among its sources.</summary>
    Task<IReadOnlyList<HygieneMemory>> CreatedFromAsync(IReadOnlyCollection<string> messageRefs, CancellationToken cancellationToken);

    /// <summary>The top <paramref name="limit"/> memories of one hybrid search (the <c>memory_search</c> engine, no reranker), best first.</summary>
    Task<IReadOnlyList<HygieneMemory>> SearchAsync(string query, int limit, CancellationToken cancellationToken);
}

/// <summary><see cref="IVerifyMemorySource"/> over memory-mcp (quarantine-aware search in production).</summary>
public sealed class MemoryVerifySource : IVerifyMemorySource
{
    private readonly IMemoryService memories;
    private readonly IHybridMemorySearch search;

    /// <summary>Creates the source.</summary>
    public MemoryVerifySource(IMemoryService memories, IHybridMemorySearch search)
    {
        this.memories = memories;
        this.search = search;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<HygieneMemory>> CreatedFromAsync(IReadOnlyCollection<string> messageRefs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messageRefs);
        if (messageRefs.Count == 0)
        {
            return [];
        }

        var ids = await this.memories.FindWithAnySourceAsync(messageRefs, cancellationToken).ConfigureAwait(false);
        var found = new List<HygieneMemory>(ids.Count);
        foreach (var id in ids)
        {
            if (await this.memories.GetAsync(id, cancellationToken).ConfigureAwait(false) is { } memory)
            {
                found.Add(new HygieneMemory(memory.MemoryId, memory.Content, memory.CreatedAt, memory.UpdatedAt, [.. memory.Sources]));
            }
        }

        return found;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<HygieneMemory>> SearchAsync(string query, int limit, CancellationToken cancellationToken)
    {
        var result = await this.search.SearchAsync(
            new HybridSearchRequest { Query = query, Mode = MemorySearchMode.Hybrid, Limit = limit },
            cancellationToken).ConfigureAwait(false);
        return [.. result.Hits.Select(h => new HygieneMemory(h.Memory.MemoryId, h.Memory.Content, h.Memory.CreatedAt, h.Memory.UpdatedAt, [.. h.Memory.Sources]))];
    }
}

/// <summary>
/// The memories related to one chunk (spec "Related memories"): first those created from the chunk (their <c>msg:</c>
/// sources point into it and that were created while the chunk's day was running, see <see cref="VerifyChunk.CreatedBefore"/>:
/// merges add today's <c>msg:</c> refs to old memories, which must not make them "from the chunk"), then the top 3 hits of one hybrid search per owner message of at least
/// <c>verifyMinQueryChars</c>, merged by best rank (ties: first seen). Owner-edited and quarantined memories are excluded,
/// and so are search hits updated after the chunk's last message (the time rule does not apply to memories created from
/// the chunk). A memory that merely cites the chunk but was created earlier (an extraction merge adds today's refs to old
/// memories) is only a search candidate and can never be judged <c>wrong</c>. At most <c>maxMemories</c>.
/// </summary>
public sealed class VerifyCandidateFinder
{
    internal const int SearchHitsPerMessage = 3;
    internal const int MaxQueryChars = 500;

    private readonly IVerifyMemorySource source;

    /// <summary>Creates the finder.</summary>
    public VerifyCandidateFinder(IVerifyMemorySource source) => this.source = source;

    /// <summary>The chunk's candidates, created-from-chunk first.</summary>
    public async Task<IReadOnlyList<VerifyCandidate>> FindAsync(VerifyChunk chunk, IReadOnlySet<string> quarantined, int maxMemories, int minQueryChars, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        ArgumentNullException.ThrowIfNull(quarantined);
        var createdFrom = await this.source.CreatedFromAsync(chunk.MessageRefs, cancellationToken).ConfigureAwait(false);

        var ranked = new Dictionary<string, (int Rank, int Seen, HygieneMemory Memory)>(StringComparer.Ordinal);
        foreach (var message in chunk.OwnerMessages)
        {
            var query = message.Content.Trim();
            if (query.Length < minQueryChars)
            {
                continue;
            }

            if (query.Length > MaxQueryChars)
            {
                query = query[..MaxQueryChars];
            }

            var hits = await this.source.SearchAsync(query, SearchHitsPerMessage, cancellationToken).ConfigureAwait(false);
            for (var rank = 0; rank < hits.Count; rank++)
            {
                var hit = hits[rank];
                if (!ranked.TryGetValue(hit.MemoryId, out var known))
                {
                    ranked[hit.MemoryId] = (rank, ranked.Count, hit);
                }
                else if (rank < known.Rank)
                {
                    ranked[hit.MemoryId] = (rank, known.Seen, known.Memory);
                }
            }
        }

        var result = new List<VerifyCandidate>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var memory in createdFrom.OrderBy(m => m.CreatedAt).ThenBy(m => m.MemoryId, StringComparer.Ordinal))
        {
            if (Eligible(memory) && CreatedInChunk(memory) && ids.Add(memory.MemoryId))
            {
                result.Add(new VerifyCandidate(memory, FromChunk: true));
            }
        }

        foreach (var entry in ranked.Values.OrderBy(e => e.Rank).ThenBy(e => e.Seen))
        {
            if (Eligible(entry.Memory) && entry.Memory.UpdatedAt <= chunk.LastMessageAt && ids.Add(entry.Memory.MemoryId))
            {
                result.Add(new VerifyCandidate(entry.Memory, FromChunk: false));
            }
        }

        return [.. result.Take(Math.Max(0, maxMemories))];

        bool CreatedInChunk(HygieneMemory memory) => memory.CreatedAt >= chunk.FirstMessageAt && memory.CreatedAt < chunk.CreatedBefore;

        bool Eligible(HygieneMemory memory) => !memory.OwnerEdited && !quarantined.Contains(memory.MemoryId);
    }
}
