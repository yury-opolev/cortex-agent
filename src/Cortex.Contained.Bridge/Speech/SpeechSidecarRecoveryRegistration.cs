using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Speech;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>DI wiring for the speech-sidecar watchdog (kept out of Program.cs).</summary>
public static class SpeechSidecarRecoveryRegistration
{
    /// <summary>
    /// Registers the /health readiness probe and the fault-recovery watchdog, wired to the
    /// live effective speech toggles so a disabled sidecar is never restarted.
    /// </summary>
    public static IServiceCollection AddSpeechSidecarRecovery(this IServiceCollection services)
    {
        services.AddSingleton<ISidecarReadinessProbe, HttpSidecarReadinessProbe>();
        return services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<BridgeConfig>();
            return new SpeechSidecarFaultRecovery(
                sp.GetRequiredService<IComposeCommandRunner>(),
                sp.GetRequiredService<ISttComposeRunner>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<ILogger<SpeechSidecarFaultRecovery>>(),
                sidecar => sidecar == SpeechSidecar.Stt
                    ? SpeechToggles.EffectiveStt(config.Speech)
                    : SpeechToggles.EffectiveTts(config.Speech),
                sp.GetRequiredService<ISidecarReadinessProbe>());
        });
    }
}
