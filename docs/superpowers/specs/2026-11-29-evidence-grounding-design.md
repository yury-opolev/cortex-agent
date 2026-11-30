# Evidence grounding labels for deliveries (design)

Status: draft for implementation planning · 2026-11-29 · Synthesis §3.2 (evidence ledger), §2 "Provenance" (Proof-Carrying
Numbers). Builds on `docs/event-log.md`, `2026-11-29-outbox-reply-rule-design.md` (all sends go through the outbox →
`DeliveryRecorder`), `2026-11-29-context-compiler-design.md` (deliveries projection) and
`2026-11-29-proactivity-governance-design.md` (digests).

## 0. Today (code facts)

- `DeliveryRecorder.AttemptAsync(channel, via)` writes `delivery_attempted{channel, via, evidence:[ev_…], producer}`;
  the evidence list = the run's `tool_result` event ids (≤ 50). It never sees the message text.
- `ToolEventPayloads.ForResult` stores a redacted **digest (≤ 1,000 chars) only for allowlisted tools in a
  conversation-bound run** (`date_time`, `list_tasks`, …). `run_command`, `file_read`, MCP — the tools that actually fetch
  sleep/weather/gym data — are metadata-only (bytes + SHA-256). Scheduled-task runs are often not conversation-bound.
- `DeliveryReportBuilder` → `DeliveryReportRenderer` renders `[delivery report — …]` with producer, state and evidence
  (tool, ok, ≤ 160-char digest). It says "It is real: do not retract it" but nothing about **which values** were backed.
- So for the canonical case (task "sleep-chart" runs `run_command(fbsync)`, sends "You slept 7h47m, asleep 23:10") the
  model sees `run_command ok ev_…` and no way to know whether 7h47m came from the data or was imagined.

## 1. Goals / non-goals

Goals: (1) every proactive delivery gets a deterministic, harness-computed label per concrete value:
`grounded` (found in this run's tool results), `owner` (stated by the owner in the triggering message/task), or
`ungrounded` (not found); (2) the model sees the labels in delivery reports, the state tail and the sender's tool result;
(3) nothing new about the values is persisted beyond what `messages.db` already holds; (4) cheap (< 5 ms per delivery).

Non-goals: checking arithmetic/derived values (sums, averages, "2 h more than yesterday") — they are `ungrounded` in v1;
semantic/LLM fact checking; checking free-text claims or proper names without an identifier shape; blocking or
rewriting a send (labels only, never a gate); re-checking historical deliveries (no backfill); evaluating values in
voice streaming chunks (the voice reply's final text is checked when `replies` is on).

## 2. Decisions

1. **Labels are computed at send time from in-memory evidence, and only the label positions are persisted.**
   - `EvidenceValueCache` (in-memory, per run) holds the values extracted from the **full** tool result body of every
     tool (including metadata-only and MCP tools; spill files read up to `maxEvidenceBytes`). Values never go to disk.
   - The check runs inside `DeliveryRecorder.AttemptAsync` (which now receives the text and a scope); the result is
     stored in the `delivery_attempted` payload as **spans** — offsets into the delivered text, kind, status, evidence
     id — plus `textSha` (first 16 hex of SHA-256 of the text). No value strings.
   - Rendering resolves span text from the delivered message (`Messages` row / `ProactiveMessageRecord.Text`), which is
     already stored, encrypted at rest. Purging the message makes the spans unresolvable automatically — no extra
     erasure work, no new personal data at rest. A `textSha` mismatch (barge-in correction) renders
     `grounding: unavailable (text changed)`.
2. **Scope (what counts as evidence):**
   - `proactive` / `greeting`: tool results of the sending run up to the send (`RunScope.Current.RunId`).
   - `followup`: the subagent's run + the parent run.
   - `digest` (governance spec): each queued item is checked when queued; the digest's report lists per-item labels
     (span offsets are re-based onto the digest text by `DigestComposer`, excerpts that cut a span drop it).
   - `reply` (flag `replies`, default **off**): current run + the same conversation's runs within `replyLookbackMinutes`.
   - **Owner-stated values**: the directed owner message(s) of the turn, or the scheduled task's `MessageText` /
     timer label → status `owner`, never `ungrounded`.
3. **Statuses and wording:** `grounded` (with the first matching `ev_…`), `owner`, `ungrounded`. User-facing wording is
   "not found in that run's data", explicitly **unverified, not false**. Names (below) only ever get `grounded` or
   `unchecked` (no negative label — too many false alarms).
4. **Never a gate.** A send with ungrounded values is delivered unchanged; only labels and counts change.
5. **Restart:** a run whose cache was lost (`EvidenceValueCache` miss with tool results recorded) gets
   `grounding.partial=true` and renders `grounding incomplete (restart)`; values are not labelled `ungrounded`.

## 3. Value extraction (`ValueExtractor`, pure, regex + small parsers; en + da)

Pre-pass masks (excluded regions): fenced/inline code, URLs, e-mail, our ids (`ev_|ob_|op_|nq_|mr_|rp_|msg:`), markdown
list markers (`^\s*\d+[.)]\s`), version strings (`v?\d+\.\d+\.\d+`).

| Kind | Examples (message side) | Normalised form |
|---|---|---|
| `duration` | `7h47m`, `7 h 47 min`, `7:47 h`, `7.8 hours`, `7,8 timer`, `467 min`, `90 s`, `1½ hours` | minutes (decimal) |
| `time` | `23:10`, `11:10 pm`, `kl. 23.10`, `at 7` (only with `at`/`kl.`) | minutes since midnight, owner zone |
| `date` | `2026-11-29`, `29 Nov`, `29. november`, `Sunday`, `today/yesterday/tomorrow`, `i går/i dag/i morgen` | `yyyy-MM-dd` resolved against the send time in the owner zone (weekday = most recent ≤ 6 days back or ahead per tense word, else unresolved → skip) |
| `quantity` | `72.4 kg`, `5,2 km`, `8 432 steps`, `6°C`, `58 bpm`, `2 100 kcal`, `120 DKK`, `€15` | value in base unit per dimension: kg, km, °C, bpm, kcal, steps, currency (no FX) |
| `percent` | `92%`, `92 pct`, `92 procent` | number |
| `number` | bare numbers ≥ 10 or with decimals (`1,234`, `3.5`) | number |
| `name` | quoted strings `"Blue Line"`, identifiers `SK1234`, `B12`, `A320` (`[A-Z]{1,3}\d{1,5}[A-Z]?`) | case-folded string |

Number parsing: `.` or `,` decimal by locale rule — `,` followed by 1–2 digits and not a 3-digit group is a decimal
comma; thin/regular space and `.` 3-digit groups are thousands separators. Hedges (`~`, `about`, `ca.`, `around`,
`omkring`, `cirka`) set `hedged=true`. Each extracted value records `(start, length, kind, value, unit?, precision, hedged)`.

Evidence side (same extractor plus a JSON pass): when a tool body parses as JSON, numeric leaves are taken with their
key path; key suffix hints give units (`Minutes|Min` → min, `Seconds|Sec|S$` → s, `Ms|Millis` → ms, `Hours` → h,
`Kg`, `Steps`, `Percent|Pct`, `Bpm`, `Temp|Celsius`); ISO-8601 timestamps yield both a `date` and a `time` in the owner
zone; epoch-ms/s fields with timestamp-like keys (`time|date|start|end|At$`) likewise. Text bodies use the message-side
rules. Caps: 500 values per result, 2,000 per run (newest kept).

## 4. Matching (`GroundingMatcher`, pure)

- Same kind (or `number` evidence for `duration`/`quantity`/`percent`, see below); compare normalised values.
- Tolerance = half the message value's displayed precision, after unit conversion: `7.8 h` → ±0.05 h (±3 min);
  `7h47m` → ±0.5 min; `72.4 kg` → ±0.05 kg; `92%` → ±0.5. `hedged` widens to max(precision/2, 5 % relative) and, for
  `time`, ±15 min. `time` otherwise exact to the minute; `date` exact.
- A unit-less evidence number (no key hint) matches a message `duration`/`quantity` only when it equals the message
  value expressed in one of the dimension's common units (duration: min, s, h; mass: kg, g; distance: km, m) within
  the tolerance, **and** the value is ≥ 10 (prevents "7 h" matching any `7`).
- `name`: case-insensitive whole-token occurrence in the evidence bodies' extracted names/strings.
- Owner-stated values are checked first (status `owner`), then evidence in reverse chronological order (newest `ev_`).
- Output: `GroundingResult { Spans[], Grounded, Owner, Ungrounded, Unchecked, Partial }`; ≤ `maxSpans` (40) spans,
  extra values counted only.

## 5. Components

New (Agent.Host, `Events/Grounding/`): `ValueExtractor.cs`, `ExtractedValue.cs`, `UnitTable.cs` (aliases en/da,
dimensions, conversions), `JsonEvidenceExtractor.cs`, `GroundingMatcher.cs`, `GroundingResult.cs`,
`EvidenceValueCache.cs` (`IEvidenceValueCache`: `Add(runId, conversationId?, evidenceId, tool, values)`,
`Get(scope)`; TTL `cacheTtlHours`, LRU `cacheMaxRuns`), `GroundingScope.cs`, `GroundingChecker.cs`
(`IGroundingChecker.Check(string text, GroundingScope scope, DateTimeOffset at) → GroundingResult`),
`GroundingSpanCodec.cs` (payload ⇄ spans), `GroundingRenderer.cs` (spans + text → label line).

Modified:
- `ToolEventRecorder.RecordResultAsync`: after appending the event (id known), extract values from the full body (or
  spill file) and `IEvidenceValueCache.Add`. Extraction failures are counted, never thrown.
- `DeliveryRecorder.AttemptAsync(channelId, via, string? text = null, GroundingScope? scope = null)`: when enabled for
  this `via`/kind, runs the checker and adds `grounding` to the payload (shape below). The outbox passes text + scope.
- `DeliveryReport` (+`Grounding`), `DeliveryReportBuilder` (decodes the payload, resolves against
  `ProactiveMessageRecord.Text`), `DeliveryReportRenderer` (label line), `EventResultRenderer` (resolved line when the
  message is present), `SendMessageTool` result text, context compiler `DeliveriesProjection` (`· grounded 3/4`),
  governance `DigestComposer` (span re-basing), `GroundingOptions` + `Program.cs`, docs `event-log.md`, `architecture.md`.
- One static system-prompt line (cache-stable, truthfulness section): "Delivery reports label each concrete value:
  *grounded* (in that run's data), *from the owner*, or *not found* (unverified — maybe computed or recalled, not
  necessarily wrong). Before repeating a *not found* value as fact, check it with `event_get`; never retract a
  *grounded* value without contradicting evidence."

Payload (`delivery_attempted.grounding`; content-free):
```json
{ "v": 1, "textSha": "9f2c…16hex", "partial": false,
  "counts": { "grounded": 3, "owner": 1, "ungrounded": 1, "unchecked": 0, "omitted": 0 },
  "spans": [ { "s": 10, "l": 5, "k": "duration", "st": "g", "ev": "ev_01J…" },
             { "s": 31, "l": 5, "k": "time", "st": "g", "ev": "ev_01J…" },
             { "s": 58, "l": 3, "k": "percent", "st": "u" } ] }
```

## 6. What the model sees

Delivery report (after the Evidence block):
```
Grounding (checked by the system against that run's tool results): grounded: "7h47m" (ev_01J…), "23:10" (ev_01J…),
"58 bpm" (ev_01J…) · from the owner's request: "07:00" · not found in that run's data: "92%" (unverified, not necessarily wrong).
```
All grounded → `Grounding: all 4 concrete values were found in that run's data.` No values → line omitted. Each
value ≤ 24 chars, ≤ 12 values listed then `(+N more)`; values pass `PromptText.Sanitize` and the report's fencing.
- Sender's tool result (`send_message`): `Delivered (ob_…). Grounding: 3 found in this run's data; not found: "92%".`
- State tail deliveries line: `07:01 → discord-dm · by scheduled_task "sleep-chart" · acknowledged · grounded 3/4`.
- `event_get` on a delivery event: the raw payload (spans) plus a resolved `grounding:` line when the message exists.
- Replies (when `replies: true`): recorded on `delivery_attempted(via=reply)`; the state tail shows
  `your last reply: 1 value not found in evidence ("92%")` only when the last reply had ungrounded values; history
  bytes are never changed (cache).

## 7. Configuration (defaults)
```yaml
grounding:
  enabled: true
  proactive: true            # proactive, greeting, followup, digest
  replies: false             # record + tail line for directed replies
  replyLookbackMinutes: 120
  maxSpans: 40
  maxEvidenceBytes: 1048576  # per result incl. spill file
  cacheTtlHours: 6
  cacheMaxRuns: 256
  maxValuesPerRun: 2000
  locales: [en, da]
```

## 8. Observability (counts only)
Meter `Cortex.Grounding`: `grounding.checked{via, kind}`, `grounding.values{kind, status}`, `grounding.partial`,
`grounding.check_ms` (histogram), `grounding.extract_failures{reason}`, `grounding.cache_runs` (gauge),
`grounding.cache_evictions`. Logs carry operation id, counts and timings — never values or text. The consolidation
reviewer (sleep-time spec) reads ungrounded counts per producer as a signal.

## 9. Migration
Additive payload field; deliveries without `grounding` render no line (unchanged report). No backfill (evidence values
of past runs are not stored). Rollout: `enabled: true, replies: false`; turn on `replies` after a week of
`grounding.values{status}` review.

## 10. Risks
- **False `not found`** (derived values, unusual formats) feeding doubt → the very confusion this fights. Mitigations:
  "unverified, not necessarily wrong" wording, the prompt line forbidding retraction of grounded values, owner status,
  derived values listed as a v2 item; track `ungrounded` share per producer and add formats from samples.
- **False `grounded`** (a common number matched by chance): kind match, ≥ 10 rule for unit-less matches, precision
  tolerance, JSON key hints. Accepted residual risk; labels are evidence pointers, not proofs.
- **Memory pressure** from the cache: per-run/value caps, TTL, LRU.
- **Prompt-injection via values**: values are short, sanitised and inside the system-labelled fenced report.
- **Text drift between check and store** (outbox writes the row first, so the same string is checked): `textSha` guard.

## 11. Test plan (xUnit, `Method_Condition_Expected`)
- `ValueExtractorTests` (theory tables): each kind in en and da; decimal comma vs thousands; hedges; masks (URLs, code,
  ids, list markers, versions); bare numbers < 10 skipped; offsets exact.
- `JsonEvidenceExtractorTests`: key-suffix units (`minutesAsleep: 467`, `durationMs`), ISO timestamps → owner-zone
  time/date incl. DST, epoch fields, nested arrays, value caps.
- `GroundingMatcherTests`: `7h47m` ↔ `minutesAsleep: 467` grounded; `7.8 h` ↔ 467 min grounded, `7.9 h` not; hedged
  widening; `7 h` vs evidence `7` not grounded; `11:10 pm` ↔ `2026-11-29T22:10:00Z` (Paris) grounded; `yesterday`
  resolved at send time; owner-stated value → `owner`; names grounded or unchecked only.
- `GroundingCheckerTests`: scope per kind (run only; followup includes subagent run; reply lookback); cache miss with
  recorded results → `partial`; `maxSpans` → omitted count.
- `DeliveryRecorderTests`: payload keys/values contain no message substrings (assert every span field is numeric/enum/id);
  `textSha` present; disabled → no `grounding`.
- `DeliveryReportRendererTests`: line formats (mixed, all grounded, none, partial, text changed, +N more, sanitising).
- `DigestComposerTests` (governance): spans re-based; truncated excerpt drops cut spans.
- Integration (real `MessageStore`, fake LLM): a scheduled-task run calls a fake `run_command` returning Fitbit-like
  JSON (minutes asleep and start time, no score), sends "You slept 7h47m and fell asleep at 23:10, sleep score 92%"; the DM session's next prompt contains the
  report with two grounded values and `92%` not found; after purging the channel the payload no longer resolves.
- Perf guard: a 10,000-char message against 2,000 evidence values checks in < 5 ms (benchmark-style test, generous bound).
