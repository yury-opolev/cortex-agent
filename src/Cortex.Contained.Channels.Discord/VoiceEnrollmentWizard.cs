using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// The voice-id enrollment wizard of one voice handler, for either engine. While it runs it owns the
/// channel: each finished utterance feeds capture only (agent bypassed, speaker-id gate and barge-in
/// suspended), and the wizard speaks scripted prompts through <c>speak</c> (the handler's proactive
/// path). An inactivity timeout releases the lock. Moved out of <see cref="DiscordVoiceHandler"/>.
/// </summary>
internal sealed partial class VoiceEnrollmentWizard : IDisposable
{
    private readonly VoiceHandlerConfig config;
    private readonly Func<string, CancellationToken, Task> speak;
    private readonly ILogger logger;
    private readonly Lock gate = new();
    private WizardEnrollmentSession? session;
    private Timer? timeoutTimer;
    private bool pending;

    public VoiceEnrollmentWizard(VoiceHandlerConfig config, Func<string, CancellationToken, Task> speak, ILogger logger)
    {
        this.config = config;
        this.speak = speak;
        this.logger = logger;
    }

    /// <summary>True while the wizard owns the channel.</summary>
    public bool IsActive
    {
        get
        {
            lock (this.gate)
            {
                return this.session is not null;
            }
        }
    }

    /// <summary>
    /// Begins the wizard: locks the channel, speaks the intro and first phrase, arms the inactivity
    /// timeout. No-op (logged) when the embedder or the submit delegate is not configured.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (this.config.SpeakerEmbedder is null || this.config.SubmitVoiceprintAsync is null)
        {
            this.LogWizardUnavailable(this.config.TenantId);
            return;
        }

        lock (this.gate)
        {
            if (this.session is not null)
            {
                return;
            }

            this.session = new WizardEnrollmentSession(
                this.config.SpeakerEmbedder,
                this.config.EnrollSamplesRequired,
                this.config.EnrollMatchesRequired,
                this.config.EnrollConfirmThreshold);
            this.ArmTimeout();
        }

        this.LogWizardStarted(this.config.TenantId);
        var line = WizardScriptMapper.LineFor(WizardPhase.Enrolling, 0, this.config.EnrollSamplesRequired, this.config.EnrollMatchesRequired);
        await this.speak(line.Text, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts the wizard the next time the linked user joins voice.</summary>
    public void ArmPending()
    {
        lock (this.gate)
        {
            this.pending = true;
        }
    }

    public async Task MaybeStartPendingAsync()
    {
        bool start;
        lock (this.gate)
        {
            start = this.pending;
            this.pending = false;
        }

        if (start)
        {
            await this.StartAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Releases the lock. True if a wizard was active (so callers don't double-fire end logic). Idempotent.</summary>
    public bool End()
    {
        lock (this.gate)
        {
            if (this.session is null)
            {
                return false;
            }

            this.session = null;
            this.timeoutTimer?.Dispose();
            this.timeoutTimer = null;
            this.pending = false;
            return true;
        }
    }

    public void Dispose() => this.End();

    /// <summary>A finished utterance: captured (true) while the wizard runs, otherwise left to the caller (false).</summary>
    public async Task<bool> TryCaptureAsync(ReadOnlyMemory<short> pcm16kShorts)
    {
        WizardEnrollmentSession? current;
        lock (this.gate)
        {
            current = this.session;
            if (current is null)
            {
                return false;
            }

            this.ArmTimeout(); // reset inactivity timer on each repeat
        }

        try
        {
            var result = await WizardTurnAdvancer.AdvanceAsync(
                current,
                pcm16kShorts,
                text => this.speak(text, CancellationToken.None),
                (vp, modelId) => this.config.SubmitVoiceprintAsync!(this.config.TenantId, vp, modelId),
                this.config.EnrollSamplesRequired,
                this.config.EnrollMatchesRequired,
                CancellationToken.None).ConfigureAwait(false);

            if (result == WizardAdvanceResult.Completed)
            {
                this.End();
                this.LogWizardCompleted(this.config.TenantId);
            }
        }
#pragma warning disable CA1031 // wizard capture must never crash the audio loop
        catch (Exception ex)
        {
            this.LogWizardCaptureFailed(this.config.TenantId, ex.Message);
            this.End();
        }
#pragma warning restore CA1031

        return true;
    }

    private void ArmTimeout()
    {
        // caller holds the gate
        this.timeoutTimer?.Dispose();
        this.timeoutTimer = new Timer(_ => this.OnTimeout(), null, this.config.EnrollTimeoutMs, Timeout.Infinite);
    }

    private void OnTimeout()
    {
        if (!this.End())
        {
            return;
        }

        this.LogWizardTimedOut(this.config.TenantId);
        _ = this.speak("I didn't catch enough to enroll your voice — run /voice-id enroll to try again.", CancellationToken.None);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-enroll-wizard: started tenant={TenantId}")]
    private partial void LogWizardStarted(string tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-enroll-wizard: completed tenant={TenantId}")]
    private partial void LogWizardCompleted(string tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-enroll-wizard: timed out tenant={TenantId}")]
    private partial void LogWizardTimedOut(string tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-enroll-wizard: unavailable (no embedder/submit) tenant={TenantId}")]
    private partial void LogWizardUnavailable(string tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-enroll-wizard: capture failed tenant={TenantId} error={Error}")]
    private partial void LogWizardCaptureFailed(string tenantId, string error);
}
