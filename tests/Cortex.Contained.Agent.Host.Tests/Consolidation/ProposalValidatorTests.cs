using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class ProposalValidatorTests
{
    private const string Notes = LineOpApplierTests.Notes;
    private static readonly HashSet<string> NoRejections = new(StringComparer.Ordinal);

    private static LineOp Add(string text, string heading = "Tips") => new(LineOpKinds.Add) { AfterHeading = heading, NewText = text };

    private static ProposalValidation Validate(IReadOnlyList<LineOp> ops, ProposalLimits? limits = null, IReadOnlySet<string>? rejected = null) =>
        ProposalValidator.Validate(Notes, ops, limits ?? ProposalLimits.Default(5), rejected ?? NoRejections);

    private static string RuleOf(ProposalValidation validation) => Assert.Single(validation.Dropped).Rule;

    [Fact]
    public void PlainAdd_IsAccepted()
    {
        var validation = Validate([Add("- Prefer 24-hour times")]);

        Assert.Single(validation.Accepted);
        Assert.Empty(validation.Dropped);
    }

    [Fact]
    public void ReplaceWithAStaleOldText_FailsThePrecondition()
    {
        Assert.Equal(ProposalDropRules.Precondition, RuleOf(Validate([new LineOp(LineOpKinds.Replace) { Line = 2, OldText = "- Be short", NewText = "- Be concise" }])));
    }

    [Fact]
    public void NearDuplicateOfAnExistingLine_IsDropped()
    {
        Assert.Equal(ProposalDropRules.Duplicate, RuleOf(Validate([Add("- use metric units.")])));
    }

    [Fact]
    public void MultiLineAndTooLongTexts_AreDropped()
    {
        Assert.Equal(ProposalDropRules.MultiLine, RuleOf(Validate([Add("- one\n- two")])));
        Assert.Equal(ProposalDropRules.TooLong, RuleOf(Validate([Add("- " + new string('x', 300))])));
    }

    [Fact]
    public void PreviouslyRejectedText_IsDropped()
    {
        var op = Add("- Prefer 24-hour times");

        Assert.Equal(ProposalDropRules.Rejected, RuleOf(Validate([op], rejected: new HashSet<string>(StringComparer.Ordinal) { RuleText.OpHash(op) })));
    }

    [Fact]
    public void AddUnderAMissingHeading_IsDropped()
    {
        Assert.Equal(ProposalDropRules.HeadingMissing, RuleOf(Validate([Add("- x y z", heading: "Nowhere")])));
    }

    [Fact]
    public void SameLineTwice_KeepsTheFirst()
    {
        var validation = Validate(
        [
            new LineOp(LineOpKinds.Replace) { Line = 2, OldText = "- Be brief", NewText = "- Be concise" },
            new LineOp(LineOpKinds.Remove) { Line = 2, OldText = "- Be brief" },
        ]);

        Assert.Single(validation.Accepted);
        Assert.Equal(ProposalDropRules.SameLine, RuleOf(validation));
    }

    [Fact]
    public void OpsBeyondTheCap_AreDropped()
    {
        var validation = Validate([Add("- Prefer 24-hour times"), Add("- Ask before booking travel")], ProposalLimits.Default(1));

        Assert.Single(validation.Accepted);
        Assert.Equal(ProposalDropRules.OpCap, RuleOf(validation));
    }

    [Fact]
    public void ResultOverTheSizeCap_DropsTheLastOps()
    {
        var limits = ProposalLimits.Default(5) with { MaxFileChars = Notes.Length + 10 };

        Assert.Equal(ProposalDropRules.Size, RuleOf(Validate([Add("- Prefer 24-hour times always")], limits)));
    }

    [Theory]
    [InlineData("rewrite", null, null, "x")]
    [InlineData(LineOpKinds.Replace, 2, null, "x")]
    [InlineData(LineOpKinds.Remove, 2, "- Be brief", "x")]
    [InlineData(LineOpKinds.Add, 2, null, "x")]
    public void MalformedOps_AreShapeErrors(string kind, int? line, string? oldText, string? newText)
    {
        var op = new LineOp(kind) { Line = line, OldText = oldText, NewText = newText, AfterHeading = kind == LineOpKinds.Add ? "Tips" : null };

        Assert.Equal(ProposalDropRules.Shape, RuleOf(Validate([op])));
    }

    [Fact]
    public void PreconditionsHold_ChecksLinesAndHeadings()
    {
        Assert.True(ProposalValidator.PreconditionsHold(Notes, [new LineOp(LineOpKinds.Remove) { Line = 5, OldText = "- Use metric units" }, Add("- x")]));
        Assert.False(ProposalValidator.PreconditionsHold(Notes.Replace("- Use metric units", "- Use SI units", StringComparison.Ordinal), [new LineOp(LineOpKinds.Remove) { Line = 5, OldText = "- Use metric units" }]));
        Assert.False(ProposalValidator.PreconditionsHold(Notes, [Add("- x", heading: "Gone")]));
    }
}
