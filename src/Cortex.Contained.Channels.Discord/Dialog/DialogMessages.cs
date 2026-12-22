using System.Text.Json.Serialization;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// A Bridge ↔ cortex-dialog control message: one JSON text frame whose first property is
/// <c>"type"</c>. Binary frames carry PCM. Mirrors <c>cortex_dialog/protocol.py</c> in
/// lib/cortex-dialog; every message of the design is defined even where P0 does not act on it.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(AuthHelloMessage), "auth_hello")]
[JsonDerivedType(typeof(AuthProofMessage), "auth_proof")]
[JsonDerivedType(typeof(SessionStartMessage), "session_start")]
[JsonDerivedType(typeof(SessionEndMessage), "session_end")]
[JsonDerivedType(typeof(UserStartedSpeakingMessage), "user_started_speaking")]
[JsonDerivedType(typeof(UserStoppedSpeakingMessage), "user_stopped_speaking")]
[JsonDerivedType(typeof(UserTurnMessage), "user_turn")]
[JsonDerivedType(typeof(TurnConfirmedMessage), "turn_confirmed")]
[JsonDerivedType(typeof(TurnResumedMessage), "turn_resumed")]
[JsonDerivedType(typeof(AgentTextMessage), "agent_text")]
[JsonDerivedType(typeof(AgentDoneMessage), "agent_done")]
[JsonDerivedType(typeof(AgentToolStartedMessage), "agent_tool_started")]
[JsonDerivedType(typeof(BotStartedSpeakingMessage), "bot_started_speaking")]
[JsonDerivedType(typeof(BotStoppedSpeakingMessage), "bot_stopped_speaking")]
[JsonDerivedType(typeof(TurnFinishedMessage), "turn_finished")]
[JsonDerivedType(typeof(InterruptedMessage), "interrupted")]
[JsonDerivedType(typeof(SpeakMessage), "speak")]
[JsonDerivedType(typeof(CancelMessage), "cancel")]
[JsonDerivedType(typeof(SpeechFaultMessage), "speech_fault")]
[JsonDerivedType(typeof(SpeechOkMessage), "speech_ok")]
internal abstract record DialogMessage;

/// <summary>Bridge → dialog: the first frame of a connection; starts the mutual authentication (<see cref="DialogHandshake"/>).</summary>
internal sealed record AuthHelloMessage(string NonceB) : DialogMessage;

/// <summary>The proof of the shared key: the sidecar sends <see cref="NonceS"/> and <see cref="MacS"/>, the Bridge answers with <see cref="MacB"/>.</summary>
internal sealed record AuthProofMessage : DialogMessage
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NonceS { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MacS { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MacB { get; init; }
}

/// <summary>Bridge → dialog: a voice session begins. <see cref="Voices"/>: language → "engine:voice", as the Bridge's own TTS resolves them.</summary>
internal sealed record SessionStartMessage(string SessionId, string? Language) : DialogMessage
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? Voices { get; init; }
}

/// <summary>
/// dialog → Bridge: an STT/TTS request failed in the sidecar (content-free). <see cref="Sidecar"/>: "stt" or "tts";
/// <see cref="Kind"/>: "timeout", "http_error", "connection" or "rejected"; <see cref="TurnId"/>: the reply it belonged
/// to; <see cref="Lost"/>: something the owner should have heard was not synthesized.
/// </summary>
internal sealed record SpeechFaultMessage(string Sidecar, string Kind, string? TurnId = null, bool Lost = false) : DialogMessage;

/// <summary>dialog → Bridge: the sidecar served a request (sent after a fault and now and then).</summary>
internal sealed record SpeechOkMessage(string Sidecar) : DialogMessage;

/// <summary>Bridge → dialog: the voice session ends.</summary>
internal sealed record SessionEndMessage : DialogMessage;

/// <summary>dialog → Bridge: a user turn started (VAD).</summary>
internal sealed record UserStartedSpeakingMessage : DialogMessage;

/// <summary>dialog → Bridge: the user turn ended.</summary>
internal sealed record UserStoppedSpeakingMessage : DialogMessage;

/// <summary>dialog → Bridge: a finished user turn to dispatch. Timings are measured from the end of speech.</summary>
internal sealed record UserTurnMessage : DialogMessage
{
    public required string TurnId { get; init; }

    public required string Text { get; init; }

    public string Language { get; init; } = "en";

    public bool Preemptive { get; init; }

    public int AudioMs { get; init; }

    public int EosToTurnMs { get; init; }

    public int SttMs { get; init; }

    /// <summary>End of speech → the VAD's stop (ms), -1 when unknown.</summary>
    public int VadStopMs { get; init; } = -1;

    /// <summary>Smart Turn's inference time for the last pause (ms), -1 when it did not judge one.</summary>
    public int SmartTurnMs { get; init; } = -1;

    /// <summary>Smart Turn's probability that the turn was complete at the last pause, -1 when unknown.</summary>
    public double PTurn { get; init; } = -1;

    /// <summary>Where the turn's speech starts in the session's input audio (ms since the connection opened).</summary>
    public int SpeechStartMs { get; init; }

    /// <summary>Where the turn's speech ends in the session's input audio (ms since the connection opened).</summary>
    public int SpeechEndMs { get; init; }
}

/// <summary>dialog → Bridge: the preemptive <c>user_turn</c> of the same id is a turn; <see cref="Text"/> is its final text, <see cref="EosToConfirmMs"/> when it was decided (from the end of speech).</summary>
internal sealed record TurnConfirmedMessage(string TurnId, string Text, int EosToConfirmMs = -1) : DialogMessage;

/// <summary>dialog → Bridge: the user went on: the preemptive turn (or a turn decided moments ago that played nothing) is withdrawn; the next turn carries its words.</summary>
internal sealed record TurnResumedMessage(string TurnId) : DialogMessage;

/// <summary>Bridge → dialog: a chunk of the agent's streamed reply.</summary>
internal sealed record AgentTextMessage(string TurnId, string Delta) : DialogMessage;

/// <summary>Bridge → dialog: the agent's reply is complete.</summary>
internal sealed record AgentDoneMessage(string TurnId) : DialogMessage;

/// <summary>Bridge → dialog: the agent started a tool round; speak what is pending now.</summary>
internal sealed record AgentToolStartedMessage(string TurnId) : DialogMessage;

/// <summary>dialog → Bridge: reply audio started playing.</summary>
internal sealed record BotStartedSpeakingMessage(string? TurnId) : DialogMessage;

/// <summary>dialog → Bridge: reply audio stopped.</summary>
internal sealed record BotStoppedSpeakingMessage(string? TurnId, string PlayedText, bool Interrupted) : DialogMessage;

/// <summary>dialog → Bridge: the reply was fully played (or had nothing to play); the turn is over. <see cref="Cue"/>: a tool-round cue was played; <see cref="FalseInterrupts"/>: backchannels the reply resumed after; <see cref="SpeechLost"/>: part of the reply could not be synthesized and <see cref="PlayedText"/> is all that was heard.</summary>
internal sealed record TurnFinishedMessage(
    string TurnId, bool Cue = false, int FalseInterrupts = 0, bool SpeechLost = false, string PlayedText = "") : DialogMessage;

/// <summary>dialog → Bridge: the user took the floor during the turn; <see cref="PlayedText"/> is what they heard.</summary>
internal sealed record InterruptedMessage(string TurnId, string PlayedText, bool Cue = false, int FalseInterrupts = 0) : DialogMessage;

/// <summary>Bridge → dialog: proactive speech, played once the user is not talking and no reply plays.</summary>
internal sealed record SpeakMessage(string Id, string Text, string? Language) : DialogMessage;

/// <summary>Bridge → dialog: abort the turn (e.g. transport loss).</summary>
internal sealed record CancelMessage(string TurnId) : DialogMessage;

/// <summary>Source-generated JSON for the protocol (camelCase on the wire).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DialogMessage))]
internal sealed partial class DialogJsonContext : JsonSerializerContext
{
}
