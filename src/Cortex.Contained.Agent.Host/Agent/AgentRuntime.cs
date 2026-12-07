using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Channels;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Mcp;
using Cortex.Contained.Agent.Host.Pipeline;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts;
using Cortex.Contained.Contracts.Config;
using Microsoft.Extensions.Options;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>
/// Core agent runtime. Enqueues inbound messages into a
/// <see cref="AgentMessageChannel"/> and routes them to per-session
/// processing loops. Each session runs its own event loop that drains
/// the session's pending queue and processes messages one at a time.
/// Different sessions run in parallel. Each session loop orchestrates
/// LLM calls, multi-turn tool execution, and streams responses back
/// through the Bridge using <see cref="BridgeClientAccessor"/>.
/// </summary>
/// <remarks>
/// <para>
/// Several constructor parameters are nullable <em>by design</em>. In production
/// (<c>Program.cs</c>) every one of them is always supplied via DI; the nullability exists
/// only so tests can construct an <see cref="AgentRuntime"/> cheaply without standing up the
/// full graph (memory pipeline, SQLite stores, image describer, etc.). Those collaborators
/// (<c>memoryExtraction</c>, <c>memoryService</c>, <c>embeddingService</c>, <c>subagentStore</c>,
/// <c>todoResolver</c>, <c>selfNotesStore</c>, <c>systemPromptStore</c>, <c>skillRegistry</c>,
/// <c>imageDescriber</c>, <c>compactionOptions</c>) are guarded with feature-presence checks at
/// their (few) use sites.
/// </para>
/// <para>
/// The one high-traffic exception is the message store: its <c>is not null</c> checks were the
/// most numerous, so it is normalised to the non-nullable <see cref="Storage.IMessageStore"/>
/// abstraction. A null constructor argument is coalesced to the no-op
/// <see cref="Storage.NullMessageStore"/>, letting persistence call sites run unconditionally.
/// </para>
/// </remarks>
public sealed partial class AgentRuntime : IAgentRuntime, IBootstrapContextStore, Consolidation.ITurnActivitySource, Consolidation.IConversationMaintenance
{
    private readonly AgentSessionStore sessions;
    private readonly ILlmClient llmClient;
    private readonly ToolRegistry toolRegistry;
    private readonly SessionConfig sessionConfig;
    private readonly AgentMessageChannel messageQueue;
    private readonly BridgeClientAccessor bridgeClientAccessor;
    private readonly ILogger<AgentRuntime> logger;
    private readonly string personalityPath;

    // personality.md is read on every prompt build (every tool-loop round). Cache the parsed
    // content keyed on the file's last-write time so a turn re-reads from disk only when the
    // file actually changed (live edits + WritePersonality still take effect immediately).
    private readonly object personalityCacheLock = new();
    private string? cachedPersonality;
    private DateTime cachedPersonalityWriteUtc;

    private readonly string bootstrapContextPath;
    private readonly ActiveChannelStore activeChannelStore;
    private readonly IModelProvider modelProvider;
    private readonly IHttpClientFactory httpClientFactory;
    private readonly Memory.MemoryExtractionService? memoryExtraction;
    private readonly Memory.MemorySettingsStore? memorySettingsStore;
    private readonly MemoryMcp.Core.Services.IMemoryService? memoryService;
    private readonly Storage.IMessageStore messageStore;
    private readonly MemoryMcp.Core.Services.IEmbeddingService? embeddingService;
    private readonly SubagentSessionStore? subagentStore;
    private readonly TodoStoreResolver? todoResolver;
    private readonly SelfNotesStore? selfNotesStore;
    private readonly SystemPromptStore? systemPromptStore;
    private readonly SkillRegistry? skillRegistry;
    private readonly IOptionsMonitor<ImageAgingConfig> imageAgingOptions;
    private readonly IImageDescriber? imageDescriber;
    private readonly IOptionsMonitor<ConversationCompactionConfig>? compactionOptions;
    private readonly AgentMetrics? metrics;
    private readonly SubagentRunnerRegistry? subagentRegistry;

    /// <summary>
    /// Wakes the subagent execution coordinator's dispatch loop. Invoked after a completion
    /// notification is released back to Pending so the coordinator re-scans and redelivers
    /// immediately instead of waiting for an unrelated wake or a restart. Must never throw.
    /// </summary>
    private readonly Action? wakeSubagentCoordinator;

    // ── Extracted collaborators (constructed in the ctor from existing deps) ──
    private readonly PromptAssembler promptAssembler;
    private readonly CompactionOrchestrator compaction;
    private readonly SlashCommandHandler slashCommandHandler;
    private readonly IntentComposer intentComposer;

    /// <summary>Stateless; conversation keys are not always channel ids (voice adds a tenant).</summary>
    private static readonly Tools.ChannelConversationResolver ConversationResolver = new();

    private CancellationTokenSource? consumerCts;
    private Task? consumerTask;

    /// <summary>
    /// Per-session processing loops. Each session runs exactly one loop at a time,
    /// draining pending messages and processing them sequentially.
    /// </summary>
    private readonly ConcurrentDictionary<string, Task> sessionLoops = new();

    /// <summary>Part B compactions running on a conversation's lane; an arriving message for it cancels its entry.</summary>
    private readonly ConcurrentDictionary<string, CancellationTokenSource> windowCompactions = new(StringComparer.Ordinal);

    /// <summary>Messages currently inside <see cref="ProcessQueuedMessageAsync"/> (nightly consolidation busy signal).</summary>
    private int turnsInFlight;

    /// <summary>Invoked when a message is dispatched to a session; interrupts nightly LLM calls.</summary>
    private Action? messageArrived;

    /// <inheritdoc />
    public int TurnsInFlight => Volatile.Read(ref this.turnsInFlight);

    /// <inheritdoc />
    public int PendingMessages => this.sessions.GetAll().Sum(s => s.PendingMessageCount);

    /// <inheritdoc />
    public DateTimeOffset? LastVoiceActivityAt => this.sessions.GetAll()
        .Where(s => ConversationResolver.ParseConversationId(s.ConversationId).ChannelId is "voice-default" or "discord-voice")
        .Select(s => (DateTimeOffset?)s.LastMessageAt)
        .Max();

    /// <inheritdoc />
    public void SetMessageArrivedCallback(Action callback) => this.messageArrived = callback;

    private string defaultModel => modelProvider.DefaultModel;
    private int maxTokens = 8192;
    private double temperature = 0.7;

    /// <summary>
    /// Requested reasoning effort for the agent's own conversational turns, from
    /// <c>Agent:ReasoningEffort</c>. Null leaves each provider on its own default. Deliberately
    /// NOT applied to utility calls (memory extraction, compaction, image description) — those
    /// are cheap classification work that gains nothing from longer deliberation.
    /// </summary>
    private readonly string? reasoningEffort;
    private readonly Events.DeliveryRecorder? deliveries;
    private readonly Outbound.IOutbox outbox;
    private readonly IOptionsMonitor<ReplyRuleOptions>? replyRuleOptions;
    private readonly Events.ReplyOutcomeRecorder? replyOutcomes;
    private readonly Func<bool>? notificationsGoverned;
    private readonly Events.DeliveryReportBuilder? deliveryReports;
    private readonly Events.Grounding.EvidenceCapture? evidenceCapture;
    private readonly Events.SubagentEvidenceIndex? subagentEvidence;
    private readonly History.HistoryToolsSwitch? historyTools;
    private readonly OwnerClock? ownerClock;
    private readonly Context.Digest.IConversationDigestStore digests;
    private readonly WorkingMemory.IWorkingMemoryRuntime? workingMemory;

    /// <summary>
    /// Safety-net round limit. The real termination signals are: model stops calling tools,
    /// context window fills up, or doom loop detection fires. This cap exists only as a
    /// last-resort circuit breaker for truly pathological cases.
    /// </summary>
    private const int MaxToolRounds = 200;

    // Tool result for the calls of a round stopped by the doom-loop guard (keeps the tool_call/tool pairing valid).
    private const string SkippedToolResult = "skipped: repeated tool call";

    private static readonly char[] InlineCommandWordSeparators = [' ', '\t'];



    /// <summary>
    /// Default personality used when personality.md does not exist.
    /// </summary>
    private const string DefaultPersonality = PersonalityDefaults.DefaultPersonality;

    /// <summary>
    /// Default content for context-bootstrap.md when it does not exist yet.
    /// Guides the agent to actively learn about the user on first conversation.
    /// </summary>
    private const string DefaultBootstrapContext = """
        You do not have any context about the user yet. This is either a brand new conversation
        or the first time you are talking to this person. Introduce yourself and ask about them —
        their name, what they do, their interests, where they are based, and how you can help.
        Once you learn their basic identity, use the context_bootstrap_update tool to save it
        so you remember them next time.
        """;

    /// <summary>
    /// Base system instructions appended after the personality.
    /// Tells the agent about the personality file so it can self-modify.
    /// </summary>
    // SystemInstructions removed — all operational guidance lives in self-notes (agent-managed).
    // The agent discovers tools from tool descriptions. Personality file editing is explained
    // by the personality tool's own description.

    /// <summary>
    /// Minimum number of tool-loop rounds between compaction attempts.
    /// Prevents compacting on every round once past the threshold.
    /// </summary>
    private const int MinRoundsBetweenCompactions = 3;

    public AgentRuntime(
        AgentSessionStore sessions,
        ILlmClient llmClient,
        ToolRegistry toolRegistry,
        SessionConfig sessionConfig,
        AgentMessageChannel messageQueue,
        BridgeClientAccessor bridgeClientAccessor,
        ActiveChannelStore activeChannelStore,
        IHttpClientFactory httpClientFactory,
        string sandboxRoot,
        string stateRoot,
        ILogger<AgentRuntime> logger,
        IModelProvider modelProvider,
        IOptionsMonitor<ImageAgingConfig> imageAgingOptions,
        Memory.MemoryExtractionService? memoryExtraction = null,
        MemoryMcp.Core.Services.IMemoryService? memoryService = null,
        MemoryMcp.Core.Services.IEmbeddingService? embeddingService = null,
        Storage.IMessageStore? messageStore = null,
        SubagentSessionStore? subagentStore = null,
        TodoStoreResolver? todoResolver = null,
        SelfNotesStore? selfNotesStore = null,
        SystemPromptStore? systemPromptStore = null,
        SkillRegistry? skillRegistry = null,
        IImageDescriber? imageDescriber = null,
        IOptionsMonitor<ConversationCompactionConfig>? compactionOptions = null,
        AgentMetrics? metrics = null,
        ILoggerFactory? loggerFactory = null,
        Memory.MemorySettingsStore? memorySettingsStore = null,
        SubagentRunnerRegistry? subagentRegistry = null,
        Action? wakeSubagentCoordinator = null,
        string? reasoningEffort = null,
        Events.DeliveryRecorder? deliveries = null,
        Events.DeliveryReportBuilder? deliveryReports = null,
        History.HistoryToolsSwitch? historyTools = null,
        OwnerClock? ownerClock = null,
        Context.StateSnapshotBuilder? stateSnapshots = null,
        Context.Digest.IConversationDigestStore? digests = null,
        Outbound.IOutbox? outbox = null,
        IOptionsMonitor<ReplyRuleOptions>? replyRuleOptions = null,
        Events.ReplyOutcomeRecorder? replyOutcomes = null,
        Func<bool>? notificationsGoverned = null,
        Events.Grounding.EvidenceCapture? evidenceCapture = null,
        Events.SubagentEvidenceIndex? subagentEvidence = null,
        WorkingMemory.IWorkingMemoryRuntime? workingMemory = null,
        WorkingMemory.WorkingMemoryTail? workingMemoryTail = null,
        MemoryIndex.MemoryIndexSection? memoryIndex = null,
        RichPrompt.RichSystemPromptSection? richPrompt = null)
    {
        this.workingMemory = workingMemory;
        this.subagentEvidence = subagentEvidence;
        this.evidenceCapture = evidenceCapture;
        this.replyRuleOptions = replyRuleOptions;
        this.replyOutcomes = replyOutcomes;
        this.notificationsGoverned = notificationsGoverned;
        this.digests = digests ?? new Context.Digest.InMemoryConversationDigestStore();
        this.historyTools = historyTools;
        this.ownerClock = ownerClock;
        this.deliveries = deliveries;
        this.deliveryReports = deliveryReports;
        this.reasoningEffort = Llm.LlmReasoningEffort.IsLevel(reasoningEffort) ? reasoningEffort : null;
        this.subagentStore = subagentStore;
        this.todoResolver = todoResolver;
        this.selfNotesStore = selfNotesStore;
        this.systemPromptStore = systemPromptStore;
        this.skillRegistry = skillRegistry;
        this.sessions = sessions;
        this.llmClient = llmClient;
        this.toolRegistry = toolRegistry;
        this.sessionConfig = sessionConfig;
        this.messageQueue = messageQueue;
        this.bridgeClientAccessor = bridgeClientAccessor;
        this.activeChannelStore = activeChannelStore;
        this.httpClientFactory = httpClientFactory;
        this.personalityPath = Path.Combine(sandboxRoot, "personality.md");
        this.bootstrapContextPath = Path.Combine(stateRoot, "context-bootstrap.md");
        this.logger = logger;
        this.modelProvider = modelProvider;
        this.memoryExtraction = memoryExtraction;
        this.memorySettingsStore = memorySettingsStore;
        this.memoryService = memoryService;
        this.embeddingService = embeddingService;
        this.messageStore = messageStore ?? Storage.NullMessageStore.Instance;

        // No durable outbox wired (tests, minimal hosts): today's send-then-persist behaviour.
        this.outbox = outbox ?? new Outbound.PassthroughOutbox(
            new Outbound.BridgeOutboundTransport(() => bridgeClientAccessor.Client, () => bridgeClientAccessor.SupportsDeliveryReports, static () => new Outbound.OutboxOptions(), TimeProvider.System),
            this.messageStore,
            TimeProvider.System,
            deliveries);
        this.imageAgingOptions = imageAgingOptions;
        this.imageDescriber = imageDescriber;
        this.compactionOptions = compactionOptions;
        this.metrics = metrics;
        this.subagentRegistry = subagentRegistry;
        this.wakeSubagentCoordinator = wakeSubagentCoordinator;

        // Construct the extracted collaborators from already-injected dependencies.
        // Done here (rather than via DI) so the many test construction sites that use
        // the minimal ctor keep working unchanged. Collaborators get their own typed
        // loggers from the factory when available; tests pass none and fall back to
        // NullLogger (the moved log messages then no-op, exactly as a missing factory
        // would). SourceContext for the moved messages changes from "AgentRuntime" to
        // "PromptAssembler"/"CompactionOrchestrator".
        this.compaction = new CompactionOrchestrator(
            llmClient,
            modelProvider,
            imageAgingOptions,
            loggerFactory?.CreateLogger<CompactionOrchestrator>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<CompactionOrchestrator>.Instance,
            memoryExtraction,
            compactionOptions,
            imageDescriber,
            memorySettingsStore,
            ownerClock: ownerClock,
            digests: this.digests);
        this.promptAssembler = new PromptAssembler(
            this.LoadPersonality,
            modelProvider,
            imageAgingOptions,
            loggerFactory?.CreateLogger<PromptAssembler>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PromptAssembler>.Instance,
            selfNotesStore,
            skillRegistry,
            imageDescriber,
            systemPromptStore,
            historyTools,
            ownerClock,
            stateSnapshots,
            this.digests,
            notifyNote: () => this.notificationsGoverned?.Invoke() == true,
            groundingNote: () => this.evidenceCapture?.Enabled == true,
            memoryNote: () => this.memorySettingsStore?.IsMemoryEnabled == true,
            workingMemory: workingMemoryTail,
            memoryIndex: memoryIndex,
            richPrompt: richPrompt);
        this.slashCommandHandler = new SlashCommandHandler(
            bridgeClientAccessor,
            this.messageStore,
            modelProvider,
            this.compaction);
        this.intentComposer = new IntentComposer(
            sessionConfig.TimerComposerTailTurns,
            imageAgingOptions,
            imageDescriber,
            loggerFactory?.CreateLogger<IntentComposer>()
                ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<IntentComposer>.Instance);

        // Expose the live count of sessions currently generating a response so the
        // health snapshot reports active conversations without the metrics object
        // needing a reference to the session store.
        this.metrics?.SetActiveConversationsProvider(
            () => this.sessions.GetAll().Count(s => s.IsGenerating));
    }

    // ── Queue entry point ────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<SendMessageResult> HandleMessageAsync(
        HubInboundMessage message,
        CancellationToken cancellationToken)
    {
        var correlationId = message.CorrelationId ?? Guid.NewGuid().ToString("N");

        var agentMessage = new AgentMessage
        {
            ConversationId = message.ConversationId,
            ChannelId = message.ChannelId,
            Text = message.Text,
            Source = AgentMessageSource.User,
            SenderIdHash = message.SenderIdHash,
            Attachments = message.Attachments,
            CorrelationId = correlationId,
            Timestamp = message.Timestamp,
            IsVoice = message.IsVoice,
        };

        await this.messageQueue.EnqueueAsync(agentMessage, cancellationToken).ConfigureAwait(false);

        this.LogMessageEnqueued(message.ConversationId, correlationId);

        return new SendMessageResult
        {
            Accepted = true,
            ConversationId = message.ConversationId,
        };
    }

    // ── Consumer loop ────────────────────────────────────────────────────

    /// <inheritdoc />
    public Task StartProcessingAsync(CancellationToken cancellationToken)
    {
        this.consumerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        this.consumerTask = Task.Run(() => ConsumerLoopAsync(this.consumerCts.Token), CancellationToken.None);
        this.LogConsumerStarted();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopProcessingAsync(CancellationToken cancellationToken)
    {
        // Cancel the consumer first so it exits the ReadAllAsync loop via
        // OperationCanceledException, then mark the channel complete to
        // prevent further writes. This avoids ChannelClosedException when
        // the consumer is still iterating as the channel is completed.
        if (this.consumerCts is not null)
        {
            await this.consumerCts.CancelAsync().ConfigureAwait(false);
        }

        this.messageQueue.Complete();

        if (this.consumerTask is not null)
        {
            try
            {
                await this.consumerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown
            }
        }

        // Wait for all session loops to complete
        var loops = this.sessionLoops.Values.ToArray();
        if (loops.Length > 0)
        {
            try
            {
                await Task.WhenAll(loops).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutdown deadline exceeded
            }
#pragma warning disable CA1031
            catch (Exception ex)
#pragma warning restore CA1031
            {
                this.LogConsumerMessageError("shutdown", "drain", ex.Message);
            }
        }

        this.consumerCts?.Dispose();
        this.consumerCts = null;
        this.consumerTask = null;
        this.LogConsumerStopped();
    }

    /// <summary>
    /// Routes incoming messages to the correct session's pending queue.
    /// Each session runs its own processing loop.
    /// </summary>
    private async Task ConsumerLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var message in this.messageQueue.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                // A message addressed to a subagent conversation only reaches this queue when the
                // router could not find a live runner for it — the subagent has finished. Creating
                // an ordinary session for it would run that content with the FULL main-agent
                // toolset (this runtime applies no tool exclusions), so orphaned coda output from
                // a finished subagent would execute at main-agent privilege in a conversation
                // nobody is watching. Drop it instead: the subagent sandbox does not get to leak
                // its work upward just because it outlived its runner.
                if (SubagentConversationIds.IsSubagentConversation(message.ConversationId))
                {
                    this.LogOrphanedSubagentMessageDropped(message.ConversationId, message.Source);
                    continue;
                }

                this.LogMessageDispatched(message.ConversationId, message.CorrelationId, message.ConversationId);

                var session = this.sessions.GetOrCreate(message.ConversationId);
                session.EnqueuePending(message);
                this.messageArrived?.Invoke();

                // A reply never waits for Part B: cancel the lane's post-reply compaction (history stays untouched).
                if (this.windowCompactions.TryGetValue(message.ConversationId, out var compacting))
                {
                    CancelQuietly(compacting);
                }

                // Ensure a processing loop is running for this session
                this.EnsureSessionLoop(session, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (ChannelClosedException)
        {
            // Channel completed during shutdown
        }
    }

    /// <summary>
    /// Ensures a processing loop is running for the given session.
    /// If one is already running, this is a no-op.
    /// </summary>
    private void EnsureSessionLoop(AgentSession session, CancellationToken cancellationToken)
    {
        this.sessionLoops.GetOrAdd(session.ConversationId, _ =>
        {
            Task? taskRef = null;
            taskRef = Task.Run(async () =>
            {
                try
                {
                    await this.SessionLoopAsync(session, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Shutting down
                }
#pragma warning disable CA1031
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    this.LogConsumerMessageError(session.ConversationId, "session-loop", ex.Message);
                }
                finally
                {
                    // Use KeyValuePair overload to only remove our own entry,
                    // not a replacement that may have been added concurrently.
                    if (taskRef is not null)
                    {
                        this.sessionLoops.TryRemove(new KeyValuePair<string, Task>(session.ConversationId, taskRef));
                    }
                }
            }, CancellationToken.None);

            return taskRef;
        });
    }

    /// <summary>
    /// Per-conversation event loop. Waits for messages, drains them,
    /// and processes through the LLM tool loop. Runs until cancelled.
    /// </summary>
    private async Task SessionLoopAsync(AgentSession session, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            // Wait for at least one message
            await session.WaitForPendingAsync(cancellationToken).ConfigureAwait(false);

            // Drain all pending messages
            var messages = session.DrainPendingMessages();
            if (messages.Count == 0)
            {
                continue;
            }

            // Process the first message through the existing flow.
            // Additional messages (if any) are available for mid-turn drain.
            var firstMessage = messages[0];

            // Add remaining messages back to the queue so they can be
            // drained between tool rounds by GenerateResponseAsync.
            for (var i = 1; i < messages.Count; i++)
            {
                session.EnqueuePending(messages[i]);
            }

            Interlocked.Increment(ref this.turnsInFlight);
            try
            {
                await this.ProcessQueuedMessageAsync(firstMessage, cancellationToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                this.LogConsumerMessageError(session.ConversationId, firstMessage.CorrelationId, ex.Message);
            }
            finally
            {
                Interlocked.Decrement(ref this.turnsInFlight);
            }

            // Part B: on this conversation's own lane, after the reply — never in the middle of a turn.
            try
            {
                await this.CompactRecentWindowAsync(session, cancellationToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031
            catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
            {
                this.LogConsumerMessageError(session.ConversationId, "recent-window", ex.GetType().Name);
            }
        }
    }

    /// <summary>
    /// Process a single message from the queue. Resolves the session,
    /// adds the message to history, runs the LLM generation loop, and
    /// streams the response back through the Bridge.
    /// </summary>
    private async Task ProcessQueuedMessageAsync(AgentMessage message, CancellationToken cancellationToken)
    {
        this.metrics?.IncrementMessagesProcessed();

        // Every event this turn records (messages, tool calls, deliveries) carries this run's identity.
        var run = Events.RunProvenance.ForMessage(message);
        this.subagentEvidence?.Inherit(run);
        using var runScope = Events.RunScope.Begin(run);

        // Resolve the per-source processing policy once; all source-conditional branches below use it.
        var behavior = MessageSourceBehavior.For(message.Source);

        // Durable subagent completion notifications consumed by this turn (the triggering
        // message plus any injected between tool rounds). Confirmed Delivered only after the
        // final response lands; anything left here is released back to Pending for redelivery.
        var consumedSubagentTaskIds = new HashSet<string>(StringComparer.Ordinal);
        if (message.SubagentTaskId is not null)
        {
            consumedSubagentTaskIds.Add(message.SubagentTaskId);
        }

        // At-least-once guard: the release must cover EVERY exit path from the moment the
        // claim set above exists — session resolution, slash commands, empty-message
        // rejection, history persistence, and generation can all throw or return early.
        // Anything the turn did not explicitly confirm Delivered is released back to
        // Pending here so the coordinator redelivers it (instead of parking the claim
        // Enqueued until restart).
        try
        {
            await this.ProcessClaimedMessageAsync(message, behavior, consumedSubagentTaskIds, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this.ReleaseSubagentNotifications(consumedSubagentTaskIds);
        }
    }

    /// <summary>
    /// The body of a turn, guarded by the caller's claim-release try/finally: resolves the
    /// session, adds the message to history, runs the LLM generation loop, and streams the
    /// response back through the Bridge. Any throw or early return here flows through the
    /// caller's finally, which releases unconfirmed subagent completion notifications.
    /// </summary>
    private async Task ProcessClaimedMessageAsync(
        AgentMessage message,
        MessageSourceBehavior behavior,
        HashSet<string> consumedSubagentTaskIds,
        CancellationToken cancellationToken)
    {
        // Scheduled tasks run in isolated ephemeral sessions (D12):
        // fresh empty session, no history, discard after execution.
        // Subagent completions are NOT ephemeral — they run on the parent conversation.
        // A session timer is neither: it runs against a THROWAWAY session seeded from the live
        // conversation (see the composer swap below), so the live session is resolved here.
        var isEphemeral = behavior.RunInEphemeralSession;
        AgentSession session;

        if (isEphemeral)
        {
            // Scheduled runs are isolated: they neither read nor write the conversation's digest.
            session = new AgentSession(message.ConversationId) { PersistsDigest = false, ReadsDigest = false };
        }
        else
        {
            // Use the channel ID directly as the conversation/session key (no more SessionScope resolution)
            session = this.sessions.GetOrCreateWithIdleCheck(message.ConversationId);

            // If the session was flagged for idle compaction (instead of wiped),
            // run LLM summarization now to preserve important context before
            // the new message is added to history.
            if (session.NeedsIdleCompaction)
            {
                session.NeedsIdleCompaction = false;
                if (this.memoryExtraction is not null)
                {
                    this.compaction.FlushExtractionBuffer(session, message.ConversationId);
                }

                await this.compaction.CompactConversationAsync(session, cancellationToken).ConfigureAwait(false);
                this.LogIdleCompactionPerformed(session.ConversationId);
            }
        }

        // Intercept slash commands before they enter the LLM pipeline.
        // These are handled locally and do not consume tokens.
        if (behavior.HandlesSlashCommands)
        {
            var trimmedText = message.Text.TrimStart();
            if (trimmedText.StartsWith("/context", StringComparison.OrdinalIgnoreCase)
                || trimmedText.StartsWith("/compact", StringComparison.OrdinalIgnoreCase))
            {
                await this.slashCommandHandler.HandleSlashCommandAsync(trimmedText, session, message, cancellationToken).ConfigureAwait(false);
                return;
            }
        }

        // Auto-set title from first message (user messages only, non-ephemeral)
        if (behavior.SetsConversationTitleFromText && session.Title is null && message.Text.Length > 0)
        {
            session.Title = message.Text.Length > 50
                ? string.Concat(message.Text.AsSpan(0, 47), "...")
                : message.Text;
        }

        // For scheduled tasks, the enriched text from SchedulerService.BuildEnrichedMessageText
        // already includes full task context (ID, description, last run, etc.).
        var messageText = message.Text;

        // Sanitize the input
        var sanitizedText = ContentSanitizer.Sanitize(messageText);

        // Reject empty messages (e.g. voice attachments without transcription).
        // Consumed notifications are released by the caller's claim-guard finally.
        if (string.IsNullOrWhiteSpace(sanitizedText) && message.Attachments is null or { Count: 0 })
        {
            this.LogEmptyMessageRejected(session.ConversationId, message.ChannelId);
            return;
        }

        // Values the owner stated count as "from the owner" when this run's sends are labelled (grounding spec §2.2).
        this.evidenceCapture?.CaptureOwner(Events.RunScope.Current, Events.Grounding.OwnerStatedText.For(message.Source, sanitizedText));

        // Add to session history. Scheduled task instructions and subagent completions
        // are marked as internal — they appear in LLM context but not in the user's chat history.
        var isInternal = behavior.IsInternalToHistory;

        // A focused-composer source (a fired timer) is NOT part of the conversation. Instead of
        // appending an instruction that the model cannot tell apart from the user speaking, run it
        // against a throwaway session holding a bounded, media-stripped tail plus the intent. The
        // live conversation only ever receives whatever the agent decides to say.
        AgentSession? liveConversation = null;
        AgentSession? composerSession = null;
        long userRowId = 0;
        if (behavior.UsesFocusedComposer)
        {
            liveConversation = session;
            session = composerSession = await this.intentComposer
                .CreateSessionAsync(liveConversation, sanitizedText, cancellationToken, this.SentAt(message))
                .ConfigureAwait(false);
        }
        else
        {
            // Build content blocks if the message has image attachments
            var contentBlocks = await BuildContentBlocksAsync(
                sanitizedText, message.Attachments, cancellationToken).ConfigureAwait(false);

            session.AddMessage(new LlmMessage
            {
                Role = "user",
                Content = sanitizedText,
                ContentBlocks = contentBlocks,
                MessageType = isInternal ? LlmMessageType.ScheduledTaskInstruction : LlmMessageType.Normal,
                Timestamp = this.SentAt(message),
            });

            // Persist inbound message to local MessageStore. Skipped for composer sources: the
            // intent was never a user message, so recording one would put words in the user's
            // mouth in the stored history.
            var inboundCategory = isInternal
                ? Contracts.Hub.MessageCategory.Internal
                : behavior.IsExternalInbound ? Contracts.Hub.MessageCategory.External : Contracts.Hub.MessageCategory.Normal;
            userRowId = await this.messageStore.SaveMessageAsync(
                userId: message.SenderIdHash ?? "unknown",
                channelId: message.ChannelId,
                role: "user",
                content: AppendAttachmentPlaceholders(sanitizedText, message.Attachments),
                timestamp: message.Timestamp,
                category: inboundCategory,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        // A real user message is the source of whatever this turn remembers (memory_ingest/update,
        // extraction). Scheduled-task instructions are internal and are nobody's words.
        var userMessageSource = !isInternal && userRowId > 0 ? userRowId : 0;
        using var turnScope = userMessageSource > 0 && Events.RunScope.Current is { } turnRun
            ? Events.RunScope.Begin(turnRun with { UserMessageRowId = userMessageSource })
            : null;

        // A directed owner message must end with exactly one recorded outcome (spec Part B).
        var replyObligation = new ReplyObligation(
            directed: behavior.RequiresReplyOutcome,
            enforced: this.replyRuleOptions?.CurrentValue.Enabled == true,
            userMessageRowId: userMessageSource);

        // Reset compaction flag so it can trigger again in this new turn
        session.LastCompactionRound = -1;

        // Trim the LIVE conversation — the composer session holds only a bounded tail, so trimming
        // it would be a no-op and the real history would grow untrimmed on every timer.
        (liveConversation ?? session).TrimHistory(this.sessionConfig.MaxHistory);

        // Generation state stays on the LIVE session even for a composer run: it is what
        // AbortGenerationAsync and the voice barge-in path resolve, so parking it on a throwaway
        // would silently make a timer run unstoppable.
        var turnOwner = liveConversation ?? session;
        var generationToken = turnOwner.BeginGeneration(cancellationToken);

        // Tells the barge-in path that this conversation's own history is NOT what is currently
        // being produced. Safe to be a plain flag: SessionLoopAsync runs exactly one turn per
        // conversation at a time, which is also what keeps BeginGeneration above from disposing a
        // live CTS out from under another turn.
        turnOwner.ForeignTurnInFlight = composerSession is not null;

        try
        {
            // Scheduled tasks deliver via OnScheduledTaskComplete (history-only).
            // Everything else (user messages, subagent completions) streams normally.
            var useProactiveDelivery = behavior.UseProactiveDelivery;

            // Use the original conversation ID (not the session-resolved one) for callbacks
            // so the Bridge routes responses to the correct channel.
            // Queue-wait = receive (Bridge-stamped) → processing start (now). Clamp ≥0
            // since clocks across processes aren't perfectly aligned.
            var queueWaitMs = (long)Math.Max(0, (DateTimeOffset.UtcNow - message.Timestamp).TotalMilliseconds);

            // Subagent / coding-agent turns answer something the owner did not just say: their text is a follow-up.
            var followupSourceId = message.Source is AgentMessageSource.SubagentCompletion or AgentMessageSource.CodingAgentInjection
                ? message.SubagentTaskId ?? message.CorrelationId
                : null;

            var turn = await GenerateResponseAsync(session, message.ConversationId, message.ChannelId, message.CorrelationId, useProactiveDelivery, sanitizedText, message.IsVoice, queueWaitMs, consumedSubagentTaskIds, generationToken, followupSourceId, replyObligation)
                .ConfigureAwait(false);

            // The composer session is discarded. Anything it produced but did NOT send is recorded
            // as an internal trace, never as agent speech — see RecordComposedOutcome.
            if (behavior.RecordsOutcomeInConversation && liveConversation is not null)
            {
                this.RecordComposedOutcome(liveConversation, turn, message.TriggerLabel);
            }

            // Memory extraction: append to the extraction buffer. The buffer
            // is only flushed to the extraction service on compaction — while
            // the conversation is active, all information is already in context.
            if (this.memoryExtraction is not null && behavior.RunsMemoryExtraction)
            {
                var lastAssistant = session.GetHistory().LastOrDefault(m => m.Role == "assistant");
                if (lastAssistant?.Content is not null)
                {
                    session.AppendToExtractionBuffer(new ExtractionEntry
                    {
                        Role = "user",
                        Content = sanitizedText,
                        Timestamp = message.Timestamp,
                        SourceRef = userMessageSource > 0 ? Memory.MemorySources.Message(userMessageSource) : null,
                    });
                    var assistantRowId = session.LastAssistantRecordId;
                    session.AppendToExtractionBuffer(new ExtractionEntry
                    {
                        Role = "assistant",
                        Content = lastAssistant.Content,
                        Timestamp = DateTimeOffset.UtcNow,
                        SourceRef = assistantRowId > 0 ? Memory.MemorySources.Message(assistantRowId) : null,
                    });
                }
            }

            // Working memory: a content-free trigger; the update runs in the background, never on the reply path.
            this.NotifyWorkingMemory(message, turn);
        }
        catch (OperationCanceledException) when (generationToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Voice barge-in, /stop or another abort: the owner ended this turn. It is not an error, and the session
            // loop goes on with the next message (rethrowing would end the loop and log the cancellation as a failure).
            this.LogGenerationCancelled(session.ConversationId);
            await this.RecordReplyOutcomeAsync(replyObligation, message.ChannelId, message.CorrelationId,
                ReplyRule.Decide(replyObligation, ReplyTurnEnd.Cancelled, segmentDelivered: false), sent: null).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown (the session loop ends quietly) or a cancellation nobody requested (the loop logs it as an error).
            this.LogGenerationCancelled(session.ConversationId);
            await this.RecordReplyOutcomeAsync(replyObligation, message.ChannelId, message.CorrelationId,
                ReplyRule.Decide(replyObligation, ReplyTurnEnd.Cancelled, segmentDelivered: false), sent: null).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            this.LogGenerationError(session.ConversationId, ex.Message);

            try
            {
                var client = this.bridgeClientAccessor.Client;
                if (client is not null)
                {
                    await this.outbox.SendAsync(
                        new Outbound.OutboundRequest
                        {
                            Kind = Outbound.OutboundKind.Notice,
                            ChannelId = message.ChannelId,
                            ConversationId = message.ConversationId,
                            IdempotencyKey = "notice:" + message.CorrelationId,
                            Text = ex.Message,
                            PersistText = $"Error: {ex.Message}",
                            CorrelationId = message.CorrelationId,
                            Category = Contracts.Hub.MessageCategory.System,
                            Hints = new Outbound.OutboundHints { ErrorCode = ErrorCodes.InternalError, IsVoice = message.IsVoice },
                        },
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception callbackEx)
            {
                this.LogGenerationError(session.ConversationId, $"Failed to report error to Bridge: {callbackEx.Message}");
            }

            await this.RecordReplyOutcomeAsync(replyObligation, message.ChannelId, message.CorrelationId,
                ReplyRule.Decide(replyObligation, ReplyTurnEnd.Errored, segmentDelivered: false), sent: null).ConfigureAwait(false);
        }
        finally
        {
            turnOwner.ForeignTurnInFlight = false;
            turnOwner.EndGeneration();

            // Only ever the throwaway — never a live session out of the store, whose disposal
            // would kill its pending-message semaphore for the rest of the process.
            composerSession?.Dispose();

            // At-least-once: any completion notification consumed by this turn but NOT
            // confirmed delivered (LLM error, delivery failure, cancellation, shutdown)
            // is released back to Pending by the caller's claim-guard finally, which
            // also covers every failure BEFORE generation began (e.g. history persistence).
        }
    }

    /// <summary>
    /// What a turn actually produced, for callers that have to record it somewhere else.
    /// </summary>
    /// <param name="FinalText">
    /// The text the turn finished on, or null if it never reached a clean text finish (LLM error,
    /// tool-round budget exhausted, doom-loop halt, empty final response). Deliberately NOT the
    /// last assistant message in history — that one is often pre-tool narration.
    /// </param>
    /// <param name="DeliveredToConversation">
    /// True when the turn already put something into this conversation's history itself, via a
    /// proactive send. Recording <paramref name="FinalText"/> as well would duplicate it.
    /// </param>
    /// <param name="ProactiveChannels">Channels the turn sent to with <c>send_message</c> (a background run "finished with a delivery").</param>
    private readonly record struct TurnOutcome(string? FinalText, bool DeliveredToConversation, IReadOnlyList<string> ProactiveChannels);

    /// <summary>Enqueues a working-memory update for a completed private turn (spec A3.1).</summary>
    private void NotifyWorkingMemory(AgentMessage message, TurnOutcome turn)
    {
        if (this.workingMemory is not { } memory || !memory.Options.Enabled)
        {
            return;
        }

        var channelId = WorkingMemory.WorkingMemoryTriggerPolicy.ChannelFor(message.Source, message.ChannelId, turn.ProactiveChannels, memory.IsPrivateChannel, message.OriginChannelId);
        if (channelId is null)
        {
            return;
        }

        memory.OnTurnCompleted(new WorkingMemory.WorkingMemoryTrigger(
            message.ConversationId, channelId, message.CorrelationId, this.ownerClock?.UtcNow ?? DateTimeOffset.UtcNow));
        this.LogWorkingMemoryTriggered(message.ConversationId, message.CorrelationId);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "[working-memory] {ConversationId} corr={CorrelationId} turn completed; update queued")]
    private partial void LogWorkingMemoryTriggered(string conversationId, string correlationId);

    /// <summary>
    /// Records what a composer run (a fired timer) did, in the live conversation.
    /// <para>
    /// A run that sent something has already been recorded by the proactive delivery trace. A run
    /// that produced only text sent NOTHING: the composer session is discarded and its final text
    /// is never delivered anywhere. Writing that text back as an assistant turn — which is what
    /// this used to do — told the agent it had spoken when the user heard nothing, and it then
    /// defended the phantom cue ("I spoke the cue each time") against a user who kept saying "I
    /// have not heard this". So the outcome is recorded as an internal trace stating plainly that
    /// nothing was delivered, and the undelivered wording is dropped rather than preserved as
    /// something the agent believes it said.
    /// </para>
    /// </summary>
    private void RecordComposedOutcome(AgentSession liveConversation, TurnOutcome turn, string? trigger)
    {
        if (turn.DeliveredToConversation)
        {
            return;
        }

        liveConversation.AppendMessageGroup(
        [
            new LlmMessage
            {
                Role = "user",
                Content = AutomatedNotice(trigger),
                MessageType = LlmMessageType.ProactiveDeliveryTrace,
            },
            new LlmMessage
            {
                Role = "assistant",
                Content =
                    "[nothing was delivered] You handled it without calling send_message, so the "
                    + "user received no message and heard nothing. If the cue still matters, send "
                    + "it now.",
                MessageType = LlmMessageType.ProactiveDeliveryTrace,
            },
        ]);

        this.LogComposedOutcomeRecorded(liveConversation.ConversationId, turn.FinalText?.Length ?? 0);
    }

    /// <summary>
    /// When a queued message was sent: its own timestamp, which is also what the message store
    /// records, so the time the model is shown for it matches the stored history. An undated
    /// message falls back to now.
    /// </summary>
    private DateTimeOffset SentAt(AgentMessage message) =>
        message.Timestamp == default ? this.ownerClock?.UtcNow ?? DateTimeOffset.UtcNow : message.Timestamp;

    private async Task<TurnOutcome> GenerateResponseAsync(
        AgentSession session,
        string replyConversationId,
        string channelId,
        string correlationId,
        bool useProactiveDelivery,
        string? instructionText,
        bool isVoice,
        long queueWaitMs,
        HashSet<string> consumedSubagentTaskIds,
        CancellationToken cancellationToken,
        string? followupSourceId = null,
        ReplyObligation? obligation = null)
    {
        var client = this.bridgeClientAccessor.Client;
        if (client is null)
        {
            this.LogBridgeNotConnected(session.ConversationId);
            throw new InvalidOperationException("Bridge is not connected. Cannot generate response.");
        }

        // Notify status: streaming
        await client.OnStatusChanged(new AgentStatusInfo
        {
            Status = AgentStatus.Streaming,
            ActiveConversations = this.sessions.GetAll().Count(s => s.IsGenerating),
            CurrentModel = this.defaultModel,
            Uptime = DateTimeOffset.UtcNow,
        }).ConfigureAwait(false);

        var toolDefinitions = this.toolRegistry.GetDefinitionsForConversation(session.ConversationId);

        // No LLM calls for memory retrieval — agent uses memory_search when needed.
        // Self-notes (agent's operational knowledge) are read directly from the store.

        var doomLoopDetector = new DoomLoopDetector();
        string? finalText = null;
        var reply = obligation ?? new ReplyObligation(directed: false, enforced: false);
        var turnEnd = ReplyTurnEnd.Completed;

        var delivery = new TurnResponseDelivery(
            client, this.messageStore, this.outbox,
            new TurnDeliveryTarget(replyConversationId, channelId, correlationId, useProactiveDelivery, isVoice, followupSourceId is null ? Outbound.OutboundKind.Reply : Outbound.OutboundKind.Followup, followupSourceId,
                BufferStream: followupSourceId is not null && !isVoice && this.notificationsGoverned?.Invoke() == true),
            this.logger);

        // Per-turn latency profiling (queue-wait, TTFT, LLM, tools, e2e).
        var latency = new TurnLatencyTracker(TimeProvider.System);
        LlmTokenUsage? lastUsage = null;

        // Shared context for the entire turn — collects proactive messages
        // sent via send_message tool for deferred injection after the turn.
        var turnContext = new ToolExecutionContext
        {
            ConversationId = session.ConversationId,
            ChannelId = channelId,
            CorrelationId = correlationId,
            Reply = reply,
        };

        for (var round = 0; round < MaxToolRounds; round++)
        {
            // Build the LLM request with tool definitions
            var messages = await this.promptAssembler.BuildPromptAsync(session, cancellationToken, channelId, isVoice).ConfigureAwait(false);
            var requestId = Guid.NewGuid().ToString("N");

            reply.CountRound();

            var request = new LlmCompletionRequest
            {
                Model = this.defaultModel,
                Messages = messages,
                Temperature = this.temperature,
                MaxTokens = TokenLimits.ResolveMaxOutput(this.modelProvider),
                RequestId = requestId,
                ConversationId = session.ConversationId,
                Tools = toolDefinitions.Count > 0 ? toolDefinitions : null,
                ReasoningEffort = this.reasoningEffort,
                PromptCacheTtl = this.workingMemory?.Options.LongCacheTtl == true ? LlmCompletionRequest.OneHourCacheTtl : null,
            };

            var streamed = await this.StreamLlmTurnAsync(request, delivery, session, round, replyConversationId, latency, cancellationToken).ConfigureAwait(false);
            if (streamed.Outcome == StreamOutcome.RetryAfterCompaction)
            {
                continue;
            }

            if (streamed.Outcome == StreamOutcome.Errored)
            {
                // Break, not return: the epilogue below still has to glue any send_message the
                // turn already performed into history and report the conversation idle. finalText
                // stays null, so nothing is recorded as the outcome.
                turnEnd = ReplyTurnEnd.Errored;
                break;
            }

            // Track actual prompt token usage from the API response
            if (streamed.Usage is not null)
            {
                lastUsage = streamed.Usage;
                session.LastPromptTokens = streamed.Usage.TotalInputTokens;
                this.LogTokenUsage(session.ConversationId, round + 1, streamed.Usage.PromptTokens, streamed.Usage.CompletionTokens, streamed.Usage.TotalTokens, session.MessageCount, streamed.Usage.CacheWriteTokens, streamed.Usage.CacheReadTokens);
            }

            if (streamed.ToolCalls.Count > 0)
            {
                var assistantContent = streamed.Text.Length > 0 ? streamed.Text : null;
                var roundOutcome = await this.ExecuteToolRoundAsync(
                    session, delivery, turnContext, streamed.ToolCalls, assistantContent, doomLoopDetector, round, replyConversationId,
                    latency, consumedSubagentTaskIds, cancellationToken).ConfigureAwait(false);
                if (roundOutcome == ToolRoundOutcome.DoomHalted)
                {
                    if (followupSourceId is not null && !reply.Directed)
                    {
                        this.ConfirmSubagentNotificationsDelivered(consumedSubagentTaskIds);
                    }

                    // As above: leave finalText null but still run the epilogue.
                    turnEnd = ReplyTurnEnd.Errored;
                    break;
                }

                continue;
            }

            // No tool calls -- this is a final text response.
            // Don't store empty assistant messages — they corrupt the history and cause
            // Anthropic to reject requests ("text content blocks must be non-empty").
            var responseText = streamed.Text;
            if (responseText.Length > 0)
            {
                session.AddMessage(new LlmMessage { Role = "assistant", Content = responseText });
            }

            if (responseText.Length == 0 && reply.Required)
            {
                // Nothing to send; the turn-end decision below records the outcome. The turn did process any consumed completions.
                this.ConfirmSubagentNotificationsDelivered(consumedSubagentTaskIds);
                break;
            }

            if (followupSourceId is not null && !reply.Required && responseText.Length == 0)
            {
                // The agent chose silence on a follow-up: nothing to send and nothing to redeliver.
                this.ConfirmSubagentNotificationsDelivered(consumedSubagentTaskIds);
                break;
            }

            var messageId = Guid.NewGuid().ToString("N");
            var finalResult = await delivery.DeliverFinalResponseAsync(
                session, responseText, instructionText, streamed.Usage, streamed.SequenceNumber, messageId, cancellationToken).ConfigureAwait(false);
            reply.MarkReplied(finalResult);

            // A written follow-up row owns delivery (retries, expiry), so it is confirmed in any state — releasing
            // it would redeliver into the same idempotency key forever. Without a row (passthrough) and for
            // replies, a send that definitely or possibly failed is released for redelivery, as before the outbox.
            if ((followupSourceId is not null && !reply.Required && finalResult.OutboxId is not null)
                || finalResult.State is not (Outbound.OutboxState.Ambiguous or Outbound.OutboxState.Failed))
            {
                this.ConfirmSubagentNotificationsDelivered(consumedSubagentTaskIds);
            }

            // The text the turn actually finished on. Only set here, so every early return above
            // reports "no clean finish" rather than leaving a caller to guess from history.
            finalText = responseText.Length > 0 ? responseText : null;

            // Done -- exit the tool loop
            break;
        }

        if (reply.Required)
        {
            await this.SettleReplyAsync(reply, delivery, session, channelId, correlationId, turnEnd).ConfigureAwait(false);
        }

        // Inject proactive messages sent during this turn into target sessions.
        // Deferred until after the tool loop to avoid breaking tool_call → tool ordering.
        var deliveredToConversation = false;
        if (turnContext.ProactiveMessages.Collected.Count > 0)
        {
            // A proactive record carries a CHANNEL id, which is not always the conversation key —
            // discord-voice maps to "discord-voice-{tenant}". Comparing the two directly both
            // created a phantom session nobody reads and reported "not delivered here" for every
            // voice conversation.
            var (_, tenantId) = ConversationResolver.ParseConversationId(session.ConversationId);

            foreach (var proactive in turnContext.ProactiveMessages.Collected)
            {
                var targetConversationId = ConversationResolver.ResolveConversationId(
                    proactive.ChannelId, tenantId ?? "default");

                var targetSession = this.sessions.GetOrCreateWithIdleCheck(targetConversationId);

                // When the send happened in THIS session, its real send_message call and result are
                // already in this history — only the delivered text is missing, and gluing it keeps
                // the provider from seeing two assistant messages in a row. Everywhere else the
                // sending run is invisible here (an ephemeral scheduled-task session, a timer's
                // throwaway composer session, or another channel's turn), so the text needs the
                // trace that explains where it came from.
                if (ReferenceEquals(targetSession, session))
                {
                    targetSession.AppendOrGlueAssistantMessage(FormatProactiveHistoryEntry(proactive));
                }
                else
                {
                    // Built without the generation token: the text was already sent, so a cancelled
                    // generation must not drop it from the target conversation.
                    var report = this.deliveryReports is null
                        ? Events.DeliveryReportBuilder.Unrecorded(proactive, Events.RunScope.Current)
                        : await this.deliveryReports.BuildAsync(proactive, Events.RunScope.Current, CancellationToken.None).ConfigureAwait(false);
                    targetSession.AppendMessageGroup(BuildProactiveDeliveryGroup(proactive, report, this.historyTools?.IsEnabled ?? false));
                }

                this.LogProactiveMessageInjected(proactive.ChannelId, proactive.Text.Length);

                deliveredToConversation |= string.Equals(
                    targetConversationId, session.ConversationId, StringComparison.Ordinal);
            }
        }

        // Per-turn latency breakdown — greppable profiling line + rolling aggregates.
        var turnLatency = latency.Build(queueWaitMs);
        this.metrics?.RecordTurnLatency(turnLatency);
        this.LogTurnLatency(
            session.ConversationId, correlationId, isVoice, turnLatency.Rounds,
            turnLatency.QueueWaitMs, turnLatency.TtftMs, turnLatency.LlmMs, turnLatency.ToolMs, turnLatency.E2eMs,
            lastUsage?.PromptTokens ?? 0, lastUsage?.CacheReadTokens ?? 0, lastUsage?.CacheWriteTokens ?? 0);

        // Notify idle
        await client.OnStatusChanged(new AgentStatusInfo
        {
            Status = AgentStatus.Idle,
            ActiveConversations = this.sessions.GetAll().Count(s => s.IsGenerating),
            CurrentModel = this.defaultModel,
            Uptime = DateTimeOffset.UtcNow,
        }).ConfigureAwait(false);

        return new TurnOutcome(finalText, deliveredToConversation, [.. turnContext.ProactiveMessages.Collected.Select(p => p.ChannelId)]);
    }

    /// <summary>Records the outcome of a directed turn (an empty final text sends nothing).</summary>
    private async Task SettleReplyAsync(
        ReplyObligation reply,
        TurnResponseDelivery delivery,
        AgentSession session,
        string channelId,
        string correlationId,
        ReplyTurnEnd turnEnd)
    {
        var outcome = ReplyRule.Decide(reply, turnEnd, delivery.LastSegment is { ReachedOrUnconfirmed: true });
        if (outcome == ReplyOutcomes.Empty)
        {
            this.LogReplyEmpty(session.ConversationId, correlationId);
        }

        await this.RecordReplyOutcomeAsync(reply, channelId, correlationId, outcome, turnEnd == ReplyTurnEnd.Errored ? delivery.LastNotice : null).ConfigureAwait(false);
    }

    /// <summary>Records the turn's single <c>reply_outcome</c> and one <c>merged</c> per merged directed message.</summary>
    private async Task RecordReplyOutcomeAsync(ReplyObligation reply, string channelId, string correlationId, string outcome, Outbound.OutboxResult? sent)
    {
        if (!reply.Required || this.replyOutcomes is null || !reply.TryClaimOutcome())
        {
            return;
        }

        // An upgraded turn (a directed message merged into a subagent turn) records under that message's id.
        correlationId = reply.OutcomeCorrelationId ?? correlationId;

        var result = sent ?? reply.Reply;
        await this.replyOutcomes.RecordAsync(
            new Events.ReplyOutcomeEvent(correlationId, channelId, outcome)
            {
                Rounds = reply.Rounds,
                OutboxId = result?.OutboxId,
                Delivery = result is null ? null : Outbound.OutboxStates.ToWire(result.State),
                UserMessageRowId = reply.UserMessageRowId,
            },
            CancellationToken.None).ConfigureAwait(false);

        foreach (var merged in reply.MergedCorrelationIds)
        {
            await this.replyOutcomes.RecordAsync(
                new Events.ReplyOutcomeEvent(merged, channelId, ReplyOutcomes.Merged) { Into = correlationId, Rounds = reply.Rounds },
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "reply rule: {ConversationId} ended a directed turn ({CorrelationId}) with no text; nothing sent")]
    private partial void LogReplyEmpty(string conversationId, string correlationId);

    private async Task<StreamedTurn> StreamLlmTurnAsync(
        LlmCompletionRequest request,
        TurnResponseDelivery delivery,
        AgentSession session,
        int round,
        string replyConversationId,
        TurnLatencyTracker latency,
        CancellationToken cancellationToken)
    {
        var fullResponse = new StringBuilder();
        var sequenceNumber = 0;
        var toolCallAccumulators = new Dictionary<int, ToolCallAccumulator>();
        LlmTokenUsage? usage = null;

        latency.MarkLlmRequestStart();

        await foreach (var chunk in this.llmClient.StreamCompleteAsync(request, cancellationToken).ConfigureAwait(false))
        {
            if (chunk.ErrorMessage is not null)
            {
                // If the error is a context overflow, try emergency compaction and retry.
                // Only attempt once per turn (LastCompactionRound tracks the last compaction round).
                if (session.LastCompactionRound < 0 && ContextManager.IsContextOverflow(chunk.ErrorMessage))
                {
                    this.LogContextOverflowRetry(session.ConversationId, chunk.ErrorMessage);
                    if (this.memoryExtraction is not null)
                    {
                        this.compaction.FlushExtractionBuffer(session, replyConversationId);
                    }

                    await this.compaction.EmergencyCompactAsync(session, cancellationToken).ConfigureAwait(false);
                    session.LastCompactionRound = round;
                    return new StreamedTurn(StreamOutcome.RetryAfterCompaction, "", [], null, 0);
                }

                await delivery.PersistLlmErrorAsync(chunk.ErrorMessage, cancellationToken).ConfigureAwait(false);
                return new StreamedTurn(StreamOutcome.Errored, "", [], null, 0);
            }

            // Accumulate text content
            if (chunk.ContentDelta is not null)
            {
                latency.MarkFirstToken();
                fullResponse.Append(chunk.ContentDelta);
                await delivery.StreamChunkAsync(chunk.ContentDelta, sequenceNumber++).ConfigureAwait(false);
            }

            // Accumulate tool call deltas (may be multiple per chunk)
            if (chunk.ToolCallDeltas is { Count: > 0 } deltas)
            {
                latency.MarkFirstToken();

                foreach (var delta in deltas)
                {
                    if (!toolCallAccumulators.TryGetValue(delta.Index, out var acc))
                    {
                        acc = new ToolCallAccumulator { Index = delta.Index };
                        toolCallAccumulators[delta.Index] = acc;
                    }

                    if (delta.Id is not null)
                    {
                        acc.Id = delta.Id;
                    }

                    if (delta.Name is not null)
                    {
                        acc.Name = delta.Name;
                    }

                    if (delta.ArgumentsDelta is not null)
                    {
                        acc.Arguments.Append(delta.ArgumentsDelta);
                    }
                }
            }

            if (chunk.IsComplete)
            {
                usage = chunk.Usage;
            }
        }

        latency.MarkLlmRequestEnd();

        // Build completed tool calls from accumulators
        var toolCalls = toolCallAccumulators.Values
            .OrderBy(acc => acc.Index)
            .Select(acc => new LlmToolCall
            {
                Id = acc.Id ?? $"call_{acc.Index}",
                Name = acc.Name ?? "unknown",
                Arguments = acc.Arguments.ToString(),
            })
            .ToList();

        return new StreamedTurn(StreamOutcome.Completed, fullResponse.ToString(), toolCalls, usage, sequenceNumber);
    }

    private async Task<ToolRoundOutcome> ExecuteToolRoundAsync(
        AgentSession session,
        TurnResponseDelivery delivery,
        ToolExecutionContext turnContext,
        IReadOnlyList<LlmToolCall> toolCalls,
        string? assistantContent,
        DoomLoopDetector doomLoopDetector,
        int round,
        string replyConversationId,
        TurnLatencyTracker latency,
        HashSet<string> consumedSubagentTaskIds,
        CancellationToken cancellationToken)
    {
        // Add the assistant message with tool calls to history
        session.AddMessage(new LlmMessage
        {
            Role = "assistant",
            Content = assistantContent,
            ToolCalls = toolCalls,
        });

        // Per-round tool-call attribution state. roundRecordId stays null on
        // tool-only responses (no text saved); roundToolEntries accumulates as
        // each tool runs in this round.
        var roundToolEntries = new List<Storage.ToolCallSummaryEntry>(toolCalls.Count);

        // Deliver + persist the pre-tool text segment. Persistence makes UI history
        // match what was streamed; delivery (OnResponseComplete) ensures finalize-only
        // channels (e.g. Discord DM) actually post the narration instead of silently
        // dropping it. Without this, only the final post-tool text reached Discord and
        // users saw "only the last half" of multi-segment responses.
        var roundRecordId = await delivery.DeliverPreToolTextAsync(assistantContent, cancellationToken).ConfigureAwait(false);

        this.LogToolCallsRequested(session.ConversationId, toolCalls.Count, round + 1);

        // Doom loop detection: if the model keeps making identical tool calls,
        // stop the loop to avoid wasting tokens and API calls.
        if (doomLoopDetector.Check(toolCalls))
        {
            this.LogDoomLoopDetected(session.ConversationId, toolCalls[^1].Name);

            if (!turnContext.Reply.Directed)
            {
                // A timer, scheduled task or follow-up has nobody waiting on this turn: stop quietly, never speak the canned apology.
                foreach (var toolCall in toolCalls)
                {
                    session.AddMessage(new LlmMessage { Role = "tool", Content = SkippedToolResult, ToolCallId = toolCall.Id });
                }

                return ToolRoundOutcome.DoomHalted;
            }

            // Add a text response explaining the issue
            var doomMessage = "I appear to be stuck in a loop making the same tool call repeatedly. " +
                "Let me stop and summarize what I've accomplished so far.";
            session.AddMessage(new LlmMessage { Role = "assistant", Content = doomMessage });

            await delivery.DeliverDoomLoopAsync(doomMessage, cancellationToken).ConfigureAwait(false);
            return ToolRoundOutcome.DoomHalted;
        }

        // Execute each tool call and add results to history
        foreach (var toolCall in toolCalls)
        {
            // TELEMETRY-ONLY redaction: an mcp__* tool's args/output are sensitive by default
            // (incident content, PII, telemetry). Sanitized values are used ONLY for the
            // Bridge-facing ToolExecutionMessage, the log line below, and the persisted tool-call
            // summary. The REAL arguments still dispatch to the tool registry (→ Bridge) below,
            // and the REAL result still lands in the LLM tool-result message — redaction never
            // changes tool behavior.
            var sanitizedArguments = McpTelemetrySanitizer.Input(toolCall.Name, toolCall.Arguments);

            // Notify Bridge: tool started
            await delivery.NotifyToolStartedAsync(toolCall.Name, sanitizedArguments).ConfigureAwait(false);

            this.LogToolExecuting(session.ConversationId, toolCall.Name, sanitizedArguments);
            var stopwatch = Stopwatch.StartNew();
            // A per-call copy: ProactiveMessages (and later Reply) are shared references, so collection still works.
            var callContext = turnContext with { ToolCallId = toolCall.Id, ToolRound = round };
            var result = await this.toolRegistry.ExecuteAsync(toolCall, callContext, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            latency.AddToolMs(stopwatch.ElapsedMilliseconds);
            this.LogToolExecuted(session.ConversationId, toolCall.Name, result.Success, stopwatch.ElapsedMilliseconds);

            // Build the tool result content — REAL, UNREDACTED. This is what the LLM sees.
            var toolContent = result.Success
                ? result.Content
                : string.Create(CultureInfo.InvariantCulture, $"Error: {result.Error}");

            // Add tool result message to history
            session.AddMessage(new LlmMessage
            {
                Role = "tool",
                Content = toolContent,
                ToolCallId = toolCall.Id,
                EvidenceId = result.EvidenceId,
            });

            // Capture a compact summary entry for this round's tool block (redacted for MCP tools).
            roundToolEntries.Add(new Storage.ToolCallSummaryEntry(
                Name: toolCall.Name,
                Args: Storage.ToolCallSummary.TruncateArgs(toolCall.Name, toolCall.Arguments),
                Ok: result.Success,
                Pos: "after"));

            // Notify Bridge: tool completed/failed (redacted for MCP tools — args AND output).
            var sanitizedOutput = McpTelemetrySanitizer.Output(
                toolCall.Name, result.Success ? result.Content : result.Error);
            await delivery.NotifyToolCompletedAsync(
                toolCall.Name, sanitizedArguments,
                sanitizedOutput,
                result.Success, stopwatch.Elapsed).ConfigureAwait(false);
        }

        // Attribute this round's tools and flush any patches to the message store.
        // Tool-only responses (roundRecordId == null) buffer entries as "before"
        // for the next text-bearing record without producing a patch yet.
        delivery.RecordRoundTools(roundRecordId, roundToolEntries);
        await delivery.FlushAttributionPatchesAsync(cancellationToken).ConfigureAwait(false);

        // Drain any user messages that arrived during tool execution
        var pendingMessages = session.DrainPendingMessages();
        if (pendingMessages.Count > 0)
        {
            foreach (var pending in pendingMessages)
            {
                // A completion of a subagent that was started in a NON-private channel (the guild) and re-pointed here
                // (transfer_session) is not part of this conversation's turn: its text may derive from a channel others
                // read. Hand it back so it runs as its own turn, where its origin decides whether it may feed working
                // memory. One started in a private channel (e.g. dm → voice) is the owner's own and is injected as usual.
                if (pending.OriginChannelId is { } origin && this.workingMemory?.IsPrivateChannel(origin) != true)
                {
                    session.EnqueuePending(pending);
                    this.LogComposerMessageDeferred(session.ConversationId, pending.Source);
                    continue;
                }

                // A durable completion notification injected mid-turn is consumed by THIS
                // turn — track it so the owning turn's final delivery acknowledges it.
                if (pending.SubagentTaskId is not null)
                {
                    consumedSubagentTaskIds.Add(pending.SubagentTaskId);
                    if (Events.RunScope.Current is { } currentRun)
                    {
                        this.subagentEvidence?.Inherit(currentRun, pending.SubagentTaskId);
                    }
                }

                var pendingBehavior = MessageSourceBehavior.For(pending.Source);

                // A focused-composer source (a fired timer) is not part of the conversation, so it
                // must never be injected here as a user message. Hand it back to the session queue
                // and let it have its own composer run once this turn finishes.
                if (pendingBehavior.UsesFocusedComposer)
                {
                    session.EnqueuePending(pending);
                    this.LogComposerMessageDeferred(session.ConversationId, pending.Source);
                    continue;
                }

                if (pendingBehavior.RequiresReplyOutcome)
                {
                    if (turnContext.Reply.CanUpgrade)
                    {
                        // A directed message landed in a turn with no obligation (subagent completion): the turn now owes it a reply.
                        turnContext.Reply.UpgradeToDirected(pending.CorrelationId);
                        delivery.AnswerMerged(pending.CorrelationId);
                    }
                    else
                    {
                        // Answered by this turn: it gets a `merged` outcome pointing at this turn's message.
                        turnContext.Reply.AddMerged(pending.CorrelationId);
                    }
                }

                var userText = pendingBehavior.PendingInjectionLabelPrefix is { } prefix
                    ? prefix + pending.Text
                    : pending.Text;

                session.AddMessage(new LlmMessage
                {
                    Role = "user",
                    Content = userText,
                    MessageType = pendingBehavior.PendingInjectionMessageType,
                    Timestamp = this.SentAt(pending),
                });

                var sourceLabel = pending.Source.ToString();
                this.LogMessageInjectedMidTurn(session.ConversationId, sourceLabel);
            }
        }

        // Compact conversation if context is getting large.
        // Re-compaction is allowed after a cooldown of MinRoundsBetweenCompactions rounds.
        var roundsSinceCompaction = session.LastCompactionRound < 0
            ? int.MaxValue
            : round - session.LastCompactionRound;
        if (roundsSinceCompaction >= MinRoundsBetweenCompactions && this.compaction.ShouldCompact(session))
        {
            if (this.memoryExtraction is not null)
            {
                this.compaction.FlushExtractionBuffer(session, replyConversationId);
            }

            await this.compaction.CompactConversationAsync(session, cancellationToken).ConfigureAwait(false);
            session.LastCompactionRound = round;
        }

        // Loop back for next LLM call with tool results
        return ToolRoundOutcome.Continue;
    }

    /// <summary>
    /// The text recorded into a channel's session history when a proactive /
    /// timer message is delivered there. Recorded verbatim so it reads as a
    /// natural phrase — not wrapped in a "[proactive message sent to …]"
    /// annotation (user feedback 2026-05-15).
    /// </summary>
    internal static string FormatProactiveHistoryEntry(ProactiveMessageRecord proactive)
        => proactive.Text;

    /// <summary>
    /// Records a proactive delivery in the TARGET conversation as two messages: a system-recorded
    /// delivery report (who produced the message, when, in which run, with which evidence — rendered
    /// from the event log) and the delivered text.
    /// <para>
    /// The send is issued from a session the target conversation cannot see — an ephemeral
    /// scheduled-task run, a fired timer's focused run, or another channel's turn. With no cause in
    /// sight the model read the bare text as proof of invention and retracted true messages; the
    /// first fix reconstructed a <c>send_message</c> call and receipt here, which was itself a forged
    /// trace. The report states the provenance honestly instead, and its evidence IDs resolve through
    /// <c>event_get</c>. The explanation never goes into the delivered text itself (rejected on
    /// 2026-05-15 because it leaked into what the user saw).
    /// </para>
    /// <para>
    /// The group opens on a <c>user</c>-role note so it is a well-formed turn wherever it lands: the
    /// target conversation usually ends on an assistant message, and two assistant messages in a row
    /// are rejected by the OpenAI and Copilot APIs.
    /// </para>
    /// </summary>
    internal static IReadOnlyList<LlmMessage> BuildProactiveDeliveryGroup(ProactiveMessageRecord proactive, Events.DeliveryReport report, bool eventGetAvailable = false) =>
    [
        new LlmMessage
        {
            Role = "user",
            Content = Events.DeliveryReportRenderer.Render(report, eventGetAvailable),
            MessageType = LlmMessageType.ProactiveDeliveryTrace,
        },
        new LlmMessage
        {
            Role = "assistant",
            Content = FormatProactiveHistoryEntry(proactive),
            MessageType = LlmMessageType.Proactive,
        },
    ];

    /// <summary>
    /// The trigger notice that opens a delivery trace. Marked as automated because it occupies the
    /// <c>user</c> slot without the user having said anything.
    /// </summary>
    internal static string AutomatedNotice(string? trigger) =>
        "[automated notice — the user did not say this] "
        + (string.IsNullOrWhiteSpace(trigger)
            ? "You sent the message below from another conversation, which is why nothing here "
              + "leads up to it."
            : $"Your {trigger} fired and ran in its own session, which is why nothing here leads "
              + "up to what follows.");

    /// <summary>
    /// Replace the session's trailing assistant message with the barge-in
    /// truncated text (already ends with "…"). If the tail is not a plain
    /// assistant message, append a new assistant turn instead.
    /// </summary>
    internal static void TruncateLastAssistantTurn(AgentSession session, string playedText)
    {
        session.ReplaceOrAppendTrailingAssistant(playedText);
    }

    /// <summary>Bridge → Agent barge-in entrypoint.</summary>
    public async Task RecordInterruptedAssistantTurnAsync(string conversationId, string playedText)
    {
        var session = this.sessions.GetOrCreateWithIdleCheck(conversationId);

        // In-memory LLM context: the agent should "remember" only what it said. Skipped while a
        // composer run owns the turn — this session's trailing assistant message then belongs to
        // an earlier, finished turn, and rewriting it would destroy an unrelated reply.
        if (!session.ForeignTurnInFlight)
        {
            TruncateLastAssistantTurn(session, playedText);
        }

        // Durable history. Mark pending so the persist site writes playedText
        // (case 1: generation still running — the Greg case).
        session.MarkInterrupted(playedText);

        // Case 2: the turn was ALREADY persisted before the interrupt arrived
        // (late barge-in on a short reply) — update the existing row now.
        var recordId = session.LastAssistantRecordId;
        if (recordId != 0)
        {
            await this.messageStore.UpdateContentAsync(
                recordId, playedText, CancellationToken.None).ConfigureAwait(false);
            session.ClearInterruption();
        }

        this.LogTurnInterruptedRecorded(conversationId, playedText.Length);
    }

    /// <summary>Test-only: reach the session for a conversation.</summary>
    internal AgentSession GetOrCreateSessionForTest(string conversationId)
        => this.sessions.GetOrCreateWithIdleCheck(conversationId);

    /// <summary>Accumulates streaming tool call deltas into a complete tool call.</summary>
    private sealed class ToolCallAccumulator
    {
        public required int Index { get; init; }
        public string? Id { get; set; }
        public string? Name { get; set; }
        public StringBuilder Arguments { get; } = new();
    }

    /// <summary>
    /// Fast memory pre-fetch: embeds the latest user message and searches for
    /// semantically similar memories. Returns a formatted string of relevant
    /// memories to inject into the system prompt, or null if none found.
    /// Runs in ~50-100ms (embedding + sqlite-vec query), zero LLM cost.
    /// </summary>


    // ── Image / Multimodal Support ────────────────────────────────────────

    /// <summary>MIME types we accept as images for LLM vision.</summary>
    private static readonly HashSet<string> SupportedImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg", "image/png", "image/gif", "image/webp",
    };

    /// <summary>Maximum image size in bytes (20 MB — Anthropic's limit).</summary>
    private const long MaxImageBytes = 20 * 1024 * 1024;

    /// <summary>
    /// Builds multimodal content blocks from text + attachments.
    /// Downloads image URLs and converts to base64. Returns null if there are
    /// no image attachments (text-only message).
    /// </summary>
    /// <summary>
    /// Splits attachments into those usable as vision input and the MIME types that were
    /// rejected. Extracted as a pure function so the classification — the step that silently
    /// decided an image was not an image — is directly testable, and so the caller can say
    /// what it dropped instead of returning null with no trace.
    /// </summary>
    /// <param name="attachments">Attachments as they arrived with the message.</param>
    internal static (List<Contracts.Messages.MediaAttachment> Usable, List<string> RejectedMimeTypes)
        ClassifyImageAttachments(IReadOnlyList<Contracts.Messages.MediaAttachment> attachments)
    {
        var usable = new List<Contracts.Messages.MediaAttachment>(attachments.Count);
        var rejected = new List<string>();

        foreach (var attachment in attachments)
        {
            if (SupportedImageTypes.Contains(attachment.MimeType))
            {
                usable.Add(attachment);
            }
            else
            {
                rejected.Add(attachment.MimeType);
            }
        }

        return (usable, rejected);
    }

    private async Task<IReadOnlyList<LlmContentBlock>?> BuildContentBlocksAsync(
        string text,
        IReadOnlyList<Contracts.Messages.MediaAttachment>? attachments,
        CancellationToken cancellationToken)
    {
        if (attachments is null or { Count: 0 })
        {
            return null;
        }

        // Filter to supported image types only
        var (images, rejectedMimeTypes) = ClassifyImageAttachments(attachments);
        if (rejectedMimeTypes.Count > 0)
        {
            // Cold path: building the list is only paid for when something is actually dropped.
            var rejectedList = string.Join(", ", rejectedMimeTypes);
            this.LogAttachmentsNotUsableAsImages(rejectedMimeTypes.Count, rejectedList);
        }

        if (images.Count == 0)
        {
            return null;
        }

        var blocks = new List<LlmContentBlock>();

        // Add image blocks first (providers generally expect images before text)
        using var httpClient = this.httpClientFactory.CreateClient("media-download");

        foreach (var image in images)
        {
            try
            {
                byte[] imageBytes;
                if (image.Data is { Length: > 0 })
                {
                    imageBytes = image.Data;
                }
                else if (!string.IsNullOrEmpty(image.Url))
                {
                    imageBytes = await httpClient.GetByteArrayAsync(image.Url, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    this.LogAttachmentWithoutContent(image.FileName ?? "unknown", image.MimeType);
                    continue;
                }

                if (imageBytes.Length > MaxImageBytes)
                {
                    this.LogImageTooLarge(image.FileName ?? "unknown", imageBytes.Length);
                    continue;
                }

                var base64 = Convert.ToBase64String(imageBytes);
                blocks.Add(LlmContentBlock.ImageBlock(base64, image.MimeType));
                this.LogImageAttached(image.FileName ?? "unknown", image.MimeType, imageBytes.Length);
            }
#pragma warning disable CA1031 // Must not fail the message due to a bad attachment
            catch (Exception ex)
            {
                this.LogImageDownloadFailed(image.FileName ?? image.Url ?? "unknown", ex.Message);
            }
#pragma warning restore CA1031
        }

        if (blocks.Count == 0)
        {
            // Every image failed individually. Each failure logged its own reason; this line is
            // what says the MESSAGE ends up carrying no media at all, which is the fact the user
            // experiences ("it says it cannot see the image").
            this.LogNoImageBlocksBuilt(images.Count);
            return null;
        }

        // Add text block after images
        if (!string.IsNullOrEmpty(text))
        {
            blocks.Add(LlmContentBlock.TextBlock(text));
        }

        return blocks;
    }

    // ── Slash Commands ─────────────────────────────────────────────────

    /// <summary>
    /// Synchronous-result counterpart to the text-prefix slash-command path:
    /// dispatches <c>/compact</c> / <c>/context</c> (parameter-less) for a
    /// channel and returns the human-readable response text. Used by the
    /// Bridge to back Discord application slash commands that mirror the
    /// existing text triggers — the Bridge posts the result as the Discord
    /// interaction reply rather than streaming through the message bus.
    /// </summary>
    public async Task<string> RunInlineSlashCommandAsync(
        string channelId, string commandText, CancellationToken cancellationToken)
    {
        var trimmed = (commandText ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return $"Unknown inline command: `{commandText}`. Try `/compact` or `/context`.";
        }

        var session = this.sessions.GetOrCreateWithIdleCheck(channelId);

        // Match `/<word>` exactly so e.g. "/CompactExtra" or "hello /compact" do
        // not accidentally trigger.
        var space = trimmed.IndexOfAny(InlineCommandWordSeparators);
        var word = space < 0 ? trimmed : trimmed[..space];

        if (string.Equals(word, "/compact", StringComparison.OrdinalIgnoreCase))
        {
            return await this.slashCommandHandler.HandleCompactCommandAsync(session, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(word, "/context", StringComparison.OrdinalIgnoreCase))
        {
            return this.slashCommandHandler.HandleContextCommand(session);
        }

        return $"Unknown inline command: `{commandText}`. Try `/compact` or `/context`.";
    }

    /// <summary>
    /// Compact a channel's conversation on demand (flush extraction + LLM summarization).
    /// Called by the admin API to simulate idle compaction.
    /// </summary>
    public async Task<CompactConversationResult> CompactChannelAsync(string channelId, CancellationToken cancellationToken)
    {
        if (!this.sessions.TryGet(channelId, out var session) || session is null)
        {
            return new CompactConversationResult { Success = false, Error = $"No active session for channel '{channelId}'" };
        }

        var beforeCount = session.MessageCount;
        if (beforeCount < 6)
        {
            return new CompactConversationResult { Success = false, Error = $"Not enough messages to compact ({beforeCount}, need at least 6)" };
        }

        if (this.memoryExtraction is not null)
        {
            this.compaction.FlushExtractionBuffer(session, channelId);
            await this.compaction.WaitForExtractionIdleAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        }

        await this.compaction.CompactConversationAsync(session, cancellationToken).ConfigureAwait(false);

        return new CompactConversationResult
        {
            Success = true,
            MessagesBefore = beforeCount,
            MessagesAfter = session.MessageCount,
        };
    }

    /// <inheritdoc />
    public IReadOnlyList<string> ListIdleConversations(DateTimeOffset idleBefore) =>
        [.. this.sessions.GetAll()
            .Where(s => s.PersistsDigest
                && s.MessageCount > 0
                && !s.IsGenerating
                && s.LastMessageAt <= idleBefore
                && !SubagentConversationIds.IsSubagentConversation(s.ConversationId))
            .Select(s => s.ConversationId)
            .Order(StringComparer.Ordinal)];

    /// <inheritdoc />
    public int CountEvictableMessages(string conversationId) =>
        this.sessions.TryGet(conversationId, out var session) && session is not null ? this.compaction.CountEvictable(session) : 0;

    /// <inheritdoc />
    public async Task<MaintenanceCompactionOutcome> CompactForMaintenanceAsync(string conversationId, int minSegmentMessages, CancellationToken cancellationToken)
    {
        if (!this.sessions.TryGet(conversationId, out var session) || session is null)
        {
            return MaintenanceCompactionOutcome.NoSession;
        }

        if (!session.PersistsDigest)
        {
            return MaintenanceCompactionOutcome.NotPersisted;
        }

        if (session.IsGenerating || session.PendingMessageCount > 0)
        {
            return MaintenanceCompactionOutcome.Busy;
        }

        return await this.compaction.CompactForMaintenanceAsync(session, minSegmentMessages, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Test seam: runs right after a Part B compaction registered itself for cancellation, before the pending-message re-check.</summary>
    internal Action<AgentSession>? AfterWindowCompactionRegistered { get; set; }

    /// <summary>
    /// Part B: when <see cref="WorkingMemory.WorkingMemoryOptions.CompactWindow"/> is on and the conversation's history is
    /// over <see cref="WorkingMemory.WorkingMemoryOptions.RecentWindowTokens"/>, runs the maintenance compaction now (one step: the newest whole turns up to about half of the budget stay verbatim, at least the newest turn; nothing runs unless
    /// the evictable part is at least half the budget, so the cached history prefix stays stable between cuts).
    /// With Part A on it first waits for a pending working-memory update, so nothing evicted exists only in a
    /// not-yet-updated working memory. Returns null when nothing ran; an arriving message cancels it.
    /// </summary>
    internal async Task<MaintenanceCompactionOutcome?> CompactRecentWindowAsync(AgentSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (this.workingMemory is not { } memory)
        {
            return null;
        }

        var options = memory.Options;
        if (!options.CompactWindow || !RecentWindowPolicy.IsOverBudget(session, options.RecentWindowTokens))
        {
            return null;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        this.windowCompactions[session.ConversationId] = cts;
        try
        {
            this.AfterWindowCompactionRegistered?.Invoke(session);

            // Registered first, checked second: the consumer enqueues a message before it looks for a registration, so
            // either this check sees the message or the consumer sees the registration and cancels — never neither.
            if (session.IsGenerating || session.PendingMessageCount > 0)
            {
                return null;
            }

            if (options.Enabled
                && memory.HasPendingUpdates
                && !await memory.WaitForIdleAsync(RecentWindowPolicy.WorkingMemoryLagWait, cts.Token).ConfigureAwait(false))
            {
                this.LogRecentWindowDeferred(session.ConversationId);
                return null;
            }

            var outcome = await this.compaction.CompactForRecentWindowAsync(session, options.RecentWindowTokens, cts.Token).ConfigureAwait(false);
            this.LogRecentWindowCompacted(session.ConversationId, outcome, session.MessageCount);
            return outcome;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return MaintenanceCompactionOutcome.Cancelled;
        }
        finally
        {
            this.windowCompactions.TryRemove(new KeyValuePair<string, CancellationTokenSource>(session.ConversationId, cts));
        }
    }

    private static void CancelQuietly(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The compaction finished and disposed its source meanwhile.
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[window] {ConversationId} post-reply compaction: {Outcome}, messages now {MessageCount}")]
    private partial void LogRecentWindowCompacted(string conversationId, MaintenanceCompactionOutcome outcome, int messageCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "[window] {ConversationId} post-reply compaction deferred: working-memory update still pending")]
    private partial void LogRecentWindowDeferred(string conversationId);

    // ── Conversation compaction helper (pure; used by CompactionOrchestrator + tests) ──

    /// <summary>
    /// Returns true when the post-strip history is small enough that running
    /// summarization on top would be counter-productive (it would collapse
    /// freshly-generated verbose image descriptions into a short summary).
    /// Threshold matches <see cref="CompactionOrchestrator.CompactionThreshold"/> — i.e. the same
    /// boundary that triggers proactive compaction in the normal tool loop.
    /// Internal for unit testing; pure function, no side effects.
    /// </summary>
    internal static bool StripAloneSufficient(int strippedTokens, int contextWindow)
    {
        var threshold = (int)(contextWindow * CompactionOrchestrator.CompactionThreshold);
        return strippedTokens < threshold;
    }

    /// <summary>
    /// Appends placeholders for image attachments to the message text so
    /// persisted history reflects that images were present.
    /// </summary>
    private static string AppendAttachmentPlaceholders(string text, IReadOnlyList<Contracts.Messages.MediaAttachment>? attachments)
    {
        if (attachments is null || attachments.Count == 0)
        {
            return text;
        }

        var sb = new System.Text.StringBuilder(text);
        foreach (var att in attachments)
        {
            sb.AppendLine();
            sb.Append(CultureInfo.InvariantCulture, $"[image attached: {att.MimeType}]");
        }

        return sb.ToString();
    }

    // ── Status & config ────────────────────────────────────────────────

    /// <inheritdoc />
    public Task AbortGenerationAsync(string conversationId)
    {
        if (this.sessions.TryGet(conversationId, out var session) && session is not null)
        {
            session.AbortGeneration();
            this.LogGenerationAborted(conversationId);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<AgentStatusInfo> GetStatusAsync(CancellationToken cancellationToken)
    {
        var allSessions = this.sessions.GetAll();

        return Task.FromResult(new AgentStatusInfo
        {
            Status = allSessions.Any(s => s.IsGenerating) ? AgentStatus.Processing : AgentStatus.Idle,
            ActiveConversations = allSessions.Count(s => s.IsGenerating),
            CurrentModel = this.defaultModel,
            Uptime = DateTimeOffset.UtcNow,
        });
    }

    /// <inheritdoc />
    public string GetDefaultModel() => this.modelProvider.DefaultModel;

    /// <inheritdoc />
    public void SetDefaultModel(string model, int contextWindow = 128_000, int maxOutputTokens = 8_192)
    {
        this.modelProvider.SetDefaultModel(model, contextWindow, maxOutputTokens);
        this.LogDefaultModelChanged(model, contextWindow, maxOutputTokens);
    }

    /// <inheritdoc />
    public void SetMemoryModel(string? model)
    {
        this.modelProvider.SetMemoryModel(model);
        this.LogMemoryModelChanged(model ?? "(default)");
    }

    /// <inheritdoc />
    public Task UpdateConfigAsync(AgentConfigUpdate config, CancellationToken cancellationToken)
    {
        if (config.SystemPrompt is not null)
        {
            // Write to personality file so it persists and takes effect on next BuildPrompt
            WritePersonality(config.SystemPrompt);
        }

        if (config.MaxTokens.HasValue)
        {
            this.maxTokens = config.MaxTokens.Value;
        }

        if (config.Temperature.HasValue)
        {
            this.temperature = config.Temperature.Value;
        }

        if (config.MaxConcurrentSubagents.HasValue)
        {
            this.subagentRegistry?.SetMaxConcurrent(config.MaxConcurrentSubagents.Value);
        }

        this.LogConfigUpdated(this.defaultModel, this.maxTokens, this.temperature);
        return Task.CompletedTask;
    }

    // ── Session management ─────────────────────────────────────────────

    /// <summary>Compact seeded history when it exceeds this many messages.</summary>
    private const int SeedCompactionThreshold = 20;

    /// <inheritdoc />
    /// <summary>
    /// Per-channel snapshot of the most recent pre-transfer history, used to power
    /// <see cref="RevertTransferAsync"/>. Only the latest snapshot per channel is
    /// retained — a subsequent transfer to the same channel overwrites the prior
    /// snapshot. Snapshots are in-memory only; an agent restart drops them.
    /// </summary>
    private readonly ConcurrentDictionary<string, IReadOnlyList<LlmMessage>> transferSnapshots = new();

    /// <inheritdoc/>
    public Task TransferSessionAsync(
        string targetConversationId,
        IReadOnlyList<LlmMessage> seedMessages,
        CancellationToken cancellationToken)
    {
        var targetSession = this.sessions.GetOrCreateWithIdleCheck(targetConversationId);

        // Snapshot pre-transfer history BEFORE drain + seed. Even an empty snapshot
        // is kept so that a revert truly restores "the state before this transfer"
        // (which can be no history at all if the target was fresh).
        this.transferSnapshots[targetConversationId] = targetSession.GetHistory();

        // Drain target's stale extraction buffer — its contents pertain to whatever
        // conversation was happening before the transfer, which is now wiped. Carrying
        // those entries forward would pollute later memory extraction with stale fragments.
        _ = targetSession.DrainExtractionBuffer();

        // Replace target's in-memory history with the seeded payload from the tool.
        // maxHistory: int.MaxValue makes the trim a no-op — we trust the slicer/tool
        // to keep the slice small. (Slicer caps at ~10 messages tail + 1 marker.)
        this.sessions.Seed(targetConversationId, seedMessages, maxHistory: int.MaxValue);
        this.LogTransferSeeded(targetConversationId, seedMessages.Count);

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<bool> RevertTransferAsync(string channelId, CancellationToken cancellationToken)
    {
        if (!this.transferSnapshots.TryRemove(channelId, out var snapshot))
        {
            this.LogRevertNoSnapshot(channelId);
            return Task.FromResult(false);
        }

        // Replace the current history with the snapshot, using Seed semantics.
        // Pre-transfer extraction buffer state isn't restored — that buffer is for
        // memory extraction and shouldn't be revived just because the conversation
        // state was rolled back.
        this.sessions.Seed(channelId, snapshot, maxHistory: int.MaxValue);
        this.LogTransferReverted(channelId, snapshot.Count);
        return Task.FromResult(true);
    }

    public async Task SeedHistoryAsync(string channelId, HubChatMessage[] messages, CancellationToken cancellationToken)
    {
        // Skip seeding if the session already has state (restored from snapshot).
        // The snapshot contains the full LLM conversation including tool calls,
        // which is richer than what MessageStore can provide (text only).
        if (this.sessions.TryGet(channelId, out var existingSession)
            && existingSession is not null
            && existingSession.MessageCount > 0)
        {
            this.LogSeedSkipped(channelId, existingSession.MessageCount);
            return;
        }

        // Seeded messages keep the time they were really sent (the stamp the model sees is derived
        // from it); a message the Bridge could not date stays undated and is simply not stamped.
        var llmMessages = messages.Select(m => new LlmMessage
        {
            Role = m.Role,
            Content = m.Text,
            Timestamp = m.Timestamp,
        }).ToList();

        // The digest already covers everything up to CoversThroughTs (the snapshot was lost but
        // messages.db survived): re-feeding it would duplicate context.
        var digest = await this.digests.GetDigestAsync(channelId, cancellationToken).ConfigureAwait(false);
        if (digest is not null)
        {
            llmMessages = llmMessages.Where(m => m.Timestamp > digest.CoversThroughTs).ToList();
        }

        this.sessions.Seed(channelId, llmMessages, this.sessionConfig.MaxHistory);
        this.LogHistorySeeded(channelId, llmMessages.Count);

        // Compact seeded history if it's large enough. This evicts older messages into the
        // conversation digest, keeping the most recent exchanges for immediate context.
        // Important details are already preserved in long-term memory.
        if (llmMessages.Count >= SeedCompactionThreshold)
        {
            if (this.sessions.TryGet(channelId, out var session) && session is not null)
            {
                if (this.memoryExtraction is not null)
                {
                    this.compaction.FlushExtractionBuffer(session, channelId);
                }

                await this.compaction.CompactConversationAsync(session, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async Task ResetSessionAsync(string channelId, CancellationToken cancellationToken)
    {
        this.sessions.Reset(channelId);
        // Also drop any transfer snapshot for this channel — if the user is clearing
        // the channel they explicitly don't want the pre-transfer history coming back
        // via a later revert_transfer call.
        this.transferSnapshots.TryRemove(channelId, out _);

        // The owner asked for a clean slate: the digest of the evicted past goes too.
        if (await this.digests.DeleteDigestAsync(channelId, cancellationToken).ConfigureAwait(false))
        {
            this.LogDigestDeleted(channelId, "reset");
        }

        // Working memory is shared by the private channels: a reset of any of them clears it (D10).
        if (this.workingMemory is { } memory && memory.IsPrivateChannel(ConversationResolver.ParseConversationId(channelId).ChannelId))
        {
            await memory.ClearAsync("reset", cancellationToken).ConfigureAwait(false);
        }

        this.LogSessionReset(channelId);
    }

    /// <inheritdoc />
    public async Task ResetRecallExposedSessionsAsync(CancellationToken cancellationToken)
    {
        foreach (var channelId in this.sessions.ResetRecallExposed())
        {
            this.transferSnapshots.TryRemove(channelId, out _);

            // A digest may quote recalled, now-purged text.
            if (await this.digests.DeleteDigestAsync(channelId, cancellationToken).ConfigureAwait(false))
            {
                this.LogDigestDeleted(channelId, "recall_reset");
            }
        }
    }

    /// <inheritdoc />
    public async Task ResetAllSessionsAsync(CancellationToken cancellationToken)
    {
        this.sessions.ResetAll();
        this.transferSnapshots.Clear();
        var deletedDigests = await this.digests.DeleteAllDigestsAsync(cancellationToken).ConfigureAwait(false);
        if (deletedDigests > 0)
        {
            this.LogDigestDeleted("*", "reset_all");
        }

        if (this.workingMemory is not null)
        {
            await this.workingMemory.ClearAsync("reset_all", cancellationToken).ConfigureAwait(false);
        }

        this.LogAllSessionsReset();
    }

    /// <inheritdoc />
    public void SetActiveChannels(string[] channelIds)
    {
        this.activeChannelStore.Set(channelIds);
        var channelList = string.Join(", ", channelIds);
        this.LogActiveChannelsSet(channelIds.Length, channelList);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetActiveChannels() => this.activeChannelStore.Get();

    // ── Personality management ───────────────────────────────────────────

    /// <inheritdoc />
    public Task<string> GetPersonalityAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(LoadPersonality());
    }

    /// <inheritdoc />
    /// <summary>Maximum character count for personality (~1000 tokens).</summary>
    private const int MaxPersonalityCharacters = 4000;

    public async Task SetPersonalityAsync(string personality, CancellationToken cancellationToken)
    {
        if (personality.Length > MaxPersonalityCharacters)
        {
            personality = personality[..MaxPersonalityCharacters];
        }

        WritePersonality(personality);

        // Detect voice gender from personality via LLM and report to Bridge
        _ = Task.Run(async () =>
        {
            try
            {
                var gender = await this.DetectVoiceGenderAsync(personality, cancellationToken).ConfigureAwait(false);
                var client = this.bridgeClientAccessor.Client;
                if (client is not null)
                {
                    await client.OnVoiceGenderDetected(gender).ConfigureAwait(false);
                    this.LogVoiceGenderDetected(gender);
                }
            }
            catch (Exception ex)
            {
                this.LogVoiceGenderDetectionFailed(ex.Message);
            }
        }, cancellationToken);
    }

    // ── System-prompt management ─────────────────────────────────────────

    /// <inheritdoc />
    public Task<Contracts.SystemPrompt.SystemPromptConfig> GetSystemPromptConfigAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(this.systemPromptStore?.Read() ?? Contracts.SystemPrompt.SystemPromptDefaults.Create());
    }

    /// <inheritdoc />
    public Task<Contracts.SystemPrompt.SystemPromptValidationResult> SetSystemPromptConfigAsync(
        Contracts.SystemPrompt.SystemPromptConfig config, CancellationToken cancellationToken)
    {
        var oldConfig = this.systemPromptStore?.Read() ?? Contracts.SystemPrompt.SystemPromptDefaults.Create();
        var oldFingerprint = this.systemPromptStore?.Fingerprint() ?? "default";

        var result = this.systemPromptStore is not null
            ? this.systemPromptStore.Write(config)
            : SystemPromptValidator.Validate(config);

        if (result.IsValid)
        {
            var changedFields = DescribeChangedFields(oldConfig, config);
            var newFingerprint = this.systemPromptStore?.Fingerprint() ?? "default";
            this.LogSystemPromptUpdated(changedFields, oldFingerprint, newFingerprint, result.Warnings.Count);
        }

        return Task.FromResult(result);
    }

    /// <inheritdoc />
    public Task<Contracts.SystemPrompt.SystemPromptConfig> ResetSystemPromptConfigAsync(CancellationToken cancellationToken)
    {
        var oldFingerprint = this.systemPromptStore?.Fingerprint() ?? "default";
        var defaults = this.systemPromptStore?.Reset() ?? Contracts.SystemPrompt.SystemPromptDefaults.Create();
        var newFingerprint = this.systemPromptStore?.Fingerprint() ?? "default";
        this.LogSystemPromptUpdated("reset-to-defaults", oldFingerprint, newFingerprint, 0);
        return Task.FromResult(defaults);
    }

    /// <inheritdoc />
    public async Task<string> GetSystemPromptPreviewAsync(string channelId, bool isVoice, CancellationToken cancellationToken)
    {
        using var session = new AgentSession("system-prompt-preview");
        var messages = await this.promptAssembler.BuildPromptAsync(session, cancellationToken, channelId, isVoice)
            .ConfigureAwait(false);
        return messages.FirstOrDefault(m => m.Role == "system")?.Content ?? string.Empty;
    }

    /// <summary>
    /// Compares the old and new system-prompt configs field-by-field for the audit log.
    /// Returns a comma-separated list of changed field names, or "none" if identical.
    /// </summary>
    private static string DescribeChangedFields(
        Contracts.SystemPrompt.SystemPromptConfig oldConfig, Contracts.SystemPrompt.SystemPromptConfig newConfig)
    {
        var changed = new List<string>();
        if (!string.Equals(oldConfig.MainTemplate, newConfig.MainTemplate, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.MainTemplate));
        }

        if (!string.Equals(oldConfig.SubagentTemplate, newConfig.SubagentTemplate, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.SubagentTemplate));
        }

        if (!string.Equals(oldConfig.VoiceMode, newConfig.VoiceMode, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.VoiceMode));
        }

        if (!string.Equals(oldConfig.CodingRelay, newConfig.CodingRelay, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.CodingRelay));
        }

        if (!string.Equals(oldConfig.CodingRelayAutonomous, newConfig.CodingRelayAutonomous, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.CodingRelayAutonomous));
        }

        if (!string.Equals(oldConfig.SubagentInstructions, newConfig.SubagentInstructions, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.SubagentInstructions));
        }

        return changed.Count > 0 ? string.Join(",", changed) : "none";
    }

    /// <summary>
    /// Detects voice gender from a personality description using a cheap LLM call.
    /// Returns "male" or "female".
    /// </summary>
    private async Task<string> DetectVoiceGenderAsync(string personality, CancellationToken cancellationToken)
    {
        var request = new LlmCompletionRequest
        {
            Model = this.modelProvider.MemoryModel ?? this.defaultModel,
            Messages =
            [
                new LlmMessage
                {
                    Role = "system",
                    Content = "You are a classifier. Given a personality description for an AI assistant, determine the voice gender. Reply with exactly one word: 'male' or 'female'. If uncertain, reply 'female'.",
                },
                new LlmMessage
                {
                    Role = "user",
                    Content = personality,
                },
            ],
            Temperature = 0,
            MaxTokens = TokenLimits.Tiny,
            RequestId = $"gender-detect-{Guid.NewGuid():N}",
            ConversationId = "system",
        };

        var result = await this.llmClient.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
        var response = result.Content?.Trim().ToLowerInvariant() ?? "female";

        return response.Contains("male", StringComparison.OrdinalIgnoreCase)
            && !response.Contains("female", StringComparison.OrdinalIgnoreCase)
            ? "male"
            : "female";
    }

    /// <summary>
    /// Reads personality.md from the sandbox. Returns <see cref="DefaultPersonality"/>
    /// if the file does not exist.
    /// </summary>
    private string LoadPersonality()
    {
        try
        {
            if (File.Exists(this.personalityPath))
            {
                var writeUtc = File.GetLastWriteTimeUtc(this.personalityPath);
                lock (this.personalityCacheLock)
                {
                    if (this.cachedPersonality is not null && this.cachedPersonalityWriteUtc == writeUtc)
                    {
                        return this.cachedPersonality;
                    }
                }

                var content = File.ReadAllText(this.personalityPath).Trim();
                if (content.Length > 0)
                {
                    lock (this.personalityCacheLock)
                    {
                        this.cachedPersonality = content;
                        this.cachedPersonalityWriteUtc = writeUtc;
                    }

                    return content;
                }
            }
        }
        catch (IOException ex)
        {
            this.LogPersonalityReadFailed(this.personalityPath, ex);
        }

        return DefaultPersonality;
    }

    /// <summary>
    /// Writes personality.md to the sandbox, creating parent directories if needed.
    /// </summary>
    private void WritePersonality(string personality)
    {
        try
        {
            var dir = Path.GetDirectoryName(this.personalityPath);
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(this.personalityPath, personality);

            // Invalidate the read cache so the next LoadPersonality picks up the new content.
            lock (this.personalityCacheLock)
            {
                this.cachedPersonality = null;
            }
        }
        catch (IOException ex)
        {
            this.LogPersonalityWriteFailed(this.personalityPath, ex);
        }
    }

    // ── Bootstrap context management ─────────────────────────────────────

    /// <summary>
    /// Reads context-bootstrap.md from outside the sandbox.
    /// Returns <see cref="DefaultBootstrapContext"/> if the file does not exist.
    /// </summary>
    private string LoadBootstrapContext()
    {
        try
        {
            var path = Path.GetFullPath(this.bootstrapContextPath);
            if (File.Exists(path))
            {
                var content = File.ReadAllText(path).Trim();
                if (content.Length > 0)
                {
                    return content;
                }
            }
        }
        catch (IOException ex)
        {
            this.LogBootstrapContextReadFailed(ex);
        }

        return DefaultBootstrapContext;
    }

    /// <summary>
    /// Gets the full resolved path to context-bootstrap.md.
    /// Used by the context bootstrap tool.
    /// </summary>
    internal string GetBootstrapContextPath() => Path.GetFullPath(this.bootstrapContextPath);

    /// <summary>
    /// Gets the current bootstrap context content.
    /// </summary>
    public Task<string> GetBootstrapContextAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(LoadBootstrapContext());
    }

    /// <summary>
    /// Sets the bootstrap context content (writes context-bootstrap.md).
    /// </summary>
    public Task SetBootstrapContextAsync(string content, CancellationToken cancellationToken)
    {
        try
        {
            var path = Path.GetFullPath(this.bootstrapContextPath);
            var dir = Path.GetDirectoryName(path);
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(path, content);
        }
        catch (IOException ex)
        {
            this.LogBootstrapContextWriteFailed(ex);
        }

        return Task.CompletedTask;
    }

    // ── LoggerMessage source-generated methods ───────────────────────────

    [LoggerMessage(Level = LogLevel.Information, Message = "Message enqueued for {ConversationId}: correlationId={CorrelationId}")]
    private partial void LogMessageEnqueued(string conversationId, string correlationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Consumer loop started")]
    private partial void LogConsumerStarted();

    [LoggerMessage(Level = LogLevel.Information, Message = "Consumer loop stopped")]
    private partial void LogConsumerStopped();

    [LoggerMessage(Level = LogLevel.Debug, Message = "Dispatched message {ConversationId} (correlationId={CorrelationId}) to lane {DispatchKey}")]
    private partial void LogMessageDispatched(string conversationId, string correlationId, string dispatchKey);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dropped a message for finished subagent conversation {ConversationId} (source={Source}): running it here would grant the full main-agent toolset")]
    private partial void LogOrphanedSubagentMessageDropped(string conversationId, AgentMessageSource source);

    [LoggerMessage(Level = LogLevel.Error, Message = "Consumer error processing message for {ConversationId} (correlationId={CorrelationId}): {ErrorMessage}")]
    private partial void LogConsumerMessageError(string conversationId, string correlationId, string errorMessage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bridge not connected for conversation {ConversationId}, cannot generate response")]
    private partial void LogBridgeNotConnected(string conversationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tool calls requested for {ConversationId}: count={ToolCallCount}, round={Round}")]
    private partial void LogToolCallsRequested(string conversationId, int toolCallCount, int round);

    [LoggerMessage(Level = LogLevel.Information, Message = "Generation cancelled for {ConversationId}")]
    private partial void LogGenerationCancelled(string conversationId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Generation error for {ConversationId}: {ErrorMessage}")]
    private partial void LogGenerationError(string conversationId, string errorMessage);

    [LoggerMessage(Level = LogLevel.Information, Message = "Generation aborted for {ConversationId}")]
    private partial void LogGenerationAborted(string conversationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Default model changed to {DefaultModel} (context={ContextWindow}, maxOutput={MaxOutputTokens})")]
    private partial void LogDefaultModelChanged(string defaultModel, int contextWindow, int maxOutputTokens);

    [LoggerMessage(Level = LogLevel.Information, Message = "Memory model changed to {MemoryModel}")]
    private partial void LogMemoryModelChanged(string memoryModel);

    [LoggerMessage(Level = LogLevel.Information, Message = "Config updated: model={DefaultModel}, maxTokens={MaxTokens}, temperature={Temperature}")]
    private partial void LogConfigUpdated(string defaultModel, int maxTokens, double temperature);

    [LoggerMessage(Level = LogLevel.Information, Message = "History seeded for channel {ChannelId}: {MessageCount} messages")]
    private partial void LogHistorySeeded(string channelId, int messageCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Seed skipped for channel {ChannelId}: session already has {MessageCount} messages (restored from snapshot)")]
    private partial void LogSeedSkipped(string channelId, int messageCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Transfer-seeded conversation {ConversationId}: {MessageCount} messages")]
    private partial void LogTransferSeeded(string conversationId, int messageCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reverted transfer for channel {ChannelId}: restored {MessageCount} messages from pre-transfer snapshot")]
    private partial void LogTransferReverted(string channelId, int messageCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Revert requested for channel {ChannelId} but no transfer snapshot is available")]
    private partial void LogRevertNoSnapshot(string channelId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Empty message rejected for {ConversationId} on channel {ChannelId} (no text and no attachments)")]
    private partial void LogEmptyMessageRejected(string conversationId, string channelId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Voice gender detected from personality: {Gender}")]
    private partial void LogVoiceGenderDetected(string gender);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Voice gender detection failed: {Error}")]
    private partial void LogVoiceGenderDetectionFailed(string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "Session reset for channel {ChannelId}")]
    private partial void LogSessionReset(string channelId);

    [LoggerMessage(Level = LogLevel.Information, Message = "[digest] {ConversationId} deleted ({Reason})")]
    private partial void LogDigestDeleted(string conversationId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "All sessions reset")]
    private partial void LogAllSessionsReset();

    [LoggerMessage(Level = LogLevel.Information, Message = "Executing tool {ToolName} for {ConversationId}: {ToolInput}")]
    private partial void LogToolExecuting(string conversationId, string toolName, string toolInput);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tool {ToolName} completed for {ConversationId}: success={Success}, duration={DurationMs}ms")]
    private partial void LogToolExecuted(string conversationId, string toolName, bool success, long durationMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to read personality file at {PersonalityPath}, using default")]
    private partial void LogPersonalityReadFailed(string personalityPath, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to write personality file at {PersonalityPath}")]
    private partial void LogPersonalityWriteFailed(string personalityPath, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to read context-bootstrap.md, using default")]
    private partial void LogBootstrapContextReadFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to write context-bootstrap.md")]
    private partial void LogBootstrapContextWriteFailed(Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Active channels set ({Count}): {ChannelList}")]
    private partial void LogActiveChannelsSet(int count, string channelList);

    [LoggerMessage(Level = LogLevel.Information, Message = "Image attached: {FileName}, type={MimeType}, size={SizeBytes}")]
    private partial void LogImageAttached(string fileName, string mimeType, int sizeBytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Image too large, skipping: {FileName}, size={SizeBytes}")]
    private partial void LogImageTooLarge(string fileName, int sizeBytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to download image {ImageRef}: {ErrorMessage}")]
    private partial void LogImageDownloadFailed(string imageRef, string errorMessage);

    /// <summary>
    /// Fires when attachments arrived but their MIME types are not usable as vision input. The
    /// message is still delivered — as text only — so without this line the media simply vanishes:
    /// no error reaches the sender and the model answers as though it had never been sent an image.
    /// </summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "Dropped {Count} attachment(s) not usable as images: {MimeTypes}")]
    private partial void LogAttachmentsNotUsableAsImages(int count, string mimeTypes);

    /// <summary>Fires when an attachment claims an image type but carries neither bytes nor a URL.</summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "Attachment {FileName} ({MimeType}) has neither data nor url; skipping")]
    private partial void LogAttachmentWithoutContent(string fileName, string mimeType);

    /// <summary>
    /// Fires when every candidate image failed, so the message reaches the model with no media at
    /// all. The per-image reasons are logged above; this states the user-visible outcome.
    /// </summary>
    [LoggerMessage(Level = LogLevel.Warning, Message = "No image blocks built from {Count} candidate image attachment(s); message sent as text only")]
    private partial void LogNoImageBlocksBuilt(int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "[tokens] {ConversationId} round={Round} promptTokens={PromptTokens} completionTokens={CompletionTokens} totalTokens={TotalTokens} sessionMessages={SessionMessages} cacheWrite={CacheWrite} cacheRead={CacheRead}")]
    private partial void LogTokenUsage(string conversationId, int round, int promptTokens, int completionTokens, int totalTokens, int sessionMessages, int cacheWrite, int cacheRead);

    [LoggerMessage(Level = LogLevel.Information, Message = "[latency] {ConversationId} corr={CorrelationId} voice={IsVoice} rounds={Rounds} queueWaitMs={QueueWaitMs} ttftMs={TtftMs} llmMs={LlmMs} toolMs={ToolMs} e2eMs={E2eMs} promptTokens={PromptTokens} cacheRead={CacheRead} cacheWrite={CacheWrite}")]
    private partial void LogTurnLatency(string conversationId, string correlationId, bool isVoice, int rounds, long queueWaitMs, long ttftMs, long llmMs, long toolMs, long e2eMs, int promptTokens, int cacheRead, int cacheWrite);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Context overflow detected for {ConversationId}, attempting emergency compaction. LLM error: {ErrorMessage}")]
    private partial void LogContextOverflowRetry(string conversationId, string errorMessage);

    // ── Subagent completion acknowledgement ────────────────────────────
    // The synthetic completion message itself is created by SubagentExecutionCoordinator
    // (which claims the durable notification and enqueues with an awaited EnqueueAsync).
    // The runtime's only responsibility is the acknowledgement side of the at-least-once
    // protocol: confirm Delivered after the parent turn's final response actually lands,
    // or release the claim so the coordinator redelivers.

    /// <summary>
    /// Confirms delivery of every subagent completion notification consumed by a turn.
    /// Clears the set so the release path in the turn's finally block leaves them alone.
    /// </summary>
    private void ConfirmSubagentNotificationsDelivered(HashSet<string> consumedSubagentTaskIds)
    {
        if (consumedSubagentTaskIds.Count == 0 || this.subagentStore is null)
        {
            return;
        }

        foreach (var taskId in consumedSubagentTaskIds)
        {
            try
            {
                if (this.subagentStore.MarkNotificationDelivered(taskId))
                {
                    this.LogSubagentNotificationDelivered(taskId);
                }
            }
#pragma warning disable CA1031 // A failed confirm leaves the claim Enqueued; restart recovery re-pends it (replay, not loss).
            catch (Exception ex)
#pragma warning restore CA1031
            {
                this.LogSubagentNotificationUpdateFailed(taskId, ex.Message);
            }
        }

        consumedSubagentTaskIds.Clear();
    }

    /// <summary>
    /// Releases every unconfirmed subagent completion notification back to Pending so the
    /// coordinator redelivers it (at-least-once — a replay is acceptable; silent loss is not).
    /// Runs in the turn's finally block, so it must never throw.
    /// </summary>
    private void ReleaseSubagentNotifications(HashSet<string> consumedSubagentTaskIds)
    {
        if (consumedSubagentTaskIds.Count == 0 || this.subagentStore is null)
        {
            return;
        }

        var releasedAny = false;
        foreach (var taskId in consumedSubagentTaskIds)
        {
            try
            {
                if (this.subagentStore.ReleaseNotification(taskId))
                {
                    releasedAny = true;
                    this.LogSubagentNotificationReleased(taskId);
                }
            }
#pragma warning disable CA1031 // A failed release leaves the claim Enqueued; restart recovery re-pends it (replay, not loss).
            catch (Exception ex)
#pragma warning restore CA1031
            {
                this.LogSubagentNotificationUpdateFailed(taskId, ex.Message);
            }
        }

        consumedSubagentTaskIds.Clear();

        // Liveness: a release only writes Pending — the coordinator's dispatch loop is
        // wake-driven, so without this signal nothing re-scans and the completion would
        // sit Pending until an unrelated wake or a restart.
        if (releasedAny && this.wakeSubagentCoordinator is not null)
        {
            try
            {
                this.wakeSubagentCoordinator();
            }
#pragma warning disable CA1031 // Runs in the turn's finally block — must never throw.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                this.LogSubagentWakeCallbackFailed(ex.Message);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[subagent-completion] Notification for {TaskId} confirmed delivered with the parent turn's response")]
    private partial void LogSubagentNotificationDelivered(string taskId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[subagent-completion] Notification for {TaskId} released for redelivery (turn did not complete)")]
    private partial void LogSubagentNotificationReleased(string taskId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[subagent-completion] Notification state update failed for {TaskId}: {ErrorMessage}")]
    private partial void LogSubagentNotificationUpdateFailed(string taskId, string errorMessage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[subagent-completion] Coordinator wake callback failed after release: {ErrorMessage}")]
    private partial void LogSubagentWakeCallbackFailed(string errorMessage);

    [LoggerMessage(Level = LogLevel.Information, Message = "Idle compaction performed for {ConversationId}: conversation summarized instead of wiped")]
    private partial void LogIdleCompactionPerformed(string conversationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Proactive message injected into {ChannelId} session ({Length} chars)")]
    private partial void LogProactiveMessageInjected(string channelId, int length);

    [LoggerMessage(Level = LogLevel.Information, Message = "Composed timer outcome recorded on {ConversationId} ({Chars} chars)")]
    private partial void LogComposedOutcomeRecorded(string conversationId, int chars);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Deferred {Source} on {ConversationId} to its own run instead of injecting it mid-turn")]
    private partial void LogComposerMessageDeferred(string conversationId, AgentMessageSource source);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice: recorded barge-in truncation for {ConversationId} ({Chars} chars)")]
    private partial void LogTurnInterruptedRecorded(string conversationId, int chars);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Doom loop detected for {ConversationId}: tool '{ToolName}' called with identical arguments 3+ times consecutively")]
    private partial void LogDoomLoopDetected(string conversationId, string toolName);

    [LoggerMessage(Level = LogLevel.Information, Message = "Mid-turn message injected for {ConversationId}: source={Source}")]
    private partial void LogMessageInjectedMidTurn(string conversationId, string source);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "[system-prompt] config updated: changed={ChangedFields} {OldFingerprint}->{NewFingerprint} warnings={WarningCount}")]
    private partial void LogSystemPromptUpdated(string changedFields, string oldFingerprint, string newFingerprint, int warningCount);
}
