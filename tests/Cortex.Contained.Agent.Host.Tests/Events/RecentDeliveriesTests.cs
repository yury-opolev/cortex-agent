using Cortex.Contained.Agent.Host.Events.Grounding;
using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Events;

public sealed class RecentDeliveriesTests : IAsyncDisposable, IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 6, 0, 0, TimeSpan.Zero);
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), $"deliveries-{Guid.NewGuid():N}");
    private readonly MessageStore store;

    public RecentDeliveriesTests()
    {
        this.store = new MessageStore(Path.Combine(this.tempDir, "messages.db"), NullLogger<MessageStore>.Instance);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        await this.store.DisposeAsync();
        try { Directory.Delete(this.tempDir, recursive: true); } catch { /* best effort */ }
    }

    private async Task AttemptAsync(string op, DateTimeOffset at, string via = "proactive", string authorKind = AuthorKinds.ScheduledTask, string? authorId = "t_1")
    {
        await this.store.AppendAsync(
            new EventDraft(EventTypes.DeliveryAttempted, authorKind)
            {
                AuthorId = authorId,
                ChannelId = "discord-dm",
                OperationId = op,
                IdempotencyKey = op + ":attempted",
                Ts = at,
                Payload = new JsonObject
                {
                    ["channel"] = "discord-dm",
                    ["via"] = via,
                    ["producer"] = "sleep-chart",
                    ["evidence"] = new JsonArray("ev_a", "ev_b"),
                },
            },
            CancellationToken.None);
    }

    private async Task TerminalAsync(string op, string type, JsonObject payload, DateTimeOffset at) =>
        await this.store.AppendAsync(
            new EventDraft(type, AuthorKinds.ScheduledTask) { ChannelId = "discord-dm", OperationId = op, IdempotencyKey = op + ":" + type, Ts = at, Payload = payload },
            CancellationToken.None);

    [Fact]
    public async Task ListRecentDeliveriesAsync_MapsTerminalStates_NewestFirst()
    {
        await this.AttemptAsync("op_ack", T0);
        await this.TerminalAsync("op_ack", EventTypes.DeliveryAcknowledged, new JsonObject { ["delivered"] = true }, T0.AddSeconds(1));
        await this.AttemptAsync("op_rej", T0.AddMinutes(1));
        await this.TerminalAsync("op_rej", EventTypes.DeliveryAcknowledged, new JsonObject { ["delivered"] = false }, T0.AddMinutes(1).AddSeconds(1));
        await this.AttemptAsync("op_unk", T0.AddMinutes(2));
        await this.TerminalAsync("op_unk", EventTypes.DeliveryUnknown, new JsonObject { ["errorClass"] = "timeout" }, T0.AddMinutes(2).AddSeconds(1));
        await this.AttemptAsync("op_open", T0.AddMinutes(3));

        var list = await this.store.ListRecentDeliveriesAsync(T0.AddMinutes(-1), 10, CancellationToken.None);

        Assert.Equal(["op_open", "op_unk", "op_rej", "op_ack"], list.Select(d => d.OperationId));
        Assert.Equal(
            [DeliveryStates.Unknown, DeliveryStates.Unknown, DeliveryStates.Rejected, DeliveryStates.Acknowledged],
            list.Select(d => d.State));
        var ack = list[^1];
        Assert.Equal(T0, ack.AttemptedAt);
        Assert.Equal("discord-dm", ack.ChannelId);
        Assert.Equal("proactive", ack.Via);
        Assert.Equal(AuthorKinds.ScheduledTask, ack.AuthorKind);
        Assert.Equal("t_1", ack.AuthorId);
        Assert.Equal("sleep-chart", ack.Producer);
        Assert.Equal(2, ack.EvidenceCount);
        Assert.True(EventIds.IsEventId(ack.AttemptEventId));
    }

    [Fact]
    public async Task ListRecentDeliveriesAsync_ExcludesOldRowsAndMainReplies()
    {
        await this.AttemptAsync("op_old", T0.AddHours(-13));
        await this.AttemptAsync("op_reply", T0, via: "reply", authorKind: AuthorKinds.Main, authorId: null);
        await this.AttemptAsync("op_task_reply", T0, via: "reply");

        var list = await this.store.ListRecentDeliveriesAsync(T0.AddHours(-12), 10, CancellationToken.None);

        Assert.Equal(["op_task_reply"], list.Select(d => d.OperationId));
    }

    [Fact]
    public async Task ListRecentDeliveriesAsync_RespectsTheLimit()
    {
        await this.AttemptAsync("op_1", T0);
        await this.AttemptAsync("op_2", T0.AddMinutes(1));
        await this.AttemptAsync("op_3", T0.AddMinutes(2));

        var list = await this.store.ListRecentDeliveriesAsync(T0.AddHours(-1), 2, CancellationToken.None);

        Assert.Equal(["op_3", "op_2"], list.Select(d => d.OperationId));
    }

    [Fact]
    public async Task ListRecentDeliveriesAsync_RetriedOperation_ListedOnce()
    {
        await this.AttemptAsync("op_twice", T0);
        await this.store.AppendAsync(
            new EventDraft(EventTypes.DeliveryAttempted, AuthorKinds.ScheduledTask)
            {
                ChannelId = "discord-dm",
                OperationId = "op_twice",
                IdempotencyKey = "op_twice:retry",
                Ts = T0.AddSeconds(10),
                Payload = new JsonObject { ["channel"] = "discord-dm", ["via"] = "proactive", ["evidence"] = new JsonArray() },
            },
            CancellationToken.None);

        var deliveries = await this.store.ListRecentDeliveriesAsync(T0.AddHours(-1), 10, CancellationToken.None);

        Assert.Single(deliveries, d => d.OperationId == "op_twice");
    }

    [Fact]
    public async Task ListRecentDeliveriesAsync_LabelledAttempt_CarriesGroundingCounts()
    {
        await this.store.AppendAsync(
            new EventDraft(EventTypes.DeliveryAttempted, AuthorKinds.ScheduledTask)
            {
                ChannelId = "discord-dm",
                OperationId = "op_g",
                Ts = T0,
                Payload = new JsonObject
                {
                    ["via"] = "proactive",
                    ["grounding"] = new JsonObject
                    {
                        ["v"] = 1,
                        ["partial"] = false,
                        ["counts"] = new JsonObject { ["grounded"] = 3, ["owner"] = 1, ["ungrounded"] = 1 },
                    },
                },
            },
            CancellationToken.None);
        await this.AttemptAsync("op_plain", T0.AddMinutes(1));

        var list = await this.store.ListRecentDeliveriesAsync(T0.AddMinutes(-1), 10, CancellationToken.None);

        Assert.Null(list[0].Grounding);
        Assert.Equal(new DeliveryGroundingCounts(3, 1, 1, Partial: false), list[1].Grounding);
    }

    [Fact]
    public async Task GetLastReplyGroundingAsync_ReturnsTheNewestLabelledReply()
    {
        await this.AttemptAsync("op_plain", T0, via: "reply", authorKind: AuthorKinds.Main, authorId: null);
        await this.AppendReplyAsync("op_old", T0.AddMinutes(1), ungrounded: 2, rowId: 3);
        await this.AppendReplyAsync("op_new", T0.AddMinutes(2), ungrounded: 1, rowId: 4);

        var last = await this.store.GetLastReplyGroundingAsync("discord-dm", T0.AddMinutes(-1), CancellationToken.None);

        Assert.Equal(4, last!.MessageRowId);
        Assert.Equal(1, GroundingSpanCodec.Decode(last.Grounding)!.Ungrounded);
    }

    [Fact]
    public async Task ListUngroundedDeliveriesAsync_OnlyFirstAttemptsWithValuesNotFound()
    {
        await this.AppendReplyAsync("op_bad", T0, ungrounded: 1, rowId: 3);
        await this.AppendReplyAsync("op_good", T0.AddMinutes(1), ungrounded: 0, rowId: 4);
        await this.AttemptAsync("op_plain", T0.AddMinutes(2));

        var list = await this.store.ListUngroundedDeliveriesAsync(T0.AddMinutes(-1), T0.AddHours(1), 10, CancellationToken.None);

        Assert.Equal(["op_bad"], list.Select(e => e.OperationId));
    }

    private Task<string> AppendReplyAsync(string op, DateTimeOffset at, int ungrounded, long rowId) =>
        this.store.AppendAsync(
            new EventDraft(EventTypes.DeliveryAttempted, AuthorKinds.Main)
            {
                ChannelId = "discord-dm",
                OperationId = op,
                Ts = at,
                Payload = new JsonObject
                {
                    ["via"] = "reply",
                    ["messageRowId"] = rowId,
                    ["grounding"] = GroundingSpanCodec.Encode(new GroundingResult { Spans = [], TextSha = "0123456789abcdef", Grounded = 1, Ungrounded = ungrounded }),
                },
            },
            CancellationToken.None);
}