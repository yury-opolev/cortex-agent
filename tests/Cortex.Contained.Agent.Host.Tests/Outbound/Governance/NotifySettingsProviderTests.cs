using Cortex.Contained.Agent.Host.Outbound.Governance;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifySettingsProviderTests
{
    private readonly NotifyOptions options = new();
    private NotifyOverrides overrides = NotifyOverrides.None;

    private NotifySettingsProvider Provider() => new(() => this.options, () => this.overrides, NullLogger<NotifySettingsProvider>.Instance);

    [Fact]
    public void Current_OverlaysOverrides()
    {
        this.overrides = NotifyOverrides.None with { DailyBudget = 3, BurstPerMinute = 2 };

        Assert.Equal(3, this.Provider().Current.DailyBudget);
    }

    [Fact]
    public void Current_InvalidCombination_FallsBackToDefaults()
    {
        this.overrides = NotifyOverrides.None with { BurstPerMinute = 500 };

        Assert.Same(NotifySettings.Default, this.Provider().Current);
    }

    [Fact]
    public void Current_CachedUntilAnInputChanges()
    {
        var provider = this.Provider();
        var first = provider.Current;

        Assert.Same(first, provider.Current);
        this.overrides = NotifyOverrides.None with { UrgentPerDay = 1 };
        Assert.Equal(1, provider.Current.UrgentPerDay);
    }

    [Fact]
    public void Current_WithoutOverrideSource_UsesOptions()
    {
        var provider = new NotifySettingsProvider(() => this.options, overrides: null, NullLogger<NotifySettingsProvider>.Instance);

        Assert.Equal(240, provider.Current.DailyBudget);
    }
}
