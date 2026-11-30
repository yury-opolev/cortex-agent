# History locator (episodic history memory, increment 1)

> Increment 2 adds the event log, `event_get`, purge-generation fencing and encryption at rest: see [event-log.md](event-log.md).
>
> Increment 3 adds hybrid (keyword + exact dense) search, the stemmed/trigram keyword variants and the evaluation tooling: see [history-hybrid-search.md](history-hybrid-search.md).

The history locator lets the agent find **when and where** something was said in its own
conversation history and read the exact source around it. It is a *locator*, not a source of
truth: a hit proves that something was said at a time, never that it is still true.

Design: [`docs/superpowers/specs/2026-11-21-episodic-history-memory-design.md`](superpowers/specs/2026-11-21-episodic-history-memory-design.md)
(Part I decisions D1–D10, Part II §7–§16).

## Components (Agent Host)

| Component | Role |
|---|---|
| `MessageStore` | Single writer boundary for `Messages`. One exclusive writer connection, read-only reader connections. Every mutation appends a content-free row to `HistoryJournal` and advances `Meta.JournalHead` in the same transaction. `Meta` also holds `DbInstanceId`, `RestoreGeneration`, `JournalPrunedThrough` and `PendingErasure`. |
| `HistoryAccessGate` | Async reader/writer lease. Recall tools hold a read lease for the whole call; purges take the write lease. |
| `HistoryProjector` / `HistoryProjectorService` | Applies the journal to the index (whole-channel recompute), prunes the journal, rebuilds and cuts over generations. Three consecutive failures halt it (`/health` → `degraded`). |
| `HistoryIndexDatabase` | One contentless FTS5 file per generation: `/app/state/history/history-index.<gen>.db`, pointer `history-index.current`. |
| `HistoryRecallService` | Search/read under one source snapshot: verifies every hit (full-content fingerprint + in-memory FTS5 re-match), merges the unindexed journal tail, reports coverage. |
| `HistorySearchTool` / `HistoryReadTool` | `history_search` and `history_read` (`aroundMessageId`). |
| `HistoryPurgeService` / `HistoryMaintenanceService` | Erasure workflow (§11), resumption of pending steps, periodic `VACUUM`. |
| `MemoryQuarantine` / `QuarantineAwareMemoryService` | D10: curated memories created in a purged window are hidden from the agent until the owner keeps or deletes them. |

The index stores no message text: `history_fts` is contentless (`contentless_delete=1`,
`secure-delete=1`) and `segment_map` holds only ids, channel, times, category, flags and
fingerprints. The agent always reads the text from `messages.db`.

## Configuration

`History` section (`appsettings.json`, `cortex.yml` `history:` or `History__*` env vars):

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | `true` | Runs the projector and exposes the recall tools. On by default (owner decision 2026-11-22); set `History__Enabled=false` (or switch it off on the Recall page) to turn history recall off. Switchable at runtime on the Recall page (see below). |
| `DefaultSearchMode` | `Hybrid` | What `history_search mode=auto` (the default) means: `Hybrid`/`Auto` = hybrid when embeddings are available (otherwise keyword, and the result says so), `Keyword` = keyword-only unless the model asks for `mode=hybrid`. Query time. |
| `TimeZone` | empty (machine local zone) | IANA zone for local dates, segment cuts, displayed times. Empty uses `TimeZoneInfo.Local`, i.e. the `TZ` environment variable of the container (UTC when unset); set an explicit IANA id such as `Europe/Berlin` to override. The effective zone is part of the config fingerprint, so changing `TZ` rebuilds the index. |
| `IdleGapMinutes` | `30` | Idle gap that starts a new segment. |
| `MaxSegmentWords` | `1500` | Segment word (FTS token) cap. |
| `DfCapRatio` | `0.2` | Relevance queries drop unquoted terms in more than this share of segments (only once the index has ≥ 50 segments). |
| `SearchTokenCap` | `1500` | Aggregate token cap per recall response. |
| `UnindexedTailMax` | `2000` | Max journal-tail rows matched directly before the projector catches up. |
| `BuildBatchMessages` | `2000` | Messages per bounded rebuild batch. |
| `QuarantineExtractionSlackHours` | `24` | Hours added after the last purged message of a quarantine window. |
| `QuarantineClusterGapHours` | `6` | Purged messages further apart form separate windows. |
| `VacuumIntervalDays` | `7` | Maintenance `VACUUM` interval. |
| `VacuumAfterPurgeRows` | `1000` | A larger purge schedules a `VACUUM` immediately. |
| `SmokeArtifactsDirectory` | `/app/state/eval/smoke` | Local smoke-eval workspace; its `runs` are destroyed on overlapping purge. |
| `EvalArtifactsDirectory` | `/app/state/eval/hybrid` | `history-eval` workspace; its `runs` (raw copies) are destroyed on overlapping purge ([details](history-hybrid-search.md#evaluation-run-artifacts-d3)). |

Changing `TimeZone` (or, when it is empty, the machine zone), `IdleGapMinutes` or `MaxSegmentWords` (or the schema, segmenter, folder
or tokenizer versions) changes the config fingerprint and triggers a rebuild; until it cuts
over, recall serves only the unindexed tail and reports `buildComplete=false`.

### Runtime settings (Bridge → tenant → Recall)

The Recall page changes `History:Enabled`, `History:DefaultSearchMode`, `History:Dense:Enabled`,
`MemoryMcp:Search:DefaultMode` and the reranker budgets (`Reranker:History|Memory:TopN|MaxDocChars`,
`Reranker:TimeoutMs`) per tenant without a restart. The agent stores the owner's choices in
`<state>/recall-settings.json` (`RecallSettingsStore`; the state volume, outside the tool sandbox) and
overlays them on the configured values through `IPostConfigureOptions` plus a change token, so every
`IOptionsMonitor` consumer sees them at once. A value that is not overridden keeps its configured
default (`appsettings.json`, `History__*` …); **Reset to defaults** deletes every override. The compose
file is not used for this: the Launcher rewrites it on every start.

- **Switching History on** starts the projector within a second (the hosted service polls the switch):
  it resumes the current generation or builds one; watch **Status** until the build completes.
- **Switching History off** hides the recall tools immediately and pauses the projector. The index stays
  on disk until the next erasure pass deletes it (as in *Rollout → Rollback*); maintenance prunes the
  unconsumed journal, so switching back on rebuilds the index (the projector notices that its checkpoint
  lies below `JournalPrunedThrough`).
- **Dense on/off** changes the config fingerprint: the index is rebuilt (keyword-only tail until it cuts
  over), then embedded in the background.
- Search modes and reranker budgets apply to the next search.

### Time zone in the agent container

The agent runs in Docker, where the zone is UTC, so an empty `TimeZone` alone would cut days at UTC
midnight. `docker-compose.yml` therefore sets `History__TimeZone=${CORTEX_TIMEZONE:-}` on the agent,
and every host-side compose call exports `CORTEX_TIMEZONE` as the host's IANA zone id (a Windows
zone id is converted with `TimeZoneInfo.TryConvertWindowsIdToIanaId`):

- the Launcher (`DockerService` `compose up -d`) and the Bridge's `DockerComposeCommandRunner` via
  `Cortex.Contained.Common.HostTimeZone`;
- `scripts/Start-Cortex.ps1` and `scripts/Self-Update.ps1` (deploy and rollback recreate) via `scripts/Set-CortexTimeZone.ps1`.

A `CORTEX_TIMEZONE` you set yourself is never overwritten, and a host zone with no IANA mapping exports
nothing, which leaves the variable empty and the container's own zone in effect. Set `CORTEX_TIMEZONE`
(or `History__TimeZone` directly) to pin a different zone. The agent image ships `tzdata`, so any IANA
id resolves on Linux. Compose recreates the agent container when the value changes, and the changed
effective zone rebuilds the index (see above). Compose calls you run by hand (`docker compose up`)
do not export it; set `CORTEX_TIMEZONE` first or the container zone applies.

The Agent Host links SQLite 3.51 (SQLite3 Multiple Ciphers, `SQLite3MC.PCLRaw.bundle`) because
FTS5 `contentless_delete` needs ≥ 3.43. The startup log prints `SQLite runtime <version>`.
`MemoryMcp:Encryption:Enabled=true` is refused at startup (SQLite3MC cannot open SQLCipher files).

## Tools

- `history_search(query, order?, since?, until?, channel?, includeInternal?, includeEchoes?, limit?, cursor?)`
  - `order=relevance` (default): terms are OR-ed, very frequent unquoted terms are dropped; `order=time`: all terms required, exhaustive, oldest first, paginated by `cursor`.
  - `"quoted phrase"` matches the phrase; `word*` matches a prefix (stem ≥ 3 characters).
  - Internal rows (scheduler/system) are excluded unless `includeInternal=true`; assistant turns that themselves used a history tool (`recall_echo`) are down-weighted unless `includeEchoes=true`.
- `history_read(channelId?, aroundMessageId?, window?, since?, until?, untilMessageId?, includeInternal?, …)` — reads the exact source around a hit. A truncated range read keeps the newest lines and names `until` plus `untilMessageId` (a `(timestamp, id)` keyset) for the older ones, so lines sharing a timestamp are never skipped.

Every response is wrapped in a per-response random boundary token; stored text containing it is
escaped. Each line is labelled (`user`, `assistant`, `delivered`, `system`, `internal (not necessarily delivered)`, `recall_echo`),
and the footer states `coverage` (`from`, `to`, `indexedThrough`, `unindexedTailIncluded`,
`buildComplete`, `excludedTotal`). "No hits" means *no hits within that coverage*, never "this
was never said". `HistoryToolsSwitch` can hide the tools at runtime (`PUT
/api/tenants/{t}/history/recall-tools`) without stopping the projector.

## Health

`GET /health` (Agent Host) includes `subsystems.history`: `status` (`ok` / `degraded` when the
projector halted or erasure is pending), `enabled`, `toolsEnabled`, `sqliteVersion`,
`generation`, `buildComplete`, `buildInProgress`, `checkpointLag`, `journalBacklog`, `halted`,
`lastError`, `pendingErasureTasks`, `pendingErasureSteps`, `maintenancePendingTasks` (routine
weekly `VACUUM` work; it never degrades `status`, and it only runs while `history.enabled` is
true — pending erasure steps always resume). History never flips the top-level
`healthy` flag.

## Deletion, erasure and retention

All delete paths (Bridge history page, channel history, the Recall page's **Delete history**, tenant
import with *clear existing*, `DeleteConversation`) go through `HistoryPurgeService`. A purge covers one
channel or all, and everything, everything older than a date, or a date range (`from` inclusive,
`olderThan` exclusive). The UI first asks for a preview (`PreviewHistoryPurge`: messages and dependent
memories) and states the owner's choice for the dependent memories before confirming:

1. Under the write lease, one `messages.db` transaction deletes the rows (optionally inserts a
   replacement set), appends the journal purge entry, records the quarantine windows and a
   `PendingErasure` task listing the steps.
2. The steps run synchronously: `index` (purge segments from the current generation, drop an
   in-progress build), `messages-wal` (`wal_checkpoint(TRUNCATE)`), `tool-output` (all-channel
   purges delete every `/app/data/tool-output` spill file), `subagents` (terminal subagent tasks
   overlapping the purged range), `smoke-artifacts` (overlapping `runs/*` directories    of the smoke and `history-eval` workspaces), `memory-sources` (prune references to purged messages from memories that still have other recorded sources), `dependent-memories` (only when the owner chose to delete them), `vacuum`
   (large purges) and `retired-generation:<n>`.
3. Steps that cannot finish (a busy WAL reader, an active subagent) stay in `PendingErasure`;
   `HistoryMaintenanceService` retries them. The Bridge reports `erasureComplete` /
   `cleanupPending` and the number of quarantined or deleted memories.

Retention: `messages.db` keeps history until deleted; the index and journal are derived and
pruned; spill files and subagent transcripts are deleted with purges (per-channel purges delete
exactly the spill files their tool results referenced, via the event log). Docker volume
snapshots and host backups are outside this workflow. With `Storage:EncryptAtRest`, `messages.db`
and the index generations are encrypted at rest; `subagents.db`, spill files and the memory
database are not (see [security.md](security.md)).

### Memory quarantine (D10)

Curated memories may have been extracted from deleted conversations. A purge's **dependent memories**
are decided by each memory's sources (see [architecture.md](architecture.md#memory-sources)):

- A memory **all** of whose recorded (`msg:`) sources are purged (or already gone) is a dependent,
  whatever its `CreatedAt`. The purge computes these while the rows still exist and records them on its
  erasure task (`SourceDependentMemoryIds`), so the delete step erases exactly them.
- A memory with recorded sources inside **and** outside the purge is not a dependent; the
  `memory-sources` erasure step removes its references to missing messages (idempotent, resumable).
- A memory with **no** recorded sources (none, or only `inferred:` / `owner-edit:`) keeps the
  time-window rule: its `CreatedAt` falls in a purged window (clustered with a 6 h gap, extended by
  24 h of extraction slack, capped at the purge time).

The owner chooses per purge:

- **Review** (default): they are hidden from `memory_search`, subagent seeding, consolidation and
  compaction until reviewed. The Recall page's **Needs review** list shows each one with its content,
  creation time and the purge (time, channel) that quarantined it, with per-item and bulk **Keep** /
  **Delete** (bulk delete is one `DeleteManyAsync` batch: one keyword-index rewrite and WAL truncate).
  The Memory page links there.
- **Delete**: the `dependent-memories` erasure step erases them physically with the history (memory
  row, content file, vectors, keyword rows; `secure_delete`). Memories the owner kept earlier are never
  deleted. If the step cannot finish, it stays in `PendingErasure` and the memories stay quarantined
  until it does.

The confirmation names the chosen option and the number of memories affected.

## Rollout

History recall is on by default (owner decision 2026-11-22, ahead of the Gate H evaluation), together with
dense embeddings and hybrid search; only the reranker stays opt-in.

1. A new or upgraded install starts the projector on its own: the journal is written and the projector builds
   generation 1 in bounded batches. Watch **Status** in Bridge → tenant → **Recall** (or `/health`) until
   `buildComplete=true`; until then searches cover only recent messages.
2. Dense embeddings are on too. If the `embeddings` sidecar (compose profile `memory`) is not running, the
   embedder reports itself unavailable, nothing is sent, and `history_search` falls back to keyword search
   and says so; chunks are embedded once it is reachable.
3. Add one line to the agent's self-notes: *"history_search finds when/where something was said;
   check current facts elsewhere before acting on a hit."*
4. Run the smoke evaluation and the behaviour gate below before relying on the tools.
5. Turning it off: switch History search off on the Recall page (or `History__Enabled=false`) — the tools are
   hidden at once and the next erasure pass deletes every index generation. `History__Dense__Enabled=false`
   keeps history keyword-only and stops sending history text to the embedder; `History__DefaultSearchMode=Keyword`
   keeps embeddings but makes `mode=auto` keyword-only.

## Smoke evaluation (§14.2, local only)

Runs inside the agent container against a backup copy of the live DB. Outputs go to
`/app/state/eval/smoke` and are **never committed**; run outputs contain ids and numbers only.

```powershell
$c = docker ps --filter "ancestor=cortex-agent:latest" --format "{{.Names}}" | Select-Object -First 1
docker exec $c dotnet Cortex.Contained.Agent.Host.dll history-smoke init
# write /app/state/eval/smoke/queries.jsonl (see queries.example.jsonl) and analysis-plan.md
docker exec -e SMOKE_LLM_ENDPOINT=... -e SMOKE_LLM_API_KEY=... -e SMOKE_LLM_MODEL=... $c dotnet Cortex.Contained.Agent.Host.dll history-smoke generate-queries
docker exec $c dotnet Cortex.Contained.Agent.Host.dll history-smoke pool      # optional: candidates for labelling
docker exec $c dotnet Cortex.Contained.Agent.Host.dll history-smoke register  # freezes queries + plan (sha256)
docker exec $c dotnet Cortex.Contained.Agent.Host.dll history-smoke run
```

Systems: (a) owner's oracle query, (b) model-written query through `history_search`, (c)
`LIKE` baseline over the same folded text with the model query's terms. `run` refuses to start
if the registered files changed. The gate passes when (b) beats (c) on excerpt recall at an
equal 1,500-word reading budget (two-sided sign test, p < 0.05, wins > losses).

## Behaviour gate (§14.3)

Paired tools-off / tools-on runs of 11 synthetic scenarios against a staging Bridge with
`History:Enabled=true`:

```powershell
$env:SCENARIO_EVAL_BRIDGE_URL = "http://localhost:5080"
$env:SCENARIO_EVAL_BRIDGE_PASSWORD = "..."
# plus the SCENARIO_EVAL_* actor/judge LLM variables used by the other scenario evals
dotnet test tests\Cortex.Contained.ScenarioEvals --filter "Category=HistoryBehaviourGate"
```

Thresholds live in `appsettings.scenarioevals.json` (`ScenarioEval:HistoryGate`). Results
(ids, booleans, rates with Wilson intervals, latencies — no text) are written to
`eval-results/history-gate-*.json`. Limitations: voice time-to-first-response is approximated
by API-channel greeting latency, and subagent over-search is judged from the final report only.
