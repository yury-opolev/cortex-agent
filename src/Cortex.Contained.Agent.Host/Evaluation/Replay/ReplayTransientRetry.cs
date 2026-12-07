using Cortex.Contained.Agent.Host.Evaluation.Labelling;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>
/// Retries one replay step (digest merge, working-memory update, generation, hygiene check, judgement) whose failure is
/// transient — the step signals it with <see cref="ReplayTransientFailureException"/> (provider error, timeout, HTTP
/// 429/5xx, transport) or <see cref="LabellingTransportException"/> — up to <c>retries</c> times, waiting the backoff
/// steps in between (the last step repeats). When every retry failed the last failure propagates and the run stops
/// resumably. A budget stop, a data-caused failure and cancellation are never retried. Nothing is cached before a step
/// succeeds, so a retry repeats exactly the failed call. Logs carry the step name and counts only.
/// </summary>
internal sealed partial class ReplayTransientRetry
{
    private readonly int retries;
    private readonly IReadOnlyList<TimeSpan> backoff;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly ILogger logger;

    /// <param name="retries">Retries after the first attempt (0 = none).</param>
    /// <param name="backoff">Wait before retry 1, 2, …; the last one repeats.</param>
    /// <param name="delay">Waits (tests pass a recorder).</param>
    /// <param name="logger">Retry warnings; null = none.</param>
    public ReplayTransientRetry(int retries, IReadOnlyList<TimeSpan> backoff, Func<TimeSpan, CancellationToken, Task> delay, ILogger? logger = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(retries);
        ArgumentNullException.ThrowIfNull(backoff);
        ArgumentNullException.ThrowIfNull(delay);
        if (retries > 0 && backoff.Count == 0)
        {
            throw new ArgumentException("Retries need at least one backoff step.", nameof(backoff));
        }

        this.retries = retries;
        this.backoff = backoff;
        this.delay = delay;
        this.logger = logger ?? NullLogger.Instance;
    }

    /// <summary>No retries: the first transient failure propagates.</summary>
    public static ReplayTransientRetry None { get; } = new(0, [], static (_, _) => Task.CompletedTask);

    /// <summary>Runs <paramref name="step"/>, retrying it on a transient failure as the class describes.</summary>
    /// <param name="stage">Names the step in logs (<c>digest merge</c>, <c>generation</c>, …).</param>
    public async Task<T> RunAsync<T>(string stage, Func<CancellationToken, Task<T>> step, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(step);
        for (var retry = 0; ; retry++)
        {
            try
            {
                return await step(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ReplayTransientFailureException or LabellingTransportException
                && retry < this.retries
                && !cancellationToken.IsCancellationRequested
                && !IsDataCaused(ex))
            {
                var wait = this.backoff[Math.Min(retry, this.backoff.Count - 1)];
                this.LogRetry(stage, retry + 1, this.retries, (int)wait.TotalSeconds);
                await this.delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Replay {Stage} failed transiently; retry {Retry}/{Retries} in {DelaySeconds} s")]
    private partial void LogRetry(string stage, int retry, int retries, int delaySeconds);

    // A request the provider rejects (HTTP 400/413/422) would fail the same way again.
    private static bool IsDataCaused(Exception ex)
    {
        var label = ex switch
        {
            ReplayTransientFailureException transient => transient.StatusLabel,
            LabellingTransportException transport => transport.StatusLabel,
            _ => null,
        };
        return label is not null && ReplayGenerator.IsDataCaused(label);
    }
}
