namespace Cortex.Contained.Contracts.Hub;

/// <summary>
/// The replay evaluation of ambient mode (Recall page → "Replay evaluation"): find and confirm sessions, see the cost
/// estimate, start/resume/cancel the run, calibrate the judge on sampled pairs and read the report. Runs inside the
/// agent (the encrypted history is only readable there). Part of the composed <see cref="IAgentHub"/>.
/// </summary>
public interface IReplayEvaluationHub
{
    /// <summary>Status, candidates, estimate, progress, calibration progress and the report (ids and numbers only).</summary>
    Task<ReplayEvaluationDto> GetReplayEvaluation();

    /// <summary>Finds candidate sessions (date range per conversation, optionally a topic) and keeps them for confirmation.</summary>
    Task<ReplayEvaluationDto> FindReplaySessions(ReplayFindRequestDto request);

    /// <summary>Confirm, start, resume, cancel, simulate or submit the calibration (<see cref="ReplayActions"/>).</summary>
    Task<ReplayCommandResultDto> ControlReplayEvaluation(ReplayCommandDto command);

    /// <summary>A calibration pair by index (blind until submitted) or any judged pair by comparison and point (decrypted text, shown once).</summary>
    Task<ReplayPairDto> GetReplayPair(ReplayPairRequestDto request);

    /// <summary>Records the owner's choice (A, B, tie, or null to clear) for a calibration pair.</summary>
    Task<ReplayEvaluationDto> SubmitReplayChoice(ReplayChoiceDto choice);

    /// <summary>A closed-loop simulation transcript (decrypted text, shown once; only after the calibration is submitted).</summary>
    Task<ReplaySimulationDto> GetReplaySimulation(ReplaySimulationRequestDto request);
}

/// <summary>Values of <see cref="ReplayCommandDto.Action"/>.</summary>
public static class ReplayActions
{
    public const string Confirm = "confirm";
    public const string Start = "start";
    public const string Resume = "resume";
    public const string Cancel = "cancel";
    public const string Simulate = "simulate";
    public const string SubmitCalibration = "submit-calibration";
}

/// <summary>One way to ask for sessions.</summary>
/// <param name="Type"><c>gym</c>, <c>ai-topics</c>, <c>hardware</c> or <c>other</c>.</param>
/// <param name="ConversationId">Stored channel key (<c>discord-voice</c>, <c>discord-dm</c>, <c>webchat-default</c>, <c>voice-default</c>; <c>discord-voice-default</c> is accepted as an alias of <c>discord-voice</c>); null only with a topic.</param>
public sealed record ReplaySessionQueryDto(string Type, string? ConversationId, DateTimeOffset From, DateTimeOffset To, string? Topic);

public sealed record ReplayFindRequestDto
{
    public IReadOnlyList<ReplaySessionQueryDto> Queries { get; init; } = [];
}

/// <summary>A candidate session (no message text).</summary>
public sealed record ReplaySessionDto(string Id, string Type, string ConversationId, string ChannelId, DateTimeOffset From, DateTimeOffset To, int OwnerMessages, int Messages);

/// <summary>The pre-run estimate (an upper bound without cache discounts).</summary>
public sealed record ReplayEstimateDto(int Points, int Generations, int JudgeCalls, int HygieneCalls, int WorkingMemoryCalls, int DigestCalls, double Usd);

public sealed record ReplayCalibrationProgressDto(int Total, int Chosen, bool Submitted);

/// <summary>The replay evaluation as the Bridge shows it (ids, numbers and the report JSON only).</summary>
public sealed record ReplayEvaluationDto
{
    /// <summary><c>none</c>, <c>confirmed</c>, <c>running</c>, <c>stopped</c>, <c>cancelled</c> or <c>completed</c>.</summary>
    public string Status { get; init; } = "none";

    public string? RunId { get; init; }

    public string? Phase { get; init; }

    public string? Message { get; init; }

    /// <summary>State of the latest <c>replay-eval</c> job, or null.</summary>
    public string? JobState { get; init; }

    public IReadOnlyList<ReplaySessionDto> Candidates { get; init; } = [];

    public IReadOnlyList<string> Selected { get; init; } = [];

    public ReplayEstimateDto? Estimate { get; init; }

    public double BudgetUsd { get; init; }

    public double SpentUsd { get; init; }

    public int Points { get; init; }

    public int Generated { get; init; }

    public int HygieneChecked { get; init; }

    public int Judged { get; init; }

    /// <summary>Memories changed after a session started that were only counted in the topic index (never shown to the models).</summary>
    public int KnowledgeLaterTouched { get; init; }

    public IReadOnlyList<string> Models { get; init; } = [];

    public string? JudgeModel { get; init; }

    public IReadOnlyList<string> Configurations { get; init; } = [];

    public IReadOnlyList<string> Comparisons { get; init; } = [];

    public IReadOnlyList<string> PointIds { get; init; } = [];

    public ReplayCalibrationProgressDto Calibration { get; init; } = new(0, 0, false);

    /// <summary>The report (JSON of ids and numbers), or null before the first one.</summary>
    public string? ReportJson { get; init; }
}

public sealed record ReplayCommandDto
{
    public required string Action { get; init; }

    public IReadOnlyList<string> SessionIds { get; init; } = [];

    public double? BudgetUsd { get; init; }
}

public sealed record ReplayCommandResultDto
{
    public bool Ok { get; init; }

    public string? Error { get; init; }

    public required ReplayEvaluationDto Run { get; init; }
}

/// <summary>Either <see cref="Index"/> (a calibration pair) or <see cref="ComparisonId"/> and <see cref="PointId"/>.</summary>
public sealed record ReplayPairRequestDto
{
    public int? Index { get; init; }

    public string? ComparisonId { get; init; }

    public string? PointId { get; init; }
}

/// <summary>One reply of a pair; <see cref="Label"/> (the configuration) only when the pair is opened by key.</summary>
public sealed record ReplayCandidateDto(string? Text, IReadOnlyList<string> ToolCalls, string? Label);

/// <summary>A pair with its context (decrypted text: shown once, never cached or logged).</summary>
public sealed record ReplayPairDto
{
    public bool Exists { get; init; }

    public string? Message { get; init; }

    public int? Index { get; init; }

    public int Total { get; init; }

    public string? ComparisonId { get; init; }

    public string? PointId { get; init; }

    public string Channel { get; init; } = string.Empty;

    public string RecentContext { get; init; } = string.Empty;

    public string OwnerMessage { get; init; } = string.Empty;

    public string? RealReply { get; init; }

    public string? NextOwnerMessage { get; init; }

    public ReplayCandidateDto? A { get; init; }

    public ReplayCandidateDto? B { get; init; }

    /// <summary>The owner's choice in display terms (A, B, tie).</summary>
    public string? OwnerChoice { get; init; }

    /// <summary>The judge's choice: display terms for calibration pairs (only once submitted), the winner for pairs opened by key.</summary>
    public string? JudgeChoice { get; init; }

    public string? JudgeReason { get; init; }
}

/// <summary>The owner's choice for calibration pair <see cref="Index"/>: <c>A</c>, <c>B</c>, <c>tie</c> or null.</summary>
public sealed record ReplayChoiceDto(int Index, string? Choice);

/// <summary>A simulation by session and configuration (<c>S1@claude-opus-5.5</c>).</summary>
public sealed record ReplaySimulationRequestDto(string SessionId, string ConfigurationId);

/// <summary>One simulated turn; tool calls as <c>name arguments</c> (answered by stubs, never run).</summary>
public sealed record ReplaySimulatedTurnDto(string OwnerMessage, string? Reply, IReadOnlyList<string> ToolCalls);

/// <summary>A closed-loop simulation transcript (an illustration, not evidence).</summary>
public sealed record ReplaySimulationDto
{
    public bool Exists { get; init; }

    public string? Message { get; init; }

    public string? SessionId { get; init; }

    public string? ConfigurationId { get; init; }

    public string? StopReason { get; init; }

    public IReadOnlyList<ReplaySimulatedTurnDto> Turns { get; init; } = [];
}
