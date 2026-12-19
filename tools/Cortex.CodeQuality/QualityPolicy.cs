namespace Cortex.CodeQuality;

public static class QualityPolicy
{
    public static IReadOnlyList<Finding> Findings(IEnumerable<MetricItem> items)
    {
        var findings = new List<Finding>();
        foreach (var item in items)
        {
            var multiplier = item.IsTest ? 2 : 1;
            if (item.Kind == "type")
            {
                Add("class-lines", item.CodeLines, 500 * multiplier, item, findings);
                continue;
            }

            Add("complexity", item.Complexity, 15, item, findings);
            Add("function-lines", item.CodeLines, 80 * multiplier, item, findings);
            Add("parameters", item.Parameters, 6 * multiplier, item, findings);
        }

        return findings;
    }

    private static void Add(string metric, int value, int limit, MetricItem item, List<Finding> findings)
    {
        if (value > limit)
        {
            findings.Add(new Finding(metric, item.Symbol, item.File, item.Line, value, limit));
        }
    }
}
