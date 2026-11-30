namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>
/// When a digest's outbox row fails after its items were settled as digested (an ambiguous or sent digest that the
/// Bridge later reports undelivered), puts the items back in the queue so the next release delivers them — until their
/// own expiry, after which they are dropped as expired. Attachments were cleared when the items settled, so a re-queued
/// item is text only.
/// </summary>
public sealed partial class NotifyDigestRequeuer : IOutboxTerminalObserver
{
    private readonly INotifyQueueStore queue;
    private readonly TimeProvider time;
    private readonly ILogger<NotifyDigestRequeuer> logger;

    /// <summary>Creates the observer.</summary>
    public NotifyDigestRequeuer(INotifyQueueStore queue, TimeProvider time, ILogger<NotifyDigestRequeuer> logger)
    {
        this.queue = queue;
        this.time = time;
        this.logger = logger;
    }

    /// <inheritdoc />
    public async Task OutboxFailedAsync(string outboxId, CancellationToken cancellationToken)
    {
        try
        {
            var result = await this.queue.RequeueDigestedNotificationsAsync(outboxId, this.time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            if (result.Requeued > 0 || result.Expired > 0)
            {
                this.LogRequeued(outboxId, result.Requeued, result.Expired);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.LogRequeueFailed(ex, outboxId);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "notify: digest {DigestId} failed; {Requeued} item(s) re-queued, {Expired} expired")]
    private partial void LogRequeued(string digestId, int requeued, int expired);

    [LoggerMessage(Level = LogLevel.Warning, Message = "notify: could not re-queue the items of failed digest {DigestId}")]
    private partial void LogRequeueFailed(Exception ex, string digestId);
}
