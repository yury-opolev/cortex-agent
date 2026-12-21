using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.MemoryIndex;
using Cortex.Contained.Agent.Host.RichPrompt;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;
using Cortex.Contained.Contracts.SystemPrompt;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>
/// Assembles the per-call LLM message list for the main agent in cache-friendly order:
/// <c>[0]</c> the static system prompt (personality, self-notes, skills, channel, voice, coding relay,
/// static notes, and — while memory is on — the nightly memory index after <c>## Memory</c>, read per build like the
/// digest; on private channels the rich system prompt: every memory title and the full skills at the end instead of the index),
/// <c>[1]</c> the conversation digest when one exists (<see cref="DigestRenderer"/>; read by
/// primary key on every build, with no cache, so a purge or reset is seen at once), then the conversation
/// history (prepared and stamped copies), then — when a
/// <see cref="StateSnapshotBuilder"/> or <see cref="WorkingMemoryTail"/> is wired and enabled — the per-call tail
/// (<c>&lt;working_memory&gt;</c> then <c>&lt;state_snapshot&gt;</c>, <see cref="StateTailRenderer.Compose"/>), the only part that
/// changes on every call, after or before the owner's latest message (<see cref="TailPlacer"/>).
/// <para>
/// Personality is read through a delegate supplied by <see cref="AgentRuntime"/> (which still owns
/// personality file read/write to back the public personality API), avoiding a back-reference.
/// </para>
/// </summary>
internal sealed partial class PromptAssembler
{
    private readonly Func<string> loadPersonality;
    private readonly SelfNotesStore? selfNotesStore;
    private readonly SkillRegistry? skillRegistry;
    private readonly IModelProvider modelProvider;
    private readonly IOptionsMonitor<ImageAgingConfig> imageAgingOptions;
    private readonly IImageDescriber? imageDescriber;
    private readonly SystemPromptStore? systemPromptStore;
    private readonly History.HistoryToolsSwitch? historyTools;
    private readonly OwnerClock? ownerClock;
    private readonly StateSnapshotBuilder? stateSnapshots;
    private readonly IConversationDigestStore? digests;
    private readonly Func<bool>? notifyNote;
    private readonly Func<bool>? groundingNote;
    private readonly Func<bool>? memoryNote;
    private readonly WorkingMemoryTail? workingMemory;
    private readonly MemoryIndexSection? memoryIndex;
    private readonly RichSystemPromptSection? richPrompt;
    private readonly ILogger<PromptAssembler> logger;

    /// <summary>
    /// Fallback context window when the model's actual limit is unknown.
    /// </summary>
    private const int FallbackContextWindow = 128_000;

    /// <summary>Clock for the state tail when no owner clock is configured.</summary>
    private static readonly OwnerClock UtcClock = new(TimeProvider.System, TimeZoneInfo.Utc, stampEnabled: false);

    public PromptAssembler(
        Func<string> loadPersonality,
        IModelProvider modelProvider,
        IOptionsMonitor<ImageAgingConfig> imageAgingOptions,
        ILogger<PromptAssembler> logger,
        SelfNotesStore? selfNotesStore = null,
        SkillRegistry? skillRegistry = null,
        IImageDescriber? imageDescriber = null,
        SystemPromptStore? systemPromptStore = null,
        History.HistoryToolsSwitch? historyTools = null,
        OwnerClock? ownerClock = null,
        StateSnapshotBuilder? stateSnapshots = null,
        IConversationDigestStore? digests = null,
        Func<bool>? notifyNote = null,
        Func<bool>? groundingNote = null,
        Func<bool>? memoryNote = null,
        WorkingMemoryTail? workingMemory = null,
        MemoryIndexSection? memoryIndex = null,
        RichSystemPromptSection? richPrompt = null)
    {
        this.richPrompt = richPrompt;
        this.memoryIndex = memoryIndex;
        this.workingMemory = workingMemory;
        this.memoryNote = memoryNote;
        this.digests = digests;
        this.notifyNote = notifyNote;
        this.groundingNote = groundingNote;
        this.historyTools = historyTools;
        this.ownerClock = ownerClock;
        this.stateSnapshots = stateSnapshots;
        this.loadPersonality = loadPersonality;
        this.modelProvider = modelProvider;
        this.imageAgingOptions = imageAgingOptions;
        this.logger = logger;
        this.selfNotesStore = selfNotesStore;
        this.skillRegistry = skillRegistry;
        this.imageDescriber = imageDescriber;
        this.systemPromptStore = systemPromptStore;
    }

    /// <summary>Where the per-call tail goes; the live agent always uses <see cref="TailPlacement.After"/> (replay setting S1B varies it).</summary>
    public TailPlacement TailPlacement { get; init; } = TailPlacement.After;

    /// <summary>
    /// Builds the system prompt + conversation history message list for an LLM call, prunes/strips/trims
    /// it to fit the context window, stamps user messages (when an <see cref="OwnerClock"/> is configured)
    /// and appends the state tail. Session history is never modified.
    /// </summary>
    public async Task<List<LlmMessage>> BuildPromptAsync(
        AgentSession session,
        CancellationToken ct,
        string? channelId = null,
        bool isVoice = false)
    {
        // Part 1: Personality (who I am — set by user)
        var personality = this.loadPersonality();

        // Part 2: Self-notes (how I work — set by agent via self_notes_write tool)
        var selfNotes = this.selfNotesStore?.Read() ?? string.Empty;

        // Part 3: Skills (specialized workflows discoverable via file_read)
        var skillsSection = this.skillRegistry?.FormatForSystemPrompt() ?? string.Empty;

        // Channel context (tiny, tells agent where the conversation is)
        var channelLabel = GetChannelLabel(channelId);
        var channelValue = channelLabel is not null
            ? $"\nThe user is currently talking to you via {channelLabel}."
            : string.Empty;

        // Voice-enrollment is opt-in only — entry points are an explicit user
        // request (the LLM sees start_voice_enrollment in its tool list),
        // the /voice-id enroll slash command, or the Web UI "Start
        // enrollment" button. No proactive prompts from the agent.

        var config = this.systemPromptStore?.Read() ?? SystemPromptDefaults.Create();

        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["personality"] = personality,
            ["self_notes"] = selfNotes,
            ["skills"] = skillsSection,
            ["channel"] = channelValue,
            ["voice_mode"] = isVoice ? config.VoiceMode : string.Empty,

            // Deprecated: operational state rides in the per-call state snapshot. Saved templates may
            // still name these placeholders, so they render empty instead of failing.
            ["active_tasks"] = string.Empty,
            ["active_plans"] = string.Empty,
            ["coding_relay"] = config.CodingRelay,
        };

        // The memory section is static (cache-stable) and only shown while the memory tools are (MemoryDisabledToolGate);
        // the topic index follows it and its bytes change only when the nightly step stores a new version.
        var memoryEnabled = this.memoryNote?.Invoke() == true;

        // Ambient mode (replay setting S1): on private channels every memory title (replacing the compact index) and the full
        // skills go last; elsewhere, or when the snapshot is unavailable, the compact index stays.
        var richSection = this.richPrompt is null
            ? null
            : await this.richPrompt.RenderAsync(channelId, memoryEnabled, ct).ConfigureAwait(false);
        var memoryIndexSection = memoryEnabled && richSection is null && this.memoryIndex is not null
            ? await this.memoryIndex.RenderAsync(channelId, ct).ConfigureAwait(false)
            : string.Empty;
        var systemPrompt = SystemPromptRenderer.Render(config.MainTemplate, values)
            + (memoryEnabled ? Memory.MemorySources.MemorySection + memoryIndexSection : string.Empty)
            + Memory.MemorySources.TruthfulnessRule;
        if (this.notifyNote?.Invoke() == true)
        {
            systemPrompt += Outbound.Governance.NotifyMessages.SystemPromptNote;
        }

        if (this.groundingNote?.Invoke() == true)
        {
            systemPrompt += Events.Grounding.GroundingRenderer.SystemPromptNote;
        }

        if (this.ownerClock is not null)
        {
            systemPrompt = this.ownerClock.AppendSystemPromptNote(systemPrompt);
        }

        var snapshots = this.stateSnapshots is { IsEnabled: true } enabled ? enabled : null;
        if (snapshots is not null)
        {
            systemPrompt += StateTailRenderer.SystemPromptNote;
        }

        // Static, so the cached prefix never changes because of it.
        var workingMemory = this.workingMemory;
        if (workingMemory is not null)
        {
            systemPrompt += WorkingMemoryRenderer.SystemPromptNote;
        }

        if (!string.IsNullOrEmpty(richSection))
        {
            systemPrompt += "\n\n" + richSection;
        }

        if (!string.IsNullOrWhiteSpace(session.SystemPromptSuffix))
        {
            systemPrompt = systemPrompt + "\n\n" + session.SystemPromptSuffix;
        }

        if (this.logger.IsEnabled(LogLevel.Debug))
        {
            var fingerprint = this.systemPromptStore?.Fingerprint() ?? "default";
            this.LogPromptFingerprint(session.ConversationId, fingerprint);
        }

        var messages = new List<LlmMessage>
        {
            new() { Role = "system", Content = systemPrompt },
        };

        // Add conversation history
        foreach (var msg in session.GetHistory())
        {
            messages.Add(msg);
        }

        // Rendered before trimming so its tokens are reserved: trimming never pushes the tail out.
        var tailClock = this.ownerClock ?? UtcClock;
        StateSnapshot? snapshot = null;
        if (snapshots is not null)
        {
            snapshot = await snapshots.BuildAsync(
                new StateContext(session.ConversationId, channelId, isVoice, tailClock.UtcNow, tailClock),
                ct).ConfigureAwait(false);
        }

        var workingMemoryBlock = workingMemory is null
            ? null
            : await workingMemory.RenderAsync(session.ConversationId, channelId, tailClock.UtcNow, tailClock.Zone, ct).ConfigureAwait(false);
        var stateTail = StateTailRenderer.Compose(snapshot, workingMemoryBlock, tailClock, tailClock.UtcNow);

        LlmMessage? digestMessage = null;
        if (this.digests is not null
            && session.ReadsDigest
            && await this.digests.GetDigestAsync(session.ConversationId, ct).ConfigureAwait(false) is { } digest)
        {
            digestMessage = DigestRenderer.Render(digest, (this.ownerClock ?? UtcClock).Zone);
        }

        // Prune old tool results, strip media, and trim to fit within context window
        var contextWindow = this.modelProvider.ContextWindow > 0 ? this.modelProvider.ContextWindow : FallbackContextWindow;
        var reserveForResponse = TokenLimits.ResolveMaxOutput(this.modelProvider);
        var reservedForInserts = (stateTail is null ? 0 : TokenEstimator.EstimateTokens(stateTail))
            + (digestMessage is null ? 0 : TokenEstimator.EstimateTokens(digestMessage));
        var historyCount = messages.Count - 1; // Exclude the system message we just added
        var estimatedTokens = TokenEstimator.EstimateTokens(messages);
        var prepared = await ContextManager.PrepareMessagesAsync(
            messages,
            contextWindow,
            reserveForResponse + reservedForInserts,
            this.imageAgingOptions.CurrentValue,
            this.imageDescriber,
            ct,
            this.historyTools?.IsEnabled ?? false).ConfigureAwait(false);
        var preparedTokens = TokenEstimator.EstimateTokens(prepared);

        // After trimming and token accounting, on copies: the history keeps the raw messages.
        this.ownerClock?.StampUserMessages(prepared);

        this.LogBuildPrompt(session.ConversationId, historyCount, estimatedTokens, prepared.Count - 1, preparedTokens, contextWindow, reserveForResponse);

        // Never trimmed (its tokens are reserved above); bytes change only when the digest version does.
        if (digestMessage is not null)
        {
            prepared.Insert(prepared.Count > 0 && prepared[0].Role == "system" ? 1 : 0, digestMessage);
        }

        if (stateTail is not null)
        {
            TailPlacer.Place(prepared, stateTail, this.TailPlacement);
        }

        // Diagnostic: log all message roles to trace "must end with user message" errors
        if (prepared.Count > 0)
        {
            var allRoles = string.Join(" → ", prepared.Select(m =>
                m.Role + (m.ToolCalls is { Count: > 0 } ? $"(+{m.ToolCalls.Count}tools)" : "")));
            this.LogPromptTail(session.ConversationId, allRoles, prepared[^1].Role);
        }

        // Log diagnostic info when trimming drops all conversation messages
        var preparedConversationCount = prepared.Count(m => m.Role != "system");
        if (preparedConversationCount == 0 && historyCount > 0)
        {
            this.LogContextOverflow(session.ConversationId, historyCount, estimatedTokens, contextWindow, reserveForResponse);
        }
        else if (prepared.Count < messages.Count)
        {
            var droppedCount = messages.Count - prepared.Count;
            this.LogContextTrimmed(session.ConversationId, droppedCount, historyCount, estimatedTokens, contextWindow);
        }

        return prepared;
    }

    /// <summary>
    /// Maps a canonical channel ID to a human-readable label for the system prompt.
    /// Returns null for unknown or synthetic channels (e.g. "scheduled").
    /// </summary>
    private static string? GetChannelLabel(string? channelId) =>
        Tools.ChannelCatalog.ByCanonicalId(channelId)?.PromptLabel;

    // ── LoggerMessage source-generated methods ───────────────────────────

    [LoggerMessage(Level = LogLevel.Information, Message = "Prompt tail for {ConversationId}: [{LastRoles}], final={FinalRole}")]
    private partial void LogPromptTail(string conversationId, string lastRoles, string finalRole);

    [LoggerMessage(Level = LogLevel.Debug, Message = "System prompt fingerprint for {ConversationId}: {Fingerprint}")]
    private partial void LogPromptFingerprint(string conversationId, string fingerprint);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[context] {ConversationId} before={BeforeMessages}msgs/{BeforeTokens}tok after={AfterMessages}msgs/{AfterTokens}tok window={ContextWindow} reserve={Reserve}")]
    private partial void LogBuildPrompt(string conversationId, int beforeMessages, int beforeTokens, int afterMessages, int afterTokens, int contextWindow, int reserve);

    [LoggerMessage(Level = LogLevel.Error, Message = "Context overflow for {ConversationId}: all {HistoryCount} conversation messages dropped by TrimToFit (estimatedTokens={EstimatedTokens}, contextWindow={ContextWindow}, reserveForResponse={ReserveForResponse})")]
    private partial void LogContextOverflow(string conversationId, int historyCount, int estimatedTokens, int contextWindow, int reserveForResponse);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Context trimmed for {ConversationId}: dropped {DroppedCount} of {HistoryCount} conversation messages (estimatedTokens={EstimatedTokens}, contextWindow={ContextWindow})")]
    private partial void LogContextTrimmed(string conversationId, int droppedCount, int historyCount, int estimatedTokens, int contextWindow);
}
