using System.Text;
using Cortex.Contained.Agent.Host.RichPrompt;

namespace Cortex.Contained.Agent.Host.Tests.RichPrompt;

public sealed class RichPromptTextTests
{
    [Fact]
    public void Title_Untitled_IsTheFirst60ContentCharacters_WithLineEndsAsSpaces_AndAnEllipsis()
    {
        var content = "Prefers oat milk in coffee\nand never takes sugar; asks for it at every cafe visit";

        Assert.Equal("Prefers oat milk in coffee and never takes sugar; asks for i…", RichPromptText.Title(null, content));
        Assert.Equal("Short note on two lines", RichPromptText.Title("  ", "Short note\non two lines"));
        Assert.Equal("Gym plan", RichPromptText.Title("  Gym plan ", content));
    }

    [Fact]
    public void Title_AndTopic_AreFlattened_SoAnOwnerWrittenTitleCannotRestructureThePrompt()
    {
        Assert.Equal("Plan  '' Skills (full text) ''' x", RichPromptText.Title("Plan\n\n## Skills (full text)\n### x", "content"));
        Assert.Equal("a 'b' ‹c›", RichPromptText.Title("a\t`b` <c>", "content"));
        Assert.Equal("Stand-in ' not a heading", RichPromptText.Title(null, "Stand-in\n# not a heading"));
        Assert.Equal("gym ' x", RichPromptText.Topic(["gym\n# x"]));
    }

    [Fact]
    public void Topic_IsTheFirstNonBlankTagTrimmed_ElseOther()
    {
        Assert.Equal("gym", RichPromptText.Topic([" gym ", "health"]));
        Assert.Equal("other", RichPromptText.Topic([]));
        Assert.Equal("other", RichPromptText.Topic(["  ", "health"]));
    }

    [Fact]
    public void GroupByTopic_LargestFirst_ThenByName_ItemsKeepTheirOrder()
    {
        var groups = RichPromptText.GroupByTopic(["b:1", "a:1", "c:1", "c:2", "a:2"], s => s[..1]);

        Assert.Equal(["a", "c", "b"], groups.Select(g => g.Key));
        Assert.Equal(["a:1", "a:2"], groups[0]);
    }

    [Fact]
    public void TopicLine_ListsTheTitles_OrOnlyTheCount()
    {
        Assert.Equal("- gym (2): Gym plan; Rest timers", RichPromptText.TopicLine("gym", 2, ["Gym plan", "Rest timers"]));
        Assert.Equal("- gym (2)", RichPromptText.TopicLine("gym", 2, []));
    }

    [Fact]
    public void AppendSkills_WritesTheHeadingAndEachTrimmedSkill()
    {
        var builder = new StringBuilder();

        RichPromptText.AppendSkills(builder, [new RichPromptSkill("focus", "\nTurn off notifications.\n")]);

        Assert.Equal("## Skills (full text)\n### focus\nTurn off notifications.\n\n", builder.ToString());
    }
}
