using System.Text.Json;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Evaluation;
using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using static Cortex.Contained.Agent.Host.Tests.Evaluation.Replay.ReplayFixtures;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayEvaluationApiTests : IDisposable
{
    private const string Dm = "discord-dm";
    private const string Comparison = "S1-vs-S0@claude-opus-5.5";
    private readonly string dir = Path.Combine(Path.GetTempPath(), "replay-api-" + Guid.NewGuid().ToString("N"));
    private readonly ReplayRunStore store;
    private readonly EvaluationJobService jobs;
    private readonly ReplayMessage[] messages = [Owner(1, Dm, T0, "hi"), Emma(2, Dm, T0.AddSeconds(5), "hello"), Owner(3, Dm, T0.AddMinutes(10), "zq question"), Emma(4, Dm, T0.AddMinutes(10).AddSeconds(5), "zq answer")];
    private int jobRuns;

    public ReplayEvaluationApiTests()
    {
        this.store = new ReplayRunStore(this.dir, () => EvalProtection.Plaintext);
        this.jobs = new EvaluationJobService(
            new Dictionary<string, EvaluationCommand>(StringComparer.Ordinal)
            {
                [ReplayEvaluationApi.Tool] = (_, _) =>
                {
                    Interlocked.Increment(ref this.jobRuns);
                    return Task.FromResult(0);
                },
            },
            () => EvalProtection.Plaintext,
            TimeProvider.System,
            NullLogger<EvaluationJobService>.Instance);
    }

    public void Dispose()
    {
        this.jobs.Dispose();
        if (Directory.Exists(this.dir))
        {
            Directory.Delete(this.dir, recursive: true);
        }
    }

    private ReplayEvaluationApi Api() => this.ApiWith(this.jobs);

    private ReplayEvaluationApi ApiWith(EvaluationJobService service, Func<ReplayOptions>? options = null, ReplayMessage[]? messages = null)
    {
        var models = Substitute.For<IModelProvider>();
        models.DefaultModel.Returns("claude-opus-5.5");
        models.MemoryModel.Returns("fast-model");
        models.ContextWindow.Returns(200_000);
        var corpus = new ReplayCorpusReader(Store(messages ?? this.messages));
        return new ReplayEvaluationApi(
            this.store,
            service,
            corpus,
            new ReplaySessionFinder(corpus, (_, _, _, _) => Task.FromResult<IReadOnlyList<ReplayTopicHit>>([]), TimeSpan.FromMinutes(60)),
            options ?? (() => new ReplayOptions { Models = ["claude-opus-5.5"] }),
            models,
            TimeZoneInfo.Utc,
            new FakeTimeProvider(T0.AddDays(1)),
            NullLogger<ReplayEvaluationApi>.Instance);
    }

    private static async Task<ReplayEvaluationDto> ConfirmAsync(ReplayEvaluationApi api)
    {
        var found = await api.FindAsync(new ReplayFindRequestDto { Queries = [new ReplaySessionQueryDto("ai-topics", Dm, T0.AddHours(-1), T0.AddHours(1), null)] }, CancellationToken.None);
        var result = await api.ControlAsync(new ReplayCommandDto { Action = ReplayActions.Confirm, SessionIds = [found.Candidates.Single().Id], BudgetUsd = 40 }, CancellationToken.None);
        Assert.True(result.Ok, result.Error);
        return result.Run;
    }

    private void Judged()
    {
        ReplayGeneration Generation(string configuration, string text) => new("p0000", configuration, "claude-opus-5.5", configuration.Split('@')[0], text, [], 1, 0, 0, 1, 1, 1, 0, false, null, null, null);
        this.store.Write(ReplayKinds.Generations, ReplayKeys.Generation("p0000", "S1@claude-opus-5.5"), Generation("S1@claude-opus-5.5", "challenger text"));
        this.store.Write(ReplayKinds.Generations, ReplayKeys.Generation("p0000", "S0@claude-opus-5.5"), Generation("S0@claude-opus-5.5", "baseline text"));
        this.store.Write(ReplayKinds.Judgements, ReplayKeys.Verdict(Comparison, "p0000"), new ReplayPairVerdict(Comparison, "p0000", "S1@claude-opus-5.5", "S0@claude-opus-5.5", ReplayOutcomes.Challenger, new Dictionary<string, string>(), "because", null, null));
        this.store.Write(ReplayKinds.Calibration, "items", new List<ReplayCalibrationItem> { new(0, Comparison, "p0000", true, ReplayOutcomes.Challenger, null) });
        var state = this.store.ReadState()!;
        state.Status = ReplayRunStatuses.Completed;
        this.store.WriteState(state);
    }

    [Fact]
    public async Task FindThenConfirm_BuildsPointsAndAnEstimate_WithoutText()
    {
        var run = await ConfirmAsync(this.Api());

        Assert.Equal((ReplayRunStatuses.Confirmed, 2, 40d), (run.Status, run.Points, run.BudgetUsd));
        Assert.Equal(8, run.Estimate!.Generations);
        Assert.True(run.Estimate.Usd > 0);
        Assert.Equal(["p0000", "p0001"], run.PointIds);
        var json = JsonSerializer.Serialize(run);
        Assert.DoesNotContain("hello", json, StringComparison.Ordinal);
        Assert.DoesNotContain("zq", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Find_DiscordVoiceDefault_IsAnAliasOfTheStoredDiscordVoiceKey()
    {
        ReplayMessage[] voice = [Owner(1, "discord-voice", T0, "set done"), Emma(2, "discord-voice", T0.AddSeconds(5), "rest 90 s")];
        var api = this.ApiWith(this.jobs, messages: voice);

        var found = await api.FindAsync(new ReplayFindRequestDto { Queries = [new ReplaySessionQueryDto("gym", "discord-voice-default", T0.AddHours(-1), T0.AddHours(1), null)] }, CancellationToken.None);

        var session = Assert.Single(found.Candidates);
        Assert.Equal(("discord-voice", "discord-voice"), (session.ConversationId, session.ChannelId));
    }

    [Fact]
    public void Construction_NeverReadsTheOptions_AndInvalidOnesNeverBreakTheReadOnlyCalls()
    {
        var reads = 0;
        var invalid = new ReplayOptions { Models = ["claude-opus-5.5", "claude-opus-5.5"], PrivateChannels = ["discord-guild"], WorkingMemoryImplementation = "bogus", S2MaxThreads = 1 };
        var api = this.ApiWith(this.jobs, () =>
        {
            reads++;
            return invalid;
        });

        Assert.Equal(0, reads);
        var status = api.Status();
        Assert.NotNull(status.Message);
        Assert.Contains("Evaluation:Replay", status.Message, StringComparison.Ordinal);
        Assert.False(api.Pair(new ReplayPairRequestDto { Index = 0 }).Exists);
    }

    [Fact]
    public async Task InvalidOptions_EveryReplayActionRefusesWithTheValidationError_FindDoesNotThrow()
    {
        var api = this.ApiWith(this.jobs, () => new ReplayOptions { WorkingMemoryImplementation = "bogus" });

        var found = await api.FindAsync(new ReplayFindRequestDto { Queries = [new ReplaySessionQueryDto("ai-topics", Dm, T0.AddHours(-1), T0.AddHours(1), null)] }, CancellationToken.None);
        Assert.Contains("WorkingMemoryImplementation", found.Message, StringComparison.Ordinal);
        Assert.Empty(found.Candidates);

        foreach (var action in new[] { ReplayActions.Confirm, ReplayActions.Start, ReplayActions.Resume, ReplayActions.Simulate, ReplayActions.SubmitCalibration })
        {
            var result = await api.ControlAsync(new ReplayCommandDto { Action = action }, CancellationToken.None);
            Assert.False(result.Ok);
            Assert.Contains("WorkingMemoryImplementation", result.Error, StringComparison.Ordinal);
        }

        Assert.Equal(0, this.jobRuns);
    }

    [Fact]
    public async Task Confirm_RecordsTheWorkingMemoryImplementation()
    {
        await ConfirmAsync(this.Api());

        Assert.Equal(ReplayWorkingMemoryImplementations.Real, this.store.ReadState()!.WorkingMemoryImplementation);
    }

    [Fact]
    public async Task Start_BeforeConfirm_IsRefused_AfterConfirm_StartsTheJob()
    {
        var api = this.Api();
        Assert.False((await api.ControlAsync(new ReplayCommandDto { Action = ReplayActions.Start }, CancellationToken.None)).Ok);

        await ConfirmAsync(api);
        var started = await api.ControlAsync(new ReplayCommandDto { Action = ReplayActions.Start }, CancellationToken.None);
        await this.jobs.WhenIdleAsync();

        Assert.True(started.Ok, started.Error);
        Assert.Equal(1, this.jobRuns);
    }

    [Fact]
    public async Task CalibrationPair_IsBlindUntilSubmitted_ThenShowsTheJudge()
    {
        var api = this.Api();
        await ConfirmAsync(api);
        this.Judged();

        var pair = api.Pair(new ReplayPairRequestDto { Index = 0 });
        Assert.Equal(("challenger text", "baseline text"), (pair.A!.Text, pair.B!.Text));
        Assert.Null(pair.A.Label);
        Assert.Null(pair.JudgeChoice);
        Assert.False(api.Pair(new ReplayPairRequestDto { ComparisonId = Comparison, PointId = "p0000" }).Exists);

        Assert.Equal(1, api.Choose(new ReplayChoiceDto(0, "A")).Calibration.Chosen);
        Assert.True((await api.ControlAsync(new ReplayCommandDto { Action = ReplayActions.SubmitCalibration }, CancellationToken.None)).Ok);

        Assert.Equal(("A", "A"), (api.Pair(new ReplayPairRequestDto { Index = 0 }).OwnerChoice, api.Pair(new ReplayPairRequestDto { Index = 0 }).JudgeChoice));
        var opened = api.Pair(new ReplayPairRequestDto { ComparisonId = Comparison, PointId = "p0000" });
        Assert.Equal(("S1@claude-opus-5.5", ReplayOutcomes.Challenger), (opened.A!.Label, opened.JudgeChoice));
        Assert.Equal(1, this.store.Read<ReplayReport>(ReplayKinds.Report, "report")!.Calibration!.Agreed);
        Assert.Throws<InvalidOperationException>(() => api.Choose(new ReplayChoiceDto(0, "B")));
    }

    [Fact]
    public async Task Simulate_TakesConfirmedSessionsAndANewBudget_TranscriptsWaitForTheCalibration()
    {
        var api = this.Api();
        var sessionId = (await ConfirmAsync(api)).Selected.Single();
        this.Judged();

        var started = await api.ControlAsync(new ReplayCommandDto { Action = ReplayActions.Simulate, SessionIds = [sessionId, "unknown"], BudgetUsd = 150 }, CancellationToken.None);
        await this.jobs.WhenIdleAsync();

        Assert.True(started.Ok, started.Error);
        Assert.Equal(1, this.jobRuns);
        Assert.Equal((ReplayRunStatuses.Completed, 150d), (this.store.ReadState()!.Status, this.store.ReadState()!.BudgetUsd));
        const string Configuration = "S1@claude-opus-5.5";
        this.store.Write(
            ReplayKinds.Simulations,
            ReplayKeys.Simulation(sessionId, Configuration),
            new ReplaySimulation(sessionId, Configuration, [new ReplaySimulatedTurn("hi", "hello", [new ReplayToolCall("timer_start", "{}")], 1)], ReplaySimulationStops.OwnerDone, 0.01));
        var request = new ReplaySimulationRequestDto(sessionId, Configuration);
        Assert.False(api.Simulation(request).Exists);

        api.Choose(new ReplayChoiceDto(0, "A"));
        Assert.True((await api.ControlAsync(new ReplayCommandDto { Action = ReplayActions.SubmitCalibration }, CancellationToken.None)).Ok);

        var turn = api.Simulation(request).Turns.Single();
        Assert.Equal(("hi", "hello", "timer_start {}"), (turn.OwnerMessage, turn.Reply, turn.ToolCalls.Single()));
        Assert.Single(this.store.Read<ReplayReport>(ReplayKinds.Report, "report")!.Simulations!);
    }

    [Fact]
    public async Task Simulate_FromCompleted_ReportsRunningWhileTheJobRuns()
    {
        var gate = new TaskCompletionSource();
        using var blocking = new EvaluationJobService(
            new Dictionary<string, EvaluationCommand>(StringComparer.Ordinal) { [ReplayEvaluationApi.Tool] = async (_, _) => { await gate.Task; return 0; } },
            () => EvalProtection.Plaintext,
            TimeProvider.System,
            NullLogger<EvaluationJobService>.Instance);
        var api = ApiWith(blocking);
        var sessionId = (await ConfirmAsync(api)).Selected.Single();
        this.Judged();

        var started = await api.ControlAsync(new ReplayCommandDto { Action = ReplayActions.Simulate, SessionIds = [sessionId] }, CancellationToken.None);

        Assert.True(started.Ok, started.Error);
        Assert.Equal(ReplayRunStatuses.Running, started.Run.Status);
        Assert.Equal(ReplayRunStatuses.Running, api.Status().Status);
        gate.SetResult();
        await blocking.WhenIdleAsync();
        Assert.Equal(ReplayRunStatuses.Completed, api.Status().Status);
    }

    [Fact]
    public async Task OrphanedSimulation_IsCompleted_NotStopped_AndStillSimulatableAndSubmittable()
    {
        var api = this.Api();
        var sessionId = (await ConfirmAsync(api)).Selected.Single();
        this.Judged();
        var state = this.store.ReadState()!;
        state.Status = ReplayRunStatuses.Running;
        state.LastCommand = "simulate";
        this.store.WriteState(state);

        var status = api.Status();

        Assert.Equal(ReplayRunStatuses.Completed, status.Status);
        Assert.Contains("simulation", status.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Resume", status.Message, StringComparison.Ordinal);
        api.Choose(new ReplayChoiceDto(0, "A"));
        Assert.True((await api.ControlAsync(new ReplayCommandDto { Action = ReplayActions.SubmitCalibration }, CancellationToken.None)).Ok);
        var again = await api.ControlAsync(new ReplayCommandDto { Action = ReplayActions.Simulate, SessionIds = [sessionId] }, CancellationToken.None);
        await this.jobs.WhenIdleAsync();
        Assert.True(again.Ok, again.Error);
        Assert.Equal(1, this.jobRuns);
    }

    [Fact]
    public async Task OrphanedRun_StillReportsStopped()
    {
        var api = this.Api();
        await ConfirmAsync(api);
        var state = this.store.ReadState()!;
        state.Status = ReplayRunStatuses.Running;
        state.LastCommand = "run";
        this.store.WriteState(state);

        Assert.Equal(ReplayRunStatuses.Stopped, api.Status().Status);
    }

    [Fact]
    public async Task Start_DoesNotPersistRunning_TheRunnerSetsItWhenItAcceptsTheRun()
    {
        var api = this.Api();
        await ConfirmAsync(api);

        var started = await api.ControlAsync(new ReplayCommandDto { Action = ReplayActions.Start, BudgetUsd = 55 }, CancellationToken.None);
        await this.jobs.WhenIdleAsync();

        Assert.True(started.Ok, started.Error);
        var state = this.store.ReadState()!;
        Assert.Equal((ReplayRunStatuses.Confirmed, 55d), (state.Status, state.BudgetUsd));
    }

    [Fact]
    public async Task Start_WhileTheJobRuns_ReportsRunning()
    {
        var gate = new TaskCompletionSource();
        using var blocking = new EvaluationJobService(
            new Dictionary<string, EvaluationCommand>(StringComparer.Ordinal) { [ReplayEvaluationApi.Tool] = async (_, _) => { await gate.Task; return 0; } },
            () => EvalProtection.Plaintext,
            TimeProvider.System,
            NullLogger<EvaluationJobService>.Instance);
        var api = ApiWith(blocking);
        await ConfirmAsync(api);

        await api.ControlAsync(new ReplayCommandDto { Action = ReplayActions.Start }, CancellationToken.None);

        Assert.Equal(ReplayRunStatuses.Running, api.Status().Status);
        gate.SetResult();
        await blocking.WhenIdleAsync();
    }

    [Fact]
    public async Task OpenByKey_AnyComparisonOfACalibrationPoint_IsRefusedUntilSubmitted()
    {
        var api = this.Api();
        await ConfirmAsync(api);
        this.Judged();
        const string Other = "S2-vs-S0@claude-opus-5.5";
        this.store.Write(ReplayKinds.Generations, ReplayKeys.Generation("p0000", "S2@claude-opus-5.5"), new ReplayGeneration("p0000", "S2@claude-opus-5.5", "claude-opus-5.5", "S2", "other challenger", [], 1, 0, 0, 1, 1, 1, 0, false, null, null, null));
        this.store.Write(ReplayKinds.Judgements, ReplayKeys.Verdict(Other, "p0000"), new ReplayPairVerdict(Other, "p0000", "S2@claude-opus-5.5", "S0@claude-opus-5.5", ReplayOutcomes.Baseline, new Dictionary<string, string>(), "x", null, null));

        var blocked = api.Pair(new ReplayPairRequestDto { ComparisonId = Other, PointId = "p0000" });
        Assert.False(blocked.Exists);
        Assert.Null(blocked.A);

        api.Choose(new ReplayChoiceDto(0, "A"));
        await api.ControlAsync(new ReplayCommandDto { Action = ReplayActions.SubmitCalibration }, CancellationToken.None);
        Assert.True(api.Pair(new ReplayPairRequestDto { ComparisonId = Other, PointId = "p0000" }).Exists);
    }

    [Fact]
    public async Task Choose_UnknownChoice_IsRejected()
    {
        var api = this.Api();
        await ConfirmAsync(api);
        this.Judged();

        Assert.Throws<ArgumentOutOfRangeException>(() => api.Choose(new ReplayChoiceDto(0, "C")));
    }

    [Fact]
    public async Task Status_CarriesTheMemoriesOnlyCountedAndNothingElseFromTheData()
    {
        var api = this.Api();
        await ConfirmAsync(api);
        var state = this.store.ReadState()!;
        state.KnowledgeLaterTouched = 3;
        this.store.WriteState(state);

        Assert.Equal(3, api.Status().KnowledgeLaterTouched);
    }
}
