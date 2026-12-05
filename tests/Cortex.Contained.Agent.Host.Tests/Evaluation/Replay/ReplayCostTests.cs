using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayCostTests
{
    [Fact]
    public void Cost_CountsFreshCachedAndOutputTokensAtTheirPrices()
    {
        var price = new ModelPrice(5, 25);
        var usage = new LlmTokenUsage { PromptTokens = 1_000_000, CacheReadTokens = 1_000_000, CacheWriteTokens = 1_000_000, CompletionTokens = 1_000_000 };

        Assert.Equal(5 + 0.5 + 6.25 + 25, ReplayCostMeter.Cost(price, usage), 9);
    }

    [Fact]
    public void EnsureWithinBudget_SpentReachesTheBudget_Throws()
    {
        var meter = new ReplayCostMeter(new ReplayOptions(), budgetUsd: 1, spentSoFar: 0);
        meter.Add("claude-opus-5.5", new LlmTokenUsage { PromptTokens = 200_000 });

        Assert.Throws<ReplayBudgetExceededException>(meter.EnsureWithinBudget);
        Assert.Equal(1.0, meter.Spent, 9);
    }

    [Fact]
    public async Task MeteredClient_AddsTheUsageOfCompletedAndStreamedCalls()
    {
        var meter = new ReplayCostMeter(new ReplayOptions(), budgetUsd: 100, spentSoFar: 0);
        var client = new ReplayMeteredLlmClient(new ScriptedLlm(), meter);
        var request = new LlmCompletionRequest { Model = "claude-sonnet-5.5", Messages = [], RequestId = "r", ConversationId = "c" };

        await client.CompleteAsync(request, CancellationToken.None);
        await foreach (var _ in client.StreamCompleteAsync(request, CancellationToken.None))
        {
        }

        Assert.Equal(2 * ((10 * 3) + (5 * 15)) / 1_000_000d, meter.Spent, 12);
    }

    [Fact]
    public async Task MeteredClient_UsageOnATrailingChunkAfterComplete_IsCountedOnce()
    {
        var inner = new ScriptedLlm
        {
            Stream = _ =>
            [
                new LlmStreamChunk { ContentDelta = "ok" },
                new LlmStreamChunk { IsComplete = true },
                new LlmStreamChunk { Usage = new LlmTokenUsage { PromptTokens = 4, CompletionTokens = 2 } },
            ],
        };
        var meter = new ReplayCostMeter(new ReplayOptions(), budgetUsd: 100, spentSoFar: 0);
        var request = new LlmCompletionRequest { Model = "claude-sonnet-5.5", Messages = [], RequestId = "r", ConversationId = "c" };

        await foreach (var _ in new ReplayMeteredLlmClient(inner, meter).StreamCompleteAsync(request, CancellationToken.None))
        {
        }

        Assert.Equal(((4 * 3) + (2 * 15)) / 1_000_000d, meter.Spent, 12);
    }

    [Fact]
    public async Task MeteredClient_AbandonedStream_StillCountsTheUsageSeen()
    {
        var inner = new ScriptedLlm
        {
            Stream = _ =>
            [
                new LlmStreamChunk { Usage = new LlmTokenUsage { PromptTokens = 10, CompletionTokens = 1 } },
                new LlmStreamChunk { ContentDelta = "never read" },
            ],
        };
        var meter = new ReplayCostMeter(new ReplayOptions(), budgetUsd: 100, spentSoFar: 0);
        var request = new LlmCompletionRequest { Model = "claude-sonnet-5.5", Messages = [], RequestId = "r", ConversationId = "c" };

        await foreach (var _ in new ReplayMeteredLlmClient(inner, meter).StreamCompleteAsync(request, CancellationToken.None))
        {
            break;
        }

        Assert.Equal(((10 * 3) + (1 * 15)) / 1_000_000d, meter.Spent, 12);
    }

    [Fact]
    public async Task MeteredClient_OverBudget_RefusesBeforeCalling()
    {
        var inner = new ScriptedLlm();
        var client = new ReplayMeteredLlmClient(inner, new ReplayCostMeter(new ReplayOptions(), budgetUsd: 1, spentSoFar: 1));

        await Assert.ThrowsAsync<ReplayBudgetExceededException>(() => client.CompleteAsync(
            new LlmCompletionRequest { Model = "m", Messages = [], RequestId = "r", ConversationId = "c" }, CancellationToken.None));
        Assert.Empty(inner.Requests);
    }

    [Fact]
    public void Estimate_OnePointOneModel_CountsCallsAndPricesThem()
    {
        var options = new ReplayOptions { Models = ["m"], DefaultPrice = new ModelPrice(1, 1), Prices = new Dictionary<string, ModelPrice>() };

        var estimate = ReplayCostEstimator.Estimate(
            new ReplayEstimateInput(Points: 1, BaselineTokensPerPoint: 1000, SystemTokens: 0, ExtrasS1Tokens: 0, ExtrasS2Tokens: 0, WorkingMemoryUpdates: 0, DigestMerges: 0, WorkingMemoryModel: "w", DigestModel: "d"),
            options);

        Assert.Equal(4, estimate.Generations);
        Assert.Equal(8, estimate.JudgeCalls);
        Assert.Equal(4, estimate.HygieneCalls);
        Assert.Equal(0.071, estimate.Usd, 9);
    }
}
