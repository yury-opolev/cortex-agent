using System.Globalization;
using System.Text.Json;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>
/// What the hub exposes (<see cref="IReplayEvaluationHub"/>): find and confirm sessions (points and estimate are built
/// here), start/resume/cancel/simulate the <c>replay-eval</c> job, the owner's calibration and opening any pair. The
/// status carries ids, counts and money only; pairs carry decrypted text for the signed-in owner and are never logged.
/// </summary>
public sealed partial class ReplayEvaluationApi
{
    public const string Tool = "replay-eval";

    /// <summary>Sessions a closed-loop simulation can take at once.</summary>
    public const int MaxSimulatedSessions = 3;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ReplayRunStore store;
    private readonly EvaluationJobService jobs;
    private readonly ReplayCorpusReader corpus;
    private readonly ReplaySessionFinder finder;
    private readonly Func<ReplayOptions> options;
    private readonly IModelProvider liveModel;
    private readonly TimeZoneInfo zone;
    private readonly TimeProvider time;
    private readonly ILogger<ReplayEvaluationApi> logger;

    public ReplayEvaluationApi(
        ReplayRunStore store,
        EvaluationJobService jobs,
        ReplayCorpusReader corpus,
        ReplaySessionFinder finder,
        Func<ReplayOptions> options,
        IModelProvider liveModel,
        TimeZoneInfo zone,
        TimeProvider time,
        ILogger<ReplayEvaluationApi> logger)
    {
        this.store = store;
        this.jobs = jobs;
        this.corpus = corpus;
        this.finder = finder;
        this.options = options;
        this.liveModel = liveModel;
        this.zone = zone;
        this.time = time;
        this.logger = logger;
    }

    public ReplayEvaluationDto Status()
    {
        var state = this.store.ReadState() ?? new ReplayRunState();
        var options = this.options();
        var invalid = options.Validate();
        var job = this.jobs.List().FirstOrDefault(j => j.Tool == Tool);
        var items = this.Calibration();
        var report = this.store.Read<ReplayReport>(ReplayKinds.Report, "report");
        var jobRunning = job?.State == EvaluationJobStates.Running;
        var orphaned = state.Status == ReplayRunStatuses.Running && !jobRunning;
        var orphanedSimulation = orphaned && state.LastCommand == "simulate";
        var status = orphanedSimulation ? ReplayRunStatuses.Completed
            : orphaned ? ReplayRunStatuses.Stopped
            : jobRunning && state.Status is ReplayRunStatuses.Confirmed or ReplayRunStatuses.Stopped or ReplayRunStatuses.Cancelled or ReplayRunStatuses.Completed ? ReplayRunStatuses.Running
            : state.Status;
        return new ReplayEvaluationDto
        {
            Status = status,
            RunId = state.RunId.Length == 0 ? null : state.RunId,
            Phase = state.Phase,
            Message = invalid ?? (orphanedSimulation ? "The simulation is not running any more (agent restart?); simulate again to finish it. Finished simulations are kept."
                : orphaned ? "The run is not running any more (agent restart?); Resume continues where it stopped."
                : state.Message),
            JobState = job?.State,
            Candidates = [.. (this.store.Read<List<ReplaySession>>(ReplayKinds.Sessions, "candidates") ?? []).Select(s => new ReplaySessionDto(s.Id, s.Type, s.ConversationId, s.ChannelId, s.From, s.To, s.OwnerMessages, s.Messages))],
            Selected = state.SessionIds,
            Estimate = state.Estimate is { } e ? new ReplayEstimateDto(e.Points, e.Generations, e.JudgeCalls, e.HygieneCalls, e.WorkingMemoryCalls, e.DigestCalls, e.Usd) : null,
            BudgetUsd = state.BudgetUsd > 0 ? state.BudgetUsd : options.BudgetUsd,
            SpentUsd = state.SpentUsd,
            Points = state.Points,
            Generated = state.Generated,
            HygieneChecked = state.HygieneChecked,
            Judged = state.Judged,
            KnowledgeLaterTouched = state.KnowledgeLaterTouched,
            Models = invalid is null ? [.. options.EffectiveModels] : [],
            JudgeModel = options.JudgeModel,
            Configurations = invalid is null ? [.. ReplayMatrix.Configurations(options).Select(c => c.Id)] : [],
            Comparisons = invalid is null ? [.. ReplayMatrix.Comparisons(options).Select(c => c.Id)] : [],
            PointIds = [.. (this.store.Read<List<DecisionPoint>>(ReplayKinds.Points, "all") ?? []).Select(p => p.Id)],
            Calibration = new ReplayCalibrationProgressDto(items.Count, items.Count(i => i.OwnerOutcome is not null), state.CalibrationSubmitted),
            ReportJson = report is null ? null : JsonSerializer.Serialize(report, Json),
        };
    }

    public async Task<ReplayEvaluationDto> FindAsync(ReplayFindRequestDto request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (this.options().Validate() is not null)
        {
            return this.Status();
        }

        var queries = request.Queries
            .Where(q => ReplaySessionTypes.All.Contains(q.Type, StringComparer.Ordinal) && q.To > q.From)
            .Select(q => new ReplaySessionQuery(q.Type, string.IsNullOrWhiteSpace(q.ConversationId) ? null : ReplayCorpusReader.StoredConversation(q.ConversationId.Trim()), q.From, q.To, string.IsNullOrWhiteSpace(q.Topic) ? null : q.Topic.Trim()))
            .ToList();
        var found = await this.finder.FindAsync(queries, cancellationToken).ConfigureAwait(false);
        this.store.Write(ReplayKinds.Sessions, "candidates", found.ToList());
        this.LogFound(queries.Count, found.Count);
        return this.Status();
    }

    public async Task<ReplayCommandResultDto> ControlAsync(ReplayCommandDto command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var options = this.options();
        if (options.Validate() is { } invalid)
        {
            return this.Fail(invalid);
        }

        var state = this.store.ReadState() ?? new ReplayRunState();
        var running = this.jobs.List().FirstOrDefault(j => j.Tool == Tool && j.State == EvaluationJobStates.Running);
        if (running is null && state.Status == ReplayRunStatuses.Running && state.LastCommand == "simulate")
        {
            // The agent restarted during a simulation: the replay results are complete, only the simulation did not finish.
            state.Status = ReplayRunStatuses.Completed;
        }
        switch (command.Action)
        {
            case ReplayActions.Confirm:
                return running is not null ? this.Fail("A replay run is in progress; cancel it first.") : await this.ConfirmAsync(command, options, cancellationToken).ConfigureAwait(false);
            case ReplayActions.Start or ReplayActions.Resume:
                if (running is not null)
                {
                    return this.Fail("The replay run is already running.");
                }

                if (state.Status is ReplayRunStatuses.None or ReplayRunStatuses.Completed)
                {
                    return this.Fail("Confirm the sessions first.");
                }

                if (command.BudgetUsd is > 0)
                {
                    state.BudgetUsd = command.BudgetUsd.Value;
                }

                return this.StartJob(state, ["run"]);
            case ReplayActions.Simulate:
                if (running is not null || state.Status != ReplayRunStatuses.Completed)
                {
                    return this.Fail("Simulations run after a completed replay run.");
                }

                var ids = command.SessionIds.Where(id => state.SessionIds.Contains(id, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).Take(MaxSimulatedSessions).ToList();
                if (ids.Count == 0)
                {
                    return this.Fail("Choose 1–3 of the confirmed sessions to simulate.");
                }

                if (command.BudgetUsd is > 0)
                {
                    state.BudgetUsd = command.BudgetUsd.Value;
                }

                return this.StartJob(state, ["simulate", .. ids]);
            case ReplayActions.Cancel:
                return running is not null && this.jobs.Cancel(running.Id) ? this.Ok() : this.Fail("No replay run is running.");
            case ReplayActions.SubmitCalibration:
                return this.SubmitCalibration(state, options);
            default:
                return this.Fail("Unknown action.");
        }
    }

    public ReplayPairDto Pair(ReplayPairRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var options = this.options();
        if (options.Validate() is { } invalid)
        {
            return new ReplayPairDto { Exists = false, Message = invalid };
        }

        var state = this.store.ReadState() ?? new ReplayRunState();
        var items = this.Calibration();
        if (request.Index is { } index)
        {
            if (index < 0 || index >= items.Count || this.Load(options, items[index].ComparisonId, items[index].PointId) is not { } data)
            {
                return new ReplayPairDto { Exists = false, Total = items.Count };
            }

            var item = items[index];
            var (first, second) = item.ChallengerShownFirst ? (data.Challenger, data.Baseline) : (data.Baseline, data.Challenger);
            return Base(data.Point) with
            {
                Exists = true,
                Index = index,
                Total = items.Count,
                A = Candidate(first, null),
                B = Candidate(second, null),
                OwnerChoice = ReplayCalibration.DisplayChoice(item.OwnerOutcome, item.ChallengerShownFirst),
                JudgeChoice = state.CalibrationSubmitted ? ReplayCalibration.DisplayChoice(item.JudgeOutcome, item.ChallengerShownFirst) : null,
            };
        }

        if (request.ComparisonId is null || request.PointId is null || this.Load(options, request.ComparisonId, request.PointId) is not { } opened)
        {
            return new ReplayPairDto { Exists = false };
        }

        // Any comparison of a calibration point would reveal what the other pairs of that point looked like: the
        // whole point stays closed until the calibration is submitted.
        if (!state.CalibrationSubmitted && items.Any(i => i.PointId == request.PointId))
        {
            return new ReplayPairDto { Exists = false, Message = "This point is in your calibration sample: choose it there first." };
        }

        var verdict = this.store.Read<ReplayPairVerdict>(ReplayKinds.Judgements, ReplayKeys.Verdict(request.ComparisonId, request.PointId));
        return Base(opened.Point) with
        {
            Exists = true,
            ComparisonId = request.ComparisonId,
            A = Candidate(opened.Challenger, opened.Challenger.ConfigurationId),
            B = Candidate(opened.Baseline, opened.Baseline.ConfigurationId),
            JudgeChoice = verdict?.Winner,
            JudgeReason = verdict?.ReasonChallengerFirst,
        };
    }

    public ReplayEvaluationDto Choose(ReplayChoiceDto choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        var state = this.store.ReadState() ?? new ReplayRunState();
        if (state.CalibrationSubmitted)
        {
            throw new InvalidOperationException("The calibration is submitted: choices are locked.");
        }

        var items = this.Calibration().ToList();
        if (choice.Index < 0 || choice.Index >= items.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(choice), "No such calibration pair.");
        }

        string? outcome = null;
        if (choice.Choice is not null)
        {
            outcome = ReplayCalibration.OutcomeFromDisplay(choice.Choice, items[choice.Index].ChallengerShownFirst)
                ?? throw new ArgumentOutOfRangeException(nameof(choice), "Choose A, B or tie.");
        }

        items[choice.Index] = items[choice.Index] with { OwnerOutcome = outcome };
        this.store.Write(ReplayKinds.Calibration, "items", items);
        return this.Status();
    }

    /// <summary>
    /// A simulation transcript (decrypted text for the signed-in owner, never logged). Hidden while a calibration sample
    /// is open: a transcript shows which setting wrote a reply, which would unblind the calibration.
    /// </summary>
    public ReplaySimulationDto Simulation(ReplaySimulationRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var state = this.store.ReadState() ?? new ReplayRunState();
        if (!state.CalibrationSubmitted && this.Calibration().Count > 0)
        {
            return new ReplaySimulationDto { Exists = false, Message = "Submit your calibration first: a simulation shows which setting wrote each reply." };
        }

        var simulation = this.store.Read<ReplaySimulation>(ReplayKinds.Simulations, ReplayKeys.Simulation(request.SessionId, request.ConfigurationId));
        return simulation is null
            ? new ReplaySimulationDto { Exists = false }
            : new ReplaySimulationDto
            {
                Exists = true,
                SessionId = simulation.SessionId,
                ConfigurationId = simulation.ConfigurationId,
                StopReason = simulation.StopReason,
                Turns = [.. simulation.Turns.Select(t => new ReplaySimulatedTurnDto(t.OwnerMessage, t.Reply, [.. t.ToolCalls.Select(c => c.Name + " " + c.Arguments)]))],
            };
    }

    private static ReplayPairDto Base(DecisionPoint point) => new()
    {
        PointId = point.Id,
        Channel = point.ChannelId,
        RecentContext = point.RecentContext,
        OwnerMessage = point.OwnerMessage,
        RealReply = point.RealReply,
        NextOwnerMessage = point.NextOwnerMessage,
    };

    private static ReplayCandidateDto Candidate(ReplayGeneration generation, string? label) =>
        new(generation.Text, [.. generation.ToolCalls.Select(c => c.Name + " " + c.Arguments)], label);

    private List<ReplayCalibrationItem> Calibration() => this.store.Read<List<ReplayCalibrationItem>>(ReplayKinds.Calibration, "items") ?? [];

    private PairData? Load(ReplayOptions options, string comparisonId, string pointId)
    {
        var comparison = ReplayMatrix.Comparisons(options).FirstOrDefault(c => c.Id == comparisonId);
        var point = (this.store.Read<List<DecisionPoint>>(ReplayKinds.Points, "all") ?? []).FirstOrDefault(p => p.Id == pointId);
        if (comparison is null || point is null)
        {
            return null;
        }

        var challenger = this.store.Read<ReplayGeneration>(ReplayKinds.Generations, ReplayKeys.Generation(pointId, comparison.ChallengerId));
        var baseline = this.store.Read<ReplayGeneration>(ReplayKinds.Generations, ReplayKeys.Generation(pointId, comparison.BaselineId));
        return challenger is null || baseline is null ? null : new PairData(point, challenger, baseline);
    }

    private async Task<ReplayCommandResultDto> ConfirmAsync(ReplayCommandDto command, ReplayOptions options, CancellationToken cancellationToken)
    {
        var candidates = this.store.Read<List<ReplaySession>>(ReplayKinds.Sessions, "candidates") ?? [];
        var selected = candidates.Where(c => command.SessionIds.Contains(c.Id, StringComparer.Ordinal)).ToList();
        if (selected.Count == 0)
        {
            return this.Fail("Select at least one session.");
        }

        var pause = TimeSpan.FromMinutes(options.PauseMinutes);
        var cap = (int)((this.liveModel.ContextWindow > 0 ? this.liveModel.ContextWindow : 128_000) * CompactionOrchestrator.CompactionThreshold);
        var points = new List<DecisionPoint>();
        var baseline = new List<int>();
        var updates = 0;
        foreach (var session in selected)
        {
            var conversation = await this.corpus.ReadAsync(session.ConversationId, session.From - TimeSpan.FromDays(options.HistoryLookbackDays), session.To.AddSeconds(1), cancellationToken).ConfigureAwait(false);
            var sessionPoints = ReplayPointBuilder.Build(session, conversation, pause, this.zone);
            points.AddRange(sessionPoints);
            baseline.AddRange(sessionPoints.Select(p => Math.Min(cap, TokenEstimator.EstimateTokens(conversation.Where(m => m.Timestamp < p.At).Select(m => m.ToLlm()).ToList()))));
            var privateMessages = await this.corpus.ReadPrivateAsync(session.From - TimeSpan.FromHours(options.WorkingMemoryLookbackHours), session.To.AddSeconds(1), options.EffectivePrivateChannels, cancellationToken).ConfigureAwait(false);
            updates += ReplayExchangeBuilder.Build(privateMessages, options.EffectivePrivateChannels).Count;
        }

        var numbered = ReplayPointBuilder.Number(points, options.MaxPoints);
        foreach (var kind in ReplayKinds.RunScoped)
        {
            this.store.Delete(kind);
        }

        this.store.Write(ReplayKinds.Sessions, "selected", selected);
        this.store.Write(ReplayKinds.Points, "all", numbered.ToList());
        var estimate = ReplayCostEstimator.Estimate(
            new ReplayEstimateInput(
                numbered.Count,
                baseline.Count == 0 ? 0 : (int)baseline.Average(),
                ReplayCostEstimator.DefaultSystemTokens,
                ReplayCostEstimator.DefaultExtrasTokens,
                ReplayCostEstimator.DefaultExtrasTokens + options.S2MemoryDetailTokens,
                updates,
                selected.Count * 3,
                options.WorkingMemoryModel ?? this.liveModel.MemoryModel,
                this.liveModel.DefaultModel),
            options);
        var now = this.time.GetUtcNow();
        var state = new ReplayRunState
        {
            RunId = "r" + now.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture),
            Status = ReplayRunStatuses.Confirmed,
            SessionIds = [.. selected.Select(s => s.Id)],
            Points = numbered.Count,
            BudgetUsd = command.BudgetUsd is > 0 ? command.BudgetUsd.Value : options.BudgetUsd,
            Estimate = estimate,
            WorkingMemoryImplementation = options.EffectiveWorkingMemoryImplementation,
            UpdatedAt = now,
        };
        this.store.WriteState(state);
        this.LogConfirmed(state.RunId, selected.Count, numbered.Count, estimate.Usd);
        return this.Ok();
    }

    private ReplayCommandResultDto StartJob(ReplayRunState state, IReadOnlyList<string> args)
    {
        // The status stays as it is: the runner sets Running itself when it accepts the run, so a job the runner
        // refuses (or that never starts) cannot leave the run stuck in Running. Status() shows Running while the job runs.
        state.Message = null;
        this.store.WriteState(state);
        var job = this.jobs.Start(new EvaluationStartRequestDto { Tool = Tool, Args = args });
        if (job.State == EvaluationJobStates.Refused)
        {
            return this.Fail(job.Output);
        }

        this.LogStarted(state.RunId, args[0], job.Id);
        return this.Ok();
    }

    private ReplayCommandResultDto SubmitCalibration(ReplayRunState state, ReplayOptions options)
    {
        var items = this.Calibration();
        if (state.Status != ReplayRunStatuses.Completed || items.Count == 0)
        {
            return this.Fail("The calibration pairs exist once the run has completed.");
        }

        if (items.Any(i => i.OwnerOutcome is null))
        {
            return this.Fail("Choose A, B or tie for every pair first.");
        }

        state.CalibrationSubmitted = true;
        this.store.WriteState(state);
        ReplayReportBuilder.BuildFromStore(this.store, options, state, this.time.GetUtcNow());
        return this.Ok();
    }

    private ReplayCommandResultDto Ok() => new() { Ok = true, Run = this.Status() };

    private ReplayCommandResultDto Fail(string error) => new() { Ok = false, Error = error, Run = this.Status() };

    [LoggerMessage(Level = LogLevel.Information, Message = "Replay evaluation: {Queries} queries found {Sessions} candidate sessions")]
    private partial void LogFound(int queries, int sessions);

    [LoggerMessage(Level = LogLevel.Information, Message = "Replay run {RunId} confirmed: {Sessions} sessions, {Points} points, estimate {Usd:0.00} USD")]
    private partial void LogConfirmed(string runId, int sessions, int points, double usd);

    [LoggerMessage(Level = LogLevel.Information, Message = "Replay run {RunId}: {Command} started as job {JobId}")]
    private partial void LogStarted(string runId, string command, string jobId);

    private sealed record PairData(DecisionPoint Point, ReplayGeneration Challenger, ReplayGeneration Baseline);
}
