namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>Input of one state-snapshot build (one per tool round).</summary>
/// <param name="ConversationId">The session key.</param>
/// <param name="ChannelId">Canonical channel of the turn, or null.</param>
/// <param name="IsVoice">Whether the turn is spoken.</param>
/// <param name="Now">The instant the snapshot describes (its <c>as_of</c>).</param>
/// <param name="Clock">The owner's clock (zone for rendering).</param>
public sealed record StateContext(string ConversationId, string? ChannelId, bool IsVoice, DateTimeOffset Now, OwnerClock Clock);
