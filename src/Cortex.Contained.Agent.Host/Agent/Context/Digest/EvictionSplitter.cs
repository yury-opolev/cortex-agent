using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Agent.Context.Digest;

/// <summary>
/// Splits a conversation into the evicted segment (merged into the digest) and the verbatim recent
/// window. A turn is a user message plus everything after it up to the next user message, so a tool
/// call and its results are never separated.
/// </summary>
internal static class EvictionSplitter
{
    /// <summary>
    /// Keeps the last <paramref name="preserveTurns"/> turns, dropping the oldest of them while the window
    /// exceeds <paramref name="budgetTokens"/>, but always keeps the latest turn (including an in-flight
    /// tool round) even when it alone is over budget — context pruning handles oversize.
    /// </summary>
    public static (List<LlmMessage> Segment, List<LlmMessage> Window) Split(
        IReadOnlyList<LlmMessage> messages,
        int preserveTurns,
        int budgetTokens)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var turnStarts = new List<int>();
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Role == "user")
            {
                turnStarts.Add(i);
            }
        }

        if (turnStarts.Count == 0)
        {
            return ([], [.. messages]);
        }

        var keep = Math.Clamp(preserveTurns, 1, turnStarts.Count);
        var start = turnStarts[^keep];
        while (keep > 1 && TokenEstimator.EstimateTokens(messages.Skip(start).ToList()) > budgetTokens)
        {
            keep--;
            start = turnStarts[^keep];
        }

        return ([.. messages.Take(start)], [.. messages.Skip(start)]);
    }
}
