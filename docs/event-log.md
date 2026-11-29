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
| `delivery_attempted` / `_acknowledged` / `_unknown` | `send_message`, transfer greeting, direct replies | channel, via, evidence IDs, state |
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
`sweepIntervalSeconds` 5, `retentionDays` 30 (the dedup, rate-cap and breaker settings belong to later parts).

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
