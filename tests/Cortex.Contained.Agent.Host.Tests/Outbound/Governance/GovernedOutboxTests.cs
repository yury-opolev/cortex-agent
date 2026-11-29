using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class GovernedOutboxTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();
    private readonly HashSet<string> urgentTasks = new(StringComparer.Ordinal);
    private NotifySettings settings = NotifySettings.Default;
    private bool outboxEnabled = true;

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private GovernedOutbox Governed() => new(
        this.h.Outbox,
        this.h.Store,
        this.h.Store,
        () => this.settings,
        () => this.outboxEnabled,
        this.h.Time,
        NotifyTestKit.Paris,
        this.urgentTasks.Contains,
        NullLogger<GovernedOutbox>.Instance,
        new NotifyEventRecorder(this.h.Store, this.h.Time, NullLogger<NotifyEventRecorder>.Instance),
        mutes: this.h.Store);

    private void At(DateTimeOffset instant) => this.h.Time.SetUtcNow(instant);

    private static IDisposable TaskRun(string taskId = "t1") =>
        RunScope.Begin(new RunProvenance("run_" + taskId, AuthorKinds.ScheduledTask, taskId, "discord-dm", $"scheduled task {taskId} (\"weather\")"));

    private async Task<OutboxResult> SendAsync(OutboundRequest request)
    {
        using var run = TaskRun();
        return await this.Governed().SendAsync(request, CancellationToken.None);
    }

    [Fact]
    public async Task SendAsync_ActiveHoursWithinBudget_PassesThrough()
    {
        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Rain"));

        Assert.Null(result.Governance);
        Assert.NotNull(result.OutboxId);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task SendAsync_QuietHours_QueuedWithoutOutboxRowOrSend()
    {
        this.At(NotifyTestKit.Winter(23));

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Rain from 07:00"));

        Assert.Equal("queued", result.Governance);
        Assert.Equal(OutboxState.Pending, result.State);
        Assert.Null(result.OutboxId);
        Assert.Empty(this.h.Transport.Sent);
        Assert.Null(await this.h.Store.GetOutboxByKeyAsync("k1", CancellationToken.None));
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), result.ReleaseAt);
        Assert.StartsWith("Not sent now (quiet hours 22:00–08:00). Queued as nq_", result.GovernanceNote, StringComparison.Ordinal);
        var row = await this.h.Store.GetNotificationAsync(result.QueueId!, CancellationToken.None);
        Assert.Equal("task:t1", row!.ProducerKey);
        Assert.Equal(MessageCategory.Deferred, (await this.h.MessageAsync("discord-dm", result.MessageRowId!.Value)).Category);
        var queued = Assert.Single(await this.h.Store.ListRunAsync("run_t1", CancellationToken.None), e => e.Type == EventTypes.NotifyQueued);
        Assert.DoesNotContain("Rain", queued.Payload.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendAsync_SameKeyTwiceInQuietHours_OneQueueItem()
    {
        this.At(NotifyTestKit.Winter(23));

        var first = await this.SendAsync(OutboxHarness.Proactive("k1", "Rain"));
        var second = await this.SendAsync(OutboxHarness.Proactive("k1", "Rain"));

        Assert.Equal(first.QueueId, second.QueueId);
        Assert.True(second.Replayed);
        Assert.Equal(1, await this.h.Store.CountQueuedNotificationsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SendAsync_HourlyBudgetUsed_QueuedUntilNextHour()
    {
        for (var i = 0; i < 4; i++)
        {
            Assert.Null((await this.SendAsync(OutboxHarness.Proactive($"k{i}", $"update {i}"))).Governance);
        }

        var fifth = await this.SendAsync(OutboxHarness.Proactive("k4", "update 4"));

        Assert.Equal("queued", fifth.Governance);
        Assert.Equal(NotifyTestKit.Winter(11), fifth.ReleaseAt);
        Assert.Contains("hourly notification budget of 4 used", fifth.GovernanceNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendAsync_Concurrent_NeverExceedsTheHourlyBudget()
    {
        // A slow inner outbox widens the count-then-insert window the decorator must close.
        var slow = Substitute.For<IOutbox>();
        slow.SendAsync(Arg.Any<OutboundRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(30);
            return await this.h.Outbox.SendAsync(call.Arg<OutboundRequest>(), call.Arg<CancellationToken>());
        });
        var governed = new GovernedOutbox(slow, this.h.Store, this.h.Store, () => this.settings, () => true, this.h.Time, NotifyTestKit.Paris, this.urgentTasks.Contains, NullLogger<GovernedOutbox>.Instance);

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            using var run = TaskRun();
            return await governed.SendAsync(OutboxHarness.Proactive($"c{i}", $"update {i}"), CancellationToken.None);
        }));

        Assert.Equal(4, results.Count(r => r.Governance is null));
        Assert.Equal(8, results.Count(r => r.Governance == "queued"));
        Assert.Equal(4, this.h.Transport.Sent.Count);
    }

    [Fact]
    public async Task SendAsync_FailedRows_DoNotCountTowardTheBudget()
    {
        this.h.Transport.Default = new TransportOutcome(TransportResult.Rejected) { ErrorClass = "rejected" };
        for (var i = 0; i < 4; i++)
        {
            await this.SendAsync(OutboxHarness.Proactive($"k{i}", $"update {i}"));
        }

        var fifth = await this.SendAsync(OutboxHarness.Proactive("k4", "update 4"));

        Assert.Null(fifth.Governance);
        Assert.Equal(5, this.h.Transport.Sent.Count);
    }

    [Fact]
    public async Task SendAsync_NewInstance_StillSeesTheBudgetSpent()
    {
        for (var i = 0; i < 4; i++)
        {
            await this.SendAsync(OutboxHarness.Proactive($"k{i}", $"update {i}"));
        }

        using var run = TaskRun();
        var afterRestart = await this.Governed().SendAsync(OutboxHarness.Proactive("k4", "update 4"), CancellationToken.None);

        Assert.Equal("queued", afterRestart.Governance);
    }

    [Fact]
    public async Task SendAsync_ExplicitUrgentInQuietHours_SentAndMarkedUrgent()
    {
        this.At(NotifyTestKit.Winter(23));

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Leave now") with { Urgent = true, UrgentReason = UrgentReasons.TimeCritical });

        Assert.Null(result.Governance);
        var row = await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None);
        Assert.True(OutboxExtra.Deserialize(row!.ExtraJson).Urgent);
    }

    [Fact]
    public async Task SendAsync_UrgentOverQuota_GovernedAsNormal()
    {
        this.settings = NotifySettings.Default with { UrgentPerDay = 1 };
        this.At(NotifyTestKit.Winter(23));
        await this.SendAsync(OutboxHarness.Proactive("k1", "first") with { Urgent = true, UrgentReason = UrgentReasons.Safety });

        var second = await this.SendAsync(OutboxHarness.Proactive("k2", "second") with { Urgent = true, UrgentReason = UrgentReasons.Safety });

        Assert.Equal("queued", second.Governance);
        Assert.StartsWith("Urgent quota (1/day) used; governed as a normal notification: Not sent now", second.GovernanceNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendAsync_UrgentOverQuotaInActiveHours_SentWithNote()
    {
        this.settings = NotifySettings.Default with { UrgentPerDay = 0 };

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "x") with { Urgent = true, UrgentReason = UrgentReasons.Safety });

        Assert.NotNull(result.OutboxId);
        Assert.Equal("Urgent quota (0/day) used; sent as a normal notification.", result.GovernanceNote);
        Assert.False(OutboxExtra.Deserialize((await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!.ExtraJson).Urgent);
    }

    [Fact]
    public async Task SendAsync_TimerRun_UrgentWithoutAsking()
    {
        this.At(NotifyTestKit.Winter(23));
        using var run = RunScope.Begin(new RunProvenance("run_tm", AuthorKinds.Timer, null, "discord-dm", "timer x1"));

        var result = await this.Governed().SendAsync(OutboxHarness.Proactive("k1", "Next set"), CancellationToken.None);

        Assert.Null(result.Governance);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task SendAsync_UrgentTaskRun_UrgentWithoutAsking()
    {
        this.urgentTasks.Add("t1");
        this.At(NotifyTestKit.Winter(23));

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Take the pills"));

        Assert.Null(result.Governance);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task SendAsync_GreetingOrVoice_NeverGoverned()
    {
        this.At(NotifyTestKit.Winter(23));

        var greeting = await this.SendAsync(OutboxHarness.Proactive("g1", "Continuing here", kind: OutboundKind.Greeting));
        var voice = await this.SendAsync(OutboxHarness.Proactive("v1", "spoken") with { Hints = new OutboundHints { IsVoice = true } });

        Assert.Null(greeting.Governance);
        Assert.Null(voice.Governance);
        Assert.Equal(2, this.h.Transport.Sent.Count);
    }

    [Fact]
    public async Task SendAsync_GovernanceOrOutboxDisabled_PassesThrough()
    {
        this.At(NotifyTestKit.Winter(23));
        this.settings = NotifySettings.Default with { Enabled = false };
        var disabled = await this.SendAsync(OutboxHarness.Proactive("k1", "one"));
        this.settings = NotifySettings.Default;
        this.outboxEnabled = false;
        var noOutbox = await this.SendAsync(OutboxHarness.Proactive("k2", "two"));

        Assert.Null(disabled.Governance);
        Assert.Null(noOutbox.Governance);
        Assert.Equal(2, this.h.Transport.Sent.Count);
    }

    [Fact]
    public async Task SendAsync_WouldExpireBeforeRelease_SuppressedNotQueued()
    {
        this.At(NotifyTestKit.Winter(23));

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Rain in 10 minutes") with { NotifyExpiresAfter = TimeSpan.FromMinutes(30) });

        Assert.Equal(NotifyReasons.Expired, result.Governance);
        Assert.Equal(OutboxState.Suppressed, result.State);
        Assert.Equal("Not sent: it would expire before the next allowed time (Mon 08:00). Do not resend.", result.GovernanceNote);
        Assert.Equal(0, await this.h.Store.CountQueuedNotificationsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SendAsync_FollowupInQuietHours_QueuedUnderTheSubagentProducer()
    {
        this.At(NotifyTestKit.Winter(23));
        var followup = OutboxHarness.Proactive("followup:s9", "Gate changed to B12") with { Kind = OutboundKind.Followup };

        using var run = RunScope.Begin(new RunProvenance("run_f", AuthorKinds.Main, null, "discord-dm", "completion of subagent s9"));
        var result = await this.Governed().SendAsync(followup, CancellationToken.None);

        var row = await this.h.Store.GetNotificationAsync(result.QueueId!, CancellationToken.None);
        Assert.Equal("producer:subagent:s9", row!.ProducerKey);
    }

    [Fact]
    public async Task SendAsync_MutedTask_SuppressedWithoutRowAndHitCounted()
    {
        var rule = (await this.h.Store.AddMuteRuleAsync(
            new MuteRule(EventIds.NewMuteRuleId(), MuteKeyTypes.Task, "t1") { Label = "weather", CreatedAt = NotifyTestKit.Winter(9, 0, day: 28) },
            CancellationToken.None)).Rule;

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Rain"));

        Assert.Equal(NotifyReasons.Muted, result.Governance);
        Assert.Equal(OutboxState.Suppressed, result.State);
        Assert.Equal($"Not sent: the owner muted notifications for task \"weather\" (rule {rule.Id}, 2026-11-28). Do not resend.", result.GovernanceNote);
        Assert.Empty(this.h.Transport.Sent);
        Assert.Null(await this.h.Store.GetOutboxByKeyAsync("k1", CancellationToken.None));
        Assert.Equal(1, (await this.h.Store.GetMuteRuleAsync(rule.Id, CancellationToken.None))!.HitCount);
    }

    [Fact]
    public async Task SendAsync_OwnerRequested_SentInQuietHoursPastMutesWithoutUrgentQuota()
    {
        this.At(NotifyTestKit.Winter(23));
        await this.h.Store.AddMuteRuleAsync(new MuteRule(EventIds.NewMuteRuleId(), MuteKeyTypes.Topic, "rain") { CreatedAt = NotifyTestKit.Winter(9) }, CancellationToken.None);

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Rain tomorrow") with { OwnerRequested = true });

        Assert.Null(result.Governance);
        Assert.NotNull(result.OutboxId);
        Assert.False(OutboxExtra.Deserialize((await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!.ExtraJson).Urgent);
    }

    [Fact]
    public async Task SendAsync_TopicMute_BeatsUrgent()
    {
        await this.h.Store.AddMuteRuleAsync(new MuteRule(EventIds.NewMuteRuleId(), MuteKeyTypes.Topic, "rain") { CreatedAt = NotifyTestKit.Winter(9) }, CancellationToken.None);

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Heavy RAIN now") with { Urgent = true, UrgentReason = UrgentReasons.Safety });

        Assert.Equal(NotifyReasons.Muted, result.Governance);
        Assert.Empty(this.h.Transport.Sent);
    }

    [Fact]
    public async Task SendAsync_Queued_StoresTheItemsGroundingLabels()
    {
        await using var g = new OutboxHarness(withGrounding: true);
        var governed = new GovernedOutbox(
            g.Outbox, g.Store, g.Store, () => NotifySettings.Default, () => true, g.Time, NotifyTestKit.Paris, _ => false,
            NullLogger<GovernedOutbox>.Instance, grounding: g.Grounding);
        g.Time.SetUtcNow(NotifyTestKit.Winter(23));

        OutboxResult result;
        using (TaskRun())
        {
            g.GroundingCache.AddResult(RunScope.Current!, "ev_fit", [new EvidenceValue(GroundingValueKind.Duration, 467)], failed: false);
            result = await governed.SendAsync(OutboxHarness.Proactive("k1", "You slept 7h47m"), CancellationToken.None);
        }

        var row = await g.Store.GetNotificationAsync(result.QueueId!, CancellationToken.None);
        var grounding = GroundingSpanCodec.Deserialize(row!.GroundingJson);
        Assert.Equal(1, grounding!.Grounded);
        Assert.Equal(GroundingResult.ShaOf("You slept 7h47m"), grounding.TextSha);
    }
}
