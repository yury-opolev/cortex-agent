namespace Cortex.Contained.Speech.Tests;

internal sealed class TypedFaultRecorder : ISpeechSidecarFaultListener
{
    public List<(SpeechSidecar Sidecar, string Detail, SpeechSidecarFaultKind Kind)> Faults { get; } = [];

    public List<int> StatusFaults { get; } = [];

    public List<SpeechSidecar> Successes { get; } = [];

    public void OnSidecarFault(SpeechSidecar sidecar, string detail, int statusCode)
        => this.StatusFaults.Add(statusCode);

    public void OnSidecarFault(SpeechSidecar sidecar, string detail, SpeechSidecarFaultKind kind)
        => this.Faults.Add((sidecar, detail, kind));

    public void OnSidecarSuccess(SpeechSidecar sidecar) => this.Successes.Add(sidecar);
}

internal sealed class LegacyFaultRecorder : ISpeechSidecarFaultListener
{
    public List<int> StatusCodes { get; } = [];

    public void OnSidecarFault(SpeechSidecar sidecar, string detail, int statusCode) => this.StatusCodes.Add(statusCode);

    public void OnSidecarSuccess(SpeechSidecar sidecar)
    {
    }
}

internal sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
    : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => responder(request, cancellationToken);
}
