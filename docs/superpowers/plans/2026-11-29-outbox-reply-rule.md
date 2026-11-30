# Outbound gateway (outbox) + reply rule — implementation plan

**Spec:** `docs/superpowers/specs/2026-11-29-outbox-reply-rule-design.md` (source of truth)
**Branch:** `feat/ambient-agent` (memory sources + context compiler already on it; see `docs/context-compiler.md`)

**Goal.** One durable send path with honest outcomes and exactly one recorded outcome per directed owner message:
- **Part A (outbox core + turn sends):** every reply / pre-tool segment / notice / task record is written to an
  `Outbox` row in the same `messages.db` transaction as its `Messages` payload, dispatched inline, and ends
  `sent|delivered|failed|ambiguous`. A sweeper retries, expires and recovers. Voice streaming chunks stay direct.
- **Part B (proactive kinds + policy):** `send_message`, transfer greetings and subagent follow-ups go through the
  outbox with idempotency keys, dedup, durable rate caps and a per-channel circuit breaker.
- **Part C (Bridge acknowledgement):** additive contract (`OutboxId`, `ErrorKind`, `ReportDelivery`,
  `ProvideBridgeCapabilities`), Bridge reports after finalize/send, a 10-minute result LRU, agent ack timeouts.
- **Part D (reply rule):** `no_reply` tool, one ephemeral nudge, fallbacks, and a content-free `reply_outcome` event.

Each part ships on its own: A without C runs in "legacy ack" mode (`sent` is terminal); B needs A; C needs A
(B optional); D needs A (B/C optional).

**Architecture.**
```
TurnResponseDelivery ──────┐                         ┌─ PassthroughOutbox (enabled:false / no IOutbox wired)
ProactiveMessageDispatcher ┼─► IOutbox ─► Outbox ────┤
AgentRuntime (notices) ────┘                │        └─ IOutboxStore (MessageStore.Outbox.cs, same tx as Messages)
                                            ├─ OutboundPolicy (dedup · rate caps via store counts · ChannelCircuitBreaker)
                                            ├─ IOutboundTransport ─► BridgeOutboundTransport ─► IAgentHubClient (SignalR)
                                            ├─ DeliveryRecorder (delivery_* events + outbox identity)
                                            └─ OutboxSweeper (BackgroundService: retries, expiry, ack timeout, restart recovery)
Bridge: HubMessageDispatcher ─► channel send ─► HubClient.ReportDeliveryAsync ─► AgentHub.ReportDelivery ─► IDeliveryReportSink (Outbox)
Reply rule: MessageSourceBehavior.RequiresReplyOutcome → ReplyObligation (per turn, on ToolExecutionContext)
            → NoReplyTool / ReplyRule (pure decisions) → AgentRuntime → ReplyOutcomeRecorder (reply_outcome event)
```
New agent code lives in `src/Cortex.Contained.Agent.Host/Outbound/` (namespace `Cortex.Contained.Agent.Host.Outbound`).
Every collaborator is behind an interface or a `Func<>` seam: the Bridge transport (`IOutboundTransport`, faked in
tests by `FakeOutboundTransport`), the clock (`TimeProvider`, `FakeTimeProvider` in tests), options
(`Func<OutboxOptions>`), the store (`IOutboxStore`; tests use a real temp-file `MessageStore`).

**Tech stack.** .NET 10, C# latest, xUnit v2 + NSubstitute, `Microsoft.Extensions.Time.Testing.FakeTimeProvider`
(already referenced by both test projects), Microsoft.Data.Sqlite (SQLCipher via `EncryptedSqlite`),
source-generated `[LoggerMessage]`, `System.Diagnostics.Metrics`, explicit DI factories in `Program.cs`.
`TreatWarningsAsErrors`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild` — so in `src/`:
`this.` qualification, file-scoped namespaces, XML docs on public types/members, `ConfigureAwait(false)`,
`StringComparison.Ordinal`, `string.Create(CultureInfo.InvariantCulture, $"…")` when formatting numbers,
filtered catches (`catch (Exception ex) when (ex is not OperationCanceledException)`) or a `#pragma warning disable
CA1031` block with a reason, `ArgumentNullException.ThrowIfNull` on public entry points. **CA1873**: never pass a
method call as a `[LoggerMessage]` argument (pass enums/strings/locals; enums format fine). **CA1859**: type
private fields/locals with the concrete class when only one implementation is ever assigned. **CA1861**: no inline
constant arrays as arguments (use `static readonly` fields). Tests: match the file's style (`this.` or `_field`),
underscore test names (`Method_Condition_Expected`); `Xunit`/`NSubstitute` are global usings.

**How to run one test class:**
`dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~ClassName"`
(Bridge: `dotnet test tests/Cortex.Contained.Bridge.Tests --filter "FullyQualifiedName~ClassName"`).

**Commit convention** (every task ends with one commit; PowerShell; never push):
```powershell
git add <files>
git commit -m "<type(scope): subject>" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Code facts verified against the current branch (spec §0 references)

| Spec reference | Current code (verified) |
|---|---|
| `TurnResponseDelivery.DeliverFinalResponseAsync` | `src/Cortex.Contained.Agent.Host/Agent/TurnResponseDelivery.cs` — sends `OnResponseChunk(IsComplete)` + `OnResponseComplete`, **then** persists; records `delivery_attempted(via=reply)` → `delivery_acknowledged{delivered:true}`; transport exception → `delivery_unknown` + rethrow. Proactive mode → `OnScheduledTaskComplete` + persist `Internal`. Ctor `(IAgentHubClient, IMessageStore, replyConversationId, channelId, correlationId, useProactiveDelivery, ILogger, DeliveryRecorder?)`. |
| `DeliverPreToolTextAsync`, `DeliverDoomLoopAsync`, `PersistLlmErrorAsync` | Same file. Not recorded as deliveries. LLM error uses `OnError` with `Detail`, persists `"LLM Error: {clean}"` as `System`. |
| `ProactiveMessageDispatcher` | `src/Cortex.Contained.Agent.Host/Tools/ProactiveMessageDispatcher.cs`; ctor `(BridgeClientAccessor, MessageStore, ILogger, DeliveryRecorder?)`; returns "Bridge is not connected" early; persists `Proactive` **after** success; adds a `ProactiveMessageRecord` to `context.ProactiveMessages`. Interface `Tools/IProactiveMessageDispatcher.cs`; callers `SendMessageTool.cs:212`, `TransferSessionTool.cs:355`. |
| `DeliveryRecorder` | `src/Cortex.Contained.Agent.Host/Events/DeliveryRecorder.cs`; keys `op:attempted`, `op:{type}`; `via` = `reply`/`proactive`. `DeliveryReportBuilder` uses the **first** ack event; `MessageStore.Events.cs` `RecentDeliveriesSql` lists every `delivery_attempted`. |
| Bridge swallowing failures | `src/Cortex.Contained.Bridge/Channels/HubMessageDispatcher.cs` `OnAgentResponseCompleteAsync` (L256) / `OnAgentErrorAsync` (L311) only log; `OnProactiveMessageAsync` (L359) returns `ProactiveMessageResult`. `IChannelWithStreaming.FinalizeStreamingAsync` returns plain `Task`. **Nothing on the Bridge subscribes `HubClient.OnScheduledTaskComplete`.** |
| `ConfirmSubagentNotificationsDelivered` | `AgentRuntime.cs` ~L2380; called right after `DeliverFinalResponseAsync` in `GenerateResponseAsync` (~L991–996). |
| Lane serialization | `AgentMessageChannel` + `SessionLoopAsync` (one turn per conversation) — unchanged. |
| `Events.IdempotencyKey` unique | `MessageStore.Events.cs` `InsertEventAsync` returns the existing id for a repeated key. |
| Context compiler | `PromptAssembler.BuildPromptAsync` appends the user-role `StateTail` **last**, after `OwnerClock.StampUserMessages`; Anthropic places a cache breakpoint on the block before a trailing `StateTail`. `CompactionOrchestrator` is not touched by this plan. |
| SignalR contracts | `Contracts/Hub/IAgentHub.cs` composes feature interfaces; Bridge→agent calls are `HubClient.*Async` (`InvokeAsync`); agent partials `Hubs/AgentHub.*.cs`. Connect-time pushes: `Bridge/Hosting/CredentialsPusher.PushCredentialsAsync` (storage key → reranker grant → credentials). No capability handshake exists. |
| Category filters | `MessageStore.GetMessagesAsync` History = `IN (0,2,3,4)`, Seeding = `= 0`; recall/index/segmenter use allow-lists (`HistorySourceSnapshot.IndexedCategories = (0,1,2,3)`), so category 5 is excluded from re-seed/recall/injection automatically. Chat UI: `Bridge/wwwroot/js/pages/tenant-channel-history.js` L160–166. |
| Subagent exclusion list | `Agent/SubagentRunner.cs` `s_excludedTools` (L76). |
| Config | Agent options bind from `Agent:*` sections (e.g. `Agent:StateSnapshot`). |

## Decisions taken while planning (spec ambiguities resolved)

| # | Ambiguity | Decision |
|---|---|---|
| D1 | `outbox:`/`replyRule:` YAML placement. | Bound from `Agent:Outbox` and `Agent:ReplyRule` (YAML `agent.outbox`, `agent.replyRule`), next to `Agent:StateSnapshot`. Option classes live in Agent.Host (`Outbound/OutboxOptions.cs`, `Agent/ReplyRuleOptions.cs`). |
| D2 | Options inside classes. | Classes take `Func<OutboxOptions>` / `Func<ReplyRuleOptions>`; tests pass a lambda; DI passes `() => monitor.CurrentValue`. |
| D3 | `retryBackoffSeconds: [2,10,30]` — the configuration binder **appends** to initialised arrays/lists. | `int[]? RetryBackoffSeconds` defaults to null; `OutboxOptions.BackoffFor(attempt)` falls back to `[2,10,30]`. `CA1819` suppressed with a justification. |
| D4 | Spec test plan names an `InMemoryOutboxStore`. | Not written. Tests use a real temp-file `MessageStore` (fast, exercises the real SQL/transactions); only transport and clock are faked. |
| D5 | `sent` is terminal in legacy mode but "awaiting report" otherwise; restart recovery must tell them apart. | Extra column `AckMode TEXT NULL` (`report` / `client_result` / `legacy`). Recovery and ack-timeout only touch `sent` rows with `AckMode='report'`. |
| D6 | Payload of `suppressed` rows. | Suppressed rows are inserted **without** a `Messages` payload (`MessageRowId NULL`): nothing was sent, nothing clutters the chat UI. `failed` rows mark their payload `MessageCategory.Undelivered` in the same transaction. |
| D7 | Where `Undelivered` shows. | Visible in the History view (chat UI, greyed with an "Undelivered" badge) and in `LocateInHistoryAsync`; excluded from seeding/recall/index/digest by the existing allow-lists. |
| D8 | Passthrough (`enabled:false`) semantics. | `PassthroughOutbox` = today: send first, persist only when the send reached the Bridge, legacy `delivery_*` events, no `Outbox` row. It is also the `AgentRuntime` default when no `IOutbox` is injected (every existing runtime test). Only difference from today: a transport exception becomes an `Ambiguous` result instead of a thrown exception. |
| D9 | `task_record` events and acks. | `task_record` rows record **no** `delivery_*` events (never recorded today; keeps operational records out of the state tail) and are terminal at `sent` (the Bridge never handles `OnScheduledTaskComplete`). |
| D10 | A retry after restart only has the stored text, which can differ from the sent text (attachment marker, `"LLM Error: "` prefix). | `OutboxExtra.SendText` stores the sent text when it differs. Raw provider error text (`AgentErrorMessage.Detail`) stays in memory only, never persisted. |
| D11 | Idempotency keys when ids are missing; provider fallback tool ids `call_{index}` repeat across rounds. | `proactive:{runId}:{round}:{toolCallId}`, `greeting:{runId}:{channel}`, `followup:{SubagentTaskId ?? correlationId}`, `task:{runId}`, `reply:{corr}`, `segment:{corr}:{n}`, `notice:{corr}`. Missing run/tool id → `{kind}:{guid}` (no idempotency). `ToolExecutionContext` gets `ToolCallId` **and** `ToolRound`. |
| D12 | Greeting vs proactive kind through an "unchanged" `IProactiveMessageDispatcher`. | Additive optional trailing parameter `OutboundKind kind = OutboundKind.Proactive`; `TransferSessionTool` passes `Greeting`; the NSubstitute matchers in `TransferSessionToolTests` / `TransferSessionEvals` get two extra `Arg.Any<>()`. |
| D13 | Dedup states. | `pending|sending|sent|delivered|ambiguous` — the spec list **plus `pending`** (a queued identical message would otherwise double-send on reconnect). |
| D14 | Half-open probe that ends neither success nor failure (pending / expired). | `ChannelCircuitBreaker.RecordNeutral` releases the probe slot. |
| D15 | Not-connected and transient. | Not connected before claim: non-voice stays `pending` (no attempt counted); voice → `failed` at once. `Transient`: back to `pending` with `BackoffFor(attempts)` while `attempts < maxAttempts`, else `failed`; voice never retries. |
| D16 | LLM-error notices travel via `OnError`, which has no `OutboxId`. | `AgentErrorMessage.OutboxId` is added too; the Bridge reports after `OnAgentErrorAsync`. |
| D17 | Bridge→agent report from inside a SignalR client `On` handler. | `HubClient.ReportDeliveryAsync` uses `HubConnection.SendAsync` (fire-and-forget); awaiting `InvokeAsync` inside an `On` handler blocks the client receive loop. |
| D18 | "Bridge advertises `SupportsDeliveryReports` at handshake" — no handshake exists. | New hub method `ProvideBridgeCapabilities(BridgeCapabilities)` (new `IDeliveryHub`), pushed by `CredentialsPusher.PushCredentialsAsync` after the reranker grant; stored on `BridgeClientAccessor`, reset on every new connection. Old Bridge → never pushed → legacy. |
| D19 | Bridge `ErrorKind` classification. | `Transient` only when the target channel `Status` is `Connecting`/`Reconnecting` (nothing sent); unknown channel → `NotFound`; send failure / exception / no target → `Rejected`. Only definitive results (success or non-transient failure) enter the LRU. |
| D20 | Report arriving after the ack timeout. | Allowed: `ambiguous → delivered|failed` is legal (late truth wins). |
| D21 | `reply_failed` "if the row ends failed" while reports arrive asynchronously. | `reply_outcome` is recorded at turn end from the inline result (`delivery` ∈ `pending|sent|delivered|ambiguous|failed`); a later failure report shows only in `delivery_acknowledged`. |
| D22 | Follow-up confirmation vs redelivery loops (the follow-up key is per subagent task). | Part A keeps today's rule (confirm unless the reply ended `Ambiguous`/`Failed`). From Part B a follow-up is confirmed whenever its row was written (any state) or its text is empty — releasing would redeliver into the same idempotency key forever. |
| D23 | A suppressed/failed follow-up's text is already in session history. | Accepted for v1 (documented in `event-log.md`). |
| D24 | Nudge "same mechanism as the state tail". | `ReplyRule.InsertNudge` inserts an ephemeral user message into the **built prompt list** just before a trailing `StateTail` (after stamping; never stored). |
| D25 | "One static system-prompt line" in `SystemPromptDefaults`. | Appended by `PromptAssembler` (like `MemorySources.TruthfulnessRule`) when the reply rule is enabled, so stored custom templates get it and golden template tests stay unchanged. `SystemPromptDefaults` is not edited. |
| D26 | `no_reply` when the rule is off or the turn is not directed. | No-op returning "Nothing to deliver" unless the turn has an enforced obligation. |
| D27 | Nudge-round tool calls. | `ExecuteToolRoundAsync` runs in nudge mode: non-`no_reply` calls get a `skipped: reply required` tool result (keeps call/result pairing valid); round text is kept as undelivered text (not sent as a segment); the turn ends after that round. |
| D28 | `no_reply` and a directed message merged in the same round. | The turn does not end (the merged message must still be answered). |
| D29 | Tool-round budget exhausted. | Straight to fallback (no nudge). |
| D30 | Merged outcome events. | `reply_outcome{outcome:merged, into}` keyed `reply_outcome:{mergedCorrelationId}`. |
| D31 | `CausationId` = the directed `user_message` event. | New `IEventLog.FindMessageEventIdAsync(messageRowId)`. |
| D32 | Retries add several `delivery_attempted` events per operation. | `RecentDeliveriesSql` lists only the first attempt of an operation; `DeliveryReportBuilder` uses the **last** terminal event. |
| D33 | Metrics. | `OutboundMetrics` (Meter `Cortex.Outbound`); reply metrics are emitted by `ReplyOutcomeRecorder`. Not unit-tested (instrumentation only). |
| D34 | "per run" cap window. | Rows of the run created in the last 24 h. |
| D35 | Sweeper vs encrypted storage. | A tick is skipped while `IStorageState.CanServeWithoutWaiting` is false; startup recovery runs on the first tick that can serve. |
| D36 | Internal-error notice in `ProcessClaimedMessageAsync`. | Goes through the outbox as `notice`, only when the Bridge is connected (as today). |
| D37 | Follow-up dedup scope. | `conversation`. |
| D38 | Slash commands (`/compact`, `/context`) and rejected empty messages are directed but never reach the LLM. | They record no `reply_outcome` (they are answered or rejected by the existing local handlers, not by a turn). |

## File structure map

### Part A — new
| File | Responsibility |
|---|---|
| `src/Cortex.Contained.Agent.Host/Outbound/OutboundKind.cs` | `OutboundKind` + `OutboundKinds` (wire names, `Via`, `IsPolicyGated`, `IsReportAcknowledged`). |
| `.../Outbound/OutboxState.cs` | `OutboxState` + `OutboxStates` (wire names, legal transitions). |
| `.../Outbound/OutboxReasons.cs` | `AckModes`, `UnknownReasons`, `SuppressReasons` constants. |
| `.../Outbound/OutboundRequest.cs` | `OutboundRequest` + `OutboundHints` (what a producer asks to send). |
| `.../Outbound/OutboxExtra.cs` | `ExtraJson` payload (what `Messages` lacks) + (de)serialization. |
| `.../Outbound/OutboxRow.cs` | `OutboxRow`, `OutboxTransition`, `OutboxInsertResult`, `OutboxCountScope`. |
| `.../Outbound/OutboxResult.cs` | Outcome returned to producers. |
| `.../Outbound/IOutbox.cs` | `IOutbox` (send). |
| `.../Outbound/IOutboxStore.cs` | Persistence contract (implemented by `MessageStore`). |
| `.../Outbound/IOutboundTransport.cs` | `IOutboundTransport`, `OutboxEnvelope`, `TransportResult`, `TransportOutcome`. |
| `.../Outbound/BridgeOutboundTransport.cs` | Envelope → `IAgentHubClient` calls; exceptions/timeouts → `Ambiguous`. |
| `.../Outbound/OutboxOptions.cs` | `OutboxOptions` + `OutboxBreakerOptions`. |
| `.../Outbound/PassthroughOutbox.cs` | Kill-switch path (today's semantics). |
| `.../Outbound/Outbox.cs` | Durable gateway: insert, inline dispatch, state machine, events, sweep, recovery. |
| `.../Outbound/OutboxSweeper.cs` | `BackgroundService` tick → `Outbox.RecoverAsync` / `SweepAsync`. |
| `src/Cortex.Contained.Agent.Host/Storage/MessageStore.Outbox.cs` | `Outbox` table + `IOutboxStore` + purge helper. |
| `src/Cortex.Contained.Agent.Host/Agent/TurnDeliveryTarget.cs` | Per-turn routing record for `TurnResponseDelivery`. |

### Part A — modified
`Contracts/Hub/HubTypes.cs` (`MessageCategory.Undelivered`), `Storage/MessageStore.cs` (History filter, schema init),
`Storage/MessageStore.Sources.cs` (locate), `Storage/MessageStore.History.cs` (purge deletes outbox rows),
`Bridge/wwwroot/js/pages/tenant-channel-history.js` (badge), `Events/EventIds.cs` (`ob_`), `Events/EventTypes.cs`
(`delivery_suppressed`), `Events/DeliveryRecorder.cs` (outbox overloads), `Agent/TurnResponseDelivery.cs` (sends via
`IOutbox`), `Agent/AgentRuntime.cs` (outbox wiring, internal-error notice), `Program.cs` (DI), docs.

### Part B — new
`Outbound/OutboundContent.cs` (hash + dedup scope), `Outbound/ChannelCircuitBreaker.cs`, `Outbound/OutboundPolicy.cs`
(+ `PolicyVerdict`), `Outbound/OutboundMetrics.cs`.
### Part B — modified
`Tools/IAgentTool.cs` (`ToolCallId`, `ToolRound`), `Tools/IProactiveMessageDispatcher.cs` (kind, `Unconfirmed`),
`Tools/ProactiveMessageDispatcher.cs` (adapter over `IOutbox`), `Tools/BuiltIn/TransferSessionTool.cs`,
`Outbound/Outbox.cs` (policy, metrics), `Agent/AgentRuntime.cs` (tool-call stamping, follow-up kind/confirm),
`Agent/TurnResponseDelivery.cs` (follow-up scope), `Events/DeliveryReportBuilder.cs`, `Storage/MessageStore.Events.cs`
(first attempt only), `Program.cs`.

### Part C — new
`Contracts/Hub/DeliveryTypes.cs` (`DeliveryErrorKind`, `DeliveryReportMessage`, `BridgeCapabilities`),
`Contracts/Hub/IDeliveryHub.cs`, `Agent.Host/Hubs/AgentHub.Delivery.cs`, `Agent.Host/Outbound/IDeliveryReportSink.cs`,
`Bridge/Channels/DeliveryResultCache.cs`.
### Part C — modified
`Contracts/Hub/IAgentHub.cs`, `Contracts/Hub/HubTypes.cs` (`OutboxId`×4, `ErrorKind`), `Hubs/BridgeClientAccessor.cs`,
`Hubs/AgentHub.cs` (ctor param), `Outbound/BridgeOutboundTransport.cs`, `Outbound/Outbox.cs` (reports, ack timeout),
`Tools/ProactiveMessageDispatcher.cs` + `Agent/AgentRuntime.cs` (capabilities in default transports),
`Bridge/Hub/HubClient.cs`, `Bridge/Channels/HubMessageDispatcher.cs`, `Bridge/Hosting/CredentialsPusher.cs`, `Program.cs`.

### Part D — new
`Agent/ReplyRuleOptions.cs`, `Agent/ReplyObligation.cs`, `Agent/ReplyRule.cs` (pure decisions + texts),
`Tools/BuiltIn/NoReplyTool.cs`, `Events/ReplyOutcomeRecorder.cs`.
### Part D — modified
`Agent/MessageSourceBehavior.cs`, `Tools/IAgentTool.cs` (`Reply`), `Agent/ToolRoundOutcome.cs` (`EndTurn`),
`Agent/AgentRuntime.cs`, `Agent/PromptAssembler.cs`, `Agent/SubagentRunner.cs`, `Events/ToolPayloadPolicy.cs`,
`Events/EventTypes.cs`, `Events/IEventLog.cs` + `Storage/MessageStore.Events.cs`, `Program.cs`, docs.

### Test files (new unless marked)
Agent (`tests/Cortex.Contained.Agent.Host.Tests/`): `MessageStoreTests.cs` (add), `Outbound/OutboxStatesTests.cs`,
`Storage/MessageStoreOutboxTests.cs`, `Events/MessageStoreEncryptionTests.cs` (add), `Outbound/BridgeOutboundTransportTests.cs`,
`Events/DeliveryRecorderTests.cs` (add/edit), `Outbound/OutboxTestKit.cs`, `Outbound/PassthroughOutboxTests.cs`,
`Outbound/OutboxTests.cs`, `Outbound/OutboxSweepTests.cs`, `Agent/TurnResponseDeliveryTests.cs` (add),
`Events/ReplySendEventTests.cs` (edit), `Outbound/AgentRuntimeOutboxTests.cs`, `Agent/AgentRuntimeToolContextTests.cs`,
`Outbound/OutboundPolicyTests.cs`, `Outbound/OutboxPolicyTests.cs`, `ProactiveMessageDispatcherTests.cs` (edit/add),
`TransferSessionToolTests.cs` (edit), `AgentRuntimeTests.cs` (edit/add), `Events/DeliveryReportBuilderTests.cs` (add),
`Events/RecentDeliveriesTests.cs` (add), `Hubs/AgentHubDeliveryTests.cs`, `Outbound/OutboxReportTests.cs`,
`Agent/MessageSourceBehaviorTests.cs` (add), `Agent/ReplyRuleTests.cs`, `Tools/NoReplyToolTests.cs`,
`Events/ReplyOutcomeRecorderTests.cs`, `Agent/AgentRuntimeReplyRuleTests.cs`.
Evals: `tests/Cortex.Contained.Evals/TransferSessionEvals.cs` (edit matchers).
Bridge (`tests/Cortex.Contained.Bridge.Tests/`): `Channels/DeliveryResultCacheTests.cs`, `HubMessageDispatcherTests.cs`
(add), `Hosting/CredentialsPusherCapabilitiesTests.cs`.

## Task index

| Part | Tasks | Ships alone? |
|---|---|---|
| A — outbox core + turn sends | A1 `Undelivered` category · A2 value types/state machine/options · A3 `Outbox` table · A4 Bridge transport · A5 recorder overloads · A6 test kit + passthrough · A7 durable `Outbox` · A8 sweeper/recovery · A9 `TurnResponseDelivery` · A10 runtime + DI · A11 docs + Part A tests | Yes (legacy ack mode) |
| B — proactive kinds + policy | B1 tool call id · B2 hash/scope/breaker/policy · B3 outbox applies policy · B4 `send_message`/greeting · B5 follow-ups · B6 reports tolerate retries · B7 metrics · B8 docs + Part B tests | Yes, on A |
| C — Bridge acknowledgement | C1 contract + hub endpoints · C2 transport `OutboxId`/`ErrorKind` · C3 reports + ack timeout · C4 Bridge LRU · C5 Bridge dispatcher reports · C6 capabilities push · C7 docs + Part C tests | Yes, on A (B optional) |
| D — reply rule | D1 `RequiresReplyOutcome` · D2 obligation + pure rule · D3 `no_reply` · D4 `reply_outcome` recorder · D5 runtime integration · D6 docs + full run | Yes, on A (B/C optional) |

Where a task references a member added by an earlier *optional* part (e.g. `metrics`, `FeedBreaker`), the step says
what to drop when that part is not applied.

---

# Part A — outbox core and turn sends (replies, segments, notices, task records)

## Task A1 — `MessageCategory.Undelivered`

**Files:** `src/Cortex.Contained.Contracts/Hub/HubTypes.cs`, `src/Cortex.Contained.Agent.Host/Storage/MessageStore.cs`,
`src/Cortex.Contained.Agent.Host/Storage/MessageStore.Sources.cs`, `src/Cortex.Contained.Bridge/wwwroot/js/pages/tenant-channel-history.js`,
`tests/Cortex.Contained.Agent.Host.Tests/MessageStoreTests.cs`.

**Step 1 — failing test.** Append inside `MessageStoreTests` (after `Visibility_All_IncludesEverything`):
```csharp
    [Fact]
    public async Task Visibility_Undelivered_ShownInHistoryAndLocatable_NeverSeeded()
    {
        var id = await _store.SaveMessageAsync("assistant", "ch", "assistant", "lost", DateTimeOffset.UtcNow, category: MessageCategory.Undelivered);

        Assert.Contains(await _store.GetMessagesAsync("ch", visibility: MessageVisibility.History), m => m.Content == "lost");
        Assert.DoesNotContain(await _store.GetMessagesAsync("ch", visibility: MessageVisibility.Seeding), m => m.Content == "lost");
        Assert.Equal(0L, await _store.LocateInHistoryAsync("ch", id, CancellationToken.None));
    }
```
Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~MessageStoreTests"` → compile error (`Undelivered` missing).

**Step 2 — implement.**
- `HubTypes.cs`, enum `MessageCategory`, after `Transfer = 4,`:
```csharp
    /// <summary>An outbound message that never reached its channel (outbox row failed or expired).
    /// Visible in the chat UI (greyed, "Undelivered" badge) but excluded from seeding, recall and
    /// history injection, so the agent never believes the owner received it.</summary>
    Undelivered = 5,
```
- `MessageStore.cs` `GetMessagesAsync`: change both History branches `" AND Category IN (0, 2, 3, 4)"` to
  `" AND Category IN (0, 2, 3, 4, 5)"` and the comment to `// Normal + System + Proactive + Transfer + Undelivered`.
- `MessageStore.Sources.cs` `LocateInHistoryAsync`: both `Category IN (0, 2, 3, 4)` → `Category IN (0, 2, 3, 4, 5)`.
- `tenant-channel-history.js`: update the comment to list `5 Undelivered`; `isSystemMessage(msg) { return msg.category === 2 || msg.category === 4 || msg.category === 5; }`;
  in `messageBadge` add `if (msg.category === 5) return { text: "Undelivered", cls: "bg-danger text-light" };` before `return null;`.

Run the test → passes.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Contracts/Hub/HubTypes.cs src/Cortex.Contained.Agent.Host/Storage/MessageStore.cs src/Cortex.Contained.Agent.Host/Storage/MessageStore.Sources.cs src/Cortex.Contained.Bridge/wwwroot/js/pages/tenant-channel-history.js tests/Cortex.Contained.Agent.Host.Tests/MessageStoreTests.cs
git commit -m "feat(outbox): MessageCategory.Undelivered, shown greyed and never seeded" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task A2 — outbound value types, state machine, options, ids

**Files (new):** `src/Cortex.Contained.Agent.Host/Outbound/OutboundKind.cs`, `OutboxState.cs`, `OutboxReasons.cs`,
`OutboundRequest.cs`, `OutboxExtra.cs`, `OutboxRow.cs`, `OutboxResult.cs`, `IOutbox.cs`, `IOutboxStore.cs`,
`IOutboundTransport.cs`, `OutboxOptions.cs`; **modified:** `Events/EventIds.cs`, `Events/EventTypes.cs`;
**test:** `tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxStatesTests.cs`.

**Step 1 — failing test** `Outbound/OutboxStatesTests.cs`:
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class OutboxStatesTests
{
    [Theory]
    [InlineData(OutboxState.Pending, OutboxState.Sending)]
    [InlineData(OutboxState.Pending, OutboxState.Failed)]
    [InlineData(OutboxState.Pending, OutboxState.Suppressed)]
    [InlineData(OutboxState.Sending, OutboxState.Sent)]
    [InlineData(OutboxState.Sending, OutboxState.Delivered)]
    [InlineData(OutboxState.Sending, OutboxState.Failed)]
    [InlineData(OutboxState.Sending, OutboxState.Ambiguous)]
    [InlineData(OutboxState.Sending, OutboxState.Pending)]
    [InlineData(OutboxState.Sent, OutboxState.Delivered)]
    [InlineData(OutboxState.Sent, OutboxState.Failed)]
    [InlineData(OutboxState.Sent, OutboxState.Ambiguous)]
    [InlineData(OutboxState.Ambiguous, OutboxState.Delivered)]
    [InlineData(OutboxState.Ambiguous, OutboxState.Failed)]
    public void CanTransition_Legal_ReturnsTrue(OutboxState from, OutboxState to)
        => Assert.True(OutboxStates.CanTransition(from, to));

    [Theory]
    [InlineData(OutboxState.Pending, OutboxState.Delivered)]
    [InlineData(OutboxState.Sent, OutboxState.Pending)]
    [InlineData(OutboxState.Delivered, OutboxState.Pending)]
    [InlineData(OutboxState.Failed, OutboxState.Sending)]
    [InlineData(OutboxState.Suppressed, OutboxState.Sending)]
    [InlineData(OutboxState.Ambiguous, OutboxState.Pending)]
    public void EnsureTransition_Illegal_Throws(OutboxState from, OutboxState to)
        => Assert.Throws<InvalidOperationException>(() => OutboxStates.EnsureTransition(from, to));

    [Fact]
    public void WireNames_RoundTrip()
    {
        foreach (var state in Enum.GetValues<OutboxState>())
        {
            Assert.Equal(state, OutboxStates.Parse(state.ToWire()));
        }

        foreach (var kind in Enum.GetValues<OutboundKind>())
        {
            Assert.Equal(kind, OutboundKinds.Parse(kind.ToWire()));
        }

        Assert.Equal("task_record", OutboundKind.TaskRecord.ToWire());
        Assert.StartsWith("ob_", EventIds.NewOutboxId(), StringComparison.Ordinal);
    }

    [Fact]
    public void BackoffFor_DefaultsAndClampsToLastStep()
    {
        var options = new OutboxOptions();
        Assert.Equal(TimeSpan.FromSeconds(2), options.BackoffFor(1));
        Assert.Equal(TimeSpan.FromSeconds(30), options.BackoffFor(9));
        Assert.Equal(TimeSpan.FromSeconds(7), new OutboxOptions { RetryBackoffSeconds = [7] }.BackoffFor(2));
    }
}
```
Run `--filter "FullyQualifiedName~OutboxStatesTests"` → compile error.

**Step 2 — implement.**

`EventIds.cs`: add `public const string OutboxPrefix = "ob_";` (XML doc "Prefix of an outbox row ID.") and
`public static string NewOutboxId() => OutboxPrefix + Next();` (XML doc "A new outbox row ID."), next to the operation id members.

`EventTypes.cs`, after `DeliveryUnknown`:
```csharp
    /// <summary>An outbound send was refused before reaching the Bridge (dedup, rate cap, breaker, expiry).</summary>
    public const string DeliverySuppressed = "delivery_suppressed";
```

`Outbound/OutboundKind.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>What an outbox row carries (spec A1).</summary>
public enum OutboundKind
{
    /// <summary>Final text of a directed turn (incl. reply-rule fallback text).</summary>
    Reply,

    /// <summary>Pre-tool narration of a directed turn.</summary>
    Segment,

    /// <summary>Doom-loop, LLM/internal error, or reply-rule fallback notice.</summary>
    Notice,

    /// <summary><c>send_message</c>.</summary>
    Proactive,

    /// <summary><c>transfer_session</c> greeting.</summary>
    Greeting,

    /// <summary>Final text of a subagent-completion or coding-agent turn.</summary>
    Followup,

    /// <summary>Scheduled-task / timer operational record (<c>OnScheduledTaskComplete</c>).</summary>
    TaskRecord,
}

/// <summary>Wire names and policy classes of <see cref="OutboundKind"/>.</summary>
public static class OutboundKinds
{
    /// <summary>The persisted/event name of <paramref name="kind"/>.</summary>
    public static string ToWire(this OutboundKind kind) => kind switch
    {
        OutboundKind.Reply => "reply",
        OutboundKind.Segment => "segment",
        OutboundKind.Notice => "notice",
        OutboundKind.Proactive => "proactive",
        OutboundKind.Greeting => "greeting",
        OutboundKind.Followup => "followup",
        OutboundKind.TaskRecord => "task_record",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>Parses a wire name written by <see cref="ToWire"/>.</summary>
    public static OutboundKind Parse(string wire) => wire switch
    {
        "reply" => OutboundKind.Reply,
        "segment" => OutboundKind.Segment,
        "notice" => OutboundKind.Notice,
        "proactive" => OutboundKind.Proactive,
        "greeting" => OutboundKind.Greeting,
        "followup" => OutboundKind.Followup,
        "task_record" => OutboundKind.TaskRecord,
        _ => throw new ArgumentException($"Unknown outbound kind '{wire}'.", nameof(wire)),
    };

    /// <summary>True for kinds gated by dedup, rate caps and the circuit breaker (spec A4).</summary>
    public static bool IsPolicyGated(this OutboundKind kind)
        => kind is OutboundKind.Proactive or OutboundKind.Greeting or OutboundKind.Followup;

    /// <summary>The <c>via</c> recorded on delivery events (kept for <c>DeliveryReportBuilder</c> compatibility).</summary>
    public static string Via(this OutboundKind kind)
        => kind is OutboundKind.Reply or OutboundKind.Segment or OutboundKind.Notice ? "reply" : "proactive";

    /// <summary>Kinds the Bridge acknowledges with <c>ReportDelivery</c> when it supports delivery reports.</summary>
    public static bool IsReportAcknowledged(this OutboundKind kind)
        => kind is OutboundKind.Reply or OutboundKind.Segment or OutboundKind.Notice or OutboundKind.Followup;
}
```

`Outbound/OutboxState.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Outbox row state (spec A3).</summary>
public enum OutboxState
{
    /// <summary>Written, not yet handed to the Bridge (or waiting for a retry).</summary>
    Pending,

    /// <summary>Claimed by a dispatcher; the hub call is in flight.</summary>
    Sending,

    /// <summary>The hub call returned; awaiting a Bridge report, or terminal in legacy mode.</summary>
    Sent,

    /// <summary>The Bridge confirmed the channel accepted it.</summary>
    Delivered,

    /// <summary>Definitively not delivered (rejected, permanent error, expired).</summary>
    Failed,

    /// <summary>May or may not have arrived; never retried automatically.</summary>
    Ambiguous,

    /// <summary>Refused by policy before any send (dedup, rate cap, breaker).</summary>
    Suppressed,
}

/// <summary>Wire names and the legal transitions of <see cref="OutboxState"/>.</summary>
public static class OutboxStates
{
    /// <summary>The persisted name of <paramref name="state"/>.</summary>
    public static string ToWire(this OutboxState state) => state switch
    {
        OutboxState.Pending => "pending",
        OutboxState.Sending => "sending",
        OutboxState.Sent => "sent",
        OutboxState.Delivered => "delivered",
        OutboxState.Failed => "failed",
        OutboxState.Ambiguous => "ambiguous",
        OutboxState.Suppressed => "suppressed",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>Parses a wire name written by <see cref="ToWire"/>.</summary>
    public static OutboxState Parse(string wire) => wire switch
    {
        "pending" => OutboxState.Pending,
        "sending" => OutboxState.Sending,
        "sent" => OutboxState.Sent,
        "delivered" => OutboxState.Delivered,
        "failed" => OutboxState.Failed,
        "ambiguous" => OutboxState.Ambiguous,
        "suppressed" => OutboxState.Suppressed,
        _ => throw new ArgumentException($"Unknown outbox state '{wire}'.", nameof(wire)),
    };

    /// <summary>True when <paramref name="from"/> → <paramref name="to"/> is a legal transition.</summary>
    public static bool CanTransition(OutboxState from, OutboxState to) => (from, to) switch
    {
        (OutboxState.Pending, OutboxState.Sending or OutboxState.Failed or OutboxState.Suppressed) => true,
        (OutboxState.Sending, OutboxState.Sent or OutboxState.Delivered or OutboxState.Failed or OutboxState.Ambiguous or OutboxState.Pending) => true,
        (OutboxState.Sent, OutboxState.Delivered or OutboxState.Failed or OutboxState.Ambiguous) => true,
        (OutboxState.Ambiguous, OutboxState.Delivered or OutboxState.Failed) => true,
        _ => false,
    };

    /// <summary>Throws <see cref="InvalidOperationException"/> for an illegal transition.</summary>
    public static void EnsureTransition(OutboxState from, OutboxState to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidOperationException($"Illegal outbox transition {from} -> {to}.");
        }
    }
}
```

`Outbound/OutboxReasons.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>How an outbox row was acknowledged (<c>Outbox.AckMode</c>, <c>delivery_acknowledged.ackMode</c>).</summary>
public static class AckModes
{
    /// <summary>The Bridge sent <c>ReportDelivery</c> (or is expected to).</summary>
    public const string Report = "report";

    /// <summary>The proactive client result answered.</summary>
    public const string ClientResult = "client_result";

    /// <summary>The Bridge cannot report; the returned hub call is terminal.</summary>
    public const string Legacy = "legacy";
}

/// <summary>Why a send ended <c>delivery_unknown</c>.</summary>
public static class UnknownReasons
{
    /// <summary>The hub call threw.</summary>
    public const string Exception = "exception";

    /// <summary>No result/report within <c>ackTimeoutSeconds</c>.</summary>
    public const string Timeout = "timeout";

    /// <summary>The agent restarted while the row was in flight.</summary>
    public const string Restart = "restart";
}

/// <summary>Why a send was <c>delivery_suppressed</c>.</summary>
public static class SuppressReasons
{
    /// <summary>Identical content already sent in the dedup window.</summary>
    public const string Dedup = "dedup";

    /// <summary>A rate cap was reached.</summary>
    public const string Rate = "rate";

    /// <summary>The channel's circuit breaker is open.</summary>
    public const string Breaker = "breaker";

    /// <summary>The row expired before it could be sent.</summary>
    public const string Expired = "expired";
}
```

`Outbound/OutboundRequest.cs`:
```csharp
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>One send a producer hands to <see cref="IOutbox"/>.</summary>
public sealed record OutboundRequest
{
    /// <summary>What is sent.</summary>
    public required OutboundKind Kind { get; init; }

    /// <summary>Channel the payload row is stored under and the policy is applied to.</summary>
    public required string ChannelId { get; init; }

    /// <summary>Bridge routing id (reply conversation id / scheduled task id); null for proactive sends.</summary>
    public string? ConversationId { get; init; }

    /// <summary>Unique per logical send; a repeated key returns the first row's result without resending.</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>Text sent to the Bridge.</summary>
    public required string Text { get; init; }

    /// <summary>Text stored in <c>Messages</c> when it differs from <see cref="Text"/> (attachment marker, error prefix, barge-in).</summary>
    public string? PersistText { get; init; }

    /// <summary>Media attachments (proactive sends).</summary>
    public IReadOnlyList<MediaAttachment>? Attachments { get; init; }

    /// <summary>The producing turn's correlation id.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Category of the stored payload row.</summary>
    public MessageCategory Category { get; init; } = MessageCategory.Normal;

    /// <summary><c>Messages.MessageId</c>; a new id when null.</summary>
    public string? MessageId { get; init; }

    /// <summary>Dedup scope for policy-gated kinds: <c>conversation</c> or <c>firing:{runId}</c>.</summary>
    public string? DedupScope { get; init; }

    /// <summary>Transport hints.</summary>
    public OutboundHints Hints { get; init; } = new();
}

/// <summary>Per-kind transport details that do not belong in <c>Messages</c>.</summary>
public sealed record OutboundHints
{
    /// <summary>Pre-tool narration (web UI thinking lane).</summary>
    public bool IsThinking { get; init; }

    /// <summary>Token usage reported with a reply.</summary>
    public TokenUsage? Usage { get; init; }

    /// <summary>Sequence number of the closing chunk of a streamed reply.</summary>
    public int SequenceNumber { get; init; }

    /// <summary>Voice turn: voice expiry, never retried.</summary>
    public bool IsVoice { get; init; }

    /// <summary>Instruction text of a task record.</summary>
    public string? InstructionText { get; init; }

    /// <summary>When set, a notice is sent through <c>OnError</c> with this code.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Raw provider error text for <c>OnError.Detail</c>; in memory only, never persisted.</summary>
    public string? ErrorDetail { get; init; }

    /// <summary>The reply was barge-in interrupted before it was persisted.</summary>
    public bool Interrupted { get; init; }
}
```

`Outbound/OutboxExtra.cs`:
```csharp
using System.Text.Json;
using System.Text.Json.Serialization;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>
/// <c>Outbox.ExtraJson</c>: only what the <c>Messages</c> payload row lacks (spec A2). Never holds
/// provider error text.
/// </summary>
public sealed record OutboxExtra
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    /// <summary>The payload's <c>Messages.MessageId</c> (Bridge message id).</summary>
    public string? MessageId { get; init; }

    /// <summary>Sent text when it differs from the stored payload text.</summary>
    public string? SendText { get; init; }

    /// <summary>Media attachments.</summary>
    public IReadOnlyList<MediaAttachment>? Attachments { get; init; }

    /// <summary>See <see cref="OutboundHints.IsThinking"/>.</summary>
    public bool IsThinking { get; init; }

    /// <summary>See <see cref="OutboundHints.Usage"/>.</summary>
    public TokenUsage? Usage { get; init; }

    /// <summary>See <see cref="OutboundHints.SequenceNumber"/>.</summary>
    public int SequenceNumber { get; init; }

    /// <summary>See <see cref="OutboundHints.IsVoice"/>.</summary>
    public bool IsVoice { get; init; }

    /// <summary>See <see cref="OutboundHints.InstructionText"/>.</summary>
    public string? InstructionText { get; init; }

    /// <summary>See <see cref="OutboundHints.ErrorCode"/>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>See <see cref="OutboundHints.Interrupted"/>.</summary>
    public bool Interrupted { get; init; }

    /// <summary>The extra payload of <paramref name="request"/>.</summary>
    public static OutboxExtra From(OutboundRequest request, string messageId)
    {
        ArgumentNullException.ThrowIfNull(request);
        return new OutboxExtra
        {
            MessageId = messageId,
            SendText = request.PersistText is { } stored && !string.Equals(stored, request.Text, StringComparison.Ordinal) ? request.Text : null,
            Attachments = request.Attachments,
            IsThinking = request.Hints.IsThinking,
            Usage = request.Hints.Usage,
            SequenceNumber = request.Hints.SequenceNumber,
            IsVoice = request.Hints.IsVoice,
            InstructionText = request.Hints.InstructionText,
            ErrorCode = request.Hints.ErrorCode,
            Interrupted = request.Hints.Interrupted,
        };
    }

    /// <summary>Serializes for the <c>ExtraJson</c> column.</summary>
    public string Serialize() => JsonSerializer.Serialize(this, Json);

    /// <summary>Reads an <c>ExtraJson</c> value (empty extra for null/empty).</summary>
    public static OutboxExtra Deserialize(string? json)
        => string.IsNullOrEmpty(json) ? new OutboxExtra() : JsonSerializer.Deserialize<OutboxExtra>(json, Json) ?? new OutboxExtra();
}
```

`Outbound/OutboxRow.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>One <c>Outbox</c> row (spec A2 schema, plus <see cref="AckMode"/>).</summary>
public sealed record OutboxRow
{
    /// <summary><c>ob_…</c>.</summary>
    public required string Id { get; init; }

    /// <summary>Unique send key.</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>Kind.</summary>
    public required OutboundKind Kind { get; init; }

    /// <summary>Target/storage channel.</summary>
    public required string ChannelId { get; init; }

    /// <summary>Bridge routing id.</summary>
    public string? ConversationId { get; init; }

    /// <summary>Producing turn's correlation id.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>Producing run (<c>run_…</c>).</summary>
    public string? RunId { get; init; }

    /// <summary>Send operation shared by the row's <c>delivery_*</c> events (<c>op_…</c>).</summary>
    public required string OperationId { get; init; }

    /// <summary>Payload row in <c>Messages</c>; null for suppressed rows.</summary>
    public long? MessageRowId { get; init; }

    /// <summary>Serialized <see cref="OutboxExtra"/>.</summary>
    public string? ExtraJson { get; init; }

    /// <summary>SHA-256 of channel + normalized text (policy-gated kinds only).</summary>
    public string? ContentHash { get; init; }

    /// <summary><c>conversation</c> or <c>firing:{runId}</c> (policy-gated kinds only).</summary>
    public string? DedupScope { get; init; }

    /// <summary>Current state.</summary>
    public required OutboxState State { get; init; }

    /// <summary>Dispatch attempts so far.</summary>
    public int Attempts { get; init; }

    /// <summary>Earliest retry time (pending rows after a transient failure).</summary>
    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>After this a pending row fails as expired.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Error class or reason (never provider text).</summary>
    public string? LastErrorClass { get; init; }

    /// <summary>See <see cref="AckModes"/>.</summary>
    public string? AckMode { get; init; }

    /// <summary>Insert time.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Last state change.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>A compare-and-set state change of one row.</summary>
/// <param name="OutboxId">Row.</param>
/// <param name="From">Expected current state (the update matches nothing otherwise).</param>
/// <param name="To">New state; must be a legal transition.</param>
/// <param name="At">Becomes <c>UpdatedAt</c>.</param>
public sealed record OutboxTransition(string OutboxId, OutboxState From, OutboxState To, DateTimeOffset At)
{
    /// <summary>New attempt count; unchanged when null.</summary>
    public int? Attempts { get; init; }

    /// <summary>New <c>NextAttemptAt</c> (always written; null clears it).</summary>
    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>New error class; unchanged when null.</summary>
    public string? LastErrorClass { get; init; }

    /// <summary>New ack mode; unchanged when null.</summary>
    public string? AckMode { get; init; }

    /// <summary>Also set the payload row's category to <c>Undelivered</c> in the same transaction.</summary>
    public bool MarkMessageUndelivered { get; init; }
}

/// <summary>Result of <see cref="IOutboxStore.InsertOutboxAsync"/>.</summary>
/// <param name="Row">The stored row (the existing one when the key was taken).</param>
/// <param name="Created">False when the idempotency key already existed (nothing written).</param>
public sealed record OutboxInsertResult(OutboxRow Row, bool Created);

/// <summary>Filter for policy counts; null members do not filter.</summary>
/// <param name="RunId">Only rows of this run.</param>
/// <param name="ChannelId">Only rows to this channel.</param>
public sealed record OutboxCountScope(string? RunId = null, string? ChannelId = null);
```

`Outbound/OutboxResult.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>What happened to one send.</summary>
/// <param name="OutboxId">Row id; null in passthrough mode.</param>
/// <param name="State">State after the inline dispatch.</param>
/// <param name="MessageRowId">Payload row; null when nothing was stored.</param>
public sealed record OutboxResult(string? OutboxId, OutboxState State, long? MessageRowId)
{
    /// <summary>Conversation id the Bridge delivered a proactive message to.</summary>
    public string? ConversationId { get; init; }

    /// <summary>Send operation (<c>op_…</c>) backing the delivery report.</summary>
    public string? OperationId { get; init; }

    /// <summary>When the (last) attempt started.</summary>
    public DateTimeOffset AttemptedAt { get; init; }

    /// <summary>Row expiry.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Agent-facing explanation for a suppressed send.</summary>
    public string? Rejection { get; init; }

    /// <summary>Error class (never provider text).</summary>
    public string? ErrorClass { get; init; }

    /// <summary>Truncated transport reason for tool results only; never persisted.</summary>
    public string? Reason { get; init; }

    /// <summary>The idempotency key already existed; nothing was sent now.</summary>
    public bool Replayed { get; init; }

    /// <summary>The Bridge accepted the send (<c>sent</c> or <c>delivered</c>).</summary>
    public bool Reached => this.State is OutboxState.Sent or OutboxState.Delivered;

    /// <summary>Reached, or may have reached (<c>ambiguous</c>).</summary>
    public bool ReachedOrUnconfirmed => this.Reached || this.State == OutboxState.Ambiguous;
}
```

`Outbound/IOutbox.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>The single outbound send path (spec Part A).</summary>
public interface IOutbox
{
    /// <summary>
    /// Stores and dispatches <paramref name="request"/> inline and returns its outcome. Never throws for
    /// transport failures (they become <see cref="OutboxState.Ambiguous"/> / <see cref="OutboxState.Failed"/>);
    /// <paramref name="cancellationToken"/> only applies before the row is written.
    /// </summary>
    Task<OutboxResult> SendAsync(OutboundRequest request, CancellationToken cancellationToken);
}
```

`Outbound/IOutboxStore.cs`:
```csharp
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Persistence of the <c>Outbox</c> table (implemented by <see cref="MessageStore"/>).</summary>
public interface IOutboxStore
{
    /// <summary>
    /// In one transaction: when <paramref name="row"/>'s idempotency key is free, inserts
    /// <paramref name="payload"/> (if any) into <c>Messages</c> and the row with its <c>MessageRowId</c>;
    /// otherwise returns the existing row and writes nothing.
    /// </summary>
    Task<OutboxInsertResult> InsertOutboxAsync(OutboxRow row, MessageRecord? payload, CancellationToken cancellationToken);

    /// <summary>The row with <paramref name="outboxId"/>, or null.</summary>
    Task<OutboxRow?> GetOutboxAsync(string outboxId, CancellationToken cancellationToken);

    /// <summary>The row with <paramref name="idempotencyKey"/>, or null.</summary>
    Task<OutboxRow?> GetOutboxByKeyAsync(string idempotencyKey, CancellationToken cancellationToken);

    /// <summary>Applies <paramref name="transition"/> when the row is still in its <c>From</c> state; false otherwise.</summary>
    Task<bool> TransitionOutboxAsync(OutboxTransition transition, CancellationToken cancellationToken);

    /// <summary>Rows in <paramref name="state"/>, oldest first, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<OutboxRow>> ListOutboxByStateAsync(OutboxState state, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// <c>sent</c> rows still awaiting a Bridge report (<c>AckMode='report'</c>) last updated at or before
    /// <paramref name="updatedBefore"/>, oldest first (legacy-terminal <c>sent</c> rows are never returned).
    /// </summary>
    Task<IReadOnlyList<OutboxRow>> ListOutboxAwaitingReportAsync(DateTimeOffset updatedBefore, int limit, CancellationToken cancellationToken);

    /// <summary>Newest live row (pending/sending/sent/delivered/ambiguous) with the same channel, hash and scope created at or after <paramref name="since"/>.</summary>
    Task<OutboxRow?> FindOutboxDuplicateAsync(string channelId, string contentHash, string dedupScope, DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>Non-suppressed policy-gated rows (proactive/greeting/followup) in <paramref name="scope"/> created at or after <paramref name="since"/>.</summary>
    Task<int> CountProactiveOutboxAsync(OutboxCountScope scope, DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>Content of payload row <paramref name="messageRowId"/>, or null when it is gone (erased).</summary>
    Task<string?> GetOutboxPayloadTextAsync(long messageRowId, CancellationToken cancellationToken);

    /// <summary>Deletes rows not pending/sending whose <c>UpdatedAt</c> is before <paramref name="updatedBefore"/>.</summary>
    Task<int> PruneOutboxAsync(DateTimeOffset updatedBefore, CancellationToken cancellationToken);
}
```

`Outbound/IOutboundTransport.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Hands one envelope to the Bridge.</summary>
public interface IOutboundTransport
{
    /// <summary>A Bridge is connected now.</summary>
    bool IsConnected { get; }

    /// <summary>The connected Bridge sends <c>ReportDelivery</c> (Part C); false = legacy.</summary>
    bool SupportsDeliveryReports { get; }

    /// <summary>Sends; never throws for transport failures.</summary>
    Task<TransportOutcome> SendAsync(OutboxEnvelope envelope, CancellationToken cancellationToken);
}

/// <summary>Everything the transport needs for one send.</summary>
/// <param name="OutboxId">Row id (null in passthrough mode).</param>
/// <param name="Kind">Kind.</param>
/// <param name="ChannelId">Target channel.</param>
/// <param name="ConversationId">Bridge routing id.</param>
/// <param name="CorrelationId">Turn correlation id.</param>
/// <param name="Text">Text to send.</param>
/// <param name="Extra">Transport details.</param>
public sealed record OutboxEnvelope(
    string? OutboxId,
    OutboundKind Kind,
    string ChannelId,
    string? ConversationId,
    string? CorrelationId,
    string Text,
    OutboxExtra Extra)
{
    /// <summary>Raw provider error text for <c>OnError.Detail</c> (never persisted).</summary>
    public string? ErrorDetail { get; init; }
}

/// <summary>Transport-level result.</summary>
public enum TransportResult
{
    /// <summary>No Bridge connection; nothing was sent.</summary>
    NotConnected,

    /// <summary>The hub call returned (no delivery answer).</summary>
    Sent,

    /// <summary>The Bridge reported the channel accepted it (proactive client result).</summary>
    Delivered,

    /// <summary>The Bridge said "try again later"; nothing was sent.</summary>
    Transient,

    /// <summary>The Bridge rejected it permanently.</summary>
    Rejected,

    /// <summary>The target channel does not exist.</summary>
    NotFound,

    /// <summary>Exception or timeout: it may have arrived.</summary>
    Ambiguous,
}

/// <summary>Outcome of <see cref="IOutboundTransport.SendAsync"/>.</summary>
/// <param name="Result">Result class.</param>
public sealed record TransportOutcome(TransportResult Result)
{
    /// <summary>The "not connected" outcome.</summary>
    public static TransportOutcome NotConnected { get; } = new(TransportResult.NotConnected) { ErrorClass = "not_connected" };

    /// <summary>Bridge conversation id (proactive).</summary>
    public string? ConversationId { get; init; }

    /// <summary>Exception type name or error kind (never provider text).</summary>
    public string? ErrorClass { get; init; }

    /// <summary>Truncated reason for agent-facing tool results only (never persisted).</summary>
    public string? Reason { get; init; }
}
```

`Outbound/OutboxOptions.cs`:
```csharp
using System.Diagnostics.CodeAnalysis;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Outbound gateway settings, bound from <c>Agent:Outbox</c> (spec C2).</summary>
public sealed class OutboxOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "Agent:Outbox";

    private static readonly int[] DefaultBackoffSeconds = [2, 10, 30];

    /// <summary>False = passthrough (direct send + legacy recording; kill switch).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long to wait for a client result or a Bridge report.</summary>
    public int AckTimeoutSeconds { get; set; } = 30;

    /// <summary>Expiry of reply/segment/notice/task rows.</summary>
    public int ReplyExpirySeconds { get; set; } = 120;

    /// <summary>Expiry of proactive/greeting/followup rows.</summary>
    public int ProactiveExpirySeconds { get; set; } = 600;

    /// <summary>Expiry of voice rows (stale speech).</summary>
    public int VoiceExpirySeconds { get; set; } = 60;

    /// <summary>Dispatch attempts before a transient failure becomes terminal.</summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>Backoff per attempt; null = <c>[2, 10, 30]</c> (the binder appends to initialised arrays).</summary>
    [SuppressMessage("Performance", "CA1819:Properties should not return arrays", Justification = "Bound from configuration; null selects the defaults.")]
    public int[]? RetryBackoffSeconds { get; set; }

    /// <summary>Dedup window for policy-gated kinds.</summary>
    public int DedupWindowMinutes { get; set; } = 10;

    /// <summary>Policy-gated sends per run.</summary>
    public int ProactivePerRun { get; set; } = 3;

    /// <summary>Policy-gated sends per channel per hour.</summary>
    public int ProactivePerChannelPerHour { get; set; } = 12;

    /// <summary>Policy-gated sends per hour overall.</summary>
    public int ProactiveGlobalPerHour { get; set; } = 30;

    /// <summary>Per-channel circuit breaker.</summary>
    public OutboxBreakerOptions Breaker { get; set; } = new();

    /// <summary>Sweeper tick.</summary>
    public int SweepIntervalSeconds { get; set; } = 5;

    /// <summary>Settled rows older than this are pruned (delivery events stay).</summary>
    public int RetentionDays { get; set; } = 30;

    /// <summary>Lifetime of a new row of <paramref name="kind"/>.</summary>
    public TimeSpan ExpiryFor(OutboundKind kind, bool isVoice) => TimeSpan.FromSeconds(
        isVoice ? this.VoiceExpirySeconds
        : kind.IsPolicyGated() ? this.ProactiveExpirySeconds
        : this.ReplyExpirySeconds);

    /// <summary>Delay before retrying after attempt number <paramref name="attempt"/> (1-based; clamps to the last step).</summary>
    public TimeSpan BackoffFor(int attempt)
    {
        var steps = this.RetryBackoffSeconds is { Length: > 0 } configured ? configured : DefaultBackoffSeconds;
        return TimeSpan.FromSeconds(steps[Math.Clamp(attempt - 1, 0, steps.Length - 1)]);
    }
}

/// <summary>Circuit breaker settings (<c>Agent:Outbox:Breaker</c>).</summary>
public sealed class OutboxBreakerOptions
{
    /// <summary>Consecutive failed/ambiguous outcomes that open the breaker.</summary>
    public int FailureThreshold { get; set; } = 5;

    /// <summary>First open period.</summary>
    public int OpenSeconds { get; set; } = 120;

    /// <summary>Cap for the doubling open period.</summary>
    public int MaxOpenSeconds { get; set; } = 1800;
}
```

Run `--filter "FullyQualifiedName~OutboxStatesTests"` → passes. Also `dotnet build cortex-contained.sln` (warnings are errors).

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound src/Cortex.Contained.Agent.Host/Events/EventIds.cs src/Cortex.Contained.Agent.Host/Events/EventTypes.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxStatesTests.cs
git commit -m "feat(outbox): outbound value types, state machine and options" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task A3 — `Outbox` table in `messages.db` (`MessageStore.Outbox.cs`)

**Files:** new `src/Cortex.Contained.Agent.Host/Storage/MessageStore.Outbox.cs`; modified `Storage/MessageStore.cs`
(`InitializeSchema`), `Storage/MessageStore.History.cs` (`PurgeAsync`); tests new
`tests/Cortex.Contained.Agent.Host.Tests/Storage/MessageStoreOutboxTests.cs`, add to `Events/MessageStoreEncryptionTests.cs`.

**Step 1 — failing tests** `Storage/MessageStoreOutboxTests.cs`:
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Storage;

public sealed class MessageStoreOutboxTests : IAsyncDisposable
{
    internal static readonly DateTimeOffset T0 = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);

    private readonly string dir = Path.Combine(Path.GetTempPath(), $"outbox-store-{Guid.NewGuid():N}");
    private readonly MessageStore store;

    public MessageStoreOutboxTests()
    {
        this.store = new MessageStore(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await this.store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.dir, recursive: true); } catch { /* best effort */ }
    }

    internal static OutboxRow Row(
        string key,
        OutboundKind kind = OutboundKind.Reply,
        string channel = "webchat-default",
        OutboxState state = OutboxState.Pending,
        DateTimeOffset? at = null,
        string? runId = null,
        string? hash = null,
        string? scope = null) => new()
        {
            Id = EventIds.NewOutboxId(),
            IdempotencyKey = key,
            Kind = kind,
            ChannelId = channel,
            RunId = runId,
            OperationId = EventIds.NewOperationId(),
            ContentHash = hash,
            DedupScope = scope,
            State = state,
            ExpiresAt = (at ?? T0).AddMinutes(2),
            CreatedAt = at ?? T0,
            UpdatedAt = at ?? T0,
        };

    internal static MessageRecord Payload(string text, string channel = "webchat-default") => new()
    {
        UserId = "assistant",
        ChannelId = channel,
        Role = "assistant",
        Content = text,
        Timestamp = T0,
    };

    [Fact]
    public async Task InsertOutboxAsync_WritesPayloadAndRowTogether()
    {
        var result = await this.store.InsertOutboxAsync(Row("reply:c1"), Payload("hello"), CancellationToken.None);

        Assert.True(result.Created);
        var message = Assert.Single(await this.store.GetMessagesAsync("webchat-default"));
        Assert.Equal(message.Id, result.Row.MessageRowId);
        var stored = await this.store.GetOutboxAsync(result.Row.Id, CancellationToken.None);
        Assert.Equal(OutboxState.Pending, stored!.State);
        Assert.Equal(OutboundKind.Reply, stored.Kind);
        Assert.Equal(message.Id, stored.MessageRowId);
    }

    [Fact]
    public async Task InsertOutboxAsync_SameKey_ReturnsExistingWithoutSecondMessage()
    {
        var first = await this.store.InsertOutboxAsync(Row("reply:c1"), Payload("hello"), CancellationToken.None);
        var second = await this.store.InsertOutboxAsync(Row("reply:c1"), Payload("hello again"), CancellationToken.None);

        Assert.False(second.Created);
        Assert.Equal(first.Row.Id, second.Row.Id);
        Assert.Single(await this.store.GetMessagesAsync("webchat-default"));
        Assert.Equal(first.Row.Id, (await this.store.GetOutboxByKeyAsync("reply:c1", CancellationToken.None))!.Id);
    }

    [Fact]
    public async Task TransitionOutboxAsync_WrongFromState_ReturnsFalse()
    {
        var row = (await this.store.InsertOutboxAsync(Row("k"), null, CancellationToken.None)).Row;

        Assert.False(await this.store.TransitionOutboxAsync(new OutboxTransition(row.Id, OutboxState.Sending, OutboxState.Sent, T0), CancellationToken.None));
        Assert.True(await this.store.TransitionOutboxAsync(new OutboxTransition(row.Id, OutboxState.Pending, OutboxState.Sending, T0) { Attempts = 1 }, CancellationToken.None));
        Assert.Equal(1, (await this.store.GetOutboxAsync(row.Id, CancellationToken.None))!.Attempts);
    }

    [Fact]
    public async Task TransitionOutboxAsync_IllegalTransition_Throws()
    {
        var row = (await this.store.InsertOutboxAsync(Row("k"), null, CancellationToken.None)).Row;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            this.store.TransitionOutboxAsync(new OutboxTransition(row.Id, OutboxState.Pending, OutboxState.Delivered, T0), CancellationToken.None));
    }

    [Fact]
    public async Task TransitionOutboxAsync_MarkUndelivered_FlipsPayloadCategory()
    {
        var row = (await this.store.InsertOutboxAsync(Row("k", OutboundKind.Proactive, "discord-dm"), Payload("ping", "discord-dm") with { Category = MessageCategory.Proactive }, CancellationToken.None)).Row;

        await this.store.TransitionOutboxAsync(new OutboxTransition(row.Id, OutboxState.Pending, OutboxState.Failed, T0) { LastErrorClass = "expired", MarkMessageUndelivered = true }, CancellationToken.None);

        var message = Assert.Single(await this.store.GetMessagesAsync("discord-dm", visibility: MessageVisibility.All));
        Assert.Equal(MessageCategory.Undelivered, message.Category);
        Assert.Equal("expired", (await this.store.GetOutboxAsync(row.Id, CancellationToken.None))!.LastErrorClass);
    }

    [Fact]
    public async Task FindOutboxDuplicateAsync_MatchesChannelHashScopeWindowAndLiveStatesOnly()
    {
        await this.store.InsertOutboxAsync(Row("a", OutboundKind.Proactive, "discord-dm", OutboxState.Delivered, T0, hash: "h", scope: "conversation"), null, CancellationToken.None);
        await this.store.InsertOutboxAsync(Row("b", OutboundKind.Proactive, "discord-dm", OutboxState.Failed, T0, hash: "h2", scope: "conversation"), null, CancellationToken.None);

        Assert.NotNull(await this.store.FindOutboxDuplicateAsync("discord-dm", "h", "conversation", T0.AddMinutes(-10), CancellationToken.None));
        Assert.Null(await this.store.FindOutboxDuplicateAsync("discord-dm", "h", "firing:run_x", T0.AddMinutes(-10), CancellationToken.None));
        Assert.Null(await this.store.FindOutboxDuplicateAsync("discord-dm", "h", "conversation", T0.AddMinutes(1), CancellationToken.None));
        Assert.Null(await this.store.FindOutboxDuplicateAsync("discord-dm", "h2", "conversation", T0.AddMinutes(-10), CancellationToken.None));
    }

    [Fact]
    public async Task CountProactiveOutboxAsync_FiltersByRunAndChannel_ExcludesSuppressedAndReplies()
    {
        await this.store.InsertOutboxAsync(Row("1", OutboundKind.Proactive, "discord-dm", OutboxState.Delivered, T0, runId: "run_a"), null, CancellationToken.None);
        await this.store.InsertOutboxAsync(Row("2", OutboundKind.Greeting, "voice-default", OutboxState.Sent, T0, runId: "run_a"), null, CancellationToken.None);
        await this.store.InsertOutboxAsync(Row("3", OutboundKind.Proactive, "discord-dm", OutboxState.Suppressed, T0, runId: "run_a"), null, CancellationToken.None);
        await this.store.InsertOutboxAsync(Row("4", OutboundKind.Reply, "discord-dm", OutboxState.Sent, T0, runId: "run_a"), null, CancellationToken.None);

        var since = T0.AddHours(-1);
        Assert.Equal(2, await this.store.CountProactiveOutboxAsync(new OutboxCountScope(RunId: "run_a"), since, CancellationToken.None));
        Assert.Equal(1, await this.store.CountProactiveOutboxAsync(new OutboxCountScope(ChannelId: "discord-dm"), since, CancellationToken.None));
        Assert.Equal(2, await this.store.CountProactiveOutboxAsync(new OutboxCountScope(), since, CancellationToken.None));
    }

    [Fact]
    public async Task PurgeAsync_DeletesOutboxRowsOfErasedMessagesAndChannel()
    {
        var withPayload = (await this.store.InsertOutboxAsync(Row("p"), Payload("secret"), CancellationToken.None)).Row;
        var suppressed = (await this.store.InsertOutboxAsync(Row("s", state: OutboxState.Suppressed), null, CancellationToken.None)).Row;

        await this.store.DeleteChannelMessagesAsync("webchat-default");

        Assert.Null(await this.store.GetOutboxAsync(withPayload.Id, CancellationToken.None));
        Assert.Null(await this.store.GetOutboxAsync(suppressed.Id, CancellationToken.None));
    }

    [Fact]
    public async Task ListOutboxAwaitingReportAsync_OnlyReportModeSentRowsUpToCutoff()
    {
        var report = (await this.store.InsertOutboxAsync(Row("r", state: OutboxState.Sent) with { AckMode = AckModes.Report }, null, CancellationToken.None)).Row;
        await this.store.InsertOutboxAsync(Row("l", state: OutboxState.Sent) with { AckMode = AckModes.Legacy }, null, CancellationToken.None);
        await this.store.InsertOutboxAsync(Row("late", state: OutboxState.Sent, at: T0.AddMinutes(5)) with { AckMode = AckModes.Report }, null, CancellationToken.None);

        var due = await this.store.ListOutboxAwaitingReportAsync(T0, 10, CancellationToken.None);

        Assert.Equal(report.Id, Assert.Single(due).Id);
    }

    [Fact]
    public async Task PruneOutboxAsync_RemovesOldSettledRowsOnly()
    {
        var old = (await this.store.InsertOutboxAsync(Row("old", state: OutboxState.Delivered, at: T0.AddDays(-40)), null, CancellationToken.None)).Row;
        var oldPending = (await this.store.InsertOutboxAsync(Row("oldPending", at: T0.AddDays(-40)), null, CancellationToken.None)).Row;
        var fresh = (await this.store.InsertOutboxAsync(Row("fresh", state: OutboxState.Delivered), null, CancellationToken.None)).Row;

        Assert.Equal(1, await this.store.PruneOutboxAsync(T0.AddDays(-30), CancellationToken.None));
        Assert.Null(await this.store.GetOutboxAsync(old.Id, CancellationToken.None));
        Assert.NotNull(await this.store.GetOutboxAsync(oldPending.Id, CancellationToken.None));
        Assert.NotNull(await this.store.GetOutboxAsync(fresh.Id, CancellationToken.None));
    }
}
```
Add to `Events/MessageStoreEncryptionTests.cs` (uses the file's `Encrypted`, `Ring`, `AnyFileContains`, `T0`):
```csharp
    [Fact]
    public async Task EncryptedStore_OutboxPayload_NeverOnDiskInPlaintext()
    {
        await using var store = this.Encrypted(Ring());
        var row = Cortex.Contained.Agent.Host.Tests.Storage.MessageStoreOutboxTests.Row("reply:enc", at: T0);
        var payload = Cortex.Contained.Agent.Host.Tests.Storage.MessageStoreOutboxTests.Payload("zqoutboxmarker secret");

        var inserted = await store.InsertOutboxAsync(row, payload, CancellationToken.None);
        await store.TransitionOutboxAsync(new Cortex.Contained.Agent.Host.Outbound.OutboxTransition(inserted.Row.Id, Cortex.Contained.Agent.Host.Outbound.OutboxState.Pending, Cortex.Contained.Agent.Host.Outbound.OutboxState.Sending, T0), CancellationToken.None);

        Assert.Equal(Cortex.Contained.Agent.Host.Outbound.OutboxState.Sending, (await store.GetOutboxAsync(inserted.Row.Id, CancellationToken.None))!.State);
        Assert.False(this.AnyFileContains("zqoutboxmarker"));
    }
```
Run `--filter "FullyQualifiedName~MessageStoreOutboxTests|FullyQualifiedName~MessageStoreEncryptionTests"` → compile errors.

**Step 2 — implement** `Storage/MessageStore.Outbox.cs`:
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>
/// The outbound gateway's <c>Outbox</c> table (spec A2) in <c>messages.db</c>: it inherits SQLCipher encryption,
/// the single writer and the purge transaction. A row and its <c>Messages</c> payload are written in one
/// transaction; state changes are compare-and-set on <c>State</c>.
/// </summary>
public sealed partial class MessageStore : IOutboxStore
{
    private const string OutboxColumns =
        "Id, IdempotencyKey, Kind, ChannelId, ConversationId, CorrelationId, RunId, OperationId, MessageRowId, ExtraJson, ContentHash, DedupScope, State, Attempts, NextAttemptAt, ExpiresAt, LastErrorClass, AckMode, CreatedAt, UpdatedAt";

    private const string OutboxValues =
        "@id, @key, @kind, @channelId, @conversationId, @correlationId, @runId, @operationId, @messageRowId, @extra, @hash, @scope, @state, @attempts, @next, @expires, @error, @ackMode, @created, @updated";

    private const string LiveDedupStates = "('pending', 'sending', 'sent', 'delivered', 'ambiguous')";

    private const string PolicyGatedKinds = "('proactive', 'greeting', 'followup')";

    /// <inheritdoc />
    public Task<OutboxInsertResult> InsertOutboxAsync(OutboxRow row, MessageRecord? payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        return this.WriteAsync(
            async transaction =>
            {
                await using (var find = this.WriterCommand(transaction, $"SELECT {OutboxColumns} FROM Outbox WHERE IdempotencyKey = @key;"))
                {
                    find.Parameters.AddWithValue("@key", row.IdempotencyKey);
                    await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return new OutboxInsertResult(ReadOutbox(reader), Created: false);
                    }
                }

                long? messageRowId = null;
                if (payload is not null)
                {
                    var id = await this.InsertRowAsync(transaction, payload, cancellationToken).ConfigureAwait(false);
                    this.FaultInjector?.Invoke("after-row-write");
                    await this.AppendUpsertAsync(transaction, payload.ChannelId, [id], cancellationToken).ConfigureAwait(false);
                    await this.InsertEventAsync(transaction, MessageEvents.ForInsert(payload with { Id = id }, RunScope.Current), cancellationToken).ConfigureAwait(false);
                    messageRowId = id;
                }

                var stored = row with { MessageRowId = messageRowId };
                await using var insert = this.WriterCommand(transaction, $"INSERT INTO Outbox ({OutboxColumns}) VALUES ({OutboxValues});");
                BindOutbox(insert, stored);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return new OutboxInsertResult(stored, Created: true);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<OutboxRow?> GetOutboxAsync(string outboxId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outboxId);
        return this.ReadOneOutboxAsync("Id = @value", outboxId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<OutboxRow?> GetOutboxByKeyAsync(string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        return this.ReadOneOutboxAsync("IdempotencyKey = @value", idempotencyKey, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> TransitionOutboxAsync(OutboxTransition transition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transition);
        OutboxStates.EnsureTransition(transition.From, transition.To);
        return this.WriteAsync(
            async transaction =>
            {
                object? matched;
                await using (var update = this.WriterCommand(transaction, """
                    UPDATE Outbox
                    SET State = @to, UpdatedAt = @at, Attempts = COALESCE(@attempts, Attempts), NextAttemptAt = @next,
                        LastErrorClass = COALESCE(@error, LastErrorClass), AckMode = COALESCE(@ackMode, AckMode)
                    WHERE Id = @id AND State = @from
                    RETURNING MessageRowId;
                    """))
                {
                    update.Parameters.AddWithValue("@id", transition.OutboxId);
                    update.Parameters.AddWithValue("@from", transition.From.ToWire());
                    update.Parameters.AddWithValue("@to", transition.To.ToWire());
                    update.Parameters.AddWithValue("@at", SqliteDateTimeText.Format(transition.At));
                    update.Parameters.AddWithValue("@attempts", (object?)transition.Attempts ?? DBNull.Value);
                    update.Parameters.AddWithValue("@next", transition.NextAttemptAt is { } next ? SqliteDateTimeText.Format(next) : DBNull.Value);
                    update.Parameters.AddWithValue("@error", (object?)transition.LastErrorClass ?? DBNull.Value);
                    update.Parameters.AddWithValue("@ackMode", (object?)transition.AckMode ?? DBNull.Value);
                    matched = await update.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                }

                if (matched is null)
                {
                    return false;
                }

                if (transition.MarkMessageUndelivered && matched is long messageRowId)
                {
                    await using var mark = this.WriterCommand(transaction, "UPDATE Messages SET Category = @category WHERE Id = @id RETURNING ChannelId;");
                    mark.Parameters.AddWithValue("@category", (int)MessageCategory.Undelivered);
                    mark.Parameters.AddWithValue("@id", messageRowId);
                    if (await mark.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string channelId)
                    {
                        await this.AppendUpsertAsync(transaction, channelId, [messageRowId], cancellationToken).ConfigureAwait(false);
                    }
                }

                return true;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OutboxRow>> ListOutboxByStateAsync(OutboxState state, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {OutboxColumns} FROM Outbox WHERE State = @state ORDER BY CreatedAt LIMIT @limit;";
        cmd.Parameters.AddWithValue("@state", state.ToWire());
        cmd.Parameters.AddWithValue("@limit", limit);
        return await ReadOutboxListAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OutboxRow>> ListOutboxAwaitingReportAsync(DateTimeOffset updatedBefore, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {OutboxColumns} FROM Outbox WHERE State = 'sent' AND AckMode = 'report' AND UpdatedAt <= @before ORDER BY UpdatedAt LIMIT @limit;";
        cmd.Parameters.AddWithValue("@before", SqliteDateTimeText.Format(updatedBefore));
        cmd.Parameters.AddWithValue("@limit", limit);
        return await ReadOutboxListAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<OutboxRow?> FindOutboxDuplicateAsync(string channelId, string contentHash, string dedupScope, DateTimeOffset since, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT {OutboxColumns} FROM Outbox
            WHERE ChannelId = @channelId AND ContentHash = @hash AND DedupScope = @scope AND CreatedAt >= @since
              AND State IN {LiveDedupStates}
            ORDER BY CreatedAt DESC LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@channelId", channelId);
        cmd.Parameters.AddWithValue("@hash", contentHash);
        cmd.Parameters.AddWithValue("@scope", dedupScope);
        cmd.Parameters.AddWithValue("@since", SqliteDateTimeText.Format(since));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadOutbox(reader) : null;
    }

    /// <inheritdoc />
    public async Task<int> CountProactiveOutboxAsync(OutboxCountScope scope, DateTimeOffset since, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT COUNT(*) FROM Outbox
            WHERE Kind IN {PolicyGatedKinds} AND State <> 'suppressed' AND CreatedAt >= @since
              AND (@runId IS NULL OR RunId = @runId) AND (@channelId IS NULL OR ChannelId = @channelId);
            """;
        cmd.Parameters.AddWithValue("@since", SqliteDateTimeText.Format(since));
        cmd.Parameters.AddWithValue("@runId", (object?)scope.RunId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@channelId", (object?)scope.ChannelId ?? DBNull.Value);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public async Task<string?> GetOutboxPayloadTextAsync(long messageRowId, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Content FROM Messages WHERE Id = @id;";
        cmd.Parameters.AddWithValue("@id", messageRowId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    /// <inheritdoc />
    public Task<int> PruneOutboxAsync(DateTimeOffset updatedBefore, CancellationToken cancellationToken) =>
        this.WriteAsync(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, "DELETE FROM Outbox WHERE UpdatedAt < @before AND State NOT IN ('pending', 'sending');");
                cmd.Parameters.AddWithValue("@before", SqliteDateTimeText.Format(updatedBefore));
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    /// <summary>
    /// Inside the purge transaction (after the <c>Messages</c> delete): removes outbox rows whose payload is gone,
    /// and payload-less (suppressed) rows of the purged scope.
    /// </summary>
    private async Task DeleteOutboxRowsForPurgeAsync(SqliteTransaction transaction, HistoryPurgeScope scope, CancellationToken cancellationToken)
    {
        await using (var orphans = this.WriterCommand(transaction, "DELETE FROM Outbox WHERE MessageRowId IS NOT NULL AND MessageRowId NOT IN (SELECT Id FROM Messages);"))
        {
            await orphans.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var (where, bind) = PurgeFilter(scope, "CreatedAt");
        await using var payloadless = this.WriterCommand(transaction, $"DELETE FROM Outbox WHERE MessageRowId IS NULL AND {where};");
        bind(payloadless);
        await payloadless.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private void InitializeOutboxSchema()
    {
        using var cmd = this.writer.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Outbox (
                Id             TEXT    PRIMARY KEY,
                IdempotencyKey TEXT    NOT NULL UNIQUE,
                Kind           TEXT    NOT NULL,
                ChannelId      TEXT    NOT NULL,
                ConversationId TEXT    NULL,
                CorrelationId  TEXT    NULL,
                RunId          TEXT    NULL,
                OperationId    TEXT    NULL,
                MessageRowId   INTEGER NULL,
                ExtraJson      TEXT    NULL,
                ContentHash    TEXT    NULL,
                DedupScope     TEXT    NULL,
                State          TEXT    NOT NULL,
                Attempts       INTEGER NOT NULL DEFAULT 0,
                NextAttemptAt  TEXT    NULL,
                ExpiresAt      TEXT    NOT NULL,
                LastErrorClass TEXT    NULL,
                AckMode        TEXT    NULL,
                CreatedAt      TEXT    NOT NULL,
                UpdatedAt      TEXT    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_outbox_state   ON Outbox (State, NextAttemptAt);
            CREATE INDEX IF NOT EXISTS ix_outbox_dedup   ON Outbox (ChannelId, ContentHash, CreatedAt);
            CREATE INDEX IF NOT EXISTS ix_outbox_message ON Outbox (MessageRowId);
            CREATE INDEX IF NOT EXISTS ix_outbox_run     ON Outbox (RunId);
            """;
        cmd.ExecuteNonQuery();
    }

    private async Task<OutboxRow?> ReadOneOutboxAsync(string where, string value, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {OutboxColumns} FROM Outbox WHERE {where};";
        cmd.Parameters.AddWithValue("@value", value);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadOutbox(reader) : null;
    }

    private static async Task<IReadOnlyList<OutboxRow>> ReadOutboxListAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        var rows = new List<OutboxRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(ReadOutbox(reader));
        }

        return rows;
    }

    private static void BindOutbox(SqliteCommand cmd, OutboxRow row)
    {
        cmd.Parameters.AddWithValue("@id", row.Id);
        cmd.Parameters.AddWithValue("@key", row.IdempotencyKey);
        cmd.Parameters.AddWithValue("@kind", row.Kind.ToWire());
        cmd.Parameters.AddWithValue("@channelId", row.ChannelId);
        cmd.Parameters.AddWithValue("@conversationId", (object?)row.ConversationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@correlationId", (object?)row.CorrelationId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@runId", (object?)row.RunId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@operationId", row.OperationId);
        cmd.Parameters.AddWithValue("@messageRowId", (object?)row.MessageRowId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@extra", (object?)row.ExtraJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@hash", (object?)row.ContentHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@scope", (object?)row.DedupScope ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@state", row.State.ToWire());
        cmd.Parameters.AddWithValue("@attempts", row.Attempts);
        cmd.Parameters.AddWithValue("@next", row.NextAttemptAt is { } next ? SqliteDateTimeText.Format(next) : DBNull.Value);
        cmd.Parameters.AddWithValue("@expires", SqliteDateTimeText.Format(row.ExpiresAt));
        cmd.Parameters.AddWithValue("@error", (object?)row.LastErrorClass ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ackMode", (object?)row.AckMode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@created", SqliteDateTimeText.Format(row.CreatedAt));
        cmd.Parameters.AddWithValue("@updated", SqliteDateTimeText.Format(row.UpdatedAt));
    }

    private static OutboxRow ReadOutbox(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        IdempotencyKey = reader.GetString(1),
        Kind = OutboundKinds.Parse(reader.GetString(2)),
        ChannelId = reader.GetString(3),
        ConversationId = reader.IsDBNull(4) ? null : reader.GetString(4),
        CorrelationId = reader.IsDBNull(5) ? null : reader.GetString(5),
        RunId = reader.IsDBNull(6) ? null : reader.GetString(6),
        OperationId = reader.IsDBNull(7) ? string.Empty : reader.GetString(7),
        MessageRowId = reader.IsDBNull(8) ? null : reader.GetInt64(8),
        ExtraJson = reader.IsDBNull(9) ? null : reader.GetString(9),
        ContentHash = reader.IsDBNull(10) ? null : reader.GetString(10),
        DedupScope = reader.IsDBNull(11) ? null : reader.GetString(11),
        State = OutboxStates.Parse(reader.GetString(12)),
        Attempts = reader.GetInt32(13),
        NextAttemptAt = reader.IsDBNull(14) ? null : SqliteDateTimeText.Parse(reader.GetString(14)),
        ExpiresAt = SqliteDateTimeText.Parse(reader.GetString(15)),
        LastErrorClass = reader.IsDBNull(16) ? null : reader.GetString(16),
        AckMode = reader.IsDBNull(17) ? null : reader.GetString(17),
        CreatedAt = SqliteDateTimeText.Parse(reader.GetString(18)),
        UpdatedAt = SqliteDateTimeText.Parse(reader.GetString(19)),
    };
}
```
`MessageStore.cs` `InitializeSchema`: after `this.InitializeDigestSchema();` add `this.InitializeOutboxSchema();`.
`MessageStore.History.cs` `PurgeAsync`: right after `await this.DeleteOverlappingDigestsAsync(transaction, request.Scope, cancellationToken).ConfigureAwait(false);` add
`await this.DeleteOutboxRowsForPurgeAsync(transaction, request.Scope, cancellationToken).ConfigureAwait(false);`.
(`HistoryPurgeScope` lives in `Cortex.Contained.Agent.Host.History` — hence the using.)

Run the filter → all pass. Then `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~MessageStore"` (no regressions in purge/journal tests).

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Storage/MessageStore.Outbox.cs src/Cortex.Contained.Agent.Host/Storage/MessageStore.cs src/Cortex.Contained.Agent.Host/Storage/MessageStore.History.cs tests/Cortex.Contained.Agent.Host.Tests/Storage/MessageStoreOutboxTests.cs tests/Cortex.Contained.Agent.Host.Tests/Events/MessageStoreEncryptionTests.cs
git commit -m "feat(outbox): Outbox table written in the same transaction as its Messages payload" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task A4 — `BridgeOutboundTransport`

**Files:** new `src/Cortex.Contained.Agent.Host/Outbound/BridgeOutboundTransport.cs`;
test `tests/Cortex.Contained.Agent.Host.Tests/Outbound/BridgeOutboundTransportTests.cs`.

**Step 1 — failing tests:**
```csharp
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.ExceptionExtensions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class BridgeOutboundTransportTests
{
    private readonly IAgentHubClient client = Substitute.For<IAgentHubClient>();
    private readonly FakeTimeProvider time = new();
    private IAgentHubClient? current;

    public BridgeOutboundTransportTests()
    {
        this.current = this.client;
    }

    private BridgeOutboundTransport Transport() =>
        new(() => this.current, static () => false, static () => new OutboxOptions { AckTimeoutSeconds = 30 }, this.time);

    private static OutboxEnvelope Envelope(OutboundKind kind, string text = "hi", OutboxExtra? extra = null) =>
        new("ob_1", kind, "webchat-default", "conv-1", "corr-1", text, extra ?? new OutboxExtra { MessageId = "m1", SequenceNumber = 4 });

    [Fact]
    public async Task SendAsync_NoBridge_NotConnected()
    {
        this.current = null;

        var outcome = await this.Transport().SendAsync(Envelope(OutboundKind.Reply), CancellationToken.None);

        Assert.Equal(TransportResult.NotConnected, outcome.Result);
    }

    [Fact]
    public async Task SendAsync_Reply_SendsClosingChunkThenCompleteResponse()
    {
        var outcome = await this.Transport().SendAsync(Envelope(OutboundKind.Reply, "answer"), CancellationToken.None);

        Assert.Equal(TransportResult.Sent, outcome.Result);
        await this.client.Received(1).OnResponseChunk(Arg.Is<ResponseChunkMessage>(m => m.IsComplete && m.Text == string.Empty && m.SequenceNumber == 4 && m.ConversationId == "conv-1"));
        await this.client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(m => m.FullText == "answer" && m.MessageId == "m1" && !m.IsThinking && m.CorrelationId == "corr-1"));
    }

    [Fact]
    public async Task SendAsync_Segment_SendsThinkingResponseOnly()
    {
        await this.Transport().SendAsync(Envelope(OutboundKind.Segment, "let me check"), CancellationToken.None);

        await this.client.DidNotReceive().OnResponseChunk(Arg.Any<ResponseChunkMessage>());
        await this.client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(m => m.IsThinking && m.FullText == "let me check"));
    }

    [Fact]
    public async Task SendAsync_NoticeWithErrorCode_SendsOnErrorWithInMemoryDetail()
    {
        var envelope = Envelope(OutboundKind.Notice, "clean", new OutboxExtra { ErrorCode = "LLM_ERROR" }) with { ErrorDetail = "HTTP 500 raw" };

        await this.Transport().SendAsync(envelope, CancellationToken.None);

        await this.client.Received(1).OnError(Arg.Is<AgentErrorMessage>(m => m.ErrorCode == "LLM_ERROR" && m.Message == "clean" && m.Detail == "HTTP 500 raw" && m.ConversationId == "conv-1"));
        await this.client.DidNotReceive().OnResponseComplete(Arg.Any<ResponseCompleteMessage>());
    }

    [Fact]
    public async Task SendAsync_PlainNotice_SendsCompleteChunkWithTextThenResponse()
    {
        await this.Transport().SendAsync(Envelope(OutboundKind.Notice, "stuck"), CancellationToken.None);

        await this.client.Received(1).OnResponseChunk(Arg.Is<ResponseChunkMessage>(m => m.IsComplete && m.Text == "stuck" && m.SequenceNumber == 0));
        await this.client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(m => m.FullText == "stuck"));
    }

    [Fact]
    public async Task SendAsync_TaskRecord_SendsScheduledTaskComplete()
    {
        await this.Transport().SendAsync(Envelope(OutboundKind.TaskRecord, "done", new OutboxExtra { InstructionText = "do it" }), CancellationToken.None);

        await this.client.Received(1).OnScheduledTaskComplete(Arg.Is<ScheduledTaskCompleteMessage>(m => m.TaskId == "conv-1" && m.ResponseText == "done" && m.InstructionText == "do it"));
    }

    [Fact]
    public async Task SendAsync_ProactiveSuccess_DeliveredWithConversation()
    {
        this.client.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new ProactiveMessageResult { Success = true, ConversationId = "c9" });

        var outcome = await this.Transport().SendAsync(Envelope(OutboundKind.Proactive, "ping"), CancellationToken.None);

        Assert.Equal(TransportResult.Delivered, outcome.Result);
        Assert.Equal("c9", outcome.ConversationId);
        await this.client.Received(1).OnProactiveMessage(Arg.Is<ProactiveMessage>(m => m.ChannelId == "webchat-default" && m.Text == "ping" && m.CorrelationId == "corr-1"));
    }

    [Fact]
    public async Task SendAsync_ProactiveFailure_RejectedWithTruncatedReason()
    {
        this.client.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new ProactiveMessageResult { Success = false, Error = new string('x', 500) });

        var outcome = await this.Transport().SendAsync(Envelope(OutboundKind.Proactive), CancellationToken.None);

        Assert.Equal(TransportResult.Rejected, outcome.Result);
        Assert.True(outcome.Reason!.Length <= 201);
    }

    [Fact]
    public async Task SendAsync_HubThrows_AmbiguousWithExceptionClass()
    {
        this.client.OnResponseComplete(Arg.Any<ResponseCompleteMessage>()).ThrowsAsync(new IOException("socket closed"));

        var outcome = await this.Transport().SendAsync(Envelope(OutboundKind.Reply), CancellationToken.None);

        Assert.Equal(TransportResult.Ambiguous, outcome.Result);
        Assert.Equal(nameof(IOException), outcome.ErrorClass);
    }

    [Fact]
    public async Task SendAsync_ProactiveNoAnswer_AmbiguousAfterAckTimeout()
    {
        this.client.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new TaskCompletionSource<ProactiveMessageResult>().Task);

        var pending = this.Transport().SendAsync(Envelope(OutboundKind.Proactive), CancellationToken.None);
        this.time.Advance(TimeSpan.FromSeconds(31));
        var outcome = await pending;

        Assert.Equal(TransportResult.Ambiguous, outcome.Result);
        Assert.Equal(nameof(TimeoutException), outcome.ErrorClass);
    }
}
```
Run `--filter "FullyQualifiedName~BridgeOutboundTransportTests"` → compile error.

**Step 2 — implement** `Outbound/BridgeOutboundTransport.cs`:
```csharp
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>
/// Sends outbox envelopes over the Bridge's SignalR client proxy. Every hub call is bounded by
/// <see cref="OutboxOptions.AckTimeoutSeconds"/>; an exception or timeout is <see cref="TransportResult.Ambiguous"/>
/// (the request may have reached the Bridge). Sends are not cancellable once started.
/// </summary>
internal sealed class BridgeOutboundTransport : IOutboundTransport
{
    private const int MaxReasonChars = 200;

    private readonly Func<IAgentHubClient?> client;
    private readonly Func<bool> supportsReports;
    private readonly Func<OutboxOptions> options;
    private readonly TimeProvider time;

    public BridgeOutboundTransport(Func<IAgentHubClient?> client, Func<bool> supportsReports, Func<OutboxOptions> options, TimeProvider time)
    {
        this.client = client;
        this.supportsReports = supportsReports;
        this.options = options;
        this.time = time;
    }

    /// <inheritdoc />
    public bool IsConnected => this.client() is not null;

    /// <inheritdoc />
    public bool SupportsDeliveryReports => this.supportsReports();

    /// <inheritdoc />
    public async Task<TransportOutcome> SendAsync(OutboxEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var hub = this.client();
        if (hub is null)
        {
            return TransportOutcome.NotConnected;
        }

        var timeout = TimeSpan.FromSeconds(Math.Max(1, this.options().AckTimeoutSeconds));
        try
        {
            return envelope.Kind switch
            {
                OutboundKind.Proactive or OutboundKind.Greeting => await this.SendProactiveAsync(hub, envelope, timeout).ConfigureAwait(false),
                OutboundKind.TaskRecord => await this.SendTaskRecordAsync(hub, envelope, timeout).ConfigureAwait(false),
                OutboundKind.Segment => await this.SendSegmentAsync(hub, envelope, timeout).ConfigureAwait(false),
                OutboundKind.Notice when envelope.Extra.ErrorCode is not null => await this.SendErrorAsync(hub, envelope, timeout).ConfigureAwait(false),
                _ => await this.SendReplyAsync(hub, envelope, timeout).ConfigureAwait(false),
            };
        }
#pragma warning disable CA1031 // A transport failure is an outcome (ambiguous), never an exception for the producer.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return new TransportOutcome(TransportResult.Ambiguous) { ErrorClass = ex.GetType().Name, Reason = Truncate(ex.Message) };
        }
    }

    private async Task<TransportOutcome> SendProactiveAsync(IAgentHubClient hub, OutboxEnvelope envelope, TimeSpan timeout)
    {
        var result = await hub.OnProactiveMessage(new ProactiveMessage
        {
            Text = envelope.Text,
            ChannelId = envelope.ChannelId,
            Attachments = envelope.Extra.Attachments is { Count: > 0 } attachments ? attachments : null,
            CorrelationId = envelope.CorrelationId,
        }).WaitAsync(timeout, this.time, CancellationToken.None).ConfigureAwait(false);

        return result.Success
            ? new TransportOutcome(TransportResult.Delivered) { ConversationId = result.ConversationId }
            : new TransportOutcome(TransportResult.Rejected) { ErrorClass = "rejected", Reason = Truncate(result.Error ?? "(unspecified)") };
    }

    private async Task<TransportOutcome> SendTaskRecordAsync(IAgentHubClient hub, OutboxEnvelope envelope, TimeSpan timeout)
    {
        await hub.OnScheduledTaskComplete(new ScheduledTaskCompleteMessage
        {
            TaskId = envelope.ConversationId ?? envelope.ChannelId,
            InstructionText = envelope.Extra.InstructionText ?? string.Empty,
            ResponseText = envelope.Text,
            Timestamp = this.time.GetUtcNow(),
            CorrelationId = envelope.CorrelationId,
        }).WaitAsync(timeout, this.time, CancellationToken.None).ConfigureAwait(false);
        return new TransportOutcome(TransportResult.Sent);
    }

    private async Task<TransportOutcome> SendSegmentAsync(IAgentHubClient hub, OutboxEnvelope envelope, TimeSpan timeout)
    {
        await hub.OnResponseComplete(this.Complete(envelope, isThinking: true)).WaitAsync(timeout, this.time, CancellationToken.None).ConfigureAwait(false);
        return new TransportOutcome(TransportResult.Sent);
    }

    private async Task<TransportOutcome> SendErrorAsync(IAgentHubClient hub, OutboxEnvelope envelope, TimeSpan timeout)
    {
        await hub.OnError(new AgentErrorMessage
        {
            ConversationId = envelope.ConversationId ?? envelope.ChannelId,
            ErrorCode = envelope.Extra.ErrorCode!,
            Message = envelope.Text,
            Detail = envelope.ErrorDetail,
            IsRetryable = true,
            CorrelationId = envelope.CorrelationId,
        }).WaitAsync(timeout, this.time, CancellationToken.None).ConfigureAwait(false);
        return new TransportOutcome(TransportResult.Sent);
    }

    private async Task<TransportOutcome> SendReplyAsync(IAgentHubClient hub, OutboxEnvelope envelope, TimeSpan timeout)
    {
        // A notice is a single self-contained chunk; a reply closes the stream it already produced.
        var isNotice = envelope.Kind == OutboundKind.Notice;
        await hub.OnResponseChunk(new ResponseChunkMessage
        {
            ConversationId = envelope.ConversationId ?? envelope.ChannelId,
            Text = isNotice ? envelope.Text : string.Empty,
            SequenceNumber = isNotice ? 0 : envelope.Extra.SequenceNumber,
            IsComplete = true,
            CorrelationId = envelope.CorrelationId,
        }).WaitAsync(timeout, this.time, CancellationToken.None).ConfigureAwait(false);

        await hub.OnResponseComplete(this.Complete(envelope, isThinking: false)).WaitAsync(timeout, this.time, CancellationToken.None).ConfigureAwait(false);
        return new TransportOutcome(TransportResult.Sent);
    }

    private ResponseCompleteMessage Complete(OutboxEnvelope envelope, bool isThinking) => new()
    {
        ConversationId = envelope.ConversationId ?? envelope.ChannelId,
        MessageId = envelope.Extra.MessageId ?? Guid.NewGuid().ToString("N"),
        FullText = envelope.Text,
        Timestamp = this.time.GetUtcNow(),
        CorrelationId = envelope.CorrelationId,
        Usage = envelope.Extra.Usage,
        IsThinking = isThinking,
    };

    private static string Truncate(string text) =>
        text.Length <= MaxReasonChars ? text : string.Concat(text.AsSpan(0, MaxReasonChars), "…");
}
```
Run the filter → passes.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/BridgeOutboundTransport.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/BridgeOutboundTransportTests.cs
git commit -m "feat(outbox): Bridge transport maps envelopes to hub calls, failures to ambiguous" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task A5 — `DeliveryRecorder` outbox overloads and `delivery_suppressed`

**Files:** `src/Cortex.Contained.Agent.Host/Events/DeliveryRecorder.cs`; test `tests/Cortex.Contained.Agent.Host.Tests/Events/DeliveryRecorderTests.cs`.

**Step 1 — failing tests.** Add to `DeliveryRecorderTests` (add `using Cortex.Contained.Agent.Host.Outbound;`):
```csharp
    [Fact]
    public async Task OutboxAttempts_CarryOutboxIdentity_AndRetriesDoNotCollide()
    {
        var first = new OutboxEventInfo("ob_1", "op_1", "proactive", 1);
        var a1 = await this.recorder.AttemptAsync(first, "discord-dm", "proactive", CancellationToken.None);
        await this.recorder.AcknowledgedAsync(a1, first, "discord-dm", delivered: false, messageRowId: null, AckModes.ClientResult, interrupted: false, CancellationToken.None);
        var second = first with { Attempt = 2 };
        var a2 = await this.recorder.AttemptAsync(second, "discord-dm", "proactive", CancellationToken.None);
        await this.recorder.AcknowledgedAsync(a2, second, "discord-dm", delivered: true, messageRowId: 7, AckModes.ClientResult, interrupted: false, CancellationToken.None);

        var events = await this.store.ListOperationAsync("op_1", CancellationToken.None);
        Assert.Equal(
            [EventTypes.DeliveryAttempted, EventTypes.DeliveryAcknowledged, EventTypes.DeliveryAttempted, EventTypes.DeliveryAcknowledged],
            events.Select(e => e.Type));
        Assert.Equal("ob_1", (string?)events[0].Payload["outboxId"]);
        Assert.Equal("proactive", (string?)events[0].Payload["kind"]);
        Assert.Equal(2, (int?)events[2].Payload["attempt"]);
        Assert.Equal("client_result", (string?)events[3].Payload["ackMode"]);
        Assert.Equal(7, (long?)events[3].Payload["messageRowId"]);
        Assert.Null(events[3].Payload["interrupted"]);
    }

    [Fact]
    public async Task UnknownAndSuppressed_AreContentFree()
    {
        var info = new OutboxEventInfo("ob_2", "op_2", "greeting", 1);
        var attempt = await this.recorder.AttemptAsync(info, "voice-default", "proactive", CancellationToken.None);
        await this.recorder.UnknownAsync(attempt, info, "voice-default", "TimeoutException", UnknownReasons.Timeout, CancellationToken.None);
        await this.recorder.SuppressedAsync(new OutboxEventInfo("ob_3", "op_3", "proactive", 0), "discord-dm", SuppressReasons.Dedup, CancellationToken.None);

        var unknown = (await this.store.ListOperationAsync("op_2", CancellationToken.None)).Single(e => e.Type == EventTypes.DeliveryUnknown);
        Assert.Equal(["errorClass", "outboxId", "reason"], unknown.Payload.Select(p => p.Key).Order());
        var suppressed = Assert.Single(await this.store.ListOperationAsync("op_3", CancellationToken.None));
        Assert.Equal(EventTypes.DeliverySuppressed, suppressed.Type);
        Assert.Equal(["kind", "outboxId", "reason"], suppressed.Payload.Select(p => p.Key).Order());
    }
```
Run `--filter "FullyQualifiedName~DeliveryRecorderTests"` → compile error.

**Step 2 — implement** in `DeliveryRecorder.cs`:
1. Next to `DeliveryAttempt` add:
```csharp
/// <summary>Outbox identity carried by the delivery events of one dispatch attempt (spec A5).</summary>
/// <param name="OutboxId">Row id (<c>ob_…</c>).</param>
/// <param name="OperationId">The row's operation id, shared by all its attempts.</param>
/// <param name="Kind">Wire kind.</param>
/// <param name="Attempt">1-based attempt number (0 for events without an attempt, e.g. suppression).</param>
public sealed record OutboxEventInfo(string OutboxId, string OperationId, string Kind, int Attempt);
```
2. Refactor the existing `AttemptAsync(string channelId, string via, CancellationToken)` body into
   `private async Task<DeliveryAttempt> AttemptCoreAsync(string operationId, string channelId, string via, OutboxEventInfo? outbox, CancellationToken cancellationToken)`:
   - `var attempt = new DeliveryAttempt(operationId, this.time.GetUtcNow());`
   - after building `payload`, when `outbox is not null`: `payload["outboxId"] = outbox.OutboxId; payload["kind"] = outbox.Kind; payload["attempt"] = outbox.Attempt;`
   - `IdempotencyKey = outbox is null ? attempt.OperationId + ":attempted" : Key(outbox, EventTypes.DeliveryAttempted),`
   - the existing public method becomes `=> this.AttemptCoreAsync(EventIds.NewOperationId(), channelId, via, outbox: null, cancellationToken);`
3. Add:
```csharp
    /// <summary>Records <c>delivery_attempted</c> for outbox attempt <paramref name="outbox"/> (reuses the row's operation id).</summary>
    public Task<DeliveryAttempt> AttemptAsync(OutboxEventInfo outbox, string channelId, string via, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        return this.AttemptCoreAsync(outbox.OperationId, channelId, via, outbox, cancellationToken);
    }

    /// <summary>Records <c>delivery_acknowledged</c> for an outbox attempt.</summary>
    public Task AcknowledgedAsync(DeliveryAttempt attempt, OutboxEventInfo outbox, string channelId, bool delivered, long? messageRowId, string ackMode, bool interrupted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(outbox);
        var payload = new JsonObject { ["delivered"] = delivered, ["outboxId"] = outbox.OutboxId, ["ackMode"] = ackMode };
        if (messageRowId is { } rowId)
        {
            payload["messageRowId"] = rowId;
        }

        if (interrupted)
        {
            payload["interrupted"] = true;
        }

        return this.AppendTerminalAsync(attempt, channelId, EventTypes.DeliveryAcknowledged, payload, cancellationToken, Key(outbox, EventTypes.DeliveryAcknowledged));
    }

    /// <summary>Records <c>delivery_unknown</c> for an outbox attempt; <paramref name="reason"/> is a <see cref="Outbound.UnknownReasons"/> value.</summary>
    public Task UnknownAsync(DeliveryAttempt attempt, OutboxEventInfo outbox, string channelId, string errorClass, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(outbox);
        var payload = new JsonObject { ["errorClass"] = errorClass, ["outboxId"] = outbox.OutboxId, ["reason"] = reason };
        return this.AppendTerminalAsync(attempt, channelId, EventTypes.DeliveryUnknown, payload, cancellationToken, Key(outbox, EventTypes.DeliveryUnknown));
    }

    /// <summary>Records <c>delivery_suppressed</c>; <paramref name="reason"/> is a <see cref="Outbound.SuppressReasons"/> value.</summary>
    public Task SuppressedAsync(OutboxEventInfo outbox, string channelId, string reason, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        var payload = new JsonObject { ["outboxId"] = outbox.OutboxId, ["kind"] = outbox.Kind, ["reason"] = reason };
        return this.AppendTerminalAsync(new DeliveryAttempt(outbox.OperationId, this.time.GetUtcNow()), channelId, EventTypes.DeliverySuppressed, payload, cancellationToken, Key(outbox, EventTypes.DeliverySuppressed));
    }

    private static string Key(OutboxEventInfo outbox, string type) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{outbox.OutboxId}:{type}:{outbox.Attempt}");
```
4. `AppendTerminalAsync` gains a trailing `string? idempotencyKey = null` and uses `IdempotencyKey = idempotencyKey ?? attempt.OperationId + ":" + type,`.

Run the filter → passes (the three existing dispatcher tests still pass — the dispatcher is unchanged).

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Events/DeliveryRecorder.cs tests/Cortex.Contained.Agent.Host.Tests/Events/DeliveryRecorderTests.cs
git commit -m "feat(outbox): delivery events carry outbox identity; delivery_suppressed" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task A6 — test kit and `PassthroughOutbox`

**Files:** new `src/Cortex.Contained.Agent.Host/Outbound/PassthroughOutbox.cs`; new
`tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxTestKit.cs`, `Outbound/PassthroughOutboxTests.cs`.

**Step 1 — test kit** `Outbound/OutboxTestKit.cs` (shared by all outbox tests; the `Outbox` property is added in A7):
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

/// <summary>Scripted transport: records envelopes, answers from a queue, then <see cref="Default"/>.</summary>
internal sealed class FakeOutboundTransport : IOutboundTransport
{
    private readonly Queue<TransportOutcome> scripted = new();

    public List<OutboxEnvelope> Sent { get; } = [];

    public bool IsConnected { get; set; } = true;

    public bool SupportsDeliveryReports { get; set; }

    public TransportOutcome Default { get; set; } = new(TransportResult.Sent);

    public void Enqueue(params TransportOutcome[] outcomes)
    {
        foreach (var outcome in outcomes)
        {
            this.scripted.Enqueue(outcome);
        }
    }

    public Task<TransportOutcome> SendAsync(OutboxEnvelope envelope, CancellationToken cancellationToken)
    {
        this.Sent.Add(envelope);
        return Task.FromResult(this.scripted.Count > 0 ? this.scripted.Dequeue() : this.Default);
    }
}

/// <summary>Temp-file message store + fake transport + fake clock + recorder.</summary>
internal sealed class OutboxHarness : IAsyncDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"outbox-{Guid.NewGuid():N}");

    public OutboxHarness(OutboxOptions? options = null)
    {
        this.Options = options ?? new OutboxOptions();
        this.Time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero));
        this.Store = new MessageStore(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance);
        this.Recorder = new DeliveryRecorder(this.Store, this.Time, NullLogger<DeliveryRecorder>.Instance);
    }

    public OutboxOptions Options { get; set; }

    public FakeTimeProvider Time { get; }

    public MessageStore Store { get; }

    public FakeOutboundTransport Transport { get; } = new();

    public DeliveryRecorder Recorder { get; }

    public static OutboundRequest Reply(string correlationId = "c1", string text = "hello", string channel = "webchat-default") => new()
    {
        Kind = OutboundKind.Reply,
        ChannelId = channel,
        ConversationId = channel,
        IdempotencyKey = "reply:" + correlationId,
        Text = text,
        CorrelationId = correlationId,
    };

    public static OutboundRequest Proactive(string key, string text = "ping", string channel = "discord-dm", string scope = "conversation", OutboundKind kind = OutboundKind.Proactive) => new()
    {
        Kind = kind,
        ChannelId = channel,
        IdempotencyKey = key,
        Text = text,
        Category = MessageCategory.Proactive,
        DedupScope = scope,
    };

    public async Task<IReadOnlyList<string>> EventTypesAsync(string operationId) =>
        (await this.Store.ListOperationAsync(operationId, CancellationToken.None)).Select(e => e.Type).ToList();

    public async Task<MessageRecord> MessageAsync(string channelId, long rowId) =>
        (await this.Store.GetMessagesAsync(channelId, visibility: MessageVisibility.All)).Single(m => m.Id == rowId);

    public async ValueTask DisposeAsync()
    {
        await this.Store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.dir, recursive: true); } catch { /* best effort */ }
    }
}
```

**Step 2 — failing tests** `Outbound/PassthroughOutboxTests.cs`:
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class PassthroughOutboxTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private PassthroughOutbox Passthrough() => new(this.h.Transport, this.h.Store, this.h.Time, this.h.Recorder);

    [Fact]
    public async Task SendAsync_Reached_PersistsAfterSendAndAcknowledgesWithRow()
    {
        var result = await this.Passthrough().SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        Assert.Equal(OutboxState.Sent, result.State);
        Assert.Null(result.OutboxId);
        var row = await this.h.MessageAsync("webchat-default", result.MessageRowId!.Value);
        Assert.Equal("hello", row.Content);
        var events = await this.h.Store.ListOperationAsync(result.OperationId!, CancellationToken.None);
        Assert.Equal([EventTypes.DeliveryAttempted, EventTypes.DeliveryAcknowledged], events.Select(e => e.Type));
        Assert.Equal(row.Id, (long?)events[1].Payload["messageRowId"]);
    }

    [Fact]
    public async Task SendAsync_Ambiguous_NothingPersisted_UnknownRecorded_NoThrow()
    {
        this.h.Transport.Enqueue(new TransportOutcome(TransportResult.Ambiguous) { ErrorClass = "IOException" });

        var result = await this.Passthrough().SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        Assert.Equal(OutboxState.Ambiguous, result.State);
        Assert.Null(result.MessageRowId);
        Assert.Empty(await this.h.Store.GetMessagesAsync("webchat-default"));
        Assert.Equal([EventTypes.DeliveryAttempted, EventTypes.DeliveryUnknown], await this.h.EventTypesAsync(result.OperationId!));
    }

    [Fact]
    public async Task SendAsync_TaskRecord_RecordsNoDeliveryEvents()
    {
        var request = OutboxHarness.Reply() with { Kind = OutboundKind.TaskRecord, IdempotencyKey = "task:run_1" };

        var result = await this.Passthrough().SendAsync(request, CancellationToken.None);

        Assert.Equal(OutboxState.Sent, result.State);
        Assert.Null(result.OperationId);
    }
}
```
Run `--filter "FullyQualifiedName~PassthroughOutboxTests"` → compile error.

**Step 3 — implement** `Outbound/PassthroughOutbox.cs`:
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>
/// The kill-switch path (<c>Agent:Outbox:Enabled=false</c>) and the runtime default when no durable outbox is
/// wired: today's behaviour — send first, persist only when the send reached the Bridge, legacy delivery events,
/// no <c>Outbox</c> row. A transport failure is returned as <see cref="OutboxState.Ambiguous"/>/<see cref="OutboxState.Failed"/>.
/// </summary>
internal sealed class PassthroughOutbox : IOutbox
{
    private readonly IOutboundTransport transport;
    private readonly IMessageStore messageStore;
    private readonly TimeProvider time;
    private readonly DeliveryRecorder? deliveries;

    public PassthroughOutbox(IOutboundTransport transport, IMessageStore messageStore, TimeProvider time, DeliveryRecorder? deliveries = null)
    {
        this.transport = transport;
        this.messageStore = messageStore;
        this.time = time;
        this.deliveries = deliveries;
    }

    /// <inheritdoc />
    public async Task<OutboxResult> SendAsync(OutboundRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var messageId = request.MessageId ?? Guid.NewGuid().ToString("N");
        var records = this.deliveries is not null && request.Kind != OutboundKind.TaskRecord;
        var attempt = records
            ? await this.deliveries!.AttemptAsync(request.ChannelId, request.Kind.Via(), cancellationToken).ConfigureAwait(false)
            : null;

        var envelope = new OutboxEnvelope(null, request.Kind, request.ChannelId, request.ConversationId, request.CorrelationId, request.Text, OutboxExtra.From(request, messageId))
        {
            ErrorDetail = request.Hints.ErrorDetail,
        };
        var outcome = await this.transport.SendAsync(envelope, CancellationToken.None).ConfigureAwait(false);
        var state = outcome.Result switch
        {
            TransportResult.Delivered => OutboxState.Delivered,
            TransportResult.Sent => OutboxState.Sent,
            TransportResult.Ambiguous => OutboxState.Ambiguous,
            _ => OutboxState.Failed,
        };

        long? rowId = null;
        if (state is OutboxState.Sent or OutboxState.Delivered)
        {
            rowId = await this.messageStore.SaveMessageAsync(
                userId: "assistant",
                channelId: request.ChannelId,
                role: "assistant",
                content: request.PersistText ?? request.Text,
                timestamp: this.time.GetUtcNow(),
                messageId: messageId,
                category: request.Category,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (attempt is not null)
        {
            if (state == OutboxState.Ambiguous)
            {
                await this.deliveries!.UnknownAsync(attempt, request.ChannelId, outcome.ErrorClass ?? "unknown", CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await this.deliveries!.AcknowledgedAsync(attempt, request.ChannelId, delivered: rowId is not null, rowId, CancellationToken.None).ConfigureAwait(false);
            }
        }

        return new OutboxResult(null, state, rowId)
        {
            ConversationId = outcome.ConversationId,
            OperationId = attempt?.OperationId,
            AttemptedAt = attempt?.AttemptedAt ?? this.time.GetUtcNow(),
            ErrorClass = outcome.ErrorClass,
            Reason = outcome.Reason,
        };
    }
}
```
Run the filter → passes.

**Step 4 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/PassthroughOutbox.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxTestKit.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/PassthroughOutboxTests.cs
git commit -m "feat(outbox): passthrough outbox keeps today's send-then-persist semantics" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task A7 — durable `Outbox`: insert, inline dispatch, outcomes

**Files:** new `src/Cortex.Contained.Agent.Host/Outbound/Outbox.cs`; modified test kit; new
`tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxTests.cs`.

**Step 1 — test kit.** In `OutboxHarness` add the property and initialise it at the end of the constructor:
```csharp
    public Outbox Outbox { get; private set; } = null!;

    // last line of the constructor:
    this.Outbox = new Outbox(this.Store, this.Store, this.Transport, () => this.Options, this.Time, NullLogger<Outbox>.Instance, this.Recorder);
```

**Step 2 — failing tests** `Outbound/OutboxTests.cs`:
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class OutboxTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    [Fact]
    public async Task SendAsync_ReplyLegacyBridge_SentIsTerminal_PayloadStoredBeforeSend()
    {
        var result = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        Assert.Equal(OutboxState.Sent, result.State);
        var row = await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None);
        Assert.Equal(AckModes.Legacy, row!.AckMode);
        Assert.Equal(1, row.Attempts);
        Assert.Equal(result.MessageRowId, row.MessageRowId);
        Assert.Equal("ob_", result.OutboxId![..3]);
        Assert.Equal("hello", Assert.Single(this.h.Transport.Sent).Text);
        Assert.Equal([EventTypes.DeliveryAttempted, EventTypes.DeliveryAcknowledged], await this.h.EventTypesAsync(result.OperationId!));
    }

    [Fact]
    public async Task SendAsync_ReplyWithReportingBridge_StaysSentAwaitingReport()
    {
        this.h.Transport.SupportsDeliveryReports = true;

        var result = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        Assert.Equal(OutboxState.Sent, result.State);
        Assert.Equal(AckModes.Report, (await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!.AckMode);
        Assert.Equal([EventTypes.DeliveryAttempted], await this.h.EventTypesAsync(result.OperationId!));
    }

    [Fact]
    public async Task SendAsync_SameIdempotencyKeyTwice_OneTransportCall_SameRow()
    {
        var first = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);
        var second = await this.h.Outbox.SendAsync(OutboxHarness.Reply(text: "again"), CancellationToken.None);

        Assert.Single(this.h.Transport.Sent);
        Assert.True(second.Replayed);
        Assert.Equal(first.OutboxId, second.OutboxId);
        Assert.Equal(OutboxState.Sent, second.State);
    }

    [Fact]
    public async Task SendAsync_ProactiveDelivered_ClientResultAck()
    {
        this.h.Transport.Enqueue(new TransportOutcome(TransportResult.Delivered) { ConversationId = "c9" });

        var result = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("proactive:run:0:call_1"), CancellationToken.None);

        Assert.Equal(OutboxState.Delivered, result.State);
        Assert.Equal("c9", result.ConversationId);
        var events = await this.h.Store.ListOperationAsync(result.OperationId!, CancellationToken.None);
        Assert.Equal("client_result", (string?)events[^1].Payload["ackMode"]);
    }

    [Fact]
    public async Task SendAsync_Ambiguous_NoRetry_UnknownRecorded()
    {
        this.h.Transport.Enqueue(new TransportOutcome(TransportResult.Ambiguous) { ErrorClass = nameof(TimeoutException) });

        var result = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k"), CancellationToken.None);

        Assert.Equal(OutboxState.Ambiguous, result.State);
        var events = await this.h.Store.ListOperationAsync(result.OperationId!, CancellationToken.None);
        Assert.Equal(EventTypes.DeliveryUnknown, events[^1].Type);
        Assert.Equal(UnknownReasons.Timeout, (string?)events[^1].Payload["reason"]);
        this.h.Time.Advance(TimeSpan.FromMinutes(1));
        await this.h.Outbox.SweepAsync(CancellationToken.None);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task SendAsync_Transient_BackToPendingWithBackoff()
    {
        this.h.Transport.Enqueue(new TransportOutcome(TransportResult.Transient) { ErrorClass = "transient" });

        var result = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k"), CancellationToken.None);

        Assert.Equal(OutboxState.Pending, result.State);
        var row = await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None);
        Assert.Equal(this.h.Time.GetUtcNow().AddSeconds(2), row!.NextAttemptAt);
        Assert.Equal(1, row.Attempts);
    }

    [Fact]
    public async Task SendAsync_Rejected_FailedAndPayloadUndelivered()
    {
        this.h.Transport.Enqueue(new TransportOutcome(TransportResult.Rejected) { ErrorClass = "rejected", Reason = "no channel" });

        var result = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k"), CancellationToken.None);

        Assert.Equal(OutboxState.Failed, result.State);
        Assert.Equal("no channel", result.Reason);
        Assert.Equal(MessageCategory.Undelivered, (await this.h.MessageAsync("discord-dm", result.MessageRowId!.Value)).Category);
        var events = await this.h.Store.ListOperationAsync(result.OperationId!, CancellationToken.None);
        Assert.False((bool)events[^1].Payload["delivered"]!);
    }

    [Fact]
    public async Task SendAsync_NotConnected_StaysPendingWithoutAttempt()
    {
        this.h.Transport.IsConnected = false;

        var result = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k"), CancellationToken.None);

        Assert.Equal(OutboxState.Pending, result.State);
        Assert.Empty(this.h.Transport.Sent);
        Assert.Equal(0, (await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!.Attempts);
    }

    [Fact]
    public async Task SendAsync_VoiceNotConnected_FailsImmediately()
    {
        this.h.Transport.IsConnected = false;
        var request = OutboxHarness.Reply() with { Hints = new OutboundHints { IsVoice = true } };

        var result = await this.h.Outbox.SendAsync(request, CancellationToken.None);

        Assert.Equal(OutboxState.Failed, result.State);
        Assert.Equal(MessageCategory.Undelivered, (await this.h.MessageAsync("webchat-default", result.MessageRowId!.Value)).Category);
    }

    [Fact]
    public async Task SendAsync_PersistTextDiffers_SendsOriginalTextAndStoresPersistText()
    {
        var request = OutboxHarness.Proactive("k", text: "see chart") with { PersistText = "see chart [image: chart.png]" };

        var result = await this.h.Outbox.SendAsync(request, CancellationToken.None);

        Assert.Equal("see chart", Assert.Single(this.h.Transport.Sent).Text);
        Assert.Equal("see chart [image: chart.png]", (await this.h.MessageAsync("discord-dm", result.MessageRowId!.Value)).Content);
    }

    [Fact]
    public async Task SendAsync_Disabled_PassthroughWritesNoOutboxRow()
    {
        this.h.Options = new OutboxOptions { Enabled = false };

        var result = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        Assert.Null(result.OutboxId);
        Assert.Null(await this.h.Store.GetOutboxByKeyAsync("reply:c1", CancellationToken.None));
    }
}
```
(`SweepAsync` — used by one test here — is implemented in this task; A8 adds restart recovery.)
Run `--filter "FullyQualifiedName~Outbound.OutboxTests"` → compile error.

**Step 3 — implement** `Outbound/Outbox.cs`:
```csharp
using System.Collections.Concurrent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>
/// The durable outbound gateway (spec Part A). Each send writes an <c>Outbox</c> row in the same transaction as its
/// <c>Messages</c> payload, is dispatched inline on the caller's thread under a per-channel lock (a retry never
/// overtakes a newer send to the same channel) and ends in an honest state. <see cref="OutboxSweeper"/> only
/// retries, expires, times out and recovers. Once a row is claimed, bookkeeping ignores the caller's token.
/// </summary>
internal sealed partial class Outbox : IOutbox
{
    private const int SweepBatch = 100;
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    private readonly IOutboxStore store;
    private readonly IOutboundTransport transport;
    private readonly Func<OutboxOptions> options;
    private readonly TimeProvider time;
    private readonly ILogger<Outbox> logger;
    private readonly DeliveryRecorder? deliveries;
    private readonly PassthroughOutbox passthrough;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> channelLocks = new(StringComparer.Ordinal);
    private DateTimeOffset lastPrune = DateTimeOffset.MinValue;

    public Outbox(
        IOutboxStore store,
        IMessageStore messageStore,
        IOutboundTransport transport,
        Func<OutboxOptions> options,
        TimeProvider time,
        ILogger<Outbox> logger,
        DeliveryRecorder? deliveries = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(messageStore);
        ArgumentNullException.ThrowIfNull(transport);
        this.store = store;
        this.transport = transport;
        this.options = options;
        this.time = time;
        this.logger = logger;
        this.deliveries = deliveries;
        this.passthrough = new PassthroughOutbox(transport, messageStore, time, deliveries);
    }

    /// <inheritdoc />
    public async Task<OutboxResult> SendAsync(OutboundRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var opts = this.options();
        if (!opts.Enabled)
        {
            return await this.passthrough.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var now = this.time.GetUtcNow();
        var messageId = request.MessageId ?? Guid.NewGuid().ToString("N");
        var row = new OutboxRow
        {
            Id = EventIds.NewOutboxId(),
            IdempotencyKey = request.IdempotencyKey,
            Kind = request.Kind,
            ChannelId = request.ChannelId,
            ConversationId = request.ConversationId,
            CorrelationId = request.CorrelationId,
            RunId = RunScope.Current?.RunId,
            OperationId = EventIds.NewOperationId(),
            ExtraJson = OutboxExtra.From(request, messageId).Serialize(),
            State = OutboxState.Pending,
            ExpiresAt = now + opts.ExpiryFor(request.Kind, request.Hints.IsVoice),
            CreatedAt = now,
            UpdatedAt = now,
        };
        var payload = new MessageRecord
        {
            UserId = "assistant",
            ChannelId = request.ChannelId,
            Role = "assistant",
            Content = request.PersistText ?? request.Text,
            Timestamp = now,
            MessageId = messageId,
            Category = request.Category,
        };

        var inserted = await this.store.InsertOutboxAsync(row, payload, cancellationToken).ConfigureAwait(false);
        if (!inserted.Created)
        {
            this.LogReplayed(inserted.Row.Id, request.Kind);
            return ResultFor(inserted.Row) with { Replayed = true };
        }

        return await this.DispatchAsync(inserted.Row, request.Text, request.Hints.ErrorDetail).ConfigureAwait(false);
    }

    /// <summary>Retries due pending rows, expires stale ones and prunes settled rows (one sweeper tick).</summary>
    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        var opts = this.options();
        var now = this.time.GetUtcNow();
        foreach (var row in await this.store.ListOutboxByStateAsync(OutboxState.Pending, SweepBatch, cancellationToken).ConfigureAwait(false))
        {
            if (row.ExpiresAt <= now)
            {
                await this.ExpireAsync(row, now).ConfigureAwait(false);
            }
            else if ((row.NextAttemptAt is null || row.NextAttemptAt <= now) && this.transport.IsConnected)
            {
                await this.DispatchAsync(row, text: null, errorDetail: null).ConfigureAwait(false);
            }
        }

        if (now - this.lastPrune >= PruneInterval)
        {
            this.lastPrune = now;
            await this.store.PruneOutboxAsync(now - TimeSpan.FromDays(opts.RetentionDays), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<OutboxResult> DispatchAsync(OutboxRow row, string? text, string? errorDetail)
    {
        var gate = this.channelLocks.GetOrAdd(row.ChannelId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            return await this.DispatchLockedAsync(row, text, errorDetail).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<OutboxResult> DispatchLockedAsync(OutboxRow row, string? text, string? errorDetail)
    {
        var now = this.time.GetUtcNow();
        var extra = OutboxExtra.Deserialize(row.ExtraJson);
        if (row.ExpiresAt <= now)
        {
            return await this.ExpireAsync(row, now).ConfigureAwait(false);
        }

        if (!this.transport.IsConnected)
        {
            return extra.IsVoice ? await this.FailUnsentAsync(row, now).ConfigureAwait(false) : ResultFor(row);
        }

        var attempt = row.Attempts + 1;
        var claim = new OutboxTransition(row.Id, OutboxState.Pending, OutboxState.Sending, now) { Attempts = attempt };
        if (!await this.store.TransitionOutboxAsync(claim, CancellationToken.None).ConfigureAwait(false))
        {
            return ResultFor(await this.store.GetOutboxAsync(row.Id, CancellationToken.None).ConfigureAwait(false) ?? row);
        }

        var sending = row with { State = OutboxState.Sending, Attempts = attempt, UpdatedAt = now };
        var info = new OutboxEventInfo(row.Id, row.OperationId, row.Kind.ToWire(), attempt);
        var deliveryAttempt = this.Records(row)
            ? await this.deliveries!.AttemptAsync(info, row.ChannelId, row.Kind.Via(), CancellationToken.None).ConfigureAwait(false)
            : new DeliveryAttempt(row.OperationId, now);

        text ??= extra.SendText;
        if (text is null && row.MessageRowId is { } messageRowId)
        {
            text = await this.store.GetOutboxPayloadTextAsync(messageRowId, CancellationToken.None).ConfigureAwait(false);
        }

        var outcome = text is null
            ? new TransportOutcome(TransportResult.Rejected) { ErrorClass = "payload_missing" }
            : await this.transport.SendAsync(
                new OutboxEnvelope(row.Id, row.Kind, row.ChannelId, row.ConversationId, row.CorrelationId, text, extra) { ErrorDetail = errorDetail },
                CancellationToken.None).ConfigureAwait(false);

        return await this.ApplyOutcomeAsync(sending, info, deliveryAttempt, extra, outcome).ConfigureAwait(false);
    }

    private async Task<OutboxResult> ApplyOutcomeAsync(OutboxRow row, OutboxEventInfo info, DeliveryAttempt attempt, OutboxExtra extra, TransportOutcome outcome)
    {
        var opts = this.options();
        var now = this.time.GetUtcNow();
        var transition = outcome.Result switch
        {
            TransportResult.Delivered => new OutboxTransition(row.Id, OutboxState.Sending, OutboxState.Delivered, now) { AckMode = AckModes.ClientResult },
            TransportResult.Sent => new OutboxTransition(row.Id, OutboxState.Sending, OutboxState.Sent, now)
            {
                AckMode = row.Kind.IsReportAcknowledged() && this.transport.SupportsDeliveryReports ? AckModes.Report : AckModes.Legacy,
            },
            TransportResult.NotConnected or TransportResult.Transient when !extra.IsVoice && row.Attempts < opts.MaxAttempts =>
                new OutboxTransition(row.Id, OutboxState.Sending, OutboxState.Pending, now)
                {
                    NextAttemptAt = now + opts.BackoffFor(row.Attempts),
                    LastErrorClass = outcome.ErrorClass,
                },
            TransportResult.Ambiguous => new OutboxTransition(row.Id, OutboxState.Sending, OutboxState.Ambiguous, now) { LastErrorClass = outcome.ErrorClass },
            _ => new OutboxTransition(row.Id, OutboxState.Sending, OutboxState.Failed, now)
            {
                LastErrorClass = outcome.ErrorClass,
                AckMode = AckModes.ClientResult,
                MarkMessageUndelivered = true,
            },
        };

        if (!await this.store.TransitionOutboxAsync(transition, CancellationToken.None).ConfigureAwait(false))
        {
            // A Bridge report raced the inline bookkeeping and already settled the row.
            return ResultFor(await this.store.GetOutboxAsync(row.Id, CancellationToken.None).ConfigureAwait(false) ?? row, outcome);
        }

        await this.RecordOutcomeAsync(row, info, attempt, transition, outcome, extra).ConfigureAwait(false);
        this.LogDispatched(row.Id, row.Kind, row.ChannelId, transition.To, outcome.ErrorClass);
        var settled = row with
        {
            State = transition.To,
            UpdatedAt = now,
            NextAttemptAt = transition.NextAttemptAt,
            AckMode = transition.AckMode ?? row.AckMode,
            LastErrorClass = transition.LastErrorClass ?? row.LastErrorClass,
        };
        return ResultFor(settled, outcome);
    }

    private async Task RecordOutcomeAsync(OutboxRow row, OutboxEventInfo info, DeliveryAttempt attempt, OutboxTransition transition, TransportOutcome outcome, OutboxExtra extra)
    {
        if (!this.Records(row))
        {
            return;
        }

        switch (transition.To)
        {
            case OutboxState.Delivered:
            case OutboxState.Sent when string.Equals(transition.AckMode, AckModes.Legacy, StringComparison.Ordinal):
                await this.deliveries!.AcknowledgedAsync(attempt, info, row.ChannelId, delivered: true, row.MessageRowId, transition.AckMode!, extra.Interrupted, CancellationToken.None).ConfigureAwait(false);
                break;
            case OutboxState.Failed:
            case OutboxState.Pending when outcome.Result == TransportResult.Transient:
                await this.deliveries!.AcknowledgedAsync(attempt, info, row.ChannelId, delivered: false, row.MessageRowId, AckModes.ClientResult, interrupted: false, CancellationToken.None).ConfigureAwait(false);
                break;
            case OutboxState.Ambiguous:
                var reason = string.Equals(outcome.ErrorClass, nameof(TimeoutException), StringComparison.Ordinal) ? UnknownReasons.Timeout : UnknownReasons.Exception;
                await this.deliveries!.UnknownAsync(attempt, info, row.ChannelId, outcome.ErrorClass ?? "unknown", reason, CancellationToken.None).ConfigureAwait(false);
                break;
        }
    }

    private async Task<OutboxResult> ExpireAsync(OutboxRow row, DateTimeOffset now)
    {
        var expire = new OutboxTransition(row.Id, OutboxState.Pending, OutboxState.Failed, now)
        {
            LastErrorClass = SuppressReasons.Expired,
            MarkMessageUndelivered = true,
        };
        if (!await this.store.TransitionOutboxAsync(expire, CancellationToken.None).ConfigureAwait(false))
        {
            return ResultFor(await this.store.GetOutboxAsync(row.Id, CancellationToken.None).ConfigureAwait(false) ?? row);
        }

        if (this.Records(row))
        {
            await this.deliveries!.SuppressedAsync(new OutboxEventInfo(row.Id, row.OperationId, row.Kind.ToWire(), row.Attempts), row.ChannelId, SuppressReasons.Expired, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogExpired(row.Id, row.Kind, row.ChannelId);
        return ResultFor(row with { State = OutboxState.Failed, UpdatedAt = now, LastErrorClass = SuppressReasons.Expired });
    }

    private async Task<OutboxResult> FailUnsentAsync(OutboxRow row, DateTimeOffset now)
    {
        var fail = new OutboxTransition(row.Id, OutboxState.Pending, OutboxState.Failed, now) { LastErrorClass = "not_connected", MarkMessageUndelivered = true };
        await this.store.TransitionOutboxAsync(fail, CancellationToken.None).ConfigureAwait(false);
        this.LogDispatched(row.Id, row.Kind, row.ChannelId, OutboxState.Failed, "not_connected");
        return ResultFor(row with { State = OutboxState.Failed, UpdatedAt = now, LastErrorClass = "not_connected" });
    }

    private bool Records(OutboxRow row) => this.deliveries is not null && row.Kind != OutboundKind.TaskRecord;

    private static OutboxResult ResultFor(OutboxRow row, TransportOutcome? outcome = null) => new(row.Id, row.State, row.MessageRowId)
    {
        OperationId = row.OperationId,
        AttemptedAt = row.UpdatedAt,
        ExpiresAt = row.ExpiresAt,
        ConversationId = outcome?.ConversationId,
        ErrorClass = outcome?.ErrorClass ?? row.LastErrorClass,
        Reason = outcome?.Reason,
    };

    [LoggerMessage(Level = LogLevel.Debug, Message = "outbox {OutboxId} ({Kind}) replayed: idempotency key already used")]
    private partial void LogReplayed(string outboxId, OutboundKind kind);

    [LoggerMessage(Level = LogLevel.Information, Message = "outbox {OutboxId} ({Kind}) to {ChannelId}: {State} errorClass={ErrorClass}")]
    private partial void LogDispatched(string outboxId, OutboundKind kind, string channelId, OutboxState state, string? errorClass);

    [LoggerMessage(Level = LogLevel.Warning, Message = "outbox {OutboxId} ({Kind}) to {ChannelId} expired unsent")]
    private partial void LogExpired(string outboxId, OutboundKind kind, string channelId);
}
```
Note: the switch arm `TransportResult.NotConnected or TransportResult.Transient when …` falls through to the `_`
(failed) arm when the guard is false — that is the "maxAttempts reached / voice" path.

Run `--filter "FullyQualifiedName~Outbound.OutboxTests"` → passes.

**Step 4 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Outbox.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxTestKit.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxTests.cs
git commit -m "feat(outbox): durable outbox with inline dispatch and honest outcomes" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task A8 — restart recovery, retry sweep and `OutboxSweeper`

**Files:** `Outbound/Outbox.cs` (add `RecoverAsync`, `MarkAmbiguousAsync`); new `Outbound/OutboxSweeper.cs`;
test `tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxSweepTests.cs`.

**Step 1 — failing tests:**
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Tests.Storage;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class OutboxSweepTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private async Task<OutboxRow> SeedAsync(string key, OutboxState state, string? ackMode = null, DateTimeOffset? createdAt = null)
    {
        var at = createdAt ?? this.h.Time.GetUtcNow();
        var row = MessageStoreOutboxTests.Row(key, OutboundKind.Reply, "webchat-default", state, at) with { AckMode = ackMode, Attempts = state == OutboxState.Pending ? 0 : 1 };
        return (await this.h.Store.InsertOutboxAsync(row, MessageStoreOutboxTests.Payload("text"), CancellationToken.None)).Row;
    }

    [Fact]
    public async Task SweepAsync_TransientThenDelivered_RetriedOnlyAfterBackoff()
    {
        this.h.Transport.Enqueue(new TransportOutcome(TransportResult.Transient), new TransportOutcome(TransportResult.Delivered));
        var first = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k"), CancellationToken.None);

        await this.h.Outbox.SweepAsync(CancellationToken.None);
        Assert.Single(this.h.Transport.Sent);

        this.h.Time.Advance(TimeSpan.FromSeconds(2));
        await this.h.Outbox.SweepAsync(CancellationToken.None);

        Assert.Equal(2, this.h.Transport.Sent.Count);
        var row = await this.h.Store.GetOutboxAsync(first.OutboxId!, CancellationToken.None);
        Assert.Equal(OutboxState.Delivered, row!.State);
        Assert.Equal(2, row.Attempts);
    }

    [Fact]
    public async Task SweepAsync_TransientBeyondMaxAttempts_Fails()
    {
        this.h.Transport.Default = new TransportOutcome(TransportResult.Transient);
        var result = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k"), CancellationToken.None);

        for (var i = 0; i < 3; i++)
        {
            this.h.Time.Advance(TimeSpan.FromSeconds(30));
            await this.h.Outbox.SweepAsync(CancellationToken.None);
        }

        Assert.Equal(3, this.h.Transport.Sent.Count);
        Assert.Equal(OutboxState.Failed, (await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task SweepAsync_NotConnectedThenReconnect_SentAfterReconnect()
    {
        this.h.Transport.IsConnected = false;
        var result = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);
        await this.h.Outbox.SweepAsync(CancellationToken.None);
        Assert.Empty(this.h.Transport.Sent);

        this.h.Transport.IsConnected = true;
        await this.h.Outbox.SweepAsync(CancellationToken.None);

        Assert.Equal("hello", Assert.Single(this.h.Transport.Sent).Text);
        Assert.Equal(OutboxState.Sent, (await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task SweepAsync_ExpiredPending_FailsAsExpired_PayloadUndelivered_SuppressedEvent()
    {
        this.h.Transport.IsConnected = false;
        var result = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        this.h.Time.Advance(TimeSpan.FromSeconds(121));
        await this.h.Outbox.SweepAsync(CancellationToken.None);

        var row = await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None);
        Assert.Equal(OutboxState.Failed, row!.State);
        Assert.Equal(SuppressReasons.Expired, row.LastErrorClass);
        Assert.Equal(MessageCategory.Undelivered, (await this.h.MessageAsync("webchat-default", result.MessageRowId!.Value)).Category);
        var suppressed = (await this.h.Store.ListOperationAsync(row.OperationId, CancellationToken.None)).Single();
        Assert.Equal(EventTypes.DeliverySuppressed, suppressed.Type);
        Assert.Equal(SuppressReasons.Expired, (string?)suppressed.Payload["reason"]);
    }

    [Fact]
    public async Task RecoverAsync_InFlightRows_BecomeAmbiguousWithRestartUnknown_LegacySentUntouched()
    {
        var sending = await this.SeedAsync("a", OutboxState.Sending);
        var awaitingReport = await this.SeedAsync("b", OutboxState.Sent, AckModes.Report);
        var legacy = await this.SeedAsync("c", OutboxState.Sent, AckModes.Legacy);

        await this.h.Outbox.RecoverAsync(CancellationToken.None);

        Assert.Equal(OutboxState.Ambiguous, (await this.h.Store.GetOutboxAsync(sending.Id, CancellationToken.None))!.State);
        Assert.Equal(OutboxState.Ambiguous, (await this.h.Store.GetOutboxAsync(awaitingReport.Id, CancellationToken.None))!.State);
        Assert.Equal(OutboxState.Sent, (await this.h.Store.GetOutboxAsync(legacy.Id, CancellationToken.None))!.State);
        var unknown = (await this.h.Store.ListOperationAsync(sending.OperationId, CancellationToken.None)).Single();
        Assert.Equal(UnknownReasons.Restart, (string?)unknown.Payload["reason"]);
        Assert.Empty(this.h.Transport.Sent);
    }

    [Fact]
    public async Task RecoverAsync_PendingNotExpired_IsRedispatched()
    {
        await this.SeedAsync("p", OutboxState.Pending);

        await this.h.Outbox.RecoverAsync(CancellationToken.None);

        Assert.Equal("text", Assert.Single(this.h.Transport.Sent).Text);
    }
}
```
Run `--filter "FullyQualifiedName~OutboxSweepTests"` → `RecoverAsync` missing.

**Step 2 — implement.** Add to `Outbox` (the constant next to `SweepBatch`, the members after `SweepAsync`):
```csharp
    private const int RecoveryBatch = 500;

    /// <summary>
    /// Startup recovery (spec A3): <c>sending</c> rows and <c>sent</c> rows awaiting a report become
    /// <c>ambiguous</c> (we cannot know whether they left); then a normal sweep redispatches or expires pending rows.
    /// </summary>
    public async Task RecoverAsync(CancellationToken cancellationToken)
    {
        var now = this.time.GetUtcNow();
        foreach (var row in await this.store.ListOutboxByStateAsync(OutboxState.Sending, RecoveryBatch, cancellationToken).ConfigureAwait(false))
        {
            await this.MarkAmbiguousAsync(row, now, UnknownReasons.Restart, UnknownReasons.Restart).ConfigureAwait(false);
        }

        foreach (var row in await this.store.ListOutboxAwaitingReportAsync(DateTimeOffset.MaxValue, RecoveryBatch, cancellationToken).ConfigureAwait(false))
        {
            await this.MarkAmbiguousAsync(row, now, UnknownReasons.Restart, UnknownReasons.Restart).ConfigureAwait(false);
        }

        await this.SweepAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task MarkAmbiguousAsync(OutboxRow row, DateTimeOffset now, string errorClass, string reason)
    {
        var transition = new OutboxTransition(row.Id, row.State, OutboxState.Ambiguous, now) { LastErrorClass = errorClass };
        if (!await this.store.TransitionOutboxAsync(transition, CancellationToken.None).ConfigureAwait(false))
        {
            return;
        }

        if (this.Records(row))
        {
            var info = new OutboxEventInfo(row.Id, row.OperationId, row.Kind.ToWire(), row.Attempts);
            await this.deliveries!.UnknownAsync(new DeliveryAttempt(row.OperationId, now), info, row.ChannelId, errorClass, reason, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogAmbiguous(row.Id, row.Kind, row.ChannelId, reason);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "outbox {OutboxId} ({Kind}) to {ChannelId} is ambiguous ({Reason})")]
    private partial void LogAmbiguous(string outboxId, OutboundKind kind, string channelId, string reason);
```
New `Outbound/OutboxSweeper.cs`:
```csharp
using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Extensions.Hosting;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>
/// Periodic outbox maintenance (spec A3): the first tick that can reach storage runs restart recovery, later
/// ticks retry, expire and time out rows. Inline dispatch does all normal sends; this only cleans up.
/// </summary>
internal sealed partial class OutboxSweeper : BackgroundService
{
    private readonly Outbox outbox;
    private readonly Func<OutboxOptions> options;
    private readonly TimeProvider time;
    private readonly ILogger<OutboxSweeper> logger;
    private readonly IStorageState? storage;

    public OutboxSweeper(Outbox outbox, Func<OutboxOptions> options, TimeProvider time, ILogger<OutboxSweeper> logger, IStorageState? storage = null)
    {
        this.outbox = outbox;
        this.options = options;
        this.time = time;
        this.logger = logger;
        this.storage = storage;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var recovered = false;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, this.options().SweepIntervalSeconds)), this.time);
        do
        {
            if (!this.options().Enabled || this.storage is { CanServeWithoutWaiting: false })
            {
                continue;
            }

            try
            {
                if (!recovered)
                {
                    await this.outbox.RecoverAsync(stoppingToken).ConfigureAwait(false);
                    recovered = true;
                }
                else
                {
                    await this.outbox.SweepAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                this.LogSweepFailed(ex.Message);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "outbox sweep failed: {Error}")]
    private partial void LogSweepFailed(string error);
}
```
(`OutboxSweeper` is not unit-tested: it is a loop around the tested `RecoverAsync`/`SweepAsync`.)

Run `--filter "FullyQualifiedName~OutboxSweepTests|FullyQualifiedName~Outbound.OutboxTests"` → passes.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Outbox.cs src/Cortex.Contained.Agent.Host/Outbound/OutboxSweeper.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxSweepTests.cs
git commit -m "feat(outbox): sweeper retries, expires and recovers in-flight rows as ambiguous" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task A9 — `TurnResponseDelivery` sends through `IOutbox`

**Files:** new `src/Cortex.Contained.Agent.Host/Agent/TurnDeliveryTarget.cs`; rewrite
`src/Cortex.Contained.Agent.Host/Agent/TurnResponseDelivery.cs`; tests `Agent/TurnResponseDeliveryTests.cs` (add),
`Events/ReplySendEventTests.cs` (edit).

**Step 1 — failing tests.** In `ReplySendEventTests` replace `DeliverFinalResponseAsync_TransportFails_RecordsUnknownAndRethrows` with:
```csharp
    [Fact]
    public async Task DeliverFinalResponseAsync_TransportFails_RecordsUnknownAndReturnsAmbiguous()
    {
        this.client.OnResponseComplete(Arg.Any<ResponseCompleteMessage>()).ThrowsAsync(new IOException("socket closed"));

        var result = await this.delivery.DeliverFinalResponseAsync(new AgentSession("chan-1"), "hello", null, null, 1, "m1", CancellationToken.None);

        Assert.Equal(Cortex.Contained.Agent.Host.Outbound.OutboxState.Ambiguous, result.State);
        Assert.Equal([EventTypes.DeliveryAttempted, EventTypes.DeliveryUnknown], (await this.DeliveryEventsAsync()).Select(e => e.Type));
    }
```
Append to `TurnResponseDeliveryTests` (add `using Cortex.Contained.Agent.Host.Events;`, `using Cortex.Contained.Agent.Host.Outbound;`,
`using Cortex.Contained.Agent.Host.Tests.Outbound;`):
```csharp
    private static TurnResponseDelivery Durable(OutboxHarness h, bool proactive = false, bool isVoice = false) =>
        new(Substitute.For<IAgentHubClient>(), h.Store, h.Outbox, new TurnDeliveryTarget("reply-conv", "chan-1", "corr-1", proactive, isVoice), NullLogger.Instance);

    [Fact]
    public async Task DeliverFinalResponse_Durable_OneReplyPerCorrelation()
    {
        await using var h = new OutboxHarness();
        var delivery = Durable(h);

        var first = await delivery.DeliverFinalResponseAsync(new AgentSession("conv-x"), "answer", null, null, 3, "m1", CancellationToken.None);
        var second = await delivery.DeliverFinalResponseAsync(new AgentSession("conv-x"), "answer again", null, null, 4, "m2", CancellationToken.None);

        Assert.Equal(OutboundKind.Reply, Assert.Single(h.Transport.Sent).Kind);
        Assert.True(second.Replayed);
        Assert.Equal("reply:corr-1", (await h.Store.GetOutboxAsync(first.OutboxId!, CancellationToken.None))!.IdempotencyKey);
        Assert.Equal(3, h.Transport.Sent[0].Extra.SequenceNumber);
    }

    [Fact]
    public async Task DeliverPreToolText_Durable_SegmentsAreNumberedAndExposeLastSegment()
    {
        await using var h = new OutboxHarness();
        var delivery = Durable(h);

        await delivery.DeliverPreToolTextAsync("one", CancellationToken.None);
        var rowId = await delivery.DeliverPreToolTextAsync("two", CancellationToken.None);

        Assert.NotNull(await h.Store.GetOutboxByKeyAsync("segment:corr-1:0", CancellationToken.None));
        Assert.NotNull(await h.Store.GetOutboxByKeyAsync("segment:corr-1:1", CancellationToken.None));
        Assert.Equal(rowId, delivery.LastSegment!.MessageRowId);
        Assert.All(h.Transport.Sent, e => Assert.True(e.Extra.IsThinking));
    }

    [Fact]
    public async Task PersistLlmError_Durable_NoticeViaOnErrorStoredAsSystem()
    {
        await using var h = new OutboxHarness();
        var delivery = Durable(h);

        var result = await delivery.PersistLlmErrorAsync("HTTP 400: raw", CancellationToken.None);

        var envelope = Assert.Single(h.Transport.Sent);
        Assert.Equal(OutboundKind.Notice, envelope.Kind);
        Assert.Equal(ErrorCodes.LlmError, envelope.Extra.ErrorCode);
        Assert.Equal("HTTP 400: raw", envelope.ErrorDetail);
        var stored = await h.MessageAsync("chan-1", result.MessageRowId!.Value);
        Assert.Equal(MessageCategory.System, stored.Category);
        Assert.StartsWith("LLM Error: ", stored.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("raw", (await h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!.ExtraJson ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeliverFinalResponse_DurableProactiveMode_TaskRecordKeyedByRun()
    {
        await using var h = new OutboxHarness();
        var delivery = Durable(h, proactive: true);

        using (RunScope.Begin(new RunProvenance("run_t1", AuthorKinds.ScheduledTask, "t1", "scheduled", null)))
        {
            await delivery.DeliverFinalResponseAsync(new AgentSession("scheduled-t1"), "report", "do it", null, 0, "m1", CancellationToken.None);
        }

        var envelope = Assert.Single(h.Transport.Sent);
        Assert.Equal(OutboundKind.TaskRecord, envelope.Kind);
        Assert.Equal("do it", envelope.Extra.InstructionText);
        Assert.NotNull(await h.Store.GetOutboxByKeyAsync("task:run_t1", CancellationToken.None));
    }
```
(`ErrorCodes` is `Cortex.Contained.Contracts.ErrorCodes` — add `using Cortex.Contained.Contracts;`.)
Run `--filter "FullyQualifiedName~TurnResponseDeliveryTests|FullyQualifiedName~ReplySendEventTests"` → compile errors.

**Step 2 — implement.** `Agent/TurnDeliveryTarget.cs`:
```csharp
using Cortex.Contained.Agent.Host.Outbound;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>Where one turn's output goes and how its sends are keyed.</summary>
/// <param name="ReplyConversationId">Bridge routing id for the turn's sends.</param>
/// <param name="ChannelId">Channel the turn's rows are stored under.</param>
/// <param name="CorrelationId">The turn's correlation id; reply/segment/notice keys derive from it.</param>
/// <param name="UseProactiveDelivery">Scheduled task / timer: the final text is a task record, never a reply.</param>
/// <param name="IsVoice">Voice turn: voice expiry, never retried.</param>
/// <param name="FinalKind"><see cref="OutboundKind.Reply"/> or <see cref="OutboundKind.Followup"/>.</param>
/// <param name="FollowupSourceId">Subagent task id (or correlation id) a follow-up answers.</param>
internal sealed record TurnDeliveryTarget(
    string ReplyConversationId,
    string ChannelId,
    string CorrelationId,
    bool UseProactiveDelivery,
    bool IsVoice = false,
    OutboundKind FinalKind = OutboundKind.Reply,
    string? FollowupSourceId = null);
```
Rewrite `Agent/TurnResponseDelivery.cs` (keep `StreamChunkAsync`, `NotifyToolStartedAsync`, `NotifyToolCompletedAsync`,
`RecordRoundTools`, `FlushAttributionPatchesAsync`, `ChooseAssistantContent` and `LogResponseComplete` exactly as today;
everything else below replaces the old members; update the class summary to say sends go through `IOutbox`):
```csharp
using System.Globalization;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Agent.Host.Agent;

internal sealed partial class TurnResponseDelivery
{
    private readonly IAgentHubClient client;
    private readonly IMessageStore messageStore;
    private readonly IOutbox outbox;
    private readonly TurnDeliveryTarget target;
    private readonly ILogger logger;
    private readonly ToolCallAttributor attributor = new();
    private int segmentCount;

    public TurnResponseDelivery(IAgentHubClient client, IMessageStore messageStore, IOutbox outbox, TurnDeliveryTarget target, ILogger logger)
    {
        this.client = client;
        this.messageStore = messageStore;
        this.outbox = outbox;
        this.target = target;
        this.logger = logger;
    }

    /// <summary>
    /// Convenience overload (tests and legacy callers): sends go through a <see cref="PassthroughOutbox"/> over
    /// <paramref name="client"/>, i.e. today's send-then-persist behaviour.
    /// </summary>
    public TurnResponseDelivery(
        IAgentHubClient client,
        IMessageStore messageStore,
        string replyConversationId,
        string channelId,
        string correlationId,
        bool useProactiveDelivery,
        ILogger logger,
        Events.DeliveryRecorder? deliveries = null)
        : this(
            client,
            messageStore,
            new PassthroughOutbox(new BridgeOutboundTransport(() => client, static () => false, static () => new OutboxOptions(), TimeProvider.System), messageStore, TimeProvider.System, deliveries),
            new TurnDeliveryTarget(replyConversationId, channelId, correlationId, useProactiveDelivery),
            logger)
    {
    }

    /// <summary>Outcome of the last pre-tool segment send, if any.</summary>
    public OutboxResult? LastSegment { get; private set; }

    /// <summary>Outcome of the last notice send (LLM error, doom loop, fallback), if any.</summary>
    public OutboxResult? LastNotice { get; private set; }

    // StreamChunkAsync: unchanged, but read this.target.UseProactiveDelivery / ReplyConversationId / CorrelationId.

    /// <summary>Sends the clean LLM-error line as a <c>notice</c> via <c>OnError</c>; stores <c>"LLM Error: …"</c> as System.</summary>
    public async Task<OutboxResult> PersistLlmErrorAsync(string errorMessage, CancellationToken cancellationToken)
    {
        // The raw message may carry a full HTML error page; it rides along in memory only (OnError.Detail).
        var userMessage = Llm.LlmErrorPresenter.ToUserMessage(errorMessage);
        this.LastNotice = await this.outbox.SendAsync(
            this.Notice(userMessage, "LLM Error: " + userMessage, MessageCategory.System) with
            {
                Hints = new OutboundHints { ErrorCode = ErrorCodes.LlmError, ErrorDetail = errorMessage, IsVoice = this.target.IsVoice },
            },
            cancellationToken).ConfigureAwait(false);
        return this.LastNotice;
    }

    /// <summary>
    /// Sends a pre-tool text segment (<c>segment:{corr}:{n}</c>) and returns its payload row id. Scheduled-task
    /// (proactive) turns never deliver it — they persist it as Internal only.
    /// </summary>
    public async Task<long?> DeliverPreToolTextAsync(string? assistantContent, CancellationToken cancellationToken)
    {
        if (assistantContent is not { Length: > 0 })
        {
            return null;
        }

        if (this.target.UseProactiveDelivery)
        {
            return await this.messageStore.SaveMessageAsync(
                userId: "assistant",
                channelId: this.target.ChannelId,
                role: "assistant",
                content: assistantContent,
                timestamp: DateTimeOffset.UtcNow,
                messageId: Guid.NewGuid().ToString("N"),
                category: MessageCategory.Internal,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var index = this.segmentCount++;
        this.LastSegment = await this.outbox.SendAsync(
            new OutboundRequest
            {
                Kind = OutboundKind.Segment,
                ChannelId = this.target.ChannelId,
                ConversationId = this.target.ReplyConversationId,
                IdempotencyKey = string.Create(CultureInfo.InvariantCulture, $"segment:{this.target.CorrelationId}:{index}"),
                Text = assistantContent,
                CorrelationId = this.target.CorrelationId,
                Hints = new OutboundHints { IsThinking = true, IsVoice = this.target.IsVoice },
            },
            cancellationToken).ConfigureAwait(false);
        return this.LastSegment.MessageRowId;
    }

    /// <summary>Sends the doom-loop message as the turn's <c>notice</c>.</summary>
    public Task DeliverDoomLoopAsync(string doomMessage, CancellationToken cancellationToken)
        => this.DeliverNoticeAsync(doomMessage, cancellationToken);

    /// <summary>Sends <paramref name="text"/> as the turn's <c>notice:{corr}</c> (stored Normal).</summary>
    public async Task<OutboxResult> DeliverNoticeAsync(string text, CancellationToken cancellationToken)
    {
        this.LastNotice = await this.outbox.SendAsync(this.Notice(text, persistText: null, MessageCategory.Normal), cancellationToken).ConfigureAwait(false);
        return this.LastNotice;
    }

    /// <summary>
    /// Sends the turn's final text: a <c>task_record</c> for proactive turns, otherwise the turn's single
    /// <c>reply:{corr}</c> (or <c>followup:{source}</c>). Then records the payload row id on the session,
    /// reconciles a barge-in that landed during the send, and attributes tools to the row.
    /// </summary>
    public async Task<OutboxResult> DeliverFinalResponseAsync(
        AgentSession session,
        string responseText,
        string? instructionText,
        LlmTokenUsage? usage,
        int sequenceNumber,
        string messageId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var interruptedBeforeSave = session.InterruptedPlayedText;
        var result = await this.outbox.SendAsync(
            this.target.UseProactiveDelivery
                ? this.TaskRecord(responseText, instructionText, messageId)
                : this.Final(session, responseText, usage, sequenceNumber, messageId, interruptedBeforeSave is not null),
            cancellationToken).ConfigureAwait(false);

        this.LogResponseComplete(session.ConversationId, messageId, responseText.Length,
            usage?.PromptTokens ?? 0, usage?.CompletionTokens ?? 0, usage?.TotalTokens ?? 0);

        if (result.MessageRowId is not { } finalRecordId)
        {
            return result;
        }

        session.SetLastAssistantRecordId(finalRecordId);

        // An interrupt's MarkInterrupted can land while the row is written/sent (it ran on the hub thread and
        // saw recordId == 0). CancellationToken.None: the generation token is cancelled by the barge-in, but
        // this fix-up must run or the interrupted turn keeps the full text.
        var interruptedDuringSave = session.InterruptedPlayedText;
        if (interruptedBeforeSave is null && interruptedDuringSave is not null)
        {
            await this.messageStore.UpdateContentAsync(finalRecordId, interruptedDuringSave, CancellationToken.None).ConfigureAwait(false);
        }

        if (interruptedBeforeSave is not null || interruptedDuringSave is not null)
        {
            session.ClearInterruption();
        }

        this.attributor.RecordResponseTools(finalRecordId, []);
        foreach (var patch in this.attributor.DrainPatches())
        {
            var json = ToolCallSummary.SerializeJson(patch.Entries);
            await this.messageStore.UpdateToolCallsAsync(patch.MessageId, json, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    private OutboundRequest TaskRecord(string responseText, string? instructionText, string messageId) => new()
    {
        Kind = OutboundKind.TaskRecord,
        ChannelId = this.target.ChannelId,
        ConversationId = this.target.ReplyConversationId,
        IdempotencyKey = "task:" + (Events.RunScope.Current?.RunId ?? messageId),
        Text = responseText,
        CorrelationId = this.target.CorrelationId,
        Category = MessageCategory.Internal,
        MessageId = messageId,
        Hints = new OutboundHints { InstructionText = instructionText ?? string.Empty },
    };

    private OutboundRequest Final(AgentSession session, string responseText, LlmTokenUsage? usage, int sequenceNumber, string messageId, bool interrupted) => new()
    {
        Kind = this.target.FinalKind,
        ChannelId = this.target.ChannelId,
        ConversationId = this.target.ReplyConversationId,
        IdempotencyKey = this.target.FinalKind == OutboundKind.Followup
            ? "followup:" + (this.target.FollowupSourceId ?? this.target.CorrelationId)
            : "reply:" + this.target.CorrelationId,
        Text = responseText,
        PersistText = ChooseAssistantContent(session, responseText),
        CorrelationId = this.target.CorrelationId,
        MessageId = messageId,
        Hints = new OutboundHints
        {
            Usage = usage is null ? null : new TokenUsage { PromptTokens = usage.PromptTokens, CompletionTokens = usage.CompletionTokens, TotalTokens = usage.TotalTokens },
            SequenceNumber = sequenceNumber,
            IsVoice = this.target.IsVoice,
            Interrupted = interrupted,
        },
    };

    private OutboundRequest Notice(string text, string? persistText, MessageCategory category) => new()
    {
        Kind = OutboundKind.Notice,
        ChannelId = this.target.ChannelId,
        ConversationId = this.target.ReplyConversationId,
        IdempotencyKey = "notice:" + this.target.CorrelationId,
        Text = text,
        PersistText = persistText,
        CorrelationId = this.target.CorrelationId,
        Category = category,
        Hints = new OutboundHints { IsVoice = this.target.IsVoice },
    };
}
```
Delete the old `DoomLoopSequenceNumber` constant, the `replyConversationId`/`channelId`/`correlationId`/
`useProactiveDelivery`/`deliveries` fields, `PersistedAssistantCategory` and `SendReplyAsync`.
`StreamChunkAsync`/`NotifyTool*` keep their bodies, reading `this.target.ReplyConversationId`,
`this.target.CorrelationId`, `this.target.UseProactiveDelivery`.

Run the filter → all pass, including every pre-existing `TurnResponseDeliveryTests` test (they use the
convenience constructor: passthrough over the substitute client).

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Agent/TurnDeliveryTarget.cs src/Cortex.Contained.Agent.Host/Agent/TurnResponseDelivery.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/TurnResponseDeliveryTests.cs tests/Cortex.Contained.Agent.Host.Tests/Events/ReplySendEventTests.cs
git commit -m "feat(outbox): turn replies, segments, notices and task records go through IOutbox" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task A10 — wire the outbox into `AgentRuntime` and DI

**Files:** `src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs`, `src/Cortex.Contained.Agent.Host/Program.cs`;
test `tests/Cortex.Contained.Agent.Host.Tests/Outbound/AgentRuntimeOutboxTests.cs`.

**Step 1 — failing test:**
```csharp
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

/// <summary>A directed turn's reply is an outbox row whose payload is stored before the Bridge call.</summary>
public sealed class AgentRuntimeOutboxTests : IAsyncLifetime
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"runtime-outbox-{Guid.NewGuid():N}");
    private readonly MessageStore store;
    private readonly IAgentHubClient client = Substitute.For<IAgentHubClient>();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly AgentRuntime runtime;

    public AgentRuntimeOutboxTests()
    {
        this.store = new MessageStore(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance);
        var sessionConfig = new SessionConfig();
        var sessions = new AgentSessionStore(sessionConfig, new MemorySettingsStore(), NullLogger<AgentSessionStore>.Instance);
        var activeChannels = new ActiveChannelStore();
        var hubContext = Substitute.For<IHubContext<AgentHub, IAgentHubClient>>();
        var hubClients = Substitute.For<IHubClients<IAgentHubClient>>();
        hubContext.Clients.Returns(hubClients);
        hubClients.Client(Arg.Any<string>()).Returns(this.client);
        var accessor = new BridgeClientAccessor(hubContext);
        accessor.SetConnectionId("conn");
        var recorder = new DeliveryRecorder(this.store, TimeProvider.System, NullLogger<DeliveryRecorder>.Instance);
        var transport = new BridgeOutboundTransport(() => accessor.Client, static () => false, static () => new OutboxOptions(), TimeProvider.System);
        var outbox = new Outbox(this.store, this.store, transport, static () => new OutboxOptions(), TimeProvider.System, NullLogger<Outbox>.Instance, recorder);
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());
        this.runtime = new AgentRuntime(
            sessions, this.llm, new ToolRegistry([], activeChannels, NullLogger<ToolRegistry>.Instance), sessionConfig,
            new AgentMessageChannel(), accessor, activeChannels, Substitute.For<IHttpClientFactory>(), Path.GetTempPath(), this.dir,
            NullLogger<AgentRuntime>.Instance, new ModelProvider(), imageAging,
            messageStore: this.store, deliveries: recorder, outbox: outbox);
    }

    public Task InitializeAsync() => this.runtime.StartProcessingAsync(CancellationToken.None);

    public async Task DisposeAsync()
    {
        await this.runtime.StopProcessingAsync(CancellationToken.None);
        await this.store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public async Task DirectedMessage_ReplyIsOutboxRow_PayloadStoredBeforeBridgeCall()
    {
        var storedBeforeSend = false;
        var replied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this.client.OnResponseComplete(Arg.Any<ResponseCompleteMessage>()).Returns(async _ =>
        {
            storedBeforeSend = (await this.store.GetMessagesAsync("webchat-default")).Any(m => m.Content == "the answer");
            replied.TrySetResult();
        });
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>()).Returns(Answer("the answer"));

        await this.runtime.HandleMessageAsync(new HubInboundMessage
        {
            ConversationId = "webchat-default",
            ChannelId = "webchat-default",
            SenderIdHash = "h",
            Text = "question",
            Timestamp = DateTimeOffset.UtcNow,
            CorrelationId = "corr-a10",
        }, CancellationToken.None);
        await replied.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(storedBeforeSend);
        var row = await this.store.GetOutboxByKeyAsync("reply:corr-a10", CancellationToken.None);
        Assert.Equal(OutboundKind.Reply, row!.Kind);
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Answer(string text)
    {
        await Task.CompletedTask;
        yield return new LlmStreamChunk { ContentDelta = text, IsComplete = true, FinishReason = "stop" };
    }
}
```
(The `GetOutboxByKeyAsync` read may race the row's final state update; the test only asserts kind/existence.)
Run `--filter "FullyQualifiedName~AgentRuntimeOutboxTests"` → compile error (`outbox:` parameter).

**Step 2 — implement `AgentRuntime.cs`.**
1. Add `using Cortex.Contained.Agent.Host.Outbound;`.
2. Field (next to `deliveries`): `private readonly IOutbox outbox;`
3. Constructor: append the parameter `IOutbox? outbox = null` after `Context.Digest.IConversationDigestStore? digests = null`.
   Right after `this.messageStore = messageStore ?? Storage.NullMessageStore.Instance;` add:
```csharp
        // No durable outbox wired (tests, minimal hosts): today's send-then-persist behaviour.
        this.outbox = outbox ?? new PassthroughOutbox(
            new BridgeOutboundTransport(() => bridgeClientAccessor.Client, static () => false, static () => new OutboxOptions(), TimeProvider.System),
            this.messageStore,
            TimeProvider.System,
            deliveries);
```
4. `GenerateResponseAsync`: replace the `new TurnResponseDelivery(...)` statement with
```csharp
        var delivery = new TurnResponseDelivery(
            client, this.messageStore, this.outbox,
            new TurnDeliveryTarget(replyConversationId, channelId, correlationId, useProactiveDelivery, isVoice),
            this.logger);
```
5. Final-response branch: replace
```csharp
            await delivery.DeliverFinalResponseAsync(
                session, responseText, instructionText, streamed.Usage, streamed.SequenceNumber, messageId, cancellationToken).ConfigureAwait(false);

            // The final response is delivered — confirm every subagent completion
            // notification this turn consumed so none is ever re-announced.
            this.ConfirmSubagentNotificationsDelivered(consumedSubagentTaskIds);
```
with
```csharp
            var finalResult = await delivery.DeliverFinalResponseAsync(
                session, responseText, instructionText, streamed.Usage, streamed.SequenceNumber, messageId, cancellationToken).ConfigureAwait(false);

            // Confirm consumed subagent completions unless the send definitely or possibly failed (then the
            // caller's finally releases them for redelivery, as before the outbox).
            if (finalResult.State is not (OutboxState.Ambiguous or OutboxState.Failed))
            {
                this.ConfirmSubagentNotificationsDelivered(consumedSubagentTaskIds);
            }
```
6. `ProcessClaimedMessageAsync` generic `catch (Exception ex)`: replace the body inside `if (client is not null) { … }`
   (the `OnError` call and the `SaveMessageAsync`) with:
```csharp
                    await this.outbox.SendAsync(
                        new OutboundRequest
                        {
                            Kind = OutboundKind.Notice,
                            ChannelId = message.ChannelId,
                            ConversationId = message.ConversationId,
                            IdempotencyKey = "notice:" + message.CorrelationId,
                            Text = ex.Message,
                            PersistText = $"Error: {ex.Message}",
                            CorrelationId = message.CorrelationId,
                            Category = Contracts.Hub.MessageCategory.System,
                            Hints = new OutboundHints { ErrorCode = ErrorCodes.InternalError, IsVoice = message.IsVoice },
                        },
                        cancellationToken).ConfigureAwait(false);
```
**Program.cs.** After `builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.DeliveryRecorder>();` add:
```csharp
// --- Outbound gateway (docs/superpowers/specs/2026-11-29-outbox-reply-rule-design.md) ---
builder.Services.Configure<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>(
    builder.Configuration.GetSection(Cortex.Contained.Agent.Host.Outbound.OutboxOptions.SectionName));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.IOutboxStore>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.IOutboundTransport>(sp =>
{
    var accessor = sp.GetRequiredService<BridgeClientAccessor>();
    var outboxOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>();
    return new Cortex.Contained.Agent.Host.Outbound.BridgeOutboundTransport(
        () => accessor.Client, static () => false, () => outboxOptions.CurrentValue, sp.GetRequiredService<TimeProvider>());
});
builder.Services.AddSingleton(sp =>
{
    var outboxOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>();
    return new Cortex.Contained.Agent.Host.Outbound.Outbox(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutboxStore>(),
        sp.GetRequiredService<MessageStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutboundTransport>(),
        () => outboxOptions.CurrentValue,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Outbox>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.DeliveryRecorder>());
});
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.IOutbox>(sp => sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Outbox>());
builder.Services.AddHostedService(sp =>
{
    var outboxOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>();
    return new Cortex.Contained.Agent.Host.Outbound.OutboxSweeper(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Outbox>(),
        () => outboxOptions.CurrentValue,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.OutboxSweeper>>(),
        sp.GetRequiredService<IStorageState>());
});
```
and in the `new AgentRuntime(...)` registration append `outbox: sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutbox>()`
after `digests: …` (add a comma after the `digests` argument).

Run `--filter "FullyQualifiedName~AgentRuntimeOutboxTests"` → passes. Then the runtime regression set:
`dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~AgentRuntime"` → all pass
(existing runtime tests use the passthrough default).

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs src/Cortex.Contained.Agent.Host/Program.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/AgentRuntimeOutboxTests.cs
git commit -m "feat(outbox): runtime sends through the durable outbox; sweeper hosted" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task A11 — Part A docs and related-tests run

**Files:** `docs/event-log.md`, `docs/architecture.md`, `docs/channel-delivery-design.md`, `CLAUDE.md` (reference docs list).

1. `docs/event-log.md` — new section `## Outbound gateway (outbox)` after `## Delivery reports`:
   the `Outbox` table (columns incl. `AckMode`), kinds and idempotency keys (D11), states and transitions, the
   inline-first dispatch, sweeper duties (retry/backoff, expiry → `failed` + `delivery_suppressed{reason:expired}`,
   restart → `ambiguous` + `delivery_unknown{reason:restart}`, prune after `retentionDays`), event payload additions
   (`outboxId`, `kind`, `attempt`, `ackMode`, `interrupted`, `reason`) and per-attempt idempotency keys
   `{outboxId}:{type}:{attempt}`, `MessageCategory.Undelivered`, erasure deleting outbox rows, `task_record` rows
   recording no delivery events (D9), passthrough mode (D8), and the `Agent:Outbox` settings table (spec C2 defaults).
2. `docs/architecture.md` — in the Agent Host subsystem table add `Outbox` ("durable outbound gateway: one row per
   send in messages.db, inline dispatch, sweeper") and mention it in the message/response data-flow paragraph.
3. `docs/channel-delivery-design.md` — decision-log entry dated 2026-11-29: "All outbound sends go through the
   outbox (spec `2026-11-29-outbox-reply-rule-design.md`); `send_message` keeps its required `channel` argument."
4. `CLAUDE.md` reference docs: no new doc file, nothing to add.

Run the Part A related tests:
```powershell
dotnet build cortex-contained.sln
dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~Outbound|FullyQualifiedName~MessageStore|FullyQualifiedName~TurnResponseDelivery|FullyQualifiedName~ReplySendEvent|FullyQualifiedName~DeliveryRecorder|FullyQualifiedName~AgentRuntime|FullyQualifiedName~ProactiveMessageDispatcher|FullyQualifiedName~SendMessageTool|FullyQualifiedName~TransferSessionTool"
```
All green → commit:
```powershell
git add docs/event-log.md docs/architecture.md docs/channel-delivery-design.md
git commit -m "docs(outbox): outbound gateway in event log and architecture docs" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

# Part B — proactive kinds through the outbox, dedup / caps / breaker

## Task B1 — `ToolExecutionContext.ToolCallId` / `ToolRound`

**Files:** `src/Cortex.Contained.Agent.Host/Tools/IAgentTool.cs`, `src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs`;
test `tests/Cortex.Contained.Agent.Host.Tests/Agent/AgentRuntimeToolContextTests.cs`.

**Step 1 — failing test:**
```csharp
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

/// <summary>Each tool call sees its own call id and round (idempotency keys for proactive sends).</summary>
public sealed class AgentRuntimeToolContextTests : IAsyncLifetime
{
    private readonly IAgentHubClient caller = Substitute.For<IAgentHubClient>();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly IAgentTool probe = Substitute.For<IAgentTool>();
    private readonly AgentRuntime runtime;

    public AgentRuntimeToolContextTests()
    {
        this.probe.Name.Returns("probe");
        this.probe.Description.Returns("probe");
        this.probe.ParametersSchema.Returns("""{"type":"object","properties":{}}""");
        this.probe.ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>()).Returns(AgentToolResult.Ok("ok"));
        var sessionConfig = new SessionConfig();
        var sessions = new AgentSessionStore(sessionConfig, new MemorySettingsStore(), NullLogger<AgentSessionStore>.Instance);
        var activeChannels = new ActiveChannelStore();
        var hubContext = Substitute.For<IHubContext<AgentHub, IAgentHubClient>>();
        var hubClients = Substitute.For<IHubClients<IAgentHubClient>>();
        hubContext.Clients.Returns(hubClients);
        hubClients.Client(Arg.Any<string>()).Returns(this.caller);
        var accessor = new BridgeClientAccessor(hubContext);
        accessor.SetConnectionId("conn");
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());
        this.runtime = new AgentRuntime(
            sessions, this.llm, new ToolRegistry([this.probe], activeChannels, NullLogger<ToolRegistry>.Instance), sessionConfig,
            new AgentMessageChannel(), accessor, activeChannels, Substitute.For<IHttpClientFactory>(), Path.GetTempPath(), Path.GetTempPath(),
            NullLogger<AgentRuntime>.Instance, new ModelProvider(), imageAging);
    }

    public Task InitializeAsync() => this.runtime.StartProcessingAsync(CancellationToken.None);

    public Task DisposeAsync() => this.runtime.StopProcessingAsync(CancellationToken.None);

    [Fact]
    public async Task ToolCall_ContextCarriesCallIdAndRound()
    {
        var calls = 0;
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>()).Returns(_ => ++calls == 1
            ? Stream(
                new LlmStreamChunk { ToolCallDeltas = [new LlmToolCallDelta { Index = 0, Id = "call_x", Name = "probe", ArgumentsDelta = "{}" }] },
                new LlmStreamChunk { IsComplete = true, FinishReason = "tool_calls" })
            : Stream(new LlmStreamChunk { ContentDelta = "done", IsComplete = true, FinishReason = "stop" }));

        await this.runtime.HandleMessageAsync(new HubInboundMessage { ConversationId = "c-ctx", ChannelId = "webchat-default", SenderIdHash = "h", Text = "go", Timestamp = DateTimeOffset.UtcNow }, CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && !this.caller.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IAgentHubClient.OnResponseComplete)))
        {
            await Task.Delay(25);
        }

        await this.probe.Received(1).ExecuteAsync("{}", Arg.Is<ToolExecutionContext>(c => c.ToolCallId == "call_x" && c.ToolRound == 0), Arg.Any<CancellationToken>());
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Stream(params LlmStreamChunk[] chunks)
    {
        await Task.CompletedTask;
        foreach (var chunk in chunks)
        {
            yield return chunk;
        }
    }
}
```
Run `--filter "FullyQualifiedName~AgentRuntimeToolContextTests"` → compile error.

**Step 2 — implement.** `IAgentTool.cs`, in `ToolExecutionContext` after `CorrelationId`:
```csharp
    /// <summary>
    /// Id of the tool call being executed, stamped per call by the runtime; null outside a tool loop.
    /// Proactive sends derive their idempotency key from it (with <see cref="ToolRound"/>).
    /// </summary>
    public string? ToolCallId { get; init; }

    /// <summary>0-based tool round of <see cref="ToolCallId"/> (fallback ids like <c>call_0</c> repeat across rounds).</summary>
    public int ToolRound { get; init; }
```
`AgentRuntime.ExecuteToolRoundAsync`: replace
`var result = await this.toolRegistry.ExecuteAsync(toolCall, turnContext, cancellationToken).ConfigureAwait(false);` with
```csharp
            // A per-call copy: ProactiveMessages (and later Reply) are shared references, so collection still works.
            var callContext = turnContext with { ToolCallId = toolCall.Id, ToolRound = round };
            var result = await this.toolRegistry.ExecuteAsync(toolCall, callContext, cancellationToken).ConfigureAwait(false);
```
Run the filter → passes.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Tools/IAgentTool.cs src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/AgentRuntimeToolContextTests.cs
git commit -m "feat(outbox): tools see their call id and round" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task B2 — content hash, dedup scope, circuit breaker, `OutboundPolicy`

**Files (new):** `src/Cortex.Contained.Agent.Host/Outbound/OutboundContent.cs`, `ChannelCircuitBreaker.cs`, `OutboundPolicy.cs`;
test `tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboundPolicyTests.cs`.

**Step 1 — failing tests:**
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Tests.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class OutboundPolicyTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private ChannelCircuitBreaker Breaker(int threshold = 5) =>
        new(() => new OutboxBreakerOptions { FailureThreshold = threshold, OpenSeconds = 120, MaxOpenSeconds = 1800 }, this.h.Time);

    private OutboundPolicy Policy(OutboxOptions? options = null) =>
        new(this.h.Store, this.Breaker(), () => options ?? new OutboxOptions(), this.h.Time);

    private OutboxRow Candidate(string text = "ping", string scope = "conversation", string? runId = null) =>
        MessageStoreOutboxTests.Row("new", OutboundKind.Proactive, "discord-dm", OutboxState.Pending, this.h.Time.GetUtcNow(), runId, OutboundContent.Hash("discord-dm", text), scope);

    private Task SeedAsync(string key, string text = "ping", string scope = "conversation", string? runId = null, OutboxState state = OutboxState.Delivered, string channel = "discord-dm") =>
        this.h.Store.InsertOutboxAsync(MessageStoreOutboxTests.Row(key, OutboundKind.Proactive, channel, state, this.h.Time.GetUtcNow(), runId, OutboundContent.Hash(channel, text), scope), null, CancellationToken.None);

    [Fact]
    public void Hash_NormalizesWhitespaceAndCase_ButNotChannel()
    {
        Assert.Equal(OutboundContent.Hash("c", "Hello   World "), OutboundContent.Hash("c", "hello world"));
        Assert.NotEqual(OutboundContent.Hash("c", "hello"), OutboundContent.Hash("d", "hello"));
    }

    [Fact]
    public void ScopeFor_TimerAndScheduledRunsGetFiringScope()
    {
        Assert.Equal("firing:run_t", OutboundContent.ScopeFor(new RunProvenance("run_t", AuthorKinds.Timer, null, "c", null)));
        Assert.Equal("firing:run_s", OutboundContent.ScopeFor(new RunProvenance("run_s", AuthorKinds.ScheduledTask, "t", "c", null)));
        Assert.Equal(OutboundContent.ConversationScope, OutboundContent.ScopeFor(new RunProvenance("run_m", AuthorKinds.Main, null, "c", null)));
        Assert.Equal(OutboundContent.ConversationScope, OutboundContent.ScopeFor(null));
    }

    [Fact]
    public async Task Evaluate_DuplicateInWindow_RejectedAsDedup_OutsideWindowAllowed()
    {
        await this.SeedAsync("old");

        var verdict = await this.Policy().EvaluateAsync(this.Candidate(), CancellationToken.None);
        Assert.Equal(SuppressReasons.Dedup, verdict.Reason);
        Assert.StartsWith("Duplicate of a message sent", verdict.Message, StringComparison.Ordinal);

        this.h.Time.Advance(TimeSpan.FromMinutes(11));
        Assert.True((await this.Policy().EvaluateAsync(this.Candidate(), CancellationToken.None)).Allowed);
    }

    [Fact]
    public async Task Evaluate_FiringScope_AllowsRepeatedCueAcrossFirings()
    {
        await this.SeedAsync("cue1", "rest over", "firing:run_1");

        Assert.True((await this.Policy().EvaluateAsync(this.Candidate("rest over", "firing:run_2"), CancellationToken.None)).Allowed);
    }

    [Fact]
    public async Task Evaluate_PerRunCap()
    {
        for (var i = 0; i < 3; i++)
        {
            await this.SeedAsync($"r{i}", $"text {i}", runId: "run_a");
        }

        var verdict = await this.Policy().EvaluateAsync(this.Candidate("fresh", runId: "run_a"), CancellationToken.None);
        Assert.Equal(SuppressReasons.Rate, verdict.Reason);
        Assert.Contains("per run", verdict.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Evaluate_PerChannelAndGlobalHourlyCaps()
    {
        var options = new OutboxOptions { ProactivePerRun = 100, ProactivePerChannelPerHour = 2, ProactiveGlobalPerHour = 3 };
        await this.SeedAsync("a", "a");
        await this.SeedAsync("b", "b");

        Assert.Contains("to discord-dm", (await this.Policy(options).EvaluateAsync(this.Candidate("c"), CancellationToken.None)).Message, StringComparison.Ordinal);

        await this.SeedAsync("v", "v", channel: "voice-default");
        var other = this.Candidate("d") with { ChannelId = "webchat-default", ContentHash = OutboundContent.Hash("webchat-default", "d") };
        Assert.Contains("per hour; not sent", (await this.Policy(options).EvaluateAsync(other, CancellationToken.None)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Breaker_OpensAtThreshold_HalfOpenAllowsOneProbe_FailedProbeDoublesCooldown()
    {
        var breaker = this.Breaker(threshold: 5);
        for (var i = 0; i < 5; i++)
        {
            Assert.True(breaker.TryAcquire("d").Allowed);
            breaker.RecordFailure("d");
        }

        var blocked = breaker.TryAcquire("d");
        Assert.False(blocked.Allowed);
        Assert.Equal(this.h.Time.GetUtcNow().AddSeconds(120), blocked.OpenUntil);

        this.h.Time.Advance(TimeSpan.FromSeconds(120));
        Assert.True(breaker.TryAcquire("d").Allowed);
        Assert.False(breaker.TryAcquire("d").Allowed);
        breaker.RecordFailure("d");
        Assert.Equal(this.h.Time.GetUtcNow().AddSeconds(240), breaker.TryAcquire("d").OpenUntil);

        this.h.Time.Advance(TimeSpan.FromSeconds(240));
        Assert.True(breaker.TryAcquire("d").Allowed);
        breaker.RecordSuccess("d");
        Assert.True(breaker.TryAcquire("d").Allowed);
        Assert.True(breaker.TryAcquire("d").Allowed);
    }

    [Fact]
    public void Breaker_NeutralOutcomeReleasesProbe()
    {
        var breaker = this.Breaker(threshold: 1);
        breaker.RecordFailure("d");
        this.h.Time.Advance(TimeSpan.FromSeconds(120));
        Assert.True(breaker.TryAcquire("d").Allowed);

        breaker.RecordNeutral("d");

        Assert.True(breaker.TryAcquire("d").Allowed);
    }
}
```
Run `--filter "FullyQualifiedName~OutboundPolicyTests"` → compile error.

**Step 2 — implement.** `Outbound/OutboundContent.cs`:
```csharp
using System.Security.Cryptography;
using System.Text;
using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Content hash and dedup scope of policy-gated sends (spec A4).</summary>
public static class OutboundContent
{
    /// <summary>Scope of conversational and follow-up sends.</summary>
    public const string ConversationScope = "conversation";

    /// <summary>SHA-256 (lowercase hex) of the channel and the whitespace/case-normalized text.</summary>
    public static string Hash(string channelId, string text)
    {
        ArgumentNullException.ThrowIfNull(channelId);
        ArgumentNullException.ThrowIfNull(text);
        var normalized = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(channelId + "\u001F" + normalized)));
    }

    /// <summary>
    /// <c>firing:{runId}</c> for scheduled-task and timer runs (a repeated cue in the next firing is legitimate),
    /// otherwise <see cref="ConversationScope"/>.
    /// </summary>
    public static string ScopeFor(RunProvenance? run) =>
        run is { AuthorKind: AuthorKinds.ScheduledTask or AuthorKinds.Timer } ? "firing:" + run.RunId : ConversationScope;
}
```
`Outbound/ChannelCircuitBreaker.cs`:
```csharp
using System.Collections.Concurrent;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Result of <see cref="ChannelCircuitBreaker.TryAcquire"/>.</summary>
/// <param name="Allowed">The send may go out (closed, or the single half-open probe).</param>
/// <param name="OpenUntil">When blocked: the end of the current open period.</param>
public readonly record struct BreakerDecision(bool Allowed, DateTimeOffset? OpenUntil)
{
    /// <summary>Allowed.</summary>
    public static BreakerDecision Allow => new(true, null);
}

/// <summary>
/// Per-channel circuit breaker (spec A4), in memory by design (resets on restart). Opens after
/// <c>FailureThreshold</c> consecutive failed/ambiguous outcomes for <c>OpenSeconds</c>, then lets exactly one probe
/// through; a failed probe re-opens for twice as long (capped at <c>MaxOpenSeconds</c>), a success closes it.
/// </summary>
public sealed class ChannelCircuitBreaker
{
    private readonly Func<OutboxBreakerOptions> options;
    private readonly TimeProvider time;
    private readonly ConcurrentDictionary<string, BreakerState> states = new(StringComparer.Ordinal);

    public ChannelCircuitBreaker(Func<OutboxBreakerOptions> options, TimeProvider time)
    {
        this.options = options;
        this.time = time;
    }

    /// <summary>Asks to send one policy-gated message to <paramref name="channelId"/>.</summary>
    public BreakerDecision TryAcquire(string channelId)
    {
        var state = this.StateFor(channelId);
        lock (state)
        {
            if (state.OpenUntil is not { } until)
            {
                return BreakerDecision.Allow;
            }

            if (this.time.GetUtcNow() < until || state.ProbeInFlight)
            {
                return new BreakerDecision(false, until);
            }

            state.ProbeInFlight = true;
            return BreakerDecision.Allow;
        }
    }

    /// <summary>A send to <paramref name="channelId"/> reached the Bridge: close the breaker.</summary>
    public void RecordSuccess(string channelId)
    {
        var state = this.StateFor(channelId);
        lock (state)
        {
            state.ConsecutiveFailures = 0;
            state.OpenUntil = null;
            state.OpenFor = TimeSpan.Zero;
            state.ProbeInFlight = false;
        }
    }

    /// <summary>A send to <paramref name="channelId"/> ended failed or ambiguous.</summary>
    public void RecordFailure(string channelId)
    {
        var settings = this.options();
        var now = this.time.GetUtcNow();
        var state = this.StateFor(channelId);
        lock (state)
        {
            if (state.ProbeInFlight || (state.OpenUntil is { } until && now >= until))
            {
                var doubled = Math.Max(settings.OpenSeconds, state.OpenFor.TotalSeconds * 2);
                state.OpenFor = TimeSpan.FromSeconds(Math.Min(settings.MaxOpenSeconds, doubled));
                state.OpenUntil = now + state.OpenFor;
                state.ProbeInFlight = false;
                return;
            }

            state.ConsecutiveFailures++;
            if (state.OpenUntil is null && state.ConsecutiveFailures >= settings.FailureThreshold)
            {
                state.OpenFor = TimeSpan.FromSeconds(settings.OpenSeconds);
                state.OpenUntil = now + state.OpenFor;
            }
        }
    }

    /// <summary>A send ended neither way (still pending, expired): release the half-open probe slot.</summary>
    public void RecordNeutral(string channelId)
    {
        var state = this.StateFor(channelId);
        lock (state)
        {
            state.ProbeInFlight = false;
        }
    }

    /// <summary>Channels with an open (or half-open) breaker right now, for the state gauge.</summary>
    public IReadOnlyList<(string ChannelId, bool Open)> Snapshot()
    {
        var now = this.time.GetUtcNow();
        return this.states.Select(kv =>
        {
            lock (kv.Value)
            {
                return (kv.Key, kv.Value.OpenUntil is not null && (now < kv.Value.OpenUntil || kv.Value.ProbeInFlight));
            }
        }).ToList();
    }

    private BreakerState StateFor(string channelId) => this.states.GetOrAdd(channelId, static _ => new BreakerState());

    private sealed class BreakerState
    {
        public int ConsecutiveFailures { get; set; }

        public DateTimeOffset? OpenUntil { get; set; }

        public TimeSpan OpenFor { get; set; }

        public bool ProbeInFlight { get; set; }
    }
}
```
`Outbound/OutboundPolicy.cs`:
```csharp
using System.Globalization;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Verdict of <see cref="OutboundPolicy.EvaluateAsync"/>.</summary>
/// <param name="Allowed">The send may proceed.</param>
/// <param name="Reason">A <see cref="SuppressReasons"/> value when refused.</param>
/// <param name="Message">Agent-facing explanation when refused.</param>
public sealed record PolicyVerdict(bool Allowed, string? Reason, string? Message)
{
    /// <summary>Allowed.</summary>
    public static PolicyVerdict Allow { get; } = new(true, null, null);

    /// <summary>Refused for <paramref name="reason"/>.</summary>
    public static PolicyVerdict Reject(string reason, string message) => new(false, reason, message);
}

/// <summary>
/// Gate for policy-gated kinds (proactive, greeting, followup — spec A4): dedup within <c>dedupWindowMinutes</c> in
/// the same scope, durable sliding rate caps (counted over <c>Outbox.CreatedAt</c>, so they survive restart), and the
/// per-channel circuit breaker. Over a cap nothing is queued for later.
/// </summary>
internal sealed class OutboundPolicy
{
    private readonly IOutboxStore store;
    private readonly Func<OutboxOptions> options;
    private readonly TimeProvider time;

    public OutboundPolicy(IOutboxStore store, ChannelCircuitBreaker breaker, Func<OutboxOptions> options, TimeProvider time)
    {
        this.store = store;
        this.Breaker = breaker;
        this.options = options;
        this.time = time;
    }

    /// <summary>The breaker every outcome feeds (replies included).</summary>
    public ChannelCircuitBreaker Breaker { get; }

    /// <summary>Checks <paramref name="row"/> (not yet stored) against dedup, caps and the breaker, in that order.</summary>
    public async Task<PolicyVerdict> EvaluateAsync(OutboxRow row, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (!row.Kind.IsPolicyGated())
        {
            return PolicyVerdict.Allow;
        }

        var settings = this.options();
        var now = this.time.GetUtcNow();
        if (row.ContentHash is { } hash && row.DedupScope is { } scope
            && await this.store.FindOutboxDuplicateAsync(row.ChannelId, hash, scope, now - TimeSpan.FromMinutes(settings.DedupWindowMinutes), cancellationToken).ConfigureAwait(false) is { } duplicate)
        {
            return PolicyVerdict.Reject(SuppressReasons.Dedup, string.Create(CultureInfo.InvariantCulture, $"Duplicate of a message sent {duplicate.CreatedAt:HH:mm} UTC ({duplicate.Id}); not resent."));
        }

        if (row.RunId is { } runId
            && await this.store.CountProactiveOutboxAsync(new OutboxCountScope(RunId: runId), now.AddDays(-1), cancellationToken).ConfigureAwait(false) >= settings.ProactivePerRun)
        {
            return PolicyVerdict.Reject(SuppressReasons.Rate, string.Create(CultureInfo.InvariantCulture, $"Rate limit: at most {settings.ProactivePerRun} proactive messages per run; not sent."));
        }

        var hourAgo = now.AddHours(-1);
        if (await this.store.CountProactiveOutboxAsync(new OutboxCountScope(ChannelId: row.ChannelId), hourAgo, cancellationToken).ConfigureAwait(false) >= settings.ProactivePerChannelPerHour)
        {
            return PolicyVerdict.Reject(SuppressReasons.Rate, string.Create(CultureInfo.InvariantCulture, $"Rate limit: at most {settings.ProactivePerChannelPerHour} proactive messages per hour to {row.ChannelId}; not sent."));
        }

        if (await this.store.CountProactiveOutboxAsync(new OutboxCountScope(), hourAgo, cancellationToken).ConfigureAwait(false) >= settings.ProactiveGlobalPerHour)
        {
            return PolicyVerdict.Reject(SuppressReasons.Rate, string.Create(CultureInfo.InvariantCulture, $"Rate limit: at most {settings.ProactiveGlobalPerHour} proactive messages per hour; not sent."));
        }

        // Last, so a cap refusal never consumes the half-open probe.
        var breaker = this.Breaker.TryAcquire(row.ChannelId);
        return breaker.Allowed
            ? PolicyVerdict.Allow
            : PolicyVerdict.Reject(SuppressReasons.Breaker, string.Create(CultureInfo.InvariantCulture, $"Channel {row.ChannelId} unavailable until {breaker.OpenUntil:HH:mm} UTC after repeated delivery failures; not sent."));
    }
}
```
Run the filter → passes.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/OutboundContent.cs src/Cortex.Contained.Agent.Host/Outbound/ChannelCircuitBreaker.cs src/Cortex.Contained.Agent.Host/Outbound/OutboundPolicy.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboundPolicyTests.cs
git commit -m "feat(outbox): dedup, durable rate caps and per-channel circuit breaker" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task B3 — the outbox applies the policy and feeds the breaker

**Files:** `src/Cortex.Contained.Agent.Host/Outbound/Outbox.cs`, `src/Cortex.Contained.Agent.Host/Program.cs`,
test kit, new `tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxPolicyTests.cs`.

**Step 1 — test kit.** `OutboxHarness` constructor gets a second parameter and a `Policy` property:
```csharp
    public OutboxHarness(OutboxOptions? options = null, bool withPolicy = false)
    // …existing body…, then before creating Outbox:
        this.Policy = withPolicy
            ? new OutboundPolicy(this.Store, new ChannelCircuitBreaker(() => this.Options.Breaker, this.Time), () => this.Options, this.Time)
            : null;
        this.Outbox = new Outbox(this.Store, this.Store, this.Transport, () => this.Options, this.Time, NullLogger<Outbox>.Instance, this.Recorder, this.Policy);

    public OutboundPolicy? Policy { get; }
```

**Step 2 — failing tests** `Outbound/OutboxPolicyTests.cs`:
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class OutboxPolicyTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new(new OutboxOptions { Breaker = new OutboxBreakerOptions { FailureThreshold = 2 } }, withPolicy: true);

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    [Fact]
    public async Task SendAsync_Duplicate_SuppressedWithoutSendOrPayload()
    {
        this.h.Transport.Default = new TransportOutcome(TransportResult.Delivered);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k1", "ping"), CancellationToken.None);

        var second = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k2", "ping"), CancellationToken.None);

        Assert.Equal(OutboxState.Suppressed, second.State);
        Assert.StartsWith("Duplicate of a message sent", second.Rejection, StringComparison.Ordinal);
        Assert.Single(this.h.Transport.Sent);
        Assert.Single(await this.h.Store.GetMessagesAsync("discord-dm"));
        var suppressed = Assert.Single(await this.h.Store.ListOperationAsync(second.OperationId!, CancellationToken.None));
        Assert.Equal(EventTypes.DeliverySuppressed, suppressed.Type);
        Assert.Equal(SuppressReasons.Dedup, (string?)suppressed.Payload["reason"]);
    }

    [Fact]
    public async Task SendAsync_SuppressedKeyReplayed_ReturnsSuppressedAgain()
    {
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k1", "ping"), CancellationToken.None);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k2", "ping"), CancellationToken.None);

        var replay = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k2", "ping"), CancellationToken.None);

        Assert.True(replay.Replayed);
        Assert.Equal(OutboxState.Suppressed, replay.State);
        Assert.NotNull(replay.Rejection);
    }

    [Fact]
    public async Task SendAsync_BreakerOpen_ProactiveSuppressed_RepliesStillSentAndFeedIt()
    {
        this.h.Transport.Default = new TransportOutcome(TransportResult.Rejected) { ErrorClass = "rejected" };
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("a", "one"), CancellationToken.None);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("b", "two"), CancellationToken.None);

        var blocked = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("c", "three"), CancellationToken.None);
        Assert.Equal(OutboxState.Suppressed, blocked.State);
        Assert.Contains("unavailable until", blocked.Rejection, StringComparison.Ordinal);

        var reply = await this.h.Outbox.SendAsync(OutboxHarness.Reply(channel: "discord-dm"), CancellationToken.None);
        Assert.Equal(3, this.h.Transport.Sent.Count);
        Assert.Equal(OutboxState.Failed, reply.State);
    }

    [Fact]
    public async Task SendAsync_AfterCooldown_ProbeSucceeds_BreakerCloses()
    {
        this.h.Transport.Default = new TransportOutcome(TransportResult.Rejected);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("a", "one"), CancellationToken.None);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("b", "two"), CancellationToken.None);
        this.h.Time.Advance(TimeSpan.FromSeconds(120));
        this.h.Transport.Default = new TransportOutcome(TransportResult.Delivered);

        Assert.Equal(OutboxState.Delivered, (await this.h.Outbox.SendAsync(OutboxHarness.Proactive("c", "three"), CancellationToken.None)).State);
        Assert.Equal(OutboxState.Delivered, (await this.h.Outbox.SendAsync(OutboxHarness.Proactive("d", "four"), CancellationToken.None)).State);
    }

    [Fact]
    public async Task SendAsync_PerRunCap_FourthSendInRunSuppressed()
    {
        using var scope = RunScope.Begin(new RunProvenance("run_cap", AuthorKinds.Main, null, "webchat-default", null));
        for (var i = 0; i < 3; i++)
        {
            Assert.NotEqual(OutboxState.Suppressed, (await this.h.Outbox.SendAsync(OutboxHarness.Proactive($"k{i}", $"text {i}"), CancellationToken.None)).State);
        }

        var fourth = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k3", "text 3"), CancellationToken.None);

        Assert.Equal(OutboxState.Suppressed, fourth.State);
        Assert.Contains("per run", fourth.Rejection, StringComparison.Ordinal);
    }
}
```
Run `--filter "FullyQualifiedName~OutboxPolicyTests"` → compile error.

**Step 3 — implement in `Outbox.cs`.**
1. Field `private readonly OutboundPolicy? policy;`; constructor gets a trailing `OutboundPolicy? policy = null` (after `deliveries`), assigned.
2. In `SendAsync`, after the passthrough branch and before building the row:
```csharp
        var existing = await this.store.GetOutboxByKeyAsync(request.IdempotencyKey, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            this.LogReplayed(existing.Id, request.Kind);
            return ResultFor(existing) with
            {
                Replayed = true,
                Rejection = existing.State == OutboxState.Suppressed ? $"Not sent ({existing.LastErrorClass})." : null,
            };
        }

        var gated = request.Kind.IsPolicyGated();
```
   In the row initializer add
   `ContentHash = gated ? OutboundContent.Hash(request.ChannelId, request.Text) : null,` and
   `DedupScope = gated ? request.DedupScope ?? OutboundContent.ConversationScope : null,`.
   After the row and before building `payload`:
```csharp
        if (gated && this.policy is not null)
        {
            var verdict = await this.policy.EvaluateAsync(row, cancellationToken).ConfigureAwait(false);
            if (!verdict.Allowed)
            {
                return await this.SuppressAsync(row, verdict, cancellationToken).ConfigureAwait(false);
            }
        }
```
3. Add:
```csharp
    private async Task<OutboxResult> SuppressAsync(OutboxRow row, PolicyVerdict verdict, CancellationToken cancellationToken)
    {
        // Suppressed rows carry no payload: nothing was sent and nothing should appear in the chat UI.
        var inserted = await this.store.InsertOutboxAsync(row with { State = OutboxState.Suppressed, LastErrorClass = verdict.Reason }, payload: null, cancellationToken).ConfigureAwait(false);
        if (!inserted.Created)
        {
            return ResultFor(inserted.Row) with { Replayed = true };
        }

        if (this.Records(row))
        {
            await this.deliveries!.SuppressedAsync(new OutboxEventInfo(row.Id, row.OperationId, row.Kind.ToWire(), 0), row.ChannelId, verdict.Reason!, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogSuppressed(row.Id, row.Kind, row.ChannelId, verdict.Reason!);
        return ResultFor(inserted.Row) with { Rejection = verdict.Message };
    }

    private void FeedBreaker(string channelId, OutboxState state)
    {
        if (this.policy is null)
        {
            return;
        }

        switch (state)
        {
            case OutboxState.Sent or OutboxState.Delivered:
                this.policy.Breaker.RecordSuccess(channelId);
                break;
            case OutboxState.Failed or OutboxState.Ambiguous:
                this.policy.Breaker.RecordFailure(channelId);
                break;
            default:
                this.policy.Breaker.RecordNeutral(channelId);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "outbox {OutboxId} ({Kind}) to {ChannelId} suppressed: {Reason}")]
    private partial void LogSuppressed(string outboxId, OutboundKind kind, string channelId, string reason);
```
4. Call `this.FeedBreaker(row.ChannelId, transition.To);` in `ApplyOutcomeAsync` right after `RecordOutcomeAsync`;
   call `this.policy?.Breaker.RecordNeutral(row.ChannelId);` at the end of `ExpireAsync` (before the return) and of `FailUnsentAsync`.

**Program.cs** — before the `Outbox` registration add
```csharp
builder.Services.AddSingleton(sp =>
{
    var outboxOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>();
    return new Cortex.Contained.Agent.Host.Outbound.ChannelCircuitBreaker(() => outboxOptions.CurrentValue.Breaker, sp.GetRequiredService<TimeProvider>());
});
builder.Services.AddSingleton(sp =>
{
    var outboxOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>();
    return new Cortex.Contained.Agent.Host.Outbound.OutboundPolicy(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutboxStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.ChannelCircuitBreaker>(),
        () => outboxOptions.CurrentValue,
        sp.GetRequiredService<TimeProvider>());
});
```
and pass `sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.OutboundPolicy>()` as the last `Outbox` constructor argument.

Run `--filter "FullyQualifiedName~Outbound"` → all pass.

**Step 4 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Outbox.cs src/Cortex.Contained.Agent.Host/Program.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxTestKit.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxPolicyTests.cs
git commit -m "feat(outbox): policy-gated kinds are deduped, capped and breaker-gated" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task B4 — `send_message` and transfer greetings through the outbox

**Files:** `src/Cortex.Contained.Agent.Host/Tools/IProactiveMessageDispatcher.cs`, `Tools/ProactiveMessageDispatcher.cs`,
`Tools/BuiltIn/TransferSessionTool.cs`, `Program.cs`; tests `ProactiveMessageDispatcherTests.cs` (add),
`TransferSessionToolTests.cs` (matchers), `tests/Cortex.Contained.Evals/TransferSessionEvals.cs` (matchers).

**Step 1 — failing tests.** Append to `ProactiveMessageDispatcherTests` (add `using Cortex.Contained.Agent.Host.Events;`
and `using Cortex.Contained.Agent.Host.Outbound;`):
```csharp
    [Fact]
    public async Task DispatchAsync_SameToolCallTwice_SendsOnceAndRecordsOnce()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new ProactiveMessageResult { Success = true });
        var context = new ToolExecutionContext { ConversationId = "webchat-default", ChannelId = "webchat-default", ToolCallId = "call_1", ToolRound = 2 };

        using (RunScope.Begin(new RunProvenance("run_p", AuthorKinds.Main, null, "webchat-default", null)))
        {
            Assert.True((await this.dispatcher.DispatchAsync("discord-dm", "hi", context, CancellationToken.None)).Success);
            Assert.True((await this.dispatcher.DispatchAsync("discord-dm", "hi", context, CancellationToken.None)).Success);
        }

        await mockClient.Received(1).OnProactiveMessage(Arg.Any<ProactiveMessage>());
        Assert.Single(context.ProactiveMessages.Collected);
        Assert.NotNull(await this.messageStore.GetOutboxByKeyAsync("proactive:run_p:2:call_1", CancellationToken.None));
    }

    [Fact]
    public async Task DispatchAsync_BridgeThrows_UnconfirmedButRecordedForInjection()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Throws(new InvalidOperationException("pipe broken"));
        var context = new ToolExecutionContext { ConversationId = "webchat-default", ChannelId = "webchat-default" };

        var result = await this.dispatcher.DispatchAsync("discord-dm", "hi", context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.Unconfirmed);
        Assert.Contains("Delivery unconfirmed", result.Error, StringComparison.Ordinal);
        Assert.Single(context.ProactiveMessages.Collected);
    }

    [Fact]
    public async Task DispatchAsync_GreetingKind_KeyedByRunAndTargetChannel()
    {
        var mockClient = SetClient();
        mockClient.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new ProactiveMessageResult { Success = true });

        using (RunScope.Begin(new RunProvenance("run_g", AuthorKinds.Main, null, "webchat-default", null)))
        {
            await this.dispatcher.DispatchAsync("voice-default", "Continuing here", context: null, CancellationToken.None, kind: OutboundKind.Greeting);
        }

        var row = await this.messageStore.GetOutboxByKeyAsync("greeting:run_g:voice-default", CancellationToken.None);
        Assert.Equal(OutboundKind.Greeting, row!.Kind);
    }
```
Run `--filter "FullyQualifiedName~ProactiveMessageDispatcherTests"` → compile errors.

**Step 2 — implement.**
`IProactiveMessageDispatcher.cs`: add `using Cortex.Contained.Agent.Host.Outbound;`; the method becomes
```csharp
    Task<ProactiveDispatchResult> DispatchAsync(
        string channelId,
        string text,
        ToolExecutionContext? context,
        CancellationToken cancellationToken,
        IReadOnlyList<MediaAttachment>? attachments = null,
        OutboundKind kind = OutboundKind.Proactive);
```
with an added `<param name="kind">` doc ("<see cref="OutboundKind.Proactive"/> (send_message) or <see cref="OutboundKind.Greeting"/>
(transfer); decides the idempotency key and policy") and the summary changed from "persists … on success" to "stores the message
and sends it through the outbox; records it for history injection only when it reached the Bridge (or may have)". In
`ProactiveDispatchResult` add:
```csharp
    /// <summary>The send may have arrived but the Bridge did not confirm it (outbox state <c>ambiguous</c>).</summary>
    public bool Unconfirmed { get; init; }
```
Rewrite `ProactiveMessageDispatcher.cs`:
```csharp
using System.Globalization;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tools;

/// <summary>
/// Production <see cref="IProactiveMessageDispatcher"/>: a thin adapter over <see cref="IOutbox"/>. The message row is
/// stored before the send; the tool loop's <see cref="ToolExecutionContext.ProactiveMessages"/> gets the record only when
/// the send reached the Bridge (or is unconfirmed), so the agent never "remembers" an undelivered utterance.
/// </summary>
internal sealed partial class ProactiveMessageDispatcher : IProactiveMessageDispatcher
{
    private readonly IOutbox outbox;
    private readonly ILogger<ProactiveMessageDispatcher> logger;

    public ProactiveMessageDispatcher(IOutbox outbox, ILogger<ProactiveMessageDispatcher> logger)
    {
        this.outbox = outbox;
        this.logger = logger;
    }

    /// <summary>Convenience overload (tests): a durable outbox (no policy) over <paramref name="messageStore"/> and the accessor's Bridge.</summary>
    public ProactiveMessageDispatcher(BridgeClientAccessor bridgeClientAccessor, MessageStore messageStore, ILogger<ProactiveMessageDispatcher> logger, DeliveryRecorder? deliveries = null)
        : this(
            new Outbox(
                messageStore,
                messageStore,
                new BridgeOutboundTransport(() => bridgeClientAccessor.Client, static () => false, static () => new OutboxOptions(), TimeProvider.System),
                static () => new OutboxOptions(),
                TimeProvider.System,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<Outbox>.Instance,
                deliveries),
            logger)
    {
    }

    /// <inheritdoc/>
    public async Task<ProactiveDispatchResult> DispatchAsync(
        string channelId,
        string text,
        ToolExecutionContext? context,
        CancellationToken cancellationToken,
        IReadOnlyList<Contracts.Messages.MediaAttachment>? attachments = null,
        OutboundKind kind = OutboundKind.Proactive)
    {
        if (string.IsNullOrWhiteSpace(channelId))
        {
            return new ProactiveDispatchResult { Success = false, Error = "channelId is required." };
        }

        var hasAttachments = attachments is { Count: > 0 };
        if (string.IsNullOrWhiteSpace(text) && !hasAttachments)
        {
            return new ProactiveDispatchResult { Success = false, Error = "text is required." };
        }

        var historyText = hasAttachments ? AppendAttachmentMarker(text, attachments!) : text;
        var run = RunScope.Current;
        var result = await this.outbox.SendAsync(
            new OutboundRequest
            {
                Kind = kind,
                ChannelId = channelId,
                IdempotencyKey = IdempotencyKeyFor(kind, channelId, run?.RunId, context),
                Text = text,
                PersistText = historyText,
                Attachments = hasAttachments ? attachments : null,
                CorrelationId = context?.CorrelationId ?? Guid.NewGuid().ToString("N"),
                Category = MessageCategory.Proactive,
                DedupScope = OutboundContent.ScopeFor(run),
            },
            cancellationToken).ConfigureAwait(false);

        if (result.ReachedOrUnconfirmed && !result.Replayed)
        {
            // Deferred injection into the target session (AgentRuntime drains it after the tool loop).
            context?.ProactiveMessages.Add(new ProactiveMessageRecord
            {
                ChannelId = channelId,
                Text = historyText,
                OperationId = result.OperationId,
                DeliveredAt = result.AttemptedAt,
            });
        }

        switch (result.State)
        {
            case OutboxState.Sent or OutboxState.Delivered:
                this.LogDispatchSucceeded(channelId, result.ConversationId);
                return new ProactiveDispatchResult { Success = true, ConversationId = result.ConversationId };
            case OutboxState.Ambiguous:
                this.LogDispatchFailed(channelId, "unconfirmed");
                return new ProactiveDispatchResult
                {
                    Success = false,
                    Unconfirmed = true,
                    Error = $"Delivery unconfirmed ({result.OutboxId}): {result.Reason ?? result.ErrorClass ?? "no answer from the Bridge"}. "
                        + "It may have arrived; resend only if it matters — an identical message within the dedup window is blocked.",
                };
            case OutboxState.Pending:
                return new ProactiveDispatchResult
                {
                    Success = false,
                    Error = string.Create(CultureInfo.InvariantCulture, $"Bridge is not connected; the message is queued as {result.OutboxId} and will be sent when it reconnects (expires {result.ExpiresAt:HH:mm} UTC)."),
                };
            case OutboxState.Suppressed:
                this.LogDispatchFailed(channelId, "suppressed");
                return new ProactiveDispatchResult { Success = false, Error = result.Rejection ?? "Not sent." };
            default:
                var reason = result.Reason ?? result.ErrorClass ?? "(unspecified)";
                this.LogDispatchFailed(channelId, reason);
                return new ProactiveDispatchResult { Success = false, Error = $"Failed to send message: {reason}" };
        }
    }

    /// <summary>Idempotency key (D11): per tool call for <c>send_message</c>, per run+channel for greetings.</summary>
    internal static string IdempotencyKeyFor(OutboundKind kind, string channelId, string? runId, ToolExecutionContext? context) => kind switch
    {
        OutboundKind.Greeting when runId is not null => $"greeting:{runId}:{channelId}",
        OutboundKind.Proactive when runId is not null && context?.ToolCallId is { } callId =>
            string.Create(CultureInfo.InvariantCulture, $"proactive:{runId}:{context.ToolRound}:{callId}"),
        _ => $"{kind.ToWire()}:{Guid.NewGuid():N}",
    };

    // Keep LogDispatchSucceeded, LogDispatchFailed and AppendAttachmentMarker exactly as today; delete Truncate (the
    // transport truncates reasons now).
}
```
`TransferSessionTool.cs` (~L355): add `using Cortex.Contained.Agent.Host.Outbound;` and change the call to
`await this.dispatcher.DispatchAsync(targetChannelId, greeting, context, cancellationToken, attachments: null, kind: OutboundKind.Greeting).ConfigureAwait(false);`.

`Program.cs` — the `IProactiveMessageDispatcher` registration becomes:
```csharp
builder.Services.AddSingleton<IProactiveMessageDispatcher>(sp =>
    new ProactiveMessageDispatcher(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutbox>(),
        sp.GetRequiredService<ILogger<ProactiveMessageDispatcher>>()));
```
Test matchers (the dispatcher now has 6 parameters, so 4-argument matchers would pin `kind` to `Proactive`):
- `TransferSessionToolTests.cs`: every `.DispatchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ToolExecutionContext?>(), Arg.Any<CancellationToken>())`
  (L71, L884, L960, L1041) becomes `.DispatchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ToolExecutionContext?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<MediaAttachment>?>(), Arg.Any<OutboundKind>())`;
  the two `Received(1).DispatchAsync(` assertions (L842, L867) get the two extra arguments `Arg.Any<IReadOnlyList<MediaAttachment>?>(), Arg.Is(OutboundKind.Greeting)`.
  Add `using Cortex.Contained.Agent.Host.Outbound;` and `using Cortex.Contained.Contracts.Messages;` if missing.
- `tests/Cortex.Contained.Evals/TransferSessionEvals.cs` L112 and L302: same stub change (add the same usings).

Run:
`dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~ProactiveMessageDispatcherTests|FullyQualifiedName~DeliveryRecorderTests|FullyQualifiedName~TransferSessionToolTests|FullyQualifiedName~SendMessageToolTests"`
and `dotnet build tests/Cortex.Contained.Evals` → green. (Existing dispatcher tests keep passing: "not connected" →
queued message starting "Bridge is not connected"; failure → payload `Undelivered`, never `Proactive`.)

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Tools/IProactiveMessageDispatcher.cs src/Cortex.Contained.Agent.Host/Tools/ProactiveMessageDispatcher.cs src/Cortex.Contained.Agent.Host/Tools/BuiltIn/TransferSessionTool.cs src/Cortex.Contained.Agent.Host/Program.cs tests/Cortex.Contained.Agent.Host.Tests/ProactiveMessageDispatcherTests.cs tests/Cortex.Contained.Agent.Host.Tests/TransferSessionToolTests.cs tests/Cortex.Contained.Evals/TransferSessionEvals.cs
git commit -m "feat(outbox): send_message and transfer greetings are idempotent outbox sends" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task B5 — subagent / coding-agent follow-ups

**Files:** `src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs`, `Agent/TurnResponseDelivery.cs`;
tests `AgentRuntimeTests.cs` (`AgentRuntimeSubagentCompletionTests`), `Agent/TurnResponseDeliveryTests.cs`.

**Step 1 — failing tests.**
In `AgentRuntimeSubagentCompletionTests` replace `SubagentCompletion_ResponseDeliveryFailure_ReleasesForRetry` with
```csharp
    [Fact]
    public async Task SubagentCompletion_ResponseDeliveryAmbiguous_ConfirmedInsteadOfRedelivered()
    {
        await _runtime.StartProcessingAsync(CancellationToken.None);
        SeedEnqueuedCompletion("sa-deliv", "conv-deliv");
        _mockLlmClient.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(SingleChunkStream("hello"));
        _mockCaller.OnResponseComplete(Arg.Any<ResponseCompleteMessage>())
            .Returns(Task.FromException(new InvalidOperationException("bridge send failed")));

        await _messageChannel.EnqueueAsync(CompletionMessage("sa-deliv", "conv-deliv"));

        // The follow-up row owns delivery now; releasing would redeliver into the same follow-up key forever.
        await WaitUntilAsync(() => NotificationState("sa-deliv") == SubagentNotificationState.Delivered);
    }

    [Fact]
    public async Task SubagentCompletion_EmptyResponse_ConfirmedWithoutSending()
    {
        await _runtime.StartProcessingAsync(CancellationToken.None);
        SeedEnqueuedCompletion("sa-quiet", "conv-quiet");
        _mockLlmClient.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(SingleChunkStream(string.Empty));

        await _messageChannel.EnqueueAsync(CompletionMessage("sa-quiet", "conv-quiet"));

        await WaitUntilAsync(() => NotificationState("sa-quiet") == SubagentNotificationState.Delivered);
        await _mockCaller.DidNotReceive().OnResponseComplete(Arg.Any<ResponseCompleteMessage>());
    }
```
Append to `TurnResponseDeliveryTests`:
```csharp
    [Fact]
    public async Task DeliverFinalResponse_DurableFollowup_KeyedBySourceInConversationScope()
    {
        await using var h = new OutboxHarness();
        var delivery = new TurnResponseDelivery(Substitute.For<IAgentHubClient>(), h.Store, h.Outbox,
            new TurnDeliveryTarget("reply-conv", "chan-1", "corr-1", UseProactiveDelivery: false, FinalKind: OutboundKind.Followup, FollowupSourceId: "sa-1"),
            NullLogger.Instance);

        var result = await delivery.DeliverFinalResponseAsync(new AgentSession("conv-x"), "subagent done", null, null, 1, "m1", CancellationToken.None);

        var row = await h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None);
        Assert.Equal("followup:sa-1", row!.IdempotencyKey);
        Assert.Equal(OutboundContent.ConversationScope, row.DedupScope);
        Assert.Equal(OutboundKind.Followup, Assert.Single(h.Transport.Sent).Kind);
    }
```
Run `--filter "FullyQualifiedName~AgentRuntimeSubagentCompletionTests|FullyQualifiedName~TurnResponseDeliveryTests"` → the new tests fail.

**Step 2 — implement.**
`TurnResponseDelivery.Final(...)`: add `DedupScope = this.target.FinalKind == OutboundKind.Followup ? OutboundContent.ConversationScope : null,`.

`AgentRuntime.cs`:
1. `ProcessClaimedMessageAsync`, just before `var turn = await GenerateResponseAsync(...)`:
```csharp
            // Subagent / coding-agent turns answer something the owner did not just say: their text is a follow-up.
            var followupSourceId = message.Source is AgentMessageSource.SubagentCompletion or AgentMessageSource.CodingAgentInjection
                ? message.SubagentTaskId ?? message.CorrelationId
                : null;
```
   and pass `followupSourceId` as a new last argument of `GenerateResponseAsync`.
2. `GenerateResponseAsync` gets a trailing parameter `string? followupSourceId = null`; the `TurnDeliveryTarget` becomes
   `new TurnDeliveryTarget(replyConversationId, channelId, correlationId, useProactiveDelivery, isVoice, followupSourceId is null ? OutboundKind.Reply : OutboundKind.Followup, followupSourceId)`.
3. In the final-response branch, before `var messageId = Guid.NewGuid().ToString("N");` insert:
```csharp
            if (followupSourceId is not null && responseText.Length == 0)
            {
                // The agent chose silence on a follow-up: nothing to send and nothing to redeliver.
                this.ConfirmSubagentNotificationsDelivered(consumedSubagentTaskIds);
                break;
            }
```
   and change the confirm condition to
   `if (followupSourceId is not null || finalResult.State is not (OutboxState.Ambiguous or OutboxState.Failed))`
   with the comment "A written follow-up row owns delivery (retries, expiry); a reply that definitely or possibly failed is released for redelivery."

Run the filter → passes; then `--filter "FullyQualifiedName~AgentRuntime"` → green.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs src/Cortex.Contained.Agent.Host/Agent/TurnResponseDelivery.cs tests/Cortex.Contained.Agent.Host.Tests/AgentRuntimeTests.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/TurnResponseDeliveryTests.cs
git commit -m "feat(outbox): subagent follow-ups are policy-gated outbox rows; silence sends nothing" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task B6 — delivery reports and recent deliveries tolerate retries

**Files:** `src/Cortex.Contained.Agent.Host/Events/DeliveryReportBuilder.cs`, `Storage/MessageStore.Events.cs`;
tests `Events/DeliveryReportBuilderTests.cs`, `Events/RecentDeliveriesTests.cs`.

**Step 1 — failing tests.** `DeliveryReportBuilderTests` (add `using Cortex.Contained.Agent.Host.Outbound;`):
```csharp
    [Fact]
    public async Task BuildAsync_RetriedSend_UsesLastTerminalEvent()
    {
        var first = new OutboxEventInfo("ob_r", "op_retry", "proactive", 1);
        var a1 = await this.recorder.AttemptAsync(first, "discord-dm", "proactive", CancellationToken.None);
        await this.recorder.AcknowledgedAsync(a1, first, "discord-dm", delivered: false, null, AckModes.ClientResult, interrupted: false, CancellationToken.None);
        var second = first with { Attempt = 2 };
        var a2 = await this.recorder.AttemptAsync(second, "discord-dm", "proactive", CancellationToken.None);
        await this.recorder.AcknowledgedAsync(a2, second, "discord-dm", delivered: true, 5, AckModes.ClientResult, interrupted: false, CancellationToken.None);

        var report = await this.builder.BuildAsync(new ProactiveMessageRecord { ChannelId = "discord-dm", Text = "x", OperationId = "op_retry" }, null, CancellationToken.None);

        Assert.Equal("acknowledged", report.State);
    }
```
`RecentDeliveriesTests`:
```csharp
    [Fact]
    public async Task ListRecentDeliveries_RetriedOperation_ListedOnce()
    {
        await this.AttemptAsync("op_twice", T0);
        await this.store.AppendAsync(
            new EventDraft(EventTypes.DeliveryAttempted, AuthorKinds.ScheduledTask)
            {
                ChannelId = "discord-dm",
                OperationId = "op_twice",
                IdempotencyKey = "op_twice:retry",
                Ts = T0.AddSeconds(10),
                Payload = new JsonObject { ["channel"] = "discord-dm", ["via"] = "proactive", ["evidence"] = new JsonArray() },
            },
            CancellationToken.None);

        var deliveries = await this.store.ListRecentDeliveriesAsync(T0.AddHours(-1), 10, CancellationToken.None);

        Assert.Single(deliveries, d => d.OperationId == "op_twice");
    }
```
Run `--filter "FullyQualifiedName~DeliveryReportBuilderTests|FullyQualifiedName~RecentDeliveriesTests"` → both new tests fail.

**Step 2 — implement.**
`DeliveryReportBuilder.FromEventsAsync`: replace the `acknowledged`/`state` lines with
```csharp
        // Retries add events; the newest terminal event is the truth.
        var terminal = events.LastOrDefault(e => e.Type is EventTypes.DeliveryAcknowledged or EventTypes.DeliveryUnknown);
        var state = terminal is not { Type: EventTypes.DeliveryAcknowledged }
            ? "unknown"
            : (bool?)terminal.Payload["delivered"] == true ? "acknowledged" : "rejected";
```
`MessageStore.Events.cs` `RecentDeliveriesSql`: after `WHERE a.Type = 'delivery_attempted' AND a.Ts >= @since` add the line
```sql
          AND NOT EXISTS (SELECT 1 FROM Events p WHERE p.OperationId = a.OperationId AND p.Type = 'delivery_attempted' AND p.Seq < a.Seq)
```
Run the filter → passes; also `--filter "FullyQualifiedName~DeliveriesProjection"` stays green.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Events/DeliveryReportBuilder.cs src/Cortex.Contained.Agent.Host/Storage/MessageStore.Events.cs tests/Cortex.Contained.Agent.Host.Tests/Events/DeliveryReportBuilderTests.cs tests/Cortex.Contained.Agent.Host.Tests/Events/RecentDeliveriesTests.cs
git commit -m "fix(events): delivery reports and recent deliveries handle retried sends" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task B7 — `Cortex.Outbound` metrics

**Files:** new `src/Cortex.Contained.Agent.Host/Outbound/OutboundMetrics.cs`; `Outbound/Outbox.cs`; `Program.cs`. No new
tests (instrumentation only, D33); the build and the Part B suite are the check.

**Implement** `Outbound/OutboundMetrics.cs`:
```csharp
using System.Diagnostics.Metrics;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>
/// Meter <c>Cortex.Outbound</c> (spec C1): counts and ids only, never text. Reply-rule instruments are recorded by
/// <c>ReplyOutcomeRecorder</c> (Part D).
/// </summary>
public sealed class OutboundMetrics : IDisposable
{
    /// <summary>Meter name.</summary>
    public const string MeterName = "Cortex.Outbound";

    private readonly Meter meter = new(MeterName);
    private readonly Counter<long> enqueued;
    private readonly Counter<long> terminal;
    private readonly Counter<long> suppressed;
    private readonly Counter<long> retries;
    private readonly Histogram<double> ackLatency;
    private readonly Counter<long> replyOutcome;
    private readonly Counter<long> replyNudges;
    private readonly Counter<long> replyFallbacks;

    public OutboundMetrics(ChannelCircuitBreaker? breaker = null)
    {
        this.enqueued = this.meter.CreateCounter<long>("outbox.enqueued");
        this.terminal = this.meter.CreateCounter<long>("outbox.terminal");
        this.suppressed = this.meter.CreateCounter<long>("outbox.suppressed");
        this.retries = this.meter.CreateCounter<long>("outbox.retries");
        this.ackLatency = this.meter.CreateHistogram<double>("outbox.ack_latency_ms", unit: "ms");
        this.replyOutcome = this.meter.CreateCounter<long>("reply.outcome");
        this.replyNudges = this.meter.CreateCounter<long>("reply.nudges");
        this.replyFallbacks = this.meter.CreateCounter<long>("reply.fallbacks");
        if (breaker is not null)
        {
            this.meter.CreateObservableGauge("outbox.breaker_state", () => breaker.Snapshot()
                .Select(s => new Measurement<int>(s.Open ? 1 : 0, new KeyValuePair<string, object?>("channel", s.ChannelId))));
        }
    }

    /// <summary>A row was written.</summary>
    public void Enqueued(OutboundKind kind) => this.enqueued.Add(1, new KeyValuePair<string, object?>("kind", kind.ToWire()));

    /// <summary>A row reached a settled state.</summary>
    public void Terminal(OutboundKind kind, OutboxState state) =>
        this.terminal.Add(1, new KeyValuePair<string, object?>("kind", kind.ToWire()), new KeyValuePair<string, object?>("state", state.ToWire()));

    /// <summary>A send was suppressed.</summary>
    public void Suppressed(string reason) => this.suppressed.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>A row was scheduled for another attempt.</summary>
    public void Retried(OutboundKind kind) => this.retries.Add(1, new KeyValuePair<string, object?>("kind", kind.ToWire()));

    /// <summary>Time from insert to a definitive answer.</summary>
    public void AckLatency(OutboundKind kind, TimeSpan latency) =>
        this.ackLatency.Record(latency.TotalMilliseconds, new KeyValuePair<string, object?>("kind", kind.ToWire()));

    /// <summary>A directed turn's outcome (and its nudge/fallback).</summary>
    public void ReplyOutcome(string outcome, bool nudged)
    {
        this.replyOutcome.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        if (nudged)
        {
            this.replyNudges.Add(1);
        }

        if (outcome.StartsWith("fallback_", StringComparison.Ordinal))
        {
            this.replyFallbacks.Add(1, new KeyValuePair<string, object?>("kind", outcome));
        }
    }

    /// <inheritdoc />
    public void Dispose() => this.meter.Dispose();
}
```
`Outbox.cs`: constructor gets a trailing `OutboundMetrics? metrics = null` (field `metrics`). Call
`this.metrics?.Enqueued(request.Kind)` after a created insert in `SendAsync`; `this.metrics?.Suppressed(verdict.Reason!)` in
`SuppressAsync`; in `ApplyOutcomeAsync` after the transition: `if (transition.To == OutboxState.Pending) { this.metrics?.Retried(row.Kind); } else if (transition.To is not OutboxState.Sent || !string.Equals(transition.AckMode, AckModes.Report, StringComparison.Ordinal)) { this.metrics?.Terminal(row.Kind, transition.To); this.metrics?.AckLatency(row.Kind, now - row.CreatedAt); }`;
in `ExpireAsync` `this.metrics?.Suppressed(SuppressReasons.Expired); this.metrics?.Terminal(row.Kind, OutboxState.Failed);`.
`Program.cs`: `builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Outbound.OutboundMetrics(sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.ChannelCircuitBreaker>()));`
and pass `sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.OutboundMetrics>()` as the last `Outbox` argument.

Run `dotnet build cortex-contained.sln` and `--filter "FullyQualifiedName~Outbound"` → green.

**Commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/OutboundMetrics.cs src/Cortex.Contained.Agent.Host/Outbound/Outbox.cs src/Cortex.Contained.Agent.Host/Program.cs
git commit -m "feat(outbox): Cortex.Outbound meter" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task B8 — Part B docs and related-tests run

1. `docs/event-log.md` outbox section: add the policy (dedup window, scopes `conversation` / `firing:{runId}`, the three
   caps with their agent-facing messages, breaker open/half-open/doubling, D13/D14), `delivery_suppressed` reasons,
   follow-up confirmation rule (D22) and the accepted limitation D23, metrics names (D33), "first attempt only" in the
   state tail (D32).
2. `docs/architecture.md` cross-channel transfer paragraph: the greeting is an outbox `greeting` row (idempotent per run+channel).

Run:
```powershell
dotnet build cortex-contained.sln
dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~Outbound|FullyQualifiedName~ProactiveMessageDispatcher|FullyQualifiedName~SendMessageTool|FullyQualifiedName~TransferSessionTool|FullyQualifiedName~DeliveryRecorder|FullyQualifiedName~DeliveryReport|FullyQualifiedName~RecentDeliveries|FullyQualifiedName~DeliveriesProjection|FullyQualifiedName~AgentRuntime|FullyQualifiedName~TurnResponseDelivery"
```
Commit:
```powershell
git add docs/event-log.md docs/architecture.md
git commit -m "docs(outbox): proactive policy, follow-ups and metrics" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

# Part C — Bridge acknowledgement: contract, reports, handshake, ack timeouts

## Task C1 — contract types and the agent hub endpoints

**Files:** new `src/Cortex.Contained.Contracts/Hub/DeliveryTypes.cs`, `Contracts/Hub/IDeliveryHub.cs`,
`src/Cortex.Contained.Agent.Host/Outbound/IDeliveryReportSink.cs`, `src/Cortex.Contained.Agent.Host/Hubs/AgentHub.Delivery.cs`;
modified `Contracts/Hub/IAgentHub.cs`, `Contracts/Hub/HubTypes.cs`, `Hubs/BridgeClientAccessor.cs`, `Hubs/AgentHub.cs`;
test `tests/Cortex.Contained.Agent.Host.Tests/Hubs/AgentHubDeliveryTests.cs`.

**Step 1 — failing tests:**
```csharp
using System.Reflection;
using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Hubs;

public sealed class AgentHubDeliveryTests
{
    private readonly BridgeClientAccessor accessor = new(Substitute.For<IHubContext<AgentHub, IAgentHubClient>>());
    private readonly IDeliveryReportSink sink = Substitute.For<IDeliveryReportSink>();

    private AgentHub CreateHub()
    {
        // The handlers are thin delegates; exercise them without the full hub ctor (as AgentHubMcpTests does).
        var hub = (AgentHub)RuntimeHelpers.GetUninitializedObject(typeof(AgentHub));
        Set(hub, "bridgeClientAccessor", this.accessor);
        Set(hub, "deliveryReportSink", this.sink);
        Set(hub, "logger", NullLogger<AgentHub>.Instance);
        return hub;
    }

    private static void Set(object target, string field, object value)
    {
        var info = typeof(AgentHub).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(info);
        info!.SetValue(target, value);
    }

    [Fact]
    public async Task ReportDelivery_ForwardsToSink()
    {
        await this.CreateHub().ReportDelivery(new DeliveryReportMessage { OutboxId = "ob_1", Ok = false, ErrorKind = DeliveryErrorKind.NotFound });

        await this.sink.Received(1).ApplyReportAsync("ob_1", false, DeliveryErrorKind.NotFound, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProvideBridgeCapabilities_SetOnAccessor_ResetByNextConnection()
    {
        this.accessor.SetConnectionId("c1");

        await this.CreateHub().ProvideBridgeCapabilities(new BridgeCapabilities { SupportsDeliveryReports = true });
        Assert.True(this.accessor.SupportsDeliveryReports);

        this.accessor.SetConnectionId("c2");
        Assert.False(this.accessor.SupportsDeliveryReports);
    }
}
```
Run `--filter "FullyQualifiedName~AgentHubDeliveryTests"` → compile errors.

**Step 2 — implement.**
`Contracts/Hub/DeliveryTypes.cs`:
```csharp
namespace Cortex.Contained.Contracts.Hub;

/// <summary>Why the Bridge could not deliver an outbound message.</summary>
public enum DeliveryErrorKind
{
    /// <summary>Not classified (older Bridge).</summary>
    None = 0,

    /// <summary>Try again later; nothing was sent (channel reconnecting, platform rate limit).</summary>
    Transient = 1,

    /// <summary>The target channel does not exist.</summary>
    NotFound = 2,

    /// <summary>Permanently rejected; retrying will not help.</summary>
    Rejected = 3,
}

/// <summary>Bridge → agent: the channel outcome of a reply/segment/notice/follow-up carrying an <c>OutboxId</c>.</summary>
public sealed record DeliveryReportMessage
{
    /// <summary>The agent's outbox row id.</summary>
    public required string OutboxId { get; init; }

    /// <summary>The channel accepted it (finalize/send returned without error).</summary>
    public bool Ok { get; init; }

    /// <summary>Failure class when <see cref="Ok"/> is false.</summary>
    public DeliveryErrorKind? ErrorKind { get; init; }
}

/// <summary>What the connected Bridge supports; pushed on every connect (additive handshake).</summary>
public sealed record BridgeCapabilities
{
    /// <summary>The Bridge sends <see cref="DeliveryReportMessage"/> after delivering an outbox message.</summary>
    public bool SupportsDeliveryReports { get; init; }
}
```
`Contracts/Hub/IDeliveryHub.cs`:
```csharp
namespace Cortex.Contained.Contracts.Hub;

/// <summary>
/// Outbound-delivery acknowledgement methods exposed by the agent (Bridge → agent). Part of the composed
/// <see cref="IAgentHub"/> surface.
/// </summary>
public interface IDeliveryHub
{
    /// <summary>The Bridge reports the channel outcome of an outbox message. Fire-and-forget from the Bridge.</summary>
    Task ReportDelivery(DeliveryReportMessage report);

    /// <summary>The Bridge advertises its capabilities after connecting.</summary>
    Task ProvideBridgeCapabilities(BridgeCapabilities capabilities);
}
```
`IAgentHub.cs`: append `, IDeliveryHub` to the base list and `<see cref="IDeliveryHub"/>` to the remarks list.
`HubTypes.cs`: add to `ResponseCompleteMessage`, `AgentErrorMessage`, `ProactiveMessage` and `ScheduledTaskCompleteMessage`
```csharp
    /// <summary>The agent's outbox row id; the Bridge reports the outcome with it and suppresses duplicates. Additive.</summary>
    public string? OutboxId { get; init; }
```
and to `ProactiveMessageResult`
```csharp
    /// <summary>Failure class when <see cref="Success"/> is false (null from older Bridges = rejected).</summary>
    public DeliveryErrorKind? ErrorKind { get; init; }
```
`Outbound/IDeliveryReportSink.cs`:
```csharp
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>Receives Bridge delivery reports (implemented by <c>Outbox</c>).</summary>
public interface IDeliveryReportSink
{
    /// <summary>Settles outbox row <paramref name="outboxId"/> as delivered or failed.</summary>
    Task ApplyReportAsync(string outboxId, bool ok, DeliveryErrorKind? errorKind, CancellationToken cancellationToken);
}
```
`BridgeClientAccessor.cs`: add
```csharp
    private volatile bool supportsDeliveryReports;

    /// <summary>The connected Bridge advertised delivery reports (reset on every new connection).</summary>
    public bool SupportsDeliveryReports => this.connectionId is not null && this.supportsDeliveryReports;

    /// <summary>Stores the capabilities the current Bridge advertised. Called by <see cref="AgentHub.ProvideBridgeCapabilities"/>.</summary>
    internal void SetCapabilities(BridgeCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        this.supportsDeliveryReports = capabilities.SupportsDeliveryReports;
    }
```
and in `SetConnectionId` set `this.supportsDeliveryReports = false;` before storing the id.
`AgentHub.cs`: field `private readonly Outbound.IDeliveryReportSink? deliveryReportSink;`, constructor parameter
`Outbound.IDeliveryReportSink? deliveryReportSink = null` appended after `messageSources`, assigned in the constructor.
`Hubs/AgentHub.Delivery.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Hubs;

using Cortex.Contained.Contracts.Hub;

public sealed partial class AgentHub
{
    /// <inheritdoc />
    public Task ReportDelivery(DeliveryReportMessage report)
    {
        ArgumentNullException.ThrowIfNull(report);

        // Not tied to the connection's lifetime: the bookkeeping must complete even if the Bridge drops now.
        return this.deliveryReportSink?.ApplyReportAsync(report.OutboxId, report.Ok, report.ErrorKind, CancellationToken.None) ?? Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task ProvideBridgeCapabilities(BridgeCapabilities capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        this.bridgeClientAccessor.SetCapabilities(capabilities);
        this.LogBridgeCapabilities(capabilities.SupportsDeliveryReports);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Bridge capabilities: deliveryReports={SupportsDeliveryReports}")]
    private partial void LogBridgeCapabilities(bool supportsDeliveryReports);
}
```
`Program.cs`: register the sink so SignalR's activator injects it:
`builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.IDeliveryReportSink>(sp => sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Outbox>());`
— and, so it compiles now, make `Outbox` implement the interface with a placeholder that C3 replaces:
`internal sealed partial class Outbox : IOutbox, IDeliveryReportSink` plus
```csharp
    /// <inheritdoc />
    public Task ApplyReportAsync(string outboxId, bool ok, Contracts.Hub.DeliveryErrorKind? errorKind, CancellationToken cancellationToken)
        => Task.CompletedTask; // Implemented in Task C3.
```
The Bridge `HubClient` implements no hub interface, so the Bridge compiles unchanged.

Run the filter → passes; `dotnet build cortex-contained.sln` → green.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Contracts/Hub src/Cortex.Contained.Agent.Host/Outbound/IDeliveryReportSink.cs src/Cortex.Contained.Agent.Host/Outbound/Outbox.cs src/Cortex.Contained.Agent.Host/Hubs/AgentHub.Delivery.cs src/Cortex.Contained.Agent.Host/Hubs/AgentHub.cs src/Cortex.Contained.Agent.Host/Hubs/BridgeClientAccessor.cs src/Cortex.Contained.Agent.Host/Program.cs tests/Cortex.Contained.Agent.Host.Tests/Hubs/AgentHubDeliveryTests.cs
git commit -m "feat(contracts): delivery reports, ErrorKind, OutboxId and Bridge capabilities" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task C2 — transport carries `OutboxId` and maps `ErrorKind`

**Files:** `src/Cortex.Contained.Agent.Host/Outbound/BridgeOutboundTransport.cs`, `Program.cs`;
test `Outbound/BridgeOutboundTransportTests.cs` (add).

**Step 1 — failing tests** (append to `BridgeOutboundTransportTests`):
```csharp
    [Fact]
    public async Task SendAsync_EveryDtoCarriesOutboxId()
    {
        this.client.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new ProactiveMessageResult { Success = true });
        var transport = this.Transport();

        await transport.SendAsync(Envelope(OutboundKind.Reply), CancellationToken.None);
        await transport.SendAsync(Envelope(OutboundKind.Proactive), CancellationToken.None);
        await transport.SendAsync(Envelope(OutboundKind.TaskRecord), CancellationToken.None);
        await transport.SendAsync(Envelope(OutboundKind.Notice, extra: new OutboxExtra { ErrorCode = "X" }), CancellationToken.None);

        await this.client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(m => m.OutboxId == "ob_1"));
        await this.client.Received(1).OnProactiveMessage(Arg.Is<ProactiveMessage>(m => m.OutboxId == "ob_1"));
        await this.client.Received(1).OnScheduledTaskComplete(Arg.Is<ScheduledTaskCompleteMessage>(m => m.OutboxId == "ob_1"));
        await this.client.Received(1).OnError(Arg.Is<AgentErrorMessage>(m => m.OutboxId == "ob_1"));
    }

    [Theory]
    [InlineData(DeliveryErrorKind.Transient, TransportResult.Transient)]
    [InlineData(DeliveryErrorKind.NotFound, TransportResult.NotFound)]
    [InlineData(DeliveryErrorKind.Rejected, TransportResult.Rejected)]
    public async Task SendAsync_ProactiveErrorKind_Mapped(DeliveryErrorKind kind, TransportResult expected)
    {
        this.client.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new ProactiveMessageResult { Success = false, Error = "x", ErrorKind = kind });

        var outcome = await this.Transport().SendAsync(Envelope(OutboundKind.Proactive), CancellationToken.None);

        Assert.Equal(expected, outcome.Result);
    }
```
Run `--filter "FullyQualifiedName~BridgeOutboundTransportTests"` → the new tests fail.

**Step 2 — implement** in `BridgeOutboundTransport`: set `OutboxId = envelope.OutboxId,` in the `ProactiveMessage`,
`ScheduledTaskCompleteMessage`, `AgentErrorMessage` initializers and in `Complete(...)`; in `SendProactiveAsync` replace
the final `return` with
```csharp
        var reason = Truncate(result.Error ?? "(unspecified)");
        return result switch
        {
            { Success: true } => new TransportOutcome(TransportResult.Delivered) { ConversationId = result.ConversationId },
            { ErrorKind: DeliveryErrorKind.Transient } => new TransportOutcome(TransportResult.Transient) { ErrorClass = "transient", Reason = reason },
            { ErrorKind: DeliveryErrorKind.NotFound } => new TransportOutcome(TransportResult.NotFound) { ErrorClass = "not_found", Reason = reason },
            _ => new TransportOutcome(TransportResult.Rejected) { ErrorClass = "rejected", Reason = reason },
        };
```
`Program.cs`: in the `IOutboundTransport` registration replace `static () => false` with `() => accessor.SupportsDeliveryReports`.

Run the filter → passes.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/BridgeOutboundTransport.cs src/Cortex.Contained.Agent.Host/Program.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/BridgeOutboundTransportTests.cs
git commit -m "feat(outbox): transport sends OutboxId and honours Bridge ErrorKind" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task C3 — apply Bridge reports; ack timeout → ambiguous

**Files:** `src/Cortex.Contained.Agent.Host/Outbound/Outbox.cs`; test `tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxReportTests.cs`.

**Step 1 — failing tests:**
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Outbound;

public sealed class OutboxReportTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();

    public OutboxReportTests()
    {
        this.h.Transport.SupportsDeliveryReports = true;
    }

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    [Fact]
    public async Task ReportOk_SentReplyBecomesDelivered_WithReportAck()
    {
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        await this.h.Outbox.ApplyReportAsync(sent.OutboxId!, ok: true, errorKind: null, CancellationToken.None);

        Assert.Equal(OutboxState.Delivered, (await this.h.Store.GetOutboxAsync(sent.OutboxId!, CancellationToken.None))!.State);
        var ack = (await this.h.Store.ListOperationAsync(sent.OperationId!, CancellationToken.None)).Last();
        Assert.Equal(EventTypes.DeliveryAcknowledged, ack.Type);
        Assert.Equal(AckModes.Report, (string?)ack.Payload["ackMode"]);
    }

    [Fact]
    public async Task ReportFail_ReplyFailed_PayloadUndelivered_NeverRetried()
    {
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        await this.h.Outbox.ApplyReportAsync(sent.OutboxId!, ok: false, DeliveryErrorKind.Rejected, CancellationToken.None);
        this.h.Time.Advance(TimeSpan.FromMinutes(1));
        await this.h.Outbox.SweepAsync(CancellationToken.None);

        Assert.Equal(OutboxState.Failed, (await this.h.Store.GetOutboxAsync(sent.OutboxId!, CancellationToken.None))!.State);
        Assert.Equal(MessageCategory.Undelivered, (await this.h.MessageAsync("webchat-default", sent.MessageRowId!.Value)).Category);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task NoReportWithinAckTimeout_Ambiguous_NoRetry()
    {
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);

        this.h.Time.Advance(TimeSpan.FromSeconds(29));
        await this.h.Outbox.SweepAsync(CancellationToken.None);
        Assert.Equal(OutboxState.Sent, (await this.h.Store.GetOutboxAsync(sent.OutboxId!, CancellationToken.None))!.State);

        this.h.Time.Advance(TimeSpan.FromSeconds(2));
        await this.h.Outbox.SweepAsync(CancellationToken.None);

        Assert.Equal(OutboxState.Ambiguous, (await this.h.Store.GetOutboxAsync(sent.OutboxId!, CancellationToken.None))!.State);
        var unknown = (await this.h.Store.ListOperationAsync(sent.OperationId!, CancellationToken.None)).Last();
        Assert.Equal(UnknownReasons.Timeout, (string?)unknown.Payload["reason"]);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task LateReportAfterTimeout_SettlesAmbiguousRow()
    {
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);
        this.h.Time.Advance(TimeSpan.FromSeconds(31));
        await this.h.Outbox.SweepAsync(CancellationToken.None);

        await this.h.Outbox.ApplyReportAsync(sent.OutboxId!, ok: true, errorKind: null, CancellationToken.None);

        Assert.Equal(OutboxState.Delivered, (await this.h.Store.GetOutboxAsync(sent.OutboxId!, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task Report_UnknownOrAlreadySettledRow_Ignored()
    {
        await this.h.Outbox.ApplyReportAsync("ob_missing", ok: true, errorKind: null, CancellationToken.None);
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Reply(), CancellationToken.None);
        await this.h.Outbox.ApplyReportAsync(sent.OutboxId!, ok: true, errorKind: null, CancellationToken.None);

        await this.h.Outbox.ApplyReportAsync(sent.OutboxId!, ok: false, DeliveryErrorKind.Rejected, CancellationToken.None);

        Assert.Equal(OutboxState.Delivered, (await this.h.Store.GetOutboxAsync(sent.OutboxId!, CancellationToken.None))!.State);
    }
}
```
Run `--filter "FullyQualifiedName~OutboxReportTests"` → fails (placeholder).

**Step 2 — implement** in `Outbox.cs` — replace the placeholder:
```csharp
    /// <summary>
    /// Settles a row from a Bridge <c>ReportDelivery</c> (spec A3): <c>sending|sent|ambiguous</c> → <c>delivered</c>
    /// or <c>failed</c> (never retried — a reply may have partly streamed). A report that races the inline dispatcher
    /// is retried once against the fresh state.
    /// </summary>
    public async Task ApplyReportAsync(string outboxId, bool ok, Contracts.Hub.DeliveryErrorKind? errorKind, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outboxId);
        for (var pass = 0; pass < 2; pass++)
        {
            var row = await this.store.GetOutboxAsync(outboxId, CancellationToken.None).ConfigureAwait(false);
            if (row is null || row.State is not (OutboxState.Sending or OutboxState.Sent or OutboxState.Ambiguous))
            {
                this.LogReportIgnored(outboxId, ok);
                return;
            }

            var now = this.time.GetUtcNow();
            var to = ok ? OutboxState.Delivered : OutboxState.Failed;
            var transition = new OutboxTransition(row.Id, row.State, to, now)
            {
                AckMode = AckModes.Report,
                LastErrorClass = ok ? null : ErrorClassFor(errorKind),
                MarkMessageUndelivered = !ok,
            };
            if (!await this.store.TransitionOutboxAsync(transition, CancellationToken.None).ConfigureAwait(false))
            {
                continue;
            }

            if (this.Records(row))
            {
                var info = new OutboxEventInfo(row.Id, row.OperationId, row.Kind.ToWire(), Math.Max(1, row.Attempts));
                var interrupted = OutboxExtra.Deserialize(row.ExtraJson).Interrupted;
                await this.deliveries!.AcknowledgedAsync(new DeliveryAttempt(row.OperationId, now), info, row.ChannelId, ok, row.MessageRowId, AckModes.Report, interrupted, CancellationToken.None).ConfigureAwait(false);
            }

            this.FeedBreaker(row.ChannelId, to);
            this.metrics?.Terminal(row.Kind, to);
            this.metrics?.AckLatency(row.Kind, now - row.CreatedAt);
            this.LogReported(row.Id, row.Kind, to);
            return;
        }
    }

    private static string ErrorClassFor(Contracts.Hub.DeliveryErrorKind? kind) => kind switch
    {
        Contracts.Hub.DeliveryErrorKind.NotFound => "not_found",
        Contracts.Hub.DeliveryErrorKind.Transient => "transient",
        _ => "rejected",
    };

    [LoggerMessage(Level = LogLevel.Information, Message = "outbox {OutboxId} ({Kind}) reported by the Bridge: {State}")]
    private partial void LogReported(string outboxId, OutboundKind kind, OutboxState state);

    [LoggerMessage(Level = LogLevel.Debug, Message = "outbox report for {OutboxId} ignored (ok={Ok}): unknown or settled row")]
    private partial void LogReportIgnored(string outboxId, bool ok);
```
(If Part B was not applied, drop the `FeedBreaker`/`metrics` lines.) In `SweepAsync`, after the pending loop add:
```csharp
        // Reply-like rows the Bridge should have reported on by now: honest "unknown", never resent.
        var reportDeadline = now - TimeSpan.FromSeconds(opts.AckTimeoutSeconds);
        foreach (var row in await this.store.ListOutboxAwaitingReportAsync(reportDeadline, SweepBatch, cancellationToken).ConfigureAwait(false))
        {
            await this.MarkAmbiguousAsync(row, now, "ack_timeout", UnknownReasons.Timeout).ConfigureAwait(false);
            this.FeedBreaker(row.ChannelId, OutboxState.Ambiguous);
        }
```
Run `--filter "FullyQualifiedName~Outbound"` → all pass.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Outbox.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxReportTests.cs
git commit -m "feat(outbox): Bridge reports settle rows; missing reports time out as ambiguous" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task C4 — Bridge `DeliveryResultCache` (10-minute LRU)

**Files:** new `src/Cortex.Contained.Bridge/Channels/DeliveryResultCache.cs`;
test `tests/Cortex.Contained.Bridge.Tests/Channels/DeliveryResultCacheTests.cs`.

**Step 1 — failing tests:**
```csharp
using Cortex.Contained.Bridge.Channels;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Bridge.Tests.Channels;

public sealed class DeliveryResultCacheTests
{
    private readonly FakeTimeProvider time = new();

    [Fact]
    public void TryGet_WithinTtl_HitsAfterTtl_Misses()
    {
        var cache = new DeliveryResultCache(this.time, TimeSpan.FromMinutes(10));
        cache.Set("ob_1", new DeliveryOutcome(true, null, null));

        Assert.True(cache.TryGet("ob_1", out var hit));
        Assert.True(hit!.Ok);

        this.time.Advance(TimeSpan.FromMinutes(10));
        Assert.False(cache.TryGet("ob_1", out _));
    }

    [Fact]
    public void Set_OverCapacity_EvictsLeastRecentlyUsed()
    {
        var cache = new DeliveryResultCache(this.time, TimeSpan.FromMinutes(10), capacity: 2);
        cache.Set("a", new DeliveryOutcome(true, null, null));
        cache.Set("b", new DeliveryOutcome(false, DeliveryErrorKind.Rejected, null));
        Assert.True(cache.TryGet("a", out _));

        cache.Set("c", new DeliveryOutcome(true, null, null));

        Assert.True(cache.TryGet("a", out _));
        Assert.False(cache.TryGet("b", out _));
        Assert.True(cache.TryGet("c", out _));
    }
}
```
Run `dotnet test tests/Cortex.Contained.Bridge.Tests --filter "FullyQualifiedName~DeliveryResultCacheTests"` → compile error.

**Step 2 — implement** `Channels/DeliveryResultCache.cs`:
```csharp
using System.Diagnostics.CodeAnalysis;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Bridge.Channels;

/// <summary>A definitive delivery outcome remembered for one outbox id.</summary>
/// <param name="Ok">The channel accepted it.</param>
/// <param name="ErrorKind">Failure class when not ok.</param>
/// <param name="ProactiveResult">The client result returned for a proactive message (null for replies/notices).</param>
internal sealed record DeliveryOutcome(bool Ok, DeliveryErrorKind? ErrorKind, ProactiveMessageResult? ProactiveResult);

/// <summary>
/// Bounded LRU of <c>OutboxId → outcome</c> with a TTL (spec A3): a repeated <c>OutboxId</c> (an agent retry after a
/// reconnect) gets the cached answer instead of a second send. Only definitive outcomes are stored.
/// </summary>
internal sealed class DeliveryResultCache
{
    private readonly TimeProvider time;
    private readonly TimeSpan ttl;
    private readonly int capacity;
    private readonly Dictionary<string, LinkedListNode<Entry>> index = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> order = new();
    private readonly Lock gate = new();

    public DeliveryResultCache(TimeProvider time, TimeSpan ttl, int capacity = 1024)
    {
        this.time = time;
        this.ttl = ttl;
        this.capacity = Math.Max(1, capacity);
    }

    /// <summary>The outcome stored for <paramref name="outboxId"/> within the TTL.</summary>
    public bool TryGet(string outboxId, [NotNullWhen(true)] out DeliveryOutcome? outcome)
    {
        lock (this.gate)
        {
            if (this.index.TryGetValue(outboxId, out var node))
            {
                if (this.time.GetUtcNow() - node.Value.StoredAt < this.ttl)
                {
                    this.order.Remove(node);
                    this.order.AddFirst(node);
                    outcome = node.Value.Outcome;
                    return true;
                }

                this.order.Remove(node);
                this.index.Remove(outboxId);
            }
        }

        outcome = null;
        return false;
    }

    /// <summary>Stores (or refreshes) <paramref name="outcome"/>, evicting the least recently used entry when full.</summary>
    public void Set(string outboxId, DeliveryOutcome outcome)
    {
        lock (this.gate)
        {
            if (this.index.Remove(outboxId, out var existing))
            {
                this.order.Remove(existing);
            }

            this.index[outboxId] = this.order.AddFirst(new Entry(outboxId, outcome, this.time.GetUtcNow()));
            while (this.index.Count > this.capacity)
            {
                var last = this.order.Last!;
                this.order.RemoveLast();
                this.index.Remove(last.Value.OutboxId);
            }
        }
    }

    private sealed record Entry(string OutboxId, DeliveryOutcome Outcome, DateTimeOffset StoredAt);
}
```
Run the filter → passes.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Bridge/Channels/DeliveryResultCache.cs tests/Cortex.Contained.Bridge.Tests/Channels/DeliveryResultCacheTests.cs
git commit -m "feat(bridge): delivery result LRU for outbox retries" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task C5 — Bridge reports deliveries, classifies proactive failures, suppresses duplicates

**Files:** `src/Cortex.Contained.Bridge/Hub/HubClient.cs`, `src/Cortex.Contained.Bridge/Channels/HubMessageDispatcher.cs`;
test `tests/Cortex.Contained.Bridge.Tests/HubMessageDispatcherTests.cs`.

**Step 1 — failing tests.** In `HubMessageDispatcherTests` add the field
`private readonly List<DeliveryReportMessage> _reports = [];` and, at the end of the constructor,
```csharp
        _dispatcher.DeliveryReporter = (_, report) =>
        {
            lock (_reports)
            {
                _reports.Add(report);
            }

            return Task.CompletedTask;
        };
```
Add tests and a helper (next to `RaiseErrorEventOn`):
```csharp
    private static async Task RaiseResponseCompleteOn(HubClient client, ResponseCompleteMessage response)
    {
        var eventField = typeof(HubClient).GetField(nameof(HubClient.OnResponseComplete), BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(eventField);
        await (Task)((Delegate)eventField!.GetValue(client)!).DynamicInvoke(response)!;
    }

    private static ResponseCompleteMessage Reply(string? outboxId = "ob_1") =>
        new() { ConversationId = "webchat-default", MessageId = "m1", FullText = "hi", OutboxId = outboxId };

    [Fact]
    public async Task OnResponseComplete_Sent_ReportsOk()
    {
        var channel = CreateMockChannel("webchat-default");
        channel.SendMessageAsync(Arg.Any<OutboundMessage>(), Arg.Any<CancellationToken>()).Returns(new SendResult { Success = true });
        _channelManager.RegisterChannel(channel);

        await RaiseResponseCompleteOn(_hubClient, Reply());

        var report = Assert.Single(_reports);
        Assert.Equal("ob_1", report.OutboxId);
        Assert.True(report.Ok);
        Assert.Null(report.ErrorKind);
    }

    [Fact]
    public async Task OnResponseComplete_SendFails_ReportsRejected()
    {
        var channel = CreateMockChannel("webchat-default");
        channel.SendMessageAsync(Arg.Any<OutboundMessage>(), Arg.Any<CancellationToken>()).Returns(new SendResult { Success = false, ErrorMessage = "nope" });
        _channelManager.RegisterChannel(channel);

        await RaiseResponseCompleteOn(_hubClient, Reply());

        var report = Assert.Single(_reports);
        Assert.False(report.Ok);
        Assert.Equal(DeliveryErrorKind.Rejected, report.ErrorKind);
    }

    [Fact]
    public async Task OnResponseComplete_UnknownChannel_ReportsNotFound()
    {
        await RaiseResponseCompleteOn(_hubClient, Reply());

        Assert.Equal(DeliveryErrorKind.NotFound, Assert.Single(_reports).ErrorKind);
    }

    [Fact]
    public async Task OnResponseComplete_DuplicateOutboxId_SentOnce_ReportedTwice()
    {
        var channel = CreateMockChannel("webchat-default");
        channel.SendMessageAsync(Arg.Any<OutboundMessage>(), Arg.Any<CancellationToken>()).Returns(new SendResult { Success = true });
        _channelManager.RegisterChannel(channel);

        await RaiseResponseCompleteOn(_hubClient, Reply());
        await RaiseResponseCompleteOn(_hubClient, Reply());

        await channel.Received(1).SendMessageAsync(Arg.Any<OutboundMessage>(), Arg.Any<CancellationToken>());
        Assert.Equal(2, _reports.Count);
        Assert.All(_reports, r => Assert.True(r.Ok));
    }

    [Fact]
    public async Task OnResponseComplete_WithoutOutboxId_NoReport()
    {
        var channel = CreateMockChannel("webchat-default");
        channel.SendMessageAsync(Arg.Any<OutboundMessage>(), Arg.Any<CancellationToken>()).Returns(new SendResult { Success = true });
        _channelManager.RegisterChannel(channel);

        await RaiseResponseCompleteOn(_hubClient, Reply(outboxId: null));

        Assert.Empty(_reports);
    }

    [Fact]
    public async Task OnProactiveMessage_DuplicateOutboxId_ReturnsCachedResultWithoutResending()
    {
        var channel = CreateMockChannel("discord-dm", ChannelType.Discord);
        channel.SendMessageAsync(Arg.Any<OutboundMessage>(), Arg.Any<CancellationToken>()).Returns(new SendResult { Success = true });
        _channelManager.RegisterChannel(channel);
        var message = new ProactiveMessage { Text = "hi", ChannelId = "discord-dm", OutboxId = "ob_p" };

        var first = await RaiseProactiveMessageEvent(message);
        var second = await RaiseProactiveMessageEvent(message);

        Assert.True(first.Success);
        Assert.True(second.Success);
        await channel.Received(1).SendMessageAsync(Arg.Any<OutboundMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnProactiveMessage_ChannelReconnecting_TransientAndNothingSent()
    {
        var channel = CreateMockChannel("discord-dm", ChannelType.Discord);
        channel.Status.Returns(ChannelStatus.Reconnecting);
        _channelManager.RegisterChannel(channel);

        var result = await RaiseProactiveMessageEvent(new ProactiveMessage { Text = "hi", ChannelId = "discord-dm", OutboxId = "ob_t" });

        Assert.False(result.Success);
        Assert.Equal(DeliveryErrorKind.Transient, result.ErrorKind);
        await channel.DidNotReceive().SendMessageAsync(Arg.Any<OutboundMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OnProactiveMessage_UnknownChannel_NotFoundErrorKind()
    {
        var result = await RaiseProactiveMessageEvent(new ProactiveMessage { Text = "hi", ChannelId = "nope" });

        Assert.Equal(DeliveryErrorKind.NotFound, result.ErrorKind);
    }
```
Run `dotnet test tests/Cortex.Contained.Bridge.Tests --filter "FullyQualifiedName~HubMessageDispatcherTests"` → compile errors.

**Step 2 — implement.**
`HubClient.cs` (next to `ProvideRerankerGrantAsync`):
```csharp
    /// <summary>
    /// Fire-and-forget delivery report (D17). Uses <c>SendAsync</c>: it is called from inside client <c>On</c>
    /// handlers, where awaiting an invocation result would block the receive loop. No-op when disconnected.
    /// </summary>
    public async Task ReportDeliveryAsync(DeliveryReportMessage report, CancellationToken cancellationToken)
    {
        if (!this.IsConnected)
        {
            return;
        }

        await this.connection!.SendAsync(nameof(IAgentHub.ReportDelivery), report, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Advertise this Bridge's capabilities (called on every connect).</summary>
    public async Task ProvideBridgeCapabilitiesAsync(BridgeCapabilities capabilities, CancellationToken cancellationToken)
    {
        EnsureConnected();
        await this.connection!.InvokeAsync(
            nameof(IAgentHub.ProvideBridgeCapabilities),
            capabilities,
            cancellationToken).ConfigureAwait(false);
    }
```
`HubMessageDispatcher.cs`:
1. Fields/properties:
```csharp
    /// <summary>Outcomes per outbox id, so an agent retry is answered without a second send.</summary>
    private readonly DeliveryResultCache deliveryResults = new(TimeProvider.System, TimeSpan.FromMinutes(10));

    /// <summary>Sends a delivery report to the tenant's agent (test seam; production uses <see cref="HubClient.ReportDeliveryAsync"/>).</summary>
    internal Func<HubClient, DeliveryReportMessage, Task> DeliveryReporter { get; set; } =
        static (client, report) => client.ReportDeliveryAsync(report, CancellationToken.None);
```
2. `WireHubClient`: pass the client to the outbound handlers:
```csharp
        client.OnResponseComplete += response => this.OnAgentResponseCompleteAsync(response, tenantId, client);
        client.OnError += agentError => this.OnAgentErrorAsync(agentError, tenantId, client);
        client.OnProactiveMessage += message => this.OnProactiveMessageAsync(message, tenantId);
```
3. `OnAgentResponseCompleteAsync` becomes a wrapper; the old body moves into `DeliverResponseAsync`:
```csharp
    private async Task OnAgentResponseCompleteAsync(ResponseCompleteMessage response, string tenantId, HubClient client)
    {
        if (response.OutboxId is { } repeatId && this.deliveryResults.TryGet(repeatId, out var cached))
        {
            // An agent retry of something already handled: never send twice, repeat the answer.
            await this.ReportAsync(client, repeatId, cached.Ok, cached.ErrorKind).ConfigureAwait(false);
            return;
        }

        var (ok, errorKind) = await this.DeliverResponseAsync(response, tenantId).ConfigureAwait(false);
        await this.RememberAndReportAsync(client, response.OutboxId, ok, errorKind).ConfigureAwait(false);
    }

    private async Task<(bool Ok, DeliveryErrorKind? ErrorKind)> DeliverResponseAsync(ResponseCompleteMessage response, string tenantId)
    {
        try
        {
            // …existing body of OnAgentResponseCompleteAsync, with these changes:
            //   channel not found:   this.LogOutboundSendFailed(...); return (false, DeliveryErrorKind.NotFound);
            //   streaming channel:   await FinalizeStreamingAsync(...); this.streamingTextAccumulator.TryRemove(...); return (true, null);
            //   non-streaming:       var result = await channel.SendMessageAsync(...);
            //                        if (!result.Success) { this.LogOutboundSendFailed(...); }
            //                        this.streamingTextAccumulator.TryRemove(...);
            //                        return result.Success ? (true, null) : (false, DeliveryErrorKind.Rejected);
        }
        catch (Exception ex)
        {
            this.LogOutboundSendFailed(response.ConversationId, ex.Message);
            return (false, DeliveryErrorKind.Rejected);
        }
    }
```
4. `OnAgentErrorAsync(AgentErrorMessage agentError, string tenantId, HubClient client)`: same pattern — cache check on
   `agentError.OutboxId` at the top; move the body into `DeliverErrorAsync(agentError, tenantId)` returning
   `(false, NotFound)` when the channel is missing, `(true, null)` after `SendMessageAsync` (keep ignoring its result as
   today → treat a returned `SendResult` with `Success == false` as `(false, Rejected)`), `(false, Rejected)` on exception;
   then `await this.RememberAndReportAsync(client, agentError.OutboxId, ok, errorKind)`.
5. `OnProactiveMessageAsync`: at the top
```csharp
        if (message.OutboxId is { } repeatId && this.deliveryResults.TryGet(repeatId, out var cached) && cached.ProactiveResult is { } previous)
        {
            return previous;
        }

        var result = await this.SendProactiveAsync(message, tenantId).ConfigureAwait(false);
        if (message.OutboxId is { } outboxId && result.ErrorKind != DeliveryErrorKind.Transient)
        {
            this.deliveryResults.Set(outboxId, new DeliveryOutcome(result.Success, result.ErrorKind, result));
        }

        return result;
```
   and move the old body into `private async Task<ProactiveMessageResult> SendProactiveAsync(ProactiveMessage message, string tenantId)` with:
   - "No target channel" result: add `ErrorKind = DeliveryErrorKind.Rejected`;
   - "Channel '…' not found" result: add `ErrorKind = DeliveryErrorKind.NotFound`;
   - right after the channel lookup succeeds, before `this.LogProactiveMessage(...)`:
```csharp
            if (channel.Status is ChannelStatus.Connecting or ChannelStatus.Reconnecting)
            {
                // Nothing is sent, so the agent may safely retry with backoff.
                var reconnecting = $"Channel '{channel.ChannelId}' is reconnecting; try again shortly.";
                this.LogProactiveMessageFailed(reconnecting);
                return new ProactiveMessageResult { Success = false, Error = reconnecting, ErrorKind = DeliveryErrorKind.Transient };
            }
```
   - the delivery-failed and exception results: add `ErrorKind = DeliveryErrorKind.Rejected`.
6. Helpers:
```csharp
    private async Task RememberAndReportAsync(HubClient client, string? outboxId, bool ok, DeliveryErrorKind? errorKind)
    {
        if (outboxId is null)
        {
            return;
        }

        this.deliveryResults.Set(outboxId, new DeliveryOutcome(ok, errorKind, null));
        await this.ReportAsync(client, outboxId, ok, errorKind).ConfigureAwait(false);
    }

    private async Task ReportAsync(HubClient client, string outboxId, bool ok, DeliveryErrorKind? errorKind)
    {
        try
        {
            await this.DeliveryReporter(client, new DeliveryReportMessage { OutboxId = outboxId, Ok = ok, ErrorKind = ok ? null : errorKind }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.LogDeliveryReportFailed(outboxId, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Delivery report for {OutboxId} could not be sent: {ErrorMessage}")]
    private partial void LogDeliveryReportFailed(string outboxId, string errorMessage);
```
(The Bridge already uses unfiltered `catch (Exception ex)` in this class; keep the same style.)

Run the filter → all pass (old proactive tests unchanged: mock channels report `ChannelStatus.Connected`).

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Bridge/Hub/HubClient.cs src/Cortex.Contained.Bridge/Channels/HubMessageDispatcher.cs tests/Cortex.Contained.Bridge.Tests/HubMessageDispatcherTests.cs
git commit -m "feat(bridge): report deliveries, classify proactive failures, answer retries from cache" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task C6 — Bridge advertises `SupportsDeliveryReports` on connect

**Files:** `src/Cortex.Contained.Bridge/Hosting/CredentialsPusher.cs`;
test `tests/Cortex.Contained.Bridge.Tests/Hosting/CredentialsPusherCapabilitiesTests.cs`.

**Step 1 — failing test:**
```csharp
using Cortex.Contained.Bridge.Hosting;
using Cortex.Contained.Bridge.RemoteServices;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Bridge.Tests.Hosting;

public sealed class CredentialsPusherCapabilitiesTests
{
    private static CredentialsPusher Pusher() => new(
        tenantRouter: null!,
        config: new BridgeConfig(),
        httpClientFactory: null!,
        secretManager: null!,
        modelCatalog: null!,
        resolver: new RemoteServiceResolver(),
        tokenRefreshService: null!,
        logger: NullLogger<CredentialsPusher>.Instance);

    [Fact]
    public async Task PushCapabilities_EveryTenantGetsDeliveryReports_FailuresIsolated()
    {
        var ok = new FakeTarget("default");
        var failing = new FakeTarget("old-agent") { Throw = true };
        var ok2 = new FakeTarget("t2");

        await Pusher().PushBridgeCapabilitiesToTargetsAsync(CredentialsPusher.Capabilities, [ok, failing, ok2], CancellationToken.None);

        Assert.True(ok.Received!.SupportsDeliveryReports);
        Assert.True(ok2.Received!.SupportsDeliveryReports);
    }

    private sealed class FakeTarget(string tenantId) : IBridgeCapabilitiesPushTarget
    {
        public string TenantId { get; } = tenantId;

        public bool Throw { get; init; }

        public BridgeCapabilities? Received { get; private set; }

        public Task ProvideBridgeCapabilitiesAsync(BridgeCapabilities capabilities, CancellationToken cancellationToken)
        {
            this.Received = capabilities;
            return this.Throw ? throw new InvalidOperationException("method not found on an older agent") : Task.CompletedTask;
        }
    }
}
```
Run `--filter "FullyQualifiedName~CredentialsPusherCapabilitiesTests"` (Bridge tests) → compile error.

**Step 2 — implement** in `CredentialsPusher.cs`:
```csharp
    /// <summary>What this Bridge supports (spec Part C handshake).</summary>
    internal static BridgeCapabilities Capabilities { get; } = new() { SupportsDeliveryReports = true };

    /// <summary>
    /// Advertises <see cref="Capabilities"/> to every connected tenant's agent. An older agent without the hub method
    /// fails per tenant and stays in legacy ack mode.
    /// </summary>
    public Task PushBridgeCapabilitiesAsync(CancellationToken cancellationToken)
    {
        var targets = this.tenantRouter.GetConnectedTenantIds()
            .Select(tenantId => (tenantId, client: this.tenantRouter.GetClient(tenantId)))
            .Where(t => t.client?.IsConnected == true)
            .Select(t => (IBridgeCapabilitiesPushTarget)new BridgeCapabilitiesPushTarget(t.tenantId, t.client!))
            .ToList();
        return this.PushBridgeCapabilitiesToTargetsAsync(Capabilities, targets, cancellationToken);
    }

    /// <summary>Pushes <paramref name="capabilities"/> to each target, isolating per-tenant failures (testable seam).</summary>
    internal async Task PushBridgeCapabilitiesToTargetsAsync(
        BridgeCapabilities capabilities, IReadOnlyList<IBridgeCapabilitiesPushTarget> targets, CancellationToken cancellationToken)
    {
        foreach (var target in targets)
        {
            try
            {
                await target.ProvideBridgeCapabilitiesAsync(capabilities, cancellationToken).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Individual tenant failures (e.g. an older agent) should not block others
            catch (Exception ex)
            {
                this.LogCapabilitiesPushFailed(target.TenantId, ex.Message);
            }
#pragma warning restore CA1031
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bridge capabilities push to tenant '{TenantId}' failed (agent stays in legacy ack mode): {Error}")]
    private partial void LogCapabilitiesPushFailed(string tenantId, string error);
```
In `PushCredentialsAsync`, after `await this.PushRerankerGrantAsync(cancellationToken).ConfigureAwait(false);` add
`await this.PushBridgeCapabilitiesAsync(cancellationToken).ConfigureAwait(false);`.
At the bottom of the file, next to `IRerankerGrantPushTarget`:
```csharp
/// <summary>One connected tenant the Bridge capabilities are pushed to (testable without <c>HubClient</c>).</summary>
internal interface IBridgeCapabilitiesPushTarget
{
    /// <summary>The tenant ID, for per-tenant failure logging.</summary>
    string TenantId { get; }

    /// <summary>Pushes the capabilities to this tenant's agent.</summary>
    Task ProvideBridgeCapabilitiesAsync(BridgeCapabilities capabilities, CancellationToken cancellationToken);
}

/// <summary>Adapts a connected <see cref="Hub.HubClient"/> to <see cref="IBridgeCapabilitiesPushTarget"/>.</summary>
internal sealed class BridgeCapabilitiesPushTarget : IBridgeCapabilitiesPushTarget
{
    private readonly Hub.HubClient client;

    public BridgeCapabilitiesPushTarget(string tenantId, Hub.HubClient client)
    {
        this.TenantId = tenantId;
        this.client = client;
    }

    public string TenantId { get; }

    public Task ProvideBridgeCapabilitiesAsync(BridgeCapabilities capabilities, CancellationToken cancellationToken)
        => this.client.ProvideBridgeCapabilitiesAsync(capabilities, cancellationToken);
}
```
Run the filter → passes.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Bridge/Hosting/CredentialsPusher.cs tests/Cortex.Contained.Bridge.Tests/Hosting/CredentialsPusherCapabilitiesTests.cs
git commit -m "feat(bridge): advertise delivery-report support on every connect" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task C7 — Part C docs and related-tests run

1. `docs/api-reference.md` is REST-only — no change. `docs/architecture.md`: in the Bridge↔agent SignalR section list
   `ReportDelivery` / `ProvideBridgeCapabilities` and the `OutboxId` fields; describe version skew (old Bridge → legacy,
   old agent → capabilities push fails per tenant and is logged).
2. `docs/event-log.md` outbox section: `ackMode: report`, ack timeout → `delivery_unknown{reason:timeout}`, late reports
   settle ambiguous rows (D20), the Bridge LRU and `ErrorKind` classification (D19), D16, D17.
3. Rollout note (spec C3) in `docs/self-update.md`: Self-Update deploys Bridge + image together; the handshake covers skew.

Run:
```powershell
dotnet build cortex-contained.sln
dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~Outbound|FullyQualifiedName~AgentHub|FullyQualifiedName~BridgeClientAccessor|FullyQualifiedName~ProactiveMessageDispatcher|FullyQualifiedName~TurnResponseDelivery"
dotnet test tests/Cortex.Contained.Bridge.Tests --filter "FullyQualifiedName~HubMessageDispatcher|FullyQualifiedName~DeliveryResultCache|FullyQualifiedName~CredentialsPusher|FullyQualifiedName~HubClient"
```
Commit:
```powershell
git add docs/architecture.md docs/event-log.md docs/self-update.md
git commit -m "docs(outbox): Bridge delivery reports, handshake and version skew" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

# Part D — reply rule: `no_reply`, one nudge, fallbacks, `reply_outcome`

## Task D1 — `MessageSourceBehavior.RequiresReplyOutcome`

**Files:** `src/Cortex.Contained.Agent.Host/Agent/MessageSourceBehavior.cs`; test `Agent/MessageSourceBehaviorTests.cs`.

**Step 1 — failing test** (append to `MessageSourceBehaviorTests`):
```csharp
    [Theory]
    [InlineData(AgentMessageSource.User, true)]
    [InlineData(AgentMessageSource.ScheduledTask, false)]
    [InlineData(AgentMessageSource.SessionTimer, false)]
    [InlineData(AgentMessageSource.SubagentCompletion, false)]
    [InlineData(AgentMessageSource.CodingAgentInjection, false)]
    public void For_RequiresReplyOutcome_OnlyForDirectedOwnerMessages(AgentMessageSource source, bool expected)
        => Assert.Equal(expected, MessageSourceBehavior.For(source).RequiresReplyOutcome);
```
Run `--filter "FullyQualifiedName~MessageSourceBehaviorTests"` → compile error.

**Step 2 — implement.** Add the record parameter `bool RequiresReplyOutcome = false` after `bool RecordsOutcomeInConversation = false`
and set `RequiresReplyOutcome: true` in the `AgentMessageSource.User` arm (with the comment
`// A directed owner message (the Bridge already filters to DMs, mentions and voice) must end with exactly one recorded outcome.`).
Run → passes.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Agent/MessageSourceBehavior.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/MessageSourceBehaviorTests.cs
git commit -m "feat(reply-rule): only directed owner messages carry a reply obligation" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task D2 — `ReplyRuleOptions`, `ReplyObligation`, `ReplyRule`

**Files (new):** `src/Cortex.Contained.Agent.Host/Agent/ReplyRuleOptions.cs`, `Agent/ReplyObligation.cs`, `Agent/ReplyRule.cs`;
modified `Tools/IAgentTool.cs` (`ToolExecutionContext.Reply`); test `tests/Cortex.Contained.Agent.Host.Tests/Agent/ReplyRuleTests.cs`.

**Step 1 — failing tests:**
```csharp
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

public sealed class ReplyRuleTests
{
    private static readonly ReplyRuleOptions Options = new();

    private static ReplyObligation Directed() => new(directed: true, enforced: true);

    [Fact]
    public void ShouldNudge_OnlyOncePerEnforcedDirectedTurn()
    {
        var obligation = Directed();
        Assert.True(ReplyRule.ShouldNudge(obligation, Options));

        obligation.MarkNudged();

        Assert.False(ReplyRule.ShouldNudge(obligation, Options));
        Assert.False(ReplyRule.ShouldNudge(new ReplyObligation(directed: true, enforced: false), Options));
        Assert.False(ReplyRule.ShouldNudge(new ReplyObligation(directed: false, enforced: true), Options));
        Assert.False(ReplyRule.ShouldNudge(Directed(), new ReplyRuleOptions { Nudge = false }));
    }

    [Fact]
    public void ShouldNudge_NotAfterNoReplyOrReply()
    {
        var silent = Directed();
        silent.RequestNoReply("ack_only");
        var replied = Directed();
        replied.MarkReplied(new OutboxResult("ob_1", OutboxState.Sent, 1));

        Assert.False(ReplyRule.ShouldNudge(silent, Options));
        Assert.False(ReplyRule.ShouldNudge(replied, Options));
    }

    [Fact]
    public void InsertNudge_GoesBeforeTrailingStateTail_OtherwiseLast()
    {
        var withTail = new List<LlmMessage>
        {
            new() { Role = "user", Content = "hi" },
            new() { Role = "user", Content = "<state_snapshot>", MessageType = LlmMessageType.StateTail },
        };
        var withoutTail = new List<LlmMessage> { new() { Role = "user", Content = "hi" } };

        ReplyRule.InsertNudge(withTail);
        ReplyRule.InsertNudge(withoutTail);

        Assert.Equal(ReplyRule.NudgeText, withTail[1].Content);
        Assert.Equal(LlmMessageType.StateTail, withTail[2].MessageType);
        Assert.Equal(ReplyRule.NudgeText, withoutTail[^1].Content);
    }

    [Fact]
    public void Decide_ReplyWinsAndFailedReplyIsReported()
    {
        var replied = Directed();
        replied.RequestNoReply("other");
        replied.MarkReplied(new OutboxResult("ob_1", OutboxState.Delivered, 1));
        var failed = Directed();
        failed.MarkReplied(new OutboxResult("ob_2", OutboxState.Failed, 2));

        Assert.Equal(new ReplyDecision(ReplyOutcomes.Replied, ReplyFallbackAction.None), ReplyRule.Decide(replied, ReplyTurnEnd.Completed));
        Assert.Equal(ReplyOutcomes.ReplyFailed, ReplyRule.Decide(failed, ReplyTurnEnd.Cancelled).Outcome);
    }

    [Fact]
    public void Decide_WithoutReply_FollowsSpecOrder()
    {
        var segment = Directed();
        segment.MarkSegmentDelivered();
        var text = Directed();
        text.RecordUndeliveredText("partial");
        var silent = Directed();
        silent.RequestNoReply("ack_only");
        silent.MarkSegmentDelivered();

        Assert.Equal(ReplyOutcomes.Cancelled, ReplyRule.Decide(Directed(), ReplyTurnEnd.Cancelled).Outcome);
        Assert.Equal(ReplyOutcomes.ErrorNotice, ReplyRule.Decide(segment, ReplyTurnEnd.Errored).Outcome);
        Assert.Equal(ReplyOutcomes.NoReply, ReplyRule.Decide(silent, ReplyTurnEnd.Completed).Outcome);
        Assert.Equal(ReplyOutcomes.SegmentOnly, ReplyRule.Decide(segment, ReplyTurnEnd.Completed).Outcome);
        Assert.Equal(new ReplyDecision(ReplyOutcomes.FallbackText, ReplyFallbackAction.SendUndeliveredText), ReplyRule.Decide(text, ReplyTurnEnd.Completed));
        Assert.Equal(new ReplyDecision(ReplyOutcomes.FallbackNotice, ReplyFallbackAction.SendNotice), ReplyRule.Decide(Directed(), ReplyTurnEnd.Completed));
    }

    [Fact]
    public void FallbackNoticeFor_VoiceUsesShortNotice()
    {
        Assert.Equal("Done.", ReplyRule.FallbackNoticeFor(Options, isVoice: true));
        Assert.Equal(Options.FallbackNotice, ReplyRule.FallbackNoticeFor(Options, isVoice: false));
    }

    [Fact]
    public void TryClaimOutcome_TrueExactlyOnce()
    {
        var obligation = Directed();

        Assert.True(obligation.TryClaimOutcome());
        Assert.False(obligation.TryClaimOutcome());
    }
}
```
Run `--filter "FullyQualifiedName~ReplyRuleTests"` → compile error.

**Step 2 — implement.** `Agent/ReplyRuleOptions.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>Reply rule settings, bound from <c>Agent:ReplyRule</c> (spec C2).</summary>
public sealed class ReplyRuleOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "Agent:ReplyRule";

    /// <summary>Directed turns carry a reply obligation (nudge, fallback, <c>reply_outcome</c>).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>One ephemeral nudge before falling back.</summary>
    public bool Nudge { get; set; } = true;

    /// <summary>Sent when a directed turn ends with nothing for the owner.</summary>
    public string FallbackNotice { get; set; } = "I finished working on that but didn't write a reply — ask me if you want the details.";

    /// <summary>Voice variant of <see cref="FallbackNotice"/>.</summary>
    public string VoiceFallbackNotice { get; set; } = "Done.";
}
```
`Agent/ReplyObligation.cs`:
```csharp
using Cortex.Contained.Agent.Host.Outbound;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>
/// Reply bookkeeping of one turn (spec Part B): whether the owner is owed an outcome, and what the turn has done
/// about it. Shared through <see cref="Tools.ToolExecutionContext.Reply"/>; mutated only on the turn's lane (tool calls
/// run sequentially).
/// </summary>
public sealed class ReplyObligation
{
    private readonly List<string> merged = [];
    private int outcomeClaimed;

    /// <param name="directed">The turn answers a directed owner message.</param>
    /// <param name="enforced">The reply rule is enabled.</param>
    /// <param name="userMessageRowId">Stored row of the directed message (causation of <c>reply_outcome</c>); 0 when none.</param>
    public ReplyObligation(bool directed, bool enforced, long userMessageRowId = 0)
    {
        this.Directed = directed;
        this.Required = directed && enforced;
        this.UserMessageRowId = userMessageRowId;
    }

    /// <summary>The turn answers a directed owner message.</summary>
    public bool Directed { get; }

    /// <summary>Directed and the reply rule is on: nudge, fallback and outcome recording apply.</summary>
    public bool Required { get; }

    /// <summary>Stored row of the directed message; 0 when none.</summary>
    public long UserMessageRowId { get; }

    /// <summary><c>no_reply</c> was called.</summary>
    public bool NoReplyRequested { get; private set; }

    /// <summary>The <c>no_reply</c> reason (enum value only, never the note).</summary>
    public string? NoReplyReason { get; private set; }

    /// <summary>Text accompanied <c>no_reply</c> and was delivered instead.</summary>
    public bool NoReplyOverridden { get; private set; }

    /// <summary>A pre-tool segment reached (or may have reached) the owner.</summary>
    public bool SegmentDelivered { get; private set; }

    /// <summary>The nudge was used.</summary>
    public bool Nudged { get; private set; }

    /// <summary>Assistant text that was never delivered (nudge-round text that came with skipped tool calls).</summary>
    public string? UndeliveredText { get; private set; }

    /// <summary>The turn's reply send, once made.</summary>
    public OutboxResult? Reply { get; private set; }

    /// <summary>LLM calls made by the turn.</summary>
    public int Rounds { get; private set; }

    /// <summary>Correlation ids of directed messages merged into this turn mid-flight.</summary>
    public IReadOnlyList<string> MergedCorrelationIds => this.merged;

    /// <summary>Records a <c>no_reply</c> call.</summary>
    public void RequestNoReply(string reason)
    {
        this.NoReplyRequested = true;
        this.NoReplyReason = reason;
    }

    /// <summary>Text won over <c>no_reply</c>.</summary>
    public void MarkNoReplyOverridden() => this.NoReplyOverridden = true;

    /// <summary>A segment reached the owner.</summary>
    public void MarkSegmentDelivered() => this.SegmentDelivered = true;

    /// <summary>The nudge was spent.</summary>
    public void MarkNudged() => this.Nudged = true;

    /// <summary>Keeps undelivered assistant text for the fallback.</summary>
    public void RecordUndeliveredText(string text) => this.UndeliveredText = text;

    /// <summary>Records the reply send.</summary>
    public void MarkReplied(OutboxResult result) => this.Reply = result;

    /// <summary>Counts one LLM call.</summary>
    public void CountRound() => this.Rounds++;

    /// <summary>A directed message was merged into this turn.</summary>
    public void AddMerged(string correlationId) => this.merged.Add(correlationId);

    /// <summary>True exactly once: the caller records the turn's outcome.</summary>
    public bool TryClaimOutcome() => Interlocked.Exchange(ref this.outcomeClaimed, 1) == 0;
}
```
`Agent/ReplyRule.cs`:
```csharp
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary><c>reply_outcome.outcome</c> values (spec B4).</summary>
public static class ReplyOutcomes
{
    /// <summary>The final text was sent.</summary>
    public const string Replied = "replied";

    /// <summary>The agent chose silence with <c>no_reply</c>.</summary>
    public const string NoReply = "no_reply";

    /// <summary>Only a pre-tool segment reached the owner.</summary>
    public const string SegmentOnly = "segment_only";

    /// <summary>Undelivered assistant text was sent as the reply.</summary>
    public const string FallbackText = "fallback_text";

    /// <summary>The configured fallback notice was sent.</summary>
    public const string FallbackNotice = "fallback_notice";

    /// <summary>An LLM error or doom-loop notice ended the turn.</summary>
    public const string ErrorNotice = "error_notice";

    /// <summary>The reply send failed.</summary>
    public const string ReplyFailed = "reply_failed";

    /// <summary>Stopped (abort, barge-in) before any reply.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>A directed message answered by another message's turn.</summary>
    public const string Merged = "merged";
}

/// <summary>How a turn's generation ended.</summary>
public enum ReplyTurnEnd
{
    /// <summary>Normally (final text, <c>no_reply</c>, nudge round, or round budget).</summary>
    Completed,

    /// <summary>LLM error or doom loop (a notice was sent).</summary>
    Errored,

    /// <summary>Cancelled.</summary>
    Cancelled,
}

/// <summary>What the runtime still has to send to settle the obligation.</summary>
public enum ReplyFallbackAction
{
    /// <summary>Nothing.</summary>
    None,

    /// <summary>Send <see cref="ReplyObligation.UndeliveredText"/> as the reply.</summary>
    SendUndeliveredText,

    /// <summary>Send the fallback notice.</summary>
    SendNotice,
}

/// <summary>The turn-end decision.</summary>
/// <param name="Outcome">A <see cref="ReplyOutcomes"/> value.</param>
/// <param name="Action">What still has to be sent.</param>
public sealed record ReplyDecision(string Outcome, ReplyFallbackAction Action);

/// <summary>Pure reply-rule decisions and texts (spec B2/B3).</summary>
public static class ReplyRule
{
    /// <summary>Name of the built-in <c>no_reply</c> tool.</summary>
    public const string NoReplyToolName = "no_reply";

    /// <summary>The ephemeral nudge (never stored in history or the snapshot).</summary>
    public const string NudgeText =
        "<harness>You ended without replying to the owner. Reply now in plain text, or call no_reply(reason). Do not start new work.</harness>";

    /// <summary>Static system-prompt line (cache-stable), appended when the rule is enabled.</summary>
    public const string SystemPromptNote =
        "\n\nAnswer the owner in plain text. If a message truly needs no answer, call `no_reply(reason)` instead of ending silently.";

    /// <summary>Tool result for calls the nudge round does not execute.</summary>
    public const string SkippedToolResult = "skipped: reply required";

    /// <summary>True for the <c>no_reply</c> tool.</summary>
    public static bool IsNoReply(string toolName) => string.Equals(toolName, NoReplyToolName, StringComparison.Ordinal);

    /// <summary>One nudge per enforced directed turn that has neither replied nor chosen silence.</summary>
    public static bool ShouldNudge(ReplyObligation obligation, ReplyRuleOptions options)
    {
        ArgumentNullException.ThrowIfNull(obligation);
        ArgumentNullException.ThrowIfNull(options);
        return obligation.Required && options.Nudge && !obligation.Nudged && obligation.Reply is null && !obligation.NoReplyRequested;
    }

    /// <summary>Inserts the nudge just before a trailing state tail (so the tail stays last), otherwise at the end.</summary>
    public static void InsertNudge(List<LlmMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var at = messages.Count > 0 && messages[^1].MessageType == LlmMessageType.StateTail ? messages.Count - 1 : messages.Count;
        messages.Insert(at, new LlmMessage { Role = "user", Content = NudgeText });
    }

    /// <summary>The outcome of a turn and the fallback still to send (spec B3 order).</summary>
    public static ReplyDecision Decide(ReplyObligation obligation, ReplyTurnEnd end)
    {
        ArgumentNullException.ThrowIfNull(obligation);
        if (obligation.Reply is { } reply)
        {
            return new ReplyDecision(reply.State == OutboxState.Failed ? ReplyOutcomes.ReplyFailed : ReplyOutcomes.Replied, ReplyFallbackAction.None);
        }

        return end switch
        {
            ReplyTurnEnd.Cancelled => new ReplyDecision(ReplyOutcomes.Cancelled, ReplyFallbackAction.None),
            ReplyTurnEnd.Errored => new ReplyDecision(ReplyOutcomes.ErrorNotice, ReplyFallbackAction.None),
            _ when obligation.NoReplyRequested => new ReplyDecision(ReplyOutcomes.NoReply, ReplyFallbackAction.None),
            _ when obligation.SegmentDelivered => new ReplyDecision(ReplyOutcomes.SegmentOnly, ReplyFallbackAction.None),
            _ when obligation.UndeliveredText is { Length: > 0 } => new ReplyDecision(ReplyOutcomes.FallbackText, ReplyFallbackAction.SendUndeliveredText),
            _ => new ReplyDecision(ReplyOutcomes.FallbackNotice, ReplyFallbackAction.SendNotice),
        };
    }

    /// <summary>The fallback notice for the channel kind.</summary>
    public static string FallbackNoticeFor(ReplyRuleOptions options, bool isVoice)
    {
        ArgumentNullException.ThrowIfNull(options);
        return isVoice ? options.VoiceFallbackNotice : options.FallbackNotice;
    }
}
```
`Tools/IAgentTool.cs`, in `ToolExecutionContext` after `ProactiveMessages`:
```csharp
    /// <summary>The turn's reply obligation; shared by every call of the turn (a fresh, non-directed one by default).</summary>
    public Agent.ReplyObligation Reply { get; init; } = new(directed: false, enforced: false);
```
Run the filter → passes.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Agent/ReplyRuleOptions.cs src/Cortex.Contained.Agent.Host/Agent/ReplyObligation.cs src/Cortex.Contained.Agent.Host/Agent/ReplyRule.cs src/Cortex.Contained.Agent.Host/Tools/IAgentTool.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/ReplyRuleTests.cs
git commit -m "feat(reply-rule): obligation, pure turn-end decisions, nudge and fallback texts" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task D3 — `no_reply` tool

**Files:** new `src/Cortex.Contained.Agent.Host/Tools/BuiltIn/NoReplyTool.cs`; modified `Program.cs`,
`Agent/SubagentRunner.cs`, `Events/ToolPayloadPolicy.cs`; test `tests/Cortex.Contained.Agent.Host.Tests/Tools/NoReplyToolTests.cs`.

**Step 1 — failing tests:**
```csharp
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.Tools.BuiltIn;

namespace Cortex.Contained.Agent.Host.Tests.Tools;

public sealed class NoReplyToolTests
{
    private readonly NoReplyTool tool = new();

    private static ToolExecutionContext Context(bool directed, bool enforced = true) => new()
    {
        ConversationId = "c",
        ChannelId = "webchat-default",
        Reply = new ReplyObligation(directed, enforced),
    };

    [Fact]
    public async Task Execute_DirectedTurn_RecordsReasonOnly()
    {
        var context = Context(directed: true);

        var result = await this.tool.ExecuteAsync("""{"reason":"ack_only","note":"thanks noted"}""", context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(context.Reply.NoReplyRequested);
        Assert.Equal("ack_only", context.Reply.NoReplyReason);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Execute_NoEnforcedObligation_HarmlessNoOp(bool directed, bool enforced)
    {
        var context = Context(directed, enforced);

        var result = await this.tool.ExecuteAsync("""{"reason":"other"}""", context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Nothing to deliver", result.Content, StringComparison.Ordinal);
        Assert.False(context.Reply.NoReplyRequested);
    }

    [Theory]
    [InlineData("""{"reason":"because"}""")]
    [InlineData("""{}""")]
    [InlineData("not json")]
    public async Task Execute_InvalidArguments_Fails(string arguments)
    {
        var context = Context(directed: true);

        var result = await this.tool.ExecuteAsync(arguments, context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.False(context.Reply.NoReplyRequested);
    }
}
```
Run `--filter "FullyQualifiedName~NoReplyToolTests"` → compile error.

**Step 2 — implement** `Tools/BuiltIn/NoReplyTool.cs`:
```csharp
using System.Collections.Frozen;
using System.Text.Json;
using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.Tools.BuiltIn;

/// <summary>
/// <c>no_reply</c> (spec B2): ends a directed turn without answering. Always registered on the main runtime (a stable
/// tool list keeps the prompt cache warm); a no-op on turns without an enforced reply obligation. The optional note is
/// validated by the schema but never stored or logged.
/// </summary>
internal sealed class NoReplyTool : IAgentTool
{
    private static readonly FrozenSet<string> Reasons = FrozenSet.ToFrozenSet(
        ["ack_only", "handled_by_action", "owner_asked_silence", "duplicate", "other"], StringComparer.Ordinal);

    /// <inheritdoc />
    public string Name => ReplyRule.NoReplyToolName;

    /// <inheritdoc />
    public string Description =>
        "End this turn WITHOUT replying to the owner. Use only when the owner's message truly needs no answer: "
        + "a plain acknowledgement, something you already handled with an action, or the owner asked you to stay quiet. "
        + "If you also write text in the same message, the text is sent and this call is ignored.";

    /// <inheritdoc />
    public string ParametersSchema => """
        {"type":"object","properties":{
          "reason":{"type":"string","enum":["ack_only","handled_by_action","owner_asked_silence","duplicate","other"]},
          "note":{"type":"string","maxLength":120}
        },"required":["reason"]}
        """;

    /// <inheritdoc />
    public Task<AgentToolResult> ExecuteAsync(string argumentsJson, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        string? reason;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            reason = document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("reason", out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (JsonException ex)
        {
            return Task.FromResult(AgentToolResult.Fail($"Invalid JSON arguments: {ex.Message}"));
        }

        if (reason is null || !Reasons.Contains(reason))
        {
            return Task.FromResult(AgentToolResult.Fail("reason must be one of: ack_only, handled_by_action, owner_asked_silence, duplicate, other."));
        }

        if (!context.Reply.Required)
        {
            return Task.FromResult(AgentToolResult.Ok("Nothing to deliver: this turn has no reply obligation."));
        }

        context.Reply.RequestNoReply(reason);
        return Task.FromResult(AgentToolResult.Ok("No reply will be sent; the turn ends now."));
    }
}
```
`Program.cs`: after `builder.Services.AddSingleton<IAgentTool>(new SelfNotesWriteTool(selfNotesStore));` add
`builder.Services.AddSingleton<IAgentTool>(new NoReplyTool());`.
`SubagentRunner.cs` `s_excludedTools`: add `"no_reply",        // a subagent has no owner to answer`.
`ToolPayloadPolicy.cs` `metadataOnly`: add `"no_reply"` (its note is free text) after `"send_message", "transfer_session", "revert_transfer",`.

Run `--filter "FullyQualifiedName~NoReplyToolTests|FullyQualifiedName~ToolPayloadPolicy|FullyQualifiedName~SubagentRunner"` → green.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Tools/BuiltIn/NoReplyTool.cs src/Cortex.Contained.Agent.Host/Program.cs src/Cortex.Contained.Agent.Host/Agent/SubagentRunner.cs src/Cortex.Contained.Agent.Host/Events/ToolPayloadPolicy.cs tests/Cortex.Contained.Agent.Host.Tests/Tools/NoReplyToolTests.cs
git commit -m "feat(reply-rule): no_reply tool (main runtime only)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task D4 — `reply_outcome` event recorder

**Files:** new `src/Cortex.Contained.Agent.Host/Events/ReplyOutcomeRecorder.cs`; modified `Events/EventTypes.cs`,
`Events/IEventLog.cs`, `Storage/MessageStore.Events.cs`, `Program.cs`; test `tests/Cortex.Contained.Agent.Host.Tests/Events/ReplyOutcomeRecorderTests.cs`.

**Step 1 — failing tests:**
```csharp
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Events;

public sealed class ReplyOutcomeRecorderTests : IAsyncDisposable
{
    private static readonly string[] AllowedKeys = ["delivery", "into", "nudged", "outboxId", "outcome", "reason", "rounds"];

    private readonly string dir = Path.Combine(Path.GetTempPath(), $"reply-outcome-{Guid.NewGuid():N}");
    private readonly MessageStore store;
    private readonly ReplyOutcomeRecorder recorder;

    public ReplyOutcomeRecorderTests()
    {
        this.store = new MessageStore(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance);
        this.recorder = new ReplyOutcomeRecorder(this.store, TimeProvider.System, NullLogger<ReplyOutcomeRecorder>.Instance);
    }

    public async ValueTask DisposeAsync()
    {
        await this.store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.dir, recursive: true); } catch { /* best effort */ }
    }

    private async Task<EventRecord?> OutcomeAsync(string correlationId)
    {
        string? id;
        await using (var connection = await this.store.OpenReaderAsync(CancellationToken.None))
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT Id FROM Events WHERE IdempotencyKey = @key;";
            cmd.Parameters.AddWithValue("@key", "reply_outcome:" + correlationId);
            id = await cmd.ExecuteScalarAsync() as string;
        }

        return id is null ? null : await this.store.GetAsync(id, CancellationToken.None);
    }

    [Fact]
    public async Task RecordAsync_CausedByUserMessage_ContentFree_OncePerCorrelation()
    {
        var userRow = await this.store.SaveMessageAsync("u", "webchat-default", "user", "secret question", DateTimeOffset.UtcNow);
        var userEvent = await this.store.FindMessageEventIdAsync(userRow, CancellationToken.None);

        var outcome = new ReplyOutcomeEvent("corr-1", "webchat-default", ReplyOutcomes.NoReply)
        {
            Reason = "ack_only",
            Nudged = true,
            Rounds = 2,
            UserMessageRowId = userRow,
        };
        await this.recorder.RecordAsync(outcome, CancellationToken.None);
        await this.recorder.RecordAsync(outcome with { Outcome = ReplyOutcomes.Replied }, CancellationToken.None);

        var recorded = await this.OutcomeAsync("corr-1");
        Assert.Equal(EventTypes.ReplyOutcome, recorded!.Type);
        Assert.Equal(userEvent, recorded.CausationId);
        Assert.Equal(ReplyOutcomes.NoReply, (string?)recorded.Payload["outcome"]);
        Assert.Equal("ack_only", (string?)recorded.Payload["reason"]);
        Assert.All(recorded.Payload.Select(p => p.Key), key => Assert.Contains(key, AllowedKeys));
        Assert.DoesNotContain("secret", recorded.Payload.ToJsonString(), StringComparison.Ordinal);
    }
}
```
Run `--filter "FullyQualifiedName~ReplyOutcomeRecorderTests"` → compile error.

**Step 2 — implement.**
`EventTypes.cs`, after `DeliverySuppressed`:
```csharp
    /// <summary>The single outcome of a directed owner message (content-free; spec B4).</summary>
    public const string ReplyOutcome = "reply_outcome";
```
`IEventLog.cs`:
```csharp
    /// <summary>The first event that describes stored message row <paramref name="messageRowId"/>, or null.</summary>
    Task<string?> FindMessageEventIdAsync(long messageRowId, CancellationToken cancellationToken);
```
`MessageStore.Events.cs` (after `ListOperationAsync`):
```csharp
    /// <inheritdoc />
    public async Task<string?> FindMessageEventIdAsync(long messageRowId, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT Id FROM Events WHERE MessageRowId = @id ORDER BY Seq LIMIT 1;";
        cmd.Parameters.AddWithValue("@id", messageRowId);
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }
```
`Events/ReplyOutcomeRecorder.cs`:
```csharp
using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Events;

/// <summary>One <c>reply_outcome</c> (spec B4). Never carries text: ids, enums and counts only.</summary>
/// <param name="CorrelationId">The directed message (idempotency: one event per correlation id).</param>
/// <param name="ChannelId">Its channel.</param>
/// <param name="Outcome">A <see cref="ReplyOutcomes"/> value.</param>
public sealed record ReplyOutcomeEvent(string CorrelationId, string ChannelId, string Outcome)
{
    /// <summary><c>no_reply</c> reason enum value.</summary>
    public string? Reason { get; init; }

    /// <summary>The nudge was used.</summary>
    public bool Nudged { get; init; }

    /// <summary>LLM calls of the turn.</summary>
    public int Rounds { get; init; }

    /// <summary>Outbox row of the reply/notice, if any.</summary>
    public string? OutboxId { get; init; }

    /// <summary>That row's state when the turn ended.</summary>
    public string? Delivery { get; init; }

    /// <summary>For <c>merged</c>: the correlation id whose turn answered it.</summary>
    public string? Into { get; init; }

    /// <summary>Stored row of the directed message (for the causation link); 0 when none.</summary>
    public long UserMessageRowId { get; init; }
}

/// <summary>Records <c>reply_outcome</c> events and the reply metrics. Best effort: a failed append is logged.</summary>
public sealed partial class ReplyOutcomeRecorder
{
    private readonly IEventLog log;
    private readonly TimeProvider time;
    private readonly ILogger<ReplyOutcomeRecorder> logger;
    private readonly IStorageState? storage;
    private readonly OutboundMetrics? metrics;

    public ReplyOutcomeRecorder(IEventLog log, TimeProvider time, ILogger<ReplyOutcomeRecorder> logger, IStorageState? storage = null, OutboundMetrics? metrics = null)
    {
        this.log = log;
        this.time = time;
        this.logger = logger;
        this.storage = storage;
        this.metrics = metrics;
    }

    /// <summary>Appends <paramref name="outcome"/> (a repeat for the same correlation id is ignored by the event log).</summary>
    public async Task RecordAsync(ReplyOutcomeEvent outcome, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (!string.Equals(outcome.Outcome, ReplyOutcomes.Merged, StringComparison.Ordinal))
        {
            this.metrics?.ReplyOutcome(outcome.Outcome, outcome.Nudged);
        }

        if (this.storage is { CanServeWithoutWaiting: false })
        {
            this.LogRecordSkipped(outcome.Outcome);
            return;
        }

        try
        {
            var causation = outcome.UserMessageRowId > 0
                ? await this.log.FindMessageEventIdAsync(outcome.UserMessageRowId, cancellationToken).ConfigureAwait(false)
                : null;
            var payload = new JsonObject { ["outcome"] = outcome.Outcome, ["nudged"] = outcome.Nudged, ["rounds"] = outcome.Rounds };
            if (outcome.Reason is { } reason)
            {
                payload["reason"] = reason;
            }

            if (outcome.OutboxId is { } outboxId)
            {
                payload["outboxId"] = outboxId;
            }

            if (outcome.Delivery is { } delivery)
            {
                payload["delivery"] = delivery;
            }

            if (outcome.Into is { } into)
            {
                payload["into"] = into;
            }

            await this.log.AppendAsync(
                EventDraft.ForRun(EventTypes.ReplyOutcome, RunScope.Current) with
                {
                    ChannelId = outcome.ChannelId,
                    CausationId = causation,
                    IdempotencyKey = "reply_outcome:" + outcome.CorrelationId,
                    Ts = this.time.GetUtcNow(),
                    Payload = payload,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.LogRecordFailed(outcome.Outcome, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Skipped recording reply_outcome {Outcome}: storage is not open")]
    private partial void LogRecordSkipped(string outcome);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not record reply_outcome {Outcome}: {Error}")]
    private partial void LogRecordFailed(string outcome, string error);
}
```
(If Part B7 was not applied, drop the `OutboundMetrics` parameter/field/call.)
`Program.cs` (next to the outbox registrations):
```csharp
builder.Services.Configure<ReplyRuleOptions>(builder.Configuration.GetSection(ReplyRuleOptions.SectionName));
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Events.ReplyOutcomeRecorder(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventLog>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Events.ReplyOutcomeRecorder>>(),
    sp.GetRequiredService<IStorageState>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.OutboundMetrics>()));
```
Run the filter → passes.

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Events/ReplyOutcomeRecorder.cs src/Cortex.Contained.Agent.Host/Events/EventTypes.cs src/Cortex.Contained.Agent.Host/Events/IEventLog.cs src/Cortex.Contained.Agent.Host/Storage/MessageStore.Events.cs src/Cortex.Contained.Agent.Host/Program.cs tests/Cortex.Contained.Agent.Host.Tests/Events/ReplyOutcomeRecorderTests.cs
git commit -m "feat(reply-rule): content-free reply_outcome event caused by the directed message" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task D5 — the reply rule in `AgentRuntime` (turn-end decision, nudge, fallback, outcomes)

**Files:** `src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs`, `Agent/ToolRoundOutcome.cs`, `Agent/PromptAssembler.cs`,
`Program.cs`; test `tests/Cortex.Contained.Agent.Host.Tests/Agent/AgentRuntimeReplyRuleTests.cs`.

**Step 1 — failing tests:**
```csharp
using System.Collections.Concurrent;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.Tools.BuiltIn;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

/// <summary>Every directed message ends with exactly one recorded outcome (spec Part B) — scripted LLM, real store.</summary>
public sealed class AgentRuntimeReplyRuleTests : IAsyncLifetime
{
    private const string Conversation = "webchat-default";

    private readonly string dir = Path.Combine(Path.GetTempPath(), $"reply-rule-{Guid.NewGuid():N}");
    private readonly MessageStore store;
    private readonly IAgentHubClient client = Substitute.For<IAgentHubClient>();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly IAgentTool work = Substitute.For<IAgentTool>();
    private readonly ConcurrentQueue<Func<IAsyncEnumerable<LlmStreamChunk>>> script = new();
    private readonly List<LlmCompletionRequest> requests = [];
    private readonly TaskCompletionSource gateEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource gateRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ReplyRuleOptions options = new();
    private readonly AgentRuntime runtime;

    public AgentRuntimeReplyRuleTests()
    {
        this.store = new MessageStore(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance);
        this.work.Name.Returns("work");
        this.work.Description.Returns("does work");
        this.work.ParametersSchema.Returns("""{"type":"object","properties":{}}""");
        this.work.ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>()).Returns(AgentToolResult.Ok("worked"));
        var gate = Substitute.For<IAgentTool>();
        gate.Name.Returns("gate");
        gate.Description.Returns("blocks until released");
        gate.ParametersSchema.Returns("""{"type":"object","properties":{}}""");
        gate.ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            this.gateEntered.TrySetResult();
            await this.gateRelease.Task;
            return AgentToolResult.Ok("released");
        });

        this.llm.StreamCompleteAsync(
                Arg.Do<LlmCompletionRequest>(r => { lock (this.requests) { this.requests.Add(r); } }),
                Arg.Any<CancellationToken>())
            .Returns(_ => this.script.TryDequeue(out var next) ? next() : Text("unscripted"));

        var sessionConfig = new SessionConfig();
        var sessions = new AgentSessionStore(sessionConfig, new MemorySettingsStore(), NullLogger<AgentSessionStore>.Instance);
        var activeChannels = new ActiveChannelStore();
        var hubContext = Substitute.For<IHubContext<AgentHub, IAgentHubClient>>();
        var hubClients = Substitute.For<IHubClients<IAgentHubClient>>();
        hubContext.Clients.Returns(hubClients);
        hubClients.Client(Arg.Any<string>()).Returns(this.client);
        var accessor = new BridgeClientAccessor(hubContext);
        accessor.SetConnectionId("conn");
        var recorder = new DeliveryRecorder(this.store, TimeProvider.System, NullLogger<DeliveryRecorder>.Instance);
        var transport = new BridgeOutboundTransport(() => accessor.Client, static () => false, static () => new OutboxOptions(), TimeProvider.System);
        var outbox = new Outbox(this.store, this.store, transport, static () => new OutboxOptions(), TimeProvider.System, NullLogger<Outbox>.Instance, recorder);
        var replyOptions = Substitute.For<IOptionsMonitor<ReplyRuleOptions>>();
        replyOptions.CurrentValue.Returns(this.options);
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());
        this.runtime = new AgentRuntime(
            sessions, this.llm, new ToolRegistry([new NoReplyTool(), this.work, gate], activeChannels, NullLogger<ToolRegistry>.Instance), sessionConfig,
            new AgentMessageChannel(), accessor, activeChannels, Substitute.For<IHttpClientFactory>(), Path.GetTempPath(), this.dir,
            NullLogger<AgentRuntime>.Instance, new ModelProvider(), imageAging,
            messageStore: this.store, deliveries: recorder, outbox: outbox,
            replyRuleOptions: replyOptions,
            replyOutcomes: new ReplyOutcomeRecorder(this.store, TimeProvider.System, NullLogger<ReplyOutcomeRecorder>.Instance));
    }

    public Task InitializeAsync() => this.runtime.StartProcessingAsync(CancellationToken.None);

    public async Task DisposeAsync()
    {
        this.gateRelease.TrySetResult();
        await this.runtime.StopProcessingAsync(CancellationToken.None);
        await this.store.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.dir, recursive: true); } catch { /* best effort */ }
    }

    // ── script helpers ───────────────────────────────────────────────

    private void Script(params Func<IAsyncEnumerable<LlmStreamChunk>>[] steps)
    {
        foreach (var step in steps)
        {
            this.script.Enqueue(step);
        }
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Text(string text)
    {
        await Task.CompletedTask;
        yield return new LlmStreamChunk { ContentDelta = text, IsComplete = true, FinishReason = "stop" };
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Empty()
    {
        await Task.CompletedTask;
        yield return new LlmStreamChunk { IsComplete = true, FinishReason = "stop" };
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Error()
    {
        await Task.CompletedTask;
        yield return new LlmStreamChunk { ErrorMessage = "HTTP 500: boom" };
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Call(string? text, string tool, string arguments)
    {
        await Task.CompletedTask;
        if (text is not null)
        {
            yield return new LlmStreamChunk { ContentDelta = text };
        }

        yield return new LlmStreamChunk { ToolCallDeltas = [new LlmToolCallDelta { Index = 0, Id = "call_1", Name = tool, ArgumentsDelta = arguments }] };
        yield return new LlmStreamChunk { IsComplete = true, FinishReason = "tool_calls" };
    }

    private Task SendAsync(string correlationId, bool isVoice = false) =>
        this.runtime.HandleMessageAsync(
            new HubInboundMessage
            {
                ConversationId = Conversation,
                ChannelId = Conversation,
                SenderIdHash = "h",
                Text = "hello there",
                Timestamp = DateTimeOffset.UtcNow,
                CorrelationId = correlationId,
                IsVoice = isVoice,
            },
            CancellationToken.None);

    private async Task<EventRecord> OutcomeAsync(string correlationId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            string? id;
            await using (var connection = await this.store.OpenReaderAsync(CancellationToken.None))
            await using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT Id FROM Events WHERE IdempotencyKey = @key;";
                cmd.Parameters.AddWithValue("@key", "reply_outcome:" + correlationId);
                id = await cmd.ExecuteScalarAsync() as string;
            }

            if (id is not null)
            {
                return (await this.store.GetAsync(id, CancellationToken.None))!;
            }

            await Task.Delay(25);
        }

        Assert.Fail($"no reply_outcome for {correlationId}");
        return null!;
    }

    private List<ResponseCompleteMessage> Completes() => this.client.ReceivedCalls()
        .Where(c => c.GetMethodInfo().Name == nameof(IAgentHubClient.OnResponseComplete))
        .Select(c => (ResponseCompleteMessage)c.GetArguments()[0]!)
        .ToList();

    private static string? Outcome(EventRecord e) => (string?)e.Payload["outcome"];

    // ── tests ───────────────────────────────────────────────────────

    [Fact]
    public async Task Text_Replied_AndSystemPromptCarriesTheRule()
    {
        this.Script(() => Text("answer"));

        await this.SendAsync("t1");
        var outcome = await this.OutcomeAsync("t1");

        Assert.Equal(ReplyOutcomes.Replied, Outcome(outcome));
        Assert.False((bool)outcome.Payload["nudged"]!);
        Assert.Equal("sent", (string?)outcome.Payload["delivery"]);
        Assert.Equal("answer", Assert.Single(this.Completes()).FullText);
        Assert.Contains("no_reply(reason)", this.requests[0].Messages[0].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyThenText_OneNudge_NeverStoredInHistory()
    {
        this.Script(Empty, () => Text("here you go"));

        await this.SendAsync("t2");
        var outcome = await this.OutcomeAsync("t2");

        Assert.Equal(ReplyOutcomes.Replied, Outcome(outcome));
        Assert.True((bool)outcome.Payload["nudged"]!);
        Assert.DoesNotContain(this.requests[0].Messages, m => m.Content == ReplyRule.NudgeText);
        Assert.Contains(this.requests[1].Messages, m => m.Content == ReplyRule.NudgeText);
        Assert.DoesNotContain(this.runtime.GetOrCreateSessionForTest(Conversation).GetHistory(), m => m.Content == ReplyRule.NudgeText);
    }

    [Fact]
    public async Task EmptyTwice_FallbackNotice()
    {
        this.Script(Empty, Empty);

        await this.SendAsync("t3");

        Assert.Equal(ReplyOutcomes.FallbackNotice, Outcome(await this.OutcomeAsync("t3")));
        Assert.Equal(this.options.FallbackNotice, this.Completes()[^1].FullText);
        Assert.Equal(2, this.requests.Count);
    }

    [Fact]
    public async Task SegmentThenSilence_SegmentOnly_NothingMoreSent()
    {
        this.Script(() => Call("Let me check…", "work", "{}"), Empty, Empty);

        await this.SendAsync("t4");

        Assert.Equal(ReplyOutcomes.SegmentOnly, Outcome(await this.OutcomeAsync("t4")));
        var sent = Assert.Single(this.Completes());
        Assert.True(sent.IsThinking);
    }

    [Fact]
    public async Task NoReply_NothingSent_ReasonRecorded_NoFurtherLlmCall()
    {
        this.Script(() => Call(null, "no_reply", """{"reason":"ack_only"}"""));

        await this.SendAsync("t5");
        var outcome = await this.OutcomeAsync("t5");

        Assert.Equal(ReplyOutcomes.NoReply, Outcome(outcome));
        Assert.Equal("ack_only", (string?)outcome.Payload["reason"]);
        Assert.Empty(this.Completes());
        Assert.Single(this.requests);
    }

    [Fact]
    public async Task TextWithNoReply_TextWins()
    {
        this.Script(() => Call("Sure, noted.", "no_reply", """{"reason":"ack_only"}"""));

        await this.SendAsync("t6");

        Assert.Equal(ReplyOutcomes.Replied, Outcome(await this.OutcomeAsync("t6")));
        var sent = Assert.Single(this.Completes());
        Assert.Equal("Sure, noted.", sent.FullText);
        Assert.False(sent.IsThinking);
        Assert.Single(this.requests);
    }

    [Fact]
    public async Task NudgeRoundTools_NotExecuted_TheirTextBecomesTheReply()
    {
        this.Script(Empty, () => Call("Partial answer.", "work", "{}"));

        await this.SendAsync("t7");

        Assert.Equal(ReplyOutcomes.FallbackText, Outcome(await this.OutcomeAsync("t7")));
        await this.work.DidNotReceive().ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>());
        Assert.Equal("Partial answer.", this.Completes()[^1].FullText);
    }

    [Fact]
    public async Task Voice_UsesVoiceFallbackNotice()
    {
        this.Script(Empty, Empty);

        await this.SendAsync("t8", isVoice: true);

        Assert.Equal(ReplyOutcomes.FallbackNotice, Outcome(await this.OutcomeAsync("t8")));
        Assert.Equal("Done.", this.Completes()[^1].FullText);
    }

    [Fact]
    public async Task LlmError_ErrorNotice()
    {
        this.Script(Error);

        await this.SendAsync("t9");

        Assert.Equal(ReplyOutcomes.ErrorNotice, Outcome(await this.OutcomeAsync("t9")));
    }

    [Fact]
    public async Task MergedDirectedMessage_OneOutcomePerMessage()
    {
        this.Script(() => Call(null, "gate", "{}"), () => Text("Both answered."));

        await this.SendAsync("m1");
        await this.gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await this.SendAsync("m2");
        var session = this.runtime.GetOrCreateSessionForTest(Conversation);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.PendingMessageCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        this.gateRelease.TrySetResult();

        Assert.Equal(ReplyOutcomes.Replied, Outcome(await this.OutcomeAsync("m1")));
        var merged = await this.OutcomeAsync("m2");
        Assert.Equal(ReplyOutcomes.Merged, Outcome(merged));
        Assert.Equal("m1", (string?)merged.Payload["into"]);
    }
}
```
Run `--filter "FullyQualifiedName~AgentRuntimeReplyRuleTests"` → compile errors (`replyRuleOptions`, `replyOutcomes`).

**Step 2 — implement.**

`ToolRoundOutcome.cs` — add:
```csharp
    /// <summary>The turn ends after this round without another LLM call (<c>no_reply</c>, or the nudge round).</summary>
    EndTurn,
```
`PromptAssembler.cs` — constructor gets a trailing `Func<bool>? replyRuleNote = null` (field `private readonly Func<bool>? replyRuleNote;`,
assigned); in `BuildPromptAsync` right after `+ Memory.MemorySources.TruthfulnessRule;`:
```csharp
        if (this.replyRuleNote?.Invoke() == true)
        {
            systemPrompt += ReplyRule.SystemPromptNote;
        }
```
`AgentRuntime.cs`:
1. Fields: `private readonly IOptionsMonitor<ReplyRuleOptions>? replyRuleOptions;` and `private readonly Events.ReplyOutcomeRecorder? replyOutcomes;`.
   Constructor: append `IOptionsMonitor<ReplyRuleOptions>? replyRuleOptions = null, Events.ReplyOutcomeRecorder? replyOutcomes = null`
   after `IOutbox? outbox = null`; assign both at the top of the body (before `new PromptAssembler`), and pass
   `replyRuleNote: () => this.replyRuleOptions?.CurrentValue.Enabled == true` as the last argument of `new PromptAssembler(...)`.
2. Nested type (next to `TurnOutcome`):
```csharp
    /// <summary>How <see cref="ExecuteToolRoundAsync"/> treats the round's text and calls.</summary>
    /// <param name="TextAlreadyDelivered">The round's text was already sent as the reply (it won over <c>no_reply</c>).</param>
    /// <param name="TextRecordId">Its payload row, for tool attribution.</param>
    /// <param name="NudgeRound">The round answered the nudge: only <c>no_reply</c> runs; the turn ends after it.</param>
    private readonly record struct ToolRoundMode(bool TextAlreadyDelivered, long? TextRecordId, bool NudgeRound);
```
3. `ProcessClaimedMessageAsync` — after the `var userMessageSource = …;` line:
```csharp
        // A directed owner message must end with exactly one recorded outcome (spec Part B).
        var replyObligation = new ReplyObligation(
            directed: behavior.RequiresReplyOutcome,
            enforced: this.replyRuleOptions?.CurrentValue.Enabled == true,
            userMessageRowId: userMessageSource);
```
   pass `replyObligation` as the new last argument of `GenerateResponseAsync`. In `catch (OperationCanceledException)` before `throw;`:
```csharp
            await this.RecordReplyOutcomeAsync(replyObligation, message.ChannelId, message.CorrelationId,
                ReplyRule.Decide(replyObligation, ReplyTurnEnd.Cancelled).Outcome, sent: null).ConfigureAwait(false);
```
   In `catch (Exception ex)`, after the inner try/catch that sends the error notice:
```csharp
            await this.RecordReplyOutcomeAsync(replyObligation, message.ChannelId, message.CorrelationId,
                ReplyRule.Decide(replyObligation, ReplyTurnEnd.Errored).Outcome, sent: null).ConfigureAwait(false);
```
4. `GenerateResponseAsync` — new trailing parameter `ReplyObligation? obligation = null`. At the start of the body
   (after the client null check):
```csharp
        var reply = obligation ?? new ReplyObligation(directed: false, enforced: false);
        var replyOptions = this.replyRuleOptions?.CurrentValue ?? new ReplyRuleOptions { Enabled = false };
        var turnEnd = ReplyTurnEnd.Completed;
        var nudgeRound = false;
```
   `turnContext` initializer: add `Reply = reply,`.
   Inside the loop, right after `var messages = await this.promptAssembler.BuildPromptAsync(...)`:
```csharp
            if (nudgeRound)
            {
                // Ephemeral: only this request carries it — never the session history or the snapshot.
                ReplyRule.InsertNudge(messages);
            }

            reply.CountRound();
```
   `if (streamed.Outcome == StreamOutcome.Errored)` body: add `turnEnd = ReplyTurnEnd.Errored;` before `break;`.
   Replace the whole `if (streamed.ToolCalls.Count > 0) { … }` block with:
```csharp
            if (streamed.ToolCalls.Count > 0)
            {
                var assistantContent = streamed.Text.Length > 0 ? streamed.Text : null;
                var mode = new ToolRoundMode(TextAlreadyDelivered: false, TextRecordId: null, NudgeRound: nudgeRound);
                if (assistantContent is not null && reply.Required && streamed.ToolCalls.Any(c => ReplyRule.IsNoReply(c.Name)))
                {
                    // Text wins over no_reply: it is the reply (spec B2).
                    var textResult = await delivery.DeliverFinalResponseAsync(
                        session, assistantContent, instructionText, streamed.Usage, streamed.SequenceNumber, Guid.NewGuid().ToString("N"), cancellationToken).ConfigureAwait(false);
                    reply.MarkReplied(textResult);
                    reply.MarkNoReplyOverridden();
                    this.LogNoReplyOverridden(session.ConversationId);
                    mode = mode with { TextAlreadyDelivered = true, TextRecordId = textResult.MessageRowId };
                }

                var roundOutcome = await this.ExecuteToolRoundAsync(
                    session, delivery, turnContext, streamed.ToolCalls, assistantContent, doomLoopDetector, round, replyConversationId,
                    latency, consumedSubagentTaskIds, mode, cancellationToken).ConfigureAwait(false);
                if (roundOutcome == ToolRoundOutcome.DoomHalted)
                {
                    // As above: leave finalText null but still run the epilogue.
                    turnEnd = ReplyTurnEnd.Errored;
                    break;
                }

                if (roundOutcome == ToolRoundOutcome.EndTurn)
                {
                    break;
                }

                continue;
            }
```
   In the final-text branch, right after `var responseText = streamed.Text;`:
```csharp
            if (responseText.Length == 0 && ReplyRule.ShouldNudge(reply, replyOptions))
            {
                reply.MarkNudged();
                nudgeRound = true;
                this.LogReplyNudged(session.ConversationId);
                continue;
            }

            if (responseText.Length == 0 && reply.Required)
            {
                // Nothing to send; the turn-end decision below settles what the owner gets.
                break;
            }
```
   and right after `var finalResult = await delivery.DeliverFinalResponseAsync(...)` add `reply.MarkReplied(finalResult);`.
   After the `for` loop, before `// Inject proactive messages sent during this turn …`:
```csharp
        if (reply.Required)
        {
            await this.SettleReplyAsync(reply, delivery, session, instructionText, isVoice, channelId, correlationId, turnEnd, replyOptions).ConfigureAwait(false);
        }
```
5. `ExecuteToolRoundAsync` — new parameter `ToolRoundMode mode` before `CancellationToken cancellationToken`. Replace
   `long? roundRecordId = await delivery.DeliverPreToolTextAsync(assistantContent, cancellationToken).ConfigureAwait(false);` with:
```csharp
        long? roundRecordId;
        if (mode.TextAlreadyDelivered)
        {
            roundRecordId = mode.TextRecordId;
        }
        else if (mode.NudgeRound)
        {
            // Not narration: tools will not run. Keep the text for the fallback (spec B3 3b).
            roundRecordId = null;
            if (assistantContent is not null)
            {
                turnContext.Reply.RecordUndeliveredText(assistantContent);
            }
        }
        else
        {
            roundRecordId = await delivery.DeliverPreToolTextAsync(assistantContent, cancellationToken).ConfigureAwait(false);
            if (assistantContent is not null && delivery.LastSegment is { ReachedOrUnconfirmed: true })
            {
                turnContext.Reply.MarkSegmentDelivered();
            }
        }
```
   At the top of the `foreach (var toolCall in toolCalls)` body:
```csharp
            if (mode.NudgeRound && !ReplyRule.IsNoReply(toolCall.Name))
            {
                // Reply required: answer the call without running it (keeps tool_call/tool pairing valid).
                session.AddMessage(new LlmMessage { Role = "tool", Content = ReplyRule.SkippedToolResult, ToolCallId = toolCall.Id });
                continue;
            }
```
   Before the pending drain add `var mergedDirected = false;`; inside the drain loop, after the `UsesFocusedComposer` block:
```csharp
                if (pendingBehavior.RequiresReplyOutcome)
                {
                    // Answered by this turn: it gets a `merged` outcome pointing at this turn's message.
                    turnContext.Reply.AddMerged(pending.CorrelationId);
                    mergedDirected = true;
                }
```
   Replace the final `return ToolRoundOutcome.Continue;` with:
```csharp
        var noReplyThisRound = turnContext.Reply.NoReplyRequested && toolCalls.Any(c => ReplyRule.IsNoReply(c.Name));
        if ((mode.NudgeRound || noReplyThisRound) && !mergedDirected)
        {
            return ToolRoundOutcome.EndTurn;
        }

        // Loop back for next LLM call with tool results
        return ToolRoundOutcome.Continue;
```
6. New members:
```csharp
    /// <summary>Applies the turn-end decision (spec B3): sends the fallback when one is due, then records the outcome.</summary>
    private async Task SettleReplyAsync(
        ReplyObligation reply,
        TurnResponseDelivery delivery,
        AgentSession session,
        string? instructionText,
        bool isVoice,
        string channelId,
        string correlationId,
        ReplyTurnEnd turnEnd,
        ReplyRuleOptions options)
    {
        var decision = ReplyRule.Decide(reply, turnEnd);
        var sent = turnEnd == ReplyTurnEnd.Errored ? delivery.LastNotice : null;
        switch (decision.Action)
        {
            case ReplyFallbackAction.SendUndeliveredText:
                // Already in history (the nudge round's assistant message); only delivery was missing.
                sent = await delivery.DeliverFinalResponseAsync(
                    session, reply.UndeliveredText!, instructionText, usage: null, sequenceNumber: 0, Guid.NewGuid().ToString("N"), CancellationToken.None).ConfigureAwait(false);
                break;
            case ReplyFallbackAction.SendNotice:
                var notice = ReplyRule.FallbackNoticeFor(options, isVoice);
                session.AddMessage(new LlmMessage { Role = "assistant", Content = notice });
                sent = await delivery.DeliverNoticeAsync(notice, CancellationToken.None).ConfigureAwait(false);
                break;
        }

        if (decision.Action != ReplyFallbackAction.None)
        {
            this.LogReplyFallback(session.ConversationId, decision.Outcome);
        }

        await this.RecordReplyOutcomeAsync(reply, channelId, correlationId, decision.Outcome, sent).ConfigureAwait(false);
    }

    /// <summary>Records the turn's single <c>reply_outcome</c> and one <c>merged</c> per merged directed message.</summary>
    private async Task RecordReplyOutcomeAsync(ReplyObligation reply, string channelId, string correlationId, string outcome, OutboxResult? sent)
    {
        if (!reply.Required || this.replyOutcomes is null || !reply.TryClaimOutcome())
        {
            return;
        }

        var result = sent ?? reply.Reply;
        await this.replyOutcomes.RecordAsync(
            new Events.ReplyOutcomeEvent(correlationId, channelId, outcome)
            {
                Reason = string.Equals(outcome, ReplyOutcomes.NoReply, StringComparison.Ordinal) ? reply.NoReplyReason : null,
                Nudged = reply.Nudged,
                Rounds = reply.Rounds,
                OutboxId = result?.OutboxId,
                Delivery = result?.State.ToWire(),
                UserMessageRowId = reply.UserMessageRowId,
            },
            CancellationToken.None).ConfigureAwait(false);

        foreach (var merged in reply.MergedCorrelationIds)
        {
            await this.replyOutcomes.RecordAsync(
                new Events.ReplyOutcomeEvent(merged, channelId, ReplyOutcomes.Merged) { Into = correlationId, Nudged = reply.Nudged, Rounds = reply.Rounds },
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "reply rule: nudging {ConversationId} after an empty ending")]
    private partial void LogReplyNudged(string conversationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "reply rule: text overrode no_reply on {ConversationId}")]
    private partial void LogNoReplyOverridden(string conversationId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "reply rule: {ConversationId} ended without a reply; fallback {Outcome}")]
    private partial void LogReplyFallback(string conversationId, string outcome);
```
`Program.cs` — `new AgentRuntime(...)`: append
`replyRuleOptions: sp.GetRequiredService<IOptionsMonitor<ReplyRuleOptions>>(),` and
`replyOutcomes: sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.ReplyOutcomeRecorder>()` after `outbox: …`.

Run `--filter "FullyQualifiedName~AgentRuntimeReplyRuleTests"` → all pass. Then the runtime regression set
`--filter "FullyQualifiedName~AgentRuntime|FullyQualifiedName~PromptAssembler|FullyQualifiedName~SystemPrompt"` → green
(no options injected ⇒ rule off ⇒ unchanged behaviour and system prompt).

**Step 3 — commit.**
```powershell
git add src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs src/Cortex.Contained.Agent.Host/Agent/ToolRoundOutcome.cs src/Cortex.Contained.Agent.Host/Agent/PromptAssembler.cs src/Cortex.Contained.Agent.Host/Program.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/AgentRuntimeReplyRuleTests.cs
git commit -m "feat(reply-rule): one nudge, fallbacks and one reply_outcome per directed message" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task D6 — Part D docs, full verification

1. `docs/event-log.md`: section `## Reply rule` — obligation (directed owner messages only), `no_reply` (schema,
   text-wins, no-op cases D26), turn-end decision table (spec B3 with D27–D29), the `reply_outcome` payload (key set,
   `CausationId`, idempotency `reply_outcome:{corr}`, `merged`), drop-rate formula (spec C1), `Agent:ReplyRule` settings.
2. `docs/architecture.md`: one paragraph under `AgentRuntime` on the reply rule; `docs/personality-architecture.md`:
   note the static `no_reply` system-prompt line appended after the template (D25).
3. `CLAUDE.md` "Key subsystems in Agent Host" table: add rows `Outbox` and `Reply rule` (one line each).

Full verification (all four parts):
```powershell
dotnet build cortex-contained.sln
dotnet test tests/Cortex.Contained.Agent.Host.Tests
dotnet test tests/Cortex.Contained.Bridge.Tests
```
All green → commit:
```powershell
git add docs/event-log.md docs/architecture.md docs/personality-architecture.md CLAUDE.md
git commit -m "docs(reply-rule): reply obligation, no_reply and reply_outcome" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Spec test-plan coverage

| Spec C5 item | Covered by |
|---|---|
| every legal transition / illegal throws | A2 `OutboxStatesTests`, A3 `TransitionOutboxAsync_IllegalTransition_Throws` |
| same key twice → one transport call | A7 `SendAsync_SameIdempotencyKeyTwice…`, B4 `DispatchAsync_SameToolCallTwice…` |
| reply + report ok → delivered | C3 `ReportOk_SentReplyBecomesDelivered…` |
| no report past ackTimeout → ambiguous, no retry | C3 `NoReportWithinAckTimeout…` |
| proactive exception → ambiguous, no retry | A7 `SendAsync_Ambiguous_NoRetry…` |
| transient → retried with backoff → delivered | A8 `SweepAsync_TransientThenDelivered…` |
| not connected → pending → sent after reconnect | A8 `SweepAsync_NotConnectedThenReconnect…` |
| expiry → failed(expired), payload `Undelivered` | A8 `SweepAsync_ExpiredPending…` |
| restart: pending redispatched; sending/sent → ambiguous | A8 `RecoverAsync_*` |
| dedup in/out of window; `firing:` scope; three caps | B2 `OutboundPolicyTests`, B3 `OutboxPolicyTests` |
| breaker opens, single probe, doubling; replies bypass but count | B2 breaker tests, B3 `SendAsync_BreakerOpen…` |
| reply rule cases (text, nudge, notice, segment_only, no_reply, text+no_reply, nudge tools skipped, voice, merged) | D5 `AgentRuntimeReplyRuleTests`, D2 `ReplyRuleTests` |
| non-directed empty → nothing sent, no nudge | B5 `SubagentCompletion_EmptyResponse…`, D2 `ShouldNudge…` |
| new event payloads content-free | A5 `UnknownAndSuppressed_AreContentFree`, D4 recorder test |
| Bridge reports ok/fail; duplicate `OutboxId` not resent | C5 `HubMessageDispatcherTests` additions, C4 cache tests |
| send_message end-to-end, Messages+Outbox one transaction, events linked | A3 insert test, B4 dispatcher tests, `DeliveryRecorderTests` |
| crash simulation (row left `sending`) | A8 `RecoverAsync_InFlightRows…` |
| erasure removes outbox rows | A3 `PurgeAsync_DeletesOutboxRows…` |
| encryption on | A3 `EncryptedStore_OutboxPayload_NeverOnDiskInPlaintext` |
| scripted LLM empty, empty → one notice, one outcome | D5 `EmptyTwice_FallbackNotice` |
