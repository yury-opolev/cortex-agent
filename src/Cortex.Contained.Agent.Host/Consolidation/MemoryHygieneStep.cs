using System.Globalization;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Content-free position of the hygiene step: run, phase, last memory (UpdatedAt ticks + id), deletions so far in that run.</summary>
internal readonly record struct HygieneCursor(long RunId, string Phase, long Ticks, string MemoryId, int Invalidated)
{
    /// <summary>Phase 1: memories written since the last hygiene run, judged with their neighbours.</summary>
    public const string Recent = "recent";

    /// <summary>Phase 2: time-bound memories whose date has passed, judged in batches.</summary>
    public const string TimeBound = "timebound";

    /// <summary>The start of phase 1 of run <paramref name="runId"/>.</summary>
    public static HygieneCursor StartOf(long runId) => new(runId, Recent, 0, string.Empty, 0);

    /// <summary>Parses <see cref="Encode"/> output; anything else (including the pre-run-id format) is a start with run 0.</summary>
    public static HygieneCursor Parse(string? text)
    {
        var parts = text?.Split('|');
        if (parts is not { Length: 5 }
            || !long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var run)
            || parts[1] is not (Recent or TimeBound)
            || !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks)
            || !int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var invalidated))
        {
            return StartOf(0);
        }

        return new HygieneCursor(run, parts[1], ticks, parts[3], invalidated);
    }

    /// <summary>The cursor just after <paramref name="memory"/>.</summary>
    public static HygieneCursor After(long runId, string phase, HygieneMemory memory, int invalidated) =>
        new(runId, phase, memory.UpdatedAt.UtcTicks, memory.MemoryId, invalidated);

    /// <summary>True when <paramref name="memory"/> sorts after this position.</summary>
    public bool IsAfter(HygieneMemory memory) =>
        memory.UpdatedAt.UtcTicks > this.Ticks
        || (memory.UpdatedAt.UtcTicks == this.Ticks && string.CompareOrdinal(memory.MemoryId, this.MemoryId) > 0);

    /// <summary><c>runId|phase|ticks|memoryId|invalidated</c>.</summary>
    public string Encode() => string.Create(CultureInfo.InvariantCulture, $"{this.RunId}|{this.Phase}|{this.Ticks}|{this.MemoryId}|{this.Invalidated}");
}

/// <summary>
/// (c) Memory hygiene (spec §2.6): phase 1 judges each memory written since the last run together with up to 4
/// neighbours (cosine ≥ <see cref="ConsolidationOptions.HygieneMinSimilarity"/>); phase 2 judges time-bound memories
/// whose forward date has passed, 10 per call. The LLM only proposes; <see cref="HygieneGuards"/> decides; deletions go
/// through <see cref="IMemoryInvalidator"/> and are recorded as <c>memory_invalidated</c>. At most
/// <see cref="ConsolidationOptions.MaxInvalidationsPerNight"/> per night. Logs carry ids and counts only.
/// </summary>
public sealed partial class MemoryHygieneStep : IConsolidationStep
{
    /// <summary>Maintenance task name of the hygiene watermark (last completed target date).</summary>
    public const string StateTaskName = "consolidation-hygiene";

    internal const int ClusterNeighbours = 4;
    internal const int BatchSize = 10;

    private readonly IHygieneMemorySource source;
    private readonly IMemoryInvalidator invalidator;
    private readonly ConsolidationLlm llm;
    private readonly MaintenanceStore store;
    private readonly Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined;
    private readonly Func<bool> memoryEnabled;
    private readonly Func<ConsolidationOptions> options;
    private readonly ConsolidationEventRecorder events;
    private readonly ILogger<MemoryHygieneStep> logger;
    private readonly ConsolidationMetrics? metrics;

    /// <summary>Creates the step.</summary>
    public MemoryHygieneStep(
        IHygieneMemorySource source,
        IMemoryInvalidator invalidator,
        ConsolidationLlm llm,
        MaintenanceStore store,
        Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined,
        Func<bool> memoryEnabled,
        Func<ConsolidationOptions> options,
        ConsolidationEventRecorder events,
        ILogger<MemoryHygieneStep> logger,
        ConsolidationMetrics? metrics = null)
    {
        this.source = source;
        this.invalidator = invalidator;
        this.llm = llm;
        this.store = store;
        this.quarantined = quarantined;
        this.memoryEnabled = memoryEnabled;
        this.options = options;
        this.events = events;
        this.logger = logger;
        this.metrics = metrics;
    }

    /// <inheritdoc />
    public string Name => ConsolidationSteps.Hygiene;

    /// <inheritdoc />
    public async Task<StepResult> RunAsync(StepContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var counts = new StepCounts();
        if (!this.memoryEnabled())
        {
            counts.Add("skipped_memory_disabled");
            return StepResult.Done(counts.Snapshot());
        }

        var options = this.options();
        var zone = context.Clock.Zone;
        var today = NightlyTaskScheduler.OwnerToday(context.Clock.UtcNow, zone);
        var parsedCursor = HygieneCursor.Parse(context.Cursor);

        // A cursor carried over from an earlier night must not skip tonight's recent memories or spend tonight's cap.
        var cursor = parsedCursor.RunId == context.RunId ? parsedCursor : HygieneCursor.StartOf(context.RunId);
        var quarantinedIds = await this.quarantined(cancellationToken).ConfigureAwait(false);
        var known = (await this.source.ListAllAsync(cancellationToken).ConfigureAwait(false))
            .Where(m => !quarantinedIds.Contains(m.MemoryId))
            .ToDictionary(m => m.MemoryId, StringComparer.Ordinal);
        var cap = options.MaxInvalidationsPerNight;
        var invalidated = cursor.Invalidated;

        if (cursor.Phase == HygieneCursor.Recent)
        {
            var lastDone = this.store.GetLastCompletedDate(StateTaskName);
            var since = ActiveHours.ToInstant(lastDone?.AddDays(1) ?? context.TargetDate, TimeOnly.MinValue, zone);
            var recent = known.Values
                .Where(m => m.UpdatedAt >= since && cursor.IsAfter(m))
                .OrderBy(m => m.UpdatedAt)
                .ThenBy(m => m.MemoryId, StringComparer.Ordinal)
                .ToList();
            foreach (var memory in recent)
            {
                if (invalidated >= cap)
                {
                    counts.Add("cap_reached");
                    break;
                }

                if (known.ContainsKey(memory.MemoryId))
                {
                    var neighbours = (await this.source.FindNeighboursAsync(memory, (float)options.HygieneMinSimilarity, ClusterNeighbours, cancellationToken).ConfigureAwait(false))
                        .Where(n => known.ContainsKey(n.MemoryId) && !string.Equals(n.MemoryId, memory.MemoryId, StringComparison.Ordinal))
                        .Select(n => known[n.MemoryId])
                        .ToList();
                    if (neighbours.Count > 0)
                    {
                        counts.Add("clusters");
                        var (stop, done) = await this.JudgeAsync([memory, .. neighbours], today, context, known, quarantinedIds, cap - invalidated, cursor, counts, cancellationToken).ConfigureAwait(false);
                        if (stop is { } status)
                        {
                            return StepResult.Stopped(status, cursor.Encode(), counts.Snapshot());
                        }

                        invalidated += done;
                    }
                }

                cursor = HygieneCursor.After(context.RunId, HygieneCursor.Recent, memory, invalidated);
            }

            cursor = new HygieneCursor(context.RunId, HygieneCursor.TimeBound, 0, string.Empty, invalidated);
        }

        var expired = known.Values
            .Where(m => cursor.IsAfter(m) && TimeBoundDetector.Detect(m.Content, m.UpdatedLocalDate(zone)) is { } match && match.Date < today)
            .OrderBy(m => m.UpdatedAt)
            .ThenBy(m => m.MemoryId, StringComparer.Ordinal)
            .ToList();
        foreach (var batch in expired.Chunk(BatchSize))
        {
            if (invalidated >= cap)
            {
                counts.Add("cap_reached");
                break;
            }

            var live = batch.Where(m => known.ContainsKey(m.MemoryId)).ToList();
            if (live.Count > 0)
            {
                counts.Add("batches");
                var (stop, done) = await this.JudgeAsync(live, today, context, known, quarantinedIds, cap - invalidated, cursor, counts, cancellationToken).ConfigureAwait(false);
                if (stop is { } status)
                {
                    return StepResult.Stopped(status, cursor.Encode(), counts.Snapshot());
                }

                invalidated += done;
            }

            cursor = HygieneCursor.After(context.RunId, HygieneCursor.TimeBound, batch[^1], invalidated);
        }

        this.store.SetLastCompletedDate(StateTaskName, context.TargetDate);
        return StepResult.Done(counts.Snapshot());
    }

    private async Task<(StepStatus? Stop, int Invalidated)> JudgeAsync(
        IReadOnlyList<HygieneMemory> batch,
        DateOnly today,
        StepContext context,
        Dictionary<string, HygieneMemory> known,
        IReadOnlySet<string> quarantinedIds,
        int remaining,
        HygieneCursor position,
        StepCounts counts,
        CancellationToken cancellationToken)
    {
        var result = await this.llm.CompleteAsync(this.Name, HygieneJudge.SystemPrompt, HygieneJudge.BuildUserPrompt(batch, today, context.Clock.Zone), context, cancellationToken).ConfigureAwait(false);
        if (result.ShouldStop)
        {
            return (result.StopStatus, 0);
        }

        if (!result.IsOk)
        {
            counts.Add("judge_failed");
            return (null, 0);
        }

        var verdicts = HygieneJudge.Parse(result.Content!, batch.Select(m => m.MemoryId).ToHashSet(StringComparer.Ordinal));
        var guarded = HygieneGuards.Apply(verdicts, batch.ToDictionary(m => m.MemoryId, StringComparer.Ordinal), quarantinedIds, today, context.Clock.Zone, remaining);
        foreach (var block in guarded.Blocked)
        {
            counts.Add("blocked_" + block.Guard);
            this.metrics?.InvalidationBlocked(block.Guard);
        }

        var done = 0;
        foreach (var invalidation in guarded.Allowed)
        {
            var memoryId = invalidation.Victim.MemoryId;
            var reason = invalidation.Reason;
            if (!await this.invalidator.InvalidateAsync(invalidation, cancellationToken).ConfigureAwait(false))
            {
                counts.Add("changed_meanwhile");
                continue;
            }

            known.Remove(memoryId);
            done++;

            // Persist the running total now: a crash before the step ends must not reset tonight's cap.
            this.store.SetStepCursor(context.RunId, this.Name, (position with { Invalidated = position.Invalidated + done }).Encode());
            counts.Add("invalidated_" + reason);
            this.metrics?.MemoryInvalidated(reason);
            await this.events.MemoryInvalidatedAsync(context.RunId, invalidation, cancellationToken).ConfigureAwait(false);
            this.LogInvalidated(memoryId, reason);
        }

        return (null, done);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] memory {MemoryId} invalidated ({Reason})")]
    private partial void LogInvalidated(string memoryId, string reason);
}
