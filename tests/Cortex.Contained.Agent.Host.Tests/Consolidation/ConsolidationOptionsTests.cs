using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class ConsolidationOptionsTests
{
    [Fact]
    public void Defaults_AreValid_AndParseTheWindow()
    {
        var options = new ConsolidationOptions();

        Assert.Empty(options.Validate());
        Assert.True(options.TryGetWindow(out var start, out var end));
        Assert.Equal(new TimeOnly(3, 30), start);
        Assert.Equal(new TimeOnly(6, 0), end);
        Assert.False(options.AutoApplyLowRisk);
    }

    [Theory]
    [InlineData("3:30", "06:00")]
    [InlineData("03:30", "6am")]
    [InlineData("04:00", "04:00")]
    public void Validate_BadWindow_ReportsAnError(string start, string end)
    {
        var options = new ConsolidationOptions { StartTime = start, WindowEnd = end };

        Assert.NotEmpty(options.Validate());
        Assert.False(options.TryGetWindow(out _, out _));
    }

    [Fact]
    public void Validate_OutOfRangeNumbers_AreReported()
    {
        var options = new ConsolidationOptions { MaxLlmCalls = -1, HygieneMinSimilarity = 1.5, MaxInvalidationsPerNight = 99, ProposalTtlDays = 0 };

        Assert.Equal(4, options.Validate().Count);
    }

    [Fact]
    public void FundamentalHeadingList_SplitsOnPipes()
    {
        var options = new ConsolidationOptions { FundamentalHeadings = " Rules | Grounding ||" };

        var headings = options.FundamentalHeadingList();

        Assert.Equal(2, headings.Count);
        Assert.Equal("Rules", headings[0]);
        Assert.Equal("Grounding", headings[1]);
    }

    [Fact]
    public void StepCapMap_MapsEveryLlmStep()
    {
        var caps = new ConsolidationOptions().StepCapMap();

        Assert.Equal(25, caps[ConsolidationSteps.Hygiene]);
        Assert.Equal(15, caps[ConsolidationSteps.Digests]);
        Assert.Equal(12, caps[ConsolidationSteps.Review]);
        Assert.Equal(4, caps[ConsolidationSteps.Curate]);
        Assert.Equal(12, caps[ConsolidationSteps.Verify]);
        Assert.False(caps.ContainsKey(ConsolidationSteps.Hooks));
    }

    [Fact]
    public void PausedStepSet_SplitsOnPipes_AndNeverContainsHooks()
    {
        var options = new ConsolidationOptions { PausedSteps = " review | hooks ||memory_verify" };

        var paused = options.PausedStepSet();

        Assert.Equal(2, paused.Count);
        Assert.Contains(ConsolidationSteps.Review, paused);
        Assert.Contains(ConsolidationSteps.Verify, paused);
    }

    [Theory]
    [InlineData("hooks")]
    [InlineData("review|dreaming")]
    public void Validate_BadPausedSteps_ReportsOneError(string paused)
    {
        var options = new ConsolidationOptions { PausedSteps = paused };

        Assert.Single(options.Validate());
    }

    [Fact]
    public void Validate_EmptyPausedSteps_IsValid_AndPausesNothing()
    {
        var options = new ConsolidationOptions { PausedSteps = string.Empty };

        Assert.Empty(options.Validate());
        Assert.Empty(options.PausedStepSet());
    }

    [Fact]
    public void Validate_OutOfRangeVerifyOptions_AreReported()
    {
        var options = new ConsolidationOptions { MaxVerifyChangesPerNight = -1, VerifyMaxMemoriesPerChunk = 0 };

        Assert.Equal(2, options.Validate().Count);
    }

    [Fact]
    public void MemoryIndex_Defaults_OneCallAndTheRunawayGuard()
    {
        var options = new ConsolidationOptions();

        Assert.Equal(1, options.StepCaps.Index);
        Assert.Equal(1, options.StepCapMap()[ConsolidationSteps.Index]);
        Assert.Equal(30_000, options.MemoryIndexRunawayChars);
        Assert.Empty(options.Validate());
    }

    [Fact]
    public void Order_PutsTheIndexAfterVerifyAndBeforeDigests()
    {
        Assert.Equal("memory_index", ConsolidationSteps.Index);
        Assert.Equal(ConsolidationSteps.IndexOf(ConsolidationSteps.Verify) + 1, ConsolidationSteps.IndexOf(ConsolidationSteps.Index));
        Assert.Equal(ConsolidationSteps.IndexOf(ConsolidationSteps.Index) + 1, ConsolidationSteps.IndexOf(ConsolidationSteps.Digests));
    }

    [Fact]
    public void Validate_PausedMemoryIndex_IsValid()
    {
        var options = new ConsolidationOptions { PausedSteps = "review|curate|memory_index" };

        Assert.Empty(options.Validate());
        Assert.Contains(ConsolidationSteps.Index, options.PausedStepSet());
    }

    [Theory]
    [InlineData(-1, 30_000)]
    [InlineData(1, 999)]
    [InlineData(1, 1_000_001)]
    public void Validate_OutOfRangeIndexOptions_AreReported(int cap, int runawayChars)
    {
        var options = new ConsolidationOptions { MemoryIndexRunawayChars = runawayChars };
        options.StepCaps.Index = cap;

        Assert.Single(options.Validate());
    }

    [Fact]
    public void Copy_IsIndependent()
    {
        var original = new ConsolidationOptions();
        var copy = original.Copy();

        copy.Enabled = false;

        Assert.True(original.Enabled);
    }
}
