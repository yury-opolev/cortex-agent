using System.Globalization;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>
/// One line of governance state (spec §6): quiet/active window, queued items and the next digest, budget and urgent
/// use, active mutes — so the model knows a notification will wait and does not resend or escalate it.
/// </summary>
public sealed class NotificationsProjection : IStateProjection
{
    private readonly INotifyStatusSource status;
    private readonly IStorageState? storage;

    /// <summary>Creates the projection; with <paramref name="storage"/> it never waits for a storage key.</summary>
    public NotificationsProjection(INotifyStatusSource status, IStorageState? storage = null)
    {
        this.status = status;
        this.storage = storage;
    }

    /// <inheritdoc />
    public string Name => "notifications";

    /// <inheritdoc />
    public int Order => 25;

    /// <inheritdoc />
    public int BudgetChars => 250;

    /// <inheritdoc />
    public async ValueTask<StateSection?> RenderAsync(StateContext context, int budgetChars, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (this.storage is { CanServeWithoutWaiting: false })
        {
            return new StateSection(this.Name, "unavailable (storage locked)", 0);
        }

        var current = await this.status.GetAsync(cancellationToken).ConfigureAwait(false);
        if (!current.Enabled)
        {
            return null;
        }

        var start = NotifySettings.Format(current.ActiveStart);
        var end = NotifySettings.Format(current.ActiveEnd);
        var hours = current.QuietNow ? $"quiet hours now ({end}–{start})" : $"active hours ({start}–{end})";
        var queue = current.Queued > 0 && current.NextReleaseAt is { } next
            ? string.Create(CultureInfo.InvariantCulture, $" · {current.Queued} queued → digest {StateTime.Clock(next, context.Now, context.Clock.Zone)}")
            : string.Empty;
        var body = string.Create(
            CultureInfo.InvariantCulture,
            $"{hours}{queue} · budget {current.SentToday}/{current.DailyBudget} today · urgent {current.UrgentToday}/{current.UrgentPerDay} · mutes {current.ActiveMutes}");
        return new StateSection(this.Name, body.Length > budgetChars ? body[..budgetChars] : body, 0);
    }
}
