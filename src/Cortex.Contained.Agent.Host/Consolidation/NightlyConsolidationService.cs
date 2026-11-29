using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>
/// Waits for the owner-zone night window (<see cref="ConsolidationOptions.StartTime"/>–<see cref="ConsolidationOptions.WindowEnd"/>)
/// and runs <see cref="ConsolidationRunner"/>. Wakes at least every 10 minutes so settings changes apply without a
/// restart; a run inside an open window that already completed returns at once. <see cref="RequestRunNow"/> starts a
/// manual run (window now + 150 min, same guards).
/// </summary>
public sealed partial class NightlyConsolidationService : BackgroundService
{
    /// <summary>Longest sleep between checks.</summary>
    internal static readonly TimeSpan MaxSleep = TimeSpan.FromMinutes(10);

    private readonly ConsolidationRunner runner;
    private readonly Func<ConsolidationOptions> options;
    private readonly OwnerClock clock;
    private readonly TimeProvider time;
    private readonly ILogger<NightlyConsolidationService> logger;
    private readonly SemaphoreSlim manual = new(0, 1);

    /// <summary>Creates the service.</summary>
    public NightlyConsolidationService(ConsolidationRunner runner, Func<ConsolidationOptions> options, OwnerClock clock, TimeProvider time, ILogger<NightlyConsolidationService> logger)
    {
        this.runner = runner;
        this.options = options;
        this.clock = clock;
        this.time = time;
        this.logger = logger;
    }

    /// <summary>Asks for a manual run now; false when a run is already in progress or requested.</summary>
    public bool RequestRunNow()
    {
        if (this.runner.IsRunning || this.manual.CurrentCount > 0)
        {
            return false;
        }

        this.manual.Release();
        return true;
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        this.manual.Dispose();
        base.Dispose();
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            var sleep = MaxSleep;
            var current = this.options();
            if (current.Enabled && current.TryGetWindow(out var start, out var end))
            {
                if (NightlyWindow.OpenAt(this.time.GetUtcNow(), this.clock.Zone, start, end) is { } open)
                {
                    await this.RunSafelyAsync(open, stoppingToken).ConfigureAwait(false);
                }

                var next = NightlyWindow.NextAfter(this.time.GetUtcNow(), this.clock.Zone, start, end);
                var untilNext = next.Start - this.time.GetUtcNow();
                if (untilNext < sleep)
                {
                    sleep = untilNext < TimeSpan.Zero ? TimeSpan.Zero : untilNext;
                }
            }
            else if (!current.Enabled)
            {
                this.LogDisabled();
            }
            else
            {
                this.LogInvalidWindow();
            }

            try
            {
                if (await this.manual.WaitAsync(sleep, stoppingToken).ConfigureAwait(false))
                {
                    this.LogManualRun();
                    await this.RunSafelyAsync(NightlyWindow.Manual(this.time.GetUtcNow(), this.clock.Zone), stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task RunSafelyAsync(NightWindow window, CancellationToken stoppingToken)
    {
        try
        {
            var outcome = await this.runner.RunAsync(window, stoppingToken).ConfigureAwait(false);
            this.LogRunOutcome(outcome);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var errorType = ex.GetType().Name;
            this.LogRunFailed(errorType);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "[consolidation] disabled")]
    private partial void LogDisabled();

    [LoggerMessage(Level = LogLevel.Warning, Message = "[consolidation] invalid startTime/windowEnd; not scheduling")]
    private partial void LogInvalidWindow();

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] manual run requested")]
    private partial void LogManualRun();

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] run outcome: {Outcome}")]
    private partial void LogRunOutcome(ConsolidationRunOutcome outcome);

    [LoggerMessage(Level = LogLevel.Error, Message = "[consolidation] run failed: {ErrorType}")]
    private partial void LogRunFailed(string errorType);
}
