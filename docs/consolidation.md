# Nightly consolidation ("sleep-time")

One owner-zone background job (`NightlyConsolidationService`) that tidies, verifies and indexes memory, refreshes digests and proposes small,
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
- No daytime catch-up. The review and memory_verify each cover every day since their last completed day (≤ 3).
- **Paused steps.** `pausedSteps` (`|`-separated, default `review|curate`) are skipped as done each run: no LLM
  calls, no cursor, no budget use, one `step … paused by configuration` log line and `{"paused":1}` in the run event.
  A paused `review` or `memory_verify` (the steps with their own last-completed day, `ISkippableStep`) advances that day
  to the run's target date, as does `memory_verify` when memory is disabled, so re-enabling it processes only new days
  instead of replaying the oldest missed ones. `memory_hygiene`, `memory_index`, `digests` and `curate` keep no day state
  (a paused `memory_index` leaves the last index in place).
  `hooks` cannot be paused (validation error). Not edited by the Bridge: set it in config or in
  `consolidation-settings.json`.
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
3. **memory_verify** ("dreaming", [spec](superpowers/specs/2026-12-01-nightly-dreaming-memory-verify-design.md)) —
   every owner-local day since the last verified day (≤ 3, state `consolidation-verify`, cursor
   `yyyy-MM-dd|chunk|runId|changes`) is chunked like the review (no signals). The judge's transcript holds **only the
   owner's messages** (`[msg:id owner HH:mm] text`, owner-local time, one line, `</` neutralised): assistant replies,
   external injections and tool lines never reach it. Chunks without owner messages are
   skipped. Related memories per chunk (≤ `verifyMaxMemoriesPerChunk`, 8): those created from the chunk (`FromChunk`:
   cites a `msg:` source in the chunk **and** was created at/after the chunk's first message, so an extraction after
   midnight still counts), then the top 3 hits of one hybrid `memory_search`-engine query (no reranker) per owner
   message of at least `verifyMinQueryChars` (12), merged by best rank. Owner-edited and quarantined memories are
   excluded, and so are search hits created **or updated** after the chunk. One judge call per chunk returns `kind`
   (`fact`/`rule`) and a verdict (`confirmed`, `outdated`, `overstated`, `wrong`, `none`) with the owner `msg:` refs
   that prove it. **Only the owner's own words are evidence.** Code applies it: `confirmed`/`none` → counted;
   `outdated` fact or `overstated` → content replaced by `newText` (id, title and tags kept; re-embedded) and the
   cited refs added as sources; any `outdated`/`overstated` rewrite needs `explicitChange` (the owner explicitly
   states a change or correction, for facts too: "I now train on Tuesday") unless the **current** memory already
   starts with "As of " (provably a dated fact) — independent of the `kind` label — else counted `rule_change_ignored`. For such an undated memory the model flag is not enough: a cited owner message must also contain a change phrase (case-insensitive, whole words: "from now on", "no longer", "not anymore", "any more", "anymore", "instead", "actually", "changed", "switched", "moved", "stopped", "started", "these days", "nowadays", "now i", "i now", "don't want", "do not want", "prefer"; list in `VerifyChangeSignal`), otherwise `rule_change_ignored` too; `wrong` → only for memories created from the chunk, deleted through the hygiene invalidator
   (reason `unsupported`; the invalidator re-checks `UpdatedAt` under the lock). **Guards:** every ref an owner
   message of the chunk; never owner-edited or quarantined; `newText` one line, ≤ 300 chars, changed, no
   secret-shaped token (shared redactor + sanitiser residual rules: long letters+digits tokens, and "key/pin/code is
   <value containing a digit>"), facts start with "As of "; `newText` must be grounded in the cited owner
   messages (guard `ungrounded_text`: after dropping a leading "As of <date>:", ≥ 60% of its words of 3+ letters/digits,
   minus a small stopword list incl. "owner", occur in the cited messages; a trailing plural "s" is ignored, no other
   stemming, so a loose paraphrase is blocked), and by meaning: a negation in `newText` (not, no, never, none, without, don't, …, any `n't`) needs a negation in the cited messages, and every number in `newText` (after the date prefix, e.g. 82.5) must appear verbatim in them; `wrong` is blocked with guard `merged` when a from-chunk
   memory was updated after its creation (it may now carry other content); ≤ `maxVerifyChangesPerNight` (20) changes
   per run across days (`capped`); re-read under the consolidation lock, skipped as `stale` if the content or
   `UpdatedAt` changed. The cursor advances to the next chunk once a chunk is applied; if a step throws, the runner
   keeps the step's last checkpointed cursor so the next run resumes there.
4. **memory_index** ([spec](superpowers/specs/2026-12-03-memory-index-design.md)) — a topic map of what the memories are
   about, shown to the agent on every turn of the private channels (`## What you have notes about`, right after `## Memory`
   in the system prompt; never in `discord-guild` or an unknown channel, where other people read the replies)
   so it knows when a `memory_search` is worth doing. Topics and short keywords only, never facts. Memory disabled → the
   index is cleared, no call. Otherwise every non-quarantined memory's id and title is read (untitled: the first 80
   characters of its content); an unchanged set of (id, title) pairs (SHA-256 fingerprint stored with the index) → no
   call; zero memories → an empty index, no call. One call (`stepCaps.index`, 2: the build and at most one retry; up to
   8,192 output tokens) gets the
   previous index (`<previous_index>`) and the titles (`<titles>`, one per line, flattened, `</` neutralised, passed
   whole) and returns `- topic: keyword, …` lines, keeping the previous topics and order where they still fit. **Code
   validates** and keeps the previous index on any failure: every line `- topic: keywords`, no real secret shape (the
   narrow `WorkingMemorySecretCheck`: provider key/token formats, secret-looking `password=…` assignments, credentialed
   URLs — so "password manager" or "token budget" are fine keywords), no digits except in tokens a current title contains (`digits`: product and model names like "RTX 5090" stay; the prompt says to keep them exactly as titled), topic names and keywords of at most five words with no sentence punctuation,
   every keyword word present in a current title (`too_long`, `ungrounded`; topic names are exempt from grounding), not
   empty while memories exist, not cut at the output-token limit, at most
   `memoryIndexRunawayChars` (30,000) characters — a malfunction guard, nothing is ever truncated. A rejected answer
   gets **one retry** that names the broken rule (never the rejected text; `index_retried`, `index_retry_<rule>`); only
   when the retry fails too is the index rejected (`index_rejected`, `index_rejected_<rule>`) and the previous one kept. Just before
   writing, the step re-reads the current titles and prunes the validated index (a memory deleted during the call would
   otherwise keep its keywords; counter `index_pruned_before_write`). Versions live in the
   encrypted `messages.db` (table `MemoryIndex`, newest 7 kept, read on every prompt build). A memory reset, reset-all or
   memory import clears them (an empty marker keeps versions monotonic, so a build in flight is dropped as
   `index_conflict`) and the next night rebuilds. A single memory deletion or title edit does **not** clear it (consolidation
   and compaction do both during the day, which would leave the agent without an index): a deterministic **pruner**
   (no LLM) drops from the stored index the keywords no current title supports — the validator's own grounding rule — and
   any topic line left without keywords (or, once a keyword was removed, whose topic name shares no word with any current
   title), stores the result as a new version (`source` `prune`, same optimistic versioning;
   a conflict is dropped) and leaves every other line byte for byte; nothing left → an empty version; no index → nothing
   (counter outcome `pruned`). It runs from a decorator on `IMemoryService`, so the hub, the agent's own tools,
   consolidation and compaction are all covered (an untitled memory's content edit counts because its stand-in title is its
   content); prunes are serialised and run with their own 10 s token (a cancelled caller cannot skip one), and a failure or
   timeout never fails the memory operation. A history purge that deletes
   dependent memories (`dependentMemories=delete`)
   and the Recall quarantine bulk delete still clear the index (wholesale paths); a purge that
   only quarantines needs nothing. Owner view:
   Recall page → "What Emma knows about".
   Every run, whatever its outcome, also refreshes the rich system prompt (Experiments → `richSystemPrompt`, replay
   setting S1; see `working-memory.md`).
5. **digests** — conversations idle ≥ `digestIdleHours` with ≥ `digestMinMessages` evictable messages get a
   maintenance compaction on their own lane (aborts if a message is pending); a digest with ≥ 5 merges since its last
   rewrite, or ≥ 0.8 × `MaxDigestChars`, is rewritten once (`DigestMerger.RewriteAsync`, `digest_updated source=rewrite`);
   failure keeps the old digest.
6. **review** — signals of the target day (`reply_outcome` failures, mutes, muted suppressions, `memory_invalidated`, and up to 50 first-attempt
   `delivery_attempted` events whose grounding found values not in their run's data — counts and author only)
   plus the owner's directed turns, chunked; the reviewer extracts short lessons with refs (`msg:<id>`, `ev_…`), stored
   encrypted in `RuleLessons`. Coding-agent injections are stored as `user` rows of category `External` (visible to the agent
   and in the chat UI, never the owner's words): the transcript labels them `external`, they count as non-owner content, and
   a `msg:` ref to one resolves to an external origin.
7. **curate** — per target (`self-notes`, `skill:<name>` of an existing skill) one call proposes ≤ 5 **line ops**
   (`add` after an existing heading, `replace`/`remove` a numbered line with its exact old text). Code validates every
   op (precondition, single line ≤ 300 chars, no near-duplicate, size cap, not previously rejected), classifies risk
   (`high` for skills, replace/remove, absolute modals, fundamental headings, any external ref, no cited owner message, or lessons drawn from a review chunk that contained assistant/non-owner text; signal events are not trust-bearing) and stores one
   proposal per target. `autoApplyLowRisk` (default **off**) applies low-risk proposals at once; everything else waits.

**Accepted risk:** text the owner pastes or forwards (emails, web pages) is stored as owner messages and counts as the owner's words. Mitigations: owner-edited memories are never touched, grounding (words, negations, numbers) + the change phrase requirement + the nightly cap.

## Approval

Bridge → tenant Settings → **Proposed rule changes** (badge on the Settings link): target, risk, rationale, a diff
against the live file, evidence links to History. **Approve** re-checks the precondition (changed file → `stale`),
writes through `SelfNotesStore` / `SkillFileWriter`, invalidates the skill cache and records `rule_applied`.
**Reject** is remembered 90 days (the same ops are never proposed again). Pending proposals expire after
`proposalTtlDays` (14). Approval needs the signed-in Bridge session and an in-page confirm (no password re-entry: the
same session can already edit self-notes directly). The agent sees one state-tail line while proposals wait and
cannot apply them.

## Budget and model

Per night: `maxLlmCalls` (60), `maxInputChars` (1.5M), step caps hygiene 25 / verify 12 / index 2 / digests 15 / review 12 / curate 4.
Exhausted → the step checkpoints (`budget_exhausted`) and the next night resumes. Hygiene, verify, index, review and curate use
`model` (null = the memory model); digest merges and rewrites use the default model, like live merges.

## Configuration

`Agent:Consolidation` (YAML `agent.consolidation`): `enabled`, `startTime`, `windowEnd`, `quietMinutes`, `model`,
`maxLlmCalls`, `maxInputChars`, `stepCaps`, `digestIdleHours`, `digestMinMessages`, `hygieneMinSimilarity`,
`maxInvalidationsPerNight`, `maxOpsPerNight`, `autoApplyLowRisk`, `proposalTtlDays`, `fundamentalHeadings`,
`pausedSteps` (default `review|curate`), `maxVerifyChangesPerNight` (20), `verifyMaxMemoriesPerChunk` (8),
`verifyMinQueryChars` (12), `memoryIndexRunawayChars` (30,000; malfunction guard, never truncates)
(`|`-separated lists). `stepCaps` includes `verify` and `index` (2). The Bridge edits `enabled`, `startTime`, `windowEnd`, `autoApplyLowRisk` and `maxLlmCalls`; overrides
live in `<state>/consolidation-settings.json`. `enabled: false` restores the previous behaviour (compaction on its own timer).

## Privacy and erasure

Events, logs and metrics carry ids, counts, step names and error classes only — never memory text, lessons,
rationales or file content. Lessons and proposals are in the encrypted `messages.db`. A history purge deletes pending
proposals and lessons citing a purged message/event and blanks the text of decided ones (their op hashes are kept so a
rejection is still remembered). memory_verify keeps no new text: its events, logs and metrics carry ids, counts, kinds,
verdicts and guard names; the sources it adds are ordinary `msg:` refs, pruned by the existing source prune when their
messages are purged.
The memory index (topics and keywords only) is stored only in the encrypted `messages.db`, sent only to the consolidation
model and shown only to the signed-in owner; its events, logs and metrics carry versions, counts, hashes and rule names.

## Observability

Meter `Cortex.Consolidation`: `consolidation.runs{status}`, `consolidation.step_ms{step}`,
`consolidation.llm_calls{step}`, `consolidation.memories_invalidated{reason}`, `consolidation.invalidations_blocked{guard}`, `consolidation.memory_verify{verdict,kind}`, `consolidation.verify_blocked{guard}`, `consolidation.memory_index{outcome}` (`built`, `unchanged`, `rejected`, `cleared`, `failed`, `conflict`, `pruned`),
`consolidation.digests{kind}`, `consolidation.proposals{risk,state}`, `consolidation.ops_dropped{rule}`.
Events: see [event-log.md](event-log.md#nightly-consolidation).
