namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>What the engine does with the agent's generation when the user interrupts the turn.</summary>
internal enum InterruptAction
{
    /// <summary>The interruption is for another turn: nothing to do.</summary>
    Stale,

    /// <summary>The agent already finished: only record what was heard.</summary>
    None,

    /// <summary>Cancel the generation.</summary>
    Abort,

    /// <summary>A tool is running: let the generation finish, but drop its remaining output.</summary>
    Discard,
}

/// <summary>
/// The engine's view of the current turn and the agent's output for it, behind one lock: the agent
/// streams on the hub dispatcher's thread while the dialog loop handles turns and interruptions, so
/// the interrupt decision and the discard latch must change together. A generation interrupted during
/// a tool round runs on and its output is discarded until its completion (<see cref="OnDone"/>); the
/// agent always completes a voice reply that spoke a pre-tool segment (an empty final completion), and
/// <see cref="DiscardLimit"/> bounds the latch if that completion is lost (a hub drop).
/// </summary>
internal sealed class DialogTurnState
{
    internal static readonly TimeSpan DiscardLimit = TimeSpan.FromSeconds(60);

    private readonly TimeProvider time;
    private readonly Lock gate = new();
    private string? turnId;
    private bool toolRound;
    private bool agentDone;
    private DateTimeOffset? discardingSince;

    public DialogTurnState(TimeProvider time)
    {
        this.time = time;
    }

    public string? CurrentTurnId
    {
        get
        {
            lock (this.gate)
            {
                return this.turnId;
            }
        }
    }

    public void Begin(string id)
    {
        lock (this.gate)
        {
            this.turnId = id;
            this.toolRound = false;
            this.agentDone = false;
        }
    }

    /// <summary>The turn the agent's text belongs to, or null (no turn, or the output is discarded).</summary>
    public string? OnText()
    {
        lock (this.gate)
        {
            var id = this.Receiving();
            if (id is not null)
            {
                this.toolRound = false;
            }

            return id;
        }
    }

    /// <summary>The turn whose tool round started, or null.</summary>
    public string? OnSegmentEnd()
    {
        lock (this.gate)
        {
            var id = this.Receiving();
            if (id is not null)
            {
                this.toolRound = true;
            }

            return id;
        }
    }

    /// <summary>The turn the agent finished, or null; a completion ends the discarding.</summary>
    public string? OnDone()
    {
        lock (this.gate)
        {
            if (this.discardingSince is not null)
            {
                this.discardingSince = null;
                return null;
            }

            if (this.turnId is not null)
            {
                this.agentDone = true;
            }

            return this.turnId;
        }
    }

    public InterruptAction Interrupt(string id)
    {
        lock (this.gate)
        {
            if (id != this.turnId)
            {
                return InterruptAction.Stale;
            }

            this.turnId = null;
            if (this.agentDone)
            {
                return InterruptAction.None;
            }

            if (!this.toolRound)
            {
                return InterruptAction.Abort;
            }

            this.discardingSince = this.time.GetUtcNow();
            return InterruptAction.Discard;
        }
    }

    /// <summary>The turn ended normally (played, rejected, or captured by the enrollment wizard).</summary>
    public bool Finish(string id)
    {
        lock (this.gate)
        {
            if (id != this.turnId)
            {
                return false;
            }

            this.turnId = null;
            return true;
        }
    }

    /// <summary>The connection dropped: the turn is over (returned, if any); a discarded generation stays discarded.</summary>
    public string? EndTurn()
    {
        lock (this.gate)
        {
            var id = this.turnId;
            this.turnId = null;
            return id;
        }
    }

    /// <summary>The voice session ended: no turn, nothing to discard.</summary>
    public void Clear()
    {
        lock (this.gate)
        {
            this.turnId = null;
            this.discardingSince = null;
        }
    }

    private string? Receiving()
    {
        if (this.discardingSince is { } since && this.time.GetUtcNow() - since >= DiscardLimit)
        {
            this.discardingSince = null;
        }

        return this.discardingSince is null ? this.turnId : null;
    }
}
