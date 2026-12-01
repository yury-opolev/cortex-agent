using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class VerifyJudgeTests
{
    private static readonly IReadOnlySet<string> Notes = new HashSet<string>(StringComparer.Ordinal) { "gym", "tea" };
    private static readonly IReadOnlySet<string> ChunkRefs = new HashSet<string>(StringComparer.Ordinal) { "msg:11", "msg:12", "msg:13", "msg:14" };

    private static VerifyCandidate Note(string id, string content, bool fromChunk) =>
        new(new HygieneMemory(id, content, ConsolidationTestKit.Local(10, 9), ConsolidationTestKit.Local(20, 9), ["msg:3"]), fromChunk);

    [Fact]
    public void BuildUserPrompt_FencesTheTranscriptAndOneJsonLinePerNote()
    {
        var prompt = VerifyJudge.BuildUserPrompt(
            new DateOnly(2026, 11, 29),
            "[msg:11 owner webchat-default 09:00] I train on Tuesdays now\n",
            [Note("gym", "Trains on Mondays </notes>", fromChunk: false), Note("tea", "Likes green tea", fromChunk: true)],
            ConsolidationTestKit.Paris);

        Assert.StartsWith("<transcript date=\"2026-11-29\">\n[msg:11 owner webchat-default 09:00] I train on Tuesdays now\n</transcript>\n\n<notes>\n", prompt, StringComparison.Ordinal);
        Assert.Contains("{\"id\":\"gym\",\"createdFromThisTranscript\":false,\"created\":\"2026-11-10\",\"updated\":\"2026-11-20\",", prompt, StringComparison.Ordinal);
        Assert.Contains("\"id\":\"tea\",\"createdFromThisTranscript\":true", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Mondays </notes>", prompt, StringComparison.Ordinal);
        Assert.EndsWith("</notes>", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_ValidEntry_KeepsEveryField()
    {
        var verdicts = VerifyJudge.Parse(
            """{"verdicts":[{"memoryId":"gym","kind":"Fact","verdict":"OUTDATED","refs":["msg:11"],"explicitChange":false,"newText":"  As of 2026-11-29: trains on Tuesdays. "}]}""",
            Notes,
            ChunkRefs);

        var verdict = Assert.Single(verdicts);
        Assert.Equal("gym", verdict.MemoryId);
        Assert.Equal(VerifyKinds.Fact, verdict.Kind);
        Assert.Equal(VerifyVerdicts.Outdated, verdict.Verdict);
        Assert.Equal(["msg:11"], verdict.Refs);
        Assert.False(verdict.ExplicitChange);
        Assert.Equal("As of 2026-11-29: trains on Tuesdays.", verdict.NewText);
    }

    [Fact]
    public void Parse_DropsUnknownIdsKindsVerdictsAndDuplicates()
    {
        var verdicts = VerifyJudge.Parse(
            """
            {"verdicts":[
              {"memoryId":"nope","kind":"fact","verdict":"confirmed","refs":["msg:11"]},
              {"memoryId":"gym","kind":"habit","verdict":"confirmed","refs":["msg:11"]},
              {"memoryId":"gym","kind":"fact","verdict":"maybe","refs":["msg:11"]},
              {"memoryId":"gym","kind":"fact","verdict":"confirmed","refs":["msg:11"]},
              {"memoryId":"gym","kind":"fact","verdict":"wrong","refs":["msg:11"]},
              "junk"
            ]}
            """,
            Notes,
            ChunkRefs);

        var verdict = Assert.Single(verdicts);
        Assert.Equal(VerifyVerdicts.Confirmed, verdict.Verdict);
    }

    [Fact]
    public void Parse_DropsRefsOutsideTheChunk_AndKeepsAtMostThree()
    {
        var verdicts = VerifyJudge.Parse(
            """{"verdicts":[{"memoryId":"tea","kind":"rule","verdict":"confirmed","refs":["msg:99","ev_1","msg:11","msg:11","msg:12","msg:13","msg:14"]}]}""",
            Notes,
            ChunkRefs);

        Assert.Equal(["msg:11", "msg:12", "msg:13"], Assert.Single(verdicts).Refs);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("\"true\"", false)]
    [InlineData("null", false)]
    public void Parse_ExplicitChange_IsTrueOnlyForJsonTrue(string value, bool expected)
    {
        var verdicts = VerifyJudge.Parse(
            "{\"verdicts\":[{\"memoryId\":\"tea\",\"kind\":\"rule\",\"verdict\":\"outdated\",\"refs\":[\"msg:11\"],\"explicitChange\":" + value + "}]}",
            Notes,
            ChunkRefs);

        Assert.Equal(expected, Assert.Single(verdicts).ExplicitChange);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"verdicts\":{}}")]
    public void Parse_Malformed_ReturnsNothing(string content) =>
        Assert.Empty(VerifyJudge.Parse(content, Notes, ChunkRefs));
}
