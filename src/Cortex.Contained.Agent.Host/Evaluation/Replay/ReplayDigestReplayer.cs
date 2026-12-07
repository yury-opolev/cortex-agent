using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>
/// Replays the real <see cref="DigestMerger"/> (and <see cref="DigestCoverage"/>) over the segments a window policy
/// evicts, exactly like <c>CompactionOrchestrator</c>: a failed merge keeps the previous content and records a
/// <c>merge_failed</c> gap. Every result is cached in the run store under its key (session, state key, point), so a
/// resumed run never merges twice and S1/S1B share one digest.
/// </summary>
internal sealed class ReplayDigestReplayer
{
    private readonly DigestMerger merger;
    private readonly ReplayRunStore store;
    private readonly ReplayCostMeter meter;
    private readonly int contextWindow;
    private readonly int maxDigestChars;
    private readonly ReplayTransientRetry retry;

    public ReplayDigestReplayer(DigestMerger merger, ReplayRunStore store, ReplayCostMeter meter, int contextWindow, int maxDigestChars, ReplayTransientRetry? retry = null)
    {
        this.merger = merger;
        this.store = store;
        this.meter = meter;
        this.contextWindow = contextWindow;
        this.maxDigestChars = maxDigestChars;
        this.retry = retry ?? ReplayTransientRetry.None;
    }

    /// <summary>Merges made by this instance (not cached ones).</summary>
    public int Merges { get; private set; }

    public int Failures { get; private set; }

    public async Task<ConversationDigest?> MergeAsync(
        string key,
        ConversationDigest? previous,
        IReadOnlyList<LlmMessage> segment,
        string conversationId,
        string channelId,
        DateTimeOffset now,
        DateTimeOffset? windowStart,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (segment.Count == 0)
        {
            return previous;
        }

        if (this.store.Read<ConversationDigest>(ReplayKinds.Digests, key) is { } cached)
        {
            return cached;
        }

        // DigestMerger swallows every provider exception (the budget stop included) into a failed result: check the
        // budget before and after each call so a budget stop propagates instead of becoming a cached fallback digest.
        // A provider failure or timeout is transient: it is retried, and when every retry failed the run stops
        // (resumable) — later digests would build on a fallback. An invalid answer is a property of the data and stays
        // cached as a fallback.
        var merge = await this.retry.RunAsync("digest merge", async ct =>
        {
            this.meter.EnsureWithinBudget();
            var result = await this.merger.MergeAsync(previous, segment, conversationId, this.contextWindow, this.maxDigestChars, now, ct).ConfigureAwait(false);
            if (!result.Success)
            {
                this.meter.EnsureWithinBudget();
                if (!string.Equals(result.FailureReason, "invalid_output", StringComparison.Ordinal))
                {
                    throw new ReplayTransientFailureException("The digest merge failed (" + (result.FailureReason ?? "unknown") + "): the run stopped; resume to retry it.") { StatusLabel = result.FailureStatus };
                }
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);

        ConversationDigest next;
        if (merge.Success)
        {
            next = DigestCoverage.Extend(previous, segment, merge.Content!, merge.Gaps, DigestSources.Merge, conversationId, channelId, now, windowStart);
            this.Merges++;
        }
        else
        {
            next = DigestCoverage.Extend(
                previous,
                segment,
                previous?.Content ?? string.Empty,
                [.. merge.Gaps, DigestCoverage.GapFor(segment, "merge_failed", now)],
                DigestSources.Fallback,
                conversationId,
                channelId,
                now,
                windowStart);
            this.Failures++;
        }

        this.store.Write(ReplayKinds.Digests, key, next);
        return next;
    }
}
