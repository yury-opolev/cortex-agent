namespace Cortex.Contained.Speech;

/// <summary>
/// Maps a failed sidecar call onto a fault kind. Returns null when the failure is the
/// caller's own cancellation (barge-in, shutdown, finalization budget): that is never
/// the sidecar's fault and must not feed its restart watchdog.
/// </summary>
internal static class SpeechFaultClassifier
{
    public static SpeechSidecarFaultKind? Classify(Exception ex, bool duringStream, CancellationToken caller)
    {
        if (caller.IsCancellationRequested && ex is OperationCanceledException)
        {
            return null;
        }

        return ex switch
        {
            OperationCanceledException or TimeoutException => SpeechSidecarFaultKind.Timeout,
            InvalidDataException or System.Text.Json.JsonException => SpeechSidecarFaultKind.Stream,
            IOException => SpeechSidecarFaultKind.Stream,
            HttpRequestException when duringStream => SpeechSidecarFaultKind.Stream,
            HttpRequestException => SpeechSidecarFaultKind.Transport,
            _ => null,
        };
    }

    /// <summary>Reports <paramref name="ex"/> to the listener when it is a genuine sidecar fault.</summary>
    public static void Report(
        ISpeechSidecarFaultListener? listener,
        SpeechSidecar sidecar,
        string detail,
        Exception ex,
        bool duringStream,
        CancellationToken caller)
    {
        if (Classify(ex, duringStream, caller) is { } kind)
        {
            listener?.OnSidecarFault(sidecar, detail, kind);
        }
    }
}
