using Cortex.Contained.Agent.Host.Consolidation;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class ConsolidationSettingsStoreTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"consolidation-settings-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    private ConsolidationSettingsStore Store() =>
        new(Path.Combine(this.dir, "consolidation-settings.json"), NullLogger<ConsolidationSettingsStore>.Instance);

    [Fact]
    public void ValidChange_IsPersisted_AndSurvivesAReload()
    {
        var result = this.Store().Apply(new ConsolidationOverrides { StartTime = "02:00", AutoApplyLowRisk = true }, resetToDefaults: false, new ConsolidationOptions());

        Assert.True(result.Applied);
        var reloaded = this.Store().Current;
        Assert.Equal("02:00", reloaded.StartTime);
        Assert.True(reloaded.AutoApplyLowRisk);
    }

    [Fact]
    public void InvalidChange_IsRejected_AndNothingIsSaved()
    {
        var store = this.Store();

        var result = store.Apply(new ConsolidationOverrides { StartTime = "06:00" }, resetToDefaults: false, new ConsolidationOptions());

        Assert.False(result.Applied);
        Assert.NotEmpty(result.Errors);
        Assert.Null(store.Current.StartTime);
        Assert.False(File.Exists(Path.Combine(this.dir, "consolidation-settings.json")));
    }

    [Fact]
    public void Reset_DropsEveryOverride()
    {
        var store = this.Store();
        store.Apply(new ConsolidationOverrides { MaxLlmCalls = 10 }, resetToDefaults: false, new ConsolidationOptions());

        store.Apply(new ConsolidationOverrides(), resetToDefaults: true, new ConsolidationOptions());

        Assert.Null(store.Current.MaxLlmCalls);
    }

    [Fact]
    public void PausedStepsOverride_IsPersisted_AndResolved()
    {
        var result = this.Store().Apply(new ConsolidationOverrides { PausedSteps = string.Empty }, resetToDefaults: false, new ConsolidationOptions());

        Assert.True(result.Applied);
        var reloaded = this.Store().Current;
        Assert.Equal(string.Empty, reloaded.PausedSteps);
        Assert.Empty(ConsolidationSettings.Resolve(new ConsolidationOptions(), reloaded).PausedStepSet());
    }

    [Fact]
    public void PausedStepsOverride_WithHooks_IsRejected()
    {
        var store = this.Store();

        var result = store.Apply(new ConsolidationOverrides { PausedSteps = "hooks" }, resetToDefaults: false, new ConsolidationOptions());

        Assert.False(result.Applied);
        Assert.Null(store.Current.PausedSteps);
    }

    [Fact]
    public void LaterPatchWithoutPausedSteps_KeepsTheOverride()
    {
        var store = this.Store();
        store.Apply(new ConsolidationOverrides { PausedSteps = "review" }, resetToDefaults: false, new ConsolidationOptions());

        store.Apply(new ConsolidationOverrides { StartTime = "02:00" }, resetToDefaults: false, new ConsolidationOptions());

        Assert.Equal("review", store.Current.PausedSteps);
    }

    [Fact]
    public void Reset_KeepsAHandSetPausedSteps()
    {
        var store = this.Store();
        store.Apply(new ConsolidationOverrides { PausedSteps = "review|memory_verify", MaxLlmCalls = 10 }, resetToDefaults: false, new ConsolidationOptions());

        store.Apply(new ConsolidationOverrides(), resetToDefaults: true, new ConsolidationOptions());

        Assert.Equal("review|memory_verify", store.Current.PausedSteps);
        Assert.Null(store.Current.MaxLlmCalls);
    }

    [Fact]
    public void Provider_OverlaysOverridesOnTheConfiguredOptions()
    {
        var baseline = new ConsolidationOptions { QuietMinutes = 30 };
        var provider = new ConsolidationSettingsProvider(() => baseline, () => new ConsolidationOverrides { Enabled = false, MaxLlmCalls = 5 });

        var effective = provider.Current;

        Assert.False(effective.Enabled);
        Assert.Equal(5, effective.MaxLlmCalls);
        Assert.Equal(30, effective.QuietMinutes);
        Assert.True(baseline.Enabled);
    }
}
