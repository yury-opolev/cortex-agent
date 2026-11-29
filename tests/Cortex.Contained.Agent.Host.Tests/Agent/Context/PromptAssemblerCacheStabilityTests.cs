using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Llm.Providers.Anthropic;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class PromptAssemblerCacheStabilityTests
{
    private static string Shape(LlmMessage m) => $"{m.Role}|{m.MessageType}|{m.Content}";

    [Fact]
    public async Task BuildPrompt_SevenMinutesLaterWithNewState_OnlyTheTailChanges()
    {
        var time = new FakeTimeProvider(StateTestKit.Now);
        var events = Substitute.For<IEventLog>();
        events.ListRecentDeliveriesAsync(default, default, default)
            .ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<RecentDelivery>>([]));
        var subagents = Substitute.For<ISubagentStateReader>();
        subagents.GetActive().Returns([]);
        subagents.GetRecent(Arg.Any<int>(), Arg.Any<bool>()).Returns([]);
        var options = StateTestKit.Options();
        var builder = new StateSnapshotBuilder(
            [new ClockProjection(), new DeliveriesProjection(events, options), new SubagentsProjection(subagents, options)],
            options,
            time,
            NullLogger<StateSnapshotBuilder>.Instance);
        var assembler = PromptAssemblerStateTailTests.NewAssembler(builder, StateTestKit.Clock(time));
        using var session = new AgentSession("conv-1");
        session.AddMessage(new LlmMessage { Role = "user", Content = "plan my week", Timestamp = StateTestKit.Now.AddMinutes(-10) });
        session.AddMessage(new LlmMessage { Role = "assistant", Content = "sure", Timestamp = StateTestKit.Now.AddMinutes(-9) });
        session.AddMessage(new LlmMessage { Role = "user", Content = "and Friday?", Timestamp = StateTestKit.Now.AddMinutes(-1) });

        var first = await assembler.BuildPromptAsync(session, CancellationToken.None, "discord-dm");

        time.Advance(TimeSpan.FromMinutes(7));
        events.ListRecentDeliveriesAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<RecentDelivery>>(
            [new RecentDelivery("op_1", time.GetUtcNow(), "discord-dm", "proactive", AuthorKinds.ScheduledTask, "t_1", "sleep-chart", "ev_abc", 2, DeliveryStates.Acknowledged)]));
        subagents.GetActive().Returns(
        [
            new SubagentTask
            {
                TaskId = "sa-1",
                ParentConversation = "conv-1",
                ParentChannel = "discord-dm",
                Description = "sync photos",
                Prompt = "p",
                State = SubagentTaskState.Running,
                CreatedAt = time.GetUtcNow(),
            },
        ]);

        var second = await assembler.BuildPromptAsync(session, CancellationToken.None, "discord-dm");

        Assert.Equal(first.Count, second.Count);
        Assert.Equal(first[0].Content, second[0].Content);
        Assert.Equal(first.Take(first.Count - 1).Select(Shape), second.Take(second.Count - 1).Select(Shape));
        Assert.Equal(LlmMessageType.StateTail, second[^1].MessageType);
        Assert.NotEqual(first[^1].Content, second[^1].Content);
        Assert.Contains("sleep-chart", second[^1].Content, StringComparison.Ordinal);
        Assert.Contains("sync photos", second[^1].Content, StringComparison.Ordinal);

        var (systemA, _) = AnthropicApiClient.BuildAnthropicMessages(first);
        var (systemB, anthropic) = AnthropicApiClient.BuildAnthropicMessages(second);
        Assert.Equal(systemA, systemB);
        var lastTurn = anthropic[^1].Content;
        Assert.EndsWith("and Friday?", lastTurn[^2].Text, StringComparison.Ordinal);
        Assert.NotNull(lastTurn[^2].CacheControl);
        Assert.Null(lastTurn[^1].CacheControl);
    }
}
