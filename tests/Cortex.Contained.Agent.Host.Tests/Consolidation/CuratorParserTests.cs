using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class CuratorParserTests
{
    [Fact]
    public void AllThreeOps_AreRead()
    {
        var change = CuratorParser.Parse("""
            {"rationale":"Owner prefers 24-hour times.","ops":[
              {"op":"add","afterHeading":"Tips","text":"- Prefer 24-hour times"},
              {"op":"Replace","line":2,"oldText":"- Be brief","newText":"- Be concise"},
              {"op":"remove","line":5,"oldText":"- Use metric units"}]}
            """);

        Assert.Equal("Owner prefers 24-hour times.", change.Rationale);
        Assert.Equal(
            [
                new LineOp(LineOpKinds.Add) { AfterHeading = "Tips", NewText = "- Prefer 24-hour times" },
                new LineOp(LineOpKinds.Replace) { Line = 2, OldText = "- Be brief", NewText = "- Be concise" },
                new LineOp(LineOpKinds.Remove) { Line = 5, OldText = "- Use metric units" },
            ],
            change.Ops);
    }

    [Fact]
    public void Rationale_IsOneLineOfAtMost300Chars()
    {
        var change = CuratorParser.Parse("{\"rationale\":\"a\\nb " + new string('c', 400) + "\",\"ops\":[]}");

        Assert.Equal(CuratorParser.MaxRationaleChars, change.Rationale.Length);
        Assert.StartsWith("a b", change.Rationale, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("I suggest adding a line.")]
    [InlineData("{\"ops\":[")]
    public void Malformed_IsNoChange(string content)
    {
        var change = CuratorParser.Parse(content);

        Assert.Empty(change.Ops);
        Assert.Equal(string.Empty, change.Rationale);
    }
}
