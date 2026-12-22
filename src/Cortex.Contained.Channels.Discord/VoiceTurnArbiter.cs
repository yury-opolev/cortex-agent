using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord;

/// <summary>Side-effect callbacks the arbiter drives. Injected so the state
/// machine is unit-testable without Discord / audio.</summary>
internal sealed class VoiceTurnArbiterCallbacks
{
    public required Func<Task<PlaybackProgress>> StopPlayback { get; init; }
    public required Action<string> ReenqueueSentence { get; init; }
    public required Func<string, Task> CancelGenerationAndReabsorb { get; init; }
    public required Func<PlaybackProgress, Task> CommitInterrupt { get; init; }
    public required Func<string, float, CancellationToken, Task<InterruptClass>> Classify { get; init; }
}

/// <summary>
/// Owns the per-session conversation phase and serializes every transition
/// (one owner; no double cancel/absorb — the connectionGate lesson). Pure of
/// Discord/audio: all side effects go through injected callbacks so it is
/// unit-testable. See docs/superpowers/specs/2026-05-16-voice-turn-arbitration-design.md.
/// </summary>
internal sealed partial class VoiceTurnArbiter : IDisposable
{
    private readonly VoiceTurnArbiterCallbacks cb;
    private readonly bool bargeInEnabled;
    private readonly ILogger logger;
    private readonly SemaphoreSlim gate = new(1, 1);

    public VoiceTurnArbiter(VoiceTurnArbiterCallbacks cb, bool bargeInEnabled, ILogger logger)
    {
        this.cb = cb;
        this.bargeInEnabled = bargeInEnabled;
        this.logger = logger;
    }

    // volatile: the phase setters below run on the Discord receive-loop thread
    // while OnUserSpeechOnsetAsync runs on a Task.Run thread. Gating the setters
    // would stall audio receive across the (slow) classify window, so we make
    // the field volatile instead — visibility is guaranteed and the gated
    // onset path always re-reads the authoritative value under the lock.
    private volatile ConversationPhase phase = ConversationPhase.Listening;
    private volatile bool disposed;

    // A tool turn is running agent-side (set once its lead-in played, cleared when the reply ends):
    // aborting generation then would kill that earlier turn, not a premature one.
    private volatile bool agentTurnInFlight;

    public ConversationPhase Phase
    {
        get => this.phase;
        private set => this.phase = value;
    }

    /// <summary>Test/diagnostic seam — set the phase directly.</summary>
    public void SetPhase(ConversationPhase phase) => this.phase = phase;

    public async Task OnUserSpeechOnsetAsync(string partial, float pEou, CancellationToken ct)
    {
        if (this.disposed)
        {
            return;
        }

        try
        {
            await this.gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return; // arbiter torn down while this fire-and-forget onset was queued
        }
        catch (OperationCanceledException)
        {
            return; // voice session ending
        }

        try
        {
            var action = TurnDecision.Decide(
                this.Phase, TurnEvent.UserSpeechOnset, InterruptClass.None, this.bargeInEnabled);

            switch (action)
            {
                case TurnAction.Accumulate:
                case TurnAction.Ignore:
                    return;

                case TurnAction.CancelCommitAndReabsorb:
                case TurnAction.CancelGenAndReabsorb:
                    var inFlight = this.agentTurnInFlight;
                    if (!inFlight)
                    {
                        await this.cb.CancelGenerationAndReabsorb(action == TurnAction.CancelCommitAndReabsorb ? "committed" : "thinking").ConfigureAwait(false);
                    }

                    this.Phase = inFlight ? ConversationPhase.AgentWorking : ConversationPhase.Listening;
                    return;

                case TurnAction.StopPlaybackPendingClassify:
                    var progress = await this.cb.StopPlayback().ConfigureAwait(false);
                    var cls = await this.cb.Classify(partial, pEou, ct).ConfigureAwait(false);
                    var next = TurnDecision.Decide(
                        ConversationPhase.Speaking, TurnEvent.ClassifierResult, cls, this.bargeInEnabled);
                    if (next == TurnAction.ResumeFromSentenceStart
                        && progress.InterruptedSentenceText is { } s)
                    {
                        this.cb.ReenqueueSentence(s);
                        this.Phase = ConversationPhase.Speaking;
                        this.LogResumed();
                    }
                    else
                    {
                        await this.cb.CommitInterrupt(progress).ConfigureAwait(false);

                        // The user took the floor and the drained end-of-response marker is not replayed: the earlier turn is over.
                        this.agentTurnInFlight = false;
                        this.Phase = ConversationPhase.Listening;
                        this.LogInterrupted(cls);
                    }

                    return;

                default:
                    return;
            }
        }
        finally
        {
            try
            {
                this.gate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Arbiter disposed mid-critical-section during voice teardown.
            }
        }
    }

    public void OnUserCommit() => this.Phase = ConversationPhase.Committed;

    public void OnAgentSentToLlm() => this.Phase = ConversationPhase.Thinking;

    public void OnAgentFirstAudio() => this.Phase = ConversationPhase.Speaking;

    /// <summary>The pre-tool lead-in finished playing: the agent now works silently (tool run, next LLM round).</summary>
    public void OnAgentSegmentPlayed()
    {
        this.agentTurnInFlight = true;
        if (this.Phase == ConversationPhase.Speaking)
        {
            this.Phase = ConversationPhase.AgentWorking;
        }
    }

    /// <summary>The committed utterance was processed; when it was not dispatched (quiet, rejected, empty) the phase before the commit returns.</summary>
    public void OnUtteranceSettled()
    {
        if (this.Phase == ConversationPhase.Committed)
        {
            this.Phase = this.agentTurnInFlight ? ConversationPhase.AgentWorking : ConversationPhase.Listening;
        }
    }

    /// <summary>The agent's generation was aborted: no tool turn is running any more. True while its audio is still playing.</summary>
    public bool OnAgentAborted()
    {
        this.agentTurnInFlight = false;
        if (this.Phase == ConversationPhase.AgentWorking)
        {
            this.Phase = ConversationPhase.Listening;
        }

        return this.Phase == ConversationPhase.Speaking;
    }

    public void OnAgentFinished()
    {
        this.agentTurnInFlight = false;
        this.Phase = ConversationPhase.Listening;
    }

    public void Dispose()
    {
        this.disposed = true;
        this.gate.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-in: barge-in committed class={Cls}")]
    private partial void LogInterrupted(InterruptClass cls);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-in: barge-in resumed (backchannel)")]
    private partial void LogResumed();
}
