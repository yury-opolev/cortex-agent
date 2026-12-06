using Cortex.Contained.Agent.Host.Evaluation.Replay;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayReportTests
{
    private const string C = ReplayOutcomes.Challenger;
    private const string B = ReplayOutcomes.Baseline;
    private const string T = ReplayOutcomes.Tie;
    private static readonly DateTimeOffset At = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
    private static readonly ReplayOptions Options = new() { Models = ["m"] };
    private static readonly string[] ComparisonIds = ["S1-vs-S0@m", "S2-vs-S0@m", "S2-vs-S1@m"];
    private static readonly string[] PointIds = ["p0", "p1", "p2"];
    private static readonly string[] AllOutcomes = [C, B, T];

    private static DecisionPoint Point(string id, string type) => new(id, "s", type, "discord-dm", "discord-dm", 1, At, false, "x", null, null, string.Empty);

    private static ReplayPairVerdict Verdict(string pointId, string winner, string comparison = "S1-vs-S0@m", string? error = null) =>
        new(comparison, pointId, "S1@m", "S0@m", winner, ReplayCriteria.All.ToDictionary(c => c, c => c == ReplayCriteria.Action ? T : winner), null, null, error);

    private static ReplayGeneration Generation(string pointId, string configuration, int prompt, int cacheRead, double ttft, bool pause = false, string? error = null) =>
        new(pointId, configuration, "m", configuration.Split('@')[0], "t", [], prompt, cacheRead, 0, 10, ttft, ttft * 2, 0.01, pause, "s", null, error);

    private static ReplayReport Build(IReadOnlyList<DecisionPoint> points, IReadOnlyList<ReplayGeneration> generations, IReadOnlyList<ReplayHygieneVerdict> hygiene, IReadOnlyList<ReplayPairVerdict> verdicts, IReadOnlyList<ReplayCalibrationItem>? calibration = null) =>
        ReplayReportBuilder.Build("r1", At, [], points, generations, hygiene, verdicts, calibration, ReplayMatrix.Comparisons(Options), ReplayMatrix.Configurations(Options), 1.5, knowledgeLaterTouched: 2);

    [Fact]
    public void Build_WinsTiesAndLosses_WithWilsonIntervalsAndBreakdowns()
    {
        var points = new[] { Point("p0", "gym"), Point("p1", "gym"), Point("p2", "gym"), Point("p3", "hardware"), Point("p4", "hardware"), Point("p5", "hardware") };
        var verdicts = new[] { Verdict("p0", C), Verdict("p1", C), Verdict("p2", C), Verdict("p3", T), Verdict("p4", B), Verdict("p5", T, error: "no_valid_answer") };

        var report = Build(points, [], [], verdicts);

        var result = report.Comparisons.Single(c => c.Id == "S1-vs-S0@m");
        Assert.Equal((3, 1, 1, 1), (result.Wins, result.Ties, result.Losses, result.Excluded));
        Assert.Equal(0.6, result.WinRate.Rate, 9);
        Assert.True(result.WinRate.Low < 0.6 && result.WinRate.High > 0.6);
        Assert.Equal(new ReplayWtl(3, 0, 0), result.BySessionType["gym"]);
        Assert.Equal(new ReplayWtl(0, 1, 1), result.BySessionType["hardware"]);
        Assert.Equal(new ReplayWtl(0, 5, 0), result.Criteria[ReplayCriteria.Action]);
        Assert.Equal(new ReplayWtl(3, 1, 1), result.Criteria[ReplayCriteria.Thread]);
        Assert.Null(report.Calibration);
    }

    [Fact]
    public void Build_ConfigurationMetrics_TokensCacheCostLatencyAndHygieneRates()
    {
        var generations = new[]
        {
            Generation("p0", "S1@m", 200, 800, 100),
            Generation("p1", "S1@m", 1000, 0, 300, pause: true),
            Generation("p2", "S1@m", 0, 0, 0, error: "HTTP 529"),
        };
        var hygiene = new[]
        {
            new ReplayHygieneVerdict("p0", "S1@m", true, false, null, null),
            new ReplayHygieneVerdict("p1", "S1@m", false, true, null, null),
            new ReplayHygieneVerdict("p0", "S0@m", false, null, null, null),
        };

        var report = Build([Point("p0", "gym"), Point("p1", "gym"), Point("p2", "gym")], generations, hygiene, []);

        var s1 = report.Configurations.Single(c => c.Id == "S1@m");
        Assert.Equal((3, 1), (s1.Generations, s1.Errors));
        Assert.Equal(1000, s1.PromptTokensMean, 9);
        Assert.Equal(0.4, s1.CacheShare, 9);
        Assert.Equal((100d, 300d), (s1.TtftP50Ms, s1.TtftP95Ms));
        Assert.Equal((1, 300d), (s1.PausePoints, s1.PauseTtftP50Ms));
        Assert.Equal(0.03, s1.CostUsd, 9);
        Assert.Equal(0.5, s1.BlockConfusion.Rate, 9);
        Assert.Equal((1, 2), (s1.Overuse!.Count, s1.Overuse.Total));
        Assert.Null(report.Configurations.Single(c => c.Id == "S0@m").Overuse);
    }

    [Fact]
    public void Build_StatesTheKnownLimitationsAndTheMemoriesOnlyCounted()
    {
        var report = Build([], [], [], []);

        Assert.Equal(2, report.KnowledgeLaterTouched);
        Assert.Contains(report.Limitations, l => l.Contains("personality", StringComparison.OrdinalIgnoreCase) && l.Contains("as of today", StringComparison.OrdinalIgnoreCase) && l.Contains("every configuration", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(ReplayReportBuilder.Limitations, report.Limitations);
    }

    [Fact]
    public void Sample_RoundRobinAcrossComparisons_Deterministic()
    {
        var verdicts = ComparisonIds.SelectMany(c => PointIds.Select(p => Verdict(p, C, c))).ToList();

        var first = ReplayCalibration.Sample(verdicts, 4, 7);
        var again = ReplayCalibration.Sample(verdicts, 4, 7);

        Assert.Equal(first, again);
        Assert.Equal([0, 1, 2, 3], first.Select(i => i.Index));
        Assert.Equal(3, first.Take(3).Select(i => i.ComparisonId).Distinct().Count());
        Assert.All(first, i => Assert.Equal(C, i.JudgeOutcome));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DisplayChoice_RoundTripsThroughOutcome(bool challengerFirst)
    {
        foreach (var outcome in AllOutcomes)
        {
            Assert.Equal(outcome, ReplayCalibration.OutcomeFromDisplay(ReplayCalibration.DisplayChoice(outcome, challengerFirst)!, challengerFirst));
        }

        Assert.Equal(challengerFirst ? "A" : "B", ReplayCalibration.DisplayChoice(C, challengerFirst));
        Assert.Null(ReplayCalibration.OutcomeFromDisplay("C", challengerFirst));
    }

    [Fact]
    public void Agreement_ChosenItemsOnly_ShareAndKappa()
    {
        var items = new[]
        {
            new ReplayCalibrationItem(0, "x", "p0", true, C, C),
            new ReplayCalibrationItem(1, "x", "p1", true, T, B),
            new ReplayCalibrationItem(2, "x", "p2", true, B, B),
            new ReplayCalibrationItem(3, "x", "p3", true, T, null),
        };

        var agreement = ReplayCalibration.Agreement(items);

        Assert.Equal((4, 3, 2), (agreement.Total, agreement.Chosen, agreement.Agreed));
        Assert.Equal(2.0 / 3, agreement.AgreementRate!.Value, 9);
        Assert.Equal(0.5, agreement.Kappa!.Value, 9);
    }
}
