using System.Globalization;
using Cortex.Contained.Agent.Host.Agent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests;

/// <summary>
/// Verifies subagent schema migrations are additive and non-destructive:
/// existing tasks survive, interrupted work is requeued, and historical terminal
/// tasks are marked delivered so they are never re-announced after an upgrade.
/// </summary>
public class SubagentSessionStoreMigrationTests : IDisposable
{
    private readonly string _tempDir;

    public SubagentSessionStoreMigrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "subagent-migration-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* cleanup best-effort */ }
        GC.SuppressFinalize(this);
    }

    // ── Migration from v1 ────────────────────────────────────────────────

    [Fact]
    public void Constructor_V1Database_MigratesWithoutDroppingTasks()
    {
        SeedV1Database(conn =>
        {
            InsertV1Task(conn, "sa-queued", "queued");
            InsertV1Task(conn, "sa-running", "running", messagesJson: """[{"role":"user","content":"hi"}]""");
            InsertV1Task(conn, "sa-revising", "revising", messagesJson: """[{"role":"user","content":"hi"}]""");
            InsertV1Task(conn, "sa-completed", "completed", completedAt: "2026-07-01T11:00:00.0000000Z", result: "ok");
            InsertV1Task(conn, "sa-failed", "failed", completedAt: "2026-07-01T11:00:00.0000000Z");
            InsertV1Task(conn, "sa-cancelled", "cancelled", completedAt: "2026-07-01T11:00:00.0000000Z");
        });

        using var store = CreateStore();

        Assert.NotNull(store.GetById("sa-queued"));
        Assert.NotNull(store.GetById("sa-running"));
        Assert.NotNull(store.GetById("sa-revising"));
        Assert.NotNull(store.GetById("sa-completed"));
        Assert.NotNull(store.GetById("sa-failed"));
        Assert.NotNull(store.GetById("sa-cancelled"));
        Assert.Equal(5, ReadUserVersion());
        Assert.Equal("ok", store.GetById("sa-completed")!.Result);
    }

    [Fact]
    public void Constructor_V1Database_InfersResumeModeFromMessages()
    {
        SeedV1Database(conn =>
        {
            InsertV1Task(conn, "sa-fresh", "queued");
            InsertV1Task(conn, "sa-history", "running", messagesJson: """[{"role":"user","content":"hi"}]""");
        });

        using var store = CreateStore();

        Assert.Equal(SubagentRunMode.New, store.GetById("sa-fresh")!.RunMode);
        Assert.Equal(SubagentRunMode.Resume, store.GetById("sa-history")!.RunMode);
    }

    [Fact]
    public void Constructor_V1Database_RequeuesInterruptedTasks()
    {
        SeedV1Database(conn =>
        {
            InsertV1Task(conn, "sa-running", "running", messagesJson: """[{"role":"user","content":"hi"}]""");
            InsertV1Task(conn, "sa-revising", "revising", messagesJson: """[{"role":"user","content":"hi"}]""");
        });

        using var store = CreateStore();

        var running = store.GetById("sa-running");
        var revising = store.GetById("sa-revising");
        Assert.NotNull(running);
        Assert.NotNull(revising);
        Assert.Equal(SubagentTaskState.Queued, running.State);
        Assert.Equal(SubagentTaskState.Queued, revising.State);
        Assert.Null(running.CompletedAt);
        Assert.Equal(SubagentRunMode.Resume, running.RunMode);
        Assert.Equal(SubagentRunMode.Resume, revising.RunMode);
    }

    [Fact]
    public void Constructor_V1Database_DoesNotReplayHistoricalTerminalTasks()
    {
        SeedV1Database(conn =>
        {
            InsertV1Task(conn, "sa-completed", "completed", completedAt: "2026-07-01T11:00:00.0000000Z", result: "ok");
            InsertV1Task(conn, "sa-failed", "failed", completedAt: "2026-07-01T11:00:00.0000000Z");
            InsertV1Task(conn, "sa-cancelled", "cancelled", completedAt: "2026-07-01T11:00:00.0000000Z");
        });

        using var store = CreateStore();

        // Terminal states are untouched and their (already delivered pre-migration)
        // results are marked delivered so the notification pump never re-announces them.
        Assert.Equal(SubagentTaskState.Completed, store.GetById("sa-completed")!.State);
        Assert.Equal(SubagentTaskState.Failed, store.GetById("sa-failed")!.State);
        Assert.Equal(SubagentTaskState.Cancelled, store.GetById("sa-cancelled")!.State);
        Assert.Equal(SubagentNotificationState.Delivered, store.GetById("sa-completed")!.NotificationState);
        Assert.Equal(SubagentNotificationState.Delivered, store.GetById("sa-failed")!.NotificationState);
        Assert.Equal(SubagentNotificationState.Delivered, store.GetById("sa-cancelled")!.NotificationState);
        Assert.Null(store.TryClaimOldestPendingNotification());
        Assert.Null(store.TryClaimOldestQueued());
    }

    // ── Fresh database ───────────────────────────────────────────────────

    [Fact]
    public void Constructor_InterruptedFreshBootstrap_RecoversWithoutCrashing()
    {
        // Simulate a crash on a FRESH database after the v2 tables were created but
        // before user_version was stamped: the next startup sees version 0 with the
        // tables already present. The v0 bootstrap must be idempotent (no
        // "table already exists" crash-loop) and must stamp the version.
        using (var first = CreateStore())
        {
            first.Create(new SubagentTask
            {
                TaskId = "sa-pre-crash",
                ParentConversation = "conv-1",
                ParentChannel = "webchat-default",
                Description = "Survives interrupted bootstrap",
                Prompt = "do things",
                State = SubagentTaskState.Queued,
            });
        }

        ResetUserVersionToZero();

        using var reopened = CreateStore();

        Assert.NotNull(reopened.GetById("sa-pre-crash"));
        Assert.Equal(5, ReadUserVersion());
    }

    [Fact]
    public void Constructor_NewDatabase_CreatesVersion5Schema()
    {
        using (var store = CreateStore())
        {
            var task = new SubagentTask
            {
                TaskId = "sa-v2",
                ParentConversation = "conv-1",
                ParentChannel = "webchat-default",
                Description = "V2 round trip",
                Prompt = "do things",
                State = SubagentTaskState.Queued,
                RunMode = SubagentRunMode.Resume,
                SkillName = "deep-research",
                NotificationState = SubagentNotificationState.Pending,
                NotificationAttempts = 2,
                NotificationUpdatedAt = DateTimeOffset.UtcNow,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                LastProgressAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                RestartCount = 3,
                Goal = "finish everything",
                GoalMaxDuration = TimeSpan.FromHours(6),
                GoalMaxContinuations = 123,
                GoalConsumedElapsed = TimeSpan.FromMinutes(14),
                GoalConsumedContinuations = 5,
            };
            store.Create(task);

            var reloaded = store.GetById("sa-v2");
            Assert.NotNull(reloaded);
            Assert.Equal(SubagentRunMode.Resume, reloaded.RunMode);
            Assert.Equal("deep-research", reloaded.SkillName);
            Assert.Equal(SubagentNotificationState.Pending, reloaded.NotificationState);
            Assert.Equal(2, reloaded.NotificationAttempts);
            Assert.NotNull(reloaded.NotificationUpdatedAt);
            Assert.NotNull(reloaded.StartedAt);
            Assert.Equal(3, reloaded.RestartCount);
            Assert.Equal("finish everything", reloaded.Goal);
            Assert.Equal(TimeSpan.FromHours(6), reloaded.GoalMaxDuration);
            Assert.Equal(123, reloaded.GoalMaxContinuations);
            Assert.Equal(TimeSpan.FromMinutes(14), reloaded.GoalConsumedElapsed);
            Assert.Equal(5, reloaded.GoalConsumedContinuations);
        }

        Assert.Equal(5, ReadUserVersion());
    }

    // ── Migration from v2 ────────────────────────────────────────────────

    [Fact]
    public void Constructor_V2Database_MigratesToV3WithoutDroppingTasks()
    {
        SeedV2Database(conn =>
        {
            InsertV2Task(conn, "sa-v2-queued", "queued");
            InsertV2Task(conn, "sa-v2-completed", "completed", completedAt: "2026-07-01T11:00:00.0000000Z", result: "ok");
        });

        using var store = CreateStore();

        var queued = store.GetById("sa-v2-queued");
        var completed = store.GetById("sa-v2-completed");
        Assert.NotNull(queued);
        Assert.NotNull(completed);
        Assert.Equal(SubagentTaskState.Queued, queued.State);
        Assert.Equal(SubagentTaskState.Completed, completed.State);
        Assert.Equal("ok", completed.Result);
        Assert.Null(queued.Goal);
        Assert.Null(queued.GoalMaxDuration);
        Assert.Null(queued.GoalMaxContinuations);
        Assert.Equal(TimeSpan.Zero, queued.GoalConsumedElapsed);
        Assert.Equal(0, queued.GoalConsumedContinuations);
        Assert.Equal(5, ReadUserVersion());
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private SubagentSessionStore CreateStore()
        => new(_tempDir, NullLogger<SubagentSessionStore>.Instance);

    private string DatabasePath => Path.Combine(_tempDir, "subagents", "subagents.db");

    /// <summary>Creates a v1-schema database exactly as the pre-migration store would have.</summary>
    private void SeedV1Database(Action<SqliteConnection> seed)
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, "subagents"));
        using var conn = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE subagent_tasks (
                    task_id              TEXT PRIMARY KEY,
                    parent_conversation  TEXT NOT NULL,
                    parent_channel       TEXT NOT NULL,
                    description          TEXT NOT NULL,
                    prompt               TEXT NOT NULL,
                    state                TEXT NOT NULL DEFAULT 'queued',
                    messages_json        TEXT NOT NULL DEFAULT '[]',
                    result               TEXT,
                    eval_response        TEXT,
                    created_at           TEXT NOT NULL,
                    completed_at         TEXT,
                    rounds               INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX idx_subagent_active
                    ON subagent_tasks (state)
                    WHERE state IN ('queued', 'running', 'revising');

                CREATE INDEX idx_subagent_parent
                    ON subagent_tasks (parent_conversation);

                PRAGMA user_version = 1;
                """;
            cmd.ExecuteNonQuery();
        }

        seed(conn);
    }

    private static void InsertV1Task(
        SqliteConnection conn,
        string taskId,
        string state,
        string messagesJson = "[]",
        string? completedAt = null,
        string? result = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO subagent_tasks
                (task_id, parent_conversation, parent_channel, description, prompt,
                 state, messages_json, result, eval_response, created_at, completed_at, rounds)
            VALUES
                ($taskId, 'conv-1', 'webchat-default', 'v1 task', 'do things',
                 $state, $messagesJson, $result, NULL, '2026-07-01T10:00:00.0000000Z', $completedAt, 0)
            """;
        cmd.Parameters.AddWithValue("$taskId", taskId);
        cmd.Parameters.AddWithValue("$state", state);
        cmd.Parameters.AddWithValue("$messagesJson", messagesJson);
        cmd.Parameters.AddWithValue("$result", (object?)result ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$completedAt", (object?)completedAt ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Creates a v2-schema database exactly as the previous store version would have.</summary>
    private void SeedV2Database(Action<SqliteConnection> seed)
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, "subagents"));
        using var conn = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE subagent_tasks (
                    task_id                 TEXT PRIMARY KEY,
                    parent_conversation     TEXT NOT NULL,
                    parent_channel          TEXT NOT NULL,
                    description             TEXT NOT NULL,
                    prompt                  TEXT NOT NULL,
                    state                   TEXT NOT NULL DEFAULT 'queued',
                    messages_json           TEXT NOT NULL DEFAULT '[]',
                    result                  TEXT,
                    eval_response           TEXT,
                    created_at              TEXT NOT NULL,
                    completed_at            TEXT,
                    rounds                  INTEGER NOT NULL DEFAULT 0,
                    run_mode                TEXT NOT NULL DEFAULT 'new',
                    skill_name              TEXT,
                    notification_state      TEXT NOT NULL DEFAULT 'none',
                    notification_attempts   INTEGER NOT NULL DEFAULT 0,
                    notification_updated_at TEXT,
                    started_at              TEXT,
                    last_progress_at        TEXT NOT NULL,
                    restart_count           INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX idx_subagent_active
                    ON subagent_tasks (state)
                    WHERE state IN ('queued', 'running', 'revising');

                CREATE INDEX idx_subagent_parent
                    ON subagent_tasks (parent_conversation);

                CREATE INDEX idx_subagent_queue
                    ON subagent_tasks(state, created_at)
                    WHERE state = 'queued';

                CREATE INDEX idx_subagent_notifications
                    ON subagent_tasks(notification_state, completed_at)
                    WHERE notification_state IN ('pending', 'enqueued');

                PRAGMA user_version = 2;
                """;
            cmd.ExecuteNonQuery();
        }

        seed(conn);
    }

    private static void InsertV2Task(
        SqliteConnection conn,
        string taskId,
        string state,
        string messagesJson = "[]",
        string? completedAt = null,
        string? result = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO subagent_tasks
                (task_id, parent_conversation, parent_channel, description, prompt,
                 state, messages_json, result, eval_response, created_at, completed_at, rounds,
                 run_mode, skill_name, notification_state, notification_attempts,
                 notification_updated_at, started_at, last_progress_at, restart_count)
            VALUES
                ($taskId, 'conv-1', 'webchat-default', 'v2 task', 'do things',
                 $state, $messagesJson, $result, NULL, '2026-07-01T10:00:00.0000000Z', $completedAt, 0,
                 'new', NULL, 'none', 0, NULL, NULL, '2026-07-01T10:00:00.0000000Z', 0)
            """;
        cmd.Parameters.AddWithValue("$taskId", taskId);
        cmd.Parameters.AddWithValue("$state", state);
        cmd.Parameters.AddWithValue("$messagesJson", messagesJson);
        cmd.Parameters.AddWithValue("$result", (object?)result ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$completedAt", (object?)completedAt ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Constructor_V3Database_MigratesToCurrentWithoutDroppingTasks()
    {
        SeedV3Database(conn =>
        {
            InsertV3Task(conn, "sa-v3-queued", "queued");
            InsertV3Task(conn, "sa-v3-completed", "completed", completedAt: "2026-07-01T11:00:00.0000000Z", result: "ok");
        });

        using var store = CreateStore();

        var queued = store.GetById("sa-v3-queued");
        var completed = store.GetById("sa-v3-completed");
        Assert.NotNull(queued);
        Assert.NotNull(completed);
        Assert.Equal("ok", completed.Result);

        // Everything that existed before nesting was, by definition, a top-level task.
        Assert.Equal(0, queued.Depth);
        Assert.Null(queued.ParentTaskId);
        Assert.Equal(5, ReadUserVersion());
    }

    [Fact]
    public void Constructor_V4Database_AddsTheOriginChannelColumn_AndKeepsTasks()
    {
        using (var store = CreateStore())
        {
            store.Create(new SubagentTask
            {
                TaskId = "sa-v4",
                ParentConversation = "discord-guild",
                ParentChannel = "discord-guild",
                Description = "d",
                Prompt = "p",
                State = SubagentTaskState.Queued,
                LastProgressAt = DateTimeOffset.UtcNow,
            });
        }

        // Turn the fresh database back into a v4 one (no origin_channel column).
        using (var conn = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE subagent_tasks DROP COLUMN origin_channel; PRAGMA user_version = 4;";
            cmd.ExecuteNonQuery();
        }

        using var reopened = CreateStore();

        Assert.Equal(5, ReadUserVersion());
        var task = reopened.GetById("sa-v4");
        Assert.NotNull(task);
        Assert.Null(task.OriginChannel);
    }

    /// <summary>Creates a v3-schema database exactly as the previous store version would have.</summary>
    private void SeedV3Database(Action<SqliteConnection> seed)
    {
        Directory.CreateDirectory(Path.Combine(_tempDir, "subagents"));
        using var conn = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        conn.Open();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE subagent_tasks (
                    task_id                 TEXT PRIMARY KEY,
                    parent_conversation     TEXT NOT NULL,
                    parent_channel          TEXT NOT NULL,
                    description             TEXT NOT NULL,
                    prompt                  TEXT NOT NULL,
                    state                   TEXT NOT NULL DEFAULT 'queued',
                    messages_json           TEXT NOT NULL DEFAULT '[]',
                    result                  TEXT,
                    eval_response           TEXT,
                    created_at              TEXT NOT NULL,
                    completed_at            TEXT,
                    rounds                  INTEGER NOT NULL DEFAULT 0,
                    run_mode                TEXT NOT NULL DEFAULT 'new',
                    skill_name              TEXT,
                    goal                    TEXT,
                    goal_max_duration_ticks INTEGER,
                    goal_max_continuations  INTEGER,
                    goal_consumed_elapsed_ticks INTEGER NOT NULL DEFAULT 0,
                    goal_consumed_continuations INTEGER NOT NULL DEFAULT 0,
                    notification_state      TEXT NOT NULL DEFAULT 'none',
                    notification_attempts   INTEGER NOT NULL DEFAULT 0,
                    notification_updated_at TEXT,
                    started_at              TEXT,
                    last_progress_at        TEXT NOT NULL,
                    restart_count           INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX idx_subagent_queue
                    ON subagent_tasks(state, created_at)
                    WHERE state = 'queued';

                PRAGMA user_version = 3;
                """;
            cmd.ExecuteNonQuery();
        }

        seed(conn);
    }

    private static void InsertV3Task(
        SqliteConnection conn,
        string taskId,
        string state,
        string? completedAt = null,
        string? result = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO subagent_tasks
                (task_id, parent_conversation, parent_channel, description, prompt,
                 state, messages_json, result, eval_response, created_at, completed_at, rounds,
                 run_mode, skill_name, notification_state, notification_attempts,
                 notification_updated_at, started_at, last_progress_at, restart_count)
            VALUES
                ($taskId, 'conv-1', 'webchat-default', 'v3 task', 'do things',
                 $state, '[]', $result, NULL, '2026-07-01T10:00:00.0000000Z', $completedAt, 0,
                 'new', NULL, 'none', 0, NULL, NULL, '2026-07-01T10:00:00.0000000Z', 0)
            """;
        cmd.Parameters.AddWithValue("$taskId", taskId);
        cmd.Parameters.AddWithValue("$state", state);
        cmd.Parameters.AddWithValue("$result", (object?)result ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$completedAt", (object?)completedAt ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private int ReadUserVersion()
    {
        using var conn = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Simulates a crash before the v0 bootstrap stamped the schema version.</summary>
    private void ResetUserVersionToZero()
    {
        using var conn = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version = 0";
        cmd.ExecuteNonQuery();
    }
}
