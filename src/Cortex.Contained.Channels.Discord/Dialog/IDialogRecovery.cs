namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// Starts and restarts the cortex-dialog sidecar for the Pipecat engine. Implemented by the
/// Bridge's <c>DialogSidecarLifecycle</c> (docker compose); both calls wait, bounded, until
/// <c>/health</c> answers and never throw.
/// </summary>
public interface IDialogRecovery
{
    /// <summary>Starts cortex-dialog unless it runs (the warm-up when the owner joins voice). True once it is ready.</summary>
    Task<bool> EnsureRunningAsync(CancellationToken cancellationToken);

    /// <summary>Restarts cortex-dialog (the session lost it). True once it is ready again.</summary>
    Task<bool> RestartAsync(CancellationToken cancellationToken);
}
