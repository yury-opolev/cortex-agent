using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>Resolves memory source references to stored messages (metadata only, never text).</summary>
public sealed partial class MessageStore : IMessageSourceLookup
{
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
        cmd.CommandText = """
            SELECT m.Id, m.Role, m.ChannelId, m.Timestamp, m.Category,
                   (SELECT COUNT(*) FROM Messages n
                    WHERE n.ChannelId = m.ChannelId AND n.Id > m.Id AND n.Category IN (0, 2, 3, 4)) AS NewerVisible
            FROM Messages m
            WHERE m.Id IN (SELECT value FROM json_each(@ids));
            """;
        cmd.Parameters.AddWithValue("@ids", System.Text.Json.JsonSerializer.Serialize(ids.Distinct()));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = reader.GetInt64(0);
            found[id] = new MessageSourceInfo(
                id,
                reader.GetString(1),
                reader.GetString(2),
                SqliteDateTimeText.Parse(reader.GetString(3)),
                reader.GetInt64(5))
            {
                Category = (Contracts.Hub.MessageCategory)reader.GetInt32(4),
            };
        }

        return found;
    }
}
