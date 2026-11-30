using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>Resolves memory source references to stored messages (metadata only, never text).</summary>
public sealed partial class MessageStore : IMessageSourceLookup
{
    /// <summary>One primary-key lookup per id; no per-row aggregate, so it stays cheap for many references.</summary>
    internal const string SourceInfoSql = """
        SELECT Id, Role, ChannelId, Timestamp, Category
        FROM Messages
        WHERE Id IN (SELECT value FROM json_each(@ids));
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, MessageSourceInfo>> GetSourceInfoAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var found = new Dictionary<long, MessageSourceInfo>();
        if (ids.Count == 0)
        {
            return found;
        }

        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = SourceInfoSql;
        cmd.Parameters.AddWithValue("@ids", System.Text.Json.JsonSerializer.Serialize(ids.Distinct()));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetInt64(0);
            found[id] = new MessageSourceInfo(id, reader.GetString(1), reader.GetString(2), SqliteDateTimeText.Parse(reader.GetString(3)))
            {
                Category = (Contracts.Hub.MessageCategory)reader.GetInt32(4),
            };
        }

        return found;
    }

    /// <summary>
    /// How many History-visible messages follow <paramref name="rowId"/> in <paramref name="channelId"/> (its
    /// position in the newest-first History view), or null when the row is not a visible message of that channel.
    /// One message at a time, on the (ChannelId, Category, Id) index.
    /// </summary>
    public async Task<long?> LocateInHistoryAsync(string channelId, long rowId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT CASE WHEN EXISTS (
                       SELECT 1 FROM Messages WHERE Id = @id AND ChannelId = @channelId AND Category IN (0, 2, 3, 4, 5, 7))
                   THEN (SELECT COUNT(*) FROM Messages
                         WHERE ChannelId = @channelId AND Category IN (0, 2, 3, 4, 5, 7) AND Id > @id)
                   END;
            """;
        cmd.Parameters.AddWithValue("@channelId", channelId);
        cmd.Parameters.AddWithValue("@id", rowId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long newer ? newer : null;
    }
}
