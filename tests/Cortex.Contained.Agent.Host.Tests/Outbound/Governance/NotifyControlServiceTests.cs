using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyControlServiceTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly OutboxHarness h = new();
    private readonly string dir = Path.Combine(Path.GetTempPath(), "notify-control-" + Guid.NewGuid().ToString("N"));
    private readonly NotifyOptions options = new();
    private readonly NotifySettingsProvider provider;
    private readonly NotifyReleaser releaser;
    private readonly NotifyControlService control;

    public NotifyControlServiceTests()
    {
        var settingsStore = new NotifySettingsStore(Path.Combine(this.dir, "notify-settings.json"), NullLogger<NotifySettingsStore>.Instance);
        this.provider = new NotifySettingsProvider(() => this.options, () => settingsStore.Current, NullLogger<NotifySettingsProvider>.Instance);
        this.releaser = new NotifyReleaser(this.h.Store, this.h.Store, this.h.Outbox, () => this.provider.Current, this.h.Time, NotifyTestKit.Paris, NullLogger<NotifyReleaser>.Instance);
        this.control = new NotifyControlService(
            settingsStore,
            () => this.options,
            () => this.provider.Current,
            new NotifyStatusReader(this.h.Store, this.h.Store, () => this.provider.Current, this.h.Time, NotifyTestKit.Paris),
            new NotifyMuteService(this.h.Store, this.h.Time, NotifyTestKit.Paris, NullLogger<NotifyMuteService>.Instance),
            this.releaser,
            this.h.Time,
            "Europe/Paris");
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        this.releaser.Dispose();
        await this.h.DisposeAsync();
        try { Directory.Delete(this.dir, recursive: true); } catch (IOException) { }
    }

    private async Task QueueAsync(string key)
    {
        var governed = new GovernedOutbox(this.h.Outbox, this.h.Store, this.h.Store, () => this.provider.Current, () => true, this.h.Time, NotifyTestKit.Paris, _ => false, NullLogger<GovernedOutbox>.Instance, mutes: this.h.Store);
        using var run = RunScope.Begin(new RunProvenance("run_" + key, AuthorKinds.ScheduledTask, "t1", "discord-dm", "weather"));
        await governed.SendAsync(OutboxHarness.Proactive(key, "Rain"), CancellationToken.None);
    }

    [Fact]
    public void GetSettings_EffectiveValuesAndZone()
    {
        var settings = this.control.GetSettings();

        Assert.Equal("08:00", settings.ActiveStart);
        Assert.Equal("22:00", settings.ActiveEnd);
        Assert.Equal(string.Empty, settings.DefaultChannel);
        Assert.Equal("Europe/Paris", settings.TimeZone);
    }

    [Fact]
    public void Update_Valid_AppliedAndEffective()
    {
        var result = this.control.Update(new NotifySettingsPatchDto { DailyBudget = 20, DefaultChannel = "discord-dm" });

        Assert.True(result.Applied);
        Assert.Equal(20, result.Settings.DailyBudget);
        Assert.Equal("discord-dm", result.Settings.DefaultChannel);
    }

    [Fact]
    public void Update_Invalid_ErrorsAndUnchanged()
    {
        var result = this.control.Update(new NotifySettingsPatchDto { BurstPerMinute = 500 });

        Assert.False(result.Applied);
        Assert.Contains("burstPerMinute must not exceed dailyBudget.", result.Errors);
        Assert.Equal(12, result.Settings.BurstPerMinute);
    }

    [Fact]
    public async Task GetStatus_CountsQueueMutesAndQuietHours()
    {
        this.h.Time.SetUtcNow(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1");
        await this.control.AddMuteAsync(new MuteRuleCreateDto { KeyType = "topic", KeyValue = "wind" }, CancellationToken.None);

        var status = await this.control.GetStatusAsync(CancellationToken.None);

        Assert.True(status.QuietNow);
        Assert.Equal(1, status.Queued);
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), status.NextDigestAt);
        Assert.Equal(1, status.ActiveMutes);
        Assert.Equal("Europe/Paris", status.TimeZone);
    }

    [Fact]
    public async Task AddMute_InvalidScope_Throws()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => this.control.AddMuteAsync(new MuteRuleCreateDto { KeyType = "channel", KeyValue = "x" }, CancellationToken.None));
    }

    [Fact]
    public async Task ListAndRemoveMutes()
    {
        var added = await this.control.AddMuteAsync(new MuteRuleCreateDto { KeyType = "topic", KeyValue = "rain", Duration = "week" }, CancellationToken.None);

        var listed = Assert.Single(await this.control.ListMutesAsync(CancellationToken.None));
        Assert.Equal(added.Id, listed.Id);
        Assert.True(listed.Active);
        Assert.NotNull(listed.ExpiresAt);
        Assert.True(await this.control.RemoveMuteAsync(added.Id, CancellationToken.None));
        Assert.Empty(await this.control.ListMutesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Release_SendsTheQueueNow()
    {
        this.h.Time.SetUtcNow(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1");

        var result = await this.control.ReleaseAsync(CancellationToken.None);

        Assert.Equal(1, result.Digested);
        Assert.NotNull(result.DigestOutboxId);
    }
}
