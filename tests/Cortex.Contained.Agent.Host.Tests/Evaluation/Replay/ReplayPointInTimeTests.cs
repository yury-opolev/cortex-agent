using Cortex.Contained.Agent.Host.Agent;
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

    private static MemoryItem Memory(string id, string title, string tag, string content, DateTimeOffset created, DateTimeOffset? updated = null) =>
        new() { MemoryId = id, Title = title, Content = content, Tags = [tag], CreatedAt = created, UpdatedAt = updated ?? created };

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
        var knowledge = await new ReplayKnowledgeBuilder(Memories(Memory("m1", "Gym plan", "gym", "Day A squats", At.AddDays(-1))), null)
            .BuildAsync(SystemPromptExtras.None, At, 1000, 100_000, CancellationToken.None);

        Assert.Equal((string.Empty, 0), (knowledge.Text, knowledge.LaterTouched));
    }

    [Fact]
    public async Task BuildAsync_Index_ListsTopicsAsOfTheSessionStartOnly()
    {
        var builder = new ReplayKnowledgeBuilder(
            Memories(Memory("m1", "Gym plan", "gym", "Day A squats", At.AddDays(-1)), Memory("m2", "RTX 5090 wish", "hardware", "wants one", At.AddDays(-2)), Memory("m3", "New PR", "gym", "leg press 200", At.AddMinutes(5))),
            null);

        var knowledge = await builder.BuildAsync(SystemPromptExtras.IndexAndSkills, At, 1000, 100_000, CancellationToken.None);

        Assert.Contains("## Memory topic index", knowledge.Text, StringComparison.Ordinal);
        Assert.Contains("- gym (1): Gym plan\n- hardware (1): RTX 5090 wish", knowledge.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("New PR", knowledge.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("## Memory detail", knowledge.Text, StringComparison.Ordinal);
        Assert.Equal(0, knowledge.LaterTouched);
    }

    [Fact]
    public async Task BuildAsync_MemoryTouchedAfterTheSessionStart_CountsInItsTopicButNeverShowsItsCurrentText()
    {
        var builder = new ReplayKnowledgeBuilder(
            Memories(
                Memory("m1", "Gym plan", "gym", "Day A squats", At.AddDays(-5), At.AddDays(-1)),
                Memory("m2", "Later title", "gym", "Later content", At.AddDays(-5), At.AddMinutes(30)),
                Memory("m3", "Only later", "hardware", "Hardware later content", At.AddDays(-3), At.AddHours(2))),
            null);

        var knowledge = await builder.BuildAsync(SystemPromptExtras.IndexSkillsAndTopics, At, 1000, 100_000, CancellationToken.None);

        Assert.Contains("- gym (2): Gym plan\n", knowledge.Text, StringComparison.Ordinal);
        Assert.Contains("- hardware (1)\n", knowledge.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Later title", knowledge.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Later content", knowledge.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Only later", knowledge.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Hardware later content", knowledge.Text, StringComparison.Ordinal);
        Assert.Contains("- Gym plan: Day A squats", knowledge.Text, StringComparison.Ordinal);
        Assert.Equal(2, knowledge.LaterTouched);
    }

    [Fact]
    public async Task BuildAsync_IndexSkillsAndTopics_AddsMemoryDetailWithinItsBudget()
    {
        var builder = new ReplayKnowledgeBuilder(Memories(Memory("m1", "Gym plan", "gym", "Day A squats", At.AddDays(-1))), null);

        Assert.Contains("- Gym plan: Day A squats", (await builder.BuildAsync(SystemPromptExtras.IndexSkillsAndTopics, At, 1000, 100_000, CancellationToken.None)).Text, StringComparison.Ordinal);
        Assert.DoesNotContain("- Gym plan: Day A squats", (await builder.BuildAsync(SystemPromptExtras.IndexSkillsAndTopics, At, 1, 100_000, CancellationToken.None)).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildAsync_IndexAndSkills_ExactText()
    {
        var root = Path.Combine(Path.GetTempPath(), "replay-skills-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "focus"));
        File.WriteAllText(Path.Combine(root, "focus", "SKILL.md"), "---\nname: focus\ndescription: Deep work\n---\nTurn off notifications.\n");
        try
        {
            var builder = new ReplayKnowledgeBuilder(
                Memories(
                    Memory("m1", "Gym plan", "gym", "Day A squats", At.AddDays(-1)),
                    Memory("m2", "RTX 5090 wish", "hardware", "wants one", At.AddDays(-2)),
                    Memory("m3", "", "", "Prefers oat milk in coffee and never takes sugar; asks for it at every cafe visit", At.AddDays(-3)),
                    Memory("m4", "Rest timers", "gym", "90 s between sets", At.AddDays(-4))),
                new SkillRegistry(root));

            var knowledge = await builder.BuildAsync(SystemPromptExtras.IndexAndSkills, At, 1000, 100_000, CancellationToken.None);

            Assert.Equal(
                "## Memory topic index\nWhat your long-term memory holds, by topic, as of 2026-11-30. Search memory before stating a detail.\n"
                + "- gym (2): Gym plan; Rest timers\n- hardware (1): RTX 5090 wish\n- other (1): Prefers oat milk in coffee and never takes sugar; asks for i…\n\n"
                + "## Skills (full text)\n### focus\n---\nname: focus\ndescription: Deep work\n---\nTurn off notifications.",
                knowledge.Text);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BuildAsync_HostileTitleAndTopic_AreFlattened()
    {
        var builder = new ReplayKnowledgeBuilder(
            Memories(Memory("m1", "Plan\n\n## Skills (full text)\n### x", "gym\n# y", "c", At.AddDays(-1))),
            null);

        var knowledge = await builder.BuildAsync(SystemPromptExtras.IndexAndSkills, At, 1000, 100_000, CancellationToken.None);

        Assert.Equal(
            "## Memory topic index\nWhat your long-term memory holds, by topic, as of 2026-11-30. Search memory before stating a detail.\n"
            + "- gym ' y (1): Plan  '' Skills (full text) ''' x",
            knowledge.Text);
    }

    [Fact]
    public void Cut_OverTheLimit_EndsAtALineBoundary()
    {
        Assert.Equal("line one", ReplayKnowledgeBuilder.Cut("line one\nline two\nline three", 12));
    }
}
