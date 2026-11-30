using Cortex.Contained.Agent.Host.Scheduler;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Tests;

public sealed class SqliteTaskStoreRecentTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    private readonly string path = Path.Combine(Path.GetTempPath(), "cortex-recent-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.path, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private static ScheduledTask NewTask(string id, DateTimeOffset? lastExecuted) => new()
    {
        Id = id,
        Description = id,
        MessageText = "m",
        ScheduledAtUtc = T0,
        NextExecutionUtc = T0.AddDays(1),
        LastExecutedAtUtc = lastExecuted,
        ExecutionCount = lastExecuted is null ? 0 : 1,
    };

    [Fact]
    public void GetRecentlyExecuted_ReturnsTasksFiredSince_NewestFirst()
    {
        using var store = new SqliteTaskStore(this.path);
        store.Upsert(NewTask("old", T0.AddHours(-20)));
        store.Upsert(NewTask("never", null));
        store.Upsert(NewTask("a", T0.AddHours(-2)));
        store.Upsert(NewTask("b", T0.AddHours(-1)));

        var recent = store.GetRecentlyExecuted(T0.AddHours(-12));

        Assert.Equal(["b", "a"], recent.Select(t => t.Id));
    }
}
