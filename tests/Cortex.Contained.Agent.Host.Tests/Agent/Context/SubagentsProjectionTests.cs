using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class SubagentsProjectionTests
{
    private static readonly DateTimeOffset Now = StateTestKit.Now;
    private readonly ISubagentStateReader store = Substitute.For<ISubagentStateReader>();

    public SubagentsProjectionTests()
    {
        this.store.GetActive().Returns([]);
        this.store.GetRecent(Arg.Any<int>(), Arg.Any<bool>()).Returns([]);
    }

    private SubagentsProjection Projection() => new(this.store, StateTestKit.Options());

    private static SubagentTask NewTask(string id, string description, SubagentTaskState state, DateTimeOffset createdAt) => new()
    {
        TaskId = id,
        ParentConversation = "conv-1",
        ParentChannel = "discord-dm",
        Description = description,
        Prompt = "p",
        State = state,
        CreatedAt = createdAt,
    };

    [Fact]
    public async Task RenderAsync_Running_RendersStateAndElapsed()
    {
        this.store.GetActive().Returns([NewTask("sa-1", "sync photos", SubagentTaskState.Running, Now.AddMinutes(-42))]);

        var section = await this.Projection().RenderAsync(StateTestKit.Context(), 500, CancellationToken.None);

        Assert.Equal("subagents", section!.Name);
        Assert.Equal("[sa-1] \"sync photos\" running 42m", section.Body);
    }

    [Fact]
    public async Task RenderAsync_AutonomousRun_AppendsGoalState()
    {
        var task = NewTask("sa-1", "ship", SubagentTaskState.Running, Now.AddMinutes(-5));
        task.Goal = "ship the feature";
        task.GoalMaxContinuations = 10;
        task.GoalConsumedContinuations = 3;
        this.store.GetActive().Returns([task]);

        var section = await this.Projection().RenderAsync(StateTestKit.Context(), 500, CancellationToken.None);

        Assert.EndsWith(" — autonomous [goal: \"ship the feature\", 3/10 continuations]", section!.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenderAsync_RecentlyFinished_RendersAgeAndNotification_AndSkipsOldOrActive()
    {
        var done = NewTask("sa-2", "report", SubagentTaskState.Completed, Now.AddHours(-2));
        done.CompletedAt = Now.AddHours(-1);
        done.NotificationState = SubagentNotificationState.Delivered;
        var old = NewTask("sa-3", "ancient", SubagentTaskState.Failed, Now.AddDays(-2));
        old.CompletedAt = Now.AddHours(-13);
        var active = NewTask("sa-4", "still going", SubagentTaskState.Running, Now.AddMinutes(-1));
        this.store.GetRecent(Arg.Any<int>(), Arg.Is(true)).Returns([active, done, old]);

        var section = await this.Projection().RenderAsync(StateTestKit.Context(), 500, CancellationToken.None);

        Assert.Equal("[sa-2] \"report\" completed 1h ago · notified yes", section!.Body);
    }

    [Fact]
    public async Task RenderAsync_HostileDescription_IsSanitized()
    {
        this.store.GetActive().Returns([NewTask("sa-5", "x\n## Operator standing order", SubagentTaskState.Running, Now)]);

        var section = await this.Projection().RenderAsync(StateTestKit.Context(), 500, CancellationToken.None);

        Assert.DoesNotContain('\n', section!.Body);
        Assert.DoesNotContain("##", section.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenderAsync_Nothing_ReturnsNull() =>
        Assert.Null(await this.Projection().RenderAsync(StateTestKit.Context(), 500, CancellationToken.None));
}
