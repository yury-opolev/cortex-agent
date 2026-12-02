using System.Globalization;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Content-free position of the verify step: the day, the next chunk, the run and the changes made in that run.</summary>
internal readonly record struct VerifyCursor(DateOnly? Date, int Chunk, long RunId, int Changes)
{
    /// <summary>Parses <c>yyyy-MM-dd|chunk|runId|changes</c>; anything else starts over.</summary>
    public static VerifyCursor Parse(string? text)
    {
        var parts = text?.Split('|');
        if (parts is { Length: 4 }
            && DateOnly.TryParseExact(parts[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var chunk)
            && long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var runId)
            && int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var changes))
        {
            return new VerifyCursor(date, chunk, runId, changes);
        }

        return new VerifyCursor(null, 0, 0, 0);
    }

    /// <summary><c>yyyy-MM-dd|chunk|runId|changes</c>.</summary>
    public static string Encode(DateOnly date, int chunk, long runId, int changes) =>
        string.Create(CultureInfo.InvariantCulture, $"{date:yyyy-MM-dd}|{chunk}|{runId}|{changes}");
}

/// <summary>
/// (c2) Memory verify (nightly dreaming, increment 1): for each owner-local day since the last verified day (≤ 3,
/// oldest first), the day's conversation is chunked like the review (no signals); for every chunk with owner messages
/// and related memories, one judge call returns a kind and a verdict per memory with the owner messages that prove it.
/// Only the owner's own words are evidence. Code guards decide (<see cref="VerifyGuards"/>, the nightly cap, the
/// re-read in <see cref="IMemoryVerifyWriter"/>). Events, logs and metrics carry ids, counts, kinds, verdicts and guard
/// names only.
/// </summary>
public sealed partial class MemoryVerifyStep : IConsolidationStep, ISkippableStep
{
    /// <summary>Maintenance task name of the last verified day.</summary>
    public const string StateTaskName = "consolidation-verify";

    internal const int MaxMessagesPerDay = 2_000;

    private const string BlockedPrefix = "blocked_";

    private readonly IReviewSource messages;
    private readonly VerifyCandidateFinder finder;
    private readonly IRefTrust trust;
    private readonly IMemoryVerifyWriter writer;
    private readonly ConsolidationLlm llm;
    private readonly MaintenanceStore store;
    private readonly Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined;
    private readonly Func<bool> memoryEnabled;
    private readonly Func<ConsolidationOptions> options;
    private readonly ConsolidationEventRecorder events;
    private readonly ILogger<MemoryVerifyStep> logger;
    private readonly ConsolidationMetrics? metrics;

    /// <summary>Creates the step.</summary>
    public MemoryVerifyStep(
        IReviewSource messages,
        VerifyCandidateFinder finder,
        IRefTrust trust,
        IMemoryVerifyWriter writer,
        ConsolidationLlm llm,
        MaintenanceStore store,
        Func<CancellationToken, Task<IReadOnlySet<string>>> quarantined,
        Func<bool> memoryEnabled,
        Func<ConsolidationOptions> options,
        ConsolidationEventRecorder events,
        ILogger<MemoryVerifyStep> logger,
        ConsolidationMetrics? metrics = null)
    {
        this.messages = messages;
        this.finder = finder;
        this.trust = trust;
        this.writer = writer;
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
    public string Name => ConsolidationSteps.Verify;

    /// <inheritdoc />
    public void MarkSkippedThrough(DateOnly day)
    {
        if (this.store.GetLastCompletedDate(StateTaskName) is not { } last || last < day)
        {
            this.store.SetLastCompletedDate(StateTaskName, day);
        }
    }

    /// <inheritdoc />
    public async Task<StepResult> RunAsync(StepContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var counts = new StepCounts();
        if (!this.memoryEnabled())
        {
            counts.Add("skipped_memory_disabled");
            this.MarkSkippedThrough(context.TargetDate);
            return StepResult.Done(counts.Snapshot());
        }

        var options = this.options();
        var zone = context.Clock.Zone;
        var today = NightlyTaskScheduler.OwnerToday(context.Clock.UtcNow, zone);
        var dates = NightlyTaskScheduler.GetMissedDates(this.store.GetLastCompletedDate(StateTaskName), today);
        var cursor = VerifyCursor.Parse(context.Cursor);

        // Changes made earlier in this run count against tonight's cap; a cursor carried from an earlier night does not.
        var changes = cursor.RunId == context.RunId ? cursor.Changes : 0;
        var quarantinedIds = await this.quarantined(cancellationToken).ConfigureAwait(false);

        foreach (var date in dates)
        {
            if (cursor.Date is { } resumeDate && date < resumeDate)
            {
                continue;
            }

            var tally = new Tally(counts);
            var rangeStart = ActiveHours.ToInstant(date, TimeOnly.MinValue, zone);
            var rangeEnd = ActiveHours.ToInstant(date.AddDays(1), TimeOnly.MinValue, zone);
            var dayMessages = await this.messages.ListConversationMessagesAsync(rangeStart, rangeEnd, MaxMessagesPerDay, cancellationToken).ConfigureAwait(false);
            var chunks = VerifyChunks.Build(dayMessages, zone);
            var start = cursor.Date == date ? cursor.Chunk : 0;
            for (var index = start; index < chunks.Count; index++)
            {
                var chunk = chunks[index];
                if (chunk.OwnerMessages.Count == 0)
                {
                    tally.Add("chunks_no_owner");
                    continue;
                }

                var candidates = await this.finder.FindAsync(chunk, quarantinedIds, options.VerifyMaxMemoriesPerChunk, options.VerifyMinQueryChars, cancellationToken).ConfigureAwait(false);
                if (candidates.Count == 0)
                {
                    tally.Add("chunks_no_memories");
                    continue;
                }

                var userPrompt = VerifyJudge.BuildUserPrompt(date, VerifyChunks.OwnerTranscript(chunk, zone), candidates, zone);
                var result = await this.llm.CompleteAsync(this.Name, VerifyJudge.SystemPrompt, userPrompt, context, cancellationToken).ConfigureAwait(false);
                if (result.ShouldStop)
                {
                    return StepResult.Stopped(result.StopStatus, VerifyCursor.Encode(date, index, context.RunId, changes), counts.Snapshot());
                }

                tally.Add("chunks");
                tally.Add("memories_checked", candidates.Count);
                if (!result.IsOk)
                {
                    tally.Add("judge_failed");
                    continue;
                }

                var verdicts = VerifyJudge.Parse(
                    result.Content!,
                    candidates.Select(c => c.Memory.MemoryId).ToHashSet(StringComparer.Ordinal),
                    chunk.OwnerMessages.Select(m => MemorySources.Message(m.Id)).ToHashSet(StringComparer.Ordinal));
                this.CountVerdicts(candidates, verdicts, tally);
                changes = await this.ApplyAsync(candidates, verdicts, chunk, date, index, context, options.MaxVerifyChangesPerNight, changes, tally, cancellationToken).ConfigureAwait(false);
            }

            this.store.SetLastCompletedDate(StateTaskName, date);
            counts.Add("days");
            this.LogDay(date, tally.Day);
        }

        return StepResult.Done(counts.Snapshot());
    }

    private void CountVerdicts(IReadOnlyList<VerifyCandidate> candidates, IReadOnlyList<VerifyVerdict> verdicts, Tally tally)
    {
        var judged = verdicts.Select(v => v.MemoryId).ToHashSet(StringComparer.Ordinal);
        tally.Add("verdict_" + VerifyVerdicts.None, candidates.Count(c => !judged.Contains(c.Memory.MemoryId)));
        foreach (var verdict in verdicts)
        {
            tally.Add("verdict_" + verdict.Verdict);
            this.metrics?.MemoryVerify(verdict.Verdict, verdict.Kind);
        }
    }

    /// <summary>Applies the guarded verdicts (spec table) and returns the run's change total.</summary>
    private async Task<int> ApplyAsync(
        IReadOnlyList<VerifyCandidate> candidates,
        IReadOnlyList<VerifyVerdict> verdicts,
        VerifyChunk chunk,
        DateOnly date,
        int index,
        StepContext context,
        int cap,
        int changes,
        Tally tally,
        CancellationToken cancellationToken)
    {
        var actionable = verdicts.Where(v => v.Verdict is not (VerifyVerdicts.None or VerifyVerdicts.Confirmed)).ToList();
        if (actionable.Count == 0)
        {
            return changes;
        }

        var ownerText = chunk.OwnerMessages.ToDictionary(m => MemorySources.Message(m.Id), m => m.Content, StringComparer.Ordinal);
        var byId = candidates.ToDictionary(c => c.Memory.MemoryId, StringComparer.Ordinal);
        var cited = actionable.SelectMany(v => v.Refs).Distinct(StringComparer.Ordinal).ToList();
        var origins = new Dictionary<string, RefOrigin>(StringComparer.Ordinal);
        if (cited.Count > 0)
        {
            var classified = await this.trust.ClassifyAsync(cited, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < cited.Count && i < classified.Count; i++)
            {
                origins[cited[i]] = classified[i];
            }
        }

        foreach (var verdict in actionable)
        {
            var candidate = byId[verdict.MemoryId];

            // Independent of the model's kind label: only a provably dated fact may be rewritten without the owner saying so,
            // and an undated one needs both the model's flag and a change phrase in a cited owner message.
            // A ref that is not an owner message of the chunk is left to the evidence guard.
            if (verdict.Verdict is VerifyVerdicts.Outdated or VerifyVerdicts.Overstated
                && !candidate.Memory.Content.StartsWith(VerifyText.FactPrefix, StringComparison.Ordinal)
                && (!verdict.ExplicitChange || (verdict.Refs.Count > 0 && verdict.Refs.All(ownerText.ContainsKey) && !VerifyChangeSignal.Present(verdict.Refs.Select(r => ownerText[r])))))
            {
                tally.Add("rule_change_ignored");
                continue;
            }

            if (VerifyGuards.Check(verdict, candidate, origins, ownerText) is { } guard)
            {
                this.Block(guard, tally);
                continue;
            }

            if (changes >= cap)
            {
                tally.Add("capped");
                this.metrics?.VerifyBlocked(VerifyGuardNames.NightlyCap);
                continue;
            }

            var wrong = verdict.Verdict == VerifyVerdicts.Wrong;
            var outcome = wrong
                ? await this.writer.InvalidateAsync(candidate.Memory, cancellationToken).ConfigureAwait(false)
                : await this.writer.UpdateAsync(new VerifyUpdate(candidate.Memory, verdict.NewText!, verdict.Refs), cancellationToken).ConfigureAwait(false);
            if (outcome == VerifyWriteOutcome.Stale)
            {
                this.Block(VerifyGuardNames.Stale, tally);
                continue;
            }

            changes++;

            // Persist the running total now, pointing past this chunk (it is applied: a resume must not re-judge it): a crash before the step ends must not reset tonight's cap.
            this.store.SetStepCursor(context.RunId, this.Name, VerifyCursor.Encode(date, index + 1, context.RunId, changes));
            var action = wrong ? VerifyActions.Invalidated : VerifyActions.Updated;
            tally.Add(action);
            if (wrong)
            {
                this.metrics?.MemoryInvalidated(HygieneReasons.Unsupported);
                await this.events.MemoryInvalidatedAsync(
                    context.RunId,
                    new HygieneInvalidation(candidate.Memory, HygieneReasons.Unsupported, null),
                    verdict.Refs,
                    cancellationToken).ConfigureAwait(false);
            }

            await this.events.MemoryVerifiedAsync(context.RunId, verdict.MemoryId, verdict.Kind, verdict.Verdict, action, verdict.Refs, cancellationToken).ConfigureAwait(false);
            var memoryId = verdict.MemoryId;
            var kind = verdict.Kind;
            var verdictName = verdict.Verdict;
            this.LogChanged(memoryId, action, kind, verdictName);
        }

        return changes;
    }

    private void Block(string guard, Tally tally)
    {
        tally.Add(BlockedPrefix + guard);
        this.metrics?.VerifyBlocked(guard);
    }

    private void LogDay(DateOnly date, StepCounts day)
    {
        var chunks = day.Get("chunks");
        var memoriesChecked = day.Get("memories_checked");
        var confirmed = day.Get("verdict_confirmed");
        var outdated = day.Get("verdict_outdated");
        var overstated = day.Get("verdict_overstated");
        var wrong = day.Get("verdict_wrong");
        var none = day.Get("verdict_none");
        var ruleChangeIgnored = day.Get("rule_change_ignored");
        var capped = day.Get("capped");
        var changes = day.Get(VerifyActions.Updated) + day.Get(VerifyActions.Invalidated);
        var drops = day.Snapshot().Where(p => p.Key.StartsWith(BlockedPrefix, StringComparison.Ordinal) && p.Value > 0).ToList();
        var blocked = drops.Sum(p => p.Value);
        this.LogDayVerified(date, chunks, memoriesChecked, confirmed, outdated, overstated, wrong, none, ruleChangeIgnored, blocked, capped, changes);
        foreach (var (name, count) in drops)
        {
            var guard = name[BlockedPrefix.Length..];
            this.LogGuardDrops(date, guard, count);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "[consolidation] verified {Date}: {Chunks} chunk(s), {MemoriesChecked} memories checked; confirmed {Confirmed}, outdated {Outdated}, overstated {Overstated}, wrong {Wrong}, none {None}; rule changes ignored {RuleChangeIgnored}, blocked {Blocked}, capped {Capped}, changes {Changes}")]
    private partial void LogDayVerified(DateOnly date, int chunks, int memoriesChecked, int confirmed, int outdated, int overstated, int wrong, int none, int ruleChangeIgnored, int blocked, int capped, int changes);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] memory {MemoryId} {Action} ({Kind}, {Verdict})")]
    private partial void LogChanged(string memoryId, string action, string kind, string verdict);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] verify {Date}: guard {Guard} dropped {Count} change(s)")]
    private partial void LogGuardDrops(DateOnly date, string guard, int count);

    /// <summary>Counts of the attempt and of the current day.</summary>
    private sealed class Tally(StepCounts run)
    {
        public StepCounts Day { get; } = new();

        public void Add(string name, int amount = 1)
        {
            run.Add(name, amount);
            this.Day.Add(name, amount);
        }
    }
}
