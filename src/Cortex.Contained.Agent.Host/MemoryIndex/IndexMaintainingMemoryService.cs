using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.MemoryIndex;

/// <summary>
/// <see cref="IMemoryService"/> decorator that prunes the memory index when a memory is deleted or its (effective) title
/// changes. The index keeps topic keywords of the memories it was built from, so a deletion or title edit — by the owner
/// on the hub, by the agent's own tools, by consolidation or compaction — must not leave them behind; the deterministic
/// <see cref="IMemoryIndexPruner"/> removes just those keywords (no clear, no LLM), so the agent keeps an index during
/// the day. Registered around the real service so all callers are covered; the prune runs after the change succeeded and
/// never fails it (the pruner logs and swallows its own failures). The pruner is resolved lazily: it reads titles through
/// the memory management service, which itself sits on this decorator.
/// </summary>
public sealed class IndexMaintainingMemoryService : IMemoryService
{
    private readonly IMemoryService inner;
    private readonly Func<IMemoryIndexPruner> pruner;

    /// <summary>Creates the decorator.</summary>
    public IndexMaintainingMemoryService(IMemoryService inner, Func<IMemoryIndexPruner> pruner)
    {
        this.inner = inner;
        this.pruner = pruner;
    }

    /// <inheritdoc />
    public Task<IngestResult> IngestAsync(string content, string? title = null, List<string>? tags = null, bool force = false, CancellationToken cancellationToken = default) =>
        this.inner.IngestAsync(content, title, tags, force, cancellationToken);

    /// <inheritdoc />
    public Task<IngestResult> IngestAsync(string content, string? title, List<string>? tags, bool force, IReadOnlyList<string>? sources, CancellationToken cancellationToken = default) =>
        this.inner.IngestAsync(content, title, tags, force, sources, cancellationToken);

    /// <inheritdoc />
    public Task<MemoryResult?> GetAsync(string memoryId, CancellationToken cancellationToken = default) =>
        this.inner.GetAsync(memoryId, cancellationToken);

    /// <inheritdoc />
    public Task<MemoryResult?> UpdateAsync(string memoryId, string? content = null, string? title = null, List<string>? tags = null, CancellationToken cancellationToken = default) =>
        this.UpdateAsync(memoryId, content, title, tags, sources: null, cancellationToken);

    /// <inheritdoc />
    public async Task<MemoryResult?> UpdateAsync(string memoryId, string? content, string? title, List<string>? tags, IReadOnlyList<string>? sources, CancellationToken cancellationToken = default)
    {
        // Only a content or title change can change the title the index sees (an untitled memory's stand-in title is its content).
        var before = content is null && title is null
            ? null
            : await this.inner.GetAsync(memoryId, cancellationToken).ConfigureAwait(false);
        var result = await this.inner.UpdateAsync(memoryId, content, title, tags, sources, cancellationToken).ConfigureAwait(false);
        if (before is not null && result is not null
            && !string.Equals(MemoryIndexTitles.For(before.Title, before.Content), MemoryIndexTitles.For(result.Title, result.Content), StringComparison.Ordinal))
        {
            await this.pruner().PruneAsync(MemoryIndexClearReasons.MemoryEdit, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> FindWithAnySourceAsync(IReadOnlyCollection<string> sources, CancellationToken cancellationToken = default) =>
        this.inner.FindWithAnySourceAsync(sources, cancellationToken);

    /// <inheritdoc />
    public Task<bool> AddSourcesAsync(string memoryId, IReadOnlyCollection<string> sources, int maxCount, IReadOnlyCollection<string>? evictFirstPrefixes, CancellationToken cancellationToken = default) =>
        this.inner.AddSourcesAsync(memoryId, sources, maxCount, evictFirstPrefixes, cancellationToken);

    /// <inheritdoc />
    public Task<bool> RemoveSourcesAsync(string memoryId, IReadOnlyCollection<string> sources, CancellationToken cancellationToken = default) =>
        this.inner.RemoveSourcesAsync(memoryId, sources, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string memoryId, CancellationToken cancellationToken = default)
    {
        var deleted = await this.inner.DeleteAsync(memoryId, cancellationToken).ConfigureAwait(false);
        if (deleted)
        {
            await this.pruner().PruneAsync(MemoryIndexClearReasons.MemoryDelete, cancellationToken).ConfigureAwait(false);
        }

        return deleted;
    }

    /// <inheritdoc />
    public async Task<int> DeleteManyAsync(IReadOnlyCollection<string> memoryIds, CancellationToken cancellationToken = default)
    {
        var deleted = await this.inner.DeleteManyAsync(memoryIds, cancellationToken).ConfigureAwait(false);
        if (deleted > 0)
        {
            await this.pruner().PruneAsync(MemoryIndexClearReasons.MemoryDelete, cancellationToken).ConfigureAwait(false);
        }

        return deleted;
    }

    /// <inheritdoc />
    public Task<List<SearchResult>> SearchAsync(string query, int limit = 5, float? minScore = null, List<string>? tags = null, CancellationToken cancellationToken = default) =>
        this.inner.SearchAsync(query, limit, minScore, tags, cancellationToken);

    /// <inheritdoc />
    public Task<List<SearchResult>> FindSimilarAsync(string text, int limit, float minScore, CancellationToken cancellationToken = default) =>
        this.inner.FindSimilarAsync(text, limit, minScore, cancellationToken);

    /// <inheritdoc />
    public Task<List<SearchResult>> FindSimilarAsync(float[] vector, int limit, float minScore, CancellationToken cancellationToken = default) =>
        this.inner.FindSimilarAsync(vector, limit, minScore, cancellationToken);
}
