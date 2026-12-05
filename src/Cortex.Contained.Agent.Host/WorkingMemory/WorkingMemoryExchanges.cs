using System.Globalization;
using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>
/// Builds the reflector's input: owner messages whole, Emma's replies and coding-agent (external) messages whole unless over <see cref="MaxAssistantChars"/>,
/// tool results and deliveries as content-free one-line digests with their <c>ev_</c> id; one line each, time order.
/// </summary>
public static class WorkingMemoryExchanges
{
    /// <summary>Longer assistant text is shortened to this plus a note.</summary>
    public const int MaxAssistantChars = 4_000;

    /// <summary>Input budget of one reflector call (the newest exchanges are kept).</summary>
    public const int MaxInputChars = 60_000;

    /// <summary>The exchanges of <paramref name="messages"/> and <paramref name="events"/>, oldest first.</summary>
    public static IReadOnlyList<WorkingMemoryExchange> From(IReadOnlyList<MessageRecord> messages, IReadOnlyList<EventRecord> events, IReadOnlySet<long>? unverifiedMessageIds = null)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(events);
        var result = new List<WorkingMemoryExchange>(messages.Count + events.Count);
        result.AddRange(messages.Select(m => FromMessage(m, unverifiedMessageIds?.Contains(m.Id) == true)));
        foreach (var record in events)
        {
            if (FromEvent(record) is { } exchange)
            {
                result.Add(exchange);
            }
        }

        return [.. result.OrderBy(e => e.At)];
    }

    /// <summary><c>[msg:7 owner discord-dm 14:39] text</c> (owner-local time).</summary>
    public static string FormatLine(WorkingMemoryExchange exchange, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        return string.Create(CultureInfo.InvariantCulture, $"[{exchange.Ref} {KindLabel(exchange.Kind)} {exchange.ChannelId} {StateTime.Clock(exchange.At, now, zone)}] {exchange.Text}");
    }

    /// <summary>The newest exchanges whose lines fit <paramref name="maxChars"/> (at least one), and how many older ones were left out.</summary>
    public static (IReadOnlyList<WorkingMemoryExchange> Kept, int Omitted) FitNewest(IReadOnlyList<WorkingMemoryExchange> exchanges, DateTimeOffset now, TimeZoneInfo zone, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(exchanges);
        var total = 0;
        var start = exchanges.Count;
        for (var i = exchanges.Count - 1; i >= 0; i--)
        {
            var length = FormatLine(exchanges[i], now, zone).Length + 1;
            if (start < exchanges.Count && total + length > maxChars)
            {
                break;
            }

            total += length;
            start = i;
        }

        return ([.. exchanges.Skip(start)], start);
    }

    private static string KindLabel(WorkingMemoryExchangeKind kind) => kind switch
    {
        WorkingMemoryExchangeKind.Owner => "owner",
        WorkingMemoryExchangeKind.Assistant => "assistant",
        WorkingMemoryExchangeKind.External => "external",
        WorkingMemoryExchangeKind.Tool => "tool",
        _ => "delivery",
    };

    private static WorkingMemoryExchange FromMessage(MessageRecord message, bool unverified)
    {
        var kind = string.Equals(message.Role, "assistant", StringComparison.Ordinal)
            ? unverified ? WorkingMemoryExchangeKind.External : WorkingMemoryExchangeKind.Assistant
            : message.Category == MessageCategory.External ? WorkingMemoryExchangeKind.External : WorkingMemoryExchangeKind.Owner;
        var text = OneLine(message.Content);
        if (kind is WorkingMemoryExchangeKind.Assistant or WorkingMemoryExchangeKind.External && text.Length > MaxAssistantChars)
        {
            var label = kind == WorkingMemoryExchangeKind.Assistant ? "reply" : "message";
            text = string.Concat(
                text.AsSpan(0, MaxAssistantChars),
                string.Create(CultureInfo.InvariantCulture, $" … [{label} shortened: {text.Length - MaxAssistantChars} more characters]"));
        }

        return new WorkingMemoryExchange(MemorySources.Message(message.Id), kind, message.ChannelId, message.Timestamp, text);
    }

    private static WorkingMemoryExchange? FromEvent(EventRecord record)
    {
        if (record.ChannelId is null)
        {
            return null;
        }

        if (string.Equals(record.Type, EventTypes.ToolResult, StringComparison.Ordinal))
        {
            var tool = record.Payload["tool"] is JsonValue name && name.TryGetValue<string>(out var toolName) ? toolName : "tool";
            var ok = record.Payload["ok"] is JsonValue okValue && okValue.TryGetValue<bool>(out var success) && success;
            return new WorkingMemoryExchange(record.Id, WorkingMemoryExchangeKind.Tool, record.ChannelId, record.Ts, PromptText.Flatten(tool) + (ok ? " ok" : " failed"));
        }

        if (string.Equals(record.Type, EventTypes.DeliveryAttempted, StringComparison.Ordinal))
        {
            var author = record.AuthorId is null ? record.AuthorKind : record.AuthorKind + " " + PromptText.Flatten(record.AuthorId);
            return new WorkingMemoryExchange(record.Id, WorkingMemoryExchangeKind.Delivery, record.ChannelId, record.Ts, "by " + author);
        }

        return null;
    }

    // One line, fence-safe, and without anything that reads like another exchange header: a "[msg:" / "[ev_" inside the text
    // (or a leading "[") is escaped, so quoted content cannot spoof a line the model might cite as an owner message.
    private static string OneLine(string content)
    {
        var text = content.ReplaceLineEndings(" ").Replace('\t', ' ').Replace("</", "<\\/", StringComparison.Ordinal).Trim();
        text = text.Replace("[msg:", "\\[msg:", StringComparison.Ordinal).Replace("[ev_", "\\[ev_", StringComparison.Ordinal);
        return text.StartsWith('[') ? "\\" + text : text;
    }
}
