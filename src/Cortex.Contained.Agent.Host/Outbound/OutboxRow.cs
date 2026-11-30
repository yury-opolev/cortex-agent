namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>One <c>Outbox</c> row (spec A2 schema, plus <see cref="AckMode"/>).</summary>
public sealed record OutboxRow
{
    /// <summary><c>ob_…</c>.</summary>
    public required string Id { get; init; }

    /// <summary>Unique send key.</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>Kind.</summary>
    public required OutboundKind Kind { get; init; }

    /// <summary>Target/storage channel.</summary>
    public required string ChannelId { get; init; }

    /// <summary>Bridge routing id.</summary>
    public string? ConversationId { get; init; }

    /// <summary>Producing turn's correlation id.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Producing run (<c>run_…</c>).</summary>
    public string? RunId { get; init; }

    /// <summary>Send operation shared by the row's <c>delivery_*</c> events (<c>op_…</c>).</summary>
    public required string OperationId { get; init; }

    /// <summary>Payload row in <c>Messages</c>; null for suppressed rows.</summary>
    public long? MessageRowId { get; init; }

    /// <summary>Serialized <see cref="OutboxExtra"/>.</summary>
    public string? ExtraJson { get; init; }

    /// <summary>SHA-256 of channel + normalized text (policy-gated kinds only).</summary>
    public string? ContentHash { get; init; }

    /// <summary><c>conversation</c> or <c>firing:{runId}</c> (policy-gated kinds only).</summary>
    public string? DedupScope { get; init; }

    /// <summary>Current state.</summary>
    public required OutboxState State { get; init; }

    /// <summary>Dispatch attempts so far.</summary>
    public int Attempts { get; init; }

    /// <summary>Earliest retry time (pending rows after a transient failure).</summary>
    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>After this a pending row fails as expired.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Error class or reason (never provider text).</summary>
    public string? LastErrorClass { get; init; }

    /// <summary>See <see cref="AckModes"/>.</summary>
    public string? AckMode { get; init; }

    /// <summary>Insert time.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Last state change.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>A compare-and-set state change of one row.</summary>
/// <param name="OutboxId">Row.</param>
/// <param name="From">Expected current state (the update matches nothing otherwise).</param>
/// <param name="To">New state; must be a legal transition.</param>
/// <param name="At">Becomes <c>UpdatedAt</c>.</param>
public sealed record OutboxTransition(string OutboxId, OutboxState From, OutboxState To, DateTimeOffset At)
{
    /// <summary>New attempt count; unchanged when null.</summary>
    public int? Attempts { get; init; }

    /// <summary>When set, the transition only applies if the row still has this attempt count (guards stale snapshots).</summary>
    public int? ExpectedAttempts { get; init; }

    /// <summary>New <c>NextAttemptAt</c> (always written; null clears it).</summary>
    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>New error class; unchanged when null.</summary>
    public string? LastErrorClass { get; init; }

    /// <summary>New ack mode; unchanged when null.</summary>
    public string? AckMode { get; init; }

    /// <summary>Also set the payload row's category to <c>Undelivered</c> in the same transaction.</summary>
    public bool MarkMessageUndelivered { get; init; }
}

/// <summary>Result of <see cref="IOutboxStore.InsertOutboxAsync"/>.</summary>
/// <param name="Row">The stored row (the existing one when the key was taken).</param>
/// <param name="Created">False when the idempotency key already existed (nothing written).</param>
public sealed record OutboxInsertResult(OutboxRow Row, bool Created);

/// <summary>Filter for policy counts; null members do not filter.</summary>
/// <param name="RunId">Only rows of this run.</param>
/// <param name="ChannelId">Only rows to this channel.</param>
public sealed record OutboxCountScope(string? RunId = null, string? ChannelId = null);
