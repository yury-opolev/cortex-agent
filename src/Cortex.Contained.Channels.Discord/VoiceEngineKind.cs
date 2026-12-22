namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// Which engine runs Discord voice turn-taking (<c>Discord:Voice:Engine</c>, restart-required).
/// Only the selected engine is constructed.
/// </summary>
public enum VoiceEngineKind
{
    /// <summary>In-process RMS VAD, LiveKit turn detector and streaming STT; the rollback from <see cref="Pipecat"/>.</summary>
    Legacy,

    /// <summary>The cortex-dialog sidecar (Pipecat: Silero VAD, Smart Turn v3) over a local WebSocket (the default).</summary>
    Pipecat,
}

/// <summary>Parses the configured engine name; only <c>legacy</c> selects <see cref="VoiceEngineKind.Legacy"/>.</summary>
public static class VoiceEngineOption
{
    public static VoiceEngineKind Parse(string? value)
        => string.Equals(value?.Trim(), "legacy", StringComparison.OrdinalIgnoreCase)
            ? VoiceEngineKind.Legacy
            : VoiceEngineKind.Pipecat;

    /// <summary>A name that is set but names no engine, so <see cref="Parse"/> fell back to the default.</summary>
    public static bool IsUnknown(string? value)
        => !string.IsNullOrWhiteSpace(value)
            && Parse(value) == VoiceEngineKind.Pipecat
            && !string.Equals(value.Trim(), "pipecat", StringComparison.OrdinalIgnoreCase);
}
