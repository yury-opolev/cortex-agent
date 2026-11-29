using Cortex.Contained.Agent.Host.Memory;
using MemoryMcp.Core.Configuration;
using MemoryMcp.Core.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Memory;

/// <summary>The raw read-only listings run before the store has added the Sources column.</summary>
public sealed class MemoryManagementUnmigratedTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), $"memunmigrated-{Guid.NewGuid():N}");
    private readonly MemoryMcpOptions settings;

    public MemoryManagementUnmigratedTests()
    {
        this.settings = new MemoryMcpOptions { DataDirectory = this.root };
        Directory.CreateDirectory(this.settings.MemoriesDirectory);
        using var connection = new SqliteConnection($"Data Source={this.settings.DatabasePath}");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE chunks (
                MemoryId TEXT NOT NULL, ChunkIndex INTEGER NOT NULL, StartOffset INTEGER NOT NULL, Length INTEGER NOT NULL,
                Title TEXT, Tags TEXT DEFAULT '[]', CreatedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL,
                PRIMARY KEY (MemoryId, ChunkIndex));
            INSERT INTO chunks VALUES ('m1', 0, 0, 5, 't', '[]', '2026-01-02T03:04:05.0000000+00:00', '2026-01-02T03:04:05.0000000+00:00');
            """;
        cmd.ExecuteNonQuery();
        File.WriteAllText(Path.Combine(this.settings.MemoriesDirectory, "m1.memory.data"), "invented");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(this.root, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    [Fact]
    public async Task ListAsync_DatabaseWithoutSourcesColumn_ListsWithUnknownSources()
    {
        using var management = this.Management();

        var list = await management.ListAsync();

        Assert.Empty(Assert.Single(list.Items).Sources);
    }

    [Fact]
    public async Task ListCreationTimesAsync_DatabaseWithoutSourcesColumn_ReturnsNoSources()
    {
        using var management = this.Management();

        var times = await management.ListCreationTimesAsync(CancellationToken.None);

        Assert.Empty(Assert.Single(times).RecordedMessageIds);
    }

    private MemoryManagementService Management() =>
        new(Substitute.For<IMemoryService>(), Options.Create(this.settings), NullLogger<MemoryManagementService>.Instance);
}
