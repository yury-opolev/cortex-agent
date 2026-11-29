using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class GroundingRebaseTests
{
    [Fact]
    public void Flatten_MatchesSplitJoinAndMapsEveryCharacter()
    {
        const string text = "  Rain\n from   07:00, 6°C. ";

        var flat = GroundingRebase.Flatten(text, 400);

        Assert.Equal(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), flat.Text);
        Assert.Equal('0', flat.Text[flat.Map[text.IndexOf("07:00", StringComparison.Ordinal)]]);
    }

    [Fact]
    public void Flatten_Cut_EndsWithEllipsisAndKeepsLength()
    {
        var flat = GroundingRebase.Flatten("abcdefghijklmnop", 10);

        Assert.Equal("abcdefghi…", flat.Text);
        Assert.Equal(9, flat.KeptLength);
    }

    [Fact]
    public void Rebase_ShiftsSurvivingSpansAndDropsCutOnes()
    {
        const string item = "Slept\n7h47m,   score 92%";
        var result = GroundingTestKit.Check(item, evidence: [("ev_1", """{"minutesAsleep":467}""")]);
        var flat = GroundingRebase.Flatten(item, 16);

        var spans = GroundingRebase.Rebase(result, flat, offset: 100);

        var span = Assert.Single(spans);
        Assert.Equal("7h47m", flat.Text.Substring(span.Start - 100, span.Length));
        Assert.Equal(GroundingStatus.Grounded, span.Status);
    }

    [Fact]
    public void Combine_CountsSurvivorsAndOmitsTheRest()
    {
        var a = GroundingTestKit.Check("7h47m and 92%", evidence: [("ev_1", """{"minutesAsleep":467}""")]);
        var kept = new[] { a.Spans[0] with { Start = 5 } };

        var combined = GroundingRebase.Combine([a], kept, "digest text");

        Assert.Equal((1, 0, 1), (combined.Grounded, combined.Ungrounded, combined.Omitted));
        Assert.Equal(GroundingResult.ShaOf("digest text"), combined.TextSha);
    }
}
