namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>One update of the live single consumer: the exchanges it took, when it started and when it finished.</summary>
public sealed record ReplayWorkingMemoryBatch(IReadOnlyList<ReplayExchange> Exchanges, DateTimeOffset StartedAt, DateTimeOffset FinishedAt);

/// <summary>
/// Builds the working memory a decision point would have seen, without peeking at the future. The batches are
/// computed once from the whole exchange list by simulating the live single consumer: an update starts when the
/// previous one has finished and an exchange is pending (<c>start = max(previous finish, first pending completion)</c>),
/// takes every exchange completed by then and finishes the lag later (the time a background update takes). A point
/// sees exactly the batches finished by its time — never an update still running — so the batches (and the cached
/// results) do not depend on which points are asked. One <see cref="IReplayWorkingMemory.ApplyAsync"/> per batch,
/// cached per key and batch, so a resumed run and S1/S1B never update twice.
/// </summary>
public sealed class ReplayWorkingMemoryTimeline
{
    private readonly IReplayWorkingMemory memory;
    private readonly ReplayRunStore store;
    private readonly TimeSpan lag;
    private readonly ReplayTransientRetry retry;
    private readonly Dictionary<string, Cursor> cursors = new(StringComparer.Ordinal);

    internal ReplayWorkingMemoryTimeline(IReplayWorkingMemory memory, ReplayRunStore store, TimeSpan lag, ReplayTransientRetry? retry = null)
    {
        this.memory = memory;
        this.store = store;
        this.lag = lag;
        this.retry = retry ?? ReplayTransientRetry.None;
    }

    /// <summary>Updates made by this instance (not cached ones).</summary>
    public int Updates { get; private set; }

    /// <param name="key">Session and state key (<c>sessionId|S1</c>); points of one key must be asked in time order.</param>
    /// <param name="exchanges">Every private exchange from the lookback start to the session end, ordered by completion; the same list for every call of one key.</param>
    public async Task<ReplayWorkingMemoryState> StateAtAsync(string key, IReadOnlyList<ReplayExchange> exchanges, DateTimeOffset at, ReplayWorkingMemoryProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exchanges);
        if (!this.cursors.TryGetValue(key, out var cursor))
        {
            cursor = new Cursor(Batches(exchanges, this.lag));
            this.cursors[key] = cursor;
        }

        while (cursor.Applied < cursor.Batches.Count && cursor.Batches[cursor.Applied].FinishedAt <= at)
        {
            var batch = cursor.Batches[cursor.Applied];
            var input = cursor.Carried.Count == 0 ? batch.Exchanges : [.. cursor.Carried, .. batch.Exchanges];
            var cacheKey = key + "|" + batch.Exchanges[^1].Refs[^1];
            var next = this.store.Read<ReplayWorkingMemoryState>(ReplayKinds.WorkingMemory, cacheKey);
            if (next is null)
            {
                // A provider failure or timeout is not a result: it is retried; when every retry failed the run stops
                // (resumable) so Resume retries this update. Nothing is cached.
                var previous = cursor.State;
                next = await this.retry.RunAsync("working-memory update", async ct =>
                {
                    var applied = await this.memory.ApplyAsync(previous, input, batch.FinishedAt, profile, ct).ConfigureAwait(false);
                    return applied.LastFailure is "llm_error" or "timeout"
                        ? throw new ReplayTransientFailureException($"A working-memory update failed ({applied.LastFailure}) after {input.Count} turns: the run stopped; resume to retry it.") { StatusLabel = applied.FailureStatus }
                        : applied;
                }, cancellationToken).ConfigureAwait(false);

                this.store.Write(ReplayKinds.WorkingMemory, cacheKey, next);
                this.Updates++;
            }

            // Like live, where an update that kept the previous version leaves its rows unread: those turns are input of the next update.
            cursor.Carried = next.LastFailure is null ? [] : input;
            cursor.State = next;
            cursor.Applied++;
        }

        return cursor.State;
    }

    /// <summary>The updates of the single live consumer over <paramref name="exchanges"/> (ordered by completion).</summary>
    public static IReadOnlyList<ReplayWorkingMemoryBatch> Batches(IReadOnlyList<ReplayExchange> exchanges, TimeSpan lag)
    {
        ArgumentNullException.ThrowIfNull(exchanges);
        var batches = new List<ReplayWorkingMemoryBatch>();
        var finished = DateTimeOffset.MinValue;
        var next = 0;
        while (next < exchanges.Count)
        {
            var start = exchanges[next].CompletedAt > finished ? exchanges[next].CompletedAt : finished;
            var taken = exchanges.Skip(next).TakeWhile(e => e.CompletedAt <= start).ToList();
            finished = start + lag;
            batches.Add(new ReplayWorkingMemoryBatch(taken, start, finished));
            next += taken.Count;
        }

        return batches;
    }

    private sealed class Cursor
    {
        public Cursor(IReadOnlyList<ReplayWorkingMemoryBatch> batches)
        {
            this.Batches = batches;
        }

        public IReadOnlyList<ReplayWorkingMemoryBatch> Batches { get; }

        public ReplayWorkingMemoryState State { get; set; } = ReplayWorkingMemoryState.Empty;

        public int Applied { get; set; }

        public IReadOnlyList<ReplayExchange> Carried { get; set; } = [];
    }
}
