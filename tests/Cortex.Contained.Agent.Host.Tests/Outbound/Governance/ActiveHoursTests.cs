using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class ActiveHoursTests
{
    private static readonly TimeZoneInfo Paris = NotifyTestKit.Paris;
    private static readonly TimeOnly Eight = new(8, 0);
    private static readonly TimeOnly TwentyTwo = new(22, 0);

    [Theory]
    [InlineData(7, 59, false)]
    [InlineData(8, 0, true)]
    [InlineData(21, 59, true)]
    [InlineData(22, 0, false)]
    public void IsActive_SameDayWindow(int hour, int minute, bool expected)
    {
        Assert.Equal(expected, ActiveHours.IsActive(NotifyTestKit.Winter(hour, minute), Paris, Eight, TwentyTwo));
    }

    [Theory]
    [InlineData(23, 0, true)]
    [InlineData(5, 59, true)]
    [InlineData(6, 0, false)]
    [InlineData(12, 0, false)]
    public void IsActive_OvernightWindow(int hour, int minute, bool expected)
    {
        Assert.Equal(expected, ActiveHours.IsActive(NotifyTestKit.Winter(hour, minute), Paris, TwentyTwo, new TimeOnly(6, 0)));
    }

    [Fact]
    public void IsActive_StartEqualsEnd_Throws()
    {
        Assert.Throws<ArgumentException>(() => ActiveHours.IsActive(NotifyTestKit.Winter(9), Paris, Eight, Eight));
    }

    [Fact]
    public void NextStart_LateEvening_IsTomorrowMorning()
    {
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), ActiveHours.NextStart(NotifyTestKit.Winter(23), Paris, Eight, TwentyTwo));
    }

    [Fact]
    public void NextStart_EarlyMorning_IsTodayStart()
    {
        Assert.Equal(NotifyTestKit.Winter(8), ActiveHours.NextStart(NotifyTestKit.Winter(6), Paris, Eight, TwentyTwo));
    }

    [Fact]
    public void NextStart_WhileActive_IsNow()
    {
        var now = NotifyTestKit.Winter(10);

        Assert.Equal(now, ActiveHours.NextStart(now, Paris, Eight, TwentyTwo));
    }

    [Fact]
    public void NextStart_SpringForwardGap_StartsAtFirstValidLocalTime()
    {
        // 29 March 2026: Paris jumps from 02:00 to 03:00, so 02:30 does not exist that day.
        var now = new DateTimeOffset(2026, 3, 29, 0, 30, 0, TimeSpan.FromHours(1));

        var next = ActiveHours.NextStart(now, Paris, new TimeOnly(2, 30), TwentyTwo);

        Assert.Equal(new DateTimeOffset(2026, 3, 29, 3, 0, 0, TimeSpan.FromHours(2)), next);
    }

    [Fact]
    public void ToInstant_AutumnAmbiguousTime_TakesFirstOccurrence()
    {
        // 25 October 2026: Paris repeats 02:00–03:00.
        var instant = ActiveHours.ToInstant(new DateOnly(2026, 10, 25), new TimeOnly(2, 30), Paris);

        Assert.Equal(new DateTimeOffset(2026, 10, 25, 2, 30, 0, TimeSpan.FromHours(2)), instant);
    }

    [Fact]
    public void NextFullHourWithin_InsideWindow_IsNextHour()
    {
        Assert.Equal(NotifyTestKit.Winter(11), ActiveHours.NextFullHourWithin(NotifyTestKit.Winter(10, 20), Paris, Eight, TwentyTwo));
    }

    [Fact]
    public void NextFullHourWithin_LastHour_ClampsToNextStart()
    {
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), ActiveHours.NextFullHourWithin(NotifyTestKit.Winter(21, 30), Paris, Eight, TwentyTwo));
    }

    [Fact]
    public void DayStart_IsLocalMidnight()
    {
        Assert.Equal(NotifyTestKit.Winter(0), ActiveHours.DayStart(NotifyTestKit.Winter(15), Paris));
    }

    [Fact]
    public void NextDayStart_IsTomorrowsActiveStart()
    {
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), ActiveHours.NextDayStart(NotifyTestKit.Winter(15), Paris, Eight));
    }
}
