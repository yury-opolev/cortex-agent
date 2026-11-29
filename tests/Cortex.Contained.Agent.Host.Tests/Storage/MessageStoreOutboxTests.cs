using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Storage;

public sealed class MessageStoreOutboxTests : IAsyncDisposable
{
    internal static readonly DateTimeOffset T0 = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);

    private readonly string dir = Path.Combine(Path.GetTempPath(), $"outbox-store-{Guid.NewGuid():N}");
    private readonly MessageStore store;

    public MessageStoreOutboxTests()
    {
        this.store = new MessageStore(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await this.store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.dir, recursive: true); } catch { /* best effort */ }
    }

    internal static OutboxRow Row(
        string key,
        OutboundKind kind = OutboundKind.Reply,
        string channel = "webchat-default",
        OutboxState state = OutboxState.Pending,
        DateTimeOffset? at = null,
        string? runId = null,
        string? hash = null,
        string? scope = null) => new()
        {
            Id = EventIds.NewOutboxId(),
            IdempotencyKey = key,
            Kind = kind,
            ChannelId = channel,
            RunId = runId,
            OperationId = EventIds.NewOperationId(),
            ContentHash = hash,
            DedupScope = scope,
            State = state,
            ExpiresAt = (at ?? T0).AddMinutes(2),
            CreatedAt = at ?? T0,
            UpdatedAt = at ?? T0,
        };

    internal static MessageRecord Payload(string text, string channel = "webchat-default") => new()
    {
        UserId = "assistant",
        ChannelId = channel,
        Role = "assistant",
        Content = text,
        Timestamp = T0,
    };

    [Fact]
    public async Task InsertOutboxAsync_WritesPayloadAndRowTogether()
    {
        var result = await this.store.InsertOutboxAsync(Row("reply:c1"), Payload("hello"), CancellationToken.None);

        Assert.True(result.Created);
        var message = Assert.Single(await this.store.GetMessagesAsync("webchat-default"));
        Assert.Equal(message.Id, result.Row.MessageRowId);
        var stored = await this.store.GetOutboxAsync(result.Row.Id, CancellationToken.None);
        Assert.Equal(OutboxState.Pending, stored!.State);
        Assert.Equal(OutboundKind.Reply, stored.Kind);
        Assert.Equal(message.Id, stored.MessageRowId);
    }

    [Fact]
    public async Task InsertOutboxAsync_SameKey_ReturnsExistingWithoutSecondMessage()
    {
        var first = await this.store.InsertOutboxAsync(Row("reply:c1"), Payload("hello"), CancellationToken.None);
        var second = await this.store.InsertOutboxAsync(Row("reply:c1"), Payload("hello again"), CancellationToken.None);

        Assert.False(second.Created);
        Assert.Equal(first.Row.Id, second.Row.Id);
        Assert.Single(await this.store.GetMessagesAsync("webchat-default"));
        Assert.Equal(first.Row.Id, (await this.store.GetOutboxByKeyAsync("reply:c1", CancellationToken.None))!.Id);
    }

    [Fact]
    public async Task TransitionOutboxAsync_WrongFromState_ReturnsFalse()
    {
        var row = (await this.store.InsertOutboxAsync(Row("k"), null, CancellationToken.None)).Row;

        Assert.False(await this.store.TransitionOutboxAsync(new OutboxTransition(row.Id, OutboxState.Sending, OutboxState.Sent, T0), CancellationToken.None));
        Assert.True(await this.store.TransitionOutboxAsync(new OutboxTransition(row.Id, OutboxState.Pending, OutboxState.Sending, T0) { Attempts = 1 }, CancellationToken.None));
        Assert.Equal(1, (await this.store.GetOutboxAsync(row.Id, CancellationToken.None))!.Attempts);
    }

    [Fact]
    public async Task TransitionOutboxAsync_IllegalTransition_Throws()
    {
        var row = (await this.store.InsertOutboxAsync(Row("k"), null, CancellationToken.None)).Row;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            this.store.TransitionOutboxAsync(new OutboxTransition(row.Id, OutboxState.Pending, OutboxState.Delivered, T0), CancellationToken.None));
    }

    [Fact]
    public async Task TransitionOutboxAsync_MarkUndelivered_FlipsPayloadCategory()
    {
        var row = (await this.store.InsertOutboxAsync(Row("k", OutboundKind.Proactive, "discord-dm"), Payload("ping", "discord-dm") with { Category = MessageCategory.Proactive }, CancellationToken.None)).Row;

        await this.store.TransitionOutboxAsync(new OutboxTransition(row.Id, OutboxState.Pending, OutboxState.Failed, T0) { LastErrorClass = "expired", MarkMessageUndelivered = true }, CancellationToken.None);

        var message = Assert.Single(await this.store.GetMessagesAsync("discord-dm", visibility: MessageVisibility.All));
        Assert.Equal(MessageCategory.Undelivered, message.Category);
        Assert.Equal("expired", (await this.store.GetOutboxAsync(row.Id, CancellationToken.None))!.LastErrorClass);
    }

    [Fact]
    public async Task FindOutboxDuplicateAsync_MatchesChannelHashScopeWindowAndLiveStatesOnly()
    {
        await this.store.InsertOutboxAsync(Row("a", OutboundKind.Proactive, "discord-dm", OutboxState.Delivered, T0, hash: "h", scope: "conversation"), null, CancellationToken.None);
        await this.store.InsertOutboxAsync(Row("b", OutboundKind.Proactive, "discord-dm", OutboxState.Failed, T0, hash: "h2", scope: "conversation"), null, CancellationToken.None);

        Assert.NotNull(await this.store.FindOutboxDuplicateAsync("discord-dm", "h", "conversation", T0.AddMinutes(-10), CancellationToken.None));
        Assert.Null(await this.store.FindOutboxDuplicateAsync("discord-dm", "h", "firing:run_x", T0.AddMinutes(-10), CancellationToken.None));
        Assert.Null(await this.store.FindOutboxDuplicateAsync("discord-dm", "h", "conversation", T0.AddMinutes(1), CancellationToken.None));
        Assert.Null(await this.store.FindOutboxDuplicateAsync("discord-dm", "h2", "conversation", T0.AddMinutes(-10), CancellationToken.None));
    }

    [Fact]
    public async Task CountProactiveOutboxAsync_FiltersByRunAndChannel_ExcludesSuppressedAndReplies()
    {
        await this.store.InsertOutboxAsync(Row("1", OutboundKind.Proactive, "discord-dm", OutboxState.Delivered, T0, runId: "run_a"), null, CancellationToken.None);
        await this.store.InsertOutboxAsync(Row("2", OutboundKind.Greeting, "voice-default", OutboxState.Sent, T0, runId: "run_a"), null, CancellationToken.None);
        await this.store.InsertOutboxAsync(Row("3", OutboundKind.Proactive, "discord-dm", OutboxState.Suppressed, T0, runId: "run_a"), null, CancellationToken.None);
        await this.store.InsertOutboxAsync(Row("4", OutboundKind.Reply, "discord-dm", OutboxState.Sent, T0, runId: "run_a"), null, CancellationToken.None);

        var since = T0.AddHours(-1);
        Assert.Equal(2, await this.store.CountProactiveOutboxAsync(new OutboxCountScope(RunId: "run_a"), since, CancellationToken.None));
        Assert.Equal(1, await this.store.CountProactiveOutboxAsync(new OutboxCountScope(ChannelId: "discord-dm"), since, CancellationToken.None));
        Assert.Equal(2, await this.store.CountProactiveOutboxAsync(new OutboxCountScope(), since, CancellationToken.None));
    }

    [Fact]
    public async Task PurgeAsync_DeletesOutboxRowsOfErasedMessagesAndChannel()
    {
        var withPayload = (await this.store.InsertOutboxAsync(Row("p"), Payload("secret"), CancellationToken.None)).Row;
        var suppressed = (await this.store.InsertOutboxAsync(Row("s", state: OutboxState.Suppressed), null, CancellationToken.None)).Row;

        await this.store.DeleteChannelMessagesAsync("webchat-default");

        Assert.Null(await this.store.GetOutboxAsync(withPayload.Id, CancellationToken.None));
        Assert.Null(await this.store.GetOutboxAsync(suppressed.Id, CancellationToken.None));
    }

    [Fact]
    public async Task ListOutboxAwaitingReportAsync_OnlyReportModeSentRowsUpToCutoff()
    {
        var report = (await this.store.InsertOutboxAsync(Row("r", state: OutboxState.Sent) with { AckMode = AckModes.Report }, null, CancellationToken.None)).Row;
        await this.store.InsertOutboxAsync(Row("l", state: OutboxState.Sent) with { AckMode = AckModes.Legacy }, null, CancellationToken.None);
        await this.store.InsertOutboxAsync(Row("late", state: OutboxState.Sent, at: T0.AddMinutes(5)) with { AckMode = AckModes.Report }, null, CancellationToken.None);

        var due = await this.store.ListOutboxAwaitingReportAsync(T0, 10, CancellationToken.None);

        Assert.Equal(report.Id, Assert.Single(due).Id);
    }

    [Fact]
    public async Task PruneOutboxAsync_RemovesOldSettledRowsOnly()
    {
        var old = (await this.store.InsertOutboxAsync(Row("old", state: OutboxState.Delivered, at: T0.AddDays(-40)), null, CancellationToken.None)).Row;
        var oldPending = (await this.store.InsertOutboxAsync(Row("oldPending", at: T0.AddDays(-40)), null, CancellationToken.None)).Row;
        var fresh = (await this.store.InsertOutboxAsync(Row("fresh", state: OutboxState.Delivered), null, CancellationToken.None)).Row;

        Assert.Equal(1, await this.store.PruneOutboxAsync(T0.AddDays(-30), CancellationToken.None));
        Assert.Null(await this.store.GetOutboxAsync(old.Id, CancellationToken.None));
        Assert.NotNull(await this.store.GetOutboxAsync(oldPending.Id, CancellationToken.None));
        Assert.NotNull(await this.store.GetOutboxAsync(fresh.Id, CancellationToken.None));
    }
}
