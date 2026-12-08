using Cortex.Contained.Agent.Host.Scheduler;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Tests;

public sealed class SqliteTaskStoreBackgroundTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), "cortex-background-migration-" + Guid.NewGuid().ToString("N"));

    private string ConnectionString => $"Data Source={Path.Combine(this.path, "scheduler", "tasks.db")}";

    [Fact]
    public void Version5Upgrade_KeepsTasksWithoutBackground_AndPersistsBackground()
    {
        Directory.CreateDirectory(Path.Combine(this.path, "scheduler"));
        using (var connection = new SqliteConnection(this.ConnectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE tasks (
                    id TEXT PRIMARY KEY, description TEXT NOT NULL, message_text TEXT NOT NULL,
                    scheduled_at_utc TEXT NOT NULL, cron_expression TEXT, max_executions INTEGER,
                    created_at_utc TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'pending',
                    last_executed_at_utc TEXT, next_execution_utc TEXT NOT NULL,
                    execution_count INTEGER NOT NULL DEFAULT 0, channel_id TEXT, origin_channel_id TEXT,
                    urgent INTEGER NOT NULL DEFAULT 0);
                INSERT INTO tasks (id, description, message_text, scheduled_at_utc, created_at_utc, next_execution_utc, urgent)
                VALUES ('existing', 'Weather', 'Check the weather', '2026-11-29T07:00:00.0000000Z',
                    '2026-11-28T07:00:00.0000000Z', '2026-11-29T07:00:00.0000000Z', 1);
                PRAGMA user_version = 5;
                """;
            command.ExecuteNonQuery();
        }

        using (var store = new SqliteTaskStore(this.path))
        {
            var existing = store.GetById("existing")!;
            Assert.Null(existing.Background);
            Assert.True(existing.Urgent);
            store.Upsert(NewTask("book", "Owner wants one audiobook a month"));
        }

        using var reopened = new SqliteTaskStore(this.path);
        Assert.Equal("Owner wants one audiobook a month", reopened.GetById("book")!.Background);
        Assert.Null(reopened.GetById("existing")!.Background);
    }

    [Theory]
    [InlineData(ScheduledTaskStatus.Running)]
    [InlineData(ScheduledTaskStatus.Completed)]
    [InlineData(ScheduledTaskStatus.Cancelled)]
    public void UpdatePending_OnlyChangesPendingTasks(ScheduledTaskStatus status)
    {
        using var store = new SqliteTaskStore(this.path);
        var pending = NewTask("pending", "old");
        var other = NewTask("other", "old");
        other.Status = status;
        store.Upsert(pending);
        store.Upsert(other);
        var next = new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);

        pending.Background = "new";
        pending.CronExpression = "0 9 6 * *";
        pending.NextExecutionUtc = next;
        other.Background = "new";

        Assert.True(store.UpdatePending(pending));
        Assert.False(store.UpdatePending(other));
        var saved = store.GetById("pending")!;
        Assert.Equal(("new", "0 9 6 * *", next), (saved.Background, saved.CronExpression, saved.NextExecutionUtc));
        Assert.Equal("old", store.GetById("other")!.Background);
    }

    private static ScheduledTask NewTask(string id, string? background) => new()
    {
        Id = id,
        Description = "Monthly book",
        MessageText = "Pick a book",
        ScheduledAtUtc = new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero),
        NextExecutionUtc = new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero),
        CronExpression = "0 9 5 * *",
        Background = background,
    };

    public void Dispose()
    {
        using var connection = new SqliteConnection(this.ConnectionString);
        SqliteConnection.ClearPool(connection);
        if (Directory.Exists(this.path))
        {
            Directory.Delete(this.path, recursive: true);
        }
    }
}
