using Cortex.Contained.Agent.Host.MemoryIndex;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;

namespace Cortex.Contained.Agent.Host.Tests.MemoryIndex;

public sealed class IndexClearingMemoryServiceTests
{
    private readonly IMemoryService inner = Substitute.For<IMemoryService>();
    private readonly IMemoryIndexClearer index = Substitute.For<IMemoryIndexClearer>();
    private readonly IndexClearingMemoryService service;

    public IndexClearingMemoryServiceTests() => this.service = new IndexClearingMemoryService(this.inner, this.index);

    private static MemoryResult Memory(string? title, string content = "a note") => new() { MemoryId = "m1", Title = title, Content = content };

    private void Existing(MemoryResult memory) => this.inner.GetAsync("m1", Arg.Any<CancellationToken>()).Returns(memory);

    private void UpdateReturns(MemoryResult? memory) =>
        this.inner.UpdateAsync("m1", Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<List<string>?>(), Arg.Any<IReadOnlyList<string>?>(), Arg.Any<CancellationToken>()).Returns(memory);

    [Fact]
    public async Task Delete_Deleted_ClearsTheIndex()
    {
        this.inner.DeleteAsync("m1", Arg.Any<CancellationToken>()).Returns(true);

        Assert.True(await this.service.DeleteAsync("m1"));

        await this.index.Received(1).ClearAsync(MemoryIndexClearReasons.MemoryDelete, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_NotFound_DoesNotClear()
    {
        this.inner.DeleteAsync("m1", Arg.Any<CancellationToken>()).Returns(false);

        Assert.False(await this.service.DeleteAsync("m1"));

        await this.index.DidNotReceive().ClearAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Delete_Fails_DoesNotClear_AndTheErrorPropagates()
    {
        this.inner.DeleteAsync("m1", Arg.Any<CancellationToken>()).Returns(Task.FromException<bool>(new IOException("memory.db busy")));

        await Assert.ThrowsAsync<IOException>(() => this.service.DeleteAsync("m1"));

        await this.index.DidNotReceive().ClearAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(0, 0)]
    public async Task DeleteMany_ClearsOnlyWhenSomethingWasDeleted(int deleted, int clears)
    {
        this.inner.DeleteManyAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>()).Returns(deleted);

        Assert.Equal(deleted, await this.service.DeleteManyAsync(["m1", "m2"]));

        await this.index.Received(clears).ClearAsync(MemoryIndexClearReasons.MemoryDelete, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_SameTitle_DoesNotClear()
    {
        this.Existing(Memory("Gym programme", "old"));
        this.UpdateReturns(Memory("Gym programme", "new content"));

        await this.service.UpdateAsync("m1", "new content", "Gym programme", null, null);

        await this.index.DidNotReceive().ClearAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_ContentOfATitledMemory_DoesNotClear()
    {
        this.Existing(Memory("Gym programme", "old"));
        this.UpdateReturns(Memory("Gym programme", "new content"));

        await this.service.UpdateAsync("m1", "new content", null, null, null);

        await this.index.DidNotReceive().ClearAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_TitleChanged_ClearsTheIndex()
    {
        this.Existing(Memory("Gym programme"));
        this.UpdateReturns(Memory("Swimming programme"));

        await this.service.UpdateAsync("m1", null, "Swimming programme", null, null);

        await this.index.Received(1).ClearAsync(MemoryIndexClearReasons.MemoryEdit, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_ContentOfAnUntitledMemory_ChangesItsStandInTitle_AndClears()
    {
        this.Existing(Memory(null, "Trains at the gym on Monday"));
        this.UpdateReturns(Memory(null, "Swims on Tuesday"));

        await this.service.UpdateAsync("m1", "Swims on Tuesday", null, null, null);

        await this.index.Received(1).ClearAsync(MemoryIndexClearReasons.MemoryEdit, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_TagsOrSourcesOnly_DoesNotReadOrClear()
    {
        this.UpdateReturns(Memory("Gym"));

        await this.service.UpdateAsync("m1", null, null, ["tag"], ["msg:1"]);

        await this.inner.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await this.index.DidNotReceive().ClearAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_NotFound_DoesNotClear()
    {
        this.Existing(Memory("Gym"));
        this.UpdateReturns(null);

        Assert.Null(await this.service.UpdateAsync("m1", null, "Other", null, null));

        await this.index.DidNotReceive().ClearAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Update_FourArgumentOverload_AlsoChecksTheTitle()
    {
        this.Existing(Memory("Gym"));
        this.UpdateReturns(Memory("Other"));

        await this.service.UpdateAsync("m1", null, "Other", null);

        await this.index.Received(1).ClearAsync(MemoryIndexClearReasons.MemoryEdit, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Ingest_Get_Search_PassThroughUntouched()
    {
        this.inner.GetAsync("m1", Arg.Any<CancellationToken>()).Returns(Memory("Gym"));

        Assert.Equal("Gym", (await this.service.GetAsync("m1"))!.Title);

        await this.index.DidNotReceive().ClearAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
