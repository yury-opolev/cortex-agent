using Cortex.Contained.Agent.Host.Outbound.Governance;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifySettingsStoreTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "notify-settings-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(this.dir, "notify-settings.json");

    private NotifySettingsStore Store() => new(this.FilePath, NullLogger<NotifySettingsStore>.Instance);

    public void Dispose()
    {
        try { Directory.Delete(this.dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Apply_Valid_PersistsAndReloads()
    {
        var result = this.Store().Apply(NotifyOverrides.None with { DailyBudget = 20, ActiveStart = "07:00" }, resetToDefaults: false, new NotifyOptions());

        Assert.True(result.Applied);
        var reloaded = this.Store().Current;
        Assert.Equal(20, reloaded.DailyBudget);
        Assert.Equal("07:00", reloaded.ActiveStart);
    }

    [Fact]
    public void Apply_Invalid_RejectedAndUnchanged()
    {
        var store = this.Store();

        var result = store.Apply(NotifyOverrides.None with { BurstPerMinute = 500 }, resetToDefaults: false, new NotifyOptions());

        Assert.False(result.Applied);
        Assert.Contains("burstPerMinute must not exceed dailyBudget.", result.Errors);
        Assert.Same(NotifyOverrides.None, store.Current);
        Assert.False(File.Exists(this.FilePath));
    }

    [Fact]
    public void Apply_MergesWithPreviousOverrides_AndResetDropsThem()
    {
        var store = this.Store();
        store.Apply(NotifyOverrides.None with { DailyBudget = 20 }, resetToDefaults: false, new NotifyOptions());

        store.Apply(NotifyOverrides.None with { BurstPerMinute = 2 }, resetToDefaults: false, new NotifyOptions());
        Assert.Equal(20, store.Current.DailyBudget);
        Assert.Equal(2, store.Current.BurstPerMinute);

        store.Apply(NotifyOverrides.None with { UrgentPerDay = 1 }, resetToDefaults: true, new NotifyOptions());
        Assert.Null(store.Current.DailyBudget);
        Assert.Equal(1, store.Current.UrgentPerDay);
    }

    [Fact]
    public void Load_CorruptFile_MeansNoOverrides()
    {
        Directory.CreateDirectory(this.dir);
        File.WriteAllText(this.FilePath, "{");

        Assert.Same(NotifyOverrides.None, this.Store().Current);
    }
}
