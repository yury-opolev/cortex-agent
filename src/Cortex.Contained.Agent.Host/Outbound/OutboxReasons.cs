namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>How an outbox row was acknowledged (<c>Outbox.AckMode</c>, <c>delivery_acknowledged.ackMode</c>).</summary>
public static class AckModes
{
    /// <summary>The Bridge sent <c>ReportDelivery</c> (or is expected to).</summary>
    public const string Report = "report";

    /// <summary>The proactive client result answered.</summary>
    public const string ClientResult = "client_result";

    /// <summary>The Bridge cannot report; the returned hub call is terminal.</summary>
    public const string Legacy = "legacy";
}

/// <summary>Why a send ended <c>delivery_unknown</c>.</summary>
public static class UnknownReasons
{
    /// <summary>The hub call threw.</summary>
    public const string Exception = "exception";

    /// <summary>No result/report within <c>ackTimeoutSeconds</c>.</summary>
    public const string Timeout = "timeout";

    /// <summary>The agent restarted while the row was in flight.</summary>
    public const string Restart = "restart";
}

/// <summary>Why a send was <c>delivery_suppressed</c>.</summary>
public static class SuppressReasons
{
    /// <summary>Identical content already sent in the dedup window.</summary>
    public const string Dedup = "dedup";

    /// <summary>A rate cap was reached.</summary>
    public const string Rate = "rate";

    /// <summary>The channel's circuit breaker is open.</summary>
    public const string Breaker = "breaker";

    /// <summary>The row expired before it could be sent.</summary>
    public const string Expired = "expired";
}
