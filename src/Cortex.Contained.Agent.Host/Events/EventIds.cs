using System.Buffers;

namespace Cortex.Contained.Agent.Host.Events;

/// <summary>
/// Identifiers for the event log: evidence IDs (<c>ev_</c>), runs (<c>run_</c>) and send
/// operations (<c>op_</c>). Each is a prefix plus a UUIDv7 (millisecond time prefix) in 32
/// lowercase hex characters.
/// </summary>
public static class EventIds
{
    /// <summary>Prefix of an event (evidence) ID.</summary>
    public const string EventPrefix = "ev_";

    /// <summary>Prefix of a run ID.</summary>
    public const string RunPrefix = "run_";

    /// <summary>Prefix of a send-operation ID.</summary>
    public const string OperationPrefix = "op_";

    /// <summary>Prefix of an outbox row ID.</summary>
    public const string OutboxPrefix = "ob_";

    /// <summary>Prefix of a notification queue item ID.</summary>
    public const string QueuePrefix = "nq_";

    /// <summary>Prefix of a mute rule ID.</summary>
    public const string MuteRulePrefix = "mr_";

    /// <summary>Prefix of a rule proposal ID.</summary>
    public const string ProposalPrefix = "rp_";

    /// <summary>Prefix of a review lesson ID.</summary>
    public const string LessonPrefix = "rl_";

    private static readonly SearchValues<char> hex = SearchValues.Create("0123456789abcdef");

    /// <summary>A new event (evidence) ID.</summary>
    public static string NewEventId() => EventPrefix + Next();

    /// <summary>A new run ID.</summary>
    public static string NewRunId() => RunPrefix + Next();

    /// <summary>A new send-operation ID.</summary>
    public static string NewOperationId() => OperationPrefix + Next();

    /// <summary>A new outbox row ID.</summary>
    public static string NewOutboxId() => OutboxPrefix + Next();

    /// <summary>A new notification queue item ID.</summary>
    public static string NewQueueId() => QueuePrefix + Next();

    /// <summary>A new mute rule ID.</summary>
    public static string NewMuteRuleId() => MuteRulePrefix + Next();

    /// <summary>A new rule proposal ID.</summary>
    public static string NewProposalId() => ProposalPrefix + Next();

    /// <summary>A new review lesson ID.</summary>
    public static string NewLessonId() => LessonPrefix + Next();

    /// <summary>True when <paramref name="value"/> has the exact shape of a proposal ID.</summary>
    public static bool IsProposalId(string? value) =>
        value is { Length: 35 }
        && value.StartsWith(ProposalPrefix, StringComparison.Ordinal)
        && !value.AsSpan(ProposalPrefix.Length).ContainsAnyExcept(hex);

    /// <summary>True when <paramref name="value"/> has the exact shape of an event ID.</summary>
    public static bool IsEventId(string? value) =>
        value is { Length: 35 }
        && value.StartsWith(EventPrefix, StringComparison.Ordinal)
        && !value.AsSpan(EventPrefix.Length).ContainsAnyExcept(hex);

    private static string Next() => Guid.CreateVersion7().ToString("N");
}
