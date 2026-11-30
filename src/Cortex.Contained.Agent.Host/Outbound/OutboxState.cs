namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Outbox row state (spec A3).</summary>
public enum OutboxState
{
    /// <summary>Written, not yet handed to the Bridge (or waiting for a retry).</summary>
    Pending,

    /// <summary>Claimed by a dispatcher; the hub call is in flight.</summary>
    Sending,

    /// <summary>The hub call returned; awaiting a Bridge report, or terminal in legacy mode.</summary>
    Sent,

    /// <summary>The Bridge confirmed the channel accepted it.</summary>
    Delivered,

    /// <summary>Definitively not delivered (rejected, permanent error, expired).</summary>
    Failed,

    /// <summary>May or may not have arrived; never retried automatically.</summary>
    Ambiguous,

    /// <summary>Refused by policy before any send (dedup, rate cap, breaker).</summary>
    Suppressed,
}

/// <summary>Wire names and the legal transitions of <see cref="OutboxState"/>.</summary>
public static class OutboxStates
{
    /// <summary>The persisted name of <paramref name="state"/>.</summary>
    public static string ToWire(this OutboxState state) => state switch
    {
        OutboxState.Pending => "pending",
        OutboxState.Sending => "sending",
        OutboxState.Sent => "sent",
        OutboxState.Delivered => "delivered",
        OutboxState.Failed => "failed",
        OutboxState.Ambiguous => "ambiguous",
        OutboxState.Suppressed => "suppressed",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>Parses a wire name written by <see cref="ToWire"/>.</summary>
    public static OutboxState Parse(string wire) => wire switch
    {
        "pending" => OutboxState.Pending,
        "sending" => OutboxState.Sending,
        "sent" => OutboxState.Sent,
        "delivered" => OutboxState.Delivered,
        "failed" => OutboxState.Failed,
        "ambiguous" => OutboxState.Ambiguous,
        "suppressed" => OutboxState.Suppressed,
        _ => throw new ArgumentException($"Unknown outbox state '{wire}'.", nameof(wire)),
    };

    /// <summary>True when <paramref name="from"/> → <paramref name="to"/> is a legal transition.</summary>
    public static bool CanTransition(OutboxState from, OutboxState to) => (from, to) switch
    {
        (OutboxState.Pending, OutboxState.Sending or OutboxState.Failed or OutboxState.Suppressed) => true,
        (OutboxState.Sending, OutboxState.Sent or OutboxState.Delivered or OutboxState.Failed or OutboxState.Ambiguous or OutboxState.Pending) => true,
        (OutboxState.Sent, OutboxState.Delivered or OutboxState.Failed or OutboxState.Ambiguous) => true,
        (OutboxState.Ambiguous, OutboxState.Delivered or OutboxState.Failed) => true,
        _ => false,
    };

    /// <summary>Throws <see cref="InvalidOperationException"/> for an illegal transition.</summary>
    public static void EnsureTransition(OutboxState from, OutboxState to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidOperationException($"Illegal outbox transition {from} -> {to}.");
        }
    }
}
