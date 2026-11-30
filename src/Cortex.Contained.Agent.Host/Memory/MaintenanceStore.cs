using System.Globalization;
using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Memory;

/// <summary>
/// Persists maintenance task run history in SQLite so that nightly tasks
/// (compaction, etc.) can detect missed runs after a restart
/// and catch up gradually.
/// <para>
/// Schema:
/// <list type="bullet">
/// <item><b>maintenance_runs</b> — append-only log of every run (success or failure).</item>
/// <item><b>maintenance_state</b> — one row per task with the latest completed date
///   (the "day" that was handled, not the wall-clock time of execution).</item>
/// <item><b>maintenance_steps</b> — per-run step status, content-free cursor, LLM calls and counts (nightly consolidation, v2).</item>
/// </list>
/// </para>
/// </summary>
public sealed class MaintenanceStore : SqliteStoreBase
{
    private readonly Lock syncLock = new();

    private const int CurrentSchemaVersion = 2;

    /// <summary>
    /// Initialises the maintenance store, opening the SQLite database at <paramref name="dataPath"/>/maintenance/maintenance.db.
    /// </summary>
    public MaintenanceStore(string dataPath)
        : base(PrepareDatabasePath(dataPath, "maintenance", "maintenance.db"), enableWalMode: false)
    {
        this.EnsureSchema();
    }

    // ── Schema ──────────────────────────────────────────────────────────

    /// <summary>
    /// Creates or upgrades the schema. Upgrades are incremental and keep data: only a database without a version
    /// (v0) is recreated; v2 adds <c>maintenance_steps</c>.
    /// </summary>
    private void EnsureSchema()
    {
        var version = GetSchemaVersion();
        if (version < 1)
        {
            ExecuteNonQuery("DROP TABLE IF EXISTS maintenance_runs");
            ExecuteNonQuery("DROP TABLE IF EXISTS maintenance_state");

            ExecuteNonQuery("""
                CREATE TABLE maintenance_state (
                    task_name           TEXT PRIMARY KEY,
                    last_completed_date TEXT NOT NULL,
                    updated_at_utc      TEXT NOT NULL
                );

                CREATE TABLE maintenance_runs (
                    id              INTEGER PRIMARY KEY AUTOINCREMENT,
                    task_name       TEXT NOT NULL,
                    target_date     TEXT NOT NULL,
                    started_at_utc  TEXT NOT NULL,
                    finished_at_utc TEXT,
                    status          TEXT NOT NULL DEFAULT 'running',
                    error_message   TEXT
                );

                CREATE INDEX idx_runs_task_date
                    ON maintenance_runs (task_name, target_date);
                """);
        }

        if (version < 2)
        {
            ExecuteNonQuery("""
                CREATE TABLE IF NOT EXISTS maintenance_steps (
                    run_id         INTEGER NOT NULL,
                    step           TEXT    NOT NULL,
                    status         TEXT    NOT NULL,
                    cursor         TEXT    NULL,
                    llm_calls      INTEGER NOT NULL DEFAULT 0,
                    counts_json    TEXT    NULL,
                    updated_at_utc TEXT    NOT NULL,
                    PRIMARY KEY (run_id, step)
                );

                CREATE INDEX IF NOT EXISTS idx_steps_step_run
                    ON maintenance_steps (step, run_id);
                """);
        }

        if (version < CurrentSchemaVersion)
        {
            this.SetSchemaVersion(CurrentSchemaVersion);
        }
    }

    // ── State (latest completed date per task) ──────────────────────────

    /// <summary>
    /// Gets the last completed date for a task, or <c>null</c> if the task has never run.
    /// The date represents the "day that was handled" (e.g. the day whose conversations
    /// were reflected on), not the wall-clock time of execution.
    /// </summary>
    public DateOnly? GetLastCompletedDate(string taskName)
    {
        lock (this.syncLock)
        {
            using var cmd = this.Connection.CreateCommand();
            cmd.CommandText = "SELECT last_completed_date FROM maintenance_state WHERE task_name = $name";
            cmd.Parameters.AddWithValue("$name", taskName);

            var result = cmd.ExecuteScalar();
            if (result is null or DBNull)
            {
                return null;
            }

            return DateOnly.Parse((string)result, CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Updates the last completed date for a task.
    /// </summary>
    public void SetLastCompletedDate(string taskName, DateOnly date)
    {
        lock (this.syncLock)
        {
            using var cmd = this.Connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO maintenance_state (task_name, last_completed_date, updated_at_utc)
                VALUES ($name, $date, $now)
                ON CONFLICT(task_name) DO UPDATE SET
                    last_completed_date = $date,
                    updated_at_utc = $now
                """;
            cmd.Parameters.AddWithValue("$name", taskName);
            cmd.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$now", FormatUtcNow());
            cmd.ExecuteNonQuery();
        }
    }

    // ── Run history ─────────────────────────────────────────────────────

    /// <summary>
    /// Records the start of a maintenance run. Returns the run ID.
    /// </summary>
    public long RecordRunStart(string taskName, DateOnly targetDate)
    {
        lock (this.syncLock)
        {
            using var cmd = this.Connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO maintenance_runs (task_name, target_date, started_at_utc, status)
                VALUES ($name, $date, $now, 'running')
                """;
            cmd.Parameters.AddWithValue("$name", taskName);
            cmd.Parameters.AddWithValue("$date", targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$now", FormatUtcNow());
            cmd.ExecuteNonQuery();

            using var idCmd = this.Connection.CreateCommand();
            idCmd.CommandText = "SELECT last_insert_rowid()";
            return (long)idCmd.ExecuteScalar()!;
        }
    }

    /// <summary>
    /// Marks a maintenance run as completed successfully.
    /// Also updates the task's last-completed-date state.
    /// </summary>
    public void RecordRunSuccess(long runId, string taskName, DateOnly targetDate)
    {
        lock (this.syncLock)
        {
            using var cmd = this.Connection.CreateCommand();
            cmd.CommandText = """
                UPDATE maintenance_runs
                SET status = 'completed', finished_at_utc = $now
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$id", runId);
            cmd.Parameters.AddWithValue("$now", FormatUtcNow());
            cmd.ExecuteNonQuery();
        }

        // Update state outside the lock (SetLastCompletedDate acquires its own lock)
        SetLastCompletedDate(taskName, targetDate);
    }

    /// <summary>
    /// Marks a maintenance run as failed.
    /// </summary>
    public void RecordRunFailure(long runId, string errorMessage)
    {
        lock (this.syncLock)
        {
            using var cmd = this.Connection.CreateCommand();
            cmd.CommandText = """
                UPDATE maintenance_runs
                SET status = 'failed', finished_at_utc = $now, error_message = $error
                WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$id", runId);
            cmd.Parameters.AddWithValue("$now", FormatUtcNow());
            cmd.Parameters.AddWithValue("$error", errorMessage);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Purges run history older than the specified number of days.
    /// Returns the number of rows deleted.
    /// </summary>
    public int PurgeOldRuns(int keepDays = 30)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-keepDays);

        lock (this.syncLock)
        {
            using var cmd = this.Connection.CreateCommand();
            cmd.CommandText = """
                DELETE FROM maintenance_runs
                WHERE finished_at_utc IS NOT NULL AND finished_at_utc <= $cutoff
                """;
            cmd.Parameters.AddWithValue("$cutoff", cutoff.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            var deleted = cmd.ExecuteNonQuery();

            using var orphans = this.Connection.CreateCommand();
            orphans.CommandText = "DELETE FROM maintenance_steps WHERE run_id NOT IN (SELECT id FROM maintenance_runs)";
            orphans.ExecuteNonQuery();
            return deleted;
        }
    }

    // ── Run lookup (nightly consolidation) ──────────────────────────────

    /// <summary>The newest run of <paramref name="taskName"/> for <paramref name="targetDate"/>, or null.</summary>
    public MaintenanceRunRecord? FindRun(string taskName, DateOnly targetDate)
    {
        var runs = this.ReadRuns(
            "WHERE task_name = $name AND target_date = $date ORDER BY id DESC LIMIT 1",
            cmd =>
            {
                cmd.Parameters.AddWithValue("$name", taskName);
                cmd.Parameters.AddWithValue("$date", targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            });
        return runs.Count == 0 ? null : runs[0];
    }

    /// <summary>The newest run of <paramref name="taskName"/>, or null.</summary>
    public MaintenanceRunRecord? GetLatestRun(string taskName)
    {
        var runs = this.ReadRuns("WHERE task_name = $name ORDER BY id DESC LIMIT 1", cmd => cmd.Parameters.AddWithValue("$name", taskName));
        return runs.Count == 0 ? null : runs[0];
    }

    /// <summary>Sets a run's status; <paramref name="finished"/> stamps (or clears) <c>finished_at_utc</c>.</summary>
    public void SetRunStatus(long runId, string status, bool finished)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        lock (this.syncLock)
        {
            using var cmd = this.Connection.CreateCommand();
            cmd.CommandText = "UPDATE maintenance_runs SET status = $status, finished_at_utc = $finished WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", runId);
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$finished", finished ? FormatUtcNow() : DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    // ── Steps (nightly consolidation; content-free cursors) ─────────────

    /// <summary>Inserts or replaces the row of <paramref name="stepName"/> in run <paramref name="runId"/>.</summary>
    public void UpsertStep(long runId, string stepName, string status, string? cursor, int llmCalls, string? countsJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepName);
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        lock (this.syncLock)
        {
            using var cmd = this.Connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO maintenance_steps (run_id, step, status, cursor, llm_calls, counts_json, updated_at_utc)
                VALUES ($run, $step, $status, $cursor, $calls, $counts, $now)
                ON CONFLICT(run_id, step) DO UPDATE SET
                    status = $status, cursor = $cursor, llm_calls = $calls, counts_json = $counts, updated_at_utc = $now
                """;
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$step", stepName);
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$cursor", (object?)cursor ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$calls", llmCalls);
            cmd.Parameters.AddWithValue("$counts", (object?)countsJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", FormatUtcNow());
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Updates only the cursor of an existing step row (a step checkpointing mid-run); no-op when the row is missing.</summary>
    public void SetStepCursor(long runId, string stepName, string? cursor)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stepName);
        lock (this.syncLock)
        {
            using var cmd = this.Connection.CreateCommand();
            cmd.CommandText = "UPDATE maintenance_steps SET cursor = $cursor, updated_at_utc = $now WHERE run_id = $run AND step = $step";
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$step", stepName);
            cmd.Parameters.AddWithValue("$cursor", (object?)cursor ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", FormatUtcNow());
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Every step row of run <paramref name="runId"/>.</summary>
    public IReadOnlyList<MaintenanceStepRecord> ListSteps(long runId) =>
        this.ReadSteps("WHERE run_id = $value ORDER BY step", runId);

    /// <summary>The row of <paramref name="stepName"/> in the newest run that has one, or null.</summary>
    public MaintenanceStepRecord? GetLatestStep(string stepName)
    {
        var steps = this.ReadSteps("WHERE step = $value ORDER BY run_id DESC LIMIT 1", stepName);
        return steps.Count == 0 ? null : steps[0];
    }

    private List<MaintenanceRunRecord> ReadRuns(string whereAndOrder, Action<SqliteCommand> bind)
    {
        lock (this.syncLock)
        {
            using var cmd = this.Connection.CreateCommand();
            cmd.CommandText = $"SELECT id, task_name, target_date, status, started_at_utc, finished_at_utc FROM maintenance_runs {whereAndOrder}";
            bind(cmd);
            using var reader = cmd.ExecuteReader();
            var runs = new List<MaintenanceRunRecord>();
            while (reader.Read())
            {
                runs.Add(new MaintenanceRunRecord(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    DateOnly.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                    reader.GetString(3),
                    SqliteDateTimeText.Parse(reader.GetString(4)),
                    reader.IsDBNull(5) ? null : SqliteDateTimeText.Parse(reader.GetString(5))));
            }

            return runs;
        }
    }

    private List<MaintenanceStepRecord> ReadSteps(string whereAndOrder, object value)
    {
        lock (this.syncLock)
        {
            using var cmd = this.Connection.CreateCommand();
            cmd.CommandText = $"SELECT run_id, step, status, cursor, llm_calls, counts_json, updated_at_utc FROM maintenance_steps {whereAndOrder}";
            cmd.Parameters.AddWithValue("$value", value);
            using var reader = cmd.ExecuteReader();
            var steps = new List<MaintenanceStepRecord>();
            while (reader.Read())
            {
                steps.Add(new MaintenanceStepRecord(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetInt32(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    SqliteDateTimeText.Parse(reader.GetString(6))));
            }

            return steps;
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────
    private static string FormatUtcNow()
        => DateTimeOffset.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
}
