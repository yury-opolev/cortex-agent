using Cortex.Contained.Bridge.Speech;
using Cortex.Contained.Speech;

namespace Cortex.Contained.Bridge.Tests.Speech;

public sealed class HttpSidecarReadinessProbeTests
{
    private sealed class ResetHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new IOException("connection reset during restart"));
    }

    [Fact]
    public async Task ConnectionReset_IsNotReadyRatherThanAbortingRecovery()
    {
        using var client = new HttpClient(new ResetHandler()) { BaseAddress = new Uri("http://localhost") };
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        var probe = new HttpSidecarReadinessProbe(factory);

        Assert.False(await probe.IsReadyAsync(SpeechSidecar.Stt, CancellationToken.None));
    }
}
