using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Speech;
using Cortex.Contained.Speech.Tts;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>
/// The uni-voices engines the Bridge can route to. English and Russian are the
/// supported profile and always present; the optional Danish engine is only
/// constructed (and its voices only advertised) when the speech config names it.
/// </summary>
internal static class TtsProviderCatalog
{
    private sealed record Engine(string Name, bool Optional, TtsVoiceInfo[] Voices);

    // Order is the provider order the composite engine has always seen.
    private static readonly Engine[] Engines =
    [
        new("kokoro", false,
        [
            new TtsVoiceInfo("af_heart", "en", VoiceGender.Female, "American — Heart"),
            new TtsVoiceInfo("am_adam", "en", VoiceGender.Male, "American — Adam"),
        ]),
        new("roest-da", true,
        [
            new TtsVoiceInfo("nic", "da", VoiceGender.Female, "Røst-v3 Danish (female)"),
            new TtsVoiceInfo("mic", "da", VoiceGender.Male, "Røst-v3 Danish (male)"),
        ]),
        new("silero-v5-russian", false,
        [
            new TtsVoiceInfo("kseniya", "ru", VoiceGender.Female, "Silero RU — Kseniya"),
            new TtsVoiceInfo("aidar", "ru", VoiceGender.Male, "Silero RU — Aidar"),
        ]),
    ];

    public static IReadOnlyList<ITtsProvider> Create(
        IEnumerable<LanguageTtsConfig> languages,
        TtsEngineProfile profile,
        Func<HttpClient> client,
        ILoggerFactory loggerFactory,
        ISpeechSidecarFaultListener? faultListener)
    {
        var referenced = languages
            .SelectMany(l => new[] { l.MaleVoice, l.FemaleVoice })
            .Select(EngineOf)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var providers = new List<ITtsProvider>();
        foreach (var engine in Engines.Where(e => !e.Optional || (profile.Contains(e.Name) && referenced.Contains(e.Name))))
        {
            var provider = new RemoteTtsProvider(engine.Name, client(), loggerFactory, engine.Voices, faultListener);
            if (engine.Optional)
            {
                provider.AssumeUnavailableUntilProbed();
            }

            providers.Add(provider);
        }

        return providers;
    }

    public static bool IsKnown(string engine) =>
        Engines.Any(e => string.Equals(e.Name, engine, StringComparison.OrdinalIgnoreCase));

    /// <summary>The engine a "engine:voice" reference points at; empty for a blank reference.</summary>
    public static string EngineOf(string? voiceRef) =>
        string.IsNullOrWhiteSpace(voiceRef) ? string.Empty : LanguageVoiceConfig.ParseVoiceReference(voiceRef.Trim()).ProviderName;
}
