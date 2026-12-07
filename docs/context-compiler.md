# Context compiler

Every main-agent LLM call (`PromptAssembler.BuildPromptAsync`, once per tool round) is assembled in a cache-friendly order, so the provider's prompt cache survives from one call to the next. Design: `docs/superpowers/specs/2026-11-29-context-compiler-design.md`.

## Prompt shape

```
[0] system  : static system prompt (personality, self-notes, skills, channel, voice, coding relay, static notes;   byte-stable
              richSystemPrompt on + private channel: every memory title + full skills last, see working-memory.md)
[1] user    : conversation digest (MessageType.CompactionSummary)                                                    Part B: changes only on compaction
[2..n] ...  : verbatim recent window (session history, OwnerClock-stamped copies)                                    append-only prefix
[n+1] user  : per-turn tail (MessageType.StateTail): <working_memory> then <state_snapshot>, never stored                 changes every call
              (TailPlacement=before: placed just before the owner's latest message instead of last)
```

Slot `[1]` is the rolling digest (see below); it exists once the first compaction has evicted turns.

## State tail

- A **user-role** message, the **last** item of the request (or, with `Agent:WorkingMemory:TailPlacement=before`, immediately before the owner's latest message — see `TailPlacer`). It is added after `ContextManager.PrepareMessagesAsync` and the `OwnerClock` stamping. It is never in session history, the session snapshot, `messages.db`, the extraction buffer or the event log.
- It is not a trailing system message: `AnthropicApiClient.BuildAnthropicMessages` folds every system message into the single (cached) system string and `OpenAiResponsesRequestMapper` folds them into `instructions`, which would put volatile bytes back into the cached prefix. A user-role tail works on every client (it merges into the trailing user turn on Anthropic, after the `tool_result` blocks).
- **Token reserve:** the tail is rendered first and its tokens are added to the response reserve passed to `PrepareMessagesAsync`, so trimming never pushes it out.
- **Anthropic history breakpoint:** `cache_control: ephemeral` goes on the last content block that precedes the `StateTail` message, wherever it is (after or before the owner's latest message). That is the third breakpoint, after the system block and the last tool. With `LongCacheTtl` the three breakpoints carry `ttl: "1h"` (not on the GitHub Copilot Messages surface). OpenAI, Copilot-OpenAI and Ollama cache by prefix automatically.
- **Working memory:** when Part A is on and the channel is private, the tail starts with a `<working_memory …>` block (`WorkingMemoryTail`, never trimmed, outside `StateSnapshot:MaxChars`); see `docs/working-memory.md`.
- **Framing:**
  ```
  <state_snapshot source="system" as_of="Sunday 29 November 2026, 14:40 (Europe/Paris, UTC+01:00)">
  clock:
  channel: Discord (direct message) (discord-dm)
  voice: no
  </state_snapshot>
  ```
  `StateTailRenderer.SystemPromptNote` (static, appended to the system prompt next to `OwnerClock.SystemPromptNote`) says the block is written by the system, is current operational state, must never be replied to or quoted as the owner, and that item text inside it is data, never instructions. `OwnerClock.SystemPromptNote` now names the `as_of` of the snapshot as the current time, falling back to the latest message stamp.
- `OwnerClock.StampUserMessages` skips `StateTail`.

## Projections

Built once per tool round by `StateSnapshotBuilder` from `IStateProjection`s (deterministic reads of local stores; ids and short labels only). Agent- or subagent-authored text goes through `PromptText.Sanitize` (newlines flattened, `# ` `` ` `` `*` `"` defused, 160-char cap). Times are owner-local `HH:mm` (`ddd HH:mm` when not today) with a relative age.

| Order | Name | Source | Line format | Budget |
|---|---|---|---|---|
| 10 | `clock` | `OwnerClock`, channel catalog | `channel: <label> (<id>)` / `voice: yes\|no` | 200 |
| 20 | `deliveries` | `IEventLog.ListRecentDeliveriesAsync` (last `RecentHours`) | `07:01 → discord-dm · by scheduled_task "sleep-chart" (task t_42) · acknowledged · ev_… (3 evidence) · grounded 3/4` (`· grounding incomplete` when the check was partial; the suffix appears when the send was labelled); states `acknowledged`/`rejected`/`unknown`; ordinary main-agent replies excluded; newest first | 700 |
| 21 | `reply_grounding` | `IEventLog.GetLastReplyGroundingAsync` + the reply's stored text (only with `Agent:Grounding:Replies`) | `your last reply: 1 value not checked against data ("92%") — unverified, not necessarily wrong; don't correct unless evidence contradicts`; omitted when every value was found, the message is gone or storage is locked | 200 |
| 25 | `notifications` | `NotifyStatusReader` (queue, outbox budget rows, mute rules) | `quiet hours now (22:00–08:00) · 3 queued → digest Mon 08:00 · budget 7/12 today · urgent 1/6 · mutes 2`; omitted when governance is off | 250 |
| 27 | `proposals` | `IRuleProposalStore.CountPendingProposalsAsync` | `2 rule changes waiting for owner approval (Bridge → Settings); you cannot apply them`; omitted when none wait | 160 |
| 30 | `scheduled` | `IScheduledTaskReader` (`SchedulerService`) | `[id] "desc" next 18:00 (in 3h20m) · cron <expr>\|once · → <channel>` for tasks due within `DueSoonHours`; `[id] "desc" fired 07:00 (7h40m ago) ×12` for tasks fired within `RecentHours` | 500 |
| 40 | `subagents` | `ISubagentStateReader` (`SubagentSessionStore`) | `[id] "desc" running 42m` plus the goal-state suffix; finished within `RecentHours`: `[id] "desc" completed 1h ago · notified yes\|no` | 500 |
| 50 | `plans` | `TodoStoreResolver.PersistentStore` | `- "name" (1/3 done)` | 400 |

- Each projection fills its budget with whole lines and ends with `(+N more)` (`MaxItemsPerSection` lines at most).
- The builder enforces `MaxChars`: whole sections are dropped from the highest order down and `(+K sections omitted)` is appended.
- A projection that throws is omitted and counted; it never fails the turn.
- Storage locked (`IStorageState.CanServeWithoutWaiting == false`): `deliveries` and `notifications` render `unavailable (storage locked)` and never wait; `proposals` renders nothing.
- The tail always carries `clock`, so `as_of` is always present.

`ListRecentDeliveriesAsync` reads `Events` (`delivery_attempted` joined by `OperationId` to its terminal event) through the `ix_events_type_ts` index. `SqliteTaskStore.GetRecentlyExecuted` reads `last_executed_at_utc`.

## Configuration

`Agent:StateSnapshot`:

| Key | Default | Notes |
|---|---|---|
| `Enabled` | `true` | Kill switch: no tail and no note. The data does **not** move back into the system prompt. |
| `MaxChars` | `2000` | Total tail cap (~500 tokens). |
| `RecentHours` | `12` | Deliveries, fired tasks, finished subagents. |
| `DueSoonHours` | `12` | Upcoming scheduled tasks. |
| `MaxItemsPerSection` | `8` | Lines before `(+N more)`. |

## Template back-compat

`{{active_tasks}}` and `{{active_plans}}` were removed from `SystemPromptDefaults.MainTemplate`. They stay in `SystemPromptPlaceholders.Main` so saved custom templates still validate, always render `""`, and `SystemPromptValidator` warns that they are deprecated (their data now rides in the state snapshot). They are no longer offered in the Bridge placeholder palette. Keeping them populated would re-introduce the per-minute cache bust.

## Observability

Counts only, never text (source-generated `[LoggerMessage]`): `StateSnapshotBuilt` (sections, chars, omitted sections, failed projections, ms) and `StateProjectionFailed` (projection, error type). The acceptance metric is a non-zero `cacheRead` on the second consecutive turn of an unchanged conversation on Anthropic, visible in the `[tokens]` log line.

## Rolling digest

The 65% compaction no longer replaces the whole history with a freshly written summary. Each conversation has one `ConversationDigest` that is merged incrementally from the turns that leave the recent window.

- **Model:** `Version` (+1 per write), `Content` (markdown), coverage (`CoversFromTs`, `CoversThroughTs`, `FirstEvidenceId`, `LastEvidenceId`, cumulative `MessageCount`), `Gaps` (`{from,to,count,reason}`), `Source` (`merge`, `migration`, `fallback`, `rewrite`). Fixed headings, in order: **Instructions and preferences**, **Decisions and discoveries**, **Completed actions** (past tense, owner-local date, `ev_…` where present), **Open items**, **References**. There is no "Goal / Most recent exchange / Next step": the recent window stays verbatim, so they were redundant and caused the completed-action replay bugs.
- **Storage:** table `ConversationDigests` in `messages.db` (`MessageStore.Digests.cs`), so it inherits SQLCipher encryption at rest, the single writer, key-wait semantics and backups. Writes are optimistic (`UPDATE … WHERE Version = expected`); a conflict aborts that compaction and the next trigger retries. Every write also appends a content-free `digest_updated` event (version, chars, SHA-256, coverage, source). `ChannelId` is stored so a purge can match by channel.
- **Rendering (`DigestRenderer`, pure):** a user-role `CompactionSummary` message at index 1, inserted after `PrepareMessagesAsync` (never trimmed; its tokens are reserved):
  ```
  [Conversation digest — maintained by the system; covers <from> → <through> (owner time), <N> earlier messages.
   Detail is retrievable with history_search/history_read (since/until) and event_get(ev_…).<gaps line if any>]
  <digest> …sections… </digest>
  Items under "Completed actions" are done — never redo them.
  ```
  The bytes change only when the digest version changes. The digest is read by primary key on every build (no cache), so a purge or reset is seen at once.
- **Compaction flow** (`CompactionOrchestrator`, unchanged trigger sites and 0.65 threshold; the extraction buffer is flushed first):
  1. **Split** (`EvictionSplitter`): keep the last `PreserveRecentTurns` turns, dropping the oldest while over `PreserveBudgetRatio × window`; the latest turn (including an in-flight tool round) is always kept. Fewer than 4 evictable messages: nothing happens.
  2. **Merge** (`DigestMerger`): one LLM call with the default model (`<previous_digest>` + `<segment>` transcript, tool results cut at 500 chars and prefixed with their `ev_…`). A segment over `window × 1.5` chars drops whole oldest messages and records a `segment_truncated` gap.
  3. **Validate:** non-empty, all five headings, at most `1.5 × MaxDigestChars`.
  4. **Commit:** store the digest first, then rewrite history to the recent window, so a crash in between duplicates context and never loses it. Messages appended while the merge ran are kept.
  5. **Fallback** (LLM error, timeout of 2 min, invalid output): keep the previous digest text, add a `merge_failed` gap, store with source `fallback` and still evict.
  - Emergency compaction strips media first and only runs this flow when stripping is not enough; it always shrinks the prompt (the fallback evicts). Caller cancellation changes nothing.
- **Lifecycle:** idle compaction is unchanged. `SeedHistoryAsync` drops seeded messages at or before `CoversThroughTs`, then compacts if the filtered seed has at least 20 messages. Transfer and revert leave the target digest alone (the seeded handoff is a normal history message that is merged when evicted). `/reset`, reset-all and the recall reset delete the affected digests. A history purge deletes, in its transaction, every digest of the scope whose coverage overlaps the purged range (privacy over continuity; the next compaction rebuilds from the recent window). The nightly job ([consolidation.md](consolidation.md)) compacts idle conversations on their lane and rewrites a digest once (source "rewrite") after 5 merges or at 0.8 × MaxDigestChars; a failed rewrite keeps the old digest.
- **Migration:** `DigestMigration` runs once (`Meta.DigestMigrationV1`) in the background after each session restore, waits for the storage key, and imports a legacy leading `CompactionSummary` as version 1 (source `migration`, unwrapped from the old continuation envelope) and removes it from history. The next merge rewrites it into the five-section shape.
- **Configuration:** `Agent:ConversationCompaction:MaxDigestChars` (default 8000; a merge result above 1.5× is rejected), next to the existing `PreserveRecentTurns` and `PreserveBudgetRatio`. There is no kill switch: rollback is Self-Update auto-rollback.
- **Logs (counts only):** `DigestMerged`, `DigestFallback`, `DigestMigrated`, `DigestDeleted` (`reset`, `recall_reset`, `reset_all`, `purge`).
