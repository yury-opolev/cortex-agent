# Proactivity governance: notify budget, quiet hours, digests, mutes (design)

Status: draft for implementation planning · 2026-11-29 · Synthesis §3.9, §5.6 (P4). Builds on
`2026-11-29-outbox-reply-rule-design.md` (outbox kinds, `suppressed` state, caps, `delivery_*` events) and
`2026-11-29-context-compiler-design.md` (state tail projections).

## 0. Today (code facts)

- Proactive sends: `send_message` → `ProactiveMessageDispatcher` → (after the outbox spec) `IOutbox.SendAsync` with
  kind `proactive`; `transfer_session` → `greeting`; subagent/coding completion text → `followup`.
- Producers: scheduled tasks (`SchedulerService`, run author `scheduled_task`, task id), session timers (`timer`),
  subagents (`subagent`), the main agent in another conversation (`main`). `RunScope.Current` carries author kind/id/label.
- The outbox caps (`proactivePerRun` 3, per-channel 12/h, global 30/h) are **safety rails**, not preferences: over
  the cap the send is dropped (`suppressed(rate)`), nothing is queued.
- `OwnerClock` knows the owner zone (`History:TimeZone` / `CORTEX_TIMEZONE`). Nothing knows "active hours".
- There is no record of "the owner does not want this kind of message"; the agent writes such wishes into self-notes
  free text, where nothing enforces them.

## 1. Goals / non-goals

Goals: (1) the owner gets at most `dailyBudget` non-reply notifications per day and none in quiet hours unless urgent;
(2) nothing useful is lost: deferred messages arrive as **one digest** at the next allowed time; (3) "don't notify me
about this" becomes a durable, enforced, visible and removable mute rule; (4) every decision is a content-free event
and visible to the model in the state tail.

Non-goals: LLM-based "is this worth sending?" scoring (deterministic only in v1); per-channel quiet hours; Do-Not-Disturb
sync with Discord/OS presence; governing replies, segments, notices, `task_record` or voice streaming (never
governed); changing outbox caps; snoozing a single message ("remind me in 1h" stays a scheduler job).

## 2. Decisions

1. **Governed kinds:** `proactive` and `followup`. `greeting` is exempt (owner-initiated "continue in voice"); `digest`
   (new kind, below) is exempt from quiet hours and budget-blocking but consumes one budget unit.
2. **Placement:** a `GovernedOutbox : IOutbox` decorator in front of `Outbox`. Governance runs **before** dedup/caps;
   a governed send that passes is handed to the inner outbox unchanged; queued/suppressed sends never create an
   `Outbox` row.
3. **Order of checks** (first match wins): kill switch off → `send`; mute match → `suppress(muted)`; urgent and
   urgent quota left → `send`; quiet hours → `queue(until = next active start)`; hourly budget used → `queue(until =
   next full hour, clamped into active hours)`; daily budget used → `queue(until = next day's active start)`; else `send`.
4. **Urgency is explicit and rare.**
   - `send_message` gains `urgent: boolean` + `urgentReason: enum[owner_requested_time, time_critical, safety]`
     (required when `urgent`).
   - `schedule_task` gains `urgent: boolean` ("the owner asked to be told at exactly this time"); sends from a run of
     an urgent task are urgent with reason `owner_requested_time` without the model asking.
   - Session-timer runs (owner-set cues, e.g. gym rest) are treated as urgent `owner_requested_time` automatically.
   - Quota `urgentPerDay` (6). Over quota → the send is governed as non-urgent and the tool result says so.
   - Urgent bypasses quiet hours and budget, **never mutes**, and still counts toward the daily budget.
5. **Budget is computed from durable rows**, not counters: count of `Outbox` rows of governed kinds + `digest` in
   states `sending|sent|delivered|ambiguous` with `CreatedAt` in the current owner-local day / last 60 minutes.
   Survives restart; no new counter table.
6. **Digest is deterministic, no LLM.** At the release time all due queue items are rendered into one message:
   ```
   While you were away — 3 updates (queued 22:14–06:50):
   • 22:14 · scheduled task "weather" — Rain from 07:00, 6°C…
   • 06:50 · subagent "flight check" — Gate changed to B12…
   (full text: ask me, or history_search)
   ```
   Each item ≤ `digestItemChars` (400), total ≤ `digestMaxChars` (3000); overflow → `(+N more — ask me)`. Up to 4
   image attachments total, newest first. Sent as outbox kind `digest`, idempotency `digest:{releaseSlot}`, to the
   channel of the most recent owner message (fallback `defaultChannel`). Items keep their original text in
   `Messages` (category `Proactive`) so recall works.
7. **Queue expiry:** items carry `ExpiresAt` (default `queueTtlHours` 18; `send_message` may pass `expiresInMinutes`).
   Expired items are dropped as `suppressed(expired)`, never digested ("rain in 10 minutes" at 08:00 is noise).
8. **Mute rules are keyed, deterministic and owner-scoped:**
   - `task:{scheduledTaskId}`, `producer:{authorKind}:{authorId}` (a subagent label or a timer), `topic:{keywords}`
     (case-insensitive whole-word match of **all** keywords, ≤ 3 keywords, on the outgoing text).
   - Optional `ExpiresAt` ("for today", "for a week").
   - Created by the owner in chat via the agent's `notify_mute` tool, or in the Bridge. Never created by a scheduled
     task, timer or subagent run (tool absent from their tool sets; enforced by `RunScope` author kind = `main`
     and the current turn being a directed owner message).
   - A mute suppresses the notification only; the task keeps running. The tool result suggests deleting the task if
     its only purpose is the muted message.
9. **"This" is resolved by the model, checked by code:** `notify_mute` takes the delivery it refers to
   (`deliveryRef: ob_…|op_…|ev_…`, shown in the state-tail deliveries projection) and a scope; code derives the key
   from that delivery's run provenance. Free-text topics need explicit `keywords`.

## 3. Components

New (Agent.Host, `Outbound/Governance/`):
- `NotifyGovernor.cs` (pure decision: `Decide(NotifyRequest, NotifyContext) → NotifyDecision`).
- `GovernedOutbox.cs` (decorator; queue write, events, tool-facing result text).
- `ActiveHours.cs` (owner-zone window maths, DST-safe, overnight windows like 22:00–08:00).
- `INotifyQueueStore.cs` + `Storage/MessageStore.NotifyQueue.cs`; `IMuteRuleStore.cs` + `Storage/MessageStore.MuteRules.cs`.
- `DigestComposer.cs` (pure: items → text + attachments); `NotifyReleaseService.cs` (`BackgroundService`, 60 s tick,
  `TimeProvider`; releases due items, expires stale ones).
- `NotifySettingsStore.cs` (runtime overrides in `<state>/notify-settings.json`, same pattern as `RecallSettingsStore`).
- `Tools/BuiltIn/NotifyMuteTool.cs` (`notify_mute`), `NotifyUnmuteTool.cs` (`notify_unmute`), `NotifyMutesListTool.cs`.
- `Agent/Context/Projections/NotificationsProjection.cs` (state tail, order 25).

Modified: `SendMessageTool` (urgent, urgentReason, expiresInMinutes), `ScheduleTaskTool` + `ScheduledTask`
(`Urgent`), `SqliteTaskStore` (column), `OutboundRequest` (+`Urgent`, `UrgentReason`, `ExpiresAt`, `ProducerKey`),
`ToolPayloadPolicy` (`notify_mute`/`notify_unmute`/`notify_mutes_list` → metadata-only), `EventTypes`, subagent and
task tool-exclusion lists, `Program.cs` (decorator registration), Contracts (`IAgentHub` notify methods, DTOs),
Bridge `TenantEndpoints` + `HubClient` + `tenant-settings.js` (card), docs (`architecture.md`, `event-log.md`).

### Schema (messages.db, encrypted; `CREATE TABLE IF NOT EXISTS`)
```sql
CREATE TABLE IF NOT EXISTS NotifyQueue (
  Id TEXT PRIMARY KEY,                 -- nq_…
  MessageRowId INTEGER NOT NULL,       -- text lives in Messages (category Proactive); not duplicated
  Kind TEXT NOT NULL, ChannelId TEXT NOT NULL, ProducerKey TEXT NOT NULL, ProducerLabel TEXT NULL,
  RunId TEXT NULL, OperationId TEXT NULL,  -- reserved op id; its delivery_* events are written at release
  Reason TEXT NOT NULL,                -- quiet_hours | hourly_budget | daily_budget
  ReleaseAt TEXT NOT NULL, ExpiresAt TEXT NOT NULL,
  State TEXT NOT NULL,                 -- queued | digested | expired | discarded
  DigestOutboxId TEXT NULL, CreatedAt TEXT NOT NULL);
CREATE INDEX IF NOT EXISTS ix_nq_state ON NotifyQueue (State, ReleaseAt);
CREATE TABLE IF NOT EXISTS MuteRules (
  Id TEXT PRIMARY KEY,                 -- mr_…
  KeyType TEXT NOT NULL, KeyValue TEXT NOT NULL, Label TEXT NULL,   -- label = task description / producer label
  CreatedBy TEXT NOT NULL,             -- chat | bridge
  SourceRef TEXT NULL,                 -- msg:<rowId> of the owner's request
  ExpiresAt TEXT NULL, HitCount INTEGER NOT NULL DEFAULT 0, LastHitAt TEXT NULL,
  CreatedAt TEXT NOT NULL, RemovedAt TEXT NULL,
  UNIQUE (KeyType, KeyValue, RemovedAt));
```
Queued item text is written as a `Messages` row with new `MessageCategory.Deferred` (excluded from re-seed and history
injection like `Undelivered`); on digest delivery it flips to `Proactive`; on expiry to `Undelivered`. Erasure deletes
queue rows by `MessageRowId`; mute rules are owner settings and survive history purge (their `SourceRef` is nulled).

## 4. Interfaces (testability)

```csharp
public sealed record NotifyRequest(string Kind, string ChannelId, string Text, string ProducerKey, string? TaskId,
    bool Urgent, string? UrgentReason, DateTimeOffset? ExpiresAt);
public sealed record NotifyContext(DateTimeOffset Now, TimeZoneInfo Zone, NotifySettings Settings,
    int SentToday, int SentLastHour, int UrgentToday, IReadOnlyList<MuteRule> ActiveMutes);
public abstract record NotifyDecision { Send; Queue(DateTimeOffset ReleaseAt, string Reason); Suppress(string Reason, string? RuleId) }
public static class NotifyGovernor { public static NotifyDecision Decide(NotifyRequest r, NotifyContext c); }
public static class ActiveHours { bool IsActive(DateTimeOffset now, TimeZoneInfo zone, TimeOnly start, TimeOnly end);
                                  DateTimeOffset NextStart(DateTimeOffset now, TimeZoneInfo zone, TimeOnly start, TimeOnly end); }
public static class DigestComposer { DigestMessage Compose(IReadOnlyList<QueuedNotification> items, DigestLimits limits, OwnerClock clock); }
```
`NotifyGovernor`, `ActiveHours`, `DigestComposer` are pure; stores have in-memory fakes; time via `FakeTimeProvider`.

## 5. Tool-facing behaviour

- Queued: `Not sent now (quiet hours 22:00–08:00). Queued as nq_… for the 08:00 digest. Do not resend.` — the send is
  a success for the producing run (it must not retry or escalate to `urgent`).
- Muted: `Not sent: the owner muted notifications for task "weather" (rule mr_…, 2026-11-28). Do not resend.`
- Urgent over quota: `Urgent quota (6/day) used; governed as a normal notification: queued …`.
- `notify_mute { deliveryRef?, scope: task|producer|topic, keywords?: string[≤3], duration?: today|week|forever }`
  → `Muted task "weather" (mr_…). The task still runs; delete it with schedule_task if it only sends this.`
- `notify_unmute { ruleId }`, `notify_mutes_list {}` (ids, labels, hit counts — no text).
- One static system-prompt line (cache-stable): "When the owner says not to notify them about something, call
  `notify_mute` for the delivery they mean; do not write it into self-notes."

## 6. State tail and events

`NotificationsProjection` (order 25, budget 250 chars):
`notifications: quiet hours now (22:00–08:00) · 3 queued → digest 08:00 · budget 7/12 today · urgent 1/6 · mutes 2`.

Events (content-free; `Events` table, `CausationId` = the request's run/tool-call event):
- `notify_queued{queueId, kind, reason, releaseAt, producerKind}`; `notify_suppressed{reason: muted|expired, ruleId?, kind}`;
- `notify_digested{digestOutboxId, items, queuedFrom, queuedTo}` (one per digest, item ids in payload);
- `notify_mute_added{ruleId, keyType, createdBy, expiresAt?}`, `notify_mute_removed{ruleId, by}`.
- A queued send records `delivery_attempted` only when actually released (inside the digest operation); the
  `notify_queued` event carries the deferred `OperationId` so delivery reports can say "delivered in the 08:00 digest".
- `DeliveryReportRenderer` adds one line for digested items: `Delivered inside a digest at 08:00 (deferred: quiet hours).`

## 7. Configuration (`agent.yaml` defaults; Bridge overrides in `notify-settings.json`)
```yaml
notify:
  enabled: true                 # false = no governance (outbox caps still apply)
  activeHours: { start: "08:00", end: "22:00" }   # owner zone (History:TimeZone)
  dailyBudget: 12               # governed sends + digests per owner-local day
  hourlyBudget: 4
  urgentPerDay: 6
  queueTtlHours: 18
  digestItemChars: 400
  digestMaxChars: 3000
  defaultChannel: null          # null = channel of the most recent owner message
  releaseTickSeconds: 60
  retentionDays: 30             # terminal queue rows
```
Validation: `start != end`; budgets 1–100; `hourlyBudget ≤ dailyBudget`.

## 8. Bridge UI (small card on the tenant **Settings** page, under Self-notes)

"Notifications" card: active hours (two time inputs, zone shown read-only), daily/hourly budget, urgent per day,
digest channel (dropdown of channels, "most recent" default); a status line `3 queued · next digest 08:00 · 7/12 today`
with a **Send digest now** button; a **Mutes** table (label, scope, created, expires, hits, Remove). Endpoints:
`GET/PUT /api/tenants/{id}/notify/settings`, `GET /api/tenants/{id}/notify/status`, `GET/POST/DELETE
/api/tenants/{id}/notify/mutes[/{ruleId}]`, `POST /api/tenants/{id}/notify/release`. Hub: `GetNotifySettings`,
`SetNotifySettings`, `GetNotifyStatus`, `ListMuteRules`, `AddMuteRule`, `RemoveMuteRule`, `ReleaseNotifyQueue`.

## 9. Observability (counts only)
Meter `Cortex.Notify`: `notify.decisions{decision, reason}`, `notify.queue_depth` (gauge), `notify.digests`,
`notify.digest_items` (histogram), `notify.expired`, `notify.mute_hits{keyType}`, `notify.urgent{reason}`.
`[LoggerMessage]` lines carry ids, kinds, reasons, counts; never text, keywords or labels.

## 10. Migration

Additive tables, column `Urgent` (default 0) on scheduled tasks, new categories/kinds. No backfill. Default config
changes behaviour on deploy (quiet hours start the first night): the release notes and the Bridge card say so.
Existing self-notes lines like "don't send me weather after 22:00" stay; the owner can convert them to mutes from
the card (manual). Rollback: `notify.enabled: false`; queued items are released as one digest on disable.

## 11. Risks

- **A missed real-time cue** (governance queues something time-critical). Mitigations: timer runs and urgent tasks
  are urgent automatically, `expiresInMinutes`, and the queued tool text tells the model; watch `notify.urgent` and
  queued-then-expired counts.
- **Urgent abuse by the model.** Quota, enum reason, and `notify.urgent{reason}` monitoring; urgent never bypasses mutes.
- **Over-broad topic mutes** silencing wanted messages. All keywords must match; hits are visible in the Bridge.
- **Digest staleness.** TTL drop and newest-first attachments; items are short excerpts with recall pointers.
- **Owner zone wrong** (`History:TimeZone` unset → machine zone). The card shows the zone used.

## 12. Test plan

Unit (`NotifyGovernorTests`, `ActiveHoursTests`, `DigestComposerTests`, `GovernedOutboxTests`; fakes + `FakeTimeProvider`):
- decision order: mute beats urgent; urgent beats quiet hours; quiet → queue at next start; hourly → next hour clamped
  into active hours; daily → next day start; urgent over quota → governed as normal.
- overnight window 22:00–08:00 and same-day window; DST spring/autumn in Europe/Paris; start == end rejected.
- budget counts derived from outbox rows (sent/ambiguous count, suppressed/failed do not); restart keeps counts.
- timer run and urgent-task run are urgent without the flag; non-main runs cannot call `notify_mute`.
- topic mute requires all keywords, whole words, case-insensitive; expired mute ignored; hit count increments.
- digest: ordering, per-item and total truncation, `(+N more)`, attachment cap, expired items excluded, idempotent
  release (two ticks → one digest), items flip `Deferred → Proactive`.
- events: key sets asserted text-free; `notify_queued` carries the deferred operation id.
Integration (real `MessageStore`, encryption on once): queue → restart → release → one outbox `digest` row; erasure of
the channel deletes queue rows; Bridge endpoints round-trip settings and mutes (Bridge.Tests with a fake hub client).

## Amendment 2026-11-30

The hourly budget was removed and the daily budget raised to 240. A rolling-minute **burst cap** (urstPerMinute, 12) was added; over the burst cap or the daily budget a send is **rejected** (a send_message tool error; a follow-up is dropped and logged) instead of queued. Session-timer sends count as owner-requested: they bypass the caps, quiet hours and the urgent quota, but mutes still apply. Quiet-hour queueing and digests are unchanged. See `docs/event-log.md`.

