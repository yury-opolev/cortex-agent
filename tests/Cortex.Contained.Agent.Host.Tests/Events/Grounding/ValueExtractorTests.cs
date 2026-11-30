using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class ValueExtractorTests
{
    [Theory]
    [InlineData("You slept 7h47m.", "7h47m", 467)]
    [InlineData("Du sov 7 t 47 min i nat.", "7 t 47 min", 467)]
    [InlineData("7 hours 47 minutes asleep", "7 hours 47 minutes", 467)]
    [InlineData("7 timer og 47 minutter", "7 timer og 47 minutter", 467)]
    [InlineData("Sleep: 7:47 h", "7:47 h", 467)]
    [InlineData("You slept 7.8 hours", "7.8 hours", 468)]
    [InlineData("Du sov 7,8 timer", "7,8 timer", 468)]
    [InlineData("Asleep for 467 min", "467 min", 467)]
    [InlineData("held for 90 s", "90 s", 1.5)]
    [InlineData("a 1½ hours walk", "1½ hours", 90)]
    public void Extract_Durations_InMinutes(string text, string expectedText, double minutes)
    {
        var value = GroundingTestKit.Single(text);

        Assert.Equal(GroundingValueKind.Duration, value.Kind);
        Assert.Equal(expectedText, text.Substring(value.Start, value.Length));
        Assert.Equal(minutes, value.Value, precision: 6);
    }

    [Theory]
    [InlineData("You fell asleep at 23:10.", "23:10", 1390, null)]
    [InlineData("fell asleep at 11:10 pm", "11:10 pm", 1390, null)]
    [InlineData("faldt i søvn kl. 23.10", "kl. 23.10", 1390, null)]
    [InlineData("the alarm is at 7", "at 7", 420, "12h")]
    [InlineData("vækkeur kl. 7", "kl. 7", 420, null)]
    [InlineData("call at 7 pm", "7 pm", 1140, null)]
    public void Extract_ClockTimes_MinutesSinceMidnight(string text, string expectedText, double minutes, string? unit)
    {
        var value = GroundingTestKit.Single(text);

        Assert.Equal(GroundingValueKind.ClockTime, value.Kind);
        Assert.Equal(expectedText, text.Substring(value.Start, value.Length));
        Assert.Equal(minutes, value.Value);
        Assert.Equal(unit, value.Unit);
    }

    [Theory]
    [InlineData("on 2026-11-29", "2026-11-29", 2026, 11, 29)]
    [InlineData("since 29 Nov", "29 Nov", 2026, 11, 29)]
    [InlineData("den 29. november", "29. november", 2026, 11, 29)]
    [InlineData("on December 3rd, 2026", "December 3rd, 2026", 2026, 12, 3)]
    [InlineData("fra 3.12.2026", "3.12.2026", 2026, 12, 3)]
    [InlineData("yesterday you slept", "yesterday", 2026, 11, 28)]
    [InlineData("i går sov du", "i går", 2026, 11, 28)]
    [InlineData("i morgen", "i morgen", 2026, 11, 30)]
    [InlineData("last Sunday", "last Sunday", 2026, 11, 22)]
    [InlineData("sidste fredag", "sidste fredag", 2026, 11, 27)]
    [InlineData("i fredags", "i fredags", 2026, 11, 27)]
    [InlineData("next Monday", "next Monday", 2026, 11, 30)]
    public void Extract_Dates_ResolvedInOwnerZone(string text, string expectedText, int year, int month, int day)
    {
        var value = GroundingTestKit.Single(text);

        Assert.Equal(GroundingValueKind.CalendarDate, value.Kind);
        Assert.Equal(expectedText, text.Substring(value.Start, value.Length));
        Assert.Equal(GroundingTestKit.Day(year, month, day), value.Value);
    }

    [Fact]
    public void Extract_BareWeekday_IsSkipped()
    {
        Assert.Empty(ValueExtractor.Extract("See you Sunday", GroundingTestKit.Context).Values);
    }

    [Theory]
    [InlineData("weight 72.4 kg", "72.4 kg", 72.4, "kg")]
    [InlineData("du løb 5,2 km", "5,2 km", 5.2, "km")]
    [InlineData("you walked 8 432 steps", "8 432 steps", 8432, "steps")]
    [InlineData("du gik 8.432 skridt", "8.432 skridt", 8432, "steps")]
    [InlineData("max 6°C", "6°C", 6, "C")]
    [InlineData("frost: -3 °C", "-3 °C", -3, "C")]
    [InlineData("resting 58 bpm", "58 bpm", 58, "bpm")]
    [InlineData("burned 2 100 kcal", "2 100 kcal", 2100, "kcal")]
    [InlineData("it costs 120 DKK", "120 DKK", 120, "DKK")]
    [InlineData("det koster 1.234,5 kr.", "1.234,5 kr.", 1234.5, "DKK")]
    [InlineData("ticket €15", "€15", 15, "EUR")]
    [InlineData("pris kr. 120", "kr. 120", 120, "DKK")]
    public void Extract_Quantities_InBaseUnit(string text, string expectedText, double value, string unit)
    {
        var extracted = GroundingTestKit.Single(text);

        Assert.Equal(GroundingValueKind.Quantity, extracted.Kind);
        Assert.Equal(expectedText, text.Substring(extracted.Start, extracted.Length));
        Assert.Equal(value, extracted.Value, precision: 6);
        Assert.Equal(unit, extracted.Unit);
    }

    [Theory]
    [InlineData("sleep score 92%", "92%", 92)]
    [InlineData("søvnscore 92 pct.", "92 pct.", 92)]
    [InlineData("92 procent", "92 procent", 92)]
    public void Extract_Percentages(string text, string expectedText, double value)
    {
        var extracted = GroundingTestKit.Single(text);

        Assert.Equal(GroundingValueKind.Percent, extracted.Kind);
        Assert.Equal(expectedText, text.Substring(extracted.Start, extracted.Length));
        Assert.Equal(value, extracted.Value);
    }

    [Theory]
    [InlineData("1,234 people", "1,234", 1234)]
    [InlineData("rated 3.5 stars", "3.5", 3.5)]
    [InlineData("vurderet 3,5 stjerner", "3,5", 3.5)]
    [InlineData("score 0,125", "0,125", 0.125)]
    [InlineData("room 42", "42", 42)]
    public void Extract_BareNumbers_TenOrMoreOrDecimal(string text, string expectedText, double value)
    {
        var extracted = GroundingTestKit.Single(text);

        Assert.Equal(GroundingValueKind.Number, extracted.Kind);
        Assert.Equal(expectedText, text.Substring(extracted.Start, extracted.Length));
        Assert.Equal(value, extracted.Value, precision: 6);
    }

    [Theory]
    [InlineData("I have 7 apples")]
    [InlineData("the 3rd time")]
    public void Extract_SmallIntegersAndOrdinals_AreSkipped(string text)
    {
        Assert.Empty(ValueExtractor.Extract(text, GroundingTestKit.Context).Values);
    }

    [Theory]
    [InlineData("gate \"Blue Line\" today", "Blue Line", "blue line")]
    [InlineData("flight SK1234 boards", "SK1234", "sk1234")]
    [InlineData("an A320 aircraft", "A320", "a320")]
    public void Extract_Names_CaseFolded(string text, string expectedText, string folded)
    {
        var values = ValueExtractor.Extract(text, GroundingTestKit.Context).Values;

        var name = Assert.Single(values, v => v.Kind == GroundingValueKind.Name);
        Assert.Equal(expectedText, text.Substring(name.Start, name.Length));
        Assert.Equal(folded, name.Text);
    }

    [Theory]
    [InlineData("see https://x.io/report/2026-11-29/92")]
    [InlineData("run `sleep 92`")]
    [InlineData("```\nscore: 92%\n```")]
    [InlineData("evidence ev_01J9ABC42 and msg:1234")]
    [InlineData("1. Sleep\n2. Walk")]
    [InlineData("version v1.2.3 and 10.4.12")]
    [InlineData("mail anna.92@example.dk")]
    public void Extract_MaskedRegions_YieldNothing(string text)
    {
        Assert.Empty(ValueExtractor.Extract(text, GroundingTestKit.Context).Values);
    }

    [Theory]
    [InlineData("about 7.8 hours")]
    [InlineData("ca. 7 timer")]
    [InlineData("omkring kl. 23")]
    [InlineData("~92%")]
    public void Extract_HedgeWords_SetHedged(string text)
    {
        Assert.True(GroundingTestKit.Single(text).Hedged);
    }

    [Fact]
    public void Extract_UnhedgedValue_IsNotHedged()
    {
        Assert.False(GroundingTestKit.Single("Africa 72 kg").Hedged);
    }

    [Fact]
    public void Extract_CanonicalSleepMessage_FindsThreeValuesWithExactOffsets()
    {
        const string text = "You slept 7h47m and fell asleep at 23:10, sleep score 92%";

        var values = ValueExtractor.Extract(text, GroundingTestKit.Context).Values;

        Assert.Equal(["7h47m", "23:10", "92%"], values.Select(v => text.Substring(v.Start, v.Length)));
        Assert.Equal([GroundingValueKind.Duration, GroundingValueKind.ClockTime, GroundingValueKind.Percent], values.Select(v => v.Kind));
    }

    [Fact]
    public void Extract_PrecisionFollowsDisplayedDecimals()
    {
        Assert.Equal(6, GroundingTestKit.Single("7.8 hours").Precision, precision: 6);
        Assert.Equal(1, GroundingTestKit.Single("7h47m").Precision);
        Assert.Equal(0.1, GroundingTestKit.Single("72.4 kg").Precision, precision: 6);
    }

    [Fact]
    public void Extract_LongText_IsCappedAndFlagged()
    {
        var text = string.Concat(Enumerable.Repeat("x ", ValueExtractor.MaxTextChars)) + " 92%";

        var result = ValueExtractor.Extract(text, GroundingTestKit.Context);

        Assert.True(result.Truncated);
        Assert.Empty(result.Values);
    }

    [Fact]
    public void Extract_MaxValues_KeepsTheFirst()
    {
        var text = string.Join(", ", Enumerable.Range(10, 20).Select(i => i + "%"));

        var result = ValueExtractor.Extract(text, GroundingTestKit.Context, maxValues: 5);

        Assert.Equal(5, result.Values.Count);
        Assert.True(result.Truncated);
        Assert.Equal(10, result.Values[0].Value);
    }

    [Fact]
    public void Extract_LongTextWithoutAtSign_DoesNotTimeOut()
    {
        var result = ValueExtractor.Extract(new string('a', ValueExtractor.MaxTextChars), GroundingTestKit.Context);

        Assert.False(result.TimedOut);
    }
}
