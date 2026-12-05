using Cortex.Contained.Agent.Host.Evaluation.Labelling;
using MemoryMcp.Core.Evaluation;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>One pair the owner judges: shown in a seeded random order; the judge's outcome is hidden until submitted.</summary>
public sealed record ReplayCalibrationItem(int Index, string ComparisonId, string PointId, bool ChallengerShownFirst, string JudgeOutcome, string? OwnerOutcome);

/// <summary>Agreement of the judge with the owner over the chosen items (Cohen's κ over baseline/tie/challenger).</summary>
public sealed record ReplayCalibrationResult(int Total, int Chosen, int Agreed, double? AgreementRate, double? Kappa);

/// <summary>The owner's calibration of the pairwise judge (spec §4): a stratified, seeded sample and the agreement.</summary>
public static class ReplayCalibration
{
    /// <summary>
    /// <paramref name="count"/> judged pairs, round-robin over the comparisons (each in a seeded hash order), each with a
    /// seeded A/B order. Excluded verdicts are never sampled.
    /// </summary>
    public static IReadOnlyList<ReplayCalibrationItem> Sample(IReadOnlyList<ReplayPairVerdict> verdicts, int count, int seed)
    {
        ArgumentNullException.ThrowIfNull(verdicts);
        var queues = verdicts.Where(v => v.Error is null)
            .GroupBy(v => v.ComparisonId, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new Queue<ReplayPairVerdict>(g.OrderBy(v => SeededHash.Rank(seed, v.ComparisonId + "|" + v.PointId), StringComparer.Ordinal)))
            .ToList();
        var picked = new List<ReplayCalibrationItem>();
        while (picked.Count < count && queues.Any(q => q.Count > 0))
        {
            foreach (var queue in queues.Where(q => q.Count > 0))
            {
                if (picked.Count == count)
                {
                    break;
                }

                var verdict = queue.Dequeue();
                var key = verdict.ComparisonId + "|" + verdict.PointId;
                var challengerFirst = string.CompareOrdinal(SeededHash.Rank(seed + 1, key), SeededHash.Rank(seed + 2, key)) < 0;
                picked.Add(new ReplayCalibrationItem(picked.Count, verdict.ComparisonId, verdict.PointId, challengerFirst, verdict.Winner, null));
            }
        }

        return picked;
    }

    /// <summary>The A/B/tie label of <paramref name="outcome"/> in the order the owner saw.</summary>
    public static string? DisplayChoice(string? outcome, bool challengerShownFirst) => outcome switch
    {
        ReplayOutcomes.Challenger => challengerShownFirst ? "A" : "B",
        ReplayOutcomes.Baseline => challengerShownFirst ? "B" : "A",
        ReplayOutcomes.Tie => "tie",
        _ => null,
    };

    /// <summary>The outcome of the owner's A/B/tie choice, or null when it is not one of them.</summary>
    public static string? OutcomeFromDisplay(string choice, bool challengerShownFirst) => choice switch
    {
        "A" => challengerShownFirst ? ReplayOutcomes.Challenger : ReplayOutcomes.Baseline,
        "B" => challengerShownFirst ? ReplayOutcomes.Baseline : ReplayOutcomes.Challenger,
        "tie" => ReplayOutcomes.Tie,
        _ => null,
    };

    public static ReplayCalibrationResult Agreement(IReadOnlyList<ReplayCalibrationItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var chosen = items.Where(i => i.OwnerOutcome is not null).ToList();
        var agreed = chosen.Count(i => string.Equals(i.OwnerOutcome, i.JudgeOutcome, StringComparison.Ordinal));
        double? kappa = null;
        if (chosen.Count >= 2)
        {
            var value = EvalStatistics.CohensKappa([.. chosen.Select(i => Code(i.JudgeOutcome))], [.. chosen.Select(i => Code(i.OwnerOutcome!))]);
            kappa = double.IsFinite(value) ? value : null;
        }

        return new ReplayCalibrationResult(items.Count, chosen.Count, agreed, chosen.Count == 0 ? null : (double)agreed / chosen.Count, kappa);
    }

    private static int Code(string outcome) => outcome switch
    {
        ReplayOutcomes.Baseline => 0,
        ReplayOutcomes.Tie => 1,
        _ => 2,
    };
}
