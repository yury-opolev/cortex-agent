namespace Cortex.Contained.Bridge.Speech;

/// <summary>
/// Narrow seam over the `docker compose` CLI for the dialog sidecar (cortex-dialog, container
/// <c>cortex-dialog</c>, profile <c>voice</c>). Implemented by <see cref="DockerComposeCommandRunner"/>.
/// </summary>
public interface IDialogComposeRunner
{
    /// <summary>`docker compose --profile voice up -d dialog`. Returns true on exit 0.</summary>
    Task<bool> StartDialogAsync(CancellationToken cancellationToken);

    /// <summary>`docker compose --profile voice stop dialog`. Returns true on exit 0.</summary>
    Task<bool> StopDialogAsync(CancellationToken cancellationToken);

    /// <summary>`up -d --force-recreate dialog`: a restart that also repairs a container started without the current key. Returns true on exit 0.</summary>
    Task<bool> RestartDialogAsync(CancellationToken cancellationToken);

    /// <summary>True if the `cortex-dialog` container is currently running.</summary>
    Task<bool> IsDialogRunningAsync(CancellationToken cancellationToken);
}

/// <summary>One bounded readiness poll of cortex-dialog's <c>GET /health</c>.</summary>
public interface IDialogReadinessProbe
{
    /// <summary>True when the sidecar answers 200 with <c>"status":"ok"</c>; never throws.</summary>
    Task<bool> IsReadyAsync(CancellationToken cancellationToken);
}
