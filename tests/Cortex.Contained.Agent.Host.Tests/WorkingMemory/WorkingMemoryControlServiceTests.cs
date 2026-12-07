using Cortex.Contained.Agent.Host.RichPrompt;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using static Cortex.Contained.Agent.Host.Tests.WorkingMemory.WorkingMemoryTestKit;

namespace Cortex.Contained.Agent.Host.Tests.WorkingMemory;

public sealed class WorkingMemoryControlServiceTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "wm-control-" + Guid.NewGuid().ToString("N"));
    private readonly IWorkingMemoryStore store = Substitute.For<IWorkingMemoryStore>();
    private readonly IWorkingMemoryRuntime runtime = Substitute.For<IWorkingMemoryRuntime>();
    private readonly WorkingMemoryOptions baseline = new() { Enabled = true };
    private readonly ExperimentSettingsStore settings;

    public WorkingMemoryControlServiceTests()
    {
        this.settings = new ExperimentSettingsStore(Path.Combine(this.dir, "experiments-settings.json"), NullLogger<ExperimentSettingsStore>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    private WorkingMemoryControlService Service(IStorageState? storage = null, RichPromptGeneration? richPrompt = null) =>
        new(this.store, this.runtime, this.settings, () => ExperimentSettings.Resolve(this.baseline, this.settings.Current), new FakeTimeProvider(Now), storage, richPrompt);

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
        Assert.True(view.Enabled);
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

    [Fact]
    public void SetExperiments_AppliesAndReportsTheEffectiveSwitches()
    {
        var result = this.Service().SetExperiments(new() { CompactWindow = true, TailPlacement = "before" });

        Assert.True(result.Applied);
        Assert.True(result.Settings.WorkingMemory);
        Assert.True(result.Settings.CompactWindow);
        Assert.False(result.Settings.LongCacheTtl);
        Assert.Equal("before", result.Settings.TailPlacement);
        Assert.Equal(["compactWindow", "tailPlacement"], result.Settings.Overridden);
    }

    [Fact]
    public void SetExperiments_RichSystemPrompt_IsAppliedAndReported()
    {
        var service = this.Service();
        Assert.False(service.GetExperiments().RichSystemPrompt);

        var result = service.SetExperiments(new() { RichSystemPrompt = true });

        Assert.True(result.Applied);
        Assert.True(result.Settings.RichSystemPrompt);
        Assert.Equal(["richSystemPrompt"], result.Settings.Overridden);
    }

    [Fact]
    public void SetExperiments_SwitchingTheRichSystemPromptOn_InvalidatesTheSnapshotOnce()
    {
        var generation = new RichPromptGeneration();
        var service = this.Service(richPrompt: generation);

        service.SetExperiments(new() { RichSystemPrompt = true });
        service.SetExperiments(new() { RichSystemPrompt = true });
        service.SetExperiments(new() { CompactWindow = true });
        service.SetExperiments(new() { RichSystemPrompt = false });

        Assert.Equal(1, generation.Current);
    }

    [Fact]
    public void SetExperiments_UnknownTailPlacement_IsRejected()
    {
        var result = this.Service().SetExperiments(new() { TailPlacement = "middle" });

        Assert.False(result.Applied);
        Assert.NotEmpty(result.Errors);
        Assert.Equal("after", result.Settings.TailPlacement);
    }

    [Fact]
    public void SetExperiments_ResetToDefaults_DropsTheOverrides()
    {
        var service = this.Service();
        service.SetExperiments(new() { WorkingMemory = false });

        var result = service.SetExperiments(new() { ResetToDefaults = true });

        Assert.True(result.Settings.WorkingMemory);
        Assert.Empty(result.Settings.Overridden);
    }
}
