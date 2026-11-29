namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Hands one envelope to the Bridge.</summary>
public interface IOutboundTransport
{
    /// <summary>A Bridge is connected now.</summary>
    bool IsConnected { get; }

    /// <summary>The connected Bridge sends <c>ReportDelivery</c> (Part C); false = legacy.</summary>
    bool SupportsDeliveryReports { get; }

    /// <summary>Sends; never throws for transport failures.</summary>
    Task<TransportOutcome> SendAsync(OutboxEnvelope envelope, CancellationToken cancellationToken);
}

/// <summary>Everything the transport needs for one send.</summary>
/// <param name="OutboxId">Row id (null in passthrough mode).</param>
/// <param name="Kind">Kind.</param>
/// <param name="ChannelId">Target channel.</param>
/// <param name="ConversationId">Bridge routing id.</param>
/// <param name="CorrelationId">Turn correlation id.</param>
/// <param name="Text">Text to send.</param>
/// <param name="Extra">Transport details.</param>
public sealed record OutboxEnvelope(
    string? OutboxId,
    OutboundKind Kind,
    string ChannelId,
    string? ConversationId,
    string? CorrelationId,
    string Text,
    OutboxExtra Extra)
{
    /// <summary>Raw provider error text for <c>OnError.Detail</c> (never persisted).</summary>
    public string? ErrorDetail { get; init; }
}

/// <summary>Transport-level result.</summary>
public enum TransportResult
{
    /// <summary>No Bridge connection; nothing was sent.</summary>
    NotConnected,

    /// <summary>The hub call returned (no delivery answer).</summary>
    Sent,

    /// <summary>The Bridge reported the channel accepted it (proactive client result).</summary>
    Delivered,

    /// <summary>The Bridge said "try again later"; nothing was sent.</summary>
    Transient,

    /// <summary>The Bridge rejected it permanently.</summary>
    Rejected,

    /// <summary>The target channel does not exist.</summary>
    NotFound,

    /// <summary>Exception or timeout: it may have arrived.</summary>
    Ambiguous,
}

/// <summary>Outcome of <see cref="IOutboundTransport.SendAsync"/>.</summary>
/// <param name="Result">Result class.</param>
public sealed record TransportOutcome(TransportResult Result)
{
    /// <summary>The "not connected" outcome.</summary>
    public static TransportOutcome NotConnected { get; } = new(TransportResult.NotConnected) { ErrorClass = "not_connected" };

    /// <summary>Bridge conversation id (proactive).</summary>
    public string? ConversationId { get; init; }

    /// <summary>Exception type name or error kind (never provider text).</summary>
    public string? ErrorClass { get; init; }

    /// <summary>Truncated reason for agent-facing tool results only (never persisted).</summary>
    public string? Reason { get; init; }
}
