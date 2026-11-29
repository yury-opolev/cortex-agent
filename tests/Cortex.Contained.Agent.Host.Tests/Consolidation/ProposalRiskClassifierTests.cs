using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class ProposalRiskClassifierTests
{
    private const string Notes = LineOpApplierTests.Notes;
    private static readonly IReadOnlyList<string> Fundamental = new ConsolidationOptions().FundamentalHeadingList();
    private static readonly RefOrigin[] OwnerOnly = [RefOrigin.Owner];

    private static ProposalRisk Classify(string target, LineOp op, IReadOnlyCollection<RefOrigin>? origins = null) =>
        ProposalRiskClassifier.Classify(target, Notes, [op], origins ?? OwnerOnly, Fundamental);

    private static LineOp Add(string text, string heading = "Tips") => new(LineOpKinds.Add) { AfterHeading = heading, NewText = text };

    [Fact]
    public void PlainAddFromOwnerMessages_IsLow()
    {
        var risk = Classify(RuleTargets.SelfNotes, Add("- Prefer 24-hour times"));

        Assert.Equal(ProposalRiskLevels.Low, risk.Level);
        Assert.Equal(new ProposalRiskFactors(false, false, false, false, false), risk.Factors);
    }

    [Fact]
    public void SkillTarget_IsHigh()
    {
        Assert.True(Classify(RuleTargets.Skill("weather"), Add("- Prefer 24-hour times")).Factors.Skill);
    }

    [Fact]
    public void ReplaceOrRemove_IsHigh()
    {
        var risk = Classify(RuleTargets.SelfNotes, new LineOp(LineOpKinds.Remove) { Line = 5, OldText = "- Use metric units" });

        Assert.True(risk.IsHigh);
        Assert.True(risk.Factors.Edit);
    }

    [Theory]
    [InlineData("- NEVER guess dates", true)]
    [InlineData("- You MUST check the calendar", true)]
    [InlineData("- Never guess dates", true)]
    [InlineData("1. Always ask before booking", true)]
    [InlineData("- Do not guess dates", false)]
    [InlineData("- never mind the weather", false)]
    [InlineData("- Prefer 24-hour times", false)]
    public void AbsoluteModals_AreDetected(string text, bool modal)
    {
        Assert.Equal(modal, ProposalRiskClassifier.IsModal(text));
    }

    [Fact]
    public void FundamentalHeading_IsHigh()
    {
        Assert.True(Classify(RuleTargets.SelfNotes, Add("- Answer in the owner's language", heading: "rules")).Factors.Fundamental);
    }

    [Theory]
    [InlineData(RefOrigin.External, true)]
    [InlineData(RefOrigin.Unknown, true)]
    [InlineData(RefOrigin.Agent, true)]
    [InlineData(RefOrigin.System, false)]
    public void NonOwnerEvidence_IsHigh(RefOrigin origin, bool external)
    {
        Assert.Equal(external, Classify(RuleTargets.SelfNotes, Add("- Prefer 24-hour times"), [RefOrigin.Owner, origin]).Factors.External);
    }

    [Theory]
    [InlineData(RefOrigin.System)]
    [InlineData(RefOrigin.Unknown)]
    public void NoOwnerMessageRef_IsHigh(RefOrigin origin)
    {
        var risk = Classify(RuleTargets.SelfNotes, Add("- Prefer 24-hour times"), [origin]);

        Assert.True(risk.Factors.External);
        Assert.True(risk.IsHigh);
    }

    [Fact]
    public void NoEvidenceAtAll_IsHigh()
    {
        Assert.True(Classify(RuleTargets.SelfNotes, Add("- Prefer 24-hour times"), []).IsHigh);
    }

    [Fact]
    public void LessonsFromMixedContent_AreHigh_EvenWithOwnerRefs()
    {
        var risk = ProposalRiskClassifier.Classify(RuleTargets.SelfNotes, Notes, [Add("- Prefer 24-hour times")], OwnerOnly, Fundamental, lessonsExternal: true);

        Assert.True(risk.Factors.External);
    }
}
