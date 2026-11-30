using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.Tests;

public class CompactionHelpersTests
{
    // ── StripAloneSufficient ────────────────────────────────────────────────

    [Fact]
    public void StripAloneSufficient_BelowThreshold_ReturnsTrue()
    {
        // 65% threshold of 128k context = 83,200 — anything under that is "fits".
        Assert.True(AgentRuntime.StripAloneSufficient(strippedTokens: 1_000, contextWindow: 128_000));
        Assert.True(AgentRuntime.StripAloneSufficient(strippedTokens: 50_000, contextWindow: 128_000));
    }

    [Fact]
    public void StripAloneSufficient_AboveThreshold_ReturnsFalse()
    {
        // Above 65% = 83,200 → still need summarization.
        Assert.False(AgentRuntime.StripAloneSufficient(strippedTokens: 90_000, contextWindow: 128_000));
        Assert.False(AgentRuntime.StripAloneSufficient(strippedTokens: 200_000, contextWindow: 128_000));
    }

    [Fact]
    public void StripAloneSufficient_AtThreshold_ReturnsFalse()
    {
        // Strict less-than: at the threshold value we still summarize.
        var contextWindow = 100_000;
        var threshold = (int)(contextWindow * 0.65);
        Assert.False(AgentRuntime.StripAloneSufficient(strippedTokens: threshold, contextWindow: contextWindow));
    }
}
