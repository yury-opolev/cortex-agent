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
/// agent always completes a voice reply that spoke a pre-tool segment (an empty final completion). A user
/// turn that arrives meanwhile waits for it (<see cref="WaitDiscardEndAsync"/>) so it runs as its own
/// turn; if the completion is lost (a hub drop) the engine aborts the generation after
/// <see cref="DiscardLimit"/> instead of ever treating old output as the new turn's.
/// </summary>
internal sealed class DialogTurnState
{
    internal static readonly TimeSpan DiscardLimit = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan TurnLimit = TimeSpan.FromSeconds(120);
    private const int MaxMuted = 32;

    private readonly Lock gate = new();
    private readonly Queue<string> muted = new();
    private string? turnId;
    private string? correlation;
    private string? discardedCorrelation;
    private bool toolRound;
    private bool agentDone;
    private bool replied;
    private bool audible;
    private bool discarding;
    private bool ignoring;
    private TaskCompletionSource? discardEnd;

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

    /// <param name="id">The sidecar's turn.</param>
    /// <param name="correlationId">The correlation id its message goes to the agent with; only output carrying it is the turn's.</param>
    public void Begin(string id, string? correlationId = null)
    {
        lock (this.gate)
        {
            this.turnId = id;
            this.correlation = correlationId;
            this.ignoring = false;
            this.toolRound = false;
            this.agentDone = false;
            this.replied = false;
            this.audible = false;
        }
    }

    /// <summary>
    /// Output of a generation no turn asked for: it is spoken on its own. Output of an interrupted turn is not
    /// (it is dropped). Without a correlation id the output is taken for the current turn's.
    /// </summary>
    public bool IsForeign(string? correlationId)
    {
        lock (this.gate)
        {
            return correlationId is not null && correlationId != this.correlation && !this.muted.Contains(correlationId);
        }
    }

    /// <summary>The turn the agent's text belongs to, or null (no turn, another generation, or the output is discarded).</summary>
    public string? OnText(string? correlationId = null)
    {
        lock (this.gate)
        {
            var id = this.Receiving(correlationId);
            if (id is not null)
            {
                this.toolRound = false;
                this.replied = true;
            }

            return id;
        }
    }

    /// <summary>
    /// Audio of the turn started playing. Audio before any reply text reached the turn is the sidecar's cue, not
    /// the reply: it does not make the reply heard.
    /// </summary>
    public void OnAudible(string? id)
    {
        lock (this.gate)
        {
            this.audible |= this.replied && id is not null && id == this.turnId;
        }
    }

    /// <summary>The turn whose tool round started, or null.</summary>
    public string? OnSegmentEnd(string? correlationId = null)
    {
        lock (this.gate)
        {
            var id = this.Receiving(correlationId);
            if (id is not null)
            {
                this.toolRound = true;
            }

            return id;
        }
    }

    /// <summary>A tool started: the turn whose tool round that begins, or null when it is already known.</summary>
    public string? OnToolStarted(string? correlationId = null)
    {
        lock (this.gate)
        {
            var id = this.Receiving(correlationId);
            if (id is null || this.toolRound)
            {
                return null;
            }

            this.toolRound = true;
            return id;
        }
    }

    /// <summary>The turn the agent finished, or null; a completion of the discarded generation ends the discarding.</summary>
    public string? OnDone(string? correlationId = null)
    {
        lock (this.gate)
        {
            if (this.discarding && (correlationId is null || correlationId == this.discardedCorrelation))
            {
                this.EndDiscard();
                return null;
            }

            var id = this.Receiving(correlationId);
            if (id is not null)
            {
                this.agentDone = true;
            }

            return id;
        }
    }

    public InterruptAction Interrupt(string id) => this.Interrupt(id, out _);

    /// <param name="id">The interrupted turn.</param>
    /// <param name="unheardReply">
    /// The agent's reply reached the turn but none of it started playing, and the agent will not get to say the
    /// rest (finished or aborted). Not for a discarded generation: its tool call is still open in history.
    /// </param>
    public InterruptAction Interrupt(string id, out bool unheardReply)
    {
        lock (this.gate)
        {
            unheardReply = false;
            if (id != this.turnId)
            {
                return InterruptAction.Stale;
            }

            this.turnId = null;
            if (this.discarding)
            {
                // Still waiting for the discarded generation: never dispatched, and that generation is not its to abort.
                return InterruptAction.None;
            }

            this.Mute(this.correlation);
            var unheard = this.replied && !this.audible;
            if (this.agentDone)
            {
                unheardReply = unheard;
                return InterruptAction.None;
            }

            if (!this.toolRound)
            {
                unheardReply = unheard;
                return InterruptAction.Abort;
            }

            this.discarding = true;
            this.discardedCorrelation = this.correlation;
            this.discardEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return InterruptAction.Discard;
        }
    }

    /// <summary>
    /// The turn's completion never came (<see cref="TurnLimit"/>): it counts as finished. What the agent still
    /// says for it later is spoken on its own. False when the turn is over or completed.
    /// </summary>
    public bool Expire(string id)
    {
        lock (this.gate)
        {
            if (id != this.turnId || this.agentDone || this.discarding)
            {
                return false;
            }

            this.agentDone = true;
            this.correlation = string.Empty;
            return true;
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
            this.ignoring = false;
            this.EndDiscard();
        }
    }

    /// <summary>Completes when the discarded generation has completed (or the session ended); done at once when nothing is discarded.</summary>
    public Task WaitDiscardEndAsync()
    {
        lock (this.gate)
        {
            return this.discardEnd?.Task ?? Task.CompletedTask;
        }
    }

    /// <summary>
    /// The engine aborted the discarded generation (<see cref="DiscardLimit"/>, no completion came): the
    /// discard ends and its waiters go, but the agent produces no completion for an aborted generation, so
    /// output stays ignored (a chunk of the old generation may still be in flight) until the waiting turn
    /// reaches the agent (<see cref="ResumeOutput"/>) or another turn begins.
    /// </summary>
    public void EndAbortedDiscard()
    {
        lock (this.gate)
        {
            this.EndDiscard();
            this.ignoring = true;
        }
    }

    /// <summary>The turn that waited is about to be dispatched to the agent: its output is its own.</summary>
    public void ResumeOutput()
    {
        lock (this.gate)
        {
            this.ignoring = false;
        }
    }

    private void EndDiscard()
    {
        this.discarding = false;
        this.discardEnd?.TrySetResult();
        this.discardEnd = null;
    }

    private string? Receiving(string? correlationId)
        => this.discarding || this.ignoring || (correlationId is not null && correlationId != this.correlation) ? null : this.turnId;

    private void Mute(string? correlationId)
    {
        if (correlationId is null)
        {
            return;
        }

        this.muted.Enqueue(correlationId);
        if (this.muted.Count > MaxMuted)
        {
            this.muted.Dequeue();
        }
    }
}
