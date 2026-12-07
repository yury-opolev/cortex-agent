using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Events;

public sealed class ReplyOutcomeRecorderTests : IAsyncDisposable, IAsyncLifetime
{
    private static readonly string[] AllowedKeys = ["delivery", "into", "outboxId", "outcome", "rounds"];

    private readonly string dir = Path.Combine(Path.GetTempPath(), $"reply-outcome-{Guid.NewGuid():N}");
    private readonly MessageStore store;
    private readonly ReplyOutcomeRecorder recorder;

    public ReplyOutcomeRecorderTests()
    {
        this.store = new MessageStore(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance);
        this.recorder = new ReplyOutcomeRecorder(this.store, TimeProvider.System, NullLogger<ReplyOutcomeRecorder>.Instance);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        await this.store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.dir, recursive: true); } catch { /* best effort */ }
    }

    private async Task<EventRecord?> OutcomeAsync(string correlationId)
    {
        string? id;
        await using (var connection = await this.store.OpenReaderAsync(CancellationToken.None))
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT Id FROM Events WHERE IdempotencyKey = @key;";
            cmd.Parameters.AddWithValue("@key", "reply_outcome:" + correlationId);
            id = await cmd.ExecuteScalarAsync() as string;
        }

        return id is null ? null : await this.store.GetAsync(id, CancellationToken.None);
    }

    [Fact]
    public async Task RecordAsync_CausedByUserMessage_ContentFree_OncePerCorrelation()
    {
        var userRow = await this.store.SaveMessageAsync("u", "webchat-default", "user", "secret question", DateTimeOffset.UtcNow);
        var userEvent = await this.store.FindMessageEventIdAsync(userRow, CancellationToken.None);

        var outcome = new ReplyOutcomeEvent("corr-1", "webchat-default", ReplyOutcomes.Empty)
        {
            Rounds = 2,
            UserMessageRowId = userRow,
        };
        await this.recorder.RecordAsync(outcome, CancellationToken.None);
        await this.recorder.RecordAsync(outcome with { Outcome = ReplyOutcomes.Replied }, CancellationToken.None);

        var recorded = await this.OutcomeAsync("corr-1");
        Assert.Equal(EventTypes.ReplyOutcome, recorded!.Type);
        Assert.Equal(userEvent, recorded.CausationId);
        Assert.Equal(ReplyOutcomes.Empty, (string?)recorded.Payload["outcome"]);
        Assert.All(recorded.Payload.Select(p => p.Key), key => Assert.Contains(key, AllowedKeys));
        Assert.DoesNotContain("secret", recorded.Payload.ToJsonString(), StringComparison.Ordinal);
    }
}
