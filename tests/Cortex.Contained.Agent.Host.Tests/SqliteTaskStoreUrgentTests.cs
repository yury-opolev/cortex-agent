using Cortex.Contained.Agent.Host.Scheduler;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Tests;

public sealed class SqliteTaskStoreUrgentTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), "cortex-urgent-migration-" + Guid.NewGuid().ToString("N"));

    private string ConnectionString => $"Data Source={Path.Combine(this.path, "scheduler", "tasks.db")}";

    [Fact]
    public void Version4Upgrade_KeepsTasksAsNotUrgent_AndPersistsUrgent()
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
                    execution_count INTEGER NOT NULL DEFAULT 0, channel_id TEXT, origin_channel_id TEXT);
                INSERT INTO tasks (id, description, message_text, scheduled_at_utc, created_at_utc, next_execution_utc)
                VALUES ('existing', 'Weather', 'Check the weather', '2026-11-29T07:00:00.0000000Z',
                    '2026-11-28T07:00:00.0000000Z', '2026-11-29T07:00:00.0000000Z');
                PRAGMA user_version = 4;
                """;
            command.ExecuteNonQuery();
        }

        using (var store = new SqliteTaskStore(this.path))
        {
            Assert.False(store.GetById("existing")!.Urgent);
            store.Upsert(new ScheduledTask
            {
                Id = "pills",
                Description = "Pills",
                MessageText = "Remind me to take the pills",
                ScheduledAtUtc = new DateTimeOffset(2026, 11, 29, 21, 30, 0, TimeSpan.Zero),
                NextExecutionUtc = new DateTimeOffset(2026, 11, 29, 21, 30, 0, TimeSpan.Zero),
                Urgent = true,
            });
        }

        using var reopened = new SqliteTaskStore(this.path);
        Assert.True(reopened.GetById("pills")!.Urgent);
        Assert.False(reopened.GetById("existing")!.Urgent);
    }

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
