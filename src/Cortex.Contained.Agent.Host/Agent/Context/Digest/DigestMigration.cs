using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Agent.Context.Digest;

/// <summary>
/// One-time import (gated by <c>Meta.DigestMigrationV1</c>) of pre-upgrade sessions whose history
/// starts with a <see cref="LlmMessageType.CompactionSummary"/> message: the summary becomes digest
/// version 1 (<see cref="DigestSources.Migration"/>) and leaves the history. The next merge rewrites it
/// into the five-section shape. A transfer seed restored from an old snapshot is imported the same way.
/// </summary>
public sealed partial class DigestMigration
{
    /// <summary>The <c>Meta</c> flag set after the first completed run.</summary>
    internal const string FlagKey = "DigestMigrationV1";

    private static readonly Tools.ChannelConversationResolver ConversationResolver = new();

    private readonly IConversationDigestStore digests;
    private readonly IStorageState? storage;
    private readonly TimeProvider time;
    private readonly ILogger<DigestMigration> logger;

    /// <summary>Creates the migration; with <paramref name="storage"/> it first waits for the store to open.</summary>
    public DigestMigration(IConversationDigestStore digests, IStorageState? storage, TimeProvider time, ILogger<DigestMigration> logger)
    {
        this.digests = digests;
        this.storage = storage;
        this.time = time;
        this.logger = logger;
    }

    /// <summary>Imports legacy summaries from <paramref name="sessions"/>; returns how many were migrated.</summary>
    public async Task<int> RunAsync(IEnumerable<AgentSession> sessions, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (this.storage is not null)
        {
            await this.storage.WhenOpenAsync(cancellationToken).ConfigureAwait(false);
        }

        if (await this.digests.IsMetaFlagSetAsync(FlagKey, cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        var migrated = 0;
        foreach (var session in sessions)
        {
            if (session.IsGenerating)
            {
                continue;
            }

            var history = session.GetHistory();
            var index = IndexOfFirstNonSystem(history);
            if (index < 0
                || history[index].MessageType != LlmMessageType.CompactionSummary
                || await this.digests.GetDigestAsync(session.ConversationId, cancellationToken).ConfigureAwait(false) is not null)
            {
                continue;
            }

            var legacy = history[index];
            var now = this.time.GetUtcNow();

            // Messages after the summary were never summarised: the digest ends just before the first dated one.
            var firstAfter = history.Skip(index + 1).Where(m => m.Timestamp != default).Select(m => (DateTimeOffset?)m.Timestamp).Min();
            var digest = new ConversationDigest
            {
                ConversationId = session.ConversationId,
                ChannelId = ConversationResolver.ParseConversationId(session.ConversationId).ChannelId,
                Version = 1,
                Content = UnwrapLegacySummary(legacy.Content ?? string.Empty),
                CoversFromTs = null,
                CoversThroughTs = firstAfter is { } first ? first - TimeSpan.FromMilliseconds(1) : now,
                MessageCount = 0,
                Source = DigestSources.Migration,
                UpdatedAt = now,
            };
            if (!await this.digests.TryWriteDigestAsync(digest, 0, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            // Atomic under the history lock: live turns may have added messages since the snapshot.
            session.RemoveHistoryMessage(legacy);

            migrated++;
        }

        await this.digests.SetMetaFlagAsync(FlagKey, cancellationToken).ConfigureAwait(false);
        this.LogDigestMigrated(migrated);
        return migrated;
    }

    /// <summary>
    /// Strips the old summary continuation envelope ("… Summary:\n" … "\n\nContinue …") and keeps
    /// the summary sections as they are. Text without the envelope (a transfer seed) is returned trimmed.
    /// </summary>
    internal static string UnwrapLegacySummary(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        const string Marker = "Summary:\n";
        var normalized = text.ReplaceLineEndings("\n");
        var start = normalized.IndexOf(Marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return normalized.Trim();
        }

        var body = normalized[(start + Marker.Length)..];
        var end = body.LastIndexOf("\n\nContinue ", StringComparison.Ordinal);
        return (end >= 0 ? body[..end] : body).Trim();
    }

    private static int IndexOfFirstNonSystem(IReadOnlyList<LlmMessage> history)
    {
        for (var i = 0; i < history.Count; i++)
        {
            if (history[i].Role != "system")
            {
                return i;
            }
        }

        return -1;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[digest] migration imported {Count} legacy compaction summaries")]
    private partial void LogDigestMigrated(int count);
}
