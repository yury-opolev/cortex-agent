using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Memory;

public sealed class MemorySourceDtosTests
{
    private static readonly DateTimeOffset Sent = new(2026, 4, 2, 7, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ResolveAsync_MixedSources_ResolvesMessagesAndMarksDeleted()
    {
        var lookup = Substitute.For<IMessageSourceLookup>();
        lookup.GetSourceInfoAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, MessageSourceInfo> { [5] = new(5, "user", "webchat-default", Sent, 120) });
        var item = new MemoryItem
        {
            MemoryId = "m1",
            Content = "An invented fact",
            Sources = MemorySourceDtos.Unresolved(["msg:5", "inferred:msg:6", "owner-edit:2026-04-03"]),
        };

        var resolved = (await MemorySourceDtos.ResolveAsync([item], lookup, CancellationToken.None))[0].Sources;

        Assert.Equal("message", resolved[0].Kind);
        Assert.Equal("user", resolved[0].Role);
        Assert.Equal("webchat-default", resolved[0].ChannelId);
        Assert.Equal(Sent, resolved[0].Timestamp);
        Assert.Equal(120, resolved[0].NewerInChannel);
        Assert.Equal("inferred", resolved[1].Kind);
        Assert.True(resolved[1].Deleted);
        Assert.Equal("owner-edit", resolved[2].Kind);
        Assert.Equal("2026-04-03", resolved[2].Date);
    }

    [Fact]
    public async Task ResolveAsync_LookupFails_ReturnsItemsUnresolved()
    {
        var lookup = Substitute.For<IMessageSourceLookup>();
        lookup.GetSourceInfoAsync(default!, default).ReturnsForAnyArgs<IReadOnlyDictionary<long, MessageSourceInfo>>(_ => throw new IOException("closed"));
        var item = new MemoryItem { MemoryId = "m1", Content = "x", Sources = MemorySourceDtos.Unresolved(["msg:5"]) };

        var resolved = await MemorySourceDtos.ResolveAsync([item], lookup, CancellationToken.None);

        Assert.False(resolved[0].Sources[0].Deleted);
        Assert.Null(resolved[0].Sources[0].Role);
    }
}
