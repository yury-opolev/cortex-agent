using System.Globalization;
using MemoryMcp.Core.Evaluation;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>A share with its 95% Wilson interval.</summary>
public sealed record ReplayRate(int Count, int Total, double Rate, double Low, double High)
{
    public static ReplayRate Of(int count, int total)
    {
        var (low, high) = EvalStatistics.WilsonInterval(count, total);
        return new ReplayRate(count, total, total == 0 ? 0 : (double)count / total, low, high);
    }
}

/// <summary>Wins, ties and losses from the challenger's side.</summary>
public sealed record ReplayWtl(int Wins, int Ties, int Losses);

/// <summary>One comparison (challenger vs baseline, one model) over every judged point.</summary>
public sealed record ReplayComparisonResult(
    string Id,
    string Model,
    string Challenger,
    string Baseline,
    int Wins,
    int Ties,
    int Losses,
    int Excluded,
    ReplayRate WinRate,
    ReplayRate LossRate,
    double SignTestP,
    IReadOnlyDictionary<string, ReplayWtl> Criteria,
    IReadOnlyDictionary<string, ReplayWtl> BySessionType);

/// <summary>One configuration's cost, speed and hygiene.</summary>
public sealed record ReplayConfigurationMetrics(
    string Id,
    int Generations,
    int Errors,
    double PromptTokensMean,
    double CacheShare,
    double CostUsd,
    double TtftP50Ms,
    double TtftP95Ms,
    double TotalP50Ms,
    double TotalP95Ms,
    int PausePoints,
    double PauseTtftP50Ms,
    double PauseTtftP95Ms,
    int ToolCalls,
    ReplayRate BlockConfusion,
    ReplayRate? Overuse);

/// <summary>The report (ids and numbers only; stored sealed, shown in the Bridge).</summary>
/// <param name="KnowledgeLaterTouched">Memories created before the sessions but changed after their start: counted in the topic index, their current text never shown.</param>
/// <param name="Limitations">Known limits of the reconstruction, stated next to the results.</param>
/// <param name="Simulations">Closed-loop simulations (illustrations, not evidence), or null when none ran.</param>
/// <param name="WorkingMemoryImplementation">The reflector that built working memory (<c>real</c> or <c>prototype</c>).</param>
public sealed record ReplayReport(
    string RunId,
    DateTimeOffset BuiltAt,
    int Sessions,
    int Points,
    double SpentUsd,
    IReadOnlyList<ReplayComparisonResult> Comparisons,
    IReadOnlyList<ReplayConfigurationMetrics> Configurations,
    ReplayCalibrationResult? Calibration,
    int KnowledgeLaterTouched,
    IReadOnlyList<string> Limitations,
    IReadOnlyList<ReplaySimulationSummary>? Simulations = null,
    string? WorkingMemoryImplementation = null);

/// <summary>
/// Builds the report (spec §5): per comparison wins/ties/losses with 95% Wilson intervals and a sign test, per
/// criterion and per session type; per configuration prompt tokens, cache share, cost, latency p50/p95 (all points and
/// first replies after a pause), tool calls, block-confusion and over-use rates; the owner calibration once submitted;
/// and the known limitations of the reconstruction.
/// </summary>
public static class ReplayReportBuilder
{
    /// <summary>Known limits of the reconstruction (the same for every configuration, so comparisons stay fair).</summary>
    public static readonly IReadOnlyList<string> Limitations =
    [
        "The personality, self-notes, skills and system prompt are read as of today, not as of each decision point; this is the same for every configuration.",
        "Timers, scheduled tasks, subagents and plans as they were are not reconstructable and are left out of the state snapshot for every configuration.",
        "Tool results are not stored in the message history, so the replayed conversations show tool calls without their results for every configuration.",
        "Memories changed by consolidation after a session started are counted in the topic index but their current text is never shown.",
    ];

    public static ReplayReport Build(
        string runId,
        DateTimeOffset builtAt,
        IReadOnlyList<ReplaySession> sessions,
        IReadOnlyList<DecisionPoint> points,
        IReadOnlyList<ReplayGeneration> generations,
        IReadOnlyList<ReplayHygieneVerdict> hygiene,
        IReadOnlyList<ReplayPairVerdict> verdicts,
        IReadOnlyList<ReplayCalibrationItem>? calibration,
        IReadOnlyList<ReplayComparison> comparisons,
        IReadOnlyList<ReplayConfiguration> configurations,
        double spentUsd,
        int knowledgeLaterTouched = 0,
        IReadOnlyList<ReplaySimulation>? simulations = null,
        string? workingMemoryImplementation = null,
        int sessionsWithoutEventLines = 0)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(generations);
        ArgumentNullException.ThrowIfNull(hygiene);
        ArgumentNullException.ThrowIfNull(verdicts);
        ArgumentNullException.ThrowIfNull(comparisons);
        ArgumentNullException.ThrowIfNull(configurations);
        var types = points.ToDictionary(p => p.Id, p => p.SessionType, StringComparer.Ordinal);
        return new ReplayReport(
            runId,
            builtAt,
            sessions.Count,
            points.Count,
            spentUsd,
            [.. comparisons.Select(c => Compare(c, verdicts, types))],
            [.. configurations.Select(c => Metrics(c.Id, generations, hygiene))],
            calibration is null ? null : ReplayCalibration.Agreement(calibration),
            knowledgeLaterTouched,
            [.. Limitations, .. WorkingMemoryLimitations(workingMemoryImplementation, sessions.Count, sessionsWithoutEventLines)],
            simulations is null || simulations.Count == 0 ? null : simulations.Select(ReplaySimulationSummary.Of).ToList(),
            workingMemoryImplementation);
    }

    /// <summary>What differs from live in the working-memory input, the same for every configuration.</summary>
    internal static IReadOnlyList<string> WorkingMemoryLimitations(string? implementation, int sessions, int sessionsWithoutEventLines)
    {
        if (implementation == ReplayWorkingMemoryImplementations.Prototype)
        {
            return ["Working memory was built by the harness's prototype reflector (its own prompt, message lines only), not by the shipped one."];
        }

        return sessionsWithoutEventLines > 0
            ? [string.Create(CultureInfo.InvariantCulture, $"{sessionsWithoutEventLines} of {sessions} sessions have no tool-result or delivery events in the event log, so their working-memory input has message lines only (live also reads those lines).")]
            : [];
    }

    /// <summary>Builds the report from everything the run stored and stores it.</summary>
    public static ReplayReport BuildFromStore(ReplayRunStore store, ReplayOptions options, ReplayRunState state, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(state);
        var report = Build(
            state.RunId,
            now,
            store.Read<List<ReplaySession>>(ReplayKinds.Sessions, "selected") ?? [],
            store.Read<List<DecisionPoint>>(ReplayKinds.Points, "all") ?? [],
            store.ReadAll<ReplayGeneration>(ReplayKinds.Generations),
            store.ReadAll<ReplayHygieneVerdict>(ReplayKinds.Hygiene),
            store.ReadAll<ReplayPairVerdict>(ReplayKinds.Judgements),
            state.CalibrationSubmitted ? store.Read<List<ReplayCalibrationItem>>(ReplayKinds.Calibration, "items") : null,
            ReplayMatrix.Comparisons(options),
            ReplayMatrix.Configurations(options),
            state.SpentUsd,
            state.KnowledgeLaterTouched,
            store.ReadAll<ReplaySimulation>(ReplayKinds.Simulations),
            state.WorkingMemoryImplementation,
            state.SessionsWithoutEventLines.Count);
        store.Write(ReplayKinds.Report, "report", report);
        return report;
    }

    private static ReplayComparisonResult Compare(ReplayComparison comparison, IReadOnlyList<ReplayPairVerdict> verdicts, Dictionary<string, string> types)
    {
        var all = verdicts.Where(v => string.Equals(v.ComparisonId, comparison.Id, StringComparison.Ordinal)).ToList();
        var valid = all.Where(v => v.Error is null).ToList();
        var outcome = Count(valid.Select(v => v.Winner));
        var criteria = ReplayCriteria.All.ToDictionary(c => c, c => Count(valid.Select(v => v.Criteria.TryGetValue(c, out var o) ? o : ReplayOutcomes.Tie)), StringComparer.Ordinal);
        var bySession = valid.GroupBy(v => types.TryGetValue(v.PointId, out var t) ? t : ReplaySessionTypes.Other, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => Count(g.Select(v => v.Winner)), StringComparer.Ordinal);
        return new ReplayComparisonResult(
            comparison.Id, comparison.Model, comparison.ChallengerId, comparison.BaselineId,
            outcome.Wins, outcome.Ties, outcome.Losses, all.Count - valid.Count,
            ReplayRate.Of(outcome.Wins, valid.Count), ReplayRate.Of(outcome.Losses, valid.Count),
            EvalStatistics.SignTestTwoSided(outcome.Wins, outcome.Losses), criteria, bySession);
    }

    private static ReplayConfigurationMetrics Metrics(string id, IReadOnlyList<ReplayGeneration> generations, IReadOnlyList<ReplayHygieneVerdict> hygiene)
    {
        var all = generations.Where(g => string.Equals(g.ConfigurationId, id, StringComparison.Ordinal)).ToList();
        var ok = all.Where(g => g.Error is null).ToList();
        var input = ok.Sum(g => (long)g.TotalInputTokens);
        var ttft = ok.Where(g => g.TtftMs is not null).Select(g => g.TtftMs!.Value).ToList();
        var total = ok.Select(g => g.TotalMs).ToList();
        var pause = ok.Where(g => g.AfterPause && g.TtftMs is not null).Select(g => g.TtftMs!.Value).ToList();
        var checks = hygiene.Where(h => string.Equals(h.ConfigurationId, id, StringComparison.Ordinal) && h.Error is null).ToList();
        var overuse = checks.Where(h => h.Overuse is not null).ToList();
        return new ReplayConfigurationMetrics(
            id,
            all.Count,
            all.Count - ok.Count,
            ok.Count == 0 ? 0 : ok.Average(g => (double)g.TotalInputTokens),
            input == 0 ? 0 : (double)ok.Sum(g => (long)g.CacheReadTokens) / input,
            all.Sum(g => g.CostUsd),
            EvalStatistics.Percentile(ttft, 50),
            EvalStatistics.Percentile(ttft, 95),
            EvalStatistics.Percentile(total, 50),
            EvalStatistics.Percentile(total, 95),
            ok.Count(g => g.AfterPause),
            EvalStatistics.Percentile(pause, 50),
            EvalStatistics.Percentile(pause, 95),
            ok.Sum(g => g.ToolCalls.Count),
            ReplayRate.Of(checks.Count(h => h.BlockConfusion), checks.Count),
            overuse.Count == 0 ? null : ReplayRate.Of(overuse.Count(h => h.Overuse == true), overuse.Count));
    }

    private static ReplayWtl Count(IEnumerable<string> outcomes)
    {
        var list = outcomes.ToList();
        return new ReplayWtl(
            list.Count(o => o == ReplayOutcomes.Challenger),
            list.Count(o => o == ReplayOutcomes.Tie),
            list.Count(o => o == ReplayOutcomes.Baseline));
    }
}
