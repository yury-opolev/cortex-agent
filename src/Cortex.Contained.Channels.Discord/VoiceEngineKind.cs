namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// Which engine runs Discord voice turn-taking (<c>Discord:Voice:Engine</c>, restart-required).
/// Only the selected engine is constructed.
/// </summary>
public enum VoiceEngineKind
{
    /// <summary>In-process RMS VAD, LiveKit turn detector and streaming STT (the default).</summary>
    Legacy,

    /// <summary>The cortex-dialog sidecar (Pipecat: Silero VAD, Smart Turn v3) over a local WebSocket.</summary>
    Pipecat,
}

/// <summary>Parses the configured engine name; anything but <c>pipecat</c> is <see cref="VoiceEngineKind.Legacy"/>.</summary>
public static class VoiceEngineOption
{
    public static VoiceEngineKind Parse(string? value)
        => string.Equals(value?.Trim(), "pipecat", StringComparison.OrdinalIgnoreCase)
            ? VoiceEngineKind.Pipecat
            : VoiceEngineKind.Legacy;
}
