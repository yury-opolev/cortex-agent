using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyRefResolverTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();
    private readonly NotifyRefResolver resolver;

    public NotifyRefResolverTests()
    {
        this.resolver = new NotifyRefResolver(this.h.Store, this.h.Store, this.h.Store);
    }

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private async Task<OutboxResult> TaskDeliveryAsync()
    {
        using var run = RunScope.Begin(new RunProvenance("run_t1", AuthorKinds.ScheduledTask, "t1", "discord-dm", "scheduled task t1 (\"weather\")"));
        return await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k1", "Rain"), CancellationToken.None);
    }

    [Fact]
    public async Task Resolve_AttemptEventOperationOrOutboxId_OfATaskDelivery_IsTheTask()
    {
        var sent = await this.TaskDeliveryAsync();
        var attempt = (await this.h.Store.ListOperationAsync(sent.OperationId!, CancellationToken.None)).First(e => e.Type == EventTypes.DeliveryAttempted);

        foreach (var reference in new[] { attempt.Id, sent.OperationId!, sent.OutboxId! })
        {
            var producer = await this.resolver.ResolveAsync(reference, CancellationToken.None);
            Assert.Equal("task:t1", producer!.Key);
            Assert.Equal("t1", producer.TaskId);
        }
    }

    [Fact]
    public async Task Resolve_FollowupRow_IsTheSubagent()
    {
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("followup:s9", "Gate changed") with { Kind = OutboundKind.Followup }, CancellationToken.None);

        var producer = await this.resolver.ResolveAsync(sent.OutboxId!, CancellationToken.None);

        Assert.Equal("producer:subagent:s9", producer!.Key);
    }

    [Fact]
    public async Task Resolve_QueuedItem_UsesItsStoredProducer()
    {
        this.h.Time.SetUtcNow(NotifyTestKit.Winter(23));
        var governed = new GovernedOutbox(this.h.Outbox, this.h.Store, this.h.Store, () => NotifySettings.Default, () => true, this.h.Time, NotifyTestKit.Paris, _ => false, NullLogger<GovernedOutbox>.Instance);
        OutboxResult queued;
        using (RunScope.Begin(new RunProvenance("run_t1", AuthorKinds.ScheduledTask, "t1", "discord-dm", "weather")))
        {
            queued = await governed.SendAsync(OutboxHarness.Proactive("k1", "Rain"), CancellationToken.None);
        }

        var producer = await this.resolver.ResolveAsync(queued.QueueId!, CancellationToken.None);

        Assert.Equal("task:t1", producer!.Key);
        Assert.Equal("t1", producer.TaskId);
    }

    [Theory]
    [InlineData("ev_00000000000000000000000000000000")]
    [InlineData("nq_unknown")]
    [InlineData("hello")]
    public async Task Resolve_Unknown_IsNull(string reference)
    {
        Assert.Null(await this.resolver.ResolveAsync(reference, CancellationToken.None));
    }
}
