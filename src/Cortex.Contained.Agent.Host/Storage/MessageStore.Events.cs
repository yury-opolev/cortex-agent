using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.History;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>
/// The event log in <c>messages.db</c> (inc 2 spec §4): schema, the in-transaction append used by
/// every <c>Messages</c> mutation, and <see cref="IEventLog"/>.
/// </summary>
public sealed partial class MessageStore : IEventLog, IEventBackfillStore
{
    /// <summary>Largest allowed serialized payload.</summary>
    internal const int MaxEventPayloadBytes = 8192;

    private static readonly JsonSerializerOptions eventJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <inheritdoc />
    public Task<string> AppendAsync(EventDraft draft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(draft);
        return this.WriteAsync(transaction => this.InsertEventAsync(transaction, draft, cancellationToken), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<EventRecord?> GetAsync(string eventId, CancellationToken cancellationToken)
    {
        await using var snapshot = await this.OpenSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return await snapshot.ReadEventAsync(eventId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EventRecord>> ListRunAsync(string runId, CancellationToken cancellationToken)
    {
        await using var snapshot = await this.OpenSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return await snapshot.ReadRunEventsAsync(runId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<EventRecord>> ListOperationAsync(string operationId, CancellationToken cancellationToken)
    {
        await using var snapshot = await this.OpenSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return await snapshot.ReadOperationEventsAsync(operationId, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> FindMessageEventIdAsync(long messageRowId, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Id FROM Events WHERE MessageRowId = @id ORDER BY Seq LIMIT 1;";
        cmd.Parameters.AddWithValue("@id", messageRowId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    /// <summary>Recent sends with their terminal state; see <see cref="IEventLog.ListRecentDeliveriesAsync"/>.</summary>
    internal const string RecentDeliveriesSql = """
        SELECT a.Id, a.Ts, a.ChannelId, a.AuthorKind, a.AuthorId, a.OperationId,
               COALESCE(json_extract(a.Payload, '$.via'), ''),
               json_extract(a.Payload, '$.producer'),
               COALESCE(json_array_length(a.Payload, '$.evidence'), 0),
               (SELECT t.Type FROM Events t
                 WHERE t.OperationId = a.OperationId AND t.Type IN ('delivery_acknowledged', 'delivery_unknown')
                 ORDER BY t.Seq DESC LIMIT 1),
               (SELECT json_extract(t.Payload, '$.delivered') FROM Events t
                 WHERE t.OperationId = a.OperationId AND t.Type = 'delivery_acknowledged'
                 ORDER BY t.Seq DESC LIMIT 1),
               json_extract(a.Payload, '$.grounding.counts.grounded'),
               json_extract(a.Payload, '$.grounding.counts.owner'),
               json_extract(a.Payload, '$.grounding.counts.ungrounded'),
               json_extract(a.Payload, '$.grounding.partial')
        FROM Events a
        WHERE a.Type = 'delivery_attempted' AND a.Ts >= @since
          AND NOT (COALESCE(json_extract(a.Payload, '$.via'), '') = 'reply' AND a.AuthorKind = 'main')
          AND NOT EXISTS (SELECT 1 FROM Events p WHERE p.OperationId = a.OperationId AND p.Type = 'delivery_attempted' AND p.Seq < a.Seq)
        ORDER BY a.Ts DESC, a.Seq DESC
        LIMIT @limit;
        """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<RecentDelivery>> ListRecentDeliveriesAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = RecentDeliveriesSql;
        cmd.Parameters.AddWithValue("@since", SqliteDateTimeText.Format(since));
        cmd.Parameters.AddWithValue("@limit", limit);

        var result = new List<RecentDelivery>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var terminal = reader.IsDBNull(9) ? null : reader.GetString(9);
            var delivered = !reader.IsDBNull(10) && reader.GetInt64(10) != 0;
            var state = terminal == EventTypes.DeliveryAcknowledged
                ? (delivered ? DeliveryStates.Acknowledged : DeliveryStates.Rejected)
                : DeliveryStates.Unknown;
            result.Add(new RecentDelivery(
                OperationId: reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                AttemptedAt: SqliteDateTimeText.Parse(reader.GetString(1)),
                ChannelId: reader.IsDBNull(2) ? null : reader.GetString(2),
                Via: reader.GetString(6),
                AuthorKind: reader.GetString(3),
                AuthorId: reader.IsDBNull(4) ? null : reader.GetString(4),
                Producer: reader.IsDBNull(7) ? null : reader.GetString(7),
                AttemptEventId: reader.GetString(0),
                EvidenceCount: reader.GetInt32(8),
                State: state,
                Grounding: reader.IsDBNull(11)
                    ? null
                    : new DeliveryGroundingCounts(
                        reader.GetInt32(11),
                        reader.IsDBNull(12) ? 0 : reader.GetInt32(12),
                        reader.IsDBNull(13) ? 0 : reader.GetInt32(13),
                        !reader.IsDBNull(14) && reader.GetInt64(14) != 0)));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<LastReplyGrounding?> GetLastReplyGroundingAsync(string channelId, DateTimeOffset since, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT json_extract(Payload, '$.grounding'), json_extract(Payload, '$.messageRowId')
            FROM Events
            WHERE ChannelId = @channel AND Ts >= @since AND Type = 'delivery_attempted'
              AND json_extract(Payload, '$.via') = 'reply' AND json_extract(Payload, '$.grounding') IS NOT NULL
            ORDER BY Seq DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@channel", channelId);
        cmd.Parameters.AddWithValue("@since", SqliteDateTimeText.Format(since));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            || JsonNode.Parse(reader.GetString(0)) is not JsonObject grounding)
        {
            return null;
        }

        return new LastReplyGrounding(grounding, reader.IsDBNull(1) ? null : reader.GetInt64(1));
    }

    /// <inheritdoc />
    public async Task<long> ReadPurgeGenerationAsync(CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Value FROM Meta WHERE Key = 'PurgeGeneration';";
        return long.Parse(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string ?? "0", CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public Task<EventBackfillBatch> BackfillLegacyEventsAsync(long afterId, int batchSize, CancellationToken cancellationToken) =>
        this.WriteAsync(
            async transaction =>
            {
                var rows = new List<MessageRecord>();
                await using (var select = this.WriterCommand(transaction, "SELECT Id, UserId, ChannelId, Role, Content, Timestamp, MessageId, Category, ToolCalls FROM Messages WHERE Id > @after ORDER BY Id LIMIT @batch;"))
                {
                    select.Parameters.AddWithValue("@after", afterId);
                    select.Parameters.AddWithValue("@batch", batchSize);
                    await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        rows.Add(ReadRecord(reader));
                    }
                }

                var inserted = 0;
                foreach (var row in rows)
                {
                    if (await this.FirstMessageEventIdAsync(transaction, row.Id, cancellationToken).ConfigureAwait(false) is not null)
                    {
                        continue;
                    }

                    await this.InsertEventAsync(transaction, MessageEvents.ForImport(row), cancellationToken).ConfigureAwait(false);
                    inserted++;
                }

                return new EventBackfillBatch(rows.Count == 0 ? afterId : rows[^1].Id, rows.Count, inserted);
            },
            cancellationToken);

    private void InitializeEventsSchema()
    {
        using var cmd = this.writer.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Events (
                Seq            INTEGER PRIMARY KEY AUTOINCREMENT,
                Id             TEXT    NOT NULL UNIQUE,
                Ts             TEXT    NOT NULL,
                Type           TEXT    NOT NULL,
                AuthorKind     TEXT    NOT NULL,
                AuthorId       TEXT    NULL,
                ChannelId      TEXT    NULL,
                RunId          TEXT    NULL,
                CausationId    TEXT    NULL,
                MessageRowId   INTEGER NULL,
                OperationId    TEXT    NULL,
                IdempotencyKey TEXT    NULL UNIQUE,
                Payload        TEXT    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_events_channel_ts ON Events (ChannelId, Ts);
            CREATE INDEX IF NOT EXISTS ix_events_run        ON Events (RunId);
            CREATE INDEX IF NOT EXISTS ix_events_message    ON Events (MessageRowId);
            CREATE INDEX IF NOT EXISTS ix_events_operation  ON Events (OperationId);
            CREATE INDEX IF NOT EXISTS ix_events_type_ts    ON Events (Type, Ts);

            INSERT OR IGNORE INTO Meta (Key, Value) VALUES ('PurgeGeneration', '0');
            """;
        cmd.ExecuteNonQuery();

        if (!this.ColumnExists("HistoryJournal", "PurgeGeneration"))
        {
            using var alter = this.writer.CreateCommand();
            alter.CommandText = "ALTER TABLE HistoryJournal ADD COLUMN PurgeGeneration INTEGER NULL;";
            alter.ExecuteNonQuery();
        }
    }

    /// <summary>Increments <c>Meta.PurgeGeneration</c> inside the purge transaction and returns the new value.</summary>
    private async Task<long> BumpPurgeGenerationAsync(SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        var current = long.Parse(await this.GetMetaAsync(transaction, "PurgeGeneration", cancellationToken).ConfigureAwait(false) ?? "0", CultureInfo.InvariantCulture);
        var next = current + 1;
        await this.SetMetaAsync(transaction, "PurgeGeneration", next.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        return next;
    }

    /// <summary>
    /// Deletes the events in <paramref name="scope"/> (tombstones excepted) and every event whose
    /// message row no longer exists. Returns the count and the tool-output spill files the deleted
    /// tool results referenced, so the erasure workflow can delete exactly those files.
    /// </summary>
    private async Task<(int Deleted, IReadOnlyList<string> SpillFiles)> DeleteEventsAsync(
        SqliteTransaction transaction,
        HistoryPurgeScope scope,
        CancellationToken cancellationToken)
    {
        var (where, bind) = PurgeFilter(scope, "Ts");
        var spillFiles = new List<string>();
        await using (var select = this.WriterCommand(transaction, $"SELECT json_extract(Payload, '$.spill') FROM Events WHERE Type = 'tool_result' AND json_extract(Payload, '$.spill') IS NOT NULL AND {where};"))
        {
            bind(select);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                spillFiles.Add(reader.GetString(0));
            }
        }

        int deleted;
        await using (var delete = this.WriterCommand(transaction, $"DELETE FROM Events WHERE Type <> 'history_purged' AND {where};"))
        {
            bind(delete);
            deleted = await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var orphans = this.WriterCommand(transaction, "DELETE FROM Events WHERE MessageRowId IS NOT NULL AND MessageRowId NOT IN (SELECT Id FROM Messages);"))
        {
            deleted += await orphans.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return (deleted, spillFiles);
    }

    /// <summary>Appends one event inside <paramref name="transaction"/>; idempotent on <see cref="EventDraft.IdempotencyKey"/>.</summary>
    private async Task<string> InsertEventAsync(SqliteTransaction transaction, EventDraft draft, CancellationToken cancellationToken)
    {
        var payload = draft.Payload.ToJsonString(eventJson);
        if (Encoding.UTF8.GetByteCount(payload) > MaxEventPayloadBytes)
        {
            throw new InvalidOperationException($"Event payload of type {draft.Type} exceeds {MaxEventPayloadBytes} bytes.");
        }

        if (draft.IdempotencyKey is not null)
        {
            await using var find = this.WriterCommand(transaction, "SELECT Id FROM Events WHERE IdempotencyKey = @key;");
            find.Parameters.AddWithValue("@key", draft.IdempotencyKey);
            if (await find.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string existing)
            {
                return existing;
            }
        }

        var id = EventIds.NewEventId();
        await using var cmd = this.WriterCommand(transaction, """
            INSERT INTO Events (Id, Ts, Type, AuthorKind, AuthorId, ChannelId, RunId, CausationId, MessageRowId, OperationId, IdempotencyKey, Payload)
            VALUES (@id, @ts, @type, @authorKind, @authorId, @channelId, @runId, @causationId, @messageRowId, @operationId, @key, @payload);
            """);
        cmd.Parameters.AddWithValue("@id", id);
        cmd.Parameters.AddWithValue("@ts", SqliteDateTimeText.Format(draft.Ts ?? DateTimeOffset.UtcNow));
        cmd.Parameters.AddWithValue("@type", draft.Type);
        cmd.Parameters.AddWithValue("@authorKind", draft.AuthorKind);
        cmd.Parameters.AddWithValue("@authorId", (object?)draft.AuthorId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@channelId", (object?)draft.ChannelId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@runId", (object?)draft.RunId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@causationId", (object?)draft.CausationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@messageRowId", (object?)draft.MessageRowId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@operationId", (object?)draft.OperationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@key", (object?)draft.IdempotencyKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@payload", payload);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        this.FaultInjector?.Invoke("after-event-write");
        return id;
    }

    /// <summary>The first event that describes row <paramref name="messageRowId"/> (the one a correction supersedes), or null.</summary>
    private async Task<string?> FirstMessageEventIdAsync(SqliteTransaction transaction, long messageRowId, CancellationToken cancellationToken)
    {
        await using var cmd = this.WriterCommand(transaction, "SELECT Id FROM Events WHERE MessageRowId = @id ORDER BY Seq LIMIT 1;");
        cmd.Parameters.AddWithValue("@id", messageRowId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }
}
