# Outbound gateway (outbox) + reply rule (design)

Status: draft for implementation planning · 2026-11-29 · Synthesis §3.5 (inbox/loop: reply obligation), §3.6 (outbound gateway), §5 Q2 (reply model). Sibling: `2026-11-29-context-compiler-design.md`.

## 0. Today (code facts this spec builds on)

| Path | How it sends | Recording / dedup today |
|---|---|---|
| Directed reply | `TurnResponseDelivery.DeliverFinalResponseAsync` → `OnResponseChunk(IsComplete)` + `OnResponseComplete` (fire-and-forget `Task`); persisted to `Messages` **after** the send | `DeliveryRecorder` `delivery_attempted(via=reply)` → `delivery_acknowledged{delivered:true}` as soon as the hub call returns. The Bridge (`HubMessageDispatcher.OnAgentResponseCompleteAsync`) swallows channel failures into a log, so "acknowledged" only means "the hub call returned". |
| Pre-tool text, doom-loop, LLM error | `DeliverPreToolTextAsync` (`IsThinking`), `DeliverDoomLoopAsync`, `OnError` | Not recorded as deliveries. |
| `send_message`, transfer greeting | `ProactiveMessageDispatcher` → `OnProactiveMessage` (SignalR client result `ProactiveMessageResult`), persists `MessageCategory.Proactive` **after** success | attempted → acknowledged(delivered true/false) or `delivery_unknown` on exception. No idempotency, no dedup, no caps. |
| Scheduled task / timer turn | `UseProactiveDelivery=true`: final text → `OnScheduledTaskComplete` (operational record on `scheduled-tasks`); only `send_message` reaches users | Not recorded. |
| Subagent / coding-agent completion | A `SubagentCompletion` turn on the parent lane; its final text goes out as a normal reply; `ConfirmSubagentNotificationsDelivered` marks it announced once | Exactly-once announce is the only dedup in the send path. |
| Turn end | No tool calls → final text = reply. Empty text is **still** sent as an empty `OnResponseComplete` (channel-dependent result), and nothing marks "no reply" | — |
| Voice | Chunks streamed via `OnResponseChunk` → `SendStreamingUpdateAsync` (TTS); barge-in reconciles the persisted text | Same as reply. |

Serialization: `AgentMessageChannel` serializes per conversation lane. `Events` (messages.db) has a unique `IdempotencyKey` column. Encryption at rest covers the whole `messages.db`.

## 1. Goals / non-goals

Goals: (1) one durable send path with honest outcomes (delivered / failed / ambiguous); (2) no duplicate or runaway proactive sends; (3) every directed owner message ends with exactly one recorded outcome; (4) no change to voice latency.

Non-goals: inbox/steer redesign (§3.5 single consumer; unchanged here); notify budget / active hours / digests (P4); user-read receipts or "heard it" playback confirmation; Bridge-side durable queue; UI for the outbox (a `failed` badge only falls out of `MessageCategory.Undelivered`); changing `send_message`'s required `channel` argument (2026-10-03 decision stands); routing/registry work from `channel-delivery-design.md`.

## Part A — Outbox

### A1. Scope (decision: everything outbound gets a row; voice streaming stays direct)

| Kind | Producer | Idempotency key | Policy (dedup / caps / breaker gate) |
|---|---|---|---|
| `reply` | final text of a directed turn (incl. nudge/fallback) | `reply:{correlationId}` — this is what enforces **one** reply per directed message | none / none / bypass (feeds breaker) |
| `segment` | pre-tool text | `segment:{correlationId}:{n}` | none |
| `notice` | doom-loop, LLM error, reply-rule fallback notice | `notice:{correlationId}` | none |
| `proactive` | `send_message` | `proactive:{runId}:{toolCallId}` | yes / yes / yes |
| `greeting` | `transfer_session` | `greeting:{runId}:{targetChannel}` | yes / yes / yes |
| `followup` | final text of `SubagentCompletion` / `CodingAgentInjection` turns | `followup:{sourceTaskId}` | yes / yes / yes |
| `task_record` | `OnScheduledTaskComplete` | `task:{taskRunId}` | none (operational record, not user-facing) |

Voice: streaming chunks never touch the outbox (latency). The voice turn's final `OnResponseComplete` is a normal `reply` row (records + reply rule); barge-in text reconciliation stays as today and adds `interrupted:true` to the ack event. Voice rows never retry (stale speech) and use `voiceExpirySeconds`.

### A2. Schema (messages.db; created `IF NOT EXISTS` in `MessageStore.Outbox.cs`)

```sql
CREATE TABLE IF NOT EXISTS Outbox (
  Id TEXT PRIMARY KEY,                -- ob_…
  IdempotencyKey TEXT NOT NULL UNIQUE,
  Kind TEXT NOT NULL, ChannelId TEXT NOT NULL, ConversationId TEXT NULL,
  CorrelationId TEXT NULL, RunId TEXT NULL,
  OperationId TEXT NULL,              -- = DeliveryAttempt.OperationId → links delivery_* events
  MessageRowId INTEGER NULL,          -- payload ref: Messages row (text is NOT duplicated)
  ExtraJson TEXT NULL,                -- only what Messages lacks: attachments, IsThinking, usage, isVoice
  ContentHash TEXT NULL,              -- SHA-256(channel ‖ normalized text), proactive kinds only
  DedupScope TEXT NULL,               -- 'conversation' | 'firing:{runId}'
  State TEXT NOT NULL,                -- pending|sending|sent|delivered|failed|ambiguous|suppressed
  Attempts INTEGER NOT NULL DEFAULT 0, NextAttemptAt TEXT NULL, ExpiresAt TEXT NOT NULL,
  LastErrorClass TEXT NULL,           -- class/enum only, never provider text
  CreatedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL);
CREATE INDEX IF NOT EXISTS ix_outbox_state   ON Outbox (State, NextAttemptAt);
CREATE INDEX IF NOT EXISTS ix_outbox_dedup   ON Outbox (ChannelId, ContentHash, CreatedAt);
CREATE INDEX IF NOT EXISTS ix_outbox_message ON Outbox (MessageRowId);
```

- **Same transaction:** the `Messages` row (payload) and the `Outbox` row are written in one SQLite transaction on the existing single writer (`SaveOutboundAsync`). This is a change: proactive text is now persisted **before** the send.
- **Utterance only when delivered:** injection into the target session (`context.ProactiveMessages` → `AppendOrGlueAssistantMessage` + delivery report) happens only for `delivered`/`sent`, or `ambiguous` with the existing "unconfirmed" report. Terminal `failed`/`suppressed` sets the Messages row to the new `MessageCategory.Undelivered`, which is excluded from re-seed, recall and history injection and shown greyed in the chat UI.
- **Encryption/erasure:** the table lives in the encrypted DB. Erasure that deletes Messages rows deletes outbox rows by `MessageRowId`. Terminal rows are pruned after `retentionDays`; the delivery events stay.

### A3. State machine and Bridge acknowledgement

```
pending ──claim──▶ sending ──hub call returned──▶ sent ──Bridge report ok──▶ delivered
   ▲  │               │                             └──report fail / no report in ackTimeout──▶ failed / ambiguous
   │  └─expired──▶ failed(expired)                  
   └── retry (safe failure only) ◀─ sending ─▶ failed (permanent)  |  ambiguous (exception/timeout)
pending ──policy reject──▶ suppressed(dedup|rate|breaker)        (never sent; delivery_suppressed event)
```

| Bridge signal | State | Retry? |
|---|---|---|
| Bridge not connected (`BridgeClientAccessor.Client is null`) before invoking | stays `pending` | yes, on reconnect/sweep, until `ExpiresAt` (nothing was sent) |
| Proactive client result `Success=true` | `delivered` | — |
| Proactive `Success=false`, new `ErrorKind=Transient` (channel reconnecting, platform 429/5xx) | `pending` with backoff | yes, ≤ `maxAttempts` |
| Proactive `Success=false`, `ErrorKind=NotFound/Rejected` | `failed` | no |
| Reply/segment/notice/task_record hub call returned | `sent` | — |
| `ReportDelivery{outboxId, ok}` from Bridge after `FinalizeStreamingAsync`/`SendMessageAsync` | `delivered` / `failed` | no (reply may have partly streamed) |
| Hub exception, cancellation, or no result/report within `ackTimeoutSeconds` | **`ambiguous`** | **never automatically** |

**Ambiguous** = the request may have reached the Bridge or channel, but no definitive answer arrived in time. It is never retried blindly. It is recorded as `delivery_unknown`, counts as a breaker failure, and is shown to the agent as "delivery unconfirmed" (it may resend deliberately; dedup still applies).

**Contract changes (additive, Contracts project):**
- `ResponseCompleteMessage.OutboxId`, `ProactiveMessage.OutboxId`, `ScheduledTaskCompleteMessage.OutboxId`;
- `ProactiveMessageResult.ErrorKind`;
- new server method `IAgentHub.ReportDelivery(DeliveryReportMessage{OutboxId, Ok, ErrorKind})`.
- The Bridge keeps a 10-minute LRU of `OutboxId → result`. A repeated `OutboxId` (a retry after reconnect) returns the cached result without re-sending, which makes "not connected → retry" and transient retries safe.
- Version skew: the Bridge advertises `SupportsDeliveryReports` at handshake. Without it, `sent` is terminal (`ackMode=legacy` in the event).

**Restart recovery (`OutboxSweeper` startup pass):**
- `pending` and not expired → redispatch;
- `pending` and expired → `failed(expired)`;
- `sending` or `sent` → `ambiguous` (we cannot know whether it left).
- A recovered `reply` is still delivered if not expired (`replyExpirySeconds`=120). Its turn is gone, so it is sent as-is.

**Dispatch model: inline-first.** `SendAsync` writes the row, then dispatches on the caller's thread and returns the outcome. `send_message` gets its result synchronously as today, and reply latency is one extra local SQLite write. `OutboxSweeper` (a `BackgroundService`, 5 s tick, `TimeProvider`) only handles retries, ack timeouts, expiry and startup recovery. Per-channel ordering: dispatch takes a per-`ChannelId` `SemaphoreSlim`, so a retry never overtakes a newer send to the same channel. Replies already run on the conversation lane (`AgentMessageChannel`).

### A4. Policy (`OutboundPolicy`; proactive kinds only: `proactive`, `greeting`, `followup`)

- **Dedup:** reject when an identical `ContentHash` exists for the same channel inside `dedupWindowMinutes` (10) in state `sending|sent|delivered|ambiguous` **and** in the same `DedupScope`.
  - Scope `conversation` applies to conversational/followup runs.
  - Timer and scheduled-task runs get `firing:{runId}`, so legitimately repeated cues (the 90 s gym rest cue) are not blocked across firings.
  - The tool sees `Duplicate of a message sent HH:mm (ob_…); not resent.`
- **Rate caps** (sliding windows over `Outbox.CreatedAt`, so they survive restart):
  - `proactivePerRun` = 3;
  - `proactivePerChannelPerHour` = 12;
  - `proactiveGlobalPerHour` = 30.
  - Over the cap → `suppressed(rate)` with a tool error. Nothing is queued for later.
- **Circuit breaker** per channel (in-memory; resets on restart, by design):
  - opens after `failureThreshold` = 5 consecutive `failed|ambiguous`;
  - stays open `openSeconds` = 120, doubling up to `maxOpenSeconds` = 1800;
  - then goes half-open: exactly one probe send is allowed; success → closed, failure → re-open.
  - Open → proactive sends are `suppressed(breaker)` with "channel X unavailable until HH:mm".
  - `reply`, `segment` and `notice` are never gated (the owner is waiting and an attempt costs nothing), but their outcomes feed the breaker.

### A5. Events (content-free; `DeliveryRecorder` extended, types unchanged)

- `delivery_attempted` payload gains `outboxId`, `kind`, `attempt`. `via` is kept (`reply` for reply/segment/notice, `proactive` for the rest) for `DeliveryReportBuilder` compatibility.
- `delivery_acknowledged{delivered, messageRowId, outboxId, ackMode: report|client_result|legacy, interrupted?}`.
- `delivery_unknown{errorClass, outboxId, reason: exception|timeout|restart}`.
- New: `delivery_suppressed{outboxId, kind, reason: dedup|rate|breaker|expired}`. IdempotencyKey is `{outboxId}:{type}:{attempt}`, so retries add events instead of colliding.

## Part B — Reply rule

### B1. Who has an obligation
- New `MessageSourceBehavior.RequiresReplyOutcome`. It is `true` only for `AgentMessageSource.User`, meaning a directed owner message that reached the agent; the Bridge already filters to DMs, mentions and voice.
- `ScheduledTask`, `SessionTimer`, `SubagentCompletion` and `CodingAgentInjection` are not directed, so they carry no obligation.
- For non-directed turns, empty final text is **not sent** (today an empty `OnResponseComplete` goes out). Non-empty `SubagentCompletion` text becomes a `followup` row. `ConfirmSubagentNotificationsDelivered` now fires when that row reaches `sent|delivered|ambiguous`, or immediately when the text is empty (the agent chose silence).
- Subagent loops and the timer focused composer have no obligation: their final text is a result or an internal record.
- Mid-turn merged directed messages (pending injection) share the turn's single outcome. Each merged correlationId gets a `reply_outcome{outcome: merged, into: corr}` event.

### B2. `no_reply` tool (built-in, always registered on the main runtime → stable tool list for caching)
- Schema: `{ reason: enum[ack_only, handled_by_action, owner_asked_silence, duplicate, other], note?: string ≤120 }`.
- Effect: the tool's round runs; then the turn ends with no further LLM call. Nothing is sent, and outcome = `no_reply`.
- If the same assistant message also has non-empty text, the **text wins**: it is delivered as the reply, outcome = `replied`, and `no_reply_overridden` is logged.
- On non-directed turns it is a harmless no-op ("nothing to deliver").
- It is excluded from subagent tool sets (with `send_message`).
- One static system-prompt line (cache-stable): "Answer the owner in plain text. If a message truly needs no answer, call `no_reply(reason)` instead of ending silently."

### B3. Turn end decision (in `AgentRuntime.GenerateResponseAsync`, final no-tool-calls branch)
1. Non-empty final text → `reply` row → outcome `replied`, or `reply_failed` if the row ends `failed`. A row that ends `ambiguous` is still counted as `replied` with `delivery: ambiguous`.
2. `no_reply` called → outcome `no_reply`.
3. Otherwise, on a directed turn (empty final text, a tool-only ending, or an empty completion):
   - **One nudge.**
     - Append an ephemeral user-role note, never stored in history or the snapshot (same mechanism as the state tail): `<harness>You ended without replying to the owner. Reply now in plain text, or call no_reply(reason). Do not start new work.</harness>`
     - Make one more LLM call with the same tool list (cache-stable).
     - In that round, tool calls other than `no_reply` are **not executed**; they are returned as `skipped: reply required`.
   - **Fallback**, if the nudge also yields nothing:
     - (a) a `segment` was already delivered after the directed message → outcome `segment_only`, send nothing more (avoids noise after "Let me check…");
     - (b) else, undelivered assistant text exists in this turn (for example text that came with a skipped nudge-round tool call) → deliver it as `reply`, outcome `fallback_text`;
     - (c) else → send `fallbackNotice` (config; voice uses the shorter `voiceFallbackNotice`) as `notice`, outcome `fallback_notice`.
4. LLM error / doom-loop → the existing notice goes through the outbox as `notice`; outcome `error_notice`. Cancellation (stop, barge-in before any text) → outcome `cancelled`, with no nudge.
5. Voice follows the same rule; the nudge adds one call (~1–2 s) only on the rare empty ending. Silence is worse than latency there. `no_reply` in voice means intentional silence.

### B4. Event
`reply_outcome{ outcome: replied|no_reply|segment_only|fallback_text|fallback_notice|error_notice|reply_failed|cancelled|merged, reason?: <no_reply enum>, nudged: bool, outboxId?, rounds, delivery?: delivered|sent|ambiguous|failed }`.
- `CausationId` = the directed `user_message` event. Exactly one event per directed correlationId (IdempotencyKey `reply_outcome:{correlationId}`).
- No note text and no content.

## Part C — Cross-cutting

### C1. Observability (counts/ids only)
- Meter `Cortex.Outbound`:
  - `outbox.enqueued{kind}`, `outbox.terminal{kind,state}`, `outbox.suppressed{reason}`, `outbox.retries{kind}`;
  - `outbox.ack_latency_ms{kind}` (histogram);
  - `outbox.breaker_state{channel}` (gauge);
  - `reply.outcome{outcome}`, `reply.nudges`, `reply.fallbacks{kind}`.
- `[LoggerMessage]` logs carry outboxId, kind, channel, state and errorClass, never text.
- The eval/smoke "reply drop rate" = `fallback_*` + `reply_failed` / directed turns, computed from `reply_outcome` events.

### C2. Config (`agent.yaml`, defaults)
```yaml
outbox:
  enabled: true              # false = passthrough: direct send + today's recording (kill switch)
  ackTimeoutSeconds: 30
  replyExpirySeconds: 120
  proactiveExpirySeconds: 600
  voiceExpirySeconds: 60
  maxAttempts: 3
  retryBackoffSeconds: [2, 10, 30]
  dedupWindowMinutes: 10
  proactivePerRun: 3
  proactivePerChannelPerHour: 12
  proactiveGlobalPerHour: 30
  breaker: { failureThreshold: 5, openSeconds: 120, maxOpenSeconds: 1800 }
  sweepIntervalSeconds: 5
  retentionDays: 30
replyRule:
  enabled: true
  nudge: true
  fallbackNotice: "I finished working on that but didn't write a reply — ask me if you want the details."
  voiceFallbackNotice: "Done."
```

### C3. Migration
- The `Outbox` table and `MessageCategory.Undelivered` are additive. There is **no backfill**: historical `delivery_*` events stay as they are (no `outboxId`) and `DeliveryReportBuilder` reads both shapes.
- `via` values are unchanged. Rows persisted before the upgrade are never re-sent.
- Rollout order: Contracts + Bridge (`ReportDelivery`, LRU, `ErrorKind`) → Agent outbox in passthrough → `enabled: true` → `replyRule.enabled`. Self-Update deploys the Bridge and the image together; the handshake flag covers skew.

### C4. Components
New (Agent.Host):
- `Outbound/IOutbox.cs`, `Outbox.cs`;
- `OutboundRequest.cs` (Kind, ChannelId, ConversationId, IdempotencyKey, Text, Attachments, CorrelationId, Category, MessageId, DedupScope, Hints{IsThinking, Usage, SeqNo, IsVoice});
- `OutboxState.cs`, `OutboxResult.cs` (OutboxId, State, MessageRowId, ConversationId, Rejection?, ErrorClass?);
- `IOutboxStore.cs` + `Storage/MessageStore.Outbox.cs`;
- `IOutboundTransport.cs` + `BridgeOutboundTransport.cs` (wraps `BridgeClientAccessor`; maps exceptions/timeouts to `Ambiguous`);
- `OutboundPolicy.cs` (dedup, `SlidingRateLimiter`, `ChannelCircuitBreaker`);
- `OutboxSweeper.cs`, `OutboxOptions.cs`, `OutboundMetrics.cs`;
- `Agent/ReplyObligation.cs` (tracks segments, `no_reply` and nudge state per turn);
- `Tools/BuiltIn/NoReplyTool.cs`.

Modified:
- `TurnResponseDelivery` (all sends via `IOutbox`; persistence moves into `SaveOutboundAsync`);
- `ProactiveMessageDispatcher` (a thin adapter over `IOutbox`; `IProactiveMessageDispatcher` is unchanged, so `SendMessageTool`/`TransferSessionTool` stay untouched apart from the tool-call id);
- `ToolExecutionContext` (+`ToolCallId` if absent);
- `AgentRuntime` (B3 branch, followup kind, subagent confirm), `MessageSourceBehavior`;
- `Events/EventTypes` (+`ReplyOutcome`, `DeliverySuppressed`), `DeliveryRecorder`, `MessageCategory`;
- Contracts DTOs + `IAgentHub`; Bridge `HubMessageDispatcher` (report after finalize/send, `ErrorKind`, LRU), `HubClient`;
- `Program.cs` DI, `SystemPromptDefaults` (one line), and the subagent tool exclusion list;
- docs `event-log.md`, `architecture.md`, and a decision-log entry in `channel-delivery-design.md`.

### C5. Test plan
Unit tests (Agent.Host.Tests; `FakeOutboundTransport`, `InMemoryOutboxStore`, `FakeTimeProvider`):
- **Outbox:**
  - every legal transition, and illegal transitions throw;
  - the same idempotency key twice → one transport call, same result;
  - reply + report ok → delivered;
  - no report and the clock advanced past ackTimeout → ambiguous with no retry;
  - proactive exception → ambiguous with no retry;
  - `Transient` → retried with backoff, then delivered;
  - not connected → stays pending and is sent after reconnect;
  - expiry → failed(expired) with the Messages row `Undelivered`;
  - restart: pending is redispatched; sending/sent → ambiguous.
- **Policy:**
  - dedup inside the window is rejected; outside it, allowed;
  - `firing:` scope allows a repeated cue;
  - each of the three caps;
  - breaker opens at 5, half-open allows one probe, cooldown doubles;
  - replies bypass the gate but count toward it.
- **Reply rule:**
  - text → replied;
  - empty → nudge → text → replied, with the nudge absent from history;
  - empty twice → notice;
  - delivered segment → segment_only;
  - `no_reply` → nothing sent, event recorded;
  - text + `no_reply` → replied;
  - non-directed empty → nothing sent and no nudge;
  - nudge-round tools not executed;
  - voice uses voiceFallbackNotice;
  - merged messages → one outcome plus `merged` events;
  - all new event payloads contain no text (assert the key set).
- **Bridge:** the dispatcher reports ok/fail after finalize/send; a duplicate `OutboxId` returns the cached result without a second `SendMessageAsync`.

Integration tests (real SQLite `MessageStore`, one run with encryption on):
- `send_message` end to end → Messages + Outbox in one transaction, `delivery_*` linked by OperationId/outboxId;
- crash simulation (row left `sending`) → reopen → ambiguous + `delivery_unknown(restart)`;
- erasure removes outbox rows;
- a directed turn with a scripted fake LLM (empty, then empty) → exactly one `fallback_notice` sent and one `reply_outcome`.

## 4. Risks
- **Ack false negatives:** a lost `ReportDelivery` makes a delivered reply `ambiguous`. That is harmless, because ambiguous is never resent. Watch the `ambiguous` rate per channel.
- **Over-suppression:** the dedup/caps defaults could block wanted sends (cues, bursts during a workout). Mitigations: the `firing:` scope, a clear tool error, and tunable caps.
- **Nudge noise:** a fallback notice after an intentional silence. Mitigations: the `no_reply` prompt line and `segment_only`. Track `reply.fallbacks`.
- **Persist-before-send** changes the chat UI (undelivered rows appear, greyed) and the re-seed filter. `Undelivered` must be excluded everywhere `Proactive` is read.
- **Breaker state in memory** resets on restart (accepted). The sliding caps are durable.
- **Cross-source duplicates** between a task firing and a conversation in different dedup scopes remain possible (accepted for v1).

## Amendment 2026-11-30

The per-channel (12/h) and global (30/h) hourly proactive caps were removed; the governance burst and daily caps are the only volume limits. The per-run cap remains.

## Amendment 2026-11-30 (reply rule)

The `no_reply` tool and the nudge/fallback mechanism (`segment_only`, `fallback_text`, `fallback_notice`, `fallbackNotice`/`voiceFallbackNotice`, the `nudge` option, the static `no_reply` system-prompt line) were removed. Evidence: only about 1 of 500 directed replies in 10 days ended empty, while `no_reply` being a no-op on turns without an obligation (timers, scheduled tasks, follow-ups) made the model repeat it until the doom-loop guard spoke a canned apology to the owner. A directed turn that ends with empty text now sends nothing and records `reply_outcome{outcome: empty}`; `replied`, `reply_failed`, `error_notice`, `cancelled` and `merged` and the one-reply-per-correlation idempotency are unchanged. In background turns a doom loop stops quietly.
