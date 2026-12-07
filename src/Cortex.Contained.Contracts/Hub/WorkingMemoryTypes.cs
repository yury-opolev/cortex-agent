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

    /// <summary>Part A is on.</summary>
    public bool Enabled { get; init; }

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

/// <summary>Effective experiment switches (Settings → Experiments).</summary>
public sealed record ExperimentSettingsDto
{
    /// <summary>Part A: working memory.</summary>
    public bool WorkingMemory { get; init; }

    /// <summary>Part B: smaller verbatim window.</summary>
    public bool CompactWindow { get; init; }

    /// <summary>Anthropic 1-hour prompt cache.</summary>
    public bool LongCacheTtl { get; init; }

    /// <summary><c>after</c> or <c>before</c> the owner's latest message.</summary>
    public string TailPlacement { get; init; } = "after";

    /// <summary>Replay setting S1's large system prompt: every memory title by topic and the full skills (private channels).</summary>
    public bool RichSystemPrompt { get; init; }

    /// <summary>Switches set by the owner (camelCase names); the rest follow the configuration.</summary>
    public IReadOnlyList<string> Overridden { get; init; } = [];
}

/// <summary>A change to the experiment switches (null = unchanged).</summary>
public sealed record ExperimentSettingsPatchDto
{
    /// <summary>Part A.</summary>
    public bool? WorkingMemory { get; init; }

    /// <summary>Part B.</summary>
    public bool? CompactWindow { get; init; }

    /// <summary>1-hour cache.</summary>
    public bool? LongCacheTtl { get; init; }

    /// <summary><c>after</c> or <c>before</c>.</summary>
    public string? TailPlacement { get; init; }

    /// <summary>Rich system prompt.</summary>
    public bool? RichSystemPrompt { get; init; }

    /// <summary>Drop all overrides first (back to the configuration).</summary>
    public bool ResetToDefaults { get; init; }
}

/// <summary>Result of an experiment settings change.</summary>
public sealed record ExperimentSettingsUpdateResultDto
{
    /// <summary>Valid and persisted.</summary>
    public bool Applied { get; init; }

    /// <summary>Validation or save errors.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];

    /// <summary>The effective switches after the call.</summary>
    public required ExperimentSettingsDto Settings { get; init; }
}
