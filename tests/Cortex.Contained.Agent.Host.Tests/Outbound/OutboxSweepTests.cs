using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Tests.Storage;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class OutboxSweepTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly OutboxHarness h = new();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private async Task<OutboxRow> SeedAsync(string key, OutboxState state, string? ackMode = null, DateTimeOffset? createdAt = null)
    {
        var at = createdAt ?? this.h.Time.GetUtcNow();
        var row = MessageStoreOutboxTests.Row(key, OutboundKind.Reply, "webchat-default", state, at) with { AckMode = ackMode, Attempts = state == OutboxState.Pending ? 0 : 1 };
        return (await this.h.Store.InsertOutboxAsync(row, MessageStoreOutboxTests.Payload("text"), CancellationToken.None)).Row;
    }

    [Fact]
    public async Task SweepAsync_TransientThenDelivered_RetriedOnlyAfterBackoff()
    {
        this.h.Transport.Enqueue(new TransportOutcome(TransportResult.Transient), new TransportOutcome(TransportResult.Delivered));
        var first = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k"), CancellationToken.None);

        await this.h.Outbox.SweepAsync(CancellationToken.None);
        Assert.Single(this.h.Transport.Sent);

        this.h.Time.Advance(TimeSpan.FromSeconds(2));
        await this.h.Outbox.SweepAsync(CancellationToken.None);

        Assert.Equal(2, this.h.Transport.Sent.Count);
        var row = await this.h.Store.GetOutboxAsync(first.OutboxId!, CancellationToken.None);
        Assert.Equal(OutboxState.Delivered, row!.State);
        Assert.Equal(2, row.Attempts);
    }

    [Fact]
    public async Task SweepAsync_TransientBeyondMaxAttempts_Fails()
    {
        this.h.Transport.Default = new TransportOutcome(TransportResult.Transient);
        var result = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k"), CancellationToken.None);

        for (var i = 0; i < 3; i++)
        {
            this.h.Time.Advance(TimeSpan.FromSeconds(30));
            await this.h.Outbox.SweepAsync(CancellationToken.None);
        }

        Assert.Equal(3, this.h.Transport.Sent.Count);
        Assert.Equal(OutboxState.Failed, (await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task SweepAsync_NotConnectedThenReconnect_SentAfterReconnect()
    {
        this.h.Transport.IsConnected = false;
        var result = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);
        await this.h.Outbox.SweepAsync(CancellationToken.None);
        Assert.Empty(this.h.Transport.Sent);

        this.h.Transport.IsConnected = true;
        await this.h.Outbox.SweepAsync(CancellationToken.None);

        Assert.Equal("hello", Assert.Single(this.h.Transport.Sent).Text);
        Assert.Equal(OutboxState.Sent, (await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task SweepAsync_ExpiredPending_FailsAsExpired_PayloadUndelivered_SuppressedEvent()
    {
        this.h.Transport.IsConnected = false;
        var result = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        this.h.Time.Advance(TimeSpan.FromSeconds(121));
        await this.h.Outbox.SweepAsync(CancellationToken.None);

        var row = await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None);
        Assert.Equal(OutboxState.Failed, row!.State);
        Assert.Equal(SuppressReasons.Expired, row.LastErrorClass);
        Assert.Equal(MessageCategory.Undelivered, (await this.h.MessageAsync("webchat-default", result.MessageRowId!.Value)).Category);
        var suppressed = (await this.h.Store.ListOperationAsync(row.OperationId, CancellationToken.None)).Single();
        Assert.Equal(EventTypes.DeliverySuppressed, suppressed.Type);
        Assert.Equal(SuppressReasons.Expired, (string?)suppressed.Payload["reason"]);
    }

    [Fact]
    public async Task RecoverAsync_InFlightRows_BecomeAmbiguousWithRestartUnknown_LegacySentUntouched()
    {
        var sending = await this.SeedAsync("a", OutboxState.Sending);
        var awaitingReport = await this.SeedAsync("b", OutboxState.Sent, AckModes.Report);
        var legacy = await this.SeedAsync("c", OutboxState.Sent, AckModes.Legacy);

        await this.h.Outbox.RecoverAsync(CancellationToken.None);

        Assert.Equal(OutboxState.Ambiguous, (await this.h.Store.GetOutboxAsync(sending.Id, CancellationToken.None))!.State);
        Assert.Equal(OutboxState.Ambiguous, (await this.h.Store.GetOutboxAsync(awaitingReport.Id, CancellationToken.None))!.State);
        Assert.Equal(OutboxState.Sent, (await this.h.Store.GetOutboxAsync(legacy.Id, CancellationToken.None))!.State);
        var unknown = (await this.h.Store.ListOperationAsync(sending.OperationId, CancellationToken.None)).Single();
        Assert.Equal(UnknownReasons.Restart, (string?)unknown.Payload["reason"]);
        Assert.Empty(this.h.Transport.Sent);
    }

    [Fact]
    public async Task RecoverAsync_PendingNotExpired_IsRedispatched()
    {
        await this.SeedAsync("p", OutboxState.Pending);

        await this.h.Outbox.RecoverAsync(CancellationToken.None);

        Assert.Equal("text", Assert.Single(this.h.Transport.Sent).Text);
    }

    [Fact]
    public async Task RecoverAsync_RowsOfThisProcess_AreLeftAlone()
    {
        var old = await this.SeedAsync("old", OutboxState.Sending, createdAt: this.h.Time.GetUtcNow().AddMinutes(-5));
        this.h.Time.Advance(TimeSpan.FromSeconds(1));
        var live = await this.SeedAsync("live", OutboxState.Sending);
        var liveAwaiting = await this.SeedAsync("live-report", OutboxState.Sent, AckModes.Report);

        await this.h.Outbox.RecoverAsync(CancellationToken.None);

        Assert.Equal(OutboxState.Ambiguous, (await this.h.Store.GetOutboxAsync(old.Id, CancellationToken.None))!.State);
        Assert.Equal(OutboxState.Sending, (await this.h.Store.GetOutboxAsync(live.Id, CancellationToken.None))!.State);
        Assert.Equal(OutboxState.Sent, (await this.h.Store.GetOutboxAsync(liveAwaiting.Id, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task Dispatch_StaleSnapshot_IsNotSentAgainBeforeItsBackoff()
    {
        this.h.Transport.Default = new TransportOutcome(TransportResult.Transient);
        var result = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k"), CancellationToken.None);
        var stale = (await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!;
        this.h.Time.Advance(TimeSpan.FromSeconds(2));
        await this.h.Outbox.SweepAsync(CancellationToken.None);
        Assert.Equal(2, this.h.Transport.Sent.Count);

        await this.h.Outbox.DispatchAsync(stale, text: null, errorDetail: null);

        Assert.Equal(2, this.h.Transport.Sent.Count);
        var row = (await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!;
        Assert.Equal(OutboxState.Pending, row.State);
        Assert.Equal(2, row.Attempts);
    }
}