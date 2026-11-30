namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>A governance status snapshot (counts only).</summary>
/// <param name="Enabled">Governance on.</param>
/// <param name="QuietNow">Outside active hours now (false when off).</param>
/// <param name="ActiveStart">Window start.</param>
/// <param name="ActiveEnd">Window end.</param>
/// <param name="Queued">Queued items.</param>
/// <param name="NextReleaseAt">Next digest time.</param>
/// <param name="SentToday">Budget used today.</param>
/// <param name="DailyBudget">Daily budget.</param>
/// <param name="SentLastMinute">Budget used in the last 60 seconds.</param>
/// <param name="BurstPerMinute">Burst cap per minute.</param>
/// <param name="UrgentToday">Urgent sends today.</param>
/// <param name="UrgentPerDay">Urgent quota.</param>
/// <param name="ActiveMutes">Active mute rules.</param>
public sealed record NotifyStatus(bool Enabled, bool QuietNow, TimeOnly ActiveStart, TimeOnly ActiveEnd, int Queued, DateTimeOffset? NextReleaseAt, int SentToday, int DailyBudget, int SentLastMinute, int BurstPerMinute, int UrgentToday, int UrgentPerDay, int ActiveMutes);

/// <summary>Reads the governance status (state tail, Bridge card).</summary>
public interface INotifyStatusSource
{
    /// <summary>The status now.</summary>
    Task<NotifyStatus> GetAsync(CancellationToken cancellationToken);
}

/// <summary>Builds <see cref="NotifyStatus"/> from the queue, the budget rows and the mute rules.</summary>
public sealed class NotifyStatusReader : INotifyStatusSource
{
    private readonly INotifyQueueStore queue;
    private readonly IMuteRuleStore mutes;
    private readonly Func<NotifySettings> settings;
    private readonly TimeProvider time;
    private readonly TimeZoneInfo zone;

    /// <summary>Creates the reader.</summary>
    public NotifyStatusReader(INotifyQueueStore queue, IMuteRuleStore mutes, Func<NotifySettings> settings, TimeProvider time, TimeZoneInfo zone)
    {
        this.queue = queue;
        this.mutes = mutes;
        this.settings = settings;
        this.time = time;
        this.zone = zone;
    }

    /// <inheritdoc />
    public async Task<NotifyStatus> GetAsync(CancellationToken cancellationToken)
    {
        var now = this.time.GetUtcNow();
        var current = this.settings();
        var counts = await this.queue.CountNotifyBudgetAsync(ActiveHours.DayStart(now, this.zone), now.AddSeconds(-60), cancellationToken).ConfigureAwait(false);
        var queued = await this.queue.CountQueuedNotificationsAsync(cancellationToken).ConfigureAwait(false);
        var next = await this.queue.GetNextReleaseAtAsync(cancellationToken).ConfigureAwait(false);
        var activeMutes = await this.mutes.ListActiveMuteRulesAsync(now, cancellationToken).ConfigureAwait(false);
        var quiet = current.Enabled && !ActiveHours.IsActive(now, this.zone, current.ActiveStart, current.ActiveEnd);
        return new NotifyStatus(
            current.Enabled, quiet, current.ActiveStart, current.ActiveEnd, queued, next,
            counts.SentToday, current.DailyBudget, counts.SentLastMinute, current.BurstPerMinute, counts.UrgentToday, current.UrgentPerDay, activeMutes.Count);
    }
}
