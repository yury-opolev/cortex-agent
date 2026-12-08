using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Contracts.Llm;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests;

/// <summary>
/// Goal recall must use the dense-only <see cref="IMemoryService.FindSimilarAsync(string, int, float, CancellationToken)"/>:
/// its 0.3 score floor is a cosine similarity and must keep that meaning when memory_search turns hybrid.
/// </summary>
public class GoalMemoryRecallTests
{
    [Fact]
    public async Task SearchMemoriesAsync_UsesDenseFindSimilarPerQuery()
    {
        var memoryService = Substitute.For<IMemoryService>();
        memoryService.FindSimilarAsync("user editor preferences", 3, 0.3f, Arg.Any<CancellationToken>())
            .Returns([new SearchResult { MemoryId = "m-1", Content = "Prefers Rider", Score = 0.8f }]);
        memoryService.FindSimilarAsync("deployment workflow", 3, 0.3f, Arg.Any<CancellationToken>())
            .Returns([new SearchResult { MemoryId = "m-2", Content = "Deploys with Self-Update", Score = 0.6f }]);
        var recall = NewRecall(Substitute.For<ILlmClient>(), memoryService);

        var results = await recall.SearchMemoriesAsync(["user editor preferences", "deployment workflow"], 6, 0.3f, CancellationToken.None);

        Assert.Equal(["m-1", "m-2"], results.Select(r => r.MemoryId));
        await memoryService.DidNotReceiveWithAnyArgs().SearchAsync(default!, default, default, default, default);
    }

    [Fact]
    public async Task RecallAsync_KeptItemsCarryTheirLastUpdatedDate_ParaphrasedItemsHaveNone()
    {
        var updated = new DateTimeOffset(2026, 11, 30, 18, 0, 0, TimeSpan.Zero);
        var llm = Substitute.For<ILlmClient>();
        llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new LlmCompletionResult { Success = true, Content = """{"queries": ["litres quota"]}""" },
                new LlmCompletionResult { Success = true, Content = """{"relevant_memories": ["LitRes quota renews on the 5th", "a paraphrase"]}""" });
        var memory = Substitute.For<IMemoryService>();
        memory.FindSimilarAsync("litres quota", 3, 0.3f, Arg.Any<CancellationToken>())
            .Returns([new SearchResult { MemoryId = "m-1", Content = "LitRes quota renews on the 5th", Score = 0.8f, UpdatedAt = updated }]);

        var recalled = await NewRecall(llm, memory).RecallAsync("Pick a book", "scheduled", CancellationToken.None);

        Assert.Equal([new RecalledMemory("LitRes quota renews on the 5th", updated), new RecalledMemory("a paraphrase", null)], recalled);
    }

    private static GoalMemoryRecall NewRecall(ILlmClient llm, IMemoryService memoryService)
    {
        var modelProvider = Substitute.For<IModelProvider>();
        modelProvider.DefaultModel.Returns("test-model");
        return new GoalMemoryRecall(llm, modelProvider, memoryService, NullLogger.Instance);
    }
}
