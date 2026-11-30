using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>One reviewer input: transcript lines and the references they may cite.</summary>
/// <param name="Index">0-based chunk index within the day.</param>
/// <param name="Text">Lines, each ending with <c>\n</c>.</param>
/// <param name="Refs"><c>ev_…</c> and <c>msg:…</c> references of the lines.</param>
/// <param name="HasNonOwnerContent">Some line is a non-owner message (assistant text may echo tool or web content).</param>
public sealed record ReviewChunk(int Index, string Text, IReadOnlyList<string> Refs, bool HasNonOwnerContent = false);

/// <summary>
/// Builds the reviewer transcript of one day (spec §2.7): content-free signal lines first, then one line per owner or
/// assistant message (<c>[msg:id owner|assistant channel HH:mm] text</c>, owner-local time, single line, at most 1,500
/// characters, closing tags neutralised), split into chunks of at most 12,000 characters.
/// </summary>
public static class ReviewTranscript
{
    /// <summary>Largest chunk.</summary>
    public const int MaxChunkChars = 12_000;

    internal const int MaxMessageChars = 1_500;

    private static readonly string[] SignalKeys = ["outcome", "reason", "kind", "keyType"];

    /// <summary>The chunks of a day (empty when there is nothing to review).</summary>
    public static IReadOnlyList<ReviewChunk> Build(IReadOnlyList<MessageRecord> messages, IReadOnlyList<EventRecord> signals, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(signals);
        ArgumentNullException.ThrowIfNull(zone);

        var lines = new List<(string Text, string Ref, bool NonOwner)>();
        lines.AddRange(signals.OrderBy(s => s.Ts).Select(s => (SignalLine(s, zone), s.Id, false)));
        lines.AddRange(messages.Select(m => (MessageLine(m, zone), MemorySources.Message(m.Id), !IsOwner(m))));

        var chunks = new List<ReviewChunk>();
        var builder = new StringBuilder();
        var refs = new List<string>();
        var nonOwner = false;
        foreach (var (text, reference, isNonOwner) in lines)
        {
            if (builder.Length > 0 && builder.Length + text.Length + 1 > MaxChunkChars)
            {
                chunks.Add(new ReviewChunk(chunks.Count, builder.ToString(), refs, nonOwner));
                builder.Clear();
                refs = [];
                nonOwner = false;
            }

            builder.Append(text).Append('\n');
            refs.Add(reference);
            nonOwner |= isNonOwner;
        }

        if (builder.Length > 0)
        {
            chunks.Add(new ReviewChunk(chunks.Count, builder.ToString(), refs, nonOwner));
        }

        return chunks;
    }

    private static bool IsOwner(MessageRecord message) =>
        string.Equals(message.Role, "user", StringComparison.Ordinal) && message.Category != Contracts.Hub.MessageCategory.External;

    private static string MessageLine(MessageRecord message, TimeZoneInfo zone)
    {
        var who = IsOwner(message) ? "owner" : string.Equals(message.Role, "user", StringComparison.Ordinal) ? "external" : "assistant";
        var content = message.Content.Replace('\r', ' ').Replace('\n', ' ').Replace("</", "<\\/", StringComparison.Ordinal);
        if (content.Length > MaxMessageChars)
        {
            content = string.Concat(content.AsSpan(0, MaxMessageChars), "…");
        }

        var local = TimeZoneInfo.ConvertTime(message.Timestamp, zone);
        return string.Create(CultureInfo.InvariantCulture, $"[{MemorySources.Message(message.Id)} {who} {message.ChannelId} {local:HH:mm}] {content}");
    }

    private static string SignalLine(EventRecord signal, TimeZoneInfo zone)
    {
        var details = string.Join(
            " ",
            SignalKeys
                .Where(key => signal.Payload[key] is not null)
                .Select(key => key + "=" + PayloadText(signal.Payload[key]!)));
        if (signal.Type == EventTypes.DeliveryAttempted && GroundingSpanCodec.Decode(signal.Payload["grounding"]) is { } grounding)
        {
            // Counts only: the values themselves are in the message lines (or erased with them).
            var author = signal.AuthorId is null ? signal.AuthorKind : signal.AuthorKind + "/" + signal.AuthorId;
            details = string.Create(CultureInfo.InvariantCulture, $"{details} author={author} grounded={grounding.Grounded} owner={grounding.Owner} not_found={grounding.Ungrounded}").TrimStart();
        }

        var local = TimeZoneInfo.ConvertTime(signal.Ts, zone);
        return string.Create(CultureInfo.InvariantCulture, $"[{signal.Id} signal {signal.Type} {local:HH:mm}] {details}");
    }

    private static string PayloadText(JsonNode node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node.ToJsonString();
}
