using Cortex.Contained.Agent.Host.Outbound.Governance;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>
/// Owner mute rules (<c>MuteRules</c>) in <c>messages.db</c>. One live rule per key (partial unique index): adding the
/// same key renews it. Rules are owner settings: history erasure only forgets their source message.
/// </summary>
public sealed partial class MessageStore : IMuteRuleStore
{
    private const string MuteRuleColumns = "Id, KeyType, KeyValue, Label, CreatedBy, SourceMessageRowId, ExpiresAt, HitCount, LastHitAt, CreatedAt, RemovedAt";

    /// <inheritdoc />
    public Task<MuteRuleAddResult> AddMuteRuleAsync(MuteRule rule, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return this.WriteAsync(
            async transaction =>
            {
                MuteRule? existing = null;
                await using (var find = this.WriterCommand(transaction, $"SELECT {MuteRuleColumns} FROM MuteRules WHERE KeyType = @type AND KeyValue = @value AND RemovedAt IS NULL;"))
                {
                    find.Parameters.AddWithValue("@type", rule.KeyType);
                    find.Parameters.AddWithValue("@value", rule.KeyValue);
                    await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        existing = ReadMuteRule(reader);
                    }
                }

                if (existing is not null)
                {
                    await using var renew = this.WriterCommand(transaction, "UPDATE MuteRules SET ExpiresAt = @expires, Label = COALESCE(@label, Label) WHERE Id = @id;");
                    renew.Parameters.AddWithValue("@id", existing.Id);
                    renew.Parameters.AddWithValue("@expires", rule.ExpiresAt is { } expires ? SqliteDateTimeText.Format(expires) : DBNull.Value);
                    renew.Parameters.AddWithValue("@label", (object?)rule.Label ?? DBNull.Value);
                    await renew.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    return new MuteRuleAddResult(existing with { ExpiresAt = rule.ExpiresAt, Label = rule.Label ?? existing.Label }, Created: false);
                }

                await using var insert = this.WriterCommand(transaction, $"""
                    INSERT INTO MuteRules ({MuteRuleColumns})
                    VALUES (@id, @type, @value, @label, @createdBy, @source, @expires, 0, NULL, @created, NULL);
                    """);
                insert.Parameters.AddWithValue("@id", rule.Id);
                insert.Parameters.AddWithValue("@type", rule.KeyType);
                insert.Parameters.AddWithValue("@value", rule.KeyValue);
                insert.Parameters.AddWithValue("@label", (object?)rule.Label ?? DBNull.Value);
                insert.Parameters.AddWithValue("@createdBy", rule.CreatedBy);
                insert.Parameters.AddWithValue("@source", (object?)rule.SourceMessageRowId ?? DBNull.Value);
                insert.Parameters.AddWithValue("@expires", rule.ExpiresAt is { } expiresAt ? SqliteDateTimeText.Format(expiresAt) : DBNull.Value);
                insert.Parameters.AddWithValue("@created", SqliteDateTimeText.Format(rule.CreatedAt));
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return new MuteRuleAddResult(rule with { HitCount = 0, LastHitAt = null, RemovedAt = null }, Created: true);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MuteRule>> ListActiveMuteRulesAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        await this.ReadMuteRulesAsync(
            "RemovedAt IS NULL AND (ExpiresAt IS NULL OR ExpiresAt > @now) ORDER BY CreatedAt",
            cmd => cmd.Parameters.AddWithValue("@now", SqliteDateTimeText.Format(now)),
            cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MuteRule>> ListMuteRulesAsync(CancellationToken cancellationToken) =>
        await this.ReadMuteRulesAsync("RemovedAt IS NULL ORDER BY CreatedAt DESC", static _ => { }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<MuteRule?> GetMuteRuleAsync(string ruleId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        var rules = await this.ReadMuteRulesAsync("Id = @id", cmd => cmd.Parameters.AddWithValue("@id", ruleId), cancellationToken).ConfigureAwait(false);
        return rules.Count == 0 ? null : rules[0];
    }

    /// <inheritdoc />
    public Task<bool> RemoveMuteRuleAsync(string ruleId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        return this.WriteAsync(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, "UPDATE MuteRules SET RemovedAt = @at WHERE Id = @id AND RemovedAt IS NULL;");
                cmd.Parameters.AddWithValue("@id", ruleId);
                cmd.Parameters.AddWithValue("@at", SqliteDateTimeText.Format(at));
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task RecordMuteHitAsync(string ruleId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        return this.WriteAsync(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, "UPDATE MuteRules SET HitCount = HitCount + 1, LastHitAt = @at WHERE Id = @id;");
                cmd.Parameters.AddWithValue("@id", ruleId);
                cmd.Parameters.AddWithValue("@at", SqliteDateTimeText.Format(at));
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    private void InitializeMuteRuleSchema()
    {
        using var cmd = this.writer.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS MuteRules (
                Id                 TEXT    PRIMARY KEY,
                KeyType            TEXT    NOT NULL,
                KeyValue           TEXT    NOT NULL,
                Label              TEXT    NULL,
                CreatedBy          TEXT    NOT NULL,
                SourceMessageRowId INTEGER NULL,
                ExpiresAt          TEXT    NULL,
                HitCount           INTEGER NOT NULL DEFAULT 0,
                LastHitAt          TEXT    NULL,
                CreatedAt          TEXT    NOT NULL,
                RemovedAt          TEXT    NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_mute_live ON MuteRules (KeyType, KeyValue) WHERE RemovedAt IS NULL;
            """;
        cmd.ExecuteNonQuery();
    }

    private async Task<List<MuteRule>> ReadMuteRulesAsync(string whereAndOrder, Action<SqliteCommand> bind, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {MuteRuleColumns} FROM MuteRules WHERE {whereAndOrder};";
        bind(cmd);
        var rules = new List<MuteRule>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rules.Add(ReadMuteRule(reader));
        }

        return rules;
    }

    private static MuteRule ReadMuteRule(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1), reader.GetString(2))
    {
        Label = reader.IsDBNull(3) ? null : reader.GetString(3),
        CreatedBy = reader.GetString(4),
        SourceMessageRowId = reader.IsDBNull(5) ? null : reader.GetInt64(5),
        ExpiresAt = reader.IsDBNull(6) ? null : SqliteDateTimeText.Parse(reader.GetString(6)),
        HitCount = reader.GetInt32(7),
        LastHitAt = reader.IsDBNull(8) ? null : SqliteDateTimeText.Parse(reader.GetString(8)),
        CreatedAt = SqliteDateTimeText.Parse(reader.GetString(9)),
        RemovedAt = reader.IsDBNull(10) ? null : SqliteDateTimeText.Parse(reader.GetString(10)),
    };
}
