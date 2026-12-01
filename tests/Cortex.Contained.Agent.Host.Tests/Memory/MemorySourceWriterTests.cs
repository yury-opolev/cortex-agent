using Cortex.Contained.Agent.Host.Memory;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Tests.Memory;

public sealed class MemorySourceWriterTests
{
    private readonly IMemoryService memories = Substitute.For<IMemoryService>();

    [Fact]
    public async Task AddAsync_FitsUnderCap_UsesTheAtomicAdd()
    {
        this.memories.GetAsync("m1", Arg.Any<CancellationToken>()).Returns(new MemoryResult { MemoryId = "m1", Content = "c", Sources = ["msg:1"] });
        this.memories.AddSourcesAsync("m1", Arg.Any<IReadOnlyCollection<string>>(), MemorySources.MaxSources, Arg.Any<CancellationToken>()).Returns(true);

        var added = await this.memories.AddSourcesKindAwareAsync("m1", ["ev_a"], CancellationToken.None);

        Assert.True(added);
        await this.memories.DidNotReceiveWithAnyArgs().UpdateAsync(default!, default, default, default, default(IReadOnlyList<string>), default);
    }

    [Fact]
    public async Task AddAsync_WouldOverflow_ReplacesWithKindAwareMerge()
    {
        var existing = new List<string> { "msg:1" };
        existing.AddRange(Enumerable.Range(1, 19).Select(i => $"ev_{i:D3}"));
        this.memories.GetAsync("m1", Arg.Any<CancellationToken>()).Returns(new MemoryResult { MemoryId = "m1", Content = "c", Sources = existing });
        this.memories.UpdateAsync("m1", null, null, null, Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>()).Returns(new MemoryResult { MemoryId = "m1", Content = "c" });

        var added = await this.memories.AddSourcesKindAwareAsync("m1", ["ev_new", "msg:2"], CancellationToken.None);

        Assert.True(added);
        await this.memories.Received(1).UpdateAsync(
            "m1", null, null, null,
            Arg.Is<IReadOnlyList<string>?>(s => s != null && s.Count == MemorySources.MaxSources && s.Contains("msg:1") && s.Contains("msg:2") && s.Contains("ev_new") && !s.Contains("ev_001")),
            Arg.Any<CancellationToken>());
        await this.memories.DidNotReceiveWithAnyArgs().AddSourcesAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task AddAsync_MemoryNotFound_ReturnsFalse()
    {
        this.memories.GetAsync("gone", Arg.Any<CancellationToken>()).Returns((MemoryResult?)null);
        this.memories.AddSourcesAsync("gone", Arg.Any<IReadOnlyCollection<string>>(), MemorySources.MaxSources, Arg.Any<CancellationToken>()).Returns(false);

        Assert.False(await this.memories.AddSourcesKindAwareAsync("gone", ["ev_a"], CancellationToken.None));
    }
}