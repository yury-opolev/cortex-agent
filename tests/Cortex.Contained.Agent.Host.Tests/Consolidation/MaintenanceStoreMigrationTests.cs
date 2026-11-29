using Cortex.Contained.Agent.Host.Memory;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

/// <summary>Upgrading <c>maintenance.db</c> from v1 must keep the run history and task state (spec §9).</summary>
[Trait("Category", "Integrity")]
public sealed class MaintenanceStoreMigrationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"maintenance-migration-{Guid.NewGuid():N}");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(this.root))
        {
            Directory.Delete(this.root, recursive: true);
        }
    }

    private void CreateV1Database()
    {
        var dir = Path.Combine(this.root, "maintenance");
        Directory.CreateDirectory(dir);
        using (var connection = new SqliteConnection($"Data Source={Path.Combine(dir, "maintenance.db")}"))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE maintenance_state (task_name TEXT PRIMARY KEY, last_completed_date TEXT NOT NULL, updated_at_utc TEXT NOT NULL);
                CREATE TABLE maintenance_runs (id INTEGER PRIMARY KEY AUTOINCREMENT, task_name TEXT NOT NULL, target_date TEXT NOT NULL,
                    started_at_utc TEXT NOT NULL, finished_at_utc TEXT, status TEXT NOT NULL DEFAULT 'running', error_message TEXT);
                CREATE INDEX idx_runs_task_date ON maintenance_runs (task_name, target_date);
                INSERT INTO maintenance_state VALUES ('memory-compaction', '2026-11-27', '2026-11-28T03:00:00.0000000Z');
                INSERT INTO maintenance_runs (task_name, target_date, started_at_utc, finished_at_utc, status)
                    VALUES ('memory-compaction', '2026-11-27', '2026-11-28T03:00:00.0000000Z', '2026-11-28T03:01:00.0000000Z', 'completed');
                PRAGMA user_version = 1;
                """;
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void OpenV1_UpgradesToV2_KeepingRunsAndState()
    {
        this.CreateV1Database();

        using var store = new MaintenanceStore(this.root);

        Assert.Equal(new DateOnly(2026, 11, 27), store.GetLastCompletedDate("memory-compaction"));
        var run = store.FindRun("memory-compaction", new DateOnly(2026, 11, 27));
        Assert.NotNull(run);
        Assert.Equal(MaintenanceStatuses.Completed, run.Status);
        Assert.NotNull(run.FinishedAtUtc);
        store.UpsertStep(run.Id, "hooks", MaintenanceStatuses.Done, null, 0, null);
        Assert.Single(store.ListSteps(run.Id));
    }

    [Fact]
    public void ReopenV2_KeepsSteps()
    {
        long runId;
        using (var store = new MaintenanceStore(this.root))
        {
            runId = store.RecordRunStart("nightly-consolidation", new DateOnly(2026, 11, 29));
            store.UpsertStep(runId, "memory_hygiene", MaintenanceStatuses.Paused, "recent|1|m1|0", 3, "{\"clusters\":2}");
        }

        SqliteConnection.ClearAllPools();
        using var reopened = new MaintenanceStore(this.root);

        var step = Assert.Single(reopened.ListSteps(runId));
        Assert.Equal("recent|1|m1|0", step.Cursor);
        Assert.Equal(3, step.LlmCalls);
    }
}
