using System.Net;
using Cortex.Contained.Speech;
using Cortex.Contained.Speech.Tts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Speech.Tests.Tts;

public sealed class CompositeTtsEngineRemoteReadinessTests
{
    private sealed class SidecarHandler(string healthJson) : HttpMessageHandler
    {
        public List<string> SynthEngines { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/health")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(healthJson) };
            }

            var body = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            this.SynthEngines.Add(System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("engine").GetString()!);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([0, 1, 2, 3]) };
        }
    }

    private static RemoteTtsProvider Remote(SidecarHandler handler, string engine, TtsVoiceInfo voice) =>
        new(
            engine,
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost:8000") },
            NullLoggerFactory.Instance,
            [voice]);

    [Fact]
    public async Task SynthesizeAsync_ConfiguredEngineMissingFromHealth_FallsBackToDefaultLanguage()
    {
        var handler = new SidecarHandler(
            """{"ready":true,"engines":{"kokoro":{"loaded":true},"silero-v5-russian":{"loaded":true}}}""");
        var kokoro = Remote(handler, "kokoro", new TtsVoiceInfo("af_heart", "en", VoiceGender.Female));
        var roest = Remote(handler, "roest-da", new TtsVoiceInfo("nic", "da", VoiceGender.Female));
        foreach (var provider in new[] { kokoro, roest })
        {
            await provider.CheckReadyAsync();
        }

        using var engine = new CompositeTtsEngine(
            [kokoro, roest],
            "en",
            VoiceGender.Female,
            new Dictionary<string, LanguageVoiceConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["da"] = new() { MaleVoice = "roest-da:nic", FemaleVoice = "roest-da:nic" },
                ["en"] = new() { MaleVoice = "kokoro:af_heart", FemaleVoice = "kokoro:af_heart" },
            },
            NullLogger<CompositeTtsEngine>.Instance);

        Assert.False(roest.IsReady);
        var pcm = await engine.SynthesizeAsync("Hej med dig.", languageHint: "da");

        Assert.NotEmpty(pcm);
        Assert.Equal(["kokoro"], handler.SynthEngines);
    }
}
