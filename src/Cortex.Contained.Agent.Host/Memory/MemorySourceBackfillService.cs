using Cortex.Contained.Agent.Host.History;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Memory;

/// <summary>A stored message that likely is a memory's source, with the search's confidence.</summary>
public sealed record MemorySourceMatch(long MessageId, double Confidence);

/// <summary>Finds the stored message a memory most likely came from.</summary>
public interface IMemorySourceMatcher
{
    /// <summary>The best match for <paramref name="query"/> among messages before <paramref name="until"/>, or null.</summary>
    Task<MemorySourceMatch?> FindAsync(string query, DateTimeOffset until, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IMemorySourceMatcher"/> over hybrid history search (the reranker reorders the hits when it is on).
/// The confidence is the search's best verified dense similarity, so a keyword-only search (embeddings
/// unavailable) never matches. The matched line is the hit's first user line, else its first line.
/// </summary>
public sealed class HistoryMemorySourceMatcher(HistoryRecallService recall) : IMemorySourceMatcher
{
    /// <summary>Longest query sent to the history search.</summary>
    public const int MaxQueryLength = 400;

    /// <inheritdoc />
    public async Task<MemorySourceMatch?> FindAsync(string query, DateTimeOffset until, CancellationToken cancellationToken)
    {
        // Quotes would turn the memory text into a phrase query.
        var text = query.Replace('"', ' ').Trim();
        if (text.Length == 0)
        {
            return null;
        }

        var result = await recall.SearchAsync(
            new HistorySearchRequest
            {
                Query = text.Length > MaxQueryLength ? text[..MaxQueryLength] : text,
                Until = until,
                Mode = HistorySearchMode.Hybrid,
                Limit = 1,
            },
            cancellationToken).ConfigureAwait(false);
        if (result.Error is not null || result.Mode != HistorySearchMode.Hybrid || result.Hits.Count == 0 || result.TopSimilarity is not { } confidence)
        {
            return null;
        }

        var lines = result.Hits[0].Lines;
        var line = lines.FirstOrDefault(l => l.Label == HistoryLineLabel.User) ?? (lines.Count > 0 ? lines[0] : null);
        return line is null ? null : new MemorySourceMatch(line.MessageId, confidence);
    }
}

/// <summary>Outcome of one backfill run.</summary>
/// <param name="Scanned">Memories without sources that were searched for.</param>
/// <param name="Matched">Memories that received an <c>inferred:msg:</c> source.</param>
/// <param name="Elapsed">Duration.</param>
public sealed record MemorySourceBackfillReport(int Scanned, int Matched, TimeSpan Elapsed);

/// <summary>
/// One-time backfill for memories stored before sources existed: for each memory with no sources, a hybrid
/// history search for its title and content among messages before its <c>CreatedAt</c> + 24 h; a top hit at or
/// above <see cref="Threshold"/> is stored as <c>inferred:msg:&lt;rowId&gt;</c> (likely, not recorded).
/// Idempotent: memories that already have a source are skipped, so re-running only retries the unmatched ones.
/// Logs counts only. Run from the Recall page (<c>POST /api/tenants/{id}/memories/source-backfill</c>).
/// </summary>
public sealed partial class MemorySourceBackfillService
{
    /// <summary>Minimum confidence (best dense similarity) for a match.</summary>
    public const double Threshold = 0.6;

    /// <summary>How long after the source message a memory may have been created (extraction runs at compaction).</summary>
    public static readonly TimeSpan CreationSlack = TimeSpan.FromHours(24);

    private readonly IMemoryCreationTimes memories;
    private readonly IMemoryService memoryService;
    private readonly IMemorySourceMatcher matcher;
    private readonly MemoryConsolidationService consolidation;
    private readonly TimeProvider time;
    private readonly ILogger<MemorySourceBackfillService> logger;
    private int running;

    public MemorySourceBackfillService(
        IMemoryCreationTimes memories,
        IMemoryService memoryService,
        IMemorySourceMatcher matcher,
        MemoryConsolidationService consolidation,
        TimeProvider time,
        ILogger<MemorySourceBackfillService> logger)
    {
        this.memories = memories;
        this.memoryService = memoryService;
        this.matcher = matcher;
        this.consolidation = consolidation;
        this.time = time;
        this.logger = logger;
    }

    /// <summary>Runs the backfill over every memory without sources.</summary>
    /// <exception cref="InvalidOperationException">A backfill is already running.</exception>
    public async Task<MemorySourceBackfillReport> RunAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref this.running, 1) == 1)
        {
            throw new InvalidOperationException("A memory source backfill is already running.");
        }

        try
        {
            var started = this.time.GetTimestamp();
            var candidates = (await this.memories.ListCreationTimesAsync(cancellationToken).ConfigureAwait(false))
                .Where(m => m.Sources is not { Count: > 0 })
                .ToList();
            var matched = 0;
            foreach (var candidate in candidates)
            {
                if (await this.TryMatchAsync(candidate, cancellationToken).ConfigureAwait(false))
                {
                    matched++;
                }
            }

            var report = new MemorySourceBackfillReport(candidates.Count, matched, this.time.GetElapsedTime(started));
            this.LogBackfilled(report.Scanned, report.Matched, (long)report.Elapsed.TotalMilliseconds);
            return report;
        }
        finally
        {
            Volatile.Write(ref this.running, 0);
        }
    }

    private async Task<bool> TryMatchAsync(MemoryCreationTime candidate, CancellationToken cancellationToken)
    {
        var memory = await this.memoryService.GetAsync(candidate.MemoryId, cancellationToken).ConfigureAwait(false);
        if (memory is null || memory.Sources.Count > 0)
        {
            return false;
        }

        var query = string.IsNullOrWhiteSpace(memory.Title) ? memory.Content : memory.Title + "\n" + memory.Content;
        var match = await this.matcher.FindAsync(query, memory.CreatedAt + CreationSlack, cancellationToken).ConfigureAwait(false);
        if (match is null || match.Confidence < Threshold)
        {
            return false;
        }

        await this.consolidation.AcquireConsolidationLockAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Re-read under the lock: a source recorded meanwhile wins over an inferred one.
            var current = await this.memoryService.GetAsync(candidate.MemoryId, cancellationToken).ConfigureAwait(false);
            if (current is null || current.Sources.Count > 0)
            {
                return false;
            }

            await this.memoryService.AddSourcesAsync(candidate.MemoryId, [MemorySources.Inferred(match.MessageId)], MemorySources.MaxSources, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            this.consolidation.ReleaseConsolidationLock();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Memory source backfill scanned {Scanned} memories without sources and inferred {Matched} in {ElapsedMs} ms")]
    private partial void LogBackfilled(int scanned, int matched, long elapsedMs);
}
