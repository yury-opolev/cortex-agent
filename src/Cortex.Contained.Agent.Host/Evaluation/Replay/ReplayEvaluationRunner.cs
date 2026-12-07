using System.Globalization;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Evaluation.Labelling;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>Everything one run needs, resolved when the job starts (options are read fresh per run).</summary>
internal sealed record ReplayRunnerContext(
    ReplayOptions Options,
    ReplayRunStore Store,
    ReplayCorpusReader Corpus,
    ReplayKnowledgeBuilder Knowledge,
    ReplayRequestBuilder Requests,
    ILlmClient Llm,
    IModelProvider LiveModel,
    Func<string, string?> ProviderFor,
    Func<string, ReplayModelLimits?> LimitsFor,
    Func<string, IReadOnlyList<LlmToolDefinition>> ToolsFor,
    Func<ILlmClient, IReplayWorkingMemory> WorkingMemory,
    ConversationCompactionConfig Compaction,
    double Temperature,
    TimeZoneInfo Zone,
    TimeProvider Time)
{
    /// <summary>Test seam: waits between attempts and retries; null = <see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/> on <see cref="Time"/>.</summary>
    public Func<TimeSpan, CancellationToken, Task>? DelayOverride { get; init; }

    /// <summary>Waits <paramref name="delay"/> (retry and attempt backoff).</summary>
    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        this.DelayOverride?.Invoke(delay, cancellationToken) ?? Task.Delay(delay, this.Time, cancellationToken);
}

/// <summary>What the replay reconstructed for one point and state key.</summary>
internal sealed class ReplayReconstruction
{
    public ReplayReconstruction(ReplaySetting stateSetting, IReadOnlyList<LlmMessage> window, ConversationDigest? digest, ReplayWorkingMemoryState? workingMemory, string? workingMemoryBlock)
    {
        this.StateSetting = stateSetting;
        this.Window = window;
        this.Digest = digest;
        this.WorkingMemory = workingMemory;
        this.WorkingMemoryBlock = workingMemoryBlock;
    }

    public ReplaySetting StateSetting { get; }

    public IReadOnlyList<LlmMessage> Window { get; }

    public ConversationDigest? Digest { get; }

    public ReplayWorkingMemoryState? WorkingMemory { get; }

    public string? WorkingMemoryBlock { get; }

    /// <summary>Tokens of the built request outside the window (system prompt, digest, tail) — feeds today's 65% rule at the next point.</summary>
    public int? MeasuredFixedTokens { get; set; }
}

/// <summary>
/// Walks one session per state key (S0, S1, S2) in time order: appends the real messages before each point, lets the
/// setting's window policy evict (merged into the digest by the real merger), builds the working memory with the lag
/// rule, and hands the reconstruction to the caller. Digests and working-memory versions are cached in the store.
/// </summary>
internal sealed class ReplayReconstructor
{
    private readonly ReplayRunnerContext context;
    private readonly ReplayDigestReplayer digests;
    private readonly ReplayWorkingMemoryTimeline memory;
    private readonly HashSet<string> noEventLines = new(StringComparer.Ordinal);

    public ReplayReconstructor(ReplayRunnerContext context, ILlmClient llm, ReplayCostMeter meter, ReplayTransientRetry retry)
    {
        this.context = context;
        var merger = new DigestMerger(llm, context.LiveModel, context.Zone, TimeSpan.FromSeconds(context.Options.DigestMergeTimeoutSeconds), context.Time);
        this.digests = new ReplayDigestReplayer(merger, context.Store, meter, LiveWindow(context), context.Compaction.MaxDigestChars, retry);
        this.memory = new ReplayWorkingMemoryTimeline(context.WorkingMemory(llm), context.Store, TimeSpan.FromSeconds(context.Options.UpdateLagSeconds), retry);
    }

    public int DigestMerges => this.digests.Merges;

    public int WorkingMemoryUpdates => this.memory.Updates;

    /// <summary>Sessions replayed by this instance whose private channels have no tool-result or delivery events.</summary>
    public IReadOnlyCollection<string> SessionsWithoutEventLines => this.noEventLines;

    public static int LiveWindow(ReplayRunnerContext context) => context.LiveModel.ContextWindow > 0 ? context.LiveModel.ContextWindow : 128_000;

    public static ReplayWorkingMemoryProfile? Profile(ReplayOptions options, ReplaySetting setting) =>
        setting.HasWorkingMemory ? new ReplayWorkingMemoryProfile(setting.WorkingMemoryThreads, setting.RichWorkingMemory, options.ThreadTtlHours, options.RunawayChars) : null;

    /// <param name="onPoint">Called per point and state key; return false to stop this state key.</param>
    public async Task ReplayAsync(ReplaySession session, IReadOnlyList<DecisionPoint> points, Func<DecisionPoint, ReplayReconstruction, Task<bool>> onPoint, CancellationToken cancellationToken)
    {
        var options = this.context.Options;
        var conversation = await this.context.Corpus.ReadAsync(session.ConversationId, session.From - TimeSpan.FromDays(options.HistoryLookbackDays), session.To.AddSeconds(1), cancellationToken).ConfigureAwait(false);
        var lookbackStart = session.From - TimeSpan.FromHours(options.WorkingMemoryLookbackHours);
        var events = await this.context.Corpus.ReadPrivateEventsAsync(lookbackStart, session.To.AddSeconds(1), cancellationToken).ConfigureAwait(false);
        var exchanges = ReplayExchangeBuilder.Build(
            await this.context.Corpus.ReadPrivateAsync(lookbackStart, session.To.AddSeconds(1), options.EffectivePrivateChannels, cancellationToken).ConfigureAwait(false),
            options.EffectivePrivateChannels,
            events);
        if (exchanges.All(e => e.Events.Count == 0))
        {
            this.noEventLines.Add(session.Id);
        }

        foreach (var stateSetting in ReplayMatrix.Settings(options).GroupBy(s => s.StateKey, StringComparer.Ordinal).Select(g => g.First()))
        {
            var policy = ReplayWindowPolicies.For(stateSetting, LiveWindow(this.context), this.context.Compaction, options.TrimRatio);
            var profile = Profile(options, stateSetting);
            var window = new ReplayWindow();
            ConversationDigest? digest = null;
            var cursor = 0;
            var fixedTokens = 0;
            foreach (var point in points)
            {
                while (cursor < conversation.Count && conversation[cursor].Timestamp < point.At)
                {
                    window.Append(conversation[cursor].ToLlm());
                    cursor++;
                }

                var segment = policy.SelectEviction(window.Messages, fixedTokens);
                if (segment.Count > 0)
                {
                    var windowStart = window.Messages.Skip(segment.Count).FirstOrDefault()?.Timestamp;
                    digest = await this.digests.MergeAsync(
                        string.Join('|', session.Id, stateSetting.StateKey, point.Id), digest, segment, session.ConversationId, session.ChannelId, point.At, windowStart, cancellationToken).ConfigureAwait(false);
                    window.RemovePrefix(segment.Count);
                }

                ReplayWorkingMemoryState? state = null;
                string? block = null;
                if (profile is not null)
                {
                    state = await this.memory.StateAtAsync(session.Id + "|" + stateSetting.StateKey, exchanges, point.At, profile, cancellationToken).ConfigureAwait(false);
                    block = ReplayWorkingMemoryRenderer.Render(state, point.At, this.context.Zone, profile);
                }

                var built = new ReplayReconstruction(stateSetting, [.. window.Messages], digest, state, block);
                var proceed = await onPoint(point, built).ConfigureAwait(false);
                if (built.MeasuredFixedTokens is { } measured)
                {
                    fixedTokens = measured;
                }

                if (!proceed)
                {
                    break;
                }
            }
        }
    }
}

/// <summary>
/// The <c>replay-eval</c> evaluation job (one at a time, in <see cref="EvaluationJobService"/>): reconstructs every
/// decision point per state key, generates one reply per configuration, runs the hygiene check on every reply, judges
/// every comparison in both orders, samples the owner's calibration pairs and writes the report. Every record is
/// written as soon as it exists, so Resume skips finished work; the budget stop and provider failures stop the run
/// resumably. Output and logs carry ids, counts and money only.
/// </summary>
internal sealed partial class ReplayEvaluationRunner
{
    public const int ExitOk = 0;
    public const int ExitRefused = 2;
    public const int ExitBudget = 3;
    public const int ExitProvider = 4;

    /// <summary>Room kept free when sizing the system-prompt extras.</summary>
    internal const int ExtrasMarginTokens = 8000;

    private readonly Func<ReplayRunnerContext> context;
    private readonly ILogger<ReplayEvaluationRunner> logger;

    public ReplayEvaluationRunner(Func<ReplayRunnerContext> context, ILogger<ReplayEvaluationRunner> logger)
    {
        this.context = context;
        this.logger = logger;
    }

    public async Task<int> RunAsync(EvaluationRun run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        var ctx = this.context();
        var command = run.Args.Count > 0 ? run.Args[0] : "run";
        if (ctx.Options.Validate() is { } invalid)
        {
            await run.Output.WriteLineAsync("error: " + invalid).ConfigureAwait(false);
            return ExitRefused;
        }

        var state = ctx.Store.ReadState();
        if (state is null || !Allowed(command, state.Status))
        {
            await run.Output.WriteLineAsync(command == "simulate"
                ? "error: simulations run after a completed replay run."
                : "error: confirm the sessions in the Bridge first (Recall → Replay evaluation).").ConfigureAwait(false);
            return ExitRefused;
        }

        // Versions cached by one implementation must never feed a resume with the other.
        if (state.WorkingMemoryImplementation is { } confirmedWith
            && !string.Equals(confirmedWith, ctx.Options.EffectiveWorkingMemoryImplementation, StringComparison.Ordinal))
        {
            await run.Output.WriteLineAsync(
                "error: this run was confirmed with the " + confirmedWith + " working memory; set Evaluation:Replay:WorkingMemoryImplementation back or confirm the sessions again.").ConfigureAwait(false);
            return ExitRefused;
        }

        state.Status = ReplayRunStatuses.Running;
        state.Message = null;
        state.LastCommand = command;
        state.StartedAt ??= ctx.Time.GetUtcNow();
        ctx.Store.WriteState(state);
        var meter = new ReplayCostMeter(ctx.Options, state.BudgetUsd, state.SpentUsd);
        var llm = new ReplayMeteredLlmClient(ctx.Llm, meter);
        var retry = new ReplayTransientRetry(ctx.Options.TransientRetries, ctx.Options.EffectiveRetryBackoff, ctx.DelayAsync, this.logger);
        this.LogStarted(state.RunId, command, state.Points);
        try
        {
            await this.RunCommandAsync(ctx, run, state, meter, llm, retry, cancellationToken).ConfigureAwait(false);
            state.Status = ReplayRunStatuses.Completed;
            if (command != "simulate")
            {
                state.FinishedAt = ctx.Time.GetUtcNow();
            }

            await run.Output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"replay: completed; spent {meter.Spent:0.00} USD")).ConfigureAwait(false);
            return ExitOk;
        }
        catch (ReplayBudgetExceededException ex)
        {
            Stop(state, command, ex.Message, "Simulation stopped: the budget was reached. Raise it and simulate again; finished simulations are kept.");
            await run.Output.WriteLineAsync("stopped: budget reached").ConfigureAwait(false);
            return ExitBudget;
        }
        catch (ReplayTransientFailureException ex)
        {
            Stop(state, command, ex.Message, "Simulation stopped: a reply or digest merge failed after every attempt. Simulate again to retry; finished simulations are kept.");
            await run.Output.WriteLineAsync("stopped: a step kept failing after every retry").ConfigureAwait(false);
            return ExitProvider;
        }
        catch (LabellingTransportException)
        {
            Stop(state, command, "The LLM provider kept failing; Resume continues where the run stopped.", "Simulation stopped: the LLM provider kept failing. Simulate again to retry; finished simulations are kept.");
            await run.Output.WriteLineAsync("stopped: provider failures").ConfigureAwait(false);
            return ExitProvider;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Stop(state, command, "Cancelled; Resume continues where the run stopped.", "Simulation cancelled. Simulate again to continue; finished simulations are kept.", ReplayRunStatuses.Cancelled);
            throw;
        }
        finally
        {
            state.SpentUsd = meter.Spent;
            state.UpdatedAt = ctx.Time.GetUtcNow();
            ctx.Store.WriteState(state);
            this.LogFinished(state.RunId, state.Status, state.Generated, state.HygieneChecked, state.Judged, state.SpentUsd);
        }
    }

    // A simulation runs after a completed run: when it stops, the replay results stay Completed (so the calibration can be
    // submitted and the simulation repeated); only the message says what happened. Finished simulations are kept.
    private static void Stop(ReplayRunState state, string command, string runMessage, string simulationMessage, string runStatus = ReplayRunStatuses.Stopped)
    {
        var simulating = command == "simulate";
        state.Status = simulating ? ReplayRunStatuses.Completed : runStatus;
        state.Phase = simulating ? ReplayPhases.Report : state.Phase;
        state.Message = simulating ? simulationMessage : runMessage;
    }

    private static bool Allowed(string command, string status) => command switch
    {
        "run" => status is ReplayRunStatuses.Confirmed or ReplayRunStatuses.Running or ReplayRunStatuses.Stopped or ReplayRunStatuses.Cancelled,
        "simulate" => status is ReplayRunStatuses.Completed,
        _ => false,
    };

    private static ReplayWorkingMemoryInput? ShownMemory(ReplayOptions options, ReplayConfiguration configuration, ReplayReconstruction built) =>
        built.WorkingMemory is { } state && ReplayReconstructor.Profile(options, configuration.Setting) is { } profile
            ? new ReplayWorkingMemoryInput(state, profile, options.EffectivePrivateChannels)
            : null;

    private static LabellingLlm Labelling(ReplayRunnerContext ctx, ILlmClient llm) =>
        new(llm, ctx.ProviderFor, new LabellingOptions { MaxCalls = int.MaxValue, MaxAttempts = ctx.Options.MaxAttempts, MinCallIntervalMs = 0 }, delay: ctx.DelayAsync);

    private static ReplayModelLimits Limits(ReplayRunnerContext ctx, string model) =>
        ctx.LimitsFor(model) ?? new ReplayModelLimits(ReplayReconstructor.LiveWindow(ctx), TokenLimits.ResolveMaxOutput(ctx.LiveModel));

    private static void Save(ReplayRunnerContext ctx, ReplayRunState state, ReplayCostMeter meter)
    {
        state.SpentUsd = meter.Spent;
        state.UpdatedAt = ctx.Time.GetUtcNow();
        ctx.Store.WriteState(state);
    }

    private async Task RunCommandAsync(ReplayRunnerContext ctx, EvaluationRun run, ReplayRunState state, ReplayCostMeter meter, ILlmClient llm, ReplayTransientRetry retry, CancellationToken cancellationToken)
    {
        if (run.Args.Count > 0 && run.Args[0] == "simulate")
        {
            await this.SimulateAsync(ctx, run, state, meter, llm, retry, cancellationToken).ConfigureAwait(false);
            return;
        }

        await this.GenerateAsync(ctx, state, meter, llm, retry, run.Output, cancellationToken).ConfigureAwait(false);
        await HygieneAsync(ctx, state, meter, llm, retry, cancellationToken).ConfigureAwait(false);
        await JudgeAsync(ctx, state, meter, llm, retry, cancellationToken).ConfigureAwait(false);
        state.Phase = ReplayPhases.Report;
        state.SpentUsd = meter.Spent;
        ReplayReportBuilder.BuildFromStore(ctx.Store, ctx.Options, state, ctx.Time.GetUtcNow());
        await run.Output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"replay: report written; {state.Generated} replies, {state.Judged} pairs, {state.HygieneChecked} hygiene checks")).ConfigureAwait(false);
    }

    /// <summary><c>simulate &lt;sessionIds…&gt;</c>: every configuration of each named confirmed session; finished simulations are skipped on a rerun.</summary>
    private async Task SimulateAsync(ReplayRunnerContext ctx, EvaluationRun run, ReplayRunState state, ReplayCostMeter meter, ILlmClient llm, ReplayTransientRetry retry, CancellationToken cancellationToken)
    {
        try
        {
            await this.SimulateSessionsAsync(ctx, run, state, meter, llm, retry, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Also when the simulation stopped: the report lists (and opens) the simulations that finished.
            state.SpentUsd = meter.Spent;
            ReplayReportBuilder.BuildFromStore(ctx.Store, ctx.Options, state, ctx.Time.GetUtcNow());
        }
    }

    private async Task SimulateSessionsAsync(ReplayRunnerContext ctx, EvaluationRun run, ReplayRunState state, ReplayCostMeter meter, ILlmClient llm, ReplayTransientRetry retry, CancellationToken cancellationToken)
    {
        state.Phase = ReplayPhases.Simulate;
        var options = ctx.Options;
        var wanted = run.Args.Skip(1).ToHashSet(StringComparer.Ordinal);
        var sessions = (ctx.Store.Read<List<ReplaySession>>(ReplayKinds.Sessions, "selected") ?? []).Where(s => wanted.Contains(s.Id)).ToList();
        var points = ctx.Store.Read<List<DecisionPoint>>(ReplayKinds.Points, "all") ?? [];
        var simulator = new ReplaySimulator(
            ctx,
            new ReplayGenerator(llm, meter, ctx.Time, options.MaxAttempts, ctx.Temperature, ctx.DelayAsync),
            Labelling(ctx, llm),
            options.SimulatorModel ?? options.JudgeModel,
            ctx.WorkingMemory(llm),
            meter,
            retry);
        var reconstructor = new ReplayReconstructor(ctx, llm, meter, retry);
        var extras = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var session in sessions)
        {
            var first = points.Where(p => p.SessionId == session.Id).OrderBy(p => p.At).FirstOrDefault();
            var configurations = ReplayMatrix.Configurations(options)
                .Where(c => !ctx.Store.Exists(ReplayKinds.Simulations, ReplayKeys.Simulation(session.Id, c.Id)))
                .ToList();
            if (first is null || configurations.Count == 0)
            {
                continue;
            }

            // The reconstruction at the first point, per state key (digest and working memory come from the run's cache).
            var starts = new Dictionary<string, ReplayReconstruction>(StringComparer.Ordinal);
            await reconstructor.ReplayAsync(session, [first], (_, built) =>
            {
                starts[built.StateSetting.StateKey] = built;
                return Task.FromResult(true);
            }, cancellationToken).ConfigureAwait(false);
            var real = await ctx.Corpus.ReadAsync(session.ConversationId, session.From, session.To.AddSeconds(1), cancellationToken).ConfigureAwait(false);
            var goals = real.Where(m => m.IsOwner).Select(m => m.Content).ToList();
            var recorded = real.Where(m => m.Role == "assistant").SelectMany(m => PrototypeReplayWorkingMemory.ToolNames(m.ToolCalls)).ToHashSet(StringComparer.Ordinal);
            foreach (var configuration in configurations)
            {
                var limits = Limits(ctx, configuration.Model);
                var knowledge = await Knowledge(ctx, extras, session, configuration, limits, cancellationToken).ConfigureAwait(false);
                var simulation = await simulator.SimulateAsync(
                    new ReplaySimulationInput(session, first, goals, recorded, configuration, starts[configuration.Setting.StateKey], knowledge.Text, limits),
                    cancellationToken).ConfigureAwait(false);
                ctx.Store.Write(ReplayKinds.Simulations, ReplayKeys.Simulation(session.Id, configuration.Id), simulation);
                Save(ctx, state, meter);
                this.LogSimulated(state.RunId, session.Id, configuration.Id, simulation.Turns.Count, simulation.StopReason);
                await run.Output.WriteLineAsync(string.Create(
                    CultureInfo.InvariantCulture,
                    $"replay: simulated {session.Id} with {configuration.Id}: {simulation.Turns.Count} turns ({simulation.StopReason}); spent {meter.Spent:0.00} USD")).ConfigureAwait(false);
            }
        }

        state.Phase = ReplayPhases.Report;
    }

    private async Task GenerateAsync(ReplayRunnerContext ctx, ReplayRunState state, ReplayCostMeter meter, ILlmClient llm, ReplayTransientRetry retry, TextWriter output, CancellationToken cancellationToken)
    {
        state.Phase = ReplayPhases.Generate;
        var options = ctx.Options;
        var sessions = ctx.Store.Read<List<ReplaySession>>(ReplayKinds.Sessions, "selected") ?? [];
        var points = ctx.Store.Read<List<DecisionPoint>>(ReplayKinds.Points, "all") ?? [];
        var configurations = ReplayMatrix.Configurations(options);
        var generator = new ReplayGenerator(llm, meter, ctx.Time, options.MaxAttempts, ctx.Temperature, ctx.DelayAsync);
        var reconstructor = new ReplayReconstructor(ctx, llm, meter, retry);
        var extras = new Dictionary<string, string>(StringComparer.Ordinal);
        var laterTouched = 0;
        foreach (var session in sessions)
        {
            var sessionPoints = points.Where(p => p.SessionId == session.Id).OrderBy(p => p.At).ToList();
            if (sessionPoints.All(p => configurations.All(c => ctx.Store.Exists(ReplayKinds.Generations, ReplayKeys.Generation(p.Id, c.Id)))))
            {
                continue;
            }

            await reconstructor.ReplayAsync(session, sessionPoints, async (point, built) =>
            {
                foreach (var configuration in configurations.Where(c => c.Setting.StateKey == built.StateSetting.StateKey))
                {
                    var limits = Limits(ctx, configuration.Model);
                    var knowledge = await Knowledge(ctx, extras, session, configuration, limits, cancellationToken).ConfigureAwait(false);
                    laterTouched = Math.Max(laterTouched, knowledge.LaterTouched);
                    var request = await ctx.Requests.BuildAsync(new ReplayRequestInput(point, configuration, built.Window, built.Digest, ShownMemory(options, configuration, built), knowledge.Text, limits), cancellationToken).ConfigureAwait(false);
                    built.MeasuredFixedTokens ??= Math.Max(0, TokenEstimator.EstimateTokens(request.Messages) - TokenEstimator.EstimateTokens(built.Window));
                    var key = ReplayKeys.Generation(point.Id, configuration.Id);
                    if (ctx.Store.Exists(ReplayKinds.Generations, key))
                    {
                        continue;
                    }

                    // A transient failure (429, 5xx, timeout, transport) after every attempt must not become a permanent
                    // generation_failed: it is retried, then the run stops resumably. Only data-caused rejections are stored as an error.
                    var generation = await retry.RunAsync("generation", async ct =>
                    {
                        var attempt = await generator.GenerateAsync(point, configuration, request, ctx.ToolsFor(point.ConversationId), limits.MaxOutputTokens, ct).ConfigureAwait(false);
                        return attempt.Error is { } error && !ReplayGenerator.IsDataCaused(error)
                            ? throw new ReplayTransientFailureException("Generation failed (" + error + ") after every attempt: the run stopped; resume to retry it.")
                            : attempt;
                    }, cancellationToken).ConfigureAwait(false);

                    ctx.Store.Write(ReplayKinds.Generations, key, generation);
                    state.Generated++;
                    Save(ctx, state, meter);
                }

                return true;
            }, cancellationToken).ConfigureAwait(false);

            state.DigestMerges = reconstructor.DigestMerges;
            state.WorkingMemoryUpdates = reconstructor.WorkingMemoryUpdates;
            state.SessionsWithoutEventLines = [.. state.SessionsWithoutEventLines.Union(reconstructor.SessionsWithoutEventLines, StringComparer.Ordinal)];
            state.KnowledgeLaterTouched = Math.Max(state.KnowledgeLaterTouched, laterTouched);
            Save(ctx, state, meter);
            this.LogSession(state.RunId, session.Id, state.Generated, meter.Spent);
            await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"replay: session {session.Id} reconstructed; {state.Generated} replies so far; spent {meter.Spent:0.00} USD")).ConfigureAwait(false);
        }
    }

    private static async Task<(string Text, int LaterTouched)> Knowledge(ReplayRunnerContext ctx, Dictionary<string, string> cache, ReplaySession session, ReplayConfiguration configuration, ReplayModelLimits limits, CancellationToken cancellationToken)
    {
        var setting = configuration.Setting;
        var key = string.Join('|', session.Id, setting.Extras, configuration.Model);
        var countKey = key + "|count";
        if (!cache.TryGetValue(key, out var text) || !cache.TryGetValue(countKey, out var count))
        {
            var window = setting.WindowTokens ?? (int)(limits.ContextWindow * CompactionOrchestrator.CompactionThreshold);
            var budget = Math.Max(0, limits.ContextWindow - window - limits.MaxOutputTokens - ExtrasMarginTokens);
            var knowledge = await ctx.Knowledge.BuildAsync(setting.Extras, session.From, ctx.Options.S2MemoryDetailTokens, budget, cancellationToken).ConfigureAwait(false);
            text = knowledge.Text;
            count = knowledge.LaterTouched.ToString(CultureInfo.InvariantCulture);
            cache[key] = text;
            cache[countKey] = count;
        }

        return (text, int.Parse(count, CultureInfo.InvariantCulture));
    }

    private static async Task HygieneAsync(ReplayRunnerContext ctx, ReplayRunState state, ReplayCostMeter meter, ILlmClient llm, ReplayTransientRetry retry, CancellationToken cancellationToken)
    {
        state.Phase = ReplayPhases.Hygiene;
        var judge = new ReplayHygieneJudge(Labelling(ctx, llm), ctx.Options.JudgeModel);
        var points = (ctx.Store.Read<List<DecisionPoint>>(ReplayKinds.Points, "all") ?? []).ToDictionary(p => p.Id, StringComparer.Ordinal);
        foreach (var generation in ctx.Store.ReadAll<ReplayGeneration>(ReplayKinds.Generations))
        {
            var key = ReplayKeys.Hygiene(generation.PointId, generation.ConfigurationId);
            if (ctx.Store.Exists(ReplayKinds.Hygiene, key) || !points.TryGetValue(generation.PointId, out var point))
            {
                continue;
            }

            ctx.Store.Write(ReplayKinds.Hygiene, key, await retry.RunAsync("hygiene check", ct => judge.JudgeAsync(point, generation, ct), cancellationToken).ConfigureAwait(false));
            state.HygieneChecked++;
            Save(ctx, state, meter);
        }
    }

    private static async Task JudgeAsync(ReplayRunnerContext ctx, ReplayRunState state, ReplayCostMeter meter, ILlmClient llm, ReplayTransientRetry retry, CancellationToken cancellationToken)
    {
        state.Phase = ReplayPhases.Judge;
        var judge = new ReplayPairJudge(Labelling(ctx, llm), ctx.Options.JudgeModel, ctx.Zone);
        var points = (ctx.Store.Read<List<DecisionPoint>>(ReplayKinds.Points, "all") ?? []).OrderBy(p => p.At).ToList();
        var sessions = (ctx.Store.Read<List<ReplaySession>>(ReplayKinds.Sessions, "selected") ?? []).ToDictionary(s => s.Id, StringComparer.Ordinal);
        var privateMessages = new Dictionary<string, IReadOnlyList<ReplayMessage>>(StringComparer.Ordinal);
        var generations = ctx.Store.ReadAll<ReplayGeneration>(ReplayKinds.Generations)
            .ToDictionary(g => ReplayKeys.Generation(g.PointId, g.ConfigurationId), StringComparer.Ordinal);
        foreach (var comparison in ReplayMatrix.Comparisons(ctx.Options))
        {
            foreach (var point in points)
            {
                var key = ReplayKeys.Verdict(comparison.Id, point.Id);
                if (ctx.Store.Exists(ReplayKinds.Judgements, key)
                    || !generations.TryGetValue(ReplayKeys.Generation(point.Id, comparison.ChallengerId), out var challenger)
                    || !generations.TryGetValue(ReplayKeys.Generation(point.Id, comparison.BaselineId), out var baseline))
                {
                    continue;
                }

                // The same evidence for both candidates and both orders: the private messages before the point.
                var evidence = await EvidenceAsync(ctx, sessions, privateMessages, point, cancellationToken).ConfigureAwait(false);
                ctx.Store.Write(ReplayKinds.Judgements, key, await retry.RunAsync("judgement", ct => judge.JudgeAsync(comparison, point, challenger, baseline, evidence, ct), cancellationToken).ConfigureAwait(false));
                state.Judged++;
                Save(ctx, state, meter);
            }
        }

        if (!ctx.Store.Exists(ReplayKinds.Calibration, "items"))
        {
            var sample = ReplayCalibration.Sample(ctx.Store.ReadAll<ReplayPairVerdict>(ReplayKinds.Judgements), ctx.Options.CalibrationPairs, ctx.Options.CalibrationSeed);
            ctx.Store.Write(ReplayKinds.Calibration, "items", sample.ToList());
        }
    }

    private static async Task<string> EvidenceAsync(ReplayRunnerContext ctx, Dictionary<string, ReplaySession> sessions, Dictionary<string, IReadOnlyList<ReplayMessage>> cache, DecisionPoint point, CancellationToken cancellationToken)
    {
        if (!sessions.TryGetValue(point.SessionId, out var session))
        {
            return string.Empty;
        }

        if (!cache.TryGetValue(session.Id, out var messages))
        {
            messages = await ctx.Corpus.ReadPrivateAsync(
                session.From - TimeSpan.FromHours(ctx.Options.WorkingMemoryLookbackHours), session.To.AddSeconds(1), ctx.Options.EffectivePrivateChannels, cancellationToken).ConfigureAwait(false);
            cache[session.Id] = messages;
        }

        return ReplayEvidence.Build(messages, point.At, ctx.Zone);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Replay run {RunId} simulated session {SessionId} with {ConfigurationId}: {Turns} turns, {StopReason}")]
    private partial void LogSimulated(string runId, string sessionId, string configurationId, int turns, string stopReason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Replay run {RunId} started: {Command}, {Points} points")]
    private partial void LogStarted(string runId, string command, int points);

    [LoggerMessage(Level = LogLevel.Information, Message = "Replay run {RunId} session {SessionId} reconstructed: {Generated} replies, {SpentUsd:0.00} USD")]
    private partial void LogSession(string runId, string sessionId, int generated, double spentUsd);

    [LoggerMessage(Level = LogLevel.Information, Message = "Replay run {RunId} ended {Status}: {Generated} replies, {Hygiene} hygiene checks, {Judged} pairs, {SpentUsd:0.00} USD")]
    private partial void LogFinished(string runId, string status, int generated, int hygiene, int judged, double spentUsd);
}
