namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>What history keeps of a reply the user interrupted.</summary>
internal static class InterruptedReply
{
    /// <summary>Stands in for a reply of which nothing was heard (history entries must not be empty).</summary>
    public const string Unheard = "[nothing was heard: the user interrupted before any of this reply was played]";
}
