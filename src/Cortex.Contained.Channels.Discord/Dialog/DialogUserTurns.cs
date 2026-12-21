using Cortex.Contained.Speech;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>How a <c>user_turn</c> ended up.</summary>
internal enum UserTurnOutcome
{
    Dispatched,
    Rejected,
    Empty,
    Enrollment,
}

/// <summary>
/// A <c>user_turn</c> from cortex-dialog → the agent, the way the legacy engine handles a committed
/// utterance: the turn's audio is cut from <see cref="TurnAudioBuffer"/>; while the enrollment wizard
/// runs it takes the audio and nothing is dispatched; otherwise the turn is recorded (<c>/voice-record</c>),
/// its language noted, the speaker verified (fail-open, <see cref="DiscordVoiceGate"/>) and, if it passes,
/// dispatched to the voice conversation.
/// </summary>
internal sealed partial class DialogUserTurns
{
    private readonly VoiceEngineContext context;
    private readonly TurnAudioBuffer audio;

    public DialogUserTurns(VoiceEngineContext context, TurnAudioBuffer audio)
    {
        this.context = context;
        this.audio = audio;
    }

    /// <summary>The turn's audio, cut at once: a turn that is held back must not lose it to the rolling buffer.</summary>
    public byte[] Cut(UserTurnMessage turn) => this.audio.Slice(turn.SpeechStartMs, turn.SpeechEndMs);

    public Task<UserTurnOutcome> HandleAsync(UserTurnMessage turn) => this.HandleAsync(turn, this.Cut(turn), static () => { });

    /// <param name="turn">The turn.</param>
    /// <param name="pcm">Its audio (<see cref="Cut"/>).</param>
    /// <param name="beforeDispatch">Called right before the turn goes to the agent.</param>
    public async Task<UserTurnOutcome> HandleAsync(UserTurnMessage turn, byte[] pcm, Action beforeDispatch)
    {
        var config = this.context.Config;
        var samples = AudioConverter.BytesToShorts(pcm);
        if (await this.context.Handler.CaptureEnrollment(samples).ConfigureAwait(false))
        {
            return UserTurnOutcome.Enrollment;
        }

        RecorderTap.Record(config.Recorder, config.VoiceChannelId, pcm, turn.TurnId, turn.Text, this.LogCaptureFailed);
        this.context.Handler.ObserveUserText(turn.Text);
        var gate = await DiscordVoiceGate.EvaluateAsync(
            config.SpeakerVerifier, config.TenantId, samples, CancellationToken.None, config.VerificationMetrics).ConfigureAwait(false);
        var outcome = await DiscordVoiceHandler.TryDispatchUtteranceAsync(
            this.context.Logger,
            turn.TurnId,
            config.LinkedUserId,
            turn.SttMs,
            turn.Text,
            gate,
            config.TenantId,
            this.context.DisplayName(config.LinkedUserId),
            message =>
            {
                beforeDispatch();
                return this.context.Agent.OnTranscription(message);
            }).ConfigureAwait(false);
        return outcome switch
        {
            DiscordVoiceHandler.UtteranceDispatchOutcome.Dispatched => UserTurnOutcome.Dispatched,
            DiscordVoiceHandler.UtteranceDispatchOutcome.SkippedRejected => UserTurnOutcome.Rejected,
            _ => UserTurnOutcome.Empty,
        };
    }

    private void LogCaptureFailed(string turnId, string error) => LogRecorderTapFailed(this.context.Logger, turnId, error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-capture: tap failed for utt={UtteranceId}: {Error}")]
    private static partial void LogRecorderTapFailed(ILogger logger, string utteranceId, string error);
}
