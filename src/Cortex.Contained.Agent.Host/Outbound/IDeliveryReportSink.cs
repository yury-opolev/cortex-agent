using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Receives Bridge delivery reports (implemented by <c>Outbox</c>).</summary>
public interface IDeliveryReportSink
{
    /// <summary>Settles outbox row <paramref name="outboxId"/> as delivered or failed.</summary>
    Task ApplyReportAsync(string outboxId, bool ok, DeliveryErrorKind? errorKind, CancellationToken cancellationToken);
}
