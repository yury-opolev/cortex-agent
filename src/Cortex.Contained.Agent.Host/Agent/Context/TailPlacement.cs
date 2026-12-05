namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>Where the per-call tail (working memory + state snapshot) goes in the final user turn.</summary>
public enum TailPlacement
{
    /// <summary>After the owner's latest message (the request ends with the tail).</summary>
    After = 0,

    /// <summary>Immediately before the owner's latest message, inside the final user turn.</summary>
    Before = 1,
}
