using System.Globalization;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>LLM call caps per step, inside <see cref="ConsolidationOptions.MaxLlmCalls"/>.</summary>
public sealed class ConsolidationStepCaps
{
    /// <summary>Memory hygiene judge calls.</summary>
    public int Hygiene { get; set; } = 25;

    /// <summary>Memory verify judge calls (one per transcript chunk with related memories).</summary>
    public int Verify { get; set; } = 12;

    /// <summary>Memory index builds (one call; plus one retry when its answer is rejected).</summary>
    public int Index { get; set; } = 2;

    /// <summary>Digest merges and rewrites.</summary>
    public int Digests { get; set; } = 15;

    /// <summary>Reviewer calls (one per transcript chunk).</summary>
    public int Review { get; set; } = 12;

    /// <summary>Curator calls (one per target file).</summary>
    public int Curate { get; set; } = 4;
}

/// <summary>
/// Nightly consolidation settings, bound from <c>Agent:Consolidation</c> (YAML <c>agent.consolidation</c>). Times are
/// <c>HH:mm</c> in the owner zone (<c>History:TimeZone</c>). The Bridge can override a few members (Part E).
/// </summary>
public sealed class ConsolidationOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "Agent:Consolidation";

    /// <summary>Default fundamental headings, <c>|</c>-separated.</summary>
    public const string DefaultFundamentalHeadings = "Rules|Truthfulness|Grounding|Corrections|Automated messages are real";

    /// <summary>Default paused steps (owner decision 2026-12-01: review and curate return redesigned in increment 2).</summary>
    public const string DefaultPausedSteps = "review|curate";

    /// <summary>False = no nightly job; memory compaction keeps its own timer.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Window start, <c>HH:mm</c> owner time.</summary>
    public string StartTime { get; set; } = "03:30";

    /// <summary>Window end, <c>HH:mm</c> owner time (may be after midnight relative to the start).</summary>
    public string WindowEnd { get; set; } = "06:00";

    /// <summary>Minutes since the last owner message (or voice/coding activity) during which the night job waits.</summary>
    public int QuietMinutes { get; set; } = 20;

    /// <summary>Model for hygiene, review and curate; null = the memory-extraction model.</summary>
    public string? Model { get; set; }

    /// <summary>LLM calls per night, all steps together.</summary>
    public int MaxLlmCalls { get; set; } = 60;

    /// <summary>Prompt characters per night, all steps together.</summary>
    public int MaxInputChars { get; set; } = 1_500_000;

    /// <summary>Per-step call caps.</summary>
    public ConsolidationStepCaps StepCaps { get; set; } = new();

    /// <summary>A conversation is refreshed when idle at least this long.</summary>
    public int DigestIdleHours { get; set; } = 6;

    /// <summary>Messages beyond the recent window needed for a maintenance compaction.</summary>
    public int DigestMinMessages { get; set; } = 8;

    /// <summary>Lowest cosine similarity of a hygiene neighbour (see plan decision C2).</summary>
    public double HygieneMinSimilarity { get; set; } = 0.55;

    /// <summary>Most memories deleted per night.</summary>
    public int MaxInvalidationsPerNight { get; set; } = 10;

    /// <summary>Most proposed line ops per night, all targets together.</summary>
    public int MaxOpsPerNight { get; set; } = 5;

    /// <summary>Apply low-risk proposals without the owner (default off: everything waits for approval).</summary>
    public bool AutoApplyLowRisk { get; set; }

    /// <summary>Pending proposals expire after this many days.</summary>
    public int ProposalTtlDays { get; set; } = 14;

    /// <summary><c>|</c>-separated headings whose edits always need approval (a string: binding appends to list defaults).</summary>
    public string FundamentalHeadings { get; set; } = DefaultFundamentalHeadings;

    /// <summary><c>|</c>-separated step names skipped as done each run (no LLM calls, no cursor); <c>hooks</c> is not allowed.</summary>
    public string PausedSteps { get; set; } = DefaultPausedSteps;

    /// <summary>Most memory_verify changes (updates + invalidations) per run, counted across days (a volume limit).</summary>
    public int MaxVerifyChangesPerNight { get; set; } = 20;

    /// <summary>Most memories judged per transcript chunk.</summary>
    public int VerifyMaxMemoriesPerChunk { get; set; } = 8;

    /// <summary>Owner messages shorter than this (trimmed) are not used as memory search queries.</summary>
    public int VerifyMinQueryChars { get; set; } = 12;

    /// <summary>
    /// memory_index output longer than this many characters is a malfunction: it is rejected and the previous index kept.
    /// A guard, not a limit — the index is never truncated.
    /// </summary>
    public int MemoryIndexRunawayChars { get; set; } = 30_000;

    /// <summary>Parses the window; false when either time is not <c>HH:mm</c> or both are equal.</summary>
    public bool TryGetWindow(out TimeOnly start, out TimeOnly end)
    {
        end = default;
        return TryParseTime(this.StartTime, out start) && TryParseTime(this.WindowEnd, out end) && start != end;
    }

    /// <summary>The fundamental headings, trimmed, empty entries dropped.</summary>
    public IReadOnlyList<string> FundamentalHeadingList() =>
        (this.FundamentalHeadings ?? string.Empty).Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The paused step names, trimmed, empty entries and <c>hooks</c> dropped.</summary>
    public IReadOnlySet<string> PausedStepSet() =>
        PausedNames(this.PausedSteps)
            .Where(name => !string.Equals(name, ConsolidationSteps.Hooks, StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Call cap per LLM-using step (<see cref="ConsolidationSteps"/>); steps without an entry make no LLM calls.</summary>
    public IReadOnlyDictionary<string, int> StepCapMap() => new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [ConsolidationSteps.Hygiene] = this.StepCaps.Hygiene,
        [ConsolidationSteps.Verify] = this.StepCaps.Verify,
        [ConsolidationSteps.Index] = this.StepCaps.Index,
        [ConsolidationSteps.Digests] = this.StepCaps.Digests,
        [ConsolidationSteps.Review] = this.StepCaps.Review,
        [ConsolidationSteps.Curate] = this.StepCaps.Curate,
    };

    /// <summary>Owner-readable validation errors; empty when valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!this.TryGetWindow(out _, out _))
        {
            errors.Add("startTime and windowEnd must be different HH:mm times.");
        }

        if (this.QuietMinutes is < 0 or > 240)
        {
            errors.Add("quietMinutes must be between 0 and 240.");
        }

        if (this.MaxLlmCalls is < 0 or > 500 || this.MaxInputChars < 0)
        {
            errors.Add("maxLlmCalls must be between 0 and 500 and maxInputChars must not be negative.");
        }

        if (this.StepCaps is null || this.StepCaps.Hygiene < 0 || this.StepCaps.Verify < 0 || this.StepCaps.Index < 0 || this.StepCaps.Digests < 0 || this.StepCaps.Review < 0 || this.StepCaps.Curate < 0)
        {
            errors.Add("stepCaps must not be negative.");
        }

        if (this.DigestIdleHours < 1 || this.DigestMinMessages < 4)
        {
            errors.Add("digestIdleHours must be at least 1 and digestMinMessages at least 4.");
        }

        if (this.HygieneMinSimilarity is <= 0 or >= 1)
        {
            errors.Add("hygieneMinSimilarity must be between 0 and 1.");
        }

        if (this.MaxInvalidationsPerNight is < 0 or > 50)
        {
            errors.Add("maxInvalidationsPerNight must be between 0 and 50.");
        }

        if (this.MaxOpsPerNight is < 0 or > 20)
        {
            errors.Add("maxOpsPerNight must be between 0 and 20.");
        }

        if (this.ProposalTtlDays is < 1 or > 90)
        {
            errors.Add("proposalTtlDays must be between 1 and 90.");
        }

        var paused = PausedNames(this.PausedSteps);
        if (paused.Contains(ConsolidationSteps.Hooks, StringComparer.Ordinal))
        {
            errors.Add("pausedSteps must not contain hooks.");
        }

        if (paused.Any(name => ConsolidationSteps.IndexOf(name) == int.MaxValue))
        {
            errors.Add("pausedSteps may only name memory_hygiene, memory_verify, memory_index, digests, review or curate.");
        }

        if (this.MaxVerifyChangesPerNight is < 0 or > 100)
        {
            errors.Add("maxVerifyChangesPerNight must be between 0 and 100.");
        }

        if (this.VerifyMaxMemoriesPerChunk is < 1 or > 20 || this.VerifyMinQueryChars is < 1 or > 200)
        {
            errors.Add("verifyMaxMemoriesPerChunk must be between 1 and 20 and verifyMinQueryChars between 1 and 200.");
        }

        if (this.MemoryIndexRunawayChars is < 1_000 or > 1_000_000)
        {
            errors.Add("memoryIndexRunawayChars must be between 1000 and 1000000.");
        }

        return errors;
    }

    /// <summary>A shallow copy (the step caps object is shared; overrides never change it).</summary>
    public ConsolidationOptions Copy() => (ConsolidationOptions)this.MemberwiseClone();

    private static string[] PausedNames(string? text) =>
        (text ?? string.Empty).Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Strict <c>HH:mm</c>.</summary>
    internal static bool TryParseTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
}
