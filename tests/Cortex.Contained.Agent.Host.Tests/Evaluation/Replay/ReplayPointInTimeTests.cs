using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayPointInTimeTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);

    private static RecentDelivery Delivery(string eventId, DateTimeOffset at) =>
        new("op_" + eventId, at, "discord-dm", "send_message", "scheduled_task", "t_1", "label", eventId, 1, "acknowledged");

    private static MemoryItem Memory(string id, string title, string tag, string content, DateTimeOffset updated) =>
        new() { MemoryId = id, Title = title, Content = content, Tags = [tag], UpdatedAt = updated };

    private static IMemoryManagementService Memories(params MemoryItem[] items)
    {
        var service = Substitute.For<IMemoryManagementService>();
        service.ListAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new MemoryListResult { Items = call.ArgAt<int>(1) == 0 ? items : Array.Empty<MemoryItem>(), TotalCount = items.Length }));
        return service;
    }

    [Fact]
    public async Task ListRecentDeliveriesAsync_HidesLaterSends_AndMasksTheirState()
    {
        var inner = Substitute.For<IEventLog>();
        inner.ListRecentDeliveriesAsync(Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<RecentDelivery>>([Delivery("ev_future", At.AddMinutes(1)), Delivery("ev_past", At.AddMinutes(-10))]));

        var deliveries = await new AsOfEventLog(inner, At).ListRecentDeliveriesAsync(At.AddHours(-24), 50, CancellationToken.None);

        var only = Assert.Single(deliveries);
        Assert.Equal(("ev_past", AsOfEventLog.ReplayState), (only.AttemptEventId, only.State));
        await inner.Received(1).ListRecentDeliveriesAsync(At.AddHours(-24), AsOfEventLog.WideLimit, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AppendAsync_IsRefused()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AsOfEventLog(Substitute.For<IEventLog>(), At).AppendAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task BuildAsync_None_IsEmpty()
    {
        Assert.Equal(string.Empty, await new ReplayKnowledgeBuilder(Memories(Memory("m1", "Gym plan", "gym", "Day A squats", At.AddDays(-1))), null)
            .BuildAsync(SystemPromptExtras.None, At, 1000, 100_000, CancellationToken.None));
    }

    [Fact]
    public async Task BuildAsync_Index_ListsTopicsAsOfTheSessionStartOnly()
    {
        var builder = new ReplayKnowledgeBuilder(
            Memories(Memory("m1", "Gym plan", "gym", "Day A squats", At.AddDays(-1)), Memory("m2", "RTX 5090 wish", "hardware", "wants one", At.AddDays(-2)), Memory("m3", "New PR", "gym", "leg press 200", At.AddMinutes(5))),
            null);

        var text = await builder.BuildAsync(SystemPromptExtras.IndexAndSkills, At, 1000, 100_000, CancellationToken.None);

        Assert.Contains("## Memory topic index", text, StringComparison.Ordinal);
        Assert.Contains("- gym (1): Gym plan\n- hardware (1): RTX 5090 wish", text, StringComparison.Ordinal);
        Assert.DoesNotContain("New PR", text, StringComparison.Ordinal);
        Assert.DoesNotContain("## Memory detail", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildAsync_IndexSkillsAndTopics_AddsMemoryDetailWithinItsBudget()
    {
        var builder = new ReplayKnowledgeBuilder(Memories(Memory("m1", "Gym plan", "gym", "Day A squats", At.AddDays(-1))), null);

        Assert.Contains("- Gym plan: Day A squats", await builder.BuildAsync(SystemPromptExtras.IndexSkillsAndTopics, At, 1000, 100_000, CancellationToken.None), StringComparison.Ordinal);
        Assert.DoesNotContain("- Gym plan: Day A squats", await builder.BuildAsync(SystemPromptExtras.IndexSkillsAndTopics, At, 1, 100_000, CancellationToken.None), StringComparison.Ordinal);
    }

    [Fact]
    public void Cut_OverTheLimit_EndsAtALineBoundary()
    {
        Assert.Equal("line one", ReplayKnowledgeBuilder.Cut("line one\nline two\nline three", 12));
    }
}
