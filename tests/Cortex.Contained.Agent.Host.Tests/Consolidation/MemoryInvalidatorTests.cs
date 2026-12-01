using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Llm;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class MemoryInvalidatorTests : IDisposable
{
    private readonly IMemoryService memories = Substitute.For<IMemoryService>();
    private readonly MemoryConsolidationService consolidation;
    private readonly HygieneMemory victim = new("old", "Lives in Lyon", ConsolidationTestKit.Local(1, 9), ConsolidationTestKit.Local(20, 9), ["msg:1"]);
    private readonly HygieneMemory survivor = new("new", "Moved to Paris", ConsolidationTestKit.Local(29, 9), ConsolidationTestKit.Local(29, 9), ["msg:2"]);

    public MemoryInvalidatorTests()
    {
        this.consolidation = new MemoryConsolidationService(Substitute.For<ILlmClient>(), this.memories, NullLogger<MemoryConsolidationService>.Instance);
        this.memories.AddSourcesAsync(default!, default!, default, default, default).ReturnsForAnyArgs(true);
        this.memories.DeleteAsync(default!, default).ReturnsForAnyArgs(true);
    }

    public void Dispose() => this.consolidation.Dispose();

    private void Stored(string content, params string[] sources) => this.Stored(content, this.victim.UpdatedAt, sources);

    private void Stored(string content, DateTimeOffset updatedAt, params string[] sources) =>
        this.memories.GetAsync("old", Arg.Any<CancellationToken>()).Returns(new MemoryResult { MemoryId = "old", Content = content, Sources = [.. sources], UpdatedAt = updatedAt });

    [Fact]
    public async Task VictimUpdatedMeanwhile_EvenWithSameContent_IsNotDeleted()
    {
        this.Stored("Lives in Lyon", this.victim.UpdatedAt.AddMinutes(1), "msg:1");

        var deleted = await new MemoryInvalidator(this.consolidation, this.memories)
            .InvalidateAsync(new HygieneInvalidation(this.victim, HygieneReasons.Expired, null), CancellationToken.None);

        Assert.False(deleted);
        await this.memories.DidNotReceiveWithAnyArgs().DeleteAsync(default!, default);
    }

    [Fact]
    public async Task Contradicted_UnionsSourcesIntoTheSurvivor_ThenDeletes()
    {
        this.Stored("Lives in Lyon", "msg:1");

        var deleted = await new MemoryInvalidator(this.consolidation, this.memories)
            .InvalidateAsync(new HygieneInvalidation(this.victim, HygieneReasons.Contradicted, this.survivor), CancellationToken.None);

        Assert.True(deleted);
        Received.InOrder(() =>
        {
            this.memories.AddSourcesAsync("new", Arg.Is<IReadOnlyCollection<string>>(s => s.Contains("msg:1")), MemorySources.MaxSources, MemorySources.EvictFirstPrefixes, Arg.Any<CancellationToken>());
            this.memories.DeleteAsync("old", Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task Expired_DeletesWithoutTouchingOtherMemories()
    {
        this.Stored("Lives in Lyon", "msg:1");

        await new MemoryInvalidator(this.consolidation, this.memories)
            .InvalidateAsync(new HygieneInvalidation(this.victim, HygieneReasons.Expired, null), CancellationToken.None);

        await this.memories.DidNotReceiveWithAnyArgs().AddSourcesAsync(default!, default!, default, default, default);
        await this.memories.Received(1).DeleteAsync("old", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("Lives in Lyon (updated)", "msg:1")]
    [InlineData("Lives in Lyon", "owner-edit:2026-11-30")]
    public async Task VictimChangedMeanwhile_IsNotDeleted(string content, string source)
    {
        this.Stored(content, source);

        var deleted = await new MemoryInvalidator(this.consolidation, this.memories)
            .InvalidateAsync(new HygieneInvalidation(this.victim, HygieneReasons.Contradicted, this.survivor), CancellationToken.None);

        Assert.False(deleted);
        await this.memories.DidNotReceiveWithAnyArgs().DeleteAsync(default!, default);
    }
}
