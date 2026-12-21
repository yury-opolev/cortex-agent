using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// The content-free <c>[voice-turn]</c> line per Pipecat turn (spec §7). End of speech is the
/// time the <c>user_turn</c> arrived minus its <c>eosToTurnMs</c>; every <c>…Ms</c> value is
/// measured from it (-1 = did not happen), except <c>smartTurnMs</c> (Smart Turn's inference time).
/// <c>cue</c>: a tool-round cue was played; <c>falseInterrupt</c>: backchannels the reply resumed
/// after; <c>outcome</c>: dispatched, rejected (speaker verification), enrollment or empty. A turn is
/// logged when its reply finished playing, when it was interrupted or not dispatched, or when the
/// next turn begins.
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

        public string ToLogLine(bool interrupted, bool cue, int falseInterrupts)
            => string.Create(
                CultureInfo.InvariantCulture,
                $"[voice-turn] turn={message.TurnId} engine=pipecat eosToTurnMs={message.EosToTurnMs} vadStopMs={message.VadStopMs} smartTurnMs={message.SmartTurnMs} pTurn={message.PTurn:0.###} sttMs={message.SttMs} dispatchMs={this.DispatchMs ?? -1} agentFirstTextMs={this.FirstTextMs ?? -1} firstAudioMs={this.FirstAudioMs ?? -1} toolRound={Flag(this.ToolRound)} cue={Flag(cue)} interrupted={Flag(interrupted)} falseInterrupt={falseInterrupts} outcome={Name(this.Outcome)}");

        private static string Flag(bool value) => value ? "true" : "false";

        private static string Name(UserTurnOutcome outcome) => outcome switch
        {
            UserTurnOutcome.Rejected => "rejected",
            UserTurnOutcome.Empty => "empty",
            UserTurnOutcome.Enrollment => "enrollment",
            _ => "dispatched",
        };
    }
}
