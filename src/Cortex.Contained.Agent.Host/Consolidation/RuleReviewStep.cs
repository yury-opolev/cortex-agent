using System.Collections.Frozen;
using System.Globalization;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Content-free position of the review step: the day being reviewed and the next chunk.</summary>
internal readonly record struct ReviewCursor(DateOnly? Date, int Chunk)
{
    /// <summary>Parses <c>yyyy-MM-dd|chunk</c>; anything else starts over.</summary>
    public static ReviewCursor Parse(string? text)
    {
        var parts = text?.Split('|');
        if (parts is { Length: 2 }
            && DateOnly.TryParseExact(parts[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var chunk))
        {
            return new ReviewCursor(date, chunk);
        }

        return new ReviewCursor(null, 0);
    }

    /// <summary><c>yyyy-MM-dd|chunk</c>.</summary>
    public static string Encode(DateOnly date, int chunk) => string.Create(CultureInfo.InvariantCulture, $"{date:yyyy-MM-dd}|{chunk}");
}

/// <summary>
/// (d) Daily review, lessons pass (spec §2.7): for each owner-local day since the last completed review (≤ 3, oldest
/// first), the day's owner/assistant messages and relevant signals (reply failures, mutes, muted suppressions, memory
/// invalidations, applied rules) are chunked; one reviewer call per chunk extracts lessons, which are stored for the
/// curator. A day is marked reviewed when all its chunks are done.
/// </summary>
public sealed partial class RuleReviewStep : IConsolidationStep, ISkippableStep
{
    /// <summary>Maintenance task name of the last reviewed day.</summary>
    public const string StateTaskName = "consolidation-review";

    internal const int MaxMessagesPerDay = 2_000;
    internal const int MaxSignalsPerDay = 200;

    /// <summary>Deliveries with values not found in their run's data, reviewed per day at most.</summary>
    internal const int MaxGroundingSignalsPerDay = 50;

    private static readonly string[] SignalTypes =
        [EventTypes.ReplyOutcome, EventTypes.NotifyMuteAdded, EventTypes.NotifySuppressed, EventTypes.MemoryInvalidated, EventTypes.RuleApplied];

    private static readonly FrozenSet<string> FailureOutcomes = FrozenSet.ToFrozenSet(
        [ReplyOutcomes.Empty, ReplyOutcomes.ErrorNotice, ReplyOutcomes.ReplyFailed, "fallback_text", "fallback_notice"],
        StringComparer.Ordinal);

    private readonly IReviewSource messages;
    private readonly IEventQuery events;
    private readonly IRuleProposalStore store;
    private readonly IRuleTargetFiles files;
    private readonly ConsolidationLlm llm;
    private readonly MaintenanceStore maintenance;
    private readonly TimeProvider time;
    private readonly ILogger<RuleReviewStep> logger;

    /// <summary>Creates the step.</summary>
    public RuleReviewStep(
        IReviewSource messages,
        IEventQuery events,
        IRuleProposalStore store,
        IRuleTargetFiles files,
        ConsolidationLlm llm,
        MaintenanceStore maintenance,
        TimeProvider time,
        ILogger<RuleReviewStep> logger)
    {
        this.messages = messages;
        this.events = events;
        this.store = store;
        this.files = files;
        this.llm = llm;
        this.maintenance = maintenance;
        this.time = time;
        this.logger = logger;
    }

    /// <inheritdoc />
    public string Name => ConsolidationSteps.Review;

    /// <summary>True for signals worth reviewing (failed replies, muted suppressions, every mute/invalidation/applied rule).</summary>
    internal static bool IsRelevantSignal(EventRecord signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        return signal.Type switch
        {
            EventTypes.ReplyOutcome => signal.Payload["outcome"]?.GetValue<string>() is { } outcome && FailureOutcomes.Contains(outcome),
            EventTypes.NotifySuppressed => string.Equals(signal.Payload["reason"]?.GetValue<string>(), NotifyReasons.Muted, StringComparison.Ordinal),
            EventTypes.DeliveryAttempted => GroundingSpanCodec.Decode(signal.Payload["grounding"]) is { Ungrounded: > 0 },
            _ => true,
        };
    }

    /// <inheritdoc />
    public void MarkSkippedThrough(DateOnly day)
    {
        if (this.maintenance.GetLastCompletedDate(StateTaskName) is not { } last || last < day)
        {
            this.maintenance.SetLastCompletedDate(StateTaskName, day);
        }
    }

    /// <inheritdoc />
    public async Task<StepResult> RunAsync(StepContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var counts = new StepCounts();
        var zone = context.Clock.Zone;
        var today = NightlyTaskScheduler.OwnerToday(context.Clock.UtcNow, zone);
        var dates = NightlyTaskScheduler.GetMissedDates(this.maintenance.GetLastCompletedDate(StateTaskName), today);
        var cursor = ReviewCursor.Parse(context.Cursor);
        var skills = this.files.ListSkills();
        var system = ReviewPrompts.ReviewerSystem(skills);

        foreach (var date in dates)
        {
            if (cursor.Date is { } resumeDate && date < resumeDate)
            {
                continue;
            }

            var rangeStart = ActiveHours.ToInstant(date, TimeOnly.MinValue, zone);
            var rangeEnd = ActiveHours.ToInstant(date.AddDays(1), TimeOnly.MinValue, zone);
            var dayMessages = await this.messages.ListConversationMessagesAsync(rangeStart, rangeEnd, MaxMessagesPerDay, cancellationToken).ConfigureAwait(false);
            var signals = (await this.events.ListByTypesAsync(SignalTypes, rangeStart, rangeEnd, MaxSignalsPerDay, cancellationToken).ConfigureAwait(false))
                .Concat(await this.events.ListUngroundedDeliveriesAsync(rangeStart, rangeEnd, MaxGroundingSignalsPerDay, cancellationToken).ConfigureAwait(false))
                .Where(IsRelevantSignal)
                .ToList();
            var chunks = ReviewTranscript.Build(dayMessages, signals, zone);
            var start = cursor.Date == date ? cursor.Chunk : 0;
            for (var index = start; index < chunks.Count; index++)
            {
                var chunk = chunks[index];
                var result = await this.llm.CompleteAsync(this.Name, system, ReviewPrompts.ReviewerUser(date, chunk.Text), context, cancellationToken).ConfigureAwait(false);
                if (result.ShouldStop)
                {
                    return StepResult.Stopped(result.StopStatus, ReviewCursor.Encode(date, index), counts.Snapshot());
                }

                counts.Add("chunks");
                if (!result.IsOk)
                {
                    counts.Add("review_failed");
                    continue;
                }

                var parsed = LessonParser.Parse(result.Content!, chunk.Refs.ToHashSet(StringComparer.Ordinal), skills);
                if (parsed.Count == 0)
                {
                    continue;
                }

                var now = this.time.GetUtcNow();
                var runLabel = ConsolidationEventRecorder.RunLabel(context.RunId);
                await this.store.AddLessonsAsync(
                    [.. parsed.Select(lesson => new RuleLesson
                    {
                        Id = EventIds.NewLessonId(),
                        RunId = runLabel,
                        TargetDate = date,
                        Kind = lesson.Kind,
                        Target = lesson.Target,
                        Text = lesson.Text,
                        Refs = lesson.Refs,
                        External = chunk.HasNonOwnerContent,
                        CreatedAt = now,
                    })],
                    cancellationToken).ConfigureAwait(false);
                counts.Add("lessons", parsed.Count);
            }

            this.maintenance.SetLastCompletedDate(StateTaskName, date);
            counts.Add("days");
            var lessonCount = counts.Get("lessons");
            this.LogDayReviewed(date, lessonCount);
        }

        return StepResult.Done(counts.Snapshot());
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] reviewed {Date}: {Lessons} lesson(s) so far")]
    private partial void LogDayReviewed(DateOnly date, int lessons);
}
