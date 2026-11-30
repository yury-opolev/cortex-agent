using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyMessagesTests
{
    private static readonly TimeZoneInfo Paris = NotifyTestKit.Paris;

    [Fact]
    public void Queued_QuietHours_NamesWindowIdAndDigestTime()
    {
        var queued = new QueueForDigest(NotifyTestKit.Winter(8, 0, day: 30), NotifyReasons.QuietHours, NotifyTestKit.Winter(17, 0, day: 30));

        var text = NotifyMessages.Queued(queued, "nq_1", NotifySettings.Default, NotifyTestKit.Winter(23), Paris);

        Assert.Equal("Not sent now (quiet hours 22:00–08:00). Queued as nq_1 for the Mon 08:00 digest. Do not resend.", text);
    }

    [Theory]
    [InlineData(NotifyReasons.BurstLimit, "Not sent: notification burst limit reached (12 per minute). Combine messages or try again shortly.")]
    [InlineData(NotifyReasons.DailyBudget, "Not sent: daily notification limit reached (240 per day).")]
    public void Rejected_NamesTheLimit(string reason, string expected)
    {
        Assert.Equal(expected, NotifyMessages.Rejected(new RejectNotification(reason), NotifySettings.Default));
    }

    [Fact]
    public void Queued_UrgentOverQuota_Prefixed()
    {
        var queued = new QueueForDigest(NotifyTestKit.Winter(8, 0, day: 30), NotifyReasons.QuietHours, NotifyTestKit.Winter(17, 0, day: 30)) { UrgentQuotaExceeded = true };

        var text = NotifyMessages.Queued(queued, "nq_3", NotifySettings.Default, NotifyTestKit.Winter(23), Paris);

        Assert.StartsWith("Urgent quota (6/day) used; governed as a normal notification: Not sent now (quiet hours", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Muted_TaskRule_NamesLabelRuleAndDate()
    {
        var rule = new MuteRule("mr_1", MuteKeyTypes.Task, "t1") { Label = "weather", CreatedAt = NotifyTestKit.Winter(9, 0, day: 28) };

        Assert.Equal("Not sent: the owner muted notifications for task \"weather\" (rule mr_1, 2026-11-28). Do not resend.", NotifyMessages.Muted(rule, Paris));
    }

    [Fact]
    public void Muted_TopicRule_NamesKeywords()
    {
        var rule = new MuteRule("mr_2", MuteKeyTypes.Topic, "rain weather") { CreatedAt = NotifyTestKit.Winter(9, 0, day: 28) };

        Assert.Equal("Not sent: the owner muted notifications about \"rain weather\" (rule mr_2, 2026-11-28). Do not resend.", NotifyMessages.Muted(rule, Paris));
    }

    [Fact]
    public void Expired_NamesNextAllowedTime()
    {
        Assert.Equal(
            "Not sent: it would expire before the next allowed time (Mon 08:00). Do not resend.",
            NotifyMessages.Expired(NotifyTestKit.Winter(8, 0, day: 30), NotifyTestKit.Winter(23), Paris));
    }

    [Fact]
    public void UrgentDowngradedSent_SaysSoAndKeepsSuccess()
    {
        Assert.Equal("Urgent quota (6/day) used; sent as a normal notification.", NotifyMessages.UrgentDowngradedSent(NotifySettings.Default));
    }
}
