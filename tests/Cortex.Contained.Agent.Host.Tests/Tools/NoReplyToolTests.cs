using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.Tools.BuiltIn;

namespace Cortex.Contained.Agent.Host.Tests.Tools;

public sealed class NoReplyToolTests
{
    private readonly NoReplyTool tool = new();

    private static ToolExecutionContext Context(bool directed, bool enforced = true) => new()
    {
        ConversationId = "c",
        ChannelId = "webchat-default",
        Reply = new ReplyObligation(directed, enforced),
    };

    [Fact]
    public async Task Execute_DirectedTurn_RecordsReasonOnly()
    {
        var context = Context(directed: true);

        var result = await this.tool.ExecuteAsync("""{"reason":"ack_only","note":"thanks noted"}""", context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(context.Reply.NoReplyRequested);
        Assert.Equal("ack_only", context.Reply.NoReplyReason);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Execute_NoObligation_EndsTheTurnSilentlyWithoutRecordingAnOutcome(bool directed, bool enforced)
    {
        var context = Context(directed, enforced);

        var result = await this.tool.ExecuteAsync("""{"reason":"other"}""", context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("the turn ends now", result.Content, StringComparison.Ordinal);
        Assert.True(context.Reply.EndTurnRequested);
        Assert.False(context.Reply.NoReplyRequested);
    }

    [Theory]
    [InlineData("""{"reason":"because"}""")]
    [InlineData("""{}""")]
    [InlineData("not json")]
    public async Task Execute_InvalidArguments_Fails(string arguments)
    {
        var context = Context(directed: true);

        var result = await this.tool.ExecuteAsync(arguments, context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(context.Reply.NoReplyRequested);
    }
}
