using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class LineOpApplierTests
{
    internal const string Notes = "## Rules\n- Be brief\n\n## Tips\n- Use metric units\n- Check memory first\n\n## End";

    [Fact]
    public void Add_GoesAfterTheLastLineOfItsSection()
    {
        var result = LineOpApplier.Apply(Notes, [new LineOp(LineOpKinds.Add) { AfterHeading = "tips", NewText = "- Prefer 24-hour times" }]);

        Assert.Equal("## Rules\n- Be brief\n\n## Tips\n- Use metric units\n- Check memory first\n- Prefer 24-hour times\n\n## End", result);
    }

    [Fact]
    public void ReplaceRemoveAndAdd_UseTheOriginalLineNumbers()
    {
        var result = LineOpApplier.Apply(
            Notes,
            [
                new LineOp(LineOpKinds.Replace) { Line = 2, OldText = "- Be brief", NewText = "- Be concise" },
                new LineOp(LineOpKinds.Remove) { Line = 5, OldText = "- Use metric units" },
                new LineOp(LineOpKinds.Add) { AfterHeading = "## Rules", NewText = "- Answer in the owner's language" },
            ]);

        Assert.Equal("## Rules\n- Be concise\n- Answer in the owner's language\n\n## Tips\n- Check memory first\n\n## End", result);
    }

    [Fact]
    public void AddUnderAMissingHeading_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => LineOpApplier.Apply(Notes, [new LineOp(LineOpKinds.Add) { AfterHeading = "Nope", NewText = "x" }]));
    }

    [Fact]
    public void Numbered_PrefixesOneBasedLineNumbers()
    {
        Assert.Equal("   1| a\n   2| b\n", RuleText.Numbered("a\r\nb"));
    }

    [Theory]
    [InlineData("- Use metric units", "use METRIC units!", 1.0)]
    [InlineData("- Use metric units", "- Prefer 24-hour times", 0.0)]
    public void Jaccard_ComparesNormalisedWords(string a, string b, double expected)
    {
        Assert.Equal(expected, RuleText.Jaccard(a, b), 3);
    }

    [Fact]
    public void OpHash_IgnoresCaseAndSpacing_AndSeparatesRemovals()
    {
        var add = new LineOp(LineOpKinds.Add) { AfterHeading = "Tips", NewText = "- Prefer  24-hour times " };
        var same = new LineOp(LineOpKinds.Replace) { Line = 2, OldText = "x", NewText = "- prefer 24-hour TIMES" };
        var removal = new LineOp(LineOpKinds.Remove) { Line = 2, OldText = "- Prefer 24-hour times" };

        Assert.Equal(RuleText.OpHash(add), RuleText.OpHash(same));
        Assert.NotEqual(RuleText.OpHash(add), RuleText.OpHash(removal));
    }

    [Fact]
    public void HeadingAbove_FindsTheSectionOfALine()
    {
        var lines = RuleText.SplitLines(Notes);

        Assert.Equal("Tips", RuleText.HeadingAbove(lines, 5));
        Assert.Equal("Rules", RuleText.HeadingAbove(lines, 0));
    }
}
