using Cortex.Contained.Agent.Host.Consolidation;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class HooksStepTests : IDisposable
{
    private readonly FakeActivity activity = new();

    public void Dispose() => this.activity.Dispose();

    private StepContext Context() => new(
        1,
        new DateOnly(2026, 11, 29),
        null,
        LlmBudget.For(new ConsolidationOptions()),
        this.activity,
        ConsolidationTestKit.Clock(ConsolidationTestKit.Time(30, 4)),
        NightlyWindow.Manual(ConsolidationTestKit.Local(30, 4)));

    [Fact]
    public async Task EveryHook_RunsOnceWithTheTargetDate_AndCountsItsResult()
    {
        var dates = new List<DateOnly>();
        var step = new HooksStep(
            [
                new DelegateConsolidationHook("memory_compaction", (date, _) => { dates.Add(date); return Task.FromResult(3); }),
                new DelegateConsolidationHook("maintenance_runs_purged", (date, _) => { dates.Add(date); return Task.FromResult(0); }),
            ],
            NullLogger<HooksStep>.Instance);

        var result = await step.RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(StepStatus.Done, result.Status);
        Assert.Equal([new DateOnly(2026, 11, 29), new DateOnly(2026, 11, 29)], dates);
        Assert.Equal(3, result.Counts["memory_compaction"]);
        Assert.Equal(0, result.Counts["maintenance_runs_purged"]);
    }

    [Fact]
    public async Task FailingHook_IsCounted_AndTheOthersStillRun()
    {
        var ran = false;
        var step = new HooksStep(
            [
                new DelegateConsolidationHook("memory_compaction", (_, _) => throw new InvalidOperationException("boom")),
                new DelegateConsolidationHook("maintenance_runs_purged", (_, _) => { ran = true; return Task.FromResult(1); }),
            ],
            NullLogger<HooksStep>.Instance);

        var result = await step.RunAsync(this.Context(), CancellationToken.None);

        Assert.Equal(StepStatus.Done, result.Status);
        Assert.True(ran);
        Assert.Equal(1, result.Counts["memory_compaction_failed"]);
    }
}
