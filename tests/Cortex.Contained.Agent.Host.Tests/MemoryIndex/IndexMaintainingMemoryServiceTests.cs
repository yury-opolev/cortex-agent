using Cortex.Contained.Agent.Host.MemoryIndex;
using Cortex.Contained.Agent.Host.RichPrompt;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.MemoryIndex;

public sealed class IndexMaintainingMemoryServiceTests
{
    private readonly IMemoryService inner = Substitute.For<IMemoryService>();
    private readonly IMemoryIndexPruner pruner = Substitute.For<IMemoryIndexPruner>();
    private readonly IndexMaintainingMemoryService service;

    public IndexMaintainingMemoryServiceTests() => this.service = new IndexMaintainingMemoryService(this.inner, () => this.pruner);

    private static MemoryResult Memory(string? title, string content = "a note") => new() { MemoryId = "m1", Title = title, Content = content };

    private void Existing(MemoryResult memory) => this.inner.GetAsync("m1", Arg.Any<CancellationToken>()).Returns(memory);

    private void UpdateReturns(MemoryResult? memory) =>
        this.inner.UpdateAsync("m1", Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<List<string>?>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>()).Returns(memory);

    [Fact]
    public async Task Delete_Deleted_PrunesTheIndex()
    {
        this.inner.DeleteAsync("m1", Arg.Any<CancellationToken>()).Returns(true);

        Assert.True(await this.service.DeleteAsync("m1"));

        await this.pruner.Received(1).PruneAsync(MemoryIndexClearReasons.MemoryDelete, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_NotFound_DoesNotPrune()
    {
        this.inner.DeleteAsync("m1", Arg.Any<CancellationToken>()).Returns(false);

        Assert.False(await this.service.DeleteAsync("m1"));

        await this.pruner.DidNotReceive().PruneAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_Fails_DoesNotPrune_AndTheErrorPropagates()
    {
        this.inner.DeleteAsync("m1", Arg.Any<CancellationToken>()).Returns(Task.FromException<bool>(new IOException("memory.db busy")));

        await Assert.ThrowsAsync<IOException>(() => this.service.DeleteAsync("m1"));

        await this.pruner.DidNotReceive().PruneAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(0, 0)]
    public async Task DeleteMany_PrunesOnlyWhenSomethingWasDeleted(int deleted, int prunes)
    {
        this.inner.DeleteManyAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(deleted);

        Assert.Equal(deleted, await this.service.DeleteManyAsync(["m1", "m2"]));

        await this.pruner.Received(prunes).PruneAsync(MemoryIndexClearReasons.MemoryDelete, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_SameTitle_DoesNotPrune()
    {
        this.Existing(Memory("Gym programme", "old"));
        this.UpdateReturns(Memory("Gym programme", "new content"));

        await this.service.UpdateAsync("m1", "new content", "Gym programme", null, null);

        await this.pruner.DidNotReceive().PruneAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_ContentOfATitledMemory_DoesNotPrune()
    {
        this.Existing(Memory("Gym programme", "old"));
        this.UpdateReturns(Memory("Gym programme", "new content"));

        await this.service.UpdateAsync("m1", "new content", null, null, null);

        await this.pruner.DidNotReceive().PruneAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_TitleChanged_PrunesTheIndex()
    {
        this.Existing(Memory("Gym programme"));
        this.UpdateReturns(Memory("Swimming programme"));

        await this.service.UpdateAsync("m1", null, "Swimming programme", null, null);

        await this.pruner.Received(1).PruneAsync(MemoryIndexClearReasons.MemoryEdit, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_ContentOfAnUntitledMemory_ChangesItsStandInTitle_AndPrunes()
    {
        this.Existing(Memory(null, "Trains at the gym on Monday"));
        this.UpdateReturns(Memory(null, "Swims on Tuesday"));

        await this.service.UpdateAsync("m1", "Swims on Tuesday", null, null, null);

        await this.pruner.Received(1).PruneAsync(MemoryIndexClearReasons.MemoryEdit, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_TagsOrSourcesOnly_DoesNotReadOrPrune()
    {
        this.UpdateReturns(Memory("Gym"));

        await this.service.UpdateAsync("m1", null, null, ["tag"], ["msg:1"]);

        await this.inner.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await this.pruner.DidNotReceive().PruneAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_NotFound_DoesNotPrune()
    {
        this.Existing(Memory("Gym"));
        this.UpdateReturns(null);

        Assert.Null(await this.service.UpdateAsync("m1", null, "Other", null, null));

        await this.pruner.DidNotReceive().PruneAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_FourArgumentOverload_AlsoChecksTheTitle()
    {
        this.Existing(Memory("Gym"));
        this.UpdateReturns(Memory("Other"));

        await this.service.UpdateAsync("m1", null, "Other", null);

        await this.pruner.Received(1).PruneAsync(MemoryIndexClearReasons.MemoryEdit, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_CallerCancelsAfterTheInnerDelete_PruneStillRuns_AndNoExceptionSurfaces()
    {
        using var caller = new CancellationTokenSource();
        this.inner.DeleteAsync("m1", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            caller.Cancel();
            return Task.FromResult(true);
        });
        this.pruner.PruneAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
            call.Arg<CancellationToken>().IsCancellationRequested ? Task.FromCanceled<bool>(call.Arg<CancellationToken>()) : Task.FromResult(true));

        Assert.True(await this.service.DeleteAsync("m1", caller.Token));

        await this.pruner.Received(1).PruneAsync(MemoryIndexClearReasons.MemoryDelete, Arg.Is<CancellationToken>(t => !t.IsCancellationRequested));
    }

    [Fact]
    public async Task Prune_TimeoutOrUnexpectedFailure_IsSwallowed_ForEveryOperation()
    {
        this.inner.DeleteAsync("m1", Arg.Any<CancellationToken>()).Returns(true);
        this.inner.DeleteManyAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(1);
        this.Existing(Memory("Gym"));
        this.UpdateReturns(Memory("Other"));
        this.pruner.PruneAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(
            Task.FromException<bool>(new OperationCanceledException()),
            Task.FromException<bool>(new InvalidOperationException("boom")),
            Task.FromException<bool>(new OperationCanceledException()));

        Assert.True(await this.service.DeleteAsync("m1"));
        Assert.Equal(1, await this.service.DeleteManyAsync(["m1"]));
        Assert.NotNull(await this.service.UpdateAsync("m1", null, "Other", null, null));
    }

    [Fact]
    public async Task Prune_ThatHangs_IsAbandonedAfterTheTimeout()
    {
        var slow = new IndexMaintainingMemoryService(this.inner, () => this.pruner, NullLogger<IndexMaintainingMemoryService>.Instance, TimeSpan.FromMilliseconds(50));
        this.inner.DeleteAsync("m1", Arg.Any<CancellationToken>()).Returns(true);
        this.pruner.PruneAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return true;
        });

        Assert.True(await slow.DeleteAsync("m1"));
    }

    [Fact]
    public async Task Delete_WhenThePrunerFails_StillSucceeds()
    {
        // A real pruner whose store is unreachable: it logs and returns false, so the delete is never broken.
        var store = Substitute.For<IMemoryIndexStore>();
        store.GetLatestMemoryIndexAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<MemoryIndexVersion?>(new IOException("locked")));
        using var failing = new MemoryIndexPruner(Substitute.For<IMemoryIndexSource>(), store, new FakeTimeProvider(), NullLogger<MemoryIndexPruner>.Instance);
        var service = new IndexMaintainingMemoryService(this.inner, () => failing);
        this.inner.DeleteAsync("m1", Arg.Any<CancellationToken>()).Returns(true);

        Assert.True(await service.DeleteAsync("m1"));
    }

    [Fact]
    public async Task DeletesAndTitleEdits_InvalidateTheRichPrompt_TagAndSourceEditsDoNot()
    {
        var generation = new RichPromptGeneration();
        var service = new IndexMaintainingMemoryService(this.inner, () => this.pruner, richPrompt: generation);
        this.inner.DeleteAsync("m1", Arg.Any<CancellationToken>()).Returns(true);
        this.inner.DeleteManyAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(2);
        this.Existing(Memory("Gym"));
        this.UpdateReturns(Memory("Other"));

        await service.DeleteAsync("m1");
        await service.DeleteManyAsync(["m1", "m2"]);
        await service.UpdateAsync("m1", null, "Other", null, null);
        await service.UpdateAsync("m1", null, null, ["tag"], ["msg:1"]);

        Assert.Equal(3, generation.Current);
    }

    [Fact]
    public async Task Update_ChangingOnlyTheRichPromptsStandInTitle_InvalidatesWithoutPruning()
    {
        // The index's stand-in is trimmed and 80 characters long; the rich prompt's (the replay's) cuts the untrimmed text at 60.
        var generation = new RichPromptGeneration();
        var service = new IndexMaintainingMemoryService(this.inner, () => this.pruner, richPrompt: generation);
        var text = new string('a', 70);
        this.Existing(Memory(null, text));
        this.UpdateReturns(Memory(null, "  " + text));

        await service.UpdateAsync("m1", "  " + text, null, null, null);

        Assert.Equal(1, generation.Current);
        await this.pruner.DidNotReceive().PruneAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ThePruner_IsResolvedLazily_OnlyWhenNeeded()
    {
        var resolved = 0;
        var lazy = new IndexMaintainingMemoryService(this.inner, () =>
        {
            resolved++;
            return this.pruner;
        });
        this.inner.GetAsync("m1", Arg.Any<CancellationToken>()).Returns(Memory("Gym"));

        await lazy.GetAsync("m1");
        Assert.Equal(0, resolved);

        this.inner.DeleteAsync("m1", Arg.Any<CancellationToken>()).Returns(true);
        await lazy.DeleteAsync("m1");
        Assert.Equal(1, resolved);
    }
}
