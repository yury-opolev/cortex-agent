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

    /// <summary>A chunk of the agent's streamed reply to the message sent with <paramref name="correlationId"/> (null: unknown).</summary>
    void OnAgentText(string chunk, string? correlationId = null);

    /// <summary>A pre-tool segment ended: the agent is running a tool; the reply goes on.</summary>
    void OnAgentSegmentEnd(string? correlationId = null);

    /// <summary>The agent started a tool, with or without text before it.</summary>
    void OnAgentToolStarted(string? correlationId = null);

    /// <summary>The agent's reply is complete, or its generation was aborted.</summary>
    void OnAgentDone(string? correlationId = null, bool aborted = false);

    /// <summary>Proactive speech (a greeting, a reminder, a wizard prompt), spoken by the engine when the owner is not talking. False when the engine cannot speak now (the caller speaks it itself).</summary>
    bool TrySpeak(string text, string? language);
}

/// <summary>The Bridge → Agent calls a voice engine makes for the voice conversation.</summary>
internal sealed record VoiceAgentCallbacks(
    Func<InboundMessage, Task> OnTranscription,
    Func<string, Task> OnAbortGeneration,
    Func<TurnInterruptedNotification, Task> OnTurnInterrupted);

/// <summary>
/// What a voice engine borrows from its handler besides the agent: the enrollment wizard (true when it
/// captured the turn's 16 kHz audio), local speech through the handler's TTS pipeline (false when no
/// session), the channel's sticky language, and the owner's text for language detection.
/// </summary>
internal sealed record VoiceEngineHooks(
    Func<ReadOnlyMemory<short>, Task<bool>> CaptureEnrollment,
    Func<string, string?, bool> SpeakLocally,
    Func<string?> Language,
    Action<string> ObserveUserText)
{
    public static VoiceEngineHooks None { get; } = new(_ => Task.FromResult(false), (_, _) => false, () => null, _ => { });

    /// <summary>The enrollment wizard is running: the owner's words are enrollment phrases, not turns.</summary>
    public Func<bool> IsEnrolling { get; init; } = static () => false;

    /// <summary>Completes when the handler's own TTS pipeline has played what it was given; the engine holds its audio until then.</summary>
    public Func<Task> LocalSpeechDrained { get; init; } = static () => Task.CompletedTask;

    /// <summary>The engine got a turn from the owner: inbound audio is getting through.</summary>
    public Action OwnerHeard { get; init; } = static () => { };

    /// <summary>The configured language → "engine:voice" of the Bridge's TTS; null when it has none to give.</summary>
    public Func<IReadOnlyDictionary<string, string>?> Voices { get; init; } = static () => null;
}

/// <summary>What a voice engine needs from its handler.</summary>
internal sealed record VoiceEngineContext(
    VoiceHandlerConfig Config,
    ILogger Logger,
    TimeProvider Time,
    VoiceAgentCallbacks Agent,
    Func<ulong, string> DisplayName,
    VoiceEngineHooks? Hooks = null)
{
    public VoiceEngineHooks Handler => this.Hooks ?? VoiceEngineHooks.None;
}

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
