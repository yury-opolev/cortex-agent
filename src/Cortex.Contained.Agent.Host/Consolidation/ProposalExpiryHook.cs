namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>
/// Hook: pending proposals older than <see cref="ConsolidationOptions.ProposalTtlDays"/> expire
/// (<c>rule_proposal_decided{by: expiry}</c>); lessons older than 14 days are pruned.
/// </summary>
public sealed class ProposalExpiryHook : IConsolidationHook
{
    internal static readonly TimeSpan LessonRetention = TimeSpan.FromDays(14);

    private readonly IRuleProposalStore store;
    private readonly Func<ConsolidationOptions> options;
    private readonly ConsolidationEventRecorder events;
    private readonly TimeProvider time;

    /// <summary>Creates the hook.</summary>
    public ProposalExpiryHook(IRuleProposalStore store, Func<ConsolidationOptions> options, ConsolidationEventRecorder events, TimeProvider time)
    {
        this.store = store;
        this.options = options;
        this.events = events;
        this.time = time;
    }

    /// <inheritdoc />
    public string Name => "proposals_expired";

    /// <inheritdoc />
    public async Task<int> RunAsync(DateOnly targetDate, CancellationToken cancellationToken)
    {
        var now = this.time.GetUtcNow();
        var expired = await this.store.ExpirePendingAsync(now - TimeSpan.FromDays(this.options().ProposalTtlDays), now, cancellationToken).ConfigureAwait(false);
        foreach (var proposalId in expired)
        {
            await this.events.DecidedAsync(proposalId, RuleProposalStates.Expired, "expiry", cancellationToken).ConfigureAwait(false);
        }

        await this.store.PruneLessonsAsync(now - LessonRetention, cancellationToken).ConfigureAwait(false);
        return expired.Count;
    }
}
