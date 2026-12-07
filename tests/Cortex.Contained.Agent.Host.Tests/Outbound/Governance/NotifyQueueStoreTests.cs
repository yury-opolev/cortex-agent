using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyQueueStoreTests : IAsyncDisposable, IAsyncLifetime
{
    private readonly OutboxHarness h = new();

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private static NotifyQueueRow Row(string key, DateTimeOffset now, DateTimeOffset releaseAt, string channel = "discord-dm") => new()
    {
        Id = EventIds.NewQueueId(),
        IdempotencyKey = key,
        Kind = "proactive",
        ChannelId = channel,
        ProducerKey = "task:t1",
        ProducerKind = AuthorKinds.ScheduledTask,
        ProducerLabel = "weather",
        Reason = NotifyReasons.QuietHours,
        ReleaseAt = releaseAt,
        ExpiresAt = releaseAt.AddHours(10),
        State = NotifyQueueStates.Queued,
        CreatedAt = now,
        UpdatedAt = now,
    };

    private static MessageRecord Payload(string text, DateTimeOffset now, string channel = "discord-dm") => new()
    {
        UserId = "assistant",
        ChannelId = channel,
        Role = "assistant",
        Content = text,
        Timestamp = now,
        MessageId = Guid.NewGuid().ToString("N"),
        Category = MessageCategory.Deferred,
    };

    private Task<NotifyQueueInsertResult> EnqueueAsync(string key, string text = "Rain", string channel = "discord-dm") =>
        this.h.Store.EnqueueNotificationAsync(Row(key, NotifyTestKit.Winter(23), NotifyTestKit.Winter(8, 0, day: 30), channel), Payload(text, NotifyTestKit.Winter(23), channel), CancellationToken.None);

    [Fact]
    public async Task Enqueue_WritesDeferredMessageAndQueuedRow()
    {
        var result = await this.EnqueueAsync("k1");

        Assert.True(result.Created);
        var message = await this.h.MessageAsync("discord-dm", result.Row.MessageRowId);
        Assert.Equal(MessageCategory.Deferred, message.Category);
        Assert.Equal("Rain", message.Content);
        var stored = await this.h.Store.GetNotificationAsync(result.Row.Id, CancellationToken.None);
        Assert.Equal(NotifyQueueStates.Queued, stored!.State);
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), stored.ReleaseAt);
        Assert.Equal("weather", stored.ProducerLabel);
    }

    [Fact]
    public async Task Enqueue_SameKey_ReturnsExistingWithoutSecondMessage()
    {
        var first = await this.EnqueueAsync("k1");

        var second = await this.EnqueueAsync("k1", "Rain again");

        Assert.False(second.Created);
        Assert.Equal(first.Row.Id, second.Row.Id);
        Assert.Single(await this.h.Store.GetMessagesAsync("discord-dm", visibility: MessageVisibility.All));
        Assert.Equal(first.Row.Id, (await this.h.Store.GetNotificationByKeyAsync("k1", CancellationToken.None))!.Id);
    }

    [Fact]
    public async Task MarkDigested_FlipsMessageToProactiveAndSetsTheDigest()
    {
        var item = await this.EnqueueAsync("k1");

        var changed = await this.h.Store.MarkNotificationsDigestedAsync([item.Row.Id], "ob_x", NotifyTestKit.Winter(8, 1, day: 30), CancellationToken.None);

        Assert.Equal(1, changed);
        var stored = await this.h.Store.GetNotificationAsync(item.Row.Id, CancellationToken.None);
        Assert.Equal(NotifyQueueStates.Digested, stored!.State);
        Assert.Equal("ob_x", stored.DigestOutboxId);
        Assert.Equal(MessageCategory.Proactive, (await this.h.MessageAsync("discord-dm", item.Row.MessageRowId)).Category);
        Assert.Equal(0, await this.h.Store.CountQueuedNotificationsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Expire_FlipsMessageToUndelivered()
    {
        var item = await this.EnqueueAsync("k1");

        Assert.True(await this.h.Store.ExpireNotificationAsync(item.Row.Id, NotifyTestKit.Winter(9, 0, day: 30), CancellationToken.None));
        Assert.False(await this.h.Store.ExpireNotificationAsync(item.Row.Id, NotifyTestKit.Winter(9, 0, day: 30), CancellationToken.None));

        Assert.Equal(NotifyQueueStates.Expired, (await this.h.Store.GetNotificationAsync(item.Row.Id, CancellationToken.None))!.State);
        Assert.Equal(MessageCategory.Undelivered, (await this.h.MessageAsync("discord-dm", item.Row.MessageRowId)).Category);
    }

    [Fact]
    public async Task CountBudget_CountsLiveGovernedAndDigestRowsOnly()
    {
        var now = this.h.Time.GetUtcNow();
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("p1", "one"), CancellationToken.None);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("p2", "two") with { Urgent = true }, CancellationToken.None);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("d1", "digest") with { Kind = OutboundKind.Digest }, CancellationToken.None);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("g1", "hello", kind: OutboundKind.Greeting), CancellationToken.None);
        await this.h.Outbox.SendAsync(OutboxHarness.Reply("c1"), CancellationToken.None);
        this.h.Transport.Default = new TransportOutcome(TransportResult.Rejected) { ErrorClass = "rejected" };
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("p3", "three"), CancellationToken.None);

        var counts = await this.h.Store.CountNotifyBudgetAsync(now.AddHours(-10), now.AddSeconds(-60), CancellationToken.None);
        Assert.Equal(new NotifyBudgetCounts(SentToday: 3, SentLastMinute: 3, UrgentToday: 1), counts);

        this.h.Time.Advance(TimeSpan.FromHours(2));
        var later = this.h.Time.GetUtcNow();
        Assert.Equal(new NotifyBudgetCounts(3, 0, 1), await this.h.Store.CountNotifyBudgetAsync(now.AddHours(-10), later.AddSeconds(-60), CancellationToken.None));
    }

    [Fact]
    public async Task LatestOwnerChannel_IsTheChannelOfTheLastUserMessage()
    {
        await this.h.Store.SaveMessageAsync("u", "webchat-default", "user", "hi", NotifyTestKit.Winter(9));
        await this.h.Store.SaveMessageAsync("u", "discord-dm", "user", "yo", NotifyTestKit.Winter(9, 5));
        await this.h.Store.SaveMessageAsync("assistant", "webchat-default", "assistant", "x", NotifyTestKit.Winter(9, 6));

        Assert.Equal("discord-dm", await this.h.Store.GetLatestOwnerChannelAsync(CancellationToken.None));
    }

    [Fact]
    public async Task NextReleaseAt_IsTheEarliestQueuedRelease()
    {
        Assert.Null(await this.h.Store.GetNextReleaseAtAsync(CancellationToken.None));
        await this.EnqueueAsync("k1");

        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), await this.h.Store.GetNextReleaseAtAsync(CancellationToken.None));
        Assert.Single(await this.h.Store.ListQueuedNotificationsAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task Purge_OfTheChannel_DeletesItsQueueRows()
    {
        var item = await this.EnqueueAsync("k1");

        await this.h.Store.PurgeAsync(new MessagePurgeRequest(new HistoryPurgeScope("discord-dm", null)), CancellationToken.None);

        Assert.Null(await this.h.Store.GetNotificationAsync(item.Row.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Prune_RemovesSettledRowsOnly()
    {
        var digested = await this.EnqueueAsync("k1");
        var queued = await this.EnqueueAsync("k2");
        await this.h.Store.MarkNotificationsDigestedAsync([digested.Row.Id], "ob_x", NotifyTestKit.Winter(8, 1, day: 30), CancellationToken.None);

        var pruned = await this.h.Store.PruneNotificationsAsync(NotifyTestKit.Winter(9, 0, day: 30), CancellationToken.None);

        Assert.Equal(1, pruned);
        Assert.Null(await this.h.Store.GetNotificationAsync(digested.Row.Id, CancellationToken.None));
        Assert.NotNull(await this.h.Store.GetNotificationAsync(queued.Row.Id, CancellationToken.None));
    }

    [Fact]
    public async Task OlderDatabase_GainsTheGroundingColumn()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nq-migrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "messages.db");
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            connection.Open();
            using var create = connection.CreateCommand();
            create.CommandText = "CREATE TABLE NotifyQueue (Id TEXT PRIMARY KEY, IdempotencyKey TEXT NOT NULL UNIQUE, MessageRowId INTEGER NOT NULL, Kind TEXT NOT NULL, ChannelId TEXT NOT NULL, ProducerKey TEXT NOT NULL, ProducerKind TEXT NOT NULL, ProducerLabel TEXT NULL, RunId TEXT NULL, Reason TEXT NOT NULL, ReleaseAt TEXT NOT NULL, ExpiresAt TEXT NOT NULL, State TEXT NOT NULL, AttachmentsJson TEXT NULL, DigestOutboxId TEXT NULL, CreatedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL);";
            create.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        try
        {
            await using var store = new MessageStore(path, NullLogger<MessageStore>.Instance);
            var inserted = await store.EnqueueNotificationAsync(
                Row("k1", NotifyTestKit.Winter(23), NotifyTestKit.Winter(8, 0, day: 30)) with { GroundingJson = "{\"v\":1}" },
                Payload("Rain", NotifyTestKit.Winter(23)),
                CancellationToken.None);

            Assert.Equal("{\"v\":1}", (await store.GetNotificationAsync(inserted.Row.Id, CancellationToken.None))!.GroundingJson);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }
}
