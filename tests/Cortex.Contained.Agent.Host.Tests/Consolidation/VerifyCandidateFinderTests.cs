using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Storage;
using MemoryMcp.Core.Configuration;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

/// <summary>Memories in a list; search hits scripted per query (ids, best first).</summary>
internal sealed class FakeVerifySource : IVerifyMemorySource
{
    public List<HygieneMemory> Memories { get; } = [];

    public Dictionary<string, List<string>> Hits { get; } = new(StringComparer.Ordinal);

    public List<string> Queries { get; } = [];

    public Task<IReadOnlyList<HygieneMemory>> CreatedFromAsync(IReadOnlyCollection<string> messageRefs, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<HygieneMemory>>([.. this.Memories.Where(m => m.Sources.Any(s => messageRefs.Contains(s)))]);

    public Task<IReadOnlyList<HygieneMemory>> SearchAsync(string query, int limit, CancellationToken cancellationToken)
    {
        this.Queries.Add(query);
        return Task.FromResult<IReadOnlyList<HygieneMemory>>(
            [.. this.Hits.GetValueOrDefault(query, []).Select(id => this.Memories.Single(m => m.MemoryId == id)).Take(limit)]);
    }
}

public sealed class VerifyCandidateFinderTests
{
    private const string Long1 = "I moved my gym days to Tuesday and Thursday";
    private const string Long2 = "Also I stopped drinking coffee after noon";
    private static readonly IReadOnlySet<string> NoneQuarantined = new HashSet<string>(StringComparer.Ordinal);
    private readonly FakeVerifySource source = new();

    private static HygieneMemory Memory(string id, int day, int hour = 9, string source = "msg:3") =>
        new(id, "text of " + id, ConsolidationTestKit.Local(day, hour), ConsolidationTestKit.Local(day, hour), [source]);

    private static VerifyChunk Chunk(params MessageRecord[] messages) =>
        VerifyChunks.Build(messages, ConsolidationTestKit.Paris)[0];

    private static VerifyChunk DefaultChunk() => Chunk(
        VerifyChunksTests.Message(11, "user", Long1, 29, 9),
        VerifyChunksTests.Message(12, "assistant", "Noted, I will remember that for your schedule.", 29, 9, 1),
        VerifyChunksTests.Message(13, "user", "ok thanks", 29, 9, 2),
        VerifyChunksTests.Message(14, "user", Long2, 29, 10));

    [Fact]
    public async Task FindAsync_MemoryCreatedFromTheChunk_ComesFirst_EvenWhenCreatedLater()
    {
        this.source.Memories.AddRange([Memory("old", 10), Memory("fresh", 29, 23, "msg:11")]);
        this.source.Hits[Long1] = ["old"];

        var found = await new VerifyCandidateFinder(this.source).FindAsync(DefaultChunk(), NoneQuarantined, 8, 12, CancellationToken.None);

        Assert.Equal(["fresh", "old"], found.Select(c => c.Memory.MemoryId));
        Assert.True(found[0].FromChunk);
        Assert.False(found[1].FromChunk);
    }

    [Fact]
    public async Task FindAsync_OldMemoryMergedWithATodayMessage_IsATopicCandidate_NotFromChunk()
    {
        var merged = new HygieneMemory("merged", "text of merged", ConsolidationTestKit.Local(10, 9), ConsolidationTestKit.Local(29, 9, 30), ["msg:3", "msg:11"]);
        this.source.Memories.Add(merged);
        this.source.Hits[Long1] = ["merged"];

        var found = await new VerifyCandidateFinder(this.source).FindAsync(DefaultChunk(), NoneQuarantined, 8, 12, CancellationToken.None);

        Assert.False(Assert.Single(found).FromChunk);
    }

    [Fact]
    public async Task FindAsync_OldMemoryUpdatedAfterTheChunk_IsNotACandidateAtAll()
    {
        this.source.Memories.Add(new HygieneMemory("merged", "text of merged", ConsolidationTestKit.Local(10, 9), ConsolidationTestKit.Local(29, 23), ["msg:3", "msg:11"]));
        this.source.Hits[Long1] = ["merged"];

        var found = await new VerifyCandidateFinder(this.source).FindAsync(DefaultChunk(), NoneQuarantined, 8, 12, CancellationToken.None);

        Assert.Empty(found);
    }

    [Fact]
    public async Task FindAsync_MemoryExtractedAfterMidnight_IsStillFromChunk()
    {
        // Extraction runs at compaction, often after midnight (idle compaction, the night job): still the chunk's result.
        this.source.Memories.Add(new HygieneMemory("next", "text of next", ConsolidationTestKit.Local(30, 1), ConsolidationTestKit.Local(30, 1), ["msg:11"]));

        var found = await new VerifyCandidateFinder(this.source).FindAsync(DefaultChunk(), NoneQuarantined, 8, 12, CancellationToken.None);

        Assert.True(Assert.Single(found).FromChunk);
    }

    [Fact]
    public async Task FindAsync_SearchesOncePerLongOwnerMessageOnly()
    {
        await new VerifyCandidateFinder(this.source).FindAsync(DefaultChunk(), NoneQuarantined, 8, 12, CancellationToken.None);

        Assert.Equal([Long1, Long2], this.source.Queries);
    }

    [Fact]
    public async Task FindAsync_MergesByBestRank_Dedupes_AndCaps()
    {
        this.source.Memories.AddRange([Memory("m1", 10), Memory("m2", 10), Memory("m3", 10), Memory("m4", 10), Memory("m5", 10)]);
        this.source.Hits[Long1] = ["m1", "m2", "m3"];
        this.source.Hits[Long2] = ["m3", "m4", "m5"];

        var found = await new VerifyCandidateFinder(this.source).FindAsync(DefaultChunk(), NoneQuarantined, 4, 12, CancellationToken.None);

        Assert.Equal(["m1", "m3", "m2", "m4"], found.Select(c => c.Memory.MemoryId));
    }

    [Fact]
    public async Task FindAsync_ExcludesOwnerEditedQuarantinedAndLaterSearchHits()
    {
        this.source.Memories.AddRange([Memory("edited", 10, source: "owner-edit:2026-11-20"), Memory("hidden", 10), Memory("later", 29, 23), Memory("ok", 10)]);
        this.source.Hits[Long1] = ["edited", "hidden", "later"];
        this.source.Hits[Long2] = ["ok"];

        var found = await new VerifyCandidateFinder(this.source).FindAsync(
            DefaultChunk(), new HashSet<string>(StringComparer.Ordinal) { "hidden" }, 8, 12, CancellationToken.None);

        Assert.Equal(["ok"], found.Select(c => c.Memory.MemoryId));
    }

    [Fact]
    public async Task FindAsync_SearchHit_UpdatedAfterTheChunk_IsExcluded_UpdatedBefore_IsIncluded()
    {
        var updatedAfter = new HygieneMemory("after", "text of after", ConsolidationTestKit.Local(10, 9), ConsolidationTestKit.Local(29, 23), ["msg:3"]);
        var updatedBefore = new HygieneMemory("before", "text of before", ConsolidationTestKit.Local(10, 9), ConsolidationTestKit.Local(20, 9), ["msg:3"]);
        this.source.Memories.AddRange([updatedAfter, updatedBefore]);
        this.source.Hits[Long1] = ["after", "before"];

        var found = await new VerifyCandidateFinder(this.source).FindAsync(DefaultChunk(), NoneQuarantined, 8, 12, CancellationToken.None);

        Assert.Equal(["before"], found.Select(c => c.Memory.MemoryId));
    }

    [Fact]
    public async Task MemoryVerifySource_SearchAsync_RunsAHybridSearchWithoutAFloor()
    {
        var search = Substitute.For<IHybridMemorySearch>();
        var hit = new SearchResult { MemoryId = "gym", Content = "Trains on Mondays", Sources = ["msg:3"], CreatedAt = ConsolidationTestKit.Local(10, 9), UpdatedAt = ConsolidationTestKit.Local(11, 9), Score = 0.8f };
        search.SearchAsync(Arg.Any<HybridSearchRequest>(), Arg.Any<CancellationToken>())
            .Returns(new HybridSearchResult([new HybridSearchHit(hit, MemoryMatchKind.Both, 0.5, 1, 1, 0.8f)], MemorySearchMode.Hybrid, null, 0.8f));

        var found = await new MemoryVerifySource(Substitute.For<IMemoryService>(), search).SearchAsync(Long1, 3, CancellationToken.None);

        var memory = Assert.Single(found);
        Assert.Equal("gym", memory.MemoryId);
        Assert.Equal(ConsolidationTestKit.Local(11, 9), memory.UpdatedAt);
        Assert.Equal(["msg:3"], memory.Sources);
        await search.Received(1).SearchAsync(
            Arg.Is<HybridSearchRequest>(r => r.Query == Long1 && r.Mode == MemorySearchMode.Hybrid && r.Limit == 3 && r.MinScore == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MemoryVerifySource_CreatedFromAsync_LoadsEveryMemoryCitingTheRefs()
    {
        var memories = Substitute.For<IMemoryService>();
        memories.FindWithAnySourceAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(["fresh", "gone"]);
        memories.GetAsync("fresh", Arg.Any<CancellationToken>()).Returns(new MemoryResult { MemoryId = "fresh", Content = "Hates mornings", Sources = ["msg:11"] });

        var found = await new MemoryVerifySource(memories, Substitute.For<IHybridMemorySearch>()).CreatedFromAsync(["msg:11", "msg:12"], CancellationToken.None);

        Assert.Equal("fresh", Assert.Single(found).MemoryId);
        await memories.Received(1).FindWithAnySourceAsync(
            Arg.Is<IReadOnlyCollection<string>>(s => s.Count == 2 && s.Contains("msg:11") && s.Contains("msg:12")),
            Arg.Any<CancellationToken>());
    }
}
