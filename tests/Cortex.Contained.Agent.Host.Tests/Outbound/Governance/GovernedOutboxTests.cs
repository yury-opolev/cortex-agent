using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class GovernedOutboxTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly OutboxHarness h = new();
    private readonly HashSet<string> urgentTasks = new(StringComparer.Ordinal);
    private NotifySettings settings = NotifySettings.Default;
    private bool outboxEnabled = true;

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private GovernedOutbox Governed() => this.Governed(this.h);

    private GovernedOutbox Governed(OutboxHarness harness) => new(
        harness.Outbox,
        harness.Store,
        harness.Store,
        () => this.settings,
        () => this.outboxEnabled,
        harness.Time,
        NotifyTestKit.Paris,
        this.urgentTasks.Contains,
        NullLogger<GovernedOutbox>.Instance,
        new NotifyEventRecorder(harness.Store, harness.Time, NullLogger<NotifyEventRecorder>.Instance),
        mutes: harness.Store);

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
    public async Task SendAsync_BurstCapUsed_RejectedNotQueuedNorSent()
    {
        for (var i = 0; i < 12; i++)
        {
            Assert.Null((await this.SendAsync(OutboxHarness.Proactive($"k{i}", $"update {i}"))).Governance);
        }

        var thirteenth = await this.SendAsync(OutboxHarness.Proactive("k12", "update 12"));

        Assert.Equal(OutboxState.Suppressed, thirteenth.State);
        Assert.Null(thirteenth.Governance);
        Assert.Equal("Not sent: notification burst limit reached (12 per minute). Combine messages or try again shortly.", thirteenth.Rejection);
        Assert.Equal(12, this.h.Transport.Sent.Count);
        Assert.Equal(0, await this.h.Store.CountQueuedNotificationsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SendAsync_BurstWindowPassed_SendsAgain()
    {
        for (var i = 0; i < 12; i++)
        {
            await this.SendAsync(OutboxHarness.Proactive($"k{i}", $"update {i}"));
        }

        this.h.Time.Advance(TimeSpan.FromSeconds(61));
        var next = await this.SendAsync(OutboxHarness.Proactive("k12", "update 12"));

        Assert.NotNull(next.OutboxId);
    }

    [Fact]
    public async Task SendAsync_DailyBudgetUsed_RejectedWithDailyMessage()
    {
        this.settings = NotifySettings.Default with { DailyBudget = 2, BurstPerMinute = 2 };
        for (var i = 0; i < 2; i++)
        {
            await this.SendAsync(OutboxHarness.Proactive($"k{i}", $"update {i}"));
            this.h.Time.Advance(TimeSpan.FromMinutes(5));
        }

        var third = await this.SendAsync(OutboxHarness.Proactive("k2", "update 2"));

        Assert.Equal("Not sent: daily notification limit reached (2 per day).", third.Rejection);
        Assert.Equal(2, this.h.Transport.Sent.Count);
    }

    [Fact]
    public async Task SendAsync_Concurrent_NeverExceedsTheBurstCap()
    {
        // A slow inner outbox widens the count-then-insert window the decorator must close.
        var slow = Substitute.For<IOutbox>();
        slow.SendAsync(Arg.Any<OutboundRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(30);
            return await this.h.Outbox.SendAsync(call.Arg<OutboundRequest>(), call.Arg<CancellationToken>());
        });
        var governed = new GovernedOutbox(slow, this.h.Store, this.h.Store, () => this.settings, () => true, this.h.Time, NotifyTestKit.Paris, this.urgentTasks.Contains, NullLogger<GovernedOutbox>.Instance);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(async i =>
        {
            using var run = TaskRun();
            return await governed.SendAsync(OutboxHarness.Proactive($"c{i}", $"update {i}"), CancellationToken.None);
        }));

        Assert.Equal(12, results.Count(r => r.OutboxId is not null));
        Assert.Equal(8, results.Count(r => r.Rejection is not null));
        Assert.Equal(12, this.h.Transport.Sent.Count);
    }

    [Fact]
    public async Task SendAsync_FailedRows_DoNotCountTowardTheBudget()
    {
        this.h.Transport.Default = new TransportOutcome(TransportResult.Rejected) { ErrorClass = "rejected" };
        for (var i = 0; i < 12; i++)
        {
            await this.SendAsync(OutboxHarness.Proactive($"k{i}", $"update {i}"));
        }

        var next = await this.SendAsync(OutboxHarness.Proactive("k12", "update 12"));

        Assert.Null(next.Governance);
        Assert.Null(next.Rejection);
        Assert.Equal(13, this.h.Transport.Sent.Count);
    }

    [Fact]
    public async Task SendAsync_NewInstance_StillSeesTheBudgetSpent()
    {
        for (var i = 0; i < 12; i++)
        {
            await this.SendAsync(OutboxHarness.Proactive($"k{i}", $"update {i}"));
        }

        using var run = TaskRun();
        var afterRestart = await this.Governed().SendAsync(OutboxHarness.Proactive("k12", "update 12"), CancellationToken.None);

        Assert.NotNull(afterRestart.Rejection);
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
    public async Task SendAsync_TimerRun_SentInQuietHoursWithoutUsingTheUrgentQuota()
    {
        this.At(NotifyTestKit.Winter(23));
        using var run = RunScope.Begin(new RunProvenance("run_tm", AuthorKinds.Timer, null, "discord-dm", "timer x1"));

        var result = await this.Governed().SendAsync(OutboxHarness.Proactive("k1", "Next set"), CancellationToken.None);

        Assert.Null(result.Governance);
        Assert.Single(this.h.Transport.Sent);
        Assert.False(OutboxExtra.Deserialize((await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!.ExtraJson).Urgent);
    }

    [Fact]
    public async Task SendAsync_GymSessionTimers_AllSentThroughQuietHoursAndPastTheCaps()
    {
        await using var prod = new OutboxHarness(withPolicy: true);
        prod.Time.SetUtcNow(NotifyTestKit.Winter(6, 50, day: 30));
        var dispatcher = new ProactiveMessageDispatcher(this.Governed(prod), NullLogger<ProactiveMessageDispatcher>.Instance);
        var results = new List<ProactiveDispatchResult>();

        for (var i = 0; i < 25; i++)
        {
            using var run = RunScope.Begin(new RunProvenance($"run_tm{i}", AuthorKinds.Timer, null, "discord-dm", $"timer x{i}"));
            results.Add(await dispatcher.DispatchAsync("discord-dm", $"Rest over, set {i}", null, CancellationToken.None));
            prod.Time.Advance(TimeSpan.FromSeconds(144));
        }

        Assert.All(results, r => Assert.True(r.Success, r.Error));
        Assert.Equal(25, prod.Transport.Sent.Count);
        Assert.Equal(0, await prod.Store.CountQueuedNotificationsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SendAsync_ProactiveSendsSpreadOverAnHour_AllGoOutWithTheProductionPolicy()
    {
        await using var prod = new OutboxHarness(withPolicy: true);
        var dispatcher = new ProactiveMessageDispatcher(this.Governed(prod), NullLogger<ProactiveMessageDispatcher>.Instance);
        var results = new List<ProactiveDispatchResult>();

        for (var i = 0; i < 20; i++)
        {
            using var run = TaskRun($"t{i}");
            results.Add(await dispatcher.DispatchAsync("discord-dm", $"update {i}", null, CancellationToken.None));
            prod.Time.Advance(TimeSpan.FromMinutes(2));
        }

        Assert.All(results, r => Assert.True(r.Success, r.Error));
        Assert.Equal(20, prod.Transport.Sent.Count);
    }

    [Fact]
    public async Task SendAsync_TimerRunWithTimerMute_Suppressed()
    {
        await this.h.Store.AddMuteRuleAsync(new MuteRule(EventIds.NewMuteRuleId(), MuteKeyTypes.Producer, "timer") { CreatedAt = NotifyTestKit.Winter(9) }, CancellationToken.None);
        using var run = RunScope.Begin(new RunProvenance("run_tm", AuthorKinds.Timer, null, "discord-dm", "timer x1"));

        var result = await this.Governed().SendAsync(OutboxHarness.Proactive("k1", "Next set"), CancellationToken.None);

        Assert.Equal(NotifyReasons.Muted, result.Governance);
        Assert.Empty(this.h.Transport.Sent);
    }

    [Fact]
    public async Task DispatchAsync_ThirteenProactiveSendsInAMinute_ThirteenthFailsWithATruthfulError()
    {
        var dispatcher = new ProactiveMessageDispatcher(this.Governed(), NullLogger<ProactiveMessageDispatcher>.Instance);
        var results = new List<ProactiveDispatchResult>();

        for (var i = 0; i < 13; i++)
        {
            using var run = TaskRun();
            results.Add(await dispatcher.DispatchAsync("discord-dm", $"update {i}", null, CancellationToken.None));
        }

        Assert.All(results.Take(12), r => Assert.True(r.Success));
        Assert.False(results[12].Success);
        Assert.Equal("Not sent: notification burst limit reached (12 per minute). Combine messages or try again shortly.", results[12].Error);
        Assert.Equal(12, this.h.Transport.Sent.Count);
    }

    [Fact]
    public async Task SendAsync_FollowupOverTheBurstCap_DroppedNotSentNorQueued()
    {
        for (var i = 0; i < 12; i++)
        {
            await this.SendAsync(OutboxHarness.Proactive($"k{i}", $"update {i}"));
        }

        var followup = OutboxHarness.Proactive("followup:s9", "Gate changed to B12") with { Kind = OutboundKind.Followup };
        using var run = RunScope.Begin(new RunProvenance("run_f", AuthorKinds.Main, null, "discord-dm", "completion of subagent s9"));
        var result = await this.Governed().SendAsync(followup, CancellationToken.None);

        Assert.Equal(OutboxState.Suppressed, result.State);
        Assert.Null(result.OutboxId);
        Assert.Equal(12, this.h.Transport.Sent.Count);
        Assert.Equal(0, await this.h.Store.CountQueuedNotificationsAsync(CancellationToken.None));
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
