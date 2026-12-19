using Cortex.Contained.Bridge.Speech;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Speech;
using Cortex.Contained.Speech.Tts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Bridge.Tests.Speech;

public sealed class LanguageConfigSaveTests
{
    private static readonly IReadOnlyList<ITtsProvider> EnRuProviders = TtsProviderCatalog.Create(
        [],
        TtsEngineProfile.Default,
        () => new HttpClient { BaseAddress = new Uri("http://localhost:8000") },
        NullLoggerFactory.Instance,
        null);

    private static BridgeConfig ExistingConfig()
    {
        var config = new BridgeConfig();
        config.Speech.Tts.DefaultLanguage = "en";
        config.Speech.Tts.Languages["en"] = new LanguageTtsConfig
        {
            MaleVoice = "kokoro:am_adam",
            FemaleVoice = "kokoro:af_heart",
        };
        return config;
    }

    private static LanguageConfigRequest Request(string language, string male, string female) =>
        new()
        {
            DefaultLanguage = "en",
            Languages = new() { [language] = new LanguageVoiceEntry { MaleVoice = male, FemaleVoice = female } },
        };

    private static LanguageConfigRejection? Save(
        LanguageConfigRequest body, BridgeConfig config, TtsEngineProfile profile, List<string> persisted,
        IReadOnlyList<ITtsProvider>? providers = null) =>
        LanguageConfigSave.TryApply(
            body, config, providers ?? EnRuProviders, profile, _ => persisted.Add("saved"), out _);

    [Fact]
    public void TryApply_EnglishAndRussian_AppliesAndPersists()
    {
        var config = ExistingConfig();
        var persisted = new List<string>();
        var body = Request("ru", "silero-v5-russian:aidar", "silero-v5-russian:kseniya");

        var rejection = Save(body, config, TtsEngineProfile.Default, persisted);

        Assert.Null(rejection);
        Assert.Equal(["saved"], persisted);
        Assert.Equal("silero-v5-russian:aidar", config.Speech.Tts.Languages["ru"].MaleVoice);
        Assert.False(config.Speech.Tts.Languages.ContainsKey("en"));
    }

    [Fact]
    public void TryApply_DanishWithoutDanishProfile_RejectsWithoutSideEffects()
    {
        var config = ExistingConfig();
        var persisted = new List<string>();

        var rejection = Save(Request("da", "roest-da:mic", "roest-da:nic"), config, TtsEngineProfile.Default, persisted);

        Assert.NotNull(rejection);
        Assert.Equal(["roest-da"], rejection.Engines);
        Assert.Contains("UNIVOICES_ENGINES", rejection.Error, StringComparison.Ordinal);
        Assert.True(rejection.RestartRequired);
        Assert.Empty(persisted);
        Assert.Equal(["en"], config.Speech.Tts.Languages.Keys);
        Assert.Equal("en", config.Speech.Tts.DefaultLanguage);
    }

    [Fact]
    public void TryApply_DanishProfileButProviderNotConstructed_RejectsAndAsksForRestart()
    {
        var config = ExistingConfig();
        var persisted = new List<string>();
        var danishProfile = TtsEngineProfile.Parse("kokoro,roest-da,silero-v5-russian");

        var rejection = Save(Request("da", "roest-da:mic", "roest-da:nic"), config, danishProfile, persisted);

        Assert.NotNull(rejection);
        Assert.Contains("restart", rejection.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(persisted);
        Assert.Equal(["en"], config.Speech.Tts.Languages.Keys);
    }

    [Fact]
    public void TryApply_UnknownProvider_RejectsWithoutSideEffects()
    {
        var config = ExistingConfig();
        var persisted = new List<string>();

        var rejection = Save(Request("fr", "piper:a", "piper:b"), config, TtsEngineProfile.Default, persisted);

        Assert.NotNull(rejection);
        Assert.Equal(["piper"], rejection.Engines);
        Assert.Empty(persisted);
        Assert.Equal(["en"], config.Speech.Tts.Languages.Keys);
    }

    [Fact]
    public void TryApply_ExplicitDanishProfileWithRunningDanishProvider_Applies()
    {
        var config = ExistingConfig();
        var persisted = new List<string>();
        var danishProfile = TtsEngineProfile.Parse("kokoro,roest-da,silero-v5-russian");
        var providers = TtsProviderCatalog.Create(
            [new LanguageTtsConfig { MaleVoice = "roest-da:mic", FemaleVoice = "roest-da:nic" }],
            danishProfile,
            () => new HttpClient { BaseAddress = new Uri("http://localhost:8000") },
            NullLoggerFactory.Instance,
            null);

        var rejection = Save(Request("da", "roest-da:mic", "roest-da:nic"), config, danishProfile, persisted, providers);

        Assert.Null(rejection);
        Assert.Equal(["saved"], persisted);
        Assert.Equal("roest-da:nic", config.Speech.Tts.Languages["da"].FemaleVoice);
    }

    [Fact]
    public void TtsEngineProfile_UnsetOrBlank_IsEnglishAndRussianOnly()
    {
        foreach (var value in new string?[] { null, "", "  " })
        {
            var profile = TtsEngineProfile.Parse(value);
            Assert.True(profile.Contains("kokoro"));
            Assert.True(profile.Contains("silero-v5-russian"));
            Assert.False(profile.Contains("roest-da"));
        }
    }
}
