using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cortex.Contained.Agent.Host.Consolidation;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>
/// Rule proposals and review lessons (background consolidation, spec §3 Storage) in <c>messages.db</c>: they contain
/// rule text derived from conversations, so they live in the encrypted store and are erased with the messages and
/// events they cite (pending proposals and lessons deleted, decided proposals blanked to ids and hashes).
/// </summary>
public sealed partial class MessageStore : IRuleProposalStore
{
    private const string ProposalColumns = "Id, RunId, Target, OpsJson, Rationale, EvidenceRefsJson, Risk, FlagsJson, BaseHash, TextHash, OpHashesJson, State, CreatedAt, DecidedAt, DecidedBy";
    private const string LessonColumns = "Id, RunId, TargetDate, Kind, Target, Lesson, RefsJson, CreatedAt, ConsumedAt, External";

    /// <summary>A reference (<c>r.value</c> of <c>json_each</c>) whose message or event no longer exists.</summary>
    private const string VanishedRefSql = """
        (r.value LIKE 'msg:%' AND NOT EXISTS (SELECT 1 FROM Messages m WHERE m.Id = CAST(substr(r.value, 5) AS INTEGER)))
        OR (r.value LIKE 'ev\_%' ESCAPE '\' AND NOT EXISTS (SELECT 1 FROM Events e WHERE e.Id = r.value))
        """;

    private static readonly JsonSerializerOptions ProposalJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <inheritdoc />
    public Task AddProposalAsync(RuleProposal proposal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        return this.WriteAsync(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, $"""
                    INSERT INTO RuleProposals ({ProposalColumns})
                    VALUES (@id, @run, @target, @ops, @rationale, @refs, @risk, @flags, @base, @text, @opHashes, @state, @created, @decidedAt, @decidedBy);
                    """);
                cmd.Parameters.AddWithValue("@id", proposal.Id);
                cmd.Parameters.AddWithValue("@run", proposal.RunId);
                cmd.Parameters.AddWithValue("@target", proposal.Target);
                cmd.Parameters.AddWithValue("@ops", JsonSerializer.Serialize(proposal.Ops, ProposalJson));
                cmd.Parameters.AddWithValue("@rationale", proposal.Rationale);
                cmd.Parameters.AddWithValue("@refs", JsonSerializer.Serialize(proposal.EvidenceRefs, ProposalJson));
                cmd.Parameters.AddWithValue("@risk", proposal.Risk);
                cmd.Parameters.AddWithValue("@flags", JsonSerializer.Serialize(proposal.Factors, ProposalJson));
                cmd.Parameters.AddWithValue("@base", proposal.BaseHash);
                cmd.Parameters.AddWithValue("@text", proposal.TextHash);
                cmd.Parameters.AddWithValue("@opHashes", JsonSerializer.Serialize(proposal.OpHashes, ProposalJson));
                cmd.Parameters.AddWithValue("@state", proposal.State);
                cmd.Parameters.AddWithValue("@created", SqliteDateTimeText.Format(proposal.CreatedAt));
                cmd.Parameters.AddWithValue("@decidedAt", proposal.DecidedAt is { } decidedAt ? SqliteDateTimeText.Format(decidedAt) : DBNull.Value);
                cmd.Parameters.AddWithValue("@decidedBy", (object?)proposal.DecidedBy ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return true;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<RuleProposal?> GetProposalAsync(string proposalId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(proposalId);
        var proposals = await this.ReadProposalsAsync("Id = @id", cmd => cmd.Parameters.AddWithValue("@id", proposalId), cancellationToken).ConfigureAwait(false);
        return proposals.Count == 0 ? null : proposals[0];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RuleProposal>> ListProposalsAsync(string state, int limit, CancellationToken cancellationToken) =>
        await this.ReadProposalsAsync(
            "State = @state ORDER BY CreatedAt DESC LIMIT @limit",
            cmd =>
            {
                cmd.Parameters.AddWithValue("@state", state);
                cmd.Parameters.AddWithValue("@limit", limit);
            },
            cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RuleProposal>> ListDecidedProposalsAsync(int limit, CancellationToken cancellationToken) =>
        await this.ReadProposalsAsync(
            "State <> 'pending' ORDER BY DecidedAt DESC LIMIT @limit",
            cmd => cmd.Parameters.AddWithValue("@limit", limit),
            cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<int> CountPendingProposalsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM RuleProposals WHERE State = 'pending';";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public Task<bool> DecideProposalAsync(string proposalId, string state, string decidedBy, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(proposalId);
        return this.WriteAsync(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, "UPDATE RuleProposals SET State = @state, DecidedAt = @at, DecidedBy = @by WHERE Id = @id AND State = 'pending';");
                cmd.Parameters.AddWithValue("@id", proposalId);
                cmd.Parameters.AddWithValue("@state", state);
                cmd.Parameters.AddWithValue("@by", decidedBy);
                cmd.Parameters.AddWithValue("@at", SqliteDateTimeText.Format(at));
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RuleProposal>> ListRejectedSinceAsync(DateTimeOffset since, CancellationToken cancellationToken) =>
        await this.ReadProposalsAsync(
            "State = 'rejected' AND DecidedAt >= @since ORDER BY DecidedAt DESC",
            cmd => cmd.Parameters.AddWithValue("@since", SqliteDateTimeText.Format(since)),
            cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ExpirePendingAsync(DateTimeOffset createdBefore, DateTimeOffset at, CancellationToken cancellationToken) =>
        this.WriteAsync<IReadOnlyList<string>>(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, """
                    UPDATE RuleProposals SET State = 'expired', DecidedAt = @at, DecidedBy = 'expiry'
                    WHERE State = 'pending' AND CreatedAt < @before
                    RETURNING Id;
                    """);
                cmd.Parameters.AddWithValue("@before", SqliteDateTimeText.Format(createdBefore));
                cmd.Parameters.AddWithValue("@at", SqliteDateTimeText.Format(at));
                var ids = new List<string>();
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    ids.Add(reader.GetString(0));
                }

                return ids;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task AddLessonsAsync(IReadOnlyList<RuleLesson> lessons, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lessons);
        return this.WriteAsync(
            async transaction =>
            {
                foreach (var lesson in lessons)
                {
                    await using var cmd = this.WriterCommand(transaction, $"INSERT INTO RuleLessons ({LessonColumns}) VALUES (@id, @run, @date, @kind, @target, @lesson, @refs, @created, NULL, @external);");
                    cmd.Parameters.AddWithValue("@external", lesson.External ? 1 : 0);
                    cmd.Parameters.AddWithValue("@id", lesson.Id);
                    cmd.Parameters.AddWithValue("@run", lesson.RunId);
                    cmd.Parameters.AddWithValue("@date", lesson.TargetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    cmd.Parameters.AddWithValue("@kind", lesson.Kind);
                    cmd.Parameters.AddWithValue("@target", lesson.Target);
                    cmd.Parameters.AddWithValue("@lesson", lesson.Text);
                    cmd.Parameters.AddWithValue("@refs", JsonSerializer.Serialize(lesson.Refs, ProposalJson));
                    cmd.Parameters.AddWithValue("@created", SqliteDateTimeText.Format(lesson.CreatedAt));
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                return true;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RuleLesson>> ListOpenLessonsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {LessonColumns} FROM RuleLessons WHERE ConsumedAt IS NULL ORDER BY CreatedAt, Id;";
        var lessons = new List<RuleLesson>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            lessons.Add(new RuleLesson
            {
                Id = reader.GetString(0),
                RunId = reader.GetString(1),
                TargetDate = DateOnly.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                Kind = reader.GetString(3),
                Target = reader.GetString(4),
                Text = reader.GetString(5),
                Refs = JsonSerializer.Deserialize<List<string>>(reader.GetString(6), ProposalJson) ?? [],
                CreatedAt = SqliteDateTimeText.Parse(reader.GetString(7)),
                ConsumedAt = reader.IsDBNull(8) ? null : SqliteDateTimeText.Parse(reader.GetString(8)),
                External = reader.GetInt32(9) != 0,
            });
        }

        return lessons;
    }

    /// <inheritdoc />
    public Task MarkLessonsConsumedAsync(IReadOnlyCollection<string> lessonIds, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lessonIds);
        return this.WriteAsync(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, "UPDATE RuleLessons SET ConsumedAt = @at WHERE Id IN (SELECT value FROM json_each(@ids));");
                cmd.Parameters.AddWithValue("@ids", JsonSerializer.Serialize(lessonIds, ProposalJson));
                cmd.Parameters.AddWithValue("@at", SqliteDateTimeText.Format(at));
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<int> PruneLessonsAsync(DateTimeOffset createdBefore, CancellationToken cancellationToken) =>
        this.WriteAsync(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, "DELETE FROM RuleLessons WHERE CreatedAt < @before;");
                cmd.Parameters.AddWithValue("@before", SqliteDateTimeText.Format(createdBefore));
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    private void InitializeRuleProposalSchema()
    {
        using var cmd = this.writer.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS RuleProposals (
                Id               TEXT PRIMARY KEY,
                RunId            TEXT NOT NULL,
                Target           TEXT NOT NULL,
                OpsJson          TEXT NOT NULL,
                Rationale        TEXT NOT NULL,
                EvidenceRefsJson TEXT NOT NULL,
                Risk             TEXT NOT NULL,
                FlagsJson        TEXT NOT NULL,
                BaseHash         TEXT NOT NULL,
                TextHash         TEXT NOT NULL,
                OpHashesJson     TEXT NOT NULL DEFAULT '[]',
                State            TEXT NOT NULL,
                CreatedAt        TEXT NOT NULL,
                DecidedAt        TEXT NULL,
                DecidedBy        TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_rule_proposals_state ON RuleProposals (State, CreatedAt);
            CREATE TABLE IF NOT EXISTS RuleLessons (
                Id         TEXT PRIMARY KEY,
                RunId      TEXT NOT NULL,
                TargetDate TEXT NOT NULL,
                Kind       TEXT NOT NULL,
                Target     TEXT NOT NULL,
                Lesson     TEXT NOT NULL,
                RefsJson   TEXT NOT NULL,
                CreatedAt  TEXT NOT NULL,
                ConsumedAt TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_rule_lessons_open ON RuleLessons (ConsumedAt, CreatedAt);
            """;
        cmd.ExecuteNonQuery();

        // Lessons stored before the column existed cannot be vouched for: default them to external.
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('RuleLessons') WHERE name = 'External';";
        if (Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            cmd.CommandText = "ALTER TABLE RuleLessons ADD COLUMN External INTEGER NOT NULL DEFAULT 1;";
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Inside the purge transaction: forget proposal/lesson text that cites erased messages or events.</summary>
    private async Task DeleteRuleRowsForPurgeAsync(SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using (var pending = this.WriterCommand(transaction, $"DELETE FROM RuleProposals WHERE State = 'pending' AND EXISTS (SELECT 1 FROM json_each(RuleProposals.EvidenceRefsJson) r WHERE {VanishedRefSql});"))
        {
            await pending.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var decided = this.WriterCommand(transaction, $"UPDATE RuleProposals SET Rationale = '', OpsJson = '[]' WHERE State <> 'pending' AND EXISTS (SELECT 1 FROM json_each(RuleProposals.EvidenceRefsJson) r WHERE {VanishedRefSql});"))
        {
            await decided.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var lessons = this.WriterCommand(transaction, $"DELETE FROM RuleLessons WHERE EXISTS (SELECT 1 FROM json_each(RuleLessons.RefsJson) r WHERE {VanishedRefSql});");
        await lessons.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<RuleProposal>> ReadProposalsAsync(string whereAndOrder, Action<SqliteCommand> bind, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {ProposalColumns} FROM RuleProposals WHERE {whereAndOrder};";
        bind(cmd);
        var proposals = new List<RuleProposal>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            proposals.Add(new RuleProposal
            {
                Id = reader.GetString(0),
                RunId = reader.GetString(1),
                Target = reader.GetString(2),
                Ops = JsonSerializer.Deserialize<List<LineOp>>(reader.GetString(3), ProposalJson) ?? [],
                Rationale = reader.GetString(4),
                EvidenceRefs = JsonSerializer.Deserialize<List<string>>(reader.GetString(5), ProposalJson) ?? [],
                Risk = reader.GetString(6),
                Factors = JsonSerializer.Deserialize<ProposalRiskFactors>(reader.GetString(7), ProposalJson) ?? new ProposalRiskFactors(true, true, true, true, true),
                BaseHash = reader.GetString(8),
                TextHash = reader.GetString(9),
                OpHashes = JsonSerializer.Deserialize<List<string>>(reader.GetString(10), ProposalJson) ?? [],
                State = reader.GetString(11),
                CreatedAt = SqliteDateTimeText.Parse(reader.GetString(12)),
                DecidedAt = reader.IsDBNull(13) ? null : SqliteDateTimeText.Parse(reader.GetString(13)),
                DecidedBy = reader.IsDBNull(14) ? null : reader.GetString(14),
            });
        }

        return proposals;
    }
}
