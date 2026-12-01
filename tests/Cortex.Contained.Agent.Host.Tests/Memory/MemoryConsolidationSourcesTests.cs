using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Llm;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using static Cortex.Contained.Agent.Host.Memory.MemoryConsolidationService;

namespace Cortex.Contained.Agent.Host.Tests.Memory;

/// <summary>Source rules of consolidation: ADD, UPDATE (union, cap 20), DELETE+ADD, NOOP (confirmed).</summary>
public sealed class MemoryConsolidationSourcesTests : IDisposable
{
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly IMemoryService memories = Substitute.For<IMemoryService>();
    private readonly MemoryConsolidationService sut;

    public MemoryConsolidationSourcesTests()
    {
        this.sut = new MemoryConsolidationService(this.llm, this.memories, NullLogger<MemoryConsolidationService>.Instance);
        this.memories.IngestAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<List<string>?>(), Arg.Any<bool>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>())
            .Returns(new IngestResult { Success = true, MemoryId = "new-id" });
    }

    public void Dispose() => this.sut.Dispose();

    [Fact]
    public async Task ConsolidateAsync_Add_StoresTheFactSources()
    {
        this.GivenSimilar();

        await this.ConsolidateAsync(["msg:5", "msg:6"]);

        await this.memories.Received(1).IngestAsync(
            "An invented fact", Arg.Any<string?>(), Arg.Any<List<string>?>(), true,
            Sources("msg:5", "msg:6"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConsolidateAsync_Update_ContentThenAtomicUnionOfNewSources()
    {
        this.GivenSimilar(new SearchResult { MemoryId = "m1", Content = "Old invented fact", Score = 0.9f });
        this.GivenDecision("""{"action":"UPDATE","memoryId":"m1","mergedContent":"Merged invented fact"}""");

        await this.ConsolidateAsync(["msg:5", "msg:9"]);

        Received.InOrder(() =>
        {
            this.memories.UpdateAsync("m1", "Merged invented fact", null, null, null, Arg.Any<CancellationToken>());
            this.memories.AddSourcesAsync("m1", Collection("msg:5", "msg:9"), MemorySources.MaxSources, MemorySources.EvictFirstPrefixes, Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task ConsolidateAsync_UpdateWithoutFactSources_KeepsExistingList()
    {
        this.GivenSimilar(new SearchResult { MemoryId = "m1", Content = "Old invented fact", Score = 0.9f });
        this.GivenDecision("""{"action":"UPDATE","memoryId":"m1","mergedContent":"Merged invented fact"}""");

        await this.ConsolidateAsync([]);

        await this.memories.Received(1).UpdateAsync("m1", "Merged invented fact", null, null, null, Arg.Any<CancellationToken>());
        await this.memories.DidNotReceiveWithAnyArgs().AddSourcesAsync(default!, default!, default, default, default);
    }

    [Fact]
    public async Task ConsolidateAsync_DeleteAndAdd_NewMemoryGetsOnlyNewSources()
    {
        this.GivenSimilar(new SearchResult { MemoryId = "m1", Content = "Contradicted invented fact", Score = 0.9f });
        this.GivenDecision("""{"action":"DELETE","memoryId":"m1"}""");

        await this.ConsolidateAsync(["msg:7"]);

        await this.memories.Received(1).DeleteAsync("m1", Arg.Any<CancellationToken>());
        await this.memories.Received(1).IngestAsync(
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<List<string>?>(), true,
            Sources("msg:7"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConsolidateAsync_Noop_ConfirmedMemoryGainsSourcesAtomically()
    {
        this.GivenSimilar(new SearchResult { MemoryId = "m1", Content = "Same invented fact", Score = 0.95f });
        this.GivenDecision("""{"action":"NOOP","memoryId":"m1","reason":"covered"}""");

        var result = await this.ConsolidateAsync(["msg:8"]);

        Assert.Equal(ConsolidationAction.Noop, result.Action);
        await this.memories.Received(1).AddSourcesAsync("m1", Collection("msg:8"), MemorySources.MaxSources, MemorySources.EvictFirstPrefixes, Arg.Any<CancellationToken>());
        await this.memories.DidNotReceiveWithAnyArgs().UpdateAsync(default!, default, default, default, default(IReadOnlyList<string>?), default);
    }

    [Fact]
    public async Task ConsolidateAsync_NoopWithoutMemoryId_WritesNothing()
    {
        this.GivenSimilar(new SearchResult { MemoryId = "m1", Content = "Same invented fact", Score = 0.95f });
        this.GivenDecision("""{"action":"NOOP"}""");

        await this.ConsolidateAsync(["msg:8"]);

        await this.memories.DidNotReceiveWithAnyArgs().AddSourcesAsync(default!, default!, default, default, default);
    }

    private static IReadOnlyCollection<string> Collection(params string[] expected) =>
        Arg.Is<IReadOnlyCollection<string>>(s => s != null && s.SequenceEqual(expected));

    private Task<ConsolidationResult> ConsolidateAsync(IReadOnlyList<string> sources) =>
        this.sut.ConsolidateAsync(new ConsolidationFact { Content = "An invented fact", Sources = sources }, "model", "conv", null, CancellationToken.None);

    private static IReadOnlyList<string>? Sources(params string[] expected) =>
        Arg.Is<IReadOnlyList<string>?>(s => s != null && s.SequenceEqual(expected));

    private void GivenSimilar(params SearchResult[] results) =>
        this.memories.FindSimilarAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<float>(), Arg.Any<CancellationToken>()).Returns(results.ToList());

    private void GivenDecision(string json) =>
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmCompletionResult { Success = true, Content = json });
}
