using Cortex.Contained.Agent.Host.Agent.Context;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class StateTimeTests
{
    private static readonly DateTimeOffset Now = StateTestKit.Now;

    [Fact]
    public void Clock_SameOwnerDay_RendersHoursAndMinutes() =>
        Assert.Equal("09:05", StateTime.Clock(new DateTimeOffset(2026, 11, 29, 8, 5, 0, TimeSpan.Zero), Now, StateTestKit.Paris));

    [Fact]
    public void Clock_OtherOwnerDay_PrefixesTheWeekday() =>
        Assert.Equal("Sat 23:30", StateTime.Clock(new DateTimeOffset(2026, 11, 28, 22, 30, 0, TimeSpan.Zero), Now, StateTestKit.Paris));

    [Theory]
    [InlineData(0, "0m")]
    [InlineData(42, "42m")]
    [InlineData(130, "2h10m")]
    [InlineData(180, "3h")]
    [InlineData(1560, "1d2h")]
    [InlineData(2880, "2d")]
    public void Span_RendersACompactDuration(int minutes, string expected) =>
        Assert.Equal(expected, StateTime.Span(TimeSpan.FromMinutes(minutes)));

    [Fact]
    public void Relative_PastAndFuture()
    {
        Assert.Equal("2h10m ago", StateTime.Relative(Now.AddMinutes(-130), Now));
        Assert.Equal("in 3h", StateTime.Relative(Now.AddHours(3), Now));
    }
}
