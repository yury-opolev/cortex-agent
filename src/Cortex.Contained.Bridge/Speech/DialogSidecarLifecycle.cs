using Cortex.Contained.Channels.Discord;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>
/// Converges the dialog sidecar (cortex-dialog) with the Discord voice engine: it runs only when
/// <c>Discord:Voice:Engine=pipecat</c>. Starting waits (bounded) until <c>/health</c> answers, so
/// the log says when the engine is usable. Mirrors <see cref="SttSidecarLifecycle"/>: failures are
/// logged, never propagated, so fire-and-forget startup cannot fault.
/// </summary>
public sealed partial class DialogSidecarLifecycle
{
    private readonly IDialogComposeRunner runner;
    private readonly IDialogReadinessProbe probe;
    private readonly ILogger<DialogSidecarLifecycle> logger;
    private readonly TimeProvider time;

    public DialogSidecarLifecycle(
        IDialogComposeRunner runner, IDialogReadinessProbe probe, ILogger<DialogSidecarLifecycle> logger, TimeProvider? time = null)
    {
        this.runner = runner;
        this.probe = probe;
        this.logger = logger;
        this.time = time ?? TimeProvider.System;
    }

    /// <summary>Gap between readiness polls after a start.</summary>
    internal TimeSpan ReadyPollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Readiness polls before giving up (the image's own healthcheck keeps watching).</summary>
    internal int ReadyPollAttempts { get; init; } = 30;

    /// <summary>Whether the configured Discord voice engine needs cortex-dialog.</summary>
    public static bool IsWanted(DiscordChannelOptions? options) => options?.VoiceEngine == VoiceEngineKind.Pipecat;

    public async Task ReconcileAsync(bool enabled, CancellationToken cancellationToken)
    {
        try
        {
            var running = await this.runner.IsDialogRunningAsync(cancellationToken).ConfigureAwait(false);
            if (!enabled)
            {
                if (running)
                {
                    this.LogStopping();
                    await this.runner.StopDialogAsync(cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            if (!running)
            {
                this.LogStarting();
                if (!await this.runner.StartDialogAsync(cancellationToken).ConfigureAwait(false))
                {
                    this.LogStartFailed();
                    return;
                }
            }

            await this.WaitReadyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.LogReconcileFailed(ex.Message);
        }
    }

    private async Task WaitReadyAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < this.ReadyPollAttempts; attempt++)
        {
            if (await this.probe.IsReadyAsync(cancellationToken).ConfigureAwait(false))
            {
                this.LogReady();
                return;
            }

            await Task.Delay(this.ReadyPollInterval, this.time, cancellationToken).ConfigureAwait(false);
        }

        this.LogNotReady(this.ReadyPollAttempts);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "cortex-dialog sidecar down — starting it (Discord voice engine: pipecat)")]
    private partial void LogStarting();

    [LoggerMessage(Level = LogLevel.Information, Message = "Discord voice engine is not pipecat — stopping cortex-dialog")]
    private partial void LogStopping();

    [LoggerMessage(Level = LogLevel.Warning, Message = "cortex-dialog failed to start (docker compose --profile voice up -d dialog)")]
    private partial void LogStartFailed();

    [LoggerMessage(Level = LogLevel.Information, Message = "cortex-dialog ready")]
    private partial void LogReady();

    [LoggerMessage(Level = LogLevel.Warning, Message = "cortex-dialog not ready after {Attempts} polls; voice sessions will keep retrying")]
    private partial void LogNotReady(int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "cortex-dialog reconcile failed: {Error}")]
    private partial void LogReconcileFailed(string error);
}
