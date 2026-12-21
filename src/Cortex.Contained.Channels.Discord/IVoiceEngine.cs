using Cortex.Contained.Channels.Discord.Dialog;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// A voice engine that owns the owner's turn-taking for one <see cref="DiscordVoiceHandler"/>:
/// it hears the owner's audio, decides turns, dispatches them, speaks the agent's streamed reply
/// and handles interruptions. The handler keeps everything Discord-specific (joining, DAVE, the
/// watchdog, proactive rings). The legacy engine is still the handler's own code, used when the
/// handler has no <see cref="IVoiceEngine"/> (removed with it in P4).
/// </summary>
internal interface IVoiceEngine
{
    /// <summary>A voice session began; reply audio goes to <paramref name="sink"/>. Never throws (connects in the background).</summary>
    Task StartSessionAsync(IAudioOutSink sink, CancellationToken ct);

    /// <summary>The voice session ended.</summary>
    Task StopSessionAsync();

    /// <summary>The owner's Discord audio stream (20 ms 48 kHz stereo frames) until it ends or <paramref name="ct"/> is cancelled.</summary>
    Task PumpOwnerAudioAsync(Stream audioIn, CancellationToken ct);

    /// <summary>A chunk of the agent's streamed reply.</summary>
    void OnAgentText(string chunk);

    /// <summary>A pre-tool segment ended: the agent is running a tool; the reply goes on.</summary>
    void OnAgentSegmentEnd();

    /// <summary>The agent's reply is complete.</summary>
    void OnAgentDone();
}

/// <summary>The Bridge → Agent calls a voice engine makes for the voice conversation.</summary>
internal sealed record VoiceAgentCallbacks(
    Func<InboundMessage, Task> OnTranscription,
    Func<string, Task> OnAbortGeneration,
    Func<TurnInterruptedNotification, Task> OnTurnInterrupted);

/// <summary>What a voice engine needs from its handler.</summary>
internal sealed record VoiceEngineContext(
    VoiceHandlerConfig Config,
    ILogger Logger,
    TimeProvider Time,
    VoiceAgentCallbacks Agent,
    Func<ulong, string> DisplayName);

/// <summary>Builds the configured engine; null means the handler's legacy turn logic.</summary>
internal static class VoiceEngineFactory
{
    public static IVoiceEngine? Create(VoiceEngineContext context)
        => context.Config.EngineFactory is { } custom
            ? custom(context)
            : context.Config.VoiceEngine == VoiceEngineKind.Pipecat
            ? new PipecatVoiceEngine(context, () => new ClientDialogSocket())
            : null;
}
