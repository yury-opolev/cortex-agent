using System.Globalization;
using Cortex.Contained.Agent.Host.Agent.Context;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Agent-facing texts of governed sends (spec §5). They always end "Do not resend." when nothing was sent.</summary>
public static class NotifyMessages
{
    /// <summary>The send was queued for a digest.</summary>
    public static string Queued(QueueForDigest queued, string queueId, NotifySettings settings, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(queued);
        ArgumentNullException.ThrowIfNull(settings);
        var why = queued.Reason switch
        {
            NotifyReasons.QuietHours => "quiet hours " + settings.QuietWindowText,
            NotifyReasons.HourlyBudget => string.Create(CultureInfo.InvariantCulture, $"hourly notification budget of {settings.HourlyBudget} used"),
            _ => string.Create(CultureInfo.InvariantCulture, $"daily notification budget of {settings.DailyBudget} used"),
        };
        var text = $"Not sent now ({why}). Queued as {queueId} for the {StateTime.Clock(queued.ReleaseAt, now, zone)} digest. Do not resend.";
        return queued.UrgentQuotaExceeded ? UrgentPrefix(settings) + "governed as a normal notification: " + text : text;
    }

    /// <summary>A mute rule suppressed the send.</summary>
    public static string Muted(MuteRule rule, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(zone);
        var what = rule.KeyType switch
        {
            MuteKeyTypes.Task => $"for task \"{rule.Label ?? rule.KeyValue}\"",
            MuteKeyTypes.Topic => $"about \"{rule.KeyValue}\"",
            _ => $"from {rule.Label ?? rule.KeyValue}",
        };
        var created = TimeZoneInfo.ConvertTime(rule.CreatedAt, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return $"Not sent: the owner muted notifications {what} (rule {rule.Id}, {created}). Do not resend.";
    }

    /// <summary>The send would expire before the next allowed time.</summary>
    public static string Expired(DateTimeOffset releaseAt, DateTimeOffset now, TimeZoneInfo zone) =>
        $"Not sent: it would expire before the next allowed time ({StateTime.Clock(releaseAt, now, zone)}). Do not resend.";

    /// <summary>An urgent send over quota that was sent anyway (active hours, budget left).</summary>
    public static string UrgentDowngradedSent(NotifySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return UrgentPrefix(settings) + "sent as a normal notification.";
    }

    /// <summary>Static system-prompt line (cache-stable), appended while governance is on.</summary>
    public const string SystemPromptNote =
        "\n\nWhen the owner says not to notify them about something, call `notify_mute` for the delivery they mean; do not write it into self-notes.";

    private static string UrgentPrefix(NotifySettings settings) =>
        string.Create(CultureInfo.InvariantCulture, $"Urgent quota ({settings.UrgentPerDay}/day) used; ");
}
