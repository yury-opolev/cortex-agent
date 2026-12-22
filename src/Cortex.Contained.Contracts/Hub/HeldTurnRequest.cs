namespace Cortex.Contained.Contracts.Hub;

/// <summary>
/// Gated preemption of a voice turn (Bridge → Agent, on <see cref="HubInboundMessage.Held"/>). The voice
/// engine offers the owner's turn before it is decided: <see cref="HeldTurnAction.Hold"/> lets the agent
/// start the turn's first LLM call while running no tool and keeping nothing; <see cref="HeldTurnAction.Release"/>
/// is the decided turn (a normal message that reuses that call when nothing changed meanwhile);
/// <see cref="HeldTurnAction.Discard"/> withdraws it. The Bridge carries it from the channel in the
/// message's properties (<see cref="TurnIdProperty"/>, <see cref="ActionProperty"/>).
/// </summary>
public sealed record HeldTurnRequest
{
    /// <summary>Channel message property with the held turn's id.</summary>
    public const string TurnIdProperty = "voiceHeld";

    /// <summary>Channel message property with the action: <c>hold</c>, <c>release</c> or <c>discard</c>.</summary>
    public const string ActionProperty = "voiceHeldAction";

    /// <summary>The voice engine's id of the turn (the same for its hold, release and discard).</summary>
    public required string TurnId { get; init; }

    public required HeldTurnAction Action { get; init; }

    /// <summary>The request carried in a channel message's properties, or null when it carries none.</summary>
    public static HeldTurnRequest? FromProperties(IReadOnlyDictionary<string, string>? properties)
    {
        if (properties is null
            || !properties.TryGetValue(TurnIdProperty, out var turnId)
            || !properties.TryGetValue(ActionProperty, out var action)
            || !Enum.TryParse<HeldTurnAction>(action, ignoreCase: true, out var parsed))
        {
            return null;
        }

        return new HeldTurnRequest { TurnId = turnId, Action = parsed };
    }
}

/// <summary>What a <see cref="HeldTurnRequest"/> asks of the agent.</summary>
public enum HeldTurnAction
{
    /// <summary>The turn may be over: think, but run no tool and keep nothing.</summary>
    Hold,

    /// <summary>The turn is decided: process it as a normal message.</summary>
    Release,

    /// <summary>The turn was not over: forget it.</summary>
    Discard,
}
