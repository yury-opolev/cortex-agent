using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>One completed turn in a private channel: the owner's message (null for a proactive delivery) and Emma's replies.</summary>
public sealed record ReplayExchange(string ConversationId, string ChannelId, DateTimeOffset CompletedAt, ReplayMessage? Owner, IReadOnlyList<ReplayMessage> Replies)
{
    public IReadOnlyList<ReplayMessage> Messages => this.Owner is null ? this.Replies : [this.Owner, .. this.Replies];

    public IReadOnlyList<string> Refs => [.. this.Messages.Select(m => m.Ref)];

    /// <summary>The tool-result and first delivery events of this turn (the live reflector reads them as content-free lines); empty when the replay has no event log.</summary>
    public IReadOnlyList<EventRecord> Events { get; init; } = [];

    /// <summary>Proactive rows with no recorded origin run: read as external text, not as Emma's own words (like live).</summary>
    public IReadOnlyList<long> UnverifiedIds { get; init; } = [];
}

/// <summary>
/// Builds exchanges from stored messages: private channels only (never <c>discord-guild</c>), ordered by completion.
/// With the event log's rows (<paramref name="events"/>, null = none available) it reads like the live update: a
/// proactive row or reply whose recorded origin run is outside the private channels is left out, one with no recorded origin is
/// unverified (external text), and each tool-result / first delivery event of a private channel is attached to the next
/// exchange of that channel to complete — so nothing after a batch's completion can reach it.
/// </summary>
public static class ReplayExchangeBuilder
{
    public static IReadOnlyList<ReplayExchange> Build(IEnumerable<ReplayMessage> messages, IReadOnlyCollection<string> privateChannels, IReadOnlyList<EventRecord>? events = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(privateChannels);
        var origins = Origins(events);
        var unverified = new HashSet<long>();
        var exchanges = new List<ReplayExchange>();
        var candidates = messages.Where(m => privateChannels.Contains(m.ChannelId) && Eligible(m, origins, privateChannels, unverified));
        foreach (var conversation in candidates.GroupBy(m => m.ConversationId, StringComparer.Ordinal))
        {
            ReplayMessage? owner = null;
            var replies = new List<ReplayMessage>();
            foreach (var message in conversation.OrderBy(m => m.Timestamp).ThenBy(m => m.Id))
            {
                if (message.Role == "user")
                {
                    Flush();
                    owner = message;
                }
                else if (message.Category == MessageCategory.Proactive)
                {
                    // A proactive delivery is not part of the preceding turn: its own owner-less exchange.
                    Flush();
                    replies.Add(message);
                    Flush();
                }
                else
                {
                    replies.Add(message);
                }
            }

            Flush();

            void Flush()
            {
                if (owner is null && replies.Count == 0)
                {
                    return;
                }

                var first = owner ?? replies[0];
                var completed = replies.Count > 0 ? replies[^1].Timestamp : first.Timestamp;
                exchanges.Add(new ReplayExchange(conversation.Key, first.ChannelId, completed, owner, [.. replies]) { UnverifiedIds = [.. replies.Where(r => unverified.Contains(r.Id)).Select(r => r.Id)] });
                owner = null;
                replies = [];
            }
        }

        var ordered = exchanges.OrderBy(e => e.CompletedAt).ToList();
        return events is null ? ordered : Attach(ordered, events, privateChannels);
    }

    // The first recorded origin of a stored row (message_sent / internal_note payload), by row id.
    private static Dictionary<long, string?>? Origins(IReadOnlyList<EventRecord>? events) =>
        events?.Where(e => e.MessageRowId is not null && e.Type is EventTypes.MessageSent or EventTypes.InternalNote)
            .OrderBy(e => e.Seq)
            .GroupBy(e => e.MessageRowId!.Value)
            .ToDictionary(g => g.Key, g => g.First().Payload["origin"] is JsonValue origin && origin.TryGetValue<string>(out var channel) ? channel : null);

    private static bool Eligible(ReplayMessage message, Dictionary<long, string?>? origins, IReadOnlyCollection<string> privateChannels, HashSet<long> unverified)
    {
        if (origins is null)
        {
            return true;
        }

        var origin = origins.GetValueOrDefault(message.Id);
        if (message.Category == MessageCategory.Proactive)
        {
            if (origin is null)
            {
                unverified.Add(message.Id);
                return true;
            }

            return privateChannels.Contains(origin);
        }

        // Like live: a reply of a run that started outside the private channels (a guild-started subagent re-pointed to a
        // private conversation) is left out; a reply with no recorded origin is an ordinary reply.
        return message.Role != "assistant" || message.Category != MessageCategory.Normal || origin is null || privateChannels.Contains(origin);
    }

    private static List<ReplayExchange> Attach(List<ReplayExchange> exchanges, IReadOnlyList<EventRecord> events, IReadOnlyCollection<string> privateChannels)
    {
        var attached = exchanges.ToDictionary(e => e, _ => new List<EventRecord>());
        foreach (var record in events.Where(e => IsLine(e) && e.ChannelId is not null && privateChannels.Contains(e.ChannelId)).OrderBy(e => e.Ts).ThenBy(e => e.Seq))
        {
            var target = exchanges.FirstOrDefault(x => x.ChannelId == record.ChannelId && x.CompletedAt >= record.Ts);
            if (target is not null)
            {
                attached[target].Add(record);
            }
        }

        return [.. exchanges.Select(e => e with { Events = attached[e] })];
    }

    // The two event types the live reflector reads; only the first delivery attempt of a send.
    private static bool IsLine(EventRecord record) =>
        record.Type == EventTypes.ToolResult
        || (record.Type == EventTypes.DeliveryAttempted && (record.Payload["attempt"] is not JsonValue attempt || !attempt.TryGetValue<int>(out var n) || n == 1));
}
