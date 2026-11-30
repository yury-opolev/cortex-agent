using System.Globalization;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>
/// Agent-side facade behind <c>IConsolidationHub</c> (keeps <c>AgentHub</c> thin): proposals as DTOs with a diff against
/// the live file, a stale flag and resolved evidence (metadata only); approve/reject through
/// <see cref="RuleProposalApplier"/>; settings with validation; "run now".
/// </summary>
public sealed class ConsolidationControlService
{
    internal const int PendingLimit = 50;
    internal const int RecentLimit = 20;

    private readonly IRuleProposalStore store;
    private readonly IRuleTargetFiles files;
    private readonly RuleProposalApplier applier;
    private readonly IMessageSourceLookup messages;
    private readonly ConsolidationSettingsStore settings;
    private readonly Func<ConsolidationOptions> baseline;
    private readonly Func<ConsolidationOptions> effective;
    private readonly Func<MaintenanceRunRecord?> lastRun;
    private readonly Func<bool> requestRunNow;
    private readonly string zoneLabel;

    /// <summary>Creates the facade.</summary>
    public ConsolidationControlService(
        IRuleProposalStore store,
        IRuleTargetFiles files,
        RuleProposalApplier applier,
        IMessageSourceLookup messages,
        ConsolidationSettingsStore settings,
        Func<ConsolidationOptions> baseline,
        Func<ConsolidationOptions> effective,
        Func<MaintenanceRunRecord?> lastRun,
        Func<bool> requestRunNow,
        string zoneLabel)
    {
        this.store = store;
        this.files = files;
        this.applier = applier;
        this.messages = messages;
        this.settings = settings;
        this.baseline = baseline;
        this.effective = effective;
        this.lastRun = lastRun;
        this.requestRunNow = requestRunNow;
        this.zoneLabel = zoneLabel;
    }

    /// <summary>Pending proposals (null/<c>pending</c>) or the most recent decisions (<c>recent</c>).</summary>
    public async Task<IReadOnlyList<RuleProposalDto>> ListProposalsAsync(string? state, CancellationToken cancellationToken)
    {
        var proposals = string.Equals(state, "recent", StringComparison.Ordinal)
            ? await this.store.ListDecidedProposalsAsync(RecentLimit, cancellationToken).ConfigureAwait(false)
            : await this.store.ListProposalsAsync(RuleProposalStates.Pending, PendingLimit, cancellationToken).ConfigureAwait(false);
        var messageIds = proposals
            .SelectMany(p => p.EvidenceRefs)
            .Select(MemorySources.Parse)
            .Where(r => r.Kind == MemorySourceKind.Message)
            .Select(r => r.MessageId!.Value)
            .Distinct()
            .ToList();
        var infos = messageIds.Count == 0
            ? new Dictionary<long, MessageSourceInfo>()
            : await this.messages.GetSourceInfoAsync(messageIds, cancellationToken).ConfigureAwait(false);
        return [.. proposals.Select(p => this.ToDto(p, infos))];
    }

    /// <summary>Approves (<c>approve</c>) or rejects (<c>reject</c>) a proposal.</summary>
    public async Task<RuleProposalDecisionResultDto> DecideAsync(string proposalId, string decision, CancellationToken cancellationToken)
    {
        var outcome = string.Equals(decision, "approve", StringComparison.Ordinal)
            ? await this.applier.ApproveAsync(proposalId, auto: false, cancellationToken).ConfigureAwait(false)
            : await this.applier.RejectAsync(proposalId, cancellationToken).ConfigureAwait(false);
        return new RuleProposalDecisionResultDto { ProposalId = proposalId, Outcome = OutcomeName(outcome) };
    }

    /// <summary>Effective settings, pending count and the last run.</summary>
    public async Task<ConsolidationSettingsDto> GetSettingsAsync(CancellationToken cancellationToken)
    {
        var current = this.effective();
        var pending = await this.store.CountPendingProposalsAsync(cancellationToken).ConfigureAwait(false);
        var run = this.lastRun();
        return new ConsolidationSettingsDto
        {
            Enabled = current.Enabled,
            StartTime = current.StartTime,
            WindowEnd = current.WindowEnd,
            AutoApplyLowRisk = current.AutoApplyLowRisk,
            MaxLlmCalls = current.MaxLlmCalls,
            TimeZone = this.zoneLabel,
            PendingProposals = pending,
            LastRun = run is null
                ? null
                : new ConsolidationRunSummaryDto
                {
                    TargetDate = run.TargetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    Status = run.Status,
                    StartedAt = run.StartedAtUtc,
                    FinishedAt = run.FinishedAtUtc,
                },
        };
    }

    /// <summary>Validates, persists and applies a settings change.</summary>
    public async Task<ConsolidationSettingsUpdateResultDto> UpdateSettingsAsync(ConsolidationSettingsPatchDto patch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var result = this.settings.Apply(
            new ConsolidationOverrides
            {
                Enabled = patch.Enabled,
                StartTime = patch.StartTime,
                WindowEnd = patch.WindowEnd,
                AutoApplyLowRisk = patch.AutoApplyLowRisk,
                MaxLlmCalls = patch.MaxLlmCalls,
            },
            patch.ResetToDefaults,
            this.baseline());
        return new ConsolidationSettingsUpdateResultDto
        {
            Applied = result.Applied,
            Errors = result.Errors,
            Settings = await this.GetSettingsAsync(cancellationToken).ConfigureAwait(false),
        };
    }

    /// <summary>Requests a manual run.</summary>
    public ConsolidationRunNowResultDto RunNow()
    {
        if (!this.effective().Enabled)
        {
            return new ConsolidationRunNowResultDto { Started = false, Reason = "disabled" };
        }

        return this.requestRunNow()
            ? new ConsolidationRunNowResultDto { Started = true }
            : new ConsolidationRunNowResultDto { Started = false, Reason = "already_running" };
    }

    private static string OutcomeName(ProposalDecisionOutcome outcome) => outcome switch
    {
        ProposalDecisionOutcome.Applied => "applied",
        ProposalDecisionOutcome.Rejected => "rejected",
        ProposalDecisionOutcome.Stale => "stale",
        ProposalDecisionOutcome.NotFound => "not_found",
        ProposalDecisionOutcome.NotPending => "not_pending",
        _ => "write_failed",
    };

    private static ProposalEvidenceDto Evidence(string reference, IReadOnlyDictionary<long, MessageSourceInfo> infos)
    {
        var parsed = MemorySources.Parse(reference);
        if (parsed.Kind == MemorySourceKind.Message)
        {
            var id = parsed.MessageId!.Value;
            return infos.TryGetValue(id, out var info)
                ? new ProposalEvidenceDto { Ref = reference, Kind = "message", MessageId = id, ChannelId = info.ChannelId, Role = info.Role }
                : new ProposalEvidenceDto { Ref = reference, Kind = "message", MessageId = id, Deleted = true };
        }

        return new ProposalEvidenceDto { Ref = reference, Kind = parsed.Kind == MemorySourceKind.Event ? "event" : "unknown" };
    }

    private RuleProposalDto ToDto(RuleProposal proposal, IReadOnlyDictionary<long, MessageSourceInfo> infos)
    {
        var pending = string.Equals(proposal.State, RuleProposalStates.Pending, StringComparison.Ordinal);
        var file = pending ? this.files.Read(proposal.Target) : null;
        var stale = pending && (file is null || !ProposalValidator.PreconditionsHold(file, proposal.Ops));
        IReadOnlyList<ProposalDiffLineDto> diff = pending && !stale
            ? [.. LineDiff.ForOps(file!, proposal.Ops).Select(d => new ProposalDiffLineDto { Kind = d.Kind, OldLine = d.OldLine, NewLine = d.NewLine, Text = d.Text })]
            : [];
        return new RuleProposalDto
        {
            Id = proposal.Id,
            Target = proposal.Target,
            Risk = proposal.Risk,
            Skill = proposal.Factors.Skill,
            Edit = proposal.Factors.Edit,
            Modal = proposal.Factors.Modal,
            Fundamental = proposal.Factors.Fundamental,
            External = proposal.Factors.External,
            Rationale = proposal.Rationale,
            State = proposal.State,
            CreatedAt = proposal.CreatedAt,
            DecidedAt = proposal.DecidedAt,
            DecidedBy = proposal.DecidedBy,
            Stale = stale,
            OpCount = proposal.Ops.Count,
            Diff = diff,
            Evidence = [.. proposal.EvidenceRefs.Select(r => Evidence(r, infos))],
        };
    }
}
