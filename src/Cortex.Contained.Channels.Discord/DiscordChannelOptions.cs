namespace Cortex.Contained.Channels.Discord;

/// <summary>Configuration for the Discord bot channel (global/shared settings).</summary>
public sealed record DiscordChannelOptions
{
    /// <summary>Discord bot token from the Developer Portal.</summary>
    public required string BotToken { get; init; }

    /// <summary>
    /// Whether the bot should transcribe voice message attachments (audio/ogg) in DMs.
    /// When enabled, inbound DM voice messages are transcribed via STT and
    /// replies are sent according to <see cref="DmVoiceReplyMode"/>.
    /// Requires ISpeechToText and ITextToSpeech services. Defaults to false.
    /// </summary>
    public bool DmVoiceTranscription { get; init; }

    /// <summary>
    /// How the bot replies to DM voice messages: "text" (default) sends a normal text reply,
    /// "voice" sends an audio-only reply (OGG/Opus attachment, no text).
    /// Only applies when <see cref="DmVoiceTranscription"/> is true.
    /// </summary>
    public string DmVoiceReplyMode { get; init; } = "text";

    /// <summary>
    /// Whether the bot advertises Discord DAVE (voice E2EE) support. Default true.
    /// Discord requires DAVE for non-stage voice as of March 2026 — setting this
    /// false makes the bot connect without E2EE and Discord may reject the voice
    /// join with close code 4017. Internal/experimental (cortex.yml only).
    /// </summary>
    public bool EnableVoiceDaveEncryption { get; init; } = true;

    /// <summary>
    /// Linear gain multiplier applied to all outgoing TTS audio on the Discord
    /// voice path, on top of any per-provider gain. Saturating clamp — overshoot
    /// clips to int16 min/max. 1.0 = no change. Use this to tune how loud the
    /// bot sounds in Discord calls without affecting local-voice output.
    /// </summary>
    public float OutputGain { get; init; } = 1.0f;

    /// <summary>The cortex-dialog sidecar's session endpoint when nothing is configured.</summary>
    public static readonly Uri DefaultDialogUri = new("ws://127.0.0.1:5400/v1/session");

    /// <summary>cortex-dialog session endpoint (<c>Discord:Voice:DialogUrl</c>).</summary>
    public Uri DialogUri { get; init; } = DefaultDialogUri;

    /// <summary>
    /// The secret (64 hex characters) shared with cortex-dialog for mutual authentication; set by the Bridge, not by
    /// configuration. Null: the Pipecat engine refuses to talk to any sidecar.
    /// </summary>
    public Func<string>? DialogKey { get; init; }

    /// <summary>Starts/restarts cortex-dialog (the Bridge's sidecar lifecycle); set by the Bridge, not by configuration.</summary>
    public Dialog.IDialogRecovery? DialogRecovery { get; init; }

    /// <summary>Where the sidecar's STT/TTS failures go (the Bridge's speech-sidecar watchdog); set by the Bridge.</summary>
    public Speech.ISpeechSidecarFaultListener? SpeechFaults { get; init; }
}
