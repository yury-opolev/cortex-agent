namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>The night's LLM allowance (spec §2.8): a call is allowed only within the step cap, the night cap and the input-character cap.</summary>
public interface ILlmBudget
{
    /// <summary>Takes one call of <paramref name="inputChars"/> characters for <paramref name="stepName"/>; false when any cap is reached.</summary>
    bool TryTake(string stepName, int inputChars);

    /// <summary>Calls <paramref name="stepName"/> may still make.</summary>
    int Remaining(string stepName);

    /// <summary>Calls <paramref name="stepName"/> made this run (including restored ones).</summary>
    int Used(string stepName);
}

/// <summary>Thread-safe <see cref="ILlmBudget"/>; steps without a cap make no calls.</summary>
public sealed class LlmBudget : ILlmBudget
{
    private readonly Lock gate = new();
    private readonly int maxCalls;
    private readonly long maxInputChars;
    private readonly IReadOnlyDictionary<string, int> caps;
    private readonly Dictionary<string, int> used = new(StringComparer.Ordinal);
    private int totalCalls;
    private long totalChars;

    /// <summary>Creates the budget; <paramref name="alreadyUsed"/> restores calls made earlier in the same run.</summary>
    public LlmBudget(int maxCalls, int maxInputChars, IReadOnlyDictionary<string, int> stepCaps, IReadOnlyDictionary<string, int>? alreadyUsed = null)
    {
        ArgumentNullException.ThrowIfNull(stepCaps);
        this.maxCalls = maxCalls;
        this.maxInputChars = maxInputChars;
        this.caps = stepCaps;
        foreach (var (stepName, calls) in alreadyUsed ?? new Dictionary<string, int>())
        {
            this.used[stepName] = calls;
            this.totalCalls += calls;
        }
    }

    /// <summary>A budget with the caps of <paramref name="options"/>.</summary>
    public static LlmBudget For(ConsolidationOptions options, IReadOnlyDictionary<string, int>? alreadyUsed = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new LlmBudget(options.MaxLlmCalls, options.MaxInputChars, options.StepCapMap(), alreadyUsed);
    }

    /// <inheritdoc />
    public bool TryTake(string stepName, int inputChars)
    {
        lock (this.gate)
        {
            if (this.RemainingLocked(stepName) <= 0 || this.totalChars + Math.Max(0, inputChars) > this.maxInputChars)
            {
                return false;
            }

            this.used[stepName] = this.UsedLocked(stepName) + 1;
            this.totalCalls++;
            this.totalChars += Math.Max(0, inputChars);
            return true;
        }
    }

    /// <inheritdoc />
    public int Remaining(string stepName)
    {
        lock (this.gate)
        {
            return this.RemainingLocked(stepName);
        }
    }

    /// <inheritdoc />
    public int Used(string stepName)
    {
        lock (this.gate)
        {
            return this.UsedLocked(stepName);
        }
    }

    private int UsedLocked(string stepName) => this.used.TryGetValue(stepName, out var calls) ? calls : 0;

    private int RemainingLocked(string stepName)
    {
        var cap = this.caps.TryGetValue(stepName, out var stepCap) ? stepCap : 0;
        return Math.Max(0, Math.Min(cap - this.UsedLocked(stepName), this.maxCalls - this.totalCalls));
    }
}
