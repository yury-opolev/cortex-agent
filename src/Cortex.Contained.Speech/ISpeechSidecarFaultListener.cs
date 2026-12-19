namespace Cortex.Contained.Speech;

/// <summary>Identifies one of the GPU speech sidecars behind the Bridge.</summary>
public enum SpeechSidecar
{
    /// <summary>The uni-voices text-to-speech sidecar.</summary>
    Tts,

    /// <summary>The whisper-stt speech-to-text sidecar.</summary>
    Stt,
}

/// <summary>Why a request to a speech sidecar failed.</summary>
public enum SpeechSidecarFaultKind
{
    /// <summary>The sidecar answered with an HTTP 5xx.</summary>
    Server,

    /// <summary>The client's own HttpClient timeout elapsed (not a caller cancellation).</summary>
    Timeout,

    /// <summary>The connection could not be made or was refused/reset before a response.</summary>
    Transport,

    /// <summary>A response stream was empty, truncated, misaligned or broke mid-flight.</summary>
    Stream,
}

/// <summary>
/// Sink for per-request outcomes reported by the remote speech clients. Lets the host
/// detect a sidecar that is reachable and reporting itself healthy while every request
/// actually fails, and take a recovery action.
/// </summary>
/// <remarks>
/// Implementations are called on the speech hot path (once per utterance or sentence),
/// so they must be cheap, thread-safe and non-throwing — any real work belongs on a
/// background task owned by the implementation.
/// </remarks>
public interface ISpeechSidecarFaultListener
{
    /// <summary>Reports a request the sidecar rejected.</summary>
    /// <param name="sidecar">Which sidecar failed.</param>
    /// <param name="detail">Engine name or endpoint, for logging only.</param>
    /// <param name="statusCode">The HTTP status returned by the sidecar.</param>
    void OnSidecarFault(SpeechSidecar sidecar, string detail, int statusCode);

    /// <summary>
    /// Reports a non-HTTP-status failure (timeout, transport, broken stream). Caller or
    /// barge-in cancellation is never reported. The default forwards to the status-code
    /// overload as a 5xx so listeners written before kinds existed keep counting it.
    /// </summary>
    /// <param name="sidecar">Which sidecar failed.</param>
    /// <param name="detail">Engine name or endpoint, for logging only.</param>
    /// <param name="kind">What went wrong.</param>
    void OnSidecarFault(SpeechSidecar sidecar, string detail, SpeechSidecarFaultKind kind)
        => this.OnSidecarFault(sidecar, detail, kind switch
        {
            SpeechSidecarFaultKind.Timeout => 504,
            SpeechSidecarFaultKind.Transport => 503,
            SpeechSidecarFaultKind.Stream => 502,
            _ => 500,
        });

    /// <summary>Reports a request the sidecar served, clearing its fault streak.</summary>
    /// <param name="sidecar">Which sidecar succeeded.</param>
    void OnSidecarSuccess(SpeechSidecar sidecar);
}
