using Cortex.Contained.Agent.Host.Evaluation.Replay;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayMatrixTests
{
    private readonly ReplayOptions options = new();

    [Fact]
    public void Configurations_DefaultOptions_TwoModelsTimesFourSettings()
    {
        var configurations = ReplayMatrix.Configurations(this.options);

        Assert.Equal(8, configurations.Count);
        Assert.Contains(configurations, c => c.Id == "S0@claude-opus-5.5");
        Assert.Contains(configurations, c => c.Id == "S1B@claude-sonnet-5.5");
    }

    [Fact]
    public void Settings_S1B_SharesTheS1StateButPlacesTheBlocksBefore()
    {
        var settings = ReplayMatrix.Settings(this.options).ToDictionary(s => s.Id);

        Assert.Equal("S1", settings["S1B"].StateKey);
        Assert.Equal(TailPlacement.Before, settings["S1B"].Placement);
        Assert.Equal(TailPlacement.After, settings["S1"].Placement);
        Assert.Equal(16_000, settings["S1B"].WindowTokens);
        Assert.Null(settings["S0"].WindowTokens);
        Assert.False(settings["S0"].HasWorkingMemory);
        Assert.Equal(12, settings["S2"].WorkingMemoryThreads);
        Assert.True(settings["S2"].RichWorkingMemory);
        Assert.Equal(SystemPromptExtras.IndexSkillsAndTopics, settings["S2"].Extras);
    }

    [Fact]
    public void Comparisons_PerModel_PlacementOnlyOnS1()
    {
        var comparisons = ReplayMatrix.Comparisons(this.options);

        Assert.Equal(8, comparisons.Count);
        var opus = comparisons.Where(c => c.Model == "claude-opus-5.5").Select(c => c.Id).ToList();
        Assert.Equal(["S1-vs-S0@claude-opus-5.5", "S2-vs-S0@claude-opus-5.5", "S2-vs-S1@claude-opus-5.5", "S1B-vs-S1@claude-opus-5.5"], opus);
        Assert.Equal("S1B@claude-opus-5.5", comparisons.Single(c => c.Id == "S1B-vs-S1@claude-opus-5.5").ChallengerId);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.0)]
    public void Validate_TrimRatioOutsideTheOpenUnitInterval_ReturnsAnError(double ratio)
    {
        Assert.NotNull(new ReplayOptions { TrimRatio = ratio }.Validate());
    }

    [Fact]
    public void Validate_Defaults_ReturnsNull()
    {
        Assert.Null(this.options.Validate());
    }
}
