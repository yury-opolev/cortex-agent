namespace Cortex.CodeQuality;

public static class QualityBaseline
{
    public static IReadOnlyList<string> Check(IEnumerable<Finding> findings, IReadOnlyDictionary<string, int> baseline)
        => findings
            .Where(f => !baseline.TryGetValue(f.Key, out var allowed) || f.Value > allowed)
            .Select(f => $"{f.File}({f.Line}): error CQ001: {f.Metric} {f.Value} exceeds {f.Limit} "
                + $"(legacy allowance {baseline.GetValueOrDefault(f.Key, f.Limit)}): {f.Symbol}")
            .ToArray();

    public static IReadOnlyList<string> CheckAllowances(
        IReadOnlyDictionary<string, int> current, IReadOnlyDictionary<string, int> original)
        => current
            .Where(entry => !original.TryGetValue(entry.Key, out var allowed) || entry.Value > allowed)
            .Select(entry => $"Baseline cannot add or increase allowance: {entry.Key} = {entry.Value}")
            .ToArray();
}
