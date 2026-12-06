using System.Globalization;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>
/// The proactivity-governance queue (<c>NotifyQueue</c>) in <c>messages.db</c>: encrypted, single writer, purge
/// transaction. A row and its <c>Deferred</c> payload are written in one transaction; settling a row changes the
/// payload's category in the same transaction.
/// </summary>
public sealed partial class MessageStore : INotifyQueueStore
{
    private const string NotifyQueueColumns =
        "Id, IdempotencyKey, MessageRowId, Kind, ChannelId, ProducerKey, ProducerKind, ProducerLabel, RunId, Reason, ReleaseAt, ExpiresAt, State, AttachmentsJson, DigestOutboxId, CreatedAt, UpdatedAt, GroundingJson";

    private const string NotifyQueueValues =
        "@id, @key, @messageRowId, @kind, @channelId, @producerKey, @producerKind, @producerLabel, @runId, @reason, @releaseAt, @expiresAt, @state, @attachments, @digest, @created, @updated, @grounding";

    private const string BudgetKinds = "('proactive', 'followup', 'digest')";

    private const string BudgetStates = "('pending', 'sending', 'sent', 'delivered', 'ambiguous')";

    /// <inheritdoc />
    public Task<NotifyQueueInsertResult> EnqueueNotificationAsync(NotifyQueueRow row, MessageRecord payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(payload);
        return this.WriteAsync(
            async transaction =>
            {
                await using (var find = this.WriterCommand(transaction, $"SELECT {NotifyQueueColumns} FROM NotifyQueue WHERE IdempotencyKey = @key;"))
                {
                    find.Parameters.AddWithValue("@key", row.IdempotencyKey);
                    await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return new NotifyQueueInsertResult(ReadNotifyQueue(reader), Created: false);
                    }
                }

                var messageRowId = await this.InsertRowAsync(transaction, payload, cancellationToken).ConfigureAwait(false);
                await this.InsertEventAsync(transaction, MessageEvents.ForInsert(payload with { Id = messageRowId }, RunScope.Current), cancellationToken).ConfigureAwait(false);
                var stored = row with { MessageRowId = messageRowId };
                await using var insert = this.WriterCommand(transaction, $"INSERT INTO NotifyQueue ({NotifyQueueColumns}) VALUES ({NotifyQueueValues});");
                BindNotifyQueue(insert, stored);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return new NotifyQueueInsertResult(stored, Created: true);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<NotifyQueueRow?> GetNotificationAsync(string queueId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queueId);
        return this.ReadOneNotificationAsync("Id = @value", queueId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<NotifyQueueRow?> GetNotificationByKeyAsync(string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        return this.ReadOneNotificationAsync("IdempotencyKey = @value", idempotencyKey, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<NotifyQueueRow>> ListQueuedNotificationsAsync(int limit, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {NotifyQueueColumns} FROM NotifyQueue WHERE State = 'queued' ORDER BY CreatedAt LIMIT @limit;";
        cmd.Parameters.AddWithValue("@limit", limit);
        var rows = new List<NotifyQueueRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(ReadNotifyQueue(reader));
        }

        return rows;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, string>> GetNotificationOriginsAsync(IReadOnlyList<long> messageRowIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messageRowIds);
        var origins = new Dictionary<long, string>();
        if (messageRowIds.Count == 0)
        {
            return origins;
        }

        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT MessageRowId, json_extract(Payload, '$.origin')
            FROM Events
            WHERE MessageRowId IN (SELECT value FROM json_each(@ids)) AND Type IN ('message_sent', 'internal_note')
            ORDER BY Seq;
            """;
        cmd.Parameters.AddWithValue("@ids", System.Text.Json.JsonSerializer.Serialize(messageRowIds));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var rowId = reader.GetInt64(0);
            if (!reader.IsDBNull(1) && !origins.ContainsKey(rowId))
            {
                origins[rowId] = reader.GetString(1);
            }
        }

        return origins;
    }

    /// <inheritdoc />
    public async Task<int> CountQueuedNotificationsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM NotifyQueue WHERE State = 'queued';";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public async Task<DateTimeOffset?> GetNextReleaseAtAsync(CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT MIN(ReleaseAt) FROM NotifyQueue WHERE State = 'queued';";
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string text ? SqliteDateTimeText.Parse(text) : null;
    }

    /// <inheritdoc />
    public Task<int> MarkNotificationsDigestedAsync(IReadOnlyList<string> queueIds, string digestOutboxId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(queueIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(digestOutboxId);
        return this.WriteAsync(
            async transaction =>
            {
                var changed = 0;
                foreach (var queueId in queueIds)
                {
                    if (await this.SettleNotificationAsync(transaction, queueId, NotifyQueueStates.Digested, MessageCategory.Proactive, digestOutboxId, at, cancellationToken).ConfigureAwait(false))
                    {
                        changed++;
                    }
                }

                return changed;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<NotifyRequeueResult> RequeueDigestedNotificationsAsync(string digestOutboxId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(digestOutboxId);
        return this.WriteAsync(
            async transaction =>
            {
                var items = new List<(string Id, long MessageRowId, string ChannelId, DateTimeOffset ExpiresAt)>();
                await using (var find = this.WriterCommand(transaction, "SELECT Id, MessageRowId, ChannelId, ExpiresAt FROM NotifyQueue WHERE State = 'digested' AND DigestOutboxId = @digest;"))
                {
                    find.Parameters.AddWithValue("@digest", digestOutboxId);
                    await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        items.Add((reader.GetString(0), reader.GetInt64(1), reader.GetString(2), SqliteDateTimeText.Parse(reader.GetString(3))));
                    }
                }

                var requeued = 0;
                var expired = 0;
                foreach (var (id, messageRowId, channelId, expiresAt) in items)
                {
                    var live = expiresAt > at;
                    await using (var update = this.WriterCommand(transaction, "UPDATE NotifyQueue SET State = @state, DigestOutboxId = NULL, UpdatedAt = @at WHERE Id = @id AND State = 'digested';"))
                    {
                        update.Parameters.AddWithValue("@state", live ? NotifyQueueStates.Queued : NotifyQueueStates.Expired);
                        update.Parameters.AddWithValue("@at", SqliteDateTimeText.Format(at));
                        update.Parameters.AddWithValue("@id", id);
                        if (await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                        {
                            continue;
                        }
                    }

                    await using var mark = this.WriterCommand(transaction, "UPDATE Messages SET Category = @category WHERE Id = @id AND Category = @proactive;");
                    mark.Parameters.AddWithValue("@category", (int)(live ? MessageCategory.Deferred : MessageCategory.Undelivered));
                    mark.Parameters.AddWithValue("@proactive", (int)MessageCategory.Proactive);
                    mark.Parameters.AddWithValue("@id", messageRowId);
                    await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    await this.AppendUpsertAsync(transaction, channelId, [messageRowId], cancellationToken).ConfigureAwait(false);
                    if (live)
                    {
                        requeued++;
                    }
                    else
                    {
                        expired++;
                    }
                }

                return new NotifyRequeueResult(requeued, expired);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> ExpireNotificationAsync(string queueId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queueId);
        return this.WriteAsync(
            transaction => this.SettleNotificationAsync(transaction, queueId, NotifyQueueStates.Expired, MessageCategory.Undelivered, null, at, cancellationToken),
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> SuppressNotificationAsync(string queueId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queueId);
        return this.WriteAsync(
            transaction => this.SettleNotificationAsync(transaction, queueId, NotifyQueueStates.Suppressed, MessageCategory.Undelivered, null, at, cancellationToken),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<NotifyBudgetCounts> CountNotifyBudgetAsync(DateTimeOffset dayStart, DateTimeOffset minuteAgo, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT
              COALESCE(SUM(CASE WHEN CreatedAt >= @day THEN 1 ELSE 0 END), 0),
              COALESCE(SUM(CASE WHEN CreatedAt >= @minute THEN 1 ELSE 0 END), 0),
              COALESCE(SUM(CASE WHEN CreatedAt >= @day AND json_extract(ExtraJson, '$.urgent') = 1 THEN 1 ELSE 0 END), 0)
            FROM Outbox
            WHERE Kind IN {BudgetKinds} AND State IN {BudgetStates} AND CreatedAt >= @since;
            """;
        cmd.Parameters.AddWithValue("@day", SqliteDateTimeText.Format(dayStart));
        cmd.Parameters.AddWithValue("@minute", SqliteDateTimeText.Format(minuteAgo));
        cmd.Parameters.AddWithValue("@since", SqliteDateTimeText.Format(dayStart < minuteAgo ? dayStart : minuteAgo));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new NotifyBudgetCounts(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    /// <inheritdoc />
    public async Task<string?> GetLatestOwnerChannelAsync(CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT ChannelId FROM Messages WHERE Role = 'user' AND Category = 0 ORDER BY Id DESC LIMIT 1;";
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    /// <inheritdoc />
    public Task<int> PruneNotificationsAsync(DateTimeOffset updatedBefore, CancellationToken cancellationToken) =>
        this.WriteAsync(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, "DELETE FROM NotifyQueue WHERE State <> 'queued' AND UpdatedAt < @before;");
                cmd.Parameters.AddWithValue("@before", SqliteDateTimeText.Format(updatedBefore));
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    /// <summary>Inside the purge transaction (after the <c>Messages</c> delete): queue rows whose payload is gone; mute rules forget erased source messages.</summary>
    private async Task DeleteNotifyRowsForPurgeAsync(SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var orphans = this.WriterCommand(transaction, "DELETE FROM NotifyQueue WHERE MessageRowId NOT IN (SELECT Id FROM Messages);");
        await orphans.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Mute rules are owner settings and survive erasure; only the link to the erased request goes.
        await using var sources = this.WriterCommand(transaction, "UPDATE MuteRules SET SourceMessageRowId = NULL WHERE SourceMessageRowId IS NOT NULL AND SourceMessageRowId NOT IN (SELECT Id FROM Messages);");
        await sources.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> SettleNotificationAsync(SqliteTransaction transaction, string queueId, string state, MessageCategory category, string? digestOutboxId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        long messageRowId;
        string channelId;
        await using (var update = this.WriterCommand(transaction, """
            UPDATE NotifyQueue SET State = @state, DigestOutboxId = COALESCE(@digest, DigestOutboxId), AttachmentsJson = NULL, UpdatedAt = @at
            WHERE Id = @id AND State = 'queued'
            RETURNING MessageRowId, ChannelId;
            """))
        {
            update.Parameters.AddWithValue("@id", queueId);
            update.Parameters.AddWithValue("@state", state);
            update.Parameters.AddWithValue("@digest", (object?)digestOutboxId ?? DBNull.Value);
            update.Parameters.AddWithValue("@at", SqliteDateTimeText.Format(at));
            await using var reader = await update.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            messageRowId = reader.GetInt64(0);
            channelId = reader.GetString(1);
        }

        await using var mark = this.WriterCommand(transaction, "UPDATE Messages SET Category = @category WHERE Id = @id AND Category = @deferred;");
        mark.Parameters.AddWithValue("@category", (int)category);
        mark.Parameters.AddWithValue("@deferred", (int)MessageCategory.Deferred);
        mark.Parameters.AddWithValue("@id", messageRowId);
        if (await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0 && category == MessageCategory.Proactive)
        {
            // Now visible to the history index (Deferred never was).
            await this.AppendUpsertAsync(transaction, channelId, [messageRowId], cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private void InitializeNotifyQueueSchema()
    {
        using var cmd = this.writer.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS NotifyQueue (
                Id              TEXT    PRIMARY KEY,
                IdempotencyKey  TEXT    NOT NULL UNIQUE,
                MessageRowId    INTEGER NOT NULL,
                Kind            TEXT    NOT NULL,
                ChannelId       TEXT    NOT NULL,
                ProducerKey     TEXT    NOT NULL,
                ProducerKind    TEXT    NOT NULL,
                ProducerLabel   TEXT    NULL,
                RunId           TEXT    NULL,
                Reason          TEXT    NOT NULL,
                ReleaseAt       TEXT    NOT NULL,
                ExpiresAt       TEXT    NOT NULL,
                State           TEXT    NOT NULL,
                AttachmentsJson TEXT    NULL,
                DigestOutboxId  TEXT    NULL,
                CreatedAt       TEXT    NOT NULL,
                UpdatedAt       TEXT    NOT NULL,
                GroundingJson   TEXT    NULL
            );
            CREATE INDEX IF NOT EXISTS ix_nq_state   ON NotifyQueue (State, ReleaseAt);
            CREATE INDEX IF NOT EXISTS ix_nq_message ON NotifyQueue (MessageRowId);
            """;
        cmd.ExecuteNonQuery();

        // Added by evidence grounding; older databases get the column in place (nullable, no backfill).
        if (!this.ColumnExists("NotifyQueue", "GroundingJson"))
        {
            using var alter = this.writer.CreateCommand();
            alter.CommandText = "ALTER TABLE NotifyQueue ADD COLUMN GroundingJson TEXT NULL;";
            alter.ExecuteNonQuery();
        }
    }

    private async Task<NotifyQueueRow?> ReadOneNotificationAsync(string where, string value, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {NotifyQueueColumns} FROM NotifyQueue WHERE {where};";
        cmd.Parameters.AddWithValue("@value", value);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadNotifyQueue(reader) : null;
    }

    private static void BindNotifyQueue(SqliteCommand cmd, NotifyQueueRow row)
    {
        cmd.Parameters.AddWithValue("@id", row.Id);
        cmd.Parameters.AddWithValue("@key", row.IdempotencyKey);
        cmd.Parameters.AddWithValue("@messageRowId", row.MessageRowId);
        cmd.Parameters.AddWithValue("@kind", row.Kind);
        cmd.Parameters.AddWithValue("@channelId", row.ChannelId);
        cmd.Parameters.AddWithValue("@producerKey", row.ProducerKey);
        cmd.Parameters.AddWithValue("@producerKind", row.ProducerKind);
        cmd.Parameters.AddWithValue("@producerLabel", (object?)row.ProducerLabel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@runId", (object?)row.RunId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@reason", row.Reason);
        cmd.Parameters.AddWithValue("@releaseAt", SqliteDateTimeText.Format(row.ReleaseAt));
        cmd.Parameters.AddWithValue("@expiresAt", SqliteDateTimeText.Format(row.ExpiresAt));
        cmd.Parameters.AddWithValue("@state", row.State);
        cmd.Parameters.AddWithValue("@attachments", (object?)row.AttachmentsJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@digest", (object?)row.DigestOutboxId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@created", SqliteDateTimeText.Format(row.CreatedAt));
        cmd.Parameters.AddWithValue("@updated", SqliteDateTimeText.Format(row.UpdatedAt));
        cmd.Parameters.AddWithValue("@grounding", (object?)row.GroundingJson ?? DBNull.Value);
    }

    private static NotifyQueueRow ReadNotifyQueue(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        IdempotencyKey = reader.GetString(1),
        MessageRowId = reader.GetInt64(2),
        Kind = reader.GetString(3),
        ChannelId = reader.GetString(4),
        ProducerKey = reader.GetString(5),
        ProducerKind = reader.GetString(6),
        ProducerLabel = reader.IsDBNull(7) ? null : reader.GetString(7),
        RunId = reader.IsDBNull(8) ? null : reader.GetString(8),
        Reason = reader.GetString(9),
        ReleaseAt = SqliteDateTimeText.Parse(reader.GetString(10)),
        ExpiresAt = SqliteDateTimeText.Parse(reader.GetString(11)),
        State = reader.GetString(12),
        AttachmentsJson = reader.IsDBNull(13) ? null : reader.GetString(13),
        DigestOutboxId = reader.IsDBNull(14) ? null : reader.GetString(14),
        CreatedAt = SqliteDateTimeText.Parse(reader.GetString(15)),
        UpdatedAt = SqliteDateTimeText.Parse(reader.GetString(16)),
        GroundingJson = reader.IsDBNull(17) ? null : reader.GetString(17),
    };
}
