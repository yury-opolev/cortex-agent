using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Extensions.Hosting;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Every <c>releaseTickSeconds</c>: release due digests and expire stale items. Skips while storage is locked.</summary>
public sealed partial class NotifyReleaseService : BackgroundService
{
    private readonly NotifyReleaser releaser;
    private readonly Func<NotifySettings> settings;
    private readonly TimeProvider time;
    private readonly ILogger<NotifyReleaseService> logger;
    private readonly IStorageState? storage;

    /// <summary>Creates the service.</summary>
    public NotifyReleaseService(NotifyReleaser releaser, Func<NotifySettings> settings, TimeProvider time, ILogger<NotifyReleaseService> logger, IStorageState? storage = null)
    {
        this.releaser = releaser;
        this.settings = settings;
        this.time = time;
        this.logger = logger;
        this.storage = storage;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, this.settings().ReleaseTickSeconds)), this.time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            if (this.storage is { CanServeWithoutWaiting: false })
            {
                continue;
            }

            try
            {
                await this.releaser.ReleaseAsync(force: false, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                this.LogReleaseFailed(ex.Message);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "notify release failed: {Error}")]
    private partial void LogReleaseFailed(string error);
}
