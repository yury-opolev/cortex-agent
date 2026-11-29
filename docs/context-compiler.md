# Context compiler

Every main-agent LLM call (`PromptAssembler.BuildPromptAsync`, once per tool round) is assembled in a cache-friendly order, so the provider's prompt cache survives from one call to the next. Design: `docs/superpowers/specs/2026-11-29-context-compiler-design.md`.

## Prompt shape

```
[0] system  : static system prompt (personality, self-notes, skills, channel, voice, coding relay, static notes)   byte-stable
[1] user    : conversation digest (MessageType.CompactionSummary)                                                    Part B: changes only on compaction
[2..n] ...  : verbatim recent window (session history, OwnerClock-stamped copies)                                    append-only prefix
[n+1] user  : per-turn state tail (MessageType.StateTail), never stored in history                                   changes every call
```

Slot `[1]` is part of the rolling digest, which is not implemented yet; until then the history is summarised by the existing compaction.

## State tail

- A **user-role** message, always the **last** item of the request. It is added after `ContextManager.PrepareMessagesAsync` and the `OwnerClock` stamping. It is never in session history, the session snapshot, `messages.db`, the extraction buffer or the event log.
- It is not a trailing system message: `AnthropicApiClient.BuildAnthropicMessages` folds every system message into the single (cached) system string and `OpenAiResponsesRequestMapper` folds them into `instructions`, which would put volatile bytes back into the cached prefix. A user-role tail works on every client (it merges into the trailing user turn on Anthropic, after the `tool_result` blocks).
- **Token reserve:** the tail is rendered first and its tokens are added to the response reserve passed to `PrepareMessagesAsync`, so trimming never pushes it out.
- **Anthropic history breakpoint:** when the last `LlmMessage` is a `StateTail`, `cache_control: ephemeral` goes on the last content block that precedes it. That is the third breakpoint, after the system block and the last tool. OpenAI, Copilot-OpenAI and Ollama cache by prefix automatically.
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
| 20 | `deliveries` | `IEventLog.ListRecentDeliveriesAsync` (last `RecentHours`) | `07:01 → discord-dm · by scheduled_task "sleep-chart" (task t_42) · acknowledged · ev_… (3 evidence)`; states `acknowledged`/`rejected`/`unknown`; ordinary main-agent replies excluded; newest first | 700 |
| 30 | `scheduled` | `IScheduledTaskReader` (`SchedulerService`) | `[id] "desc" next 18:00 (in 3h20m) · cron <expr>\|once · → <channel>` for tasks due within `DueSoonHours`; `[id] "desc" fired 07:00 (7h40m ago) ×12` for tasks fired within `RecentHours` | 500 |
| 40 | `subagents` | `ISubagentStateReader` (`SubagentSessionStore`) | `[id] "desc" running 42m` plus the goal-state suffix; finished within `RecentHours`: `[id] "desc" completed 1h ago · notified yes\|no` | 500 |
| 50 | `plans` | `TodoStoreResolver.PersistentStore` | `- "name" (1/3 done)` | 400 |

- Each projection fills its budget with whole lines and ends with `(+N more)` (`MaxItemsPerSection` lines at most).
- The builder enforces `MaxChars`: whole sections are dropped from the highest order down and `(+K sections omitted)` is appended.
- A projection that throws is omitted and counted; it never fails the turn.
- Storage locked (`IStorageState.CanServeWithoutWaiting == false`): `deliveries` renders `unavailable (storage locked)` and never waits.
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
