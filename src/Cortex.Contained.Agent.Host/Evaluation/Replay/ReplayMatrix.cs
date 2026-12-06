namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>Where the per-turn blocks (<c>&lt;state_snapshot&gt;</c>, <c>&lt;working_memory&gt;</c>) go.</summary>
public enum TailPlacement
{
    /// <summary>After the owner's latest message, as the final user-role item (today's behaviour).</summary>
    After,

    /// <summary>First inside the owner's latest message.</summary>
    Before,
}

/// <summary>What a setting adds to today's system prompt.</summary>
public enum SystemPromptExtras
{
    None,

    /// <summary>Memory topic index and the full skills.</summary>
    IndexAndSkills,

    /// <summary>Index, skills and memory detail for the largest topics.</summary>
    IndexSkillsAndTopics,
}

/// <summary>One prompt setting.</summary>
/// <param name="Id"><c>S0</c>, <c>S1</c>, <c>S1B</c> or <c>S2</c>.</param>
/// <param name="StateKey">Settings with the same key share the reconstructed window, digest and working memory.</param>
/// <param name="WindowTokens">Verbatim window budget; null = today's 65% compaction rule.</param>
/// <param name="WorkingMemoryThreads">Rendered threads; 0 = no working memory.</param>
/// <param name="RichWorkingMemory">More detail per thread.</param>
/// <param name="Extras">System-prompt additions.</param>
/// <param name="Placement">Where the tail blocks go.</param>
public sealed record ReplaySetting(string Id, string StateKey, int? WindowTokens, int WorkingMemoryThreads, bool RichWorkingMemory, SystemPromptExtras Extras, TailPlacement Placement)
{
    public bool HasWorkingMemory => this.WorkingMemoryThreads > 0;
}

/// <summary>A model with a setting.</summary>
public sealed record ReplayConfiguration(string Model, ReplaySetting Setting)
{
    public string Id => this.Setting.Id + "@" + this.Model;
}

/// <summary>A pairwise comparison of two settings with the same model.</summary>
public sealed record ReplayComparison(string Model, string ChallengerSettingId, string BaselineSettingId)
{
    public string Id => this.ChallengerSettingId + "-vs-" + this.BaselineSettingId + "@" + this.Model;

    public string ChallengerId => this.ChallengerSettingId + "@" + this.Model;

    public string BaselineId => this.BaselineSettingId + "@" + this.Model;
}

/// <summary>The evaluation matrix: 4 settings × the configured models, 4 comparisons per model.</summary>
public static class ReplayMatrix
{
    public const string S0 = "S0";
    public const string S1 = "S1";
    public const string S1Before = "S1B";
    public const string S2 = "S2";

    public static IReadOnlyList<ReplaySetting> Settings(ReplayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return
        [
            new ReplaySetting(S0, S0, null, 0, false, SystemPromptExtras.None, TailPlacement.After),
            new ReplaySetting(S1, S1, options.S1WindowTokens, options.S1MaxThreads, false, SystemPromptExtras.IndexAndSkills, TailPlacement.After),
            new ReplaySetting(S1Before, S1, options.S1WindowTokens, options.S1MaxThreads, false, SystemPromptExtras.IndexAndSkills, TailPlacement.Before),
            new ReplaySetting(S2, S2, options.S2WindowTokens, options.S2MaxThreads, true, SystemPromptExtras.IndexSkillsAndTopics, TailPlacement.After),
        ];
    }

    public static IReadOnlyList<ReplayConfiguration> Configurations(ReplayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var settings = Settings(options);
        return [.. options.EffectiveModels.SelectMany(model => settings.Select(setting => new ReplayConfiguration(model, setting)))];
    }

    public static IReadOnlyList<ReplayComparison> Comparisons(ReplayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return
        [
            .. options.EffectiveModels.SelectMany(model => new[]
            {
                new ReplayComparison(model, S1, S0),
                new ReplayComparison(model, S2, S0),
                new ReplayComparison(model, S2, S1),
                new ReplayComparison(model, S1Before, S1),
            }),
        ];
    }

    /// <summary>The configuration with <paramref name="id"/> (<c>S1@model</c>).</summary>
    public static ReplayConfiguration Configuration(ReplayOptions options, string id) =>
        Configurations(options).Single(c => string.Equals(c.Id, id, StringComparison.Ordinal));
}
