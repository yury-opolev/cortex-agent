using Cortex.Contained.Speech;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>
/// Cheap liveness check used after a watchdog restart: the restart is only a success
/// once the sidecar answers <c>/health</c> as ready again.
/// </summary>
public interface ISidecarReadinessProbe
{
    /// <summary>One bounded readiness poll. Returns false (never throws) when not ready.</summary>
    Task<bool> IsReadyAsync(SpeechSidecar sidecar, CancellationToken cancellationToken);
}
