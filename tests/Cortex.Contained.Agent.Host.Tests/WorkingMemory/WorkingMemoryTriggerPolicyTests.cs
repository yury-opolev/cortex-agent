using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.WorkingMemory;

namespace Cortex.Contained.Agent.Host.Tests.WorkingMemory;

public sealed class WorkingMemoryTriggerPolicyTests
{
    private static readonly Func<string?, bool> IsPrivate = new WorkingMemoryOptions().IsPrivateChannel;

    [Theory]
    [InlineData(AgentMessageSource.User, "discord-dm", "discord-dm")]
    [InlineData(AgentMessageSource.User, "discord-guild", null)]
    [InlineData(AgentMessageSource.SubagentCompletion, "webchat-default", "webchat-default")]
    [InlineData(AgentMessageSource.CodingAgentInjection, "discord-voice", "discord-voice")]
    [InlineData(AgentMessageSource.SubagentCompletion, "discord-guild", null)]
    public void ChannelFor_ConversationalSources_UseTheirOwnChannel(AgentMessageSource source, string channel, string? expected)
    {
        Assert.Equal(expected, WorkingMemoryTriggerPolicy.ChannelFor(source, channel, [], IsPrivate));
    }

    [Theory]
    [InlineData("discord-guild", null)]
    [InlineData("discord-voice", "discord-dm")]
    public void ChannelFor_RepointedSubagent_CountsOnlyWhenItStartedInAPrivateChannel(string origin, string? expected)
    {
        Assert.Equal(expected, WorkingMemoryTriggerPolicy.ChannelFor(AgentMessageSource.SubagentCompletion, "discord-dm", [], IsPrivate, origin));
    }

    [Theory]
    [InlineData(AgentMessageSource.ScheduledTask)]
    [InlineData(AgentMessageSource.SessionTimer)]
    public void ChannelFor_BackgroundRuns_NeedAPrivateDelivery(AgentMessageSource source)
    {
        Assert.Null(WorkingMemoryTriggerPolicy.ChannelFor(source, "discord-dm", [], IsPrivate));
        Assert.Null(WorkingMemoryTriggerPolicy.ChannelFor(source, "discord-dm", ["discord-guild"], IsPrivate));
        Assert.Equal("discord-voice", WorkingMemoryTriggerPolicy.ChannelFor(source, "discord-dm", ["discord-guild", "discord-voice"], IsPrivate));
    }

    [Theory]
    [InlineData(AgentMessageSource.ScheduledTask)]
    [InlineData(AgentMessageSource.SessionTimer)]
    public void ChannelFor_BackgroundRunCreatedInTheGuild_NeverTriggers(AgentMessageSource source)
    {
        Assert.Null(WorkingMemoryTriggerPolicy.ChannelFor(source, "discord-guild", ["discord-dm"], IsPrivate));
    }
}
