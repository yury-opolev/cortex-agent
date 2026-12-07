using System.Runtime.CompilerServices;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>Thrown before an LLM call once the run spent its budget; the run stops, resumable.</summary>
public sealed class ReplayBudgetExceededException : Exception
{
    public ReplayBudgetExceededException()
    {
    }

    public ReplayBudgetExceededException(string message)
        : base(message)
    {
    }

    public ReplayBudgetExceededException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when infrastructure the replay builds on (the digest merge) fails for a transient reason (provider error,
/// timeout): continuing would build later digests on a fallback, so the run stops, resumable. Carries a reason label
/// only, never text from the data.
/// </summary>
public sealed class ReplayTransientFailureException : Exception
{
    public ReplayTransientFailureException()
    {
    }

    public ReplayTransientFailureException(string message)
        : base(message)
    {
    }

    public ReplayTransientFailureException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>The provider's label (<c>HTTP 400</c>, …) when known: a data-caused rejection is never retried. Never text from the provider.</summary>
    public string? StatusLabel { get; init; }
}

/// <summary>Spent money of one run (thread-safe): every call's usage at the configured prices; a hard budget stop.</summary>
public sealed class ReplayCostMeter
{
    private readonly ReplayOptions options;
    private readonly double budgetUsd;
    private readonly Lock sync = new();
    private double spent;

    public ReplayCostMeter(ReplayOptions options, double budgetUsd, double spentSoFar)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options;
        this.budgetUsd = budgetUsd;
        this.spent = spentSoFar;
    }

    public double Spent
    {
        get
        {
            lock (this.sync)
            {
                return this.spent;
            }
        }
    }

    public ModelPrice PriceOf(string model) =>
        this.options.Prices.TryGetValue(model, out var price) ? price : this.options.DefaultPrice;

    /// <summary>USD of <paramref name="usage"/>: fresh input, cache writes and reads (as multiples of input) and output.</summary>
    public static double Cost(ModelPrice price, LlmTokenUsage usage)
    {
        ArgumentNullException.ThrowIfNull(price);
        ArgumentNullException.ThrowIfNull(usage);
        return ((usage.PromptTokens * price.InputPerMTok)
            + (usage.CacheWriteTokens * price.InputPerMTok * price.CacheWriteMultiplier)
            + (usage.CacheReadTokens * price.InputPerMTok * price.CacheReadMultiplier)
            + (usage.CompletionTokens * price.OutputPerMTok)) / 1_000_000d;
    }

    /// <summary>Adds the cost of one call; returns it.</summary>
    public double Add(string model, LlmTokenUsage? usage)
    {
        if (usage is null)
        {
            return 0;
        }

        var cost = Cost(this.PriceOf(model), usage);
        lock (this.sync)
        {
            this.spent += cost;
        }

        return cost;
    }

    public void EnsureWithinBudget()
    {
        if (this.Spent >= this.budgetUsd)
        {
            throw new ReplayBudgetExceededException(FormattableString.Invariant(
                $"The replay run reached its budget (spent {this.Spent:0.00} of {this.budgetUsd:0.00} USD): confirm a higher budget and resume."));
        }
    }
}

/// <summary>Every LLM call of a run goes through this: budget checked before, usage added after.</summary>
public sealed class ReplayMeteredLlmClient : ILlmClient
{
    private readonly ILlmClient inner;
    private readonly ReplayCostMeter meter;

    public ReplayMeteredLlmClient(ILlmClient inner, ReplayCostMeter meter)
    {
        this.inner = inner;
        this.meter = meter;
    }

    public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        this.meter.EnsureWithinBudget();
        var result = await this.inner.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        this.meter.Add(request.Model, result.Usage);
        return result;
    }

    public async IAsyncEnumerable<LlmStreamChunk> StreamCompleteAsync(LlmCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        this.meter.EnsureWithinBudget();

        // OpenAI-compatible streams send usage on a trailing chunk that is not the completion marker, and a consumer
        // may stop early: remember the last usage seen and record it once, whatever ends the stream.
        LlmTokenUsage? usage = null;
        try
        {
            await foreach (var chunk in this.inner.StreamCompleteAsync(request, cancellationToken).ConfigureAwait(false))
            {
                if (chunk.Usage is not null)
                {
                    usage = chunk.Usage;
                }

                yield return chunk;
            }
        }
        finally
        {
            this.meter.Add(request.Model, usage);
        }
    }
}

/// <summary>What the estimate is computed from (counts and token sizes only).</summary>
public sealed record ReplayEstimateInput(
    int Points,
    int BaselineTokensPerPoint,
    int SystemTokens,
    int ExtrasS1Tokens,
    int ExtrasS2Tokens,
    int WorkingMemoryUpdates,
    int DigestMerges,
    string WorkingMemoryModel,
    string DigestModel);

/// <summary>Calls and an upper-bound cost (no cache discount) shown before a run.</summary>
public sealed record ReplayEstimate(int Points, int Generations, int JudgeCalls, int HygieneCalls, int WorkingMemoryCalls, int DigestCalls, double Usd);

/// <summary>The pre-run estimate (spec "Cost and limits").</summary>
public static class ReplayCostEstimator
{
    public const int GenerationOutputTokens = 800;
    public const int JudgeInputTokens = 6000;
    public const int JudgeOutputTokens = 400;
    public const int HygieneInputTokens = 3000;
    public const int HygieneOutputTokens = 150;
    public const int WorkingMemoryInputTokens = 4000;
    public const int WorkingMemoryOutputTokens = 800;
    public const int DigestInputTokens = 6000;
    public const int DigestOutputTokens = 2000;

    /// <summary>Rough system prompt of today (personality, self-notes, skills list, notes).</summary>
    public const int DefaultSystemTokens = 8000;

    /// <summary>Rough topic index plus full skills.</summary>
    public const int DefaultExtrasTokens = 20_000;

    public static ReplayEstimate Estimate(ReplayEstimateInput input, ReplayOptions options)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(options);
        var meter = new ReplayCostMeter(options, double.MaxValue, 0);
        double usd = 0;
        var generations = 0;
        foreach (var configuration in ReplayMatrix.Configurations(options))
        {
            var setting = configuration.Setting;
            var window = setting.WindowTokens is { } budget ? Math.Min(budget, input.BaselineTokensPerPoint) : input.BaselineTokensPerPoint;
            var extras = setting.Extras switch
            {
                SystemPromptExtras.IndexAndSkills => input.ExtrasS1Tokens,
                SystemPromptExtras.IndexSkillsAndTopics => input.ExtrasS2Tokens,
                _ => 0,
            };
            usd += input.Points * Price(meter, configuration.Model, input.SystemTokens + extras + window, GenerationOutputTokens);
            generations += input.Points;
        }

        var judgeCalls = ReplayMatrix.Comparisons(options).Count * input.Points * 2;
        usd += judgeCalls * Price(meter, options.JudgeModel, JudgeInputTokens, JudgeOutputTokens);
        usd += generations * Price(meter, options.JudgeModel, HygieneInputTokens, HygieneOutputTokens);
        var stateKeysWithMemory = ReplayMatrix.Settings(options).Where(s => s.HasWorkingMemory).Select(s => s.StateKey).Distinct(StringComparer.Ordinal).Count();
        var workingMemoryCalls = input.WorkingMemoryUpdates * stateKeysWithMemory;
        usd += workingMemoryCalls * Price(meter, input.WorkingMemoryModel, WorkingMemoryInputTokens, WorkingMemoryOutputTokens);
        var stateKeys = ReplayMatrix.Settings(options).Select(s => s.StateKey).Distinct(StringComparer.Ordinal).Count();
        var digestCalls = input.DigestMerges * stateKeys;
        usd += digestCalls * Price(meter, input.DigestModel, DigestInputTokens, DigestOutputTokens);
        return new ReplayEstimate(input.Points, generations, judgeCalls, generations, workingMemoryCalls, digestCalls, usd);
    }

    private static double Price(ReplayCostMeter meter, string model, int input, int output) =>
        ReplayCostMeter.Cost(meter.PriceOf(model), new LlmTokenUsage { PromptTokens = input, CompletionTokens = output });
}
