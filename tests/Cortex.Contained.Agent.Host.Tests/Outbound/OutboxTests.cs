using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class OutboxTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    [Fact]
    public async Task SendAsync_ReplyLegacyBridge_SentIsTerminal_PayloadStoredBeforeSend()
    {
        var result = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        Assert.Equal(OutboxState.Sent, result.State);
        var row = await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None);
        Assert.Equal(AckModes.Legacy, row!.AckMode);
        Assert.Equal(1, row.Attempts);
        Assert.Equal(result.MessageRowId, row.MessageRowId);
        Assert.Equal("ob_", result.OutboxId![..3]);
        Assert.Equal("hello", Assert.Single(this.h.Transport.Sent).Text);
        Assert.Equal([EventTypes.DeliveryAttempted, EventTypes.DeliveryAcknowledged], await this.h.EventTypesAsync(result.OperationId!));
    }

    [Fact]
    public async Task SendAsync_ReplyWithReportingBridge_StaysSentAwaitingReport()
    {
        this.h.Transport.SupportsDeliveryReports = true;

        var result = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        Assert.Equal(OutboxState.Sent, result.State);
        Assert.Equal(AckModes.Report, (await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!.AckMode);
        Assert.Equal([EventTypes.DeliveryAttempted], await this.h.EventTypesAsync(result.OperationId!));
    }

    [Fact]
    public async Task SendAsync_SameIdempotencyKeyTwice_OneTransportCall_SameRow()
    {
        var first = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);
        var second = await this.h.Outbox.SendAsync(OutboxHarness.Reply(text: "again"), CancellationToken.None);

        Assert.Single(this.h.Transport.Sent);
        Assert.True(second.Replayed);
        Assert.Equal(first.OutboxId, second.OutboxId);
        Assert.Equal(OutboxState.Sent, second.State);
    }

    [Fact]
    public async Task SendAsync_ProactiveDelivered_ClientResultAck()
    {
        this.h.Transport.Enqueue(new TransportOutcome(TransportResult.Delivered) { ConversationId = "c9" });

        var result = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("proactive:run:0:call_1"), CancellationToken.None);

        Assert.Equal(OutboxState.Delivered, result.State);
        Assert.Equal("c9", result.ConversationId);
        var events = await this.h.Store.ListOperationAsync(result.OperationId!, CancellationToken.None);
        Assert.Equal("client_result", (string?)events[^1].Payload["ackMode"]);
    }

    [Fact]
    public async Task SendAsync_Ambiguous_NoRetry_UnknownRecorded()
    {
        this.h.Transport.Enqueue(new TransportOutcome(TransportResult.Ambiguous) { ErrorClass = nameof(TimeoutException) });

        var result = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k"), CancellationToken.None);

        Assert.Equal(OutboxState.Ambiguous, result.State);
        var events = await this.h.Store.ListOperationAsync(result.OperationId!, CancellationToken.None);
        Assert.Equal(EventTypes.DeliveryUnknown, events[^1].Type);
        Assert.Equal(UnknownReasons.Timeout, (string?)events[^1].Payload["reason"]);
        this.h.Time.Advance(TimeSpan.FromMinutes(1));
        await this.h.Outbox.SweepAsync(CancellationToken.None);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task SendAsync_Transient_BackToPendingWithBackoff()
    {
        this.h.Transport.Enqueue(new TransportOutcome(TransportResult.Transient) { ErrorClass = "transient" });

        var result = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k"), CancellationToken.None);

        Assert.Equal(OutboxState.Pending, result.State);
        var row = await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None);
        Assert.Equal(this.h.Time.GetUtcNow().AddSeconds(2), row!.NextAttemptAt);
        Assert.Equal(1, row.Attempts);
    }

    [Fact]
    public async Task SendAsync_Rejected_FailedAndPayloadUndelivered()
    {
        this.h.Transport.Enqueue(new TransportOutcome(TransportResult.Rejected) { ErrorClass = "rejected", Reason = "no channel" });

        var result = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k"), CancellationToken.None);

        Assert.Equal(OutboxState.Failed, result.State);
        Assert.Equal("no channel", result.Reason);
        Assert.Equal(MessageCategory.Undelivered, (await this.h.MessageAsync("discord-dm", result.MessageRowId!.Value)).Category);
        var events = await this.h.Store.ListOperationAsync(result.OperationId!, CancellationToken.None);
        Assert.False((bool)events[^1].Payload["delivered"]!);
    }

    [Fact]
    public async Task SendAsync_NotConnected_StaysPendingWithoutAttempt()
    {
        this.h.Transport.IsConnected = false;

        var result = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k"), CancellationToken.None);

        Assert.Equal(OutboxState.Pending, result.State);
        Assert.Empty(this.h.Transport.Sent);
        Assert.Equal(0, (await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!.Attempts);
    }

    [Fact]
    public async Task SendAsync_VoiceNotConnected_FailsImmediately()
    {
        this.h.Transport.IsConnected = false;
        var request = OutboxHarness.Reply() with { Hints = new OutboundHints { IsVoice = true } };

        var result = await this.h.Outbox.SendAsync(request, CancellationToken.None);

        Assert.Equal(OutboxState.Failed, result.State);
        Assert.Equal(MessageCategory.Undelivered, (await this.h.MessageAsync("webchat-default", result.MessageRowId!.Value)).Category);
    }

    [Fact]
    public async Task SendAsync_PersistTextDiffers_SendsOriginalTextAndStoresPersistText()
    {
        var request = OutboxHarness.Proactive("k", text: "see chart") with { PersistText = "see chart [image: chart.png]" };

        var result = await this.h.Outbox.SendAsync(request, CancellationToken.None);

        Assert.Equal("see chart", Assert.Single(this.h.Transport.Sent).Text);
        Assert.Equal("see chart [image: chart.png]", (await this.h.MessageAsync("discord-dm", result.MessageRowId!.Value)).Content);
    }

    [Fact]
    public async Task SendAsync_Disabled_PassthroughWritesNoOutboxRow()
    {
        this.h.Options = new OutboxOptions { Enabled = false };

        var result = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        Assert.Null(result.OutboxId);
        Assert.Null(await this.h.Store.GetOutboxByKeyAsync("reply:c1", CancellationToken.None));
    }
}
