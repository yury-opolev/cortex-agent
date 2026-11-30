using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Hub;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class MemoryHygieneSourceTests
{
    private readonly IMemoryManagementService management = Substitute.For<IMemoryManagementService>();
    private readonly IMemoryService memories = Substitute.For<IMemoryService>();

    private static MemoryItem Item(int n) => new()
    {
        MemoryId = $"m{n}",
        Content = $"fact {n}",
        CreatedAt = ConsolidationTestKit.Local(1, 9),
        UpdatedAt = ConsolidationTestKit.Local(2, 9),
        Sources = [new MemorySourceDto { Ref = $"msg:{n}", Kind = "message" }],
    };

    [Fact]
    public async Task ListAll_PagesThroughEveryMemory_AndKeepsSourceRefs()
    {
        this.management.ListAsync(50, 0, Arg.Any<CancellationToken>())
            .Returns(new MemoryListResult { Items = [.. Enumerable.Range(0, 50).Select(Item)], TotalCount = 51 });
        this.management.ListAsync(50, 50, Arg.Any<CancellationToken>())
            .Returns(new MemoryListResult { Items = [Item(50)], TotalCount = 51 });

        var all = await new MemoryHygieneSource(this.management, this.memories).ListAllAsync(CancellationToken.None);

        Assert.Equal(51, all.Count);
        Assert.Equal(["msg:50"], all[50].Sources);
    }

    [Fact]
    public async Task FindNeighbours_ExcludesTheMemoryItself()
    {
        var self = new HygieneMemory("m1", "Owner lives in Lyon", ConsolidationTestKit.Local(1, 9), ConsolidationTestKit.Local(1, 9), []);
        this.memories.FindSimilarAsync("Owner lives in Lyon", 5, 0.55f, Arg.Any<CancellationToken>()).Returns(new List<SearchResult>
        {
            new() { MemoryId = "m1", Content = "Owner lives in Lyon", Score = 1f },
            new() { MemoryId = "m2", Content = "Owner moved to Paris", Sources = ["msg:9"], Score = 0.8f },
        });

        var neighbours = await new MemoryHygieneSource(this.management, this.memories).FindNeighboursAsync(self, 0.55f, 4, CancellationToken.None);

        var neighbour = Assert.Single(neighbours);
        Assert.Equal("m2", neighbour.MemoryId);
        Assert.Equal(["msg:9"], neighbour.Sources);
    }

    [Fact]
    public void OwnerEdited_IsTrueForAnOwnerEditSource()
    {
        Assert.True(new HygieneMemory("m1", "x", ConsolidationTestKit.Local(1, 9), ConsolidationTestKit.Local(1, 9), ["msg:1", "owner-edit:2026-11-01"]).OwnerEdited);
        Assert.False(new HygieneMemory("m1", "x", ConsolidationTestKit.Local(1, 9), ConsolidationTestKit.Local(1, 9), ["msg:1"]).OwnerEdited);
    }
}
