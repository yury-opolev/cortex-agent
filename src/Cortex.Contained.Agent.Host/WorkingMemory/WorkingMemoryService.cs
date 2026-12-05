using System.Threading.Channels;

namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>How one update ended.</summary>
public enum WorkingMemoryUpdateStatus
{
    /// <summary>Part A is off; nothing was read or written.</summary>
    Disabled,

    /// <summary>No new private exchange since the last version.</summary>
    NoExchanges,

    /// <summary>A new version was written.</summary>
    Updated,

    /// <summary>The reflector failed or its output was rejected; the previous version stays.</summary>
    Failed,

    /// <summary>Two optimistic-write conflicts in a row; the next trigger retries.</summary>
    Conflict,
}

/// <summary>
/// The working-memory updater, off the reply path: a bounded queue of content-free triggers and one consumer that takes
/// everything queued, coalesces it into one reflector call over the new private exchanges since the latest version's
/// cursors, and writes the next version optimistically (one retry on conflict). Logs carry ids and counts only.
/// </summary>
public sealed partial class WorkingMemoryService : BackgroundService, IWorkingMemoryRuntime
{
    /// <summary>Queued triggers before new ones are dropped (each update covers everything anyway).</summary>
    internal const int MaxQueuedTriggers = 256;

    /// <summary>Newest rows per table read by one update.</summary>
    internal const int MaxInputRows = 400;

    /// <summary>Poll interval of <see cref="WaitForIdleAsync"/>.</summary>
    internal static readonly TimeSpan IdlePoll = TimeSpan.FromMilliseconds(200);

    private readonly IWorkingMemoryStore store;
    private readonly IWorkingMemoryReflector reflector;
    private readonly Func<WorkingMemoryOptions> options;
    private readonly TimeProvider time;
    private readonly ILogger<WorkingMemoryService> logger;
    private readonly Channel<WorkingMemoryTrigger> queue = Channel.CreateBounded<WorkingMemoryTrigger>(
        new BoundedChannelOptions(MaxQueuedTriggers)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });

    private int pending;

    /// <summary>Creates the service.</summary>
    public WorkingMemoryService(
        IWorkingMemoryStore store,
        IWorkingMemoryReflector reflector,
        Func<WorkingMemoryOptions> options,
        TimeProvider time,
        ILogger<WorkingMemoryService> logger)
    {
        this.store = store;
        this.reflector = reflector;
        this.options = options;
        this.time = time;
        this.logger = logger;
    }

    /// <inheritdoc />
    public WorkingMemoryOptions Options => this.options();

    /// <inheritdoc />
    public bool HasPendingUpdates => Volatile.Read(ref this.pending) > 0;

    /// <inheritdoc />
    public bool IsPrivateChannel(string? channelId) => this.options().IsPrivateChannel(channelId);

    /// <inheritdoc />
    public void OnTurnCompleted(WorkingMemoryTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        var current = this.options();
        if (!current.Enabled || !current.IsPrivateChannel(trigger.ChannelId))
        {
            return;
        }

        Interlocked.Increment(ref this.pending);
        if (!this.queue.Writer.TryWrite(trigger))
        {
            Interlocked.Decrement(ref this.pending);
            this.LogQueueFull(trigger.ConversationId, trigger.CorrelationId);
            return;
        }

        this.LogEnqueued(trigger.ConversationId, trigger.CorrelationId, this.queue.Reader.Count);
    }

    /// <inheritdoc />
    public Task<int> ClearAsync(string reason, CancellationToken cancellationToken) =>
        this.store.ClearWorkingMemoryAsync(reason, this.time.GetUtcNow(), cancellationToken);

    /// <inheritdoc />
    public async Task<bool> WaitForIdleAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var started = this.time.GetTimestamp();
        while (this.HasPendingUpdates)
        {
            if (this.time.GetElapsedTime(started) >= timeout)
            {
                return false;
            }

            await Task.Delay(IdlePoll, this.time, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>One update for <paramref name="batch"/> (internal for tests; the consumer loop calls it).</summary>
    internal async Task<WorkingMemoryUpdateStatus> UpdateAsync(IReadOnlyList<WorkingMemoryTrigger> batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var current = this.options();
            if (!current.Enabled)
            {
                this.LogSkipped("disabled", batch.Count);
                return WorkingMemoryUpdateStatus.Disabled;
            }

            var started = this.time.GetTimestamp();
            var latest = await this.store.GetLatestWorkingMemoryAsync(cancellationToken).ConfigureAwait(false);
            var now = this.time.GetUtcNow();
            var rows = await this.store.ReadWorkingMemoryInputAsync(
                new WorkingMemoryInputQuery(
                    latest?.MessageCursor ?? 0,
                    latest?.EventCursor ?? 0,
                    now.AddHours(-current.ThreadTtlHours),
                    current.PrivateChannelIds,
                    MaxInputRows),
                cancellationToken).ConfigureAwait(false);
            var exchanges = WorkingMemoryExchanges.From(rows.Messages, rows.Events, rows.UnverifiedMessageIds);
            if (exchanges.Count == 0)
            {
                this.LogSkipped("no_exchanges", batch.Count);
                return WorkingMemoryUpdateStatus.NoExchanges;
            }

            var reflection = await this.reflector.ApplyAsync(latest?.Threads ?? [], exchanges, now, cancellationToken).ConfigureAwait(false);
            if (reflection.Outcome != WorkingMemoryOutcome.Updated)
            {
                this.LogKept(reflection.FailureReason ?? reflection.Outcome.ToString(), batch.Count, exchanges.Count);
                return WorkingMemoryUpdateStatus.Failed;
            }

            if (!this.options().Enabled)
            {
                this.LogSkipped("disabled", batch.Count);
                return WorkingMemoryUpdateStatus.Disabled;
            }

            var expected = latest?.Version ?? 0;
            var version = new WorkingMemoryVersion(expected + 1, reflection.Threads, rows.MessageCursor, rows.EventCursor, batch.Count, now);
            if (await this.store.TryWriteWorkingMemoryAsync(version, expected, cancellationToken).ConfigureAwait(false))
            {
                var elapsedMs = (long)this.time.GetElapsedTime(started).TotalMilliseconds;
                var droppedOps = reflection.Dropped.Values.Sum();
                this.LogUpdated(version.Version, version.Threads.Count, batch.Count, exchanges.Count, reflection.Applied, droppedOps, reflection.Expired, elapsedMs);
                return WorkingMemoryUpdateStatus.Updated;
            }

            this.LogConflict(expected, attempt + 1);
        }

        return WorkingMemoryUpdateStatus.Conflict;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reader = this.queue.Reader;
        try
        {
            while (await reader.WaitToReadAsync(stoppingToken).ConfigureAwait(false))
            {
                var batch = new List<WorkingMemoryTrigger>();
                while (reader.TryRead(out var trigger))
                {
                    batch.Add(trigger);
                }

                try
                {
                    await this.UpdateAsync(batch, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    this.LogUpdateCrashed(ex.GetType().Name, batch.Count);
                }
                finally
                {
                    Interlocked.Add(ref this.pending, -batch.Count);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown.
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "[working-memory] {ConversationId} corr={CorrelationId} enqueued (queued={Queued})")]
    private partial void LogEnqueued(string conversationId, string correlationId, int queued);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[working-memory] {ConversationId} corr={CorrelationId} queue full; trigger dropped")]
    private partial void LogQueueFull(string conversationId, string correlationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "[working-memory] updated: version={Version} threads={Threads} coalesced={Coalesced} exchanges={Exchanges} applied={Applied} dropped={Dropped} expired={Expired} ms={Ms}")]
    private partial void LogUpdated(int version, int threads, int coalesced, int exchanges, int applied, int dropped, int expired, long ms);

    [LoggerMessage(Level = LogLevel.Information, Message = "[working-memory] skipped ({Reason}): coalesced={Coalesced}")]
    private partial void LogSkipped(string reason, int coalesced);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[working-memory] previous version kept ({Reason}): coalesced={Coalesced} exchanges={Exchanges}")]
    private partial void LogKept(string reason, int coalesced, int exchanges);

    [LoggerMessage(Level = LogLevel.Information, Message = "[working-memory] write conflict (expected {ExpectedVersion}, attempt {Attempt})")]
    private partial void LogConflict(int expectedVersion, int attempt);

    [LoggerMessage(Level = LogLevel.Error, Message = "[working-memory] update failed ({ErrorType}): coalesced={Coalesced}")]
    private partial void LogUpdateCrashed(string errorType, int coalesced);
}
