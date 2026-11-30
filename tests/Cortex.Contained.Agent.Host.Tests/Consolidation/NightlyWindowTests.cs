using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class NightlyWindowTests
{
    private static readonly TimeZoneInfo Paris = ConsolidationTestKit.Paris;
    private static readonly TimeOnly Start = new(3, 30);
    private static readonly TimeOnly End = new(6, 0);

    [Fact]
    public void OpenAt_InsideTheWindow_ReturnsIt_AndTheTargetIsYesterday()
    {
        var window = NightlyWindow.OpenAt(ConsolidationTestKit.Local(30, 4), Paris, Start, End);

        Assert.NotNull(window);
        Assert.Equal(ConsolidationTestKit.Local(30, 3, 30), window.Start);
        Assert.Equal(ConsolidationTestKit.Local(30, 6), window.End);
        Assert.Equal(new DateOnly(2026, 11, 29), window.TargetDate(Paris));
    }

    [Theory]
    [InlineData(3, 29)]
    [InlineData(6, 0)]
    [InlineData(12, 0)]
    public void OpenAt_OutsideTheWindow_IsNull(int hour, int minute)
    {
        Assert.Null(NightlyWindow.OpenAt(ConsolidationTestKit.Local(30, hour, minute), Paris, Start, End));
    }

    [Fact]
    public void NextAfter_Afternoon_IsTomorrowsWindow()
    {
        var next = NightlyWindow.NextAfter(ConsolidationTestKit.Local(30, 14), Paris, Start, End);

        Assert.Equal(ConsolidationTestKit.Local(1, 3, 30, month: 12), next.Start);
    }

    [Fact]
    public void NextAfter_InsideAWindow_IsTheFollowingOne()
    {
        var next = NightlyWindow.NextAfter(ConsolidationTestKit.Local(30, 4), Paris, Start, End);

        Assert.Equal(ConsolidationTestKit.Local(1, 3, 30, month: 12), next.Start);
    }

    [Fact]
    public void WindowCrossingMidnight_AfterMidnight_TargetsThePreviousDay()
    {
        var window = NightlyWindow.OpenAt(ConsolidationTestKit.Local(30, 1), Paris, new TimeOnly(23, 0), new TimeOnly(2, 0));

        Assert.NotNull(window);
        Assert.Equal(ConsolidationTestKit.Local(29, 23), window.Start);
        Assert.Equal(new DateOnly(2026, 11, 29), window.TargetDate(Paris));
    }

    [Fact]
    public void WindowCrossingMidnight_BeforeMidnight_IsOpen()
    {
        var window = NightlyWindow.OpenAt(ConsolidationTestKit.Local(29, 23, 30), Paris, new TimeOnly(23, 0), new TimeOnly(2, 0));

        Assert.NotNull(window);
        Assert.Equal(new DateOnly(2026, 11, 29), window.TargetDate(Paris));
    }

    [Fact]
    public void StartInsideTheSpringGap_MovesToTheFirstValidTime()
    {
        var next = NightlyWindow.NextAfter(new DateTimeOffset(2026, 3, 28, 12, 0, 0, TimeSpan.FromHours(1)), Paris, new TimeOnly(2, 30), End);

        Assert.Equal(new DateTimeOffset(2026, 3, 29, 3, 0, 0, TimeSpan.FromHours(2)), next.Start);
    }

    [Theory]
    [InlineData(22, 0)]
    [InlineData(23, 30)]
    [InlineData(14, 0)]
    [InlineData(3, 0)]
    public void ManualRun_AlwaysReviewsYesterday_EvenWhenItsWindowCrossesMidnight(int hour, int minute)
    {
        var now = ConsolidationTestKit.Local(30, hour, minute);

        var window = NightlyWindow.Manual(now, Paris);

        Assert.Equal(new DateOnly(2026, 11, 29), window.TargetDate(Paris));
    }

    [Fact]
    public void Manual_LastsTwoAndAHalfHoursFromNow()
    {
        var now = ConsolidationTestKit.Local(30, 14);

        var window = NightlyWindow.Manual(now);

        Assert.Equal(now, window.Start);
        Assert.Equal(now.AddMinutes(150), window.End);
        Assert.Equal(new DateOnly(2026, 11, 29), window.TargetDate(Paris));
    }

    [Fact]
    public void EqualStartAndEnd_Throws()
    {
        Assert.Throws<ArgumentException>(() => NightlyWindow.OpenAt(ConsolidationTestKit.Local(30, 4), Paris, Start, Start));
    }
}
