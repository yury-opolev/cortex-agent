namespace Cortex.Contained.Agent.Host.Events;

/// <summary>Event types of the <c>Events</c> table (spec §3).</summary>
public static class EventTypes
{
    /// <summary>A user message was stored (<c>Messages</c> row, role user, category Normal).</summary>
    public const string MessageReceived = "message_received";

    /// <summary>An assistant message was stored (a reply or a proactive delivery).</summary>
    public const string MessageSent = "message_sent";

    /// <summary>A system or transfer row was stored.</summary>
    public const string SystemNote = "system_note";

    /// <summary>An internal row was stored (task instruction, worker summary, subagent completion).</summary>
    public const string InternalNote = "internal_note";

    /// <summary>A stored message's content was replaced (barge-in truncation); supersedes the original.</summary>
    public const string MessageCorrected = "message_corrected";

    /// <summary>A stored message's tool-call summary was patched.</summary>
    public const string MessageUpdated = "message_updated";

    /// <summary>A row without native provenance: tenant import or the explicit backfill.</summary>
    public const string LegacyImport = "legacy_import";

    /// <summary>A tool was called.</summary>
    public const string ToolCall = "tool_call";

    /// <summary>A tool returned.</summary>
    public const string ToolResult = "tool_result";

    /// <summary>A send to a channel was attempted.</summary>
    public const string DeliveryAttempted = "delivery_attempted";

    /// <summary>The Bridge answered a send (delivered or rejected).</summary>
    public const string DeliveryAcknowledged = "delivery_acknowledged";

    /// <summary>A send failed in transport; whether it arrived is unknown.</summary>
    public const string DeliveryUnknown = "delivery_unknown";

    /// <summary>An outbound send was refused before reaching the Bridge (dedup, rate cap, breaker, expiry).</summary>
    public const string DeliverySuppressed = "delivery_suppressed";

    /// <summary>The single outcome of a directed owner message (content-free; spec B4).</summary>
    public const string ReplyOutcome = "reply_outcome";

    /// <summary>A governed notification was queued for a digest (content-free).</summary>
    public const string NotifyQueued = "notify_queued";

    /// <summary>A governed notification was dropped: muted or expired (content-free).</summary>
    public const string NotifySuppressed = "notify_suppressed";

    /// <summary>Queued notifications were delivered in one digest (content-free; item ids only).</summary>
    public const string NotifyDigested = "notify_digested";

    /// <summary>The owner added a mute rule (no keywords or labels).</summary>
    public const string NotifyMuteAdded = "notify_mute_added";

    /// <summary>A mute rule was removed.</summary>
    public const string NotifyMuteRemoved = "notify_mute_removed";

    /// <summary>A conversation digest version was written (content-free: version, size, SHA-256, coverage, source).</summary>
    public const string DigestUpdated = "digest_updated";

    /// <summary>A working-memory version was written (content-free: version, thread count, size, SHA-256, cursors).</summary>
    public const string WorkingMemoryUpdated = "working_memory_updated";

    /// <summary>Working memory was cleared by the owner, a reset or a purge (content-free).</summary>
    public const string WorkingMemoryCleared = "working_memory_cleared";

    /// <summary>A memory-index version was written (content-free: version, memory count, words, chars, SHA-256, source).</summary>
    public const string MemoryIndexUpdated = "memory_index_updated";

    /// <summary>The memory index was cleared: memory disabled, a memory reset, reset-all or an import (content-free).</summary>
    public const string MemoryIndexCleared = "memory_index_cleared";

    /// <summary>A nightly consolidation run ended or paused (content-free: step statuses, call counts, counts).</summary>
    public const string ConsolidationRun = "consolidation_run";

    /// <summary>The nightly hygiene deleted a contradicted, superseded or expired memory (ids and source refs only).</summary>
    public const string MemoryInvalidated = "memory_invalidated";

    /// <summary>memory_verify updated or invalidated a memory against the owner's words (ids, kind, verdict, action, refs only).</summary>
    public const string MemoryVerified = "memory_verified";

    /// <summary>A self-notes/skill change was proposed (ids, target, op count, risk and factors only).</summary>
    public const string RuleProposed = "rule_proposed";

    /// <summary>A proposal was approved, auto-applied, rejected, became stale or expired.</summary>
    public const string RuleProposalDecided = "rule_proposal_decided";

    /// <summary>A proposal's ops were written to its target file.</summary>
    public const string RuleApplied = "rule_applied";

    /// <summary>Tombstone of a purge (content-free).</summary>
    public const string HistoryPurged = "history_purged";
}

/// <summary>Who produced an event.</summary>
public static class AuthorKinds
{
    /// <summary>The user.</summary>
    public const string User = "user";

    /// <summary>The main agent in a live conversation turn.</summary>
    public const string Main = "main";

    /// <summary>The agent running a scheduled task in its own session.</summary>
    public const string ScheduledTask = "scheduled_task";

    /// <summary>The agent running a fired session timer.</summary>
    public const string Timer = "timer";

    /// <summary>A subagent run.</summary>
    public const string Subagent = "subagent";

    /// <summary>The runtime itself (system rows, purges).</summary>
    public const string System = "system";

    /// <summary>Imported or backfilled rows without native provenance.</summary>
    public const string Legacy = "legacy";
}
