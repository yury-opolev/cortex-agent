using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>A decided user turn on its way to the agent: its audio, the held-turn action its message carries and a speaker check already made.</summary>
internal sealed record DecidedTurn(UserTurnMessage Turn, byte[] Pcm, HeldTurnAction? Held = null, VoiceGateDecision? Gate = null, InboundMessage? HeldMessage = null);

/// <summary>
/// The Bridge's side of gated preemption (spec §4.3). A preemptive <c>user_turn</c> (a candidate: the user
/// stopped and is transcribed, but the turn is not decided) is checked against the owner's voice and offered to
/// the agent held (<see cref="HeldTurnAction.Hold"/>: it starts thinking, runs no tool and keeps nothing). On
/// <c>turn_confirmed</c> with the same words the turn is released (the agent reuses that thinking); with other
/// words the held turn is discarded and the final text goes as a normal turn; on <c>turn_resumed</c> it is
/// discarded. A candidate not confirmed within <see cref="ConfirmLimit"/> is discarded in the agent, and a late
/// confirmation then dispatches it normally. While the agent still runs a discarded generation (the discard
/// latch) or the speaker check fails, the candidate is not offered and simply waits for its confirmation.
/// </summary>
internal sealed partial class DialogPreemption
{
    internal static readonly TimeSpan ConfirmLimit = TimeSpan.FromSeconds(5);

    private readonly VoiceEngineContext context;
    private readonly ILogger logger;
    private readonly DialogUserTurns userTurns;
    private readonly VoiceTurnTelemetry telemetry;
    private readonly Lock gate = new();
    private DecidedTurn? candidate;

    public DialogPreemption(VoiceEngineContext context, DialogUserTurns userTurns, VoiceTurnTelemetry telemetry)
    {
        this.context = context;
        this.logger = context.Logger;
        this.userTurns = userTurns;
        this.telemetry = telemetry;
    }

    /// <summary>A candidate arrived; <paramref name="mayHold"/>: the agent is not finishing a discarded generation.</summary>
    public async Task OfferAsync(UserTurnMessage turn, bool mayHold)
    {
        this.telemetry.Begin(turn);
        var pcm = this.userTurns.Cut(turn);
        var offer = mayHold && !this.context.Handler.IsEnrolling()
            ? await this.userTurns.OfferAsync(turn, pcm).ConfigureAwait(false)
            : null;
        var held = offer?.Held;
        this.telemetry.Preemption(held is null ? "deferred" : "held");
        var offered = new DecidedTurn(turn, pcm, Gate: offer?.Gate, HeldMessage: held);
        lock (this.gate)
        {
            this.candidate = offered;
        }

        if (held is not null)
        {
            _ = this.ExpireAsync(offered);
        }
    }

    /// <summary>The candidate's turn was decided: the turn to dispatch, or null when no candidate of that id is waiting.</summary>
    public async Task<DecidedTurn?> ConfirmAsync(TurnConfirmedMessage confirmed)
    {
        if (this.Take(confirmed.TurnId) is not { } offered)
        {
            return null;
        }

        this.telemetry.Confirmed(confirmed.EosToConfirmMs);
        var turn = offered with { Turn = offered.Turn with { Text = confirmed.Text, Preemptive = false } };
        if (offered.HeldMessage is not { } held)
        {
            return turn;
        }

        if (VoiceHeldTurn.SameWords(offered.Turn.Text, confirmed.Text))
        {
            this.telemetry.Preemption("released");
            return turn with { Held = HeldTurnAction.Release };
        }

        this.telemetry.Preemption("cancelled");
        await this.DiscardAsync(held).ConfigureAwait(false);
        return turn with { HeldMessage = null };
    }

    /// <summary>A released turn did not reach the agent (the enrollment wizard took it): its held thinking is discarded.</summary>
    public Task SettleAsync(DecidedTurn turn, UserTurnOutcome outcome)
    {
        if (turn.Held != HeldTurnAction.Release || outcome == UserTurnOutcome.Dispatched || turn.HeldMessage is not { } held)
        {
            return Task.CompletedTask;
        }

        this.telemetry.Preemption("cancelled");
        return this.DiscardAsync(held);
    }

    /// <summary>The user went on from the candidate: discarded and logged; false when no candidate of that id is waiting.</summary>
    public async Task<bool> ResumeAsync(string turnId)
    {
        if (this.Take(turnId) is not { } offered)
        {
            return false;
        }

        if (offered.HeldMessage is { } held)
        {
            this.telemetry.Preemption("cancelled");
            await this.DiscardAsync(held).ConfigureAwait(false);
        }

        this.telemetry.Outcome(UserTurnOutcome.Resumed);
        this.telemetry.Complete(interrupted: false);
        return true;
    }

    /// <summary>The session or its connection ended: a waiting candidate is dropped (and discarded in the agent).</summary>
    public Task DropAsync()
    {
        DecidedTurn? offered;
        lock (this.gate)
        {
            offered = this.candidate;
            this.candidate = null;
        }

        return offered?.HeldMessage is { } held ? this.DiscardAsync(held) : Task.CompletedTask;
    }

    private DecidedTurn? Take(string turnId)
    {
        lock (this.gate)
        {
            if (this.candidate is not { } offered || offered.Turn.TurnId != turnId)
            {
                return null;
            }

            this.candidate = null;
            return offered;
        }
    }

    private async Task ExpireAsync(DecidedTurn offered)
    {
        await Task.Delay(ConfirmLimit, this.context.Time).ConfigureAwait(false);
        lock (this.gate)
        {
            if (!ReferenceEquals(this.candidate, offered))
            {
                return;
            }

            this.candidate = offered with { HeldMessage = null };
        }

        this.LogNotConfirmed(offered.Turn.TurnId);
        this.telemetry.Preemption("cancelled");
        await this.DiscardAsync(offered.HeldMessage!).ConfigureAwait(false);
    }

    /// <summary>Tells the agent to forget the held turn. Best effort: the agent drops it by itself after its own limit.</summary>
    private async Task DiscardAsync(InboundMessage held)
    {
        var discard = VoiceHeldTurn.Mark(held, HeldTurnRequest.FromProperties(held.Properties)!.TurnId, HeldTurnAction.Discard);
        try
        {
            await this.context.Agent.OnTranscription(discard).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // best effort; the agent's own hold limit drops the held turn anyway
        catch (Exception ex)
#pragma warning restore CA1031
        {
            this.LogDiscardFailed(ex.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-dialog: candidate turn {TurnId} not confirmed in time; its held thinking is discarded")]
    private partial void LogNotConfirmed(string turnId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: discarding a held turn failed ({ErrorType}); the agent drops it after its own limit")]
    private partial void LogDiscardFailed(string errorType);
}
