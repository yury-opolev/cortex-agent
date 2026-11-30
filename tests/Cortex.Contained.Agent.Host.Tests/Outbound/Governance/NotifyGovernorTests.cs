using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyGovernorTests
{
    private static NotifyRequest Request(bool urgent = false, string text = "Rain from 07:00", DateTimeOffset? expiresAt = null) =>
        new("proactive", "discord-dm", text, "task:t1", "t1", urgent, urgent ? UrgentReasons.TimeCritical : null, expiresAt);

    private static NotifyContext Context(DateTimeOffset now, int today = 0, int lastMinute = 0, int urgentToday = 0, NotifySettings? settings = null, params MuteRule[] mutes) =>
        new(now, NotifyTestKit.Paris, settings ?? NotifySettings.Default, today, lastMinute, urgentToday, mutes);

    [Fact]
    public void Decide_ActiveHoursWithinBudget_Sends()
    {
        var decision = NotifyGovernor.Decide(Request(), Context(NotifyTestKit.Winter(10)));

        var send = Assert.IsType<SendNow>(decision);
        Assert.False(send.Urgent);
    }

    [Fact]
    public void Decide_Disabled_SendsEvenInQuietHours()
    {
        var decision = NotifyGovernor.Decide(Request(), Context(NotifyTestKit.Winter(23), settings: NotifySettings.Default with { Enabled = false }));

        Assert.IsType<SendNow>(decision);
    }

    [Fact]
    public void Decide_MuteBeatsUrgent()
    {
        var mute = new MuteRule("mr_1", MuteKeyTypes.Task, "t1");

        var decision = NotifyGovernor.Decide(Request(urgent: true), Context(NotifyTestKit.Winter(10), mutes: mute));

        var suppressed = Assert.IsType<SuppressNotification>(decision);
        Assert.Equal(NotifyReasons.Muted, suppressed.Reason);
        Assert.Equal("mr_1", suppressed.RuleId);
    }

    [Fact]
    public void Decide_ExpiredMute_Ignored()
    {
        var now = NotifyTestKit.Winter(10);
        var mute = new MuteRule("mr_1", MuteKeyTypes.Task, "t1") { ExpiresAt = now.AddMinutes(-1) };

        Assert.IsType<SendNow>(NotifyGovernor.Decide(Request(), Context(now, mutes: mute)));
    }

    [Fact]
    public void Decide_OwnerRequested_SendsInQuietHoursOverBudgetAndMutes_WithoutUrgentQuota()
    {
        var mute = new MuteRule("mr_1", MuteKeyTypes.Topic, "rain");
        var request = Request() with { OwnerRequested = true };

        var decision = NotifyGovernor.Decide(request, Context(NotifyTestKit.Winter(23), today: 240, lastMinute: 12, urgentToday: 6, mutes: mute));

        var send = Assert.IsType<SendNow>(decision);
        Assert.False(send.Urgent);
        Assert.Equal(NotifyReasons.OwnerRequested, send.Reason);
    }

    [Fact]
    public void Decide_UrgentBeatsQuietHours()
    {
        var send = Assert.IsType<SendNow>(NotifyGovernor.Decide(Request(urgent: true), Context(NotifyTestKit.Winter(23))));

        Assert.True(send.Urgent);
        Assert.False(send.UrgentQuotaExceeded);
    }

    [Fact]
    public void Decide_UrgentOverQuota_GovernedAsNormal()
    {
        var decision = NotifyGovernor.Decide(Request(urgent: true), Context(NotifyTestKit.Winter(23), urgentToday: 6));

        var queued = Assert.IsType<QueueForDigest>(decision);
        Assert.True(queued.UrgentQuotaExceeded);
        Assert.Equal(NotifyReasons.QuietHours, queued.Reason);
    }

    [Fact]
    public void Decide_QuietHours_QueuesUntilNextStart()
    {
        var queued = Assert.IsType<QueueForDigest>(NotifyGovernor.Decide(Request(), Context(NotifyTestKit.Winter(23))));

        Assert.Equal(NotifyReasons.QuietHours, queued.Reason);
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), queued.ReleaseAt);
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30).AddHours(18), queued.ExpiresAt);
    }

    [Fact]
    public void Decide_BurstCapUsed_RejectsInsteadOfQueueing()
    {
        var decision = NotifyGovernor.Decide(Request(), Context(NotifyTestKit.Winter(10, 20), today: 12, lastMinute: 12));

        Assert.Equal(NotifyReasons.BurstLimit, Assert.IsType<RejectNotification>(decision).Reason);
    }

    [Fact]
    public void Decide_BelowBurstCap_Sends()
    {
        Assert.IsType<SendNow>(NotifyGovernor.Decide(Request(), Context(NotifyTestKit.Winter(10, 20), today: 11, lastMinute: 11)));
    }

    [Fact]
    public void Decide_DailyBudgetUsed_RejectsInsteadOfQueueing()
    {
        var decision = NotifyGovernor.Decide(Request(), Context(NotifyTestKit.Winter(15), today: 240, lastMinute: 1));

        Assert.Equal(NotifyReasons.DailyBudget, Assert.IsType<RejectNotification>(decision).Reason);
    }

    [Fact]
    public void Decide_QuietHoursOverCaps_StillQueuesForTheDigest()
    {
        var decision = NotifyGovernor.Decide(Request(), Context(NotifyTestKit.Winter(23), today: 240, lastMinute: 12));

        Assert.Equal(NotifyReasons.QuietHours, Assert.IsType<QueueForDigest>(decision).Reason);
    }

    [Fact]
    public void Decide_TimerRequest_SendsOverCapsAndInQuietHoursWithoutUrgentQuota()
    {
        var request = Request() with { OwnerRequested = true, MutesApply = true };

        var decision = NotifyGovernor.Decide(request, Context(NotifyTestKit.Winter(23), today: 240, lastMinute: 12, urgentToday: 6));

        var send = Assert.IsType<SendNow>(decision);
        Assert.False(send.Urgent);
        Assert.Equal(NotifyReasons.OwnerRequested, send.Reason);
    }

    [Fact]
    public void Decide_MutedTimerRequest_Suppressed()
    {
        var mute = new MuteRule("mr_1", MuteKeyTypes.Task, "t1");
        var request = Request() with { OwnerRequested = true, MutesApply = true };

        var decision = NotifyGovernor.Decide(request, Context(NotifyTestKit.Winter(10), mutes: mute));

        Assert.Equal(NotifyReasons.Muted, Assert.IsType<SuppressNotification>(decision).Reason);
    }

    [Fact]
    public void Decide_ReleaseAfterExpiry_SuppressedAsExpired()
    {
        var now = NotifyTestKit.Winter(23);

        var decision = NotifyGovernor.Decide(Request(expiresAt: now.AddMinutes(30)), Context(now));

        var suppressed = Assert.IsType<SuppressNotification>(decision);
        Assert.Equal(NotifyReasons.Expired, suppressed.Reason);
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), suppressed.ReleaseAt);
    }
}
