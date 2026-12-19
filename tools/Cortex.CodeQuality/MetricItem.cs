namespace Cortex.CodeQuality;

public sealed record MetricItem(
    string Symbol, string File, int Line, string Kind, bool IsTest)
{
    public int Complexity { get; init; }
    public int CodeLines { get; init; }
    public int Parameters { get; init; }
}

public sealed record Finding(
    string Metric, string Symbol, string File, int Line, int Value, int Limit)
{
    public string Key => $"{this.Metric}:{this.Symbol}";
}
