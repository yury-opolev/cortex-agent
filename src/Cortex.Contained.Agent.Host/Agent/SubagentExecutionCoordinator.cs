using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>
/// The single owner of durable subagent execution. Runs as a hosted service that:
/// claims queued/recovered work, admits it atomically under the concurrency cap, executes new or
/// resumed runs via <see cref="ISubagentExecutor"/>, records the terminal result EXACTLY ONCE
/// (never overwriting a Failed/Cancelled as Completed), requeues (not fails) in-flight work on host
/// shutdown, and only dispatches once Bridge + credentials + MCP-catalog readiness are all signaled.
/// It also owns durable completion delivery: pending terminal-result notifications are claimed
/// (→ Enqueued) and pushed through <see cref="SubagentMessageRouter"/> with an awaited enqueue;
/// the claim stays Enqueued until <see cref="AgentRuntime"/> confirms the parent turn delivered
/// the response (or releases it for redelivery on failure) — at-least-once for main-runtime
/// parents, and direct runner injection for live subagent parents.
/// </summary>
public sealed partial class SubagentExecutionCoordinator : IHostedService, IDisposable
{
    private readonly SubagentSessionStore store;
    private readonly SubagentRunnerRegistry registry;
    private readonly ISubagentExecutor executor;
    private readonly Func<SubagentTask, SubagentRunner> runnerFactory;
    private readonly SubagentMessageRouter messageRouter;
    private readonly Coding.ICodingAgent? codingAgent;
    private readonly Coding.CodingAgentSessionStore? codingSessions;
    private readonly ILogger<SubagentExecutionCoordinator> logger;

    /// <summary>
    /// Wake signal (not task data): capacity one, DropOldest. Any number of writers coalesce into a
    /// single pending "check the queue" token so the dispatch loop never backs up.
    /// </summary>
    private readonly Channel<byte> wakeChannel = Channel.CreateBounded<byte>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });

    private readonly ConcurrentDictionary<string, Task> inFlight = new(StringComparer.Ordinal);

    private readonly Lock readinessLock = new();
    private bool bridgeConnected;
    private bool credentialsReady;
    private bool mcpCatalogReady;

    private CancellationTokenSource? stoppingCts;
    private Task? dispatchLoop;
    private PeriodicTimer? backstopTimer;
    private Task? backstopLoop;

    /// <summary>Max length of a sanitized crash message persisted as a task result.</summary>
    private const int MaxSanitizedMessageLength = 300;

    /// <summary>
    /// Production interval for the periodic backstop tick. Each tick raises the SAME capacity-1
    /// wake as any other signal, forcing the dispatch loop to re-scan even when no external event
    /// (completion, freed slot, send, stop, release) has fired. This closes a residual liveness gap:
    /// a completion notification that is BACKING OFF (per the store's bounded redelivery backoff —
    /// 5s base, 5min cap) is otherwise only retried on the NEXT external wake, so in a fully idle
    /// system a single stuck completion's retry is not time-guaranteed. The tick does NOT hot-spin:
    /// the store's backoff still gates WHICH notifications actually re-enqueue, and 15s is small
    /// relative to that backoff so a due retry is never meaningfully delayed.
    /// </summary>
    private static readonly TimeSpan DefaultBackstopTickInterval = TimeSpan.FromSeconds(15);

    private readonly TimeSpan backstopTickInterval;

    public SubagentExecutionCoordinator(
        SubagentSessionStore store,
        SubagentRunnerRegistry registry,
        ISubagentExecutor executor,
        Func<SubagentTask, SubagentRunner> runnerFactory,
        SubagentMessageRouter messageRouter,
        ILogger<SubagentExecutionCoordinator> logger,
        TimeSpan? backstopTickInterval = null,
        Coding.ICodingAgent? codingAgent = null,
        Coding.CodingAgentSessionStore? codingSessions = null)
    {
        this.store = store;
        this.registry = registry;
        this.executor = executor;
        this.runnerFactory = runnerFactory;
        this.messageRouter = messageRouter;
        this.logger = logger;
        this.codingAgent = codingAgent;
        this.codingSessions = codingSessions;

        // Injectable so tests can drive the backstop fast; production uses the real constant.
        // A non-positive value is rejected by PeriodicTimer, so fall back to the default.
        this.backstopTickInterval = backstopTickInterval is { } interval && interval > TimeSpan.Zero
            ? interval
            : DefaultBackstopTickInterval;

        // A freed slot (Remove) or a raised cap (SetMaxConcurrent) wakes the dispatch loop.
        this.registry.SetSlotsOpenedCallback(this.SignalWorkAvailable);
    }

    // ── Public signals ───────────────────────────────────────────────────

    /// <summary>Wake the dispatch loop to re-check the queue. Idempotent and non-blocking.</summary>
    public void SignalWorkAvailable()
    {
        this.wakeChannel.Writer.TryWrite(0);
    }

    /// <summary>
    /// The Bridge connected. Credential and MCP-catalog readiness are RESET: a (re)connected
    /// Bridge must push both again before any dispatch — stale readiness from a previous
    /// connection must never open the gate onto a credential-less or catalog-less agent.
    /// </summary>
    public void OnBridgeConnected()
    {
        lock (this.readinessLock)
        {
            this.bridgeConnected = true;
            this.credentialsReady = false;
            this.mcpCatalogReady = false;
        }
    }

    /// <summary>The Bridge disconnected; stop dispatching new work until it returns.</summary>
    public void OnBridgeDisconnected()
    {
        lock (this.readinessLock)
        {
            this.bridgeConnected = false;
        }
    }

    /// <summary>LLM credentials were (un)applied by the Bridge.</summary>
    public void MarkCredentialsReady(bool ready)
    {
        this.SetReadiness(credentials: ready);
    }

    /// <summary>The MCP tool catalog was received (an empty catalog still counts as ready).</summary>
    public void MarkMcpCatalogReady()
    {
        this.SetReadiness(mcp: true);
    }

    private void SetReadiness(bool? credentials = null, bool? mcp = null)
    {
        bool ready;
        lock (this.readinessLock)
        {
            if (credentials.HasValue)
            {
                this.credentialsReady = credentials.Value;
            }

            if (mcp.HasValue)
            {
                this.mcpCatalogReady = mcp.Value;
            }

            ready = this.bridgeConnected && this.credentialsReady && this.mcpCatalogReady;
        }

        if (ready)
        {
            this.LogReadyToDispatch();
            this.SignalWorkAvailable();
        }
    }

    private bool IsReady
    {
        get
        {
            lock (this.readinessLock)
            {
                return this.bridgeConnected && this.credentialsReady && this.mcpCatalogReady;
            }
        }
    }

    // ── Hosted service lifecycle ─────────────────────────────────────────

    public Task StartAsync(CancellationToken cancellationToken)
    {
        this.stoppingCts = new CancellationTokenSource();
        this.dispatchLoop = Task.Run(() => this.RunDispatchLoopAsync(this.stoppingCts.Token), CancellationToken.None);

        // Bounded periodic backstop: re-scan the queue on a schedule even absent external wakes, so a
        // backing-off completion notification is eventually redelivered in an otherwise idle system.
        this.backstopTimer = new PeriodicTimer(this.backstopTickInterval);
        this.backstopLoop = Task.Run(() => this.RunBackstopTickLoopAsync(this.stoppingCts.Token), CancellationToken.None);

        // In case work is already queued (e.g. crash recovery) and readiness is already set.
        this.SignalWorkAvailable();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // Stop and disposal are not ordered, and neither is guaranteed to run once: the container
        // can dispose this singleton while the host is still stopping it. Cancel() on an already
        // disposed source throws, and that exception propagates out of Host.StopAsync and ABORTS
        // the remaining shutdown steps below — leaving runners uncancelled and in-flight work
        // un-drained. Treat an already-disposed source as "already stopping".
        try
        {
            this.stoppingCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Disposed underneath us; the token is moot and the loops are already unwinding.
        }

        // Stop the backstop tick: disposing the timer makes an in-flight WaitForNextTickAsync return
        // false (and the cancelled token throws OCE), so the loop unwinds cleanly either way.
        this.backstopTimer?.Dispose();

        // Cancel every in-flight runner so its loop unwinds; each execution then REQUEUES
        // (not fails) because the host-stopping token is set.
        foreach (var taskId in this.registry.GetActiveTaskIds())
        {
            this.registry.TryCancel(taskId);
        }

        var pending = this.inFlight.Values.ToArray();
        if (pending.Length > 0)
        {
            try
            {
                await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Shutdown deadline reached — remaining work stays queued for the next start.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                this.LogShutdownWaitInterrupted(ex.Message);
            }
        }

        if (this.dispatchLoop is not null)
        {
            try
            {
                await this.dispatchLoop.ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The loop unwinds on cancellation; nothing to recover here.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                this.LogShutdownWaitInterrupted(ex.Message);
            }
        }

        if (this.backstopLoop is not null)
        {
            try
            {
                await this.backstopLoop.ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The tick loop unwinds on cancellation/disposal; nothing to recover.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                this.LogShutdownWaitInterrupted(ex.Message);
            }
        }
    }

    // ── Dispatch loop ────────────────────────────────────────────────────

    private async Task RunDispatchLoopAsync(CancellationToken stopping)
    {
        try
        {
            while (await this.wakeChannel.Reader.WaitToReadAsync(stopping).ConfigureAwait(false))
            {
                // Coalesce all queued signals into one pass.
                while (this.wakeChannel.Reader.TryRead(out _))
                {
                }

                try
                {
                    this.DispatchReadyWork(stopping);
                    await this.EnqueuePendingNotificationsAsync(stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    // Host shutdown — propagate to exit the loop cleanly.
                    throw;
                }
                catch (ChannelClosedException)
                {
                    // The inbound message channel is completed (host shutting down); it never
                    // reopens in this process, so propagate to exit the loop cleanly instead of
                    // spinning on a channel that can no longer accept work.
                    throw;
                }
#pragma warning disable CA1031 // One iteration's failure must not permanently kill the subsystem.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    // An unexpected store/enqueue error (e.g. a transient SqliteException from a
                    // claim/requeue) must NOT exit the loop — that would silently freeze the whole
                    // subagent subsystem until a restart. Log it and CONTINUE to the next wake so a
                    // later signal still dispatches queued work and delivers completions.
                    this.LogDispatchLoopIterationFailed(ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (ChannelClosedException)
        {
            // Normal shutdown (inbound message channel completed).
        }
#pragma warning disable CA1031 // The dispatch loop must never crash the host.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            this.LogDispatchLoopFailed(ex.Message);
        }
    }

    /// <summary>
    /// Bounded periodic backstop. Each tick raises the same capacity-1 wake as any other signal so
    /// the dispatch loop re-scans even when no external event has fired — guaranteeing a backing-off
    /// completion notification is eventually redelivered in an idle system. It cannot hot-spin: the
    /// store's bounded backoff still decides WHICH notifications actually re-enqueue on each pass. A
    /// tick must never throw out of this loop, and the loop exits cleanly on shutdown (cancellation
    /// or timer disposal).
    /// </summary>
    private async Task RunBackstopTickLoopAsync(CancellationToken stopping)
    {
        var timer = this.backstopTimer;
        if (timer is null)
        {
            return;
        }

        try
        {
            // Returns false once the timer is disposed (shutdown); throws OCE if the token is cancelled.
            while (await timer.WaitForNextTickAsync(stopping).ConfigureAwait(false))
            {
                this.SignalWorkAvailable();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (ObjectDisposedException)
        {
            // Timer disposed during shutdown — treat as a clean stop.
        }
#pragma warning disable CA1031 // The backstop tick must never crash the host.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            this.LogBackstopTickLoopFailed(ex.Message);
        }
    }

    private void DispatchReadyWork(CancellationToken stopping)
    {
        // Recovered/queued work is dispatched ONLY after Bridge + credentials + MCP are ready.
        //
        // Readiness is re-checked on EVERY iteration, not just on entry. A dispatch pass drains
        // the queue in a loop, and the Bridge can disconnect part-way through it — sampling the
        // gate once would let the rest of the pass keep claiming work that was queued AFTER the
        // gate closed, which is exactly the state the gate exists to prevent. Work already
        // claimed in this pass still runs to completion; only new claims stop.
        while (!stopping.IsCancellationRequested && this.IsReady && this.registry.HasAvailableSlot)
        {
            // Reserve capacity for delegated work. Depth-first CLAIM ordering only reorders
            // QUEUED tasks, so it cannot help when the pool is already full of RUNNING parents:
            // a parent holds its slot across continuations while it waits for a child, and with
            // every slot held by such a parent the claim path is never even reached. Children
            // would then starve until the multi-day budget expired.
            //
            // Capping how much of the pool depth-0 work may occupy guarantees a child can always
            // be admitted, which is what actually makes the tree drain.
            var minDepth = this.registry.ActiveCount >= this.TopLevelSlotCeiling ? 1 : 0;

            var task = this.store.TryClaimOldestQueued(minDepth);
            if (task is null)
            {
                break;
            }

            // The gate may have closed between the loop check and the claim (a disconnect while the claim was
            // in flight): the claimed work was queued after it closed, so put it back.
            if (!this.IsReady)
            {
                this.store.Requeue(task.TaskId);
                break;
            }
            var runner = this.runnerFactory(task);

            // Atomic admission under the cap. The ONLY token the execution uses is the one handed back.
            if (!this.registry.TryRegister(task.TaskId, runner, out var token))
            {
                // Cap was lowered between the slot check and here — put the task back and stop.
                runner.Dispose();
                this.store.Requeue(task.TaskId);
                break;
            }

            var runModeValue = task.RunMode.ToStorageValue();
            this.LogDispatching(task.TaskId, runModeValue);

            var taskId = task.TaskId;
            var execution = this.ExecuteClaimedAsync(task, runner, token, stopping);
            this.inFlight[taskId] = execution;

            // Remove the tracking entry when the execution finishes (even if it already completed
            // synchronously) so the dictionary never accumulates stale, completed tasks.
            _ = execution.ContinueWith(
                completed => this.inFlight.TryRemove(new KeyValuePair<string, Task>(taskId, completed)),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task ExecuteClaimedAsync(
        SubagentTask task, SubagentRunner runner, CancellationToken token, CancellationToken stopping)
    {
        var taskId = task.TaskId;
        try
        {
            var result = await this.executor.ExecuteAsync(task, token).ConfigureAwait(false);
            this.RecordTerminalResult(taskId, result);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Host shutdown: REQUEUE in-flight work instead of recording a terminal failure.
            // A task that already went terminal (e.g. user-cancelled just before shutdown)
            // is left as-is — the store refuses to resurrect it.
            if (this.store.Requeue(taskId))
            {
                this.LogRequeuedOnShutdown(taskId);
            }
        }
        catch (OperationCanceledException)
        {
            // Per-task cancellation (sub_agent_stop cancelled the registry-owned token).
            this.RecordTerminalResult(
                taskId, new SubagentExecutionResult(SubagentTaskState.Cancelled, "[Subagent stopped]"));
        }
#pragma warning disable CA1031 // A crashing subagent must not crash the host; record it as Failed.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            this.LogSubagentCrashed(taskId, ex.Message);
            this.RecordTerminalResult(
                taskId, new SubagentExecutionResult(
                    SubagentTaskState.Failed, $"[Subagent crashed: {Sanitize(ex.Message)}]"));
        }
        finally
        {
            // Always free the slot, then signal another pass so the next queued task starts.
            // (The inFlight entry is removed by the dispatcher's completion continuation.)
            this.registry.Remove(taskId);
            runner.Dispose();
            this.SignalWorkAvailable();
        }
    }

    /// <summary>
    /// Records the terminal result exactly once through the guarded conditional update (a Failed
    /// or Cancelled task can never be overwritten as Completed). The guarded write marks the
    /// durable completion notification Pending in the same transaction — BEFORE any synthetic
    /// message exists — so a crash after this point can never lose the completion. The dispatch
    /// loop's notification pass then delivers it once readiness allows.
    /// </summary>
    private void RecordTerminalResult(string taskId, SubagentExecutionResult result)
    {
        this.store.TrySetTerminalResult(taskId, result);
        this.ReapOwnedCodaSessions(taskId);
    }

    /// <summary>
    /// Ends any coda session the finishing subagent started.
    /// <para>
    /// Nothing else does this. The Bridge's job object only kills coda when the BRIDGE dies, and
    /// the prompt idle timeout only resolves an unanswered request — neither covers "the subagent
    /// that owned this session is gone". Without this a subagent could start coda, finish, and
    /// leave it running on the host for days with its output discarded, because
    /// <see cref="AgentRuntime"/> now drops messages addressed to a finished subagent rather than
    /// running them at main-agent privilege.
    /// </para>
    /// <para>
    /// Best-effort and never allowed to fail the terminal-result path: losing the subagent's
    /// result would be a worse outcome than leaking a session, so every failure is logged and
    /// swallowed.
    /// </para>
    /// </summary>
    private void ReapOwnedCodaSessions(string taskId)
    {
        if (this.codingAgent is null || this.codingSessions is null)
        {
            return;
        }

        var channelId = SubagentConversationIds.ToConversationId(taskId);

        try
        {
            var owned = this.codingSessions.ListActiveByChannel(channelId);
            foreach (var session in owned)
            {
                _ = this.EndCodaSessionAsync(session.SessionId, taskId);
            }
        }
#pragma warning disable CA1031 // Reaping must never fail the terminal-result path.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            this.LogCodaReapFailed(taskId, ex.Message);
        }
    }

    private async Task EndCodaSessionAsync(string sessionId, string taskId)
    {
        try
        {
            await this.codingAgent!.EndSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            this.LogCodaSessionReaped(taskId, sessionId);
        }
#pragma warning disable CA1031 // Best effort: a stuck coda session must not block subagent completion.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            this.LogCodaReapFailed(taskId, ex.Message);
        }
    }

    // ── Durable completion delivery ──────────────────────────────────────

    /// <summary>
    /// How many slots depth-0 tasks may occupy. The remainder is reserved for delegated work so
    /// a pool full of waiting parents can never starve the children they are waiting on. Always
    /// leaves at least one reserved slot, and always allows at least one top-level task.
    /// </summary>
    private int TopLevelSlotCeiling => Math.Max(1, this.registry.MaxConcurrent - Math.Max(1, this.registry.MaxConcurrent / 4));

    /// <summary>
    /// The conversation a completion should actually be delivered to.
    /// <para>
    /// A nested child reports to <c>subagent-{parentTaskId}</c>. If that parent has already
    /// finished there is no runner to inject into, the router falls back to the main channel, and
    /// <see cref="AgentRuntime"/> DROPS messages addressed to a finished subagent conversation
    /// (they would otherwise run at full main-agent privilege). The child's result would then be
    /// silently lost and its claim stranded — re-attempted once per restart until retention
    /// purged it — which breaks the at-least-once guarantee this class exists to provide.
    /// </para>
    /// <para>
    /// So walk up to the nearest ancestor that can still receive it, falling back to the
    /// originating human conversation at the root. A result that outlived its delegator is still
    /// the user's answer.
    /// </para>
    /// </summary>
    private string ResolveDeliverableParent(SubagentTask task)
    {
        if (!SubagentConversationIds.TryGetTaskId(task.ParentConversation, out var parentTaskId))
        {
            return task.ParentConversation;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var current = this.store.GetById(parentTaskId);

        while (current is not null && seen.Add(current.TaskId))
        {
            var isLive = current.State is SubagentTaskState.Running or SubagentTaskState.Revising
                && this.registry.TryGet(current.TaskId) is not null;

            if (isLive)
            {
                return SubagentConversationIds.ToConversationId(current.TaskId);
            }

            if (!SubagentConversationIds.TryGetTaskId(current.ParentConversation, out var nextId))
            {
                // Reached a task started from a human conversation — deliver there.
                this.LogCompletionRetargeted(task.TaskId, current.ParentConversation);
                return current.ParentConversation;
            }

            current = this.store.GetById(nextId);
        }

        return task.ParentConversation;
    }

    /// <summary>
    /// Claims pending terminal-result notifications (→ Enqueued) and pushes each onto the
    /// parent conversation's route with an AWAITED enqueue (backpressure on fallback — never
    /// <c>TryEnqueue</c>, which would silently drop on a full channel). The claim stays
    /// Enqueued while <see cref="AgentRuntime"/> processes the parent turn; a throw or
    /// cancellation releases it back to Pending for redelivery.
    /// Gated on full readiness: the parent turn needs a connected Bridge and working LLM.
    /// </summary>
    private async Task EnqueuePendingNotificationsAsync(CancellationToken stopping)
    {
        while (this.IsReady && !stopping.IsCancellationRequested)
        {
            var task = this.store.TryClaimOldestPendingNotification();
            if (task is null)
            {
                return;
            }

            var message = new AgentMessage
            {
                ConversationId = this.ResolveDeliverableParent(task),
                ChannelId = task.ParentChannel,
                OriginChannelId = task.OriginChannel,
                Text = BuildCompletionTriggerText(task),
                Source = AgentMessageSource.SubagentCompletion,
                SubagentTaskId = task.TaskId,
            };

            try
            {
                var injectedIntoRunner = await this.messageRouter.EnqueueAsync(message, stopping).ConfigureAwait(false);
                this.LogCompletionEnqueued(task.TaskId, task.ParentConversation);

                if (injectedIntoRunner)
                {
                    // A nested child reporting to a subagent parent: the message went straight
                    // into that runner, so AgentRuntime never sees it and nothing would ever
                    // confirm the claim. Left Enqueued it would sit unsettled until a restart
                    // released it, and then be re-announced — once per restart, forever. The
                    // injection is the delivery, so settle it here.
                    this.store.MarkNotificationDelivered(task.TaskId);
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown mid-enqueue: release so the next start redelivers.
                this.store.ReleaseNotification(task.TaskId);
                throw;
            }
            catch (ChannelClosedException ex)
            {
                // The inbound message channel is completed (host shutting down): release so
                // the next start's recovery redelivers, but do NOT re-signal — the channel
                // never reopens in this process, so an immediate re-scan would spin until
                // StopAsync cancels the loop.
                this.store.ReleaseNotification(task.TaskId);
                this.LogCompletionEnqueueFailed(task.TaskId, ex.Message);
                return;
            }
#pragma warning disable CA1031 // A failed enqueue must release the claim, never lose it.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                this.store.ReleaseNotification(task.TaskId);
                this.LogCompletionEnqueueFailed(task.TaskId, ex.Message);

                // Liveness: this pass ends on a transient failure. Without a self-signal the
                // released claim would wait for an unrelated wake — re-signal so the dispatch
                // loop always runs another pass and retries.
                this.SignalWorkAvailable();
                return;
            }
        }
    }

    /// <summary>
    /// The synthetic parent-turn instruction for a terminal subagent task, built from the
    /// DURABLE terminal record (whichever terminal write won). Formatting -- and crucially the
    /// success-vs-failure wording -- lives in <see cref="SubagentCompletionNotice"/>.
    /// </summary>
    private static string BuildCompletionTriggerText(SubagentTask task)
        => SubagentCompletionNotice.Build(task);

    private static string Sanitize(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return "unknown error";
        }

        var collapsed = message
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace('\t', ' ')
            .Trim();

        return collapsed.Length > MaxSanitizedMessageLength
            ? collapsed[..MaxSanitizedMessageLength]
            : collapsed;
    }

    public void Dispose()
    {
        this.wakeChannel.Writer.TryComplete();
        this.backstopTimer?.Dispose();
        this.stoppingCts?.Dispose();
    }

    // ── Logging ──────────────────────────────────────────────────────────

    [LoggerMessage(Level = LogLevel.Information, Message = "[subagent-coordinator] Readiness satisfied — dispatching queued work")]
    private partial void LogReadyToDispatch();

    [LoggerMessage(Level = LogLevel.Information, Message = "[subagent-coordinator] Dispatching {TaskId} (mode={RunMode})")]
    private partial void LogDispatching(string taskId, string runMode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[subagent-coordinator] Requeued in-flight task on shutdown: {TaskId}")]
    private partial void LogRequeuedOnShutdown(string taskId);

    [LoggerMessage(Level = LogLevel.Error, Message = "[subagent-coordinator] Subagent crashed: {TaskId} — {ErrorMessage}")]
    private partial void LogSubagentCrashed(string taskId, string errorMessage);

    [LoggerMessage(Level = LogLevel.Information, Message = "[subagent-coordinator] Completion notification for {TaskId} enqueued to parent {ConversationId}")]
    private partial void LogCompletionEnqueued(string taskId, string conversationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[subagent-coordinator] Completion notification enqueue failed for {TaskId}, released for retry: {ErrorMessage}")]
    private partial void LogCompletionEnqueueFailed(string taskId, string errorMessage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[subagent-coordinator] Dispatch loop failed: {ErrorMessage}")]
    private partial void LogDispatchLoopFailed(string errorMessage);

    [LoggerMessage(Level = LogLevel.Error, Message = "[subagent-coordinator] Dispatch loop iteration failed; continuing to next wake: {ErrorMessage}")]
    private partial void LogDispatchLoopIterationFailed(string errorMessage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[subagent-coordinator] Backstop tick loop failed: {ErrorMessage}")]
    private partial void LogBackstopTickLoopFailed(string errorMessage);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[subagent-coordinator] Shutdown wait interrupted: {ErrorMessage}")]
    private partial void LogShutdownWaitInterrupted(string errorMessage);

    [LoggerMessage(Level = LogLevel.Information, Message = "[subagent-coordinator] Retargeted completion for {TaskId} to {ConversationId}: its subagent parent is gone")]
    private partial void LogCompletionRetargeted(string taskId, string conversationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "[subagent-coordinator] Ended coda session {SessionId} owned by finished subagent {TaskId}")]
    private partial void LogCodaSessionReaped(string taskId, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[subagent-coordinator] Could not end a coda session owned by {TaskId}: {ErrorMessage}")]
    private partial void LogCodaReapFailed(string taskId, string errorMessage);
}
