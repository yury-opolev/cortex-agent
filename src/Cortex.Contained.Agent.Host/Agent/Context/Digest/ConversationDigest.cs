namespace Cortex.Contained.Agent.Host.Agent.Context.Digest;

/// <summary>How a digest version was produced.</summary>
public static class DigestSources
{
    /// <summary>An LLM merge of the previous digest and an evicted segment.</summary>
    public const string Merge = "merge";

    /// <summary>Imported from a pre-upgrade <c>CompactionSummary</c> message.</summary>
    public const string Migration = "migration";

    /// <summary>The merge failed: content kept, the segment recorded as a gap and evicted.</summary>
    public const string Fallback = "fallback";

    /// <summary>A nightly rewrite of the digest itself (background consolidation): same coverage, more compact text.</summary>
    public const string Rewrite = "rewrite";
}

/// <summary>A run of evicted messages that the digest does not summarise (still searchable in history).</summary>
/// <param name="From">Earliest dated message of the run, or null when none had a time.</param>
/// <param name="To">Latest dated message of the run (or the eviction time).</param>
/// <param name="Count">Messages in the run.</param>
/// <param name="Reason"><c>merge_failed</c> or <c>segment_truncated</c>.</param>
public sealed record DigestGap(DateTimeOffset? From, DateTimeOffset To, int Count, string Reason);

/// <summary>
/// The rolling summary of one conversation's evicted past (context compiler part B). One row per
/// conversation in <c>messages.db</c>; every write advances <see cref="Version"/> by one.
/// </summary>
public sealed record ConversationDigest
{
    /// <summary>Session key (primary key).</summary>
    public required string ConversationId { get; init; }

    /// <summary>Channel the conversation belongs to (erasure scope).</summary>
    public required string ChannelId { get; init; }

    /// <summary>1 for the first write, +1 per write.</summary>
    public int Version { get; init; }

    /// <summary>Markdown with the five fixed headings (a migrated digest keeps its legacy shape until the next merge).</summary>
    public required string Content { get; init; }

    /// <summary>Earliest covered message time; null = "from the start" (migrated digests).</summary>
    public DateTimeOffset? CoversFromTs { get; init; }

    /// <summary>Latest covered message time.</summary>
    public required DateTimeOffset CoversThroughTs { get; init; }

    /// <summary>First tool-result evidence id ever merged, when known.</summary>
    public string? FirstEvidenceId { get; init; }

    /// <summary>Latest tool-result evidence id merged, when known.</summary>
    public string? LastEvidenceId { get; init; }

    /// <summary>Messages covered, cumulative.</summary>
    public int MessageCount { get; init; }

    /// <summary>Unsummarised runs.</summary>
    public IReadOnlyList<DigestGap> Gaps { get; init; } = [];

    /// <summary>See <see cref="DigestSources"/>.</summary>
    public required string Source { get; init; }

    /// <summary>When this version was written.</summary>
    public DateTimeOffset UpdatedAt { get; init; }
}
