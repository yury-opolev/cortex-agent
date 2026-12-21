using System.Buffers.Binary;
using Cortex.Contained.Channels.Discord.Dialog;
using Cortex.Contained.Speech;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// Wakes the speech sidecars when the owner joins voice, so the first reply does not pay the
/// cold start after their idle unload (3–16 s measured). Fire-and-forget: one STT
/// transcription of a quiet tone and one short TTS synthesis, results discarded, and with the
/// Pipecat engine cortex-dialog is started if it is not running (spec §4.6), at most once
/// per <see cref="MinInterval"/> per handler (one handler per tenant). Never blocks the join;
/// failures are logged only.
/// </summary>
internal sealed partial class VoiceWarmup
{
    internal static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);
    private static readonly byte[] WarmupPcm = CreateWarmupPcm();

    private readonly ISpeechToText stt;
    private readonly ITextToSpeech tts;
    private readonly TimeProvider timeProvider;
    private readonly ILogger logger;
    private readonly Func<string?> languageHint;
    private readonly IDialogRecovery? dialog;
    private readonly object gate = new();
    private DateTimeOffset? lastStartedAt;

    public VoiceWarmup(ISpeechToText stt, ITextToSpeech tts, TimeProvider timeProvider, ILogger logger, Func<string?>? languageHint = null, IDialogRecovery? dialog = null)
    {
        this.stt = stt;
        this.tts = tts;
        this.timeProvider = timeProvider;
        this.logger = logger;
        this.languageHint = languageHint ?? (static () => null);
        this.dialog = dialog;
    }

    /// <summary>
    /// Starts a warm-up unless one started less than <see cref="MinInterval"/> ago. Returns the
    /// background task (it never faults), or <see langword="null"/> when throttled.
    /// </summary>
    public Task? TryStart(string trigger)
    {
        var now = this.timeProvider.GetUtcNow();
        lock (this.gate)
        {
            if (this.lastStartedAt is { } last && now - last < MinInterval)
            {
                return null;
            }

            this.lastStartedAt = now;
        }

        this.LogWarmupStarted(trigger);
        return Task.Run(this.RunAsync);
    }

    /// <summary>
    /// Half a second of a quiet 220 Hz tone, 16 kHz mono 16-bit (RMS ≈ 0.035). It must be above
    /// whisper-stt's silence gate (RMS 0.005): pure silence is answered without loading the model.
    /// </summary>
    internal static byte[] CreateWarmupPcm()
    {
        const int sampleRate = 16000;
        const int samples = sampleRate / 2;
        var pcm = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
        {
            var value = (short)(0.05 * short.MaxValue * Math.Sin(2 * Math.PI * 220 * i / sampleRate));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), value);
        }

        return pcm;
    }

    private async Task RunAsync()
    {
        var started = this.timeProvider.GetTimestamp();
        var results = await Task.WhenAll(this.WarmSttAsync(), this.WarmTtsAsync(), this.WarmDialogAsync()).ConfigureAwait(false);
        var elapsedMs = (long)this.timeProvider.GetElapsedTime(started).TotalMilliseconds;
        this.LogWarmupFinished(results[0], results[1], results[2], elapsedMs);
    }

    private Task<string> WarmSttAsync()
        => this.GuardAsync("stt", ct => this.stt.TranscribeAsync(WarmupPcm, ct));

    private Task<string> WarmTtsAsync()
    {
        var language = this.languageHint();
        var phrase = string.Equals(language, "ru", StringComparison.OrdinalIgnoreCase) ? "Привет." : "Hi.";
        return this.GuardAsync("tts", ct => this.tts.SynthesizeAsync(phrase, language, ct));
    }

    private Task<string> WarmDialogAsync()
        => this.dialog is { } recovery
            ? this.GuardAsync("dialog", async _ =>
            {
                // Not cancelled by the call timeout: a compose start must not be killed half-way; the lifecycle bounds itself.
                if (!await recovery.EnsureRunningAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    throw new TimeoutException("cortex-dialog is not ready");
                }
            })
            : Task.FromResult("off");

    private async Task<string> GuardAsync(string sidecar, Func<CancellationToken, Task> call)
    {
        using var timeout = new CancellationTokenSource(CallTimeout, this.timeProvider);
        try
        {
            await call(timeout.Token).ConfigureAwait(false);
            return "ok";
        }
#pragma warning disable CA1031 // A warm-up must never fault the join; the failure is logged and dropped.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            this.LogWarmupFailed(sidecar, ex.GetType().Name, ex.Message);
            return "failed";
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-warmup: started trigger={Trigger}")]
    private partial void LogWarmupStarted(string trigger);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-warmup: done stt={Stt} tts={Tts} dialog={Dialog} ms={ElapsedMs}")]
    private partial void LogWarmupFinished(string stt, string tts, string dialog, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-warmup: {Sidecar} warm-up failed ({ErrorType}): {Reason}")]
    private partial void LogWarmupFailed(string sidecar, string errorType, string reason);
}
