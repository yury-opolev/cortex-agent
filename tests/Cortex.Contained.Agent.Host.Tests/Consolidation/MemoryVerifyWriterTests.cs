using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Llm;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class MemoryVerifyWriterTests : IDisposable
{
    private const string NewText = "As of 2026-11-29: the owner trains on Tuesday and Thursday.";
    private readonly IMemoryService memories = Substitute.For<IMemoryService>();
    private readonly IMemoryInvalidator invalidator = Substitute.For<IMemoryInvalidator>();
    private readonly HashSet<string> quarantined = new(StringComparer.Ordinal);
    private readonly MemoryConsolidationService consolidation;
    private readonly HygieneMemory seen = new("gym", "The owner trains on Monday and Wednesday", ConsolidationTestKit.Local(10, 9), ConsolidationTestKit.Local(20, 9), ["msg:3"]);

    public MemoryVerifyWriterTests()
    {
        this.consolidation = new MemoryConsolidationService(Substitute.For<ILlmClient>(), this.memories, NullLogger<MemoryConsolidationService>.Instance);
        this.memories.AddSourcesAsync(default!, default!, default, default, default).ReturnsForAnyArgs(true);
        this.memories.UpdateAsync(default!, default, default, default, default, default).ReturnsForAnyArgs(new MemoryResult { MemoryId = "gym", Content = NewText });
        this.invalidator.InvalidateAsync(default!, default).ReturnsForAnyArgs(true);
        this.Stored(this.seen.Content, this.seen.UpdatedAt, "msg:3");
    }

    public void Dispose() => this.consolidation.Dispose();

    private void Stored(string content, DateTimeOffset updatedAt, params string[] sources) =>
        this.memories.GetAsync("gym", Arg.Any<CancellationToken>())
            .Returns(new MemoryResult { MemoryId = "gym", Title = "Gym", Tags = ["health"], Content = content, Sources = [.. sources], UpdatedAt = updatedAt });

    private MemoryVerifyWriter Writer() =>
        new(this.consolidation, this.memories, this.invalidator, _ => Task.FromResult<IReadOnlySet<string>>(this.quarantined));

    [Fact]
    public async Task UpdateAsync_Unchanged_ReplacesOnlyTheContent_ThenAddsTheRefs()
    {
        var outcome = await this.Writer().UpdateAsync(new VerifyUpdate(this.seen, NewText, ["msg:11"]), CancellationToken.None);

        Assert.Equal(VerifyWriteOutcome.Applied, outcome);
        Received.InOrder(() =>
        {
            this.memories.UpdateAsync("gym", NewText, null, null, null, Arg.Any<CancellationToken>());
            this.memories.AddSourcesAsync("gym", Arg.Is<IReadOnlyCollection<string>>(s => s.Count == 1 && s.Contains("msg:11")), MemorySources.MaxSources, MemorySources.EvictFirstPrefixes, Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task UpdateAsync_ContentChangedMeanwhile_IsStale()
    {
        this.Stored("The owner trains on Fridays", this.seen.UpdatedAt, "msg:3");

        Assert.Equal(VerifyWriteOutcome.Stale, await this.Writer().UpdateAsync(new VerifyUpdate(this.seen, NewText, ["msg:11"]), CancellationToken.None));
        await this.memories.DidNotReceiveWithAnyArgs().UpdateAsync(default!, default, default, default, default, default);
    }

    [Fact]
    public async Task UpdateAsync_UpdatedAtChangedMeanwhile_IsStale()
    {
        this.Stored(this.seen.Content, this.seen.UpdatedAt.AddMinutes(1), "msg:3");

        Assert.Equal(VerifyWriteOutcome.Stale, await this.Writer().UpdateAsync(new VerifyUpdate(this.seen, NewText, ["msg:11"]), CancellationToken.None));
    }

    [Fact]
    public async Task UpdateAsync_OwnerEditedMeanwhile_IsStale()
    {
        this.Stored(this.seen.Content, this.seen.UpdatedAt, "msg:3", "owner-edit:2026-11-30");

        Assert.Equal(VerifyWriteOutcome.Stale, await this.Writer().UpdateAsync(new VerifyUpdate(this.seen, NewText, ["msg:11"]), CancellationToken.None));
    }

    [Fact]
    public async Task UpdateAsync_QuarantinedMeanwhile_IsStale()
    {
        this.quarantined.Add("gym");

        Assert.Equal(VerifyWriteOutcome.Stale, await this.Writer().UpdateAsync(new VerifyUpdate(this.seen, NewText, ["msg:11"]), CancellationToken.None));
    }

    [Fact]
    public async Task UpdateAsync_UnderlyingUpdateThrows_ReleasesTheLock()
    {
        this.memories.UpdateAsync(default!, default, default, default, default, default).ReturnsForAnyArgs<MemoryResult?>(_ => throw new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => this.Writer().UpdateAsync(new VerifyUpdate(this.seen, NewText, ["msg:11"]), CancellationToken.None));

        await this.AssertLockFreeAsync();
    }

    [Fact]
    public async Task UpdateAsync_StaleOutcome_ReleasesTheLock()
    {
        this.Stored("The owner trains on Fridays", this.seen.UpdatedAt, "msg:3");

        Assert.Equal(VerifyWriteOutcome.Stale, await this.Writer().UpdateAsync(new VerifyUpdate(this.seen, NewText, ["msg:11"]), CancellationToken.None));

        await this.AssertLockFreeAsync();
    }

    [Fact]
    public async Task UpdateAsync_RereadsOnlyAfterTheLockIsAcquired()
    {
        await this.consolidation.AcquireConsolidationLockAsync(CancellationToken.None);
        var pending = this.Writer().UpdateAsync(new VerifyUpdate(this.seen, NewText, ["msg:11"]), CancellationToken.None);

        await Task.Delay(200);
        Assert.False(pending.IsCompleted);
        await this.memories.DidNotReceiveWithAnyArgs().GetAsync(default!, default);

        this.consolidation.ReleaseConsolidationLock();
        Assert.Equal(VerifyWriteOutcome.Applied, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        await this.memories.Received(1).GetAsync("gym", Arg.Any<CancellationToken>());
    }

    private async Task AssertLockFreeAsync()
    {
        await this.consolidation.AcquireConsolidationLockAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
        this.consolidation.ReleaseConsolidationLock();
    }

    [Fact]
    public async Task InvalidateAsync_Unchanged_DeletesThroughTheInvalidatorAsUnsupported()
    {
        var outcome = await this.Writer().InvalidateAsync(this.seen, CancellationToken.None);

        Assert.Equal(VerifyWriteOutcome.Applied, outcome);
        await this.invalidator.Received(1).InvalidateAsync(
            Arg.Is<HygieneInvalidation>(i => i.Victim == this.seen && i.Reason == HygieneReasons.Unsupported && i.Survivor == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidateAsync_InvalidatorRefuses_IsStale()
    {
        this.invalidator.InvalidateAsync(default!, default).ReturnsForAnyArgs(false);

        Assert.Equal(VerifyWriteOutcome.Stale, await this.Writer().InvalidateAsync(this.seen, CancellationToken.None));
    }

    [Fact]
    public async Task InvalidateAsync_Quarantined_IsStale_WithoutCallingTheInvalidator()
    {
        this.quarantined.Add("gym");

        Assert.Equal(VerifyWriteOutcome.Stale, await this.Writer().InvalidateAsync(this.seen, CancellationToken.None));
        await this.invalidator.DidNotReceiveWithAnyArgs().InvalidateAsync(default!, default);
    }
}
