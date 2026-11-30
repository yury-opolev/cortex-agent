# Nightly consolidation ("sleep-time")

One owner-zone background job (`NightlyConsolidationService`) that tidies memory and digests and proposes small,
reviewed edits to the agent's self-notes and skills while the owner is away. Spec:
[2026-11-29-background-consolidation-design.md](superpowers/specs/2026-11-29-background-consolidation-design.md).

## When it runs

- Window `startTime`–`windowEnd` (default 03:30–06:00) in the **owner zone** (`OwnerClock.Zone`, `History:TimeZone`),
  DST-safe; a window may cross midnight. The reviewed day (target date) is the owner-local date of the window end minus one.
- One run per target date (`maintenance_runs`, task `nightly-consolidation`). A restart inside the window resumes the
  run at the last checkpoint (`maintenance_steps` cursors, content-free); a step left unfinished carries over to the next night.
- **Never competes with the owner.** Before each step and each LLM call `AgentActivity` checks: storage locked, a turn in
  flight, pending messages, active subagents, an active coding session, a voice session, or an owner message within
  `quietMinutes` (20). Busy → pause and re-check every 10 minutes; still busy at `windowEnd` → status `skipped_busy`.
  A message arriving mid-call cancels that call; its output is discarded.
- No daytime catch-up. The review covers every day since the last completed review (≤ 3).
- Bridge → tenant Settings → "Proposed rule changes" → **Run now** starts a manual run (150-minute window, same guards).

## Steps (fixed order)

1. **hooks** — existing maintenance, no new logic: memory compaction (`MemoryCompactionService.RunTrackedAsync`, which
   still writes the `memory-compaction` run row; its own timer is skipped while consolidation is enabled),
   `MaintenanceStore.PurgeOldRuns`, proposal expiry. History maintenance, outbox and notify-queue prunes keep their own
   frequent timers.
2. **memory_hygiene** — candidates are memories changed since the last hygiene run with their similar neighbours
   (`hygieneMinSimilarity` 0.55 up to the compaction threshold) and time-bound memories (`TimeBoundDetector`: absolute
   dates, weekdays, "until/this week", anchored at the memory's owner-local `UpdatedAt`). One LLM judge call per
   cluster/batch → `keep` or `invalidate{contradicted|expired|superseded, byMemoryId}`. **Code guards:** never
   quarantined, never `owner-edit:` sourced, a superseding memory must exist and be newer, `expired` needs a detected
   date before today, ≤ `maxInvalidationsPerNight` (10). Invalidation = the victim's sources are unioned into the
   survivor, the memory is deleted under the consolidation lock, and a content-free `memory_invalidated` event keeps
   the source refs (there is no memory versioning — the fact can be re-derived from history).
3. **digests** — conversations idle ≥ `digestIdleHours` with ≥ `digestMinMessages` evictable messages get a
   maintenance compaction on their own lane (aborts if a message is pending); a digest with ≥ 5 merges since its last
   rewrite, or ≥ 0.8 × `MaxDigestChars`, is rewritten once (`DigestMerger.RewriteAsync`, `digest_updated source=rewrite`);
   failure keeps the old digest.
4. **review** — signals of the target day (`reply_outcome` failures, mutes, muted suppressions, `memory_invalidated`, and up to 50 first-attempt
   `delivery_attempted` events whose grounding found values not in their run's data — counts and author only)
   plus the owner's directed turns, chunked; the reviewer extracts short lessons with refs (`msg:<id>`, `ev_…`), stored
   encrypted in `RuleLessons`. Coding-agent injections are stored as `user` rows of category `External` (visible to the agent
   and in the chat UI, never the owner's words): the transcript labels them `external`, they count as non-owner content, and
   a `msg:` ref to one resolves to an external origin.
5. **curate** — per target (`self-notes`, `skill:<name>` of an existing skill) one call proposes ≤ 5 **line ops**
   (`add` after an existing heading, `replace`/`remove` a numbered line with its exact old text). Code validates every
   op (precondition, single line ≤ 300 chars, no near-duplicate, size cap, not previously rejected), classifies risk
   (`high` for skills, replace/remove, absolute modals, fundamental headings, any external ref, no cited owner message, or lessons drawn from a review chunk that contained assistant/non-owner text; signal events are not trust-bearing) and stores one
   proposal per target. `autoApplyLowRisk` (default **off**) applies low-risk proposals at once; everything else waits.

## Approval

Bridge → tenant Settings → **Proposed rule changes** (badge on the Settings link): target, risk, rationale, a diff
against the live file, evidence links to History. **Approve** re-checks the precondition (changed file → `stale`),
writes through `SelfNotesStore` / `SkillFileWriter`, invalidates the skill cache and records `rule_applied`.
**Reject** is remembered 90 days (the same ops are never proposed again). Pending proposals expire after
`proposalTtlDays` (14). Approval needs the signed-in Bridge session and an in-page confirm (no password re-entry: the
same session can already edit self-notes directly). The agent sees one state-tail line while proposals wait and
cannot apply them.

## Budget and model

Per night: `maxLlmCalls` (60), `maxInputChars` (1.5M), step caps hygiene 25 / digests 15 / review 12 / curate 4.
Exhausted → the step checkpoints (`budget_exhausted`) and the next night resumes. Hygiene, review and curate use
`model` (null = the memory model); digest merges and rewrites use the default model, like live merges.

## Configuration

`Agent:Consolidation` (YAML `agent.consolidation`): `enabled`, `startTime`, `windowEnd`, `quietMinutes`, `model`,
`maxLlmCalls`, `maxInputChars`, `stepCaps`, `digestIdleHours`, `digestMinMessages`, `hygieneMinSimilarity`,
`maxInvalidationsPerNight`, `maxOpsPerNight`, `autoApplyLowRisk`, `proposalTtlDays`, `fundamentalHeadings`
(`|`-separated). The Bridge edits `enabled`, `startTime`, `windowEnd`, `autoApplyLowRisk` and `maxLlmCalls`; overrides
live in `<state>/consolidation-settings.json`. `enabled: false` restores the previous behaviour (compaction on its own timer).

## Privacy and erasure

Events, logs and metrics carry ids, counts, step names and error classes only — never memory text, lessons,
rationales or file content. Lessons and proposals are in the encrypted `messages.db`. A history purge deletes pending
proposals and lessons citing a purged message/event and blanks the text of decided ones (their op hashes are kept so a
rejection is still remembered).

## Observability

Meter `Cortex.Consolidation`: `consolidation.runs{status}`, `consolidation.step_ms{step}`,
`consolidation.llm_calls{step}`, `consolidation.memories_invalidated{reason}`, `consolidation.invalidations_blocked{guard}`,
`consolidation.digests{kind}`, `consolidation.proposals{risk,state}`, `consolidation.ops_dropped{rule}`.
Events: see [event-log.md](event-log.md#nightly-consolidation).
