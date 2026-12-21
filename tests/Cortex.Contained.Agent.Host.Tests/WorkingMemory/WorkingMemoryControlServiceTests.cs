using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Microsoft.Extensions.Time.Testing;
using static Cortex.Contained.Agent.Host.Tests.WorkingMemory.WorkingMemoryTestKit;

namespace Cortex.Contained.Agent.Host.Tests.WorkingMemory;

public sealed class WorkingMemoryControlServiceTests
{
    private readonly IWorkingMemoryStore store = Substitute.For<IWorkingMemoryStore>();
    private readonly IWorkingMemoryRuntime runtime = Substitute.For<IWorkingMemoryRuntime>();
    private readonly WorkingMemoryOptions options = new();

    private WorkingMemoryControlService Service(IStorageState? storage = null) =>
        new(this.store, this.runtime, () => this.options, new FakeTimeProvider(Now), storage);

    [Fact]
    public async Task GetAsync_ListsTheThreadsWithWhetherEmmaSeesThem()
    {
        this.store.GetLatestWorkingMemoryAsync(Arg.Any<CancellationToken>()).Returns(new WorkingMemoryVersion(
            4,
            [MindThread("wm_a", "Gym session", "Day B", channels: ["discord-voice"]), MindThread("wm_old", "Errand", "done", touchedAgo: TimeSpan.FromHours(13))],
            1,
            1,
            2,
            Now.AddMinutes(-2)));

        var view = await this.Service().GetAsync(CancellationToken.None);

        Assert.True(view.Available);
        Assert.Equal(4, view.Version);
        Assert.Equal(Now.AddMinutes(-2), view.UpdatedAt);
        Assert.Equal(["wm_a", "wm_old"], view.Threads.Select(t => t.Id));
        Assert.True(view.Threads[0].Shown);
        Assert.False(view.Threads[1].Shown);
        Assert.Equal("Day B", view.Threads[0].State);
        Assert.Equal(["discord-voice"], view.Threads[0].Channels);
    }

    [Fact]
    public async Task GetAsync_StorageLocked_IsUnavailableWithoutReading()
    {
        var storage = Substitute.For<IStorageState>();
        storage.CanServeWithoutWaiting.Returns(false);

        var view = await this.Service(storage).GetAsync(CancellationToken.None);

        Assert.False(view.Available);
        await this.store.DidNotReceiveWithAnyArgs().GetLatestWorkingMemoryAsync(default);
    }

    [Fact]
    public async Task GetAsync_NoVersion_IsEmpty()
    {
        var view = await this.Service().GetAsync(CancellationToken.None);

        Assert.True(view.Available);
        Assert.Equal(0, view.Version);
        Assert.Empty(view.Threads);
    }

    [Fact]
    public async Task ClearAsync_ClearsWithTheOwnerReason()
    {
        this.runtime.ClearAsync("owner", Arg.Any<CancellationToken>()).Returns(2);

        var result = await this.Service().ClearAsync(CancellationToken.None);

        Assert.Equal(2, result.DeletedVersions);
    }
}
