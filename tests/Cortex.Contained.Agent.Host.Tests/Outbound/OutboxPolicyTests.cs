using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class OutboxPolicyTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly OutboxHarness h = new(new OutboxOptions { Breaker = new OutboxBreakerOptions { FailureThreshold = 2 } }, withPolicy: true);

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    [Fact]
    public async Task SendAsync_Duplicate_SuppressedWithoutSendOrPayload()
    {
        this.h.Transport.Default = new TransportOutcome(TransportResult.Delivered);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k1", "ping"), CancellationToken.None);

        var second = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k2", "ping"), CancellationToken.None);

        Assert.Equal(OutboxState.Suppressed, second.State);
        Assert.StartsWith("Duplicate of a message sent", second.Rejection, StringComparison.Ordinal);
        Assert.Single(this.h.Transport.Sent);
        Assert.Single(await this.h.Store.GetMessagesAsync("discord-dm"));
        var suppressed = Assert.Single(await this.h.Store.ListOperationAsync(second.OperationId!, CancellationToken.None));
        Assert.Equal(EventTypes.DeliverySuppressed, suppressed.Type);
        Assert.Equal(SuppressReasons.Dedup, (string?)suppressed.Payload["reason"]);
    }

    [Fact]
    public async Task SendAsync_SuppressedKeyReplayed_ReturnsSuppressedAgain()
    {
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k1", "ping"), CancellationToken.None);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k2", "ping"), CancellationToken.None);

        var replay = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k2", "ping"), CancellationToken.None);

        Assert.True(replay.Replayed);
        Assert.Equal(OutboxState.Suppressed, replay.State);
        Assert.NotNull(replay.Rejection);
    }

    [Fact]
    public async Task SendAsync_BreakerOpen_ProactiveSuppressed_RepliesStillSentAndFeedIt()
    {
        this.h.Transport.Default = new TransportOutcome(TransportResult.Rejected) { ErrorClass = "rejected" };
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("a", "one"), CancellationToken.None);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("b", "two"), CancellationToken.None);

        var blocked = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("c", "three"), CancellationToken.None);
        Assert.Equal(OutboxState.Suppressed, blocked.State);
        Assert.Contains("unavailable until", blocked.Rejection, StringComparison.Ordinal);

        var reply = await this.h.Outbox.SendAsync(OutboxHarness.Reply(channel: "discord-dm"), CancellationToken.None);
        Assert.Equal(3, this.h.Transport.Sent.Count);
        Assert.Equal(OutboxState.Failed, reply.State);
    }

    [Fact]
    public async Task SendAsync_AfterCooldown_ProbeSucceeds_BreakerCloses()
    {
        this.h.Transport.Default = new TransportOutcome(TransportResult.Rejected);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("a", "one"), CancellationToken.None);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("b", "two"), CancellationToken.None);
        this.h.Time.Advance(TimeSpan.FromSeconds(120));
        this.h.Transport.Default = new TransportOutcome(TransportResult.Delivered);

        Assert.Equal(OutboxState.Delivered, (await this.h.Outbox.SendAsync(OutboxHarness.Proactive("c", "three"), CancellationToken.None)).State);
        Assert.Equal(OutboxState.Delivered, (await this.h.Outbox.SendAsync(OutboxHarness.Proactive("d", "four"), CancellationToken.None)).State);
    }

    [Fact]
    public async Task SendAsync_PerRunCap_FourthSendInRunSuppressed()
    {
        using var scope = RunScope.Begin(new RunProvenance("run_cap", AuthorKinds.Main, null, "webchat-default", null));
        for (var i = 0; i < 3; i++)
        {
            Assert.NotEqual(OutboxState.Suppressed, (await this.h.Outbox.SendAsync(OutboxHarness.Proactive($"k{i}", $"text {i}"), CancellationToken.None)).State);
        }

        var fourth = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k3", "text 3"), CancellationToken.None);

        Assert.Equal(OutboxState.Suppressed, fourth.State);
        Assert.Contains("per run", fourth.Rejection, StringComparison.Ordinal);
    }
}
