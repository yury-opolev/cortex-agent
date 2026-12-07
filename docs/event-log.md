# Event log and provenance (episodic history memory, increment 2)

Every stored message, tool call, tool result and send gets a content-free event in
`/app/state/messages.db` (`Events` table) with an evidence ID (`ev_…`). Design:
[`superpowers/specs/2026-11-21-inc2-event-log-design.md`](superpowers/specs/2026-11-21-inc2-event-log-design.md).

## What is recorded

| Event | When | Payload |
|---|---|---|
| `message_received` / `message_sent` / `internal_note` / `system_note` | every `Messages` insert (same transaction) | role, category, length, SHA-256 — never the text |
| `message_corrected` / `message_updated` | barge-in truncation / tool-call patch (same transaction) | field, length, SHA-256 |
| `legacy_import` | tenant import, append import, explicit backfill | as above |
| `tool_call` / `tool_result` | every tool execution | metadata always; args ≤ 500 / digest ≤ 1,000 chars only for allowlisted tools in a conversation |
| `delivery_attempted` / `_acknowledged` / `_unknown` | `send_message`, transfer greeting, direct replies | channel, via, evidence IDs, state; grounding spans (offsets, kinds, statuses, ev ids) + messageRowId when labelled |
| `history_purged` | every purge (tombstone, kept) | scope, counts, purge generation |
| `digest_updated` | every conversation-digest write (same transaction) | conversation, version, chars, SHA-256, coverage, message count, gap count, source — never the text |

A purge also deletes every conversation digest of the scope whose coverage overlaps the purged range.

Every event carries its run (`RunId`, author kind and ID): main turn, scheduled task, timer or
subagent. A delivery links to the run's tool results (delivery → run → call → result).

## Tool payload policy

Exact tool-name allowlist, default deny (`Events/ToolPayloadPolicy.cs`). `mcp__*` payloads are
dropped entirely except for the generated spill file name (so a channel purge can delete the
file); recall tools store a hash only; file, page and mail bodies are never stored.
Persisted text is redacted (`SensitiveDataRedactor.RedactForPersistence`): known secrets, CPR,
IBAN, cards, emails, Danish phones, GPS. Until the Bridge has pushed credentials, text is stored
as `[REDACTION_UNAVAILABLE]`. A test fails when a new tool is not classified.

## Delivery reports

A message delivered into a conversation from elsewhere (scheduled task, timer, another channel)
is preceded by a system-recorded report naming the producer, run, send state and evidence IDs.
The model is never shown a reconstructed tool call. A tool result cleared from context reads
`[Old tool result content cleared — evidence ev_…; event_get returns what was recorded]`.

## Grounding labels

Every proactive send (`send_message`, transfer greeting, subagent/coding follow-up, digest) gets deterministic labels
per concrete value — duration, clock time, date, quantity, percentage, number ≥ 10 or with decimals, name
(`Events/Grounding/`, design: `superpowers/specs/2026-11-29-evidence-grounding-design.md`):
*grounded* (found in a tool result of the sending run, with the `ev_…`), *from the owner* (stated in the triggering
message, timer intent, or the scheduled task's description/instructions) or *not found* — **unverified, not
necessarily wrong** (computed or recalled values land here). Names are only grounded or unchecked. Labels never block
or change a send.

- **Capture.** `ToolEventRecorder` extracts values from the **full** tool body (before context truncation) of every
  successful result except `send_message`/`transfer_session`/`revert_transfer`, into an in-memory
  `EvidenceValueCache` (≤ 500 values/result, ≤ 2,000/run, TTL `cacheTtlHours`, LRU `cacheMaxRuns`). Values are never
  written to disk.
- **Check.** `DeliveryGrounding` checks the stored text when the outbox enqueues the send, inside the sending run
  (follow-ups also use the subagent's runs; replies — flag `replies` — the same channel's runs of the last
  `replyLookbackMinutes`). The result travels in `Outbox.ExtraJson`, so every attempt records the same labels.
  Queued governed items are labelled when queued (`NotifyQueue.GroundingJson`) and re-based onto the digest text.
- **Payload** (`delivery_attempted.grounding`, content-free): `{v:1, textSha:<16 hex>, partial, counts{grounded,
  owner, ungrounded, unchecked, omitted}, spans[{s, l, k, st, ev?}]}` (≤ 40 spans) plus `messageRowId`. Span text is
  read from the stored message, so erasing the message makes the labels unresolvable; a hash mismatch renders
  `unavailable (text changed)`. `partial` (evicted run, failed extraction, timeout) turns misses into unchecked.
- **Where the model sees them:** the delivery report (`Grounding (checked by the system …): grounded: "7h47m" (ev_…) ·
  not found in that run's data: "92%" (unverified, not necessarily wrong).`), the `send_message` result
  (`Grounding: 2 found in this run's data; not found: "92%" …`), the state tail (`· grounded 3/4`; with `replies` on,
  `your last reply: 1 value not checked against data ("92%") — unverified, not necessarily wrong; don't correct unless evidence contradicts`), `event_get` on a delivery (`grounding: …`), and one
  static system-prompt note. The nightly reviewer sees `delivery_attempted` signals with `not_found` counts.

Configuration `Agent:Grounding` (YAML `agent.grounding`): `enabled` (true), `proactive` (true), `replies` (false),
`replyLookbackMinutes` 120, `maxSpans` 40, `maxEvidenceBytes` 1,048,576 (characters), `maxValuesPerResult` 500,
`maxValuesPerRun` 2,000, `cacheTtlHours` 6, `cacheMaxRuns` 256. Metrics (meter `Cortex.Grounding`, counts only):
`grounding.checked{via,kind}`, `grounding.values{kind,status}`, `grounding.partial`, `grounding.check_ms`,
`grounding.extract_failures{reason}`, `grounding.cache_runs`, `grounding.cache_evictions`. No backfill: deliveries
recorded before this change render as before.

## Outbound gateway (outbox)

Every reply, pre-tool segment, notice and task record of a turn is an `Outbox` row in `messages.db`, written
in the same transaction as its `Messages` payload (so it is encrypted and erased with the history) and
dispatched inline. A repeated idempotency key returns the first row's result without resending.

| Column | Meaning |
|---|---|
| `Id`, `IdempotencyKey` (unique) | `ob_…` row id; the send key |
| `Kind` | `reply`, `segment`, `notice`, `proactive`, `greeting`, `followup`, `task_record` |
| `ChannelId`, `ConversationId`, `CorrelationId`, `RunId`, `OperationId` | routing, turn and run; `OperationId` ties the row's `delivery_*` events together |
| `MessageRowId`, `ExtraJson` | payload row; only what `Messages` lacks (never provider error text) |
| `ContentHash`, `DedupScope` | policy-gated kinds only |
| `State`, `Attempts`, `NextAttemptAt`, `ExpiresAt`, `LastErrorClass` | state machine bookkeeping |
| `AckMode` | `report` (awaiting a Bridge report), `client_result`, `legacy` (the returned hub call is terminal) |

Idempotency keys: `reply:{corr}`, `segment:{corr}:{n}`, `notice:{corr}`, `task:{runId}`, `followup:{source}`,
`greeting:{runId}:{channel}`, `proactive:{runId}:{round}:{toolCallId}`; a missing id falls back to `{kind}:{guid}`.

States: `pending → sending → sent | delivered | failed | ambiguous` (`sending → pending` on a transient failure,
`sent → delivered | failed | ambiguous`, `ambiguous → delivered | failed`), plus `suppressed` (policy refusal, no payload).
A failed row marks its payload `MessageCategory.Undelivered`: visible (greyed) in the chat UI, never seeded,
recalled or injected.

`OutboxSweeper` (every `sweepIntervalSeconds`, once storage can serve) retries due `pending` rows with backoff,
fails expired rows (`failed` + `delivery_suppressed{reason:expired}`), and prunes settled rows after
`retentionDays` (delivery events stay). On restart, `sending` rows and `sent` rows awaiting a report become
`ambiguous` + `delivery_unknown{reason:restart}`; `pending` rows are redispatched. Without a Bridge
that reports deliveries (`legacy` ack mode) `sent` is terminal.

Delivery events gain `outboxId`, `kind`, `attempt` (attempted), `ackMode`, `interrupted` (acknowledged),
`reason` (unknown/suppressed). Per-attempt idempotency keys are `{outboxId}:{type}:{attempt}`, so retries never
collide. `task_record` rows record no `delivery_*` events (operational records, terminal at `sent`).
Erasure deletes the outbox rows of erased messages and the payload-less rows of the erased scope.

`Agent:Outbox` settings (`agent.outbox` in YAML): `enabled` (false = passthrough: send first, persist when it
reached the Bridge, legacy events, no rows), `ackTimeoutSeconds` 30, `replyExpirySeconds` 120,
`proactiveExpirySeconds` 600, `voiceExpirySeconds` 60, `maxAttempts` 3, `retryBackoffSeconds` [2, 10, 30],
`sweepIntervalSeconds` 5, `retentionDays` 30, plus the proactive policy below.

### Bridge acknowledgement (reports, handshake, ack timeout)

Reply, segment, notice and follow-up rows carry their `OutboxId` to the Bridge (`ResponseCompleteMessage`,
`AgentErrorMessage`, `ProactiveMessage`, `ScheduledTaskCompleteMessage`; additive fields). After the channel send or
`FinalizeStreamingAsync` finishes, the Bridge sends `ReportDelivery{OutboxId, Ok, ErrorKind}` (fire-and-forget over
`SendAsync`: the report is raised from inside a client `On` handler, where awaiting an invocation result would block the
receive loop). The agent settles the row `sent|sending|ambiguous → delivered|failed` with `ackMode: report` and records
`delivery_acknowledged`; a reported failure is never retried (a reply may have partly streamed).

- **Handshake.** The Bridge pushes `ProvideBridgeCapabilities{SupportsDeliveryReports}` on every connect (after the
  reranker grant); `BridgeClientAccessor.SupportsDeliveryReports` is reset by every new connection. Only then does a
  reply-like row end its inline dispatch at `sent` with `AckMode=report`; otherwise `sent` is terminal (`legacy`).
- **Ack timeout.** A `report` row still `sent` after `ackTimeoutSeconds` becomes `ambiguous` +
  `delivery_unknown{reason:timeout}`; it is never resent. A late report still settles it (`ambiguous → delivered|failed`).
- **Bridge LRU.** The Bridge keeps definitive outcomes per `OutboxId` for 10 minutes (bounded LRU): a repeated id (an
  agent retry after a reconnect) is answered from the cache — reported again, never sent twice.
- **`ErrorKind`.** `Transient` only when the target channel is `Connecting`/`Reconnecting` (nothing was sent; the agent
  retries with backoff); an unknown channel is `NotFound`; a failed send, an exception or a missing target is `Rejected`.
  Transient results are not cached. `AgentErrorMessage` (the LLM-error notice) has no result channel, so it carries an
  `OutboxId` too and is reported like a reply.
- **Version skew.** An old Bridge never pushes capabilities → legacy ack mode. An old agent lacks the hub method: the
  capabilities push fails per tenant and is logged; the Bridge ignores unknown `OutboxId` fields on its side.

### Proactive policy (`proactive`, `greeting`, `followup`)

These kinds are policy-gated before a row is written; a refusal inserts a payload-less `suppressed` row (nothing
reaches the chat UI), records `delivery_suppressed{reason}` and returns the agent-facing message. Nothing is queued
for later.

- **Dedup** (`dedupWindowMinutes` 10): an identical message (SHA-256 of channel + whitespace/case-normalized text)
  in the same scope is refused when a live row (`pending`, `sending`, `sent`, `delivered`, `ambiguous`) exists inside
  the window — `Duplicate of a message sent HH:mm UTC (ob_…); not resent.`. Scope is `conversation`, or
  `firing:{runId}` for scheduled-task and timer runs (a repeated cue in the next firing is legitimate); follow-ups
  use `conversation`.
- **Rate caps** (counted over `Outbox.CreatedAt`, so they survive restart): `proactivePerRun` 3 (rows of the run in
  the last 24 h) — `reason: rate`. There are no hourly caps: volume per minute/day is governed by `burstPerMinute` and `dailyBudget` (see below).
- **Circuit breaker** (per channel, in memory, `breaker.failureThreshold` 5, `openSeconds` 120, `maxOpenSeconds`
  1800): consecutive `failed`/`ambiguous` outcomes (replies included) open it; after the cool-down exactly one probe
  is let through (half-open) and a failed probe doubles the cool-down. A probe that ends neither way (still
  `pending`, expired) releases the slot. `reason: breaker`; replies are never gated, only feed it.

`delivery_suppressed` reasons: `dedup`, `rate`, `breaker`, `expired`. An `ambiguous` send is reported to the agent as
`Delivery unconfirmed` (it may have arrived) and is still injected into the target session's history.

A subagent / coding-agent follow-up (`followup:{subagentTaskId ?? correlationId}`) is confirmed whenever its row was
written, in any state — releasing it would redeliver into the same key forever — and when the agent answers with no
text (silence sends nothing). Without a row (passthrough) the old rule applies: a send that failed or is ambiguous is
released for redelivery. Accepted limitation: the text of a suppressed or failed follow-up is already in the session
history.

Retries add several `delivery_attempted` events per operation: the state tail lists only the first attempt, and the
delivery report uses the newest terminal event. Metrics (meter `Cortex.Outbound`, counts and ids only):
`outbox.enqueued`, `outbox.terminal`, `outbox.suppressed`, `outbox.retries`, `outbox.ack_latency_ms`,
`outbox.breaker_state`.

## Proactivity governance

Governed kinds: `proactive` and `followup` (never voice, greetings, replies, segments, notices, task records). The
decision (`NotifyGovernor`, pure) runs **before** dedup/caps; first match wins:

1. `notify.enabled=false` (or `Agent:Outbox:Enabled=false`) → send.
2. An active mute rule matches → suppressed (`muted`), nothing stored but the event; the rule's hit count grows.
3. A send the owner asked for — a reply in a directed owner turn, or a **session-timer run** (a timer the owner set) —
   → send, bypassing the caps, quiet hours and the urgent quota. A directed reply also ignores mutes; a timer send
   does not (rule 2 applies to it).
4. Urgent and the urgent quota (`urgentPerDay`, 6) is left → send. Urgent = `send_message urgent` (+ `urgentReason`)
   or a run of a scheduled task created with `urgent: true`. Over quota → governed as normal, and the tool result
   says so. Urgent never bypasses mutes. The quota only matters in quiet hours.
5. Outside active hours (default 08:00–22:00, owner zone) → queued until the next window start.
6. `burstPerMinute` (12, rolling 60 s) or `dailyBudget` (240, owner-local day) used → **rejected**: not sent, not
   queued. `send_message` gets an immediate error (`Not sent: notification burst limit reached (12 per minute).
   Combine messages or try again shortly.` / `Not sent: daily notification limit reached (240 per day).`); a follow-up
   turn (no model to tell) is dropped and logged (metric `notify.decisions{decision=reject,reason}`).
7. Otherwise → sent.

The budget counts `Outbox` rows of kinds `proactive|followup|digest` in states
`pending|sending|sent|delivered|ambiguous` (suppressed/failed rows never count), so it survives restarts; urgent rows
carry `"urgent":true` in `ExtraJson`. When the release time is not before the item's expiry (`queueTtlHours` 18, or
`send_message expiresInMinutes`) the send is suppressed as `expired` at once.

A queued send writes a `NotifyQueue` row (`nq_…`, keyed by the producer's idempotency key) and its text as a
`Messages` row of category `Deferred` (6: hidden from the chat UI, seeding, recall and injection; its insert event is
`internal_note`). No `Outbox` row is written. The producing run gets a **successful** tool result: `Not sent now
(quiet hours 22:00–08:00). Queued as nq_… for the 08:00 digest. Do not resend.` Governed follow-up turns do not stream
chunks (a queued follow-up must not already be on screen).

`NotifyReleaseService` (tick `releaseTickSeconds` 60) drops expired items (`notify_suppressed{reason:expired}`,
payload → `Undelivered`) and sends every due item — every item when forced ("Send digest now") or when governance is
off — as **one** digest: `While you were away — N updates (queued 22:14–06:50):`, one line per item (≤
`digestItemChars`), total ≤ `digestMaxChars`, overflow `(+N more — ask me)`, up to 4 images newest first. It goes
through the outbox as kind `digest` (not policy-gated; idempotency key = hash of the item ids, so a crash between send
and bookkeeping replays) in a `system` run labelled `notification digest`, to the configured channel, else the channel
of the most recent owner message (never voice), else the first item's channel. Items become `digested` and their
payload rows `Proactive` (history-indexed).

Mute rules (`MuteRules`, `mr_…`): `task:{id}`, `producer:{timer|subagent:{id}}`, `topic:{1-3 keywords}` (all
keywords, whole words, case-insensitive), optional expiry (`today`, `week`). Created only by the owner: `notify_mute`
in a main-agent run answering a directed owner message (the model names the delivery — `ev_…`/`op_…`/`ob_…`/`nq_…` —
and the key is derived from recorded provenance), or the Bridge card. One live rule per key (adding again renews).
Rules survive history erasure; erasure only nulls their `SourceMessageRowId`. Erasure deletes queue rows whose
payload is gone.

Events (content-free; no text, keywords or labels):

| Event | Payload |
|---|---|
| `notify_queued` | `queueId, kind, reason, releaseAt, producerKind` (channel = target channel) |
| `notify_suppressed` | `kind, reason (muted\|expired), ruleId?, queueId?` |
| `notify_digested` | `digestOutboxId, items, itemIds[], queuedFrom, queuedTo` |
| `notify_mute_added` | `ruleId, keyType, createdBy, expiresAt?` (no channel) |
| `notify_mute_removed` | `ruleId, by` (no channel) |

The digest's own outbox row records the usual `delivery_*` events; queued items record none of their own. Metrics
(meter `Cortex.Notify`): `notify.decisions{decision,reason}`, `notify.queue_depth`, `notify.digests`,
`notify.digest_items`, `notify.expired`, `notify.mute_hits{keyType}`, `notify.urgent{reason}`.

Configuration `Agent:Notify` (YAML `agent.notify`): `enabled` (true), `activeHours.start`/`end` ("08:00"/"22:00"),
`dailyBudget` 240, `burstPerMinute` 12 (≤ daily; both 1–1000), `urgentPerDay` 6, `queueTtlHours` 18, `digestItemChars` 400,
`digestMaxChars` 3000, `defaultChannel` (null = most recent), `releaseTickSeconds` 60, `retentionDays` 30. The
Bridge card overrides `enabled`, the window, the budgets, the urgent quota and the digest channel
(`<state>/notify-settings.json`). Rollback: `enabled:false` — the next tick sends everything queued as one digest.

## Reply rule

Every **directed** owner message (`MessageSourceBehavior.RequiresReplyOutcome`, true only for `AgentMessageSource.User`;
the Bridge already filters to DMs, mentions and voice) ends with exactly one recorded `reply_outcome`. Scheduled tasks,
timers, subagent completions and coding-agent injections carry no obligation: an empty final text on those turns is
simply not sent. Slash commands (`/compact`, `/context`) and rejected empty messages never reach the LLM and record no
outcome.

There is no `no_reply` tool and no nudge or fallback: a turn that ends with empty final text sends nothing. A doom loop
(three identical tool calls) in a turn that does not answer a directed owner message (timer, scheduled task,
follow-up) stops the turn quietly — a warning log only — instead of sending the "stuck in a loop" apology; directed
turns still send it.

**Turn-end decision** (`ReplyRule.Decide`, applied by `AgentRuntime`):

1. A reply row exists → `replied`, or `reply_failed` when the inline result is `failed` (an `ambiguous` row is still
   `replied` with `delivery: ambiguous`; a later failure report shows only in `delivery_acknowledged`).
2. Cancelled before any reply → `cancelled`. LLM error or doom loop → `error_notice`.
3. Otherwise (empty text, tool-only ending, empty completion, exhausted round budget) nothing is sent and one
   Information log line (conversation and correlation ids) is written; the outcome is `segment_only` when a pre-tool
   segment reached the owner, else `empty`.

**`reply_outcome` payload** (content-free): `outcome`, `rounds`, optionally `outboxId`, `delivery`
(`pending|sent|delivered|ambiguous|failed`), `into`. Older events may also carry `nudged` and `reason`, and the
retired outcomes `no_reply`, `fallback_text`, `fallback_notice`. `CausationId` is the directed
`user_message` event; the idempotency key `reply_outcome:{correlationId}` makes it one event per directed message. A
directed message merged into another turn gets `reply_outcome{outcome: merged, into: <corr>}`.

Reply drop rate = (`empty` + `reply_failed`; `segment_only` is not a drop) / directed turns, computed from `reply_outcome` events; the meter counts
outcomes (`reply.outcome`, `ReplyOutcomeRecorder`).

`Agent:ReplyRule` settings (`agent.replyRule` in YAML): `enabled` true. With the rule disabled no outcome is recorded.

## Nightly consolidation

Author `system`, run id `nightly:{runId}`; payloads are ids, counts and labels only.

| Type | Payload |
|---|---|
| `consolidation_run` | `runId`, `targetDate`, `status` (`completed`, `partial`, `paused`, `skipped_busy`), `steps` (`{name: {status, llmCalls, counts}}`) — one per run, at the end or pause |
| `memory_invalidated` | `memoryId`, `reason` (`contradicted`, `expired`, `superseded`, `unsupported` from memory_verify), `supersededBy?`, `sources` (the deleted memory's refs), `evidenceRefs` (the survivor's refs; for `unsupported` the owner messages memory_verify cited) |
| `memory_verified` | `memoryId`, `kind` (`fact`, `rule`), `verdict` (`outdated`, `overstated`, `wrong`), `action` (`updated`, `invalidated`), `refs` (the owner `msg:` refs cited) — one per memory changed by memory_verify |
| `memory_index_updated` | `version`, `memoryCount`, `words`, `chars`, `sha256`, `source` (`nightly`, or `prune` when a deleted or retitled memory took keywords with it — written by the deterministic pruner, `memoryCount` then is the current memory count) — one per stored memory-index version, written by the store in the same transaction (no run id); never the index text |
| `memory_index_cleared` | `reason` (`memory_disabled`, `memory_reset`, `reset_all`, `import`, `history_purge`, `memory_delete`), `deletedVersions`, `markerVersion` — only when built versions were deleted |
| `rule_proposed` | `proposalId`, `target`, `opCount`, `risk`, `flags` (`skill`, `edit`, `modal`, `fundamental`, `external`) |
| `rule_proposal_decided` | `proposalId`, `decision` (`applied`, `auto_applied`, `rejected`, `expired`, `stale`), `by` (`owner`, `auto`, `expiry`, `stale`) |
| `rule_applied` | `proposalId`, `target`, `auto` |

Digest rewrites reuse `digest_updated` with `source=rewrite`. `memory_invalidated` and `rule_applied` are themselves
review signals on later nights. See [consolidation.md](consolidation.md).

## `event_get`

`event_get { id: "ev_…", includeInternal? }` returns the event, the current text of the message it
describes and its linked evidence, fenced as historical data. Hidden with `history_search` when the
recall tools are off.

## Explicit backfill

Rows stored before the event log get `legacy_import` events with
`.\scripts\Invoke-HistoryBackfill.ps1 [-TenantId default] [-BridgeUrl http://localhost:5080]`.
It runs in a maintenance window (recall and purges wait), is idempotent (a second run reports
`Inserted = 0`) and never resurrects deleted history.

## Encryption at rest

Encryption at rest is enabled from the Bridge **Storage** page (or `Storage:EncryptAtRest: true`) and covers `messages.db`, every history index generation, the memory store and the session snapshot (see [encryption-at-rest.md](encryption-at-rest.md)). The per-tenant master key lives in the Bridge's DPAPI secrets file (never
regenerated if it cannot be decrypted) and is pushed to the agent before credentials on every
connect; the agent holds it in memory only and derives one key per store.

| Situation | Behaviour |
|---|---|
| Key not pushed yet | requests wait `Storage:KeyWaitSeconds` (120) then fail; no file is created; `/health` → `history.storage: awaitingKey` |
| Plaintext `messages.db` | encrypted in place on first open (VACUUM + rekey); plaintext index generations are erased and rebuilt |
| Plaintext memory store | `memory.db` migrated like `messages.db`; content files encrypted one by one (crash-safe, plaintext overwritten) |
| Wrong key | store stays locked, file untouched; `/health` → `failed` |

Encryption is one-way: the marker `storage-encryption.json` keeps it on across configuration resets, and older images cannot read the encrypted files. Keep the recovery kit — losing the Windows profile that holds the DPAPI key otherwise loses the history. The evaluation CLIs (`history-smoke`, `history-eval`, `memory-eval`) refuse to run while encryption is on.

## Integrity gate

```powershell
dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "Category=Integrity"
```

### Evidence ids as memory sources

A memory written by `memory_ingest`/`memory_update` cites the `ev_…` ids of the run's successful tool results (up to 5, newest first, after the owner's `msg:` reference), so `event_get` opens what the fact came from. The ids are collected in memory per run; see [architecture.md](architecture.md#memory-sources).
