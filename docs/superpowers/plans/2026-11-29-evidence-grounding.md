# Evidence grounding labels for deliveries — implementation plan

**Spec:** `docs/superpowers/specs/2026-11-29-evidence-grounding-design.md` (source of truth; deviations are listed under
*Decisions*).
**Branch:** `feat/ambient-agent` (memory sources, context compiler, outbox/reply rule, proactivity governance and
background consolidation are already on it — see `docs/event-log.md`, `docs/context-compiler.md`,
`docs/consolidation.md`, `docs/architecture.md`).

**Goal.** Every proactive delivery gets deterministic, harness-computed labels per concrete value — *grounded* (found in
that run's tool results, with the `ev_…`), *from the owner* (stated in the triggering message/task) or *not found*
(unverified, not necessarily wrong) — shown in the delivery report, the sender's `send_message` result, the state tail
and `event_get`. Only offsets/kinds/statuses/evidence ids are persisted (no values), labels never gate a send, a check
costs < 5 ms.

**Architecture.**
```
Tool call ─► ToolRegistry.ExecuteAsync (keeps the untruncated body) ─► ToolEventRecorder.RecordResultAsync
                │                                                      └─ EvidenceCapture.CaptureResult (ev id known)
                │                                                           └─ JsonEvidenceExtractor (pure) ─► IEvidenceValueCache (memory only)
AgentRuntime (turn start) ─► EvidenceCapture.CaptureOwner(OwnerStatedText.For(source, text)) ─► IEvidenceValueCache
send_message / greeting / follow-up / (reply when flag on)
  ─► GovernedOutbox ──(queued)──► DeliveryGrounding.Compute ─► NotifyQueue.GroundingJson
  ─► Outbox.SendAsync ─► DeliveryGrounding.Compute (inside the sending run, on the stored text)
        │                    └─ GroundingChecker: ValueExtractor (pure) + cache.Snapshot(scope) + GroundingMatcher (pure)
        ├─ OutboxExtra.Grounding (content-free JSON; every attempt, retries and restarts included)
        └─ DeliveryRecorder.AttemptAsync(..., grounding, messageRowId) ─► delivery_attempted.grounding
NotifyReleaser ─► NotifyDigestComposer + GroundingRebase (pure) ─► OutboundRequest.Grounding (precomputed)
Readers: DeliveryReportBuilder/Renderer · ProactiveMessageDispatcher → SendMessageTool · DeliveriesProjection
         (· grounded 3/4) · EventRecallService/EventResultRenderer · ReplyGroundingProjection (replies flag)
         · RuleReviewStep signal (ListUngroundedDeliveriesAsync) — all resolve span text from the stored message
         through GroundingRenderer (pure, sanitised, capped).
```
New code: `src/Cortex.Contained.Agent.Host/Events/Grounding/` (namespace `Cortex.Contained.Agent.Host.Events.Grounding`),
plus `Outbound/DeliveryGrounding.cs` and `Agent/Context/ReplyGroundingProjection.cs`. Tests:
`tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/` (namespace `Cortex.Contained.Agent.Host.Tests.Events.Grounding`)
and the existing test files named per task.

**How to work this plan.** Tasks are in order; each is TDD: write the test exactly as given → run it and see it fail
(compile error or assertion) → add the implementation exactly as given → run it green → commit. Code blocks are
complete files (`Create`) or unified diffs against the current branch (`Modify`; apply the `-`/`+` lines, keep the
context lines). All code in this plan was compiled and run on this branch while planning (0 warnings, full
`Cortex.Contained.Agent.Host.Tests` green, solution build green). Build rules that bite: `TreatWarningsAsErrors`,
`latest-recommended` analyzers (CA1716 — no `Date`/`Time`/`Get`/`Next` member or parameter names on public API; CA1068
— `CancellationToken` last; CA1873/CA1848 — source-generated `[LoggerMessage]` only), `this.` everywhere, XML docs on
public members, `ConfigureAwait(false)` on every await in `src/`. Use the commit commands verbatim (they add the
trailer). Never `git push`.

Test command used throughout (narrow the filter per task as given):
```powershell
dotnet test tests\Cortex.Contained.Agent.Host.Tests --nologo -v q --filter "FullyQualifiedName~<Filter>"
```

**Parts (each ships independently and ends with a related-tests task):**
- **A — pure core** (A1–A9): value types, unit table, number reading, value extraction (en + da), JSON evidence
  extraction, matching, result + payload codec, rendering, digest re-basing. No wiring; nothing changes at runtime.
- **B — capture, labels, storage** (B1–B12): options/metrics, in-memory evidence cache, owner-stated values, checker,
  outbound scope, full-body capture at tool-result time, labels on `delivery_attempted` (every attempt), queued items,
  system-prompt note, DI. After B the payload is recorded but nothing renders it yet.
- **C — rendering** (C1–C7): delivery reports, `event_get`, `send_message` result, state tail, digests, end-to-end.
- **D — replies, reviewer signal, docs** (D1–D4): reply labels in the tail (flag `replies`, default off), the
  consolidation reviewer signal (deferred as C14 in the consolidation plan — added now as the final increment), docs.

---

## Code facts verified against the current branch

| Area | Fact (file) | Consequence |
|---|---|---|
| Delivery events | `DeliveryRecorder.AttemptCoreAsync` builds `delivery_attempted{channel, via, evidence[≤50], producer, outboxId, kind, attempt}` from `RunScope.Current`; it never sees the text (`Events/DeliveryRecorder.cs`). | Recorder gets an already-encoded `grounding` object (D1). |
| Outbox dispatch | `Outbox.DispatchLockedAsync` calls `AttemptAsync` **before** resolving the text (`text ??= extra.SendText` / `GetOutboxPayloadTextAsync`); sweeper retries and restart redispatch run **outside** any `RunScope` (`Outbound/Outbox.cs`). | Check at enqueue (inside the run) and carry the result in `OutboxExtra` (D1, D2). |
| Stored vs sent text | `Messages.Content` = `PersistText ?? Text`; `ProactiveMessageRecord.Text` = `historyText` (with `[image: …]` marker) (`Tools/ProactiveMessageDispatcher.cs`). | Check `PersistText ?? Text`; spans resolve against `ProactiveMessageRecord.Text` / the `Messages` row (D24). |
| Tool payloads | `ToolEventPayloads.ForResult`: digest only for allowlisted tools in conversation runs; `run_command`/`file_read`/MCP metadata-only (`Events/ToolEventPayloads.cs`, `ToolPayloadPolicy.cs`). | Values come from the in-memory body, never from events. |
| Full body | `ToolRegistry.ExecuteCoreAsync` truncates (`ToolOutputTruncator`, 50 KB / 2,000 lines, head preview) **before** `RecordResultAsync` sees the result (`Tools/ToolRegistry.cs`). | Pass the untruncated body through; no spill-file read (D3). |
| Reports | `AgentRuntime` builds the report at turn end via `DeliveryReportBuilder.BuildAsync(proactive, RunScope.Current)` and stores it in the target session as a `ProactiveDeliveryTrace` message (`Agent/AgentRuntime.cs` ~L1180, L1650). `DeliveryReportRenderer` does no sanitising today. | Values pass `PromptText.Sanitize` in `GroundingRenderer`. |
| State tail | `DeliveriesProjection.FormatLine` (order 20, budget 700) over `MessageStore.RecentDeliveriesSql` (first attempt per operation, main-agent replies excluded) (`Agent/Context/DeliveriesProjection.cs`, `Storage/MessageStore.Events.cs`). | Add counts columns via `json_extract`. |
| `event_get` | `EventRecallService` resolves `record.MessageRowId`; `delivery_attempted` has none (`Events/EventRecallService.cs`). | Put `messageRowId` in the payload when labelled (D14). |
| Governance | Queued items: `NotifyQueue` row + `Deferred` message, no outbox row; queue TTL 18 h; digest built by `NotifyDigestComposer` (flattens whitespace, cuts with `…`) and sent by `NotifyReleaser` in a `system` run (`Outbound/Governance/*`). | Labels stored on the queue row; re-based onto the digest (D8). |
| Runs | `RunProvenance.ForMessage` — `SubagentCompletion` runs are `main` with no author id; subagent runs are `subagent/<taskId>` (`Events/RunProvenance.cs`, `Agent/SubagentRunner.cs` L242). | Add `SourceSubagentId` for follow-up scope (D7). |
| Owner text | Scheduled-task text = generated header (`Last run`, `Execution count`, …) + `Instructions:` + `MessageText` (`Scheduler/SchedulerService.BuildEnrichedMessageText`). | Owner values = description + instructions only (D6). |
| Reviewer | `RuleReviewStep.SignalTypes` + `IsRelevantSignal`; `ListByTypesAsync(…, MaxSignalsPerDay = 200)`; `ReviewTranscript.SignalLine` prints `outcome/reason/kind/keyType` (`Consolidation/*`). Consolidation plan decision C14 deferred grounding. | Separate capped query so replies cannot crowd the cap (D17). |
| Prompt | Static notes appended in `PromptAssembler.BuildPromptAsync` (`TruthfulnessRule`, `ReplyRule`, `NotifyMessages`, `OwnerClock`, `StateTailRenderer`) behind `Func<bool>` switches. | `GroundingRenderer.SystemPromptNote` behind `groundingNote`. |
| Tests | `OutboxHarness` (`tests/.../Outbound/OutboxTestKit.cs`), `NotifyTestKit.Paris/Winter`, `StateTestKit`, `HistoryHarness`, `ScriptedLlm`; xUnit + NSubstitute; `Method_Condition_Expected`. | Reused below. |

## Decisions (spec ambiguities and differences from reality)

| # | Decision | Why |
|---|---|---|
| D1 | The check runs in `DeliveryGrounding.Compute(OutboundRequest)` when the outbox **enqueues** the send (inside the sending run), not inside `DeliveryRecorder.AttemptAsync`. The recorder only writes the encoded payload it is given (`AttemptAsync(info, channel, via, JsonObject? grounding, long? messageRowId, ct)` overloads). | `AttemptAsync` runs before the text is known and, for retries, outside the run; the sender's tool result also needs the labels. |
| D2 | The encoded result travels in `OutboxExtra.Grounding` (in `Outbox.ExtraJson`, encrypted `messages.db`), so every attempt — sweeper retries and post-restart redispatch included — records identical labels. Spec §2.5 "restart → partial" therefore only applies to evidence that is gone at check time (see D10). | Determinism across retries; no second check outside the run. |
| D3 | The untruncated body is passed from `ToolRegistry.ExecuteCoreAsync` to `IToolEventRecorder.RecordResultAsync(..., string? fullContent, ct)`; spill files are never re-read. `MaxEvidenceBytes` caps **characters** read. | The body is already in memory; avoids disk I/O on the tool path. |
| D4 | Evidence = successful results only. Echo tools are not evidence: `send_message`, `no_reply`, `transfer_session`, `revert_transfer`. Recall tools (`history_*`, `event_get`, `memory_*`) do count — the label still names the `ev_…`. | A send must not ground itself; recalled data is real data. |
| D5 | Capture needs the recorded evidence id; when storage is locked (no `tool_result` event) nothing is captured — the report already says evidence is unavailable. | Spans must point at a real `ev_…`. |
| D6 | Owner-stated text (`OwnerStatedText.For`): `User` and `SessionTimer` → whole sanitised text; `ScheduledTask` → `Description:` line + text after `Instructions:` (not the generated header with last-run time and counts); `SubagentCompletion`/`CodingAgentInjection` → none. Captured in `AgentRuntime.ProcessClaimedMessageAsync` after the empty-message check. Owner values never apply to names. | The header's numbers are not the owner's words. |
| D7 | Scopes (`DeliveryGrounding.ScopeFor`): proactive/greeting → the sending run; follow-up → sending run + every cached run of `RunProvenance.SourceSubagentId` (new, set for `SubagentCompletion`); reply (flag) → sending run + same-channel runs of the last `ReplyLookbackMinutes`; digest → precomputed (D8); segment/notice/task record → none. The spec's "parent run" of a follow-up is not tracked anywhere and is omitted. A follow-up whose subagent has no cached evidence is `partial`. | Matches what `RunProvenance` knows. |
| D8 | Queued items are labelled when queued (`GovernedOutbox.QueueAsync`) and stored in a new nullable `NotifyQueue.GroundingJson` column (`ALTER TABLE` when missing). `NotifyDigestComposer` re-bases item spans onto the digest with `GroundingRebase` (whitespace-collapse map; spans touched by the `…` cut are dropped and counted as omitted); `NotifyReleaser` passes the result as `OutboundRequest.Grounding`, which the outbox uses as-is. | Queue TTL 18 h > cache TTL 6 h, and the queue survives restarts. |
| D9 | Names (`"quoted"`, `[A-Z]{1,3}\d{1,5}[A-Z]?`) are only ever `grounded` or `unchecked`. | Spec §2.3. |
| D10 | `partial` (evicted/expired run, failed extraction, regex timeout, follow-up without subagent evidence) turns every unmatched value into `unchecked`, never `ungrounded`. Wording: "incomplete (that run's data is no longer cached)" instead of "(restart)". | D2 made restarts a non-cause. |
| D11 | Extraction rules beyond the spec: a bare `m` is not a unit (minutes in `7h47m`, metres elsewhere); `at 7` (1–12) is ambiguous am/pm (`Unit = "12h"`, matches 07:00 or 19:00), `kl. 7` is 24 h; weekday needs a tense word and resolves 1–7 days back/ahead (`last Sunday` on a Sunday = 7 days back — the spec's "≤ 6" cannot express it; `this X` = 0–6 ahead); a bare weekday is skipped; `dd.mm.yyyy`/`dd/mm/yyyy` dates are read day-first; numbers with two dot groups (`1.234.567`) are masked as versions (accepted). | Determinism; no false labels. |
| D12 | Matching uses a per-kind sorted index (binary search) built once per check; a message `number` matches any numeric evidence kind; dates are exact even when hedged; hedged clock times ±15 min. | < 5 ms at 10,000 chars × 2,000 values (perf test bound 50 ms). |
| D13 | State-tail fragment `grounded {grounded+owner}/{grounded+owner+ungrounded}`; `grounding incomplete` when partial; nothing when no value was checked. | Owner-stated values are not "unsupported". |
| D14 | `delivery_attempted` gets `messageRowId` (only when labelled) so `event_get` can resolve spans; no new column, so the orphan-event purge is unchanged. Passthrough mode (outbox disabled) has no row at attempt time → `event_get` shows counts only. | Additive payload. |
| D15 | The spec's `locales: [en, da]` option is dropped: the extractor always reads both. | YAGNI. |
| D16 | `send_message` keeps its current text and appends `Grounding: …` (spec's `Delivered (ob_…)` wording not adopted). | Existing tool text and tests stay valid. |
| D17 | The consolidation reviewer signal is added now (Part D): new `IEventQuery.ListUngroundedDeliveriesAsync` (first attempts with `ungrounded > 0`, own cap 50/day), `RuleReviewStep.IsRelevantSignal` handles `delivery_attempted`, `ReviewTranscript` prints counts + author only, `ReviewPrompts` explains `not_found`. | Small, isolated, uses the step's documented extension point; a separate query keeps replies from crowding the 200-signal cap. |
| D18 | Bounds: messages ≤ 20,000 chars scanned, evidence ≤ `MaxEvidenceBytes` chars; every regex is source-generated with a 100 ms timeout (`RegexMatchTimeoutException` → `partial`/failure metric); numbers use a linear scanner; ≤ 500 values per result, ≤ 2,000 per run (oldest results dropped), ≤ 40 spans per delivery. | Spec §3/§7 + task requirement. |
| D19 | Cache (`EvidenceValueCache`): one `Lock`, LRU by last use (`CacheMaxRuns`), TTL after last use (`CacheTtlHours`), evicted run keys remembered (1,024) so later checks are `partial`. | Spec §5/§10. |
| D20 | Type names avoid CA1716: `GroundingValueKind.{Duration, ClockTime, CalendarDate, Quantity, Percent, Number, Name}`; cache methods `AddResult`/`AddOwner`/`Snapshot` (not `Add`/`Get`). Spec component `GroundingSpanCodec.cs` exists; `ExtractedValue.cs` also holds `EvidenceValue`/`ExtractionContext`/`ExtractionResult`; `GroundingScope.cs` also holds `EvidenceSnapshot`; `UnitTable` + internal `NumberText`. | Analyzers + small files. |
| D21 | Spec "`DigestComposer`" is `NotifyDigestComposer`; spec "`DeliveryRecorder.AttemptAsync(channelId, via, text, scope)`" is replaced by D1. | Reality. |
| D22 | No backfill; the payload field is additive; deliveries without `grounding` render exactly as today. | Spec §9. |

## File structure map

| File | Responsibility | Part |
|---|---|---|
| `Events/Grounding/GroundingValueKind.cs` | `GroundingValueKind`, `GroundingStatus` enums | A1 |
| `Events/Grounding/ExtractedValue.cs` | `ExtractedValue` (offsets), `EvidenceValue` (no offsets), `ExtractionContext` (zone + now), `ExtractionResult` | A1 |
| `Events/Grounding/UnitTable.cs` | en/da unit aliases → kind, base unit, factor; currency prefixes; common factors for unit-less matching | A2 |
| `Events/Grounding/NumberText.cs` (internal) | linear number reader: decimal comma/point vs thousands, `½` | A2 |
| `Events/Grounding/ValueExtractor.cs` | pure message-side extraction (masks, dates, durations, times, names, numbers), hedges, caps, regex timeouts | A3 |
| `Events/Grounding/JsonEvidenceExtractor.cs` | pure evidence-side extraction: JSON leaves with key hints, timestamps, epoch, names; text fallback | A4 |
| `Events/Grounding/GroundingResult.cs` | `GroundingSpan`, `EvidenceItem`, `GroundingResult` (+ `ShaOf`) | A5 |
| `Events/Grounding/GroundingSpanCodec.cs` | payload ⇄ result (`v`, `textSha`, `partial`, `counts`, `spans`) | A5 |
| `Events/Grounding/GroundingMatcher.cs` | pure labelling with tolerance rules and a sorted evidence index | A6 |
| `Events/Grounding/GroundingRenderer.cs` | resolve spans against text; report line, tool note, tail fragment, `event_get` line, reply line, prompt note | A7 |
| `Events/Grounding/GroundingRebase.cs` | flatten-with-map, re-base, combine (digests) | A8 |
| `Events/Grounding/GroundingOptions.cs` | `Agent:Grounding` options | B1 |
| `Events/Grounding/GroundingMetrics.cs` | meter `Cortex.Grounding` | B1 |
| `Events/Grounding/GroundingScope.cs` | `GroundingScope`, `EvidenceSnapshot` | B1 |
| `Events/Grounding/EvidenceValueCache.cs` | `IEvidenceValueCache` + LRU/TTL implementation | B2 |
| `Events/Grounding/OwnerStatedText.cs` | which part of a run's text the owner stated | B3 |
| `Events/Grounding/EvidenceCapture.cs` | extraction → cache for tool results and owner text; never throws | B3 |
| `Events/Grounding/GroundingChecker.cs` | `IGroundingChecker`: extract + snapshot + match, timed | B4 |
| `Outbound/DeliveryGrounding.cs` | eligibility, scope per kind, check on the stored text | B4 |
| `Agent/Context/ReplyGroundingProjection.cs` | state-tail line for the last labelled reply | D1 |
| Modified: `Events/{RunProvenance, ToolEventRecorder, DeliveryRecorder, DeliveryReport, DeliveryReportBuilder, DeliveryReportRenderer, EventRecallService, EventResultRenderer, RecentDelivery, IEventLog, IEventQuery}.cs`, `Tools/{ToolRegistry, IProactiveMessageDispatcher, ProactiveMessageDispatcher, BuiltIn/SendMessageTool}.cs`, `Outbound/{OutboundRequest, OutboxExtra, OutboxResult, Outbox, PassthroughOutbox}.cs`, `Outbound/Governance/{GovernedOutbox, NotifyQueueRow, NotifyDigestComposer, NotifyReleaser}.cs`, `Storage/MessageStore.{NotifyQueue, Events, Consolidation}.cs`, `Agent/{AgentRuntime, PromptAssembler}.cs`, `Agent/Context/DeliveriesProjection.cs`, `Consolidation/{RuleReviewStep, ReviewTranscript, ReviewPrompts}.cs`, `Program.cs` | wiring | B–D |

All paths above are under `src/Cortex.Contained.Agent.Host/`.

---

## Part A — pure core (ships alone: no runtime change)

### Task A1: Value types and the shared test kit

**Files:** Create `src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingValueKind.cs`,
`src/Cortex.Contained.Agent.Host/Events/Grounding/ExtractedValue.cs`.

Plain types with no behaviour of their own (covered by the extractor/matcher tests from A2 on). The shared test kit
`GroundingTestKit` is created in A3 and grown in A4 and A6.

- [ ] **Step 1: Create the enums**

```csharp
namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>What a concrete value in a text states (evidence grounding spec §3).</summary>
public enum GroundingValueKind
{
    /// <summary>A duration; the value is in minutes.</summary>
    Duration,

    /// <summary>A clock time; the value is minutes since midnight in the owner's zone.</summary>
    ClockTime,

    /// <summary>A calendar date; the value is <see cref="DateOnly.DayNumber"/>.</summary>
    CalendarDate,

    /// <summary>A measured quantity; the value is in the base unit named by the value's unit.</summary>
    Quantity,

    /// <summary>A percentage; the value is the number before the sign.</summary>
    Percent,

    /// <summary>A bare number (at least 10, or with decimals).</summary>
    Number,

    /// <summary>A quoted string or an identifier such as a flight number; compared case-insensitively.</summary>
    Name,
}

/// <summary>The label of one value (spec §2.3).</summary>
public enum GroundingStatus
{
    /// <summary>Found in a tool result of the scope.</summary>
    Grounded,

    /// <summary>Stated by the owner in the triggering message or task.</summary>
    Owner,

    /// <summary>Not found (unverified, not necessarily wrong).</summary>
    Ungrounded,

    /// <summary>Not labelled: a name without a match, or the evidence was incomplete.</summary>
    Unchecked,
}
```

- [ ] **Step 2: Create the value records**

```csharp
namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>One concrete value found in a text.</summary>
/// <param name="Start">Offset of the first character in the text.</param>
/// <param name="Length">Characters covered (number plus unit, prefix or tense word).</param>
/// <param name="Kind">What the value states.</param>
/// <param name="Value">The normalised value (see <see cref="GroundingValueKind"/>).</param>
/// <param name="Unit">Base unit of a quantity (<c>kg</c>, <c>km</c>, <c>C</c>, <c>bpm</c>, <c>kcal</c>, <c>steps</c>, currency code); <c>12h</c> for an hour that may be am or pm; otherwise null.</param>
/// <param name="Precision">The displayed resolution in normalised units (0 = exact).</param>
/// <param name="Hedged">Preceded by a hedge word (<c>about</c>, <c>ca.</c>, <c>omkring</c>, …).</param>
/// <param name="Text">The case-folded text of a <see cref="GroundingValueKind.Name"/>.</param>
public readonly record struct ExtractedValue(int Start, int Length, GroundingValueKind Kind, double Value, string? Unit, double Precision, bool Hedged, string? Text = null);

/// <summary>One value taken from a tool result or an owner message (no offsets: evidence text is never kept).</summary>
/// <param name="Kind">What the value states.</param>
/// <param name="Value">The normalised value.</param>
/// <param name="Unit">See <see cref="ExtractedValue.Unit"/>; null for a unit-less number.</param>
/// <param name="Text">Case-folded text of a name or short string.</param>
public readonly record struct EvidenceValue(GroundingValueKind Kind, double Value, string? Unit = null, string? Text = null)
{
    /// <summary>The evidence form of a value extracted from text.</summary>
    public static EvidenceValue From(ExtractedValue value) => new(value.Kind, value.Value, value.Unit, value.Text);
}

/// <summary>What relative dates and timestamps are resolved against.</summary>
/// <param name="Zone">The owner's time zone.</param>
/// <param name="Now">The send (or capture) instant.</param>
public sealed record ExtractionContext(TimeZoneInfo Zone, DateTimeOffset Now)
{
    /// <summary>The owner-local date of <see cref="Now"/>.</summary>
    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(this.Now, this.Zone).DateTime);
}

/// <summary>Values found in one text.</summary>
/// <param name="Values">Values in text order.</param>
/// <param name="Truncated">The text or the value list was cut at its cap.</param>
/// <param name="TimedOut">A pattern hit its match timeout; the values are incomplete.</param>
public sealed record ExtractionResult(IReadOnlyList<ExtractedValue> Values, bool Truncated, bool TimedOut);
```

- [ ] **Step 3: Build**

```powershell
dotnet build src\Cortex.Contained.Agent.Host --nologo -v q
```
Expected: `0 Warning(s)`, `0 Error(s)`.

- [ ] **Step 4: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingValueKind.cs src/Cortex.Contained.Agent.Host/Events/Grounding/ExtractedValue.cs
git commit -m "feat(grounding): value kinds and extracted/evidence value records" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task A2: Unit table and the number reader

**Files:** Create `src/Cortex.Contained.Agent.Host/Events/Grounding/UnitTable.cs`,
`src/Cortex.Contained.Agent.Host/Events/Grounding/NumberText.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/NumberTextTests.cs`.

- [ ] **Step 1: Write the failing test** (English and Danish number forms)

```csharp
using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class NumberTextTests
{
    [Theory]
    [InlineData("7", 7, 1, 1)]
    [InlineData("7,8", 7.8, 0.1, 3)]
    [InlineData("72.4", 72.4, 0.1, 4)]
    [InlineData("1,234", 1234, 1, 5)]
    [InlineData("8.432", 8432, 1, 5)]
    [InlineData("8 432", 8432, 1, 5)]
    [InlineData("2 100 000", 2_100_000, 1, 9)]
    [InlineData("0,125", 0.125, 0.001, 5)]
    [InlineData("1234.567", 1234.567, 0.001, 8)]
    [InlineData("1.234,5", 1234.5, 0.1, 7)]
    [InlineData("1,234.5", 1234.5, 0.1, 7)]
    [InlineData("12,34,567", 12, 1, 2)]
    [InlineData("1½", 1.5, 0.5, 2)]
    [InlineData("7, 8", 7, 1, 1)]
    public void Read_EnglishAndDanishNumbers(string text, double value, double step, int end)
    {
        var token = NumberText.Read(text, 0, new bool[text.Length]);

        Assert.NotNull(token);
        Assert.Equal(value, token.Value.Value, precision: 9);
        Assert.Equal(step, token.Value.Step, precision: 9);
        Assert.Equal(end, token.Value.End);
    }

    [Fact]
    public void Read_StopsAtTakenCharacters()
    {
        var taken = new bool[5];
        taken[2] = true;

        Assert.Equal(1, NumberText.Read("1,234", 0, taken)!.Value.End);
    }
}
```

- [ ] **Step 2: Run it — expect a compile error** (`NumberText` does not exist)

Filter: `Events.Grounding.NumberTextTests`.

- [ ] **Step 3: Create the unit table**

```csharp
using System.Collections.Frozen;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>A unit: the kind it gives a number, its base unit and the factor to that base.</summary>
/// <param name="Kind"><see cref="GroundingValueKind.Duration"/>, <see cref="GroundingValueKind.Quantity"/> or <see cref="GroundingValueKind.Percent"/>.</param>
/// <param name="BaseUnit">Base unit of a quantity; null for durations (minutes) and percentages.</param>
/// <param name="Factor">Multiplier from this unit to the base unit.</param>
public readonly record struct UnitInfo(GroundingValueKind Kind, string? BaseUnit, double Factor);

/// <summary>
/// English and Danish unit aliases (spec §3). Lookups are lower-case. A bare <c>m</c> is not a unit: it means
/// minutes in <c>7h47m</c> (handled by the compound-duration pattern) and metres elsewhere.
/// </summary>
public static class UnitTable
{
    /// <summary>Base unit of temperatures (degrees Celsius).</summary>
    public const string Celsius = "C";

    private static readonly UnitInfo Hours = new(GroundingValueKind.Duration, null, 60);
    private static readonly UnitInfo Minutes = new(GroundingValueKind.Duration, null, 1);
    private static readonly UnitInfo Seconds = new(GroundingValueKind.Duration, null, 1.0 / 60);
    private static readonly UnitInfo Millis = new(GroundingValueKind.Duration, null, 1.0 / 60_000);
    private static readonly UnitInfo Kilograms = new(GroundingValueKind.Quantity, "kg", 1);
    private static readonly UnitInfo Grams = new(GroundingValueKind.Quantity, "kg", 0.001);
    private static readonly UnitInfo Kilometres = new(GroundingValueKind.Quantity, "km", 1);
    private static readonly UnitInfo Metres = new(GroundingValueKind.Quantity, "km", 0.001);
    private static readonly UnitInfo Miles = new(GroundingValueKind.Quantity, "km", 1.609344);
    private static readonly UnitInfo Degrees = new(GroundingValueKind.Quantity, Celsius, 1);
    private static readonly UnitInfo Bpm = new(GroundingValueKind.Quantity, "bpm", 1);
    private static readonly UnitInfo Kcal = new(GroundingValueKind.Quantity, "kcal", 1);
    private static readonly UnitInfo Steps = new(GroundingValueKind.Quantity, "steps", 1);
    private static readonly UnitInfo PercentUnit = new(GroundingValueKind.Percent, null, 1);

    // Minutes, seconds, hours → minutes; kilo- and base unit → kilo-.
    private static readonly double[] DurationFactors = [1, 1.0 / 60, 60];
    private static readonly double[] MetricFactors = [1, 0.001];
    private static readonly double[] UnitFactor = [1];

    private static readonly FrozenDictionary<string, UnitInfo> suffixes = new Dictionary<string, UnitInfo>(StringComparer.Ordinal)
    {
        ["h"] = Hours, ["hr"] = Hours, ["hrs"] = Hours, ["hour"] = Hours, ["hours"] = Hours, ["t"] = Hours, ["time"] = Hours, ["timer"] = Hours,
        ["min"] = Minutes, ["mins"] = Minutes, ["minute"] = Minutes, ["minutes"] = Minutes, ["minut"] = Minutes, ["minutter"] = Minutes,
        ["s"] = Seconds, ["sec"] = Seconds, ["secs"] = Seconds, ["second"] = Seconds, ["seconds"] = Seconds, ["sek"] = Seconds, ["sekund"] = Seconds, ["sekunder"] = Seconds,
        ["ms"] = Millis,
        ["kg"] = Kilograms, ["kilo"] = Kilograms, ["kilos"] = Kilograms, ["kilogram"] = Kilograms, ["kilograms"] = Kilograms,
        ["g"] = Grams, ["gram"] = Grams, ["grams"] = Grams,
        ["km"] = Kilometres, ["kilometer"] = Kilometres, ["kilometers"] = Kilometres, ["kilometre"] = Kilometres, ["kilometres"] = Kilometres,
        ["meter"] = Metres, ["meters"] = Metres, ["metre"] = Metres, ["metres"] = Metres,
        ["mi"] = Miles, ["mile"] = Miles, ["miles"] = Miles,
        ["°"] = Degrees, ["°c"] = Degrees, ["degrees"] = Degrees, ["grader"] = Degrees,
        ["bpm"] = Bpm,
        ["kcal"] = Kcal, ["calories"] = Kcal, ["kalorier"] = Kcal,
        ["steps"] = Steps, ["step"] = Steps, ["skridt"] = Steps,
        ["%"] = PercentUnit, ["pct"] = PercentUnit, ["percent"] = PercentUnit, ["procent"] = PercentUnit,
        ["kr"] = Currency("DKK"), ["dkk"] = Currency("DKK"), ["eur"] = Currency("EUR"), ["euro"] = Currency("EUR"), ["euros"] = Currency("EUR"),
        ["€"] = Currency("EUR"), ["usd"] = Currency("USD"), ["gbp"] = Currency("GBP"),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, UnitInfo> prefixes = new Dictionary<string, UnitInfo>(StringComparer.Ordinal)
    {
        ["€"] = Currency("EUR"), ["$"] = Currency("USD"), ["£"] = Currency("GBP"),
        ["kr"] = Currency("DKK"), ["dkk"] = Currency("DKK"), ["eur"] = Currency("EUR"), ["usd"] = Currency("USD"), ["gbp"] = Currency("GBP"),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Percentages.</summary>
    public static UnitInfo Percent => PercentUnit;

    /// <summary>The unit written after a number (lower-case alias), if any.</summary>
    public static bool TrySuffix(string alias, out UnitInfo unit) => suffixes.TryGetValue(alias, out unit);

    /// <summary>The currency written before a number (lower-case alias or symbol), if any.</summary>
    public static bool TryPrefix(string alias, out UnitInfo unit) => prefixes.TryGetValue(alias, out unit);

    /// <summary>
    /// The values a unit-less evidence number may express a message value as (spec §4): the dimension's common
    /// units, each with the factor from that unit to the base unit.
    /// </summary>
    public static IReadOnlyList<double> CommonFactors(GroundingValueKind kind, string? baseUnit) => (kind, baseUnit) switch
    {
        (GroundingValueKind.Duration, _) => DurationFactors,
        (GroundingValueKind.Quantity, "kg" or "km") => MetricFactors,
        _ => UnitFactor,
    };

    private static UnitInfo Currency(string code) => new(GroundingValueKind.Quantity, code, 1);
}
```

- [ ] **Step 4: Create the number reader**

```csharp
using System.Globalization;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>A number read from text.</summary>
/// <param name="End">Offset just past the number.</param>
/// <param name="Value">The parsed value.</param>
/// <param name="Step">Its displayed resolution (1 for integers, 0.1 for one decimal, 0.5 for ½).</param>
internal readonly record struct NumberToken(int End, double Value, double Step);

/// <summary>
/// Reads numbers written the English or the Danish way (spec §3): <c>,</c> or <c>.</c> followed by a group that is
/// not three digits is a decimal separator; three-digit groups after <c>,</c>, <c>.</c> or a (thin) space are
/// thousands; a leading <c>0</c> group is always decimal; when both <c>,</c> and <c>.</c> occur, the last one is decimal.
/// </summary>
internal static class NumberText
{
    /// <summary>Spaces allowed between thousands groups.</summary>
    public static bool IsGroupSpace(char c) => c is ' ' or '\u00A0' or '\u202F' or '\u2009';

    /// <summary>Reads the number that starts at <paramref name="start"/> (a digit), using only free characters.</summary>
    public static NumberToken? Read(string text, int start, bool[] taken)
    {
        var groups = new List<(int Start, int Length)>(4);
        var separators = new List<char>(3);
        var first = Digits(text, start, taken);
        if (first == 0)
        {
            return null;
        }

        groups.Add((start, first));
        var i = start + first;
        while (i + 1 < text.Length && !taken[i] && (text[i] is ',' or '.' || IsGroupSpace(text[i])) && char.IsAsciiDigit(text[i + 1]))
        {
            var next = Digits(text, i + 1, taken);
            if (next == 0)
            {
                break;
            }

            var spaced = IsGroupSpace(text[i]);
            if (spaced && (next != 3 || groups.Exists(g => g.Length > 3) || separators.Exists(s => s is ',' or '.')))
            {
                break;
            }

            separators.Add(spaced ? ' ' : text[i]);
            groups.Add((i + 1, next));
            i += 1 + next;
        }

        var token = Interpret(text, groups, separators);
        if (token.Step == 1 && token.End < text.Length && text[token.End] == '½' && !taken[token.End])
        {
            return new NumberToken(token.End + 1, token.Value + 0.5, 0.5);
        }

        return token;
    }

    private static NumberToken Interpret(string text, List<(int Start, int Length)> groups, List<char> separators)
    {
        if (separators.Count == 0)
        {
            return Integer(text, groups, 1);
        }

        var last = separators[^1];
        var lastGroup = groups[^1];
        var mixed = separators.Take(separators.Count - 1).Any(s => s != last);
        var leadingZero = groups[0].Length == 1 && text[groups[0].Start] == '0';
        var decimalPoint = last is ',' or '.'
            && (mixed || lastGroup.Length != 3 || leadingZero || (groups.Count == 2 && groups[0].Length > 3));
        if (decimalPoint)
        {
            var integerGroups = groups.Count - 1;
            if (!IsThousands(groups, integerGroups) || separators.Take(integerGroups - 1).Any(s => s == last))
            {
                return Integer(text, groups, 1);
            }

            var whole = Concat(text, groups, integerGroups);
            var fraction = text.Substring(lastGroup.Start, lastGroup.Length);
            var value = double.Parse(whole + "." + fraction, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            return new NumberToken(lastGroup.Start + lastGroup.Length, value, Math.Pow(10, -lastGroup.Length));
        }

        if (!IsThousands(groups, groups.Count) || separators.Distinct().Count() > 1)
        {
            return Integer(text, groups, 1);
        }

        return Integer(text, groups, groups.Count);
    }

    private static bool IsThousands(List<(int Start, int Length)> groups, int count) =>
        count == 1 || (groups[0].Length <= 3 && groups.Take(count).Skip(1).All(g => g.Length == 3));

    private static NumberToken Integer(string text, List<(int Start, int Length)> groups, int count)
    {
        var end = groups[count - 1].Start + groups[count - 1].Length;
        var value = double.Parse(Concat(text, groups, count), NumberStyles.None, CultureInfo.InvariantCulture);
        return new NumberToken(end, value, 1);
    }

    private static string Concat(string text, List<(int Start, int Length)> groups, int count) =>
        string.Concat(groups.Take(count).Select(g => text.AsSpan(g.Start, g.Length).ToString()));

    private static int Digits(string text, int start, bool[] taken)
    {
        var i = start;
        while (i < text.Length && char.IsAsciiDigit(text[i]) && !taken[i])
        {
            i++;
        }

        return i - start;
    }
}
```

- [ ] **Step 5: Run the test — expect PASS** (15 cases).

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/Grounding/UnitTable.cs src/Cortex.Contained.Agent.Host/Events/Grounding/NumberText.cs tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/NumberTextTests.cs
git commit -m "feat(grounding): en/da unit table and number reader" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task A3: Message-side value extraction (`ValueExtractor`)

**Files:** Create `src/Cortex.Contained.Agent.Host/Events/Grounding/ValueExtractor.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/ValueExtractorTests.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingTestKit.cs` (its **A3 form** below; A4 adds
`Evidence`, A6 replaces it with the final form that adds `Check`).

- [ ] **Step 1: Create the A3 form of the test kit**

```csharp
using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

/// <summary>Shared fixtures: Sunday 29 November 2026, 13:00 in Paris (UTC+1).</summary>
internal static class GroundingTestKit
{
    public static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    public static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    public static ExtractionContext Context => new(Paris, Now);

    public static double Day(int year, int month, int day) => new DateOnly(year, month, day).DayNumber;

    public static ExtractedValue Single(string text)
    {
        var values = ValueExtractor.Extract(text, Context).Values;
        return Assert.Single(values);
    }
}
```

- [ ] **Step 2: Write the failing tests** (theory tables per kind, en + da; masks; hedges; offsets; caps)

```csharp
using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class ValueExtractorTests
{
    [Theory]
    [InlineData("You slept 7h47m.", "7h47m", 467)]
    [InlineData("Du sov 7 t 47 min i nat.", "7 t 47 min", 467)]
    [InlineData("7 hours 47 minutes asleep", "7 hours 47 minutes", 467)]
    [InlineData("7 timer og 47 minutter", "7 timer og 47 minutter", 467)]
    [InlineData("Sleep: 7:47 h", "7:47 h", 467)]
    [InlineData("You slept 7.8 hours", "7.8 hours", 468)]
    [InlineData("Du sov 7,8 timer", "7,8 timer", 468)]
    [InlineData("Asleep for 467 min", "467 min", 467)]
    [InlineData("held for 90 s", "90 s", 1.5)]
    [InlineData("a 1½ hours walk", "1½ hours", 90)]
    public void Extract_Durations_InMinutes(string text, string expectedText, double minutes)
    {
        var value = GroundingTestKit.Single(text);

        Assert.Equal(GroundingValueKind.Duration, value.Kind);
        Assert.Equal(expectedText, text.Substring(value.Start, value.Length));
        Assert.Equal(minutes, value.Value, precision: 6);
    }

    [Theory]
    [InlineData("You fell asleep at 23:10.", "23:10", 1390, null)]
    [InlineData("fell asleep at 11:10 pm", "11:10 pm", 1390, null)]
    [InlineData("faldt i søvn kl. 23.10", "kl. 23.10", 1390, null)]
    [InlineData("the alarm is at 7", "at 7", 420, "12h")]
    [InlineData("vækkeur kl. 7", "kl. 7", 420, null)]
    [InlineData("call at 7 pm", "7 pm", 1140, null)]
    public void Extract_ClockTimes_MinutesSinceMidnight(string text, string expectedText, double minutes, string? unit)
    {
        var value = GroundingTestKit.Single(text);

        Assert.Equal(GroundingValueKind.ClockTime, value.Kind);
        Assert.Equal(expectedText, text.Substring(value.Start, value.Length));
        Assert.Equal(minutes, value.Value);
        Assert.Equal(unit, value.Unit);
    }

    [Theory]
    [InlineData("on 2026-11-29", "2026-11-29", 2026, 11, 29)]
    [InlineData("since 29 Nov", "29 Nov", 2026, 11, 29)]
    [InlineData("den 29. november", "29. november", 2026, 11, 29)]
    [InlineData("on December 3rd, 2026", "December 3rd, 2026", 2026, 12, 3)]
    [InlineData("fra 3.12.2026", "3.12.2026", 2026, 12, 3)]
    [InlineData("yesterday you slept", "yesterday", 2026, 11, 28)]
    [InlineData("i går sov du", "i går", 2026, 11, 28)]
    [InlineData("i morgen", "i morgen", 2026, 11, 30)]
    [InlineData("last Sunday", "last Sunday", 2026, 11, 22)]
    [InlineData("sidste fredag", "sidste fredag", 2026, 11, 27)]
    [InlineData("i fredags", "i fredags", 2026, 11, 27)]
    [InlineData("next Monday", "next Monday", 2026, 11, 30)]
    public void Extract_Dates_ResolvedInOwnerZone(string text, string expectedText, int year, int month, int day)
    {
        var value = GroundingTestKit.Single(text);

        Assert.Equal(GroundingValueKind.CalendarDate, value.Kind);
        Assert.Equal(expectedText, text.Substring(value.Start, value.Length));
        Assert.Equal(GroundingTestKit.Day(year, month, day), value.Value);
    }

    [Fact]
    public void Extract_BareWeekday_IsSkipped()
    {
        Assert.Empty(ValueExtractor.Extract("See you Sunday", GroundingTestKit.Context).Values);
    }

    [Theory]
    [InlineData("weight 72.4 kg", "72.4 kg", 72.4, "kg")]
    [InlineData("du løb 5,2 km", "5,2 km", 5.2, "km")]
    [InlineData("you walked 8 432 steps", "8 432 steps", 8432, "steps")]
    [InlineData("du gik 8.432 skridt", "8.432 skridt", 8432, "steps")]
    [InlineData("max 6°C", "6°C", 6, "C")]
    [InlineData("frost: -3 °C", "-3 °C", -3, "C")]
    [InlineData("resting 58 bpm", "58 bpm", 58, "bpm")]
    [InlineData("burned 2 100 kcal", "2 100 kcal", 2100, "kcal")]
    [InlineData("it costs 120 DKK", "120 DKK", 120, "DKK")]
    [InlineData("det koster 1.234,5 kr.", "1.234,5 kr.", 1234.5, "DKK")]
    [InlineData("ticket €15", "€15", 15, "EUR")]
    [InlineData("pris kr. 120", "kr. 120", 120, "DKK")]
    public void Extract_Quantities_InBaseUnit(string text, string expectedText, double value, string unit)
    {
        var extracted = GroundingTestKit.Single(text);

        Assert.Equal(GroundingValueKind.Quantity, extracted.Kind);
        Assert.Equal(expectedText, text.Substring(extracted.Start, extracted.Length));
        Assert.Equal(value, extracted.Value, precision: 6);
        Assert.Equal(unit, extracted.Unit);
    }

    [Theory]
    [InlineData("sleep score 92%", "92%", 92)]
    [InlineData("søvnscore 92 pct.", "92 pct.", 92)]
    [InlineData("92 procent", "92 procent", 92)]
    public void Extract_Percentages(string text, string expectedText, double value)
    {
        var extracted = GroundingTestKit.Single(text);

        Assert.Equal(GroundingValueKind.Percent, extracted.Kind);
        Assert.Equal(expectedText, text.Substring(extracted.Start, extracted.Length));
        Assert.Equal(value, extracted.Value);
    }

    [Theory]
    [InlineData("1,234 people", "1,234", 1234)]
    [InlineData("rated 3.5 stars", "3.5", 3.5)]
    [InlineData("vurderet 3,5 stjerner", "3,5", 3.5)]
    [InlineData("score 0,125", "0,125", 0.125)]
    [InlineData("room 42", "42", 42)]
    public void Extract_BareNumbers_TenOrMoreOrDecimal(string text, string expectedText, double value)
    {
        var extracted = GroundingTestKit.Single(text);

        Assert.Equal(GroundingValueKind.Number, extracted.Kind);
        Assert.Equal(expectedText, text.Substring(extracted.Start, extracted.Length));
        Assert.Equal(value, extracted.Value, precision: 6);
    }

    [Theory]
    [InlineData("I have 7 apples")]
    [InlineData("the 3rd time")]
    public void Extract_SmallIntegersAndOrdinals_AreSkipped(string text)
    {
        Assert.Empty(ValueExtractor.Extract(text, GroundingTestKit.Context).Values);
    }

    [Theory]
    [InlineData("gate \"Blue Line\" today", "Blue Line", "blue line")]
    [InlineData("flight SK1234 boards", "SK1234", "sk1234")]
    [InlineData("an A320 aircraft", "A320", "a320")]
    public void Extract_Names_CaseFolded(string text, string expectedText, string folded)
    {
        var values = ValueExtractor.Extract(text, GroundingTestKit.Context).Values;

        var name = Assert.Single(values, v => v.Kind == GroundingValueKind.Name);
        Assert.Equal(expectedText, text.Substring(name.Start, name.Length));
        Assert.Equal(folded, name.Text);
    }

    [Theory]
    [InlineData("see https://x.io/report/2026-11-29/92")]
    [InlineData("run `sleep 92`")]
    [InlineData("```\nscore: 92%\n```")]
    [InlineData("evidence ev_01J9ABC42 and msg:1234")]
    [InlineData("1. Sleep\n2. Walk")]
    [InlineData("version v1.2.3 and 10.4.12")]
    [InlineData("mail anna.92@example.dk")]
    public void Extract_MaskedRegions_YieldNothing(string text)
    {
        Assert.Empty(ValueExtractor.Extract(text, GroundingTestKit.Context).Values);
    }

    [Theory]
    [InlineData("about 7.8 hours")]
    [InlineData("ca. 7 timer")]
    [InlineData("omkring kl. 23")]
    [InlineData("~92%")]
    public void Extract_HedgeWords_SetHedged(string text)
    {
        Assert.True(GroundingTestKit.Single(text).Hedged);
    }

    [Fact]
    public void Extract_UnhedgedValue_IsNotHedged()
    {
        Assert.False(GroundingTestKit.Single("Africa 72 kg").Hedged);
    }

    [Fact]
    public void Extract_CanonicalSleepMessage_FindsThreeValuesWithExactOffsets()
    {
        const string text = "You slept 7h47m and fell asleep at 23:10, sleep score 92%";

        var values = ValueExtractor.Extract(text, GroundingTestKit.Context).Values;

        Assert.Equal(["7h47m", "23:10", "92%"], values.Select(v => text.Substring(v.Start, v.Length)));
        Assert.Equal([GroundingValueKind.Duration, GroundingValueKind.ClockTime, GroundingValueKind.Percent], values.Select(v => v.Kind));
    }

    [Fact]
    public void Extract_PrecisionFollowsDisplayedDecimals()
    {
        Assert.Equal(6, GroundingTestKit.Single("7.8 hours").Precision, precision: 6);
        Assert.Equal(1, GroundingTestKit.Single("7h47m").Precision);
        Assert.Equal(0.1, GroundingTestKit.Single("72.4 kg").Precision, precision: 6);
    }

    [Fact]
    public void Extract_LongText_IsCappedAndFlagged()
    {
        var text = string.Concat(Enumerable.Repeat("x ", ValueExtractor.MaxTextChars)) + " 92%";

        var result = ValueExtractor.Extract(text, GroundingTestKit.Context);

        Assert.True(result.Truncated);
        Assert.Empty(result.Values);
    }

    [Fact]
    public void Extract_MaxValues_KeepsTheFirst()
    {
        var text = string.Join(", ", Enumerable.Range(10, 20).Select(i => i + "%"));

        var result = ValueExtractor.Extract(text, GroundingTestKit.Context, maxValues: 5);

        Assert.Equal(5, result.Values.Count);
        Assert.True(result.Truncated);
        Assert.Equal(10, result.Values[0].Value);
    }
}
```

- [ ] **Step 3: Run them — expect a compile error** (`ValueExtractor` does not exist). Filter:
`Events.Grounding.ValueExtractorTests`.

- [ ] **Step 4: Implement the extractor**

Passes run in this order on a `taken` mask so a character belongs to one value: masks → ISO dates → numeric dates →
month-name dates → relative days → weekdays (tense word required) → compound durations (`7h47m`, `7 t 47 min`,
`7:47 h`) → clock times (`23:10`, `11:10 pm`, `kl. 23.10`, `7 pm`, `at 7`/`kl. 7`) → names (quoted, identifiers) →
numbers (linear scanner; currency prefix; unit suffix; bare integers < 10 skipped).

```csharp
using System.Globalization;
using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>
/// Finds the concrete values of a text (spec §3; English and Danish): durations, clock times, dates, quantities,
/// percentages, bare numbers and names, with exact offsets. Pure and bounded: at most <c>maxChars</c> characters are
/// scanned, every pattern has a match timeout, numbers are read by a linear scanner. Code, URLs, e-mail addresses,
/// our ids, list markers and version strings are masked first.
/// </summary>
public static partial class ValueExtractor
{
    /// <summary>Characters of a message scanned at most.</summary>
    public const int MaxTextChars = 20_000;

    /// <summary>Values returned at most per text.</summary>
    public const int DefaultMaxValues = 500;

    private const int RegexTimeoutMs = 100;

    private const string Months =
        "jan(?:uary|uar)?|feb(?:ruary|ruar)?|mar(?:ch|ts)?|apr(?:il)?|may|maj|jun(?:e|i)?|jul(?:y|i)?|aug(?:ust)?|sep(?:t(?:ember)?)?|o[ck]t(?:ober)?|nov(?:ember)?|dec(?:ember)?";

    private const string Weekdays =
        "monday|tuesday|wednesday|thursday|friday|saturday|sunday|mandag|tirsdag|onsdag|torsdag|fredag|lørdag|søndag";

    private static readonly string[] HedgeWords = ["about", "around", "approximately", "approx.", "approx", "roughly", "ca.", "ca", "circa", "cirka", "omkring"];

    /// <summary>Extracts the values of <paramref name="text"/>.</summary>
    /// <param name="text">The text.</param>
    /// <param name="context">Owner zone and instant for relative dates and timestamps.</param>
    /// <param name="maxValues">Values returned at most (first ones in text order).</param>
    /// <param name="maxChars">Characters scanned at most.</param>
    public static ExtractionResult Extract(string text, ExtractionContext context, int maxValues = DefaultMaxValues, int maxChars = MaxTextChars)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(context);
        var truncated = text.Length > maxChars;
        var scan = new Scan(truncated ? text[..maxChars] : text, context);
        var timedOut = false;
        try
        {
            scan.Run();
        }
        catch (RegexMatchTimeoutException)
        {
            timedOut = true;
        }

        var values = scan.Values.OrderBy(v => v.Start).ToList();
        if (values.Count > maxValues)
        {
            values.RemoveRange(maxValues, values.Count - maxValues);
            truncated = true;
        }

        return new ExtractionResult(values, truncated, timedOut);
    }

    /// <summary>True when a hedge word (or <c>~</c>) ends right before <paramref name="start"/>.</summary>
    internal static bool IsHedged(string text, int start)
    {
        var from = Math.Max(0, start - 16);
        var window = text[from..start].TrimEnd();
        if (window.EndsWith('~'))
        {
            return true;
        }

        foreach (var word in HedgeWords)
        {
            if (window.EndsWith(word, StringComparison.OrdinalIgnoreCase))
            {
                var before = window.Length - word.Length - 1;
                if (before < 0 ? from == 0 : !char.IsLetter(window[before]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    [GeneratedRegex(@"(?s)```.*?```|`[^`\r\n]*`|(?<!\w)(?:https?://|www\.)\S+|[\w.+-]+@[\w-]+(?:\.[\w-]+)+|(?<!\w)(?:ev|ob|op|nq|mr|rp|run)_[0-9A-Za-z]+|(?<!\w)msg:\d+|(?m:^[ \t]*\d+[.)][ \t])|(?<!\w)v?\d+\.\d+\.\d+(?:\.\d+)?(?!\w)(?<!(?<![\d.])\d{1,2}\.\d{1,2}\.\d{4})", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex MaskRegex();

    [GeneratedRegex(@"(?<![\w-])(?<y>\d{4})-(?<mo>\d{2})-(?<d>\d{2})(?:[T ](?<h>\d{2}):(?<mi>\d{2})(?::\d{2}(?:\.\d+)?)?(?<z>Z|[+-]\d{2}:?\d{2})?)?(?![\w-])", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex IsoRegex();

    [GeneratedRegex(@"(?<![\w.,/])(?<d>[0-3]?\d)[./](?<mo>[01]?\d)[./](?<y>\d{4})(?![\w])", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex NumericDateRegex();

    [GeneratedRegex(@"(?<![\w.,])(?<d>[0-3]?\d)(?:st|nd|rd|th|\.)?\s(?:of\s)?(?<mon>" + Months + @")(?!\w)\.?(?:,?\s(?<y>\d{4})(?!\w))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex DayMonthRegex();

    [GeneratedRegex(@"(?<!\w)(?<mon>" + Months + @")\.?\s(?<d>[0-3]?\d)(?:st|nd|rd|th)?(?!\w)(?:,?\s(?<y>\d{4})(?!\w))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex MonthDayRegex();

    [GeneratedRegex(@"(?<!\w)(?:(?<rel>today|tonight|yesterday|tomorrow)|i\s(?<da>dag|går|gaar|morgen|morges|aftes))(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex RelativeDayRegex();

    [GeneratedRegex(@"(?<!\w)(?:(?<t>last|next|this|coming|sidste|næste|kommende|på)\s(?<wd>" + Weekdays + @")|i\s(?<past>mandag|tirsdag|onsdag|torsdag|fredag|lørdag|søndag)s)(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex WeekdayRegex();

    [GeneratedRegex(@"(?<![\w.,:])(?:(?<h>\d{1,3})[ht](?<m>[0-5]?\d)(?:m|min)?|(?<h>\d{1,3})\s?(?:h|t|hrs?|hours?|timer?)\s(?:(?:and|og)\s)?(?<m>[0-5]?\d)\s?(?:m|min|mins|minutes?|minutter?)|(?<h>\d{1,2}):(?<m>[0-5]\d)\s?(?:h|t|hrs?|hours?|timer))(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex CompoundDurationRegex();

    [GeneratedRegex(@"(?<![\w:.,])(?:(?<kl>kl\.?|klokken)\s?)?(?<h>[01]?\d|2[0-3])(?<sep>[:.])(?<m>[0-5]\d)(?:\s?(?<ap>[ap])\.?m\b\.?)?(?![\w:]|[.,]\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex ClockRegex();

    [GeneratedRegex(@"(?<![\w:.,])(?<h>1[0-2]|0?[1-9])\s?(?<ap>[ap])\.?m\b\.?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex HourAmPmRegex();

    [GeneratedRegex(@"(?<!\w)(?<pre>at|kl\.?|klokken)\s(?<h>[01]?\d|2[0-3])(?![\w:]|[.,]\d|\s?(?:[ap]\.?m\b|h\b|hrs?\b|hours?\b|timer\b|t\b|min|%|°|kg\b|km\b|bpm\b|kcal\b|steps?\b|skridt\b|kr\b|dkk\b|eur\b|pct\b|procent\b|percent\b))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex HourOnlyRegex();

    [GeneratedRegex("\"(?<q>[^\"\\r\\n]{2,40})\"|“(?<q>[^”\\r\\n]{2,40})”|„(?<q>[^“”\\r\\n]{2,40})[“”]", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex QuotedRegex();

    [GeneratedRegex(@"(?<![\w-])[A-Z]{1,3}\d{1,5}[A-Z]?(?![\w-])", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex IdentifierRegex();

    private static int MonthNumber(string name) => name.ToLowerInvariant()[..3] switch
    {
        "jan" => 1,
        "feb" => 2,
        "mar" => 3,
        "apr" => 4,
        "may" or "maj" => 5,
        "jun" => 6,
        "jul" => 7,
        "aug" => 8,
        "sep" => 9,
        "oct" or "okt" => 10,
        "nov" => 11,
        _ => 12,
    };

    private static DayOfWeek WeekdayOf(string name) => name.ToLowerInvariant() switch
    {
        "monday" or "mandag" => DayOfWeek.Monday,
        "tuesday" or "tirsdag" => DayOfWeek.Tuesday,
        "wednesday" or "onsdag" => DayOfWeek.Wednesday,
        "thursday" or "torsdag" => DayOfWeek.Thursday,
        "friday" or "fredag" => DayOfWeek.Friday,
        "saturday" or "lørdag" => DayOfWeek.Saturday,
        _ => DayOfWeek.Sunday,
    };

    private static int Int(Group group) => int.Parse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);

    private sealed class Scan
    {
        private readonly string text;
        private readonly ExtractionContext context;
        private readonly bool[] taken;

        public Scan(string text, ExtractionContext context)
        {
            this.text = text;
            this.context = context;
            this.taken = new bool[text.Length];
        }

        public List<ExtractedValue> Values { get; } = [];

        public void Run()
        {
            foreach (Match match in MaskRegex().Matches(this.text))
            {
                this.Take(match.Index, match.Length);
            }

            this.IsoDates();
            this.NumericDates();
            this.MonthDates(DayMonthRegex());
            this.MonthDates(MonthDayRegex());
            this.RelativeDays();
            this.WeekdayDates();
            this.CompoundDurations();
            this.ClockTimes();
            this.Names();
            this.Numbers();
        }

        private bool Free(int start, int length)
        {
            for (var i = start; i < start + length; i++)
            {
                if (this.taken[i])
                {
                    return false;
                }
            }

            return true;
        }

        private void Take(int start, int length) => Array.Fill(this.taken, true, start, length);

        private void Add(int start, int length, GroundingValueKind kind, double value, double precision, string? unit = null, string? name = null)
        {
            this.Values.Add(new ExtractedValue(start, length, kind, value, unit, precision, IsHedged(this.text, start), name));
            this.Take(start, length);
        }

        private void AddDate(int start, int length, DateOnly date) => this.Add(start, length, GroundingValueKind.CalendarDate, date.DayNumber, 0);

        private void IsoDates()
        {
            foreach (Match match in IsoRegex().Matches(this.text))
            {
                if (!this.Free(match.Index, match.Length)
                    || !DateOnly.TryParseExact(match.Value.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    continue;
                }

                if (!match.Groups["h"].Success)
                {
                    this.AddDate(match.Index, 10, date);
                    continue;
                }

                var local = new DateTime(date, new TimeOnly(Math.Min(23, Int(match.Groups["h"])), Math.Min(59, Int(match.Groups["mi"]))));
                if (match.Groups["z"].Success)
                {
                    var offset = match.Groups["z"].Value == "Z" ? TimeSpan.Zero : ParseOffset(match.Groups["z"].Value);
                    local = TimeZoneInfo.ConvertTime(new DateTimeOffset(local, offset), this.context.Zone).DateTime;
                }

                this.AddDate(match.Index, 10, DateOnly.FromDateTime(local));
                this.Add(match.Index + 11, match.Length - 11, GroundingValueKind.ClockTime, (local.Hour * 60) + local.Minute, 0);
            }
        }

        private void NumericDates()
        {
            foreach (Match match in NumericDateRegex().Matches(this.text))
            {
                var day = Int(match.Groups["d"]);
                var month = Int(match.Groups["mo"]);
                if (month > 12 && day <= 12)
                {
                    (day, month) = (month, day);
                }

                if (this.Free(match.Index, match.Length) && TryDate(Int(match.Groups["y"]), month, day, out var date))
                {
                    this.AddDate(match.Index, match.Length, date);
                }
            }
        }

        private void MonthDates(Regex pattern)
        {
            foreach (Match match in pattern.Matches(this.text))
            {
                if (!this.Free(match.Index, match.Length))
                {
                    continue;
                }

                var month = MonthNumber(match.Groups["mon"].Value);
                var day = Int(match.Groups["d"]);
                if (match.Groups["y"].Success)
                {
                    if (TryDate(Int(match.Groups["y"]), month, day, out var dated))
                    {
                        this.AddDate(match.Index, match.Length, dated);
                    }

                    continue;
                }

                // No year: the nearest such date to today.
                var today = this.context.Today;
                DateOnly? best = null;
                for (var year = today.Year - 1; year <= today.Year + 1; year++)
                {
                    if (TryDate(year, month, day, out var candidate)
                        && (best is null || Math.Abs(candidate.DayNumber - today.DayNumber) < Math.Abs(best.Value.DayNumber - today.DayNumber)))
                    {
                        best = candidate;
                    }
                }

                if (best is { } nearest)
                {
                    this.AddDate(match.Index, match.Length, nearest);
                }
            }
        }

        private void RelativeDays()
        {
            foreach (Match match in RelativeDayRegex().Matches(this.text))
            {
                var word = (match.Groups["rel"].Success ? match.Groups["rel"].Value : match.Groups["da"].Value).ToLowerInvariant();
                var shift = word switch
                {
                    "yesterday" or "går" or "gaar" or "aftes" => -1,
                    "tomorrow" or "morgen" => 1,
                    _ => 0,
                };
                if (this.Free(match.Index, match.Length))
                {
                    this.AddDate(match.Index, match.Length, this.context.Today.AddDays(shift));
                }
            }
        }

        private void WeekdayDates()
        {
            foreach (Match match in WeekdayRegex().Matches(this.text))
            {
                if (!this.Free(match.Index, match.Length))
                {
                    continue;
                }

                var today = this.context.Today;
                var past = match.Groups["past"].Success;
                var target = WeekdayOf(past ? match.Groups["past"].Value : match.Groups["wd"].Value);
                var tense = past ? "last" : match.Groups["t"].Value.ToLowerInvariant();
                var ahead = ((int)target - (int)today.DayOfWeek + 7) % 7;
                var back = ((int)today.DayOfWeek - (int)target + 7) % 7;
                var days = tense switch
                {
                    "last" or "sidste" => back == 0 ? -7 : -back,
                    "this" => ahead,
                    _ => ahead == 0 ? 7 : ahead,
                };
                this.AddDate(match.Index, match.Length, today.AddDays(days));
            }
        }

        private void CompoundDurations()
        {
            foreach (Match match in CompoundDurationRegex().Matches(this.text))
            {
                if (this.Free(match.Index, match.Length))
                {
                    this.Add(match.Index, match.Length, GroundingValueKind.Duration, (Int(match.Groups["h"]) * 60) + Int(match.Groups["m"]), 1);
                }
            }
        }

        private void ClockTimes()
        {
            foreach (Match match in ClockRegex().Matches(this.text))
            {
                var hasPrefix = match.Groups["kl"].Success;
                var amPm = match.Groups["ap"].Success;
                if (!this.Free(match.Index, match.Length) || (match.Groups["sep"].Value == "." && !hasPrefix && !amPm))
                {
                    continue;
                }

                var hour = Int(match.Groups["h"]);
                if (amPm)
                {
                    if (hour > 12)
                    {
                        continue;
                    }

                    hour = (hour % 12) + (char.ToLowerInvariant(match.Groups["ap"].Value[0]) == 'p' ? 12 : 0);
                }

                this.Add(match.Index, match.Length, GroundingValueKind.ClockTime, (hour * 60) + Int(match.Groups["m"]), 0);
            }

            foreach (Match match in HourAmPmRegex().Matches(this.text))
            {
                if (this.Free(match.Index, match.Length))
                {
                    var hour = (Int(match.Groups["h"]) % 12) + (char.ToLowerInvariant(match.Groups["ap"].Value[0]) == 'p' ? 12 : 0);
                    this.Add(match.Index, match.Length, GroundingValueKind.ClockTime, hour * 60, 0);
                }
            }

            foreach (Match match in HourOnlyRegex().Matches(this.text))
            {
                if (this.Free(match.Index, match.Length))
                {
                    var hour = Int(match.Groups["h"]);
                    var ambiguous = hour is >= 1 and <= 12 && match.Groups["pre"].Value.Equals("at", StringComparison.OrdinalIgnoreCase);
                    this.Add(match.Index, match.Length, GroundingValueKind.ClockTime, hour * 60, 0, ambiguous ? "12h" : null);
                }
            }
        }

        private void Names()
        {
            foreach (Match match in QuotedRegex().Matches(this.text))
            {
                var inner = match.Groups["q"];
                if (this.Free(inner.Index, inner.Length) && !string.IsNullOrWhiteSpace(inner.Value))
                {
                    this.Add(inner.Index, inner.Length, GroundingValueKind.Name, 0, 0, name: inner.Value.Trim().ToLowerInvariant());
                }
            }

            foreach (Match match in IdentifierRegex().Matches(this.text))
            {
                if (this.Free(match.Index, match.Length))
                {
                    this.Add(match.Index, match.Length, GroundingValueKind.Name, 0, 0, name: match.Value.ToLowerInvariant());
                }
            }
        }

        private void Numbers()
        {
            var text = this.text;
            for (var i = 0; i < text.Length; i++)
            {
                if (this.taken[i] || !char.IsAsciiDigit(text[i]) || (i > 0 && (char.IsLetterOrDigit(text[i - 1]) || text[i - 1] is '_' or '.' or ',')))
                {
                    continue;
                }

                if (NumberText.Read(text, i, this.taken) is not { } token)
                {
                    continue;
                }

                var start = i;
                var value = token.Value;
                if (start > 0 && text[start - 1] is '-' or '−' && !this.taken[start - 1] && (start == 1 || !char.IsLetterOrDigit(text[start - 2])))
                {
                    start--;
                    value = -value;
                }

                i = token.End - 1;
                if (this.TryPrefix(start, out var prefixStart, out var currency))
                {
                    var end = this.TrySuffix(token.End, out var suffixEnd, out var suffix) && suffix == currency ? suffixEnd : token.End;
                    this.Add(prefixStart, end - prefixStart, GroundingValueKind.Quantity, value, token.Step, currency.BaseUnit);
                    i = end - 1;
                }
                else if (this.TrySuffix(token.End, out var unitEnd, out var unit))
                {
                    this.Add(start, unitEnd - start, unit.Kind, value * unit.Factor, token.Step * unit.Factor, unit.BaseUnit);
                    i = unitEnd - 1;
                }
                else if ((token.End >= text.Length || !char.IsLetter(text[token.End])) && (token.Step < 1 || Math.Abs(value) >= 10))
                {
                    this.Add(start, token.End - start, GroundingValueKind.Number, value, token.Step);
                }
            }
        }

        private bool TryPrefix(int start, out int prefixStart, out UnitInfo unit)
        {
            prefixStart = start;
            unit = default;
            var p = start;
            if (p > 0 && NumberText.IsGroupSpace(this.text[p - 1]))
            {
                p--;
            }

            if (p > 0 && this.text[p - 1] is '€' or '$' or '£' && !this.taken[p - 1])
            {
                prefixStart = p - 1;
                return UnitTable.TryPrefix(this.text[(p - 1)..p], out unit);
            }

            var wordEnd = p > 0 && this.text[p - 1] == '.' ? p - 1 : p;
            var wordStart = wordEnd;
            while (wordStart > 0 && char.IsLetter(this.text[wordStart - 1]) && wordEnd - wordStart < 3)
            {
                wordStart--;
            }

            if (wordStart == wordEnd || (wordStart > 0 && char.IsLetter(this.text[wordStart - 1])) || !this.Free(wordStart, p - wordStart))
            {
                return false;
            }

            prefixStart = wordStart;
            return UnitTable.TryPrefix(this.text[wordStart..wordEnd].ToLowerInvariant(), out unit);
        }

        private bool TrySuffix(int end, out int unitEnd, out UnitInfo unit)
        {
            unitEnd = end;
            unit = default;
            var i = end;
            if (i < this.text.Length && NumberText.IsGroupSpace(this.text[i]))
            {
                i++;
            }

            if (i >= this.text.Length || this.taken[i])
            {
                return false;
            }

            var c = this.text[i];
            if (c is '%' or '€')
            {
                unitEnd = i + 1;
                return UnitTable.TrySuffix(c.ToString(), out unit);
            }

            if (c == '°')
            {
                unitEnd = i + 1 < this.text.Length && this.text[i + 1] is 'C' or 'c' ? i + 2 : i + 1;
                return UnitTable.TrySuffix("°c", out unit);
            }

            var j = i;
            while (j < this.text.Length && char.IsLetter(this.text[j]) && !this.taken[j] && j - i < 12)
            {
                j++;
            }

            if (j == i || (j < this.text.Length && char.IsLetterOrDigit(this.text[j])))
            {
                return false;
            }

            var word = this.text[i..j].ToLowerInvariant();
            if (!UnitTable.TrySuffix(word, out unit))
            {
                return false;
            }

            unitEnd = j < this.text.Length && this.text[j] == '.' && word is "kr" or "pct" ? j + 1 : j;
            return true;
        }

        private static TimeSpan ParseOffset(string value)
        {
            var digits = value.Replace(":", string.Empty, StringComparison.Ordinal);
            var span = new TimeSpan(int.Parse(digits.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture), int.Parse(digits.AsSpan(3, 2), NumberStyles.None, CultureInfo.InvariantCulture), 0);
            return value[0] == '-' ? -span : span;
        }

        private static bool TryDate(int year, int month, int day, out DateOnly date)
        {
            date = default;
            if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
            {
                return false;
            }

            date = new DateOnly(year, month, day);
            return true;
        }
    }
}
```

- [ ] **Step 5: Run the tests — expect PASS.**

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/Grounding/ValueExtractor.cs tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/ValueExtractorTests.cs tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingTestKit.cs
git commit -m "feat(grounding): bounded en/da value extractor with masks, hedges and exact offsets" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task A4: Evidence-side extraction (`JsonEvidenceExtractor`)

**Files:** Create `src/Cortex.Contained.Agent.Host/Events/Grounding/JsonEvidenceExtractor.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/JsonEvidenceExtractorTests.cs`; modify the test kit.

- [ ] **Step 1: Add the `Evidence` helper to `GroundingTestKit`** (append inside the class, after `Single`):

```csharp
    public static IReadOnlyList<EvidenceValue> Evidence(string body) =>
        JsonEvidenceExtractor.Extract(body, Context, maxValues: 500, maxChars: 1_048_576);
```

- [ ] **Step 2: Write the failing tests** (key-suffix units, ISO/epoch timestamps in the owner zone incl. DST, nested
arrays, caps, text fallback)

```csharp
using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class JsonEvidenceExtractorTests
{
    [Theory]
    [InlineData("""{"summary":{"minutesAsleep":467}}""", 467)]
    [InlineData("""{"durationMs":28020000}""", 467)]
    [InlineData("""{"asleep_seconds":28020}""", 467)]
    [InlineData("""{"sleepHours":7.5}""", 450)]
    public void Extract_KeySuffix_GivesDurationInMinutes(string body, double minutes)
    {
        var value = Assert.Single(GroundingTestKit.Evidence(body));

        Assert.Equal(GroundingValueKind.Duration, value.Kind);
        Assert.Equal(minutes, value.Value, precision: 6);
    }

    [Theory]
    [InlineData("""{"weightKg":72.4}""", GroundingValueKind.Quantity, 72.4, "kg")]
    [InlineData("""{"steps":8432}""", GroundingValueKind.Quantity, 8432, "steps")]
    [InlineData("""{"restingHeartRate":58}""", GroundingValueKind.Quantity, 58, "bpm")]
    [InlineData("""{"efficiencyPercent":92}""", GroundingValueKind.Percent, 92, null)]
    [InlineData("""{"score":92}""", GroundingValueKind.Number, 92, null)]
    public void Extract_KeyHints_GiveUnits(string body, GroundingValueKind kind, double value, string? unit)
    {
        var extracted = Assert.Single(GroundingTestKit.Evidence(body));

        Assert.Equal(kind, extracted.Kind);
        Assert.Equal(value, extracted.Value, precision: 6);
        Assert.Equal(unit, extracted.Unit);
    }

    [Theory]
    [InlineData("""{"startTime":"2026-11-29T23:10:00.000"}""", 2026, 11, 29, 1390)]
    [InlineData("""{"startTime":"2026-11-29T22:10:00Z"}""", 2026, 11, 29, 1390)]
    [InlineData("""{"startTime":"2026-11-29T23:10:00+01:00"}""", 2026, 11, 29, 1390)]
    [InlineData("""{"at":"2026-07-01T21:10:00Z"}""", 2026, 7, 1, 1390)]
    [InlineData("""{"startAt":1795990200000}""", 2026, 11, 29, 1390)]
    [InlineData("""{"endTime":1795990200}""", 2026, 11, 29, 1390)]
    public void Extract_Timestamps_BecomeOwnerLocalDateAndTime(string body, int year, int month, int day, double minutes)
    {
        var values = GroundingTestKit.Evidence(body);

        Assert.Contains(new EvidenceValue(GroundingValueKind.CalendarDate, GroundingTestKit.Day(year, month, day)), values);
        Assert.Contains(new EvidenceValue(GroundingValueKind.ClockTime, minutes), values);
    }

    [Fact]
    public void Extract_DateOnlyString_IsADate()
    {
        var value = Assert.Single(GroundingTestKit.Evidence("""{"dateOfSleep":"2026-11-28"}"""));

        Assert.Equal(new EvidenceValue(GroundingValueKind.CalendarDate, GroundingTestKit.Day(2026, 11, 28)), value);
    }

    [Fact]
    public void Extract_NestedArrays_AreWalked()
    {
        var values = GroundingTestKit.Evidence("""{"sleep":[{"levels":{"data":[{"seconds":1800},{"seconds":2400}]}}]}""");

        Assert.Equal([30.0, 40.0], values.Select(v => v.Value));
        Assert.All(values, v => Assert.Equal(GroundingValueKind.Duration, v.Kind));
    }

    [Fact]
    public void Extract_ShortStrings_BecomeNamesAndAreScanned()
    {
        var values = GroundingTestKit.Evidence("""{"line":"Blue Line","note":"rain from 07:00, 6°C"}""");

        Assert.Contains(new EvidenceValue(GroundingValueKind.Name, 0, Text: "blue line"), values);
        Assert.Contains(new EvidenceValue(GroundingValueKind.ClockTime, 420), values);
        Assert.Contains(new EvidenceValue(GroundingValueKind.Quantity, 6, "C"), values);
    }

    [Fact]
    public void Extract_ValueCap_StopsTheWalk()
    {
        var body = "[" + string.Join(",", Enumerable.Range(100, 1000)) + "]";

        Assert.Equal(500, JsonEvidenceExtractor.Extract(body, GroundingTestKit.Context, maxValues: 500, maxChars: 1_048_576).Count);
    }

    [Fact]
    public void Extract_PlainText_UsesMessageRules()
    {
        var value = Assert.Single(GroundingTestKit.Evidence("Sleep: 7 hours 47 minutes"));

        Assert.Equal(new EvidenceValue(GroundingValueKind.Duration, 467), value);
    }

    [Fact]
    public void Extract_BrokenJson_FallsBackToText()
    {
        var values = GroundingTestKit.Evidence("{\"score\": 92%");

        Assert.Contains(new EvidenceValue(GroundingValueKind.Percent, 92), values);
    }

    [Fact]
    public void Extract_MaxChars_LimitsWhatIsRead()
    {
        var body = new string(' ', 100) + "92%";

        Assert.Empty(JsonEvidenceExtractor.Extract(body, GroundingTestKit.Context, maxValues: 500, maxChars: 50));
    }

    [Theory]
    [InlineData("minutesAsleep", new[] { "minutes", "asleep" })]
    [InlineData("durationMs", new[] { "duration", "ms" })]
    [InlineData("sleep_score", new[] { "sleep", "score" })]
    [InlineData("HRVValue", new[] { "hrv", "value" })]
    public void KeyWords_SplitCamelSnakeAndAcronyms(string key, string[] words)
    {
        Assert.Equal(words, JsonEvidenceExtractor.KeyWords(key));
    }
}
```

- [ ] **Step 3: Run — expect a compile error.** Filter: `Events.Grounding.JsonEvidenceExtractorTests`.

- [ ] **Step 4: Implement**

```csharp
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>
/// Evidence values of one tool result body (spec §3, evidence side). A JSON body is walked leaf by leaf: numbers take
/// a unit from their key (<c>minutesAsleep</c> → minutes, <c>durationMs</c> → ms, …), ISO-8601 strings and epoch
/// numbers under time-like keys become a date and a clock time in the owner zone (a timestamp without an offset is
/// owner-local), short strings become names and are scanned like message text. Any other body is scanned like message
/// text. Pure; bounded by <c>maxChars</c> and <c>maxValues</c>.
/// </summary>
public static partial class JsonEvidenceExtractor
{
    /// <summary>Longest string leaf scanned for values.</summary>
    internal const int MaxStringLeafChars = 200;

    /// <summary>Longest string leaf kept as a name.</summary>
    internal const int MaxNameChars = 120;

    private const int MaxDepth = 64;

    private static readonly JsonDocumentOptions DocumentOptions = new() { MaxDepth = MaxDepth, AllowTrailingCommas = true };

    /// <summary>The evidence values of <paramref name="body"/>.</summary>
    /// <param name="body">The full tool result text.</param>
    /// <param name="context">Owner zone and instant.</param>
    /// <param name="maxValues">Values returned at most.</param>
    /// <param name="maxChars">Characters of <paramref name="body"/> read at most.</param>
    public static IReadOnlyList<EvidenceValue> Extract(string body, ExtractionContext context, int maxValues, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(context);
        var text = body.Length > maxChars ? body[..maxChars] : body;
        var values = new List<EvidenceValue>();
        if (!TryJson(text, context, maxValues, values))
        {
            values.AddRange(ValueExtractor.Extract(text, context, maxValues, maxChars).Values.Select(EvidenceValue.From));
        }

        return values.Count > maxValues ? values.GetRange(0, maxValues) : values;
    }

    /// <summary>The lower-case words of a JSON key: <c>minutesAsleep</c> → <c>minutes, asleep</c>.</summary>
    internal static IReadOnlyList<string> KeyWords(string key)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        for (var i = 0; i < key.Length; i++)
        {
            var c = key[i];
            if (!char.IsLetterOrDigit(c))
            {
                Flush();
                continue;
            }

            if (current.Length > 0 && char.IsUpper(c) && (char.IsLower(key[i - 1]) || (i + 1 < key.Length && char.IsLower(key[i + 1]))))
            {
                Flush();
            }

            current.Append(char.ToLowerInvariant(c));
        }

        Flush();
        return words;

        void Flush()
        {
            if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }
    }

    /// <summary>The unit a key gives its number, if any.</summary>
    internal static UnitInfo? UnitFromKey(string key)
    {
        foreach (var word in KeyWords(key))
        {
            UnitInfo? unit = word switch
            {
                "ms" or "millis" or "milliseconds" => new UnitInfo(GroundingValueKind.Duration, null, 1.0 / 60_000),
                "seconds" or "second" or "sec" or "secs" => new UnitInfo(GroundingValueKind.Duration, null, 1.0 / 60),
                "minutes" or "minute" or "min" or "mins" => new UnitInfo(GroundingValueKind.Duration, null, 1),
                "hours" or "hour" or "hrs" => new UnitInfo(GroundingValueKind.Duration, null, 60),
                "kg" or "kilograms" => new UnitInfo(GroundingValueKind.Quantity, "kg", 1),
                "km" or "kilometers" or "kilometres" => new UnitInfo(GroundingValueKind.Quantity, "km", 1),
                "steps" => new UnitInfo(GroundingValueKind.Quantity, "steps", 1),
                "percent" or "pct" or "percentage" => UnitTable.Percent,
                "bpm" or "heart" => new UnitInfo(GroundingValueKind.Quantity, "bpm", 1),
                "temp" or "temperature" or "celsius" => new UnitInfo(GroundingValueKind.Quantity, UnitTable.Celsius, 1),
                "kcal" or "calories" => new UnitInfo(GroundingValueKind.Quantity, "kcal", 1),
                _ => null,
            };
            if (unit is not null)
            {
                return unit;
            }
        }

        return null;
    }

    /// <summary>True for keys that name an instant (<c>time</c>, <c>date</c>, <c>start</c>, <c>end</c>, <c>…At</c>, <c>timestamp</c>).</summary>
    internal static bool IsTimeKey(string key) =>
        KeyWords(key).Any(word => word is "time" or "date" or "start" or "end" or "at" or "timestamp" or "ts");

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}(?:[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?)?$", RegexOptions.CultureInvariant, 50)]
    private static partial Regex IsoTimestampRegex();

    private static bool TryJson(string text, ExtractionContext context, int maxValues, List<EvidenceValue> values)
    {
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed.Length == 0 || trimmed[0] is not ('{' or '['))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text, DocumentOptions);
            Walk(document.RootElement, key: null, context, maxValues, values);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void Walk(JsonElement element, string? key, ExtractionContext context, int maxValues, List<EvidenceValue> values)
    {
        if (values.Count >= maxValues)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    Walk(property.Value, property.Name, context, maxValues, values);
                }

                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Walk(item, key, context, maxValues, values);
                }

                break;
            case JsonValueKind.Number when element.TryGetDouble(out var number):
                AddNumber(number, key, context, values);
                break;
            case JsonValueKind.String:
                AddString(element.GetString() ?? string.Empty, context, values);
                break;
        }
    }

    private static void AddNumber(double number, string? key, ExtractionContext context, List<EvidenceValue> values)
    {
        if (key is not null && IsTimeKey(key) && EpochInstant(number) is { } instant)
        {
            AddInstant(TimeZoneInfo.ConvertTime(instant, context.Zone).DateTime, values);
            return;
        }

        if (key is not null && UnitFromKey(key) is { } unit)
        {
            values.Add(new EvidenceValue(unit.Kind, number * unit.Factor, unit.BaseUnit));
            return;
        }

        values.Add(new EvidenceValue(GroundingValueKind.Number, number));
    }

    private static void AddString(string value, ExtractionContext context, List<EvidenceValue> values)
    {
        var text = value.Trim();
        if (text.Length == 0)
        {
            return;
        }

        if (text.Length <= 40 && IsoTimestampRegex().IsMatch(text) && TryInstant(text, context, out var local, out var hasTime))
        {
            if (hasTime)
            {
                AddInstant(local, values);
            }
            else
            {
                values.Add(new EvidenceValue(GroundingValueKind.CalendarDate, DateOnly.FromDateTime(local).DayNumber));
            }

            return;
        }

        if (text.Length <= MaxNameChars)
        {
            values.Add(new EvidenceValue(GroundingValueKind.Name, 0, Text: text.ToLowerInvariant()));
        }

        if (text.Length <= MaxStringLeafChars)
        {
            values.AddRange(ValueExtractor.Extract(text, context, ValueExtractor.DefaultMaxValues, MaxStringLeafChars).Values
                .Where(v => v.Kind != GroundingValueKind.Name)
                .Select(EvidenceValue.From));
        }
    }

    private static void AddInstant(DateTime local, List<EvidenceValue> values)
    {
        values.Add(new EvidenceValue(GroundingValueKind.CalendarDate, DateOnly.FromDateTime(local).DayNumber));
        values.Add(new EvidenceValue(GroundingValueKind.ClockTime, (local.Hour * 60) + local.Minute));
    }

    private static DateTimeOffset? EpochInstant(double number)
    {
        if (number is >= 1e12 and < 1e14)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds((long)number);
        }

        return number is >= 1e9 and < 1e11 ? DateTimeOffset.FromUnixTimeSeconds((long)number) : null;
    }

    private static bool TryInstant(string text, ExtractionContext context, out DateTime local, out bool hasTime)
    {
        hasTime = text.Length > 10;
        var withZone = text.EndsWith('Z') || (text.Length > 19 && (text[^6] is '+' or '-' || text[^5] is '+' or '-'));
        if (withZone && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
        {
            local = TimeZoneInfo.ConvertTime(instant, context.Zone).DateTime;
            return true;
        }

        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out local);
    }
}
```

- [ ] **Step 5: Run — expect PASS.**

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/Grounding/JsonEvidenceExtractor.cs tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/JsonEvidenceExtractorTests.cs tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingTestKit.cs
git commit -m "feat(grounding): JSON evidence extractor with key-hint units and owner-zone timestamps" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task A5: Result types and the payload codec

**Files:** Create `src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingResult.cs`,
`src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingSpanCodec.cs`.

The codec tests build their input with the matcher (`GroundingTestKit.Check`), so they are written in A6 step 5; this
task only creates and builds the two files.

- [ ] **Step 1: Create the result types**

```csharp
namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>One labelled value: offsets into the delivered text, never the value itself.</summary>
/// <param name="Start">Offset in the delivered text.</param>
/// <param name="Length">Characters.</param>
/// <param name="Kind">What the value states.</param>
/// <param name="Status">Its label.</param>
/// <param name="EvidenceId">The first matching <c>ev_…</c> when grounded.</param>
public readonly record struct GroundingSpan(int Start, int Length, GroundingValueKind Kind, GroundingStatus Status, string? EvidenceId);

/// <summary>The tool-result values of one piece of evidence, in the order they were found.</summary>
/// <param name="EvidenceId">The <c>tool_result</c> event id.</param>
/// <param name="Values">Its values.</param>
public sealed record EvidenceItem(string EvidenceId, IReadOnlyList<EvidenceValue> Values);

/// <summary>The labels of one delivered text (spec §4–5): spans plus counts; content-free.</summary>
public sealed record GroundingResult
{
    /// <summary>Labelled values in text order (at most <c>maxSpans</c>).</summary>
    public required IReadOnlyList<GroundingSpan> Spans { get; init; }

    /// <summary>First 16 hex characters of the SHA-256 of the checked text.</summary>
    public required string TextSha { get; init; }

    /// <summary>Values found in the scope's tool results.</summary>
    public int Grounded { get; init; }

    /// <summary>Values stated by the owner.</summary>
    public int Owner { get; init; }

    /// <summary>Values not found.</summary>
    public int Ungrounded { get; init; }

    /// <summary>Names without a match and values left unlabelled because the evidence was incomplete.</summary>
    public int Unchecked { get; init; }

    /// <summary>Values counted but without a span (over <c>maxSpans</c>, or cut by a digest excerpt).</summary>
    public int Omitted { get; init; }

    /// <summary>Some evidence of the scope was unavailable (evicted, failed or timed out).</summary>
    public bool Partial { get; init; }

    /// <summary>Values that got a positive or negative label.</summary>
    public int Checked => this.Grounded + this.Owner + this.Ungrounded;

    /// <summary>The <see cref="TextSha"/> of <paramref name="text"/>.</summary>
    public static string ShaOf(string text) => EventHashing.Sha256Hex(text)[..16];
}
```

- [ ] **Step 2: Create the codec**

```csharp
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>
/// The <c>delivery_attempted.grounding</c> payload (spec §5): version, text hash, counts and spans of offsets, kinds,
/// statuses and evidence ids — numbers, enums and ids only.
/// </summary>
public static class GroundingSpanCodec
{
    /// <summary>Payload version.</summary>
    public const int Version = 1;

    /// <summary>The payload of <paramref name="result"/>.</summary>
    public static JsonObject Encode(GroundingResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var spans = new JsonArray();
        foreach (var span in result.Spans)
        {
            var node = new JsonObject { ["s"] = span.Start, ["l"] = span.Length, ["k"] = KindCode(span.Kind), ["st"] = StatusCode(span.Status) };
            if (span.EvidenceId is not null)
            {
                node["ev"] = span.EvidenceId;
            }

            spans.Add(node);
        }

        return new JsonObject
        {
            ["v"] = Version,
            ["textSha"] = result.TextSha,
            ["partial"] = result.Partial,
            ["counts"] = new JsonObject
            {
                ["grounded"] = result.Grounded,
                ["owner"] = result.Owner,
                ["ungrounded"] = result.Ungrounded,
                ["unchecked"] = result.Unchecked,
                ["omitted"] = result.Omitted,
            },
            ["spans"] = spans,
        };
    }

    /// <summary>Compact JSON of <paramref name="result"/>, or null.</summary>
    public static string? Serialize(GroundingResult? result) => result is null ? null : Encode(result).ToJsonString();

    /// <summary>The payload object stored in <paramref name="json"/>, or null when absent or malformed.</summary>
    public static JsonObject? Parse(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The result stored in <paramref name="json"/>, or null.</summary>
    public static GroundingResult? Deserialize(string? json) => Decode(Parse(json));

    /// <summary>The result of a payload, or null when absent, malformed or of another version.</summary>
    public static GroundingResult? Decode(JsonNode? node)
    {
        if (node is not JsonObject payload || Int(payload["v"]) != Version || Str(payload["textSha"]) is not { } textSha)
        {
            return null;
        }

        var spans = new List<GroundingSpan>();
        foreach (var item in payload["spans"] as JsonArray ?? [])
        {
            if (item is JsonObject span && KindOf(Str(span["k"])) is { } kind && StatusOf(Str(span["st"])) is { } status)
            {
                spans.Add(new GroundingSpan(Int(span["s"]), Int(span["l"]), kind, status, Str(span["ev"])));
            }
        }

        var counts = payload["counts"] as JsonObject;
        return new GroundingResult
        {
            Spans = spans,
            TextSha = textSha,
            Partial = payload["partial"]?.GetValueKind() == JsonValueKind.True,
            Grounded = Int(counts?["grounded"]),
            Owner = Int(counts?["owner"]),
            Ungrounded = Int(counts?["ungrounded"]),
            Unchecked = Int(counts?["unchecked"]),
            Omitted = Int(counts?["omitted"]),
        };
    }

    /// <summary>Wire code of a kind.</summary>
    public static string KindCode(GroundingValueKind kind) => kind switch
    {
        GroundingValueKind.Duration => "duration",
        GroundingValueKind.ClockTime => "time",
        GroundingValueKind.CalendarDate => "date",
        GroundingValueKind.Quantity => "quantity",
        GroundingValueKind.Percent => "percent",
        GroundingValueKind.Number => "number",
        _ => "name",
    };

    /// <summary>Wire code of a status.</summary>
    public static string StatusCode(GroundingStatus status) => status switch
    {
        GroundingStatus.Grounded => "g",
        GroundingStatus.Owner => "o",
        GroundingStatus.Ungrounded => "u",
        _ => "x",
    };

    private static GroundingValueKind? KindOf(string? code) => code switch
    {
        "duration" => GroundingValueKind.Duration,
        "time" => GroundingValueKind.ClockTime,
        "date" => GroundingValueKind.CalendarDate,
        "quantity" => GroundingValueKind.Quantity,
        "percent" => GroundingValueKind.Percent,
        "number" => GroundingValueKind.Number,
        "name" => GroundingValueKind.Name,
        _ => null,
    };

    private static GroundingStatus? StatusOf(string? code) => code switch
    {
        "g" => GroundingStatus.Grounded,
        "o" => GroundingStatus.Owner,
        "u" => GroundingStatus.Ungrounded,
        "x" => GroundingStatus.Unchecked,
        _ => null,
    };

    private static int Int(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;

    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
```

- [ ] **Step 3: Build** (`dotnet build src\Cortex.Contained.Agent.Host --nologo -v q`) — expect 0 warnings.

- [ ] **Step 4: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingResult.cs src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingSpanCodec.cs
git commit -m "feat(grounding): grounding result and content-free payload codec" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task A6: Matching (`GroundingMatcher`) + codec tests

**Files:** Create `src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingMatcher.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingMatcherTests.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingSpanCodecTests.cs`; replace the test kit with its
final form.

- [ ] **Step 1: Replace `GroundingTestKit.cs` with its final form**

```csharp
using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

/// <summary>Shared fixtures: Sunday 29 November 2026, 13:00 in Paris (UTC+1).</summary>
internal static class GroundingTestKit
{
    public static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    public static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    public static ExtractionContext Context => new(Paris, Now);

    public static double Day(int year, int month, int day) => new DateOnly(year, month, day).DayNumber;

    public static ExtractedValue Single(string text)
    {
        var values = ValueExtractor.Extract(text, Context).Values;
        return Assert.Single(values);
    }

    public static IReadOnlyList<EvidenceValue> Evidence(string body) =>
        JsonEvidenceExtractor.Extract(body, Context, maxValues: 500, maxChars: 1_048_576);

    public static GroundingResult Check(string text, IReadOnlyList<EvidenceValue>? owner = null, bool partial = false, int maxSpans = 40, IReadOnlyList<(string Id, string Body)>? evidence = null) =>
        GroundingMatcher.Match(
            text,
            ValueExtractor.Extract(text, Context).Values,
            owner ?? [],
            [.. (evidence ?? []).Select(e => new EvidenceItem(e.Id, Evidence(e.Body)))],
            maxSpans,
            partial);
}
```

- [ ] **Step 2: Write the failing matcher tests** (canonical case; `7h47m`/`7.8 h` ↔ 467 min; `7.9 h` not; hedges;
`7 h` vs `7`; `11:10 pm` ↔ UTC ISO in Paris; `yesterday`; owner; names; partial; `maxSpans`; perf guard)

```csharp
using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class GroundingMatcherTests
{
    private const string Fitbit = """{"sleep":[{"dateOfSleep":"2026-11-29","startTime":"2026-11-29T23:10:00.000","minutesAsleep":467,"timeInBed":503}]}""";

    [Theory]
    [InlineData("You slept 7h47m", Fitbit, GroundingStatus.Grounded)]
    [InlineData("Du sov 7 t 47 min", Fitbit, GroundingStatus.Grounded)]
    [InlineData("You slept 7.8 hours", Fitbit, GroundingStatus.Grounded)]
    [InlineData("You slept 7.9 hours", Fitbit, GroundingStatus.Ungrounded)]
    [InlineData("You slept about 7.5 hours", Fitbit, GroundingStatus.Grounded)]
    [InlineData("You slept 7.5 hours", Fitbit, GroundingStatus.Ungrounded)]
    [InlineData("in bed 503 min", Fitbit, GroundingStatus.Grounded)]
    [InlineData("You fell asleep at 23:10", Fitbit, GroundingStatus.Grounded)]
    [InlineData("You fell asleep at 11:10 pm", """{"startTime":"2026-11-29T22:10:00Z"}""", GroundingStatus.Grounded)]
    [InlineData("faldt i søvn omkring kl. 23", Fitbit, GroundingStatus.Grounded)]
    [InlineData("faldt i søvn kl. 23", Fitbit, GroundingStatus.Ungrounded)]
    [InlineData("sleep score 92%", Fitbit, GroundingStatus.Ungrounded)]
    [InlineData("sleep score 92%", """{"score":92}""", GroundingStatus.Grounded)]
    [InlineData("You slept 7 h", """{"value":7}""", GroundingStatus.Ungrounded)]
    [InlineData("You slept 7 h", """{"value":420}""", GroundingStatus.Grounded)]
    [InlineData("8 432 steps", """{"summary":{"steps":8432}}""", GroundingStatus.Grounded)]
    [InlineData("1,234 people", """{"count":1234}""", GroundingStatus.Grounded)]
    [InlineData("i går", Fitbit, GroundingStatus.Ungrounded)]
    [InlineData("i dag", Fitbit, GroundingStatus.Grounded)]
    public void Match_SingleValue_IsLabelledAgainstEvidence(string text, string evidence, GroundingStatus expected)
    {
        var result = GroundingTestKit.Check(text, evidence: [("ev_1", evidence)]);

        Assert.Equal(expected, Assert.Single(result.Spans).Status);
    }

    [Fact]
    public void Match_YesterdayResolvedAtSendTime_MatchesYesterdaysDate()
    {
        var result = GroundingTestKit.Check("yesterday", evidence: [("ev_1", """{"dateOfSleep":"2026-11-28"}""")]);

        Assert.Equal(GroundingStatus.Grounded, Assert.Single(result.Spans).Status);
    }

    [Fact]
    public void Match_CanonicalCase_TwoGroundedOneNotFound()
    {
        const string text = "You slept 7h47m and fell asleep at 23:10, sleep score 92%";

        var result = GroundingTestKit.Check(text, evidence: [("ev_fitbit", Fitbit)]);

        Assert.Equal([GroundingStatus.Grounded, GroundingStatus.Grounded, GroundingStatus.Ungrounded], result.Spans.Select(s => s.Status));
        Assert.Equal(["ev_fitbit", "ev_fitbit", null], result.Spans.Select(s => s.EvidenceId));
        Assert.Equal((2, 0, 1, 0), (result.Grounded, result.Owner, result.Ungrounded, result.Unchecked));
        Assert.Equal(GroundingResult.ShaOf(text), result.TextSha);
    }

    [Fact]
    public void Match_OwnerStatedValue_IsOwnerBeforeEvidence()
    {
        var owner = ValueExtractor.Extract("Wake me at 07:00", GroundingTestKit.Context).Values.Select(EvidenceValue.From).ToList();

        var result = GroundingTestKit.Check("Alarm set for 07:00", owner, evidence: [("ev_1", """{"alarm":"07:00"}""")]);

        var span = Assert.Single(result.Spans);
        Assert.Equal(GroundingStatus.Owner, span.Status);
        Assert.Null(span.EvidenceId);
    }

    [Fact]
    public void Match_NewestEvidenceWins()
    {
        var result = GroundingTestKit.Check("467 min", evidence: [("ev_new", """{"minutes":467}"""), ("ev_old", """{"minutes":467}""")]);

        Assert.Equal("ev_new", Assert.Single(result.Spans).EvidenceId);
    }

    [Theory]
    [InlineData("""{"line":"Blue Line 2"}""", GroundingStatus.Grounded)]
    [InlineData("""{"line":"Red Line"}""", GroundingStatus.Unchecked)]
    public void Match_Names_AreGroundedOrUnchecked(string evidence, GroundingStatus expected)
    {
        var result = GroundingTestKit.Check("Take \"Blue Line\"", evidence: [("ev_1", evidence)]);

        Assert.Equal(expected, Assert.Single(result.Spans).Status);
    }

    [Fact]
    public void Match_Partial_LeavesUnmatchedValuesUnchecked()
    {
        var result = GroundingTestKit.Check("sleep score 92%", partial: true, evidence: [("ev_1", Fitbit)]);

        Assert.Equal(GroundingStatus.Unchecked, Assert.Single(result.Spans).Status);
        Assert.True(result.Partial);
        Assert.Equal(0, result.Ungrounded);
    }

    [Fact]
    public void Match_MoreValuesThanMaxSpans_CountsTheRestAsOmitted()
    {
        var result = GroundingTestKit.Check("10%, 20%, 30%", maxSpans: 2);

        Assert.Equal(2, result.Spans.Count);
        Assert.Equal(1, result.Omitted);
        Assert.Equal(3, result.Ungrounded);
    }

    [Fact]
    public void Match_LargeMessageAgainstFullRun_IsFast()
    {
        var text = string.Concat(Enumerable.Repeat("Slept 7h47m at 23:10, 92% score, 8 432 steps. ", 220));
        var evidence = Enumerable.Range(0, 20)
            .Select(i => new EvidenceItem($"ev_{i}", [.. Enumerable.Range(0, 100).Select(j => new EvidenceValue(GroundingValueKind.Number, (i * 100) + j))]))
            .ToList();
        var values = ValueExtractor.Extract(text, GroundingTestKit.Context).Values;
        GroundingMatcher.Match(text, values, [], evidence, 40, partial: false);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var extracted = ValueExtractor.Extract(text, GroundingTestKit.Context).Values;
        GroundingMatcher.Match(text, extracted, [], evidence, 40, partial: false);
        watch.Stop();

        Assert.True(text.Length >= 10_000);
        Assert.True(watch.ElapsedMilliseconds < 50, $"{watch.ElapsedMilliseconds} ms");
    }
}
```

- [ ] **Step 3: Run — expect a compile error.** Filter: `Events.Grounding.GroundingMatcherTests`.

- [ ] **Step 4: Implement**

```csharp
namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>
/// Labels the values of a delivered text against owner-stated values and tool-result evidence (spec §4). Pure.
/// Owner values are checked first, then evidence newest first; names are only ever grounded or unchecked; with
/// incomplete evidence (<c>partial</c>) an unmatched value is unchecked, never ungrounded. Evidence is indexed once
/// per call (sorted per kind), so a check is O(values × log evidence).
/// </summary>
public static class GroundingMatcher
{
    /// <summary>Default spans kept per result.</summary>
    public const int DefaultMaxSpans = 40;

    /// <summary>Hedged clock times match within this many minutes.</summary>
    internal const double HedgedClockMinutes = 15;

    /// <summary>A unit-less evidence number must be at least this to match a unit-bearing message value.</summary>
    internal const double MinUnitlessMatch = 10;

    private const double Epsilon = 1e-9;

    private const string AmbiguousHour = "12h";

    private static readonly GroundingValueKind[] NumericKinds =
        [GroundingValueKind.Number, GroundingValueKind.Quantity, GroundingValueKind.Percent, GroundingValueKind.Duration];

    /// <summary>Labels <paramref name="values"/> (extracted from <paramref name="text"/>).</summary>
    /// <param name="text">The checked text (hashed into <see cref="GroundingResult.TextSha"/>).</param>
    /// <param name="values">Its values in text order.</param>
    /// <param name="owner">Values the owner stated.</param>
    /// <param name="evidence">Tool-result evidence, newest first.</param>
    /// <param name="maxSpans">Spans kept; further values are counted as omitted.</param>
    /// <param name="partial">Some evidence of the scope was unavailable.</param>
    public static GroundingResult Match(string text, IReadOnlyList<ExtractedValue> values, IReadOnlyList<EvidenceValue> owner, IReadOnlyList<EvidenceItem> evidence, int maxSpans, bool partial)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(evidence);
        var index = new EvidenceIndex(evidence);
        var spans = new List<GroundingSpan>(Math.Min(values.Count, maxSpans));
        int grounded = 0, ownerCount = 0, ungrounded = 0, uncheckedCount = 0, omitted = 0;
        foreach (var value in values)
        {
            var (status, evidenceId) = Label(value, owner, index, partial);
            switch (status)
            {
                case GroundingStatus.Grounded:
                    grounded++;
                    break;
                case GroundingStatus.Owner:
                    ownerCount++;
                    break;
                case GroundingStatus.Ungrounded:
                    ungrounded++;
                    break;
                default:
                    uncheckedCount++;
                    break;
            }

            if (spans.Count < maxSpans)
            {
                spans.Add(new GroundingSpan(value.Start, value.Length, value.Kind, status, evidenceId));
            }
            else
            {
                omitted++;
            }
        }

        return new GroundingResult
        {
            Spans = spans,
            TextSha = GroundingResult.ShaOf(text),
            Grounded = grounded,
            Owner = ownerCount,
            Ungrounded = ungrounded,
            Unchecked = uncheckedCount,
            Omitted = omitted,
            Partial = partial,
        };
    }

    /// <summary>True when evidence value <paramref name="candidate"/> backs message value <paramref name="value"/>.</summary>
    public static bool Matches(ExtractedValue value, EvidenceValue candidate)
    {
        var tolerance = Tolerance(value);
        switch (value.Kind)
        {
            case GroundingValueKind.Name:
                return candidate.Kind == GroundingValueKind.Name && candidate.Text is { } haystack && value.Text is { } needle && ContainsToken(haystack, needle);
            case GroundingValueKind.CalendarDate:
                return candidate.Kind == GroundingValueKind.CalendarDate && Math.Abs(candidate.Value - value.Value) <= tolerance;
            case GroundingValueKind.ClockTime:
                return candidate.Kind == GroundingValueKind.ClockTime
                    && (Math.Abs(candidate.Value - value.Value) <= tolerance
                        || (value.Unit == AmbiguousHour && Math.Abs(candidate.Value - (value.Value + 720)) <= tolerance));
            case GroundingValueKind.Number:
                return Array.IndexOf(NumericKinds, candidate.Kind) >= 0 && Math.Abs(candidate.Value - value.Value) <= tolerance;
            default:
                if (candidate.Kind == value.Kind && string.Equals(candidate.Unit, value.Unit, StringComparison.Ordinal))
                {
                    return Math.Abs(candidate.Value - value.Value) <= tolerance;
                }

                // A unit-less number matches when it is the message value expressed in one of the dimension's common units.
                if (candidate.Kind != GroundingValueKind.Number || candidate.Value < MinUnitlessMatch)
                {
                    return false;
                }

                var factors = UnitTable.CommonFactors(value.Kind, value.Unit);
                for (var i = 0; i < factors.Count; i++)
                {
                    if (Math.Abs((candidate.Value * factors[i]) - value.Value) <= tolerance)
                    {
                        return true;
                    }
                }

                return false;
        }
    }

    /// <summary>
    /// How far a match may be from <paramref name="value"/>: half the displayed precision; hedged values also allow
    /// 5 % relative, hedged clock times 15 minutes; dates are exact.
    /// </summary>
    internal static double Tolerance(ExtractedValue value)
    {
        if (value.Kind == GroundingValueKind.CalendarDate)
        {
            return Epsilon;
        }

        if (value.Kind == GroundingValueKind.ClockTime)
        {
            return (value.Hedged ? HedgedClockMinutes : 0) + Epsilon;
        }

        var half = value.Precision / 2;
        return (value.Hedged ? Math.Max(half, Math.Abs(value.Value) * 0.05) : half) + Epsilon;
    }

    private static (GroundingStatus Status, string? EvidenceId) Label(ExtractedValue value, IReadOnlyList<EvidenceValue> owner, EvidenceIndex index, bool partial)
    {
        if (value.Kind != GroundingValueKind.Name)
        {
            for (var i = 0; i < owner.Count; i++)
            {
                if (Matches(value, owner[i]))
                {
                    return (GroundingStatus.Owner, null);
                }
            }
        }

        var item = index.Find(value);
        if (item >= 0)
        {
            return (GroundingStatus.Grounded, index.IdOf(item));
        }

        return value.Kind == GroundingValueKind.Name || partial ? (GroundingStatus.Unchecked, null) : (GroundingStatus.Ungrounded, null);
    }

    private static bool ContainsToken(string haystack, string needle)
    {
        var index = haystack.IndexOf(needle, StringComparison.Ordinal);
        while (index >= 0)
        {
            var before = index == 0 || !char.IsLetterOrDigit(haystack[index - 1]);
            var end = index + needle.Length;
            var after = end == haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (before && after)
            {
                return true;
            }

            index = haystack.IndexOf(needle, index + 1, StringComparison.Ordinal);
        }

        return false;
    }

    /// <summary>Evidence values sorted by value per kind; an entry remembers its item (0 = newest).</summary>
    private sealed class EvidenceIndex
    {
        private readonly IReadOnlyList<EvidenceItem> items;
        private readonly Dictionary<GroundingValueKind, Entry[]> buckets;

        public EvidenceIndex(IReadOnlyList<EvidenceItem> items)
        {
            this.items = items;
            var lists = new Dictionary<GroundingValueKind, List<Entry>>();
            for (var i = 0; i < items.Count; i++)
            {
                foreach (var value in items[i].Values)
                {
                    if (!lists.TryGetValue(value.Kind, out var list))
                    {
                        list = [];
                        lists[value.Kind] = list;
                    }

                    list.Add(new Entry(value.Value, i, value.Unit, value.Text));
                }
            }

            this.buckets = lists.ToDictionary(pair => pair.Key, pair => pair.Value.OrderBy(e => e.Value).ThenBy(e => e.Item).ToArray());
        }

        public string IdOf(int item) => this.items[item].EvidenceId;

        /// <summary>The newest item that backs <paramref name="value"/>, or -1 (same rules as <see cref="Matches"/>).</summary>
        public int Find(ExtractedValue value)
        {
            var tolerance = Tolerance(value);
            var lo = value.Value - tolerance;
            var hi = value.Value + tolerance;
            switch (value.Kind)
            {
                case GroundingValueKind.Name:
                    return this.FindName(value.Text);
                case GroundingValueKind.CalendarDate:
                    return this.Range(GroundingValueKind.CalendarDate, lo, hi, unit: null, anyUnit: true);
                case GroundingValueKind.ClockTime:
                    return value.Unit == AmbiguousHour
                        ? Newest(this.Range(GroundingValueKind.ClockTime, lo, hi, null, true), this.Range(GroundingValueKind.ClockTime, lo + 720, hi + 720, null, true))
                        : this.Range(GroundingValueKind.ClockTime, lo, hi, null, true);
                case GroundingValueKind.Number:
                    var best = -1;
                    foreach (var kind in NumericKinds)
                    {
                        best = Newest(best, this.Range(kind, lo, hi, null, true));
                    }

                    return best;
                default:
                    var found = this.Range(value.Kind, lo, hi, value.Unit, anyUnit: false);
                    var factors = UnitTable.CommonFactors(value.Kind, value.Unit);
                    for (var i = 0; i < factors.Count; i++)
                    {
                        found = Newest(found, this.Range(GroundingValueKind.Number, Math.Max(MinUnitlessMatch, lo / factors[i]), hi / factors[i], null, true));
                    }

                    return found;
            }
        }

        private static int Newest(int a, int b) => a < 0 ? b : b < 0 ? a : Math.Min(a, b);

        private int Range(GroundingValueKind kind, double lo, double hi, string? unit, bool anyUnit)
        {
            if (lo > hi || !this.buckets.TryGetValue(kind, out var entries))
            {
                return -1;
            }

            int left = 0, right = entries.Length;
            while (left < right)
            {
                var mid = (left + right) / 2;
                if (entries[mid].Value < lo)
                {
                    left = mid + 1;
                }
                else
                {
                    right = mid;
                }
            }

            var best = -1;
            for (var i = left; i < entries.Length && entries[i].Value <= hi; i++)
            {
                if ((anyUnit || string.Equals(entries[i].Unit, unit, StringComparison.Ordinal)) && (best < 0 || entries[i].Item < best))
                {
                    best = entries[i].Item;
                }
            }

            return best;
        }

        private int FindName(string? needle)
        {
            if (needle is null || !this.buckets.TryGetValue(GroundingValueKind.Name, out var entries))
            {
                return -1;
            }

            var best = -1;
            foreach (var entry in entries)
            {
                if (entry.Text is { } haystack && (best < 0 || entry.Item < best) && ContainsToken(haystack, needle))
                {
                    best = entry.Item;
                }
            }

            return best;
        }

        private readonly record struct Entry(double Value, int Item, string? Unit, string? Text);
    }
}
```

- [ ] **Step 5: Write the codec tests**

```csharp
using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class GroundingSpanCodecTests
{
    private const string Text = "You slept 7h47m and fell asleep at 23:10, sleep score 92%";

    private static GroundingResult Canonical() =>
        GroundingTestKit.Check(Text, evidence: [("ev_fitbit", """{"startTime":"2026-11-29T23:10:00.000","minutesAsleep":467}""")]);

    [Fact]
    public void EncodeDecode_RoundTrips()
    {
        var result = Canonical();

        var decoded = GroundingSpanCodec.Decode(JsonNode.Parse(GroundingSpanCodec.Encode(result).ToJsonString()));

        Assert.NotNull(decoded);
        Assert.Equal(result.Spans, decoded.Spans);
        Assert.Equal((result.TextSha, result.Grounded, result.Ungrounded, result.Partial), (decoded.TextSha, decoded.Grounded, decoded.Ungrounded, decoded.Partial));
    }

    [Fact]
    public void Encode_IsContentFree()
    {
        var json = GroundingSpanCodec.Encode(Canonical()).ToJsonString();

        Assert.DoesNotContain("7h47m", json, StringComparison.Ordinal);
        Assert.DoesNotContain("23:10", json, StringComparison.Ordinal);
        Assert.DoesNotContain("92", json, StringComparison.Ordinal);
        Assert.Contains("\"k\":\"duration\"", json, StringComparison.Ordinal);
        Assert.Contains("\"st\":\"u\"", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"v":2,"textSha":"abc","spans":[]}""")]
    [InlineData("""{"v":1,"spans":[]}""")]
    [InlineData("not json")]
    public void Deserialize_AbsentOrForeign_IsNull(string? json)
    {
        Assert.Null(GroundingSpanCodec.Deserialize(json));
    }

    [Fact]
    public void Decode_UnknownSpanCodes_AreSkipped()
    {
        var decoded = GroundingSpanCodec.Decode(JsonNode.Parse("""{"v":1,"textSha":"abc","spans":[{"s":0,"l":2,"k":"color","st":"g"},{"s":3,"l":2,"k":"number","st":"g","ev":"ev_1"}]}"""));

        Assert.Equal([new GroundingSpan(3, 2, GroundingValueKind.Number, GroundingStatus.Grounded, "ev_1")], decoded!.Spans);
    }
}
```

- [ ] **Step 6: Run both classes — expect PASS:**
`--filter "FullyQualifiedName~Events.Grounding.GroundingMatcherTests|FullyQualifiedName~Events.Grounding.GroundingSpanCodecTests"`.

- [ ] **Step 7: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingMatcher.cs tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingMatcherTests.cs tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingSpanCodecTests.cs tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingTestKit.cs
git commit -m "feat(grounding): deterministic matcher with precision tolerances and a sorted evidence index" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task A7: Rendering (`GroundingRenderer`)

**Files:** Create `src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingRenderer.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingRendererTests.cs`.

- [ ] **Step 1: Write the failing tests** (mixed, all grounded, none, text changed, partial, `+N more`, sanitising,
tool note, tail fragment, `event_get` line with the message gone, reply line)

```csharp
using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class GroundingRendererTests
{
    private const string Fitbit = """{"startTime":"2026-11-29T23:10:00.000","minutesAsleep":467,"restingHeartRate":58}""";

    private static (GroundingResult Result, string Text) Checked(string text, string evidence = Fitbit, IReadOnlyList<EvidenceValue>? owner = null, bool partial = false, int maxSpans = 40) =>
        (GroundingTestKit.Check(text, owner, partial, maxSpans, [("ev_fit", evidence)]), text);

    [Fact]
    public void ReportLine_Mixed_ListsGroundedOwnerAndNotFound()
    {
        var owner = ValueExtractor.Extract("wake me at 07:00", GroundingTestKit.Context).Values.Select(EvidenceValue.From).ToList();
        var (result, text) = Checked("You slept 7h47m, asleep 23:10, 58 bpm; alarm 07:00; score 92%", owner: owner);

        var line = GroundingRenderer.ReportLine(GroundingRenderer.Resolve(result, text));

        Assert.Equal(
            "Grounding (checked by the system against that run's tool results): grounded: \"7h47m\" (ev_fit), \"23:10\" (ev_fit), \"58 bpm\" (ev_fit)"
            + " · from the owner's request: \"07:00\" · not found in that run's data: \"92%\" (unverified, not necessarily wrong).",
            line);
    }

    [Fact]
    public void ReportLine_AllGrounded_SaysSo()
    {
        var (result, text) = Checked("You slept 7h47m, asleep 23:10, 58 bpm");

        Assert.Equal("Grounding: all 3 concrete values were found in that run's data.", GroundingRenderer.ReportLine(GroundingRenderer.Resolve(result, text)));
    }

    [Fact]
    public void ReportLine_NoValues_IsNull()
    {
        var (result, text) = Checked("Good morning!");

        Assert.Null(GroundingRenderer.ReportLine(GroundingRenderer.Resolve(result, text)));
    }

    [Fact]
    public void ReportLine_TextChanged_SaysUnavailable()
    {
        var (result, _) = Checked("You slept 7h47m");

        Assert.Equal("Grounding: unavailable (text changed).", GroundingRenderer.ReportLine(GroundingRenderer.Resolve(result, "You slept 7h4")));
    }

    [Fact]
    public void ReportLine_Partial_SaysIncompleteAndNeverNotFound()
    {
        var (result, text) = Checked("You slept 7h47m, score 92%", partial: true);

        var line = GroundingRenderer.ReportLine(GroundingRenderer.Resolve(result, text));

        Assert.Contains("incomplete", line, StringComparison.Ordinal);
        Assert.DoesNotContain("not found", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportLine_ManyValues_ListsTwelveThenMore()
    {
        var text = string.Join(", ", Enumerable.Range(10, 15).Select(i => i + "%"));
        var (result, _) = Checked(text);

        var line = GroundingRenderer.ReportLine(GroundingRenderer.Resolve(result, text))!;

        Assert.EndsWith("(unverified, not necessarily wrong) (+3 more).", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportLine_HostileValue_IsSanitisedAndCapped()
    {
        var text = "Take \"Line ## `rm -rf` <b>now</b> please ok\"";
        var result = new GroundingResult
        {
            Spans = [new GroundingSpan(6, 38, GroundingValueKind.Name, GroundingStatus.Grounded, "ev_1")],
            TextSha = GroundingResult.ShaOf(text),
            Grounded = 1,
            Ungrounded = 1,
        };

        var line = GroundingRenderer.ReportLine(GroundingRenderer.Resolve(result, text))!;

        Assert.DoesNotContain("##", line, StringComparison.Ordinal);
        Assert.DoesNotContain("`", line, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", line, StringComparison.Ordinal);
        Assert.Contains("…\" (ev_1)", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ToolResultNote_CountsAndQuotesNotFound()
    {
        var (result, text) = Checked("You slept 7h47m, asleep 23:10, 58 bpm, score 92%");

        Assert.Equal(
            "Grounding: 3 found in this run's data; not found: \"92%\" (unverified — check before repeating).",
            GroundingRenderer.ToolResultNote(result, text));
    }

    [Fact]
    public void ToolResultNote_NoValues_IsNull()
    {
        var (result, text) = Checked("Good morning!");

        Assert.Null(GroundingRenderer.ToolResultNote(result, text));
    }

    [Theory]
    [InlineData(3, 0, 1, false, "grounded 3/4")]
    [InlineData(2, 1, 1, false, "grounded 3/4")]
    [InlineData(0, 0, 0, false, null)]
    [InlineData(1, 0, 0, true, "grounding incomplete")]
    public void TailFragment_Formats(int grounded, int owner, int ungrounded, bool partial, string? expected)
    {
        Assert.Equal(expected, GroundingRenderer.TailFragment(grounded, owner, ungrounded, partial));
    }

    [Fact]
    public void EventLine_MessageGone_ShowsCountsOnly()
    {
        var (result, _) = Checked("You slept 7h47m, score 92%");

        Assert.Equal(
            "grounding: 1 grounded, 0 from the owner, 1 not found — the delivered message is no longer stored, so the values cannot be shown",
            GroundingRenderer.EventLine(GroundingRenderer.Resolve(result, text: null)));
    }

    [Fact]
    public void ReplyTailLine_OnlyWhenSomethingWasNotFound()
    {
        var (bad, badText) = Checked("score 92%");
        var (good, goodText) = Checked("You slept 7h47m");

        Assert.Equal("your last reply: 1 value not found in evidence (\"92%\")", GroundingRenderer.ReplyTailLine(GroundingRenderer.Resolve(bad, badText)));
        Assert.Null(GroundingRenderer.ReplyTailLine(GroundingRenderer.Resolve(good, goodText)));
    }
}
```

- [ ] **Step 2: Run — expect a compile error.** Filter: `Events.Grounding.GroundingRendererTests`.

- [ ] **Step 3: Implement**

```csharp
using System.Globalization;
using System.Text;
using Cortex.Contained.Agent.Host.Agent.Context;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>One value as shown to the model.</summary>
/// <param name="Text">The value as written in the delivered text (sanitised, at most 24 characters).</param>
/// <param name="EvidenceId">The matching evidence, when grounded.</param>
public sealed record LabelledValue(string Text, string? EvidenceId);

/// <summary>A <see cref="GroundingResult"/> resolved against the delivered text.</summary>
/// <param name="Result">The stored labels.</param>
/// <param name="TextAvailable">The delivered text is still stored.</param>
/// <param name="TextChanged">The stored text no longer hashes to <see cref="GroundingResult.TextSha"/>.</param>
/// <param name="Grounded">Grounded values with their evidence.</param>
/// <param name="Owner">Owner-stated values.</param>
/// <param name="NotFound">Ungrounded values.</param>
public sealed record ResolvedGrounding(
    GroundingResult Result,
    bool TextAvailable,
    bool TextChanged,
    IReadOnlyList<LabelledValue> Grounded,
    IReadOnlyList<LabelledValue> Owner,
    IReadOnlyList<LabelledValue> NotFound);

/// <summary>
/// Renders grounding labels (spec §6) for delivery reports, the sender's tool result, the state tail and
/// <c>event_get</c>. Value text comes from the delivered message (never from the payload), goes through
/// <see cref="PromptText.Sanitize"/> and is capped. "Not found" always reads as unverified, never as false.
/// </summary>
public static class GroundingRenderer
{
    /// <summary>Static system-prompt note (cache-stable).</summary>
    public const string SystemPromptNote =
        "\n\n## Grounding labels\n"
        + "Delivery reports label each concrete value: grounded (found in that run's data), from the owner, or not found "
        + "(unverified — maybe computed or recalled, not necessarily wrong). Before repeating a not-found value as fact, "
        + "check it with event_get; never retract a grounded value without contradicting evidence.";

    /// <summary>Characters of one shown value.</summary>
    internal const int MaxValueChars = 24;

    /// <summary>Values listed in one line before <c>(+N more)</c>.</summary>
    internal const int MaxListed = 12;

    /// <summary>Resolves <paramref name="result"/> against <paramref name="text"/> (null when the message is gone).</summary>
    public static ResolvedGrounding Resolve(GroundingResult result, string? text)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (text is null)
        {
            return new ResolvedGrounding(result, TextAvailable: false, TextChanged: false, [], [], []);
        }

        if (!string.Equals(GroundingResult.ShaOf(text), result.TextSha, StringComparison.Ordinal))
        {
            return new ResolvedGrounding(result, TextAvailable: true, TextChanged: true, [], [], []);
        }

        var grounded = new List<LabelledValue>();
        var owner = new List<LabelledValue>();
        var notFound = new List<LabelledValue>();
        foreach (var span in result.Spans)
        {
            if (span.Start < 0 || span.Length <= 0 || span.Start + span.Length > text.Length)
            {
                continue;
            }

            var value = new LabelledValue(Shorten(text.Substring(span.Start, span.Length)), span.EvidenceId);
            switch (span.Status)
            {
                case GroundingStatus.Grounded:
                    grounded.Add(value);
                    break;
                case GroundingStatus.Owner:
                    owner.Add(value);
                    break;
                case GroundingStatus.Ungrounded:
                    notFound.Add(value);
                    break;
            }
        }

        return new ResolvedGrounding(result, TextAvailable: true, TextChanged: false, grounded, owner, notFound);
    }

    /// <summary>The delivery-report line, or null when there is nothing to say (no values, or no text).</summary>
    public static string? ReportLine(ResolvedGrounding grounding)
    {
        ArgumentNullException.ThrowIfNull(grounding);
        var result = grounding.Result;
        if (!grounding.TextAvailable)
        {
            return null;
        }

        if (grounding.TextChanged)
        {
            return "Grounding: unavailable (text changed).";
        }

        if (result.Checked == 0)
        {
            return result.Partial ? "Grounding: incomplete (that run's data is no longer cached)." : null;
        }

        if (result.Ungrounded == 0 && !result.Partial)
        {
            var source = result.Owner > 0 ? "in that run's data or the owner's request" : "in that run's data";
            return result.Checked == 1
                ? $"Grounding: the one concrete value was found {source}."
                : string.Create(CultureInfo.InvariantCulture, $"Grounding: all {result.Checked} concrete values were found {source}.");
        }

        var parts = new List<string>();
        var budget = MaxListed;
        if (grounding.Grounded.Count > 0)
        {
            parts.Add("grounded: " + List(grounding.Grounded, withEvidence: true, ref budget));
        }

        if (grounding.Owner.Count > 0)
        {
            parts.Add("from the owner's request: " + List(grounding.Owner, withEvidence: false, ref budget));
        }

        if (grounding.NotFound.Count > 0)
        {
            parts.Add("not found in that run's data: " + List(grounding.NotFound, withEvidence: false, ref budget) + " (unverified, not necessarily wrong)");
        }

        var line = new StringBuilder("Grounding (checked by the system against that run's tool results): ");
        line.AppendJoin(" · ", parts);
        var hidden = result.Omitted + Math.Max(0, grounding.Grounded.Count + grounding.Owner.Count + grounding.NotFound.Count - MaxListed);
        if (hidden > 0)
        {
            line.Append(CultureInfo.InvariantCulture, $" (+{hidden} more)");
        }

        if (result.Partial)
        {
            line.Append(" · incomplete: some of that run's data is no longer cached");
        }

        return line.Append('.').ToString();
    }

    /// <summary>The <c>event_get</c> line for a delivery event.</summary>
    public static string EventLine(ResolvedGrounding grounding)
    {
        ArgumentNullException.ThrowIfNull(grounding);
        if (!grounding.TextAvailable)
        {
            var result = grounding.Result;
            return string.Create(
                CultureInfo.InvariantCulture,
                $"grounding: {result.Grounded} grounded, {result.Owner} from the owner, {result.Ungrounded} not found — the delivered message is no longer stored, so the values cannot be shown");
        }

        return ReportLine(grounding) is { } line ? "grounding: " + line["Grounding".Length..].TrimStart(':', ' ') : "grounding: no concrete values";
    }

    /// <summary>The suffix of the sender's tool result, or null when no value was checked.</summary>
    public static string? ToolResultNote(GroundingResult? result, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (result is null || result.Checked == 0)
        {
            return null;
        }

        var resolved = Resolve(result, text);
        var found = new List<string>();
        if (result.Grounded > 0)
        {
            found.Add(string.Create(CultureInfo.InvariantCulture, $"{result.Grounded} found in this run's data"));
        }

        if (result.Owner > 0)
        {
            found.Add(string.Create(CultureInfo.InvariantCulture, $"{result.Owner} from the owner's request"));
        }

        var note = new StringBuilder("Grounding: ");
        note.AppendJoin("; ", found);
        if (resolved.NotFound.Count > 0)
        {
            var budget = MaxListed;
            note.Append(found.Count > 0 ? "; " : string.Empty)
                .Append("not found: ")
                .Append(List(resolved.NotFound, withEvidence: false, ref budget))
                .Append(" (unverified — check before repeating)");
        }

        if (result.Partial)
        {
            note.Append(" (incomplete)");
        }

        return note.Append('.').ToString();
    }

    /// <summary>The state-tail fragment of a delivery: <c>grounded 3/4</c>, <c>grounding incomplete</c>, or null.</summary>
    public static string? TailFragment(int grounded, int owner, int ungrounded, bool partial)
    {
        if (partial)
        {
            return "grounding incomplete";
        }

        var total = grounded + owner + ungrounded;
        return total == 0 ? null : string.Create(CultureInfo.InvariantCulture, $"grounded {grounded + owner}/{total}");
    }

    /// <summary>The state-tail line about the last reply, or null when every value was found.</summary>
    public static string? ReplyTailLine(ResolvedGrounding grounding)
    {
        ArgumentNullException.ThrowIfNull(grounding);
        if (grounding.NotFound.Count == 0)
        {
            return null;
        }

        var budget = 3;
        var noun = grounding.NotFound.Count == 1 ? "value" : "values";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"your last reply: {grounding.NotFound.Count} {noun} not found in evidence ({List(grounding.NotFound, withEvidence: false, ref budget)})");
    }

    private static string List(IReadOnlyList<LabelledValue> values, bool withEvidence, ref int budget)
    {
        var shown = values.Take(Math.Max(0, budget)).Select(v => withEvidence && v.EvidenceId is not null ? $"\"{v.Text}\" ({v.EvidenceId})" : $"\"{v.Text}\"").ToList();
        budget -= shown.Count;
        return shown.Count == 0 ? "…" : string.Join(", ", shown);
    }

    private static string Shorten(string value)
    {
        var clean = PromptText.Sanitize(value);
        return clean.Length <= MaxValueChars ? clean : string.Concat(clean.AsSpan(0, MaxValueChars - 1), "…");
    }
}
```

- [ ] **Step 4: Run — expect PASS.**

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingRenderer.cs tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingRendererTests.cs
git commit -m "feat(grounding): label rendering for reports, tool results, state tail and event_get" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task A8: Digest re-basing (`GroundingRebase`)

**Files:** Create `src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingRebase.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingRebaseTests.cs`.

- [ ] **Step 1: Write the failing tests**

```csharp
using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class GroundingRebaseTests
{
    [Fact]
    public void Flatten_MatchesSplitJoinAndMapsEveryCharacter()
    {
        const string text = "  Rain\n from   07:00, 6°C. ";

        var flat = GroundingRebase.Flatten(text, 400);

        Assert.Equal(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), flat.Text);
        Assert.Equal('0', flat.Text[flat.Map[text.IndexOf("07:00", StringComparison.Ordinal)]]);
    }

    [Fact]
    public void Flatten_Cut_EndsWithEllipsisAndKeepsLength()
    {
        var flat = GroundingRebase.Flatten("abcdefghijklmnop", 10);

        Assert.Equal("abcdefghi…", flat.Text);
        Assert.Equal(9, flat.KeptLength);
    }

    [Fact]
    public void Rebase_ShiftsSurvivingSpansAndDropsCutOnes()
    {
        const string item = "Slept\n7h47m,   score 92%";
        var result = GroundingTestKit.Check(item, evidence: [("ev_1", """{"minutesAsleep":467}""")]);
        var flat = GroundingRebase.Flatten(item, 16);

        var spans = GroundingRebase.Rebase(result, flat, offset: 100);

        var span = Assert.Single(spans);
        Assert.Equal("7h47m", flat.Text.Substring(span.Start - 100, span.Length));
        Assert.Equal(GroundingStatus.Grounded, span.Status);
    }

    [Fact]
    public void Combine_CountsSurvivorsAndOmitsTheRest()
    {
        var a = GroundingTestKit.Check("7h47m and 92%", evidence: [("ev_1", """{"minutesAsleep":467}""")]);
        var kept = new[] { a.Spans[0] with { Start = 5 } };

        var combined = GroundingRebase.Combine([a], kept, "digest text");

        Assert.Equal((1, 0, 1), (combined.Grounded, combined.Ungrounded, combined.Omitted));
        Assert.Equal(GroundingResult.ShaOf("digest text"), combined.TextSha);
    }
}
```

- [ ] **Step 2: Run — expect a compile error.** Filter: `Events.Grounding.GroundingRebaseTests`.

- [ ] **Step 3: Implement**

```csharp
using System.Text;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>A text with its whitespace collapsed (and possibly cut), plus where each source character went.</summary>
/// <param name="Text">The flat text (ends with <c>…</c> when cut).</param>
/// <param name="Map">For each source index, its index in <see cref="Text"/>, or -1 for collapsed whitespace.</param>
/// <param name="KeptLength">Characters of <see cref="Text"/> that come from the source (before any <c>…</c>).</param>
public sealed record FlattenedText(string Text, IReadOnlyList<int> Map, int KeptLength);

/// <summary>
/// Moves grounding spans from queued items onto the digest that quotes them (governance digests, spec §2.2): an
/// excerpt collapses whitespace and may be cut, so offsets are re-mapped and a span the cut touches is dropped. Pure.
/// </summary>
public static class GroundingRebase
{
    /// <summary>
    /// Collapses whitespace runs to one space (trimmed) and cuts to <paramref name="maxChars"/> with a trailing
    /// <c>…</c> — the same text as <c>string.Join(' ', text.Split(null, RemoveEmptyEntries))</c> plus the cut.
    /// </summary>
    public static FlattenedText Flatten(string text, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(text);
        var map = new int[text.Length];
        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                map[i] = -1;
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            map[i] = builder.Length;
            builder.Append(text[i]);
        }

        if (builder.Length <= maxChars)
        {
            return new FlattenedText(builder.ToString(), map, builder.Length);
        }

        var kept = maxChars - 1;
        return new FlattenedText(string.Concat(builder.ToString(0, kept), "…"), map, kept);
    }

    /// <summary>The spans of <paramref name="item"/> that survive <paramref name="flat"/>, shifted by <paramref name="offset"/>.</summary>
    public static IReadOnlyList<GroundingSpan> Rebase(GroundingResult item, FlattenedText flat, int offset)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(flat);
        var kept = new List<GroundingSpan>(item.Spans.Count);
        foreach (var span in item.Spans)
        {
            var last = span.Start + span.Length - 1;
            if (span.Length <= 0 || span.Start < 0 || last >= flat.Map.Count || flat.Map[span.Start] < 0 || flat.Map[last] < 0)
            {
                continue;
            }

            var start = flat.Map[span.Start];
            var end = flat.Map[last] + 1;
            if (end <= flat.KeptLength)
            {
                kept.Add(span with { Start = offset + start, Length = end - start });
            }
        }

        return kept;
    }

    /// <summary>
    /// One result for a digest: the surviving <paramref name="spans"/> are counted by status; every other value of
    /// the <paramref name="items"/> is omitted; partial when any item was.
    /// </summary>
    public static GroundingResult Combine(IReadOnlyList<GroundingResult> items, IReadOnlyList<GroundingSpan> spans, string digestText)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(spans);
        ArgumentNullException.ThrowIfNull(digestText);
        var total = items.Sum(i => i.Grounded + i.Owner + i.Ungrounded + i.Unchecked);
        return new GroundingResult
        {
            Spans = [.. spans.OrderBy(s => s.Start)],
            TextSha = GroundingResult.ShaOf(digestText),
            Grounded = spans.Count(s => s.Status == GroundingStatus.Grounded),
            Owner = spans.Count(s => s.Status == GroundingStatus.Owner),
            Ungrounded = spans.Count(s => s.Status == GroundingStatus.Ungrounded),
            Unchecked = spans.Count(s => s.Status == GroundingStatus.Unchecked),
            Omitted = Math.Max(0, total - spans.Count),
            Partial = items.Any(i => i.Partial),
        };
    }
}
```

- [ ] **Step 4: Run — expect PASS.**

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingRebase.cs tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingRebaseTests.cs
git commit -m "feat(grounding): re-base item spans onto flattened, cut digest excerpts" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task A9: Part A related tests

- [ ] Run `dotnet test tests\Cortex.Contained.Agent.Host.Tests --nologo -v q --filter "FullyQualifiedName~Events.Grounding"`.
  Expected: all green (≈ 165 tests), including `Match_LargeMessageAgainstFullRun_IsFast`.
- [ ] Run `dotnet build cortex-contained.sln --nologo -v q` — 0 warnings, 0 errors. No commit (nothing changed).

---

## Part B — evidence capture, label computation, label storage

### Task B1: Options, metrics, scope

**Files:** Create `src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingOptions.cs`,
`src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingMetrics.cs`,
`src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingScope.cs`. Configuration and instruments only — no tests
(defaults/instruments are not behaviour); they are exercised from B2 on.

- [ ] **Step 1: Options** (`Agent:Grounding`, YAML `agent.grounding`)

```csharp
namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>Evidence-grounding settings, bound from <c>Agent:Grounding</c> (YAML <c>agent.grounding</c>; spec §7).</summary>
public sealed class GroundingOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "Agent:Grounding";

    /// <summary>Master switch: evidence capture, labels and the system-prompt note.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Label proactive sends, transfer greetings, follow-ups and (through their items) digests.</summary>
    public bool Proactive { get; set; } = true;

    /// <summary>Label directed replies too (recorded on <c>delivery_attempted(via=reply)</c>; state-tail line).</summary>
    public bool Replies { get; set; }

    /// <summary>Replies may be grounded by the same conversation's runs of the last this many minutes.</summary>
    public int ReplyLookbackMinutes { get; set; } = 120;

    /// <summary>Spans stored per delivery; further values are counted only.</summary>
    public int MaxSpans { get; set; } = GroundingMatcher.DefaultMaxSpans;

    /// <summary>Characters of one tool result read for evidence (the full body, before context truncation).</summary>
    public int MaxEvidenceBytes { get; set; } = 1_048_576;

    /// <summary>Values kept per tool result.</summary>
    public int MaxValuesPerResult { get; set; } = 500;

    /// <summary>Values kept per run (newest results kept).</summary>
    public int MaxValuesPerRun { get; set; } = 2_000;

    /// <summary>A run's evidence is dropped this long after its last use.</summary>
    public int CacheTtlHours { get; set; } = 6;

    /// <summary>Runs kept at most (least recently used dropped first).</summary>
    public int CacheMaxRuns { get; set; } = 256;
}
```

- [ ] **Step 2: Metrics** (meter `Cortex.Grounding`; counts/tags only)

```csharp
using System.Diagnostics.Metrics;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>Meter <c>Cortex.Grounding</c> (spec §8): counts, enum tags and timings only — never values or text.</summary>
public sealed class GroundingMetrics : IDisposable
{
    /// <summary>Meter name.</summary>
    public const string MeterName = "Cortex.Grounding";

    private readonly Meter meter = new(MeterName);
    private readonly Counter<long> checkedSends;
    private readonly Counter<long> values;
    private readonly Counter<long> partial;
    private readonly Histogram<double> checkMs;
    private readonly Counter<long> extractFailures;
    private readonly Counter<long> cacheEvictions;
    private int cacheRuns;

    /// <summary>Creates the instruments.</summary>
    public GroundingMetrics()
    {
        this.checkedSends = this.meter.CreateCounter<long>("grounding.checked");
        this.values = this.meter.CreateCounter<long>("grounding.values");
        this.partial = this.meter.CreateCounter<long>("grounding.partial");
        this.checkMs = this.meter.CreateHistogram<double>("grounding.check_ms");
        this.extractFailures = this.meter.CreateCounter<long>("grounding.extract_failures");
        this.cacheEvictions = this.meter.CreateCounter<long>("grounding.cache_evictions");
        this.meter.CreateObservableGauge("grounding.cache_runs", () => Volatile.Read(ref this.cacheRuns));
    }

    /// <summary>A send was checked; <paramref name="via"/> is <c>proactive</c>/<c>reply</c>, <paramref name="kind"/> the outbound wire kind.</summary>
    public void Checked(string via, string kind) =>
        this.checkedSends.Add(1, new KeyValuePair<string, object?>("via", via), new KeyValuePair<string, object?>("kind", kind));

    /// <summary>The labels of one check, by kind and status; values without a span are tagged <c>omitted</c>.</summary>
    public void Values(GroundingResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        foreach (var group in result.Spans.GroupBy(span => (span.Kind, span.Status)))
        {
            this.values.Add(
                group.Count(),
                new KeyValuePair<string, object?>("kind", GroundingSpanCodec.KindCode(group.Key.Kind)),
                new KeyValuePair<string, object?>("status", GroundingSpanCodec.StatusCode(group.Key.Status)));
        }

        if (result.Omitted > 0)
        {
            this.values.Add(result.Omitted, new KeyValuePair<string, object?>("kind", "omitted"), new KeyValuePair<string, object?>("status", "omitted"));
        }

        if (result.Partial)
        {
            this.partial.Add(1);
        }
    }

    /// <summary>How long one check took.</summary>
    public void CheckDuration(double milliseconds) => this.checkMs.Record(milliseconds);

    /// <summary>Evidence extraction or a check failed; <paramref name="reason"/> is <c>timeout</c>, <c>exception</c> or <c>check</c>.</summary>
    public void ExtractFailure(string reason) => this.extractFailures.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>A run's evidence was dropped (LRU or TTL).</summary>
    public void CacheEviction() => this.cacheEvictions.Add(1);

    /// <summary>Runs currently cached.</summary>
    public void CacheRuns(int count) => Volatile.Write(ref this.cacheRuns, count);

    /// <inheritdoc />
    public void Dispose() => this.meter.Dispose();
}
```

- [ ] **Step 3: Scope and snapshot records**

```csharp
namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>Which runs' evidence may back a delivery (spec §2.2).</summary>
/// <param name="RunIds">The sending run (and any other run named explicitly).</param>
public sealed record GroundingScope(IReadOnlyList<string> RunIds)
{
    /// <summary>A follow-up: the runs of this subagent count too.</summary>
    public string? SubagentTaskId { get; init; }

    /// <summary>A reply: the runs of this conversation channel since <see cref="ChannelSince"/> count too.</summary>
    public string? ChannelId { get; init; }

    /// <summary>Start of the reply lookback.</summary>
    public DateTimeOffset? ChannelSince { get; init; }
}

/// <summary>The evidence of a scope at check time.</summary>
/// <param name="Items">Tool-result evidence, newest first.</param>
/// <param name="Owner">Owner-stated values of the scope's runs.</param>
/// <param name="Partial">Some of the scope's evidence was evicted, failed to extract, or never reached this process.</param>
public sealed record EvidenceSnapshot(IReadOnlyList<EvidenceItem> Items, IReadOnlyList<EvidenceValue> Owner, bool Partial);
```

- [ ] **Step 4: Build** — 0 warnings.

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingOptions.cs src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingMetrics.cs src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingScope.cs
git commit -m "feat(grounding): options, Cortex.Grounding meter and scope records" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B2: In-memory evidence cache

**Files:** Create `src/Cortex.Contained.Agent.Host/Events/Grounding/EvidenceValueCache.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/EvidenceValueCacheTests.cs`.

- [ ] **Step 1: Write the failing tests** (run scope, follow-up scope, reply lookback, owner values, per-run cap, LRU,
TTL, failed → partial)

```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class EvidenceValueCacheTests
{
    private readonly FakeTimeProvider time = new(GroundingTestKit.Now);
    private GroundingOptions options = new();

    private EvidenceValueCache Cache() => new(() => this.options, this.time);

    private static RunProvenance Run(string runId, string kind = AuthorKinds.ScheduledTask, string? authorId = null, string? channel = "discord-dm") =>
        new(runId, kind, authorId, channel, null);

    private static EvidenceValue[] Minutes(params double[] values) => [.. values.Select(v => new EvidenceValue(GroundingValueKind.Duration, v))];

    [Fact]
    public void Snapshot_ReturnsOnlyTheScopedRunNewestFirst()
    {
        var cache = this.Cache();
        cache.AddResult(Run("run_a"), "ev_1", Minutes(1), failed: false);
        cache.AddResult(Run("run_b"), "ev_2", Minutes(2), failed: false);
        cache.AddResult(Run("run_a"), "ev_3", Minutes(3), failed: false);

        var snapshot = cache.Snapshot(new GroundingScope(["run_a"]));

        Assert.Equal(["ev_3", "ev_1"], snapshot.Items.Select(i => i.EvidenceId));
        Assert.False(snapshot.Partial);
    }

    [Fact]
    public void Snapshot_FollowupScope_IncludesTheSubagentsRuns()
    {
        var cache = this.Cache();
        cache.AddResult(Run("run_sub", AuthorKinds.Subagent, "t_9", channel: null), "ev_sub", Minutes(467), failed: false);

        var snapshot = cache.Snapshot(new GroundingScope(["run_main"]) { SubagentTaskId = "t_9" });

        Assert.Equal(["ev_sub"], snapshot.Items.Select(i => i.EvidenceId));
        Assert.False(snapshot.Partial);
    }

    [Fact]
    public void Snapshot_FollowupWithoutSubagentEvidence_IsPartial()
    {
        Assert.True(this.Cache().Snapshot(new GroundingScope(["run_main"]) { SubagentTaskId = "t_9" }).Partial);
    }

    [Fact]
    public void Snapshot_ReplyScope_IncludesTheChannelsRecentRuns()
    {
        var cache = this.Cache();
        cache.AddResult(Run("run_old"), "ev_old", Minutes(1), failed: false);
        this.time.Advance(TimeSpan.FromMinutes(150));
        cache.AddResult(Run("run_recent"), "ev_recent", Minutes(2), failed: false);
        cache.AddResult(Run("run_other", channel: "webchat-default"), "ev_other", Minutes(3), failed: false);

        var snapshot = cache.Snapshot(new GroundingScope(["run_now"]) { ChannelId = "discord-dm", ChannelSince = this.time.GetUtcNow().AddMinutes(-120) });

        Assert.Equal(["ev_recent"], snapshot.Items.Select(i => i.EvidenceId));
    }

    [Fact]
    public void AddOwner_ValuesAreReturnedForTheRun()
    {
        var cache = this.Cache();
        cache.AddOwner(Run("run_a"), [new EvidenceValue(GroundingValueKind.ClockTime, 420)]);

        Assert.Equal([new EvidenceValue(GroundingValueKind.ClockTime, 420)], cache.Snapshot(new GroundingScope(["run_a"])).Owner);
    }

    [Fact]
    public void AddResult_OverRunCap_DropsOldestResults()
    {
        this.options = new GroundingOptions { MaxValuesPerRun = 3 };
        var cache = this.Cache();
        cache.AddResult(Run("run_a"), "ev_1", Minutes(1, 2), failed: false);
        cache.AddResult(Run("run_a"), "ev_2", Minutes(3, 4), failed: false);

        Assert.Equal(["ev_2"], cache.Snapshot(new GroundingScope(["run_a"])).Items.Select(i => i.EvidenceId));
    }

    [Fact]
    public void AddResult_OverMaxRuns_EvictsLeastRecentlyUsedAndMarksItPartial()
    {
        this.options = new GroundingOptions { CacheMaxRuns = 2 };
        var cache = this.Cache();
        cache.AddResult(Run("run_a"), "ev_a", Minutes(1), failed: false);
        this.time.Advance(TimeSpan.FromSeconds(1));
        cache.AddResult(Run("run_b"), "ev_b", Minutes(2), failed: false);
        this.time.Advance(TimeSpan.FromSeconds(1));
        cache.AddResult(Run("run_c"), "ev_c", Minutes(3), failed: false);

        var snapshot = cache.Snapshot(new GroundingScope(["run_a"]));

        Assert.Equal(2, cache.RunCount);
        Assert.Empty(snapshot.Items);
        Assert.True(snapshot.Partial);
    }

    [Fact]
    public void Snapshot_AfterTtl_DropsTheRunAndIsPartial()
    {
        var cache = this.Cache();
        cache.AddResult(Run("run_a"), "ev_a", Minutes(1), failed: false);
        this.time.Advance(TimeSpan.FromHours(7));

        var snapshot = cache.Snapshot(new GroundingScope(["run_a"]));

        Assert.Empty(snapshot.Items);
        Assert.True(snapshot.Partial);
    }

    [Fact]
    public void AddResult_Failed_MarksTheRunPartial()
    {
        var cache = this.Cache();
        cache.AddResult(Run("run_a"), "ev_a", [], failed: true);

        Assert.True(cache.Snapshot(new GroundingScope(["run_a"])).Partial);
    }
}
```

- [ ] **Step 2: Run — expect a compile error.** Filter: `Events.Grounding.EvidenceValueCacheTests`.

- [ ] **Step 3: Implement**

```csharp
namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>
/// In-memory evidence values per run (spec §2.1): values extracted from full tool results and owner messages. Never
/// persisted; a restart forgets everything.
/// </summary>
public interface IEvidenceValueCache
{
    /// <summary>Adds the values of tool result <paramref name="evidenceId"/> of <paramref name="run"/>; <paramref name="failed"/> marks the run's evidence incomplete.</summary>
    void AddResult(RunProvenance run, string evidenceId, IReadOnlyList<EvidenceValue> values, bool failed);

    /// <summary>Adds owner-stated values of <paramref name="run"/>.</summary>
    void AddOwner(RunProvenance run, IReadOnlyList<EvidenceValue> values);

    /// <summary>The evidence of <paramref name="scope"/> now.</summary>
    EvidenceSnapshot Snapshot(GroundingScope scope);

    /// <summary>Runs currently cached.</summary>
    int RunCount { get; }
}

/// <summary>
/// <see cref="IEvidenceValueCache"/> with caps (values per run, newest results kept), a TTL after last use and an LRU
/// run cap. Evicted runs are remembered (bounded) so a later check of them is <c>partial</c>, never <c>ungrounded</c>.
/// </summary>
public sealed class EvidenceValueCache : IEvidenceValueCache
{
    /// <summary>Evicted run keys remembered at most.</summary>
    internal const int MaxEvictedKeys = 1_024;

    private readonly Func<GroundingOptions> options;
    private readonly TimeProvider time;
    private readonly GroundingMetrics? metrics;
    private readonly Lock gate = new();
    private readonly Dictionary<string, RunEntry> runs = new(StringComparer.Ordinal);
    private readonly HashSet<string> evicted = new(StringComparer.Ordinal);
    private readonly Queue<string> evictedOrder = new();
    private long sequence;

    /// <summary>Creates the cache.</summary>
    public EvidenceValueCache(Func<GroundingOptions> options, TimeProvider time, GroundingMetrics? metrics = null)
    {
        this.options = options;
        this.time = time;
        this.metrics = metrics;
    }

    /// <inheritdoc />
    public int RunCount
    {
        get
        {
            lock (this.gate)
            {
                return this.runs.Count;
            }
        }
    }

    /// <inheritdoc />
    public void AddResult(RunProvenance run, string evidenceId, IReadOnlyList<EvidenceValue> values, bool failed)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceId);
        ArgumentNullException.ThrowIfNull(values);
        var opts = this.options();
        lock (this.gate)
        {
            var entry = this.EntryFor(run, opts);
            var kept = values.Count > opts.MaxValuesPerRun ? values.Take(opts.MaxValuesPerRun).ToList() : values;
            entry.Items.Add((++this.sequence, new EvidenceItem(evidenceId, kept)));
            entry.ValueCount += kept.Count;
            entry.Failed |= failed;
            while (entry.ValueCount > opts.MaxValuesPerRun && entry.Items.Count > 1)
            {
                entry.ValueCount -= entry.Items[0].Item.Values.Count;
                entry.Items.RemoveAt(0);
            }
        }
    }

    /// <inheritdoc />
    public void AddOwner(RunProvenance run, IReadOnlyList<EvidenceValue> values)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            return;
        }

        var opts = this.options();
        lock (this.gate)
        {
            var entry = this.EntryFor(run, opts);
            entry.Owner.AddRange(values.Take(Math.Max(0, opts.MaxValuesPerRun - entry.Owner.Count)));
        }
    }

    /// <inheritdoc />
    public EvidenceSnapshot Snapshot(GroundingScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var opts = this.options();
        lock (this.gate)
        {
            var now = this.time.GetUtcNow();
            this.Expire(now, opts);
            var matched = this.runs.Values.Where(entry => InScope(entry, scope)).ToList();
            var partial = scope.RunIds.Any(this.evicted.Contains)
                || matched.Any(entry => entry.Failed)
                || (scope.SubagentTaskId is { } taskId && (this.evicted.Contains(SubagentKey(taskId)) || !matched.Exists(entry => IsSubagent(entry, taskId))));
            foreach (var entry in matched)
            {
                entry.LastUsed = now;
            }

            var items = matched.SelectMany(entry => entry.Items).OrderByDescending(item => item.Seq).Select(item => item.Item).ToList();
            var owner = matched.SelectMany(entry => entry.Owner).ToList();
            return new EvidenceSnapshot(items, owner, partial);
        }
    }

    private static string SubagentKey(string taskId) => "subagent:" + taskId;

    private static bool IsSubagent(RunEntry entry, string taskId) =>
        entry.AuthorKind == AuthorKinds.Subagent && string.Equals(entry.AuthorId, taskId, StringComparison.Ordinal);

    private static bool InScope(RunEntry entry, GroundingScope scope) =>
        scope.RunIds.Contains(entry.RunId, StringComparer.Ordinal)
        || (scope.SubagentTaskId is { } taskId && IsSubagent(entry, taskId))
        || (scope.ChannelId is { } channel && string.Equals(entry.ChannelId, channel, StringComparison.Ordinal)
            && entry.CreatedAt >= (scope.ChannelSince ?? DateTimeOffset.MinValue));

    // Must hold the gate.
    private RunEntry EntryFor(RunProvenance run, GroundingOptions opts)
    {
        var now = this.time.GetUtcNow();
        if (this.runs.TryGetValue(run.RunId, out var entry))
        {
            entry.LastUsed = now;
            return entry;
        }

        this.Expire(now, opts);
        while (this.runs.Count >= Math.Max(1, opts.CacheMaxRuns))
        {
            this.Evict(this.runs.Values.MinBy(candidate => candidate.LastUsed)!);
        }

        entry = new RunEntry(run.RunId, run.AuthorKind, run.AuthorId, run.ChannelId, now) { LastUsed = now };
        this.runs[run.RunId] = entry;
        this.metrics?.CacheRuns(this.runs.Count);
        return entry;
    }

    // Must hold the gate.
    private void Expire(DateTimeOffset now, GroundingOptions opts)
    {
        var cutoff = now - TimeSpan.FromHours(opts.CacheTtlHours);
        foreach (var stale in this.runs.Values.Where(entry => entry.LastUsed < cutoff).ToList())
        {
            this.Evict(stale);
        }
    }

    // Must hold the gate.
    private void Evict(RunEntry entry)
    {
        this.runs.Remove(entry.RunId);
        this.Remember(entry.RunId);
        if (entry.AuthorKind == AuthorKinds.Subagent && entry.AuthorId is { } taskId)
        {
            this.Remember(SubagentKey(taskId));
        }

        this.metrics?.CacheEviction();
        this.metrics?.CacheRuns(this.runs.Count);
    }

    // Must hold the gate.
    private void Remember(string key)
    {
        if (!this.evicted.Add(key))
        {
            return;
        }

        this.evictedOrder.Enqueue(key);
        while (this.evictedOrder.Count > MaxEvictedKeys)
        {
            this.evicted.Remove(this.evictedOrder.Dequeue());
        }
    }

    private sealed class RunEntry(string runId, string authorKind, string? authorId, string? channelId, DateTimeOffset createdAt)
    {
        public string RunId { get; } = runId;

        public string AuthorKind { get; } = authorKind;

        public string? AuthorId { get; } = authorId;

        public string? ChannelId { get; } = channelId;

        public DateTimeOffset CreatedAt { get; } = createdAt;

        public DateTimeOffset LastUsed { get; set; }

        public List<(long Seq, EvidenceItem Item)> Items { get; } = [];

        public List<EvidenceValue> Owner { get; } = [];

        public int ValueCount { get; set; }

        public bool Failed { get; set; }
    }
}
```

- [ ] **Step 4: Run — expect PASS.**

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/Grounding/EvidenceValueCache.cs tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/EvidenceValueCacheTests.cs
git commit -m "feat(grounding): in-memory evidence value cache with caps, TTL and LRU" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B3: Owner-stated text and evidence capture

**Files:** Create `src/Cortex.Contained.Agent.Host/Events/Grounding/OwnerStatedText.cs`,
`src/Cortex.Contained.Agent.Host/Events/Grounding/EvidenceCapture.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/EvidenceCaptureTests.cs`.

- [ ] **Step 1: Write the failing tests**

```csharp
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class EvidenceCaptureTests
{
    private static readonly RunProvenance Run = new("run_c", AuthorKinds.ScheduledTask, "t_1", "discord-dm", null);
    private readonly EvidenceValueCache cache;
    private readonly EvidenceCapture capture;
    private GroundingOptions options = new();

    public EvidenceCaptureTests()
    {
        var time = new FakeTimeProvider(GroundingTestKit.Now);
        this.cache = new EvidenceValueCache(() => this.options, time);
        this.capture = new EvidenceCapture(this.cache, () => this.options, GroundingTestKit.Paris, time, NullLogger<EvidenceCapture>.Instance);
    }

    [Fact]
    public void CaptureResult_FullBody_IsExtracted()
    {
        this.capture.CaptureResult(Run, "ev_1", "run_command", """{"minutesAsleep":467}""");

        var item = Assert.Single(this.cache.Snapshot(new GroundingScope(["run_c"])).Items);
        Assert.Equal(new EvidenceValue(GroundingValueKind.Duration, 467), Assert.Single(item.Values));
    }

    [Theory]
    [InlineData("send_message")]
    [InlineData("no_reply")]
    public void CaptureResult_EchoTools_AreNotEvidence(string tool)
    {
        this.capture.CaptureResult(Run, "ev_1", tool, "Message sent: 92%");

        Assert.Empty(this.cache.Snapshot(new GroundingScope(["run_c"])).Items);
    }

    [Fact]
    public void CaptureResult_Disabled_CapturesNothing()
    {
        this.options = new GroundingOptions { Enabled = false };

        this.capture.CaptureResult(Run, "ev_1", "run_command", "467 min");

        Assert.Equal(0, this.cache.RunCount);
    }

    [Fact]
    public void CaptureResult_OutsideARun_CapturesNothing()
    {
        this.capture.CaptureResult(run: null, "ev_1", "run_command", "467 min");

        Assert.Equal(0, this.cache.RunCount);
    }

    [Fact]
    public void CaptureOwner_StoresOwnerValues()
    {
        this.capture.CaptureOwner(Run, "Wake me at 07:00 tomorrow");

        Assert.Contains(new EvidenceValue(GroundingValueKind.ClockTime, 420), this.cache.Snapshot(new GroundingScope(["run_c"])).Owner);
    }

    [Fact]
    public void OwnerStatedText_ScheduledTask_TakesDescriptionAndInstructionsOnly()
    {
        const string text = "[Scheduled Task: t_1]\nDescription: sleep chart at 07:00\nLast run: 2026-11-28 06:00:00 UTC\nExecution count: 12\n\nInstructions:\nSend my sleep summary.";

        Assert.Equal("sleep chart at 07:00\nSend my sleep summary.", OwnerStatedText.For(AgentMessageSource.ScheduledTask, text));
    }

    [Theory]
    [InlineData(AgentMessageSource.User, "at 07:00")]
    [InlineData(AgentMessageSource.SessionTimer, "at 07:00")]
    [InlineData(AgentMessageSource.SubagentCompletion, null)]
    [InlineData(AgentMessageSource.CodingAgentInjection, null)]
    public void OwnerStatedText_BySource(AgentMessageSource source, string? expected)
    {
        Assert.Equal(expected, OwnerStatedText.For(source, "at 07:00"));
    }
}
```

- [ ] **Step 2: Run — expect a compile error.** Filter: `Events.Grounding.EvidenceCaptureTests`.

- [ ] **Step 3: Implement `OwnerStatedText`**

```csharp
using Cortex.Contained.Agent.Host.Agent;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>Which part of a run's triggering text the owner stated (spec §2.2, owner-stated values). Pure.</summary>
public static class OwnerStatedText
{
    private const string InstructionsMarker = "Instructions:";
    private const string DescriptionMarker = "Description:";

    /// <summary>
    /// The owner's words in <paramref name="text"/>: a user message or a timer intent entirely; for a scheduled task the
    /// description and the instructions (not the generated header with run counts and times); nothing for subagent
    /// completions and coding-agent injections, which are not the owner's words.
    /// </summary>
    public static string? For(AgentMessageSource source, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        switch (source)
        {
            case AgentMessageSource.User:
            case AgentMessageSource.SessionTimer:
                return text;
            case AgentMessageSource.ScheduledTask:
                var parts = new List<string>(2);
                foreach (var line in text.Split('\n'))
                {
                    if (line.StartsWith(DescriptionMarker, StringComparison.Ordinal))
                    {
                        parts.Add(line[DescriptionMarker.Length..].Trim());
                    }
                }

                var instructions = text.LastIndexOf("\n" + InstructionsMarker, StringComparison.Ordinal);
                parts.Add(instructions >= 0 ? text[(instructions + InstructionsMarker.Length + 1)..].Trim() : text);
                return string.Join('\n', parts);
            default:
                return null;
        }
    }
}
```

- [ ] **Step 4: Implement `EvidenceCapture`**

```csharp
using System.Collections.Frozen;
using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>
/// Feeds <see cref="IEvidenceValueCache"/> (spec §5): the values of every successful tool result's full body when it
/// is recorded, and the owner-stated values of a run's triggering message. Never throws: a failure is counted and the
/// run's evidence is marked incomplete.
/// </summary>
public sealed partial class EvidenceCapture
{
    // Tools whose result only echoes what the agent itself just said or did: not evidence for its own values.
    private static readonly FrozenSet<string> nonEvidenceTools = FrozenSet.ToFrozenSet(
        ["send_message", "no_reply", "transfer_session", "revert_transfer"],
        StringComparer.Ordinal);

    private readonly IEvidenceValueCache cache;
    private readonly Func<GroundingOptions> options;
    private readonly TimeZoneInfo zone;
    private readonly TimeProvider time;
    private readonly ILogger<EvidenceCapture> logger;
    private readonly GroundingMetrics? metrics;

    /// <summary>Creates the capture; <paramref name="zone"/> is the owner's zone (<c>OwnerClock.Zone</c>).</summary>
    public EvidenceCapture(IEvidenceValueCache cache, Func<GroundingOptions> options, TimeZoneInfo zone, TimeProvider time, ILogger<EvidenceCapture> logger, GroundingMetrics? metrics = null)
    {
        this.cache = cache;
        this.options = options;
        this.zone = zone;
        this.time = time;
        this.logger = logger;
        this.metrics = metrics;
    }

    /// <summary>Whether grounding is on (also gates the system-prompt note).</summary>
    public bool Enabled => this.options().Enabled;

    /// <summary>True when <paramref name="toolName"/>'s results count as evidence.</summary>
    public static bool IsEvidenceTool(string toolName) => !nonEvidenceTools.Contains(toolName);

    /// <summary>Captures the values of tool result <paramref name="evidenceId"/> (its full, untruncated <paramref name="body"/>).</summary>
    public void CaptureResult(RunProvenance? run, string evidenceId, string toolName, string body)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        var opts = this.options();
        if (!opts.Enabled || run is null || string.IsNullOrEmpty(body) || !IsEvidenceTool(toolName))
        {
            return;
        }

        var context = new ExtractionContext(this.zone, this.time.GetUtcNow());
        try
        {
            var values = JsonEvidenceExtractor.Extract(body, context, opts.MaxValuesPerResult, opts.MaxEvidenceBytes);
            this.cache.AddResult(run, evidenceId, values, failed: false);
        }
        catch (Exception ex) when (ex is RegexMatchTimeoutException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
        {
            this.metrics?.ExtractFailure(ex is RegexMatchTimeoutException ? "timeout" : "exception");
            this.LogExtractFailed(evidenceId, ex.GetType().Name);
            this.cache.AddResult(run, evidenceId, [], failed: true);
        }
    }

    /// <summary>Captures the values the owner stated in the text that started <paramref name="run"/> (see <see cref="OwnerStatedText"/>).</summary>
    public void CaptureOwner(RunProvenance? run, string? ownerText)
    {
        var opts = this.options();
        if (!opts.Enabled || run is null || string.IsNullOrWhiteSpace(ownerText))
        {
            return;
        }

        var extraction = ValueExtractor.Extract(ownerText, new ExtractionContext(this.zone, this.time.GetUtcNow()), opts.MaxValuesPerResult);
        this.cache.AddOwner(run, [.. extraction.Values.Select(EvidenceValue.From)]);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not extract evidence values from {EvidenceId}: {ErrorType}")]
    private partial void LogExtractFailed(string evidenceId, string errorType);
}
```

- [ ] **Step 5: Run — expect PASS.**

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/Grounding/OwnerStatedText.cs src/Cortex.Contained.Agent.Host/Events/Grounding/EvidenceCapture.cs tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/EvidenceCaptureTests.cs
git commit -m "feat(grounding): capture tool-result and owner-stated values into the cache" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B4: Checker, run provenance of follow-ups, outbound scope (`DeliveryGrounding`)

**Files:** Create `src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingChecker.cs`,
`src/Cortex.Contained.Agent.Host/Outbound/DeliveryGrounding.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/DeliveryGroundingTests.cs`; modify
`src/Cortex.Contained.Agent.Host/Events/RunProvenance.cs`, `src/Cortex.Contained.Agent.Host/Outbound/OutboundRequest.cs`.

- [ ] **Step 1: Write the failing tests**

```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Outbound;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

public sealed class DeliveryGroundingTests
{
    private const string Fitbit = """{"startTime":"2026-11-29T23:10:00.000","minutesAsleep":467}""";
    private static readonly RunProvenance TaskRun = new("run_t", AuthorKinds.ScheduledTask, "t_1", "discord-dm", "scheduled task t_1");
    private readonly EvidenceValueCache cache;
    private readonly DeliveryGrounding grounding;
    private GroundingOptions options = new();

    public DeliveryGroundingTests()
    {
        var time = new FakeTimeProvider(GroundingTestKit.Now);
        this.cache = new EvidenceValueCache(() => this.options, time);
        var checker = new GroundingChecker(this.cache, () => this.options, GroundingTestKit.Paris, NullLogger<GroundingChecker>.Instance);
        this.grounding = new DeliveryGrounding(checker, () => this.options, time, NullLogger<DeliveryGrounding>.Instance);
        this.cache.AddResult(TaskRun, "ev_fit", GroundingTestKit.Evidence(Fitbit), failed: false);
    }

    private static OutboundRequest Request(OutboundKind kind, string text = "You slept 7h47m, asleep 23:10, score 92%") => new()
    {
        Kind = kind,
        ChannelId = "discord-dm",
        IdempotencyKey = "k",
        Text = text,
    };

    [Fact]
    public void Compute_ProactiveInRun_LabelsAgainstTheRun()
    {
        GroundingResult? result;
        using (RunScope.Begin(TaskRun))
        {
            result = this.grounding.Compute(Request(OutboundKind.Proactive));
        }

        Assert.NotNull(result);
        Assert.Equal((2, 1), (result.Grounded, result.Ungrounded));
        Assert.All(result.Spans.Where(s => s.Status == GroundingStatus.Grounded), s => Assert.Equal("ev_fit", s.EvidenceId));
    }

    [Fact]
    public void Compute_ChecksThePersistedText()
    {
        GroundingResult? result;
        using (RunScope.Begin(TaskRun))
        {
            result = this.grounding.Compute(Request(OutboundKind.Proactive) with { Text = "x", PersistText = "7h47m [image: chart.png]" });
        }

        Assert.Equal(GroundingResult.ShaOf("7h47m [image: chart.png]"), result!.TextSha);
    }

    [Theory]
    [InlineData(OutboundKind.Reply)]
    [InlineData(OutboundKind.Segment)]
    [InlineData(OutboundKind.Notice)]
    [InlineData(OutboundKind.TaskRecord)]
    public void Compute_NonProactiveKinds_AreNotLabelledByDefault(OutboundKind kind)
    {
        using (RunScope.Begin(TaskRun))
        {
            Assert.Null(this.grounding.Compute(Request(kind)));
        }
    }

    [Fact]
    public void Compute_RepliesFlag_LabelsReplies()
    {
        this.options = new GroundingOptions { Replies = true };

        using (RunScope.Begin(TaskRun))
        {
            Assert.NotNull(this.grounding.Compute(Request(OutboundKind.Reply)));
        }
    }

    [Fact]
    public void Compute_OutsideARun_IsNull()
    {
        Assert.Null(this.grounding.Compute(Request(OutboundKind.Proactive)));
    }

    [Fact]
    public void Compute_Precomputed_IsReturnedUnchanged()
    {
        var precomputed = new GroundingResult { Spans = [], TextSha = "abc" };

        Assert.Same(precomputed, this.grounding.Compute(Request(OutboundKind.Digest) with { Grounding = precomputed }));
    }

    [Fact]
    public void Compute_Disabled_IsNull()
    {
        this.options = new GroundingOptions { Enabled = false };

        using (RunScope.Begin(TaskRun))
        {
            Assert.Null(this.grounding.Compute(Request(OutboundKind.Proactive)));
        }
    }

    [Fact]
    public void ScopeFor_Followup_IncludesTheSourceSubagent()
    {
        var run = TaskRun with { SourceSubagentId = "t_9" };

        var scope = DeliveryGrounding.ScopeFor(OutboundKind.Followup, run, new GroundingOptions(), GroundingTestKit.Now);

        Assert.Equal("t_9", scope!.SubagentTaskId);
    }
}
```

- [ ] **Step 2: Run — expect a compile error.** Filter: `Events.Grounding.DeliveryGroundingTests`.

- [ ] **Step 3: `RunProvenance` — the source subagent of a completion run**

```diff
@@ -25,6 +25,9 @@ public sealed record RunProvenance(string RunId, string AuthorKind, string? Auth
     /// </summary>
     public long? UserMessageRowId { get; init; }
 
+    /// <summary>The subagent whose completion this run processes (its runs' evidence backs the follow-up); null otherwise.</summary>
+    public string? SourceSubagentId { get; init; }
+
     /// <summary>The run that processes <paramref name="message"/>.</summary>
     public static RunProvenance ForMessage(AgentMessage message)
     {
@@ -46,7 +49,10 @@ public sealed record RunProvenance(string RunId, string AuthorKind, string? Auth
                 AuthorKinds.Main,
                 null,
                 message.ChannelId,
-                message.SubagentTaskId is { } taskId ? $"completion of subagent {taskId}" : message.TriggerLabel),
+                message.SubagentTaskId is { } taskId ? $"completion of subagent {taskId}" : message.TriggerLabel)
+            {
+                SourceSubagentId = message.SubagentTaskId,
+            },
             _ => new RunProvenance(runId, AuthorKinds.Main, null, message.ChannelId, message.TriggerLabel),
         };
     }
```

- [ ] **Step 4: `OutboundRequest` — precomputed labels (digests)**

```diff
@@ -53,6 +53,9 @@ public sealed record OutboundRequest
 
     /// <summary>Transport hints.</summary>
     public OutboundHints Hints { get; init; } = new();
+
+    /// <summary>Precomputed grounding labels (digests re-base their items' labels); in memory only.</summary>
+    public Events.Grounding.GroundingResult? Grounding { get; init; }
 }
 
 /// <summary>Per-kind transport details that do not belong in <c>Messages</c>.</summary>
```

- [ ] **Step 5: Create the checker**

```csharp
using System.Diagnostics;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>Labels a delivered text against a scope's evidence.</summary>
public interface IGroundingChecker
{
    /// <summary>Extracts the values of <paramref name="text"/> (relative dates resolved at <paramref name="at"/>) and labels them.</summary>
    GroundingResult Check(string text, GroundingScope scope, DateTimeOffset at);
}

/// <summary>
/// <see cref="IGroundingChecker"/> over <see cref="IEvidenceValueCache"/> (spec §5): extraction + snapshot + match,
/// timed and counted. Logs carry counts and timings only — never values or text.
/// </summary>
public sealed partial class GroundingChecker : IGroundingChecker
{
    private readonly IEvidenceValueCache cache;
    private readonly Func<GroundingOptions> options;
    private readonly TimeZoneInfo zone;
    private readonly ILogger<GroundingChecker> logger;
    private readonly GroundingMetrics? metrics;

    /// <summary>Creates the checker; <paramref name="zone"/> is the owner's zone.</summary>
    public GroundingChecker(IEvidenceValueCache cache, Func<GroundingOptions> options, TimeZoneInfo zone, ILogger<GroundingChecker> logger, GroundingMetrics? metrics = null)
    {
        this.cache = cache;
        this.options = options;
        this.zone = zone;
        this.logger = logger;
        this.metrics = metrics;
    }

    /// <inheritdoc />
    public GroundingResult Check(string text, GroundingScope scope, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(scope);
        var started = Stopwatch.GetTimestamp();
        var extraction = ValueExtractor.Extract(text, new ExtractionContext(this.zone, at));
        var snapshot = this.cache.Snapshot(scope);
        var result = GroundingMatcher.Match(text, extraction.Values, snapshot.Owner, snapshot.Items, this.options().MaxSpans, snapshot.Partial || extraction.TimedOut);
        var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        this.metrics?.CheckDuration(elapsed);
        this.metrics?.Values(result);
        if (extraction.TimedOut)
        {
            this.metrics?.ExtractFailure("timeout");
        }

        this.LogChecked(result.Grounded, result.Owner, result.Ungrounded, result.Unchecked, snapshot.Items.Count, elapsed);
        return result;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Grounding: {Grounded} grounded, {Owner} owner, {Ungrounded} not found, {UncheckedCount} unchecked against {Evidence} result(s) in {ElapsedMs:F1} ms")]
    private partial void LogChecked(int grounded, int owner, int ungrounded, int uncheckedCount, int evidence, double elapsedMs);
}
```

- [ ] **Step 6: Create `DeliveryGrounding`**

```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;

namespace Cortex.Contained.Agent.Host.Outbound;

/// <summary>
/// Decides whether an outbound send is labelled and against which scope (spec §2.2), then runs the checker on the text
/// that is stored (<see cref="OutboundRequest.PersistText"/> or <see cref="OutboundRequest.Text"/>). Runs at enqueue
/// time, inside the sending run; never throws and never blocks a send.
/// </summary>
public sealed partial class DeliveryGrounding
{
    private readonly IGroundingChecker checker;
    private readonly Func<GroundingOptions> options;
    private readonly TimeProvider time;
    private readonly ILogger<DeliveryGrounding> logger;
    private readonly GroundingMetrics? metrics;

    /// <summary>Creates the service.</summary>
    public DeliveryGrounding(IGroundingChecker checker, Func<GroundingOptions> options, TimeProvider time, ILogger<DeliveryGrounding> logger, GroundingMetrics? metrics = null)
    {
        this.checker = checker;
        this.options = options;
        this.time = time;
        this.logger = logger;
        this.metrics = metrics;
    }

    /// <summary>
    /// The labels of <paramref name="request"/>: its precomputed <see cref="OutboundRequest.Grounding"/> (digests), a
    /// fresh check for an eligible kind inside a run, or null.
    /// </summary>
    public GroundingResult? Compute(OutboundRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Grounding is not null)
        {
            return request.Grounding;
        }

        var opts = this.options();
        var now = this.time.GetUtcNow();
        var text = request.PersistText ?? request.Text;
        if (!opts.Enabled || request.Hints.IsThinking || string.IsNullOrWhiteSpace(text)
            || ScopeFor(request.Kind, RunScope.Current, opts, now) is not { } scope)
        {
            return null;
        }

        try
        {
            this.metrics?.Checked(request.Kind.Via(), request.Kind.ToWire());
            return this.checker.Check(text, scope, now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.metrics?.ExtractFailure("check");
            this.LogCheckFailed(request.Kind, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>The scope of a <paramref name="kind"/> send from <paramref name="run"/>, or null when it is not labelled.</summary>
    internal static GroundingScope? ScopeFor(OutboundKind kind, RunProvenance? run, GroundingOptions options, DateTimeOffset now)
    {
        if (run is null)
        {
            return null;
        }

        return kind switch
        {
            OutboundKind.Proactive or OutboundKind.Greeting when options.Proactive => new GroundingScope([run.RunId]),
            OutboundKind.Followup when options.Proactive => new GroundingScope([run.RunId]) { SubagentTaskId = run.SourceSubagentId },
            OutboundKind.Reply when options.Replies => new GroundingScope([run.RunId])
            {
                ChannelId = run.ChannelId,
                ChannelSince = now - TimeSpan.FromMinutes(options.ReplyLookbackMinutes),
            },
            _ => null,
        };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Grounding check of a {Kind} send failed ({ErrorType}); sent without labels")]
    private partial void LogCheckFailed(OutboundKind kind, string errorType);
}
```

- [ ] **Step 7: Run — expect PASS.**

- [ ] **Step 8: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/Grounding/GroundingChecker.cs src/Cortex.Contained.Agent.Host/Outbound/DeliveryGrounding.cs src/Cortex.Contained.Agent.Host/Events/RunProvenance.cs src/Cortex.Contained.Agent.Host/Outbound/OutboundRequest.cs tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/DeliveryGroundingTests.cs
git commit -m "feat(grounding): checker and per-kind delivery scope computed on the stored text" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B5: Capture the full tool-result body at record time

**Files:** Modify `src/Cortex.Contained.Agent.Host/Tools/ToolRegistry.cs`,
`src/Cortex.Contained.Agent.Host/Events/ToolEventRecorder.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/ToolRegistryEventTests.cs`.

- [ ] **Step 1: Write the failing test** — add `using Cortex.Contained.Agent.Host.Events.Grounding;` to
`ToolRegistryEventTests.cs` and append inside the class:

```csharp
    [Fact]
    public async Task ExecuteAsync_TruncatedOutput_CapturesValuesFromTheFullBody()
    {
        var options = new GroundingOptions();
        var cache = new EvidenceValueCache(() => options, TimeProvider.System);
        var capture = new EvidenceCapture(cache, () => options, TimeZoneInfo.Utc, TimeProvider.System, NullLogger<EvidenceCapture>.Instance);
        var body = string.Join('\n', Enumerable.Repeat("filler line", ToolOutputTruncator.MaxLines + 10)) + "\nasleep 467 min";
        var registry = new ToolRegistry(
            [Tool("run_command", AgentToolResult.Ok(body))],
            new ActiveChannelStore(),
            NullLogger<ToolRegistry>.Instance,
            eventRecorder: new ToolEventRecorder(this.store, new ToolEventPayloads(this.secrets), NullLogger<ToolEventRecorder>.Instance, evidence: capture));

        AgentToolResult result;
        using (RunScope.Begin(new RunProvenance("run_cap", AuthorKinds.ScheduledTask, "t1", "ch", null)))
        {
            result = await registry.ExecuteAsync(new LlmToolCall { Id = "c1", Name = "run_command", Arguments = "{}" }, Context(), CancellationToken.None);
        }

        Assert.DoesNotContain("467 min", result.Content, StringComparison.Ordinal);
        var item = Assert.Single(cache.Snapshot(new GroundingScope(["run_cap"])).Items);
        Assert.Equal(result.EvidenceId, item.EvidenceId);
        Assert.Contains(new EvidenceValue(GroundingValueKind.Duration, 467), item.Values);
        var resultEvent = (await this.store.ListRunAsync("run_cap", CancellationToken.None))[^1];
        Assert.DoesNotContain("467", resultEvent.Payload.ToJsonString(), StringComparison.Ordinal);
    }
```

- [ ] **Step 2: Run — expect a compile error** (`ToolEventRecorder` has no `evidence` parameter). Filter:
`Events.ToolRegistryEventTests`.

- [ ] **Step 3: `ToolRegistry` — keep the untruncated body**

```diff
@@ -155,12 +155,12 @@ public sealed partial class ToolRegistry
         }
 
         var callEventId = await this.eventRecorder.RecordCallAsync(toolCall, CancellationToken.None).ConfigureAwait(false);
-        var (result, spillPath) = await this.ExecuteCoreAsync(toolCall, context, cancellationToken).ConfigureAwait(false);
-        var evidenceId = await this.eventRecorder.RecordResultAsync(toolCall, callEventId, result, spillPath, CancellationToken.None).ConfigureAwait(false);
+        var (result, spillPath, fullContent) = await this.ExecuteCoreAsync(toolCall, context, cancellationToken).ConfigureAwait(false);
+        var evidenceId = await this.eventRecorder.RecordResultAsync(toolCall, callEventId, result, spillPath, fullContent, CancellationToken.None).ConfigureAwait(false);
         return evidenceId is null ? result : result with { EvidenceId = evidenceId };
     }
 
-    private async Task<(AgentToolResult Result, string? SpillPath)> ExecuteCoreAsync(LlmToolCall toolCall, ToolExecutionContext context, CancellationToken cancellationToken)
+    private async Task<(AgentToolResult Result, string? SpillPath, string? FullContent)> ExecuteCoreAsync(LlmToolCall toolCall, ToolExecutionContext context, CancellationToken cancellationToken)
     {
         if (!this.tools.TryGetValue(toolCall.Name, out var tool))
         {
@@ -168,7 +168,7 @@ public sealed partial class ToolRegistry
             if (this.mcpToolStore is null || !this.mcpToolStore.TryGet(toolCall.Name, out tool))
             {
                 this.LogToolNotFound(toolCall.Name, toolCall.Id);
-                return (AgentToolResult.Fail($"Unknown tool: {toolCall.Name}"), null);
+                return (AgentToolResult.Fail($"Unknown tool: {toolCall.Name}"), null, null);
             }
         }
 
@@ -178,6 +178,7 @@ public sealed partial class ToolRegistry
         {
             var result = await tool.ExecuteAsync(toolCall.Arguments, context, cancellationToken).ConfigureAwait(false);
             string? spillPath = null;
+            string? fullContent = null;
 
             // Truncate large tool output to prevent context window overflow.
             // Full output is saved to disk; LLM gets a preview + hint to use file_read.
@@ -186,17 +187,19 @@ public sealed partial class ToolRegistry
                 var truncated = ToolOutputTruncator.Truncate(result.Content, out spillPath);
                 if (!ReferenceEquals(truncated, result.Content))
                 {
+                    // Evidence grounding reads the full body; the model gets the preview.
+                    fullContent = result.Content;
                     result = result with { Content = truncated };
                 }
             }
 
             this.LogToolComplete(toolCall.Name, toolCall.Id, result.Success);
-            return (result, spillPath);
+            return (result, spillPath, fullContent);
         }
         catch (OperationCanceledException)
         {
             this.LogToolCancelled(toolCall.Name, toolCall.Id);
-            return (AgentToolResult.Fail("Tool execution was cancelled."), null);
+            return (AgentToolResult.Fail("Tool execution was cancelled."), null, null);
         }
         catch (SandboxEscapeException ex)
         {
@@ -204,14 +207,14 @@ public sealed partial class ToolRegistry
             // level for auditing. Tool-visible behavior is unchanged: SandboxEscapeException
             // is an ArgumentException, so the result text matches the general handler below.
             this.LogSandboxEscapeBlocked(ex.Message, toolCall.Name);
-            return (AgentToolResult.Fail($"Tool execution failed: {ex.Message}"), null);
+            return (AgentToolResult.Fail($"Tool execution failed: {ex.Message}"), null, null);
         }
 #pragma warning disable CA1031 // Do not catch general exception types -- tool errors must be reported, not crash the agent
         catch (Exception ex)
 #pragma warning restore CA1031
         {
             this.LogToolError(toolCall.Name, toolCall.Id, ex.Message);
-            return (AgentToolResult.Fail($"Tool execution failed: {ex.Message}"), null);
+            return (AgentToolResult.Fail($"Tool execution failed: {ex.Message}"), null, null);
         }
     }
 
```

- [ ] **Step 4: `ToolEventRecorder` — interface parameter, optional capture, capture after the append**

```diff
@@ -1,3 +1,4 @@
+using Cortex.Contained.Agent.Host.Events.Grounding;
 using Cortex.Contained.Agent.Host.Storage;
 using Cortex.Contained.Agent.Host.Tools;
 using Cortex.Contained.Contracts.Llm;
@@ -10,8 +11,11 @@ public interface IToolEventRecorder
     /// <summary>Records the call before the tool runs; returns the event ID, or null when recording failed.</summary>
     Task<string?> RecordCallAsync(LlmToolCall toolCall, CancellationToken cancellationToken);
 
-    /// <summary>Records the result (caused by <paramref name="callEventId"/>); returns the evidence ID, or null when recording failed.</summary>
-    Task<string?> RecordResultAsync(LlmToolCall toolCall, string? callEventId, AgentToolResult result, string? spillFile, CancellationToken cancellationToken);
+    /// <summary>
+    /// Records the result (caused by <paramref name="callEventId"/>); returns the evidence ID, or null when recording failed.
+    /// <paramref name="fullContent"/> is the untruncated body when the model got a preview (evidence grounding reads it; never stored).
+    /// </summary>
+    Task<string?> RecordResultAsync(LlmToolCall toolCall, string? callEventId, AgentToolResult result, string? spillFile, string? fullContent, CancellationToken cancellationToken);
 }
 
 /// <summary>
@@ -25,13 +29,15 @@ public sealed partial class ToolEventRecorder : IToolEventRecorder
     private readonly ToolEventPayloads payloads;
     private readonly ILogger<ToolEventRecorder> logger;
     private readonly IStorageState? storage;
+    private readonly EvidenceCapture? evidence;
 
-    public ToolEventRecorder(IEventLog log, ToolEventPayloads payloads, ILogger<ToolEventRecorder> logger, IStorageState? storage = null)
+    public ToolEventRecorder(IEventLog log, ToolEventPayloads payloads, ILogger<ToolEventRecorder> logger, IStorageState? storage = null, EvidenceCapture? evidence = null)
     {
         this.log = log;
         this.payloads = payloads;
         this.logger = logger;
         this.storage = storage;
+        this.evidence = evidence;
     }
 
     /// <inheritdoc />
@@ -47,7 +53,7 @@ public sealed partial class ToolEventRecorder : IToolEventRecorder
     }
 
     /// <inheritdoc />
-    public Task<string?> RecordResultAsync(LlmToolCall toolCall, string? callEventId, AgentToolResult result, string? spillFile, CancellationToken cancellationToken)
+    public async Task<string?> RecordResultAsync(LlmToolCall toolCall, string? callEventId, AgentToolResult result, string? spillFile, string? fullContent, CancellationToken cancellationToken)
     {
         ArgumentNullException.ThrowIfNull(toolCall);
         ArgumentNullException.ThrowIfNull(result);
@@ -57,7 +63,15 @@ public sealed partial class ToolEventRecorder : IToolEventRecorder
             CausationId = callEventId,
             Payload = this.payloads.ForResult(toolCall.Name, toolCall.Id, result, spillFile, run?.ChannelId is not null),
         };
-        return this.AppendAsync(draft, toolCall.Name, cancellationToken);
+        var evidenceId = await this.AppendAsync(draft, toolCall.Name, cancellationToken).ConfigureAwait(false);
+
+        // The values of the full body stay in memory only (grounding spec §2.1); the event is unchanged.
+        if (evidenceId is not null && result.Success)
+        {
+            this.evidence?.CaptureResult(run, evidenceId, toolCall.Name, fullContent ?? result.Content);
+        }
+
+        return evidenceId;
     }
 
     private async Task<string?> AppendAsync(EventDraft draft, string toolName, CancellationToken cancellationToken)
```

- [ ] **Step 5: Run — expect PASS** (the whole `ToolRegistryEventTests` class).

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Tools/ToolRegistry.cs src/Cortex.Contained.Agent.Host/Events/ToolEventRecorder.cs tests/Cortex.Contained.Agent.Host.Tests/Events/ToolRegistryEventTests.cs
git commit -m "feat(grounding): capture evidence values from the full tool result body" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B6: `DeliveryRecorder` writes the labels it is given

**Files:** Modify `src/Cortex.Contained.Agent.Host/Events/DeliveryRecorder.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/DeliveryRecorderTests.cs`.

- [ ] **Step 1: Write the failing tests** — add `using Cortex.Contained.Agent.Host.Events.Grounding;` and append:

```csharp
    [Fact]
    public async Task OutboxAttempt_WithGrounding_StoresSpansAndTheMessageRow()
    {
        var grounding = GroundingSpanCodec.Encode(new GroundingResult
        {
            Spans = [new GroundingSpan(10, 5, GroundingValueKind.Duration, GroundingStatus.Grounded, "ev_1")],
            TextSha = "0123456789abcdef",
            Grounded = 1,
        });
        var info = new OutboxEventInfo("ob_g", "op_g", "proactive", 1);

        await this.recorder.AttemptAsync(info, "discord-dm", "proactive", grounding, messageRowId: 42, CancellationToken.None);

        var attempted = Assert.Single(await this.store.ListOperationAsync("op_g", CancellationToken.None));
        Assert.Equal(42, (long?)attempted.Payload["messageRowId"]);
        var stored = GroundingSpanCodec.Decode(attempted.Payload["grounding"]);
        Assert.Equal(new GroundingSpan(10, 5, GroundingValueKind.Duration, GroundingStatus.Grounded, "ev_1"), Assert.Single(stored!.Spans));
    }

    [Fact]
    public async Task OutboxAttempt_WithoutGrounding_StoresNeitherGroundingNorRow()
    {
        var info = new OutboxEventInfo("ob_n", "op_n", "proactive", 1);

        await this.recorder.AttemptAsync(info, "discord-dm", "proactive", grounding: null, messageRowId: 42, CancellationToken.None);

        var attempted = Assert.Single(await this.store.ListOperationAsync("op_n", CancellationToken.None));
        Assert.Null(attempted.Payload["grounding"]);
        Assert.Null(attempted.Payload["messageRowId"]);
    }
```

- [ ] **Step 2: Run — expect a compile error** (no such overload). Filter: `Events.DeliveryRecorderTests`.

- [ ] **Step 3: Implement** (two new overloads; the old ones delegate; payload gets `grounding` and, with it,
`messageRowId`)

```diff
@@ -45,13 +45,24 @@ public sealed partial class DeliveryRecorder
     /// <param name="via"><c>proactive</c> (send_message, transfer greeting) or <c>reply</c>.</param>
     /// <param name="cancellationToken">Cancellation token.</param>
     public Task<DeliveryAttempt> AttemptAsync(string channelId, string via, CancellationToken cancellationToken)
-        => this.AttemptCoreAsync(EventIds.NewOperationId(), channelId, via, outbox: null, cancellationToken);
+        => this.AttemptCoreAsync(EventIds.NewOperationId(), channelId, via, outbox: null, grounding: null, messageRowId: null, cancellationToken);
+
+    /// <summary>Records <c>delivery_attempted</c> with the send's grounding labels (passthrough mode; no message row yet).</summary>
+    public Task<DeliveryAttempt> AttemptAsync(string channelId, string via, JsonObject? grounding, CancellationToken cancellationToken)
+        => this.AttemptCoreAsync(EventIds.NewOperationId(), channelId, via, outbox: null, grounding, messageRowId: null, cancellationToken);
 
     /// <summary>Records <c>delivery_attempted</c> for outbox attempt <paramref name="outbox"/> (reuses the row's operation id).</summary>
     public Task<DeliveryAttempt> AttemptAsync(OutboxEventInfo outbox, string channelId, string via, CancellationToken cancellationToken)
+        => this.AttemptAsync(outbox, channelId, via, grounding: null, messageRowId: null, cancellationToken);
+
+    /// <summary>
+    /// Records <c>delivery_attempted</c> for outbox attempt <paramref name="outbox"/> with the send's grounding labels
+    /// (<see cref="Grounding.GroundingSpanCodec"/> payload) and, with them, the payload row they resolve against.
+    /// </summary>
+    public Task<DeliveryAttempt> AttemptAsync(OutboxEventInfo outbox, string channelId, string via, JsonObject? grounding, long? messageRowId, CancellationToken cancellationToken)
     {
         ArgumentNullException.ThrowIfNull(outbox);
-        return this.AttemptCoreAsync(outbox.OperationId, channelId, via, outbox, cancellationToken);
+        return this.AttemptCoreAsync(outbox.OperationId, channelId, via, outbox, grounding, messageRowId, cancellationToken);
     }
 
     /// <summary>Records <c>delivery_acknowledged</c> for an outbox attempt.</summary>
@@ -93,7 +104,7 @@ public sealed partial class DeliveryRecorder
     private static string Key(OutboxEventInfo outbox, string type) =>
         string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{outbox.OutboxId}:{type}:{outbox.Attempt}");
 
-    private async Task<DeliveryAttempt> AttemptCoreAsync(string operationId, string channelId, string via, OutboxEventInfo? outbox, CancellationToken cancellationToken)
+    private async Task<DeliveryAttempt> AttemptCoreAsync(string operationId, string channelId, string via, OutboxEventInfo? outbox, JsonObject? grounding, long? messageRowId, CancellationToken cancellationToken)
     {
         var attempt = new DeliveryAttempt(operationId, this.time.GetUtcNow());
         if (this.StorageNotReady(EventTypes.DeliveryAttempted, attempt.OperationId))
@@ -129,6 +140,16 @@ public sealed partial class DeliveryRecorder
                 payload["attempt"] = outbox.Attempt;
             }
 
+            // Content-free labels (offsets, kinds, statuses, evidence ids); the row id lets event_get resolve them.
+            if (grounding is not null)
+            {
+                payload["grounding"] = grounding.DeepClone();
+                if (messageRowId is { } rowId)
+                {
+                    payload["messageRowId"] = rowId;
+                }
+            }
+
             await this.log.AppendAsync(
                 EventDraft.ForRun(EventTypes.DeliveryAttempted, run) with
                 {
```

- [ ] **Step 4: Run — expect PASS.**

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/DeliveryRecorder.cs tests/Cortex.Contained.Agent.Host.Tests/Events/DeliveryRecorderTests.cs
git commit -m "feat(grounding): delivery_attempted carries content-free grounding spans" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B7: The outbox computes labels at enqueue and records them on every attempt

**Files:** Modify `src/Cortex.Contained.Agent.Host/Outbound/OutboxExtra.cs`,
`src/Cortex.Contained.Agent.Host/Outbound/OutboxResult.cs`, `src/Cortex.Contained.Agent.Host/Outbound/Outbox.cs`,
`src/Cortex.Contained.Agent.Host/Outbound/PassthroughOutbox.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxTestKit.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxTests.cs`.

- [ ] **Step 1: Give the harness an opt-in grounding service**

```diff
@@ -1,4 +1,5 @@
 using Cortex.Contained.Agent.Host.Events;
+using Cortex.Contained.Agent.Host.Events.Grounding;
 using Cortex.Contained.Agent.Host.Outbound;
 using Cortex.Contained.Agent.Host.Storage;
 using Cortex.Contained.Contracts.Hub;
@@ -41,7 +42,7 @@ internal sealed class OutboxHarness : IAsyncDisposable
 {
     private readonly string dir = Path.Combine(Path.GetTempPath(), $"outbox-{Guid.NewGuid():N}");
 
-    public OutboxHarness(OutboxOptions? options = null, bool withPolicy = false)
+    public OutboxHarness(OutboxOptions? options = null, bool withPolicy = false, bool withGrounding = false)
     {
         this.Options = options ?? new OutboxOptions();
         this.Time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero));
@@ -50,9 +51,25 @@ internal sealed class OutboxHarness : IAsyncDisposable
         this.Policy = withPolicy
             ? new OutboundPolicy(this.Store, new ChannelCircuitBreaker(() => this.Options.Breaker, this.Time), () => this.Options, this.Time)
             : null;
-        this.Outbox = new Outbox(this.Store, this.Store, this.Transport, () => this.Options, this.Time, NullLogger<Outbox>.Instance, this.Recorder, this.Policy);
+        this.GroundingCache = new EvidenceValueCache(() => this.GroundingOptions, this.Time);
+        this.Grounding = withGrounding
+            ? new DeliveryGrounding(
+                new GroundingChecker(this.GroundingCache, () => this.GroundingOptions, TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris"), NullLogger<GroundingChecker>.Instance),
+                () => this.GroundingOptions,
+                this.Time,
+                NullLogger<DeliveryGrounding>.Instance)
+            : null;
+        this.Outbox = new Outbox(this.Store, this.Store, this.Transport, () => this.Options, this.Time, NullLogger<Outbox>.Instance, this.Recorder, this.Policy, grounding: this.Grounding);
     }
 
+    public GroundingOptions GroundingOptions { get; set; } = new();
+
+    /// <summary>The evidence cache behind <see cref="Grounding"/> (always created; used only with grounding on).</summary>
+    public EvidenceValueCache GroundingCache { get; }
+
+    /// <summary>Grounding service wired into <see cref="Outbox"/>, or null.</summary>
+    public DeliveryGrounding? Grounding { get; }
+
     public OutboundPolicy? Policy { get; }
 
     public OutboxOptions Options { get; set; }
```

- [ ] **Step 2: Write the failing tests** — add `using Cortex.Contained.Agent.Host.Events.Grounding;` to
`OutboxTests.cs` and append:

```csharp
    [Fact]
    public async Task SendAsync_ProactiveInRun_GroundingRecordedOnEveryAttempt()
    {
        await using var g = new OutboxHarness(withGrounding: true);
        var run = new RunProvenance("run_g", AuthorKinds.ScheduledTask, "t1", "discord-dm", "scheduled task t1");
        g.GroundingCache.AddResult(run, "ev_fit", [new EvidenceValue(GroundingValueKind.Duration, 467)], failed: false);
        g.Transport.Enqueue(new TransportOutcome(TransportResult.Transient));

        OutboxResult first;
        using (RunScope.Begin(run))
        {
            first = await g.Outbox.SendAsync(OutboxHarness.Proactive("proactive:run_g:0:c1", "You slept 7h47m, score 92%"), CancellationToken.None);
        }

        g.Time.Advance(TimeSpan.FromSeconds(3));
        await g.Outbox.SweepAsync(CancellationToken.None);

        Assert.Equal((1, 1), (first.Grounding!.Grounded, first.Grounding.Ungrounded));
        var attempts = (await g.Store.ListOperationAsync(first.OperationId!, CancellationToken.None)).Where(e => e.Type == EventTypes.DeliveryAttempted).ToList();
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, a => Assert.Equal("ev_fit", GroundingSpanCodec.Decode(a.Payload["grounding"])!.Spans[0].EvidenceId));
        Assert.All(attempts, a => Assert.Equal(first.MessageRowId, (long?)a.Payload["messageRowId"]));
    }

    [Fact]
    public async Task SendAsync_ReplyWithoutRepliesFlag_RecordsNoGrounding()
    {
        await using var g = new OutboxHarness(withGrounding: true);

        OutboxResult result;
        using (RunScope.Begin(new RunProvenance("run_r", AuthorKinds.Main, null, "webchat-default", null)))
        {
            result = await g.Outbox.SendAsync(OutboxHarness.Reply(text: "You slept 7h47m"), CancellationToken.None);
        }

        Assert.Null(result.Grounding);
        var attempted = (await g.Store.ListOperationAsync(result.OperationId!, CancellationToken.None)).First(e => e.Type == EventTypes.DeliveryAttempted);
        Assert.Null(attempted.Payload["grounding"]);
    }
```

- [ ] **Step 3: Run — expect a compile error** (`Outbox` has no `grounding` parameter). Filter: `Outbound.OutboxTests`.

- [ ] **Step 4: `OutboxExtra.Grounding`**

```diff
@@ -49,6 +49,9 @@ public sealed record OutboxExtra
     /// <summary>Sent as urgent (counted by the governance urgent quota).</summary>
     public bool Urgent { get; init; }
 
+    /// <summary>Grounding labels computed at enqueue (<c>GroundingSpanCodec</c> JSON; offsets, kinds, statuses, ids — no values).</summary>
+    public string? Grounding { get; init; }
+
     /// <summary>The extra payload of <paramref name="request"/>.</summary>
     public static OutboxExtra From(OutboundRequest request, string messageId)
     {
```

- [ ] **Step 5: `OutboxResult.Grounding`** (in memory; for the sender's tool result)

```diff
@@ -42,6 +42,9 @@ public sealed record OutboxResult(string? OutboxId, OutboxState State, long? Mes
     /// <summary>Agent-facing governance text (queued, muted, expired, or an urgent send governed as normal).</summary>
     public string? GovernanceNote { get; init; }
 
+    /// <summary>Grounding labels of the sent text (in memory; the sender's tool result shows them).</summary>
+    public Events.Grounding.GroundingResult? Grounding { get; init; }
+
     /// <summary>The Bridge accepted the send (<c>sent</c> or <c>delivered</c>).</summary>
     public bool Reached => this.State is OutboxState.Sent or OutboxState.Delivered;
 
```

- [ ] **Step 6: `Outbox`** — optional `DeliveryGrounding? grounding = null` (last ctor parameter), compute before the
row is built, store in `ExtraJson`, pass to `AttemptAsync` with the payload row id, return it on the result

```diff
@@ -1,5 +1,6 @@
 using System.Collections.Concurrent;
 using Cortex.Contained.Agent.Host.Events;
+using Cortex.Contained.Agent.Host.Events.Grounding;
 using Cortex.Contained.Agent.Host.Storage;
 
 namespace Cortex.Contained.Agent.Host.Outbound;
@@ -24,6 +25,7 @@ internal sealed partial class Outbox : IOutbox, IDeliveryReportSink
     private readonly DeliveryRecorder? deliveries;
     private readonly OutboundPolicy? policy;
     private readonly OutboundMetrics? metrics;
+    private readonly DeliveryGrounding? grounding;
     private readonly PassthroughOutbox passthrough;
     private readonly ConcurrentDictionary<string, SemaphoreSlim> channelLocks = new(StringComparer.Ordinal);
     private readonly DateTimeOffset startedAt;
@@ -38,7 +40,8 @@ internal sealed partial class Outbox : IOutbox, IDeliveryReportSink
         ILogger<Outbox> logger,
         DeliveryRecorder? deliveries = null,
         OutboundPolicy? policy = null,
-        OutboundMetrics? metrics = null)
+        OutboundMetrics? metrics = null,
+        DeliveryGrounding? grounding = null)
     {
         ArgumentNullException.ThrowIfNull(store);
         ArgumentNullException.ThrowIfNull(messageStore);
@@ -51,8 +54,9 @@ internal sealed partial class Outbox : IOutbox, IDeliveryReportSink
         this.deliveries = deliveries;
         this.policy = policy;
         this.metrics = metrics;
+        this.grounding = grounding;
         this.startedAt = time.GetUtcNow();
-        this.passthrough = new PassthroughOutbox(transport, messageStore, time, deliveries);
+        this.passthrough = new PassthroughOutbox(transport, messageStore, time, deliveries, grounding);
     }
 
     /// <inheritdoc />
@@ -79,6 +83,9 @@ internal sealed partial class Outbox : IOutbox, IDeliveryReportSink
 
         var gated = request.Kind.IsPolicyGated();
         var messageId = request.MessageId ?? Guid.NewGuid().ToString("N");
+
+        // Labels are computed now, inside the sending run, and travel with the row so retries record them too.
+        var grounding = request.Grounding ?? this.grounding?.Compute(request);
         var row = new OutboxRow
         {
             Id = EventIds.NewOutboxId(),
@@ -89,7 +96,7 @@ internal sealed partial class Outbox : IOutbox, IDeliveryReportSink
             CorrelationId = request.CorrelationId,
             RunId = RunScope.Current?.RunId,
             OperationId = EventIds.NewOperationId(),
-            ExtraJson = OutboxExtra.From(request, messageId).Serialize(),
+            ExtraJson = (OutboxExtra.From(request, messageId) with { Grounding = GroundingSpanCodec.Serialize(grounding) }).Serialize(),
             ContentHash = gated ? OutboundContent.Hash(request.ChannelId, request.Text) : null,
             DedupScope = gated ? request.DedupScope ?? OutboundContent.ConversationScope : null,
             State = OutboxState.Pending,
@@ -125,7 +132,8 @@ internal sealed partial class Outbox : IOutbox, IDeliveryReportSink
         }
 
         this.metrics?.Enqueued(request.Kind);
-        return await this.DispatchAsync(inserted.Row, request.Text, request.Hints.ErrorDetail).ConfigureAwait(false);
+        var dispatched = await this.DispatchAsync(inserted.Row, request.Text, request.Hints.ErrorDetail).ConfigureAwait(false);
+        return dispatched with { Grounding = grounding };
     }
 
     /// <summary>Retries due pending rows, expires stale ones and prunes settled rows (one sweeper tick).</summary>
@@ -311,7 +319,7 @@ internal sealed partial class Outbox : IOutbox, IDeliveryReportSink
         var sending = row with { State = OutboxState.Sending, Attempts = attempt, UpdatedAt = now };
         var info = new OutboxEventInfo(row.Id, row.OperationId, row.Kind.ToWire(), attempt);
         var deliveryAttempt = this.Records(row)
-            ? await this.deliveries!.AttemptAsync(info, row.ChannelId, row.Kind.Via(), CancellationToken.None).ConfigureAwait(false)
+            ? await this.deliveries!.AttemptAsync(info, row.ChannelId, row.Kind.Via(), GroundingSpanCodec.Parse(extra.Grounding), row.MessageRowId, CancellationToken.None).ConfigureAwait(false)
             : new DeliveryAttempt(row.OperationId, now);
 
         text ??= extra.SendText;
```

- [ ] **Step 7: `PassthroughOutbox`** (kill-switch path)

```diff
@@ -1,4 +1,5 @@
 using Cortex.Contained.Agent.Host.Events;
+using Cortex.Contained.Agent.Host.Events.Grounding;
 using Cortex.Contained.Agent.Host.Storage;
 
 namespace Cortex.Contained.Agent.Host.Outbound;
@@ -14,13 +15,15 @@ internal sealed class PassthroughOutbox : IOutbox
     private readonly IMessageStore messageStore;
     private readonly TimeProvider time;
     private readonly DeliveryRecorder? deliveries;
+    private readonly DeliveryGrounding? grounding;
 
-    public PassthroughOutbox(IOutboundTransport transport, IMessageStore messageStore, TimeProvider time, DeliveryRecorder? deliveries = null)
+    public PassthroughOutbox(IOutboundTransport transport, IMessageStore messageStore, TimeProvider time, DeliveryRecorder? deliveries = null, DeliveryGrounding? grounding = null)
     {
         this.transport = transport;
         this.messageStore = messageStore;
         this.time = time;
         this.deliveries = deliveries;
+        this.grounding = grounding;
     }
 
     /// <inheritdoc />
@@ -29,8 +32,9 @@ internal sealed class PassthroughOutbox : IOutbox
         ArgumentNullException.ThrowIfNull(request);
         var messageId = request.MessageId ?? Guid.NewGuid().ToString("N");
         var records = this.deliveries is not null && request.Kind != OutboundKind.TaskRecord;
+        var grounding = request.Grounding ?? this.grounding?.Compute(request);
         var attempt = records
-            ? await this.deliveries!.AttemptAsync(request.ChannelId, request.Kind.Via(), cancellationToken).ConfigureAwait(false)
+            ? await this.deliveries!.AttemptAsync(request.ChannelId, request.Kind.Via(), grounding is null ? null : GroundingSpanCodec.Encode(grounding), cancellationToken).ConfigureAwait(false)
             : null;
 
         var envelope = new OutboxEnvelope(null, request.Kind, request.ChannelId, request.ConversationId, request.CorrelationId, request.Text, OutboxExtra.From(request, messageId))
@@ -79,6 +83,7 @@ internal sealed class PassthroughOutbox : IOutbox
             AttemptedAt = attempt?.AttemptedAt ?? this.time.GetUtcNow(),
             ErrorClass = outcome.ErrorClass,
             Reason = outcome.Reason,
+            Grounding = grounding,
         };
     }
 }
```

- [ ] **Step 8: Run — expect PASS.** Then run `--filter "FullyQualifiedName~Outbound"` — all green (the harness default
has no grounding, so existing outbox tests are unchanged).

- [ ] **Step 9: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/OutboxExtra.cs src/Cortex.Contained.Agent.Host/Outbound/OutboxResult.cs src/Cortex.Contained.Agent.Host/Outbound/Outbox.cs src/Cortex.Contained.Agent.Host/Outbound/PassthroughOutbox.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxTestKit.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/OutboxTests.cs
git commit -m "feat(grounding): outbox labels sends at enqueue and records them on every attempt" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B8: Queue rows keep their labels (`NotifyQueue.GroundingJson`)

**Files:** Modify `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyQueueRow.cs`,
`src/Cortex.Contained.Agent.Host/Storage/MessageStore.NotifyQueue.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyQueueStoreTests.cs`.

- [ ] **Step 1: Write the failing test** — add `using Microsoft.Data.Sqlite;` and
`using Microsoft.Extensions.Logging.Abstractions;` to `NotifyQueueStoreTests.cs` and append:

```csharp
    [Fact]
    public async Task OlderDatabase_GainsTheGroundingColumn()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nq-migrate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "messages.db");
        using (var connection = new SqliteConnection($"Data Source={path}"))
        {
            connection.Open();
            using var create = connection.CreateCommand();
            create.CommandText = "CREATE TABLE NotifyQueue (Id TEXT PRIMARY KEY, IdempotencyKey TEXT NOT NULL UNIQUE, MessageRowId INTEGER NOT NULL, Kind TEXT NOT NULL, ChannelId TEXT NOT NULL, ProducerKey TEXT NOT NULL, ProducerKind TEXT NOT NULL, ProducerLabel TEXT NULL, RunId TEXT NULL, Reason TEXT NOT NULL, ReleaseAt TEXT NOT NULL, ExpiresAt TEXT NOT NULL, State TEXT NOT NULL, AttachmentsJson TEXT NULL, DigestOutboxId TEXT NULL, CreatedAt TEXT NOT NULL, UpdatedAt TEXT NOT NULL);";
            create.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        try
        {
            await using var store = new MessageStore(path, NullLogger<MessageStore>.Instance);
            var inserted = await store.EnqueueNotificationAsync(
                Row("k1", NotifyTestKit.Winter(23), NotifyTestKit.Winter(8, 0, day: 30)) with { GroundingJson = "{\"v\":1}" },
                Payload("Rain", NotifyTestKit.Winter(23)),
                CancellationToken.None);

            Assert.Equal("{\"v\":1}", (await store.GetNotificationAsync(inserted.Row.Id, CancellationToken.None))!.GroundingJson);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }
```

- [ ] **Step 2: Run — expect a compile error** (`GroundingJson`). Filter: `Governance.NotifyQueueStoreTests`.

- [ ] **Step 3: The row property**

```diff
@@ -50,6 +50,9 @@ public sealed record NotifyQueueRow
     /// <summary>Serialized images (cleared when the row settles).</summary>
     public string? AttachmentsJson { get; init; }
 
+    /// <summary>Grounding labels of the item's text (<c>GroundingSpanCodec</c> JSON; content-free), or null.</summary>
+    public string? GroundingJson { get; init; }
+
     /// <summary>The digest outbox row that delivered it.</summary>
     public string? DigestOutboxId { get; init; }
 
```

- [ ] **Step 4: The column (fresh schema + `ALTER TABLE` for existing databases), bind and read**

```diff
@@ -14,10 +14,10 @@ namespace Cortex.Contained.Agent.Host.Storage;
 public sealed partial class MessageStore : INotifyQueueStore
 {
     private const string NotifyQueueColumns =
-        "Id, IdempotencyKey, MessageRowId, Kind, ChannelId, ProducerKey, ProducerKind, ProducerLabel, RunId, Reason, ReleaseAt, ExpiresAt, State, AttachmentsJson, DigestOutboxId, CreatedAt, UpdatedAt";
+        "Id, IdempotencyKey, MessageRowId, Kind, ChannelId, ProducerKey, ProducerKind, ProducerLabel, RunId, Reason, ReleaseAt, ExpiresAt, State, AttachmentsJson, DigestOutboxId, CreatedAt, UpdatedAt, GroundingJson";
 
     private const string NotifyQueueValues =
-        "@id, @key, @messageRowId, @kind, @channelId, @producerKey, @producerKind, @producerLabel, @runId, @reason, @releaseAt, @expiresAt, @state, @attachments, @digest, @created, @updated";
+        "@id, @key, @messageRowId, @kind, @channelId, @producerKey, @producerKind, @producerLabel, @runId, @reason, @releaseAt, @expiresAt, @state, @attachments, @digest, @created, @updated, @grounding";
 
     private const string BudgetKinds = "('proactive', 'followup', 'digest')";
 
@@ -251,12 +251,21 @@ public sealed partial class MessageStore : INotifyQueueStore
                 AttachmentsJson TEXT    NULL,
                 DigestOutboxId  TEXT    NULL,
                 CreatedAt       TEXT    NOT NULL,
-                UpdatedAt       TEXT    NOT NULL
+                UpdatedAt       TEXT    NOT NULL,
+                GroundingJson   TEXT    NULL
             );
             CREATE INDEX IF NOT EXISTS ix_nq_state   ON NotifyQueue (State, ReleaseAt);
             CREATE INDEX IF NOT EXISTS ix_nq_message ON NotifyQueue (MessageRowId);
             """;
         cmd.ExecuteNonQuery();
+
+        // Added by evidence grounding; older databases get the column in place (nullable, no backfill).
+        if (!this.ColumnExists("NotifyQueue", "GroundingJson"))
+        {
+            using var alter = this.writer.CreateCommand();
+            alter.CommandText = "ALTER TABLE NotifyQueue ADD COLUMN GroundingJson TEXT NULL;";
+            alter.ExecuteNonQuery();
+        }
     }
 
     private async Task<NotifyQueueRow?> ReadOneNotificationAsync(string where, string value, CancellationToken cancellationToken)
@@ -288,6 +297,7 @@ public sealed partial class MessageStore : INotifyQueueStore
         cmd.Parameters.AddWithValue("@digest", (object?)row.DigestOutboxId ?? DBNull.Value);
         cmd.Parameters.AddWithValue("@created", SqliteDateTimeText.Format(row.CreatedAt));
         cmd.Parameters.AddWithValue("@updated", SqliteDateTimeText.Format(row.UpdatedAt));
+        cmd.Parameters.AddWithValue("@grounding", (object?)row.GroundingJson ?? DBNull.Value);
     }
 
     private static NotifyQueueRow ReadNotifyQueue(SqliteDataReader reader) => new()
@@ -309,5 +319,6 @@ public sealed partial class MessageStore : INotifyQueueStore
         DigestOutboxId = reader.IsDBNull(14) ? null : reader.GetString(14),
         CreatedAt = SqliteDateTimeText.Parse(reader.GetString(15)),
         UpdatedAt = SqliteDateTimeText.Parse(reader.GetString(16)),
+        GroundingJson = reader.IsDBNull(17) ? null : reader.GetString(17),
     };
 }
```

- [ ] **Step 5: Run — expect PASS** (whole class).

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyQueueRow.cs src/Cortex.Contained.Agent.Host/Storage/MessageStore.NotifyQueue.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyQueueStoreTests.cs
git commit -m "feat(grounding): NotifyQueue.GroundingJson column with in-place migration" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B9: Queued sends are labelled when queued

**Files:** Modify `src/Cortex.Contained.Agent.Host/Outbound/Governance/GovernedOutbox.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/GovernedOutboxTests.cs`.

- [ ] **Step 1: Write the failing test** — add `using Cortex.Contained.Agent.Host.Events.Grounding;` and append:

```csharp
    [Fact]
    public async Task SendAsync_Queued_StoresTheItemsGroundingLabels()
    {
        await using var g = new OutboxHarness(withGrounding: true);
        var governed = new GovernedOutbox(
            g.Outbox, g.Store, g.Store, () => NotifySettings.Default, () => true, g.Time, NotifyTestKit.Paris, _ => false,
            NullLogger<GovernedOutbox>.Instance, grounding: g.Grounding);
        g.Time.SetUtcNow(NotifyTestKit.Winter(23));

        OutboxResult result;
        using (TaskRun())
        {
            g.GroundingCache.AddResult(RunScope.Current!, "ev_fit", [new EvidenceValue(GroundingValueKind.Duration, 467)], failed: false);
            result = await governed.SendAsync(OutboxHarness.Proactive("k1", "You slept 7h47m"), CancellationToken.None);
        }

        var row = await g.Store.GetNotificationAsync(result.QueueId!, CancellationToken.None);
        var grounding = GroundingSpanCodec.Deserialize(row!.GroundingJson);
        Assert.Equal(1, grounding!.Grounded);
        Assert.Equal(GroundingResult.ShaOf("You slept 7h47m"), grounding.TextSha);
    }
```

- [ ] **Step 2: Run — expect a compile error** (`grounding:` parameter). Filter: `Governance.GovernedOutboxTests`.

- [ ] **Step 3: Implement** (optional `DeliveryGrounding? grounding = null` as the last ctor parameter;
`GroundingJson` on the queue row)

```diff
@@ -1,4 +1,5 @@
 using Cortex.Contained.Agent.Host.Events;
+using Cortex.Contained.Agent.Host.Events.Grounding;
 using Cortex.Contained.Agent.Host.Storage;
 using Cortex.Contained.Contracts.Hub;
 
@@ -28,6 +29,7 @@ public sealed partial class GovernedOutbox : IOutbox, IDisposable
     private readonly IMuteRuleStore? mutes;
     private readonly SemaphoreSlim gate = new(1, 1);
     private readonly NotifyMetrics? metrics;
+    private readonly DeliveryGrounding? grounding;
 
     /// <summary>Creates the decorator over <paramref name="inner"/> (the durable outbox).</summary>
     public GovernedOutbox(
@@ -42,7 +44,8 @@ public sealed partial class GovernedOutbox : IOutbox, IDisposable
         ILogger<GovernedOutbox> logger,
         NotifyEventRecorder? events = null,
         IMuteRuleStore? mutes = null,
-        NotifyMetrics? metrics = null)
+        NotifyMetrics? metrics = null,
+        DeliveryGrounding? grounding = null)
     {
         this.inner = inner;
         this.outboxStore = outboxStore;
@@ -56,6 +59,7 @@ public sealed partial class GovernedOutbox : IOutbox, IDisposable
         this.events = events;
         this.mutes = mutes;
         this.metrics = metrics;
+        this.grounding = grounding;
     }
 
     /// <inheritdoc />
@@ -179,6 +183,9 @@ public sealed partial class GovernedOutbox : IOutbox, IDisposable
             ExpiresAt = queued.ExpiresAt,
             State = NotifyQueueStates.Queued,
             AttachmentsJson = NotifyQueueRow.SerializeAttachments(request.Attachments),
+
+            // Labelled now (inside the producing run); the digest re-bases these spans onto its excerpt.
+            GroundingJson = GroundingSpanCodec.Serialize(this.grounding?.Compute(request)),
             CreatedAt = now,
             UpdatedAt = now,
         };
```

- [ ] **Step 4: Run — expect PASS.**

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/GovernedOutbox.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/GovernedOutboxTests.cs
git commit -m "feat(grounding): label governed sends when they are queued for a digest" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B10: Owner-stated values at turn start and the static prompt note

**Files:** Modify `src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs`,
`src/Cortex.Contained.Agent.Host/Agent/PromptAssembler.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Agent/CurrentTimeStampPromptTests.cs`.

- [ ] **Step 1: Write the failing test** (and give the test helper a `groundingNote` parameter)

```diff
@@ -21,7 +21,7 @@ public sealed class CurrentTimeStampPromptTests
     private OwnerClock NewClock(bool enabled = true) =>
         new(this.time, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"), enabled);
 
-    private static PromptAssembler NewAssembler(OwnerClock? clock, Func<bool>? notifyNote = null)
+    private static PromptAssembler NewAssembler(OwnerClock? clock, Func<bool>? notifyNote = null, Func<bool>? groundingNote = null)
     {
         var modelProvider = Substitute.For<IModelProvider>();
         modelProvider.ContextWindow.Returns(128_000);
@@ -35,7 +35,8 @@ public sealed class CurrentTimeStampPromptTests
             imageAging,
             NullLogger<PromptAssembler>.Instance,
             ownerClock: clock,
-            notifyNote: notifyNote);
+            notifyNote: notifyNote,
+            groundingNote: groundingNote);
     }
 
     [Fact]
@@ -276,4 +277,16 @@ public sealed class CurrentTimeStampPromptTests
             return Task.FromResult(AgentToolResult.Ok("ok"));
         }
     }
+
+    [Fact]
+    public async Task BuildPrompt_GroundingOn_AddsTheStaticLabelNote()
+    {
+        using var session = new AgentSession("conv");
+
+        var on = (await NewAssembler(null, groundingNote: () => true).BuildPromptAsync(session, CancellationToken.None))[0].Content!;
+        var off = (await NewAssembler(null).BuildPromptAsync(session, CancellationToken.None))[0].Content!;
+
+        Assert.Contains(Cortex.Contained.Agent.Host.Events.Grounding.GroundingRenderer.SystemPromptNote, on, StringComparison.Ordinal);
+        Assert.DoesNotContain("## Grounding labels", off, StringComparison.Ordinal);
+    }
 }
```

- [ ] **Step 2: Run — expect a compile error** (`groundingNote`). Filter: `CurrentTimeStampPromptTests`.

- [ ] **Step 3: `PromptAssembler`** — `Func<bool>? groundingNote = null` (last parameter), appended after the notify note

```diff
@@ -36,6 +36,7 @@ internal sealed partial class PromptAssembler
     private readonly IConversationDigestStore? digests;
     private readonly Func<bool>? replyRuleNote;
     private readonly Func<bool>? notifyNote;
+    private readonly Func<bool>? groundingNote;
     private readonly ILogger<PromptAssembler> logger;
 
     /// <summary>
@@ -60,11 +61,13 @@ internal sealed partial class PromptAssembler
         StateSnapshotBuilder? stateSnapshots = null,
         IConversationDigestStore? digests = null,
         Func<bool>? replyRuleNote = null,
-        Func<bool>? notifyNote = null)
+        Func<bool>? notifyNote = null,
+        Func<bool>? groundingNote = null)
     {
         this.digests = digests;
         this.replyRuleNote = replyRuleNote;
         this.notifyNote = notifyNote;
+        this.groundingNote = groundingNote;
         this.historyTools = historyTools;
         this.ownerClock = ownerClock;
         this.stateSnapshots = stateSnapshots;
@@ -138,6 +141,11 @@ internal sealed partial class PromptAssembler
             systemPrompt += Outbound.Governance.NotifyMessages.SystemPromptNote;
         }
 
+        if (this.groundingNote?.Invoke() == true)
+        {
+            systemPrompt += Events.Grounding.GroundingRenderer.SystemPromptNote;
+        }
+
         if (this.ownerClock is not null)
         {
             systemPrompt = this.ownerClock.AppendSystemPromptNote(systemPrompt);
```

- [ ] **Step 4: `AgentRuntime`** — `Events.Grounding.EvidenceCapture? evidenceCapture = null` (last ctor parameter), the
prompt-note switch, and owner capture right after the empty-message rejection in `ProcessClaimedMessageAsync`

```diff
@@ -144,6 +144,7 @@ public sealed partial class AgentRuntime : IAgentRuntime, IBootstrapContextStore
     private readonly Events.ReplyOutcomeRecorder? replyOutcomes;
     private readonly Func<bool>? notificationsGoverned;
     private readonly Events.DeliveryReportBuilder? deliveryReports;
+    private readonly Events.Grounding.EvidenceCapture? evidenceCapture;
     private readonly History.HistoryToolsSwitch? historyTools;
     private readonly OwnerClock? ownerClock;
     private readonly Context.Digest.IConversationDigestStore digests;
@@ -230,8 +231,10 @@ public sealed partial class AgentRuntime : IAgentRuntime, IBootstrapContextStore
         Outbound.IOutbox? outbox = null,
         IOptionsMonitor<ReplyRuleOptions>? replyRuleOptions = null,
         Events.ReplyOutcomeRecorder? replyOutcomes = null,
-        Func<bool>? notificationsGoverned = null)
+        Func<bool>? notificationsGoverned = null,
+        Events.Grounding.EvidenceCapture? evidenceCapture = null)
     {
+        this.evidenceCapture = evidenceCapture;
         this.replyRuleOptions = replyRuleOptions;
         this.replyOutcomes = replyOutcomes;
         this.notificationsGoverned = notificationsGoverned;
@@ -311,7 +314,8 @@ public sealed partial class AgentRuntime : IAgentRuntime, IBootstrapContextStore
             stateSnapshots,
             this.digests,
             replyRuleNote: () => this.replyRuleOptions?.CurrentValue.Enabled == true,
-            notifyNote: () => this.notificationsGoverned?.Invoke() == true);
+            notifyNote: () => this.notificationsGoverned?.Invoke() == true,
+            groundingNote: () => this.evidenceCapture?.Enabled == true);
         this.slashCommandHandler = new SlashCommandHandler(
             bridgeClientAccessor,
             this.messageStore,
@@ -679,6 +683,9 @@ public sealed partial class AgentRuntime : IAgentRuntime, IBootstrapContextStore
             return;
         }
 
+        // Values the owner stated count as "from the owner" when this run's sends are labelled (grounding spec §2.2).
+        this.evidenceCapture?.CaptureOwner(Events.RunScope.Current, Events.Grounding.OwnerStatedText.For(message.Source, sanitizedText));
+
         // Add to session history. Scheduled task instructions and subagent completions
         // are marked as internal — they appear in LLM context but not in the user's chat history.
         var isInternal = behavior.IsInternalToHistory;
```

- [ ] **Step 5: Run — expect PASS.**

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs src/Cortex.Contained.Agent.Host/Agent/PromptAssembler.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/CurrentTimeStampPromptTests.cs
git commit -m "feat(grounding): owner-stated values per run and the static grounding prompt note" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B11: DI wiring in `Program.cs`

**Files:** Modify `src/Cortex.Contained.Agent.Host/Program.cs` (explicit construction, no attribute DI).

- [ ] **Step 1: Apply** — the grounding block replaces the `IToolEventRecorder` type registration; `Outbox`,
`GovernedOutbox` and `AgentRuntime` get the new trailing arguments:

```diff
@@ -235,7 +235,57 @@ builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Reranking.IRerankStage
 builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.KnownSecrets>();
 builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.IEventLog>(sp => sp.GetRequiredService<MessageStore>());
 builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.ToolEventPayloads>();
-builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.IToolEventRecorder, Cortex.Contained.Agent.Host.Events.ToolEventRecorder>();
+
+// --- Evidence grounding (docs/superpowers/specs/2026-11-29-evidence-grounding-design.md): in-memory evidence values,
+// labels computed at send time, content-free spans on delivery_attempted ---
+builder.Services.Configure<Cortex.Contained.Agent.Host.Events.Grounding.GroundingOptions>(
+    builder.Configuration.GetSection(Cortex.Contained.Agent.Host.Events.Grounding.GroundingOptions.SectionName));
+builder.Services.AddSingleton(_ => new Cortex.Contained.Agent.Host.Events.Grounding.GroundingMetrics());
+builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.Grounding.IEvidenceValueCache>(sp =>
+{
+    var groundingOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Events.Grounding.GroundingOptions>>();
+    return new Cortex.Contained.Agent.Host.Events.Grounding.EvidenceValueCache(
+        () => groundingOptions.CurrentValue,
+        sp.GetRequiredService<TimeProvider>(),
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.GroundingMetrics>());
+});
+builder.Services.AddSingleton(sp =>
+{
+    var groundingOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Events.Grounding.GroundingOptions>>();
+    return new Cortex.Contained.Agent.Host.Events.Grounding.EvidenceCapture(
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.IEvidenceValueCache>(),
+        () => groundingOptions.CurrentValue,
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone,
+        sp.GetRequiredService<TimeProvider>(),
+        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Events.Grounding.EvidenceCapture>>(),
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.GroundingMetrics>());
+});
+builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.Grounding.IGroundingChecker>(sp =>
+{
+    var groundingOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Events.Grounding.GroundingOptions>>();
+    return new Cortex.Contained.Agent.Host.Events.Grounding.GroundingChecker(
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.IEvidenceValueCache>(),
+        () => groundingOptions.CurrentValue,
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone,
+        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Events.Grounding.GroundingChecker>>(),
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.GroundingMetrics>());
+});
+builder.Services.AddSingleton(sp =>
+{
+    var groundingOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Events.Grounding.GroundingOptions>>();
+    return new Cortex.Contained.Agent.Host.Outbound.DeliveryGrounding(
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.IGroundingChecker>(),
+        () => groundingOptions.CurrentValue,
+        sp.GetRequiredService<TimeProvider>(),
+        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.DeliveryGrounding>>(),
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.GroundingMetrics>());
+});
+builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.IToolEventRecorder>(sp => new Cortex.Contained.Agent.Host.Events.ToolEventRecorder(
+    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventLog>(),
+    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.ToolEventPayloads>(),
+    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Events.ToolEventRecorder>>(),
+    sp.GetRequiredService<IStorageState>(),
+    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.EvidenceCapture>()));
 builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Events.DeliveryRecorder>();
 builder.Services.Configure<Cortex.Contained.Agent.Host.Agent.ReplyRuleOptions>(
     builder.Configuration.GetSection(Cortex.Contained.Agent.Host.Agent.ReplyRuleOptions.SectionName));
@@ -284,7 +334,8 @@ builder.Services.AddSingleton(sp =>
         sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Outbox>>(),
         sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.DeliveryRecorder>(),
         sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.OutboundPolicy>(),
-        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.OutboundMetrics>());
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.OutboundMetrics>(),
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.DeliveryGrounding>());
 });
 // --- Proactivity governance (docs/superpowers/specs/2026-11-29-proactivity-governance-design.md): quiet hours,
 // budgets, urgency and digests in front of the outbox. Producers get the governed IOutbox; the digest release and the
@@ -361,7 +412,8 @@ builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.IOutbox>(sp =
         sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.GovernedOutbox>>(),
         sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyEventRecorder>(),
         sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.IMuteRuleStore>(),
-        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMetrics>());
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMetrics>(),
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.DeliveryGrounding>());
 });
 builder.Services.AddSingleton(sp =>
 {
@@ -1369,7 +1431,8 @@ builder.Services.AddSingleton(sp =>
         replyOutcomes: sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.ReplyOutcomeRecorder>(),
         notificationsGoverned: () =>
             sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>().Current.Enabled
-            && sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>().CurrentValue.Enabled));
+            && sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>().CurrentValue.Enabled,
+        evidenceCapture: sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.Grounding.EvidenceCapture>()));
 builder.Services.AddSingleton<IAgentRuntime>(sp => sp.GetRequiredService<AgentRuntime>());
 
 // Bootstrap context store removed — replaced by self-notes
```

- [ ] **Step 2: Build the solution** — `dotnet build cortex-contained.sln --nologo -v q`: 0 warnings, 0 errors.

- [ ] **Step 3: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Program.cs
git commit -m "feat(grounding): wire evidence capture, checker and delivery grounding" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B12: Part B related tests

- [ ] Run `dotnet test tests\Cortex.Contained.Agent.Host.Tests --nologo -v q --filter "FullyQualifiedName~Grounding|FullyQualifiedName~OutboxTests|FullyQualifiedName~ToolRegistryEventTests|FullyQualifiedName~GovernedOutboxTests|FullyQualifiedName~NotifyQueueStoreTests|FullyQualifiedName~DeliveryRecorderTests|FullyQualifiedName~CurrentTimeStampPromptTests"` — all green.
- [ ] Run the whole project once: `dotnet test tests\Cortex.Contained.Agent.Host.Tests --nologo -v q` — all green.

---

## Part C — rendering

### Task C1: Delivery reports show the labels

**Files:** Modify `src/Cortex.Contained.Agent.Host/Events/DeliveryReport.cs`,
`src/Cortex.Contained.Agent.Host/Events/DeliveryReportBuilder.cs`,
`src/Cortex.Contained.Agent.Host/Events/DeliveryReportRenderer.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/DeliveryReportBuilderTests.cs`.

- [ ] **Step 1: Write the failing tests** — add `using Cortex.Contained.Agent.Host.Events.Grounding;` and append:

```csharp
    [Fact]
    public async Task BuildAsync_LabelledSend_ResolvesValuesFromTheDeliveredText()
    {
        const string text = "You slept 7h47m, score 92%";
        var grounding = GroundingSpanCodec.Encode(new GroundingResult
        {
            Spans =
            [
                new GroundingSpan(10, 5, GroundingValueKind.Duration, GroundingStatus.Grounded, "ev_fit"),
                new GroundingSpan(23, 3, GroundingValueKind.Percent, GroundingStatus.Ungrounded, null),
            ],
            TextSha = GroundingResult.ShaOf(text),
            Grounded = 1,
            Ungrounded = 1,
        });
        await this.recorder.AttemptAsync(new OutboxEventInfo("ob_l", "op_l", "proactive", 1), "discord-dm", "proactive", grounding, messageRowId: 5, CancellationToken.None);

        var report = await this.builder.BuildAsync(new ProactiveMessageRecord { ChannelId = "discord-dm", Text = text, OperationId = "op_l" }, null, CancellationToken.None);

        Assert.Equal([new LabelledValue("7h47m", "ev_fit")], report.Grounding!.Grounded);
        Assert.Equal([new LabelledValue("92%", null)], report.Grounding.NotFound);
        Assert.Contains("not found in that run's data: \"92%\" (unverified, not necessarily wrong)", DeliveryReportRenderer.Render(report), StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildAsync_UnlabelledSend_RendersNoGroundingLine()
    {
        var attempt = await this.recorder.AttemptAsync("discord-dm", "proactive", CancellationToken.None);

        var report = await this.builder.BuildAsync(new ProactiveMessageRecord { ChannelId = "discord-dm", Text = "You slept 7h47m", OperationId = attempt.OperationId }, null, CancellationToken.None);

        Assert.Null(report.Grounding);
        Assert.DoesNotContain("Grounding", DeliveryReportRenderer.Render(report), StringComparison.Ordinal);
    }
```

- [ ] **Step 2: Run — expect a compile error** (`report.Grounding`). Filter: `Events.DeliveryReportBuilderTests`.

- [ ] **Step 3: `DeliveryReport.Grounding`**

```diff
@@ -1,3 +1,5 @@
+using Cortex.Contained.Agent.Host.Events.Grounding;
+
 namespace Cortex.Contained.Agent.Host.Events;
 
 /// <summary>One piece of evidence behind a delivery: a recorded tool result of the producing run.</summary>
@@ -45,4 +47,7 @@ public sealed record DeliveryReport
 
     /// <summary>False when the events could not be read (the report then says so).</summary>
     public bool EvidenceAvailable { get; init; } = true;
+
+    /// <summary>The send's grounding labels resolved against the delivered text, when recorded.</summary>
+    public ResolvedGrounding? Grounding { get; init; }
 }
```

- [ ] **Step 4: `DeliveryReportBuilder`** resolves the spans against `ProactiveMessageRecord.Text`

```diff
@@ -1,3 +1,4 @@
+using Cortex.Contained.Agent.Host.Events.Grounding;
 using Cortex.Contained.Agent.Host.Storage;
 using Cortex.Contained.Agent.Host.Tools;
 
@@ -28,7 +29,7 @@ public sealed partial class DeliveryReportBuilder
         {
             try
             {
-                var report = await this.FromEventsAsync(operationId, cancellationToken).ConfigureAwait(false);
+                var report = await this.FromEventsAsync(operationId, proactive.Text, cancellationToken).ConfigureAwait(false);
                 if (report is not null)
                 {
                     return report;
@@ -61,7 +62,7 @@ public sealed partial class DeliveryReportBuilder
         };
     }
 
-    private async Task<DeliveryReport?> FromEventsAsync(string operationId, CancellationToken cancellationToken)
+    private async Task<DeliveryReport?> FromEventsAsync(string operationId, string deliveredText, CancellationToken cancellationToken)
     {
         var events = await this.log.ListOperationAsync(operationId, cancellationToken).ConfigureAwait(false);
         var attempted = events.FirstOrDefault(e => e.Type == EventTypes.DeliveryAttempted);
@@ -103,6 +104,11 @@ public sealed partial class DeliveryReportBuilder
             OperationId = operationId,
             DeliveryEventId = attempted.Id,
             Evidence = evidence,
+
+            // Spans hold offsets only; the values are read from the delivered text itself.
+            Grounding = GroundingSpanCodec.Decode(attempted.Payload["grounding"]) is { } grounding
+                ? GroundingRenderer.Resolve(grounding, deliveredText)
+                : null,
         };
     }
 
```

- [ ] **Step 5: `DeliveryReportRenderer`** — the line after the evidence block

```diff
@@ -1,5 +1,6 @@
 using System.Globalization;
 using System.Text;
+using Cortex.Contained.Agent.Host.Events.Grounding;
 
 namespace Cortex.Contained.Agent.Host.Events;
 
@@ -68,6 +69,11 @@ public static class DeliveryReportRenderer
             }
         }
 
+        if (report.Grounding is { } grounding && GroundingRenderer.ReportLine(grounding) is { } groundingLine)
+        {
+            text.Append(groundingLine).Append('\n');
+        }
+
         text.Append(report.State == "acknowledged"
             ? "The message that follows is what was delivered. It is real: do not retract it, call it fabricated, or send it again."
             : "The message that follows may not have reached the user; check before relying on it.");
```

- [ ] **Step 6: Run — expect PASS**, then `--filter "FullyQualifiedName~ProactiveDeliveryTrace|FullyQualifiedName~DeliveryReport"` green.

- [ ] **Step 7: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/DeliveryReport.cs src/Cortex.Contained.Agent.Host/Events/DeliveryReportBuilder.cs src/Cortex.Contained.Agent.Host/Events/DeliveryReportRenderer.cs tests/Cortex.Contained.Agent.Host.Tests/Events/DeliveryReportBuilderTests.cs
git commit -m "feat(grounding): delivery reports label each concrete value" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C2: `event_get` resolves the labels of a delivery

**Files:** Modify `src/Cortex.Contained.Agent.Host/Events/EventRecallService.cs`,
`src/Cortex.Contained.Agent.Host/Events/EventResultRenderer.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/EventGetToolTests.cs`.

- [ ] **Step 1: Write the failing tests** — add `using Cortex.Contained.Agent.Host.Events.Grounding;` and append:

```csharp
    [Fact]
    public async Task ExecuteAsync_LabelledDelivery_ResolvesGroundingFromTheDeliveredMessage()
    {
        const string text = "You slept 7h47m, score 92%";
        var rowId = await this.h.SayAsync(text, 0, role: "assistant");
        var deliveryId = await this.AppendLabelledDeliveryAsync(text, rowId);

        var result = await this.GetAsync(deliveryId);

        Assert.Contains("grounding: (checked by the system against that run's tool results): grounded: \"7h47m\" (ev_fit)", result.Content, StringComparison.Ordinal);
        Assert.Contains("not found in that run's data: \"92%\"", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_LabelledDelivery_MessageGone_ShowsCountsOnly()
    {
        var deliveryId = await this.AppendLabelledDeliveryAsync("You slept 7h47m, score 92%", messageRowId: 999_999);

        var result = await this.GetAsync(deliveryId);

        Assert.Contains("grounding: 1 grounded, 0 from the owner, 1 not found — the delivered message is no longer stored", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("7h47m", result.Content, StringComparison.Ordinal);
    }

    private Task<string> AppendLabelledDeliveryAsync(string text, long messageRowId) =>
        this.h.Store.AppendAsync(
            new EventDraft(EventTypes.DeliveryAttempted, AuthorKinds.ScheduledTask)
            {
                RunId = "run_g",
                ChannelId = "ch",
                Payload = new JsonObject
                {
                    ["evidence"] = new JsonArray(),
                    ["messageRowId"] = messageRowId,
                    ["grounding"] = GroundingSpanCodec.Encode(new GroundingResult
                    {
                        Spans =
                        [
                            new GroundingSpan(10, 5, GroundingValueKind.Duration, GroundingStatus.Grounded, "ev_fit"),
                            new GroundingSpan(23, 3, GroundingValueKind.Percent, GroundingStatus.Ungrounded, null),
                        ],
                        TextSha = GroundingResult.ShaOf(text),
                        Grounded = 1,
                        Ungrounded = 1,
                    }),
                },
            },
            CancellationToken.None);
```

- [ ] **Step 2: Run — expect FAIL** (no `grounding:` line). Filter: `Events.EventGetToolTests`.

- [ ] **Step 3: `EventRecallService`** — read the delivered row (same snapshot, same internal-category rule)

```diff
@@ -1,3 +1,4 @@
+using System.Text.Json.Nodes;
 using Cortex.Contained.Agent.Host.History;
 using Cortex.Contained.Agent.Host.Storage;
 using Cortex.Contained.Contracts.Hub;
@@ -19,6 +20,9 @@ public sealed record EventRecallResult
     /// <summary>The causing event and the linked evidence, as far as they still exist.</summary>
     public IReadOnlyList<EventRecord> Linked { get; init; } = [];
 
+    /// <summary>The current text of the message a labelled delivery sent (resolves its grounding spans), or null.</summary>
+    public string? DeliveredText { get; init; }
+
     /// <summary>Why nothing is returned.</summary>
     public string? Error { get; init; }
 }
@@ -90,12 +94,25 @@ public sealed class EventRecallService
             }
         }
 
+        // A labelled delivery names its payload row; its text resolves the spans (gone after a purge).
+        string? deliveredText = null;
+        if (record.Type == EventTypes.DeliveryAttempted
+            && record.Payload["grounding"] is not null
+            && record.Payload["messageRowId"] is JsonValue rowValue
+            && rowValue.TryGetValue<long>(out var deliveredRowId)
+            && await snapshot.ReadByIdAsync(deliveredRowId, cancellationToken).ConfigureAwait(false) is { } delivered
+            && (delivered.Category != MessageCategory.Internal || includeInternal))
+        {
+            deliveredText = delivered.Content;
+        }
+
         return new EventRecallResult
         {
             Event = record,
             Message = row,
             MessageDeleted = record.MessageRowId is not null && row is null,
             Linked = linked,
+            DeliveredText = deliveredText,
         };
     }
 }
```

- [ ] **Step 4: `EventResultRenderer`** — the escaped `grounding:` line

```diff
@@ -2,6 +2,7 @@ using System.Globalization;
 using System.Text;
 using System.Text.Encodings.Web;
 using System.Text.Json;
+using Cortex.Contained.Agent.Host.Events.Grounding;
 using Cortex.Contained.Agent.Host.History;
 
 namespace Cortex.Contained.Agent.Host.Events;
@@ -38,6 +39,12 @@ public static class EventResultRenderer
             body.Append("  message: (the source message no longer exists)\n");
         }
 
+        if (record.Type == EventTypes.DeliveryAttempted && GroundingSpanCodec.Decode(record.Payload["grounding"]) is { } grounding)
+        {
+            var line = GroundingRenderer.EventLine(GroundingRenderer.Resolve(grounding, result.DeliveredText));
+            body.Append("  ").Append(HistoryResultRenderer.Escape(line, boundary)).Append('\n');
+        }
+
         foreach (var link in result.Linked)
         {
             body.Append("  linked: ").Append(EventLine(link, options, boundary));
```

- [ ] **Step 5: Run — expect PASS.**

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/EventRecallService.cs src/Cortex.Contained.Agent.Host/Events/EventResultRenderer.cs tests/Cortex.Contained.Agent.Host.Tests/Events/EventGetToolTests.cs
git commit -m "feat(grounding): event_get shows resolved grounding of a delivery" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C3: The sender's `send_message` result

**Files:** Modify `src/Cortex.Contained.Agent.Host/Tools/IProactiveMessageDispatcher.cs`,
`src/Cortex.Contained.Agent.Host/Tools/ProactiveMessageDispatcher.cs`,
`src/Cortex.Contained.Agent.Host/Tools/BuiltIn/SendMessageTool.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/SendMessageGovernanceTests.cs`.

- [ ] **Step 1: Write the failing test** (append):

```csharp
    [Fact]
    public async Task Execute_Delivered_AppendsTheGroundingNote()
    {
        this.dispatcher
            .DispatchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ToolExecutionContext?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<MediaAttachment>?>(), Arg.Any<OutboundKind>(), Arg.Any<NotifyHints?>())
            .Returns(new ProactiveDispatchResult { Success = true, GroundingNote = "Grounding: 1 found in this run's data." });

        var result = await this.tool.ExecuteAsync("""{"channel":"discord","text":"You slept 7h47m"}""", Context, CancellationToken.None);

        Assert.Equal("Message sent successfully Grounding: 1 found in this run's data.", result.Content);
    }
```

- [ ] **Step 2: Run — expect a compile error** (`GroundingNote`). Filter: `Governance.SendMessageGovernanceTests`.

- [ ] **Step 3: Implement**

```diff
@@ -79,4 +79,7 @@ internal sealed record ProactiveDispatchResult
     /// governed as normal). A queued/muted/expired send is still <see cref="Success"/>: the producer must not retry.
     /// </summary>
     public string? Note { get; init; }
+
+    /// <summary>Grounding labels of the sent text for the sender's tool result (<c>Grounding: 3 found …</c>), or null.</summary>
+    public string? GroundingNote { get; init; }
 }
```

```diff
@@ -110,7 +110,13 @@ internal sealed partial class ProactiveMessageDispatcher : IProactiveMessageDisp
         {
             case OutboxState.Sent or OutboxState.Delivered:
                 this.LogDispatchSucceeded(channelId, result.ConversationId);
-                return new ProactiveDispatchResult { Success = true, ConversationId = result.ConversationId, Note = result.GovernanceNote };
+                return new ProactiveDispatchResult
+                {
+                    Success = true,
+                    ConversationId = result.ConversationId,
+                    Note = result.GovernanceNote,
+                    GroundingNote = Events.Grounding.GroundingRenderer.ToolResultNote(result.Grounding, historyText),
+                };
             case OutboxState.Ambiguous:
                 this.LogDispatchFailed(channelId, "unconfirmed");
                 return new ProactiveDispatchResult
```

```diff
@@ -256,8 +256,9 @@ internal sealed class SendMessageTool : IAgentTool
 
             if (dispatchResult.Success)
             {
-                return AgentToolResult.Ok(dispatchResult.Note ?? ("Message sent successfully" +
-                              (dispatchResult.ConversationId is not null ? $" (conversation: {dispatchResult.ConversationId})" : string.Empty)));
+                var sent = dispatchResult.Note ?? ("Message sent successfully" +
+                              (dispatchResult.ConversationId is not null ? $" (conversation: {dispatchResult.ConversationId})" : string.Empty));
+                return AgentToolResult.Ok(dispatchResult.GroundingNote is { } grounding ? sent + " " + grounding : sent);
             }
 
             return AgentToolResult.Fail(dispatchResult.Error ?? "Failed to send message.");
```

- [ ] **Step 4: Run — expect PASS**, then `--filter "FullyQualifiedName~SendMessageTool"` green (unchanged text when
no labels).

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Tools/IProactiveMessageDispatcher.cs src/Cortex.Contained.Agent.Host/Tools/ProactiveMessageDispatcher.cs src/Cortex.Contained.Agent.Host/Tools/BuiltIn/SendMessageTool.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/SendMessageGovernanceTests.cs
git commit -m "feat(grounding): send_message result reports found and not-found values" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C4: State tail — `· grounded 3/4`

**Files:** Modify `src/Cortex.Contained.Agent.Host/Events/RecentDelivery.cs`,
`src/Cortex.Contained.Agent.Host/Storage/MessageStore.Events.cs` (hunks 2–3 only),
`src/Cortex.Contained.Agent.Host/Agent/Context/DeliveriesProjection.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/RecentDeliveriesTests.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Agent/Context/DeliveriesProjectionTests.cs`.

- [ ] **Step 1: Write the failing tests** — append to `DeliveriesProjectionTests.cs`:

```csharp
    [Fact]
    public async Task RenderAsync_LabelledDelivery_EndsWithGroundedCount()
    {
        this.Returns(Delivery() with { Grounding = new DeliveryGroundingCounts(3, 0, 1, Partial: false) });

        var section = await this.Projection().RenderAsync(StateTestKit.Context(), 700, CancellationToken.None);

        Assert.EndsWith("· ev_abc (3 evidence) · grounded 3/4", section!.Body, StringComparison.Ordinal);
    }
```

  and append to `RecentDeliveriesTests.cs`:

```csharp
    [Fact]
    public async Task ListRecentDeliveriesAsync_LabelledAttempt_CarriesGroundingCounts()
    {
        await this.store.AppendAsync(
            new EventDraft(EventTypes.DeliveryAttempted, AuthorKinds.ScheduledTask)
            {
                ChannelId = "discord-dm",
                OperationId = "op_g",
                Ts = T0,
                Payload = new JsonObject
                {
                    ["via"] = "proactive",
                    ["grounding"] = new JsonObject
                    {
                        ["v"] = 1,
                        ["partial"] = false,
                        ["counts"] = new JsonObject { ["grounded"] = 3, ["owner"] = 1, ["ungrounded"] = 1 },
                    },
                },
            },
            CancellationToken.None);
        await this.AttemptAsync("op_plain", T0.AddMinutes(1));

        var list = await this.store.ListRecentDeliveriesAsync(T0.AddMinutes(-1), 10, CancellationToken.None);

        Assert.Null(list[0].Grounding);
        Assert.Equal(new DeliveryGroundingCounts(3, 1, 1, Partial: false), list[1].Grounding);
    }
```

- [ ] **Step 2: Run — expect a compile error** (`DeliveryGroundingCounts`). Filter:
`FullyQualifiedName~DeliveriesProjectionTests|FullyQualifiedName~RecentDeliveriesTests`.

- [ ] **Step 3: `RecentDelivery`** — optional trailing `Grounding` + `DeliveryGroundingCounts`

```diff
@@ -24,6 +24,7 @@ public static class DeliveryStates
 /// <param name="AttemptEventId">Evidence id of the <c>delivery_attempted</c> event.</param>
 /// <param name="EvidenceCount">Tool-result evidence ids linked from the attempt.</param>
 /// <param name="State">See <see cref="DeliveryStates"/>.</param>
+/// <param name="Grounding">Label counts of the first attempt, when it was labelled.</param>
 public sealed record RecentDelivery(
     string OperationId,
     DateTimeOffset AttemptedAt,
@@ -34,4 +35,12 @@ public sealed record RecentDelivery(
     string? Producer,
     string AttemptEventId,
     int EvidenceCount,
-    string State);
+    string State,
+    DeliveryGroundingCounts? Grounding = null);
+
+/// <summary>Grounding label counts of a delivery (from <c>delivery_attempted.grounding.counts</c>).</summary>
+/// <param name="Grounded">Values found in the run's data.</param>
+/// <param name="Owner">Values stated by the owner.</param>
+/// <param name="Ungrounded">Values not found.</param>
+/// <param name="Partial">The run's evidence was incomplete.</param>
+public sealed record DeliveryGroundingCounts(int Grounded, int Owner, int Ungrounded, bool Partial);
```

- [ ] **Step 4: `MessageStore.Events.cs`** — four `json_extract` columns and the mapping (only these two hunks now;
hunks 1 and 4 belong to D1)

```diff
@@ -69,5 +70,9 @@ public sealed partial class MessageStore : IEventLog, IEventBackfillStore
                (SELECT json_extract(t.Payload, '$.delivered') FROM Events t
                  WHERE t.OperationId = a.OperationId AND t.Type = 'delivery_acknowledged'
-                 ORDER BY t.Seq DESC LIMIT 1)
+                 ORDER BY t.Seq DESC LIMIT 1),
+               json_extract(a.Payload, '$.grounding.counts.grounded'),
+               json_extract(a.Payload, '$.grounding.counts.owner'),
+               json_extract(a.Payload, '$.grounding.counts.ungrounded'),
+               json_extract(a.Payload, '$.grounding.partial')
         FROM Events a
         WHERE a.Type = 'delivery_attempted' AND a.Ts >= @since
@@ -106,5 +111,12 @@ public sealed partial class MessageStore : IEventLog, IEventBackfillStore
                 AttemptEventId: reader.GetString(0),
                 EvidenceCount: reader.GetInt32(8),
-                State: state));
+                State: state,
+                Grounding: reader.IsDBNull(11)
+                    ? null
+                    : new DeliveryGroundingCounts(
+                        reader.GetInt32(11),
+                        reader.IsDBNull(12) ? 0 : reader.GetInt32(12),
+                        reader.IsDBNull(13) ? 0 : reader.GetInt32(13),
+                        !reader.IsDBNull(14) && reader.GetInt64(14) != 0)));
         }
 
```

- [ ] **Step 5: `DeliveriesProjection.FormatLine`**

```diff
@@ -1,5 +1,6 @@
 using System.Globalization;
 using Cortex.Contained.Agent.Host.Events;
+using Cortex.Contained.Agent.Host.Events.Grounding;
 using Cortex.Contained.Agent.Host.Storage;
 using Cortex.Contained.Contracts.Config;
 using Microsoft.Extensions.Options;
@@ -74,9 +75,13 @@ public sealed class DeliveriesProjection : IStateProjection
             author += " (" + AuthorIdLabel(delivery.AuthorKind) + " " + PromptText.Sanitize(delivery.AuthorId) + ")";
         }
 
-        return string.Create(
+        var line = string.Create(
             CultureInfo.InvariantCulture,
             $"{StateTime.Clock(delivery.AttemptedAt, context.Now, context.Clock.Zone)} → {delivery.ChannelId ?? "?"} · by {author} · {delivery.State} · {delivery.AttemptEventId} ({delivery.EvidenceCount} evidence)");
+        return delivery.Grounding is { } counts
+            && GroundingRenderer.TailFragment(counts.Grounded, counts.Owner, counts.Ungrounded, counts.Partial) is { } grounding
+            ? line + " · " + grounding
+            : line;
     }
 
     private static string AuthorIdLabel(string authorKind) => authorKind switch
```

- [ ] **Step 6: Run — expect PASS.**

- [ ] **Step 7: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/RecentDelivery.cs src/Cortex.Contained.Agent.Host/Storage/MessageStore.Events.cs src/Cortex.Contained.Agent.Host/Agent/Context/DeliveriesProjection.cs tests/Cortex.Contained.Agent.Host.Tests/Events/RecentDeliveriesTests.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/Context/DeliveriesProjectionTests.cs
git commit -m "feat(grounding): state-tail deliveries show grounded counts" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C5: Digests carry re-based labels

**Files:** Modify `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyDigestComposer.cs`,
`src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyReleaser.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyDigestComposerTests.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyReleaserTests.cs`.

- [ ] **Step 1: Write the failing tests** — add `using Cortex.Contained.Agent.Host.Events.Grounding;` to both files;
append to `NotifyDigestComposerTests.cs`:

```csharp
    [Fact]
    public void Compose_LabelledItems_SpansRebasedOntoTheDigestAndCutSpansDropped()
    {
        const string first = "Rain from\n 07:00, 6°C.";
        const string second = "Slept 7h47m, score 92%";
        var items = new[]
        {
            Item("nq_a", NotifyTestKit.Winter(22, 14), "weather", first) with { Grounding = Labelled(first, "ev_w") },
            Item("nq_b", NotifyTestKit.Winter(22, 20), "sleep", second) with { Grounding = Labelled(second, "ev_s") },
        };

        var digest = NotifyDigestComposer.Compose(items, new NotifyDigestLimits(ItemChars: 16, MaxChars: 3000), NotifyTestKit.Paris);

        var grounding = digest.Grounding!;
        Assert.Equal(["07:00", "7h47m"], grounding.Spans.Select(s => digest.Text.Substring(s.Start, s.Length)));
        Assert.Equal(GroundingResult.ShaOf(digest.Text), grounding.TextSha);
        Assert.Equal(2, grounding.Omitted);
    }

    [Fact]
    public void Compose_UnlabelledItems_HaveNoGrounding()
    {
        Assert.Null(NotifyDigestComposer.Compose([Item("nq_a", NotifyTestKit.Winter(22, 14), "timer", "Stretch.")], Limits, NotifyTestKit.Paris).Grounding);
    }

    private static GroundingResult Labelled(string text, string evidenceId)
    {
        var context = new ExtractionContext(NotifyTestKit.Paris, NotifyTestKit.Winter(22));
        var values = ValueExtractor.Extract(text, context).Values;
        return GroundingMatcher.Match(text, values, [], [new EvidenceItem(evidenceId, [.. values.Select(EvidenceValue.From)])], 40, partial: false);
    }
```

  and to `NotifyReleaserTests.cs` (note: the evidence is added **after** moving the clock — the cache TTL is 6 h):

```csharp
    [Fact]
    public async Task Release_LabelledItems_DigestDeliveryCarriesRebasedGrounding()
    {
        await using var g = new OutboxHarness(withGrounding: true);
        using var releaser = new NotifyReleaser(g.Store, g.Store, g.Outbox, () => this.settings, g.Time, NotifyTestKit.Paris, NullLogger<NotifyReleaser>.Instance);
        var governed = new GovernedOutbox(g.Outbox, g.Store, g.Store, () => this.settings, () => true, g.Time, NotifyTestKit.Paris, _ => false, NullLogger<GovernedOutbox>.Instance, grounding: g.Grounding);
        var run = new RunProvenance("run_s", AuthorKinds.ScheduledTask, "t1", "discord-dm", "scheduled task t1 (\"sleep\")");
        g.Time.SetUtcNow(NotifyTestKit.Winter(23));
        g.GroundingCache.AddResult(run, "ev_fit", [new EvidenceValue(GroundingValueKind.Duration, 467)], failed: false);
        using (RunScope.Begin(run))
        {
            await governed.SendAsync(OutboxHarness.Proactive("k1", "You slept 7h47m, score 92%"), CancellationToken.None);
        }

        g.Time.SetUtcNow(NotifyTestKit.Winter(8, 1, day: 30));
        var released = await releaser.ReleaseAsync(force: false, CancellationToken.None);

        var row = await g.Store.GetOutboxAsync(released.DigestOutboxId!, CancellationToken.None);
        var attempted = (await g.Store.ListOperationAsync(row!.OperationId, CancellationToken.None)).First(e => e.Type == EventTypes.DeliveryAttempted);
        var grounding = GroundingSpanCodec.Decode(attempted.Payload["grounding"])!;
        var text = Assert.Single(g.Transport.Sent).Text;
        Assert.Equal(GroundingResult.ShaOf(text), grounding.TextSha);
        Assert.Equal(["7h47m", "92%"], grounding.Spans.Select(s => text.Substring(s.Start, s.Length)));
        Assert.Equal([GroundingStatus.Grounded, GroundingStatus.Ungrounded], grounding.Spans.Select(s => s.Status));
    }
```

- [ ] **Step 2: Run — expect a compile error** (`Grounding` on the records). Filter:
`FullyQualifiedName~NotifyDigestComposerTests|FullyQualifiedName~NotifyReleaserTests`.

- [ ] **Step 3: `NotifyDigestComposer`** — item `Grounding`, excerpt via `GroundingRebase.Flatten` (same text as
before), spans re-based at the excerpt's offset, combined result on the message

```diff
@@ -1,5 +1,6 @@
 using System.Globalization;
 using System.Text;
+using Cortex.Contained.Agent.Host.Events.Grounding;
 using Cortex.Contained.Contracts.Messages;
 
 namespace Cortex.Contained.Agent.Host.Outbound.Governance;
@@ -10,7 +11,8 @@ namespace Cortex.Contained.Agent.Host.Outbound.Governance;
 /// <param name="ProducerLabel">Who produced it.</param>
 /// <param name="Text">Its stored text.</param>
 /// <param name="Attachments">Its images, if any.</param>
-public sealed record QueuedNotification(string QueueId, DateTimeOffset QueuedAt, string ProducerLabel, string Text, IReadOnlyList<MediaAttachment>? Attachments);
+/// <param name="Grounding">Its grounding labels (computed when it was queued), if any.</param>
+public sealed record QueuedNotification(string QueueId, DateTimeOffset QueuedAt, string ProducerLabel, string Text, IReadOnlyList<MediaAttachment>? Attachments, GroundingResult? Grounding = null);
 
 /// <summary>Digest size limits.</summary>
 /// <param name="ItemChars">Characters per item excerpt.</param>
@@ -23,7 +25,8 @@ public sealed record NotifyDigestLimits(int ItemChars, int MaxChars, int MaxAtta
 /// <param name="Attachments">Newest-first images.</param>
 /// <param name="IncludedIds">Every item the digest covers (also the ones counted in <c>(+N more)</c>).</param>
 /// <param name="Omitted">Items without their own line.</param>
-public sealed record NotifyDigestMessage(string Text, IReadOnlyList<MediaAttachment> Attachments, IReadOnlyList<string> IncludedIds, int Omitted);
+/// <param name="Grounding">The items' labels re-based onto <paramref name="Text"/>; null when no item was labelled.</param>
+public sealed record NotifyDigestMessage(string Text, IReadOnlyList<MediaAttachment> Attachments, IReadOnlyList<string> IncludedIds, int Omitted, GroundingResult? Grounding = null);
 
 /// <summary>Deterministic digest text (spec §2.6; no LLM).</summary>
 public static class NotifyDigestComposer
@@ -56,15 +59,23 @@ public static class NotifyDigestComposer
 
         var lineBudget = limits.MaxChars - Footer.Length - 1 - OverflowReserve;
         var lines = 0;
+        var spans = new List<GroundingSpan>();
         foreach (var item in ordered)
         {
-            var line = $"• {Clock(item.QueuedAt, zone)} · {Flatten(item.ProducerLabel, MaxLabelChars)} — {Flatten(item.Text, limits.ItemChars)}";
+            var prefix = $"• {Clock(item.QueuedAt, zone)} · {Flatten(item.ProducerLabel, MaxLabelChars)} — ";
+            var excerpt = GroundingRebase.Flatten(item.Text, limits.ItemChars);
+            var line = prefix + excerpt.Text;
             var isLast = lines == ordered.Count - 1;
             if (text.Length + 1 + line.Length > lineBudget + (isLast ? OverflowReserve : 0))
             {
                 break;
             }
 
+            if (item.Grounding is { } grounding)
+            {
+                spans.AddRange(GroundingRebase.Rebase(grounding, excerpt, text.Length + 1 + prefix.Length));
+            }
+
             text.Append('\n').Append(line);
             lines++;
         }
@@ -81,7 +92,10 @@ public static class NotifyDigestComposer
             .SelectMany(item => (IEnumerable<MediaAttachment>?)item.Attachments ?? Enumerable.Empty<MediaAttachment>())
             .Take(limits.MaxAttachments)
             .ToList();
-        return new NotifyDigestMessage(text.ToString(), attachments, ordered.Select(item => item.QueueId).ToList(), omitted);
+        var digestText = text.ToString();
+        var labelled = ordered.Where(item => item.Grounding is not null).Select(item => item.Grounding!).ToList();
+        var digestGrounding = labelled.Count == 0 ? null : GroundingRebase.Combine(labelled, spans, digestText);
+        return new NotifyDigestMessage(digestText, attachments, ordered.Select(item => item.QueueId).ToList(), omitted, digestGrounding);
     }
 
     private static string Clock(DateTimeOffset instant, TimeZoneInfo zone) =>
```

- [ ] **Step 4: `NotifyReleaser`** — decode `GroundingJson`, pass the digest's labels as `OutboundRequest.Grounding`

```diff
@@ -1,6 +1,7 @@
 using System.Security.Cryptography;
 using System.Text;
 using Cortex.Contained.Agent.Host.Events;
+using Cortex.Contained.Agent.Host.Events.Grounding;
 using Cortex.Contained.Contracts.Hub;
 
 namespace Cortex.Contained.Agent.Host.Outbound.Governance;
@@ -154,7 +155,7 @@ public sealed partial class NotifyReleaser : IDisposable
                 continue;
             }
 
-            items.Add(new QueuedNotification(row.Id, row.CreatedAt, row.ProducerLabel ?? row.ProducerKind, text, NotifyQueueRow.DeserializeAttachments(row.AttachmentsJson)));
+            items.Add(new QueuedNotification(row.Id, row.CreatedAt, row.ProducerLabel ?? row.ProducerKind, text, NotifyQueueRow.DeserializeAttachments(row.AttachmentsJson), GroundingSpanCodec.Deserialize(row.GroundingJson)));
             included.Add(row);
         }
 
@@ -182,6 +183,7 @@ public sealed partial class NotifyReleaser : IDisposable
                 Attachments = digest.Attachments.Count > 0 ? digest.Attachments : null,
                 CorrelationId = Guid.NewGuid().ToString("N"),
                 Category = MessageCategory.Proactive,
+                Grounding = digest.Grounding,
             },
             CancellationToken.None).ConfigureAwait(false);
         var digestId = sent.OutboxId ?? sent.OperationId ?? "passthrough";
```

- [ ] **Step 5: Run — expect PASS**, then `--filter "FullyQualifiedName~Outbound.Governance"` green (existing digest
texts unchanged).

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyDigestComposer.cs src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyReleaser.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyDigestComposerTests.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyReleaserTests.cs
git commit -m "feat(grounding): digests re-base their items' labels" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C6: End-to-end — the canonical sleep summary

**Files:** Create `tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingEndToEndTests.cs` (real
`MessageStore`, real `ToolRegistry` + `ToolEventRecorder` + `EvidenceCapture`, real `Outbox` via `OutboxHarness`, real
`ProactiveMessageDispatcher` and `DeliveryReportBuilder`; the tool is a substitute returning Fitbit-like JSON with
minutes asleep and start time, no score).

- [ ] **Step 1: Write the test**

```csharp
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Events.Grounding;

/// <summary>The canonical case (spec §0): a scheduled task reads Fitbit data and sends a sleep summary.</summary>
public sealed class GroundingEndToEndTests : IAsyncDisposable
{
    private const string Fitbit = """{"sleep":[{"dateOfSleep":"2026-11-29","startTime":"2026-11-29T23:10:00.000","minutesAsleep":467,"timeInBed":503}]}""";
    private const string Summary = "You slept 7h47m and fell asleep at 23:10, sleep score 92%";
    private static readonly RunProvenance Run = new("run_sleep", AuthorKinds.ScheduledTask, "t_42", "discord-dm", "scheduled task t_42 (\"sleep-chart\")");

    private readonly OutboxHarness h = new(withGrounding: true);
    private readonly ToolRegistry registry;
    private readonly ProactiveMessageDispatcher dispatcher;
    private readonly KnownSecrets secrets = new();

    public GroundingEndToEndTests()
    {
        this.secrets.Load(new LlmCredentials { Providers = [] });
        var capture = new EvidenceCapture(this.h.GroundingCache, () => this.h.GroundingOptions, NotifyZone, this.h.Time, NullLogger<EvidenceCapture>.Instance);
        var fitbit = Substitute.For<IAgentTool>();
        fitbit.Name.Returns("run_command");
        fitbit.ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>()).Returns(AgentToolResult.Ok(Fitbit));
        this.registry = new ToolRegistry(
            [fitbit],
            new ActiveChannelStore(),
            NullLogger<ToolRegistry>.Instance,
            eventRecorder: new ToolEventRecorder(this.h.Store, new ToolEventPayloads(this.secrets), NullLogger<ToolEventRecorder>.Instance, evidence: capture));
        this.dispatcher = new ProactiveMessageDispatcher(this.h.Outbox, NullLogger<ProactiveMessageDispatcher>.Instance);
    }

    private static TimeZoneInfo NotifyZone => TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    [Fact]
    public async Task ScheduledSleepSummary_ReportGroundsTwoValuesAndFlagsTheScore()
    {
        var context = new ToolExecutionContext { ConversationId = "scheduled-t_42", ChannelId = "discord-dm", ToolCallId = "call_2", ToolRound = 1 };
        AgentToolResult tool;
        ProactiveDispatchResult sent;
        using (RunScope.Begin(Run))
        {
            tool = await this.registry.ExecuteAsync(new LlmToolCall { Id = "call_1", Name = "run_command", Arguments = "{\"command\":\"fbsync\"}" }, context, CancellationToken.None);
            sent = await this.dispatcher.DispatchAsync("discord-dm", Summary, context, CancellationToken.None);
        }

        var record = Assert.Single(context.ProactiveMessages.Collected);
        var report = await new DeliveryReportBuilder(this.h.Store, NullLogger<DeliveryReportBuilder>.Instance).BuildAsync(record, Run, CancellationToken.None);
        var rendered = DeliveryReportRenderer.Render(report);

        Assert.Contains($"grounded: \"7h47m\" ({tool.EvidenceId}), \"23:10\" ({tool.EvidenceId})", rendered, StringComparison.Ordinal);
        Assert.Contains("not found in that run's data: \"92%\" (unverified, not necessarily wrong)", rendered, StringComparison.Ordinal);
        Assert.Equal("Grounding: 2 found in this run's data; not found: \"92%\" (unverified — check before repeating).", sent.GroundingNote);
    }

    [Fact]
    public async Task ScheduledSleepSummary_EventsHoldNoValues_AndAPurgeLeavesNothingToResolve()
    {
        var context = new ToolExecutionContext { ConversationId = "scheduled-t_42", ChannelId = "discord-dm", ToolCallId = "call_2", ToolRound = 1 };
        using (RunScope.Begin(Run))
        {
            await this.registry.ExecuteAsync(new LlmToolCall { Id = "call_1", Name = "run_command", Arguments = "{}" }, context, CancellationToken.None);
            await this.dispatcher.DispatchAsync("discord-dm", Summary, context, CancellationToken.None);
        }

        var events = await this.h.Store.ListRunAsync(Run.RunId, CancellationToken.None);
        Assert.All(events, e => Assert.DoesNotContain("7h47m", e.Payload.ToJsonString(), StringComparison.Ordinal));
        Assert.All(events, e => Assert.DoesNotContain("minutesAsleep", e.Payload.ToJsonString(), StringComparison.Ordinal));
        var attempted = Assert.Single(events, e => e.Type == EventTypes.DeliveryAttempted);
        var rowId = (long)attempted.Payload["messageRowId"]!;

        await this.h.Store.DeleteChannelMessagesAsync("discord-dm");

        Assert.Null(await this.h.Store.GetOutboxPayloadTextAsync(rowId, CancellationToken.None));
        Assert.DoesNotContain(await this.h.Store.GetMessagesAsync("discord-dm", visibility: MessageVisibility.All), m => m.Content.Contains("7h47m", StringComparison.Ordinal));
    }
}
```

- [ ] **Step 2: Run — expect PASS** (all parts are in place; if it fails, the failing assertion names the broken
link). Filter: `Events.Grounding.GroundingEndToEndTests`.

- [ ] **Step 3: Commit**

```powershell
git add tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingEndToEndTests.cs
git commit -m "test(grounding): scheduled sleep summary end to end, content-free events, purge" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C7: Part C related tests

- [ ] `dotnet test tests\Cortex.Contained.Agent.Host.Tests --nologo -v q --filter "FullyQualifiedName~Grounding|FullyQualifiedName~DeliveryReport|FullyQualifiedName~EventGetToolTests|FullyQualifiedName~SendMessage|FullyQualifiedName~DeliveriesProjectionTests|FullyQualifiedName~RecentDeliveriesTests|FullyQualifiedName~NotifyDigestComposerTests|FullyQualifiedName~NotifyReleaserTests|FullyQualifiedName~ProactiveDeliveryTrace"` — all green.
- [ ] Whole project once — all green.

---

## Part D — replies flag, reviewer signal, docs

### Task D1: Reply labels in the state tail (flag `replies`, default off)

**Files:** Modify `src/Cortex.Contained.Agent.Host/Events/IEventLog.cs`,
`src/Cortex.Contained.Agent.Host/Storage/MessageStore.Events.cs` (hunks 1 and 4),
`src/Cortex.Contained.Agent.Host/Program.cs` (hunk 4); create
`src/Cortex.Contained.Agent.Host/Agent/Context/ReplyGroundingProjection.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Agent/Context/ReplyGroundingProjectionTests.cs`; modify
`tests/Cortex.Contained.Agent.Host.Tests/Events/RecentDeliveriesTests.cs`.

Replies are already labelled by `DeliveryGrounding` when `Agent:Grounding:Replies=true` (B4/B7); this task shows the
last reply's not-found values in the tail. History bytes are never changed.

- [ ] **Step 1: Write the failing tests** — create the projection tests:

```csharp
using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Outbound;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class ReplyGroundingProjectionTests
{
    private const string Reply = "You slept 7h47m, score 92%";
    private readonly IEventLog events = Substitute.For<IEventLog>();
    private readonly IOutboxStore messages = Substitute.For<IOutboxStore>();
    private GroundingOptions options = new() { Replies = true };

    private ReplyGroundingProjection Projection() => new(this.events, this.messages, () => this.options, StateTestKit.Options());

    private void LastReply(int ungrounded, string? storedText = Reply)
    {
        var result = new GroundingResult
        {
            Spans =
            [
                new GroundingSpan(10, 5, GroundingValueKind.Duration, GroundingStatus.Grounded, "ev_1"),
                new GroundingSpan(23, 3, GroundingValueKind.Percent, ungrounded > 0 ? GroundingStatus.Ungrounded : GroundingStatus.Grounded, ungrounded > 0 ? null : "ev_1"),
            ],
            TextSha = GroundingResult.ShaOf(Reply),
            Grounded = 2 - ungrounded,
            Ungrounded = ungrounded,
        };
        this.events.GetLastReplyGroundingAsync("discord-dm", Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new LastReplyGrounding(GroundingSpanCodec.Encode(result), 7));
        this.messages.GetOutboxPayloadTextAsync(7, Arg.Any<CancellationToken>()).Returns(storedText);
    }

    [Fact]
    public async Task RenderAsync_LastReplyHadValuesNotFound_SaysWhich()
    {
        this.LastReply(ungrounded: 1);

        var section = await this.Projection().RenderAsync(StateTestKit.Context(), 200, CancellationToken.None);

        Assert.Equal("your last reply: 1 value not found in evidence (\"92%\")", section!.Body);
    }

    [Fact]
    public async Task RenderAsync_AllFound_IsSilent()
    {
        this.LastReply(ungrounded: 0);

        Assert.Null(await this.Projection().RenderAsync(StateTestKit.Context(), 200, CancellationToken.None));
    }

    [Fact]
    public async Task RenderAsync_MessagePurged_IsSilent()
    {
        this.LastReply(ungrounded: 1, storedText: null);

        Assert.Null(await this.Projection().RenderAsync(StateTestKit.Context(), 200, CancellationToken.None));
    }

    [Fact]
    public async Task RenderAsync_RepliesOff_DoesNotQuery()
    {
        this.options = new GroundingOptions { Replies = false };

        Assert.Null(await this.Projection().RenderAsync(StateTestKit.Context(), 200, CancellationToken.None));
        await this.events.DidNotReceiveWithAnyArgs().GetLastReplyGroundingAsync(default!, default, default);
    }
}
```

  add `using Cortex.Contained.Agent.Host.Events.Grounding;` to `RecentDeliveriesTests.cs` and append the store test
  and its helper (the helper is also used by D2):

```csharp
    [Fact]
    public async Task GetLastReplyGroundingAsync_ReturnsTheNewestLabelledReply()
    {
        await this.AttemptAsync("op_plain", T0, via: "reply", authorKind: AuthorKinds.Main, authorId: null);
        await this.AppendReplyAsync("op_old", T0.AddMinutes(1), ungrounded: 2, rowId: 3);
        await this.AppendReplyAsync("op_new", T0.AddMinutes(2), ungrounded: 1, rowId: 4);

        var last = await this.store.GetLastReplyGroundingAsync("discord-dm", T0.AddMinutes(-1), CancellationToken.None);

        Assert.Equal(4, last!.MessageRowId);
        Assert.Equal(1, GroundingSpanCodec.Decode(last.Grounding)!.Ungrounded);
    }
```

```csharp
    private Task<string> AppendReplyAsync(string op, DateTimeOffset at, int ungrounded, long rowId) =>
        this.store.AppendAsync(
            new EventDraft(EventTypes.DeliveryAttempted, AuthorKinds.Main)
            {
                ChannelId = "discord-dm",
                OperationId = op,
                Ts = at,
                Payload = new JsonObject
                {
                    ["via"] = "reply",
                    ["messageRowId"] = rowId,
                    ["grounding"] = GroundingSpanCodec.Encode(new GroundingResult { Spans = [], TextSha = "0123456789abcdef", Grounded = 1, Ungrounded = ungrounded }),
                },
            },
            CancellationToken.None);
```

- [ ] **Step 2: Run — expect a compile error.** Filter:
`FullyQualifiedName~ReplyGroundingProjectionTests|FullyQualifiedName~RecentDeliveriesTests`.

- [ ] **Step 3: `IEventLog`** — the query and its record

```diff
@@ -1,3 +1,5 @@
+using System.Text.Json.Nodes;
+
 namespace Cortex.Contained.Agent.Host.Events;
 
 /// <summary>
@@ -29,4 +31,15 @@ public interface IEventLog
     /// excluding ordinary replies of the main agent (<c>via=reply</c> by <c>main</c>), which are already in history.
     /// </summary>
     Task<IReadOnlyList<RecentDelivery>> ListRecentDeliveriesAsync(DateTimeOffset since, int limit, CancellationToken cancellationToken);
+
+    /// <summary>
+    /// The newest labelled reply (<c>delivery_attempted</c> with <c>via=reply</c> and a <c>grounding</c> payload) on
+    /// <paramref name="channelId"/> at or after <paramref name="since"/>, or null.
+    /// </summary>
+    Task<LastReplyGrounding?> GetLastReplyGroundingAsync(string channelId, DateTimeOffset since, CancellationToken cancellationToken);
 }
+
+/// <summary>The grounding labels of a reply and the payload row they resolve against.</summary>
+/// <param name="Grounding">The <c>delivery_attempted.grounding</c> payload.</param>
+/// <param name="MessageRowId">The reply's <c>Messages</c> row, when recorded.</param>
+public sealed record LastReplyGrounding(JsonObject Grounding, long? MessageRowId);
```

- [ ] **Step 4: `MessageStore.Events.cs`** — `using System.Text.Json.Nodes;` and the implementation

```diff
@@ -3,4 +3,5 @@ using System.Text;
 using System.Text.Encodings.Web;
 using System.Text.Json;
+using System.Text.Json.Nodes;
 using Cortex.Contained.Agent.Host.Events;
 using Cortex.Contained.Agent.Host.History;
@@ -112,4 +124,30 @@ public sealed partial class MessageStore : IEventLog, IEventBackfillStore
     }
 
+    /// <inheritdoc />
+    public async Task<LastReplyGrounding?> GetLastReplyGroundingAsync(string channelId, DateTimeOffset since, CancellationToken cancellationToken)
+    {
+        ArgumentException.ThrowIfNullOrWhiteSpace(channelId);
+        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
+        await using var cmd = connection.CreateCommand();
+        cmd.CommandText = """
+            SELECT json_extract(Payload, '$.grounding'), json_extract(Payload, '$.messageRowId')
+            FROM Events
+            WHERE ChannelId = @channel AND Ts >= @since AND Type = 'delivery_attempted'
+              AND json_extract(Payload, '$.via') = 'reply' AND json_extract(Payload, '$.grounding') IS NOT NULL
+            ORDER BY Seq DESC
+            LIMIT 1;
+            """;
+        cmd.Parameters.AddWithValue("@channel", channelId);
+        cmd.Parameters.AddWithValue("@since", SqliteDateTimeText.Format(since));
+        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
+        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
+            || JsonNode.Parse(reader.GetString(0)) is not JsonObject grounding)
+        {
+            return null;
+        }
+
+        return new LastReplyGrounding(grounding, reader.IsDBNull(1) ? null : reader.GetInt64(1));
+    }
+
     /// <inheritdoc />
     public async Task<long> ReadPurgeGenerationAsync(CancellationToken cancellationToken)
```

- [ ] **Step 5: Create the projection** (order 21, budget 200)

```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Events.Grounding;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Config;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>
/// With <c>Agent:Grounding:Replies</c> on: one line when this conversation's last labelled reply stated values that
/// were not found in evidence (grounding spec §6), e.g. <c>your last reply: 1 value not found in evidence ("92%")</c>.
/// History bytes are never changed; nothing is shown while storage is locked or every value was found.
/// </summary>
public sealed class ReplyGroundingProjection : IStateProjection
{
    private readonly IEventLog events;
    private readonly IOutboxStore messages;
    private readonly Func<GroundingOptions> grounding;
    private readonly IOptionsMonitor<StateSnapshotConfig> options;
    private readonly IStorageState? storage;

    /// <summary>Creates the projection; with <paramref name="storage"/> it never waits for a storage key.</summary>
    public ReplyGroundingProjection(IEventLog events, IOutboxStore messages, Func<GroundingOptions> grounding, IOptionsMonitor<StateSnapshotConfig> options, IStorageState? storage = null)
    {
        this.events = events;
        this.messages = messages;
        this.grounding = grounding;
        this.options = options;
        this.storage = storage;
    }

    /// <inheritdoc />
    public string Name => "reply_grounding";

    /// <inheritdoc />
    public int Order => 21;

    /// <inheritdoc />
    public int BudgetChars => 200;

    /// <inheritdoc />
    public async ValueTask<StateSection?> RenderAsync(StateContext context, int budgetChars, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var settings = this.grounding();
        if (!settings.Enabled || !settings.Replies || context.ChannelId is not { } channel || this.storage is { CanServeWithoutWaiting: false })
        {
            return null;
        }

        var since = context.Now.AddHours(-this.options.CurrentValue.RecentHours);
        var last = await this.events.GetLastReplyGroundingAsync(channel, since, cancellationToken).ConfigureAwait(false);
        if (last is null || GroundingSpanCodec.Decode(last.Grounding) is not { Ungrounded: > 0 } result || last.MessageRowId is not { } rowId)
        {
            return null;
        }

        var text = await this.messages.GetOutboxPayloadTextAsync(rowId, cancellationToken).ConfigureAwait(false);
        if (GroundingRenderer.ReplyTailLine(GroundingRenderer.Resolve(result, text)) is not { } line)
        {
            return null;
        }

        return new StateSection(this.Name, line.Length > budgetChars ? line[..budgetChars] : line, 0);
    }
}
```

- [ ] **Step 6: Register it in `Program.cs`** (after `DeliveriesProjection`)

```diff
@@ -1303,6 +1355,16 @@ builder.Services.AddSingleton<IStateProjection>(sp => new DeliveriesProjection(
     sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventLog>(),
     sp.GetRequiredService<IOptionsMonitor<StateSnapshotConfig>>(),
     sp.GetRequiredService<IStorageState>()));
+builder.Services.AddSingleton<IStateProjection>(sp =>
+{
+    var groundingOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Events.Grounding.GroundingOptions>>();
+    return new ReplyGroundingProjection(
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventLog>(),
+        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutboxStore>(),
+        () => groundingOptions.CurrentValue,
+        sp.GetRequiredService<IOptionsMonitor<StateSnapshotConfig>>(),
+        sp.GetRequiredService<IStorageState>());
+});
 builder.Services.AddSingleton<IStateProjection>(sp => new NotificationsProjection(
     sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyStatusReader>(),
     sp.GetRequiredService<IStorageState>()));
```

- [ ] **Step 7: Run — expect PASS.** Build the solution — 0 warnings.

- [ ] **Step 8: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/IEventLog.cs src/Cortex.Contained.Agent.Host/Storage/MessageStore.Events.cs src/Cortex.Contained.Agent.Host/Agent/Context/ReplyGroundingProjection.cs src/Cortex.Contained.Agent.Host/Program.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/Context/ReplyGroundingProjectionTests.cs tests/Cortex.Contained.Agent.Host.Tests/Events/RecentDeliveriesTests.cs
git commit -m "feat(grounding): state-tail line for a reply with values not found (replies flag)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task D2: Consolidation reviewer signal (final increment)

**Files:** Modify `src/Cortex.Contained.Agent.Host/Events/IEventQuery.cs`,
`src/Cortex.Contained.Agent.Host/Storage/MessageStore.Consolidation.cs`,
`src/Cortex.Contained.Agent.Host/Consolidation/RuleReviewStep.cs`,
`src/Cortex.Contained.Agent.Host/Consolidation/ReviewTranscript.cs`,
`src/Cortex.Contained.Agent.Host/Consolidation/ReviewPrompts.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Consolidation/RuleReviewStepTests.cs`,
`tests/Cortex.Contained.Agent.Host.Tests/Events/RecentDeliveriesTests.cs`.

- [ ] **Step 1: Write the failing tests** — `RuleReviewStepTests.cs` (using, constructor stub for the new query, two
tests):

```diff
@@ -2,6 +2,7 @@ using System.Text.Json.Nodes;
 using Cortex.Contained.Agent.Host.Agent;
 using Cortex.Contained.Agent.Host.Consolidation;
 using Cortex.Contained.Agent.Host.Events;
+using Cortex.Contained.Agent.Host.Events.Grounding;
 using Cortex.Contained.Agent.Host.Memory;
 using Cortex.Contained.Agent.Host.Storage;
 using Microsoft.Data.Sqlite;
@@ -35,6 +36,8 @@ public sealed class RuleReviewStepTests : IDisposable
             });
         this.events.ListByTypesAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
             .Returns(new List<EventRecord>());
+        this.events.ListUngroundedDeliveriesAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
+            .Returns(new List<EventRecord>());
         this.store.AddLessonsAsync(Arg.Do<IReadOnlyList<RuleLesson>>(this.lessons.AddRange), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
         this.llm.Answer((system, _) => system.StartsWith(ReviewPrompts.ReviewerMarker, StringComparison.Ordinal) ? this.reviewerAnswer : null);
     }
@@ -171,4 +174,34 @@ public sealed class RuleReviewStepTests : IDisposable
 
         Assert.Equal(relevant, RuleReviewStep.IsRelevantSignal(signal));
     }
+
+    [Fact]
+    public async Task UngroundedDeliveries_ReachTheReviewerAsSignals()
+    {
+        using var activity = new FakeActivity();
+        var signal = new EventRecord(
+            9, "ev_sig", ConsolidationTestKit.Local(29, 7), EventTypes.DeliveryAttempted, AuthorKinds.ScheduledTask, "t_42", "discord-dm", "run_1", null, null, "op_1",
+            new JsonObject
+            {
+                ["kind"] = "proactive",
+                ["grounding"] = GroundingSpanCodec.Encode(new GroundingResult { Spans = [], TextSha = "0123456789abcdef", Grounded = 2, Ungrounded = 1 }),
+            });
+        this.events.ListUngroundedDeliveriesAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
+            .Returns(new List<EventRecord> { signal });
+
+        await this.Step().RunAsync(Context(activity), CancellationToken.None);
+
+        Assert.Contains(this.llm.Requests, request => (request.Messages[^1].Content ?? string.Empty).Contains("[ev_sig signal delivery_attempted 07:00] kind=proactive author=scheduled_task/t_42 grounded=2 owner=0 not_found=1", StringComparison.Ordinal));
+    }
+
+    [Theory]
+    [InlineData(1, true)]
+    [InlineData(0, false)]
+    public void IsRelevantSignal_DeliveryWithValuesNotFound(int ungrounded, bool relevant)
+    {
+        var signal = new EventRecord(1, "ev_a", ConsolidationTestKit.Local(29, 9), EventTypes.DeliveryAttempted, AuthorKinds.ScheduledTask, null, null, null, null, null, null,
+            new JsonObject { ["grounding"] = GroundingSpanCodec.Encode(new GroundingResult { Spans = [], TextSha = "0123456789abcdef", Ungrounded = ungrounded }) });
+
+        Assert.Equal(relevant, RuleReviewStep.IsRelevantSignal(signal));
+    }
 }
```

  and append the store test to `RecentDeliveriesTests.cs` (before the `AppendReplyAsync` helper added in D1):

```csharp
    [Fact]
    public async Task ListUngroundedDeliveriesAsync_OnlyFirstAttemptsWithValuesNotFound()
    {
        await this.AppendReplyAsync("op_bad", T0, ungrounded: 1, rowId: 3);
        await this.AppendReplyAsync("op_good", T0.AddMinutes(1), ungrounded: 0, rowId: 4);
        await this.AttemptAsync("op_plain", T0.AddMinutes(2));

        var list = await this.store.ListUngroundedDeliveriesAsync(T0.AddMinutes(-1), T0.AddHours(1), 10, CancellationToken.None);

        Assert.Equal(["op_bad"], list.Select(e => e.OperationId));
    }
```

- [ ] **Step 2: Run — expect a compile error.** Filter:
`FullyQualifiedName~RuleReviewStepTests|FullyQualifiedName~RecentDeliveriesTests|FullyQualifiedName~ReviewTranscriptTests`.

- [ ] **Step 3: `IEventQuery`**

```diff
@@ -8,4 +8,10 @@ public interface IEventQuery
     /// newest first, at most <paramref name="limit"/>.
     /// </summary>
     Task<IReadOnlyList<EventRecord>> ListByTypesAsync(IReadOnlyCollection<string> types, DateTimeOffset rangeStart, DateTimeOffset rangeEnd, int limit, CancellationToken cancellationToken);
+
+    /// <summary>
+    /// First attempts (<c>delivery_attempted</c>, attempt 1 or none) with <c>grounding.counts.ungrounded &gt; 0</c> and
+    /// <paramref name="rangeStart"/> ≤ Ts &lt; <paramref name="rangeEnd"/>, newest first, at most <paramref name="limit"/>.
+    /// </summary>
+    Task<IReadOnlyList<EventRecord>> ListUngroundedDeliveriesAsync(DateTimeOffset rangeStart, DateTimeOffset rangeEnd, int limit, CancellationToken cancellationToken);
 }
```

- [ ] **Step 4: `MessageStore.Consolidation.cs`**

```diff
@@ -64,6 +64,38 @@ public sealed partial class MessageStore : IEventQuery, IOwnerMessageClock, IRev
         return result;
     }
 
+    /// <inheritdoc />
+    public async Task<IReadOnlyList<EventRecord>> ListUngroundedDeliveriesAsync(DateTimeOffset rangeStart, DateTimeOffset rangeEnd, int limit, CancellationToken cancellationToken)
+    {
+        var result = new List<EventRecord>();
+        if (limit <= 0)
+        {
+            return result;
+        }
+
+        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
+        await using var cmd = connection.CreateCommand();
+        cmd.CommandText = """
+            SELECT Seq, Id, Ts, Type, AuthorKind, AuthorId, ChannelId, RunId, CausationId, MessageRowId, OperationId, Payload
+            FROM Events
+            WHERE Type = 'delivery_attempted' AND Ts >= @from AND Ts < @to
+              AND COALESCE(json_extract(Payload, '$.grounding.counts.ungrounded'), 0) > 0
+              AND COALESCE(json_extract(Payload, '$.attempt'), 1) = 1
+            ORDER BY Ts DESC, Seq DESC
+            LIMIT @limit;
+            """;
+        cmd.Parameters.AddWithValue("@from", SqliteDateTimeText.Format(rangeStart));
+        cmd.Parameters.AddWithValue("@to", SqliteDateTimeText.Format(rangeEnd));
+        cmd.Parameters.AddWithValue("@limit", limit);
+        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
+        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
+        {
+            result.Add(HistorySourceSnapshot.ReadEvent(reader));
+        }
+
+        return result;
+    }
+
     /// <inheritdoc />
     public async Task<DateTimeOffset?> GetLastOwnerMessageAtAsync(CancellationToken cancellationToken)
     {
```

- [ ] **Step 5: `RuleReviewStep`** — cap, relevance, merged query

```diff
@@ -2,6 +2,7 @@ using System.Collections.Frozen;
 using System.Globalization;
 using Cortex.Contained.Agent.Host.Agent;
 using Cortex.Contained.Agent.Host.Events;
+using Cortex.Contained.Agent.Host.Events.Grounding;
 using Cortex.Contained.Agent.Host.Memory;
 using Cortex.Contained.Agent.Host.Outbound.Governance;
 
@@ -42,6 +43,9 @@ public sealed partial class RuleReviewStep : IConsolidationStep
     internal const int MaxMessagesPerDay = 2_000;
     internal const int MaxSignalsPerDay = 200;
 
+    /// <summary>Deliveries with values not found in their run's data, reviewed per day at most.</summary>
+    internal const int MaxGroundingSignalsPerDay = 50;
+
     private static readonly string[] SignalTypes =
         [EventTypes.ReplyOutcome, EventTypes.NotifyMuteAdded, EventTypes.NotifySuppressed, EventTypes.MemoryInvalidated, EventTypes.RuleApplied];
 
@@ -90,6 +94,7 @@ public sealed partial class RuleReviewStep : IConsolidationStep
         {
             EventTypes.ReplyOutcome => signal.Payload["outcome"]?.GetValue<string>() is { } outcome && FailureOutcomes.Contains(outcome),
             EventTypes.NotifySuppressed => string.Equals(signal.Payload["reason"]?.GetValue<string>(), NotifyReasons.Muted, StringComparison.Ordinal),
+            EventTypes.DeliveryAttempted => GroundingSpanCodec.Decode(signal.Payload["grounding"]) is { Ungrounded: > 0 },
             _ => true,
         };
     }
@@ -117,6 +122,7 @@ public sealed partial class RuleReviewStep : IConsolidationStep
             var rangeEnd = ActiveHours.ToInstant(date.AddDays(1), TimeOnly.MinValue, zone);
             var dayMessages = await this.messages.ListConversationMessagesAsync(rangeStart, rangeEnd, MaxMessagesPerDay, cancellationToken).ConfigureAwait(false);
             var signals = (await this.events.ListByTypesAsync(SignalTypes, rangeStart, rangeEnd, MaxSignalsPerDay, cancellationToken).ConfigureAwait(false))
+                .Concat(await this.events.ListUngroundedDeliveriesAsync(rangeStart, rangeEnd, MaxGroundingSignalsPerDay, cancellationToken).ConfigureAwait(false))
                 .Where(IsRelevantSignal)
                 .ToList();
             var chunks = ReviewTranscript.Build(dayMessages, signals, zone);
```

- [ ] **Step 6: `ReviewTranscript.SignalLine`** — counts and author only

```diff
@@ -2,6 +2,7 @@ using System.Globalization;
 using System.Text;
 using System.Text.Json.Nodes;
 using Cortex.Contained.Agent.Host.Events;
+using Cortex.Contained.Agent.Host.Events.Grounding;
 using Cortex.Contained.Agent.Host.Memory;
 using Cortex.Contained.Agent.Host.Storage;
 
@@ -86,6 +87,13 @@ public static class ReviewTranscript
             SignalKeys
                 .Where(key => signal.Payload[key] is not null)
                 .Select(key => key + "=" + PayloadText(signal.Payload[key]!)));
+        if (signal.Type == EventTypes.DeliveryAttempted && GroundingSpanCodec.Decode(signal.Payload["grounding"]) is { } grounding)
+        {
+            // Counts only: the values themselves are in the message lines (or erased with them).
+            var author = signal.AuthorId is null ? signal.AuthorKind : signal.AuthorKind + "/" + signal.AuthorId;
+            details = string.Create(CultureInfo.InvariantCulture, $"{details} author={author} grounded={grounding.Grounded} owner={grounding.Owner} not_found={grounding.Ungrounded}").TrimStart();
+        }
+
         var local = TimeZoneInfo.ConvertTime(signal.Ts, zone);
         return string.Create(CultureInfo.InvariantCulture, $"[{signal.Id} signal {signal.Type} {local:HH:mm}] {details}");
     }
```

- [ ] **Step 7: `ReviewPrompts`** — explain `not_found`

```diff
@@ -30,7 +30,9 @@ public static class ReviewPrompts
             - Every lesson cites the refs it is based on; cite only ids that appear in the transcript.
             - owner_correction: the owner corrected the assistant. agent_retraction: the assistant took back something it said.
               preference: the owner said how they want something done. mute: the owner asked not to be notified about
-              something. failure: a reply or delivery failed (signal lines).
+              something. failure: a reply or delivery failed (signal lines), or a delivery_attempted signal reports
+              not_found values (concrete values sent that the sending run's tool results did not contain — unverified,
+              not necessarily wrong; a lesson may be to check or fetch the data before stating such values).
             - target is "self-notes" unless the lesson is specifically about one of these skills: {{skillList}}.
             - Do not turn complaints about made-up facts into new anti-fabrication rules; describe what went wrong instead.
             - At most 5 lessons. Return {"lessons":[]} when nothing is worth keeping.
```

- [ ] **Step 8: Run — expect PASS**, then `--filter "FullyQualifiedName~Consolidation"` green.

- [ ] **Step 9: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/IEventQuery.cs src/Cortex.Contained.Agent.Host/Storage/MessageStore.Consolidation.cs src/Cortex.Contained.Agent.Host/Consolidation/RuleReviewStep.cs src/Cortex.Contained.Agent.Host/Consolidation/ReviewTranscript.cs src/Cortex.Contained.Agent.Host/Consolidation/ReviewPrompts.cs tests/Cortex.Contained.Agent.Host.Tests/Consolidation/RuleReviewStepTests.cs tests/Cortex.Contained.Agent.Host.Tests/Events/RecentDeliveriesTests.cs
git commit -m "feat(grounding): ungrounded deliveries become a nightly review signal" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task D3: Documentation

**Files:** Modify `docs/event-log.md`, `docs/architecture.md`, `docs/context-compiler.md`, `docs/consolidation.md`.
No tests (documentation only).

- [ ] **Step 1: `docs/event-log.md`** — in the *What is recorded* table, change the `delivery_attempted` row's payload
cell to: `channel, via, evidence IDs, state; grounding spans (offsets, kinds, statuses, ev ids) + messageRowId when labelled`.
After the *Delivery reports* section (before `## Outbound gateway (outbox)`), add:

```markdown
## Grounding labels

Every proactive send (`send_message`, transfer greeting, subagent/coding follow-up, digest) gets deterministic labels
per concrete value — duration, clock time, date, quantity, percentage, number ≥ 10 or with decimals, name
(`Events/Grounding/`, design: `superpowers/specs/2026-11-29-evidence-grounding-design.md`):
*grounded* (found in a tool result of the sending run, with the `ev_…`), *from the owner* (stated in the triggering
message, timer intent, or the scheduled task's description/instructions) or *not found* — **unverified, not
necessarily wrong** (computed or recalled values land here). Names are only grounded or unchecked. Labels never block
or change a send.

- **Capture.** `ToolEventRecorder` extracts values from the **full** tool body (before context truncation) of every
  successful result except `send_message`/`no_reply`/`transfer_session`/`revert_transfer`, into an in-memory
  `EvidenceValueCache` (≤ 500 values/result, ≤ 2,000/run, TTL `cacheTtlHours`, LRU `cacheMaxRuns`). Values are never
  written to disk.
- **Check.** `DeliveryGrounding` checks the stored text when the outbox enqueues the send, inside the sending run
  (follow-ups also use the subagent's runs; replies — flag `replies` — the same channel's runs of the last
  `replyLookbackMinutes`). The result travels in `Outbox.ExtraJson`, so every attempt records the same labels.
  Queued governed items are labelled when queued (`NotifyQueue.GroundingJson`) and re-based onto the digest text.
- **Payload** (`delivery_attempted.grounding`, content-free): `{v:1, textSha:<16 hex>, partial, counts{grounded,
  owner, ungrounded, unchecked, omitted}, spans[{s, l, k, st, ev?}]}` (≤ 40 spans) plus `messageRowId`. Span text is
  read from the stored message, so erasing the message makes the labels unresolvable; a hash mismatch renders
  `unavailable (text changed)`. `partial` (evicted run, failed extraction, timeout) turns misses into unchecked.
- **Where the model sees them:** the delivery report (`Grounding (checked by the system …): grounded: "7h47m" (ev_…) ·
  not found in that run's data: "92%" (unverified, not necessarily wrong).`), the `send_message` result
  (`Grounding: 2 found in this run's data; not found: "92%" …`), the state tail (`· grounded 3/4`; with `replies` on,
  `your last reply: 1 value not found in evidence ("92%")`), `event_get` on a delivery (`grounding: …`), and one
  static system-prompt note. The nightly reviewer sees `delivery_attempted` signals with `not_found` counts.

Configuration `Agent:Grounding` (YAML `agent.grounding`): `enabled` (true), `proactive` (true), `replies` (false),
`replyLookbackMinutes` 120, `maxSpans` 40, `maxEvidenceBytes` 1,048,576 (characters), `maxValuesPerResult` 500,
`maxValuesPerRun` 2,000, `cacheTtlHours` 6, `cacheMaxRuns` 256. Metrics (meter `Cortex.Grounding`, counts only):
`grounding.checked{via,kind}`, `grounding.values{kind,status}`, `grounding.partial`, `grounding.check_ms`,
`grounding.extract_failures{reason}`, `grounding.cache_runs`, `grounding.cache_evictions`. No backfill: deliveries
recorded before this change render as before.
```

- [ ] **Step 2: `docs/architecture.md`** — after the `Outbox` row of the Agent Host component table add:

```markdown
| `Events/Grounding` | Evidence grounding: values of full tool results cached in memory per run; every proactive send labelled grounded / from the owner / not found at enqueue; content-free spans on `delivery_attempted`, shown in delivery reports, `send_message` results, the state tail and `event_get` (see [event-log.md](event-log.md#grounding-labels)) |
```

- [ ] **Step 3: `docs/context-compiler.md`** — in the projections table, extend the `deliveries` line format with
`· grounded 3/4` (or `· grounding incomplete`) appended when the send was labelled, and add a row after it:

```markdown
| 21 | `reply_grounding` | `IEventLog.GetLastReplyGroundingAsync` + the reply's stored text (only with `Agent:Grounding:Replies`) | `your last reply: 1 value not found in evidence ("92%")`; omitted when every value was found, the message is gone or storage is locked | 200 |
```

- [ ] **Step 4: `docs/consolidation.md`** — in step 4 (**review**) change the signal list to: `signals of the target
day (\`reply_outcome\` failures, mutes, muted suppressions, \`memory_invalidated\`, and up to 50 first-attempt
\`delivery_attempted\` events whose grounding found values not in their run's data — counts and author only)`.

- [ ] **Step 5: Commit**

```powershell
git add docs/event-log.md docs/architecture.md docs/context-compiler.md docs/consolidation.md
git commit -m "docs(grounding): grounding labels in event log, architecture, context compiler, consolidation" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task D4: Final verification

- [ ] `dotnet build cortex-contained.sln --nologo -v q` — 0 warnings, 0 errors.
- [ ] `dotnet test tests\Cortex.Contained.Agent.Host.Tests --nologo -v q` — all green (≈ 4,245 tests at planning time).
- [ ] `git status` clean; do not push.

---

## Spec test plan coverage

| Spec §11 item | Where |
|---|---|
| `ValueExtractorTests` (each kind en+da, decimal comma vs thousands, hedges, masks, < 10 skipped, offsets) | A2 `NumberTextTests`, A3 `ValueExtractorTests` |
| `JsonEvidenceExtractorTests` (key suffixes, ISO incl. DST, epoch, nested arrays, caps) | A4 |
| `GroundingMatcherTests` (7h47m ↔ 467, 7.8 h / 7.9 h, hedges, `7 h` vs `7`, `11:10 pm` Paris, yesterday, owner, names) | A6 |
| `GroundingCheckerTests` (scope per kind, follow-up subagent, reply lookback, partial, maxSpans) | B2 `EvidenceValueCacheTests`, B4 `DeliveryGroundingTests`, A6 (`maxSpans`) |
| `DeliveryRecorderTests` (content-free payload, `textSha`, disabled → none) | A6 `Encode_IsContentFree`, B6, B4 `Compute_Disabled_IsNull` |
| `DeliveryReportRendererTests` (mixed, all, none, partial, text changed, +N more, sanitising) | A7 `GroundingRendererTests`, C1 |
| `DigestComposerTests` (re-based spans, cut spans dropped) | A8, C5 |
| Integration (scheduled run, Fitbit-like JSON, two grounded + `92%`, purge) | C6 |
| Perf guard (10,000 chars × 2,000 values) | A6 `Match_LargeMessageAgainstFullRun_IsFast` (bound 50 ms) |
