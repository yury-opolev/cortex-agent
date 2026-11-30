namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>What an outbox row carries (spec A1).</summary>
public enum OutboundKind
{
    /// <summary>Final text of a directed turn (incl. reply-rule fallback text).</summary>
    Reply,

    /// <summary>Pre-tool narration of a directed turn.</summary>
    Segment,

    /// <summary>Doom-loop, LLM/internal error, or reply-rule fallback notice.</summary>
    Notice,

    /// <summary><c>send_message</c>.</summary>
    Proactive,

    /// <summary><c>transfer_session</c> greeting.</summary>
    Greeting,

    /// <summary>Final text of a subagent-completion or coding-agent turn.</summary>
    Followup,

    /// <summary>Scheduled-task / timer operational record (<c>OnScheduledTaskComplete</c>).</summary>
    TaskRecord,

    /// <summary>One code-built digest of queued governed notifications (proactivity governance).</summary>
    Digest,
}

/// <summary>Wire names and policy classes of <see cref="OutboundKind"/>.</summary>
public static class OutboundKinds
{
    /// <summary>The persisted/event name of <paramref name="kind"/>.</summary>
    public static string ToWire(this OutboundKind kind) => kind switch
    {
        OutboundKind.Reply => "reply",
        OutboundKind.Segment => "segment",
        OutboundKind.Notice => "notice",
        OutboundKind.Proactive => "proactive",
        OutboundKind.Greeting => "greeting",
        OutboundKind.Followup => "followup",
        OutboundKind.TaskRecord => "task_record",
        OutboundKind.Digest => "digest",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>Parses a wire name written by <see cref="ToWire"/>.</summary>
    public static OutboundKind Parse(string wire) => wire switch
    {
        "reply" => OutboundKind.Reply,
        "segment" => OutboundKind.Segment,
        "notice" => OutboundKind.Notice,
        "proactive" => OutboundKind.Proactive,
        "greeting" => OutboundKind.Greeting,
        "followup" => OutboundKind.Followup,
        "task_record" => OutboundKind.TaskRecord,
        "digest" => OutboundKind.Digest,
        _ => throw new ArgumentException($"Unknown outbound kind '{wire}'.", nameof(wire)),
    };

    /// <summary>True for kinds gated by dedup, rate caps and the circuit breaker (spec A4).</summary>
    public static bool IsPolicyGated(this OutboundKind kind)
        => kind is OutboundKind.Proactive or OutboundKind.Greeting or OutboundKind.Followup;

    /// <summary>True for kinds proactivity governance applies to: <c>proactive</c> and <c>followup</c>.</summary>
    public static bool IsGoverned(this OutboundKind kind) => kind is OutboundKind.Proactive or OutboundKind.Followup;

    /// <summary>The <c>via</c> recorded on delivery events (kept for <c>DeliveryReportBuilder</c> compatibility).</summary>
    public static string Via(this OutboundKind kind)
        => kind is OutboundKind.Reply or OutboundKind.Segment or OutboundKind.Notice ? "reply" : "proactive";

    /// <summary>Kinds the Bridge acknowledges with <c>ReportDelivery</c> when it supports delivery reports.</summary>
    public static bool IsReportAcknowledged(this OutboundKind kind)
        => kind is OutboundKind.Reply or OutboundKind.Segment or OutboundKind.Notice or OutboundKind.Followup;
}
