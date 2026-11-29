using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Extensions.Hosting;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>
/// Periodic outbox maintenance (spec A3): the first tick that can reach storage runs restart recovery, later
/// ticks retry, expire and time out rows. Inline dispatch does all normal sends; this only cleans up.
/// </summary>
internal sealed partial class OutboxSweeper : BackgroundService
{
    private readonly Outbox outbox;
    private readonly Func<OutboxOptions> options;
    private readonly TimeProvider time;
    private readonly ILogger<OutboxSweeper> logger;
    private readonly IStorageState? storage;

    public OutboxSweeper(Outbox outbox, Func<OutboxOptions> options, TimeProvider time, ILogger<OutboxSweeper> logger, IStorageState? storage = null)
    {
        this.outbox = outbox;
        this.options = options;
        this.time = time;
        this.logger = logger;
        this.storage = storage;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var recovered = false;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, this.options().SweepIntervalSeconds)), this.time);
        do
        {
            if (!this.options().Enabled || this.storage is { CanServeWithoutWaiting: false })
            {
                continue;
            }

            try
            {
                if (!recovered)
                {
                    await this.outbox.RecoverAsync(stoppingToken).ConfigureAwait(false);
                    recovered = true;
                }
                else
                {
                    await this.outbox.SweepAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                this.LogSweepFailed(ex.Message);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "outbox sweep failed: {Error}")]
    private partial void LogSweepFailed(string error);
}
