using Cortex.Contained.Contracts.Channels;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;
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

    /// <summary>A candidate (gated preemption) the user went on from: never a turn of its own.</summary>
    Resumed,
}

/// <summary>How a turn goes to the agent.</summary>
/// <param name="BeforeDispatch">Called right before the turn goes to the agent.</param>
/// <param name="Held">The gated-preemption action its message carries (<see cref="HeldTurnAction.Release"/> for a confirmed candidate), or null.</param>
/// <param name="Gate">The speaker check already made on the turn's audio when it was offered, or null to check now.</param>
internal sealed record TurnDispatch(Action BeforeDispatch, HeldTurnAction? Held = null, VoiceGateDecision? Gate = null);

/// <summary>A candidate offered to the agent: its speaker check and the held message sent (null when it was not sent).</summary>
internal sealed record HeldOffer(VoiceGateDecision Gate, InboundMessage? Held);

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
    private readonly string nonce = Guid.NewGuid().ToString("N")[..12];

    public DialogUserTurns(VoiceEngineContext context, TurnAudioBuffer audio)
    {
        this.context = context;
        this.audio = audio;
    }

    /// <summary>The correlation id every message of the turn goes to the agent with, so its output can be told apart.</summary>
    public string CorrelationOf(string turnId) => $"dlg-{this.nonce}-{turnId}";

    /// <summary>The turn's audio, cut at once: a turn that is held back must not lose it to the rolling buffer.</summary>
    public byte[] Cut(UserTurnMessage turn) => this.audio.Slice(turn.SpeechStartMs, turn.SpeechEndMs);

    public Task<UserTurnOutcome> HandleAsync(UserTurnMessage turn) => this.HandleAsync(turn, this.Cut(turn), static () => { });

    /// <param name="turn">The turn.</param>
    /// <param name="pcm">Its audio (<see cref="Cut"/>).</param>
    /// <param name="beforeDispatch">Called right before the turn goes to the agent.</param>
    public Task<UserTurnOutcome> HandleAsync(UserTurnMessage turn, byte[] pcm, Action beforeDispatch)
        => this.HandleAsync(turn, pcm, new TurnDispatch(beforeDispatch));

    /// <param name="turn">The turn.</param>
    /// <param name="pcm">Its audio (<see cref="Cut"/>).</param>
    /// <param name="dispatch">How it goes to the agent.</param>
    public async Task<UserTurnOutcome> HandleAsync(UserTurnMessage turn, byte[] pcm, TurnDispatch dispatch)
    {
        var config = this.context.Config;
        var samples = AudioConverter.BytesToShorts(pcm);
        if (await this.context.Handler.CaptureEnrollment(samples).ConfigureAwait(false))
        {
            return UserTurnOutcome.Enrollment;
        }

        RecorderTap.Record(config.Recorder, config.VoiceChannelId, pcm, turn.TurnId, turn.Text, this.LogCaptureFailed);
        this.context.Handler.ObserveUserText(turn.Text);
        var gate = dispatch.Gate ?? await this.VerifyAsync(samples).ConfigureAwait(false);
        var outcome = await this.DispatchAsync(turn, gate, message =>
        {
            dispatch.BeforeDispatch();
            return this.context.Agent.OnTranscription(VoiceHeldTurn.Mark(message, turn.TurnId, dispatch.Held));
        }).ConfigureAwait(false);
        return outcome switch
        {
            DiscordVoiceHandler.UtteranceDispatchOutcome.Dispatched => UserTurnOutcome.Dispatched,
            DiscordVoiceHandler.UtteranceDispatchOutcome.SkippedRejected => UserTurnOutcome.Rejected,
            _ => UserTurnOutcome.Empty,
        };
    }

    /// <summary>
    /// A candidate (gated preemption): the speaker is checked and, when it passes, the turn goes to the agent
    /// held (<see cref="HeldTurnAction.Hold"/>). The wizard, the recorder and the language wait for the
    /// turn to be confirmed (<see cref="HandleAsync(UserTurnMessage, byte[], TurnDispatch)"/>).
    /// </summary>
    public async Task<HeldOffer> OfferAsync(UserTurnMessage turn, byte[] pcm)
    {
        var gate = await this.VerifyAsync(AudioConverter.BytesToShorts(pcm)).ConfigureAwait(false);
        InboundMessage? held = null;
        if (gate.PassesTranscript)
        {
            await this.DispatchAsync(turn, gate, message =>
            {
                held = VoiceHeldTurn.Mark(message, turn.TurnId, HeldTurnAction.Hold);
                return this.context.Agent.OnTranscription(held);
            }).ConfigureAwait(false);
        }

        return new HeldOffer(gate, held);
    }

    private ValueTask<VoiceGateDecision> VerifyAsync(ReadOnlyMemory<short> samples)
    {
        var config = this.context.Config;
        return DiscordVoiceGate.EvaluateAsync(config.SpeakerVerifier, config.TenantId, samples, CancellationToken.None, config.VerificationMetrics);
    }

    private Task<DiscordVoiceHandler.UtteranceDispatchOutcome> DispatchAsync(UserTurnMessage turn, VoiceGateDecision gate, Func<InboundMessage, Task> send)
    {
        var config = this.context.Config;
        return DiscordVoiceHandler.TryDispatchUtteranceAsync(
            this.context.Logger,
            turn.TurnId,
            config.LinkedUserId,
            turn.SttMs,
            turn.Text,
            gate,
            config.TenantId,
            this.context.DisplayName(config.LinkedUserId),
            message => send(this.Correlate(message, turn.TurnId)));
    }

    private InboundMessage Correlate(InboundMessage message, string turnId) => message with
    {
        Properties = new Dictionary<string, string>(message.Properties!)
        {
            [IChannelWithCorrelatedReplies.CorrelationProperty] = this.CorrelationOf(turnId),
        },
    };

    private void LogCaptureFailed(string turnId, string error) => LogRecorderTapFailed(this.context.Logger, turnId, error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-capture: tap failed for utt={UtteranceId}: {Error}")]
    private static partial void LogRecorderTapFailed(ILogger logger, string utteranceId, string error);
}
