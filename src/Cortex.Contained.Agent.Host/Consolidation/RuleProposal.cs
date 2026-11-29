namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>States of a <see cref="RuleProposal"/>.</summary>
public static class RuleProposalStates
{
    /// <summary>Waiting for the owner.</summary>
    public const string Pending = "pending";

    /// <summary>Approved by the owner and written.</summary>
    public const string Applied = "applied";

    /// <summary>Low risk, written without the owner (only with <c>AutoApplyLowRisk</c>).</summary>
    public const string AutoApplied = "auto_applied";

    /// <summary>Rejected by the owner (remembered 90 days).</summary>
    public const string Rejected = "rejected";

    /// <summary>The target file changed; the ops no longer apply.</summary>
    public const string Stale = "stale";

    /// <summary>Not decided within <c>ProposalTtlDays</c>.</summary>
    public const string Expired = "expired";
}

/// <summary>Kinds of review lessons.</summary>
public static class LessonKinds
{
    /// <summary>The owner corrected the assistant.</summary>
    public const string OwnerCorrection = "owner_correction";

    /// <summary>The assistant took back something it said.</summary>
    public const string AgentRetraction = "agent_retraction";

    /// <summary>The owner stated a preference.</summary>
    public const string Preference = "preference";

    /// <summary>The owner muted something.</summary>
    public const string Mute = "mute";

    /// <summary>A reply or delivery failed.</summary>
    public const string Failure = "failure";

    /// <summary>True for the kinds above.</summary>
    public static bool IsKnown(string? kind) => kind is OwnerCorrection or AgentRetraction or Preference or Mute or Failure;
}

/// <summary>A proposed line-level change of self-notes or a skill (text: encrypted <c>messages.db</c> only).</summary>
public sealed record RuleProposal
{
    /// <summary><c>rp_…</c>.</summary>
    public required string Id { get; init; }

    /// <summary><c>nightly:{runId}</c>.</summary>
    public required string RunId { get; init; }

    /// <summary><see cref="RuleTargets"/> value.</summary>
    public required string Target { get; init; }

    /// <summary>The validated ops (empty after an erasure blanked a decided proposal).</summary>
    public required IReadOnlyList<LineOp> Ops { get; init; }

    /// <summary>Why (≤ 300 characters; blanked by erasure).</summary>
    public required string Rationale { get; init; }

    /// <summary><c>msg:</c>/<c>ev_</c> references of the lessons.</summary>
    public IReadOnlyList<string> EvidenceRefs { get; init; } = [];

    /// <summary><see cref="ProposalRiskLevels"/> value.</summary>
    public required string Risk { get; init; }

    /// <summary>Risk factors.</summary>
    public required ProposalRiskFactors Factors { get; init; }

    /// <summary>SHA-256 of the target file when proposed.</summary>
    public required string BaseHash { get; init; }

    /// <summary>SHA-256 over the op hashes.</summary>
    public required string TextHash { get; init; }

    /// <summary>Per-op rejection hashes (<see cref="RuleText.OpHash"/>; kept through erasure).</summary>
    public IReadOnlyList<string> OpHashes { get; init; } = [];

    /// <summary><see cref="RuleProposalStates"/> value.</summary>
    public required string State { get; init; }

    /// <summary>When proposed.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When decided.</summary>
    public DateTimeOffset? DecidedAt { get; init; }

    /// <summary><c>owner</c>, <c>auto</c>, <c>expiry</c> or <c>stale</c>.</summary>
    public string? DecidedBy { get; init; }
}

/// <summary>A lesson extracted by the reviewer, waiting for the curator.</summary>
public sealed record RuleLesson
{
    /// <summary><c>rl_…</c>.</summary>
    public required string Id { get; init; }

    /// <summary><c>nightly:{runId}</c>.</summary>
    public required string RunId { get; init; }

    /// <summary>The reviewed day.</summary>
    public required DateOnly TargetDate { get; init; }

    /// <summary><see cref="LessonKinds"/> value.</summary>
    public required string Kind { get; init; }

    /// <summary><see cref="RuleTargets"/> value.</summary>
    public required string Target { get; init; }

    /// <summary>One sentence (≤ 200 characters).</summary>
    public required string Text { get; init; }

    /// <summary>Evidence references (at least one).</summary>
    public IReadOnlyList<string> Refs { get; init; } = [];

    /// <summary>The reviewed chunk held non-owner content (assistant text may echo tool or web content), so the lesson is not owner-sourced.</summary>
    public bool External { get; init; }

    /// <summary>When extracted.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the curator used it.</summary>
    public DateTimeOffset? ConsumedAt { get; init; }
}
