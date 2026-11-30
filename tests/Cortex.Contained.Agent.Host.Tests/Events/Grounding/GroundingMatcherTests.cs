using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class GroundingMatcherTests
{
    private const string Fitbit = """{"sleep":[{"dateOfSleep":"2026-11-29","startTime":"2026-11-29T23:10:00.000","minutesAsleep":467,"timeInBed":503}]}""";

    [Theory]
    [InlineData("You slept 7h47m", Fitbit, GroundingStatus.Grounded)]
    [InlineData("Du sov 7 t 47 min", Fitbit, GroundingStatus.Grounded)]
    [InlineData("You slept 7.8 hours", Fitbit, GroundingStatus.Grounded)]
    [InlineData("You slept 7.9 hours", Fitbit, GroundingStatus.Ungrounded)]
    [InlineData("You slept about 7.5 hours", Fitbit, GroundingStatus.Grounded)]
    [InlineData("You slept 7.5 hours", Fitbit, GroundingStatus.Ungrounded)]
    [InlineData("in bed 503 min", Fitbit, GroundingStatus.Grounded)]
    [InlineData("You fell asleep at 23:10", Fitbit, GroundingStatus.Grounded)]
    [InlineData("You fell asleep at 11:10 pm", """{"startTime":"2026-11-29T22:10:00Z"}""", GroundingStatus.Grounded)]
    [InlineData("faldt i søvn omkring kl. 23", Fitbit, GroundingStatus.Grounded)]
    [InlineData("faldt i søvn kl. 23", Fitbit, GroundingStatus.Ungrounded)]
    [InlineData("sleep score 92%", Fitbit, GroundingStatus.Ungrounded)]
    [InlineData("sleep score 92%", """{"score":92}""", GroundingStatus.Grounded)]
    [InlineData("You slept 7 h", """{"value":7}""", GroundingStatus.Ungrounded)]
    [InlineData("You slept 7 h", """{"value":420}""", GroundingStatus.Grounded)]
    [InlineData("8 432 steps", """{"summary":{"steps":8432}}""", GroundingStatus.Grounded)]
    [InlineData("1,234 people", """{"count":1234}""", GroundingStatus.Grounded)]
    [InlineData("i går", Fitbit, GroundingStatus.Ungrounded)]
    [InlineData("i dag", Fitbit, GroundingStatus.Grounded)]
    public void Match_SingleValue_IsLabelledAgainstEvidence(string text, string evidence, GroundingStatus expected)
    {
        var result = GroundingTestKit.Check(text, evidence: [("ev_1", evidence)]);

        Assert.Equal(expected, Assert.Single(result.Spans).Status);
    }

    [Theory]
    [InlineData("Du sov 7.47", """{"value":300}""", GroundingStatus.Unchecked)]
    [InlineData("Du sov 7.47", Fitbit, GroundingStatus.Unchecked)]
    [InlineData("Price 12.99", """{"value":300}""", GroundingStatus.Ungrounded)]
    [InlineData("Ratio 7.5", """{"value":300}""", GroundingStatus.Ungrounded)]
    [InlineData("Count 1234.47", """{"value":300}""", GroundingStatus.Ungrounded)]
    public void Match_BareNumberMissWithATimeReading_IsUncheckedNotUngrounded(string text, string evidence, GroundingStatus expected)
    {
        var result = GroundingTestKit.Check(text, evidence: [("ev_1", evidence)]);

        Assert.Equal(expected, Assert.Single(result.Spans).Status);
    }

    [Theory]
    [InlineData("2 hours", """{"value":120}""", GroundingStatus.Grounded)]
    [InlineData("2 hours", """{"value":97}""", GroundingStatus.Ungrounded)]
    [InlineData("467 min", "28020", GroundingStatus.Grounded)]
    [InlineData("3 km", """{"value":3000}""", GroundingStatus.Grounded)]
    [InlineData("3 km", """{"value":2500}""", GroundingStatus.Ungrounded)]
    public void Match_UnitlessEvidence_MustExpressTheValueExactly(string text, string evidence, GroundingStatus expected)
    {
        var result = GroundingTestKit.Check(text, evidence: [("ev_1", evidence)]);

        Assert.Equal(expected, Assert.Single(result.Spans).Status);
    }

    [Theory]
    [InlineData("You slept 7:47", """{"minutesAsleep":467}""", GroundingStatus.Grounded)]
    [InlineData("You slept 7:47", """{"minutesAsleep":400}""", GroundingStatus.Ungrounded)]
    [InlineData("You slept 7h47m", "asleep 7:47", GroundingStatus.Grounded)]
    [InlineData("You slept 7h 47m", "asleep 7:47", GroundingStatus.Grounded)]
    [InlineData("You slept 7h47m", "asleep 7:50", GroundingStatus.Ungrounded)]
    [InlineData("You fell asleep at 23:10", "asleep 23:10", GroundingStatus.Grounded)]
    public void Match_BareHourMinute_MatchesDurationOfTheSameMinutes(string text, string evidence, GroundingStatus expected)
    {
        var result = GroundingTestKit.Check(text, evidence: [("ev_1", evidence)]);

        Assert.Equal(expected, Assert.Single(result.Spans).Status);
    }

    [Fact]
    public void Match_YesterdayResolvedAtSendTime_MatchesYesterdaysDate()
    {
        var result = GroundingTestKit.Check("yesterday", evidence: [("ev_1", """{"dateOfSleep":"2026-11-28"}""")]);

        Assert.Equal(GroundingStatus.Grounded, Assert.Single(result.Spans).Status);
    }

    [Fact]
    public void Match_CanonicalCase_TwoGroundedOneNotFound()
    {
        const string text = "You slept 7h47m and fell asleep at 23:10, sleep score 92%";

        var result = GroundingTestKit.Check(text, evidence: [("ev_fitbit", Fitbit)]);

        Assert.Equal([GroundingStatus.Grounded, GroundingStatus.Grounded, GroundingStatus.Ungrounded], result.Spans.Select(s => s.Status));
        Assert.Equal(["ev_fitbit", "ev_fitbit", null], result.Spans.Select(s => s.EvidenceId));
        Assert.Equal((2, 0, 1, 0), (result.Grounded, result.Owner, result.Ungrounded, result.Unchecked));
        Assert.Equal(GroundingResult.ShaOf(text), result.TextSha);
    }

    [Fact]
    public void Match_OwnerStatedValue_IsOwnerBeforeEvidence()
    {
        var owner = ValueExtractor.Extract("Wake me at 07:00", GroundingTestKit.Context).Values.Select(EvidenceValue.From).ToList();

        var result = GroundingTestKit.Check("Alarm set for 07:00", owner, evidence: [("ev_1", """{"alarm":"07:00"}""")]);

        var span = Assert.Single(result.Spans);
        Assert.Equal(GroundingStatus.Owner, span.Status);
        Assert.Null(span.EvidenceId);
    }

    [Fact]
    public void Match_NewestEvidenceWins()
    {
        var result = GroundingTestKit.Check("467 min", evidence: [("ev_new", """{"minutes":467}"""), ("ev_old", """{"minutes":467}""")]);

        Assert.Equal("ev_new", Assert.Single(result.Spans).EvidenceId);
    }

    [Theory]
    [InlineData("""{"line":"Blue Line 2"}""", GroundingStatus.Grounded)]
    [InlineData("""{"line":"Red Line"}""", GroundingStatus.Unchecked)]
    public void Match_Names_AreGroundedOrUnchecked(string evidence, GroundingStatus expected)
    {
        var result = GroundingTestKit.Check("Take \"Blue Line\"", evidence: [("ev_1", evidence)]);

        Assert.Equal(expected, Assert.Single(result.Spans).Status);
    }

    [Fact]
    public void Match_Partial_LeavesUnmatchedValuesUnchecked()
    {
        var result = GroundingTestKit.Check("sleep score 92%", partial: true, evidence: [("ev_1", Fitbit)]);

        Assert.Equal(GroundingStatus.Unchecked, Assert.Single(result.Spans).Status);
        Assert.True(result.Partial);
        Assert.Equal(0, result.Ungrounded);
    }

    [Fact]
    public void Match_MoreValuesThanMaxSpans_CountsTheRestAsOmitted()
    {
        var result = GroundingTestKit.Check("10%, 20%, 30%", maxSpans: 2);

        Assert.Equal(2, result.Spans.Count);
        Assert.Equal(1, result.Omitted);
        Assert.Equal(3, result.Ungrounded);
    }

    [Fact]
    public void Match_LargeMessageAgainstFullRun_IsFast()
    {
        var text = string.Concat(Enumerable.Repeat("Slept 7h47m at 23:10, 92% score, 8 432 steps. ", 220));
        var evidence = Enumerable.Range(0, 20)
            .Select(i => new EvidenceItem($"ev_{i}", [.. Enumerable.Range(0, 100).Select(j => new EvidenceValue(GroundingValueKind.Number, (i * 100) + j))]))
            .ToList();
        var values = ValueExtractor.Extract(text, GroundingTestKit.Context).Values;
        GroundingMatcher.Match(text, values, [], evidence, 40, partial: false);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var extracted = ValueExtractor.Extract(text, GroundingTestKit.Context).Values;
        GroundingMatcher.Match(text, extracted, [], evidence, 40, partial: false);
        watch.Stop();

        Assert.True(text.Length >= 10_000);
        // A guard against pathological (quadratic) behaviour, not a benchmark: it must hold on a loaded CI machine.
        Assert.True(watch.ElapsedMilliseconds < 500, $"{watch.ElapsedMilliseconds} ms");
    }
}
