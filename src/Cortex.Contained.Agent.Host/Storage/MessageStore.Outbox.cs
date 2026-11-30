using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>
/// The outbound gateway's <c>Outbox</c> table (spec A2) in <c>messages.db</c>: it inherits SQLCipher encryption,
/// the single writer and the purge transaction. A row and its <c>Messages</c> payload are written in one
/// transaction; state changes are compare-and-set on <c>State</c>.
/// </summary>
public sealed partial class MessageStore : IOutboxStore
{
    private const string OutboxColumns =
        "Id, IdempotencyKey, Kind, ChannelId, ConversationId, CorrelationId, RunId, OperationId, MessageRowId, ExtraJson, ContentHash, DedupScope, State, Attempts, NextAttemptAt, ExpiresAt, LastErrorClass, AckMode, CreatedAt, UpdatedAt";

    private const string OutboxValues =
        "@id, @key, @kind, @channelId, @conversationId, @correlationId, @runId, @operationId, @messageRowId, @extra, @hash, @scope, @state, @attempts, @next, @expires, @error, @ackMode, @created, @updated";

    private const string LiveDedupStates = "('pending', 'sending', 'sent', 'delivered', 'ambiguous')";

    private const string PolicyGatedKinds = "('proactive', 'greeting', 'followup')";

    /// <inheritdoc />
    public Task<OutboxInsertResult> InsertOutboxAsync(OutboxRow row, MessageRecord? payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        return this.WriteAsync(
            async transaction =>
            {
                await using (var find = this.WriterCommand(transaction, $"SELECT {OutboxColumns} FROM Outbox WHERE IdempotencyKey = @key;"))
                {
                    find.Parameters.AddWithValue("@key", row.IdempotencyKey);
                    await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return new OutboxInsertResult(ReadOutbox(reader), Created: false);
                    }
                }

                long? messageRowId = null;
                if (payload is not null)
                {
                    var id = await this.InsertRowAsync(transaction, payload, cancellationToken).ConfigureAwait(false);
                    this.FaultInjector?.Invoke("after-row-write");
                    await this.AppendUpsertAsync(transaction, payload.ChannelId, [id], cancellationToken).ConfigureAwait(false);
                    await this.InsertEventAsync(transaction, MessageEvents.ForInsert(payload with { Id = id }, RunScope.Current), cancellationToken).ConfigureAwait(false);
                    messageRowId = id;
                }

                var stored = row with { MessageRowId = messageRowId };
                await using var insert = this.WriterCommand(transaction, $"INSERT INTO Outbox ({OutboxColumns}) VALUES ({OutboxValues});");
                BindOutbox(insert, stored);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return new OutboxInsertResult(stored, Created: true);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<OutboxRow?> GetOutboxAsync(string outboxId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outboxId);
        return this.ReadOneOutboxAsync("Id = @value", outboxId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<OutboxRow?> GetOutboxByKeyAsync(string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        return this.ReadOneOutboxAsync("IdempotencyKey = @value", idempotencyKey, cancellationToken);
    }

    /// <summary>Told after a row failed (set once at startup; the notify governance uses it to re-queue a failed digest's items).</summary>
    public IOutboxTerminalObserver? OutboxObserver { get; set; }

    /// <inheritdoc />
    public async Task<bool> TransitionOutboxAsync(OutboxTransition transition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transition);
        OutboxStates.EnsureTransition(transition.From, transition.To);
        var changed = await this.WriteAsync(
            async transaction =>
            {
                object? matched;
                await using (var update = this.WriterCommand(transaction, """
                    UPDATE Outbox
                    SET State = @to, UpdatedAt = @at, Attempts = COALESCE(@attempts, Attempts), NextAttemptAt = @next,
                        LastErrorClass = COALESCE(@error, LastErrorClass), AckMode = COALESCE(@ackMode, AckMode)
                    WHERE Id = @id AND State = @from AND (@expectedAttempts IS NULL OR Attempts = @expectedAttempts)
                    RETURNING COALESCE(MessageRowId, -1);
                    """))
                {
                    update.Parameters.AddWithValue("@id", transition.OutboxId);
                    update.Parameters.AddWithValue("@from", transition.From.ToWire());
                    update.Parameters.AddWithValue("@to", transition.To.ToWire());
                    update.Parameters.AddWithValue("@at", SqliteDateTimeText.Format(transition.At));
                    update.Parameters.AddWithValue("@attempts", (object?)transition.Attempts ?? DBNull.Value);
                    update.Parameters.AddWithValue("@expectedAttempts", (object?)transition.ExpectedAttempts ?? DBNull.Value);
                    update.Parameters.AddWithValue("@next", transition.NextAttemptAt is { } next ? SqliteDateTimeText.Format(next) : DBNull.Value);
                    update.Parameters.AddWithValue("@error", (object?)transition.LastErrorClass ?? DBNull.Value);
                    update.Parameters.AddWithValue("@ackMode", (object?)transition.AckMode ?? DBNull.Value);
                    matched = await update.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                }

                if (matched is null)
                {
                    return false;
                }

                if (transition.MarkMessageUndelivered && matched is long messageRowId and >= 0)
                {
                    await using var mark = this.WriterCommand(transaction, "UPDATE Messages SET Category = @category WHERE Id = @id RETURNING ChannelId;");
                    mark.Parameters.AddWithValue("@category", (int)MessageCategory.Undelivered);
                    mark.Parameters.AddWithValue("@id", messageRowId);
                    if (await mark.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string channelId)
                    {
                        await this.AppendUpsertAsync(transaction, channelId, [messageRowId], cancellationToken).ConfigureAwait(false);
                    }
                }

                return true;
            },
            cancellationToken).ConfigureAwait(false);

        if (changed && transition.To == OutboxState.Failed && this.OutboxObserver is { } observer)
        {
            await observer.OutboxFailedAsync(transition.OutboxId, CancellationToken.None).ConfigureAwait(false);
        }

        return changed;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OutboxRow>> ListOutboxByStateAsync(OutboxState state, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {OutboxColumns} FROM Outbox WHERE State = @state ORDER BY CreatedAt LIMIT @limit;";
        cmd.Parameters.AddWithValue("@state", state.ToWire());
        cmd.Parameters.AddWithValue("@limit", limit);
        return await ReadOutboxListAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OutboxRow>> ListOutboxAwaitingReportAsync(DateTimeOffset updatedBefore, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {OutboxColumns} FROM Outbox WHERE State = 'sent' AND AckMode = 'report' AND UpdatedAt <= @before ORDER BY UpdatedAt LIMIT @limit;";
        cmd.Parameters.AddWithValue("@before", SqliteDateTimeText.Format(updatedBefore));
        cmd.Parameters.AddWithValue("@limit", limit);
        return await ReadOutboxListAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<OutboxRow?> FindOutboxDuplicateAsync(string channelId, string contentHash, string dedupScope, DateTimeOffset since, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT {OutboxColumns} FROM Outbox
            WHERE ChannelId = @channelId AND ContentHash = @hash AND DedupScope = @scope AND CreatedAt >= @since
              AND State IN {LiveDedupStates}
            ORDER BY CreatedAt DESC LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@channelId", channelId);
        cmd.Parameters.AddWithValue("@hash", contentHash);
        cmd.Parameters.AddWithValue("@scope", dedupScope);
        cmd.Parameters.AddWithValue("@since", SqliteDateTimeText.Format(since));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadOutbox(reader) : null;
    }

    /// <inheritdoc />
    public async Task<int> CountProactiveOutboxAsync(OutboxCountScope scope, DateTimeOffset since, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT COUNT(*) FROM Outbox
            WHERE Kind IN {PolicyGatedKinds} AND State <> 'suppressed' AND CreatedAt >= @since
              AND (@runId IS NULL OR RunId = @runId) AND (@channelId IS NULL OR ChannelId = @channelId);
            """;
        cmd.Parameters.AddWithValue("@since", SqliteDateTimeText.Format(since));
        cmd.Parameters.AddWithValue("@runId", (object?)scope.RunId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@channelId", (object?)scope.ChannelId ?? DBNull.Value);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public async Task<string?> GetOutboxPayloadTextAsync(long messageRowId, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Content FROM Messages WHERE Id = @id;";
        cmd.Parameters.AddWithValue("@id", messageRowId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    /// <inheritdoc />
    public Task<int> PruneOutboxAsync(DateTimeOffset updatedBefore, CancellationToken cancellationToken) =>
        this.WriteAsync(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, "DELETE FROM Outbox WHERE UpdatedAt < @before AND State NOT IN ('pending', 'sending');");
                cmd.Parameters.AddWithValue("@before", SqliteDateTimeText.Format(updatedBefore));
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    /// <summary>
    /// Inside the purge transaction (after the <c>Messages</c> delete): removes outbox rows whose payload is gone,
    /// and payload-less (suppressed) rows of the purged scope.
    /// </summary>
    private async Task DeleteOutboxRowsForPurgeAsync(SqliteTransaction transaction, HistoryPurgeScope scope, CancellationToken cancellationToken)
    {
        await using (var orphans = this.WriterCommand(transaction, "DELETE FROM Outbox WHERE MessageRowId IS NOT NULL AND MessageRowId NOT IN (SELECT Id FROM Messages);"))
        {
            await orphans.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var (where, bind) = PurgeFilter(scope, "CreatedAt");
        await using var payloadless = this.WriterCommand(transaction, $"DELETE FROM Outbox WHERE MessageRowId IS NULL AND {where};");
        bind(payloadless);
        await payloadless.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private void InitializeOutboxSchema()
    {
        using var cmd = this.writer.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Outbox (
                Id             TEXT    PRIMARY KEY,
                IdempotencyKey TEXT    NOT NULL UNIQUE,
                Kind           TEXT    NOT NULL,
                ChannelId      TEXT    NOT NULL,
                ConversationId TEXT    NULL,
                CorrelationId  TEXT    NULL,
                RunId          TEXT    NULL,
                OperationId    TEXT    NULL,
                MessageRowId   INTEGER NULL,
                ExtraJson      TEXT    NULL,
                ContentHash    TEXT    NULL,
                DedupScope     TEXT    NULL,
                State          TEXT    NOT NULL,
                Attempts       INTEGER NOT NULL DEFAULT 0,
                NextAttemptAt  TEXT    NULL,
                ExpiresAt      TEXT    NOT NULL,
                LastErrorClass TEXT    NULL,
                AckMode        TEXT    NULL,
                CreatedAt      TEXT    NOT NULL,
                UpdatedAt      TEXT    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_outbox_state   ON Outbox (State, NextAttemptAt);
            CREATE INDEX IF NOT EXISTS ix_outbox_dedup   ON Outbox (ChannelId, ContentHash, CreatedAt);
            CREATE INDEX IF NOT EXISTS ix_outbox_message ON Outbox (MessageRowId);
            CREATE INDEX IF NOT EXISTS ix_outbox_run     ON Outbox (RunId);
            """;
        cmd.ExecuteNonQuery();
    }

    private async Task<OutboxRow?> ReadOneOutboxAsync(string where, string value, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {OutboxColumns} FROM Outbox WHERE {where};";
        cmd.Parameters.AddWithValue("@value", value);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadOutbox(reader) : null;
    }

    private static async Task<IReadOnlyList<OutboxRow>> ReadOutboxListAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        var rows = new List<OutboxRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(ReadOutbox(reader));
        }

        return rows;
    }

    private static void BindOutbox(SqliteCommand cmd, OutboxRow row)
    {
        cmd.Parameters.AddWithValue("@id", row.Id);
        cmd.Parameters.AddWithValue("@key", row.IdempotencyKey);
        cmd.Parameters.AddWithValue("@kind", row.Kind.ToWire());
        cmd.Parameters.AddWithValue("@channelId", row.ChannelId);
        cmd.Parameters.AddWithValue("@conversationId", (object?)row.ConversationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@correlationId", (object?)row.CorrelationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@runId", (object?)row.RunId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@operationId", row.OperationId);
        cmd.Parameters.AddWithValue("@messageRowId", (object?)row.MessageRowId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@extra", (object?)row.ExtraJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@hash", (object?)row.ContentHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@scope", (object?)row.DedupScope ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@state", row.State.ToWire());
        cmd.Parameters.AddWithValue("@attempts", row.Attempts);
        cmd.Parameters.AddWithValue("@next", row.NextAttemptAt is { } next ? SqliteDateTimeText.Format(next) : DBNull.Value);
        cmd.Parameters.AddWithValue("@expires", SqliteDateTimeText.Format(row.ExpiresAt));
        cmd.Parameters.AddWithValue("@error", (object?)row.LastErrorClass ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ackMode", (object?)row.AckMode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@created", SqliteDateTimeText.Format(row.CreatedAt));
        cmd.Parameters.AddWithValue("@updated", SqliteDateTimeText.Format(row.UpdatedAt));
    }

    private static OutboxRow ReadOutbox(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        IdempotencyKey = reader.GetString(1),
        Kind = OutboundKinds.Parse(reader.GetString(2)),
        ChannelId = reader.GetString(3),
        ConversationId = reader.IsDBNull(4) ? null : reader.GetString(4),
        CorrelationId = reader.IsDBNull(5) ? null : reader.GetString(5),
        RunId = reader.IsDBNull(6) ? null : reader.GetString(6),
        OperationId = reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
        MessageRowId = reader.IsDBNull(8) ? null : reader.GetInt64(8),
        ExtraJson = reader.IsDBNull(9) ? null : reader.GetString(9),
        ContentHash = reader.IsDBNull(10) ? null : reader.GetString(10),
        DedupScope = reader.IsDBNull(11) ? null : reader.GetString(11),
        State = OutboxStates.Parse(reader.GetString(12)),
        Attempts = reader.GetInt32(13),
        NextAttemptAt = reader.IsDBNull(14) ? null : SqliteDateTimeText.Parse(reader.GetString(14)),
        ExpiresAt = SqliteDateTimeText.Parse(reader.GetString(15)),
        LastErrorClass = reader.IsDBNull(16) ? null : reader.GetString(16),
        AckMode = reader.IsDBNull(17) ? null : reader.GetString(17),
        CreatedAt = SqliteDateTimeText.Parse(reader.GetString(18)),
        UpdatedAt = SqliteDateTimeText.Parse(reader.GetString(19)),
    };
}
