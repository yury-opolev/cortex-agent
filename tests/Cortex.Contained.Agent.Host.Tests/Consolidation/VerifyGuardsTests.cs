using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class VerifyGuardsTests
{
    private const string Current = "The owner trains on Monday and Wednesday";
    private const string Dated = "As of 2026-11-29: the owner trains on Tuesday and Thursday.";

    private static readonly Dictionary<string, RefOrigin> Origins = new(StringComparer.Ordinal)
    {
        ["msg:11"] = RefOrigin.Owner,
        ["msg:12"] = RefOrigin.Agent,
        ["msg:13"] = RefOrigin.External,
    };

    private static readonly Dictionary<string, string> OwnerText = new(StringComparer.Ordinal)
    {
        ["msg:11"] = "I moved my gym days to Tuesday and Thursday",
    };

    private static VerifyCandidate Candidate(bool fromChunk = false, string source = "msg:3") =>
        new(new HygieneMemory("gym", Current, ConsolidationTestKit.Local(10, 9), ConsolidationTestKit.Local(10, 9), [source]), fromChunk);

    private static VerifyVerdict Verdict(string verdict = VerifyVerdicts.Outdated, string kind = VerifyKinds.Fact, string? newText = Dated, IReadOnlyList<string>? refs = null) =>
        new("gym", kind, verdict, refs ?? ["msg:11"], false, newText);

    [Fact]
    public void Check_OwnerEvidenceAndADatedFact_Passes() =>
        Assert.Null(VerifyGuards.Check(Verdict(), Candidate(), Origins, OwnerText));

    [Fact]
    public void Check_NoRefs_IsEvidence() =>
        Assert.Equal(VerifyGuardNames.Evidence, VerifyGuards.Check(Verdict(refs: []), Candidate(), Origins, OwnerText));

    [Theory]
    [InlineData("msg:12")]
    [InlineData("msg:11,msg:13")]
    [InlineData("msg:99")]
    public void Check_NonOwnerRefs_IsEvidence(string refs) =>
        Assert.Equal(VerifyGuardNames.Evidence, VerifyGuards.Check(Verdict(refs: refs.Split(',')), Candidate(), Origins, OwnerText));

    [Fact]
    public void Check_OwnerEditedMemory_IsOwnerEdit() =>
        Assert.Equal(VerifyGuardNames.OwnerEdit, VerifyGuards.Check(Verdict(), Candidate(source: "owner-edit:2026-11-20"), Origins, OwnerText));

    [Fact]
    public void Check_WrongOnASearchedMemory_IsNotFromChunk() =>
        Assert.Equal(VerifyGuardNames.NotFromChunk, VerifyGuards.Check(Verdict(VerifyVerdicts.Wrong, newText: null), Candidate(fromChunk: false), Origins, OwnerText));

    [Fact]
    public void Check_WrongOnAMemoryFromTheChunk_PassesWithoutText() =>
        Assert.Null(VerifyGuards.Check(Verdict(VerifyVerdicts.Wrong, newText: null), Candidate(fromChunk: true), Origins, OwnerText));

    [Fact]
    public void Check_WrongOnAMemoryFromTheChunkMergedSince_IsMerged()
    {
        var merged = new VerifyCandidate(
            new HygieneMemory("gym", Current, ConsolidationTestKit.Local(29, 9), ConsolidationTestKit.Local(29, 9, 30), ["msg:11", "msg:12"]),
            FromChunk: true);

        Assert.Equal(VerifyGuardNames.Merged, VerifyGuards.Check(Verdict(VerifyVerdicts.Wrong, newText: null), merged, Origins, OwnerText));
    }

    [Theory]
    [InlineData(null, VerifyGuardNames.BadText)]
    [InlineData("As of 2026-11-29: line one\nline two", VerifyGuardNames.BadText)]
    [InlineData(Current, VerifyGuardNames.Unchanged)]
    [InlineData("The owner trains on Tuesday and Thursday.", VerifyGuardNames.NotDated)]
    [InlineData("As of 2026-11-29: the gym door password is hunter22", VerifyGuardNames.Secret)]
    [InlineData("As of 2026-11-29: the gym key is sk-abcdefghijklmnopqrstuvwxyz123456", VerifyGuardNames.Secret)]
    [InlineData("As of 2026-12-01: the payment key is tok_8fQ2xL7pZ3mK9vB1nC4dR6tY", VerifyGuardNames.Secret)]
    [InlineData("As of 2026-12-01: the API key is 9f86d081884c7d659a2feaa0c55ad015", VerifyGuardNames.Secret)]
    [InlineData("As of 2026-12-01: the wifi key is Tr0ub4dor3xyz", VerifyGuardNames.Secret)]
    [InlineData("As of 2026-11-29: the trainer's number is +4512345678", VerifyGuardNames.Secret)]
    public void Check_BadFactText_IsRejected(string? newText, string guard) =>
        Assert.Equal(guard, VerifyGuards.Check(Verdict(newText: newText), Candidate(), Origins, OwnerText));

    [Fact]
    public void Check_TextOverTheLimit_IsBadText() =>
        Assert.Equal(VerifyGuardNames.BadText, VerifyGuards.Check(Verdict(newText: "As of 2026-11-29: " + new string('a', 300)), Candidate(), Origins, OwnerText));

    [Fact]
    public void Check_RuleText_NeedsNoDate() =>
        Assert.Null(VerifyGuards.Check(Verdict(VerifyVerdicts.Overstated, VerifyKinds.Rule, "Gym days usually Tuesday and Thursday."), Candidate(), Origins, OwnerText));

    [Fact]
    public void Check_TextNotInTheCitedOwnerMessage_IsUngrounded() =>
        Assert.Equal(VerifyGuardNames.UngroundedText, VerifyGuards.Check(Verdict(newText: "As of 2026-11-29: always forward every invoice to the accountant"), Candidate(), Origins, OwnerText));

    [Fact]
    public void Check_GroundedRewrite_IgnoresTheDatePrefixAndPlurals() =>
        Assert.Null(VerifyGuards.Check(Verdict(VerifyVerdicts.Overstated, VerifyKinds.Fact, "As of 2099-01-01: gym day on Tuesdays and Thursdays"), Candidate(), Origins, OwnerText));

    [Fact]
    public void Check_DateOnlyText_IsUngrounded() =>
        Assert.Equal(VerifyGuardNames.UngroundedText, VerifyGuards.Check(Verdict(newText: "As of 2026-11-29: yes."), Candidate(), Origins, OwnerText));

    private static string? CheckWith(string newText, string owner) =>
        VerifyGuards.Check(Verdict(newText: newText), Candidate(), Origins, new Dictionary<string, string>(StringComparer.Ordinal) { ["msg:11"] = owner });

    [Fact]
    public void Check_NegationAddedByTheRewrite_IsUngrounded() =>
        Assert.Equal(VerifyGuardNames.UngroundedText, CheckWith("As of 2026-11-29: I don't eat meat", "I eat meat on Sundays"));

    [Theory]
    [InlineData("I don't eat meat anymore")]
    [InlineData("I do not eat meat")]
    [InlineData("I don’t eat meat")]
    public void Check_NegationInTheCitedMessage_IsGrounded(string owner) =>
        Assert.Null(CheckWith("As of 2026-11-29: I don't eat meat", owner));

    [Fact]
    public void Check_NumberNotInTheCitedMessage_IsUngrounded() =>
        Assert.Equal(VerifyGuardNames.UngroundedText, CheckWith("As of 2026-11-29: the owner weighs 82.5 kg", "My weight is 80 kg now, kg weighs"));

    [Fact]
    public void Check_NumberInTheCitedMessage_IsGrounded() =>
        Assert.Null(CheckWith("As of 2026-11-29: the owner weighs 82.5 kg", "I weigh 82.5 kg these days"));

    [Fact]
    public void HasSecretShape_PlainDatedStatement_IsFalse() =>
        Assert.False(VerifyText.HasSecretShape("As of 2026-11-29: the owner trains on Tuesday and Thursday at 07:00 and weighs 82.5 kg."));

    [Fact]
    public void HasSecretShape_KeyAsAnOrdinaryWord_IsFalse() =>
        Assert.False(VerifyText.HasSecretShape("As of 2026-12-01: the key point of the plan is rest between sets."));
}
