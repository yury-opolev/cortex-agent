using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>
/// (b) Digest refresh (spec §2.5): for each conversation idle ≥ <see cref="ConsolidationOptions.DigestIdleHours"/> with
/// ≥ <see cref="ConsolidationOptions.DigestMinMessages"/> messages beyond the recent window, one maintenance compaction;
/// then a rewrite when due. One budget call per LLM attempt (input estimate 2 × the digest size target); a busy owner or
/// an arriving message pauses after the last finished conversation (cursor = its id).
/// </summary>
internal sealed partial class DigestRefreshStep : IConsolidationStep
{
    private readonly IConversationMaintenance conversations;
    private readonly IDigestRewriter rewriter;
    private readonly Func<ConsolidationOptions> options;
    private readonly Func<int> maxDigestChars;
    private readonly TimeProvider time;
    private readonly ILogger<DigestRefreshStep> logger;
    private readonly ConsolidationMetrics? metrics;

    public DigestRefreshStep(
        IConversationMaintenance conversations,
        IDigestRewriter rewriter,
        Func<ConsolidationOptions> options,
        Func<int> maxDigestChars,
        TimeProvider time,
        ILogger<DigestRefreshStep> logger,
        ConsolidationMetrics? metrics = null)
    {
        this.conversations = conversations;
        this.rewriter = rewriter;
        this.options = options;
        this.maxDigestChars = maxDigestChars;
        this.time = time;
        this.logger = logger;
        this.metrics = metrics;
    }

    /// <inheritdoc />
    public string Name => ConsolidationSteps.Digests;

    /// <inheritdoc />
    public async Task<StepResult> RunAsync(StepContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var counts = new StepCounts();
        var options = this.options();
        var estimate = this.maxDigestChars() * 2;
        var lastDone = context.Cursor;
        var idleBefore = this.time.GetUtcNow() - TimeSpan.FromHours(options.DigestIdleHours);
        foreach (var conversationId in this.conversations.ListIdleConversations(idleBefore))
        {
            if (lastDone is not null && string.CompareOrdinal(conversationId, lastDone) <= 0)
            {
                continue;
            }

            if (await context.Activity.CheckAsync(cancellationToken).ConfigureAwait(false) != BusyReason.None)
            {
                return StepResult.Paused(lastDone, counts.Snapshot());
            }

            if (this.conversations.CountEvictableMessages(conversationId) >= options.DigestMinMessages)
            {
                if (!context.Budget.TryTake(this.Name, estimate))
                {
                    return StepResult.Exhausted(lastDone, counts.Snapshot());
                }

                this.metrics?.LlmCall(this.Name);
                MaintenanceCompactionOutcome outcome;
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, context.Activity.InterruptToken))
                {
                    outcome = await this.conversations.CompactForMaintenanceAsync(conversationId, options.DigestMinMessages, linked.Token).ConfigureAwait(false);
                }

                if (outcome == MaintenanceCompactionOutcome.Cancelled)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    counts.Add("interrupted");
                    return StepResult.Paused(lastDone, counts.Snapshot());
                }

                var kind = OutcomeName(outcome);
                counts.Add("compaction_" + kind);
                this.metrics?.Digest(kind);
            }
            else
            {
                counts.Add("too_short");
            }

            if (await this.rewriter.IsDueAsync(conversationId, cancellationToken).ConfigureAwait(false))
            {
                if (!context.Budget.TryTake(this.Name, estimate))
                {
                    return StepResult.Exhausted(lastDone, counts.Snapshot());
                }

                this.metrics?.LlmCall(this.Name);
                var rewrite = await this.rewriter.RewriteAsync(conversationId, cancellationToken).ConfigureAwait(false);
                var rewriteKind = "rewrite_" + RewriteName(rewrite);
                counts.Add(rewriteKind);
                this.metrics?.Digest(rewriteKind);
            }

            lastDone = conversationId;
            this.LogConversationDone(conversationId);
        }

        return StepResult.Done(counts.Snapshot());
    }

    private static string OutcomeName(MaintenanceCompactionOutcome outcome) => outcome switch
    {
        MaintenanceCompactionOutcome.Merged => "merged",
        MaintenanceCompactionOutcome.Fallback => "fallback",
        MaintenanceCompactionOutcome.TooShort => "too_short",
        MaintenanceCompactionOutcome.Busy => "busy",
        MaintenanceCompactionOutcome.NoSession => "no_session",
        MaintenanceCompactionOutcome.NotPersisted => "not_persisted",
        MaintenanceCompactionOutcome.Superseded => "superseded",
        MaintenanceCompactionOutcome.Conflict => "conflict",
        MaintenanceCompactionOutcome.Cancelled => "cancelled",
        _ => "failed",
    };

    private static string RewriteName(DigestRewriteOutcome outcome) => outcome switch
    {
        DigestRewriteOutcome.Rewritten => "rewritten",
        DigestRewriteOutcome.NoDigest => "no_digest",
        DigestRewriteOutcome.Superseded => "superseded",
        DigestRewriteOutcome.Conflict => "conflict",
        _ => "failed",
    };

    [LoggerMessage(Level = LogLevel.Debug, Message = "[consolidation] digest refresh done for {ConversationId}")]
    private partial void LogConversationDone(string conversationId);
}
