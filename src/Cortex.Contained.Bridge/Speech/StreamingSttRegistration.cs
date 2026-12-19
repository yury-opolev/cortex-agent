using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Speech;
using Cortex.Contained.Speech.Stt;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>Registers the streaming STT wrapper around the single batch <see cref="ISpeechToText"/>.</summary>
internal static class StreamingSttRegistration
{
    // 8000 bytes = 0.25 s of 16 kHz mono 16-bit PCM: the cadence the LiveKit turn detector
    // needs from background partial passes (see WhisperStreamingSpeechToText).
    private const int PartialPassThresholdBytes = 8000;

    /// <summary>Validates <c>speech.stt.finalPass</c> eagerly so a typo fails at startup.</summary>
    public static IServiceCollection AddStreamingStt(this IServiceCollection services, SttConfig stt)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(stt);
        var finalPass = SttFinalPassModeParser.Parse(stt.FinalPass);
        return services.AddSingleton<IStreamingSpeechToText>(sp =>
            new WhisperStreamingSpeechToText(
                sp.GetRequiredService<ISpeechToText>(),
                sp.GetRequiredService<ILoggerFactory>().CreateLogger<WhisperStreamingSpeechToText>(),
                PartialPassThresholdBytes,
                finalPass));
    }
}