using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// The content-free <c>[voice-turn]</c> line per Pipecat turn (spec §7). End of speech is the
/// time the <c>user_turn</c> arrived minus its <c>eosToTurnMs</c>; every <c>…Ms</c> value is
/// measured from it (-1 = did not happen). A turn is logged when its reply finished playing, when
/// it was interrupted, or when the next turn begins.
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
            this.LogCurrent(interrupted: false);
            var endOfSpeech = this.time.GetUtcNow() - TimeSpan.FromMilliseconds(message.EosToTurnMs);
            this.turn = new TurnTimes(message.TurnId, endOfSpeech, message.EosToTurnMs, message.SttMs);
        }
    }

    public void Dispatched() => this.Mark(t => t.DispatchMs ??= this.SinceEndOfSpeech(t));

    public void FirstText() => this.Mark(t => t.FirstTextMs ??= this.SinceEndOfSpeech(t));

    public void FirstAudio() => this.Mark(t => t.FirstAudioMs ??= this.SinceEndOfSpeech(t));

    public void ToolRound() => this.Mark(t => t.ToolRound = true);

    public void Complete(bool interrupted)
    {
        lock (this.gate)
        {
            this.LogCurrent(interrupted);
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

    private void LogCurrent(bool interrupted)
    {
        if (this.turn is { } current)
        {
            this.turn = null;
            var line = current.ToLogLine(interrupted);
            this.LogTurn(line);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{VoiceTurnLine}")]
    private partial void LogTurn(string voiceTurnLine);

    internal sealed class TurnTimes(string turnId, DateTimeOffset endOfSpeech, int eosToTurnMs, int sttMs)
    {
        public DateTimeOffset EndOfSpeech { get; } = endOfSpeech;

        public int? DispatchMs { get; set; }

        public int? FirstTextMs { get; set; }

        public int? FirstAudioMs { get; set; }

        public bool ToolRound { get; set; }

        public string ToLogLine(bool interrupted)
            => FormattableString.Invariant(
                $"[voice-turn] turn={turnId} engine=pipecat eosToTurnMs={eosToTurnMs} sttMs={sttMs} dispatchMs={DispatchMs ?? -1} agentFirstTextMs={FirstTextMs ?? -1} firstAudioMs={FirstAudioMs ?? -1} toolRound={(ToolRound ? "true" : "false")} interrupted={(interrupted ? "true" : "false")}");
    }
}
