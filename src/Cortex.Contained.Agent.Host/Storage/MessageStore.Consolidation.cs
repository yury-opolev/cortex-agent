using System.Text.Json;
using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>Reads used by the nightly consolidation (no writes; text only where a consumer needs it).</summary>
public sealed partial class MessageStore : IEventQuery, IOwnerMessageClock, IReviewSource
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<MessageRecord>> ListConversationMessagesAsync(DateTimeOffset rangeStart, DateTimeOffset rangeEnd, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, UserId, ChannelId, Role, Content, Timestamp, MessageId, Category, ToolCalls
            FROM Messages
            WHERE Timestamp >= @from AND Timestamp < @to AND Role IN ('user', 'assistant') AND Category IN (0, 3, 7)
            ORDER BY ChannelId, Id
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@from", SqliteDateTimeText.Format(rangeStart));
        cmd.Parameters.AddWithValue("@to", SqliteDateTimeText.Format(rangeEnd));
        cmd.Parameters.AddWithValue("@limit", limit);
        var result = new List<MessageRecord>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(ReadRecord(reader));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EventRecord>> ListByTypesAsync(IReadOnlyCollection<string> types, DateTimeOffset rangeStart, DateTimeOffset rangeEnd, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(types);
        var result = new List<EventRecord>();
        if (types.Count == 0 || limit <= 0)
        {
            return result;
        }

        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Seq, Id, Ts, Type, AuthorKind, AuthorId, ChannelId, RunId, CausationId, MessageRowId, OperationId, Payload
            FROM Events
            WHERE Type IN (SELECT value FROM json_each(@types)) AND Ts >= @from AND Ts < @to
            ORDER BY Ts DESC, Seq DESC
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@types", JsonSerializer.Serialize(types));
        cmd.Parameters.AddWithValue("@from", SqliteDateTimeText.Format(rangeStart));
        cmd.Parameters.AddWithValue("@to", SqliteDateTimeText.Format(rangeEnd));
        cmd.Parameters.AddWithValue("@limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(HistorySourceSnapshot.ReadEvent(reader));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EventRecord>> ListUngroundedDeliveriesAsync(DateTimeOffset rangeStart, DateTimeOffset rangeEnd, int limit, CancellationToken cancellationToken)
    {
        var result = new List<EventRecord>();
        if (limit <= 0)
        {
            return result;
        }

        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Seq, Id, Ts, Type, AuthorKind, AuthorId, ChannelId, RunId, CausationId, MessageRowId, OperationId, Payload
            FROM Events
            WHERE Type = 'delivery_attempted' AND Ts >= @from AND Ts < @to
              AND COALESCE(json_extract(Payload, '$.grounding.counts.ungrounded'), 0) > 0
              AND COALESCE(json_extract(Payload, '$.attempt'), 1) = 1
            ORDER BY Ts DESC, Seq DESC
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@from", SqliteDateTimeText.Format(rangeStart));
        cmd.Parameters.AddWithValue("@to", SqliteDateTimeText.Format(rangeEnd));
        cmd.Parameters.AddWithValue("@limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(HistorySourceSnapshot.ReadEvent(reader));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<DateTimeOffset?> GetLastOwnerMessageAtAsync(CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Timestamp FROM Messages WHERE Role = 'user' AND Category = 0 ORDER BY Id DESC LIMIT 1;";
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string text ? SqliteDateTimeText.Parse(text) : null;
    }
}
