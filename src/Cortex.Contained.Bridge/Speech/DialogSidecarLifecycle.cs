using Cortex.Contained.Channels.Discord;
using Cortex.Contained.Channels.Discord.Dialog;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>
/// Converges the dialog sidecar (cortex-dialog) with the Discord voice engine: it runs only when
/// <c>Discord:Voice:Engine=pipecat</c>. Starting always runs <c>compose up -d dialog</c>, which is a
/// no-op for an up-to-date container and recreates it when the pinned image changed (a deploy pulls
/// the new image, the Bridge restart picks it up). Starting and restarting wait (bounded) until
/// <c>/health</c> answers and are serialized. As <see cref="IDialogRecovery"/> the Pipecat engine
/// starts it on join (warm-up) and restarts it when a voice session loses it. Mirrors
/// <see cref="SttSidecarLifecycle"/>: failures are logged, never propagated.
/// </summary>
public sealed partial class DialogSidecarLifecycle : IDialogRecovery, IDisposable
{
    private static readonly TimeSpan RestartCooldown = TimeSpan.FromSeconds(10);

    private readonly IDialogComposeRunner runner;
    private readonly IDialogReadinessProbe probe;
    private readonly ILogger<DialogSidecarLifecycle> logger;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset? lastRestartAt;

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

    /// <summary>Bridge start: up (and recreated if its image changed) when wanted, stopped otherwise.</summary>
    public async Task ReconcileAsync(bool enabled, CancellationToken cancellationToken)
    {
        if (enabled)
        {
            await this.EnsureRunningAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await this.SerializedAsync(
            async ct =>
            {
                if (await this.runner.IsDialogRunningAsync(ct).ConfigureAwait(false))
                {
                    this.LogStopping();
                    await this.runner.StopDialogAsync(ct).ConfigureAwait(false);
                }

                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> EnsureRunningAsync(CancellationToken cancellationToken)
        => this.SerializedAsync(
            async ct =>
            {
                this.LogStarting();
                if (!await this.runner.StartDialogAsync(ct).ConfigureAwait(false))
                {
                    this.LogStartFailed();
                    return false;
                }

                return await this.WaitReadyAsync(ct).ConfigureAwait(false);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<bool> RestartAsync(CancellationToken cancellationToken)
        => this.SerializedAsync(
            async ct =>
            {
                // One lost connection makes every voice session ask: restart only what is really down, and not twice in a row.
                if (await this.probe.IsReadyAsync(ct).ConfigureAwait(false))
                {
                    return true;
                }

                if (this.lastRestartAt is { } restarted && this.time.GetUtcNow() - restarted < RestartCooldown)
                {
                    return true;
                }

                this.LogRestarting();
                var running = await this.runner.IsDialogRunningAsync(ct).ConfigureAwait(false);
                var done = running
                    ? await this.runner.RestartDialogAsync(ct).ConfigureAwait(false)
                    : await this.runner.StartDialogAsync(ct).ConfigureAwait(false);
                if (!done)
                {
                    this.LogStartFailed();
                    return false;
                }

                var ready = await this.WaitReadyAsync(ct).ConfigureAwait(false);
                if (ready)
                {
                    this.lastRestartAt = this.time.GetUtcNow();
                }

                return ready;
            },
            cancellationToken);

    public void Dispose() => this.gate.Dispose();

    private async Task<bool> SerializedAsync(Func<CancellationToken, Task<bool>> action, CancellationToken cancellationToken)
    {
        try
        {
            await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await action(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                this.gate.Release();
            }
        }
        catch (Exception ex)
        {
            this.LogReconcileFailed(ex.Message);
            return false;
        }
    }

    private async Task<bool> WaitReadyAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < this.ReadyPollAttempts; attempt++)
        {
            if (await this.probe.IsReadyAsync(cancellationToken).ConfigureAwait(false))
            {
                this.LogReady();
                return true;
            }

            await Task.Delay(this.ReadyPollInterval, this.time, cancellationToken).ConfigureAwait(false);
        }

        this.LogNotReady(this.ReadyPollAttempts);
        return false;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "cortex-dialog: compose up (Discord voice engine: pipecat; recreated if its image changed)")]
    private partial void LogStarting();

    [LoggerMessage(Level = LogLevel.Warning, Message = "cortex-dialog: restarting it for a voice session that lost it")]
    private partial void LogRestarting();

    [LoggerMessage(Level = LogLevel.Information, Message = "Discord voice engine is not pipecat — stopping cortex-dialog")]
    private partial void LogStopping();

    [LoggerMessage(Level = LogLevel.Warning, Message = "cortex-dialog failed to start (docker compose --profile voice up/restart dialog)")]
    private partial void LogStartFailed();

    [LoggerMessage(Level = LogLevel.Information, Message = "cortex-dialog ready")]
    private partial void LogReady();

    [LoggerMessage(Level = LogLevel.Warning, Message = "cortex-dialog not ready after {Attempts} polls; voice sessions will keep retrying")]
    private partial void LogNotReady(int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "cortex-dialog reconcile failed: {Error}")]
    private partial void LogReconcileFailed(string error);
}
