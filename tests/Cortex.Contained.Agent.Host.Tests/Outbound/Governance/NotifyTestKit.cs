namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

/// <summary>Owner zone and wall-clock helpers for governance tests (29 November 2026 is a Sunday; Paris is UTC+01:00).</summary>
internal static class NotifyTestKit
{
    public static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    /// <summary>Paris wall time in November 2026 (UTC+01:00).</summary>
    public static DateTimeOffset Winter(int hour, int minute = 0, int day = 29) => new(2026, 11, day, hour, minute, 0, TimeSpan.FromHours(1));
}
