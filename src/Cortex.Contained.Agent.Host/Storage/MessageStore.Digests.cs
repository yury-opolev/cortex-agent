using System.Text.Json;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.History;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>
/// Rolling conversation digests (context compiler part B) in <c>messages.db</c>: they inherit SQLCipher
/// encryption at rest, the single writer, key-wait semantics, backups and the purge transaction.
/// Writes are optimistic on <c>Version</c> and append a content-free <c>digest_updated</c> event.
/// </summary>
public sealed partial class MessageStore : IConversationDigestStore
{
    private const string DigestColumns =
        "ConversationId, ChannelId, Version, Content, CoversFromTs, CoversThroughTs, FirstEvidenceId, LastEvidenceId, MessageCount, Gaps, Source, UpdatedAt";

    /// <inheritdoc />
    public async Task<ConversationDigest?> GetDigestAsync(string conversationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {DigestColumns} FROM ConversationDigests WHERE ConversationId = @id;";
        cmd.Parameters.AddWithValue("@id", conversationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadDigest(reader) : null;
    }

    /// <inheritdoc />
    public Task<bool> TryWriteDigestAsync(ConversationDigest digest, int expectedVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(digest);
        if (digest.Version != expectedVersion + 1)
        {
            throw new ArgumentException("A digest write must advance the version by exactly one.", nameof(digest));
        }

        return this.WriteAsync(
            async transaction =>
            {
                var sql = expectedVersion == 0
                    ? $"INSERT INTO ConversationDigests ({DigestColumns}) VALUES (@id, @channelId, @version, @content, @from, @through, @firstEv, @lastEv, @count, @gaps, @source, @updatedAt) ON CONFLICT(ConversationId) DO NOTHING;"
                    : """
                      UPDATE ConversationDigests
                      SET ChannelId = @channelId, Version = @version, Content = @content, CoversFromTs = @from, CoversThroughTs = @through,
                          FirstEvidenceId = @firstEv, LastEvidenceId = @lastEv, MessageCount = @count, Gaps = @gaps, Source = @source, UpdatedAt = @updatedAt
                      WHERE ConversationId = @id AND Version = @expected;
                      """;
                await using var cmd = this.WriterCommand(transaction, sql);
                BindDigest(cmd, digest);
                cmd.Parameters.AddWithValue("@expected", expectedVersion);
                if (await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                {
                    return false;
                }

                await this.InsertEventAsync(transaction, DigestEvents.Updated(digest), cancellationToken).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> DeleteDigestAsync(string conversationId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        return this.WriteAsync(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, "DELETE FROM ConversationDigests WHERE ConversationId = @id;");
                cmd.Parameters.AddWithValue("@id", conversationId);
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<int> DeleteAllDigestsAsync(CancellationToken cancellationToken) =>
        this.WriteAsync(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, "DELETE FROM ConversationDigests;");
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    /// <inheritdoc />
    public async Task<bool> IsMetaFlagSetAsync(string key, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Value FROM Meta WHERE Key = @key;";
        cmd.Parameters.AddWithValue("@key", key);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is "1";
    }

    /// <inheritdoc />
    public Task SetMetaFlagAsync(string key, CancellationToken cancellationToken) =>
        this.WriteAsync(
            async transaction =>
            {
                await this.SetMetaAsync(transaction, key, "1", cancellationToken).ConfigureAwait(false);
                return true;
            },
            cancellationToken);

    /// <summary>
    /// Deletes, inside the purge transaction, every digest of the scope's channel (or all channels) whose
    /// coverage overlaps the purged time range. A digest cannot be partially un-merged, so it is deleted
    /// rather than edited (privacy over continuity; the next compaction rebuilds it from the recent window).
    /// </summary>
    private async Task DeleteOverlappingDigestsAsync(SqliteTransaction transaction, HistoryPurgeScope scope, CancellationToken cancellationToken)
    {
        await using var cmd = this.WriterCommand(transaction, """
            DELETE FROM ConversationDigests
            WHERE (@channelId IS NULL OR ChannelId = @channelId)
              AND (@from IS NULL OR CoversThroughTs >= @from)
              AND (@olderThan IS NULL OR CoversFromTs IS NULL OR CoversFromTs < @olderThan)
            RETURNING ConversationId;
            """);
        cmd.Parameters.AddWithValue("@channelId", (object?)scope.ChannelId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@from", scope.From is { } from ? SqliteDateTimeText.Format(from) : DBNull.Value);
        cmd.Parameters.AddWithValue("@olderThan", scope.OlderThan is { } olderThan ? SqliteDateTimeText.Format(olderThan) : DBNull.Value);

        var deleted = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                deleted.Add(reader.GetString(0));
            }
        }

        foreach (var conversationId in deleted)
        {
            this.LogDigestDeleted(conversationId, "purge");
        }
    }

    private void InitializeDigestSchema()
    {
        using var cmd = this.writer.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS ConversationDigests (
                ConversationId  TEXT    PRIMARY KEY,
                ChannelId       TEXT    NOT NULL,
                Version         INTEGER NOT NULL,
                Content         TEXT    NOT NULL,
                CoversFromTs    TEXT    NULL,
                CoversThroughTs TEXT    NOT NULL,
                FirstEvidenceId TEXT    NULL,
                LastEvidenceId  TEXT    NULL,
                MessageCount    INTEGER NOT NULL,
                Gaps            TEXT    NOT NULL DEFAULT '[]',
                Source          TEXT    NOT NULL,
                UpdatedAt       TEXT    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_digests_channel ON ConversationDigests (ChannelId);
            """;
        cmd.ExecuteNonQuery();
    }

    private static void BindDigest(SqliteCommand cmd, ConversationDigest digest)
    {
        cmd.Parameters.AddWithValue("@id", digest.ConversationId);
        cmd.Parameters.AddWithValue("@channelId", digest.ChannelId);
        cmd.Parameters.AddWithValue("@version", digest.Version);
        cmd.Parameters.AddWithValue("@content", digest.Content);
        cmd.Parameters.AddWithValue("@from", digest.CoversFromTs is { } from ? SqliteDateTimeText.Format(from) : DBNull.Value);
        cmd.Parameters.AddWithValue("@through", SqliteDateTimeText.Format(digest.CoversThroughTs));
        cmd.Parameters.AddWithValue("@firstEv", (object?)digest.FirstEvidenceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@lastEv", (object?)digest.LastEvidenceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@count", digest.MessageCount);
        cmd.Parameters.AddWithValue("@gaps", JsonSerializer.Serialize(digest.Gaps, metaJson));
        cmd.Parameters.AddWithValue("@source", digest.Source);
        cmd.Parameters.AddWithValue("@updatedAt", SqliteDateTimeText.Format(digest.UpdatedAt));
    }

    private static ConversationDigest ReadDigest(SqliteDataReader reader) => new()
    {
        ConversationId = reader.GetString(0),
        ChannelId = reader.GetString(1),
        Version = reader.GetInt32(2),
        Content = reader.GetString(3),
        CoversFromTs = reader.IsDBNull(4) ? null : SqliteDateTimeText.Parse(reader.GetString(4)),
        CoversThroughTs = SqliteDateTimeText.Parse(reader.GetString(5)),
        FirstEvidenceId = reader.IsDBNull(6) ? null : reader.GetString(6),
        LastEvidenceId = reader.IsDBNull(7) ? null : reader.GetString(7),
        MessageCount = reader.GetInt32(8),
        Gaps = JsonSerializer.Deserialize<List<DigestGap>>(reader.GetString(9), metaJson) ?? [],
        Source = reader.GetString(10),
        UpdatedAt = SqliteDateTimeText.Parse(reader.GetString(11)),
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "[digest] {ConversationId} deleted ({Reason})")]
    private partial void LogDigestDeleted(string conversationId, string reason);
}
