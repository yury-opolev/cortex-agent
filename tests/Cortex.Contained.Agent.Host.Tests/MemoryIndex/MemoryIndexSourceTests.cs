using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.MemoryIndex;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.MemoryIndex;

public sealed class MemoryIndexSourceTests
{
    private readonly IMemoryManagementService management = Substitute.For<IMemoryManagementService>();
    private readonly HashSet<string> quarantined = new(StringComparer.Ordinal);
    private readonly List<MemoryItem> memories = [];

    public MemoryIndexSourceTests()
    {
        this.management.ListAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci => new MemoryListResult
            {
                Items = [.. this.memories.Skip(ci.ArgAt<int>(1)).Take(ci.ArgAt<int>(0))],
                TotalCount = this.memories.Count,
            });
    }

    private static MemoryItem Memory(string id, string? title, string content = "a note") => new() { MemoryId = id, Title = title, Content = content };

    private Task<IReadOnlyList<MemoryIndexTitle>> ListAsync() =>
        new MemoryIndexSource(this.management, _ => Task.FromResult<IReadOnlySet<string>>(this.quarantined)).ListTitlesAsync(CancellationToken.None);

    [Fact]
    public async Task ListTitles_PagesThroughEveryMemory_SortedById()
    {
        this.memories.AddRange(Enumerable.Range(0, 120).Reverse().Select(i => Memory($"m{i:000}", "Title " + i)));

        var titles = await this.ListAsync();

        Assert.Equal(120, titles.Count);
        Assert.Equal("m000", titles[0].MemoryId);
        Assert.Equal("m119", titles[^1].MemoryId);
        Assert.Equal("Title 0", titles[0].Title);
    }

    [Fact]
    public async Task ListTitles_ExcludesQuarantinedMemories()
    {
        this.memories.AddRange([Memory("m1", "Gym programme"), Memory("m2", "Hidden after a purge")]);
        this.quarantined.Add("m2");

        var titles = await this.ListAsync();

        Assert.Equal("m1", Assert.Single(titles).MemoryId);
    }

    [Fact]
    public async Task ListTitles_UntitledMemory_UsesTheFirst80ContentCharacters()
    {
        this.memories.Add(Memory("m1", null, new string('c', 200)));

        Assert.Equal(new string('c', 80), Assert.Single(await this.ListAsync()).Title);
    }

    [Fact]
    public async Task ListTitles_LongTitle_IsPassedWhole()
    {
        var title = new string('t', 1_000);
        this.memories.Add(Memory("m1", title));

        Assert.Equal(title, Assert.Single(await this.ListAsync()).Title);
    }

    [Fact]
    public async Task ListTitles_IdSeenTwiceWhileListing_IsListedOnce()
    {
        this.memories.AddRange([Memory("m1", "Gym"), Memory("m1", "Gym")]);

        Assert.Single(await this.ListAsync());
    }
}
