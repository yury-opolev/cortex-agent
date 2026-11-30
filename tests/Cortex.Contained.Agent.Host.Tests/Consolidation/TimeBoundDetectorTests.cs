using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class TimeBoundDetectorTests
{
    private static readonly DateOnly Saturday = new(2026, 11, 28);

    [Theory]
    [InlineData("Dentist appointment on 2026-12-02", "2026-12-02", "absolute")]
    [InlineData("Dentist on Tuesday", "2026-12-01", "weekday")]
    [InlineData("Flight to Rome on March 3", "2027-03-03", "absolute")]
    [InlineData("Conference 3 December 2026 in Lyon", "2026-12-03", "absolute")]
    [InlineData("Parcel arrives 02.12.2026", "2026-12-02", "absolute")]
    [InlineData("Meeting with Anna tomorrow", "2026-11-29", "relative")]
    [InlineData("Visiting parents this week", "2026-11-29", "relative")]
    [InlineData("Party next Saturday", "2026-12-05", "weekday")]
    [InlineData("Trip from 2026-12-01 to 2026-12-05", "2026-12-05", "absolute")]
    public void Detect_FutureAtWriting_ReturnsTheLatestDate(string content, string expected, string kind)
    {
        var match = TimeBoundDetector.Detect(content, Saturday);

        Assert.NotNull(match);
        Assert.Equal(DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), match.Date);
        Assert.Equal(kind, match.Kind);
    }

    [Theory]
    [InlineData("Owner moved to Paris on 2024-03-01")]
    [InlineData("Gym every Tuesday at 7")]
    [InlineData("Owner's birthday is on March 3")]
    [InlineData("Owner prefers metric units")]
    [InlineData("Weekly report goes out on Mondays")]
    [InlineData("Currently working on the Cortex project")]
    public void Detect_HistoricalRecurringOrUndated_IsNull(string content)
    {
        Assert.Null(TimeBoundDetector.Detect(content, Saturday));
    }
}
