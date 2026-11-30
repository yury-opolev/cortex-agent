namespace Cortex.Contained.Agent.Host.Hubs;

using Cortex.Contained.Contracts.Hub;

public sealed partial class AgentHub
{
    /// <inheritdoc />
    public Task ReportDelivery(DeliveryReportMessage report)
    {
        ArgumentNullException.ThrowIfNull(report);

        // Not tied to the connection's lifetime: the bookkeeping must complete even if the Bridge drops now.
        return this.deliveryReportSink?.ApplyReportAsync(report.OutboxId, report.Ok, report.ErrorKind, CancellationToken.None) ?? Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ProvideBridgeCapabilities(BridgeCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        this.bridgeClientAccessor.SetCapabilities(capabilities);
        this.LogBridgeCapabilities(capabilities.SupportsDeliveryReports);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Bridge capabilities: deliveryReports={SupportsDeliveryReports}")]
    private partial void LogBridgeCapabilities(bool supportsDeliveryReports);
}
