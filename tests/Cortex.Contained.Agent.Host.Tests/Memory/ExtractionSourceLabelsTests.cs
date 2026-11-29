using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Llm;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Memory;

public sealed class ExtractionSourceLabelsTests
{
    private static readonly IReadOnlyList<ExtractionEntry> Batch =
    [
        Entry("user", "I adopted an invented cat called Pixel.", "msg:11"),
        Entry("assistant", "Pixel is a lovely name.", "msg:12"),
        Entry("user", "She is three years old.", "msg:13"),
        Entry("assistant", "Noted.", null),
    ];

    [Fact]
    public void BuildConversation_Batch_LabelsMessagesWithoutIds()
    {
        var text = ExtractionSourceLabels.BuildConversation(Batch);

        Assert.Contains("[m1] User: I adopted an invented cat called Pixel.", text, StringComparison.Ordinal);
        Assert.Contains("[m2] Assistant: Pixel is a lovely name.", text, StringComparison.Ordinal);
        Assert.Contains("[m4] Assistant: Noted.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("msg:", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_KnownLabels_MapToMessageReferences()
    {
        Assert.Equal(["msg:11", "msg:13"], ExtractionSourceLabels.Resolve(["m1", "[m3]"], Batch));
    }

    [Fact]
    public void Resolve_SomeUnknownLabels_KeepsTheKnownOnes()
    {
        Assert.Equal(["msg:12"], ExtractionSourceLabels.Resolve(["m2", "m9", "x"], Batch));
    }

    [Fact]
    public void Resolve_MissingLabels_FallsBackToStoredUserMessages()
    {
        Assert.Equal(["msg:11", "msg:13"], ExtractionSourceLabels.Resolve(null, Batch));
    }

    [Fact]
    public void Resolve_OnlyUnknownOrUnstoredLabels_FallsBackToStoredUserMessages()
    {
        Assert.Equal(["msg:11", "msg:13"], ExtractionSourceLabels.Resolve(["m4", "m0", "m99"], Batch));
    }

    private static ExtractionEntry Entry(string role, string content, string? sourceRef) =>
        new() { Role = role, Content = content, Timestamp = DateTimeOffset.UnixEpoch, SourceRef = sourceRef };
}

public sealed class MemoryExtractionSourcesTests
{
    [Theory]
    [InlineData("""[{"content":"Invented cat Pixel is three","sources":["m3"]}]""", new[] { "msg:13" })]
    [InlineData("""[{"content":"Invented cat Pixel is three","sources":"m1"}]""", new[] { "msg:11" })]
    [InlineData("""[{"content":"Invented cat Pixel is three"}]""", new[] { "msg:11", "msg:13" })]
    public async Task ProcessBatch_FactLabels_ReachTheStoredMemory(string extractionJson, string[] expected)
    {
        var llm = Substitute.For<ILlmClient>();
        llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmCompletionResult { Success = true, Content = extractionJson });
        var memories = Substitute.For<IMemoryService>();
        memories.FindSimilarAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<float>(), Arg.Any<CancellationToken>()).Returns(new List<SearchResult>());
        memories.IngestAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<List<string>?>(), Arg.Any<bool>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>())
            .Returns(new IngestResult { Success = true, MemoryId = "new-id" });
        using var consolidation = new MemoryConsolidationService(llm, memories, NullLogger<MemoryConsolidationService>.Instance);
        using var extraction = new MemoryExtractionService(llm, Substitute.For<IEmbeddingService>(), consolidation, NullLogger<MemoryExtractionService>.Instance);
        await extraction.StartAsync(CancellationToken.None);

        extraction.EnqueueBatch(
            [
                new ExtractionEntry { Role = "user", Content = "I adopted an invented cat called Pixel.", Timestamp = DateTimeOffset.UnixEpoch, SourceRef = "msg:11" },
                new ExtractionEntry { Role = "assistant", Content = "Lovely.", Timestamp = DateTimeOffset.UnixEpoch, SourceRef = "msg:12" },
                new ExtractionEntry { Role = "user", Content = "She is three.", Timestamp = DateTimeOffset.UnixEpoch, SourceRef = "msg:13" },
            ],
            "model",
            "conv");
        await extraction.WaitForIdleAsync(TimeSpan.FromSeconds(10));
        await extraction.StopAsync(CancellationToken.None);

        await memories.Received(1).IngestAsync(
            "Invented cat Pixel is three", Arg.Any<string?>(), Arg.Any<List<string>?>(), true,
            Arg.Is<IReadOnlyList<string>?>(s => s!.SequenceEqual(expected)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessBatch_EntryWhoseRowWasPurged_IsNotExtracted()
    {
        var llm = Substitute.For<ILlmClient>();
        string? prompt = null;
        llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            prompt = call.Arg<LlmCompletionRequest>().Messages[^1].Content;
            return new LlmCompletionResult { Success = true, Content = "[]" };
        });
        var lookup = Substitute.For<IMessageSourceLookup>();
        lookup.GetSourceInfoAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, MessageSourceInfo> { [11] = new(11, "user", "ch", DateTimeOffset.UnixEpoch) });
        using var consolidation = new MemoryConsolidationService(llm, Substitute.For<IMemoryService>(), NullLogger<MemoryConsolidationService>.Instance);
        using var extraction = new MemoryExtractionService(
            llm, Substitute.For<IEmbeddingService>(), consolidation, NullLogger<MemoryExtractionService>.Instance, messages: lookup);
        await extraction.StartAsync(CancellationToken.None);

        extraction.EnqueueBatch(
            [
                new ExtractionEntry { Role = "user", Content = "Invented kept line.", Timestamp = DateTimeOffset.UnixEpoch, SourceRef = "msg:11" },
                new ExtractionEntry { Role = "user", Content = "Invented purged line.", Timestamp = DateTimeOffset.UnixEpoch, SourceRef = "msg:13" },
            ],
            "model",
            "conv");
        await extraction.WaitForIdleAsync(TimeSpan.FromSeconds(10));
        await extraction.StopAsync(CancellationToken.None);

        Assert.Contains("Invented kept line.", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Invented purged line.", prompt, StringComparison.Ordinal);
    }
}
