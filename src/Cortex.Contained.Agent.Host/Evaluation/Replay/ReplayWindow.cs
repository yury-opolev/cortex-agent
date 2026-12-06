using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>Decides what leaves the verbatim window (into the digest) before a decision point.</summary>
internal interface IReplayWindowPolicy
{
    /// <summary>The oldest messages to evict now (a prefix of <paramref name="window"/>), or none.</summary>
    /// <param name="fixedTokens">Tokens of the request outside the window (system prompt, digest, tail) — used by today's rule only.</param>
    IReadOnlyList<LlmMessage> SelectEviction(IReadOnlyList<LlmMessage> window, int fixedTokens);
}

/// <summary>
/// S0, today's behaviour: when the request reaches <see cref="CompactionOrchestrator.CompactionThreshold"/> (65%) of the
/// context window, the real <see cref="EvictionSplitter"/> keeps the last <c>PreserveRecentTurns</c> turns within
/// <c>PreserveBudgetRatio</c> of the window and evicts the rest.
/// </summary>
internal sealed class BaselineCompactionPolicy : IReplayWindowPolicy
{
    internal const int MinWindowMessages = 6;
    internal const int MinSegmentMessages = 4;

    private readonly int contextWindow;
    private readonly ConversationCompactionConfig config;

    public BaselineCompactionPolicy(int contextWindow, ConversationCompactionConfig config)
    {
        this.contextWindow = contextWindow;
        this.config = config;
    }

    public IReadOnlyList<LlmMessage> SelectEviction(IReadOnlyList<LlmMessage> window, int fixedTokens)
    {
        ArgumentNullException.ThrowIfNull(window);

        // The live compaction never runs on a window shorter than MinWindowMessages and never evicts fewer than
        // MinSegmentMessages (CompactionOrchestrator.CompactCoreAsync).
        var threshold = (int)(this.contextWindow * CompactionOrchestrator.CompactionThreshold);
        if (window.Count < MinWindowMessages || fixedTokens + TokenEstimator.EstimateTokens(window) < threshold)
        {
            return [];
        }

        var (segment, _) = EvictionSplitter.Split(window, this.config.PreserveRecentTurns, (int)(this.contextWindow * this.config.PreserveBudgetRatio));
        return segment.Count < MinSegmentMessages ? [] : segment;
    }
}

/// <summary>
/// S1/S2: a soft budget for the verbatim window. Over budget, the window is cut in one step to
/// <c>trimRatio</c> × budget by whole messages and tool groups (<see cref="TokenEstimator.GroupToolCalls"/>), newest
/// kept — never one message per turn, so the cached history prefix stays stable between cuts.
/// </summary>
internal sealed class BudgetWindowPolicy : IReplayWindowPolicy
{
    private readonly int budgetTokens;
    private readonly double trimRatio;

    public BudgetWindowPolicy(int budgetTokens, double trimRatio)
    {
        this.budgetTokens = budgetTokens;
        this.trimRatio = trimRatio;
    }

    public IReadOnlyList<LlmMessage> SelectEviction(IReadOnlyList<LlmMessage> window, int fixedTokens)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (TokenEstimator.EstimateTokens(window) <= this.budgetTokens)
        {
            return [];
        }

        var units = TokenEstimator.GroupToolCalls([.. window]);
        var target = (int)(this.budgetTokens * this.trimRatio);
        var kept = 0;
        var keptUnits = 0;
        for (var i = units.Count - 1; i >= 0; i--)
        {
            var tokens = TokenEstimator.EstimateTokens(units[i]);
            if (keptUnits > 0 && kept + tokens > target)
            {
                break;
            }

            kept += tokens;
            keptUnits++;
        }

        return [.. units.Take(units.Count - keptUnits).SelectMany(unit => unit)];
    }
}

internal static class ReplayWindowPolicies
{
    public static IReplayWindowPolicy For(ReplaySetting setting, int contextWindow, ConversationCompactionConfig compaction, double trimRatio)
    {
        ArgumentNullException.ThrowIfNull(setting);
        return setting.WindowTokens is { } budget
            ? new BudgetWindowPolicy(budget, trimRatio)
            : new BaselineCompactionPolicy(contextWindow, compaction);
    }
}

/// <summary>The verbatim window of one session and state key as the replay advances.</summary>
internal sealed class ReplayWindow
{
    private readonly List<LlmMessage> messages = [];

    public IReadOnlyList<LlmMessage> Messages => this.messages;

    public void Append(LlmMessage message) => this.messages.Add(message);

    public void RemovePrefix(int count) => this.messages.RemoveRange(0, count);
}
