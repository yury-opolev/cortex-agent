using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Speech;
using Cortex.Contained.Speech.Tts;

namespace Cortex.Contained.Bridge.Speech;

internal sealed record LanguageConfigRejection(string Error, IReadOnlyList<string> Engines, bool RestartRequired);

/// <summary>
/// Validates and applies a TTS language-config save. A language that points at an
/// engine the running Bridge has no provider for cannot be hot-reloaded (the
/// composite engine would silently drop it), so such a save is rejected before
/// the config is mutated or persisted.
/// </summary>
internal static class LanguageConfigSave
{
    public static LanguageConfigRejection? TryApply(
        LanguageConfigRequest body,
        BridgeConfig config,
        IReadOnlyList<ITtsProvider>? providers,
        TtsEngineProfile profile,
        Action<BridgeConfig> persist,
        out Dictionary<string, LanguageVoiceConfig>? languageConfigs)
    {
        languageConfigs = null;
        var rejection = Validate(body.Languages!.Values, providers, profile);
        if (rejection is not null)
        {
            return rejection;
        }

        config.Speech.Tts.DefaultLanguage = body.DefaultLanguage ?? config.Speech.Tts.DefaultLanguage ?? "en";
        config.Speech.Tts.Languages.Clear();
        if (body.Languages.Count > 0)
        {
            languageConfigs = new Dictionary<string, LanguageVoiceConfig>(StringComparer.OrdinalIgnoreCase);
            foreach (var (lang, voiceConfig) in body.Languages)
            {
                config.Speech.Tts.Languages[lang] = new LanguageTtsConfig
                {
                    MaleVoice = voiceConfig.MaleVoice,
                    FemaleVoice = voiceConfig.FemaleVoice,
                };
                languageConfigs[lang] = new LanguageVoiceConfig
                {
                    MaleVoice = voiceConfig.MaleVoice,
                    FemaleVoice = voiceConfig.FemaleVoice,
                };
            }
        }

        persist(config);
        return null;
    }

    private static LanguageConfigRejection? Validate(
        IEnumerable<LanguageVoiceEntry> entries, IReadOnlyList<ITtsProvider>? providers, TtsEngineProfile profile)
    {
        if (providers is null)
        {
            return null;
        }

        var running = providers.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = entries
            .SelectMany(e => new[] { e.MaleVoice, e.FemaleVoice })
            .Select(TtsProviderCatalog.EngineOf)
            .Where(engine => engine.Length > 0 && !running.Contains(engine))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (missing.Count == 0)
        {
            return null;
        }

        var reasons = missing.Select(engine => Explain(engine, profile));
        return new LanguageConfigRejection(
            string.Join(' ', reasons), missing, missing.Any(TtsProviderCatalog.IsKnown));
    }

    private static string Explain(string engine, TtsEngineProfile profile)
    {
        if (!TtsProviderCatalog.IsKnown(engine))
        {
            return $"Unknown TTS engine '{engine}'; nothing was saved.";
        }

        return profile.Contains(engine)
            ? $"TTS engine '{engine}' is enabled but this Bridge started without it configured; nothing was saved. " +
              "Add it to speech.tts.languages in cortex.yml and restart the Bridge."
            : $"TTS engine '{engine}' is not enabled; nothing was saved. Set {TtsEngineProfile.EnvironmentVariable} " +
              $"to include it (e.g. kokoro,{engine},silero-v5-russian), restart uni-voices and the Bridge, " +
              "then add it to speech.tts.languages.";
    }
}
