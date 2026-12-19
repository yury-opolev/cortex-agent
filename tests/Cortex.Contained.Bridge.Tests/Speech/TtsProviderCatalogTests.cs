using Cortex.Contained.Bridge.Speech;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Speech;
using Cortex.Contained.Speech.Tts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Bridge.Tests.Speech;

public sealed class TtsProviderCatalogTests
{
    private const string DanishProfile = "kokoro,roest-da,silero-v5-russian";

    private static IReadOnlyList<ITtsProvider> Create(string? profile, params LanguageTtsConfig[] languages) =>
        TtsProviderCatalog.Create(
            languages,
            TtsEngineProfile.Parse(profile),
            () => new HttpClient { BaseAddress = new Uri("http://localhost:8000") },
            NullLoggerFactory.Instance,
            faultListener: null);

    private static LanguageTtsConfig Voice(string male, string female) =>
        new() { MaleVoice = male, FemaleVoice = female };

    private static string[] Describe(IEnumerable<ITtsProvider> providers) =>
        [.. providers.SelectMany(p => p.Voices.Select(v => $"{p.Name}:{v.Name}:{v.Language}:{v.Gender}"))];

    [Fact]
    public void Create_DefaultProfile_ExposesOnlyTheUnchangedEnglishAndRussianVoices()
    {
        var providers = Create(null, Voice("kokoro:am_adam", "kokoro:af_heart"));

        Assert.Equal(
            [
                "kokoro:af_heart:en:Female",
                "kokoro:am_adam:en:Male",
                "silero-v5-russian:kseniya:ru:Female",
                "silero-v5-russian:aidar:ru:Male",
            ],
            Describe(providers));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("kokoro,silero-v5-russian")]
    public void Create_DanishConfiguredWithoutDanishProfile_DoesNotAdvertiseDanish(string? profile)
    {
        var providers = Create(profile, Voice("roest-da:mic", "roest-da:nic"));

        Assert.Equal(["kokoro", "silero-v5-russian"], providers.Select(p => p.Name));
    }

    [Fact]
    public void Create_DanishProfileWithoutDanishConfig_DoesNotAdvertiseDanish()
    {
        var providers = Create(DanishProfile, Voice("kokoro:am_adam", "kokoro:af_heart"));

        Assert.Equal(["kokoro", "silero-v5-russian"], providers.Select(p => p.Name));
    }

    [Fact]
    public void Create_DanishProfileAndConfig_OptsInInCatalogOrderAndStartsUnavailable()
    {
        var providers = Create(DanishProfile, Voice("ROEST-DA:mic", "roest-da:nic"));

        Assert.Equal(["kokoro", "roest-da", "silero-v5-russian"], providers.Select(p => p.Name));
        Assert.Contains("roest-da:nic:da:Female", Describe(providers));
        Assert.Contains("roest-da:mic:da:Male", Describe(providers));
        Assert.False(providers.Single(p => p.Name == "roest-da").IsReady);
        Assert.True(providers.Single(p => p.Name == "kokoro").IsReady);
    }

    [Fact]
    public void Create_UnknownEngineReference_IsIgnored()
    {
        var providers = Create(null, Voice("piper:x", "piper:y"));

        Assert.Equal(["kokoro", "silero-v5-russian"], providers.Select(p => p.Name));
    }
}
