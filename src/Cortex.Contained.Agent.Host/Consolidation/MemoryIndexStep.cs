using Cortex.Contained.Agent.Host.MemoryIndex;
using Cortex.Contained.Agent.Host.RichPrompt;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>
/// (c3) Memory index (Phase 3): one call groups the titles of every non-quarantined memory into a compact topic map
/// (<c>- topic: keyword, …</c>) that the prompt shows on every turn, so the agent knows when a memory search is worth doing.
/// Memory disabled → the index is cleared without a call; an unchanged set of (id, title) pairs (SHA-256 fingerprint) → no
/// call; zero memories → an empty index without a call. Code validates the output (<see cref="MemoryIndexValidator"/>) and
/// keeps the previous index on any failure; nothing is truncated. Writes are optimistic, so a reset during the call drops
/// the build. Logs, counters and metrics carry counts, versions and rule names only.
/// </summary>
public sealed partial class MemoryIndexStep : IConsolidationStep
{
    private const string CounterPrefix = "index_";

    private readonly IMemoryIndexSource source;
    private readonly IMemoryIndexStore store;
    private readonly ConsolidationLlm llm;
    private readonly Func<bool> memoryEnabled;
    private readonly Func<ConsolidationOptions> options;
    private readonly ILogger<MemoryIndexStep> logger;
    private readonly ConsolidationMetrics? metrics;
    private readonly RichPromptGeneration? richPrompt;

    /// <summary>Creates the step; <paramref name="richPrompt"/> (optional) is invalidated after every run (the nightly refresh of the rich system prompt).</summary>
    public MemoryIndexStep(
        IMemoryIndexSource source,
        IMemoryIndexStore store,
        ConsolidationLlm llm,
        Func<bool> memoryEnabled,
        Func<ConsolidationOptions> options,
        ILogger<MemoryIndexStep> logger,
        ConsolidationMetrics? metrics = null,
        RichPromptGeneration? richPrompt = null)
    {
        this.richPrompt = richPrompt;
        this.source = source;
        this.store = store;
        this.llm = llm;
        this.memoryEnabled = memoryEnabled;
        this.options = options;
        this.logger = logger;
        this.metrics = metrics;
    }

    /// <inheritdoc />
    public string Name => ConsolidationSteps.Index;

    /// <inheritdoc />
    public async Task<StepResult> RunAsync(StepContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            return await this.RunCoreAsync(context, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Whatever the outcome: new memories, retags and skill edits of the day reach the rich system prompt once a night.
            this.richPrompt?.Invalidate(RichPromptRefreshReasons.Nightly);
        }
    }

    private async Task<StepResult> RunCoreAsync(StepContext context, CancellationToken cancellationToken)
    {
        var counts = new StepCounts();
        var latest = await this.store.GetLatestMemoryIndexAsync(cancellationToken).ConfigureAwait(false);
        if (!this.memoryEnabled())
        {
            counts.Add("skipped_memory_disabled");
            if (latest is { IsMarker: false })
            {
                var deleted = await this.store.ClearMemoryIndexAsync(MemoryIndexClearReasons.MemoryDisabled, context.Clock.UtcNow, cancellationToken).ConfigureAwait(false);
                this.Count(counts, MemoryIndexOutcomes.Cleared);
                this.LogCleared(deleted);
            }

            return StepResult.Done(counts.Snapshot());
        }

        var titles = await this.source.ListTitlesAsync(cancellationToken).ConfigureAwait(false);
        counts.Add("memories", titles.Count);
        var fingerprint = MemoryIndexTitles.Fingerprint(titles);
        var current = latest is { IsMarker: false } ? latest : null;
        if (current is not null && string.Equals(current.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            this.Count(counts, MemoryIndexOutcomes.Unchanged);
            this.LogUnchanged(current.Version, titles.Count);
            return StepResult.Done(counts.Snapshot());
        }

        var expected = latest?.Version ?? 0;
        if (titles.Count == 0)
        {
            counts.Add("index_empty");
            await this.WriteAsync(new MemoryIndexVersion(expected + 1, string.Empty, fingerprint, 0, context.Clock.UtcNow, MemoryIndexSources.Nightly), expected, counts, cancellationToken).ConfigureAwait(false);
            return StepResult.Done(counts.Snapshot());
        }

        var userPrompt = MemoryIndexPrompt.BuildUserPrompt(current?.Content ?? string.Empty, titles);
        var result = await this.AskAsync(userPrompt, context, cancellationToken).ConfigureAwait(false);
        if (result.ShouldStop)
        {
            return StepResult.Stopped(result.StopStatus, null, counts.Snapshot());
        }

        if (!result.IsOk)
        {
            this.Count(counts, MemoryIndexOutcomes.Failed);
            return StepResult.Done(counts.Snapshot());
        }

        var validation = this.Validate(result, titles);
        var rejectedChars = result.Content!.Length;
        if (!validation.IsValid)
        {
            // One retry that names the broken rule (never the rejected text).
            var firstRule = validation.Rule!;
            counts.Add("index_retried");
            counts.Add("index_retry_" + firstRule);
            this.LogRetry(firstRule);
            var retry = await this.AskAsync(MemoryIndexPrompt.BuildRetryPrompt(userPrompt, firstRule), context, cancellationToken).ConfigureAwait(false);
            if (retry.Status == ConsolidationLlmStatus.BudgetExhausted)
            {
                // The first answer stays rejected; the budget ending is not a reason to stop the night.
            }
            else if (retry.ShouldStop)
            {
                return StepResult.Stopped(retry.StopStatus, null, counts.Snapshot());
            }
            else if (!retry.IsOk)
            {
                this.Count(counts, MemoryIndexOutcomes.Failed);
                return StepResult.Done(counts.Snapshot());
            }
            else
            {
                validation = this.Validate(retry, titles);
                rejectedChars = retry.Content!.Length;
            }
        }

        if (!validation.IsValid)
        {
            var rule = validation.Rule!;
            this.Count(counts, MemoryIndexOutcomes.Rejected);
            counts.Add(CounterPrefix + MemoryIndexOutcomes.Rejected + "_" + rule);
            this.LogRejected(rule, rejectedChars, expected);
            return StepResult.Done(counts.Snapshot());
        }

        // A memory may have been deleted or retitled during the call (its prune found nothing to do yet, so the version did not
        // change): drop what the current titles no longer support before storing. The fingerprint stays that of the titles
        // the build started from, so the next night sees the change.
        var content = validation.Content;
        var freshTitles = await this.source.ListTitlesAsync(cancellationToken).ConfigureAwait(false);
        var pruned = MemoryIndexPruner.Prune(content, freshTitles);
        if (!string.Equals(pruned, content, StringComparison.Ordinal))
        {
            counts.Add("index_pruned_before_write");
            content = pruned;
        }

        await this.WriteAsync(new MemoryIndexVersion(expected + 1, content, fingerprint, titles.Count, context.Clock.UtcNow, MemoryIndexSources.Nightly), expected, counts, cancellationToken).ConfigureAwait(false);
        return StepResult.Done(counts.Snapshot());
    }

    private Task<ConsolidationLlmResult> AskAsync(string userPrompt, StepContext context, CancellationToken cancellationToken) =>
        this.llm.CompleteAsync(this.Name, MemoryIndexPrompt.SystemPrompt, userPrompt, context, MemoryIndexPrompt.MaxOutputTokens, cancellationToken);

    private MemoryIndexValidation Validate(ConsolidationLlmResult answer, IReadOnlyList<MemoryIndexTitle> titles) =>
        MemoryIndexValidator.Validate(answer.Content!, titles, this.options().MemoryIndexRunawayChars, answer.FinishReason);

    private async Task WriteAsync(MemoryIndexVersion version, int expected, StepCounts counts, CancellationToken cancellationToken)
    {
        if (!await this.store.TryWriteMemoryIndexAsync(version, expected, cancellationToken).ConfigureAwait(false))
        {
            this.Count(counts, MemoryIndexOutcomes.Conflict);
            this.LogConflict(expected);
            return;
        }

        this.Count(counts, MemoryIndexOutcomes.Built);
        var lines = version.Content.Length == 0 ? 0 : version.Content.Split('\n').Length;
        this.LogBuilt(version.Version, version.MemoryCount, lines, version.Content.Length);
    }

    private void Count(StepCounts counts, string outcome)
    {
        counts.Add(CounterPrefix + outcome);
        this.metrics?.MemoryIndex(outcome);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] memory index v{Version} built from {MemoryCount} memories: {Lines} topic line(s), {Chars} chars")]
    private partial void LogBuilt(int version, int memoryCount, int lines, int chars);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] memory index v{Version} unchanged ({MemoryCount} memories, same titles)")]
    private partial void LogUnchanged(int version, int memoryCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] memory index answer rejected by rule {Rule}; retrying once")]
    private partial void LogRetry(string rule);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[consolidation] memory index output rejected by rule {Rule} ({Chars} chars); v{Version} kept")]
    private partial void LogRejected(string rule, int chars, int version);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] memory index build dropped: cleared during the call (expected v{Expected})")]
    private partial void LogConflict(int expected);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] memory disabled: memory index cleared ({Deleted} version(s))")]
    private partial void LogCleared(int deleted);
}
