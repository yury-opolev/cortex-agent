using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifySettingsTests
{
    [Fact]
    public void Resolve_Defaults_MatchSpec()
    {
        var settings = NotifySettings.Resolve(new NotifyOptions(), NotifyOverrides.None, out var errors);

        Assert.Empty(errors);
        Assert.True(settings.Enabled);
        Assert.Equal(new TimeOnly(8, 0), settings.ActiveStart);
        Assert.Equal(new TimeOnly(22, 0), settings.ActiveEnd);
        Assert.Equal(240, settings.DailyBudget);
        Assert.Equal(12, settings.BurstPerMinute);
        Assert.Equal(6, settings.UrgentPerDay);
        Assert.Equal(18, settings.QueueTtlHours);
        Assert.Equal(400, settings.DigestItemChars);
        Assert.Equal(3000, settings.DigestMaxChars);
        Assert.Null(settings.DefaultChannel);
    }

    [Fact]
    public void Resolve_OverridesWin()
    {
        var overrides = NotifyOverrides.None with { ActiveStart = "07:30", DailyBudget = 20, DefaultChannel = "discord-dm" };

        var settings = NotifySettings.Resolve(new NotifyOptions(), overrides, out var errors);

        Assert.Empty(errors);
        Assert.Equal(new TimeOnly(7, 30), settings.ActiveStart);
        Assert.Equal(20, settings.DailyBudget);
        Assert.Equal("discord-dm", settings.DefaultChannel);
    }

    [Fact]
    public void Resolve_EmptyDefaultChannelOverride_MeansMostRecentConversation()
    {
        var settings = NotifySettings.Resolve(new NotifyOptions { DefaultChannel = "discord-dm" }, NotifyOverrides.None with { DefaultChannel = "" }, out _);

        Assert.Null(settings.DefaultChannel);
    }

    [Theory]
    [InlineData("08:00", "08:00", 240, 12, "activeHours.start and activeHours.end must differ.")]
    [InlineData("8am", "22:00", 240, 12, "activeHours.start must be HH:mm.")]
    [InlineData("08:00", "22:00", 0, 1, "dailyBudget must be in [1, 1000].")]
    [InlineData("08:00", "22:00", 1001, 12, "dailyBudget must be in [1, 1000].")]
    [InlineData("08:00", "22:00", 240, 0, "burstPerMinute must be in [1, 1000].")]
    [InlineData("08:00", "22:00", 240, 1001, "burstPerMinute must be in [1, 1000].")]
    [InlineData("08:00", "22:00", 3, 4, "burstPerMinute must not exceed dailyBudget.")]
    public void Resolve_Invalid_ReturnsDefaultsAndErrors(string start, string end, int daily, int burst, string expected)
    {
        var options = new NotifyOptions
        {
            ActiveHours = new NotifyActiveHoursOptions { Start = start, End = end },
            DailyBudget = daily,
            BurstPerMinute = burst,
        };

        var settings = NotifySettings.Resolve(options, NotifyOverrides.None, out var errors);

        Assert.Contains(expected, errors);
        Assert.Same(NotifySettings.Default, settings);
    }

    [Fact]
    public void WindowTexts_AreOwnerReadable()
    {
        Assert.Equal("08:00–22:00", NotifySettings.Default.ActiveWindowText);
        Assert.Equal("22:00–08:00", NotifySettings.Default.QuietWindowText);
    }
}
