using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>One completed turn in a private channel: the owner's message (null for a proactive delivery) and Emma's replies.</summary>
public sealed record ReplayExchange(string ConversationId, string ChannelId, DateTimeOffset CompletedAt, ReplayMessage? Owner, IReadOnlyList<ReplayMessage> Replies)
{
    public IReadOnlyList<ReplayMessage> Messages => this.Owner is null ? this.Replies : [this.Owner, .. this.Replies];

    public IReadOnlyList<string> Refs => [.. this.Messages.Select(m => m.Ref)];
}

/// <summary>Builds exchanges from stored messages: private channels only (never <c>discord-guild</c>), ordered by completion.</summary>
public static class ReplayExchangeBuilder
{
    public static IReadOnlyList<ReplayExchange> Build(IEnumerable<ReplayMessage> messages, IReadOnlyCollection<string> privateChannels)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(privateChannels);
        var exchanges = new List<ReplayExchange>();
        foreach (var conversation in messages.Where(m => privateChannels.Contains(m.ChannelId)).GroupBy(m => m.ConversationId, StringComparer.Ordinal))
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
                exchanges.Add(new ReplayExchange(conversation.Key, first.ChannelId, completed, owner, [.. replies]));
                owner = null;
                replies = [];
            }
        }

        return [.. exchanges.OrderBy(e => e.CompletedAt)];
    }
}
