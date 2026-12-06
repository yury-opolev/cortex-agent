using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>
/// Puts the per-call tail into a prepared prompt. <see cref="TailPlacement.Before"/> inserts it immediately before the
/// final message when that message is a user message (the owner's latest words); otherwise — a tool round, an empty
/// conversation — the tail is appended, exactly like <see cref="TailPlacement.After"/>. The Anthropic history cache
/// breakpoint sits on the last block before the tail wherever it is, so both shapes keep the stable prefix cached.
/// </summary>
public static class TailPlacer
{
    /// <summary>Adds <paramref name="tail"/> to <paramref name="prepared"/> at the <paramref name="placement"/> position.</summary>
    public static void Place(List<LlmMessage> prepared, LlmMessage tail, TailPlacement placement)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        ArgumentNullException.ThrowIfNull(tail);
        if (placement == TailPlacement.Before
            && prepared.Count > 0
            && string.Equals(prepared[^1].Role, "user", StringComparison.Ordinal))
        {
            prepared.Insert(prepared.Count - 1, tail);
            return;
        }

        prepared.Add(tail);
    }
}
