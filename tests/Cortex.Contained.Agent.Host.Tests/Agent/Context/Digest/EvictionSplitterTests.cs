using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class EvictionSplitterTests
{
    private const int LargeBudget = 100_000;

    private static List<LlmMessage> Turns(int count, int chars = 4)
    {
        var messages = new List<LlmMessage>();
        for (var i = 0; i < count; i++)
        {
            messages.Add(new LlmMessage { Role = "user", Content = $"u{i}" + new string('x', chars) });
            messages.Add(new LlmMessage { Role = "assistant", Content = $"a{i}" });
        }

        return messages;
    }

    [Fact]
    public void Split_MoreTurnsThanPreserved_EvictsTheOldestTurns()
    {
        var (segment, window) = EvictionSplitter.Split(Turns(6), preserveTurns: 4, LargeBudget);

        Assert.Equal(4, segment.Count);
        Assert.StartsWith("u2", window[0].Content, StringComparison.Ordinal);
        Assert.Equal(8, window.Count);
    }

    [Fact]
    public void Split_FewerTurnsThanPreserved_EvictsNothing()
    {
        var (segment, window) = EvictionSplitter.Split(Turns(3), preserveTurns: 4, LargeBudget);

        Assert.Empty(segment);
        Assert.Equal(6, window.Count);
    }

    [Fact]
    public void Split_WindowOverBudget_DropsOldestPreservedTurnsButKeepsTheLatest()
    {
        var (segment, window) = EvictionSplitter.Split(Turns(6, chars: 4000), preserveTurns: 4, budgetTokens: 10);

        Assert.Equal(10, segment.Count);
        Assert.Equal(2, window.Count);
        Assert.StartsWith("u5", window[0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public void Split_InFlightToolRound_StaysWithItsTurn()
    {
        var messages = Turns(5);
        messages.Add(new LlmMessage { Role = "user", Content = "search" });
        messages.Add(new LlmMessage { Role = "assistant", ToolCalls = [new LlmToolCall { Id = "c1", Name = "search", Arguments = "{}" }] });
        messages.Add(new LlmMessage { Role = "tool", ToolCallId = "c1", Content = "result" });

        var (_, window) = EvictionSplitter.Split(messages, preserveTurns: 1, LargeBudget);

        Assert.Equal(["user", "assistant", "tool"], window.Select(m => m.Role));
    }

    [Fact]
    public void Split_MessagesBeforeTheFirstUserMessage_AreEvictable()
    {
        List<LlmMessage> messages = [new() { Role = "assistant", Content = "proactive hello" }, .. Turns(2)];

        var (segment, window) = EvictionSplitter.Split(messages, preserveTurns: 1, LargeBudget);

        Assert.Equal(3, segment.Count);
        Assert.Equal(2, window.Count);
    }

    [Fact]
    public void Split_NoUserMessage_EvictsNothing()
    {
        var (segment, window) = EvictionSplitter.Split([new LlmMessage { Role = "assistant", Content = "x" }], 4, LargeBudget);

        Assert.Empty(segment);
        Assert.Single(window);
    }
}
