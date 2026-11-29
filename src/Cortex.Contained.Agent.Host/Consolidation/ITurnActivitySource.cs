namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>What the runtime is doing right now (implemented by <c>AgentRuntime</c>; read by <see cref="AgentActivity"/>).</summary>
public interface ITurnActivitySource
{
    /// <summary>Messages being processed (owner turns, scheduled tasks, timers, completions).</summary>
    int TurnsInFlight { get; }

    /// <summary>Messages waiting in session queues.</summary>
    int PendingMessages { get; }

    /// <summary>Last history change of a voice conversation, or null.</summary>
    DateTimeOffset? LastVoiceActivityAt { get; }

    /// <summary>Registers the callback invoked whenever a message is dispatched to a session (replaces any previous one).</summary>
    void SetMessageArrivedCallback(Action callback);
}
