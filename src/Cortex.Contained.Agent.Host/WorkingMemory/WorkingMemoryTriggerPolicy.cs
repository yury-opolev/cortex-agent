using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>Which completed turn updates working memory, and for which private channel (spec A3.1, D4).</summary>
public static class WorkingMemoryTriggerPolicy
{
    /// <summary>
    /// Owner messages, subagent completions and coding-agent follow-ups count in their own channel when it is private;
    /// scheduled tasks and fired timers count only when they were created in a private channel and delivered to a private
    /// channel (a run from the guild never feeds working memory). A run whose content comes from another channel
    /// (<paramref name="originChannelId"/>: a subagent re-pointed by <c>transfer_session</c>) counts only when that
    /// channel is private too. Null = no update.
    /// </summary>
    public static string? ChannelFor(AgentMessageSource source, string? channelId, IReadOnlyList<string> proactiveChannels, Func<string?, bool> isPrivate, string? originChannelId = null)
    {
        ArgumentNullException.ThrowIfNull(proactiveChannels);
        ArgumentNullException.ThrowIfNull(isPrivate);
        if (originChannelId is not null && !isPrivate(originChannelId))
        {
            return null;
        }

        return source is AgentMessageSource.ScheduledTask or AgentMessageSource.SessionTimer
            ? isPrivate(channelId) ? proactiveChannels.FirstOrDefault(channel => isPrivate(channel)) : null
            : isPrivate(channelId) ? channelId : null;
    }
}
