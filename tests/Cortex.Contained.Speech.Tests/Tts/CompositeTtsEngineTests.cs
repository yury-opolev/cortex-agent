using Cortex.Contained.Speech;
using Cortex.Contained.Speech.Tts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Speech.Tests.Tts;

public sealed class CompositeTtsEngineTests
{
    [Fact]
    public async Task VoiceReferences_AreTheConfiguredVoicesOfTheCurrentGender()
    {
        var kokoro = new RecordingTtsProvider("kokoro", [], AudioFormat.Silero);
        var silero = new RecordingTtsProvider("silero-v5-russian", [], AudioFormat.Silero);
        var languages = new Dictionary<string, LanguageVoiceConfig>
        {
            ["en"] = new() { MaleVoice = "kokoro:am_adam", FemaleVoice = "kokoro:af_heart" },
            ["ru"] = new() { MaleVoice = "silero-v5-russian:aidar", FemaleVoice = "silero-v5-russian:kseniya" },
        };
        using var engine = new CompositeTtsEngine([kokoro, silero], "en", VoiceGender.Male, languages, NullLogger<CompositeTtsEngine>.Instance);

        Assert.Equal("kokoro:am_adam", engine.VoiceReferences["en"]);
        Assert.Equal("silero-v5-russian:aidar", engine.VoiceReferences["ru"]);

        await engine.ReloadLanguageConfigAsync("en", VoiceGender.Female, languages);
        Assert.Equal("silero-v5-russian:kseniya", engine.VoiceReferences["ru"]);
    }

    /// <summary>Minimal recording <see cref="ITtsProvider"/> double for routing tests.</summary>
    private sealed class RecordingTtsProvider : ITtsProvider
    {
        private readonly AudioFormat outputFormat;

        public RecordingTtsProvider(string name, IReadOnlyList<TtsVoiceInfo> voices, AudioFormat outputFormat)
        {
            this.Name = name;
            this.Voices = voices;
            this.outputFormat = outputFormat;
        }

        public string Name { get; }

        public IReadOnlyList<TtsVoiceInfo> Voices { get; }

        public bool Ready { get; set; } = true;

        public bool IsReady => this.Ready;

        public string StatusDetail => "ready";

        public AudioFormat OutputFormat => this.outputFormat;

        public bool SupportsStreaming => true;

        public string? LastVoiceName { get; private set; }

        public int SynthesizeCallCount { get; private set; }

        public Task<byte[]> SynthesizeAsync(string text, string voiceName, CancellationToken cancellationToken = default)
        {
            this.LastVoiceName = voiceName;
            this.SynthesizeCallCount++;

            // Return a small non-empty PCM buffer (one 16-bit sample) so the
            // engine's resample path has something to work with.
            return Task.FromResult(new byte[] { 0x00, 0x01 });
        }

        public async IAsyncEnumerable<byte[]> SynthesizeStreamingAsync(
            string text,
            string voiceName,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            this.LastVoiceName = voiceName;
            this.SynthesizeCallCount++;
            yield return new byte[] { 0x00, 0x01 };
            await Task.CompletedTask.ConfigureAwait(false);
        }

        public void Dispose()
        {
        }
    }

    private sealed class NoSpeechProvider(AudioFormat format, string name = "kokoro", string language = "en") : ITtsProvider
    {
        public string Name => name;

        public IReadOnlyList<TtsVoiceInfo> Voices { get; } = [new TtsVoiceInfo("voice", language, VoiceGender.Female)];

        public bool IsReady => true;

        public string StatusDetail => "ready";

        public AudioFormat OutputFormat => format;

        public bool SupportsStreaming => true;

        public Task<byte[]> SynthesizeAsync(string text, string voiceName, CancellationToken cancellationToken = default)
            => Task.FromResult(TtsAudio.NoSpeech);

        public async IAsyncEnumerable<byte[]> SynthesizeStreamingAsync(
            string text, string voiceName, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return TtsAudio.NoSpeech;
            await Task.CompletedTask.ConfigureAwait(false);
        }

        public void Dispose()
        {
        }
    }

    [Theory]
    [InlineData(24000)]
    [InlineData(48000)]
    public async Task NoSpeechFromTheProvider_PassesThroughBatchAndStreamingUnchanged(int providerRate)
    {
        var format = providerRate == 48000 ? AudioFormat.Silero : AudioFormat.Kokoro;
        using var engine = new CompositeTtsEngine(
            [new NoSpeechProvider(format)],
            defaultLanguage: "en",
            gender: VoiceGender.Female,
            languageConfigs: null,
            logger: NullLogger<CompositeTtsEngine>.Instance);

        var batch = await engine.SynthesizeAsync("?!");
        var streamed = new List<byte[]>();
        await foreach (var chunk in engine.SynthesizeStreamingAsync("?!"))
        {
            streamed.Add(chunk);
        }

        Assert.True(TtsAudio.IsNoSpeech(batch));
        Assert.All(streamed, c => Assert.True(TtsAudio.IsNoSpeech(c)));
    }

    private static CompositeTtsEngine RussianNoSpeechEngine(RecordingTtsProvider defaultEnglish)
    {
        var configs = new Dictionary<string, LanguageVoiceConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["ru"] = new LanguageVoiceConfig { MaleVoice = "silero-v5-russian:voice", FemaleVoice = "silero-v5-russian:voice" },
            ["en"] = new LanguageVoiceConfig { MaleVoice = "kokoro:af_heart", FemaleVoice = "kokoro:af_heart" },
        };
        return new CompositeTtsEngine(
            [new NoSpeechProvider(AudioFormat.Silero, "silero-v5-russian", "ru"), defaultEnglish],
            defaultLanguage: "en",
            gender: VoiceGender.Female,
            languageConfigs: configs,
            logger: NullLogger<CompositeTtsEngine>.Instance);
    }

    [Fact]
    public async Task NoSpeechFromANonDefaultProvider_IsReturnedAsIsAndNeverFallsBackToTheDefaultVoice()
    {
        var english = new RecordingTtsProvider("kokoro", [new TtsVoiceInfo("af_heart", "en", VoiceGender.Female)], AudioFormat.Kokoro);
        using var engine = RussianNoSpeechEngine(english);

        var batch = await engine.SynthesizeAsync("Привет, как дела?");
        var streamed = new List<byte[]>();
        await foreach (var chunk in engine.SynthesizeStreamingAsync("Привет, как дела?"))
        {
            streamed.Add(chunk);
        }

        Assert.True(TtsAudio.IsNoSpeech(batch));
        Assert.NotEmpty(streamed);
        Assert.All(streamed, c => Assert.True(TtsAudio.IsNoSpeech(c)));
        Assert.Equal(0, english.SynthesizeCallCount);
    }

    [Fact]
    public async Task SynthesizeAsync_DanishText_RoutesToDanishProvider()
    {
        var danishProvider = new RecordingTtsProvider(
            "roest-da",
            [new TtsVoiceInfo("mic", "da", VoiceGender.Female)],
            AudioFormat.Kokoro);

        var englishProvider = new RecordingTtsProvider(
            "kokoro",
            [new TtsVoiceInfo("af_heart", "en", VoiceGender.Female)],
            AudioFormat.Kokoro);

        var languageConfigs = new Dictionary<string, LanguageVoiceConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["da"] = new LanguageVoiceConfig { MaleVoice = "roest-da:nic", FemaleVoice = "roest-da:mic" },
            ["en"] = new LanguageVoiceConfig { MaleVoice = "kokoro:af_heart", FemaleVoice = "kokoro:af_heart" },
        };

        using var engine = new CompositeTtsEngine(
            [danishProvider, englishProvider],
            defaultLanguage: "en",
            gender: VoiceGender.Female,
            languageConfigs: languageConfigs,
            logger: NullLogger<CompositeTtsEngine>.Instance);

        var pcm = await engine.SynthesizeAsync("Hej, hvordan går det med dig i dag?");

        Assert.NotEmpty(pcm);
        Assert.Equal(1, danishProvider.SynthesizeCallCount);
        Assert.Equal(0, englishProvider.SynthesizeCallCount);
        Assert.Equal("mic", danishProvider.LastVoiceName);
    }

    [Fact]
    public async Task DanishText_ProviderNotReady_FallsBackToDefaultVoice()
    {
        var danishProvider = new RecordingTtsProvider(
            "roest-da",
            [new TtsVoiceInfo("mic", "da", VoiceGender.Female)],
            AudioFormat.Kokoro)
        {
            Ready = false,
        };

        var englishProvider = new RecordingTtsProvider(
            "kokoro",
            [new TtsVoiceInfo("af_heart", "en", VoiceGender.Female)],
            AudioFormat.Kokoro);

        var languageConfigs = new Dictionary<string, LanguageVoiceConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["da"] = new LanguageVoiceConfig { MaleVoice = "roest-da:nic", FemaleVoice = "roest-da:mic" },
            ["en"] = new LanguageVoiceConfig { MaleVoice = "kokoro:af_heart", FemaleVoice = "kokoro:af_heart" },
        };

        using var engine = new CompositeTtsEngine(
            [danishProvider, englishProvider],
            defaultLanguage: "en",
            gender: VoiceGender.Female,
            languageConfigs: languageConfigs,
            logger: NullLogger<CompositeTtsEngine>.Instance);

        var pcm = await engine.SynthesizeAsync("Hej, hvordan går det med dig i dag?");

        Assert.NotEmpty(pcm);
        Assert.Equal(0, danishProvider.SynthesizeCallCount);
        Assert.Equal(1, englishProvider.SynthesizeCallCount);
        Assert.Equal("af_heart", englishProvider.LastVoiceName);
    }

    [Fact]
    public async Task DanishText_ProviderBecomesReady_RoutesToDanish()
    {
        var danishProvider = new RecordingTtsProvider(
            "roest-da",
            [new TtsVoiceInfo("mic", "da", VoiceGender.Female)],
            AudioFormat.Kokoro)
        {
            Ready = false,
        };

        var englishProvider = new RecordingTtsProvider(
            "kokoro",
            [new TtsVoiceInfo("af_heart", "en", VoiceGender.Female)],
            AudioFormat.Kokoro);

        var languageConfigs = new Dictionary<string, LanguageVoiceConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["da"] = new LanguageVoiceConfig { MaleVoice = "roest-da:nic", FemaleVoice = "roest-da:mic" },
            ["en"] = new LanguageVoiceConfig { MaleVoice = "kokoro:af_heart", FemaleVoice = "kokoro:af_heart" },
        };

        using var engine = new CompositeTtsEngine(
            [danishProvider, englishProvider],
            defaultLanguage: "en",
            gender: VoiceGender.Female,
            languageConfigs: languageConfigs,
            logger: NullLogger<CompositeTtsEngine>.Instance);

        const string danishText = "Hej, hvordan går det med dig i dag?";

        // First call: Danish provider not ready → falls back to default voice.
        await engine.SynthesizeAsync(danishText);
        Assert.Equal(0, danishProvider.SynthesizeCallCount);
        Assert.Equal(1, englishProvider.SynthesizeCallCount);

        // Container warms up — provider becomes ready WITHOUT rebuilding the engine.
        danishProvider.Ready = true;

        // Next call must route to Danish, proving readiness is read live.
        await engine.SynthesizeAsync(danishText);
        Assert.Equal(1, danishProvider.SynthesizeCallCount);
        Assert.Equal("mic", danishProvider.LastVoiceName);
        Assert.Equal(1, englishProvider.SynthesizeCallCount);
    }

    private static RecordingTtsProvider RoestWithBothGenders() => new(
        "roest-da",
        [new TtsVoiceInfo("mic", "da", VoiceGender.Female), new TtsVoiceInfo("nic", "da", VoiceGender.Male)],
        AudioFormat.Kokoro);

    private static Dictionary<string, LanguageVoiceConfig> DaEnConfigs() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["da"] = new LanguageVoiceConfig { MaleVoice = "roest-da:nic", FemaleVoice = "roest-da:mic" },
        ["en"] = new LanguageVoiceConfig { MaleVoice = "kokoro:am_adam", FemaleVoice = "kokoro:af_heart" },
    };

    [Fact]
    public async Task FemaleGender_PicksConfiguredFemaleVoice()
    {
        var roest = RoestWithBothGenders();
        var kokoro = new RecordingTtsProvider(
            "kokoro",
            [new TtsVoiceInfo("af_heart", "en", VoiceGender.Female), new TtsVoiceInfo("am_adam", "en", VoiceGender.Male)],
            AudioFormat.Kokoro);

        using var engine = new CompositeTtsEngine(
            [roest, kokoro], "en", VoiceGender.Female, DaEnConfigs(), NullLogger<CompositeTtsEngine>.Instance);

        await engine.SynthesizeAsync("Hej, hvordan går det med dig i dag?");

        Assert.Equal("mic", roest.LastVoiceName); // female slot, not nic
    }

    [Fact]
    public async Task MaleGender_PicksConfiguredMaleVoice()
    {
        var roest = RoestWithBothGenders();
        var kokoro = new RecordingTtsProvider(
            "kokoro",
            [new TtsVoiceInfo("af_heart", "en", VoiceGender.Female), new TtsVoiceInfo("am_adam", "en", VoiceGender.Male)],
            AudioFormat.Kokoro);

        using var engine = new CompositeTtsEngine(
            [roest, kokoro], "en", VoiceGender.Male, DaEnConfigs(), NullLogger<CompositeTtsEngine>.Instance);

        await engine.SynthesizeAsync("Hej, hvordan går det med dig i dag?");

        Assert.Equal("nic", roest.LastVoiceName); // male slot
    }

    [Fact]
    public async Task ConfiguredLanguage_UnknownProvider_NotRoutable_FallsBackToDefault()
    {
        // da is configured but points at a provider that isn't registered →
        // it must NOT be in the routing map, so Danish text falls back to en.
        var kokoro = new RecordingTtsProvider(
            "kokoro",
            [new TtsVoiceInfo("af_heart", "en", VoiceGender.Female)],
            AudioFormat.Kokoro);

        var configs = new Dictionary<string, LanguageVoiceConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["da"] = new LanguageVoiceConfig { MaleVoice = "ghost:x", FemaleVoice = "ghost:x" }, // 'ghost' not registered
            ["en"] = new LanguageVoiceConfig { MaleVoice = "kokoro:af_heart", FemaleVoice = "kokoro:af_heart" },
        };

        using var engine = new CompositeTtsEngine(
            [kokoro], "en", VoiceGender.Female, configs, NullLogger<CompositeTtsEngine>.Instance);

        await engine.SynthesizeAsync("Hej, hvordan går det med dig i dag?");

        Assert.Equal(1, kokoro.SynthesizeCallCount);
        Assert.Equal("af_heart", kokoro.LastVoiceName);
    }
}
