using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Tests.Infrastructure;

public sealed class TempDirectoryTests
{
    [Fact]
    public void Dispose_DeletesTheDirectoryWithItsFilesAndSubdirectories()
    {
        var temp = new TempDirectory("temp-directory-tests");
        File.WriteAllText(temp.Combine("a.txt"), "a");
        File.WriteAllText(Path.Combine(temp.NewSubdirectory(), "b.txt"), "b");

        temp.Dispose();

        Assert.False(Directory.Exists(temp.Path));
    }

    [Fact]
    public void Dispose_DatabaseOfADisposedPooledConnection_IsDeletedToo()
    {
        var temp = new TempDirectory("temp-directory-tests");
        var database = temp.Combine("store.db");
        using (var connection = new SqliteConnection($"Data Source={database};Pooling=True"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE t (x INTEGER); INSERT INTO t VALUES (1);";
            command.ExecuteNonQuery();
        }

        temp.Dispose();

        Assert.False(Directory.Exists(temp.Path));
    }
}
