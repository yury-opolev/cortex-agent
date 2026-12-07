using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class OutboxReportTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly OutboxHarness h = new();

    public OutboxReportTests()
    {
        this.h.Transport.SupportsDeliveryReports = true;
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    [Fact]
    public async Task ReportOk_SentReplyBecomesDelivered_WithReportAck()
    {
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        await this.h.Outbox.ApplyReportAsync(sent.OutboxId!, ok: true, errorKind: null, CancellationToken.None);

        Assert.Equal(OutboxState.Delivered, (await this.h.Store.GetOutboxAsync(sent.OutboxId!, CancellationToken.None))!.State);
        var ack = (await this.h.Store.ListOperationAsync(sent.OperationId!, CancellationToken.None))[^1];
        Assert.Equal(EventTypes.DeliveryAcknowledged, ack.Type);
        Assert.Equal(AckModes.Report, (string?)ack.Payload["ackMode"]);
    }

    [Fact]
    public async Task ReportFail_ReplyFailed_PayloadUndelivered_NeverRetried()
    {
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        await this.h.Outbox.ApplyReportAsync(sent.OutboxId!, ok: false, DeliveryErrorKind.Rejected, CancellationToken.None);
        this.h.Time.Advance(TimeSpan.FromMinutes(1));
        await this.h.Outbox.SweepAsync(CancellationToken.None);

        Assert.Equal(OutboxState.Failed, (await this.h.Store.GetOutboxAsync(sent.OutboxId!, CancellationToken.None))!.State);
        Assert.Equal(MessageCategory.Undelivered, (await this.h.MessageAsync("webchat-default", sent.MessageRowId!.Value)).Category);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task NoReportWithinAckTimeout_Ambiguous_NoRetry()
    {
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        this.h.Time.Advance(TimeSpan.FromSeconds(29));
        await this.h.Outbox.SweepAsync(CancellationToken.None);
        Assert.Equal(OutboxState.Sent, (await this.h.Store.GetOutboxAsync(sent.OutboxId!, CancellationToken.None))!.State);

        this.h.Time.Advance(TimeSpan.FromSeconds(2));
        await this.h.Outbox.SweepAsync(CancellationToken.None);

        Assert.Equal(OutboxState.Ambiguous, (await this.h.Store.GetOutboxAsync(sent.OutboxId!, CancellationToken.None))!.State);
        var unknown = (await this.h.Store.ListOperationAsync(sent.OperationId!, CancellationToken.None))[^1];
        Assert.Equal(UnknownReasons.Timeout, (string?)unknown.Payload["reason"]);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task LateReportAfterTimeout_SettlesAmbiguousRow()
    {
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);
        this.h.Time.Advance(TimeSpan.FromSeconds(31));
        await this.h.Outbox.SweepAsync(CancellationToken.None);

        await this.h.Outbox.ApplyReportAsync(sent.OutboxId!, ok: true, errorKind: null, CancellationToken.None);

        Assert.Equal(OutboxState.Delivered, (await this.h.Store.GetOutboxAsync(sent.OutboxId!, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task Report_UnknownOrAlreadySettledRow_Ignored()
    {
        await this.h.Outbox.ApplyReportAsync("ob_missing", ok: true, errorKind: null, CancellationToken.None);
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);
        await this.h.Outbox.ApplyReportAsync(sent.OutboxId!, ok: true, errorKind: null, CancellationToken.None);

        await this.h.Outbox.ApplyReportAsync(sent.OutboxId!, ok: false, DeliveryErrorKind.Rejected, CancellationToken.None);

        Assert.Equal(OutboxState.Delivered, (await this.h.Store.GetOutboxAsync(sent.OutboxId!, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task LateFailureReportOnLegacyAckedRow_IsRecordedNotDeduplicated()
    {
        this.h.Transport.SupportsDeliveryReports = false;
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        await this.h.Outbox.ApplyReportAsync(sent.OutboxId!, ok: false, DeliveryErrorKind.Rejected, CancellationToken.None);

        Assert.Equal(OutboxState.Failed, (await this.h.Store.GetOutboxAsync(sent.OutboxId!, CancellationToken.None))!.State);
        var acks = (await this.h.Store.ListOperationAsync(sent.OperationId!, CancellationToken.None)).Where(e => e.Type == EventTypes.DeliveryAcknowledged).ToList();
        Assert.Equal(2, acks.Count);
        Assert.False((bool)acks[^1].Payload["delivered"]!);
    }
}