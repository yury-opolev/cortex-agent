using System.Globalization;
using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>
/// Content-free consolidation events (spec §5): author <c>system</c>, run <c>nightly:{runId}</c>, ids, enums and counts
/// only — never memory text, lessons, rationale or file content. Best effort: a failed append is logged.
/// </summary>
public sealed partial class ConsolidationEventRecorder
{
    private readonly IEventLog log;
    private readonly TimeProvider time;
    private readonly ILogger<ConsolidationEventRecorder> logger;
    private readonly IStorageState? storage;

    /// <summary>Creates the recorder; with <paramref name="storage"/> it never waits for a storage key.</summary>
    public ConsolidationEventRecorder(IEventLog log, TimeProvider time, ILogger<ConsolidationEventRecorder> logger, IStorageState? storage = null)
    {
        this.log = log;
        this.time = time;
        this.logger = logger;
        this.storage = storage;
    }

    /// <summary>The event run id of maintenance run <paramref name="runId"/>.</summary>
    public static string RunLabel(long runId) => string.Create(CultureInfo.InvariantCulture, $"nightly:{runId}");

    /// <summary><c>consolidation_run{runId, targetDate, status, steps:{name:{status, llmCalls, counts}}}</c>.</summary>
    public Task RunAsync(long runId, DateOnly targetDate, string status, IReadOnlyList<MaintenanceStepRecord> steps, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var stepsJson = new JsonObject();
        foreach (var step in steps)
        {
            stepsJson[step.Step] = new JsonObject
            {
                ["status"] = step.Status,
                ["llmCalls"] = step.LlmCalls,
                ["counts"] = ParseCounts(step.CountsJson),
            };
        }

        var payload = new JsonObject
        {
            ["runId"] = runId,
            ["targetDate"] = targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["status"] = status,
            ["steps"] = stepsJson,
        };
        return this.AppendAsync(EventTypes.ConsolidationRun, RunLabel(runId), payload, cancellationToken);
    }

    private static JsonObject ParseCounts(string? json) =>
        json is null ? new JsonObject() : JsonNode.Parse(json) as JsonObject ?? new JsonObject();

    private async Task AppendAsync(string type, string? runLabel, JsonObject payload, CancellationToken cancellationToken)
    {
        if (this.storage is { CanServeWithoutWaiting: false })
        {
            this.LogSkipped(type);
            return;
        }

        try
        {
            await this.log.AppendAsync(
                new EventDraft(type, AuthorKinds.System) { RunId = runLabel, Ts = this.time.GetUtcNow(), Payload = payload },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var errorType = ex.GetType().Name;
            this.LogFailed(type, errorType);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Skipped recording {Type}: storage is not open")]
    private partial void LogSkipped(string type);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not record {Type}: {ErrorType}")]
    private partial void LogFailed(string type, string errorType);

    /// <summary>
    /// <c>memory_invalidated{memoryId, reason, sources, evidenceRefs, supersededBy?}</c>: the victim's source refs (so
    /// the fact can be re-derived from history) and the survivor's refs (why). Never memory text.
    /// </summary>
    public Task MemoryInvalidatedAsync(long runId, HygieneInvalidation invalidation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invalidation);
        return this.MemoryInvalidatedAsync(runId, invalidation, invalidation.Survivor?.Sources ?? [], cancellationToken);
    }

    /// <summary><c>memory_invalidated</c> with explicit <paramref name="evidenceRefs"/> (memory_verify: the owner messages it cited).</summary>
    public Task MemoryInvalidatedAsync(long runId, HygieneInvalidation invalidation, IReadOnlyList<string> evidenceRefs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invalidation);
        ArgumentNullException.ThrowIfNull(evidenceRefs);
        var payload = new JsonObject
        {
            ["memoryId"] = invalidation.Victim.MemoryId,
            ["reason"] = invalidation.Reason,
            ["sources"] = RefArray(invalidation.Victim.Sources),
            ["evidenceRefs"] = RefArray(evidenceRefs),
        };
        if (invalidation.Survivor is { } survivor)
        {
            payload["supersededBy"] = survivor.MemoryId;
        }

        return this.AppendAsync(EventTypes.MemoryInvalidated, RunLabel(runId), payload, cancellationToken);
    }

    /// <summary><c>memory_verified{memoryId, kind, verdict, action, refs}</c>: one memory_verify change (never memory or new text).</summary>
    public Task MemoryVerifiedAsync(long runId, string memoryId, string kind, string verdict, string action, IReadOnlyList<string> refs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(refs);
        var payload = new JsonObject
        {
            ["memoryId"] = memoryId,
            ["kind"] = kind,
            ["verdict"] = verdict,
            ["action"] = action,
            ["refs"] = RefArray(refs),
        };
        return this.AppendAsync(EventTypes.MemoryVerified, RunLabel(runId), payload, cancellationToken);
    }

    private static JsonArray RefArray(IEnumerable<string> references) =>
        new([.. references.Take(MemorySources.MaxSources).Select(r => (JsonNode?)JsonValue.Create(r))]);

    /// <summary><c>rule_proposed{proposalId, target, opCount, risk, flags}</c> (never the ops or rationale).</summary>
    public Task ProposedAsync(RuleProposal proposal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var payload = new JsonObject
        {
            ["proposalId"] = proposal.Id,
            ["target"] = proposal.Target,
            ["opCount"] = proposal.Ops.Count,
            ["risk"] = proposal.Risk,
            ["flags"] = new JsonObject
            {
                ["skill"] = proposal.Factors.Skill,
                ["edit"] = proposal.Factors.Edit,
                ["modal"] = proposal.Factors.Modal,
                ["fundamental"] = proposal.Factors.Fundamental,
                ["external"] = proposal.Factors.External,
            },
        };
        return this.AppendAsync(EventTypes.RuleProposed, proposal.RunId, payload, cancellationToken);
    }

    /// <summary><c>rule_proposal_decided{proposalId, decision, by}</c>; by = owner, auto, expiry or stale.</summary>
    public Task DecidedAsync(string proposalId, string decision, string decidedBy, CancellationToken cancellationToken) =>
        this.AppendAsync(
            EventTypes.RuleProposalDecided,
            null,
            new JsonObject { ["proposalId"] = proposalId, ["decision"] = decision, ["by"] = decidedBy },
            cancellationToken);

    /// <summary><c>rule_applied{proposalId, target, auto}</c>.</summary>
    public Task AppliedAsync(string proposalId, string target, bool auto, CancellationToken cancellationToken) =>
        this.AppendAsync(
            EventTypes.RuleApplied,
            null,
            new JsonObject { ["proposalId"] = proposalId, ["target"] = target, ["auto"] = auto },
            cancellationToken);
}
