using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Scheduler;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests;

public class ScheduledTaskMemoryRecallTests
{
    private static readonly RecalledMemory Quota = new("LitRes quota renews on the 5th", new DateTimeOffset(2026, 11, 30, 18, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task RecallAsync_PrivateOriginWithMemoryOn_RecallsForGoalAndBackground()
    {
        var goal = Substitute.For<IGoalMemoryRecall>();
        goal.RecallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([Quota]);

        var recalled = await NewRecall(goal).RecallAsync(NewTask("discord-dm"), CancellationToken.None);

        Assert.Equal([Quota], recalled);
        await goal.Received(1).RecallAsync(
            "Monthly book\nPick this month's audiobook\n\nBackground: One audiobook a month, the owner listens on walks",
            "scheduled",
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("discord-guild")]
    [InlineData(null)]
    public async Task RecallAsync_GuildOrUnknownOrigin_DoesNotRecall(string? origin)
    {
        var goal = Substitute.For<IGoalMemoryRecall>();

        var recalled = await NewRecall(goal).RecallAsync(NewTask(origin), CancellationToken.None);

        Assert.Empty(recalled);
        await goal.DidNotReceiveWithAnyArgs().RecallAsync(default!, default!, default);
    }

    [Fact]
    public async Task RecallAsync_MemoryDisabled_DoesNotRecall()
    {
        var goal = Substitute.For<IGoalMemoryRecall>();

        var recalled = await NewRecall(goal, memoryEnabled: false).RecallAsync(NewTask("discord-dm"), CancellationToken.None);

        Assert.Empty(recalled);
        await goal.DidNotReceiveWithAnyArgs().RecallAsync(default!, default!, default);
    }

    [Fact]
    public async Task RecallAsync_RecallNeverCompletes_ReturnsEmptyWithinTimeout()
    {
        var goal = Substitute.For<IGoalMemoryRecall>();
        goal.RecallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new TaskCompletionSource<IReadOnlyList<RecalledMemory>>().Task);

        var recalled = await NewRecall(goal, timeout: TimeSpan.FromMilliseconds(50))
            .RecallAsync(NewTask("discord-dm"), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(recalled);
    }

    [Fact]
    public async Task RecallAsync_RecallThrows_ReturnsEmpty()
    {
        var goal = Substitute.For<IGoalMemoryRecall>();
        goal.RecallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<IReadOnlyList<RecalledMemory>>(_ => throw new InvalidOperationException("store locked"));

        var recalled = await NewRecall(goal).RecallAsync(NewTask("discord-dm"), CancellationToken.None);

        Assert.Empty(recalled);
    }

    private static ScheduledTaskMemoryRecall NewRecall(IGoalMemoryRecall goal, bool memoryEnabled = true, TimeSpan? timeout = null) =>
        new(
            () => goal,
            () => memoryEnabled,
            origin => origin is "discord-dm" or "webchat-default",
            NullLogger<ScheduledTaskMemoryRecall>.Instance,
            timeout);

    private static ScheduledTask NewTask(string? origin) => new()
    {
        Id = "book",
        Description = "Monthly book",
        MessageText = "Pick this month's audiobook",
        ScheduledAtUtc = new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero),
        OriginChannelId = origin,
        Background = "One audiobook a month, the owner listens on walks",
    };
}
