using System.Text.Json;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>
/// Working-memory versions (Phase 3) in <c>messages.db</c>: SQLCipher at rest, the single writer, backups and the purge
/// transaction. Writes are optimistic on the newest version; clears leave an empty marker so versions stay monotonic.
/// </summary>
public sealed partial class MessageStore : IWorkingMemoryStore
{
    /// <summary>Versions kept for the owner view and debugging.</summary>
    internal const int KeptWorkingMemoryVersions = 20;

    private const string WorkingMemoryColumns = "Version, Threads, MessageCursor, EventCursor, Coalesced, UpdatedAt";

    /// <summary>
    /// SQL scalar subquery for the origin channel of a message's earliest insert event (<c>message_sent</c> / <c>internal_note</c>),
    /// null when that event records none. The reflector input and the notification grouping both use it, so they always
    /// agree on where a row came from. <paramref name="rowIdExpression"/> is a fixed SQL expression, never caller input.
    /// </summary>
    private static string FirstInsertOriginSql(string rowIdExpression) =>
        $"(SELECT json_extract(e.Payload, '$.origin') FROM Events e WHERE e.MessageRowId = {rowIdExpression} AND e.Type IN ('message_sent', 'internal_note') ORDER BY e.Seq LIMIT 1)";

    /// <summary>
    /// Whether Part A is switched on (wired in <c>Program.cs</c> to the effective options). A clear with nothing stored is a
    /// no-op only when this says off (nothing can be in flight); null or on always bumps the version so an in-flight
    /// update conflicts.
    /// </summary>
    internal Func<bool>? WorkingMemoryEnabled { get; set; }

    /// <inheritdoc />
    public async Task<WorkingMemoryVersion?> GetLatestWorkingMemoryAsync(CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {WorkingMemoryColumns} FROM WorkingMemoryVersions ORDER BY Version DESC LIMIT 1;";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadWorkingMemory(reader) : null;
    }

    /// <inheritdoc />
    public Task<bool> TryWriteWorkingMemoryAsync(WorkingMemoryVersion version, int expectedVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (version.Version != expectedVersion + 1)
        {
            throw new ArgumentException("A working-memory write must advance the version by exactly one.", nameof(version));
        }

        return this.WriteAsync(
            async transaction =>
            {
                await using (var insert = this.WriterCommand(transaction, $"""
                    INSERT INTO WorkingMemoryVersions ({WorkingMemoryColumns})
                    SELECT @version, @threads, @messageCursor, @eventCursor, @coalesced, @updatedAt
                    WHERE (SELECT COALESCE(MAX(Version), 0) FROM WorkingMemoryVersions) = @expected;
                    """))
                {
                    BindWorkingMemory(insert, version);
                    insert.Parameters.AddWithValue("@expected", expectedVersion);
                    if (await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
                    {
                        return false;
                    }
                }

                await using (var prune = this.WriterCommand(transaction, "DELETE FROM WorkingMemoryVersions WHERE Version <= @floor;"))
                {
                    prune.Parameters.AddWithValue("@floor", version.Version - KeptWorkingMemoryVersions);
                    await prune.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await this.InsertEventAsync(transaction, WorkingMemoryEvents.Updated(version), cancellationToken).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<int> ClearWorkingMemoryAsync(string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return this.WriteAsync(transaction => this.ClearWorkingMemoryCoreAsync(transaction, reason, now, cancellationToken), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<WorkingMemoryInputRows> ReadWorkingMemoryInputAsync(WorkingMemoryInputQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);

        long maxMessageId;
        long maxEventSeq;
        await using (var max = connection.CreateCommand())
        {
            max.CommandText = "SELECT (SELECT COALESCE(MAX(Id), 0) FROM Messages), (SELECT COALESCE(MAX(Seq), 0) FROM Events);";
            await using var reader = await max.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            maxMessageId = reader.GetInt64(0);
            maxEventSeq = reader.GetInt64(1);
        }

        var channels = JsonSerializer.Serialize(query.Channels);
        var notBefore = SqliteDateTimeText.Format(query.NotBefore);

        // A proactive (send_message) row is stored under its TARGET channel and a re-pointed subagent's reply under the
        // conversation it was moved to, but the text may derive from the run's own channel. Their insert event records
        // that origin: a row from a run outside the private channels (a guild turn that sent to a private channel, a
        // guild-started subagent completing in a private conversation) is left out. A proactive row with no recorded
        // origin (stored before the marker existed, or outside any run) is kept but reported as unverified, so it is
        // read as external text, not as Emma's own words; a reply with no recorded origin is an ordinary reply.
        var messages = new List<MessageRecord>();
        var unverified = new HashSet<long>();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT Id, UserId, ChannelId, Role, Content, Timestamp, MessageId, Category, ToolCalls,
                       CASE WHEN Category = 3 AND Origin IS NULL THEN 1 ELSE 0 END AS Unverified
                FROM (
                    SELECT m.Id, m.UserId, m.ChannelId, m.Role, m.Content, m.Timestamp, m.MessageId, m.Category, m.ToolCalls,
                           CASE WHEN m.Category = 3 OR (m.Category = 0 AND m.Role = 'assistant')
                                THEN {FirstInsertOriginSql("m.Id")}
                           END AS Origin
                    FROM Messages m
                    WHERE m.Id > @after AND m.Id <= @max AND m.Timestamp >= @notBefore
                      AND m.Role IN ('user', 'assistant') AND m.Category IN (0, 3, 7)
                      AND m.ChannelId IN (SELECT value FROM json_each(@channels))
                )
                WHERE Origin IS NULL OR Origin IN (SELECT value FROM json_each(@channels))
                ORDER BY Id DESC
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@after", query.AfterMessageId);
            cmd.Parameters.AddWithValue("@max", maxMessageId);
            cmd.Parameters.AddWithValue("@notBefore", notBefore);
            cmd.Parameters.AddWithValue("@channels", channels);
            cmd.Parameters.AddWithValue("@limit", query.Limit);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var record = ReadRecord(reader);
                messages.Add(record);
                if (reader.GetInt32(9) == 1)
                {
                    unverified.Add(record.Id);
                }
            }
        }

        var events = new List<EventRecord>();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = """
                SELECT Seq, Id, Ts, Type, AuthorKind, AuthorId, ChannelId, RunId, CausationId, MessageRowId, OperationId, Payload
                FROM Events
                WHERE Seq > @after AND Seq <= @max AND Ts >= @notBefore
                  AND (Type = 'tool_result' OR (Type = 'delivery_attempted' AND COALESCE(json_extract(Payload, '$.attempt'), 1) = 1))
                  AND ChannelId IN (SELECT value FROM json_each(@channels))
                ORDER BY Seq DESC
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@after", query.AfterEventSeq);
            cmd.Parameters.AddWithValue("@max", maxEventSeq);
            cmd.Parameters.AddWithValue("@notBefore", notBefore);
            cmd.Parameters.AddWithValue("@channels", channels);
            cmd.Parameters.AddWithValue("@limit", query.Limit);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                events.Add(HistorySourceSnapshot.ReadEvent(reader));
            }
        }

        messages.Reverse();
        events.Reverse();
        return new WorkingMemoryInputRows(
            messages,
            events,
            Math.Max(maxMessageId, query.AfterMessageId),
            Math.Max(maxEventSeq, query.AfterEventSeq),
            unverified);
    }

    /// <summary>Clears inside an open write transaction (also called by the purge transaction).</summary>
    private async Task<int> ClearWorkingMemoryCoreAsync(SqliteTransaction transaction, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        long lastVersion;
        long deleted;
        string? latestThreads;
        await using (var stats = this.WriterCommand(transaction, "SELECT COALESCE(MAX(Version), 0), COALESCE(SUM(CASE WHEN Coalesced > 0 THEN 1 ELSE 0 END), 0), (SELECT Threads FROM WorkingMemoryVersions ORDER BY Version DESC LIMIT 1) FROM WorkingMemoryVersions;"))
        {
            await using var reader = await stats.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            lastVersion = reader.GetInt64(0);
            deleted = reader.GetInt64(1);
            latestThreads = reader.IsDBNull(2) ? null : reader.GetString(2);
        }

        // Nothing stored (or only an empty marker). With Part A off nothing can be in flight, so leave no trace (a reset with the
        // feature off writes nothing). With Part A on an update may be running: the marker still bumps the version so that
        // writer conflicts, but with nothing deleted there is no event.
        var nothingToClear = deleted == 0 && (latestThreads is null || WorkingMemoryJson.Deserialize(latestThreads).Count == 0);
        if (nothingToClear && !this.IsWorkingMemoryEnabled())
        {
            return 0;
        }

        await using (var delete = this.WriterCommand(transaction, "DELETE FROM WorkingMemoryVersions;"))
        {
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        long messageCursor;
        long eventCursor;
        await using (var cursors = this.WriterCommand(transaction, "SELECT (SELECT COALESCE(MAX(Id), 0) FROM Messages), (SELECT COALESCE(MAX(Seq), 0) FROM Events);"))
        {
            await using var reader = await cursors.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            messageCursor = reader.GetInt64(0);
            eventCursor = reader.GetInt64(1);
        }

        var marker = new WorkingMemoryVersion((int)lastVersion + 1, [], messageCursor, eventCursor, 0, now);
        await using (var insert = this.WriterCommand(transaction, $"INSERT INTO WorkingMemoryVersions ({WorkingMemoryColumns}) VALUES (@version, @threads, @messageCursor, @eventCursor, @coalesced, @updatedAt);"))
        {
            BindWorkingMemory(insert, marker);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!nothingToClear)
        {
            await this.InsertEventAsync(transaction, WorkingMemoryEvents.Cleared(reason, (int)deleted, marker.Version, now), cancellationToken).ConfigureAwait(false);
            this.LogWorkingMemoryCleared(reason, (int)deleted, marker.Version);
        }

        return (int)deleted;
    }

    private bool IsWorkingMemoryEnabled() => this.WorkingMemoryEnabled?.Invoke() ?? true;

    private void InitializeWorkingMemorySchema()
    {
        using var cmd = this.writer.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS WorkingMemoryVersions (
                Version       INTEGER PRIMARY KEY,
                Threads       TEXT    NOT NULL,
                MessageCursor INTEGER NOT NULL,
                EventCursor   INTEGER NOT NULL,
                Coalesced     INTEGER NOT NULL,
                UpdatedAt     TEXT    NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    private static void BindWorkingMemory(SqliteCommand cmd, WorkingMemoryVersion version)
    {
        cmd.Parameters.AddWithValue("@version", version.Version);
        cmd.Parameters.AddWithValue("@threads", WorkingMemoryJson.Serialize(version.Threads));
        cmd.Parameters.AddWithValue("@messageCursor", version.MessageCursor);
        cmd.Parameters.AddWithValue("@eventCursor", version.EventCursor);
        cmd.Parameters.AddWithValue("@coalesced", version.Coalesced);
        cmd.Parameters.AddWithValue("@updatedAt", SqliteDateTimeText.Format(version.UpdatedAt));
    }

    private static WorkingMemoryVersion ReadWorkingMemory(SqliteDataReader reader) => new(
        reader.GetInt32(0),
        WorkingMemoryJson.Deserialize(reader.GetString(1)),
        reader.GetInt64(2),
        reader.GetInt64(3),
        reader.GetInt32(4),
        SqliteDateTimeText.Parse(reader.GetString(5)));

    [LoggerMessage(Level = LogLevel.Information, Message = "[working-memory] cleared ({Reason}): deletedVersions={Deleted} marker={Marker}")]
    private partial void LogWorkingMemoryCleared(string reason, int deleted, int marker);
}
