using Cortex.Contained.Agent.Host.Consolidation;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class LessonParserTests
{
    private static readonly HashSet<string> Refs = new(StringComparer.Ordinal) { "msg:11", "msg:12", "ev_a" };
    private static readonly string[] Skills = ["weather"];

    private static IReadOnlyList<ParsedLesson> Parse(string content) => LessonParser.Parse(content, Refs, Skills);

    [Fact]
    public void ValidLesson_IsParsed()
    {
        var lesson = Assert.Single(Parse("""{"lessons":[{"kind":"Owner_Correction","target":"self-notes","refs":["msg:11","msg:11"],"lesson":"Check the calendar before stating meeting times."}]}"""));

        Assert.Equal(LessonKinds.OwnerCorrection, lesson.Kind);
        Assert.Equal(RuleTargets.SelfNotes, lesson.Target);
        Assert.Equal("Check the calendar before stating meeting times.", lesson.Text);
        Assert.Equal(["msg:11"], lesson.Refs);
    }

    [Fact]
    public void LessonWithOnlyUnknownRefs_IsSkipped()
    {
        Assert.Empty(Parse("""{"lessons":[{"kind":"preference","refs":["msg:999"],"lesson":"Use metric units."}]}"""));
    }

    [Theory]
    [InlineData("skill:weather", "skill:weather")]
    [InlineData("skill:unknown", RuleTargets.SelfNotes)]
    [InlineData(null, RuleTargets.SelfNotes)]
    public void Target_IsAKnownSkillOrSelfNotes(string? target, string expected)
    {
        var json = target is null
            ? """{"lessons":[{"kind":"preference","refs":["msg:12"],"lesson":"x"}]}"""
            : "{\"lessons\":[{\"kind\":\"preference\",\"target\":\"" + target + "\",\"refs\":[\"msg:12\"],\"lesson\":\"x\"}]}";

        Assert.Equal(expected, Assert.Single(Parse(json)).Target);
    }

    [Fact]
    public void LongMultiLineLesson_IsOneLineOfAtMost200Chars()
    {
        var lesson = Assert.Single(Parse("{\"lessons\":[{\"kind\":\"failure\",\"refs\":[\"ev_a\"],\"lesson\":\"first\\nsecond " + new string('y', 300) + "\"}]}"));

        Assert.Equal(LessonParser.MaxLessonChars, lesson.Text.Length);
        Assert.StartsWith("first second", lesson.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownKindsAreSkipped_AndAtMostFiveAreKept()
    {
        var items = string.Join(",", Enumerable.Range(0, 7).Select(i => "{\"kind\":\"preference\",\"refs\":[\"msg:11\"],\"lesson\":\"l" + i + "\"}"));

        Assert.Empty(Parse("""{"lessons":[{"kind":"rule","refs":["msg:11"],"lesson":"x"}]}"""));
        Assert.Equal(LessonParser.MaxLessons, Parse("{\"lessons\":[" + items + "]}").Count);
    }

    [Theory]
    [InlineData("no json here")]
    [InlineData("{\"lessons\":[")]
    public void Malformed_IsEmpty(string content)
    {
        Assert.Empty(Parse(content));
    }
}
