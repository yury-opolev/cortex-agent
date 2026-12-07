namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>USD price of one model per million tokens; cache reads and writes are multiples of the input price.</summary>
public sealed class ModelPrice
{
    public ModelPrice()
    {
    }

    public ModelPrice(double inputPerMTok, double outputPerMTok)
    {
        this.InputPerMTok = inputPerMTok;
        this.OutputPerMTok = outputPerMTok;
    }

    public double InputPerMTok { get; set; } = 5;

    public double OutputPerMTok { get; set; } = 25;

    public double CacheReadMultiplier { get; set; } = 0.1;

    public double CacheWriteMultiplier { get; set; } = 1.25;
}

/// <summary>Values of <see cref="ReplayOptions.WorkingMemoryImplementation"/>.</summary>
public static class ReplayWorkingMemoryImplementations
{
    /// <summary>The shipped reflector through <see cref="ReplayWorkingMemoryReflectorAdapter"/>.</summary>
    public const string Real = "real";

    /// <summary>The harness's prototype (<see cref="PrototypeReplayWorkingMemory"/>), kept for an A/B against the real one.</summary>
    public const string Prototype = "prototype";

    public static readonly IReadOnlyList<string> All = [Real, Prototype];
}

/// <summary>
/// Replay evaluation of ambient mode (section <c>Evaluation:Replay</c>, spec 2026-12-05-replay-eval-design): which
/// models are compared, the judge, the window budgets, the working-memory lag and profile, the budget and prices.
/// </summary>
public sealed class ReplayOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "Evaluation:Replay";

    private static readonly string[] DefaultModels = ["claude-opus-5.5", "claude-sonnet-5.5"];
    private static readonly string[] DefaultPrivateChannels = ["webchat-default", "discord-dm", "discord-voice", "voice-default"];
    private static readonly int[] DefaultRetryBackoffSeconds = [5, 20, 60];

    /// <summary>
    /// Candidate models, each with its default thinking. Empty = <see cref="DefaultModels"/>; a configured list
    /// replaces the defaults (configuration binding appends to a pre-filled list, so the lists start empty).
    /// </summary>
    public List<string> Models { get; set; } = [];

    /// <summary>The models the run uses: the configured ones, else the defaults.</summary>
    public IReadOnlyList<string> EffectiveModels => this.Models.Count > 0 ? this.Models : DefaultModels;

    /// <summary>The channels that feed working memory: the configured ones, else the defaults.</summary>
    public IReadOnlyList<string> EffectivePrivateChannels => this.PrivateChannels.Count > 0 ? this.PrivateChannels : DefaultPrivateChannels;

    /// <summary>Pairwise judge and hygiene check.</summary>
    public string JudgeModel { get; set; } = "claude-opus-5.5";

    /// <summary>Model of the working-memory reflector (real or prototype); null = the agent's memory model.</summary>
    public string? WorkingMemoryModel { get; set; }

    /// <summary>Which reflector updates working memory: <c>real</c> (the shipped one) or <c>prototype</c> (A/B).</summary>
    public string WorkingMemoryImplementation { get; set; } = ReplayWorkingMemoryImplementations.Real;

    /// <summary><see cref="WorkingMemoryImplementation"/> as the canonical lower-case constant (configuration is case-insensitive); an unknown value stays as it is, for <see cref="Validate"/>.</summary>
    public string EffectiveWorkingMemoryImplementation =>
        ReplayWorkingMemoryImplementations.All.FirstOrDefault(i => string.Equals(i, this.WorkingMemoryImplementation?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? this.WorkingMemoryImplementation;

    /// <summary>Plays the owner in closed-loop simulations; null = <see cref="JudgeModel"/>.</summary>
    public string? SimulatorModel { get; set; }

    /// <summary>An update triggered by a turn is visible only to decision points at least this long after the turn completed.</summary>
    public int UpdateLagSeconds { get; set; } = 5;

    /// <summary>A silence this long splits a conversation into sessions.</summary>
    public int SessionGapMinutes { get; set; } = 60;

    /// <summary>A point whose previous message is at least this old is a "first reply after a pause" (cold cache).</summary>
    public int PauseMinutes { get; set; } = 5;

    /// <summary>Working memory is replayed from empty this long before a session.</summary>
    public int WorkingMemoryLookbackHours { get; set; } = 12;

    /// <summary>Threads untouched this long are not rendered and are removed at the next update.</summary>
    public int ThreadTtlHours { get; set; } = 12;

    /// <summary>Conversation history read before a session (the replay starts there without a digest).</summary>
    public int HistoryLookbackDays { get; set; } = 14;

    /// <summary>An over-budget window is cut in one step to this share of its budget.</summary>
    public double TrimRatio { get; set; } = 0.7;

    public int S1WindowTokens { get; set; } = 16_000;

    public int S2WindowTokens { get; set; } = 64_000;

    public int S1MaxThreads { get; set; } = 7;

    public int S2MaxThreads { get; set; } = 12;

    /// <summary>Memory content added to the S2 system prompt (index plus more topics and detail).</summary>
    public int S2MemoryDetailTokens { get; set; } = 40_000;

    /// <summary>Malfunction guard of the reflector output (never truncates).</summary>
    public int RunawayChars { get; set; } = 20_000;

    /// <summary>Decision points of one run (evenly sampled in time order when more).</summary>
    public int MaxPoints { get; set; } = 120;

    /// <summary>Pairs the owner grades to calibrate the judge.</summary>
    public int CalibrationPairs { get; set; } = 20;

    public int CalibrationSeed { get; set; } = 20261205;

    /// <summary>Owner turns of one closed-loop simulation.</summary>
    public int SimulationTurns { get; set; } = 10;

    /// <summary>Default budget: a runaway guard, not an expected cost. The run stops (resumable) when the metered spend —
    /// tokens × list <see cref="Prices"/>, not the provider's bill — reaches the confirmed budget.</summary>
    public double BudgetUsd { get; set; } = 1000;

    /// <summary>Attempts per generation or judgement (failures back off exponentially).</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>
    /// A step that failed transiently — provider error, timeout, HTTP 429/5xx, transport — after its own attempts (digest
    /// merge, working-memory update, generation, hygiene check, judgement) is retried this many times before the run stops
    /// resumably. Data-caused failures are never retried.
    /// </summary>
    public int TransientRetries { get; set; } = 3;

    /// <summary>Seconds to wait before each retry; null = 5, 20, 60. The last step repeats (configuration binding appends to an initialised array, so it starts null).</summary>
    public int[]? RetryBackoffSeconds { get; set; }

    /// <summary>The waits between retries: the configured ones, else 5 s, 20 s, 60 s.</summary>
    public IReadOnlyList<TimeSpan> EffectiveRetryBackoff =>
        [.. (this.RetryBackoffSeconds is { Length: > 0 } configured ? configured : DefaultRetryBackoffSeconds).Select(seconds => TimeSpan.FromSeconds(seconds))];

    /// <summary>How long one replayed digest merge may take (a live merge has 2 minutes); the replay runs for hours against a busy provider.</summary>
    public int DigestMergeTimeoutSeconds { get; set; } = 300;

    /// <summary>Channels whose turns feed working memory (never <c>discord-guild</c>); empty = the defaults, a configured list replaces them.</summary>
    public List<string> PrivateChannels { get; set; } = [];

    public Dictionary<string, ModelPrice> Prices { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude-opus-5.5"] = new ModelPrice(5, 25),
        ["claude-sonnet-5.5"] = new ModelPrice(3, 15),
    };

    /// <summary>Price of a model missing from <see cref="Prices"/> (deliberately the expensive one).</summary>
    public ModelPrice DefaultPrice { get; set; } = new(5, 25);

    /// <summary>Null when usable, else what to fix.</summary>
    public string? Validate()
    {
        var models = this.EffectiveModels;
        if (models.Any(string.IsNullOrWhiteSpace))
        {
            return "Evaluation:Replay:Models must not contain blank entries.";
        }

        if (models.Distinct(StringComparer.OrdinalIgnoreCase).Count() != models.Count)
        {
            return "Evaluation:Replay:Models must not list a model twice.";
        }

        var channels = this.EffectivePrivateChannels;
        if (channels.Any(string.IsNullOrWhiteSpace) || channels.Distinct(StringComparer.Ordinal).Count() != channels.Count)
        {
            return "Evaluation:Replay:PrivateChannels must not contain blank or duplicate entries.";
        }

        if (channels.Any(c => string.Equals(c.Trim(), "discord-guild", StringComparison.OrdinalIgnoreCase)))
        {
            return "Evaluation:Replay:PrivateChannels must not contain discord-guild (guild messages never feed working memory).";
        }

        if (this.TrimRatio is <= 0 or >= 1)
        {
            return "Evaluation:Replay:TrimRatio must be between 0 and 1 (exclusive).";
        }

        if (this.S1WindowTokens < 1000 || this.S2WindowTokens < this.S1WindowTokens)
        {
            return "Evaluation:Replay window budgets must satisfy 1000 <= S1WindowTokens <= S2WindowTokens.";
        }

        if (this.S1MaxThreads < 1 || this.S2MaxThreads < this.S1MaxThreads || this.MaxPoints < 1 || this.MaxAttempts < 1 || this.CalibrationPairs < 1)
        {
            return "Evaluation:Replay thread counts, MaxPoints, MaxAttempts and CalibrationPairs must be positive (S2MaxThreads >= S1MaxThreads).";
        }

        if (!ReplayWorkingMemoryImplementations.All.Contains(this.EffectiveWorkingMemoryImplementation, StringComparer.Ordinal))
        {
            return "Evaluation:Replay:WorkingMemoryImplementation must be real or prototype.";
        }

        if (this.TransientRetries is < 0 or > 10)
        {
            return "Evaluation:Replay:TransientRetries must be between 0 and 10.";
        }

        if (this.RetryBackoffSeconds is { } steps && steps.Any(seconds => seconds is < 1 or > 3600))
        {
            return "Evaluation:Replay:RetryBackoffSeconds values must be between 1 and 3600.";
        }

        if (this.DigestMergeTimeoutSeconds is < 30 or > 3600)
        {
            return "Evaluation:Replay:DigestMergeTimeoutSeconds must be between 30 and 3600.";
        }

        return this.BudgetUsd <= 0 ? "Evaluation:Replay:BudgetUsd must be positive." : null;
    }
}
