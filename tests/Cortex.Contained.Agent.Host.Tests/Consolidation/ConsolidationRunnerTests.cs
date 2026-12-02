using Cortex.Contained.Agent.Host.Consolidation;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Memory;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Consolidation;

public sealed class ConsolidationRunnerTests : IDisposable
{
    private static readonly DateOnly Target = new(2026, 11, 29);
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"runner-{Guid.NewGuid():N}");
    private readonly MaintenanceStore store;
    private readonly FakeTimeProvider time = ConsolidationTestKit.Time(30, 3, 30);
    private readonly FakeActivity activity = new();
    private readonly IEventLog log = Substitute.For<IEventLog>();
    private readonly List<string> eventTypes = [];
    private readonly ConsolidationOptions options = new();
    private readonly NightWindow window = NightlyWindow.For(new DateOnly(2026, 11, 30), ConsolidationTestKit.Paris, new TimeOnly(3, 30), new TimeOnly(6, 0));

    public ConsolidationRunnerTests()
    {
        this.store = new MaintenanceStore(this.dir);
        this.log.AppendAsync(Arg.Do<EventDraft>(d => this.eventTypes.Add(d.Type)), Arg.Any<CancellationToken>()).Returns("ev_1");
    }

    public void Dispose()
    {
        this.store.Dispose();
        this.activity.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    private ConsolidationRunner Runner(params IConsolidationStep[] steps) => new(
        steps,
        this.store,
        this.activity,
        ConsolidationTestKit.Clock(this.time),
        this.time,
        () => this.options,
        new ConsolidationEventRecorder(this.log, this.time, NullLogger<ConsolidationEventRecorder>.Instance),
        NullLogger<ConsolidationRunner>.Instance);

    [Fact]
    public async Task Verify_RunsAfterHygiene_AndBeforeDigests()
    {
        var order = new List<string>();
        ScriptedStep Recorded(string name) => new(name, (_, _) =>
        {
            order.Add(name);
            return StepResult.Done(ScriptedStep.NoCounts);
        });

        await this.Runner(Recorded(ConsolidationSteps.Digests), Recorded(ConsolidationSteps.Verify), Recorded(ConsolidationSteps.Hygiene))
            .RunAsync(this.window, CancellationToken.None);

        Assert.Equal([ConsolidationSteps.Hygiene, ConsolidationSteps.Verify, ConsolidationSteps.Digests], order);
    }

    [Fact]
    public async Task PausedSteps_AreSkippedAsDone_WithoutRunningOrCursor()
    {
        this.options.PausedSteps = "review|curate";
        var hooks = new ScriptedStep(ConsolidationSteps.Hooks);
        var review = new ScriptedStep(ConsolidationSteps.Review);
        var curate = new ScriptedStep(ConsolidationSteps.Curate);

        var outcome = await this.Runner(hooks, review, curate).RunAsync(this.window, CancellationToken.None);

        Assert.Equal(ConsolidationRunOutcome.Completed, outcome);
        Assert.Single(hooks.Calls);
        Assert.Empty(review.Calls);
        Assert.Empty(curate.Calls);
        var run = this.store.FindRun(ConsolidationRunner.TaskName, Target)!;
        var paused = this.store.ListSteps(run.Id).Where(s => s.Step is ConsolidationSteps.Review or ConsolidationSteps.Curate).ToList();
        Assert.Equal(2, paused.Count);
        Assert.All(paused, row =>
        {
            Assert.Equal(MaintenanceStatuses.Done, row.Status);
            Assert.Null(row.Cursor);
            Assert.Equal(0, row.LlmCalls);
            Assert.Equal("{\"paused\":1}", row.CountsJson);
        });
    }

    [Fact]
    public async Task PausedSkippableStep_IsMarkedSkippedThroughTheTargetDate_OthersAreNot()
    {
        this.options.PausedSteps = "review|curate";
        var review = new SkippableStep(ConsolidationSteps.Review);
        var curate = new ScriptedStep(ConsolidationSteps.Curate);
        var verify = new SkippableStep(ConsolidationSteps.Verify);

        await this.Runner(review, curate, verify).RunAsync(this.window, CancellationToken.None);

        Assert.Equal([Target], review.Skipped);
        Assert.Empty(verify.Skipped);
    }

    private sealed class SkippableStep(string name) : IConsolidationStep, ISkippableStep
    {
        public List<DateOnly> Skipped { get; } = [];

        public string Name => name;

        public void MarkSkippedThrough(DateOnly day) => this.Skipped.Add(day);

        public Task<StepResult> RunAsync(StepContext context, CancellationToken cancellationToken) =>
            Task.FromResult(StepResult.Done(ScriptedStep.NoCounts));
    }

    [Fact]
    public async Task EmptyPausedSteps_RunsEveryStep()
    {
        this.options.PausedSteps = string.Empty;
        var review = new ScriptedStep(ConsolidationSteps.Review);
        var curate = new ScriptedStep(ConsolidationSteps.Curate);

        await this.Runner(review, curate).RunAsync(this.window, CancellationToken.None);

        Assert.Single(review.Calls);
        Assert.Single(curate.Calls);
    }

    [Fact]
    public async Task HooksInPausedSteps_StillRuns()
    {
        this.options.PausedSteps = "hooks";
        var hooks = new ScriptedStep(ConsolidationSteps.Hooks);

        await this.Runner(hooks).RunAsync(this.window, CancellationToken.None);

        Assert.Single(hooks.Calls);
    }

    [Fact]
    public async Task AllStepsDone_CompletesTheRunInTheFixedOrder()
    {
        var order = new List<string>();
        var hygiene = new ScriptedStep(ConsolidationSteps.Hygiene, (_, _) => { order.Add(ConsolidationSteps.Hygiene); return StepResult.Done(ScriptedStep.NoCounts); });
        var hooks = new ScriptedStep(ConsolidationSteps.Hooks, (_, _) => { order.Add(ConsolidationSteps.Hooks); return StepResult.Done(ScriptedStep.NoCounts); });

        var outcome = await this.Runner(hygiene, hooks).RunAsync(this.window, CancellationToken.None);

        Assert.Equal(ConsolidationRunOutcome.Completed, outcome);
        Assert.Equal([ConsolidationSteps.Hooks, ConsolidationSteps.Hygiene], order);
        Assert.Equal(Target, hooks.Calls[0].TargetDate);
        Assert.Equal(Target, this.store.GetLastCompletedDate(ConsolidationRunner.TaskName));
        Assert.Equal(MaintenanceStatuses.Completed, this.store.FindRun(ConsolidationRunner.TaskName, Target)!.Status);
        Assert.Equal([EventTypes.ConsolidationRun], this.eventTypes);
    }

    [Fact]
    public async Task SameDateAgain_AfterCompletion_DoesNothing()
    {
        var hooks = new ScriptedStep(ConsolidationSteps.Hooks);
        var runner = this.Runner(hooks);
        await runner.RunAsync(this.window, CancellationToken.None);

        var outcome = await runner.RunAsync(this.window, CancellationToken.None);

        Assert.Equal(ConsolidationRunOutcome.AlreadyCompleted, outcome);
        Assert.Single(hooks.Calls);
    }

    [Fact]
    public async Task BusyUntilTheWindowEnds_IsSkippedBusy_AndNoStepRuns()
    {
        this.activity.Reason = BusyReason.RecentOwnerMessage;
        var hooks = new ScriptedStep(ConsolidationSteps.Hooks);
        var shortWindow = new NightWindow(ConsolidationTestKit.Local(30, 3, 30), ConsolidationTestKit.Local(30, 4, 5));

        var outcome = await ClockDriver.RunAsync(this.time, this.Runner(hooks).RunAsync(shortWindow, CancellationToken.None));

        Assert.Equal(ConsolidationRunOutcome.SkippedBusy, outcome);
        Assert.Empty(hooks.Calls);
        var run = this.store.FindRun(ConsolidationRunner.TaskName, Target)!;
        Assert.Equal(MaintenanceStatuses.SkippedBusy, run.Status);
        Assert.Equal(MaintenanceStatuses.SkippedBusy, Assert.Single(this.store.ListSteps(run.Id)).Status);
    }

    [Fact]
    public async Task BusyAtFirst_RunsAfterARecheck()
    {
        this.activity.Script.Enqueue(BusyReason.TurnInFlight);
        var hooks = new ScriptedStep(ConsolidationSteps.Hooks);

        var outcome = await ClockDriver.RunAsync(this.time, this.Runner(hooks).RunAsync(this.window, CancellationToken.None));

        Assert.Equal(ConsolidationRunOutcome.Completed, outcome);
        Assert.True(this.time.GetUtcNow() >= ConsolidationTestKit.Local(30, 3, 40));
    }

    [Fact]
    public async Task PausedStep_ResumesFromItsCursor()
    {
        var hygiene = new ScriptedStep(
            ConsolidationSteps.Hygiene,
            (_, call) => call == 1 ? StepResult.Paused("c1", ScriptedStep.NoCounts) : StepResult.Done(ScriptedStep.NoCounts));

        var outcome = await ClockDriver.RunAsync(this.time, this.Runner(hygiene).RunAsync(this.window, CancellationToken.None));

        Assert.Equal(ConsolidationRunOutcome.Completed, outcome);
        Assert.Equal(2, hygiene.Calls.Count);
        Assert.Null(hygiene.Calls[0].Cursor);
        Assert.Equal("c1", hygiene.Calls[1].Cursor);
    }

    [Fact]
    public async Task RestartMidRun_ResumesAtTheUnfinishedStep_WithItsBudgetUse()
    {
        var runId = this.store.RecordRunStart(ConsolidationRunner.TaskName, Target);
        this.store.UpsertStep(runId, ConsolidationSteps.Hooks, MaintenanceStatuses.Done, null, 0, null);
        this.store.UpsertStep(runId, ConsolidationSteps.Hygiene, MaintenanceStatuses.Running, "cur-7", 3, null);
        var hooks = new ScriptedStep(ConsolidationSteps.Hooks);
        var hygiene = new ScriptedStep(ConsolidationSteps.Hygiene);

        var outcome = await this.Runner(hooks, hygiene).RunAsync(this.window, CancellationToken.None);

        Assert.Equal(ConsolidationRunOutcome.Completed, outcome);
        Assert.Empty(hooks.Calls);
        var context = Assert.Single(hygiene.Calls);
        Assert.Equal("cur-7", context.Cursor);
        Assert.Equal(runId, context.RunId);
        Assert.Equal(3, context.Budget.Used(ConsolidationSteps.Hygiene));
    }

    [Fact]
    public async Task UnfinishedStep_CarriesItsCursorToTheNextNight()
    {
        var previous = this.store.RecordRunStart(ConsolidationRunner.TaskName, Target.AddDays(-1));
        this.store.UpsertStep(previous, ConsolidationSteps.Hooks, MaintenanceStatuses.Done, null, 0, null);
        this.store.UpsertStep(previous, ConsolidationSteps.Hygiene, MaintenanceStatuses.BudgetExhausted, "x", 25, null);
        this.store.SetRunStatus(previous, MaintenanceStatuses.Partial, finished: true);
        var hooks = new ScriptedStep(ConsolidationSteps.Hooks);
        var hygiene = new ScriptedStep(ConsolidationSteps.Hygiene);

        await this.Runner(hooks, hygiene).RunAsync(this.window, CancellationToken.None);

        Assert.Null(Assert.Single(hooks.Calls).Cursor);
        var context = Assert.Single(hygiene.Calls);
        Assert.Equal("x", context.Cursor);
        Assert.Equal(0, context.Budget.Used(ConsolidationSteps.Hygiene));
    }

    [Fact]
    public async Task FailingStep_IsRecorded_AndLaterStepsStillRun()
    {
        var hygiene = new ScriptedStep(ConsolidationSteps.Hygiene, (_, _) => throw new InvalidOperationException("boom"));
        var digests = new ScriptedStep(ConsolidationSteps.Digests);

        var outcome = await this.Runner(hygiene, digests).RunAsync(this.window, CancellationToken.None);

        Assert.Equal(ConsolidationRunOutcome.Partial, outcome);
        Assert.Single(digests.Calls);
        var run = this.store.FindRun(ConsolidationRunner.TaskName, Target)!;
        Assert.Equal(MaintenanceStatuses.Partial, run.Status);
        Assert.Equal(MaintenanceStatuses.Failed, this.store.ListSteps(run.Id).Single(s => s.Step == ConsolidationSteps.Hygiene).Status);
        Assert.Null(this.store.GetLastCompletedDate(ConsolidationRunner.TaskName));
    }

    [Fact]
    public async Task BudgetExhaustedStep_MakesThePartialRunKeepItsCursor()
    {
        var hygiene = new ScriptedStep(ConsolidationSteps.Hygiene, (_, _) => StepResult.Exhausted("recent|9|m9|2", new Dictionary<string, int> { ["clusters"] = 4 }));

        var outcome = await this.Runner(hygiene).RunAsync(this.window, CancellationToken.None);

        Assert.Equal(ConsolidationRunOutcome.Partial, outcome);
        var step = this.store.GetLatestStep(ConsolidationSteps.Hygiene)!;
        Assert.Equal(MaintenanceStatuses.BudgetExhausted, step.Status);
        Assert.Equal("recent|9|m9|2", step.Cursor);
        Assert.Equal("{\"clusters\":4}", step.CountsJson);
    }
}
