namespace Cortex.Contained.Contracts.Hub;

/// <summary>
/// Outbound-delivery acknowledgement methods exposed by the agent (Bridge → agent). Part of the composed
/// <see cref="IAgentHub"/> surface.
/// </summary>
public interface IDeliveryHub
{
    /// <summary>The Bridge reports the channel outcome of an outbox message. Fire-and-forget from the Bridge.</summary>
    Task ReportDelivery(DeliveryReportMessage report);

    /// <summary>The Bridge advertises its capabilities after connecting.</summary>
    Task ProvideBridgeCapabilities(BridgeCapabilities capabilities);
}
