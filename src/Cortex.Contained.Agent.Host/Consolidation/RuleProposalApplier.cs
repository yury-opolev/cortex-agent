using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Result of an approve/reject.</summary>
public enum ProposalDecisionOutcome
{
    /// <summary>The ops were written.</summary>
    Applied,

    /// <summary>Rejected (remembered 90 days).</summary>
    Rejected,

    /// <summary>The target changed since the proposal; nothing written, the proposal is now stale.</summary>
    Stale,

    /// <summary>No such proposal.</summary>
    NotFound,

    /// <summary>Already decided.</summary>
    NotPending,

    /// <summary>The file could not be written (or would exceed its size limit); still pending.</summary>
    WriteFailed,
}

/// <summary>
/// Applies or rejects proposals (spec §2.7 Apply): re-checks every op's precondition against the live file (changed →
/// <c>stale</c>), writes through <see cref="IRuleTargetFiles"/> (self-notes store or the path-validated skill writer,
/// which invalidates the skill registry), records <c>rule_proposal_decided</c> and <c>rule_applied</c>. Decisions are
/// serialized.
/// </summary>
public sealed partial class RuleProposalApplier : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly IRuleProposalStore store;
    private readonly IRuleTargetFiles files;
    private readonly ConsolidationEventRecorder events;
    private readonly TimeProvider time;
    private readonly ILogger<RuleProposalApplier> logger;
    private readonly ConsolidationMetrics? metrics;

    /// <summary>Creates the applier.</summary>
    public RuleProposalApplier(IRuleProposalStore store, IRuleTargetFiles files, ConsolidationEventRecorder events, TimeProvider time, ILogger<RuleProposalApplier> logger, ConsolidationMetrics? metrics = null)
    {
        this.store = store;
        this.files = files;
        this.events = events;
        this.time = time;
        this.logger = logger;
        this.metrics = metrics;
    }

    /// <summary>Applies a pending proposal (<paramref name="auto"/> = without the owner).</summary>
    public async Task<ProposalDecisionOutcome> ApproveAsync(string proposalId, bool auto, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(proposalId);
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var proposal = await this.store.GetProposalAsync(proposalId, cancellationToken).ConfigureAwait(false);
            if (proposal is null)
            {
                return ProposalDecisionOutcome.NotFound;
            }

            if (!string.Equals(proposal.State, RuleProposalStates.Pending, StringComparison.Ordinal))
            {
                return ProposalDecisionOutcome.NotPending;
            }

            var now = this.time.GetUtcNow();
            var current = this.files.Read(proposal.Target);
            if (current is null || !ProposalValidator.PreconditionsHold(current, proposal.Ops))
            {
                if (await this.store.DecideProposalAsync(proposalId, RuleProposalStates.Stale, "stale", now, cancellationToken).ConfigureAwait(false))
                {
                    await this.events.DecidedAsync(proposalId, RuleProposalStates.Stale, "stale", cancellationToken).ConfigureAwait(false);
                    this.metrics?.Proposal(proposal.Risk, RuleProposalStates.Stale);
                }

                this.LogStale(proposalId);
                return ProposalDecisionOutcome.Stale;
            }

            var next = LineOpApplier.Apply(current, proposal.Ops);
            if (next.Length > SelfNotesStore.MaxCharacters || !this.files.Write(proposal.Target, next))
            {
                this.LogWriteFailed(proposalId);
                return ProposalDecisionOutcome.WriteFailed;
            }

            // The file is written: record the decision even if the caller cancels now, or a re-approval would apply the ops twice.
            var state = auto ? RuleProposalStates.AutoApplied : RuleProposalStates.Applied;
            var decidedBy = auto ? "auto" : "owner";
            await this.store.DecideProposalAsync(proposalId, state, decidedBy, now, CancellationToken.None).ConfigureAwait(false);
            await this.events.DecidedAsync(proposalId, state, decidedBy, CancellationToken.None).ConfigureAwait(false);
            await this.events.AppliedAsync(proposalId, proposal.Target, auto, CancellationToken.None).ConfigureAwait(false);
            this.metrics?.Proposal(proposal.Risk, state);
            this.LogApplied(proposalId, state);
            return ProposalDecisionOutcome.Applied;
        }
        finally
        {
            this.gate.Release();
        }
    }

    /// <summary>Rejects a pending proposal (its op hashes keep it from being proposed again for 90 days).</summary>
    public async Task<ProposalDecisionOutcome> RejectAsync(string proposalId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(proposalId);
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var proposal = await this.store.GetProposalAsync(proposalId, cancellationToken).ConfigureAwait(false);
            if (proposal is null)
            {
                return ProposalDecisionOutcome.NotFound;
            }

            if (!await this.store.DecideProposalAsync(proposalId, RuleProposalStates.Rejected, "owner", this.time.GetUtcNow(), cancellationToken).ConfigureAwait(false))
            {
                return ProposalDecisionOutcome.NotPending;
            }

            await this.events.DecidedAsync(proposalId, RuleProposalStates.Rejected, "owner", cancellationToken).ConfigureAwait(false);
            this.metrics?.Proposal(proposal.Risk, RuleProposalStates.Rejected);
            this.LogApplied(proposalId, RuleProposalStates.Rejected);
            return ProposalDecisionOutcome.Rejected;
        }
        finally
        {
            this.gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => this.gate.Dispose();

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] proposal {ProposalId} decided: {State}")]
    private partial void LogApplied(string proposalId, string state);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] proposal {ProposalId} is stale (the file changed)")]
    private partial void LogStale(string proposalId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[consolidation] proposal {ProposalId} could not be written")]
    private partial void LogWriteFailed(string proposalId);
}
