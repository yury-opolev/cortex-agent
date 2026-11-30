using System.Text.Json;
using System.Text.Json.Serialization;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>
/// <c>Outbox.ExtraJson</c>: only what the <c>Messages</c> payload row lacks (spec A2). Never holds
/// provider error text.
/// </summary>
public sealed record OutboxExtra
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    /// <summary>The payload's <c>Messages.MessageId</c> (Bridge message id).</summary>
    public string? MessageId { get; init; }

    /// <summary>Sent text when it differs from the stored payload text.</summary>
    public string? SendText { get; init; }

    /// <summary>Media attachments.</summary>
    public IReadOnlyList<MediaAttachment>? Attachments { get; init; }

    /// <summary>See <see cref="OutboundHints.IsThinking"/>.</summary>
    public bool IsThinking { get; init; }

    /// <summary>See <see cref="OutboundHints.Usage"/>.</summary>
    public TokenUsage? Usage { get; init; }

    /// <summary>See <see cref="OutboundHints.SequenceNumber"/>.</summary>
    public int SequenceNumber { get; init; }

    /// <summary>See <see cref="OutboundHints.IsVoice"/>.</summary>
    public bool IsVoice { get; init; }

    /// <summary>See <see cref="OutboundHints.InstructionText"/>.</summary>
    public string? InstructionText { get; init; }

    /// <summary>See <see cref="OutboundHints.ErrorCode"/>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>See <see cref="OutboundHints.Interrupted"/>.</summary>
    public bool Interrupted { get; init; }

    /// <summary>Sent as urgent (counted by the governance urgent quota).</summary>
    public bool Urgent { get; init; }

    /// <summary>Grounding labels computed at enqueue (<c>GroundingSpanCodec</c> JSON; offsets, kinds, statuses, ids — no values).</summary>
    public string? Grounding { get; init; }

    /// <summary>The extra payload of <paramref name="request"/>.</summary>
    public static OutboxExtra From(OutboundRequest request, string messageId)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new OutboxExtra
        {
            MessageId = messageId,
            SendText = request.PersistText is { } stored && !string.Equals(stored, request.Text, StringComparison.Ordinal) ? request.Text : null,
            Attachments = request.Attachments,
            IsThinking = request.Hints.IsThinking,
            Usage = request.Hints.Usage,
            SequenceNumber = request.Hints.SequenceNumber,
            IsVoice = request.Hints.IsVoice,
            InstructionText = request.Hints.InstructionText,
            ErrorCode = request.Hints.ErrorCode,
            Interrupted = request.Hints.Interrupted,
            Urgent = request.Urgent,
        };
    }

    /// <summary>Serializes for the <c>ExtraJson</c> column.</summary>
    public string Serialize() => JsonSerializer.Serialize(this, Json);

    /// <summary>Reads an <c>ExtraJson</c> value (empty extra for null/empty).</summary>
    public static OutboxExtra Deserialize(string? json)
        => string.IsNullOrEmpty(json) ? new OutboxExtra() : JsonSerializer.Deserialize<OutboxExtra>(json, Json) ?? new OutboxExtra();
}
