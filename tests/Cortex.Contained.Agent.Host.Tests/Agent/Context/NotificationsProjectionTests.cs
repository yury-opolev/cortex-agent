using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class NotificationsProjectionTests
{
    private readonly INotifyStatusSource source = Substitute.For<INotifyStatusSource>();

    private static NotifyStatus Status(bool enabled = true, bool quiet = true, int queued = 3) => new(
        enabled, quiet, new TimeOnly(8, 0), new TimeOnly(22, 0), queued,
        queued > 0 ? new DateTimeOffset(2026, 11, 30, 7, 0, 0, TimeSpan.Zero) : null,
        SentToday: 7, DailyBudget: 240, SentLastMinute: 1, BurstPerMinute: 12, UrgentToday: 1, UrgentPerDay: 6, ActiveMutes: 2);

    [Fact]
    public async Task Render_QuietWithQueue_OneLine()
    {
        this.source.GetAsync(Arg.Any<CancellationToken>()).Returns(Status());

        var section = await new NotificationsProjection(this.source).RenderAsync(StateTestKit.Context(), 250, CancellationToken.None);

        Assert.Equal("notifications", section!.Name);
        Assert.Equal("quiet hours now (22:00–08:00) · 3 queued → digest Mon 08:00 · budget 7/240 today · urgent 1/6 · mutes 2", section.Body);
    }

    [Fact]
    public async Task Render_ActiveWithoutQueue()
    {
        this.source.GetAsync(Arg.Any<CancellationToken>()).Returns(Status(quiet: false, queued: 0));

        var section = await new NotificationsProjection(this.source).RenderAsync(StateTestKit.Context(), 250, CancellationToken.None);

        Assert.Equal("active hours (08:00–22:00) · budget 7/240 today · urgent 1/6 · mutes 2", section!.Body);
    }

    [Fact]
    public async Task Render_Disabled_Nothing()
    {
        this.source.GetAsync(Arg.Any<CancellationToken>()).Returns(Status(enabled: false));

        Assert.Null(await new NotificationsProjection(this.source).RenderAsync(StateTestKit.Context(), 250, CancellationToken.None));
    }

    [Fact]
    public async Task Render_StorageLocked_NeverWaits()
    {
        var storage = Substitute.For<IStorageState>();
        storage.CanServeWithoutWaiting.Returns(false);

        var section = await new NotificationsProjection(this.source, storage).RenderAsync(StateTestKit.Context(), 250, CancellationToken.None);

        Assert.Equal("unavailable (storage locked)", section!.Body);
        await this.source.DidNotReceive().GetAsync(Arg.Any<CancellationToken>());
    }
}
