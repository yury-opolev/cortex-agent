using Cortex.Contained.Agent.Host.MemoryIndex;
using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Storage;

public sealed class MessageStoreMemoryIndexTests : IAsyncDisposable, IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 3, 40, 0, TimeSpan.Zero);
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), $"mi-{Guid.NewGuid():N}");
    private readonly MessageStore store;

    public MessageStoreMemoryIndexTests()
    {
        this.store = new MessageStore(Path.Combine(this.tempDir, "messages.db"), NullLogger<MessageStore>.Instance);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        await this.store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.tempDir, recursive: true); } catch { /* best effort */ }
    }

    private static MemoryIndexVersion Version(int version, string content = "- Health: gym programme, sleep tracking") =>
        new(version, content, "fp-" + version, 3, Now, MemoryIndexSources.Nightly);

    private async Task<long> CountAsync(string sql)
    {
        await using var connection = await this.store.OpenReaderAsync(CancellationToken.None);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task TryWrite_ThenGetLatest_RoundTrips()
    {
        Assert.Null(await this.store.GetLatestMemoryIndexAsync(CancellationToken.None));

        Assert.True(await this.store.TryWriteMemoryIndexAsync(Version(1), 0, CancellationToken.None));
        var latest = await this.store.GetLatestMemoryIndexAsync(CancellationToken.None);

        Assert.Equal(Version(1), latest);
    }

    [Fact]
    public async Task TryWrite_VersionConflict_ReturnsFalseAndKeepsTheRow()
    {
        await this.store.TryWriteMemoryIndexAsync(Version(1), 0, CancellationToken.None);

        Assert.False(await this.store.TryWriteMemoryIndexAsync(Version(1, "- Food: coffee"), 0, CancellationToken.None));
        Assert.False(await this.store.TryWriteMemoryIndexAsync(Version(3, "- Food: coffee"), 2, CancellationToken.None));
        Assert.True(await this.store.TryWriteMemoryIndexAsync(Version(2, "- Food: coffee"), 1, CancellationToken.None));
        Assert.Equal("- Food: coffee", (await this.store.GetLatestMemoryIndexAsync(CancellationToken.None))!.Content);
    }

    [Fact]
    public async Task TryWrite_VersionNotNextToExpected_Throws()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => this.store.TryWriteMemoryIndexAsync(Version(3), 1, CancellationToken.None));
    }

    [Fact]
    public async Task TryWrite_KeepsTheLast7Versions()
    {
        for (var v = 1; v <= 10; v++)
        {
            Assert.True(await this.store.TryWriteMemoryIndexAsync(Version(v), v - 1, CancellationToken.None));
        }

        Assert.Equal(7, await this.CountAsync("SELECT COUNT(*) FROM MemoryIndex;"));
        Assert.Equal(4, await this.CountAsync("SELECT MIN(Version) FROM MemoryIndex;"));
    }

    [Fact]
    public async Task TryWrite_AppendsAContentFreeEvent()
    {
        await this.store.TryWriteMemoryIndexAsync(Version(1, "- Zqidx: zqsecretplan, gym"), 0, CancellationToken.None);

        Assert.Equal(1, await this.CountAsync("""
            SELECT COUNT(*) FROM Events WHERE Type = 'memory_index_updated'
              AND json_extract(Payload, '$.version') = 1 AND json_extract(Payload, '$.memoryCount') = 3
              AND json_extract(Payload, '$.words') = 4 AND json_extract(Payload, '$.chars') = 26
              AND length(json_extract(Payload, '$.sha256')) = 64 AND json_extract(Payload, '$.source') = 'nightly';
            """));
        Assert.Equal(0, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Payload LIKE '%zq%';"));
    }

    [Fact]
    public async Task Clear_DeletesEveryVersion_LeavesAnEmptyMarker_AndRecordsTheReason()
    {
        await this.store.TryWriteMemoryIndexAsync(Version(1), 0, CancellationToken.None);
        await this.store.TryWriteMemoryIndexAsync(Version(2), 1, CancellationToken.None);

        var deleted = await this.store.ClearMemoryIndexAsync(MemoryIndexClearReasons.MemoryReset, Now, CancellationToken.None);

        Assert.Equal(2, deleted);
        var marker = await this.store.GetLatestMemoryIndexAsync(CancellationToken.None);
        Assert.Equal(new MemoryIndexVersion(3, string.Empty, null, 0, Now, MemoryIndexSources.Cleared), marker);
        Assert.Equal(1, await this.CountAsync("SELECT COUNT(*) FROM MemoryIndex;"));
        Assert.Equal(1, await this.CountAsync("""
            SELECT COUNT(*) FROM Events WHERE Type = 'memory_index_cleared'
              AND json_extract(Payload, '$.reason') = 'memory_reset'
              AND json_extract(Payload, '$.deletedVersions') = 2 AND json_extract(Payload, '$.markerVersion') = 3;
            """));
    }

    [Fact]
    public async Task Clear_NothingBuilt_WritesAMarkerWithoutAnEvent()
    {
        Assert.Equal(0, await this.store.ClearMemoryIndexAsync(MemoryIndexClearReasons.Import, Now, CancellationToken.None));
        Assert.Equal(0, await this.store.ClearMemoryIndexAsync(MemoryIndexClearReasons.Import, Now, CancellationToken.None));

        var marker = await this.store.GetLatestMemoryIndexAsync(CancellationToken.None);
        Assert.True(marker!.IsMarker);
        Assert.Equal(2, marker.Version);
        Assert.Equal(0, await this.CountAsync("SELECT COUNT(*) FROM Events WHERE Type = 'memory_index_cleared';"));
    }

    [Fact]
    public async Task Clear_BumpsTheVersion_SoAnInFlightBuildConflicts()
    {
        await this.store.TryWriteMemoryIndexAsync(Version(1), 0, CancellationToken.None);

        await this.store.ClearMemoryIndexAsync(MemoryIndexClearReasons.ResetAll, Now, CancellationToken.None);

        Assert.False(await this.store.TryWriteMemoryIndexAsync(Version(2), 1, CancellationToken.None));
        Assert.True(await this.store.TryWriteMemoryIndexAsync(Version(3), 2, CancellationToken.None));
    }
}
