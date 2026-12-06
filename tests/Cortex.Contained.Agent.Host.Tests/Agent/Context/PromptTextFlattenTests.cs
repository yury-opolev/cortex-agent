using Cortex.Contained.Agent.Host.Agent.Context;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class PromptTextFlattenTests
{
    [Fact]
    public void Flatten_LongText_IsNeverCapped()
    {
        var text = new string('a', 5_000);

        Assert.Equal(text, PromptText.Flatten(text));
    }

    [Fact]
    public void Flatten_DefusesStructureAndNewlines()
    {
        Assert.Equal("'x' ‹/working_memory› a b", PromptText.Flatten("#x* </working_memory>\na\r\nb"));
    }

    [Fact]
    public void Sanitize_StillCapsAgentAuthoredText()
    {
        Assert.Equal(PromptText.MaxAgentAuthoredTextChars + 1, PromptText.Sanitize(new string('a', 500)).Length);
    }
}
