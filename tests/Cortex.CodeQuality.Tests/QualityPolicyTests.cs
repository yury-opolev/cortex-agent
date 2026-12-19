using Cortex.CodeQuality;

namespace Cortex.CodeQuality.Tests;

public sealed class QualityPolicyTests
{
    [Theory]
    [InlineData(false, 15, 80, 6, 0)]
    [InlineData(false, 16, 81, 7, 3)]
    [InlineData(true, 15, 160, 12, 0)]
    [InlineData(true, 16, 161, 13, 3)]
    public void Functions_EnforceInclusiveProductionAndTestLimits(
        bool isTest, int complexity, int lines, int parameters, int expected)
    {
        var item = new MetricItem("Demo.Run()", "demo.cs", 1, "function", isTest)
        {
            Complexity = complexity,
            CodeLines = lines,
            Parameters = parameters,
        };

        Assert.Equal(expected, QualityPolicy.Findings([item]).Count);
    }

    [Theory]
    [InlineData(false, 500, 0)]
    [InlineData(false, 501, 1)]
    [InlineData(true, 1000, 0)]
    [InlineData(true, 1001, 1)]
    public void Classes_EnforceInclusiveSizeLimits(bool isTest, int lines, int expected)
    {
        var item = new MetricItem("Demo", "demo.cs", 1, "type", isTest) { CodeLines = lines };

        Assert.Equal(expected, QualityPolicy.Findings([item]).Count);
    }

    [Fact]
    public void Baseline_RejectsNewAndWorsenedViolationsButAllowsImprovements()
    {
        var finding = new Finding("complexity", "Demo.Run()", "demo.cs", 1, 18, 15);
        var baseline = new Dictionary<string, int>(StringComparer.Ordinal) { [finding.Key] = 20 };

        Assert.Empty(QualityBaseline.Check([finding], baseline));
        Assert.NotEmpty(QualityBaseline.Check([finding with { Value = 21 }], baseline));
        Assert.NotEmpty(QualityBaseline.Check([finding with { Symbol = "Demo.New()" }], baseline));
    }

    [Fact]
    public void Baseline_RatchetCannotAddOrIncreaseAllowances()
    {
        var original = new Dictionary<string, int>(StringComparer.Ordinal) { ["complexity:Demo.Run()"] = 20 };
        var reduced = new Dictionary<string, int>(StringComparer.Ordinal) { ["complexity:Demo.Run()"] = 18 };
        var increased = new Dictionary<string, int>(StringComparer.Ordinal) { ["complexity:Demo.Run()"] = 21 };
        var expanded = new Dictionary<string, int>(StringComparer.Ordinal) { ["complexity:Demo.New()"] = 18 };

        Assert.Empty(QualityBaseline.CheckAllowances(reduced, original));
        Assert.NotEmpty(QualityBaseline.CheckAllowances(increased, original));
        Assert.NotEmpty(QualityBaseline.CheckAllowances(expanded, original));
    }
}
