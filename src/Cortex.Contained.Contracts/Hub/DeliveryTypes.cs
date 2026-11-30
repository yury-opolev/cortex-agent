namespace Cortex.Contained.Contracts.Hub;

/// <summary>Why the Bridge could not deliver an outbound message.</summary>
public enum DeliveryErrorKind
{
    /// <summary>Not classified (older Bridge).</summary>
    None = 0,

    /// <summary>Try again later; nothing was sent (channel reconnecting, platform rate limit).</summary>
    Transient = 1,

    /// <summary>The target channel does not exist.</summary>
    NotFound = 2,

    /// <summary>Permanently rejected; retrying will not help.</summary>
    Rejected = 3,
}

/// <summary>Bridge → agent: the channel outcome of a reply/segment/notice/follow-up carrying an <c>OutboxId</c>.</summary>
public sealed record DeliveryReportMessage
{
    /// <summary>The agent's outbox row id.</summary>
    public required string OutboxId { get; init; }

    /// <summary>The channel accepted it (finalize/send returned without error).</summary>
    public bool Ok { get; init; }

    /// <summary>Failure class when <see cref="Ok"/> is false.</summary>
    public DeliveryErrorKind? ErrorKind { get; init; }
}

/// <summary>What the connected Bridge supports; pushed on every connect (additive handshake).</summary>
public sealed record BridgeCapabilities
{
    /// <summary>The Bridge sends <see cref="DeliveryReportMessage"/> after delivering an outbox message.</summary>
    public bool SupportsDeliveryReports { get; init; }
}
