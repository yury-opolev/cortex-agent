using Cortex.Contained.Agent.Host.RichPrompt;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.MemoryIndex;

/// <summary>
/// <see cref="IMemoryService"/> decorator that prunes the memory index when a memory is deleted or its (effective) title
/// changes. The index keeps topic keywords of the memories it was built from, so a deletion or title edit — by the owner
/// on the hub, by the agent's own tools, by consolidation or compaction — must not leave them behind; the deterministic
/// <see cref="IMemoryIndexPruner"/> removes just those keywords (no clear, no LLM), so the agent keeps an index during
/// the day. Registered around the real service so all callers are covered. Once the change succeeded the prune runs with
/// its own token (a 10 s timeout, never the caller's), so a cancelled caller cannot skip it and never sees an exception
/// for a delete that worked; a prune failure or timeout is logged (error type only) and swallowed. The pruner is resolved
/// lazily: it reads titles through the memory management service, which itself sits on this decorator.
/// </summary>
public sealed partial class IndexMaintainingMemoryService : IMemoryService
{
    /// <summary>How long a prune may take before it is abandoned (the next night's build replaces the index anyway).</summary>
    public static readonly TimeSpan DefaultPruneTimeout = TimeSpan.FromSeconds(10);

    private readonly IMemoryService inner;
    private readonly Func<IMemoryIndexPruner> pruner;
    private readonly ILogger<IndexMaintainingMemoryService> logger;
    private readonly TimeSpan pruneTimeout;
    private readonly RichPromptGeneration? richPrompt;

    /// <summary>Creates the decorator; <paramref name="richPrompt"/> (optional) is invalidated with every prune and every change of a shown title.</summary>
    public IndexMaintainingMemoryService(IMemoryService inner, Func<IMemoryIndexPruner> pruner, ILogger<IndexMaintainingMemoryService>? logger = null, TimeSpan? pruneTimeout = null, RichPromptGeneration? richPrompt = null)
    {
        this.richPrompt = richPrompt;
        this.inner = inner;
        this.pruner = pruner;
        this.logger = logger ?? NullLogger<IndexMaintainingMemoryService>.Instance;
        this.pruneTimeout = pruneTimeout ?? DefaultPruneTimeout;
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
        if (before is not null && result is not null)
        {
            var indexTitleChanged = !string.Equals(MemoryIndexTitles.For(before.Title, before.Content), MemoryIndexTitles.For(result.Title, result.Content), StringComparison.Ordinal);

            // The rich system prompt shows the replay's stand-in (60 characters, untrimmed), which can change on its own.
            if (indexTitleChanged || !string.Equals(RichPromptText.Title(before.Title, before.Content), RichPromptText.Title(result.Title, result.Content), StringComparison.Ordinal))
            {
                this.richPrompt?.Invalidate(RichPromptRefreshReasons.MemoryEdit);
            }

            if (indexTitleChanged)
            {
                await this.PruneAsync(MemoryIndexClearReasons.MemoryEdit).ConfigureAwait(false);
            }
        }

        return result;
    }

    // Own token: the caller's cancellation must not skip the prune of a change that already happened, and a failed or slow
    // prune must not surface as an error of the memory operation.
    private async Task PruneAsync(string reason)
    {
        using var timeout = new CancellationTokenSource(this.pruneTimeout);
        try
        {
            await this.pruner().PruneAsync(reason, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            this.LogPruneAbandoned(reason, "timeout");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var errorType = ex.GetType().Name;
            this.LogPruneAbandoned(reason, errorType);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[memory-index] prune after {Reason} abandoned: {Cause}; the next nightly build replaces the index")]
    private partial void LogPruneAbandoned(string reason, string cause);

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
            this.richPrompt?.Invalidate(RichPromptRefreshReasons.MemoryDelete);
            await this.PruneAsync(MemoryIndexClearReasons.MemoryDelete).ConfigureAwait(false);
        }

        return deleted;
    }

    /// <inheritdoc />
    public async Task<int> DeleteManyAsync(IReadOnlyCollection<string> memoryIds, CancellationToken cancellationToken = default)
    {
        var deleted = await this.inner.DeleteManyAsync(memoryIds, cancellationToken).ConfigureAwait(false);
        if (deleted > 0)
        {
            this.richPrompt?.Invalidate(RichPromptRefreshReasons.MemoryDelete);
            await this.PruneAsync(MemoryIndexClearReasons.MemoryDelete).ConfigureAwait(false);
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
