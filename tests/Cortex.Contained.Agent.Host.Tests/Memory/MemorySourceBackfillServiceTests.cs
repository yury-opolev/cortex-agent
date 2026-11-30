using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Llm;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Memory;

public sealed class MemorySourceBackfillServiceTests : IDisposable
{
    private static readonly DateTimeOffset Created = new(2026, 2, 3, 10, 0, 0, TimeSpan.Zero);

    private readonly IMemoryCreationTimes times = Substitute.For<IMemoryCreationTimes>();
    private readonly IMemoryService memories = Substitute.For<IMemoryService>();
    private readonly IMemorySourceMatcher matcher = Substitute.For<IMemorySourceMatcher>();
    private readonly MemoryConsolidationService consolidation;
    private readonly Dictionary<string, List<string>> sources = new(StringComparer.Ordinal);
    private readonly MemorySourceBackfillService sut;

    public MemorySourceBackfillServiceTests()
    {
        this.consolidation = new MemoryConsolidationService(Substitute.For<ILlmClient>(), this.memories, NullLogger<MemoryConsolidationService>.Instance);
        this.times.ListCreationTimesAsync(Arg.Any<CancellationToken>())
            .Returns(_ => this.sources.Select(kv => new MemoryCreationTime(kv.Key, Created, kv.Value.ToList())).ToList());
        this.memories.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => new MemoryResult
        {
            MemoryId = call.Arg<string>(),
            Title = "Invented title",
            Content = "Invented content of " + call.Arg<string>(),
            Sources = this.sources[call.Arg<string>()].ToList(),
            CreatedAt = Created,
        });
        this.memories.AddSourcesAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                this.sources[call.ArgAt<string>(0)] = [.. MemorySources.Merge(this.sources[call.ArgAt<string>(0)], call.ArgAt<IReadOnlyCollection<string>>(1))];
                return true;
            });
        this.sut = new MemorySourceBackfillService(this.times, this.memories, this.matcher, this.consolidation, TimeProvider.System, NullLogger<MemorySourceBackfillService>.Instance);
    }

    public void Dispose() => this.consolidation.Dispose();

    [Fact]
    public async Task RunAsync_MatchAboveThreshold_StoresInferredSource()
    {
        this.sources["m1"] = [];
        this.matcher.FindAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(new MemorySourceMatch(42, 0.8));

        var report = await this.sut.RunAsync(CancellationToken.None);

        Assert.Equal(["inferred:msg:42"], this.sources["m1"]);
        Assert.Equal(1, report.Scanned);
        Assert.Equal(1, report.Matched);
        await this.matcher.Received(1).FindAsync(
            "Invented title\nInvented content of m1", Created + MemorySourceBackfillService.CreationSlack, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_MatchBelowThreshold_LeavesSourcesEmpty()
    {
        this.sources["m1"] = [];
        this.matcher.FindAsync(Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(new MemorySourceMatch(42, 0.59));

        var report = await this.sut.RunAsync(CancellationToken.None);

        Assert.Empty(this.sources["m1"]);
        Assert.Equal(0, report.Matched);
    }

    [Fact]
    public async Task RunAsync_MemoryWithSources_IsNotSearched()
    {
        this.sources["m1"] = ["msg:7"];

        var report = await this.sut.RunAsync(CancellationToken.None);

        Assert.Equal(0, report.Scanned);
        await this.matcher.DidNotReceiveWithAnyArgs().FindAsync(default!, default, default);
    }

    [Fact]
    public async Task RunAsync_SecondRun_IsIdempotent()
    {
        this.sources["m1"] = [];
        this.sources["m2"] = [];
        this.matcher.FindAsync(Arg.Is<string>(q => q.EndsWith("m1", StringComparison.Ordinal)), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>()).Returns(new MemorySourceMatch(42, 0.9));
        await this.sut.RunAsync(CancellationToken.None);

        var second = await this.sut.RunAsync(CancellationToken.None);

        Assert.Equal(["inferred:msg:42"], this.sources["m1"]);
        Assert.Equal(1, second.Scanned);
        Assert.Equal(0, second.Matched);
        await this.matcher.Received(1).FindAsync(Arg.Is<string>(q => q.EndsWith("m1", StringComparison.Ordinal)), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>());
    }
}
