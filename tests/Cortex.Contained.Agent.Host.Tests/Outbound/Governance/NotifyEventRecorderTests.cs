using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyEventRecorderTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly OutboxHarness h = new();
    private readonly NotifyEventRecorder recorder;

    public NotifyEventRecorderTests()
    {
        this.recorder = new NotifyEventRecorder(this.h.Store, this.h.Time, NullLogger<NotifyEventRecorder>.Instance);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private static NotifyQueueRow Row(string id) => new()
    {
        Id = id,
        IdempotencyKey = "k-" + id,
        MessageRowId = 7,
        Kind = "proactive",
        ChannelId = "discord-dm",
        ProducerKey = "task:t1",
        ProducerKind = AuthorKinds.ScheduledTask,
        ProducerLabel = "weather secret label",
        Reason = NotifyReasons.QuietHours,
        ReleaseAt = NotifyTestKit.Winter(8, 0, day: 30),
        ExpiresAt = NotifyTestKit.Winter(17, 0, day: 30),
        State = NotifyQueueStates.Queued,
        CreatedAt = NotifyTestKit.Winter(23),
        UpdatedAt = NotifyTestKit.Winter(23),
    };

    private static IDisposable Run(string runId) => RunScope.Begin(new RunProvenance(runId, AuthorKinds.ScheduledTask, "t1", "discord-dm", "scheduled task t1"));

    [Fact]
    public async Task Queued_IsContentFreeAndIdempotent()
    {
        using (Run("run_q"))
        {
            await this.recorder.QueuedAsync(Row("nq_1"), CancellationToken.None);
            await this.recorder.QueuedAsync(Row("nq_1"), CancellationToken.None);
        }

        var queued = Assert.Single(await this.h.Store.ListRunAsync("run_q", CancellationToken.None));
        Assert.Equal(EventTypes.NotifyQueued, queued.Type);
        Assert.Equal("discord-dm", queued.ChannelId);
        Assert.Equal(["kind", "producerKind", "queueId", "reason", "releaseAt"], queued.Payload.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("secret", queued.Payload.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Suppressed_Muted_CarriesTheRule()
    {
        using (Run("run_s"))
        {
            await this.recorder.SuppressedAsync("proactive", "discord-dm", NotifyReasons.Muted, "mr_1", queueId: null, CancellationToken.None);
        }

        var suppressed = Assert.Single(await this.h.Store.ListRunAsync("run_s", CancellationToken.None));
        Assert.Equal(EventTypes.NotifySuppressed, suppressed.Type);
        Assert.Equal("mr_1", (string?)suppressed.Payload["ruleId"]);
        Assert.Equal(NotifyReasons.Muted, (string?)suppressed.Payload["reason"]);
    }

    [Fact]
    public async Task Digested_ListsItemIdsAndRange()
    {
        using (Run("run_d"))
        {
            await this.recorder.DigestedAsync("ob_d", "discord-dm", [Row("nq_1"), Row("nq_2") with { CreatedAt = NotifyTestKit.Winter(23, 30) }], CancellationToken.None);
        }

        var digested = Assert.Single(await this.h.Store.ListRunAsync("run_d", CancellationToken.None));
        Assert.Equal(EventTypes.NotifyDigested, digested.Type);
        Assert.Equal(2, (int)digested.Payload["items"]!);
        Assert.Equal("ob_d", (string?)digested.Payload["digestOutboxId"]);
        Assert.Equal(["nq_1", "nq_2"], digested.Payload["itemIds"]!.AsArray().Select(n => (string)n!));
    }

    [Fact]
    public async Task MuteAdded_HasNoChannelSoItSurvivesChannelErasure()
    {
        using (Run("run_m"))
        {
            await this.recorder.MuteAddedAsync(new MuteRule("mr_1", MuteKeyTypes.Topic, "rain") { Label = "rain label" }, CancellationToken.None);
        }

        var added = Assert.Single(await this.h.Store.ListRunAsync("run_m", CancellationToken.None));
        Assert.Equal(EventTypes.NotifyMuteAdded, added.Type);
        Assert.Null(added.ChannelId);
        Assert.DoesNotContain("rain", added.Payload.ToJsonString(), StringComparison.Ordinal);
    }
}
