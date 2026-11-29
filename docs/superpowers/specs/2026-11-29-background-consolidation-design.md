# Background consolidation ("sleep-time") (design)

Status: draft for implementation planning · 2026-11-29 · Synthesis §3.8, §5.5, §5.7 (P4). Builds on
`2026-11-29-context-compiler-design.md` (digests, `digest_updated`), `2026-11-29-outbox-reply-rule-design.md`
(`reply_outcome`), `2026-11-29-proactivity-governance-design.md` (mutes) and `docs/superpowers/specs/2026-11-28-memory-sources-design.md`
(memory `sources`). **Memory versioning was rejected by the owner: nothing here keeps old memory versions or history tables.**

## 0. Today (code facts)

- `MemoryCompactionService` (BackgroundService): near-duplicate merge sweep at `PreferredTimeOfDay`, catch-up via
  `MaintenanceStore` (`maintenance.db`, unencrypted, content-free: task name, target date, status) and
  `NightlyTaskScheduler`. It computes delays with `DateTimeOffset.Now`/`DateTime.Now` = **container zone (UTC)**, not
  the owner zone. `MaintenanceStore.EnsureSchema` **drops its tables** when the schema version rises.
- `MemoryConsolidationService` decides ADD/UPDATE/DELETE/NOOP per new fact and owns the memory write lock
  (`AcquireConsolidationLockAsync`). Contradictions are only caught when a new fact arrives; stale facts
  ("dentist on Tuesday") live forever.
- `HistoryMaintenanceService` (10-min tick): erasure resume + weekly VACUUM. `MemoryQuarantine` (D10) hides memories.
- Self-notes: `SelfNotesStore` (`<state>/self-notes.md`, ≤ 16,000 chars, freeform markdown, injected into the system
  prompt). Skills: `<data>/skills/<name>/SKILL.md`, `SkillRegistry` (cached, `Invalidate()`). Both are edited only by
  the live agent (`self_notes_write`, `file_write`) or the owner in the Bridge (Settings → Self-notes).
- Known failure (memory `deab25ed`): agent-authored absolute rules caused false retractions; the owner banned adding
  new anti-fabrication rules after complaints.
- There is no "agent busy" signal; `AgentMessageChannel` serializes lanes, `SubagentRunnerRegistry.ActiveCount` exists.

## 1. Goals / non-goals

Goals: (1) one nightly, owner-zone, resumable maintenance job that never competes with the owner; (2) fresher digests;
(3) contradicting/stale memories removed with a content-free, sourced record; (4) a reviewed, small-delta way for the
agent to learn from the day's feedback — proposals, not silent rewrites; (5) hard LLM-call caps.

Non-goals: memory versions/valid-from/valid-to/history tables; full LLM rewrites of self-notes or skills; gating the
live `self_notes_write`/`file_write` tools (unchanged in v1); a playbook file format migration (self-notes stay
markdown; proposals are line-level deltas); daytime catch-up for LLM steps; personality edits.

## 2. Decisions

1. **One job, `NightlyConsolidationService`** (BackgroundService), start `startTime` 03:30 owner zone
   (`OwnerClock.Zone`), window until `windowEnd` 06:00. Steps run in fixed order, each checkpointed:
   `a.hooks → c.memory_hygiene → b.digests → d.review → d.curate`. Hygiene runs before digests so a digest never
   re-cites a fact invalidated the same night.
2. **(a) Existing hooks, no new logic:** `MemoryCompactionService.RunOnDemandAsync` (its own timer is not started while
   `consolidation.enabled`), `HistoryMaintenanceService.RunOnceAsync`, `MaintenanceStore.PurgeOldRuns`, outbox and
   notify-queue retention prunes. Each hook is an `IConsolidationStep` adapter.
3. **Busy = skip/pause, never interrupt.** `IAgentActivity.IsBusy` is true when any lane has a turn in flight, the last
   owner message is < `quietMinutes` (20) old, a subagent or coding session is active, a scheduled task is executing,
   or a voice session is connected. Checked before each step and before each LLM call. Busy → checkpoint, re-check
   every 10 min until `windowEnd`; still busy → run status `skipped_busy`, cursors kept, the next night resumes.
   A directed owner message arriving mid-call cancels that call (linked token); its partial output is discarded.
4. **Missed nights:** no daytime catch-up. The next night's review covers every day since the last completed review
   (≤ 3 days, `NightlyTaskScheduler.GetMissedDates`); hygiene and digests are stateless sweeps.
5. **(b) Digests:** for each conversation idle ≥ `digestIdleHours` (6) whose history beyond the recent window has
   ≥ `digestMinMessages` (8) messages → a maintenance compaction **on the conversation lane** (same
   `CompactionOrchestrator` flow; aborts if a message is pending). Then a **rewrite** when ≥ 5 merges since the last
   rewrite (counted from `digest_updated` events) or digest ≥ 0.8 × `MaxDigestChars`: one call
   `DigestMerger.RewriteAsync(previous)` (dedupe, age completed actions, keep headings, keep `ev_` ids), same
   validation, optimistic version, `source=rewrite`; failure keeps the old digest.
6. **(c) Memory hygiene = invalidate by deletion.**
   - Candidates: (i) memories created/updated since the last hygiene run, each with its neighbours from
     `FindSimilarAsync` in the band [`hygieneMinSimilarity` 0.70, compaction threshold) — clusters of ≤ 5;
     (ii) time-bound memories, found deterministically (`TimeBoundDetector`: absolute dates, weekday/relative phrases,
     "currently/until/this week") — batches of 10.
   - One LLM judge call per cluster/batch, given today's owner-local date and each memory's id, content, `CreatedAt`,
     `UpdatedAt`, sources summary. Output per memory: `keep` | `invalidate{reason: contradicted|expired|superseded,
     byMemoryId?}`.
   - Code-enforced guards: never quarantined memories; never memories with an `owner-edit:` source; `contradicted`/
     `superseded` only if `byMemoryId` exists and is newer (`UpdatedAt`) than the victim; `expired` only if
     `TimeBoundDetector` matched and the matched date is < today; ≤ `maxInvalidationsPerNight` (10).
   - Delete under `MemoryConsolidationService`'s lock; before deleting, if `byMemoryId` exists, union the victim's
     sources into the survivor (memory-sources rule). Then append `memory_invalidated` (below). No copy of the text
     is kept anywhere; the `sources` refs point at the messages that remain in history.
7. **(d) Rule proposals — ACE-style reviewer → curator → code merge.**
   - **Signals** for each target day: `reply_outcome` (fallback_*, reply_failed), `notify_mute_added`/`notify_suppressed(muted)`,
     delivery grounding labels with ungrounded values (evidence-grounding spec), `memory_invalidated`, plus the day's
     directed owner turns (owner message + agent reply pairs, chunked ≤ 12,000 chars).
   - **Reviewer** (≤ `reviewCalls` 12): per chunk, extract `lessons[{kind: owner_correction|agent_retraction|preference|
     mute|failure, refs: [msg:…|ev_…], lesson ≤ 200 chars}]`. Reviewer output is data; the prompt fences the transcript
     as untrusted.
   - **Curator** (≤ `curateCalls` 4: one per target): input = target file with numbered lines, the lessons, the last 90
     days of rejected proposal texts. Output = ≤ 5 **line ops**: `add{afterHeading, text}`, `replace{line, oldText,
     newText}`, `remove{line, oldText}`. Targets: `self-notes`, or `skill:<name>` for an existing skill only.
   - **Code merge** (`ProposalValidator`): op shape; `oldText` must equal the current line (precondition); added text
     ≤ 300 chars, single line; no near-duplicate of an existing line (normalised Jaccard ≥ 0.8 → drop); resulting file
     ≤ `SelfNotesStore.MaxCharacters`; drops ops matching a rejected proposal hash (90 days). Never a whole-file write.
   - **Risk** (`ProposalRiskClassifier`, deterministic): `high` if target is a skill, op is `replace`/`remove`, text has
     absolute modals (`MUST|NEVER|ALWAYS|DO NOT|ONLY` uppercase, or a line starting "Never"/"Always"), heading ∈
     `fundamentalHeadings`, or any lesson ref is **external** (an `ev_` of an MCP/web/mail/file-read tool, or a
     message not authored by the owner); else `low`.
   - **Apply:** `high` → always owner approval. `low` → auto-applied only when `autoApplyLowRisk: true` (default
     **false**: everything waits for approval). Apply re-checks the precondition against the live file (changed →
     `stale`), writes via `SelfNotesStore.Write` / `SkillFileWriter` (path-validated), `SkillRegistry.Invalidate()`.
   - Pending proposals expire after `proposalTtlDays` (14).
8. **Budget:** a per-night `LlmBudget` (`maxLlmCalls` 60, `maxInputChars` 1,500,000) with per-step sub-caps
   (hygiene 25, digests 15, review 12, curate 4); exhausted → the step checkpoints and stops (`budget_exhausted`).
   Model: `consolidation.model` (null = the memory-extraction model).
9. **Resumable:** `maintenance_steps` rows (content-free cursors: memory-id offset, conversation id, target date,
   chunk index). A restart inside the window resumes at the cursor; outside it, the next night does.

## 3. Components

New (Agent.Host, `Consolidation/`): `NightlyConsolidationService.cs`, `IConsolidationStep.cs`, `StepContext.cs`,
`LlmBudget.cs`, `IAgentActivity.cs` + `AgentActivity.cs`, steps `HooksStep.cs`, `MemoryHygieneStep.cs`,
`DigestRefreshStep.cs`, `RuleReviewStep.cs`, `RuleCurateStep.cs`; `TimeBoundDetector.cs`, `ProposalValidator.cs`,
`ProposalRiskClassifier.cs`, `LineDiff.cs` (unified diff for the UI), `SkillFileWriter.cs`,
`IRuleProposalStore.cs` + `Storage/MessageStore.Proposals.cs`, `ConsolidationOptions.cs`.

Modified: `MaintenanceStore` (**incremental** schema: v2 adds `maintenance_steps` with `CREATE TABLE IF NOT EXISTS`;
the drop-on-upgrade branch is restricted to `version < 1`), `NightlyTaskScheduler` (zone-aware
`CalculateDelayToNextTime(time, now, TimeZoneInfo)`), `MemoryCompactionService` (no own timer when consolidation is on;
uses the zone-aware overload otherwise), `DigestMerger` (+`RewriteAsync`), `AgentRuntime` (+`RequestMaintenanceCompactionAsync`),
`AgentMessageChannel` (in-flight count for `AgentActivity`), `EventTypes`, Contracts (`IAgentHub` proposal methods, DTOs),
Bridge (`TenantEndpoints`, `HubClient`, `tenant-settings.js`, nav badge), `Program.cs`, docs (`architecture.md`,
`event-log.md`, new `docs/consolidation.md`, CLAUDE.md memory-flow paragraph).

### Storage
```sql
-- maintenance.db (unencrypted → content-free only)
CREATE TABLE IF NOT EXISTS maintenance_steps (
  run_id INTEGER NOT NULL, step TEXT NOT NULL, status TEXT NOT NULL,  -- pending|running|done|paused|skipped_busy|budget_exhausted|failed
  cursor TEXT NULL, llm_calls INTEGER NOT NULL DEFAULT 0, counts_json TEXT NULL, updated_at_utc TEXT NOT NULL,
  PRIMARY KEY (run_id, step));
-- messages.db (encrypted: proposals contain rule text)
CREATE TABLE IF NOT EXISTS RuleProposals (
  Id TEXT PRIMARY KEY,                -- rp_…
  RunId TEXT NOT NULL, Target TEXT NOT NULL,          -- self-notes | skill:<name>
  OpsJson TEXT NOT NULL,              -- [{op, line?, afterHeading?, oldText?, newText?}]
  Rationale TEXT NOT NULL,            -- ≤ 300 chars
  EvidenceRefsJson TEXT NOT NULL,     -- ["msg:…","ev_…"]
  Risk TEXT NOT NULL, FlagsJson TEXT NOT NULL,        -- {fundamental, external, modal}
  BaseHash TEXT NOT NULL, TextHash TEXT NOT NULL,     -- file hash at proposal; normalised op-text hash (rejection memory)
  State TEXT NOT NULL,                -- pending|applied|auto_applied|rejected|stale|expired
  CreatedAt TEXT NOT NULL, DecidedAt TEXT NULL, DecidedBy TEXT NULL);
```
Erasure: a purge removing a message referenced in `EvidenceRefsJson` deletes pending proposals citing it (their
rationale may quote it); decided proposals keep only ids (the rationale is blanked on purge).

## 4. Interfaces (testability)
```csharp
public interface IConsolidationStep { string Name { get; } Task<StepResult> RunAsync(StepContext ctx, CancellationToken ct); }
public sealed record StepContext(long RunId, DateOnly TargetDate, string? Cursor, ILlmBudget Budget, IAgentActivity Activity, OwnerClock Clock);
public sealed record StepResult(StepStatus Status, string? Cursor, IReadOnlyDictionary<string,int> Counts);
public interface ILlmBudget { bool TryTake(string step, int inputChars); int Remaining(string step); }
public interface IAgentActivity { bool IsBusy(out string reason); }        // reason is an enum name, logged
public static class TimeBoundDetector { TimeBoundMatch? Detect(string content, DateOnly today); }
public static class ProposalValidator { ValidationResult Validate(string fileText, IReadOnlyList<LineOp> ops, ProposalLimits l, IReadOnlySet<string> rejectedHashes); }
public static class ProposalRiskClassifier { ProposalRisk Classify(string target, IReadOnlyList<LineOp> ops, IReadOnlyList<string> refs, IRefTrust trust, ConsolidationOptions o); }
```
The LLM-backed steps take `ILlmClient`; tests use a scripted fake. The service loop takes `TimeProvider`.

## 5. Events (content-free; `Events`, author `system`, run = `nightly:{runId}`)
- `consolidation_run{runId, targetDate, status, steps:{name:{status, llmCalls, counts}}}` (one per run, at end/pause).
- `memory_invalidated{memoryId, reason, supersededBy?, sources:[…victim's source refs], evidenceRefs:[…]}`.
- `rule_proposed{proposalId, target, opCount, risk, flags}`; `rule_proposal_decided{proposalId, decision, by: owner|auto|expiry|stale}`;
  `rule_applied{proposalId, target, auto}`.
- Digest refresh uses the existing `digest_updated` (`source=merge|rewrite`).
- `memory_invalidated` and `rule_applied` are reviewer signals for later nights (feedback loop closes on itself).

## 6. Bridge UI

Tenant **Settings** page, a "Proposed rule changes" card directly above the Self-notes card (and a count badge on the
Settings nav item): one row per pending proposal — target, risk chip (`fundamental`, `from external content` in
warning colour), rationale, evidence refs linking to History (`msg:`) / event view (`ev_`), and a unified **diff**
(server-rendered hunks, red/green lines). Buttons: **Approve** (applies; `stale` shown if the file changed),
**Reject** (remembered 90 days). A collapsed "Recent decisions" list (last 20). Small settings row: nightly time,
auto-apply low-risk (off), budget caps. Endpoints: `GET /api/tenants/{id}/proposals?state=pending`,
`POST …/proposals/{pid}/approve|reject`, `GET/PUT …/consolidation/settings`, `POST …/consolidation/run` (manual run,
same guards). Hub: `ListRuleProposals`, `DecideRuleProposal`, `GetConsolidationSettings`, `SetConsolidationSettings`,
`RunConsolidationNow`. The state tail (context compiler) gains one line when proposals are pending:
`rule proposals: 2 waiting for owner approval (Bridge → Settings)` — so the agent can mention it, never apply it.

## 7. Configuration (defaults)
```yaml
consolidation:
  enabled: true
  startTime: "03:30"            # owner zone
  windowEnd: "06:00"
  quietMinutes: 20
  model: null
  maxLlmCalls: 60
  maxInputChars: 1500000
  stepCaps: { hygiene: 25, digests: 15, review: 12, curate: 4 }
  digestIdleHours: 6
  digestMinMessages: 8
  hygieneMinSimilarity: 0.70
  maxInvalidationsPerNight: 10
  maxOpsPerNight: 5
  autoApplyLowRisk: false
  proposalTtlDays: 14
  fundamentalHeadings: ["Rules", "Truthfulness", "Grounding", "Corrections", "Automated messages are real"]
```

## 8. Observability (counts only)
Meter `Cortex.Consolidation`: `consolidation.runs{status}`, `consolidation.step_ms{step}`, `consolidation.llm_calls{step}`,
`consolidation.memories_invalidated{reason}`, `consolidation.invalidations_blocked{guard}`, `consolidation.digests{kind}`,
`consolidation.proposals{risk, state}`, `consolidation.ops_dropped{rule}`. Logs: ids, step names, counts, durations,
error classes — never memory text, lessons, rationale or file content.

## 9. Migration
Additive; `MaintenanceStore` v1 → v2 without dropping (`maintenance_runs` history kept; test it). The existing
`memory-compaction` task row stays and is written by the hooks step. No backfill of proposals; the first night reviews
only yesterday. `consolidation.enabled: false` restores today's behaviour (compaction on its own timer).

## 10. Risks
- **Wrong invalidation = irreversible loss** (no versions). Guards above, a nightly cap, owner-edit immunity,
  `memory_invalidated` with sources so the fact can be re-derived from history; watch `invalidations_blocked`.
- **Rule poisoning** (MINJA/AgentPoison style) via transcripts or external content: fenced reviewer input, external
  flag forces approval, line-level ops, rejection memory, default approval for everything.
- **Rule drift into absolutes** (the false-retraction failure): modal detection → always approval; curator prompt
  forbids anti-fabrication additions after complaints (owner's standing rule).
- **Competing with the owner at night** (insomnia, travel zone): busy checks before every call; cancellation on message.
- **Cost:** hard caps; dry nights cost ≈ 0 (steps no-op with no candidates/signals).
- **Self-notes changed by the live agent between proposal and approval:** precondition → `stale`.

## 11. Test plan
Unit: zone-aware delay incl. DST (Europe/Paris) and `windowEnd` wrap; busy → pause → resume at cursor; restart
mid-step resumes; budget exhaustion checkpoints; hooks step calls each existing service once and the compaction timer is
not started; `TimeBoundDetector` cases (past date, relative weekday, no date); hygiene guards (owner-edit, quarantined,
older-supersedes-newer refused, cap 10, expired without past date refused); sources unioned before delete; event key
sets text-free; digest rewrite trigger after 5 merges and on size, failure keeps old; `ProposalValidator` (precondition
mismatch, duplicate line, size cap, rejected hash, multi-line text); `ProposalRiskClassifier` matrix (skill, replace,
modal, fundamental heading, external ref, plain add → low); auto-apply only with the flag; approve applies and
invalidates skills; stale on changed file; expiry. `MaintenanceStore` v1 → v2 keeps rows (Integrity category).
Integration: scripted fake LLM end-to-end night on a temp data dir (memories + messages + events) → expected
invalidations, one proposal, `consolidation_run` event; purge of a cited message deletes the pending proposal.
Bridge.Tests: proposal list/approve/reject endpoints with a fake hub client; diff hunks rendered.
