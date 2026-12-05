using System.Diagnostics;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>
/// Owns conversation compaction: the rolling-digest compaction (<see cref="CompactConversationAsync"/>,
/// called from the idle, tool-loop, manual and seeded trigger sites), the context-overflow
/// <see cref="EmergencyCompactAsync"/>, the <see cref="ShouldCompact"/> token check and the
/// extraction-buffer flush that precedes every compaction (<see cref="FlushExtractionBuffer"/>).
/// <para>
/// Compaction evicts the oldest turns (keeping the recent window verbatim), merges them into the
/// conversation's <see cref="ConversationDigest"/> with one LLM call, stores the digest FIRST and only
/// then rewrites the session history — a crash in between duplicates context, never loses it. A failed
/// merge keeps the previous digest text, records the evicted run as a gap and still evicts.
/// </para>
/// </summary>
internal sealed partial class CompactionOrchestrator
{
    /// <summary>
    /// Compaction triggers when prompt tokens reach this fraction of the context window.
    /// </summary>
    internal const double CompactionThreshold = 0.65;

    /// <summary>Fallback context window when the model's actual limit is unknown.</summary>
    private const int FallbackContextWindow = 128_000;

    /// <summary>Smallest evicted segment worth a merge outside the emergency path.</summary>
    private const int MinSegmentMessages = 4;

    private static readonly Tools.ChannelConversationResolver ConversationResolver = new();

    private readonly IModelProvider modelProvider;
    private readonly Memory.MemoryExtractionService? memoryExtraction;
    private readonly Memory.MemorySettingsStore? memorySettingsStore;
    private readonly IOptionsMonitor<ConversationCompactionConfig>? compactionOptions;
    private readonly IOptionsMonitor<ImageAgingConfig> imageAgingOptions;
    private readonly IImageDescriber? imageDescriber;
    private readonly IConversationDigestStore digests;
    private readonly OwnerClock clock;
    private readonly DigestMerger merger;
    private readonly ILogger<CompactionOrchestrator> logger;

    public CompactionOrchestrator(
        ILlmClient llmClient,
        IModelProvider modelProvider,
        IOptionsMonitor<ImageAgingConfig> imageAgingOptions,
        ILogger<CompactionOrchestrator> logger,
        Memory.MemoryExtractionService? memoryExtraction = null,
        IOptionsMonitor<ConversationCompactionConfig>? compactionOptions = null,
        IImageDescriber? imageDescriber = null,
        Memory.MemorySettingsStore? memorySettingsStore = null,
        IConversationDigestStore? digests = null,
        OwnerClock? ownerClock = null)
    {
        this.modelProvider = modelProvider;
        this.imageAgingOptions = imageAgingOptions;
        this.logger = logger;
        this.memoryExtraction = memoryExtraction;
        this.compactionOptions = compactionOptions;
        this.imageDescriber = imageDescriber;
        this.memorySettingsStore = memorySettingsStore;
        this.digests = digests ?? new InMemoryConversationDigestStore();
        this.clock = ownerClock ?? new OwnerClock(TimeProvider.System, TimeZoneInfo.Utc, stampEnabled: false);
        this.merger = new DigestMerger(llmClient, modelProvider, this.clock.Zone);
    }

    /// <summary>Whether a background memory-extraction pipeline is wired up.</summary>
    public bool HasMemoryExtraction => this.memoryExtraction is not null;

    private int ContextWindow => this.modelProvider.ContextWindow > 0 ? this.modelProvider.ContextWindow : FallbackContextWindow;

    /// <summary>
    /// Flushes the extraction buffer to the background extraction service.
    /// Called only before compaction — during active conversation all
    /// information is already present in the context window.
    /// </summary>
    public void FlushExtractionBuffer(AgentSession session, string conversationId)
    {
        if (this.memorySettingsStore is { IsMemoryEnabled: false })
        {
            // Memory disabled — discard buffered entries instead of extracting.
            _ = session.DrainExtractionBuffer();
            return;
        }

        var entries = session.DrainExtractionBuffer();
        if (entries.Count == 0)
        {
            return;
        }

        this.memoryExtraction!.EnqueueBatch(
            entries,
            this.modelProvider.MemoryModel,
            conversationId);

        this.LogExtractionFlushed(conversationId, entries.Count);
    }

    /// <summary>
    /// Waits for the background extraction pipeline to drain. No-op when no
    /// extraction pipeline is wired up.
    /// </summary>
    public ValueTask WaitForExtractionIdleAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (this.memoryExtraction is null)
        {
            return ValueTask.CompletedTask;
        }

        return new ValueTask(this.memoryExtraction.WaitForIdleAsync(timeout, cancellationToken));
    }

    /// <summary>
    /// Determines whether compaction should be triggered based on actual token usage.
    /// </summary>
    public bool ShouldCompact(AgentSession session)
    {
        if (session.LastPromptTokens <= 0)
        {
            return false;
        }

        var threshold = (int)(this.ContextWindow * CompactionThreshold);
        return session.LastPromptTokens >= threshold;
    }

    /// <summary>
    /// Evicts the turns older than the recent window into the conversation digest (see the class
    /// remarks). No-op for short conversations (fewer than 6 messages or fewer than 4 evictable messages).
    /// Never throws for storage or provider failures.
    /// </summary>
    public async Task CompactConversationAsync(AgentSession session, CancellationToken cancellationToken) =>
        await this.CompactCoreAsync(session, emergency: false, MinSegmentMessages, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Nightly maintenance compaction (background consolidation, spec §2.5): the same flow as
    /// <see cref="CompactConversationAsync"/>, but only when at least <paramref name="minSegmentMessages"/> (never fewer
    /// than 4) messages lie beyond the recent window. The extraction buffer is flushed first, as at every trigger site.
    /// </summary>
    public Task<MaintenanceCompactionOutcome> CompactForMaintenanceAsync(AgentSession session, int minSegmentMessages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (this.memoryExtraction is not null)
        {
            this.FlushExtractionBuffer(session, session.ConversationId);
        }

        return this.CompactCoreAsync(session, emergency: false, Math.Max(MinSegmentMessages, minSegmentMessages), cancellationToken);
    }

    /// <summary>
    /// Part B compaction (spec "smaller verbatim window"): evicts into the digest so that the verbatim window ends up at about
    /// half of <paramref name="recentWindowTokens"/> — the newest whole turns up to that budget, always at least the newest
    /// turn — in one step well below the soft budget, so the cached history prefix stays stable until the budget is reached
    /// again. Hysteresis: nothing is merged (and the extraction buffer is not flushed) unless the evictable part is at least
    /// half of <paramref name="recentWindowTokens"/> and at least the maintenance minimum of messages.
    /// </summary>
    public Task<MaintenanceCompactionOutcome> CompactForRecentWindowAsync(AgentSession session, int recentWindowTokens, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var keepBudget = recentWindowTokens / 2;
        var conversation = session.GetHistory().SkipWhile(m => m.Role == "system").ToList();
        var config = this.compactionOptions?.CurrentValue ?? new ConversationCompactionConfig();
        var (segment, _) = EvictionSplitter.Split(conversation, config.PreserveRecentTurns, keepBudget);
        if (segment.Count < MinSegmentMessages || TokenEstimator.EstimateTokens(segment) < keepBudget)
        {
            return Task.FromResult(MaintenanceCompactionOutcome.TooShort);
        }

        if (this.memoryExtraction is not null)
        {
            this.FlushExtractionBuffer(session, session.ConversationId);
        }

        return this.CompactCoreAsync(session, emergency: false, MinSegmentMessages, cancellationToken, keepBudget);
    }

    /// <summary>How many messages a compaction would evict now (beyond the recent window).</summary>
    public int CountEvictable(AgentSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var conversation = session.GetHistory().SkipWhile(m => m.Role == "system").ToList();
        var config = this.compactionOptions?.CurrentValue ?? new ConversationCompactionConfig();
        var (segment, _) = EvictionSplitter.Split(conversation, config.PreserveRecentTurns, (int)(this.ContextWindow * config.PreserveBudgetRatio));
        return segment.Count;
    }

    /// <summary>
    /// Emergency compaction triggered by a context overflow error from the LLM.
    /// Strips media (images) from all messages in the session history, truncates
    /// oversized tool results, and — only if the stripped history is still too
    /// large for the context window — runs the digest compaction, which always
    /// evicts (the fallback evicts even when the merge fails).
    /// <para>
    /// The conditional eviction is important: most 413 errors are HTTP body size failures driven by
    /// base64-encoded images, not token-count overflow. Stripping alone shrinks the payload enough
    /// and keeps the recent verbatim detail the user is still asking about.
    /// </para>
    /// </summary>
    public async Task EmergencyCompactAsync(AgentSession session, CancellationToken cancellationToken)
    {
        this.LogEmergencyCompactionStarting(session.ConversationId);
        this.LogEmergencyCompactionDescriber(session.ConversationId, this.imageDescriber is not null);

        // Step 1: Strip images and truncate large tool results in-place
        var history = session.GetHistory();
        var stripped = await ContextManager.StripMediaAsync(
            history,
            this.imageAgingOptions.CurrentValue,
            this.imageDescriber,
            cancellationToken).ConfigureAwait(false);
        session.RewriteHistory(stripped);

        // Step 2: Only evict if stripping wasn't enough to get under the normal compaction threshold.
        var contextWindow = this.ContextWindow;
        var strippedTokens = TokenEstimator.EstimateTokens(stripped);
        if (AgentRuntime.StripAloneSufficient(strippedTokens, contextWindow))
        {
            this.LogEmergencyCompactionStripSufficient(session.ConversationId, strippedTokens, (int)(contextWindow * CompactionThreshold));
            this.LogEmergencyCompactionCompleted(session.ConversationId, session.MessageCount);
            return;
        }

        await this.CompactCoreAsync(session, emergency: true, 1, cancellationToken).ConfigureAwait(false);

        this.LogEmergencyCompactionCompleted(session.ConversationId, session.MessageCount);
    }

    private async Task<MaintenanceCompactionOutcome> CompactCoreAsync(AgentSession session, bool emergency, int minSegmentMessages, CancellationToken cancellationToken, int? windowBudgetTokens = null)
    {
        var (history, epoch) = session.GetHistoryWithEpoch();
        if (!emergency && history.Count < 6)
        {
            return MaintenanceCompactionOutcome.TooShort;
        }

        // System messages are never kept: PromptAssembler builds the system prompt fresh each call.
        var systemCount = history.TakeWhile(m => m.Role == "system").Count();
        var conversation = history.Skip(systemCount).ToList();
        var contextWindow = this.ContextWindow;
        var config = this.compactionOptions?.CurrentValue ?? new ConversationCompactionConfig();
        var (segment, window) = EvictionSplitter.Split(
            conversation,
            config.PreserveRecentTurns,
            windowBudgetTokens ?? (int)(contextWindow * config.PreserveBudgetRatio));
        if (segment.Count < minSegmentMessages)
        {
            return MaintenanceCompactionOutcome.TooShort;
        }

        var conversationId = session.ConversationId;
        var prefix = history.Take(systemCount + segment.Count).ToList();
        if (!session.PersistsDigest)
        {
            // Scheduled-task and composer sessions never write the conversation's digest: only the
            // emergency path evicts, in memory, so the prompt still shrinks.
            if (emergency)
            {
                session.RemoveHistoryPrefix(prefix, epoch);
                this.LogCompactionShape(conversationId, window.Count);
            }

            return MaintenanceCompactionOutcome.NotPersisted;
        }

        var started = Stopwatch.GetTimestamp();
        try
        {
            var previous = await this.digests.GetDigestAsync(conversationId, cancellationToken).ConfigureAwait(false);
            var purgeGeneration = await this.digests.ReadPurgeGenerationAsync(cancellationToken).ConfigureAwait(false);
            this.LogCompactionStarting(conversationId, segment.Count, session.LastPromptTokens);

            var merge = await this.merger.MergeAsync(
                previous, segment, conversationId, contextWindow, config.MaxDigestChars, this.clock.UtcNow, cancellationToken).ConfigureAwait(false);

            // A reset, reseed or purge during the merge makes it stale: writing it would resurrect erased context.
            if (session.HistoryEpoch != epoch
                || await this.digests.ReadPurgeGenerationAsync(cancellationToken).ConfigureAwait(false) != purgeGeneration)
            {
                this.LogCompactionSuperseded(conversationId);
                return MaintenanceCompactionOutcome.Superseded;
            }

            var now = this.clock.UtcNow;
            DateTimeOffset? windowStart = window.FirstOrDefault(m => m.Timestamp != default)?.Timestamp;
            var channelId = ConversationResolver.ParseConversationId(conversationId).ChannelId;
            var next = merge.Success
                ? DigestCoverage.Extend(previous, segment, merge.Content!, merge.Gaps, DigestSources.Merge, conversationId, channelId, now, windowStart)
                : DigestCoverage.Extend(
                    previous,
                    segment,
                    previous?.Content ?? string.Empty,
                    [.. merge.Gaps, DigestCoverage.GapFor(segment, "merge_failed", now)],
                    DigestSources.Fallback,
                    conversationId,
                    channelId,
                    now,
                    windowStart);

            // Store first, then mutate history: a crash in between duplicates context, never loses it.
            if (!await this.digests.TryWriteDigestAsync(next, previous?.Version ?? 0, cancellationToken).ConfigureAwait(false))
            {
                this.LogDigestConflict(conversationId, previous?.Version ?? 0);
                return MaintenanceCompactionOutcome.Conflict;
            }

            // Drop only the evicted prefix: messages appended or glued meanwhile (a proactive delivery) stay.
            var removed = session.RemoveHistoryPrefix(prefix, epoch);
            if (!removed
                && (session.HistoryEpoch != epoch
                    || await this.digests.ReadPurgeGenerationAsync(cancellationToken).ConfigureAwait(false) != purgeGeneration))
            {
                // A reset or purge slipped in after the check: the digest just written must not outlive it.
                await this.digests.DeleteDigestAsync(conversationId, cancellationToken).ConfigureAwait(false);
                this.LogCompactionSuperseded(conversationId);
                return MaintenanceCompactionOutcome.Superseded;
            }

            if (merge.Success)
            {
                var elapsedMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                this.LogDigestMerged(conversationId, next.Version, segment.Count, next.Content.Length, elapsedMs);
            }
            else
            {
                this.LogDigestFallback(conversationId, next.Version, segment.Count, merge.FailureReason ?? "unknown");
            }

            this.LogCompactionShape(conversationId, window.Count);
            return merge.Success ? MaintenanceCompactionOutcome.Merged : MaintenanceCompactionOutcome.Fallback;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller gave up (abort, shutdown, an arriving message): history and digest stay as they were.
            return MaintenanceCompactionOutcome.Cancelled;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.LogCompactionFailed(conversationId, ex.GetType().Name);
            return MaintenanceCompactionOutcome.Failed;
        }
    }

    // ── LoggerMessage source-generated methods ───────────────────────────

    [LoggerMessage(Level = LogLevel.Information, Message = "[{ConversationId}] Memory extraction batch flushed: {PairCount} entries")]
    private partial void LogExtractionFlushed(string conversationId, int pairCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compaction starting for {ConversationId}: evicting {MessageCount} messages, promptTokens={PromptTokens}")]
    private partial void LogCompactionStarting(string conversationId, int messageCount, int promptTokens);

    [LoggerMessage(Level = LogLevel.Information, Message = "[digest] {ConversationId} merged: version={Version} segmentMessages={SegmentMessages} digestChars={DigestChars} ms={Ms}")]
    private partial void LogDigestMerged(string conversationId, int version, int segmentMessages, int digestChars, long ms);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[digest] {ConversationId} fallback: version={Version} segmentMessages={SegmentMessages} reason={Reason}")]
    private partial void LogDigestFallback(string conversationId, int version, int segmentMessages, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[digest] {ConversationId} version conflict (expected {ExpectedVersion}); compaction aborted, the next trigger retries")]
    private partial void LogDigestConflict(string conversationId, int expectedVersion);

    [LoggerMessage(Level = LogLevel.Information, Message = "[digest] {ConversationId} compaction superseded by a reset, reseed or purge; nothing written")]
    private partial void LogCompactionSuperseded(string conversationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Compaction shape for {ConversationId}: windowMessages={WindowCount}")]
    private partial void LogCompactionShape(string conversationId, int windowCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Compaction failed for {ConversationId}: {ErrorType}")]
    private partial void LogCompactionFailed(string conversationId, string errorType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Emergency compaction starting for {ConversationId}: stripping media and truncating large tool results")]
    private partial void LogEmergencyCompactionStarting(string conversationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Emergency compaction for {ConversationId}: image describer available={DescriberAvailable}")]
    private partial void LogEmergencyCompactionDescriber(string conversationId, bool describerAvailable);

    [LoggerMessage(Level = LogLevel.Information, Message = "Emergency compaction for {ConversationId}: strip alone sufficient — skipping eviction (strippedTokens={StrippedTokens}, threshold={ThresholdTokens})")]
    private partial void LogEmergencyCompactionStripSufficient(string conversationId, int strippedTokens, int thresholdTokens);

    [LoggerMessage(Level = LogLevel.Information, Message = "Emergency compaction completed for {ConversationId}: session now has {MessageCount} messages")]
    private partial void LogEmergencyCompactionCompleted(string conversationId, int messageCount);
}
