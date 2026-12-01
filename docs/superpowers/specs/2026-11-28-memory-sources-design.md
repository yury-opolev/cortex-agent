# Memory sources — design

**Date:** 2026-11-28 · **Status:** approved in brainstorming, awaiting spec review

## Problem

A long-term memory records *what* Emma knows but not *where it came from*. When a remembered fact is doubted — by the
owner or by Emma herself — she has no way to check it, so she either repeats it or apologises and retracts it. A
history purge also cannot tell which memories came from the purged messages; it guesses by creation time.

The messages and tool results the facts come from already have stable ids (message rows in `messages.db`, `ev_…`
evidence ids in the event log). Memories just never record them.

## Goal

One new field per memory: **`sources`**, a short list of references to where the memory came from. Nothing else about
memories changes — no versions, no history, no retention. Updates still overwrite; replacements still replace.

## Non-goals

- Versioning or keeping superseded memories (explicitly rejected).
- Provenance for background deliveries (already done: delivery reports with evidence, #61).
- Changing how memories are searched or ranked.

## The field

`sources`: an ordered list (at most 20, oldest dropped first) of reference strings, opaque to memory-mcp:

| Reference | Meaning |
|---|---|
| `msg:<rowId>` | a message in `messages.db` (user or assistant), opened with `history_read` (`aroundMessageId`) or `event_get` |
| `ev_<id>` | a tool result in the event log, opened with `event_get` |
| `owner-edit:<yyyy-mm-dd>` | the owner created or edited the memory in the Bridge |
| `inferred:msg:<rowId>` | found by the one-time backfill (likely, not recorded) |

An empty list means *unknown* (memories from before this feature that the backfill could not match).

### Storage (memory-mcp)

A `Sources` column (JSON array of strings, default `[]`) on the chunk rows, maintained exactly like `Tags` (every chunk
of a memory carries the same value). The library treats the strings as opaque: it stores, returns, replaces and
filters them, nothing more.

- `MemoryResult` and the memory-mcp API gain `Sources`.
- `IngestAsync`/`UpdateAsync` accept sources. An `UpdateAsync` that changes content without new sources keeps the
  existing ones. A metadata update can replace the list.
- Schema migration: add the column with default `[]` on open (idempotent), as previous migrations do.
- A query "memories with any source in a set" (`HasAnySource(refs)`) for the purge.

## Filling it

1. **Extraction.** `ExtractionEntry` gains `SourceRef` (`msg:<rowId>`). The user-message row id comes from the save at
   `AgentRuntime` (~line 666); the assistant reply's from `TurnResponseDelivery`. The extraction prompt numbers the
   buffered messages (`[m1] User: …`) and each extracted fact returns `sources: ["m1","m3"]`, mapped back to
   `msg:` references; unknown or missing labels fall back to all user messages of the batch.
2. **Consolidation** (`MemoryConsolidationService`):
   - ADD: the fact's sources.
   - UPDATE (merge): union of the existing and the new sources (deduplicated, cap 20).
   - DELETE + ADD (contradiction): the new memory gets the new fact's sources; the old memory is deleted as today.
   - NOOP: the existing memory gains the new sources (it was confirmed again).
3. **Compaction:** a merged duplicate's sources are unioned into the survivor before the duplicate is deleted.
4. **`memory_ingest` / `memory_update` tools:** the current turn's user message (`msg:<rowId>`), available through the
   run scope; for a scheduled task or subagent run, the task's triggering event if any, otherwise none.
5. **Bridge edits/creates:** `owner-edit:<date>` is added.
6. **One-time backfill** (agent job, run from the Storage/Recall page or `Invoke-CortexEval`-style script): for each
   memory with empty sources, a hybrid history search (with the reranker when on) for its title + content, limited to
   messages before the memory's `CreatedAt` (+24 h); the top hit above a score threshold is stored as
   `inferred:msg:<rowId>`. Idempotent; content-free log line (counts only).
   *Amendment:* it runs as a background job owned by `MemorySourceBackfillService` (`StartMemorySourceBackfill` /
   `GetMemorySourceBackfillStatus`, `POST`/`GET /api/tenants/{id}/memories/source-backfill`), because on a large
   store a synchronous hub call timed out and closing the page cancelled it. State is idle/running/completed/failed
   with live total/checked/matched; agent shutdown ends it as failed with error `cancelled`; the Recall page polls
   every 2 s while running.

## Using it

- **`memory_search` / `memory_get`** render one compact line per hit, resolved from the message store (role, channel,
  date — no text):
  `Source: you, discord-dm, 2026-06-28 (msg:18233)` · `Source: inferred — you, 2026-06-28 (msg:18233)` ·
  `Source: owner edit, 2026-11-28` · `Source: unknown`. At most two references shown, plus "+N more".
- **Prompt rule** (system prompt, the truthfulness section): *Before you doubt, correct or retract something you
  remembered, open its source (`history_read` with the message id, or `event_get`). Retract only if the source
  contradicts it; if the source is unknown, say you are not sure instead of apologising.*
- **Bridge Memory page:** each memory shows its sources (date, channel, who) linking to the message in History.
  Owner edits and unknowns shown as text.

## Purge (D3)

`DependentMemoryErasureStep` / `MemoryQuarantine`:

- A memory **all** of whose recorded (`msg:`) sources lie in the purged range is a dependent (review or delete, as
  today).
- A memory with some sources inside and some outside is **not** a dependent; the purged references are removed from
  its list.
- Memories with no recorded sources (empty, only `inferred:` or only `owner-edit`) keep today's time-window rule.

## Errors and safety

- Source rendering never fails a search: a missing row renders as `Source: msg:<id> (deleted)`.
- References carry ids only, never text; logs carry counts only.
- Sources are stored in `memory.db`, encrypted at rest like the rest of it.

## Testing

- memory-mcp: column migration on an existing database, round-trip, update keeps/replaces sources, `HasAnySource`.
- Extraction: labels map to `msg:` ids; missing labels fall back; prompt contains labels, not ids.
- Consolidation: ADD/UPDATE/DELETE/NOOP source rules; cap 20.
- Compaction: union into the survivor.
- Tools: ingest from a user turn records the turn's message.
- Rendering: the four line forms, deleted row, "+N more".
- Purge: all-inside → dependent; mixed → references pruned; no recorded sources → time window.
- Backfill: matches above threshold become `inferred:`, below stay empty, idempotent.

## Amendment 2026-12-01: run evidence as sources

"Filling it" item 4 left memories written by scheduled-task, timer and subagent runs (and follow-up turns on a subagent's
completion) with no source, and a conversation turn cited only the owner's message even when the fact came from a tool
result. Now:

- Each run (`RunProvenance.Evidence`, a thread-safe `RunEvidence`) collects the evidence ids (`ev_…`) of its **successful**
  tool results, appended by `ToolEventRecorder.RecordResultAsync` once the event is stored. Memory tools' own results
  (`memory_search`, `memory_get`, `memory_ingest`, `memory_update`, `memory_delete`) are excluded: a memory is not
  evidence for itself. Storage locked or recording failed → no id → nothing added (no waiting).
- `memory_ingest` / `memory_update` sources (`MemorySources.CurrentTurn`), in **storage order** (oldest first; the list
  is appended to, capped from the front and rendered from the back): up to 5 of the run's evidence ids, oldest to
  newest, then the owner's message `msg:<rowId>` last when the run has one (most prominent, most protected). No
  evidence and no owner message → empty.
- Which tools count: `EvidenceCapture.IsEvidenceTool` (case-insensitive). Memory tools and housekeeping tools
  (`send_message`, `todos_write`, `self_notes_write`, `sub_agent_start`, `history_read`, `event_get`, …) never count.
- A follow-up turn (`SourceSubagentId`) inherits the subagent's evidence: own evidence first, then the subagent's, at
  most 5 evidence ids in total. A subagent completion consumed mid-turn (drained between tool rounds) is inherited
  too, after what the run already cites (`SubagentEvidenceIndex.Inherit(run, taskId)`; inherited ids append and
  deduplicate). The link is an in-memory `SubagentEvidenceIndex` (task id → its recent evidence ids, bounded to
  256 tasks; a run keeps at most 50 ids); the grounding cache is not reused because it only exists while grounding is
  enabled.
- **Kind-aware cap.** `MemorySources.Merge` (in-memory merges, e.g. a new memory) drops `ev_` references first (oldest first) when over 20, then other non-pinned references; owner-edit stays pinned. The same rule runs atomically in the store: memory-mcp's `AddSourcesAsync` takes optional *evict-first prefixes* (Cortex passes `MemorySources.EvictFirstPrefixes` = `ev_` from consolidation, `memory_update` and owner edits), ranking pinned values first, then non-evict-first, then newest, in one statement, so concurrent writers (owner edit, run evidence, prune/quarantine steps) never overwrite each other. Null prefixes keep the oldest-first rule (backfill).
- **Rendering.** `memory_search`/`memory_get` still show at most 2 references plus "+N more", chosen by kind: owner
  edit, `msg:`, `inferred:msg:`, then the newest `ev_`; newest first within a kind.
- Best effort: the evidence is in memory, so after a restart a follow-up has no subagent evidence and cites only its
  own (empty is acceptable; a restart fallback is deferred). Consolidation already classifies `ev_` sources by trust
  (`RefTrustResolver`).