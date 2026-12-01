using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.Tools.BuiltIn;
using MemoryMcp.Core.Configuration;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Memory;

public sealed class MemorySourceRendererTests
{
    private static readonly DateTimeOffset Day = new(2026, 6, 28, 9, 30, 0, TimeSpan.Zero);

    private static readonly Dictionary<long, MessageSourceInfo> Rows = new()
    {
        [18233] = new(18233, "user", "discord-dm", Day),
        [18240] = new(18240, "assistant", "webchat-default", Day.AddDays(1)),
    };

    [Fact]
    public void Render_RecordedUserMessage_RoleChannelDateAndId()
    {
        Assert.Equal("Source: user, discord-dm, 2026-06-28 (msg:18233)", MemorySourceRenderer.Render(["msg:18233"], Rows));
    }

    [Fact]
    public void Render_AssistantMessage_IsYou()
    {
        Assert.Equal("Source: you, webchat-default, 2026-06-29 (msg:18240)", MemorySourceRenderer.Render(["msg:18240"], Rows));
    }

    [Fact]
    public void Render_Inferred_SaysInferred()
    {
        Assert.Equal("Source: inferred — user, 2026-06-28 (msg:18233)", MemorySourceRenderer.Render(["inferred:msg:18233"], Rows));
    }

    [Fact]
    public void Render_OwnerEdit_ShowsDate()
    {
        Assert.Equal("Source: owner edit, 2026-11-28", MemorySourceRenderer.Render(["owner-edit:2026-11-28"], Rows));
    }

    [Fact]
    public void Render_NoSources_Unknown()
    {
        Assert.Equal("Source: unknown", MemorySourceRenderer.Render([], Rows));
    }

    [Fact]
    public void Render_MissingRow_Deleted()
    {
        Assert.Equal("Source: msg:99 (deleted)", MemorySourceRenderer.Render(["msg:99"], Rows));
    }

    [Fact]
    public void Render_ManySources_ShowsOwnerEditAndNewestMessageAndCount()
    {
        Assert.Equal(
            "Source: owner edit, 2026-11-28; user, discord-dm, 2026-06-28 (msg:18233) +2 more",
            MemorySourceRenderer.Render(["msg:1", "msg:2", "msg:18233", "owner-edit:2026-11-28"], Rows));
    }

    [Fact]
    public async Task RenderLineAsync_LookupThrows_RendersBareReferences()
    {
        var lookup = Substitute.For<IMessageSourceLookup>();
        lookup.GetSourceInfoAsync(default!, default).ReturnsForAnyArgs<IReadOnlyDictionary<long, MessageSourceInfo>>(_ => throw new InvalidOperationException("store closed"));
        var renderer = new MemorySourceRenderer(lookup, NullLogger<MemorySourceRenderer>.Instance);

        Assert.Equal("Source: msg:5", await renderer.RenderLineAsync(["msg:5"], CancellationToken.None));
    }

    [Fact]
    public async Task MemoryGet_WithRenderer_ShowsSourceLine()
    {
        var memories = Substitute.For<IMemoryService>();
        memories.GetAsync("m1", Arg.Any<CancellationToken>())
            .Returns(new MemoryResult { MemoryId = "m1", Content = "An invented fact", Sources = ["msg:18233"], CreatedAt = Day, UpdatedAt = Day });
        var tool = new MemoryGetTool(memories, Renderer());

        var result = await tool.ExecuteAsync("""{"id":"m1"}""", new ToolExecutionContext { ConversationId = "c", ChannelId = "ch" }, CancellationToken.None);

        Assert.Contains("Source: user, discord-dm, 2026-06-28 (msg:18233)\n", result.Content.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MemorySearch_WithRenderer_OneSourceLinePerHit()
    {
        var search = Substitute.For<IHybridMemorySearch>();
        search.SearchAsync(Arg.Any<HybridSearchRequest>(), Arg.Any<CancellationToken>()).Returns(new HybridSearchResult(
            [
                new HybridSearchHit(new SearchResult { MemoryId = "m1", Content = "Invented A", Sources = ["msg:18233"] }, MemoryMatchKind.Semantic, 0.9, null, 1, 0.9f),
                new HybridSearchHit(new SearchResult { MemoryId = "m2", Content = "Invented B" }, MemoryMatchKind.Semantic, 0.8, null, 2, 0.8f),
            ],
            MemorySearchMode.Dense,
            null,
            null));
        var monitor = Substitute.For<IOptionsMonitor<MemoryMcpOptions>>();
        monitor.CurrentValue.Returns(new MemoryMcpOptions { Search = { DefaultMode = MemorySearchMode.Dense } });
        var tool = new MemorySearchTool(search, Substitute.For<IEmbeddingService>(), monitor, sourceRenderer: Renderer());

        var result = await tool.ExecuteAsync("""{"query":"invented"}""", new ToolExecutionContext { ConversationId = "c", ChannelId = "ch" }, CancellationToken.None);

        var text = result.Content.ReplaceLineEndings("\n");
        Assert.Contains("Source: user, discord-dm, 2026-06-28 (msg:18233)\nInvented A", text, StringComparison.Ordinal);
        Assert.Contains("Source: unknown\nInvented B", text, StringComparison.Ordinal);
    }

    private static MemorySourceRenderer Renderer()
    {
        var lookup = Substitute.For<IMessageSourceLookup>();
        lookup.GetSourceInfoAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => (IReadOnlyDictionary<long, MessageSourceInfo>)Rows.Where(r => call.Arg<IReadOnlyCollection<long>>().Contains(r.Key)).ToDictionary());
        return new MemorySourceRenderer(lookup, NullLogger<MemorySourceRenderer>.Instance);
    }
}
