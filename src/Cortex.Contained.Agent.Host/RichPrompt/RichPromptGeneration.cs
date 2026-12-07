using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.RichPrompt;

/// <summary>Why the rich system prompt snapshot was invalidated (logs only; index clears pass their own reason).</summary>
public static class RichPromptRefreshReasons
{
    /// <summary>The nightly <c>memory_index</c> step finished.</summary>
    public const string Nightly = "nightly";

    /// <summary>A memory was deleted.</summary>
    public const string MemoryDelete = "memory_delete";

    /// <summary>A memory's shown title changed.</summary>
    public const string MemoryEdit = "memory_edit";

    /// <summary>History was purged (memories may now be quarantined).</summary>
    public const string HistoryPurge = "history_purge";

    /// <summary>A skill file was written.</summary>
    public const string SkillChange = "skill_change";

    /// <summary>The owner switched the rich system prompt on.</summary>
    public const string SwitchOn = "switch_on";

    /// <summary>A background vetting pass stored a skill verdict.</summary>
    public const string SkillVetted = "skill_vetted";
}

/// <summary>
/// The version of what the rich system prompt may show. Every change that must reach the prompt — a deletion, a title
/// edit, an index clear, a purge, a skill write, the nightly step, the switch going on — calls <see cref="Invalidate"/>;
/// <see cref="RichPromptSnapshot"/> never serves a snapshot built for an older generation. Dependency-free and O(1), so the
/// memory decorator and the stores can call it without a cycle.
/// </summary>
public sealed partial class RichPromptGeneration
{
    private readonly ILogger<RichPromptGeneration> logger;
    private long value;

    /// <summary>Creates the generation counter (0 = nothing built yet).</summary>
    public RichPromptGeneration(ILogger<RichPromptGeneration>? logger = null)
    {
        this.logger = logger ?? NullLogger<RichPromptGeneration>.Instance;
    }

    /// <summary>The current generation.</summary>
    public long Current => Interlocked.Read(ref this.value);

    /// <summary>Makes every snapshot built so far stale; <paramref name="reason"/> is a content-free label for the log.</summary>
    public void Invalidate(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var generation = Interlocked.Increment(ref this.value);
        this.LogInvalidated(reason, generation);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "[rich-prompt] snapshot invalidated ({Reason}): generation {Generation}")]
    private partial void LogInvalidated(string reason, long generation);
}
