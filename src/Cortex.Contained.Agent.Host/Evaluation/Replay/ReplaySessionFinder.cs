using System.Globalization;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>A history-search hit, reduced to where and when.</summary>
public sealed record ReplayTopicHit(string ConversationId, DateTimeOffset From, DateTimeOffset To);

/// <summary>History search over the owner's messages (adapted from <c>HistoryRecallService.SearchAsync</c> at registration).</summary>
public delegate Task<IReadOnlyList<ReplayTopicHit>> ReplayTopicSearch(string topic, DateTimeOffset since, DateTimeOffset until, CancellationToken cancellationToken);

/// <summary>Finds candidate sessions for the owner to confirm: by date range and conversation, or by topic.</summary>
public sealed class ReplaySessionFinder
{
    /// <summary>How far around a topic hit the session is looked for.</summary>
    internal static readonly TimeSpan HitContext = TimeSpan.FromHours(12);

    private readonly ReplayCorpusReader corpus;
    private readonly ReplayTopicSearch search;
    private readonly Func<TimeSpan> gapSource;

    public ReplaySessionFinder(ReplayCorpusReader corpus, ReplayTopicSearch search, TimeSpan gap)
        : this(corpus, search, () => gap)
    {
    }

    /// <param name="gapSource">Read when a search runs, never at construction (the options may be invalid).</param>
    public ReplaySessionFinder(ReplayCorpusReader corpus, ReplayTopicSearch search, Func<TimeSpan> gapSource)
    {
        this.corpus = corpus;
        this.search = search;
        this.gapSource = gapSource;
    }

    public async Task<IReadOnlyList<ReplaySession>> FindAsync(IReadOnlyList<ReplaySessionQuery> queries, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(queries);
        var gap = this.gapSource();
        var found = new Dictionary<string, ReplaySession>(StringComparer.Ordinal);
        foreach (var query in queries)
        {
            if (query.Topic is null)
            {
                if (query.ConversationId is not null)
                {
                    var messages = await this.corpus.ReadAsync(query.ConversationId, query.From, query.To, cancellationToken).ConfigureAwait(false);
                    Add(found, Sessions(query.Type, messages, gap));
                }

                continue;
            }

            foreach (var hit in await this.search(query.Topic, query.From, query.To, cancellationToken).ConfigureAwait(false))
            {
                if (query.ConversationId is not null && !string.Equals(hit.ConversationId, query.ConversationId, StringComparison.Ordinal))
                {
                    continue;
                }

                var around = await this.corpus.ReadAsync(hit.ConversationId, hit.From - HitContext, hit.To + HitContext, cancellationToken).ConfigureAwait(false);
                Add(found, Sessions(query.Type, around, gap).Where(s => s.From <= hit.To && s.To >= hit.From));
            }
        }

        return [.. found.Values.OrderBy(s => s.From)];
    }

    /// <summary>Sessions of <paramref name="messages"/> that contain at least one owner message.</summary>
    public static IReadOnlyList<ReplaySession> Sessions(string type, IReadOnlyList<ReplayMessage> messages, TimeSpan gap) =>
        [.. SplitSessions(messages, gap).Where(g => g.Any(m => m.IsOwner)).Select(g => ToSession(type, g))];

    /// <summary>Consecutive runs of messages with no silence longer than <paramref name="gap"/>.</summary>
    public static IReadOnlyList<IReadOnlyList<ReplayMessage>> SplitSessions(IReadOnlyList<ReplayMessage> messages, TimeSpan gap)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var sessions = new List<IReadOnlyList<ReplayMessage>>();
        var current = new List<ReplayMessage>();
        foreach (var message in messages)
        {
            if (current.Count > 0 && message.Timestamp - current[^1].Timestamp > gap)
            {
                sessions.Add(current);
                current = [];
            }

            current.Add(message);
        }

        if (current.Count > 0)
        {
            sessions.Add(current);
        }

        return sessions;
    }

    private static void Add(Dictionary<string, ReplaySession> found, IEnumerable<ReplaySession> sessions)
    {
        foreach (var session in sessions)
        {
            found.TryAdd(session.Id, session);
        }
    }

    private static ReplaySession ToSession(string type, IReadOnlyList<ReplayMessage> group) => new(
        string.Create(CultureInfo.InvariantCulture, $"{group[0].ConversationId}:{group[0].Timestamp.UtcDateTime:yyyyMMdd'T'HHmm}"),
        type,
        group[0].ConversationId,
        group[0].ChannelId,
        group[0].Timestamp,
        group[^1].Timestamp,
        group.Count(m => m.IsOwner),
        group.Count);
}
