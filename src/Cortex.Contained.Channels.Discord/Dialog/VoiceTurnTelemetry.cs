using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// The content-free <c>[voice-turn]</c> line per Pipecat turn (spec §7). End of speech is the
/// time the <c>user_turn</c> arrived minus its <c>eosToTurnMs</c>; every <c>…Ms</c> value is
/// measured from it (-1 = did not happen), except <c>smartTurnMs</c> (Smart Turn's inference time).
/// <c>cue</c>: a tool-round cue was played; <c>falseInterrupt</c>: backchannels the reply resumed
/// after; <c>outcome</c>: dispatched, rejected (speaker verification), enrollment, empty or resumed (a
/// candidate the user went on from); <c>preemptive</c> (gated preemption): none (an ordinary turn), held
/// (offered to the agent held, still undecided when logged), released (confirmed with the same words, so the
/// agent kept the thinking it did meanwhile), cancelled (the held thinking was discarded: other words, the
/// user went on, or not confirmed within 5 s) or deferred (offered but not held: speaker check failed or the
/// agent was finishing a discarded generation); <c>confirmMs</c>: end of speech → <c>turn_confirmed</c>
/// (-1 for an ordinary turn), while <c>eosToTurnMs</c> of a preemptive turn is when it was offered. A turn is
/// logged when its reply finished playing, when it was interrupted, resumed or not dispatched, or when
/// the next turn begins.
/// </summary>
internal sealed partial class VoiceTurnTelemetry
{
    private readonly ILogger logger;
    private readonly TimeProvider time;
    private readonly Lock gate = new();
    private TurnTimes? turn;

    public VoiceTurnTelemetry(ILogger logger, TimeProvider time)
    {
        this.logger = logger;
        this.time = time;
    }

    public void Begin(UserTurnMessage message)
    {
        lock (this.gate)
        {
            this.LogCurrent(interrupted: false, cue: false, falseInterrupts: 0);
            var endOfSpeech = this.time.GetUtcNow() - TimeSpan.FromMilliseconds(message.EosToTurnMs);
            this.turn = new TurnTimes(message, endOfSpeech);
        }
    }

    public void Dispatched() => this.Mark(t => t.DispatchMs ??= this.SinceEndOfSpeech(t));

    public void FirstText() => this.Mark(t => t.FirstTextMs ??= this.SinceEndOfSpeech(t));

    public void FirstAudio() => this.Mark(t => t.FirstAudioMs ??= this.SinceEndOfSpeech(t));

    public void ToolRound() => this.Mark(t => t.ToolRound = true);

    public void Outcome(UserTurnOutcome outcome) => this.Mark(t => t.Outcome = outcome);

    /// <summary>What gated preemption did with the turn: held, released, cancelled or deferred.</summary>
    public void Preemption(string state) => this.Mark(t => t.Preemptive = state);

    /// <summary>The preemptive turn was confirmed: <paramref name="eosToConfirmMs"/> after the end of speech by the sidecar's clock (-1: now).</summary>
    public void Confirmed(int eosToConfirmMs) => this.Mark(t => t.ConfirmMs ??= eosToConfirmMs >= 0 ? eosToConfirmMs : this.SinceEndOfSpeech(t));

    public void Complete(bool interrupted, bool cue = false, int falseInterrupts = 0)
    {
        lock (this.gate)
        {
            this.LogCurrent(interrupted, cue, falseInterrupts);
        }
    }

    private void Mark(Action<TurnTimes> update)
    {
        lock (this.gate)
        {
            if (this.turn is { } current)
            {
                update(current);
            }
        }
    }

    private int SinceEndOfSpeech(TurnTimes t) => (int)(this.time.GetUtcNow() - t.EndOfSpeech).TotalMilliseconds;

    private void LogCurrent(bool interrupted, bool cue, int falseInterrupts)
    {
        if (this.turn is { } current)
        {
            this.turn = null;
            var line = current.ToLogLine(interrupted, cue, falseInterrupts);
            this.LogTurn(line);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{VoiceTurnLine}")]
    private partial void LogTurn(string voiceTurnLine);

    internal sealed class TurnTimes(UserTurnMessage message, DateTimeOffset endOfSpeech)
    {
        public DateTimeOffset EndOfSpeech { get; } = endOfSpeech;

        public int? DispatchMs { get; set; }

        public int? FirstTextMs { get; set; }

        public int? FirstAudioMs { get; set; }

        public bool ToolRound { get; set; }

        public UserTurnOutcome Outcome { get; set; } = UserTurnOutcome.Dispatched;

        public string Preemptive { get; set; } = "none";

        public int? ConfirmMs { get; set; }

        public string ToLogLine(bool interrupted, bool cue, int falseInterrupts)
            => string.Create(
                CultureInfo.InvariantCulture,
                $"[voice-turn] turn={message.TurnId} engine=pipecat eosToTurnMs={message.EosToTurnMs} vadStopMs={message.VadStopMs} smartTurnMs={message.SmartTurnMs} pTurn={message.PTurn:0.###} sttMs={message.SttMs} dispatchMs={this.DispatchMs ?? -1} agentFirstTextMs={this.FirstTextMs ?? -1} firstAudioMs={this.FirstAudioMs ?? -1} toolRound={Flag(this.ToolRound)} cue={Flag(cue)} interrupted={Flag(interrupted)} falseInterrupt={falseInterrupts} outcome={Name(this.Outcome)} preemptive={this.Preemptive} confirmMs={this.ConfirmMs ?? -1}");

        private static string Flag(bool value) => value ? "true" : "false";

        private static string Name(UserTurnOutcome outcome) => outcome switch
        {
            UserTurnOutcome.Rejected => "rejected",
            UserTurnOutcome.Empty => "empty",
            UserTurnOutcome.Enrollment => "enrollment",
            UserTurnOutcome.Resumed => "resumed",
            _ => "dispatched",
        };
    }
}
