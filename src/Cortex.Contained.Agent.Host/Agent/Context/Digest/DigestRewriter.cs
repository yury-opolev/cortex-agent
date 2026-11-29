using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.Agent.Context.Digest;

/// <summary>Outcome of <see cref="IDigestRewriter.RewriteAsync"/>.</summary>
internal enum DigestRewriteOutcome
{
    /// <summary>The conversation has no digest.</summary>
    NoDigest,

    /// <summary>A new version with source <c>rewrite</c> was written.</summary>
    Rewritten,

    /// <summary>The LLM failed or its output was invalid; the old digest stays.</summary>
    Failed,

    /// <summary>A purge ran meanwhile; nothing written.</summary>
    Superseded,

    /// <summary>The digest version moved meanwhile; nothing written.</summary>
    Conflict,
}

/// <summary>Periodic digest rewrite (spec §2.5).</summary>
internal interface IDigestRewriter
{
    /// <summary>True after ≥ 5 merges since the last rewrite or when the digest reaches 0.8 × the size target.</summary>
    Task<bool> IsDueAsync(string conversationId, CancellationToken cancellationToken);

    /// <summary>Rewrites the digest once (optimistic version, purge-generation guard).</summary>
    Task<DigestRewriteOutcome> RewriteAsync(string conversationId, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IDigestRewriter"/>: merges are counted from content-free <c>digest_updated</c> events (sources
/// <c>merge</c>/<c>fallback</c> newer than the newest <c>rewrite</c>, last 90 days); the rewrite is one
/// <see cref="DigestMerger.RewriteAsync"/> call; a failure keeps the old digest.
/// </summary>
internal sealed class DigestRewriter : IDigestRewriter
{
    internal const int MergesBeforeRewrite = 5;
    internal const double SizeTrigger = 0.8;
    private const int EventScanLimit = 500;
    private static readonly string[] DigestEventTypes = [EventTypes.DigestUpdated];

    private readonly IConversationDigestStore digests;
    private readonly DigestMerger merger;
    private readonly IEventQuery events;
    private readonly Func<int> maxDigestChars;
    private readonly TimeProvider time;

    public DigestRewriter(IConversationDigestStore digests, DigestMerger merger, IEventQuery events, Func<int> maxDigestChars, TimeProvider time)
    {
        this.digests = digests;
        this.merger = merger;
        this.events = events;
        this.maxDigestChars = maxDigestChars;
        this.time = time;
    }

    /// <inheritdoc />
    public async Task<bool> IsDueAsync(string conversationId, CancellationToken cancellationToken)
    {
        var digest = await this.digests.GetDigestAsync(conversationId, cancellationToken).ConfigureAwait(false);
        if (digest is null)
        {
            return false;
        }

        if (digest.Content.Length >= this.maxDigestChars() * SizeTrigger)
        {
            return true;
        }

        return await this.CountMergesSinceRewriteAsync(conversationId, cancellationToken).ConfigureAwait(false) >= MergesBeforeRewrite;
    }

    /// <inheritdoc />
    public async Task<DigestRewriteOutcome> RewriteAsync(string conversationId, CancellationToken cancellationToken)
    {
        var previous = await this.digests.GetDigestAsync(conversationId, cancellationToken).ConfigureAwait(false);
        if (previous is null)
        {
            return DigestRewriteOutcome.NoDigest;
        }

        var purgeGeneration = await this.digests.ReadPurgeGenerationAsync(cancellationToken).ConfigureAwait(false);
        var result = await this.merger.RewriteAsync(previous, this.maxDigestChars(), cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            return DigestRewriteOutcome.Failed;
        }

        if (await this.digests.ReadPurgeGenerationAsync(cancellationToken).ConfigureAwait(false) != purgeGeneration)
        {
            return DigestRewriteOutcome.Superseded;
        }

        var next = previous with
        {
            Version = previous.Version + 1,
            Content = result.Content!,
            Source = DigestSources.Rewrite,
            UpdatedAt = this.time.GetUtcNow(),
        };
        return await this.digests.TryWriteDigestAsync(next, previous.Version, cancellationToken).ConfigureAwait(false)
            ? DigestRewriteOutcome.Rewritten
            : DigestRewriteOutcome.Conflict;
    }

    private async Task<int> CountMergesSinceRewriteAsync(string conversationId, CancellationToken cancellationToken)
    {
        var now = this.time.GetUtcNow();
        var updates = await this.events.ListByTypesAsync(DigestEventTypes, now.AddDays(-90), now.AddMinutes(1), EventScanLimit, cancellationToken).ConfigureAwait(false);
        var merges = 0;
        foreach (var update in updates)
        {
            if (!string.Equals(update.Payload["conversationId"]?.GetValue<string>(), conversationId, StringComparison.Ordinal))
            {
                continue;
            }

            var source = update.Payload["source"]?.GetValue<string>();
            if (string.Equals(source, DigestSources.Rewrite, StringComparison.Ordinal))
            {
                break;
            }

            if (source is DigestSources.Merge or DigestSources.Fallback)
            {
                merges++;
            }
        }

        return merges;
    }
}
