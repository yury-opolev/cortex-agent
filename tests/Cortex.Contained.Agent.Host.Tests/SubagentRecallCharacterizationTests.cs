using System.Reflection;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Contracts.Llm;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests;

/// <summary>
/// Pins what a subagent's recalled-memory context looks like, so moving the recall into a shared
/// component cannot change it: the same two LLM calls (query generation, relevance filter), the same
/// dense lookups, the same "- item" lines.
/// </summary>
public class SubagentRecallCharacterizationTests
{
    [Fact]
    public async Task Recall_QueriesSearchesAndFilters_RendersKeptItemsAsLines()
    {
        var llm = Substitute.For<ILlmClient>();
        var requests = new List<LlmCompletionRequest>();
        llm.CompleteAsync(Arg.Do<LlmCompletionRequest>(requests.Add), Arg.Any<CancellationToken>())
            .Returns(
                new LlmCompletionResult { Success = true, Content = """{"queries": ["editor preferences", "deploy workflow"]}""" },
                new LlmCompletionResult { Success = true, Content = """{"relevant_memories": ["Prefers Rider", "Deploys with Self-Update"]}""" });
        var memory = Substitute.For<IMemoryService>();
        memory.FindSimilarAsync("editor preferences", 3, 0.3f, Arg.Any<CancellationToken>())
            .Returns([new SearchResult { MemoryId = "m-1", Content = "Prefers Rider", Score = 0.8f }]);
        memory.FindSimilarAsync("deploy workflow", 3, 0.3f, Arg.Any<CancellationToken>())
            .Returns([new SearchResult { MemoryId = "m-2", Content = "Deploys with Self-Update", Score = 0.6f }]);

        var context = await RetrieveAsync(NewExecutor(llm, memory), "Fix the build");

        Assert.Equal($"- Prefers Rider{Environment.NewLine}- Deploys with Self-Update{Environment.NewLine}", context);
        Assert.Equal(["subagent-context-query", "subagent-context-filter"], requests.Select(r => r.ConversationId));
        Assert.Equal("Task:\nFix the build", requests[0].Messages[1].Content);
        Assert.StartsWith("Task: Fix the build", requests[1].Messages[1].Content, StringComparison.Ordinal);
        Assert.Contains("- Prefers Rider", requests[1].Messages[1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Recall_FilterFails_FallsBackToAllCandidates()
    {
        var llm = Substitute.For<ILlmClient>();
        llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(
                new LlmCompletionResult { Success = true, Content = """{"queries": ["editor preferences"]}""" },
                new LlmCompletionResult { Success = false, ErrorMessage = "boom" });
        var memory = Substitute.For<IMemoryService>();
        memory.FindSimilarAsync("editor preferences", 3, 0.3f, Arg.Any<CancellationToken>())
            .Returns([new SearchResult { MemoryId = "m-1", Content = "Prefers Rider", Score = 0.8f }]);

        var context = await RetrieveAsync(NewExecutor(llm, memory), "Fix the build");

        Assert.Equal($"- Prefers Rider{Environment.NewLine}", context);
    }

    [Fact]
    public async Task Recall_QueryGenerationThrows_ReturnsEmpty()
    {
        var llm = Substitute.For<ILlmClient>();
        llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns<LlmCompletionResult>(_ => throw new HttpRequestException("down"));

        var context = await RetrieveAsync(NewExecutor(llm, Substitute.For<IMemoryService>()), "Fix the build");

        Assert.Equal(string.Empty, context);
    }

    [Fact]
    public async Task Recall_NoMemoryService_ReturnsEmptyWithoutLlmCalls()
    {
        var llm = Substitute.For<ILlmClient>();

        var context = await RetrieveAsync(NewExecutor(llm, null), "Fix the build");

        Assert.Equal(string.Empty, context);
        await llm.DidNotReceiveWithAnyArgs().CompleteAsync(default!, default);
    }

    private static async Task<string> RetrieveAsync(SubagentExecutor executor, string prompt)
    {
        var method = typeof(SubagentExecutor).GetMethod("RetrieveSubagentContextAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return await (Task<string>)method.Invoke(executor, [prompt, CancellationToken.None])!;
    }

    private static SubagentExecutor NewExecutor(ILlmClient llm, IMemoryService? memory)
    {
        var modelProvider = Substitute.For<IModelProvider>();
        modelProvider.DefaultModel.Returns("test-model");

        return new SubagentExecutor(
            new SubagentRunnerRegistry(1, NullLogger<SubagentRunnerRegistry>.Instance),
            llm,
            modelProvider,
            AppContext.BaseDirectory,
            NullLogger<SubagentExecutor>.Instance,
            memory);
    }
}
