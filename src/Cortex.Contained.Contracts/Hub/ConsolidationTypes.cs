namespace Cortex.Contained.Contracts.Hub;

/// <summary>One proposed rule change (the Bridge "Proposed rule changes" card).</summary>
public sealed record RuleProposalDto
{
    /// <summary><c>rp_…</c>.</summary>
    public required string Id { get; init; }

    /// <summary><c>self-notes</c> or <c>skill:&lt;name&gt;</c>.</summary>
    public required string Target { get; init; }

    /// <summary><c>low</c> or <c>high</c>.</summary>
    public required string Risk { get; init; }

    /// <summary>Targets a skill.</summary>
    public bool Skill { get; init; }

    /// <summary>Replaces or removes an existing line.</summary>
    public bool Edit { get; init; }

    /// <summary>Uses absolute wording (MUST/NEVER/ALWAYS…).</summary>
    public bool Modal { get; init; }

    /// <summary>Under a fundamental heading.</summary>
    public bool Fundamental { get; init; }

    /// <summary>Based on content not written by the owner.</summary>
    public bool External { get; init; }

    /// <summary>Why the agent proposes it (empty after an erasure).</summary>
    public string Rationale { get; init; } = string.Empty;

    /// <summary><c>pending</c>, <c>applied</c>, <c>auto_applied</c>, <c>rejected</c>, <c>stale</c>, <c>expired</c>.</summary>
    public required string State { get; init; }

    /// <summary>When proposed.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When decided.</summary>
    public DateTimeOffset? DecidedAt { get; init; }

    /// <summary><c>owner</c>, <c>auto</c>, <c>expiry</c> or <c>stale</c>.</summary>
    public string? DecidedBy { get; init; }

    /// <summary>Pending, but the file changed so it can no longer be applied.</summary>
    public bool Stale { get; init; }

    /// <summary>Number of line ops.</summary>
    public int OpCount { get; init; }

    /// <summary>Unified diff against the current file (pending and not stale only).</summary>
    public IReadOnlyList<ProposalDiffLineDto> Diff { get; init; } = [];

    /// <summary>Evidence the lessons cited.</summary>
    public IReadOnlyList<ProposalEvidenceDto> Evidence { get; init; } = [];
}

/// <summary>One diff line (rendered as text).</summary>
public sealed record ProposalDiffLineDto
{
    /// <summary><c>context</c>, <c>added</c>, <c>removed</c> or <c>gap</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>Line in the current file.</summary>
    public int? OldLine { get; init; }

    /// <summary>Line in the result.</summary>
    public int? NewLine { get; init; }

    /// <summary>Line text.</summary>
    public required string Text { get; init; }
}

/// <summary>One evidence reference (metadata only, never message text).</summary>
public sealed record ProposalEvidenceDto
{
    /// <summary>The stored reference (<c>msg:&lt;id&gt;</c> or <c>ev_…</c>).</summary>
    public required string Ref { get; init; }

    /// <summary><c>message</c>, <c>event</c> or <c>unknown</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>Message row id.</summary>
    public long? MessageId { get; init; }

    /// <summary>The message's channel (for the History link).</summary>
    public string? ChannelId { get; init; }

    /// <summary>Who wrote the message.</summary>
    public string? Role { get; init; }

    /// <summary>The message no longer exists.</summary>
    public bool Deleted { get; init; }
}

/// <summary>Outcome of approving or rejecting a proposal.</summary>
public sealed record RuleProposalDecisionResultDto
{
    /// <summary>The proposal.</summary>
    public required string ProposalId { get; init; }

    /// <summary><c>applied</c>, <c>rejected</c>, <c>stale</c>, <c>not_found</c>, <c>not_pending</c> or <c>write_failed</c>.</summary>
    public required string Outcome { get; init; }
}

/// <summary>The latest nightly run (content-free).</summary>
public sealed record ConsolidationRunSummaryDto
{
    /// <summary>Reviewed day, <c>yyyy-MM-dd</c>.</summary>
    public required string TargetDate { get; init; }

    /// <summary><c>running</c>, <c>completed</c>, <c>partial</c>, <c>paused</c>, <c>skipped_busy</c>.</summary>
    public required string Status { get; init; }

    /// <summary>Start (UTC).</summary>
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>End (UTC).</summary>
    public DateTimeOffset? FinishedAt { get; init; }
}

/// <summary>Effective nightly consolidation settings.</summary>
public sealed record ConsolidationSettingsDto
{
    /// <summary>Nightly job on.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Window start, <c>HH:mm</c> owner time.</summary>
    public string StartTime { get; init; } = "03:30";

    /// <summary>Window end, <c>HH:mm</c> owner time.</summary>
    public string WindowEnd { get; init; } = "06:00";

    /// <summary>Apply low-risk proposals without asking.</summary>
    public bool AutoApplyLowRisk { get; init; }

    /// <summary>LLM calls per night.</summary>
    public int MaxLlmCalls { get; init; } = 60;

    /// <summary>Owner zone (read-only).</summary>
    public string TimeZone { get; init; } = string.Empty;

    /// <summary>Proposals waiting for approval.</summary>
    public int PendingProposals { get; init; }

    /// <summary>The latest run, if any.</summary>
    public ConsolidationRunSummaryDto? LastRun { get; init; }
}

/// <summary>A settings change; null members are unchanged.</summary>
public sealed record ConsolidationSettingsPatchDto
{
    /// <summary>Drop every override first.</summary>
    public bool ResetToDefaults { get; init; }

    /// <summary>On/off.</summary>
    public bool? Enabled { get; init; }

    /// <summary><c>HH:mm</c>.</summary>
    public string? StartTime { get; init; }

    /// <summary><c>HH:mm</c>.</summary>
    public string? WindowEnd { get; init; }

    /// <summary>Auto-apply low-risk proposals.</summary>
    public bool? AutoApplyLowRisk { get; init; }

    /// <summary>0–500.</summary>
    public int? MaxLlmCalls { get; init; }
}

/// <summary>Outcome of a settings change.</summary>
public sealed record ConsolidationSettingsUpdateResultDto
{
    /// <summary>False when validation failed; nothing was persisted.</summary>
    public bool Applied { get; init; }

    /// <summary>Validation errors.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];

    /// <summary>Effective settings after the call.</summary>
    public required ConsolidationSettingsDto Settings { get; init; }
}

/// <summary>Outcome of "Run now".</summary>
public sealed record ConsolidationRunNowResultDto
{
    /// <summary>A run was started.</summary>
    public bool Started { get; init; }

    /// <summary><c>disabled</c> or <c>already_running</c> when not started.</summary>
    public string? Reason { get; init; }
}
