using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Who produced a governed send, as a stable key mute rules match on (spec §2.8, plan G10).</summary>
/// <param name="Key"><c>task:{id}</c>, <c>producer:timer</c>, <c>producer:subagent:{id}</c> or <c>producer:main</c>.</param>
/// <param name="Kind">An <see cref="AuthorKinds"/> value.</param>
/// <param name="TaskId">Scheduled task id, when the producer is a task.</param>
/// <param name="Label">Human-readable producer (shown in digests and the Bridge; never logged).</param>
public sealed record NotifyProducer(string Key, string Kind, string? TaskId, string? Label)
{
    /// <summary>Every session timer.</summary>
    public const string TimerKey = "producer:timer";

    /// <summary>The main agent (another conversation, or the system digest run).</summary>
    public const string MainKey = "producer:main";

    private const string FollowupPrefix = "followup:";

    /// <summary>The producer of a send of <paramref name="kind"/> made by a run with the given author.</summary>
    public static NotifyProducer For(string? authorKind, string? authorId, string? label, OutboundKind kind, string? followupSourceId)
    {
        if (kind == OutboundKind.Followup)
        {
            var source = followupSourceId ?? authorId ?? "unknown";
            return new NotifyProducer("producer:subagent:" + source, AuthorKinds.Subagent, null, label ?? "subagent " + source);
        }

        return authorKind switch
        {
            AuthorKinds.ScheduledTask when !string.IsNullOrEmpty(authorId) => new NotifyProducer("task:" + authorId, AuthorKinds.ScheduledTask, authorId, label),
            AuthorKinds.Timer => new NotifyProducer(TimerKey, AuthorKinds.Timer, null, label ?? "session timer"),
            AuthorKinds.Subagent when !string.IsNullOrEmpty(authorId) => new NotifyProducer("producer:subagent:" + authorId, AuthorKinds.Subagent, null, label),
            _ => new NotifyProducer(MainKey, AuthorKinds.Main, null, label ?? "you, in another conversation"),
        };
    }

    /// <summary>The producer of a send made inside <paramref name="run"/>.</summary>
    public static NotifyProducer For(RunProvenance? run, OutboundKind kind, string? followupSourceId) =>
        For(run?.AuthorKind, run?.AuthorId, run?.Label, kind, followupSourceId);

    /// <summary>The subagent task id of a <c>followup:{id}</c> idempotency key, else null.</summary>
    public static string? FollowupSource(string idempotencyKey)
    {
        ArgumentNullException.ThrowIfNull(idempotencyKey);
        return idempotencyKey.StartsWith(FollowupPrefix, StringComparison.Ordinal) && idempotencyKey.Length > FollowupPrefix.Length
            ? idempotencyKey[FollowupPrefix.Length..]
            : null;
    }
}
