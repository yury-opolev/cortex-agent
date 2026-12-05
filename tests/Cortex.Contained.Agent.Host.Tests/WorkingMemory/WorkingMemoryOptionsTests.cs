using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.WorkingMemory;

namespace Cortex.Contained.Agent.Host.Tests.WorkingMemory;

public sealed class WorkingMemoryOptionsTests
{
    [Fact]
    public void Defaults_MatchTheSpec()
    {
        var options = new WorkingMemoryOptions();

        Assert.False(options.Enabled);
        Assert.False(options.CompactWindow);
        Assert.Equal(7, options.MaxThreads);
        Assert.Equal(12, options.ThreadTtlHours);
        Assert.Equal(20_000, options.RunawayChars);
        Assert.Null(options.Model);
        Assert.Equal("webchat-default|discord-dm|discord-voice|voice-default", options.PrivateChannels);
        Assert.Equal(16_000, options.RecentWindowTokens);
        Assert.False(options.LongCacheTtl);
        Assert.Equal(TailPlacement.After, options.TailPlacement);
        Assert.Empty(options.Validate());
    }

    [Theory]
    [InlineData("webchat-default", true)]
    [InlineData("discord-dm", true)]
    [InlineData("discord-voice", true)]
    [InlineData("voice-default", true)]
    [InlineData("discord-guild", false)]
    [InlineData("telegram", false)]
    [InlineData(null, false)]
    public void IsPrivateChannel_DefaultAllowList_MatchesTheSpec(string? channelId, bool expected)
    {
        Assert.Equal(expected, new WorkingMemoryOptions().IsPrivateChannel(channelId));
    }

    [Fact]
    public void IsPrivateChannel_GuildListedInConfig_IsStillNotPrivate()
    {
        var options = new WorkingMemoryOptions { PrivateChannels = " discord-dm | discord-guild ||discord-dm" };

        Assert.False(options.IsPrivateChannel("discord-guild"));
        Assert.True(options.IsPrivateChannel("discord-dm"));
        Assert.Equal(["discord-dm"], options.PrivateChannelIds);
    }

    [Theory]
    [InlineData(2, 12, 20_000, 16_000)]
    [InlineData(13, 12, 20_000, 16_000)]
    [InlineData(7, 0, 20_000, 16_000)]
    [InlineData(7, 73, 20_000, 16_000)]
    [InlineData(7, 12, 999, 16_000)]
    [InlineData(7, 12, 20_000, 1_999)]
    public void Validate_OutOfRange_ReturnsAnError(int maxThreads, int ttlHours, int runawayChars, int windowTokens)
    {
        var options = new WorkingMemoryOptions
        {
            MaxThreads = maxThreads,
            ThreadTtlHours = ttlHours,
            RunawayChars = runawayChars,
            RecentWindowTokens = windowTokens,
        };

        Assert.NotEmpty(options.Validate());
    }

    [Fact]
    public void EnsureValid_BadConfiguration_ThrowsWithEveryError()
    {
        var options = new WorkingMemoryOptions { MaxThreads = 99, ThreadTtlHours = 0 };

        var ex = Assert.Throws<InvalidOperationException>(options.EnsureValid);

        Assert.Contains("Invalid working memory configuration", ex.Message, StringComparison.Ordinal);
        Assert.Contains("maxThreads", ex.Message, StringComparison.Ordinal);
        Assert.Contains("threadTtlHours", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureValid_DefaultConfiguration_DoesNotThrow()
    {
        new WorkingMemoryOptions().EnsureValid();
    }

    [Fact]
    public void Validate_UndefinedTailPlacement_ReturnsAnError()
    {
        Assert.NotEmpty(new WorkingMemoryOptions { TailPlacement = (TailPlacement)7 }.Validate());
    }

    [Fact]
    public void Copy_IsIndependent()
    {
        var baseline = new WorkingMemoryOptions();
        var copy = baseline.Copy();
        copy.Enabled = true;

        Assert.False(baseline.Enabled);
    }
}
