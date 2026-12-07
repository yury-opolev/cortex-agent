using System.Globalization;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>Kinds of replayed sessions (the report breaks results down by them).</summary>
public static class ReplaySessionTypes
{
    public const string Gym = "gym";
    public const string AiTopics = "ai-topics";
    public const string Hardware = "hardware";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All = [Gym, AiTopics, Hardware, Other];
}

/// <summary>How the owner asks for sessions: a date range in a conversation, optionally narrowed by a topic (history search).</summary>
/// <param name="ConversationId">The stored channel key (<c>discord-voice</c>, <c>discord-dm</c>, …); null = any (topic queries only).</param>
public sealed record ReplaySessionQuery(string Type, string? ConversationId, DateTimeOffset From, DateTimeOffset To, string? Topic);

/// <summary>A selected session (ids, times and counts only).</summary>
public sealed record ReplaySession(string Id, string Type, string ConversationId, string ChannelId, DateTimeOffset From, DateTimeOffset To, int OwnerMessages, int Messages);

/// <summary>One stored message as the replay sees it.</summary>
public sealed record ReplayMessage(long Id, string ConversationId, string ChannelId, string Role, string Content, DateTimeOffset Timestamp, MessageCategory Category, string? ToolCalls)
{
    /// <summary>The <c>msg:</c> reference working memory cites.</summary>
    public string Ref => "msg:" + this.Id.ToString(CultureInfo.InvariantCulture);

    /// <summary>The owner's own words (external inbound text is a user row but not the owner's).</summary>
    public bool IsOwner => this.Role == "user" && this.Category == MessageCategory.Normal;

    public LlmMessage ToLlm() => new()
    {
        Role = this.Role,
        Content = this.Content,
        Timestamp = this.Timestamp,
        MessageType = this.Category == MessageCategory.Proactive ? LlmMessageType.Proactive : LlmMessageType.Normal,
    };
}

/// <summary>One owner message of a selected session, with what really happened around it.</summary>
/// <param name="RecentContext">The last messages before the point, rendered for the judges (the context the owner had).</param>
public sealed record DecisionPoint(
    string Id,
    string SessionId,
    string SessionType,
    string ConversationId,
    string ChannelId,
    long MessageId,
    DateTimeOffset At,
    bool AfterPause,
    string OwnerMessage,
    string? NextOwnerMessage,
    string? RealReply,
    string RecentContext);

/// <summary>Reads the owner's history from <c>messages.db</c> (inside the agent, where the storage key lives).</summary>
public sealed class ReplayCorpusReader
{
    internal const int PageSize = 500;
    private static readonly ChannelConversationResolver Resolver = new();
    /// <summary>Rows read per event query (newest first): far more than any session needs.</summary>
    internal const int EventLimit = 50_000;

    private static readonly string[] EventTypesRead = [EventTypes.ToolResult, EventTypes.DeliveryAttempted, EventTypes.MessageSent, EventTypes.InternalNote];
    private readonly IMessageStore store;
    private readonly IEventQuery? events;

    /// <param name="events">The event log, for the tool-result and delivery lines of the working-memory input and the origin of proactive rows; null = none (message lines only).</param>
    public ReplayCorpusReader(IMessageStore store, IEventQuery? events = null)
    {
        this.store = store;
        this.events = events;
    }

    /// <summary>The events working-memory input needs in [<paramref name="from"/>, <paramref name="to"/>) (tool results, deliveries, message origins), or null without an event log.</summary>
    public async Task<IReadOnlyList<EventRecord>?> ReadPrivateEventsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
        this.events is null ? null : await this.events.ListByTypesAsync(EventTypesRead, from, to, EventLimit, cancellationToken).ConfigureAwait(false);

    /// <summary>The canonical channel of a stored conversation key (<c>discord-voice-default</c> → <c>discord-voice</c>).</summary>
    public static string CanonicalChannel(string conversationId) => Resolver.ParseConversationId(conversationId).ChannelId;

    /// <summary>
    /// The key the messages of <paramref name="conversationId"/> are stored under. Rows are stored by channel, so a
    /// voice conversation id (<c>discord-voice-default</c>) is an alias of <c>discord-voice</c>; other ids are unchanged.
    /// </summary>
    public static string StoredConversation(string conversationId) => CanonicalChannel(conversationId);

    /// <summary>Messages of <paramref name="conversationId"/> in [<paramref name="from"/>, <paramref name="to"/>), oldest first.</summary>
    public async Task<IReadOnlyList<ReplayMessage>> ReadAsync(string conversationId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conversationId);
        var rows = new List<MessageRecord>();
        long? beforeId = null;
        while (true)
        {
            var page = await this.store.GetMessagesAsync(conversationId, PageSize, beforeId is null ? to : null, beforeId, MessageVisibility.All, from, cancellationToken).ConfigureAwait(false);
            rows.AddRange(page);
            if (page.Count < PageSize)
            {
                break;
            }

            beforeId = page[0].Id;
        }

        var channel = CanonicalChannel(conversationId);
        return
        [
            .. rows.Where(r => r.Timestamp >= from && r.Timestamp < to && Keep(r))
                .OrderBy(r => r.Timestamp).ThenBy(r => r.Id)
                .Select(r => new ReplayMessage(r.Id, conversationId, channel, r.Role, r.Content, r.Timestamp, r.Category, r.ToolCalls)),
        ];
    }

    /// <summary>Messages of every private conversation in the range, oldest first (working-memory input; never a guild).</summary>
    public async Task<IReadOnlyList<ReplayMessage>> ReadPrivateAsync(DateTimeOffset from, DateTimeOffset to, IReadOnlyCollection<string> privateChannels, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(privateChannels);
        var summaries = await this.store.GetChannelSummariesAsync(cancellationToken).ConfigureAwait(false);
        var all = new List<ReplayMessage>();
        foreach (var summary in summaries.Where(s => privateChannels.Contains(CanonicalChannel(s.ChannelId))))
        {
            all.AddRange(await this.ReadAsync(summary.ChannelId, from, to, cancellationToken).ConfigureAwait(false));
        }

        return [.. all.OrderBy(m => m.Timestamp).ThenBy(m => m.Id)];
    }

    // What the model saw: owner and Emma text, proactive deliveries and external inbound text; never system notes,
    // undelivered or deferred sends, transfer markers or tool rows.
    private static bool Keep(MessageRecord row) =>
        row.Role is "user" or "assistant"
        && row.Category is MessageCategory.Normal or MessageCategory.Proactive or MessageCategory.External;
}
