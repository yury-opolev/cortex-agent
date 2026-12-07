namespace Cortex.Contained.Contracts.Hub;

/// <summary>The owner view of the memory index (Recall page "What Emma knows about"): topics only, read-only.</summary>
public sealed record MemoryIndexViewDto
{
    /// <summary>False while the storage key is not available.</summary>
    public bool Available { get; init; }

    /// <summary>Version of the live index (0 = none built, or cleared since).</summary>
    public int Version { get; init; }

    /// <summary>The topic lines (<c>- topic: keyword, …</c>); empty when none is built.</summary>
    public string Content { get; init; } = string.Empty;

    /// <summary>Memories the index was built from.</summary>
    public int MemoryCount { get; init; }

    /// <summary>When the live index was built (null when none is).</summary>
    public DateTimeOffset? BuiltAt { get; init; }
}
