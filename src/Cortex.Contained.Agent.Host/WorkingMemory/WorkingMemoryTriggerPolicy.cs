using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>Which completed turn updates working memory, and for which private channel (spec A3.1, D4).</summary>
public static class WorkingMemoryTriggerPolicy
{
    /// <summary>
    /// Owner messages, subagent completions and coding-agent follow-ups count in their own channel when it is private;
    /// scheduled tasks and fired timers count only when they delivered to a private channel. Null = no update.
    /// </summary>
    public static string? ChannelFor(AgentMessageSource source, string? channelId, IReadOnlyList<string> proactiveChannels, Func<string?, bool> isPrivate)
    {
        ArgumentNullException.ThrowIfNull(proactiveChannels);
        ArgumentNullException.ThrowIfNull(isPrivate);
        return source is AgentMessageSource.ScheduledTask or AgentMessageSource.SessionTimer
            ? proactiveChannels.FirstOrDefault(channel => isPrivate(channel))
            : isPrivate(channelId) ? channelId : null;
    }
}
