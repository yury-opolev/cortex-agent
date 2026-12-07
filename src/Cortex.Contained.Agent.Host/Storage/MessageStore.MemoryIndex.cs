using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.MemoryIndex;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>
/// Memory-index versions (Phase 3) in <c>messages.db</c>: SQLCipher at rest, the single writer, backups. Writes are
/// optimistic on the newest version; clears leave an empty marker so versions stay monotonic and an in-flight build conflicts.
/// </summary>
public sealed partial class MessageStore : IMemoryIndexStore
{
    /// <summary>Versions kept for comparison; the newest is the live one.</summary>
    internal const int KeptMemoryIndexVersions = 7;

    private const string MemoryIndexColumns = "Version, Content, Fingerprint, MemoryCount, BuiltAt, Source";

    /// <inheritdoc />
    public async Task<MemoryIndexVersion?> GetLatestMemoryIndexAsync(CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {MemoryIndexColumns} FROM MemoryIndex ORDER BY Version DESC LIMIT 1;";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadMemoryIndex(reader) : null;
    }

    /// <inheritdoc />
    public Task<bool> TryWriteMemoryIndexAsync(MemoryIndexVersion version, int expectedVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (version.Version != expectedVersion + 1)
        {
            throw new ArgumentException("A memory-index write must advance the version by exactly one.", nameof(version));
        }

        return this.WriteAsync(
            async transaction =>
            {
                await using (var insert = this.WriterCommand(transaction, $"""
                    INSERT INTO MemoryIndex ({MemoryIndexColumns})
                    SELECT @version, @content, @fingerprint, @memoryCount, @builtAt, @source
                    WHERE (SELECT COALESCE(MAX(Version), 0) FROM MemoryIndex) = @expected;
                    """))
                {
                    BindMemoryIndex(insert, version);
                    insert.Parameters.AddWithValue("@expected", expectedVersion);
                    if (await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                    {
                        return false;
                    }
                }

                await using (var prune = this.WriterCommand(transaction, "DELETE FROM MemoryIndex WHERE Version <= @floor;"))
                {
                    prune.Parameters.AddWithValue("@floor", version.Version - KeptMemoryIndexVersions);
                    await prune.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await this.InsertEventAsync(transaction, MemoryIndexEvents.Updated(version), cancellationToken).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<int> ClearMemoryIndexAsync(string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return this.WriteAsync(
            async transaction =>
            {
                long lastVersion;
                long deleted;
                await using (var stats = this.WriterCommand(transaction, "SELECT COALESCE(MAX(Version), 0), COALESCE(SUM(CASE WHEN Source <> @marker THEN 1 ELSE 0 END), 0) FROM MemoryIndex;"))
                {
                    stats.Parameters.AddWithValue("@marker", MemoryIndexSources.Cleared);
                    await using var reader = await stats.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    lastVersion = reader.GetInt64(0);
                    deleted = reader.GetInt64(1);
                }

                await using (var delete = this.WriterCommand(transaction, "DELETE FROM MemoryIndex;"))
                {
                    await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                var marker = new MemoryIndexVersion((int)lastVersion + 1, string.Empty, null, 0, now, MemoryIndexSources.Cleared);
                await using (var insert = this.WriterCommand(transaction, $"INSERT INTO MemoryIndex ({MemoryIndexColumns}) VALUES (@version, @content, @fingerprint, @memoryCount, @builtAt, @source);"))
                {
                    BindMemoryIndex(insert, marker);
                    await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                if (deleted > 0)
                {
                    await this.InsertEventAsync(transaction, MemoryIndexEvents.Cleared(reason, (int)deleted, marker.Version, now), cancellationToken).ConfigureAwait(false);
                    this.LogMemoryIndexCleared(reason, (int)deleted, marker.Version);
                }

                return (int)deleted;
            },
            cancellationToken);
    }

    private void InitializeMemoryIndexSchema()
    {
        using var cmd = this.writer.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS MemoryIndex (
                Version     INTEGER PRIMARY KEY,
                Content     TEXT    NOT NULL,
                Fingerprint TEXT,
                MemoryCount INTEGER NOT NULL,
                BuiltAt     TEXT    NOT NULL,
                Source      TEXT    NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private static void BindMemoryIndex(SqliteCommand cmd, MemoryIndexVersion version)
    {
        cmd.Parameters.AddWithValue("@version", version.Version);
        cmd.Parameters.AddWithValue("@content", version.Content);
        cmd.Parameters.AddWithValue("@fingerprint", (object?)version.Fingerprint ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@memoryCount", version.MemoryCount);
        cmd.Parameters.AddWithValue("@builtAt", SqliteDateTimeText.Format(version.BuiltAt));
        cmd.Parameters.AddWithValue("@source", version.Source);
    }

    private static MemoryIndexVersion ReadMemoryIndex(SqliteDataReader reader) => new(
        reader.GetInt32(0),
        reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.GetInt32(3),
        SqliteDateTimeText.Parse(reader.GetString(4)),
        reader.GetString(5));

    [LoggerMessage(Level = LogLevel.Information, Message = "[memory-index] cleared ({Reason}): deletedVersions={Deleted} marker={Marker}")]
    private partial void LogMemoryIndexCleared(string reason, int deleted, int marker);
}
