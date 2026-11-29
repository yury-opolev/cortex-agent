using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class LineDiffTests
{
    private const string Notes = LineOpApplierTests.Notes;

    [Fact]
    public void Replace_ShowsRemovedThenAdded_WithTwoLinesOfContext_AndGaps()
    {
        var diff = LineDiff.ForOps(Notes, [new LineOp(LineOpKinds.Replace) { Line = 5, OldText = "- Use metric units", NewText = "- Use SI units" }]);

        Assert.Equal(
            [DiffLineKinds.Gap, DiffLineKinds.Context, DiffLineKinds.Context, DiffLineKinds.Removed, DiffLineKinds.Added, DiffLineKinds.Context, DiffLineKinds.Context, DiffLineKinds.Gap],
            diff.Select(d => d.Kind));
        Assert.Equal(new DiffLine(DiffLineKinds.Removed, 5, null, "- Use metric units"), diff[3]);
        Assert.Equal(new DiffLine(DiffLineKinds.Added, null, 5, "- Use SI units"), diff[4]);
    }

    [Fact]
    public void Add_AppearsAtTheEndOfItsSection()
    {
        var diff = LineDiff.ForOps(Notes, [new LineOp(LineOpKinds.Add) { AfterHeading = "Tips", NewText = "- Prefer 24-hour times" }]);

        var added = Assert.Single(diff, d => d.Kind == DiffLineKinds.Added);
        Assert.Equal(7, added.NewLine);
        Assert.Equal("- Check memory first", diff[diff.ToList().IndexOf(added) - 1].Text);
        Assert.Equal(DiffLineKinds.Gap, diff[0].Kind);
    }
}
