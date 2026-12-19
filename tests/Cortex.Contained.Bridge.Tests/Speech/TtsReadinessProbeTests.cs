using System.Net;
using Cortex.Contained.Bridge.Speech;
using Cortex.Contained.Speech;
using Cortex.Contained.Speech.Tts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Bridge.Tests.Speech;

public sealed class TtsReadinessProbeTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class ThrowingProvider : ITtsProvider
    {
        public string Name => "other";

        public IReadOnlyList<TtsVoiceInfo> Voices => [];

        public bool IsReady => true;

        public string StatusDetail => "ready";

        public AudioFormat OutputFormat => AudioFormat.Silero;

        public bool SupportsStreaming => false;

        public Task<byte[]> SynthesizeAsync(string text, string voiceName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<byte[]> SynthesizeStreamingAsync(
            string text, string voiceName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public void Dispose()
        {
        }
    }

    private static RemoteTtsProvider Remote(string engine, string healthJson) =>
        new(
            engine,
            new HttpClient(new StubHandler(_ => healthJson.Length == 0
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(healthJson) }))
            { BaseAddress = new Uri("http://localhost:8000") },
            NullLoggerFactory.Instance,
            [new TtsVoiceInfo("v", "en", VoiceGender.Female)]);

    private const string KokoroOnlyHealth =
        """{"ready":true,"engines":{"kokoro":{"loaded":true},"silero-v5-russian":{"loaded":false}}}""";

    private static TtsReadinessProbe Probe(params ITtsProvider[] providers) =>
        new(providers, NullLogger<TtsReadinessProbe>.Instance);

    [Fact]
    public async Task ProbeOnceAsync_ProbesEveryRemoteEngine_NotOnlyDanish()
    {
        var kokoro = Remote("kokoro", KokoroOnlyHealth);
        var silero = Remote("silero-v5-russian", KokoroOnlyHealth);
        var roest = Remote("roest-da", KokoroOnlyHealth);

        await Probe(kokoro, silero, roest).ProbeOnceAsync(CancellationToken.None);

        Assert.True(kokoro.IsReady);
        Assert.False(silero.IsReady);
        Assert.False(roest.IsReady);
    }

    [Fact]
    public async Task ProbeOnceAsync_UnreachableSidecar_MarksEveryEngineUnavailable()
    {
        var kokoro = Remote("kokoro", string.Empty);
        var silero = Remote("silero-v5-russian", string.Empty);

        await Probe(kokoro, silero).ProbeOnceAsync(CancellationToken.None);

        Assert.False(kokoro.IsReady);
        Assert.False(silero.IsReady);
    }

    [Fact]
    public async Task ProbeOnceAsync_NonRemoteProviderFault_DoesNotStopOtherProbes()
    {
        var kokoro = Remote("kokoro", KokoroOnlyHealth);

        await Probe(new ThrowingProvider(), kokoro).ProbeOnceAsync(CancellationToken.None);

        Assert.True(kokoro.IsReady);
    }
}
