namespace Cortex.Contained.Contracts.Hub;

/// <summary>One working-memory thread in the owner view ("On Emma's mind").</summary>
public sealed record WorkingMemoryThreadDto
{
    /// <summary><c>wm_…</c>.</summary>
    public required string Id { get; init; }

    /// <summary>Short name.</summary>
    public required string Title { get; init; }

    /// <summary>What is going on and what is next.</summary>
    public required string State { get; init; }

    /// <summary>Channels that last touched it.</summary>
    public IReadOnlyList<string> Channels { get; init; } = [];

    /// <summary>When it started.</summary>
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>When a turn last touched it.</summary>
    public DateTimeOffset TouchedAt { get; init; }

    /// <summary>Message/evidence refs.</summary>
    public IReadOnlyList<string> Refs { get; init; } = [];

    /// <summary>Rendered to Emma (within the TTL and the first <c>MaxThreads</c>).</summary>
    public bool Shown { get; init; }
}

/// <summary>The owner view of working memory.</summary>
public sealed record WorkingMemoryViewDto
{
    /// <summary>False while the storage key is not available.</summary>
    public bool Available { get; init; }

    /// <summary>Latest version (0 = none).</summary>
    public int Version { get; init; }

    /// <summary>When the latest version was written.</summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>Threads rendered at most.</summary>
    public int MaxThreads { get; init; }

    /// <summary>Fading TTL in hours.</summary>
    public int ThreadTtlHours { get; init; }

    /// <summary>Threads, most relevant first.</summary>
    public IReadOnlyList<WorkingMemoryThreadDto> Threads { get; init; } = [];
}

/// <summary>Result of clearing working memory.</summary>
public sealed record WorkingMemoryClearResultDto
{
    /// <summary>Versions deleted (the empty marker left behind is not counted).</summary>
    public int DeletedVersions { get; init; }
}
