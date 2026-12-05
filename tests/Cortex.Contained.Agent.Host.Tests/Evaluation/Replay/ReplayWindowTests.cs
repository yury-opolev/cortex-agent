using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayWindowTests
{
    private static LlmMessage Text(string role, int chars) => new() { Role = role, Content = new string('x', chars) };

    private static List<LlmMessage> Turns(int count, int chars) =>
        [.. Enumerable.Range(0, count).SelectMany(_ => new[] { Text("user", chars), Text("assistant", chars) })];

    [Fact]
    public void Budget_UnderBudget_EvictsNothing()
    {
        Assert.Empty(new BudgetWindowPolicy(16_000, 0.7).SelectEviction(Turns(5, 400), 0));
    }

    [Fact]
    public void Budget_OverBudget_CutsOnceToTheTrimShareKeepingTheNewest()
    {
        var window = Turns(20, 400);
        var policy = new BudgetWindowPolicy(2000, 0.7);

        var evicted = policy.SelectEviction(window, 0);
        var kept = window.Skip(evicted.Count).ToList();

        Assert.NotEmpty(evicted);
        Assert.True(TokenEstimator.EstimateTokens(kept) <= 1400);
        Assert.Same(window[^1], kept[^1]);
        Assert.Equal(window.Take(evicted.Count), evicted);

        kept.Add(Text("user", 400));
        Assert.Empty(policy.SelectEviction(kept, 0));
    }

    [Fact]
    public void Budget_ToolCallAndItsResults_AreNeverSeparated()
    {
        var call = new LlmMessage { Role = "assistant", ToolCalls = [new LlmToolCall { Id = "c1", Name = "start_timer", Arguments = "{}" }] };
        var window = new List<LlmMessage>(Turns(6, 400)) { Text("user", 400), call, new() { Role = "tool", ToolCallId = "c1", Content = new string('r', 2000) }, Text("assistant", 400) };
        window.AddRange(Turns(2, 400));

        var evicted = new BudgetWindowPolicy(1500, 0.7).SelectEviction(window, 0);

        Assert.NotEqual("tool", window[evicted.Count].Role);
    }

    [Fact]
    public void Baseline_BelowSixtyFivePercent_EvictsNothing()
    {
        Assert.Empty(new BaselineCompactionPolicy(100_000, new ConversationCompactionConfig()).SelectEviction(Turns(10, 400), 1000));
    }

    [Fact]
    public void Baseline_AtSixtyFivePercent_KeepsTheLastPreservedTurns()
    {
        var window = Turns(40, 400);
        var policy = new BaselineCompactionPolicy(10_000, new ConversationCompactionConfig { PreserveRecentTurns = 4, PreserveBudgetRatio = 0.25 });

        var evicted = policy.SelectEviction(window, 2000);

        Assert.True(window.Skip(evicted.Count).Count(m => m.Role == "user") <= 4);
        Assert.NotEmpty(evicted);
    }

    [Fact]
    public void Baseline_ShortWindowOrShortSegment_EvictsNothingLikeTheLiveCompaction()
    {
        var policy = new BaselineCompactionPolicy(1000, new ConversationCompactionConfig { PreserveRecentTurns = 4, PreserveBudgetRatio = 0.25 });

        Assert.Empty(policy.SelectEviction(Turns(2, 400), 2000));
        Assert.Empty(new BaselineCompactionPolicy(10_000, new ConversationCompactionConfig { PreserveRecentTurns = 4, PreserveBudgetRatio = 0.25 }).SelectEviction(Turns(4, 400), 8000));
    }

    [Fact]
    public void For_SettingWithABudget_IsTheBudgetPolicy()
    {
        var settings = ReplayMatrix.Settings(new ReplayOptions()).ToDictionary(s => s.Id);

        Assert.IsType<BudgetWindowPolicy>(ReplayWindowPolicies.For(settings["S1"], 200_000, new ConversationCompactionConfig(), 0.7));
        Assert.IsType<BaselineCompactionPolicy>(ReplayWindowPolicies.For(settings["S0"], 200_000, new ConversationCompactionConfig(), 0.7));
    }
}
