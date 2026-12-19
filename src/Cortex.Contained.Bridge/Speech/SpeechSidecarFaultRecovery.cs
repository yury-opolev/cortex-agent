using Cortex.Contained.Speech;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>
/// Watchdog that restarts a GPU speech sidecar when it is reachable but every request
/// fails, so voice recovers on its own instead of staying silently dead.
/// </summary>
/// <remarks>
/// <para>
/// Why this exists: the CUDA context inside a long-running sidecar process can be
/// poisoned by a host GPU driver reset or VRAM exhaustion. That fault is <em>sticky</em>
/// — once the context is dead, every later CUDA call in that process raises
/// "CUDA error: unknown error", so the sidecar can never recover in-process and every
/// request returns HTTP 5xx (a fatal 503 once the sidecar recognises the context).
/// Restarting the container is the only reliable remedy.
/// </para>
/// <para>
/// Policy: 3 consecutive server/transport/stream faults, or 2 consecutive timeouts,
/// trigger a restart. Overload (429) and caller-disconnect (499) statuses and caller
/// cancellation never count. After a restart the next one waits 5 min, doubling per
/// restart up to 30 min, at most 3 restarts per hour; a real success resets the streak and
/// backoff. Recovery is skipped (before and after the restart) when the sidecar is
/// disabled in config or was stopped manually, one recovery runs per sidecar at a time,
/// and a restart only counts as recovered once <c>/health</c> reports ready again.
/// </para>
/// <para>
/// State is tracked per sidecar: TTS and STT run in separate processes and are poisoned
/// independently. Within the TTS sidecar all engines share one counter because the
/// poisoned context is process-wide.
/// </para>
/// </remarks>
public sealed partial class SpeechSidecarFaultRecovery : ISpeechSidecarFaultListener, IDisposable
{
    /// <summary>Consecutive server/transport/stream faults that trigger a restart.</summary>
    internal const int FaultThreshold = 3;

    /// <summary>Consecutive timeouts that trigger a restart.</summary>
    internal const int TimeoutThreshold = 2;

    /// <summary>Restarts allowed per <see cref="RestartWindow"/>.</summary>
    internal const int MaxRestartsPerWindow = 3;

    /// <summary>Base gap between two restarts of the same sidecar (doubles per restart).</summary>
    internal static readonly TimeSpan RestartCooldown = TimeSpan.FromMinutes(5);

    internal static readonly TimeSpan MaxCooldown = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan RestartWindow = TimeSpan.FromHours(1);
    internal static readonly TimeSpan ReadinessPollInterval = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan ReadinessTimeout = TimeSpan.FromSeconds(180);

    private readonly IComposeCommandRunner ttsRunner;
    private readonly ISttComposeRunner sttRunner;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<SpeechSidecarFaultRecovery> logger;
    private readonly Func<SpeechSidecar, bool> isEnabled;
    private readonly ISidecarReadinessProbe readiness;
    private readonly CancellationTokenSource shutdown = new();

    // Pre-populated in the ctor and never mutated afterwards, so concurrent reads need
    // no lock; each state object guards its own fields.
    private readonly Dictionary<SpeechSidecar, SidecarRecoveryState> states = new()
    {
        [SpeechSidecar.Tts] = new SidecarRecoveryState(),
        [SpeechSidecar.Stt] = new SidecarRecoveryState(),
    };

    /// <param name="isEnabled">Effective configured-enabled state (master AND per-sidecar flag).</param>
    /// <param name="readiness">Cheap <c>/health</c> poll used to verify a restart.</param>
    public SpeechSidecarFaultRecovery(
        IComposeCommandRunner ttsRunner,
        ISttComposeRunner sttRunner,
        TimeProvider timeProvider,
        ILogger<SpeechSidecarFaultRecovery> logger,
        Func<SpeechSidecar, bool> isEnabled,
        ISidecarReadinessProbe readiness)
    {
        this.ttsRunner = ttsRunner;
        this.sttRunner = sttRunner;
        this.timeProvider = timeProvider;
        this.logger = logger;
        this.isEnabled = isEnabled;
        this.readiness = readiness;
    }

    /// <summary>Cancels any in-flight recovery (host shutdown).</summary>
    public void Dispose() => this.shutdown.Cancel();

    /// <summary>The most recently kicked-off recovery task, if any. Test seam.</summary>
    internal Task<bool>? PendingRecovery { get; private set; }

    /// <summary>Current fault streak for a sidecar. Test seam.</summary>
    internal int ConsecutiveFaults(SpeechSidecar sidecar) => this.states[sidecar].ConsecutiveFaults;

    /// <inheritdoc />
    public void OnSidecarSuccess(SpeechSidecar sidecar) => this.states[sidecar].RecordSuccess();

    /// <inheritdoc />
    public void OnSidecarFault(SpeechSidecar sidecar, string detail, int statusCode)
    {
        // Only server-side faults indicate a sick sidecar. A 4xx (incl. 429 overload and
        // 499 caller disconnect) means we asked for something it can't serve or gave up
        // ourselves — restarting would hide our own behaviour.
        if (statusCode is >= 500 and < 600 && !(sidecar == SpeechSidecar.Stt && statusCode == 504))
        {
            this.Record(sidecar, isTimeout: false);
        }
    }

    /// <inheritdoc />
    public void OnSidecarFault(SpeechSidecar sidecar, string detail, SpeechSidecarFaultKind kind)
        => this.Record(sidecar, kind == SpeechSidecarFaultKind.Timeout);

    private void Record(SpeechSidecar sidecar, bool isTimeout)
    {
        var state = this.states[sidecar];
        if (!state.RecordFault(isTimeout) || !state.TryBeginRecovery())
        {
            return; // below threshold, or a recovery is already in flight
        }

        // Fire-and-forget: this runs on the speech hot path. TryRecoverAsync never
        // throws, so the task can't fault unobserved.
        this.PendingRecovery = Task.Run(() => this.RecoverHoldingLockAsync(sidecar, state, this.shutdown.Token));
    }

    /// <summary>
    /// Restarts the sidecar when its fault threshold is met, policy allows it and it is
    /// still supposed to be running. Returns true only when the restart succeeded AND the
    /// sidecar is ready again. Never throws.
    /// </summary>
    internal async Task<bool> TryRecoverAsync(SpeechSidecar sidecar, CancellationToken cancellationToken)
    {
        var state = this.states[sidecar];
        return state.TryBeginRecovery() && await this.RecoverHoldingLockAsync(sidecar, state, cancellationToken).ConfigureAwait(false);
    }

    // Caller owns the per-sidecar recovery slot; it is released here.
    private async Task<bool> RecoverHoldingLockAsync(SpeechSidecar sidecar, SidecarRecoveryState state, CancellationToken cancellationToken)
    {
        try
        {
            return state.ThresholdMet && await this.RecoverAsync(sidecar, state, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.LogRecoveryError(sidecar, ex.Message);
            return false;
        }
        finally
        {
            state.EndRecovery();
        }
    }

    private async Task<bool> RecoverAsync(SpeechSidecar sidecar, SidecarRecoveryState state, CancellationToken ct)
    {
        // Cheap in-memory policy first: a suppressed restart must not cost a docker query.
        var now = this.timeProvider.GetUtcNow();
        if (state.SuppressionReason(now) is { } reason)
        {
            this.LogRestartSuppressed(sidecar, reason);
            return false;
        }

        if (!await this.ShouldBeRunningAsync(sidecar, ct).ConfigureAwait(false))
        {
            state.ClearStreak(); // disabled or manually stopped: the faults are expected
            this.LogSkippedNotWanted(sidecar);
            return false;
        }

        this.LogRestarting(sidecar, state.ConsecutiveFaults);
        state.RecordAttempt(now);
        if (!await this.RestartAsync(sidecar, ct).ConfigureAwait(false))
        {
            this.LogRestartFailed(sidecar);
            return false;
        }

        // The operator may have stopped/disabled it while the restart ran.
        if (!await this.ShouldBeRunningAsync(sidecar, ct).ConfigureAwait(false))
        {
            this.LogSkippedNotWanted(sidecar);
            return false;
        }

        if (!await this.WaitUntilReadyAsync(sidecar, ct).ConfigureAwait(false)
            || !await this.ShouldBeRunningAsync(sidecar, ct).ConfigureAwait(false))
        {
            this.LogNotReady(sidecar);
            return false;
        }

        this.LogRestarted(sidecar);
        return true;
    }

    private async Task<bool> ShouldBeRunningAsync(SpeechSidecar sidecar, CancellationToken ct)
    {
        if (!this.isEnabled(sidecar))
        {
            return false;
        }

        return sidecar switch
        {
            SpeechSidecar.Tts => await this.ttsRunner.IsDanishRunningAsync(ct).ConfigureAwait(false),
            SpeechSidecar.Stt => await this.sttRunner.IsSttRunningAsync(ct).ConfigureAwait(false),
            _ => false,
        };
    }

    private Task<bool> RestartAsync(SpeechSidecar sidecar, CancellationToken ct) => sidecar switch
    {
        SpeechSidecar.Tts => this.ttsRunner.RestartDanishAsync(ct),
        SpeechSidecar.Stt => this.sttRunner.RestartSttAsync(ct),
        _ => Task.FromResult(false),
    };

    private async Task<bool> WaitUntilReadyAsync(SpeechSidecar sidecar, CancellationToken ct)
    {
        var deadline = this.timeProvider.GetUtcNow() + ReadinessTimeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await this.readiness.IsReadyAsync(sidecar, ct).ConfigureAwait(false))
            {
                return true;
            }

            if (this.timeProvider.GetUtcNow() >= deadline)
            {
                return false;
            }

            await Task.Delay(ReadinessPollInterval, this.timeProvider, ct).ConfigureAwait(false);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "{Sidecar} sidecar failed {Faults} consecutive requests — restarting it to clear a poisoned GPU context")]
    private partial void LogRestarting(SpeechSidecar sidecar, int faults);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Sidecar} sidecar restarted and ready — speech should recover")]
    private partial void LogRestarted(SpeechSidecar sidecar);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Sidecar} sidecar restart failed — voice stays degraded")]
    private partial void LogRestartFailed(SpeechSidecar sidecar);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Sidecar} sidecar restarted but did not become ready (or was stopped meanwhile) — voice stays degraded")]
    private partial void LogNotReady(SpeechSidecar sidecar);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Sidecar} sidecar is disabled or manually stopped — not restarting it")]
    private partial void LogSkippedNotWanted(SpeechSidecar sidecar);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Sidecar} sidecar still failing but restart suppressed: {Reason}")]
    private partial void LogRestartSuppressed(SpeechSidecar sidecar, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Sidecar} sidecar fault recovery error: {Error}")]
    private partial void LogRecoveryError(SpeechSidecar sidecar, string error);
}
