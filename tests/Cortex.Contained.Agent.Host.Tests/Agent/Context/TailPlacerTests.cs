using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class TailPlacerTests
{
    private static readonly LlmMessage Tail = new() { Role = "user", Content = "<state_snapshot/>", MessageType = LlmMessageType.StateTail };

    private static List<LlmMessage> Prompt(params string[] roles) =>
        [.. roles.Select((role, i) => new LlmMessage { Role = role, Content = "m" + i })];

    [Fact]
    public void Place_After_AppendsTheTail()
    {
        var prompt = Prompt("system", "user", "assistant", "user");

        TailPlacer.Place(prompt, Tail, TailPlacement.After);

        Assert.Same(Tail, prompt[^1]);
    }

    [Fact]
    public void Place_Before_FinalUserMessage_GoesImmediatelyBeforeIt()
    {
        var prompt = Prompt("system", "user", "assistant", "user");

        TailPlacer.Place(prompt, Tail, TailPlacement.Before);

        Assert.Same(Tail, prompt[^2]);
        Assert.Equal("m3", prompt[^1].Content);
    }

    [Theory]
    [InlineData("tool")]
    [InlineData("assistant")]
    [InlineData("system")]
    public void Place_Before_FinalMessageNotAUserMessage_FallsBackToAfter(string lastRole)
    {
        var prompt = Prompt("system", "user", lastRole);

        TailPlacer.Place(prompt, Tail, TailPlacement.Before);

        Assert.Same(Tail, prompt[^1]);
    }
}
