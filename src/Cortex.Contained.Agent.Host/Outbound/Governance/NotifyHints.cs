namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Governance hints a producer passes with a proactive send (<c>send_message</c>).</summary>
/// <param name="Urgent">Bypass quiet hours and the budget (quota-limited; never bypasses mutes).</param>
/// <param name="UrgentReason">An <see cref="UrgentReasons"/> value when urgent.</param>
/// <param name="ExpiresInMinutes">Drop the message when it cannot be delivered within this many minutes.</param>
public sealed record NotifyHints(bool Urgent, string? UrgentReason, int? ExpiresInMinutes);
