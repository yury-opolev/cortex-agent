namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>
/// Builds the working memory a decision point would have seen, without peeking at the future: only exchanges that
/// completed at least the update lag before the point (the time a background update takes), from every private
/// channel, in time order. Like the live single consumer, an update takes the next exchange plus every later one that
/// completed while it would still be running (within the lag) — one <see cref="IReplayWorkingMemory.ApplyAsync"/> per
/// update. Results are cached per key and last exchange, so a resumed run and S1/S1B never update twice.
/// </summary>
public sealed class ReplayWorkingMemoryTimeline
{
    private readonly IReplayWorkingMemory memory;
    private readonly ReplayRunStore store;
    private readonly TimeSpan lag;
    private readonly Dictionary<string, Cursor> cursors = new(StringComparer.Ordinal);

    public ReplayWorkingMemoryTimeline(IReplayWorkingMemory memory, ReplayRunStore store, TimeSpan lag)
    {
        this.memory = memory;
        this.store = store;
        this.lag = lag;
    }

    /// <summary>Updates made by this instance (not cached ones).</summary>
    public int Updates { get; private set; }

    /// <param name="key">Session and state key (<c>sessionId|S1</c>); points of one key must be asked in time order.</param>
    /// <param name="exchanges">Every private exchange from the lookback start to the session end, ordered by completion.</param>
    public async Task<ReplayWorkingMemoryState> StateAtAsync(string key, IReadOnlyList<ReplayExchange> exchanges, DateTimeOffset at, ReplayWorkingMemoryProfile profile, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exchanges);
        if (!this.cursors.TryGetValue(key, out var cursor))
        {
            cursor = new Cursor();
            this.cursors[key] = cursor;
        }

        var visible = Visible(exchanges, at, this.lag);
        while (cursor.Applied < visible.Count)
        {
            var batch = NextBatch(visible, cursor.Applied, this.lag);
            var last = batch[^1];
            var cacheKey = key + "|" + last.Refs[^1];
            var next = this.store.Read<ReplayWorkingMemoryState>(ReplayKinds.WorkingMemory, cacheKey);
            if (next is null)
            {
                next = await this.memory.ApplyAsync(cursor.State, batch, last.CompletedAt, profile, cancellationToken).ConfigureAwait(false);
                this.store.Write(ReplayKinds.WorkingMemory, cacheKey, next);
                this.Updates++;
            }

            cursor.State = next;
            cursor.Applied += batch.Count;
        }

        return cursor.State;
    }

    /// <summary>The exchanges whose update had finished by <paramref name="at"/> (a prefix: the list is ordered by completion).</summary>
    public static IReadOnlyList<ReplayExchange> Visible(IReadOnlyList<ReplayExchange> exchanges, DateTimeOffset at, TimeSpan lag) =>
        [.. exchanges.Where(e => e.CompletedAt + lag <= at)];

    /// <summary>One coalesced update: the exchange at <paramref name="start"/> and those completed within the lag after it.</summary>
    public static IReadOnlyList<ReplayExchange> NextBatch(IReadOnlyList<ReplayExchange> visible, int start, TimeSpan lag)
    {
        ArgumentNullException.ThrowIfNull(visible);
        var first = visible[start];
        return [.. visible.Skip(start).TakeWhile(e => e.CompletedAt <= first.CompletedAt + lag)];
    }

    private sealed class Cursor
    {
        public ReplayWorkingMemoryState State { get; set; } = ReplayWorkingMemoryState.Empty;

        public int Applied { get; set; }
    }
}
