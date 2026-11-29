using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class MuteMatcherTests
{
    private static readonly string[] RainWeather = ["rain", "weather"];

    private static MuteRule Topic(params string[] words) => new("mr_1", MuteKeyTypes.Topic, MuteMatcher.TopicValue(words));

    [Fact]
    public void Matches_TaskRule_OnlyThatTask()
    {
        var rule = new MuteRule("mr_1", MuteKeyTypes.Task, "t1");

        Assert.True(MuteMatcher.Matches(rule, "task:t1", "anything"));
        Assert.False(MuteMatcher.Matches(rule, "task:t2", "anything"));
    }

    [Fact]
    public void Matches_ProducerRule_ComparesTheProducerKey()
    {
        var rule = new MuteRule("mr_1", MuteKeyTypes.Producer, "subagent:s9");

        Assert.True(MuteMatcher.Matches(rule, "producer:subagent:s9", "x"));
        Assert.False(MuteMatcher.Matches(rule, "producer:timer", "x"));
    }

    [Theory]
    [InlineData("Weather alert: RAIN from 07:00", true)]
    [InlineData("Rain only", false)]
    [InlineData("rainy weather", false)]
    public void Matches_Topic_AllKeywordsAsWholeWordsCaseInsensitive(string text, bool expected)
    {
        Assert.Equal(expected, MuteMatcher.Matches(Topic(RainWeather), "task:t1", text));
    }

    [Fact]
    public void NormalizeKeywords_TrimsLowercasesDeduplicatesAndSorts()
    {
        var words = MuteMatcher.NormalizeKeywords(["  Weather", "rain", "RAIN"], out var error);

        Assert.Null(error);
        Assert.Equal(RainWeather, words);
    }

    [Fact]
    public void NormalizeKeywords_MoreThanThree_Rejected()
    {
        Assert.Null(MuteMatcher.NormalizeKeywords(["a", "b", "c", "d"], out var error));
        Assert.Equal("keywords: at most 3 words.", error);
    }

    [Fact]
    public void NormalizeKeywords_Punctuation_Rejected()
    {
        Assert.Null(MuteMatcher.NormalizeKeywords(["rain!"], out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void NormalizeKeywords_Empty_Rejected()
    {
        Assert.Null(MuteMatcher.NormalizeKeywords([" "], out var error));
        Assert.Equal("keywords: give 1 to 3 words.", error);
    }

    [Fact]
    public void IsActive_ExpiredOrRemoved_False()
    {
        var now = NotifyTestKit.Winter(12);
        var rule = new MuteRule("mr_1", MuteKeyTypes.Task, "t1");

        Assert.True(rule.IsActive(now));
        Assert.False((rule with { ExpiresAt = now }).IsActive(now));
        Assert.False((rule with { RemovedAt = now.AddHours(-1) }).IsActive(now));
    }
}
