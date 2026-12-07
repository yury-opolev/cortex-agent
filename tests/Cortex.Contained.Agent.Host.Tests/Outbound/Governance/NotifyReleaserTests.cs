using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyReleaserTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly OutboxHarness h = new();
    private readonly NotifyEventRecorder events;
    private readonly NotifyReleaser releaser;
    private NotifySettings settings = NotifySettings.Default;

    public NotifyReleaserTests()
    {
        this.events = new NotifyEventRecorder(this.h.Store, this.h.Time, NullLogger<NotifyEventRecorder>.Instance);
        this.releaser = new NotifyReleaser(this.h.Store, this.h.Store, this.h.Outbox, () => this.settings, this.h.Time, NotifyTestKit.Paris, NullLogger<NotifyReleaser>.Instance, this.events, mutes: this.h.Store, isPrivateOrigin: origin => origin is "discord-dm" or "webchat-default");
        this.h.Store.OutboxObserver = new NotifyDigestRequeuer(this.h.Store, this.h.Time, NullLogger<NotifyDigestRequeuer>.Instance);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        this.releaser.Dispose();
        await this.h.DisposeAsync();
    }

    private void At(DateTimeOffset instant) => this.h.Time.SetUtcNow(instant);

    private async Task<OutboxResult> QueueAsync(string key, string text, string channel = "discord-dm", string? origin = null, bool inRun = true)
    {
        var governed = new GovernedOutbox(this.h.Outbox, this.h.Store, this.h.Store, () => this.settings, () => true, this.h.Time, NotifyTestKit.Paris, _ => false, NullLogger<GovernedOutbox>.Instance, this.events);
        using var run = inRun ? RunScope.Begin(new RunProvenance("run_" + key, AuthorKinds.ScheduledTask, "t1", origin ?? channel, "scheduled task t1 (\"weather\")")) : null;
        var result = await governed.SendAsync(OutboxHarness.Proactive(key, text, channel), CancellationToken.None);
        Assert.Equal("queued", result.Governance);
        return result;
    }

    [Fact]
    public async Task Release_DueItems_OneDigestAndItemsBecomeProactive()
    {
        this.At(NotifyTestKit.Winter(23));
        var rain = await this.QueueAsync("k1", "Rain from 07:00");
        this.At(NotifyTestKit.Winter(23, 30));
        await this.QueueAsync("k2", "Wind 40 km/h");
        this.At(NotifyTestKit.Winter(8, 1, day: 30));

        var result = await this.releaser.ReleaseAsync(force: false, CancellationToken.None);

        Assert.Equal(2, result.Digested);
        var envelope = Assert.Single(this.h.Transport.Sent);
        Assert.Equal(OutboundKind.Digest, envelope.Kind);
        Assert.StartsWith("While you were away — 2 updates (queued 23:00–23:30):", envelope.Text, StringComparison.Ordinal);
        Assert.Contains("Rain from 07:00", envelope.Text, StringComparison.Ordinal);
        Assert.Equal(MessageCategory.Proactive, (await this.h.MessageAsync("discord-dm", rain.MessageRowId!.Value)).Category);
        var item = await this.h.Store.GetNotificationAsync(rain.QueueId!, CancellationToken.None);
        Assert.Equal(NotifyQueueStates.Digested, item!.State);
        Assert.Equal(result.DigestOutboxId, item.DigestOutboxId);
    }

    private async Task<WorkingMemoryInputRows> ReflectorInputAsync() =>
        await this.h.Store.ReadWorkingMemoryInputAsync(
            new WorkingMemoryInputQuery(0, 0, new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), ["webchat-default", "discord-dm", "discord-voice", "voice-default"], 400),
            CancellationToken.None);

    [Fact]
    public async Task Release_GuildOriginItem_GetsItsOwnDigestThatTheReflectorNeverReads()
    {
        this.At(NotifyTestKit.Winter(23));
        var privateItem = await this.QueueAsync("k1", "Rain from 07:00");
        var guildItem = await this.QueueAsync("k2", "text derived from server chatter", channel: "discord-dm", origin: "discord-guild");
        this.At(NotifyTestKit.Winter(8, 1, day: 30));

        var result = await this.releaser.ReleaseAsync(force: false, CancellationToken.None);

        Assert.Equal(2, result.Digested);
        Assert.Equal(2, this.h.Transport.Sent.Count);
        var input = await this.ReflectorInputAsync();
        var texts = input.Messages.Select(m => m.Content).ToList();
        Assert.DoesNotContain(texts, t => t.Contains("server chatter", StringComparison.Ordinal));
        Assert.Contains(texts, t => t.Contains("Rain from 07:00", StringComparison.Ordinal));
        Assert.DoesNotContain(input.Messages, m => m.Id == guildItem.MessageRowId);
        Assert.Contains(input.Messages, m => m.Id == privateItem.MessageRowId);
        Assert.Empty(input.UnverifiedMessageIds);
    }

    [Fact]
    public async Task Release_UnknownOriginItem_IsDigestedSeparatelyAndReadAsUnverifiedNotAsEmmasWords()
    {
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain from 07:00");
        await this.QueueAsync("k2", "queued outside any run", inRun: false);
        this.At(NotifyTestKit.Winter(8, 1, day: 30));

        await this.releaser.ReleaseAsync(force: false, CancellationToken.None);

        Assert.Equal(2, this.h.Transport.Sent.Count);
        var input = await this.ReflectorInputAsync();
        var unverified = input.Messages.Where(m => input.UnverifiedMessageIds.Contains(m.Id)).Select(m => m.Content).ToList();
        Assert.Contains(unverified, t => t.Contains("queued outside any run", StringComparison.Ordinal));
        Assert.DoesNotContain(unverified, t => t.Contains("Rain from 07:00", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Release_GuildOriginMixedWithUnknownOrigin_DigestRunsUnderTheGuildOriginAndTheReflectorNeverReadsIt()
    {
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "text derived from server chatter", channel: "discord-dm", origin: "discord-guild");
        await this.QueueAsync("k2", "queued outside any run", inRun: false);
        this.At(NotifyTestKit.Winter(8, 1, day: 30));

        await this.releaser.ReleaseAsync(force: false, CancellationToken.None);

        var envelope = Assert.Single(this.h.Transport.Sent);
        var input = await this.ReflectorInputAsync();
        Assert.DoesNotContain(input.Messages, m => m.Content == envelope.Text);
    }

    [Fact]
    public async Task Release_TwoTicks_OneDigest()
    {
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain");
        this.At(NotifyTestKit.Winter(8, 1, day: 30));

        await this.releaser.ReleaseAsync(force: false, CancellationToken.None);
        var second = await this.releaser.ReleaseAsync(force: false, CancellationToken.None);

        Assert.Equal(0, second.Digested);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task Release_NotDue_SendsNothing()
    {
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain");
        this.At(NotifyTestKit.Winter(7, 59, day: 30));

        var result = await this.releaser.ReleaseAsync(force: false, CancellationToken.None);

        Assert.Equal(0, result.Digested);
        Assert.Empty(this.h.Transport.Sent);
    }

    [Fact]
    public async Task Release_Forced_SendsBeforeTheReleaseTime()
    {
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain");

        var result = await this.releaser.ReleaseAsync(force: true, CancellationToken.None);

        Assert.Equal(1, result.Digested);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task Release_GovernanceDisabled_ReleasesEverythingNow()
    {
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain");
        this.settings = NotifySettings.Default with { Enabled = false };

        Assert.Equal(1, (await this.releaser.ReleaseAsync(force: false, CancellationToken.None)).Digested);
    }

    [Fact]
    public async Task Release_ItemMutedAfterQueueing_SuppressedNotDigested()
    {
        this.At(NotifyTestKit.Winter(23));
        var rain = await this.QueueAsync("k1", "Rain from 07:00");
        await this.QueueAsync("k2", "Wind 40 km/h");
        var rule = (await this.h.Store.AddMuteRuleAsync(new MuteRule(EventIds.NewMuteRuleId(), MuteKeyTypes.Topic, "rain") { CreatedAt = NotifyTestKit.Winter(23, 10) }, CancellationToken.None)).Rule;
        this.At(NotifyTestKit.Winter(8, 1, day: 30));

        using var releaseRun = RunScope.Begin(new RunProvenance("run_rel", AuthorKinds.System, null, "discord-dm", "release"));
        var result = await this.releaser.ReleaseAsync(force: false, CancellationToken.None);

        Assert.Equal(1, result.Digested);
        var envelope = Assert.Single(this.h.Transport.Sent);
        Assert.DoesNotContain("Rain", envelope.Text, StringComparison.Ordinal);
        Assert.Contains("Wind 40 km/h", envelope.Text, StringComparison.Ordinal);
        Assert.Equal(NotifyQueueStates.Suppressed, (await this.h.Store.GetNotificationAsync(rain.QueueId!, CancellationToken.None))!.State);
        Assert.Equal(MessageCategory.Undelivered, (await this.h.MessageAsync("discord-dm", rain.MessageRowId!.Value)).Category);
        Assert.Equal(1, (await this.h.Store.GetMuteRuleAsync(rule.Id, CancellationToken.None))!.HitCount);
        var suppressed = Assert.Single(await this.h.Store.ListRunAsync("run_rel", CancellationToken.None), e => e.Type == EventTypes.NotifySuppressed);
        Assert.Equal(NotifyReasons.Muted, (string?)suppressed.Payload["reason"]);
        Assert.Equal(rule.Id, (string?)suppressed.Payload["ruleId"]);
        Assert.Equal(rain.QueueId, (string?)suppressed.Payload["queueId"]);
    }

    [Fact]
    public async Task Release_ExpiredItem_DroppedNotDigested()
    {
        this.At(NotifyTestKit.Winter(23));
        var rain = await this.QueueAsync("k1", "Rain");
        this.At(NotifyTestKit.Winter(3, 0).AddDays(2));

        var result = await this.releaser.ReleaseAsync(force: false, CancellationToken.None);

        Assert.Equal(1, result.Expired);
        Assert.Equal(0, result.Digested);
        Assert.Empty(this.h.Transport.Sent);
        Assert.Equal(NotifyQueueStates.Expired, (await this.h.Store.GetNotificationAsync(rain.QueueId!, CancellationToken.None))!.State);
        Assert.Equal(MessageCategory.Undelivered, (await this.h.MessageAsync("discord-dm", rain.MessageRowId!.Value)).Category);
    }

    [Fact]
    public async Task Release_DigestRejected_ItemsStayQueued_AndAreRetriedNextTick()
    {
        this.At(NotifyTestKit.Winter(23));
        var rain = await this.QueueAsync("k1", "Rain");
        this.h.Transport.Default = new TransportOutcome(TransportResult.Rejected);

        var failed = await this.releaser.ReleaseAsync(force: true, CancellationToken.None);

        Assert.Equal(0, failed.Digested);
        var queued = await this.h.Store.GetNotificationAsync(rain.QueueId!, CancellationToken.None);
        Assert.Equal(NotifyQueueStates.Queued, queued!.State);
        Assert.Equal(MessageCategory.Deferred, (await this.h.MessageAsync("discord-dm", rain.MessageRowId!.Value)).Category);

        this.h.Transport.Default = new TransportOutcome(TransportResult.Sent);
        var retried = await this.releaser.ReleaseAsync(force: true, CancellationToken.None);

        Assert.Equal(1, retried.Digested);
        Assert.Equal(2, this.h.Transport.Sent.Count);
        Assert.Equal(NotifyQueueStates.Digested, (await this.h.Store.GetNotificationAsync(rain.QueueId!, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task Release_DigestLaterReportedUndelivered_ItemsAreRequeuedAndRedigested()
    {
        this.h.Transport.SupportsDeliveryReports = true;
        this.At(NotifyTestKit.Winter(23));
        var rain = await this.QueueAsync("k1", "Rain");
        var first = await this.releaser.ReleaseAsync(force: true, CancellationToken.None);
        Assert.Equal(1, first.Digested);

        await this.h.Outbox.ApplyReportAsync(first.DigestOutboxId!, ok: false, DeliveryErrorKind.Rejected, CancellationToken.None);

        var requeued = await this.h.Store.GetNotificationAsync(rain.QueueId!, CancellationToken.None);
        Assert.Equal(NotifyQueueStates.Queued, requeued!.State);
        Assert.Null(requeued.DigestOutboxId);
        Assert.Equal(MessageCategory.Deferred, (await this.h.MessageAsync("discord-dm", rain.MessageRowId!.Value)).Category);

        var second = await this.releaser.ReleaseAsync(force: true, CancellationToken.None);

        Assert.Equal(1, second.Digested);
        Assert.NotEqual(first.DigestOutboxId, second.DigestOutboxId);
        Assert.Equal(2, this.h.Transport.Sent.Count);
    }

    [Fact]
    public async Task Release_DigestFailsAfterItemExpiry_ItemsAreDroppedAsExpired()
    {
        this.h.Transport.SupportsDeliveryReports = true;
        this.At(NotifyTestKit.Winter(23));
        var rain = await this.QueueAsync("k1", "Rain");
        var first = await this.releaser.ReleaseAsync(force: true, CancellationToken.None);
        this.At((await this.h.Store.GetNotificationAsync(rain.QueueId!, CancellationToken.None))!.ExpiresAt.AddMinutes(1));

        await this.h.Outbox.ApplyReportAsync(first.DigestOutboxId!, ok: false, DeliveryErrorKind.Rejected, CancellationToken.None);

        Assert.Equal(NotifyQueueStates.Expired, (await this.h.Store.GetNotificationAsync(rain.QueueId!, CancellationToken.None))!.State);
        Assert.Equal(MessageCategory.Undelivered, (await this.h.MessageAsync("discord-dm", rain.MessageRowId!.Value)).Category);
    }

    [Fact]
    public async Task Release_GoesToTheLatestOwnerChannel()
    {
        await this.h.Store.SaveMessageAsync("u", "webchat-default", "user", "hi", NotifyTestKit.Winter(22));
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain");

        await this.releaser.ReleaseAsync(force: true, CancellationToken.None);

        Assert.Equal("webchat-default", Assert.Single(this.h.Transport.Sent).ChannelId);
    }

    [Fact]
    public async Task Release_LatestOwnerChannelIsVoice_UsesTheItemChannel()
    {
        await this.h.Store.SaveMessageAsync("u", "voice-default", "user", "hey", NotifyTestKit.Winter(22));
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain");

        await this.releaser.ReleaseAsync(force: true, CancellationToken.None);

        Assert.Equal("discord-dm", Assert.Single(this.h.Transport.Sent).ChannelId);
    }

    [Fact]
    public async Task Release_DigestRowAndEvent_BelongToASystemRun()
    {
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain");
        await this.QueueAsync("k2", "Wind");

        var result = await this.releaser.ReleaseAsync(force: true, CancellationToken.None);

        var digestRow = await this.h.Store.GetOutboxAsync(result.DigestOutboxId!, CancellationToken.None);
        Assert.Equal(OutboundKind.Digest, digestRow!.Kind);
        var runEvents = await this.h.Store.ListRunAsync(digestRow.RunId!, CancellationToken.None);
        var digested = Assert.Single(runEvents, e => e.Type == EventTypes.NotifyDigested);
        Assert.Equal(2, (int)digested.Payload["items"]!);
        Assert.All(runEvents, e => Assert.Equal(AuthorKinds.System, e.AuthorKind));
    }

    [Fact]
    public async Task Release_LabelledItems_DigestDeliveryCarriesRebasedGrounding()
    {
        await using var g = new OutboxHarness(withGrounding: true);
        using var releaser = new NotifyReleaser(g.Store, g.Store, g.Outbox, () => this.settings, g.Time, NotifyTestKit.Paris, NullLogger<NotifyReleaser>.Instance);
        var governed = new GovernedOutbox(g.Outbox, g.Store, g.Store, () => this.settings, () => true, g.Time, NotifyTestKit.Paris, _ => false, NullLogger<GovernedOutbox>.Instance, grounding: g.Grounding);
        var run = new RunProvenance("run_s", AuthorKinds.ScheduledTask, "t1", "discord-dm", "scheduled task t1 (\"sleep\")");
        g.Time.SetUtcNow(NotifyTestKit.Winter(23));
        g.GroundingCache.AddResult(run, "ev_fit", [new EvidenceValue(GroundingValueKind.Duration, 467)], failed: false);
        using (RunScope.Begin(run))
        {
            await governed.SendAsync(OutboxHarness.Proactive("k1", "You slept 7h47m, score 92%"), CancellationToken.None);
        }

        g.Time.SetUtcNow(NotifyTestKit.Winter(8, 1, day: 30));
        var released = await releaser.ReleaseAsync(force: false, CancellationToken.None);

        var row = await g.Store.GetOutboxAsync(released.DigestOutboxId!, CancellationToken.None);
        var attempted = (await g.Store.ListOperationAsync(row!.OperationId, CancellationToken.None)).First(e => e.Type == EventTypes.DeliveryAttempted);
        var grounding = GroundingSpanCodec.Decode(attempted.Payload["grounding"])!;
        var text = Assert.Single(g.Transport.Sent).Text;
        Assert.Equal(GroundingResult.ShaOf(text), grounding.TextSha);
        Assert.Equal(["7h47m", "92%"], grounding.Spans.Select(s => text.Substring(s.Start, s.Length)));
        Assert.Equal([GroundingStatus.Grounded, GroundingStatus.Ungrounded], grounding.Spans.Select(s => s.Status));
    }
}
