using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Microsoft.Extensions.Logging.Abstractions;
using static Cortex.Contained.Agent.Host.Tests.WorkingMemory.WorkingMemoryTestKit;

namespace Cortex.Contained.Agent.Host.Tests.WorkingMemory;

public sealed class WorkingMemoryTailTests
{
    private readonly IWorkingMemoryStore store = Substitute.For<IWorkingMemoryStore>();
    private WorkingMemoryOptions options = MindOptions();

    public WorkingMemoryTailTests()
    {
        this.store.GetLatestWorkingMemoryAsync(Arg.Any<CancellationToken>())
            .Returns(new WorkingMemoryVersion(3, [MindThread("wm_a", "Gym session", "Day B")], 1, 1, 1, Now.AddMinutes(-2)));
    }

    private WorkingMemoryTail Tail(IStorageState? storage = null) =>
        new(this.store, () => this.options, NullLogger<WorkingMemoryTail>.Instance, storage);

    private static Task<string?> RenderAsync(WorkingMemoryTail tail, string conversationId = "discord-dm", string? channelId = "discord-dm") =>
        tail.RenderAsync(conversationId, channelId, Now, Paris, CancellationToken.None);

    [Fact]
    public async Task RenderAsync_PrivateChannel_RendersTheLatestVersion()
    {
        var block = await RenderAsync(this.Tail());

        Assert.StartsWith("<working_memory source=\"your own running notes\" updated=\"14:38 (Europe/Paris)\">", block, StringComparison.Ordinal);
        Assert.Contains("- Gym session · discord-voice · touched 2m ago: Day B", block, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RenderAsync_Disabled_ReturnsNullWithoutReading()
    {
        this.options = MindOptions(o => o.Enabled = false);

        Assert.Null(await RenderAsync(this.Tail()));
        await this.store.DidNotReceiveWithAnyArgs().GetLatestWorkingMemoryAsync(default);
    }

    [Theory]
    [InlineData("discord-guild", "discord-guild")]
    [InlineData("subagent-t1", "discord-dm")]
    [InlineData("discord-dm", null)]
    public async Task RenderAsync_GuildSubagentOrNoChannel_ReturnsNull(string conversationId, string? channelId)
    {
        Assert.Null(await RenderAsync(this.Tail(), conversationId, channelId));
        await this.store.DidNotReceiveWithAnyArgs().GetLatestWorkingMemoryAsync(default);
    }

    [Fact]
    public async Task RenderAsync_StorageLocked_ReturnsNullWithoutWaiting()
    {
        var storage = Substitute.For<IStorageState>();
        storage.CanServeWithoutWaiting.Returns(false);

        Assert.Null(await RenderAsync(this.Tail(storage)));
        await this.store.DidNotReceiveWithAnyArgs().GetLatestWorkingMemoryAsync(default);
    }

    [Fact]
    public async Task RenderAsync_NoVersionOrStoreFailure_ReturnsNull()
    {
        this.store.GetLatestWorkingMemoryAsync(Arg.Any<CancellationToken>()).Returns((WorkingMemoryVersion?)null);
        Assert.Null(await RenderAsync(this.Tail()));

        this.store.GetLatestWorkingMemoryAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<WorkingMemoryVersion?>(new InvalidOperationException("db")));
        Assert.Null(await RenderAsync(this.Tail()));
    }

    [Fact]
    public void Placement_FollowsTheOptions_EvenWhenPartAIsOff()
    {
        this.options = MindOptions(o =>
        {
            o.Enabled = false;
            o.TailPlacement = Cortex.Contained.Agent.Host.Agent.Context.TailPlacement.Before;
        });

        Assert.Equal(Cortex.Contained.Agent.Host.Agent.Context.TailPlacement.Before, this.Tail().Placement);
    }
}
