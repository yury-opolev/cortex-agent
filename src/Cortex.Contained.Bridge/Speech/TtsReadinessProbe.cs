using Cortex.Contained.Speech;
using Cortex.Contained.Speech.Tts;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>
/// Periodically refreshes the readiness of every uni-voices engine provider from
/// the sidecar's /health, so a stopped sidecar or an engine the sidecar was not
/// started with (missing from /health or not loaded) is unavailable for routing
/// and CompositeTtsEngine falls back to the default-language voice.
/// </summary>
public sealed partial class TtsReadinessProbe : BackgroundService
{
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(10);

    private readonly RemoteTtsProvider[] providers;
    private readonly ILogger<TtsReadinessProbe> logger;

    public TtsReadinessProbe(IEnumerable<ITtsProvider> providers, ILogger<TtsReadinessProbe> logger)
    {
        this.providers = [.. providers.OfType<RemoteTtsProvider>()];
        this.logger = logger;
    }

    /// <summary>One readiness poll of every engine. Extracted for testability. Never throws.</summary>
    internal async Task ProbeOnceAsync(CancellationToken cancellationToken)
    {
        foreach (var provider in this.providers)
        {
            try
            {
                await provider.CheckReadyAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
#pragma warning disable CA1031 // Defense-in-depth: a probe failure must not crash the loop.
            catch (Exception ex)
            {
                this.LogProbeError(provider.Name, ex.Message);
            }
#pragma warning restore CA1031
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(ProbeInterval);

        await this.ProbeOnceAsync(stoppingToken).ConfigureAwait(false);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await this.ProbeOnceAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "TTS readiness probe error for engine {Engine}: {Error}")]
    private partial void LogProbeError(string engine, string error);
}
