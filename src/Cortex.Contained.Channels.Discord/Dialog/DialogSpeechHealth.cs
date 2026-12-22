using Cortex.Contained.Speech;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// STT/TTS outcomes reported by cortex-dialog: fed to the Bridge's speech-sidecar watchdog (which otherwise only sees
/// the Bridge's own requests), and, for speech the owner should have heard but did not, the Bridge's local notice.
/// Called on the engine's receive loop.
/// </summary>
internal sealed class DialogSpeechHealth(VoiceEngineContext context)
{
    /// <summary>Gap between two notices for speech that belongs to no turn (proactive, cues).</summary>
    internal static readonly TimeSpan NoticeGap = TimeSpan.FromSeconds(30);

    private const string Detail = "cortex-dialog";

    private string? lostTurnId;
    private DateTimeOffset? noticedAt;

    /// <summary>Part of the turn's reply was not synthesized.</summary>
    public bool Lost(string turnId) => this.lostTurnId == turnId;

    public void OnOk(SpeechOkMessage ok)
    {
        if (Sidecar(ok.Sidecar) is { } sidecar)
        {
            context.Config.SpeechFaults?.OnSidecarSuccess(sidecar);
        }
    }

    public void OnFault(SpeechFaultMessage fault)
    {
        if (Sidecar(fault.Sidecar) is not { } sidecar)
        {
            return;
        }

        if (Kind(fault.Kind) is { } kind)
        {
            context.Config.SpeechFaults?.OnSidecarFault(sidecar, Detail, kind);
        }

        if (sidecar == SpeechSidecar.Tts && fault.Lost)
        {
            this.Notice(fault.TurnId);
        }
    }

    private void Notice(string? turnId)
    {
        var now = context.Time.GetUtcNow();
        var said = turnId is null ? now - this.noticedAt < NoticeGap : turnId == this.lostTurnId;
        this.lostTurnId = turnId ?? this.lostTurnId;
        if (said)
        {
            return;
        }

        this.noticedAt = now;
        var russian = string.Equals(context.Handler.Language(), "ru", StringComparison.OrdinalIgnoreCase);
        context.Handler.SpeakLocally(
            russian ? PipecatVoiceEngine.SpeakingNoticeRussian : PipecatVoiceEngine.SpeakingNoticeEnglish,
            russian ? "ru" : "en");
    }

    private static SpeechSidecar? Sidecar(string name) => name switch
    {
        "stt" => SpeechSidecar.Stt,
        "tts" => SpeechSidecar.Tts,
        _ => null,
    };

    // "rejected" (4xx/429, the STT time budget) is not the sidecar's fault and never counts against it.
    private static SpeechSidecarFaultKind? Kind(string kind) => kind switch
    {
        "timeout" => SpeechSidecarFaultKind.Timeout,
        "http_error" => SpeechSidecarFaultKind.Server,
        "connection" => SpeechSidecarFaultKind.Transport,
        _ => null,
    };
}
