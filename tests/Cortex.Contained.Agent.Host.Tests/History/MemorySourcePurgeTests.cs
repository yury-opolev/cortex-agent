using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Memory;
using MemoryMcp.Core.Models;
using MemoryMcp.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.History;

/// <summary>
/// D3 with memory sources: all recorded sources purged → dependent; some purged → not dependent and the purged
/// references are pruned; no recorded sources → the time-window rule.
/// </summary>
public sealed class MemorySourcePurgeTests : IAsyncDisposable, IAsyncLifetime
{
    private static readonly DateTimeOffset T0 = HistoryHarness.T0;

    private readonly HistoryHarness h = new();
    private readonly IMemoryCreationTimes times = Substitute.For<IMemoryCreationTimes>();
    private readonly IMemoryManagementService management = Substitute.For<IMemoryManagementService>();
    private readonly IMemoryService memoryService = Substitute.For<IMemoryService>();
    private readonly Dictionary<string, List<string>> sources = new(StringComparer.Ordinal);
    private readonly List<MemoryCreationTime> memories = [];
    private readonly MemoryQuarantine quarantine;
    private readonly HistoryPurgeService purge;
    private readonly MemoryConsolidationService consolidation;

    public MemorySourcePurgeTests()
    {
        this.times.ListCreationTimesAsync(Arg.Any<CancellationToken>()).Returns(_ => this.memories.ToList());
        this.memoryService.FindWithAnySourceAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => this.sources.Where(kv => kv.Value.Any(call.Arg<IReadOnlyCollection<string>>().Contains)).Select(kv => kv.Key).ToList());
        this.memoryService.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new MemoryResult { MemoryId = call.Arg<string>(), Content = "invented", Sources = this.sources[call.Arg<string>()] });
        var clock = new FakeTimeProvider(T0.AddDays(30));
        this.quarantine = new MemoryQuarantine(this.h.Store, this.times, clock, this.memoryService);
        this.consolidation = new MemoryConsolidationService(Substitute.For<Contracts.Llm.ILlmClient>(), this.memoryService, NullLogger<MemoryConsolidationService>.Instance);
        this.purge = new HistoryPurgeService(
            this.h.Store, this.h.Gate, this.h.Projector,
            [
                new MessagesWalErasureStep(this.h.Store),
                new MemorySourcePruneStep(this.times, this.h.Store, this.memoryService, NullLogger<MemorySourcePruneStep>.Instance),
                new DependentMemoryErasureStep(this.quarantine, this.management),
            ],
            this.h.Monitor, clock, NullLogger<HistoryPurgeService>.Instance, this.quarantine);
    }

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        this.consolidation.Dispose();
        this.quarantine.Dispose();
        await this.h.DisposeAsync();
    }

    [Fact]
    public async Task Purge_AllRecordedSourcesInside_MemoryIsDependentWhateverItsCreationTime()
    {
        var inside = await this.h.SayAsync("invented a", 0, channel: "x");
        var alsoInside = await this.h.SayAsync("invented b", 5, channel: "x");
        this.Memory("all-in", T0.AddDays(20), MemorySources.Message(inside), MemorySources.Message(alsoInside), "owner-edit:2026-05-10");

        var preview = await this.purge.PreviewAsync(new HistoryPurgeScope("x", null), CancellationToken.None);
        var result = await this.purge.PurgeAsync(new HistoryPurgeScope("x", null), null, CancellationToken.None);

        Assert.Equal(1, preview.DependentMemories);
        Assert.Equal(1, result.QuarantinedMemories);
        Assert.Contains("all-in", await this.quarantine.GetQuarantinedIdsAsync(CancellationToken.None));
        await this.memoryService.DidNotReceiveWithAnyArgs().RemoveSourcesAsync(default!, default!, default);
    }

    [Fact]
    public async Task Purge_SomeRecordedSourcesInside_NotDependentAndPurgedReferencesPruned()
    {
        var inside = await this.h.SayAsync("invented a", 0, channel: "x");
        var outside = await this.h.SayAsync("invented b", 1, channel: "y");
        this.Memory("mixed", T0.AddMinutes(30), MemorySources.Message(inside), MemorySources.Message(outside), "inferred:msg:777");

        var preview = await this.purge.PreviewAsync(new HistoryPurgeScope("x", null), CancellationToken.None);
        var result = await this.purge.PurgeAsync(new HistoryPurgeScope("x", null), null, CancellationToken.None);

        Assert.Equal(0, preview.DependentMemories);
        Assert.Equal(0, result.QuarantinedMemories);
        Assert.DoesNotContain("mixed", await this.quarantine.GetQuarantinedIdsAsync(CancellationToken.None));
        await this.memoryService.Received(1).RemoveSourcesAsync(
            "mixed",
            Arg.Is<IReadOnlyCollection<string>>(s => s.Contains(MemorySources.Message(inside)) && s.Contains("inferred:msg:777") && !s.Contains(MemorySources.Message(outside))),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Purge_NoRecordedSources_KeepsTheTimeWindowRule()
    {
        await this.h.SayAsync("invented a", 0, channel: "x");
        this.Memory("unknown-in-window", T0.AddHours(2));
        this.Memory("inferred-in-window", T0.AddHours(3), "inferred:msg:1", "owner-edit:2026-05-04");
        this.Memory("unknown-later", T0.AddDays(10));

        var result = await this.purge.PurgeAsync(new HistoryPurgeScope("x", null), null, CancellationToken.None);

        var quarantined = await this.quarantine.GetQuarantinedIdsAsync(CancellationToken.None);
        Assert.Equal(2, result.QuarantinedMemories);
        Assert.Contains("unknown-in-window", quarantined);
        Assert.Contains("inferred-in-window", quarantined);
        Assert.DoesNotContain("unknown-later", quarantined);
    }

    [Fact]
    public async Task Purge_RecordedSourcesOutsideButCreatedInWindow_NotDependent()
    {
        await this.h.SayAsync("invented a", 0, channel: "x");
        var elsewhere = await this.h.SayAsync("invented b", 1, channel: "y");
        this.Memory("from-elsewhere", T0.AddHours(1), MemorySources.Message(elsewhere));

        var result = await this.purge.PurgeAsync(new HistoryPurgeScope("x", null), null, CancellationToken.None);

        Assert.Equal(0, result.QuarantinedMemories);
        Assert.Empty(await this.quarantine.GetQuarantinedIdsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Purge_ConsolidationLockHeld_PruneStepDoesNotWaitForIt()
    {
        var inside = await this.h.SayAsync("invented a", 0, channel: "x");
        var outside = await this.h.SayAsync("invented b", 1, channel: "y");
        this.Memory("mixed", T0.AddMinutes(30), MemorySources.Message(inside), MemorySources.Message(outside));
        await this.consolidation.AcquireConsolidationLockAsync(CancellationToken.None);
        try
        {
            var result = await this.purge.PurgeAsync(new HistoryPurgeScope("x", null), null, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(10));

            Assert.True(result.ErasureComplete);
            await this.memoryService.Received(1).RemoveSourcesAsync("mixed", Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            this.consolidation.ReleaseConsolidationLock();
        }
    }

    [Fact]
    public async Task Purge_MissingInferredReference_IsStripped()
    {
        var inside = await this.h.SayAsync("invented a", 0, channel: "x");
        this.Memory("inferred-only", T0.AddDays(5), MemorySources.Inferred(inside), "owner-edit:2026-05-09");

        await this.purge.PurgeAsync(new HistoryPurgeScope("x", null), null, CancellationToken.None);

        await this.memoryService.Received(1).RemoveSourcesAsync(
            "inferred-only", Arg.Is<IReadOnlyCollection<string>>(s => s.Contains(MemorySources.Inferred(inside))), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Purge_DependentKeptEarlier_ReferencesToDeletedRowsStripped()
    {
        var inside = await this.h.SayAsync("invented a", 0, channel: "x");
        this.Memory("kept-all-in", T0.AddDays(5), MemorySources.Message(inside));
        await this.h.Store.RecordKeptMemoryAsync("kept-all-in", T0, CancellationToken.None);

        await this.purge.PurgeAsync(new HistoryPurgeScope("x", null), null, CancellationToken.None);

        await this.memoryService.Received(1).RemoveSourcesAsync(
            "kept-all-in", Arg.Is<IReadOnlyCollection<string>>(s => s.Contains(MemorySources.Message(inside))), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Keep_FullyDependentMemory_StripsItsReferencesToDeletedRows()
    {
        var inside = await this.h.SayAsync("invented a", 0, channel: "x");
        this.Memory("all-in", T0.AddDays(5), MemorySources.Message(inside));
        await this.purge.PurgeAsync(new HistoryPurgeScope("x", null), null, CancellationToken.None);
        await this.memoryService.DidNotReceiveWithAnyArgs().RemoveSourcesAsync(default!, default!, default);

        await this.quarantine.KeepAsync("all-in", CancellationToken.None);

        await this.memoryService.Received(1).RemoveSourcesAsync(
            "all-in", Arg.Is<IReadOnlyCollection<string>>(s => s.Contains(MemorySources.Message(inside))), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Purge_DeleteChosen_ErasesSourceDependents()
    {
        var inside = await this.h.SayAsync("invented a", 0, channel: "x");
        this.Memory("all-in", T0.AddDays(20), MemorySources.Message(inside));

        var result = await this.purge.PurgeAsync(new HistoryPurgeScope("x", null), null, CancellationToken.None, dependentMemories: DependentMemoryAction.Delete);

        Assert.Equal(1, result.DeletedMemories);
        await this.management.Received(1).DeleteManyAsync(
            Arg.Is<IReadOnlyCollection<string>>(ids => ids.Single() == "all-in"), Arg.Any<CancellationToken>());
    }

    private void Memory(string id, DateTimeOffset createdAt, params string[] refs)
    {
        this.sources[id] = [.. refs];
        this.memories.Add(new MemoryCreationTime(id, createdAt, refs));
    }
}
