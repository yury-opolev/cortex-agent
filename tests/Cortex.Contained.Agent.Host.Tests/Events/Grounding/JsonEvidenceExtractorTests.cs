using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class JsonEvidenceExtractorTests
{
    [Theory]
    [InlineData("""{"summary":{"minutesAsleep":467}}""", 467)]
    [InlineData("""{"durationMs":28020000}""", 467)]
    [InlineData("""{"asleep_seconds":28020}""", 467)]
    [InlineData("""{"sleepHours":7.5}""", 450)]
    public void Extract_KeySuffix_GivesDurationInMinutes(string body, double minutes)
    {
        var value = Assert.Single(GroundingTestKit.Evidence(body));

        Assert.Equal(GroundingValueKind.Duration, value.Kind);
        Assert.Equal(minutes, value.Value, precision: 6);
    }

    [Theory]
    [InlineData("""{"weightKg":72.4}""", GroundingValueKind.Quantity, 72.4, "kg")]
    [InlineData("""{"steps":8432}""", GroundingValueKind.Quantity, 8432, "steps")]
    [InlineData("""{"restingHeartRate":58}""", GroundingValueKind.Quantity, 58, "bpm")]
    [InlineData("""{"efficiencyPercent":92}""", GroundingValueKind.Percent, 92, null)]
    [InlineData("""{"score":92}""", GroundingValueKind.Number, 92, null)]
    public void Extract_KeyHints_GiveUnits(string body, GroundingValueKind kind, double value, string? unit)
    {
        var extracted = Assert.Single(GroundingTestKit.Evidence(body));

        Assert.Equal(kind, extracted.Kind);
        Assert.Equal(value, extracted.Value, precision: 6);
        Assert.Equal(unit, extracted.Unit);
    }

    [Theory]
    [InlineData("""{"startTime":"2026-11-29T23:10:00.000"}""", 2026, 11, 29, 1390)]
    [InlineData("""{"startTime":"2026-11-29T22:10:00Z"}""", 2026, 11, 29, 1390)]
    [InlineData("""{"startTime":"2026-11-29T23:10:00+01:00"}""", 2026, 11, 29, 1390)]
    [InlineData("""{"at":"2026-07-01T21:10:00Z"}""", 2026, 7, 1, 1390)]
    [InlineData("""{"startAt":1795990200000}""", 2026, 11, 29, 1390)]
    [InlineData("""{"endTime":1795990200}""", 2026, 11, 29, 1390)]
    public void Extract_Timestamps_BecomeOwnerLocalDateAndTime(string body, int year, int month, int day, double minutes)
    {
        var values = GroundingTestKit.Evidence(body);

        Assert.Contains(new EvidenceValue(GroundingValueKind.CalendarDate, GroundingTestKit.Day(year, month, day)), values);
        Assert.Contains(new EvidenceValue(GroundingValueKind.ClockTime, minutes), values);
    }

    [Fact]
    public void Extract_DateOnlyString_IsADate()
    {
        var value = Assert.Single(GroundingTestKit.Evidence("""{"dateOfSleep":"2026-11-28"}"""));

        Assert.Equal(new EvidenceValue(GroundingValueKind.CalendarDate, GroundingTestKit.Day(2026, 11, 28)), value);
    }

    [Fact]
    public void Extract_NestedArrays_AreWalked()
    {
        var values = GroundingTestKit.Evidence("""{"sleep":[{"levels":{"data":[{"seconds":1800},{"seconds":2400}]}}]}""");

        Assert.Equal([30.0, 40.0], values.Select(v => v.Value));
        Assert.All(values, v => Assert.Equal(GroundingValueKind.Duration, v.Kind));
    }

    [Fact]
    public void Extract_ShortStrings_BecomeNamesAndAreScanned()
    {
        var values = GroundingTestKit.Evidence("""{"line":"Blue Line","note":"rain from 07:00, 6°C"}""");

        Assert.Contains(new EvidenceValue(GroundingValueKind.Name, 0, Text: "blue line"), values);
        Assert.Contains(new EvidenceValue(GroundingValueKind.ClockTime, 420, GroundingMatcher.BareClock), values);
        Assert.Contains(new EvidenceValue(GroundingValueKind.Quantity, 6, "C"), values);
    }

    [Fact]
    public void Extract_ValueCap_StopsTheWalk()
    {
        var body = "[" + string.Join(",", Enumerable.Range(100, 1000)) + "]";

        Assert.Equal(500, JsonEvidenceExtractor.Extract(body, GroundingTestKit.Context, maxValues: 500, maxChars: 1_048_576).Count);
    }

    [Fact]
    public void Extract_PlainText_UsesMessageRules()
    {
        var value = Assert.Single(GroundingTestKit.Evidence("Sleep: 7 hours 47 minutes"));

        Assert.Equal(new EvidenceValue(GroundingValueKind.Duration, 467), value);
    }

    [Fact]
    public void Extract_BrokenJson_FallsBackToText()
    {
        var values = GroundingTestKit.Evidence("{\"score\": 92%");

        Assert.Contains(new EvidenceValue(GroundingValueKind.Percent, 92), values);
    }

    [Fact]
    public void Extract_MaxChars_LimitsWhatIsRead()
    {
        var body = new string(' ', 100) + "92%";

        Assert.Empty(JsonEvidenceExtractor.Extract(body, GroundingTestKit.Context, maxValues: 500, maxChars: 50));
    }

    [Theory]
    [InlineData("minutesAsleep", new[] { "minutes", "asleep" })]
    [InlineData("durationMs", new[] { "duration", "ms" })]
    [InlineData("sleep_score", new[] { "sleep", "score" })]
    [InlineData("HRVValue", new[] { "hrv", "value" })]
    public void KeyWords_SplitCamelSnakeAndAcronyms(string key, string[] words)
    {
        Assert.Equal(words, JsonEvidenceExtractor.KeyWords(key));
    }
}
