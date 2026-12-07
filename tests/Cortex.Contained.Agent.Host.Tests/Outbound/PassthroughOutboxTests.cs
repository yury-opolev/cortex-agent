using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class PassthroughOutboxTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly OutboxHarness h = new();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private PassthroughOutbox Passthrough() => new(this.h.Transport, this.h.Store, this.h.Time, this.h.Recorder);

    [Fact]
    public async Task SendAsync_Reached_PersistsAfterSendAndAcknowledgesWithRow()
    {
        var result = await this.Passthrough().SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        Assert.Equal(OutboxState.Sent, result.State);
        Assert.Null(result.OutboxId);
        var row = await this.h.MessageAsync("webchat-default", result.MessageRowId!.Value);
        Assert.Equal("hello", row.Content);
        var events = await this.h.Store.ListOperationAsync(result.OperationId!, CancellationToken.None);
        Assert.Equal([EventTypes.DeliveryAttempted, EventTypes.DeliveryAcknowledged], events.Select(e => e.Type));
        Assert.Equal(row.Id, (long?)events[1].Payload["messageRowId"]);
    }

    [Fact]
    public async Task SendAsync_Ambiguous_NothingPersisted_UnknownRecorded_NoThrow()
    {
        this.h.Transport.Enqueue(new TransportOutcome(TransportResult.Ambiguous) { ErrorClass = "IOException" });

        var result = await this.Passthrough().SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        Assert.Equal(OutboxState.Ambiguous, result.State);
        Assert.Null(result.MessageRowId);
        Assert.Empty(await this.h.Store.GetMessagesAsync("webchat-default"));
        Assert.Equal([EventTypes.DeliveryAttempted, EventTypes.DeliveryUnknown], await this.h.EventTypesAsync(result.OperationId!));
    }

    [Fact]
    public async Task SendAsync_TaskRecord_RecordsNoDeliveryEvents()
    {
        var request = OutboxHarness.Reply() with { Kind = OutboundKind.TaskRecord, IdempotencyKey = "task:run_1" };

        var result = await this.Passthrough().SendAsync(request, CancellationToken.None);

        Assert.Equal(OutboxState.Sent, result.State);
        Assert.Null(result.OperationId);
    }
}
