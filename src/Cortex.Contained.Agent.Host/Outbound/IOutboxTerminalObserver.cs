namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Told when an outbox row has just moved to <see cref="OutboxState.Failed"/> (after the transition committed).</summary>
public interface IOutboxTerminalObserver
{
    /// <summary>Called once per row that failed (rejected, expired, reported undelivered); must not throw for its own bookkeeping errors.</summary>
    Task OutboxFailedAsync(string outboxId, CancellationToken cancellationToken);
}
