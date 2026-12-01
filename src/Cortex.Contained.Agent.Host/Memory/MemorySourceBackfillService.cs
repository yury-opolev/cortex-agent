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
/// The chosen hit is the best-ranked indexed one (journal-tail hits are rejected: they carry no similarity); it
/// must have been found by dense search, and its own best-chunk similarity is the confidence, so a keyword-only
/// hit never matches whatever other candidates scored. Within the hit, the line most similar to the query is
/// the source (a user line on ties, or when the embedder cannot score the lines).
/// </summary>
public sealed class HistoryMemorySourceMatcher(HistoryRecallService recall, IHistoryEmbedder? embedder = null) : IMemorySourceMatcher
{
    /// <summary>Longest query sent to the history search.</summary>
    public const int MaxQueryLength = 400;

    /// <summary>Hits requested, so a journal-tail hit ranked first does not hide the best indexed one.</summary>
    private const int Candidates = 3;

    /// <inheritdoc />
    public async Task<MemorySourceMatch?> FindAsync(string query, DateTimeOffset until, CancellationToken cancellationToken)
    {
        // Quotes would turn the memory text into a phrase query.
        var text = query.Replace('"', ' ').Trim();
        if (text.Length == 0)
        {
            return null;
        }

        text = text.Length > MaxQueryLength ? text[..MaxQueryLength] : text;
        var result = await recall.SearchAsync(
            new HistorySearchRequest { Query = text, Until = until, Mode = HistorySearchMode.Hybrid, Limit = Candidates },
            cancellationToken).ConfigureAwait(false);
        if (result.Error is not null || result.Mode != HistorySearchMode.Hybrid || ChooseHit(result.Hits) is not { } hit)
        {
            return null;
        }

        var line = await this.BestLineAsync(text, hit.Lines, cancellationToken).ConfigureAwait(false);
        return line is null ? null : new MemorySourceMatch(line.MessageId, hit.DenseSimilarity!.Value);
    }

    /// <summary>The best-ranked indexed hit when dense search found it, else null (tail and keyword-only hits are rejected).</summary>
    internal static HistoryHit? ChooseHit(IReadOnlyList<HistoryHit> hits)
    {
        var hit = hits.FirstOrDefault(h => h.Source == HistoryHitSource.Indexed);
        return hit is { MatchedBy: not HistoryMatchKind.Keyword, DenseSimilarity: not null } ? hit : null;
    }

    /// <summary>The line of <paramref name="lines"/> most similar to <paramref name="query"/>.</summary>
    internal async Task<HistoryLine?> BestLineAsync(string query, IReadOnlyList<HistoryLine> lines, CancellationToken cancellationToken)
    {
        if (lines.Count == 0)
        {
            return null;
        }

        var fallback = lines.FirstOrDefault(l => l.Label == HistoryLineLabel.User) ?? lines[0];
        if (lines.Count == 1 || embedder is null || embedder.UnavailableReason is not null)
        {
            return fallback;
        }

        try
        {
            var queryVector = await embedder.EmbedQueryAsync(query, cancellationToken).ConfigureAwait(false);
            var lineVectors = await embedder.EmbedDocumentsAsync(lines.Select(l => l.Text).ToList(), cancellationToken).ConfigureAwait(false);
            return lines
                .Select((line, i) => (Line: line, Score: Cosine(queryVector, lineVectors[i])))
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Line.Label == HistoryLineLabel.User ? 0 : 1)
                .First().Line;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return fallback;
        }
    }

    private static double Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length)
        {
            return 0;
        }

        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na == 0 || nb == 0 ? 0 : dot / Math.Sqrt(na * nb);
    }
}

/// <summary>Outcome of one backfill run.</summary>
/// <param name="Scanned">Memories without sources that were searched for.</param>
/// <param name="Matched">Memories that received an <c>inferred:msg:</c> source.</param>
/// <param name="Elapsed">Duration.</param>
public sealed record MemorySourceBackfillReport(int Scanned, int Matched, TimeSpan Elapsed);

/// <summary>Lifecycle of the memory source backfill job.</summary>
public enum MemorySourceBackfillState
{
    /// <summary>No job has run since the agent started.</summary>
    Idle,

    /// <summary>A job is running.</summary>
    Running,

    /// <summary>The last job finished.</summary>
    Completed,

    /// <summary>The last job stopped on an error, or because the agent shut down (error <c>cancelled</c>).</summary>
    Failed,
}

/// <summary>Snapshot of the backfill job.</summary>
/// <param name="State">Lifecycle state.</param>
/// <param name="Total">Memories without sources found when the job started.</param>
/// <param name="Checked">Of those, how many were processed so far.</param>
/// <param name="Matched">Memories that received an inferred source so far.</param>
/// <param name="StartedAt">When the job started, or null before the first run.</param>
/// <param name="FinishedAt">When the job ended, or null while running.</param>
/// <param name="Elapsed">Running time so far (final once ended).</param>
/// <param name="Error">Exception type name of a failure, or <see cref="CancelledError"/>; never a message.</param>
public sealed record MemorySourceBackfillStatus(
    MemorySourceBackfillState State,
    int Total,
    int Checked,
    int Matched,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    TimeSpan Elapsed,
    string? Error)
{
    /// <summary>The <see cref="Error"/> of a job stopped by agent shutdown.</summary>
    public const string CancelledError = "cancelled";
}

/// <summary>
/// Backfill for memories stored before sources existed: for each memory with no sources, a hybrid
/// history search for its title and content among messages before its <c>CreatedAt</c> + 24 h; a top hit at or
/// above <see cref="Threshold"/> is stored as <c>inferred:msg:&lt;rowId&gt;</c> (likely, not recorded).
/// Idempotent: memories that already have a source are skipped, so re-running only retries the unmatched ones.
/// Logs counts only. <see cref="Start"/> runs it as a background job owned by this service (polled with
/// <see cref="GetStatus"/>) so it outlives the hub call and the page; agent shutdown cancels it and the job
/// ends <see cref="MemorySourceBackfillState.Failed"/> with error <c>cancelled</c>.
/// Driven by the Recall page (<c>POST /api/tenants/{id}/memories/source-backfill</c>).
/// </summary>
public sealed partial class MemorySourceBackfillService
{
    /// <summary>Minimum confidence (the chosen hit's own dense similarity) for a match.</summary>
    public const double Threshold = 0.6;

    /// <summary>How long after the source message a memory may have been created (extraction runs at compaction).</summary>
    public static readonly TimeSpan CreationSlack = TimeSpan.FromHours(24);

    private readonly IMemoryCreationTimes memories;
    private readonly IMemoryService memoryService;
    private readonly IMemorySourceMatcher matcher;
    private readonly MemoryConsolidationService consolidation;
    private readonly TimeProvider time;
    private readonly ILogger<MemorySourceBackfillService> logger;
    private readonly CancellationToken shutdown;
    private readonly Lock gate = new();
    private int running;
    private MemorySourceBackfillState state;
    private int total;
    private int checkedCount;
    private int matchedCount;
    private DateTimeOffset? startedAt;
    private DateTimeOffset? finishedAt;
    private long startTimestamp;
    private TimeSpan finalElapsed;
    private string? error;

    public MemorySourceBackfillService(
        IMemoryCreationTimes memories,
        IMemoryService memoryService,
        IMemorySourceMatcher matcher,
        MemoryConsolidationService consolidation,
        TimeProvider time,
        ILogger<MemorySourceBackfillService> logger,
        CancellationToken shutdown = default)
    {
        this.memories = memories;
        this.memoryService = memoryService;
        this.matcher = matcher;
        this.consolidation = consolidation;
        this.time = time;
        this.logger = logger;
        this.shutdown = shutdown;
    }

    /// <summary>The running (or last) job; lets tests await the background work.</summary>
    internal Task? CurrentJob { get; private set; }

    /// <summary>The current job's state and progress.</summary>
    public MemorySourceBackfillStatus GetStatus()
    {
        lock (this.gate)
        {
            var elapsed = this.state == MemorySourceBackfillState.Running ? this.time.GetElapsedTime(this.startTimestamp) : this.finalElapsed;
            return new MemorySourceBackfillStatus(
                this.state, this.total, this.checkedCount, this.matchedCount, this.startedAt, this.finishedAt, elapsed, this.error);
        }
    }

    /// <summary>
    /// Starts the backfill in the background and returns its status at once. A job already running is not an
    /// error: its current status is returned and no second job starts.
    /// </summary>
    public MemorySourceBackfillStatus Start()
    {
        if (!this.TryBegin())
        {
            return this.GetStatus();
        }

        this.CurrentJob = Task.Run(this.RunJobAsync);
        return this.GetStatus();
    }

    /// <summary>Runs the backfill over every memory without sources and waits for it.</summary>
    /// <exception cref="InvalidOperationException">A backfill is already running.</exception>
    public async Task<MemorySourceBackfillReport> RunAsync(CancellationToken cancellationToken)
    {
        if (!this.TryBegin())
        {
            throw new InvalidOperationException("A memory source backfill is already running.");
        }

        return await this.ExecuteAsync(cancellationToken).ConfigureAwait(false);
    }

    private bool TryBegin()
    {
        if (Interlocked.Exchange(ref this.running, 1) == 1)
        {
            return false;
        }

        lock (this.gate)
        {
            this.state = MemorySourceBackfillState.Running;
            this.total = 0;
            this.checkedCount = 0;
            this.matchedCount = 0;
            this.error = null;
            this.finishedAt = null;
            this.finalElapsed = TimeSpan.Zero;
            this.startedAt = this.time.GetUtcNow();
            this.startTimestamp = this.time.GetTimestamp();
        }

        return true;
    }

    private async Task RunJobAsync()
    {
        try
        {
            await this.ExecuteAsync(this.shutdown).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // ExecuteAsync recorded the failure in the status and the log.
        }
    }

    private async Task<MemorySourceBackfillReport> ExecuteAsync(CancellationToken cancellationToken)
    {
        try
        {
            var candidates = (await this.memories.ListCreationTimesAsync(cancellationToken).ConfigureAwait(false))
                .Where(m => m.Sources is not { Count: > 0 })
                .ToList();
            lock (this.gate)
            {
                this.total = candidates.Count;
            }

            foreach (var candidate in candidates)
            {
                var hit = await this.TryMatchAsync(candidate, cancellationToken).ConfigureAwait(false);
                lock (this.gate)
                {
                    this.checkedCount++;
                    if (hit)
                    {
                        this.matchedCount++;
                    }
                }
            }

            var status = this.Finish(MemorySourceBackfillState.Completed, null);
            this.LogBackfilled(status.Total, status.Matched, (long)status.Elapsed.TotalMilliseconds);
            return new MemorySourceBackfillReport(status.Total, status.Matched, status.Elapsed);
        }
        catch (OperationCanceledException)
        {
            var status = this.Finish(MemorySourceBackfillState.Failed, MemorySourceBackfillStatus.CancelledError);
            this.LogCancelled(status.Checked, status.Total);
            throw;
        }
        catch (Exception ex)
        {
            var status = this.Finish(MemorySourceBackfillState.Failed, ex.GetType().Name);
            this.LogFailed(ex.GetType().Name, status.Checked, status.Total);
            throw;
        }
    }

    private MemorySourceBackfillStatus Finish(MemorySourceBackfillState final, string? failure)
    {
        lock (this.gate)
        {
            this.finalElapsed = this.time.GetElapsedTime(this.startTimestamp);
            this.finishedAt = this.time.GetUtcNow();
            this.error = failure;
            this.state = final;
        }

        Volatile.Write(ref this.running, 0);
        return this.GetStatus();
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Memory source backfill failed ({ErrorKind}) after checking {Checked} of {Total} memories")]
    private partial void LogFailed(string errorKind, int @checked, int total);

    [LoggerMessage(Level = LogLevel.Information, Message = "Memory source backfill cancelled after checking {Checked} of {Total} memories")]
    private partial void LogCancelled(int @checked, int total);
}