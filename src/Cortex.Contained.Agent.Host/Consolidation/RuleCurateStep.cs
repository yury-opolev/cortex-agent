using System.Globalization;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Memory;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>
/// Content-free position of the curate step: the run it belongs to, the ops used in that run and the key of the next
/// target. A key (not an index) because consumed targets drop out of the rebuilt list.
/// </summary>
internal readonly record struct CurateCursor(long RunId, int OpsUsed, string? NextTarget)
{
    /// <summary>Parses <c>runId|opsUsed|nextTarget</c>; anything else starts over.</summary>
    public static CurateCursor Parse(string? text)
    {
        var parts = text?.Split('|', 3);
        return parts is { Length: 3 }
            && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var run)
            && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var used)
            && parts[2].Length > 0
            ? new CurateCursor(run, used, parts[2])
            : new CurateCursor(0, 0, null);
    }

    /// <summary><c>runId|opsUsed|nextTarget</c>.</summary>
    public static string Encode(long runId, int opsUsed, string nextTarget) => string.Create(CultureInfo.InvariantCulture, $"{runId}|{opsUsed}|{nextTarget}");
}

/// <summary>
/// (d) Curate (spec §2.7): open lessons grouped by target (self-notes first, then skills by name); one curator call per
/// target with the numbered file, its lessons and the last 90 days of rejected texts; ops validated in code; risk
/// classified in code; one pending proposal per target, auto-applied only when low risk and
/// <see cref="ConsolidationOptions.AutoApplyLowRisk"/>. At most <see cref="ConsolidationOptions.MaxOpsPerNight"/> ops
/// per night; lessons of targets beyond the cap stay open for the next night.
/// </summary>
public sealed partial class RuleCurateStep : IConsolidationStep
{
    internal const int MaxRejectedShown = 20;

    internal static readonly TimeSpan RejectionMemory = TimeSpan.FromDays(90);

    private readonly IRuleProposalStore store;
    private readonly IRuleTargetFiles files;
    private readonly IRefTrust trust;
    private readonly RuleProposalApplier applier;
    private readonly ConsolidationLlm llm;
    private readonly Func<ConsolidationOptions> options;
    private readonly ConsolidationEventRecorder events;
    private readonly TimeProvider time;
    private readonly ILogger<RuleCurateStep> logger;
    private readonly ConsolidationMetrics? metrics;

    /// <summary>Creates the step.</summary>
    public RuleCurateStep(
        IRuleProposalStore store,
        IRuleTargetFiles files,
        IRefTrust trust,
        RuleProposalApplier applier,
        ConsolidationLlm llm,
        Func<ConsolidationOptions> options,
        ConsolidationEventRecorder events,
        TimeProvider time,
        ILogger<RuleCurateStep> logger,
        ConsolidationMetrics? metrics = null)
    {
        this.store = store;
        this.files = files;
        this.trust = trust;
        this.applier = applier;
        this.llm = llm;
        this.options = options;
        this.events = events;
        this.time = time;
        this.logger = logger;
        this.metrics = metrics;
    }

    /// <inheritdoc />
    public string Name => ConsolidationSteps.Curate;

    /// <inheritdoc />
    public async Task<StepResult> RunAsync(StepContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var counts = new StepCounts();
        var lessons = await this.store.ListOpenLessonsAsync(cancellationToken).ConfigureAwait(false);
        if (lessons.Count == 0)
        {
            return StepResult.Done(counts.Snapshot());
        }

        var options = this.options();
        var now = this.time.GetUtcNow();
        var rejected = await this.store.ListRejectedSinceAsync(now - RejectionMemory, cancellationToken).ConfigureAwait(false);
        var rejectedHashes = rejected.SelectMany(p => p.OpHashes).ToHashSet(StringComparer.Ordinal);
        var rejectedTexts = rejected
            .SelectMany(p => p.Ops)
            .Select(op => op.NewText ?? op.OldText)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Take(MaxRejectedShown)
            .ToList();
        var groups = lessons
            .GroupBy(l => l.Target, StringComparer.Ordinal)
            .OrderBy(g => string.Equals(g.Key, RuleTargets.SelfNotes, StringComparison.Ordinal) ? 0 : 1)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .ToList();
        var cursor = CurateCursor.Parse(context.Cursor);
        var opsUsed = cursor.RunId == context.RunId ? cursor.OpsUsed : 0;
        var firstIndex = cursor.NextTarget is { } resumeKey ? groups.FindIndex(g => CompareTargets(g.Key, resumeKey) >= 0) : 0;

        for (var index = Math.Max(firstIndex, 0); index < groups.Count; index++)
        {
            var target = groups[index].Key;
            var groupLessons = groups[index].ToList();
            var lessonIds = groupLessons.Select(l => l.Id).ToList();
            var opsLeft = options.MaxOpsPerNight - opsUsed;
            if (opsLeft <= 0)
            {
                counts.Add("op_cap_reached");
                break;
            }

            var file = this.files.Read(target);
            if (file is null)
            {
                await this.store.MarkLessonsConsumedAsync(lessonIds, now, cancellationToken).ConfigureAwait(false);
                counts.Add("target_missing");
                continue;
            }

            var result = await this.llm.CompleteAsync(
                this.Name,
                ReviewPrompts.CuratorSystem(target, opsLeft),
                ReviewPrompts.CuratorUser(RuleText.Numbered(file), groupLessons, rejectedTexts),
                context,
                cancellationToken).ConfigureAwait(false);
            if (result.ShouldStop)
            {
                return StepResult.Stopped(result.StopStatus, CurateCursor.Encode(context.RunId, opsUsed, target), counts.Snapshot());
            }

            if (!result.IsOk)
            {
                counts.Add("curate_failed");
                continue;
            }

            var change = CuratorParser.Parse(result.Content!);
            var validation = ProposalValidator.Validate(file, change.Ops, ProposalLimits.Default(opsLeft), rejectedHashes);
            foreach (var dropped in validation.Dropped)
            {
                counts.Add("dropped_" + dropped.Rule);
                this.metrics?.OpDropped(dropped.Rule);
            }

            if (validation.Accepted.Count == 0)
            {
                await this.store.MarkLessonsConsumedAsync(lessonIds, now, cancellationToken).ConfigureAwait(false);
                counts.Add("no_change");
                continue;
            }

            var proposal = await this.ProposeAsync(context, target, file, change, validation.Accepted, groupLessons, options, now, cancellationToken).ConfigureAwait(false);
            await this.store.MarkLessonsConsumedAsync(lessonIds, now, cancellationToken).ConfigureAwait(false);
            opsUsed += proposal.Ops.Count;
            counts.Add("proposals");
            counts.Add("ops", proposal.Ops.Count);

            if (!string.Equals(proposal.Risk, ProposalRiskLevels.High, StringComparison.Ordinal) && options.AutoApplyLowRisk)
            {
                var outcome = await this.applier.ApproveAsync(proposal.Id, auto: true, cancellationToken).ConfigureAwait(false);
                counts.Add(outcome == ProposalDecisionOutcome.Applied ? "auto_applied" : "auto_apply_failed");
            }
        }

        return StepResult.Done(counts.Snapshot());
    }

    private static int CompareTargets(string left, string right)
    {
        var byGroup = GroupOf(left).CompareTo(GroupOf(right));
        return byGroup != 0 ? byGroup : string.CompareOrdinal(left, right);
    }

    private static int GroupOf(string target) => string.Equals(target, RuleTargets.SelfNotes, StringComparison.Ordinal) ? 0 : 1;

    private async Task<RuleProposal> ProposeAsync(
        StepContext context,
        string target,
        string file,
        CuratedChange change,
        IReadOnlyList<LineOp> accepted,
        IReadOnlyList<RuleLesson> lessons,
        ConsolidationOptions options,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var refs = lessons.SelectMany(l => l.Refs).Distinct(StringComparer.Ordinal).ToList();
        var origins = await this.trust.ClassifyAsync(refs, cancellationToken).ConfigureAwait(false);
        var risk = ProposalRiskClassifier.Classify(target, file, accepted, origins, options.FundamentalHeadingList(), lessons.Any(l => l.External));
        var opHashes = accepted.Select(RuleText.OpHash).ToList();
        var proposal = new RuleProposal
        {
            Id = EventIds.NewProposalId(),
            RunId = ConsolidationEventRecorder.RunLabel(context.RunId),
            Target = target,
            Ops = accepted,
            Rationale = change.Rationale,
            EvidenceRefs = refs,
            Risk = risk.Level,
            Factors = risk.Factors,
            BaseHash = EventHashing.Sha256Hex(file),
            TextHash = EventHashing.Sha256Hex(string.Join('\n', opHashes)),
            OpHashes = opHashes,
            State = RuleProposalStates.Pending,
            CreatedAt = now,
        };
        await this.store.AddProposalAsync(proposal, cancellationToken).ConfigureAwait(false);
        await this.events.ProposedAsync(proposal, cancellationToken).ConfigureAwait(false);
        this.metrics?.Proposal(risk.Level, RuleProposalStates.Pending);
        var proposalId = proposal.Id;
        this.LogProposed(proposalId, risk.Level);
        return proposal;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] proposal {ProposalId} created ({Risk} risk)")]
    private partial void LogProposed(string proposalId, string risk);
}
