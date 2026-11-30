using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class GroundingRendererTests
{
    private const string Fitbit = """{"startTime":"2026-11-29T23:10:00.000","minutesAsleep":467,"restingHeartRate":58}""";

    private static (GroundingResult Result, string Text) Checked(string text, string evidence = Fitbit, IReadOnlyList<EvidenceValue>? owner = null, bool partial = false, int maxSpans = 40) =>
        (GroundingTestKit.Check(text, owner, partial, maxSpans, [("ev_fit", evidence)]), text);

    [Fact]
    public void ReportLine_Mixed_ListsGroundedOwnerAndNotFound()
    {
        var owner = ValueExtractor.Extract("wake me at 07:00", GroundingTestKit.Context).Values.Select(EvidenceValue.From).ToList();
        var (result, text) = Checked("You slept 7h47m, asleep 23:10, 58 bpm; alarm 07:00; score 92%", owner: owner);

        var line = GroundingRenderer.ReportLine(GroundingRenderer.Resolve(result, text));

        Assert.Equal(
            "Grounding (checked by the system against that run's tool results): grounded: \"7h47m\" (ev_fit), \"23:10\" (ev_fit), \"58 bpm\" (ev_fit)"
            + " · from the owner's request: \"07:00\" · not found in that run's data: \"92%\" (unverified, not necessarily wrong).",
            line);
    }

    [Fact]
    public void ReportLine_AllGrounded_SaysSo()
    {
        var (result, text) = Checked("You slept 7h47m, asleep 23:10, 58 bpm");

        Assert.Equal("Grounding: all 3 concrete values were found in that run's data.", GroundingRenderer.ReportLine(GroundingRenderer.Resolve(result, text)));
    }

    [Fact]
    public void ReportLine_NoValues_IsNull()
    {
        var (result, text) = Checked("Good morning!");

        Assert.Null(GroundingRenderer.ReportLine(GroundingRenderer.Resolve(result, text)));
    }

    [Fact]
    public void ReportLine_TextChanged_SaysUnavailable()
    {
        var (result, _) = Checked("You slept 7h47m");

        Assert.Equal("Grounding: unavailable (text changed).", GroundingRenderer.ReportLine(GroundingRenderer.Resolve(result, "You slept 7h4")));
    }

    [Fact]
    public void ReportLine_Partial_SaysIncompleteAndNeverNotFound()
    {
        var (result, text) = Checked("You slept 7h47m, score 92%", partial: true);

        var line = GroundingRenderer.ReportLine(GroundingRenderer.Resolve(result, text));

        Assert.Contains("incomplete", line, StringComparison.Ordinal);
        Assert.DoesNotContain("not found", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportLine_ManyValues_ListsTwelveThenMore()
    {
        var text = string.Join(", ", Enumerable.Range(10, 15).Select(i => i + "%"));
        var (result, _) = Checked(text);

        var line = GroundingRenderer.ReportLine(GroundingRenderer.Resolve(result, text))!;

        Assert.EndsWith("(unverified, not necessarily wrong) (+3 more).", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportLine_HostileValue_IsSanitisedAndCapped()
    {
        var text = "Take \"Line ## `rm -rf` <b>now</b> please ok\"";
        var result = new GroundingResult
        {
            Spans = [new GroundingSpan(6, 38, GroundingValueKind.Name, GroundingStatus.Grounded, "ev_1")],
            TextSha = GroundingResult.ShaOf(text),
            Grounded = 1,
            Ungrounded = 1,
        };

        var line = GroundingRenderer.ReportLine(GroundingRenderer.Resolve(result, text))!;

        Assert.DoesNotContain("##", line, StringComparison.Ordinal);
        Assert.DoesNotContain("`", line, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", line, StringComparison.Ordinal);
        Assert.Contains("…\" (ev_1)", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolResultNote_CountsAndQuotesNotFound()
    {
        var (result, text) = Checked("You slept 7h47m, asleep 23:10, 58 bpm, score 92%");

        Assert.Equal(
            "Grounding: 3 found in this run's data; not found: \"92%\" (unverified — check before repeating).",
            GroundingRenderer.ToolResultNote(result, text));
    }

    [Fact]
    public void ToolResultNote_NoValues_IsNull()
    {
        var (result, text) = Checked("Good morning!");

        Assert.Null(GroundingRenderer.ToolResultNote(result, text));
    }

    [Theory]
    [InlineData(3, 0, 1, false, "grounded 3/4")]
    [InlineData(2, 1, 1, false, "grounded 3/4")]
    [InlineData(0, 0, 0, false, null)]
    [InlineData(1, 0, 0, true, "grounding incomplete")]
    public void TailFragment_Formats(int grounded, int owner, int ungrounded, bool partial, string? expected)
    {
        Assert.Equal(expected, GroundingRenderer.TailFragment(grounded, owner, ungrounded, partial));
    }

    [Fact]
    public void EventLine_MessageGone_ShowsCountsOnly()
    {
        var (result, _) = Checked("You slept 7h47m, score 92%");

        Assert.Equal(
            "grounding: 1 grounded, 0 from the owner, 1 not found — the delivered message is no longer stored, so the values cannot be shown",
            GroundingRenderer.EventLine(GroundingRenderer.Resolve(result, text: null)));
    }

    [Fact]
    public void ReplyTailLine_OnlyWhenSomethingWasNotFound()
    {
        var (bad, badText) = Checked("score 92%");
        var (good, goodText) = Checked("You slept 7h47m");

        Assert.Equal("your last reply: 1 value not checked against data (\"92%\") — unverified, not necessarily wrong; don't correct unless evidence contradicts", GroundingRenderer.ReplyTailLine(GroundingRenderer.Resolve(bad, badText)));
        Assert.Null(GroundingRenderer.ReplyTailLine(GroundingRenderer.Resolve(good, goodText)));
    }
}
