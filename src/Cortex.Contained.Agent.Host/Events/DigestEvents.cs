using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Events;

/// <summary>The content-free <c>digest_updated</c> event written in the digest's write transaction.</summary>
public static class DigestEvents
{
    /// <summary>The event for <paramref name="digest"/> (never its text).</summary>
    public static EventDraft Updated(ConversationDigest digest)
    {
        ArgumentNullException.ThrowIfNull(digest);
        return new EventDraft(EventTypes.DigestUpdated, AuthorKinds.System)
        {
            ChannelId = digest.ChannelId,
            Ts = digest.UpdatedAt,
            Payload = new JsonObject
            {
                ["conversationId"] = digest.ConversationId,
                ["version"] = digest.Version,
                ["chars"] = digest.Content.Length,
                ["sha256"] = EventHashing.Sha256Hex(digest.Content),
                ["coversFrom"] = digest.CoversFromTs is { } from ? SqliteDateTimeText.Format(from) : null,
                ["coversThrough"] = SqliteDateTimeText.Format(digest.CoversThroughTs),
                ["messageCount"] = digest.MessageCount,
                ["gaps"] = digest.Gaps.Count,
                ["source"] = digest.Source,
            },
        };
    }
}
