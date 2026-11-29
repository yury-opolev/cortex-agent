# Proactivity governance (notify budget, quiet hours, digests, mutes) — implementation plan

**Spec:** `docs/superpowers/specs/2026-11-29-proactivity-governance-design.md` (source of truth; deviations are listed
under *Decisions*).
**Branch:** `feat/ambient-agent` (memory sources, context compiler and outbox/reply rule are already on it — see
`docs/context-compiler.md`, `docs/event-log.md` §Outbound gateway, `docs/superpowers/plans/2026-11-29-outbox-reply-rule.md`).

**Goal.** Non-reply notifications are governed by deterministic, owner-set rules:
- at most `dailyBudget` governed notifications per owner-local day (`hourlyBudget` per rolling hour), none in quiet
  hours unless urgent (rare, explicit, quota `urgentPerDay`);
- nothing useful is lost: deferred messages are delivered as **one code-built digest** at the next allowed time;
  stale ones expire;
- "don't notify me about this" becomes a durable, enforced, visible and removable **mute rule**;
- every decision is a content-free event, visible in the state tail and in a Bridge settings card.

**Architecture.**
```
SendMessageTool ─► ProactiveMessageDispatcher ─┐                                 ┌─► Outbox (unchanged: dedup · caps · breaker · dispatch)
AgentRuntime (follow-up turns) ─► TurnResponseDelivery ─┤─► IOutbox = GovernedOutbox ─┤
TransferSessionTool (greeting, not governed) ───┘          │                     └─► (queued) INotifyQueueStore: NotifyQueue row + Messages row (category Deferred)
                                                           ├─ NotifyGovernor.Decide (pure: mute · urgent · quiet hours · hourly · daily)
                                                           ├─ budget = counts of Outbox rows (INotifyQueueStore.CountNotifyBudgetAsync)
                                                           ├─ IMuteRuleStore (MuteRules) · NotifySettingsProvider (Agent:Notify + notify-settings.json)
                                                           └─ NotifyEventRecorder (notify_* events, content-free)
NotifyReleaseService (BackgroundService tick) ─► NotifyReleaser ─► NotifyDigestComposer (pure) ─► Outbox (kind digest)
notify_mute / notify_unmute / notify_mutes_list ─► NotifyMuteService (+ NotifyRefResolver: ev_/op_/ob_/nq_ → producer key)
Bridge: Settings page "Notifications" card ─► NotifyEndpoints ─► INotifyAgentClient ─► HubClient ─► AgentHub.Notify ─► NotifyControlService
State tail: NotificationsProjection (order 25) ◄─ NotifyStatusReader
```
New agent code lives in `src/Cortex.Contained.Agent.Host/Outbound/Governance/` (namespace
`Cortex.Contained.Agent.Host.Outbound.Governance`). Pure parts (`ActiveHours`, `NotifyGovernor`, `NotifyDigestComposer`,
`MuteMatcher`, `NotifyProducer`, `NotifyMessages`, `NotifySettings`) take every input as a parameter. Stateful parts
take their collaborators through interfaces or `Func<>` seams: the clock (`TimeProvider`, `FakeTimeProvider` in
tests), the owner zone (`TimeZoneInfo`), settings (`Func<NotifySettings>`), stores (`INotifyQueueStore`,
`IMuteRuleStore`, implemented by `MessageStore`; tests use a real temp-file `MessageStore` like the outbox tests),
the inner `IOutbox` (tests use the real `Outbox` over `FakeOutboundTransport`).

**Tech stack.** .NET 10, C# latest, xUnit v2 + NSubstitute, `Microsoft.Extensions.Time.Testing.FakeTimeProvider`,
Microsoft.Data.Sqlite (SQLCipher via `EncryptedSqlite`, JSON1 `json_extract` already used by `RecentDeliveriesSql`),
`System.Diagnostics.Metrics`, source-generated `[LoggerMessage]`, explicit DI factories in `Program.cs`, Alpine.js
Bridge UI. `TreatWarningsAsErrors`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild` — so in `src/`:
`this.` qualification, file-scoped namespaces, XML docs on public types/members, `ConfigureAwait(false)`,
`StringComparison.Ordinal`, `string.Create(CultureInfo.InvariantCulture, $"…")` when formatting numbers/dates,
filtered catches (`catch (Exception ex) when (ex is not OperationCanceledException)`), `ArgumentNullException.ThrowIfNull`
on public entry points, no explicit default-value initialisers (CA1805). **CA1873**: never pass a method call as a
`[LoggerMessage]` argument (pass locals/enums/strings). **CA1859**: concrete types for private fields/locals when only
one implementation is assigned. **CA1001**: a class owning a `SemaphoreSlim` field is `IDisposable`. **CA1034**: no
public nested types. **CA1861**: no inline constant arrays as arguments (use `static readonly`). Tests: match the
file's style, underscore names (`Method_Condition_Expected`); `Xunit`/`NSubstitute` are global usings; tests in
`tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/` use `this.` and namespace
`Cortex.Contained.Agent.Host.Tests.Outbound.Governance`. Bridge UI: `x-text` only (never `x-html`), every `x-for` keyed
by an id field or the index (`XForKeyTests`), confirmations via `Alpine.store("confirm").ask(...)` (`NativeDialogTests`),
every endpoint `.RequireAuthorization()`.

**How to run one test class:**
`dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~ClassName"`
(Bridge: `dotnet test tests/Cortex.Contained.Bridge.Tests --filter "FullyQualifiedName~ClassName"`; Contracts:
`dotnet test tests/Cortex.Contained.Contracts.Tests --filter "FullyQualifiedName~ClassName"`).

**Commit convention** (every task ends with one commit; PowerShell; never push):
```powershell
git add <files>
git commit -m "<type(scope): subject>" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

**Parts (each ships on its own, in order):**
- **Part A — governor core (pure, dark):** settings, active-hours maths, producer keys, mute matching, the decision
  function, the digest composer and the tool-facing texts. No wiring: no behaviour change.
- **Part B — queue, decorator, digest delivery, expiry, urgency inputs (behaviour on):** `Deferred` category, `digest`
  outbox kind, `NotifyQueue` table, `GovernedOutbox` in front of `Outbox`, `NotifyReleaser` + `NotifyReleaseService`,
  `send_message`/`schedule_task` urgency, timer urgency, non-streaming follow-ups, `notify_queued`/`notify_suppressed`/
  `notify_digested` events, DI. Needs A.
- **Part C — mutes, tools, Bridge card:** `MuteRules` table, mute enforcement in the decorator, `notify_mute` /
  `notify_unmute` / `notify_mutes_list`, Bridge overrides (`notify-settings.json`), hub contract, Bridge endpoints and
  the Settings card. Needs B.
- **Part D — state tail, metrics, docs:** `NotificationsProjection`, meter `Cortex.Notify`, documentation. Needs C (the
  projection shows mutes; with C absent it would need a null mute store — not planned).

## Code facts verified against the current branch (spec §0/§3 references)

| Spec reference | Current code (verified) |
|---|---|
| `IOutbox`, `Outbox` | `Outbound/IOutbox.cs` (`Task<OutboxResult> SendAsync(OutboundRequest, CancellationToken)`); `Outbound/Outbox.cs` is `internal sealed partial class Outbox : IOutbox, IDeliveryReportSink`; with `OutboxOptions.Enabled=false` it delegates to an internal `PassthroughOutbox` (no rows). Policy (dedup, caps, breaker) only for `OutboundKinds.IsPolicyGated` = proactive/greeting/followup. Suppressed rows are payload-less. |
| Kinds | `Outbound/OutboundKind.cs`: `Reply, Segment, Notice, Proactive, Greeting, Followup, TaskRecord`; wire names via `ToWire/Parse`; `Via()` = `reply` for reply/segment/notice else `proactive`; `IsReportAcknowledged` = reply/segment/notice/followup. **No `digest` kind exists.** |
| `OutboundRequest` | `Outbound/OutboundRequest.cs` (Kind, ChannelId, ConversationId, IdempotencyKey, Text, PersistText, Attachments, CorrelationId, Category, MessageId, DedupScope, Hints). No urgency/expiry/producer members. |
| `OutboxExtra` | `Outbound/OutboxExtra.cs`, serialized with `JsonSerializerDefaults.Web` + `WhenWritingDefault` (camelCase, false/null omitted). |
| `OutboxResult` | `Outbound/OutboxResult.cs` record `(OutboxId, State, MessageRowId)` + init members (`Rejection`, `Replayed`, `OperationId`, `ExpiresAt`, …). |
| Budget source | `MessageStore.Outbox.cs`: table `Outbox` (`Kind`, `State`, `ExtraJson`, `CreatedAt` as `SqliteDateTimeText`), states `pending, sending, sent, delivered, failed, ambiguous, suppressed`; `PruneOutboxAsync` keeps 30 days. |
| Proactive producer | `Tools/ProactiveMessageDispatcher.cs` builds `OutboundRequest` (`Kind`, key `proactive:{runId}:{round}:{callId}`, `PersistText` with `[image: …]` marker, `Category=Proactive`); maps `OutboxState` → `ProactiveDispatchResult` (`Pending` = "Bridge is not connected"). `IProactiveMessageDispatcher.DispatchAsync(channelId, text, context, ct, attachments = null, kind = Proactive)`; substitutes with 6 `Arg.Any` in `TransferSessionToolTests.cs` (L73, L844-850, L871-879, L890, L966, L1047) and `tests/Cortex.Contained.Evals/TransferSessionEvals.cs` (L114, L304). |
| Follow-ups | `AgentRuntime.ProcessClaimedMessageAsync` L745: `followupSourceId = message.SubagentTaskId ?? CorrelationId` for `SubagentCompletion`/`CodingAgentInjection`; `TurnResponseDelivery.Final` key `followup:{followupSourceId}`. **Follow-up turns stream chunks live** (`StreamChunkAsync`, AgentRuntime L1301) before the final outbox send; L1096 confirms the subagent notification unless the final state is `Ambiguous`/`Failed` with no row. Bridge `HubMessageDispatcher.DeliverResponseAsync` delivers `ResponseCompleteMessage.FullText` without prior chunks. |
| Runs | `Events/RunProvenance.cs`: scheduled task → `AuthorKind scheduled_task`, `AuthorId` = task id (from `scheduled-{id}`), `Label` = `scheduled task {id} ("{desc}")`; session timer → `timer`, `AuthorId` null, `Label` = `timer {id} ("{desc}"), set {n}s earlier`; subagent completion → `main` with label `completion of subagent {id}`; subagents (`ForSubagent`) cannot call `send_message` (`SubagentRunner.s_excludedTools` L75). `RunProvenance.UserMessageRowId` = the directed message row. |
| Directed turn | `ToolExecutionContext.Reply` (`Agent/ReplyObligation.cs`: `Directed`, `UserMessageRowId`). |
| Owner zone | `Agent/OwnerClock.cs` (`Zone`, `UtcNow`, private `ZoneName()` = IANA name); registered in DI (`Program.cs` L454). |
| Runtime settings pattern | `Recall/RecallSettingsStore.cs` (`<state>/recall-settings.json`, atomic temp+move, `Lock`); Bridge relay `Endpoints/RecallEndpoints.cs` + `Recall/IRecallAgentClient.cs` (`HubRecallAgentClient.For(router.GetClient(tenantId))`), `Hub/HubClient.Recall.cs` (`EnsureConnected(); connection!.InvokeAsync`), contract `Contracts/Hub/IRecallHub.cs` composed into `IAgentHub`; agent `Hubs/AgentHub.Recall.cs` with optional ctor service (`recall = null` → `HubException`). Bridge maps it at `Bridge/Program.cs` L1219. **Spec's "TenantEndpoints" is not where such endpoints live.** |
| Settings UI | `Bridge/wwwroot/app.html` L795-818 (Self-Notes card), `wwwroot/js/pages/tenant-settings.js` (`api.get/put/post/del`, `Alpine.store("toast")`, `Alpine.store("confirm").ask({...})`). Tests `Bridge.Tests/WebUi/XForKeyTests.cs`, `NativeDialogTests.cs`. |
| Scheduler | `Scheduler/ScheduledTask.cs`; `Scheduler/SqliteTaskStore.cs` `CurrentSchemaVersion = 4` (v<3 recreate, v<4 `ALTER … origin_channel_id`), `Upsert`, `BindTaskParameters`, `ReadTasks`; `Tools/BuiltIn/ScheduleTaskTool.cs` schema/`new ScheduledTask{…}` L233; `SchedulerService.GetTask(id)`. |
| Categories | `Contracts/Hub/HubTypes.cs` `MessageCategory` 0–5 (`Undelivered=5`). History view `IN (0,2,3,4,5)` (`MessageStore.cs` L256), index allow-list `(0,1,2,3)`; `MessageEvents.TypeFor` maps by category. |
| Erasure | `MessageStore.History.cs` `PurgeAsync` L240-270 calls `DeleteOutboxRowsForPurgeAsync` after the `Messages` delete. Schema init `MessageStore.cs` L665-668. |
| Events | `Events/EventTypes.cs`, `Events/EventIds.cs` (`ev_`, `run_`, `op_`, `ob_`), `IEventLog.AppendAsync/GetAsync/ListRunAsync/ListOperationAsync`; recorder pattern `Events/ReplyOutcomeRecorder.cs` (best effort, skips while `IStorageState.CanServeWithoutWaiting` is false). |
| State tail | `Agent/Context/IStateProjection.cs`; orders 10 clock, 20 deliveries, 30 scheduled, 40 subagents, 50 plans; registered at `Program.cs` L1004-1017; `StateTime.Clock`; `DeliveriesProjection` shows attempt ids `ev_…`. |
| System prompt lines | `PromptAssembler` (constructed inside `AgentRuntime` L275) appends `ReplyRule.SystemPromptNote` when `replyRuleNote()`; same mechanism used here. |
| Tool policy | `Events/ToolPayloadPolicy.cs` sets; `ToolPayloadPolicyTests.EveryBuiltInTool_IsReviewedInThePolicy` reads `Name` from an uninitialised instance (so `Name` must be a constant expression). |
| Tool registration | `Program.cs` L399-506 (`AddSingleton<IAgentTool>(…)`), dispatcher L631, `SendMessageTool` L636, `AgentRuntime` factory L1024-1063. |

## Decisions taken while planning (spec ambiguities and reality differences)

| # | Topic | Decision |
|---|---|---|
| G1 | Config placement | Bound from `Agent:Notify` (YAML `agent.notify`), class `NotifyOptions`. Effective `NotifySettings` = options overlaid with Bridge overrides (`NotifyOverrides`, `<state>/notify-settings.json`) by `NotifySettingsProvider`; an invalid combination logs a warning and uses `NotifySettings.Default`. |
| G2 | Decorator wiring | `GovernedOutbox` is the `IOutbox` injected into `ProactiveMessageDispatcher` and `AgentRuntime`; `Outbox` stays the `IDeliveryReportSink` and the digest path calls `Outbox` directly. Governance is bypassed when `Agent:Outbox:Enabled=false` (no durable rows to count, digests need rows). |
| G3 | Governed kinds | `proactive` and `followup` only, and never when `Hints.IsVoice` (owner is live in a voice turn). New `OutboundKind.Digest` (`digest`): not policy-gated (its idempotency key dedups; caps must not drop a digest), proactive expiry, sent through `OnProactiveMessage` (client-result ack), `Via()=proactive`. |
| G4 | Follow-ups stream | With governance on, non-voice follow-up turns do **not** stream chunks (`TurnDeliveryTarget.BufferStream`); otherwise a queued/muted follow-up would already be on the owner's screen. The final send carries the full text (verified Bridge path). |
| G5 | Budget rows | Counted states are `pending, sending, sent, delivered, ambiguous` — the spec list **plus `pending`** (a pending row will still be sent on reconnect). Kinds `proactive, followup, digest`. `UrgentToday` counts rows whose `ExtraJson` has `"urgent":true` (`OutboxExtra.Urgent`) via `json_extract` — no new column. Hourly = rolling 60 min; daily = owner-local calendar day (`ActiveHours.DayStart`). |
| G6 | Expiry at decision time | When the computed release time is at/after the item's expiry the send is suppressed at once (`notify_suppressed{reason:expired}`), never queued. |
| G7 | Reserved operation ids | Dropped. Queued items get no `delivery_*` events of their own; the digest's outbox row records normal `delivery_*` events in a `system` run labelled `notification digest` (so it shows in the deliveries projection), `notify_digested.itemIds` + `NotifyQueue.DigestOutboxId` link items to it. `DeliveryReportRenderer` is unchanged (no code path renders a report for a queued item: queued items never enter `ToolExecutionContext.ProactiveMessages`). |
| G8 | Schema | `NotifyQueue` adds `IdempotencyKey UNIQUE` (a replayed tool call must not queue twice), `ProducerKind`, `AttachmentsJson` (cleared when settled), `UpdatedAt`; drops `OperationId`. `MuteRules`: SQLite treats NULLs as distinct, so `UNIQUE (KeyType, KeyValue, RemovedAt)` would not stop duplicates → partial unique index `WHERE RemovedAt IS NULL`; adding an existing key renews it. `SourceRef msg:<id>` → `SourceMessageRowId INTEGER`, nulled by erasure. |
| G9 | `Deferred` category | `MessageCategory.Deferred = 6`: hidden from chat UI, seeding, recall, history injection (all allow-lists already exclude 6). Its insert event is `internal_note` (not `message_sent`: nothing was sent). Digested → `Proactive` (+ history-index upsert); expired → `Undelivered`. |
| G10 | Producer keys | `task:{taskId}`; `producer:timer` (one key for all session timers — timer labels carry ids/delays and are not stable); `producer:subagent:{subagentTaskId}` for follow-ups (parsed from the `followup:{id}` key); `producer:main` for the main agent (cannot be producer-muted: use a topic). |
| G11 | Urgency | Explicit `send_message urgent` (reason required by the tool), runs of an urgent scheduled task (`SchedulerService.GetTask(id).Urgent`), and timer runs. Over quota → governed as normal; when it is then sent anyway the tool result says so. |
| G12 | Tool-facing outcome | Queued/muted/expired governed sends are tool **successes** carrying the governance text ("Do not resend"), so the producing run never retries or escalates. `ProactiveDispatchResult.Note` carries it. |
| G13 | Dispatcher signature | `IProactiveMessageDispatcher.DispatchAsync` gains a trailing optional `NotifyHints? notify = null`; every NSubstitute matcher listed above gets one more `Arg.Any<NotifyHints?>()`. |
| G14 | `expiresInMinutes` | Carried as `OutboundRequest.NotifyExpiresAfter` (`TimeSpan?`); the decorator turns it into an instant with its own clock (the dispatcher has none). |
| G15 | Mute authority | `notify_mute`/`notify_unmute` run only when `RunScope.Current.AuthorKind == main` **and** `context.Reply.Directed` (a directed owner message); they are also removed from the subagent tool set. They stay registered on the main runtime (stable tool list keeps the prompt cache warm), like `no_reply`. `notify_mutes_list` is read-only and ungated. |
| G16 | Names | Spec `DigestComposer` → `NotifyDigestComposer` (`Agent/Context/Digest` already means conversation digests). It takes a `TimeZoneInfo` instead of `OwnerClock` (pure). Decision records are top-level (`SendNow`, `QueueForDigest`, `SuppressNotification`) because of CA1034. |
| G17 | Bridge API location | `Bridge/Endpoints/NotifyEndpoints.cs` + `Bridge/Notify/INotifyAgentClient.cs` (RecallEndpoints pattern, static internal handlers tested without a host), not `TenantEndpoints`. Digest-channel dropdown is a fixed list (most recent / WebChat / Discord DM / Discord server). The card's add-mute form adds **topic** mutes only; task/producer mutes come from chat (they need a delivery ref). |
| G18 | Owner zone label | `OwnerClock` gets a public `ZoneLabel` (the IANA name already used in stamps) for the card and status. |
| G19 | Event causation | `notify_*` events carry `RunId` (via `EventDraft.ForRun`) but no `CausationId`: the tool-call event id is not available at the outbox. |
| G20 | Digest channel | `DefaultChannel` → channel of the most recent owner message unless it is a voice channel → first non-voice item channel → `webchat-default`. Voice channels: `voice-default`, `discord-voice`. |
| G21 | Rollback | `enabled:false`: the decorator passes everything through and the next release tick sends every queued item as one digest. |
| G22 | Release loop | `NotifyReleaseService` (BackgroundService, `PeriodicTimer` over `TimeProvider`, skips while storage is locked) calls `NotifyReleaser.ReleaseAsync(force:false)`; the loop itself is not unit-tested (same as `OutboxSweeper`); `NotifyReleaser` is. A `SemaphoreSlim` serialises the tick and the Bridge "Send digest now". |
| G23 | Release-time text | Tool texts use `StateTime.Clock` (`08:00` today, `Mon 08:00` otherwise) instead of the spec's bare `08:00`. |
| G24 | Metrics | Meter `Cortex.Notify` in Part D; instrumentation only, not unit-tested (outbox precedent D33). |
| G25 | Follow-up text in history | A queued/muted follow-up's text is already in the session history (accepted, same as outbox D23); the state tail shows the queue so the model knows it was not delivered yet. |
| G26 | Mutes of digests | A delivery produced by the `system` digest run resolves to `producer:main` and is refused by `notify_mute` with "mute the queued item (nq_…) or a topic instead". |

## File structure map

All agent paths are under `src/Cortex.Contained.Agent.Host/`; tests under `tests/Cortex.Contained.Agent.Host.Tests/`.

### Part A — new (pure)
| File | Responsibility |
|---|---|
| `Outbound/Governance/NotifyOptions.cs` | `NotifyOptions` + `NotifyActiveHoursOptions` (bound from `Agent:Notify`). |
| `Outbound/Governance/NotifyOverrides.cs` | `NotifyOverrides` — owner's runtime overrides (null = not overridden). |
| `Outbound/Governance/NotifySettings.cs` | `NotifySettings` — effective, validated settings; `Resolve(options, overrides, out errors)`, `Validate`, window texts. |
| `Outbound/Governance/ActiveHours.cs` | Owner-zone window maths (DST-safe `ToInstant`, `IsActive`, `NextStart`, `NextFullHourWithin`, `DayStart`, `NextDayStart`). |
| `Outbound/Governance/NotifyProducer.cs` | Producer identity/key of a governed send (`task:…`, `producer:…`). |
| `Outbound/Governance/MuteRule.cs` | `MuteRule`, `MuteKeyTypes`, `MuteCreators`, `MuteDurations`. |
| `Outbound/Governance/MuteMatcher.cs` | Deterministic rule matching; keyword normalisation. |
| `Outbound/Governance/NotifyGovernor.cs` | `NotifyRequest`, `NotifyContext`, decision records, `NotifyReasons`, `UrgentReasons`, `NotifyGovernor.Decide`. |
| `Outbound/Governance/NotifyDigestComposer.cs` | `QueuedNotification`, `NotifyDigestLimits`, `NotifyDigestMessage`, `NotifyDigestComposer.Compose`. |
| `Outbound/Governance/NotifyMessages.cs` | Tool-facing texts (queued, muted, expired, urgent downgraded). |
| tests `Outbound/Governance/NotifyTestKit.cs` | Paris zone + wall-clock helper. |

### Part B — new
| File | Responsibility |
|---|---|
| `Outbound/Governance/NotifyQueueRow.cs` | `NotifyQueueRow`, `NotifyQueueStates`, `NotifyQueueInsertResult`, `NotifyBudgetCounts`, attachment (de)serialisation. |
| `Outbound/Governance/INotifyQueueStore.cs` | Persistence contract of `NotifyQueue` + budget counts + latest owner channel. |
| `Storage/MessageStore.NotifyQueue.cs` | `NotifyQueue` table, `INotifyQueueStore`, purge hook. |
| `Outbound/Governance/NotifyEventRecorder.cs` | Content-free `notify_*` events (best effort). |
| `Outbound/Governance/NotifyHints.cs` | Urgency/expiry hints a producer passes to the dispatcher. |
| `Outbound/Governance/NotifySettingsProvider.cs` | Cached effective settings (options + overrides). |
| `Outbound/Governance/GovernedOutbox.cs` | `IOutbox` decorator: decide, queue (row + `Deferred` message), suppress, pass through. |
| `Outbound/Governance/NotifyReleaser.cs` | Expire stale items, compose and send one digest, settle items, prune. |
| `Outbound/Governance/NotifyReleaseService.cs` | `BackgroundService` tick → `NotifyReleaser`. |

### Part B — modified
`Contracts/Hub/HubTypes.cs` (`MessageCategory.Deferred`), `Events/MessageEvents.cs` (Deferred → `internal_note`),
`Outbound/OutboundKind.cs` (`Digest`, `IsGoverned`), `Outbound/OutboundRequest.cs` (`Urgent`, `UrgentReason`,
`NotifyExpiresAfter`), `Outbound/OutboxExtra.cs` (`Urgent`), `Outbound/OutboxResult.cs` (governance members),
`Outbound/OutboxOptions.cs` (digest expiry), `Outbound/BridgeOutboundTransport.cs` (digest → `OnProactiveMessage`),
`Events/EventIds.cs` (`nq_`, `mr_`), `Events/EventTypes.cs` (`notify_*`), `Storage/MessageStore.cs` (schema init),
`Storage/MessageStore.History.cs` (purge hook), `Tools/IProactiveMessageDispatcher.cs` + `Tools/ProactiveMessageDispatcher.cs`
(hints, governance result), `Tools/BuiltIn/SendMessageTool.cs` (urgent/urgentReason/expiresInMinutes),
`Scheduler/ScheduledTask.cs` + `Scheduler/SqliteTaskStore.cs` (`Urgent`, schema v5), `Tools/BuiltIn/ScheduleTaskTool.cs`
(`urgent`), `Agent/TurnDeliveryTarget.cs` (`BufferStream`), `Agent/TurnResponseDelivery.cs`, `Agent/AgentRuntime.cs`
(`notificationsGoverned`), `Program.cs`; tests `TransferSessionToolTests.cs`, `tests/Cortex.Contained.Evals/TransferSessionEvals.cs`.

### Part C — new
| File | Responsibility |
|---|---|
| `Outbound/Governance/IMuteRuleStore.cs` | Persistence contract of `MuteRules`. |
| `Storage/MessageStore.MuteRules.cs` | `MuteRules` table + `IMuteRuleStore`. |
| `Outbound/Governance/NotifySettingsStore.cs` | File-backed overrides (`notify-settings.json`), validate-then-persist. |
| `Outbound/Governance/NotifyMuteService.cs` | Add/remove/list mutes, durations, events. |
| `Outbound/Governance/NotifyRefResolver.cs` | `ev_`/`op_`/`ob_`/`nq_` → `NotifyProducer`. |
| `Outbound/Governance/NotifyStatusReader.cs` | `NotifyStatus` snapshot (used by hub + state tail). |
| `Outbound/Governance/NotifyControlService.cs` | Hub facade (settings, status, mutes, release) + DTO mapping. |
| `Tools/BuiltIn/NotifyMuteTool.cs`, `NotifyUnmuteTool.cs`, `NotifyMutesListTool.cs` | The three tools. |
| `Hubs/AgentHub.Notify.cs` | `INotifyHub` on the agent hub. |
| `src/Cortex.Contained.Contracts/Hub/NotifyTypes.cs`, `INotifyHub.cs` | DTOs + hub contract. |
| `src/Cortex.Contained.Bridge/Hub/HubClient.Notify.cs` | Bridge → agent calls. |
| `src/Cortex.Contained.Bridge/Notify/INotifyAgentClient.cs` | Test seam + `HubNotifyAgentClient`. |
| `src/Cortex.Contained.Bridge/Endpoints/NotifyEndpoints.cs` | `/api/tenants/{id}/notify/*`. |

### Part C — modified
`Outbound/Governance/GovernedOutbox.cs` (mutes), `Storage/MessageStore.cs` + `MessageStore.NotifyQueue.cs` (schema,
purge), `Events/ToolPayloadPolicy.cs`, `Agent/SubagentRunner.cs` (exclusions), `Agent/PromptAssembler.cs` +
`Agent/AgentRuntime.cs` (system-prompt line), `Agent/OwnerClock.cs` (`ZoneLabel`), `Hubs/AgentHub.cs` (ctor),
`Contracts/Hub/IAgentHub.cs`, `Program.cs` (agent + Bridge), `Bridge/wwwroot/app.html`,
`Bridge/wwwroot/js/pages/tenant-settings.js`.

### Part D — new / modified
`Agent/Context/NotificationsProjection.cs` (new), `Outbound/Governance/NotifyMetrics.cs` (new); `GovernedOutbox.cs`,
`NotifyReleaser.cs`, `NotifyMuteService.cs`, `Program.cs` (metrics), docs `docs/architecture.md`, `docs/event-log.md`,
`docs/context-compiler.md`, `docs/api-reference.md`.

---

# Part A — Governor core (pure)

### Task A1: Settings, options and overrides

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyOptions.cs`
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyOverrides.cs`
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifySettings.cs`
- Create: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyTestKit.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifySettingsTests.cs`

- [ ] **Step 1: Write the test kit and the failing tests**

`NotifyTestKit.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

/// <summary>Owner zone and wall-clock helpers for governance tests (29 November 2026 is a Sunday; Paris is UTC+01:00).</summary>
internal static class NotifyTestKit
{
    public static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    /// <summary>Paris wall time in November 2026 (UTC+01:00).</summary>
    public static DateTimeOffset Winter(int hour, int minute = 0, int day = 29) => new(2026, 11, day, hour, minute, 0, TimeSpan.FromHours(1));
}
```

`NotifySettingsTests.cs`:
```csharp
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifySettingsTests
{
    [Fact]
    public void Resolve_Defaults_MatchSpec()
    {
        var settings = NotifySettings.Resolve(new NotifyOptions(), NotifyOverrides.None, out var errors);

        Assert.Empty(errors);
        Assert.True(settings.Enabled);
        Assert.Equal(new TimeOnly(8, 0), settings.ActiveStart);
        Assert.Equal(new TimeOnly(22, 0), settings.ActiveEnd);
        Assert.Equal(12, settings.DailyBudget);
        Assert.Equal(4, settings.HourlyBudget);
        Assert.Equal(6, settings.UrgentPerDay);
        Assert.Equal(18, settings.QueueTtlHours);
        Assert.Equal(400, settings.DigestItemChars);
        Assert.Equal(3000, settings.DigestMaxChars);
        Assert.Null(settings.DefaultChannel);
    }

    [Fact]
    public void Resolve_OverridesWin()
    {
        var overrides = NotifyOverrides.None with { ActiveStart = "07:30", DailyBudget = 20, DefaultChannel = "discord-dm" };

        var settings = NotifySettings.Resolve(new NotifyOptions(), overrides, out var errors);

        Assert.Empty(errors);
        Assert.Equal(new TimeOnly(7, 30), settings.ActiveStart);
        Assert.Equal(20, settings.DailyBudget);
        Assert.Equal("discord-dm", settings.DefaultChannel);
    }

    [Fact]
    public void Resolve_EmptyDefaultChannelOverride_MeansMostRecentConversation()
    {
        var settings = NotifySettings.Resolve(new NotifyOptions { DefaultChannel = "discord-dm" }, NotifyOverrides.None with { DefaultChannel = "" }, out _);

        Assert.Null(settings.DefaultChannel);
    }

    [Theory]
    [InlineData("08:00", "08:00", 12, 4, "activeHours.start and activeHours.end must differ.")]
    [InlineData("8am", "22:00", 12, 4, "activeHours.start must be HH:mm.")]
    [InlineData("08:00", "22:00", 0, 0, "dailyBudget must be in [1, 100].")]
    [InlineData("08:00", "22:00", 3, 4, "hourlyBudget must not exceed dailyBudget.")]
    public void Resolve_Invalid_ReturnsDefaultsAndErrors(string start, string end, int daily, int hourly, string expected)
    {
        var options = new NotifyOptions
        {
            ActiveHours = new NotifyActiveHoursOptions { Start = start, End = end },
            DailyBudget = daily,
            HourlyBudget = hourly,
        };

        var settings = NotifySettings.Resolve(options, NotifyOverrides.None, out var errors);

        Assert.Contains(expected, errors);
        Assert.Same(NotifySettings.Default, settings);
    }

    [Fact]
    public void WindowTexts_AreOwnerReadable()
    {
        Assert.Equal("08:00–22:00", NotifySettings.Default.ActiveWindowText);
        Assert.Equal("22:00–08:00", NotifySettings.Default.QuietWindowText);
    }
}
```

- [ ] **Step 2: Run the tests and see them fail to compile**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifySettingsTests"`
Expected: build error — `NotifySettings`, `NotifyOptions`, `NotifyOverrides` do not exist.

- [ ] **Step 3: Implement**

`NotifyOptions.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Proactivity governance defaults, bound from <c>Agent:Notify</c> (YAML <c>agent.notify</c>).</summary>
public sealed class NotifyOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "Agent:Notify";

    /// <summary>False = no governance (outbox caps still apply); queued items are released as one digest.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The owner's active window, in the owner zone (<c>History:TimeZone</c>).</summary>
    public NotifyActiveHoursOptions ActiveHours { get; set; } = new();

    /// <summary>Governed sends + digests per owner-local day.</summary>
    public int DailyBudget { get; set; } = 12;

    /// <summary>Governed sends + digests per rolling hour.</summary>
    public int HourlyBudget { get; set; } = 4;

    /// <summary>Urgent sends per owner-local day.</summary>
    public int UrgentPerDay { get; set; } = 6;

    /// <summary>Default lifetime of a queued item.</summary>
    public int QueueTtlHours { get; set; } = 18;

    /// <summary>Characters per digest item.</summary>
    public int DigestItemChars { get; set; } = 400;

    /// <summary>Characters per digest.</summary>
    public int DigestMaxChars { get; set; } = 3000;

    /// <summary>Digest channel; null = channel of the most recent owner message.</summary>
    public string? DefaultChannel { get; set; }

    /// <summary>Release tick.</summary>
    public int ReleaseTickSeconds { get; set; } = 60;

    /// <summary>Settled queue rows older than this are pruned.</summary>
    public int RetentionDays { get; set; } = 30;
}

/// <summary><c>Agent:Notify:ActiveHours</c>.</summary>
public sealed class NotifyActiveHoursOptions
{
    /// <summary>Start of the active window, <c>HH:mm</c>.</summary>
    public string Start { get; set; } = "08:00";

    /// <summary>End of the active window, <c>HH:mm</c> (before <see cref="Start"/> = overnight window).</summary>
    public string End { get; set; } = "22:00";
}
```

`NotifyOverrides.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>The owner's runtime overrides from the Bridge (<c>notify-settings.json</c>); null members are not overridden.</summary>
public sealed record NotifyOverrides
{
    /// <summary>No overrides.</summary>
    public static NotifyOverrides None { get; } = new();

    /// <summary>Kill switch.</summary>
    public bool? Enabled { get; init; }

    /// <summary><c>HH:mm</c>.</summary>
    public string? ActiveStart { get; init; }

    /// <summary><c>HH:mm</c>.</summary>
    public string? ActiveEnd { get; init; }

    /// <summary>Daily budget.</summary>
    public int? DailyBudget { get; init; }

    /// <summary>Hourly budget.</summary>
    public int? HourlyBudget { get; init; }

    /// <summary>Urgent quota.</summary>
    public int? UrgentPerDay { get; init; }

    /// <summary>Digest channel; an empty string means "most recent conversation" (clears a configured default).</summary>
    public string? DefaultChannel { get; init; }
}
```

`NotifySettings.cs`:
```csharp
using System.Globalization;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Effective, validated governance settings (<see cref="NotifyOptions"/> overlaid with <see cref="NotifyOverrides"/>).</summary>
public sealed record NotifySettings
{
    /// <summary>The spec defaults.</summary>
    public static NotifySettings Default { get; } = new();

    /// <summary>Governance on.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Start of the active window (owner zone).</summary>
    public TimeOnly ActiveStart { get; init; } = new(8, 0);

    /// <summary>End of the active window (owner zone).</summary>
    public TimeOnly ActiveEnd { get; init; } = new(22, 0);

    /// <summary>Governed sends + digests per owner-local day.</summary>
    public int DailyBudget { get; init; } = 12;

    /// <summary>Governed sends + digests per rolling hour.</summary>
    public int HourlyBudget { get; init; } = 4;

    /// <summary>Urgent sends per owner-local day.</summary>
    public int UrgentPerDay { get; init; } = 6;

    /// <summary>Default lifetime of a queued item.</summary>
    public int QueueTtlHours { get; init; } = 18;

    /// <summary>Characters per digest item.</summary>
    public int DigestItemChars { get; init; } = 400;

    /// <summary>Characters per digest.</summary>
    public int DigestMaxChars { get; init; } = 3000;

    /// <summary>Digest channel; null = most recent owner channel.</summary>
    public string? DefaultChannel { get; init; }

    /// <summary>Release tick.</summary>
    public int ReleaseTickSeconds { get; init; } = 60;

    /// <summary>Retention of settled queue rows.</summary>
    public int RetentionDays { get; init; } = 30;

    /// <summary><c>08:00–22:00</c>.</summary>
    public string ActiveWindowText => Format(this.ActiveStart) + "–" + Format(this.ActiveEnd);

    /// <summary><c>22:00–08:00</c>.</summary>
    public string QuietWindowText => Format(this.ActiveEnd) + "–" + Format(this.ActiveStart);

    /// <summary><c>HH:mm</c>, invariant.</summary>
    public static string Format(TimeOnly time) => time.ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Parses <c>HH:mm</c>.</summary>
    public static bool TryParseTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    /// <summary>
    /// Overlays <paramref name="overrides"/> on <paramref name="options"/> and validates the result. On any error
    /// returns <see cref="Default"/> and the errors (the caller logs or rejects).
    /// </summary>
    public static NotifySettings Resolve(NotifyOptions options, NotifyOverrides overrides, out IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(overrides);
        var problems = new List<string>();
        if (!TryParseTime(overrides.ActiveStart ?? options.ActiveHours.Start, out var start))
        {
            problems.Add("activeHours.start must be HH:mm.");
        }

        if (!TryParseTime(overrides.ActiveEnd ?? options.ActiveHours.End, out var end))
        {
            problems.Add("activeHours.end must be HH:mm.");
        }

        var channel = overrides.DefaultChannel ?? options.DefaultChannel;
        var settings = new NotifySettings
        {
            Enabled = overrides.Enabled ?? options.Enabled,
            ActiveStart = start,
            ActiveEnd = end,
            DailyBudget = overrides.DailyBudget ?? options.DailyBudget,
            HourlyBudget = overrides.HourlyBudget ?? options.HourlyBudget,
            UrgentPerDay = overrides.UrgentPerDay ?? options.UrgentPerDay,
            QueueTtlHours = options.QueueTtlHours,
            DigestItemChars = options.DigestItemChars,
            DigestMaxChars = options.DigestMaxChars,
            DefaultChannel = string.IsNullOrWhiteSpace(channel) ? null : channel.Trim(),
            ReleaseTickSeconds = options.ReleaseTickSeconds,
            RetentionDays = options.RetentionDays,
        };

        if (problems.Count == 0)
        {
            problems.AddRange(Validate(settings));
        }

        errors = problems;
        return problems.Count == 0 ? settings : Default;
    }

    /// <summary>Bounds of every setting (spec §7).</summary>
    public static IReadOnlyList<string> Validate(NotifySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var errors = new List<string>();
        if (settings.ActiveStart == settings.ActiveEnd)
        {
            errors.Add("activeHours.start and activeHours.end must differ.");
        }

        Range(errors, "dailyBudget", settings.DailyBudget, 1, 100);
        Range(errors, "hourlyBudget", settings.HourlyBudget, 1, 100);
        if (settings.HourlyBudget > settings.DailyBudget)
        {
            errors.Add("hourlyBudget must not exceed dailyBudget.");
        }

        Range(errors, "urgentPerDay", settings.UrgentPerDay, 0, 100);
        Range(errors, "queueTtlHours", settings.QueueTtlHours, 1, 168);
        Range(errors, "digestItemChars", settings.DigestItemChars, 50, 2000);
        Range(errors, "digestMaxChars", settings.DigestMaxChars, 200, 20000);
        if (settings.DigestMaxChars < settings.DigestItemChars)
        {
            errors.Add("digestMaxChars must be at least digestItemChars.");
        }

        Range(errors, "releaseTickSeconds", settings.ReleaseTickSeconds, 5, 3600);
        Range(errors, "retentionDays", settings.RetentionDays, 1, 365);
        return errors;
    }

    private static void Range(List<string> errors, string name, int value, int min, int max)
    {
        if (value < min || value > max)
        {
            errors.Add(string.Create(CultureInfo.InvariantCulture, $"{name} must be in [{min}, {max}]."));
        }
    }
}
```

- [ ] **Step 4: Run the tests and see them pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifySettingsTests"`
Expected: PASS (8 tests).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance
git commit -m "feat(notify): governance options, overrides and validated settings" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task A2: Active-hours maths (owner zone, DST-safe)

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/ActiveHours.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/ActiveHoursTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class ActiveHoursTests
{
    private static readonly TimeZoneInfo Paris = NotifyTestKit.Paris;
    private static readonly TimeOnly Eight = new(8, 0);
    private static readonly TimeOnly TwentyTwo = new(22, 0);

    [Theory]
    [InlineData(7, 59, false)]
    [InlineData(8, 0, true)]
    [InlineData(21, 59, true)]
    [InlineData(22, 0, false)]
    public void IsActive_SameDayWindow(int hour, int minute, bool expected)
    {
        Assert.Equal(expected, ActiveHours.IsActive(NotifyTestKit.Winter(hour, minute), Paris, Eight, TwentyTwo));
    }

    [Theory]
    [InlineData(23, 0, true)]
    [InlineData(5, 59, true)]
    [InlineData(6, 0, false)]
    [InlineData(12, 0, false)]
    public void IsActive_OvernightWindow(int hour, int minute, bool expected)
    {
        Assert.Equal(expected, ActiveHours.IsActive(NotifyTestKit.Winter(hour, minute), Paris, TwentyTwo, new TimeOnly(6, 0)));
    }

    [Fact]
    public void IsActive_StartEqualsEnd_Throws()
    {
        Assert.Throws<ArgumentException>(() => ActiveHours.IsActive(NotifyTestKit.Winter(9), Paris, Eight, Eight));
    }

    [Fact]
    public void NextStart_LateEvening_IsTomorrowMorning()
    {
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), ActiveHours.NextStart(NotifyTestKit.Winter(23), Paris, Eight, TwentyTwo));
    }

    [Fact]
    public void NextStart_EarlyMorning_IsTodayStart()
    {
        Assert.Equal(NotifyTestKit.Winter(8), ActiveHours.NextStart(NotifyTestKit.Winter(6), Paris, Eight, TwentyTwo));
    }

    [Fact]
    public void NextStart_WhileActive_IsNow()
    {
        var now = NotifyTestKit.Winter(10);

        Assert.Equal(now, ActiveHours.NextStart(now, Paris, Eight, TwentyTwo));
    }

    [Fact]
    public void NextStart_SpringForwardGap_StartsAtFirstValidLocalTime()
    {
        // 29 March 2026: Paris jumps from 02:00 to 03:00, so 02:30 does not exist that day.
        var now = new DateTimeOffset(2026, 3, 29, 0, 30, 0, TimeSpan.FromHours(1));

        var next = ActiveHours.NextStart(now, Paris, new TimeOnly(2, 30), TwentyTwo);

        Assert.Equal(new DateTimeOffset(2026, 3, 29, 3, 0, 0, TimeSpan.FromHours(2)), next);
    }

    [Fact]
    public void ToInstant_AutumnAmbiguousTime_TakesFirstOccurrence()
    {
        // 25 October 2026: Paris repeats 02:00–03:00.
        var instant = ActiveHours.ToInstant(new DateOnly(2026, 10, 25), new TimeOnly(2, 30), Paris);

        Assert.Equal(new DateTimeOffset(2026, 10, 25, 2, 30, 0, TimeSpan.FromHours(2)), instant);
    }

    [Fact]
    public void NextFullHourWithin_InsideWindow_IsNextHour()
    {
        Assert.Equal(NotifyTestKit.Winter(11), ActiveHours.NextFullHourWithin(NotifyTestKit.Winter(10, 20), Paris, Eight, TwentyTwo));
    }

    [Fact]
    public void NextFullHourWithin_LastHour_ClampsToNextStart()
    {
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), ActiveHours.NextFullHourWithin(NotifyTestKit.Winter(21, 30), Paris, Eight, TwentyTwo));
    }

    [Fact]
    public void DayStart_IsLocalMidnight()
    {
        Assert.Equal(NotifyTestKit.Winter(0), ActiveHours.DayStart(NotifyTestKit.Winter(15), Paris));
    }

    [Fact]
    public void NextDayStart_IsTomorrowsActiveStart()
    {
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), ActiveHours.NextDayStart(NotifyTestKit.Winter(15), Paris, Eight));
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~ActiveHoursTests"`
Expected: build error — `ActiveHours` does not exist.

- [ ] **Step 3: Implement** `ActiveHours.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>
/// The owner's active window in the owner's zone. Windows may cross midnight (start after end). Local wall times are
/// converted to instants DST-safely: a time inside a spring-forward gap moves to the first valid local time, an
/// ambiguous autumn time takes its first occurrence.
/// </summary>
public static class ActiveHours
{
    private const int MaxGapSteps = 16;

    /// <summary>True when <paramref name="now"/> is inside [<paramref name="start"/>, <paramref name="end"/>) in <paramref name="zone"/>.</summary>
    public static bool IsActive(DateTimeOffset now, TimeZoneInfo zone, TimeOnly start, TimeOnly end)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (start == end)
        {
            throw new ArgumentException("The active window needs a start different from its end.", nameof(end));
        }

        var local = TimeOnly.FromTimeSpan(TimeZoneInfo.ConvertTime(now, zone).TimeOfDay);
        return start < end ? local >= start && local < end : local >= start || local < end;
    }

    /// <summary><paramref name="now"/> when active, otherwise the next instant the window opens.</summary>
    public static DateTimeOffset NextStart(DateTimeOffset now, TimeZoneInfo zone, TimeOnly start, TimeOnly end)
    {
        if (IsActive(now, zone, start, end))
        {
            return now;
        }

        var today = LocalDate(now, zone);
        var candidate = ToInstant(today, start, zone);
        return candidate > now ? candidate : ToInstant(today.AddDays(1), start, zone);
    }

    /// <summary>The next full owner-local hour, moved to the next window start when it falls outside the window.</summary>
    public static DateTimeOffset NextFullHourWithin(DateTimeOffset now, TimeZoneInfo zone, TimeOnly start, TimeOnly end)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var nextHour = new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, 0, 0, local.Offset).AddHours(1);
        return NextStart(nextHour, zone, start, end);
    }

    /// <summary>Owner-local midnight that starts the day of <paramref name="now"/>.</summary>
    public static DateTimeOffset DayStart(DateTimeOffset now, TimeZoneInfo zone) => ToInstant(LocalDate(now, zone), TimeOnly.MinValue, zone);

    /// <summary><paramref name="start"/> on the owner-local day after <paramref name="now"/>.</summary>
    public static DateTimeOffset NextDayStart(DateTimeOffset now, TimeZoneInfo zone, TimeOnly start) => ToInstant(LocalDate(now, zone).AddDays(1), start, zone);

    /// <summary>The instant of local <paramref name="date"/> + <paramref name="time"/> in <paramref name="zone"/>.</summary>
    public static DateTimeOffset ToInstant(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        for (var step = 0; step < MaxGapSteps && zone.IsInvalidTime(local); step++)
        {
            local = local.AddMinutes(15);
        }

        if (zone.IsAmbiguousTime(local))
        {
            // The larger offset is the earlier instant: the first occurrence of the repeated hour.
            return new DateTimeOffset(local, zone.GetAmbiguousTimeOffsets(local).Max());
        }

        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    private static DateOnly LocalDate(DateTimeOffset instant, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);
    }
}
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~ActiveHoursTests"`
Expected: PASS (18 tests).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/ActiveHours.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/ActiveHoursTests.cs
git commit -m "feat(notify): DST-safe active-hours window maths in the owner zone" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task A3: Producer keys, mute rules and matching

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyProducer.cs`
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/MuteRule.cs`
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/MuteMatcher.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyProducerTests.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/MuteMatcherTests.cs`

- [ ] **Step 1: Write the failing tests**

`NotifyProducerTests.cs`:
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyProducerTests
{
    [Fact]
    public void For_ScheduledTaskRun_KeysByTaskId()
    {
        var producer = NotifyProducer.For(AuthorKinds.ScheduledTask, "t1", "scheduled task t1 (\"weather\")", OutboundKind.Proactive, followupSourceId: null);

        Assert.Equal("task:t1", producer.Key);
        Assert.Equal("t1", producer.TaskId);
        Assert.Equal(AuthorKinds.ScheduledTask, producer.Kind);
        Assert.Equal("scheduled task t1 (\"weather\")", producer.Label);
    }

    [Fact]
    public void For_Timer_OneKeyForAllTimers()
    {
        var producer = NotifyProducer.For(AuthorKinds.Timer, null, "timer x1 (\"gym\"), set 90s earlier", OutboundKind.Proactive, followupSourceId: null);

        Assert.Equal(NotifyProducer.TimerKey, producer.Key);
        Assert.Null(producer.TaskId);
    }

    [Fact]
    public void For_Followup_KeysBySubagentTask()
    {
        var producer = NotifyProducer.For(AuthorKinds.Main, null, "completion of subagent s9", OutboundKind.Followup, "s9");

        Assert.Equal("producer:subagent:s9", producer.Key);
        Assert.Equal(AuthorKinds.Subagent, producer.Kind);
    }

    [Theory]
    [InlineData(AuthorKinds.Main)]
    [InlineData(AuthorKinds.System)]
    [InlineData(null)]
    public void For_MainOrSystem_IsMain(string? authorKind)
    {
        Assert.Equal(NotifyProducer.MainKey, NotifyProducer.For(authorKind, null, null, OutboundKind.Proactive, followupSourceId: null).Key);
    }

    [Theory]
    [InlineData("followup:s9", "s9")]
    [InlineData("proactive:run_1:0:call_1", null)]
    [InlineData("followup:", null)]
    public void FollowupSource_ParsesTheFollowupKey(string key, string? expected)
    {
        Assert.Equal(expected, NotifyProducer.FollowupSource(key));
    }
}
```

`MuteMatcherTests.cs`:
```csharp
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class MuteMatcherTests
{
    private static readonly string[] RainWeather = ["rain", "weather"];

    private static MuteRule Topic(params string[] words) => new("mr_1", MuteKeyTypes.Topic, MuteMatcher.TopicValue(words));

    [Fact]
    public void Matches_TaskRule_OnlyThatTask()
    {
        var rule = new MuteRule("mr_1", MuteKeyTypes.Task, "t1");

        Assert.True(MuteMatcher.Matches(rule, "task:t1", "anything"));
        Assert.False(MuteMatcher.Matches(rule, "task:t2", "anything"));
    }

    [Fact]
    public void Matches_ProducerRule_ComparesTheProducerKey()
    {
        var rule = new MuteRule("mr_1", MuteKeyTypes.Producer, "subagent:s9");

        Assert.True(MuteMatcher.Matches(rule, "producer:subagent:s9", "x"));
        Assert.False(MuteMatcher.Matches(rule, "producer:timer", "x"));
    }

    [Theory]
    [InlineData("Weather alert: RAIN from 07:00", true)]
    [InlineData("Rain only", false)]
    [InlineData("rainy weather", false)]
    public void Matches_Topic_AllKeywordsAsWholeWordsCaseInsensitive(string text, bool expected)
    {
        Assert.Equal(expected, MuteMatcher.Matches(Topic(RainWeather), "task:t1", text));
    }

    [Fact]
    public void NormalizeKeywords_TrimsLowercasesDeduplicatesAndSorts()
    {
        var words = MuteMatcher.NormalizeKeywords(["  Weather", "rain", "RAIN"], out var error);

        Assert.Null(error);
        Assert.Equal(RainWeather, words);
    }

    [Fact]
    public void NormalizeKeywords_MoreThanThree_Rejected()
    {
        Assert.Null(MuteMatcher.NormalizeKeywords(["a", "b", "c", "d"], out var error));
        Assert.Equal("keywords: at most 3 words.", error);
    }

    [Fact]
    public void NormalizeKeywords_Punctuation_Rejected()
    {
        Assert.Null(MuteMatcher.NormalizeKeywords(["rain!"], out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void NormalizeKeywords_Empty_Rejected()
    {
        Assert.Null(MuteMatcher.NormalizeKeywords([" "], out var error));
        Assert.Equal("keywords: give 1 to 3 words.", error);
    }

    [Fact]
    public void IsActive_ExpiredOrRemoved_False()
    {
        var now = NotifyTestKit.Winter(12);
        var rule = new MuteRule("mr_1", MuteKeyTypes.Task, "t1");

        Assert.True(rule.IsActive(now));
        Assert.False((rule with { ExpiresAt = now }).IsActive(now));
        Assert.False((rule with { RemovedAt = now.AddHours(-1) }).IsActive(now));
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyProducerTests|FullyQualifiedName~MuteMatcherTests"`
Expected: build error — types missing.

- [ ] **Step 3: Implement**

`NotifyProducer.cs`:
```csharp
using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Who produced a governed send, as a stable key mute rules match on (spec §2.8, plan G10).</summary>
/// <param name="Key"><c>task:{id}</c>, <c>producer:timer</c>, <c>producer:subagent:{id}</c> or <c>producer:main</c>.</param>
/// <param name="Kind">An <see cref="AuthorKinds"/> value.</param>
/// <param name="TaskId">Scheduled task id, when the producer is a task.</param>
/// <param name="Label">Human-readable producer (shown in digests and the Bridge; never logged).</param>
public sealed record NotifyProducer(string Key, string Kind, string? TaskId, string? Label)
{
    /// <summary>Every session timer.</summary>
    public const string TimerKey = "producer:timer";

    /// <summary>The main agent (another conversation, or the system digest run).</summary>
    public const string MainKey = "producer:main";

    private const string FollowupPrefix = "followup:";

    /// <summary>The producer of a send of <paramref name="kind"/> made by a run with the given author.</summary>
    public static NotifyProducer For(string? authorKind, string? authorId, string? label, OutboundKind kind, string? followupSourceId)
    {
        if (kind == OutboundKind.Followup)
        {
            var source = followupSourceId ?? authorId ?? "unknown";
            return new NotifyProducer("producer:subagent:" + source, AuthorKinds.Subagent, null, label ?? "subagent " + source);
        }

        return authorKind switch
        {
            AuthorKinds.ScheduledTask when !string.IsNullOrEmpty(authorId) => new NotifyProducer("task:" + authorId, AuthorKinds.ScheduledTask, authorId, label),
            AuthorKinds.Timer => new NotifyProducer(TimerKey, AuthorKinds.Timer, null, label ?? "session timer"),
            AuthorKinds.Subagent when !string.IsNullOrEmpty(authorId) => new NotifyProducer("producer:subagent:" + authorId, AuthorKinds.Subagent, null, label),
            _ => new NotifyProducer(MainKey, AuthorKinds.Main, null, label ?? "you, in another conversation"),
        };
    }

    /// <summary>The producer of a send made inside <paramref name="run"/>.</summary>
    public static NotifyProducer For(RunProvenance? run, OutboundKind kind, string? followupSourceId) =>
        For(run?.AuthorKind, run?.AuthorId, run?.Label, kind, followupSourceId);

    /// <summary>The subagent task id of a <c>followup:{id}</c> idempotency key, else null.</summary>
    public static string? FollowupSource(string idempotencyKey)
    {
        ArgumentNullException.ThrowIfNull(idempotencyKey);
        return idempotencyKey.StartsWith(FollowupPrefix, StringComparison.Ordinal) && idempotencyKey.Length > FollowupPrefix.Length
            ? idempotencyKey[FollowupPrefix.Length..]
            : null;
    }
}
```

`MuteRule.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>One owner mute rule (<c>MuteRules</c> row).</summary>
/// <param name="Id"><c>mr_…</c>.</param>
/// <param name="KeyType">A <see cref="MuteKeyTypes"/> value.</param>
/// <param name="KeyValue">Task id, producer key without the <c>producer:</c> prefix, or space-joined sorted keywords.</param>
public sealed record MuteRule(string Id, string KeyType, string KeyValue)
{
    /// <summary>Task description / producer label / topic text, for the owner (never logged).</summary>
    public string? Label { get; init; }

    /// <summary>A <see cref="MuteCreators"/> value.</summary>
    public string CreatedBy { get; init; } = MuteCreators.Chat;

    /// <summary>The owner's request message row (chat only); nulled by erasure.</summary>
    public long? SourceMessageRowId { get; init; }

    /// <summary>End of the rule; null = forever.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Suppressed sends so far.</summary>
    public int HitCount { get; init; }

    /// <summary>Last suppression.</summary>
    public DateTimeOffset? LastHitAt { get; init; }

    /// <summary>Creation time.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Removal time; null while the rule exists.</summary>
    public DateTimeOffset? RemovedAt { get; init; }

    /// <summary>Not removed and not expired at <paramref name="now"/>.</summary>
    public bool IsActive(DateTimeOffset now) => this.RemovedAt is null && (this.ExpiresAt is null || this.ExpiresAt > now);
}

/// <summary>Mute rule key types.</summary>
public static class MuteKeyTypes
{
    /// <summary>One scheduled task.</summary>
    public const string Task = "task";

    /// <summary>A producer (<c>timer</c>, <c>subagent:{id}</c>).</summary>
    public const string Producer = "producer";

    /// <summary>All keywords present as whole words.</summary>
    public const string Topic = "topic";

    /// <summary>True for a known key type.</summary>
    public static bool IsValid(string? value) => value is Task or Producer or Topic;
}

/// <summary>Who created a rule.</summary>
public static class MuteCreators
{
    /// <summary>The owner in chat, through <c>notify_mute</c>.</summary>
    public const string Chat = "chat";

    /// <summary>The owner in the Bridge.</summary>
    public const string Bridge = "bridge";
}

/// <summary><c>notify_mute.duration</c> values.</summary>
public static class MuteDurations
{
    /// <summary>Until owner-local midnight.</summary>
    public const string Today = "today";

    /// <summary>Seven days.</summary>
    public const string Week = "week";

    /// <summary>No expiry.</summary>
    public const string Forever = "forever";

    /// <summary>True for a known duration (null = forever).</summary>
    public static bool IsValid(string? value) => value is null or Today or Week or Forever;

    /// <summary>The expiry of <paramref name="duration"/> requested at <paramref name="now"/>.</summary>
    public static DateTimeOffset? ExpiresAt(string? duration, DateTimeOffset now, TimeZoneInfo zone) => duration switch
    {
        Today => ActiveHours.NextDayStart(now, zone, TimeOnly.MinValue),
        Week => now.AddDays(7),
        _ => null,
    };
}
```

`MuteMatcher.cs`:
```csharp
using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Deterministic mute matching (spec §2.8): task id, producer key, or every keyword as a whole word, ignoring case.</summary>
public static class MuteMatcher
{
    /// <summary>Most keywords per topic rule.</summary>
    public const int MaxKeywords = 3;

    private const int MaxKeywordChars = 40;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>True when <paramref name="rule"/> covers a send by <paramref name="producerKey"/> with <paramref name="text"/>.</summary>
    public static bool Matches(MuteRule rule, string producerKey, string text)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(producerKey);
        ArgumentNullException.ThrowIfNull(text);
        return rule.KeyType switch
        {
            MuteKeyTypes.Task => string.Equals(producerKey, "task:" + rule.KeyValue, StringComparison.Ordinal),
            MuteKeyTypes.Producer => string.Equals(producerKey, "producer:" + rule.KeyValue, StringComparison.Ordinal),
            MuteKeyTypes.Topic => TopicMatches(rule.KeyValue.Split(' ', StringSplitOptions.RemoveEmptyEntries), text),
            _ => false,
        };
    }

    /// <summary>Every keyword occurs in <paramref name="text"/> as a whole word (case-insensitive).</summary>
    public static bool TopicMatches(IReadOnlyList<string> keywords, string text)
    {
        ArgumentNullException.ThrowIfNull(keywords);
        ArgumentNullException.ThrowIfNull(text);
        return keywords.Count > 0 && keywords.All(keyword => Regex.IsMatch(
            text,
            @"(?<![\p{L}\p{N}_])" + Regex.Escape(keyword) + @"(?![\p{L}\p{N}_])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            RegexTimeout));
    }

    /// <summary>Trimmed, lower-case, distinct, sorted keywords (1–3 single words), or null with <paramref name="error"/>.</summary>
    public static IReadOnlyList<string>? NormalizeKeywords(IEnumerable<string>? raw, out string? error)
    {
        var words = (raw ?? Enumerable.Empty<string>())
            .Select(word => word.Trim().ToLowerInvariant())
            .Where(word => word.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        if (words.Count == 0)
        {
            error = "keywords: give 1 to 3 words.";
            return null;
        }

        if (words.Count > MaxKeywords)
        {
            error = "keywords: at most 3 words.";
            return null;
        }

        if (words.Any(word => word.Length > MaxKeywordChars || !IsWord(word)))
        {
            error = "keywords: one word each (letters, digits, ' and -).";
            return null;
        }

        error = null;
        return words;
    }

    /// <summary>The stored <c>KeyValue</c> of a topic rule.</summary>
    public static string TopicValue(IEnumerable<string> keywords) => string.Join(' ', keywords);

    private static bool IsWord(string word) =>
        char.IsLetterOrDigit(word[0]) && word.All(c => char.IsLetterOrDigit(c) || c is '\'' or '-');
}
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyProducerTests|FullyQualifiedName~MuteMatcherTests"`
Expected: PASS.

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance
git commit -m "feat(notify): producer keys and deterministic mute matching" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task A4: The decision function

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyGovernor.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyGovernorTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyGovernorTests
{
    private static NotifyRequest Request(bool urgent = false, string text = "Rain from 07:00", DateTimeOffset? expiresAt = null) =>
        new("proactive", "discord-dm", text, "task:t1", "t1", urgent, urgent ? UrgentReasons.TimeCritical : null, expiresAt);

    private static NotifyContext Context(DateTimeOffset now, int today = 0, int lastHour = 0, int urgentToday = 0, NotifySettings? settings = null, params MuteRule[] mutes) =>
        new(now, NotifyTestKit.Paris, settings ?? NotifySettings.Default, today, lastHour, urgentToday, mutes);

    [Fact]
    public void Decide_ActiveHoursWithinBudget_Sends()
    {
        var decision = NotifyGovernor.Decide(Request(), Context(NotifyTestKit.Winter(10)));

        var send = Assert.IsType<SendNow>(decision);
        Assert.False(send.Urgent);
    }

    [Fact]
    public void Decide_Disabled_SendsEvenInQuietHours()
    {
        var decision = NotifyGovernor.Decide(Request(), Context(NotifyTestKit.Winter(23), settings: NotifySettings.Default with { Enabled = false }));

        Assert.IsType<SendNow>(decision);
    }

    [Fact]
    public void Decide_MuteBeatsUrgent()
    {
        var mute = new MuteRule("mr_1", MuteKeyTypes.Task, "t1");

        var decision = NotifyGovernor.Decide(Request(urgent: true), Context(NotifyTestKit.Winter(10), mutes: mute));

        var suppressed = Assert.IsType<SuppressNotification>(decision);
        Assert.Equal(NotifyReasons.Muted, suppressed.Reason);
        Assert.Equal("mr_1", suppressed.RuleId);
    }

    [Fact]
    public void Decide_ExpiredMute_Ignored()
    {
        var now = NotifyTestKit.Winter(10);
        var mute = new MuteRule("mr_1", MuteKeyTypes.Task, "t1") { ExpiresAt = now.AddMinutes(-1) };

        Assert.IsType<SendNow>(NotifyGovernor.Decide(Request(), Context(now, mutes: mute)));
    }

    [Fact]
    public void Decide_UrgentBeatsQuietHours()
    {
        var send = Assert.IsType<SendNow>(NotifyGovernor.Decide(Request(urgent: true), Context(NotifyTestKit.Winter(23))));

        Assert.True(send.Urgent);
        Assert.False(send.UrgentQuotaExceeded);
    }

    [Fact]
    public void Decide_UrgentOverQuota_GovernedAsNormal()
    {
        var decision = NotifyGovernor.Decide(Request(urgent: true), Context(NotifyTestKit.Winter(23), urgentToday: 6));

        var queued = Assert.IsType<QueueForDigest>(decision);
        Assert.True(queued.UrgentQuotaExceeded);
        Assert.Equal(NotifyReasons.QuietHours, queued.Reason);
    }

    [Fact]
    public void Decide_QuietHours_QueuesUntilNextStart()
    {
        var queued = Assert.IsType<QueueForDigest>(NotifyGovernor.Decide(Request(), Context(NotifyTestKit.Winter(23))));

        Assert.Equal(NotifyReasons.QuietHours, queued.Reason);
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), queued.ReleaseAt);
        Assert.Equal(NotifyTestKit.Winter(23).AddHours(18), queued.ExpiresAt);
    }

    [Fact]
    public void Decide_HourlyBudgetUsed_QueuesUntilNextHour()
    {
        var queued = Assert.IsType<QueueForDigest>(NotifyGovernor.Decide(Request(), Context(NotifyTestKit.Winter(10, 20), today: 4, lastHour: 4)));

        Assert.Equal(NotifyReasons.HourlyBudget, queued.Reason);
        Assert.Equal(NotifyTestKit.Winter(11), queued.ReleaseAt);
    }

    [Fact]
    public void Decide_HourlyBudgetUsedInLastHour_ClampedIntoActiveHours()
    {
        var queued = Assert.IsType<QueueForDigest>(NotifyGovernor.Decide(Request(), Context(NotifyTestKit.Winter(21, 30), today: 4, lastHour: 4)));

        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), queued.ReleaseAt);
    }

    [Fact]
    public void Decide_DailyBudgetUsed_QueuesUntilTomorrowsStart()
    {
        var queued = Assert.IsType<QueueForDigest>(NotifyGovernor.Decide(Request(), Context(NotifyTestKit.Winter(15), today: 12, lastHour: 1)));

        Assert.Equal(NotifyReasons.DailyBudget, queued.Reason);
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), queued.ReleaseAt);
    }

    [Fact]
    public void Decide_ReleaseAfterExpiry_SuppressedAsExpired()
    {
        var now = NotifyTestKit.Winter(23);

        var decision = NotifyGovernor.Decide(Request(expiresAt: now.AddMinutes(30)), Context(now));

        var suppressed = Assert.IsType<SuppressNotification>(decision);
        Assert.Equal(NotifyReasons.Expired, suppressed.Reason);
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), suppressed.ReleaseAt);
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyGovernorTests"`
Expected: build error.

- [ ] **Step 3: Implement** `NotifyGovernor.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>One governed send, as the governor sees it.</summary>
/// <param name="Kind">Wire kind (<c>proactive</c> / <c>followup</c>).</param>
/// <param name="ChannelId">Target channel.</param>
/// <param name="Text">Outgoing text (topic mutes match on it).</param>
/// <param name="ProducerKey">See <see cref="NotifyProducer.Key"/>.</param>
/// <param name="TaskId">Scheduled task id, when any.</param>
/// <param name="Urgent">Urgent (explicit, urgent task, or timer).</param>
/// <param name="UrgentReason">A <see cref="UrgentReasons"/> value when urgent.</param>
/// <param name="ExpiresAt">Producer-requested expiry; null = <c>queueTtlHours</c>.</param>
public sealed record NotifyRequest(string Kind, string ChannelId, string Text, string ProducerKey, string? TaskId, bool Urgent, string? UrgentReason, DateTimeOffset? ExpiresAt);

/// <summary>Everything the decision depends on besides the request.</summary>
/// <param name="Now">Current instant.</param>
/// <param name="Zone">Owner zone.</param>
/// <param name="Settings">Effective settings.</param>
/// <param name="SentToday">Budget rows since owner-local midnight.</param>
/// <param name="SentLastHour">Budget rows in the last 60 minutes.</param>
/// <param name="UrgentToday">Urgent rows since owner-local midnight.</param>
/// <param name="ActiveMutes">Mute rules (inactive ones are ignored).</param>
public sealed record NotifyContext(DateTimeOffset Now, TimeZoneInfo Zone, NotifySettings Settings, int SentToday, int SentLastHour, int UrgentToday, IReadOnlyList<MuteRule> ActiveMutes);

/// <summary>A governance decision.</summary>
public abstract record NotifyDecision
{
    /// <summary>The send asked to be urgent but the daily urgent quota was used.</summary>
    public bool UrgentQuotaExceeded { get; init; }
}

/// <summary>Hand the send to the outbox now.</summary>
/// <param name="Urgent">Sent as urgent (counts toward the urgent quota).</param>
public sealed record SendNow(bool Urgent) : NotifyDecision;

/// <summary>Queue for the digest released at <paramref name="ReleaseAt"/>.</summary>
/// <param name="ReleaseAt">Release time.</param>
/// <param name="Reason">A <see cref="NotifyReasons"/> value.</param>
/// <param name="ExpiresAt">Dropped (never digested) after this.</param>
public sealed record QueueForDigest(DateTimeOffset ReleaseAt, string Reason, DateTimeOffset ExpiresAt) : NotifyDecision;

/// <summary>Do not send.</summary>
/// <param name="Reason"><see cref="NotifyReasons.Muted"/> or <see cref="NotifyReasons.Expired"/>.</param>
/// <param name="RuleId">The mute rule, when muted.</param>
public sealed record SuppressNotification(string Reason, string? RuleId) : NotifyDecision
{
    /// <summary>For <see cref="NotifyReasons.Expired"/>: when it would have been released.</summary>
    public DateTimeOffset? ReleaseAt { get; init; }
}

/// <summary>Queue and suppression reasons (events, metrics, tool texts).</summary>
public static class NotifyReasons
{
    /// <summary>Outside active hours.</summary>
    public const string QuietHours = "quiet_hours";

    /// <summary>Hourly budget used.</summary>
    public const string HourlyBudget = "hourly_budget";

    /// <summary>Daily budget used.</summary>
    public const string DailyBudget = "daily_budget";

    /// <summary>A mute rule matched.</summary>
    public const string Muted = "muted";

    /// <summary>Would expire before it can be delivered.</summary>
    public const string Expired = "expired";
}

/// <summary><c>send_message.urgentReason</c> values.</summary>
public static class UrgentReasons
{
    /// <summary>The owner asked to be told at this time.</summary>
    public const string OwnerRequestedTime = "owner_requested_time";

    /// <summary>Useless later.</summary>
    public const string TimeCritical = "time_critical";

    /// <summary>Safety.</summary>
    public const string Safety = "safety";

    /// <summary>True for a known reason.</summary>
    public static bool IsValid(string? value) => value is OwnerRequestedTime or TimeCritical or Safety;
}

/// <summary>
/// The pure governance decision (spec §2.3). First match wins: kill switch → send; mute → suppress; urgent with quota
/// left → send; quiet hours → queue until the next active start; hourly budget → queue until the next full hour
/// (clamped into active hours); daily budget → queue until tomorrow's active start; else send. A queue whose release
/// is not before the item's expiry is suppressed as expired.
/// </summary>
public static class NotifyGovernor
{
    /// <summary>Decides what happens to <paramref name="request"/>.</summary>
    public static NotifyDecision Decide(NotifyRequest request, NotifyContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var settings = context.Settings;
        if (!settings.Enabled)
        {
            return new SendNow(request.Urgent);
        }

        var now = context.Now;
        var mute = context.ActiveMutes.FirstOrDefault(rule => rule.IsActive(now) && MuteMatcher.Matches(rule, request.ProducerKey, request.Text));
        if (mute is not null)
        {
            return new SuppressNotification(NotifyReasons.Muted, mute.Id);
        }

        var quotaExceeded = false;
        if (request.Urgent)
        {
            if (context.UrgentToday < settings.UrgentPerDay)
            {
                return new SendNow(Urgent: true);
            }

            quotaExceeded = true;
        }

        DateTimeOffset releaseAt;
        string reason;
        if (!ActiveHours.IsActive(now, context.Zone, settings.ActiveStart, settings.ActiveEnd))
        {
            releaseAt = ActiveHours.NextStart(now, context.Zone, settings.ActiveStart, settings.ActiveEnd);
            reason = NotifyReasons.QuietHours;
        }
        else if (context.SentLastHour >= settings.HourlyBudget)
        {
            releaseAt = ActiveHours.NextFullHourWithin(now, context.Zone, settings.ActiveStart, settings.ActiveEnd);
            reason = NotifyReasons.HourlyBudget;
        }
        else if (context.SentToday >= settings.DailyBudget)
        {
            releaseAt = ActiveHours.NextDayStart(now, context.Zone, settings.ActiveStart);
            reason = NotifyReasons.DailyBudget;
        }
        else
        {
            return new SendNow(Urgent: false) { UrgentQuotaExceeded = quotaExceeded };
        }

        var expiresAt = request.ExpiresAt ?? now.AddHours(settings.QueueTtlHours);
        return releaseAt >= expiresAt
            ? new SuppressNotification(NotifyReasons.Expired, null) { ReleaseAt = releaseAt, UrgentQuotaExceeded = quotaExceeded }
            : new QueueForDigest(releaseAt, reason, expiresAt) { UrgentQuotaExceeded = quotaExceeded };
    }
}
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyGovernorTests"`
Expected: PASS (11 tests).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyGovernor.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyGovernorTests.cs
git commit -m "feat(notify): pure governance decision (mute, urgent, quiet hours, budgets)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task A5: Code-built digest

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyDigestComposer.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyDigestComposerTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyDigestComposerTests
{
    private static readonly NotifyDigestLimits Limits = new(ItemChars: 400, MaxChars: 3000);

    private static QueuedNotification Item(string id, DateTimeOffset at, string label, string text, params string[] files) =>
        new(id, at, label, text, files.Length == 0 ? null : files.Select(f => new MediaAttachment { MimeType = "image/png", FileName = f }).ToList());

    [Fact]
    public void Compose_TwoItems_OrderedLinesHeaderAndFooter()
    {
        var items = new[]
        {
            Item("nq_b", NotifyTestKit.Winter(6, 50, day: 30), "subagent s9", "Gate changed\n to B12."),
            Item("nq_a", NotifyTestKit.Winter(22, 14), "scheduled task t1 (\"weather\")", "Rain from 07:00, 6°C."),
        };

        var digest = NotifyDigestComposer.Compose(items, Limits, NotifyTestKit.Paris);

        Assert.Equal(
            "While you were away — 2 updates (queued 22:14–06:50):\n"
            + "• 22:14 · scheduled task t1 (\"weather\") — Rain from 07:00, 6°C.\n"
            + "• 06:50 · subagent s9 — Gate changed to B12.\n"
            + "(full text: ask me, or history_search)",
            digest.Text);
        Assert.Equal(["nq_a", "nq_b"], digest.IncludedIds);
        Assert.Equal(0, digest.Omitted);
    }

    [Fact]
    public void Compose_OneItem_SingularHeaderWithoutRange()
    {
        var digest = NotifyDigestComposer.Compose([Item("nq_a", NotifyTestKit.Winter(22, 14), "timer", "Stretch.")], Limits, NotifyTestKit.Paris);

        Assert.StartsWith("While you were away — 1 update (queued 22:14):\n", digest.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Compose_LongItem_TruncatedToItemChars()
    {
        var digest = NotifyDigestComposer.Compose(
            [Item("nq_a", NotifyTestKit.Winter(22, 14), "timer", "abcdefghijklmnop")],
            new NotifyDigestLimits(ItemChars: 10, MaxChars: 3000),
            NotifyTestKit.Paris);

        Assert.Contains("— abcdefghi…\n", digest.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Compose_OverTotal_StopsWithMoreLineAndStaysWithinMax()
    {
        var items = Enumerable.Range(0, 6)
            .Select(i => Item($"nq_{i}", NotifyTestKit.Winter(22, 10 + i), "timer", new string('x', 60)))
            .ToList();

        var digest = NotifyDigestComposer.Compose(items, new NotifyDigestLimits(ItemChars: 400, MaxChars: 300), NotifyTestKit.Paris);

        Assert.True(digest.Text.Length <= 300, digest.Text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(digest.Omitted > 0);
        Assert.Contains($"(+{digest.Omitted} more — ask me)", digest.Text, StringComparison.Ordinal);
        Assert.StartsWith("While you were away — 6 updates", digest.Text, StringComparison.Ordinal);
        Assert.Equal(6, digest.IncludedIds.Count);
    }

    [Fact]
    public void Compose_Attachments_NewestFirstCappedAtFour()
    {
        var items = new[]
        {
            Item("nq_a", NotifyTestKit.Winter(22, 0), "t", "a", "a1", "a2"),
            Item("nq_b", NotifyTestKit.Winter(22, 10), "t", "b", "b1", "b2"),
            Item("nq_c", NotifyTestKit.Winter(22, 20), "t", "c", "c1", "c2"),
        };

        var digest = NotifyDigestComposer.Compose(items, Limits, NotifyTestKit.Paris);

        Assert.Equal(["c1", "c2", "b1", "b2"], digest.Attachments.Select(a => a.FileName!));
    }

    [Fact]
    public void Compose_NoItems_Throws()
    {
        Assert.Throws<ArgumentException>(() => NotifyDigestComposer.Compose([], Limits, NotifyTestKit.Paris));
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyDigestComposerTests"`
Expected: build error.

- [ ] **Step 3: Implement** `NotifyDigestComposer.cs`:
```csharp
using System.Globalization;
using System.Text;
using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>One queued item to digest.</summary>
/// <param name="QueueId"><c>nq_…</c>.</param>
/// <param name="QueuedAt">When it was queued.</param>
/// <param name="ProducerLabel">Who produced it.</param>
/// <param name="Text">Its stored text.</param>
/// <param name="Attachments">Its images, if any.</param>
public sealed record QueuedNotification(string QueueId, DateTimeOffset QueuedAt, string ProducerLabel, string Text, IReadOnlyList<MediaAttachment>? Attachments);

/// <summary>Digest size limits.</summary>
/// <param name="ItemChars">Characters per item excerpt.</param>
/// <param name="MaxChars">Characters per digest.</param>
/// <param name="MaxAttachments">Images per digest.</param>
public sealed record NotifyDigestLimits(int ItemChars, int MaxChars, int MaxAttachments = 4);

/// <summary>A composed digest.</summary>
/// <param name="Text">The message text.</param>
/// <param name="Attachments">Newest-first images.</param>
/// <param name="IncludedIds">Every item the digest covers (also the ones counted in <c>(+N more)</c>).</param>
/// <param name="Omitted">Items without their own line.</param>
public sealed record NotifyDigestMessage(string Text, IReadOnlyList<MediaAttachment> Attachments, IReadOnlyList<string> IncludedIds, int Omitted);

/// <summary>Deterministic digest text (spec §2.6; no LLM).</summary>
public static class NotifyDigestComposer
{
    /// <summary>Last line of every digest.</summary>
    public const string Footer = "(full text: ask me, or history_search)";

    private const int MaxLabelChars = 80;

    // Room for "\n(+999 more — ask me)".
    private const int OverflowReserve = 24;

    /// <summary>Composes one digest of <paramref name="items"/>; times are owner-local (<paramref name="zone"/>).</summary>
    public static NotifyDigestMessage Compose(IReadOnlyList<QueuedNotification> items, NotifyDigestLimits limits, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(zone);
        if (items.Count == 0)
        {
            throw new ArgumentException("A digest needs at least one item.", nameof(items));
        }

        var ordered = items.OrderBy(item => item.QueuedAt).ThenBy(item => item.QueueId, StringComparer.Ordinal).ToList();
        var first = Clock(ordered[0].QueuedAt, zone);
        var last = Clock(ordered[^1].QueuedAt, zone);
        var range = string.Equals(first, last, StringComparison.Ordinal) ? first : first + "–" + last;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"While you were away — {ordered.Count} {(ordered.Count == 1 ? "update" : "updates")} (queued {range}):");

        var lineBudget = limits.MaxChars - Footer.Length - 1 - OverflowReserve;
        var lines = 0;
        foreach (var item in ordered)
        {
            var line = $"• {Clock(item.QueuedAt, zone)} · {Flatten(item.ProducerLabel, MaxLabelChars)} — {Flatten(item.Text, limits.ItemChars)}";
            var isLast = lines == ordered.Count - 1;
            if (text.Length + 1 + line.Length > lineBudget + (isLast ? OverflowReserve : 0))
            {
                break;
            }

            text.Append('\n').Append(line);
            lines++;
        }

        var omitted = ordered.Count - lines;
        if (omitted > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"\n(+{omitted} more — ask me)");
        }

        text.Append('\n').Append(Footer);
        var attachments = ordered.AsEnumerable()
            .Reverse()
            .SelectMany(item => (IEnumerable<MediaAttachment>?)item.Attachments ?? Enumerable.Empty<MediaAttachment>())
            .Take(limits.MaxAttachments)
            .ToList();
        return new NotifyDigestMessage(text.ToString(), attachments, ordered.Select(item => item.QueueId).ToList(), omitted);
    }

    private static string Clock(DateTimeOffset instant, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(instant, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string Flatten(string text, int maxChars)
    {
        var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= maxChars ? flat : string.Concat(flat.AsSpan(0, maxChars - 1), "…");
    }
}
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyDigestComposerTests"`
Expected: PASS (6 tests).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyDigestComposer.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyDigestComposerTests.cs
git commit -m "feat(notify): deterministic digest composer" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task A6: Tool-facing texts

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyMessages.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyMessagesTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyMessagesTests
{
    private static readonly TimeZoneInfo Paris = NotifyTestKit.Paris;

    [Fact]
    public void Queued_QuietHours_NamesWindowIdAndDigestTime()
    {
        var queued = new QueueForDigest(NotifyTestKit.Winter(8, 0, day: 30), NotifyReasons.QuietHours, NotifyTestKit.Winter(17, 0, day: 30));

        var text = NotifyMessages.Queued(queued, "nq_1", NotifySettings.Default, NotifyTestKit.Winter(23), Paris);

        Assert.Equal("Not sent now (quiet hours 22:00–08:00). Queued as nq_1 for the Mon 08:00 digest. Do not resend.", text);
    }

    [Fact]
    public void Queued_HourlyBudgetToday_UsesTodayClock()
    {
        var queued = new QueueForDigest(NotifyTestKit.Winter(11), NotifyReasons.HourlyBudget, NotifyTestKit.Winter(23));

        var text = NotifyMessages.Queued(queued, "nq_2", NotifySettings.Default, NotifyTestKit.Winter(10, 20), Paris);

        Assert.Equal("Not sent now (hourly notification budget of 4 used). Queued as nq_2 for the 11:00 digest. Do not resend.", text);
    }

    [Fact]
    public void Queued_UrgentOverQuota_Prefixed()
    {
        var queued = new QueueForDigest(NotifyTestKit.Winter(8, 0, day: 30), NotifyReasons.QuietHours, NotifyTestKit.Winter(17, 0, day: 30)) { UrgentQuotaExceeded = true };

        var text = NotifyMessages.Queued(queued, "nq_3", NotifySettings.Default, NotifyTestKit.Winter(23), Paris);

        Assert.StartsWith("Urgent quota (6/day) used; governed as a normal notification: Not sent now (quiet hours", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Muted_TaskRule_NamesLabelRuleAndDate()
    {
        var rule = new MuteRule("mr_1", MuteKeyTypes.Task, "t1") { Label = "weather", CreatedAt = NotifyTestKit.Winter(9, 0, day: 28) };

        Assert.Equal("Not sent: the owner muted notifications for task \"weather\" (rule mr_1, 2026-11-28). Do not resend.", NotifyMessages.Muted(rule, Paris));
    }

    [Fact]
    public void Muted_TopicRule_NamesKeywords()
    {
        var rule = new MuteRule("mr_2", MuteKeyTypes.Topic, "rain weather") { CreatedAt = NotifyTestKit.Winter(9, 0, day: 28) };

        Assert.Equal("Not sent: the owner muted notifications about \"rain weather\" (rule mr_2, 2026-11-28). Do not resend.", NotifyMessages.Muted(rule, Paris));
    }

    [Fact]
    public void Expired_NamesNextAllowedTime()
    {
        Assert.Equal(
            "Not sent: it would expire before the next allowed time (Mon 08:00). Do not resend.",
            NotifyMessages.Expired(NotifyTestKit.Winter(8, 0, day: 30), NotifyTestKit.Winter(23), Paris));
    }

    [Fact]
    public void UrgentDowngradedSent_SaysSoAndKeepsSuccess()
    {
        Assert.Equal("Urgent quota (6/day) used; sent as a normal notification.", NotifyMessages.UrgentDowngradedSent(NotifySettings.Default));
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyMessagesTests"`
Expected: build error.

- [ ] **Step 3: Implement** `NotifyMessages.cs`:
```csharp
using System.Globalization;
using Cortex.Contained.Agent.Host.Agent.Context;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Agent-facing texts of governed sends (spec §5). They always end "Do not resend." when nothing was sent.</summary>
public static class NotifyMessages
{
    /// <summary>The send was queued for a digest.</summary>
    public static string Queued(QueueForDigest queued, string queueId, NotifySettings settings, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(queued);
        ArgumentNullException.ThrowIfNull(settings);
        var why = queued.Reason switch
        {
            NotifyReasons.QuietHours => "quiet hours " + settings.QuietWindowText,
            NotifyReasons.HourlyBudget => string.Create(CultureInfo.InvariantCulture, $"hourly notification budget of {settings.HourlyBudget} used"),
            _ => string.Create(CultureInfo.InvariantCulture, $"daily notification budget of {settings.DailyBudget} used"),
        };
        var text = $"Not sent now ({why}). Queued as {queueId} for the {StateTime.Clock(queued.ReleaseAt, now, zone)} digest. Do not resend.";
        return queued.UrgentQuotaExceeded ? UrgentPrefix(settings) + "governed as a normal notification: " + text : text;
    }

    /// <summary>A mute rule suppressed the send.</summary>
    public static string Muted(MuteRule rule, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(zone);
        var what = rule.KeyType switch
        {
            MuteKeyTypes.Task => $"for task \"{rule.Label ?? rule.KeyValue}\"",
            MuteKeyTypes.Topic => $"about \"{rule.KeyValue}\"",
            _ => $"from {rule.Label ?? rule.KeyValue}",
        };
        var created = TimeZoneInfo.ConvertTime(rule.CreatedAt, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return $"Not sent: the owner muted notifications {what} (rule {rule.Id}, {created}). Do not resend.";
    }

    /// <summary>The send would expire before the next allowed time.</summary>
    public static string Expired(DateTimeOffset releaseAt, DateTimeOffset now, TimeZoneInfo zone) =>
        $"Not sent: it would expire before the next allowed time ({StateTime.Clock(releaseAt, now, zone)}). Do not resend.";

    /// <summary>An urgent send over quota that was sent anyway (active hours, budget left).</summary>
    public static string UrgentDowngradedSent(NotifySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return UrgentPrefix(settings) + "sent as a normal notification.";
    }

    private static string UrgentPrefix(NotifySettings settings) =>
        string.Create(CultureInfo.InvariantCulture, $"Urgent quota ({settings.UrgentPerDay}/day) used; ");
}
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyMessagesTests"`
Expected: PASS (7 tests).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyMessages.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyMessagesTests.cs
git commit -m "feat(notify): agent-facing governance texts" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task A7: Part A related tests

- [ ] **Step 1: Run every governance test and the neighbouring outbox/state-tail suites**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~Outbound|FullyQualifiedName~Agent.Context"`
Expected: PASS. Part A adds no wiring, so nothing else can change; fix any analyzer error in the new files
(`dotnet build cortex-contained.sln` must be warning-free) before continuing.

- [ ] **Step 2: Commit** (only if a fix was needed)
```powershell
git add -A src/Cortex.Contained.Agent.Host/Outbound/Governance tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance
git commit -m "test(notify): part A green" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

# Part B — Queue, decorator, digest delivery, expiry, urgency (behaviour on)

### Task B1: `Deferred` message category

**Files:**
- Modify: `src/Cortex.Contained.Contracts/Hub/HubTypes.cs` (enum `MessageCategory`, after `Undelivered = 5`)
- Modify: `src/Cortex.Contained.Agent.Host/Events/MessageEvents.cs` (`TypeFor`)
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/DeferredCategoryTests.cs`

- [ ] **Step 1: Write the failing test**
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class DeferredCategoryTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    [Fact]
    public void TypeFor_Deferred_IsInternalNoteNotMessageSent()
    {
        Assert.Equal(EventTypes.InternalNote, MessageEvents.TypeFor("assistant", MessageCategory.Deferred));
    }

    [Fact]
    public async Task GetMessages_HistoryView_HidesDeferredRows()
    {
        await this.h.Store.SaveMessageAsync("assistant", "discord-dm", "assistant", "queued text", NotifyTestKit.Winter(23), category: MessageCategory.Deferred);

        Assert.Empty(await this.h.Store.GetMessagesAsync("discord-dm"));
        Assert.Single(await this.h.Store.GetMessagesAsync("discord-dm", visibility: MessageVisibility.All));
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~DeferredCategoryTests"`
Expected: build error — `MessageCategory.Deferred` does not exist.

- [ ] **Step 3: Implement**

In `HubTypes.cs`, after `Undelivered = 5,` add:
```csharp

    /// <summary>A governed notification queued for the next digest (proactivity governance). Hidden from the chat UI,
    /// seeding, recall and history injection; it becomes <see cref="Proactive"/> when digested and
    /// <see cref="Undelivered"/> when it expires.</summary>
    Deferred = 6,
```
In `MessageEvents.TypeFor`, change the first arm to:
```csharp
        MessageCategory.Internal or MessageCategory.Deferred => EventTypes.InternalNote,
```
(No other allow-list changes: history `IN (0, 2, 3, 4, 5)`, seeding `= 0` and the index `(0, 1, 2, 3)` already exclude 6.)

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~DeferredCategoryTests"`
Expected: PASS (2 tests).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Contracts/Hub/HubTypes.cs src/Cortex.Contained.Agent.Host/Events/MessageEvents.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/DeferredCategoryTests.cs
git commit -m "feat(notify): Deferred message category for queued notifications" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B2: `digest` outbox kind, governance members on requests/results

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Outbound/OutboundKind.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Outbound/OutboundRequest.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Outbound/OutboxExtra.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Outbound/OutboxResult.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Outbound/OutboxOptions.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Outbound/BridgeOutboundTransport.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/DigestKindTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class DigestKindTests
{
    [Fact]
    public void Digest_RoundTripsAndBypassesPolicy()
    {
        Assert.Equal("digest", OutboundKind.Digest.ToWire());
        Assert.Equal(OutboundKind.Digest, OutboundKinds.Parse("digest"));
        Assert.False(OutboundKind.Digest.IsPolicyGated());
        Assert.False(OutboundKind.Digest.IsReportAcknowledged());
        Assert.Equal("proactive", OutboundKind.Digest.Via());
    }

    [Theory]
    [InlineData(OutboundKind.Proactive, true)]
    [InlineData(OutboundKind.Followup, true)]
    [InlineData(OutboundKind.Greeting, false)]
    [InlineData(OutboundKind.Reply, false)]
    [InlineData(OutboundKind.Digest, false)]
    [InlineData(OutboundKind.TaskRecord, false)]
    public void IsGoverned_OnlyProactiveAndFollowup(OutboundKind kind, bool expected)
    {
        Assert.Equal(expected, kind.IsGoverned());
    }

    [Fact]
    public void ExpiryFor_Digest_UsesTheProactiveExpiry()
    {
        Assert.Equal(TimeSpan.FromSeconds(600), new OutboxOptions().ExpiryFor(OutboundKind.Digest, isVoice: false));
    }

    [Fact]
    public void Extra_Urgent_PersistedOnlyWhenTrue()
    {
        Assert.Contains("\"urgent\":true", OutboxExtra.From(OutboxHarness.Proactive("k1") with { Urgent = true }, "m1").Serialize(), StringComparison.Ordinal);
        Assert.DoesNotContain("urgent", OutboxExtra.From(OutboxHarness.Proactive("k2"), "m2").Serialize(), StringComparison.Ordinal);
        Assert.True(OutboxExtra.Deserialize("{\"urgent\":true}").Urgent);
    }

    [Fact]
    public async Task Transport_Digest_IsSentAsAProactiveMessage()
    {
        var client = Substitute.For<IAgentHubClient>();
        client.OnProactiveMessage(Arg.Any<ProactiveMessage>()).Returns(new ProactiveMessageResult { Success = true });
        var transport = new BridgeOutboundTransport(() => client, static () => false, static () => new OutboxOptions(), new FakeTimeProvider());

        var outcome = await transport.SendAsync(
            new OutboxEnvelope("ob_1", OutboundKind.Digest, "discord-dm", null, "corr-1", "While you were away", new OutboxExtra()),
            CancellationToken.None);

        Assert.Equal(TransportResult.Delivered, outcome.Result);
        await client.Received(1).OnProactiveMessage(Arg.Is<ProactiveMessage>(m => m.Text == "While you were away" && m.OutboxId == "ob_1" && m.ChannelId == "discord-dm"));
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~DigestKindTests"`
Expected: build error.

- [ ] **Step 3: Implement**

`OutboundKind.cs`:
- In the enum, after `TaskRecord,` add:
```csharp

    /// <summary>One code-built digest of queued governed notifications (proactivity governance).</summary>
    Digest,
```
- In `ToWire` add `OutboundKind.Digest => "digest",` before the `_` arm; in `Parse` add `"digest" => OutboundKind.Digest,` before the `_` arm.
- Add to `OutboundKinds`:
```csharp
    /// <summary>True for kinds proactivity governance applies to: <c>proactive</c> and <c>followup</c>.</summary>
    public static bool IsGoverned(this OutboundKind kind) => kind is OutboundKind.Proactive or OutboundKind.Followup;
```

`OutboundRequest.cs` — add after `DedupScope`:
```csharp
    /// <summary>Governance: send as urgent (bypasses quiet hours and the budget; counts toward the urgent quota).</summary>
    public bool Urgent { get; init; }

    /// <summary>Governance: an <c>UrgentReasons</c> value when <see cref="Urgent"/>.</summary>
    public string? UrgentReason { get; init; }

    /// <summary>Governance: drop the send when it cannot be delivered within this time (<c>send_message expiresInMinutes</c>).</summary>
    public TimeSpan? NotifyExpiresAfter { get; init; }
```

`OutboxExtra.cs` — add after `Interrupted`:
```csharp
    /// <summary>Sent as urgent (counted by the governance urgent quota).</summary>
    public bool Urgent { get; init; }
```
and in `From(...)` add `Urgent = request.Urgent,` after `Interrupted = request.Hints.Interrupted,`.

`OutboxResult.cs` — add after `Replayed`:
```csharp
    /// <summary>Governance outcome: null (not governed, or sent), <c>queued</c>, <c>muted</c> or <c>expired</c>.</summary>
    public string? Governance { get; init; }

    /// <summary>Queue item (<c>nq_…</c>) of a queued send.</summary>
    public string? QueueId { get; init; }

    /// <summary>When a queued send will be released.</summary>
    public DateTimeOffset? ReleaseAt { get; init; }

    /// <summary>Agent-facing governance text (queued, muted, expired, or an urgent send governed as normal).</summary>
    public string? GovernanceNote { get; init; }
```

`OutboxOptions.ExpiryFor` — replace the middle line `: kind.IsPolicyGated() ? this.ProactiveExpirySeconds` with:
```csharp
        : kind.IsPolicyGated() || kind == OutboundKind.Digest ? this.ProactiveExpirySeconds
```

`BridgeOutboundTransport.SendAsync` — change the first switch arm to:
```csharp
                OutboundKind.Proactive or OutboundKind.Greeting or OutboundKind.Digest => await this.SendProactiveAsync(hub, envelope, timeout).ConfigureAwait(false),
```

- [ ] **Step 4: Run the new tests and the whole outbox suite**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~DigestKindTests|FullyQualifiedName~Outbound"`
Expected: PASS (existing outbox tests unchanged: the new kind is never produced yet).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/DigestKindTests.cs
git commit -m "feat(notify): digest outbox kind and governance members on requests and results" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B3: `NotifyQueue` table and store

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Events/EventIds.cs`
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyQueueRow.cs`
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/INotifyQueueStore.cs`
- Create: `src/Cortex.Contained.Agent.Host/Storage/MessageStore.NotifyQueue.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Storage/MessageStore.cs` (schema init, L668)
- Modify: `src/Cortex.Contained.Agent.Host/Storage/MessageStore.History.cs` (purge, L269)
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyQueueStoreTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyQueueStoreTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private static NotifyQueueRow Row(string key, DateTimeOffset now, DateTimeOffset releaseAt, string channel = "discord-dm") => new()
    {
        Id = EventIds.NewQueueId(),
        IdempotencyKey = key,
        Kind = "proactive",
        ChannelId = channel,
        ProducerKey = "task:t1",
        ProducerKind = AuthorKinds.ScheduledTask,
        ProducerLabel = "weather",
        Reason = NotifyReasons.QuietHours,
        ReleaseAt = releaseAt,
        ExpiresAt = releaseAt.AddHours(10),
        State = NotifyQueueStates.Queued,
        CreatedAt = now,
        UpdatedAt = now,
    };

    private static MessageRecord Payload(string text, DateTimeOffset now, string channel = "discord-dm") => new()
    {
        UserId = "assistant",
        ChannelId = channel,
        Role = "assistant",
        Content = text,
        Timestamp = now,
        MessageId = Guid.NewGuid().ToString("N"),
        Category = MessageCategory.Deferred,
    };

    private Task<NotifyQueueInsertResult> EnqueueAsync(string key, string text = "Rain", string channel = "discord-dm") =>
        this.h.Store.EnqueueNotificationAsync(Row(key, NotifyTestKit.Winter(23), NotifyTestKit.Winter(8, 0, day: 30), channel), Payload(text, NotifyTestKit.Winter(23), channel), CancellationToken.None);

    [Fact]
    public async Task Enqueue_WritesDeferredMessageAndQueuedRow()
    {
        var result = await this.EnqueueAsync("k1");

        Assert.True(result.Created);
        var message = await this.h.MessageAsync("discord-dm", result.Row.MessageRowId);
        Assert.Equal(MessageCategory.Deferred, message.Category);
        Assert.Equal("Rain", message.Content);
        var stored = await this.h.Store.GetNotificationAsync(result.Row.Id, CancellationToken.None);
        Assert.Equal(NotifyQueueStates.Queued, stored!.State);
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), stored.ReleaseAt);
        Assert.Equal("weather", stored.ProducerLabel);
    }

    [Fact]
    public async Task Enqueue_SameKey_ReturnsExistingWithoutSecondMessage()
    {
        var first = await this.EnqueueAsync("k1");

        var second = await this.EnqueueAsync("k1", "Rain again");

        Assert.False(second.Created);
        Assert.Equal(first.Row.Id, second.Row.Id);
        Assert.Single(await this.h.Store.GetMessagesAsync("discord-dm", visibility: MessageVisibility.All));
        Assert.Equal(first.Row.Id, (await this.h.Store.GetNotificationByKeyAsync("k1", CancellationToken.None))!.Id);
    }

    [Fact]
    public async Task MarkDigested_FlipsMessageToProactiveAndSetsTheDigest()
    {
        var item = await this.EnqueueAsync("k1");

        var changed = await this.h.Store.MarkNotificationsDigestedAsync([item.Row.Id], "ob_x", NotifyTestKit.Winter(8, 1, day: 30), CancellationToken.None);

        Assert.Equal(1, changed);
        var stored = await this.h.Store.GetNotificationAsync(item.Row.Id, CancellationToken.None);
        Assert.Equal(NotifyQueueStates.Digested, stored!.State);
        Assert.Equal("ob_x", stored.DigestOutboxId);
        Assert.Equal(MessageCategory.Proactive, (await this.h.MessageAsync("discord-dm", item.Row.MessageRowId)).Category);
        Assert.Equal(0, await this.h.Store.CountQueuedNotificationsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Expire_FlipsMessageToUndelivered()
    {
        var item = await this.EnqueueAsync("k1");

        Assert.True(await this.h.Store.ExpireNotificationAsync(item.Row.Id, NotifyTestKit.Winter(9, 0, day: 30), CancellationToken.None));
        Assert.False(await this.h.Store.ExpireNotificationAsync(item.Row.Id, NotifyTestKit.Winter(9, 0, day: 30), CancellationToken.None));

        Assert.Equal(NotifyQueueStates.Expired, (await this.h.Store.GetNotificationAsync(item.Row.Id, CancellationToken.None))!.State);
        Assert.Equal(MessageCategory.Undelivered, (await this.h.MessageAsync("discord-dm", item.Row.MessageRowId)).Category);
    }

    [Fact]
    public async Task CountBudget_CountsLiveGovernedAndDigestRowsOnly()
    {
        var now = this.h.Time.GetUtcNow();
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("p1", "one"), CancellationToken.None);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("p2", "two") with { Urgent = true }, CancellationToken.None);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("d1", "digest") with { Kind = OutboundKind.Digest }, CancellationToken.None);
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("g1", "hello", kind: OutboundKind.Greeting), CancellationToken.None);
        await this.h.Outbox.SendAsync(OutboxHarness.Reply("c1"), CancellationToken.None);
        this.h.Transport.Default = new TransportOutcome(TransportResult.Rejected) { ErrorClass = "rejected" };
        await this.h.Outbox.SendAsync(OutboxHarness.Proactive("p3", "three"), CancellationToken.None);

        var counts = await this.h.Store.CountNotifyBudgetAsync(now.AddHours(-10), now.AddHours(-1), CancellationToken.None);
        Assert.Equal(new NotifyBudgetCounts(SentToday: 3, SentLastHour: 3, UrgentToday: 1), counts);

        this.h.Time.Advance(TimeSpan.FromHours(2));
        var later = this.h.Time.GetUtcNow();
        Assert.Equal(new NotifyBudgetCounts(3, 0, 1), await this.h.Store.CountNotifyBudgetAsync(now.AddHours(-10), later.AddHours(-1), CancellationToken.None));
    }

    [Fact]
    public async Task LatestOwnerChannel_IsTheChannelOfTheLastUserMessage()
    {
        await this.h.Store.SaveMessageAsync("u", "webchat-default", "user", "hi", NotifyTestKit.Winter(9));
        await this.h.Store.SaveMessageAsync("u", "discord-dm", "user", "yo", NotifyTestKit.Winter(9, 5));
        await this.h.Store.SaveMessageAsync("assistant", "webchat-default", "assistant", "x", NotifyTestKit.Winter(9, 6));

        Assert.Equal("discord-dm", await this.h.Store.GetLatestOwnerChannelAsync(CancellationToken.None));
    }

    [Fact]
    public async Task NextReleaseAt_IsTheEarliestQueuedRelease()
    {
        Assert.Null(await this.h.Store.GetNextReleaseAtAsync(CancellationToken.None));
        await this.EnqueueAsync("k1");

        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), await this.h.Store.GetNextReleaseAtAsync(CancellationToken.None));
        Assert.Single(await this.h.Store.ListQueuedNotificationsAsync(10, CancellationToken.None));
    }

    [Fact]
    public async Task Purge_OfTheChannel_DeletesItsQueueRows()
    {
        var item = await this.EnqueueAsync("k1");

        await this.h.Store.PurgeAsync(new MessagePurgeRequest(new HistoryPurgeScope("discord-dm", null)), CancellationToken.None);

        Assert.Null(await this.h.Store.GetNotificationAsync(item.Row.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Prune_RemovesSettledRowsOnly()
    {
        var digested = await this.EnqueueAsync("k1");
        var queued = await this.EnqueueAsync("k2");
        await this.h.Store.MarkNotificationsDigestedAsync([digested.Row.Id], "ob_x", NotifyTestKit.Winter(8, 1, day: 30), CancellationToken.None);

        var pruned = await this.h.Store.PruneNotificationsAsync(NotifyTestKit.Winter(9, 0, day: 30), CancellationToken.None);

        Assert.Equal(1, pruned);
        Assert.Null(await this.h.Store.GetNotificationAsync(digested.Row.Id, CancellationToken.None));
        Assert.NotNull(await this.h.Store.GetNotificationAsync(queued.Row.Id, CancellationToken.None));
    }
}
```
If `MessagePurgeRequest`/`HistoryPurgeScope` live in a different namespace than `Storage`/`History`, take the `using`s from
`tests/Cortex.Contained.Agent.Host.Tests/Events/PurgeEventTests.cs`.

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyQueueStoreTests"`
Expected: build error.

- [ ] **Step 3: Implement**

`EventIds.cs` — after `OutboxPrefix` add:
```csharp
    /// <summary>Prefix of a notification queue item ID.</summary>
    public const string QueuePrefix = "nq_";

    /// <summary>Prefix of a mute rule ID.</summary>
    public const string MuteRulePrefix = "mr_";
```
and after `NewOutboxId()`:
```csharp
    /// <summary>A new notification queue item ID.</summary>
    public static string NewQueueId() => QueuePrefix + Next();

    /// <summary>A new mute rule ID.</summary>
    public static string NewMuteRuleId() => MuteRulePrefix + Next();
```

`NotifyQueueRow.cs`:
```csharp
using System.Text.Json;
using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>One <c>NotifyQueue</c> row: a governed send waiting for its digest. Its text lives in <c>Messages</c>.</summary>
public sealed record NotifyQueueRow
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary><c>nq_…</c>.</summary>
    public required string Id { get; init; }

    /// <summary>The producer's idempotency key (a replayed tool call queues once).</summary>
    public required string IdempotencyKey { get; init; }

    /// <summary>Payload row (category <c>Deferred</c> while queued).</summary>
    public long MessageRowId { get; init; }

    /// <summary>Wire kind of the original send.</summary>
    public required string Kind { get; init; }

    /// <summary>Channel the producer targeted.</summary>
    public required string ChannelId { get; init; }

    /// <summary>See <see cref="NotifyProducer.Key"/>.</summary>
    public required string ProducerKey { get; init; }

    /// <summary>See <see cref="NotifyProducer.Kind"/>.</summary>
    public required string ProducerKind { get; init; }

    /// <summary>See <see cref="NotifyProducer.Label"/>.</summary>
    public string? ProducerLabel { get; init; }

    /// <summary>Producing run.</summary>
    public string? RunId { get; init; }

    /// <summary>A <see cref="NotifyReasons"/> queue reason.</summary>
    public required string Reason { get; init; }

    /// <summary>Digest time.</summary>
    public required DateTimeOffset ReleaseAt { get; init; }

    /// <summary>Dropped (never digested) after this.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>A <see cref="NotifyQueueStates"/> value.</summary>
    public required string State { get; init; }

    /// <summary>Serialized images (cleared when the row settles).</summary>
    public string? AttachmentsJson { get; init; }

    /// <summary>The digest outbox row that delivered it.</summary>
    public string? DigestOutboxId { get; init; }

    /// <summary>Queue time.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Last state change.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>JSON for <see cref="AttachmentsJson"/> (null when there are none).</summary>
    public static string? SerializeAttachments(IReadOnlyList<MediaAttachment>? attachments) =>
        attachments is { Count: > 0 } ? JsonSerializer.Serialize(attachments, Json) : null;

    /// <summary>Reads <see cref="AttachmentsJson"/>.</summary>
    public static IReadOnlyList<MediaAttachment>? DeserializeAttachments(string? json) =>
        string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<List<MediaAttachment>>(json, Json);
}

/// <summary><c>NotifyQueue.State</c> values.</summary>
public static class NotifyQueueStates
{
    /// <summary>Waiting for its digest.</summary>
    public const string Queued = "queued";

    /// <summary>Delivered inside a digest.</summary>
    public const string Digested = "digested";

    /// <summary>Dropped: older than its expiry.</summary>
    public const string Expired = "expired";
}

/// <summary>Result of <see cref="INotifyQueueStore.EnqueueNotificationAsync"/>.</summary>
/// <param name="Row">The stored row (the existing one when the key was taken).</param>
/// <param name="Created">False when the idempotency key already existed (nothing written).</param>
public sealed record NotifyQueueInsertResult(NotifyQueueRow Row, bool Created);

/// <summary>Budget counts derived from <c>Outbox</c> rows.</summary>
/// <param name="SentToday">Since owner-local midnight.</param>
/// <param name="SentLastHour">In the last 60 minutes.</param>
/// <param name="UrgentToday">Urgent ones since owner-local midnight.</param>
public sealed record NotifyBudgetCounts(int SentToday, int SentLastHour, int UrgentToday);
```

`INotifyQueueStore.cs`:
```csharp
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Persistence of the <c>NotifyQueue</c> table and the governance budget (implemented by <see cref="MessageStore"/>).</summary>
public interface INotifyQueueStore
{
    /// <summary>In one transaction: when the key is free, stores <paramref name="payload"/> and <paramref name="row"/>; otherwise returns the existing row.</summary>
    Task<NotifyQueueInsertResult> EnqueueNotificationAsync(NotifyQueueRow row, MessageRecord payload, CancellationToken cancellationToken);

    /// <summary>The row with <paramref name="queueId"/>, or null.</summary>
    Task<NotifyQueueRow?> GetNotificationAsync(string queueId, CancellationToken cancellationToken);

    /// <summary>The row with <paramref name="idempotencyKey"/>, or null.</summary>
    Task<NotifyQueueRow?> GetNotificationByKeyAsync(string idempotencyKey, CancellationToken cancellationToken);

    /// <summary>Queued rows, oldest first.</summary>
    Task<IReadOnlyList<NotifyQueueRow>> ListQueuedNotificationsAsync(int limit, CancellationToken cancellationToken);

    /// <summary>Number of queued rows.</summary>
    Task<int> CountQueuedNotificationsAsync(CancellationToken cancellationToken);

    /// <summary>Earliest release time of a queued row, or null.</summary>
    Task<DateTimeOffset?> GetNextReleaseAtAsync(CancellationToken cancellationToken);

    /// <summary>Queued rows → <c>digested</c> (payload → <c>Proactive</c>); returns how many changed.</summary>
    Task<int> MarkNotificationsDigestedAsync(IReadOnlyList<string> queueIds, string digestOutboxId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>A queued row → <c>expired</c> (payload → <c>Undelivered</c>); false when it was not queued.</summary>
    Task<bool> ExpireNotificationAsync(string queueId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Live <c>proactive|followup|digest</c> outbox rows since <paramref name="dayStart"/> / <paramref name="hourAgo"/>.</summary>
    Task<NotifyBudgetCounts> CountNotifyBudgetAsync(DateTimeOffset dayStart, DateTimeOffset hourAgo, CancellationToken cancellationToken);

    /// <summary>Channel of the newest owner message (role user, category Normal), or null.</summary>
    Task<string?> GetLatestOwnerChannelAsync(CancellationToken cancellationToken);

    /// <summary>Deletes settled rows last updated before <paramref name="updatedBefore"/>.</summary>
    Task<int> PruneNotificationsAsync(DateTimeOffset updatedBefore, CancellationToken cancellationToken);
}
```

`MessageStore.NotifyQueue.cs`:
```csharp
using System.Globalization;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>
/// The proactivity-governance queue (<c>NotifyQueue</c>) in <c>messages.db</c>: encrypted, single writer, purge
/// transaction. A row and its <c>Deferred</c> payload are written in one transaction; settling a row changes the
/// payload's category in the same transaction.
/// </summary>
public sealed partial class MessageStore : INotifyQueueStore
{
    private const string NotifyQueueColumns =
        "Id, IdempotencyKey, MessageRowId, Kind, ChannelId, ProducerKey, ProducerKind, ProducerLabel, RunId, Reason, ReleaseAt, ExpiresAt, State, AttachmentsJson, DigestOutboxId, CreatedAt, UpdatedAt";

    private const string NotifyQueueValues =
        "@id, @key, @messageRowId, @kind, @channelId, @producerKey, @producerKind, @producerLabel, @runId, @reason, @releaseAt, @expiresAt, @state, @attachments, @digest, @created, @updated";

    private const string BudgetKinds = "('proactive', 'followup', 'digest')";

    private const string BudgetStates = "('pending', 'sending', 'sent', 'delivered', 'ambiguous')";

    /// <inheritdoc />
    public Task<NotifyQueueInsertResult> EnqueueNotificationAsync(NotifyQueueRow row, MessageRecord payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(payload);
        return this.WriteAsync(
            async transaction =>
            {
                await using (var find = this.WriterCommand(transaction, $"SELECT {NotifyQueueColumns} FROM NotifyQueue WHERE IdempotencyKey = @key;"))
                {
                    find.Parameters.AddWithValue("@key", row.IdempotencyKey);
                    await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        return new NotifyQueueInsertResult(ReadNotifyQueue(reader), Created: false);
                    }
                }

                var messageRowId = await this.InsertRowAsync(transaction, payload, cancellationToken).ConfigureAwait(false);
                await this.InsertEventAsync(transaction, MessageEvents.ForInsert(payload with { Id = messageRowId }, RunScope.Current), cancellationToken).ConfigureAwait(false);
                var stored = row with { MessageRowId = messageRowId };
                await using var insert = this.WriterCommand(transaction, $"INSERT INTO NotifyQueue ({NotifyQueueColumns}) VALUES ({NotifyQueueValues});");
                BindNotifyQueue(insert, stored);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return new NotifyQueueInsertResult(stored, Created: true);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<NotifyQueueRow?> GetNotificationAsync(string queueId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queueId);
        return this.ReadOneNotificationAsync("Id = @value", queueId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<NotifyQueueRow?> GetNotificationByKeyAsync(string idempotencyKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        return this.ReadOneNotificationAsync("IdempotencyKey = @value", idempotencyKey, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<NotifyQueueRow>> ListQueuedNotificationsAsync(int limit, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {NotifyQueueColumns} FROM NotifyQueue WHERE State = 'queued' ORDER BY CreatedAt LIMIT @limit;";
        cmd.Parameters.AddWithValue("@limit", limit);
        var rows = new List<NotifyQueueRow>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(ReadNotifyQueue(reader));
        }

        return rows;
    }

    /// <inheritdoc />
    public async Task<int> CountQueuedNotificationsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM NotifyQueue WHERE State = 'queued';";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    public async Task<DateTimeOffset?> GetNextReleaseAtAsync(CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT MIN(ReleaseAt) FROM NotifyQueue WHERE State = 'queued';";
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is string text ? SqliteDateTimeText.Parse(text) : null;
    }

    /// <inheritdoc />
    public Task<int> MarkNotificationsDigestedAsync(IReadOnlyList<string> queueIds, string digestOutboxId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(queueIds);
        ArgumentException.ThrowIfNullOrWhiteSpace(digestOutboxId);
        return this.WriteAsync(
            async transaction =>
            {
                var changed = 0;
                foreach (var queueId in queueIds)
                {
                    if (await this.SettleNotificationAsync(transaction, queueId, NotifyQueueStates.Digested, MessageCategory.Proactive, digestOutboxId, at, cancellationToken).ConfigureAwait(false))
                    {
                        changed++;
                    }
                }

                return changed;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> ExpireNotificationAsync(string queueId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queueId);
        return this.WriteAsync(
            transaction => this.SettleNotificationAsync(transaction, queueId, NotifyQueueStates.Expired, MessageCategory.Undelivered, null, at, cancellationToken),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<NotifyBudgetCounts> CountNotifyBudgetAsync(DateTimeOffset dayStart, DateTimeOffset hourAgo, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT
              COALESCE(SUM(CASE WHEN CreatedAt >= @day THEN 1 ELSE 0 END), 0),
              COALESCE(SUM(CASE WHEN CreatedAt >= @hour THEN 1 ELSE 0 END), 0),
              COALESCE(SUM(CASE WHEN CreatedAt >= @day AND json_extract(ExtraJson, '$.urgent') = 1 THEN 1 ELSE 0 END), 0)
            FROM Outbox
            WHERE Kind IN {BudgetKinds} AND State IN {BudgetStates} AND CreatedAt >= @since;
            """;
        cmd.Parameters.AddWithValue("@day", SqliteDateTimeText.Format(dayStart));
        cmd.Parameters.AddWithValue("@hour", SqliteDateTimeText.Format(hourAgo));
        cmd.Parameters.AddWithValue("@since", SqliteDateTimeText.Format(dayStart < hourAgo ? dayStart : hourAgo));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return new NotifyBudgetCounts(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    /// <inheritdoc />
    public async Task<string?> GetLatestOwnerChannelAsync(CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT ChannelId FROM Messages WHERE Role = 'user' AND Category = 0 ORDER BY Id DESC LIMIT 1;";
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    /// <inheritdoc />
    public Task<int> PruneNotificationsAsync(DateTimeOffset updatedBefore, CancellationToken cancellationToken) =>
        this.WriteAsync(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, "DELETE FROM NotifyQueue WHERE State <> 'queued' AND UpdatedAt < @before;");
                cmd.Parameters.AddWithValue("@before", SqliteDateTimeText.Format(updatedBefore));
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    /// <summary>Inside the purge transaction (after the <c>Messages</c> delete): queue rows whose payload is gone.</summary>
    private async Task DeleteNotifyRowsForPurgeAsync(SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var orphans = this.WriterCommand(transaction, "DELETE FROM NotifyQueue WHERE MessageRowId NOT IN (SELECT Id FROM Messages);");
        await orphans.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> SettleNotificationAsync(SqliteTransaction transaction, string queueId, string state, MessageCategory category, string? digestOutboxId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        long messageRowId;
        string channelId;
        await using (var update = this.WriterCommand(transaction, """
            UPDATE NotifyQueue SET State = @state, DigestOutboxId = COALESCE(@digest, DigestOutboxId), AttachmentsJson = NULL, UpdatedAt = @at
            WHERE Id = @id AND State = 'queued'
            RETURNING MessageRowId, ChannelId;
            """))
        {
            update.Parameters.AddWithValue("@id", queueId);
            update.Parameters.AddWithValue("@state", state);
            update.Parameters.AddWithValue("@digest", (object?)digestOutboxId ?? DBNull.Value);
            update.Parameters.AddWithValue("@at", SqliteDateTimeText.Format(at));
            await using var reader = await update.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            messageRowId = reader.GetInt64(0);
            channelId = reader.GetString(1);
        }

        await using var mark = this.WriterCommand(transaction, "UPDATE Messages SET Category = @category WHERE Id = @id AND Category = @deferred;");
        mark.Parameters.AddWithValue("@category", (int)category);
        mark.Parameters.AddWithValue("@deferred", (int)MessageCategory.Deferred);
        mark.Parameters.AddWithValue("@id", messageRowId);
        if (await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0 && category == MessageCategory.Proactive)
        {
            // Now visible to the history index (Deferred never was).
            await this.AppendUpsertAsync(transaction, channelId, [messageRowId], cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private void InitializeNotifyQueueSchema()
    {
        using var cmd = this.writer.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS NotifyQueue (
                Id              TEXT    PRIMARY KEY,
                IdempotencyKey  TEXT    NOT NULL UNIQUE,
                MessageRowId    INTEGER NOT NULL,
                Kind            TEXT    NOT NULL,
                ChannelId       TEXT    NOT NULL,
                ProducerKey     TEXT    NOT NULL,
                ProducerKind    TEXT    NOT NULL,
                ProducerLabel   TEXT    NULL,
                RunId           TEXT    NULL,
                Reason          TEXT    NOT NULL,
                ReleaseAt       TEXT    NOT NULL,
                ExpiresAt       TEXT    NOT NULL,
                State           TEXT    NOT NULL,
                AttachmentsJson TEXT    NULL,
                DigestOutboxId  TEXT    NULL,
                CreatedAt       TEXT    NOT NULL,
                UpdatedAt       TEXT    NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_nq_state   ON NotifyQueue (State, ReleaseAt);
            CREATE INDEX IF NOT EXISTS ix_nq_message ON NotifyQueue (MessageRowId);
            """;
        cmd.ExecuteNonQuery();
    }

    private async Task<NotifyQueueRow?> ReadOneNotificationAsync(string where, string value, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {NotifyQueueColumns} FROM NotifyQueue WHERE {where};";
        cmd.Parameters.AddWithValue("@value", value);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadNotifyQueue(reader) : null;
    }

    private static void BindNotifyQueue(SqliteCommand cmd, NotifyQueueRow row)
    {
        cmd.Parameters.AddWithValue("@id", row.Id);
        cmd.Parameters.AddWithValue("@key", row.IdempotencyKey);
        cmd.Parameters.AddWithValue("@messageRowId", row.MessageRowId);
        cmd.Parameters.AddWithValue("@kind", row.Kind);
        cmd.Parameters.AddWithValue("@channelId", row.ChannelId);
        cmd.Parameters.AddWithValue("@producerKey", row.ProducerKey);
        cmd.Parameters.AddWithValue("@producerKind", row.ProducerKind);
        cmd.Parameters.AddWithValue("@producerLabel", (object?)row.ProducerLabel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@runId", (object?)row.RunId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@reason", row.Reason);
        cmd.Parameters.AddWithValue("@releaseAt", SqliteDateTimeText.Format(row.ReleaseAt));
        cmd.Parameters.AddWithValue("@expiresAt", SqliteDateTimeText.Format(row.ExpiresAt));
        cmd.Parameters.AddWithValue("@state", row.State);
        cmd.Parameters.AddWithValue("@attachments", (object?)row.AttachmentsJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@digest", (object?)row.DigestOutboxId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@created", SqliteDateTimeText.Format(row.CreatedAt));
        cmd.Parameters.AddWithValue("@updated", SqliteDateTimeText.Format(row.UpdatedAt));
    }

    private static NotifyQueueRow ReadNotifyQueue(SqliteDataReader reader) => new()
    {
        Id = reader.GetString(0),
        IdempotencyKey = reader.GetString(1),
        MessageRowId = reader.GetInt64(2),
        Kind = reader.GetString(3),
        ChannelId = reader.GetString(4),
        ProducerKey = reader.GetString(5),
        ProducerKind = reader.GetString(6),
        ProducerLabel = reader.IsDBNull(7) ? null : reader.GetString(7),
        RunId = reader.IsDBNull(8) ? null : reader.GetString(8),
        Reason = reader.GetString(9),
        ReleaseAt = SqliteDateTimeText.Parse(reader.GetString(10)),
        ExpiresAt = SqliteDateTimeText.Parse(reader.GetString(11)),
        State = reader.GetString(12),
        AttachmentsJson = reader.IsDBNull(13) ? null : reader.GetString(13),
        DigestOutboxId = reader.IsDBNull(14) ? null : reader.GetString(14),
        CreatedAt = SqliteDateTimeText.Parse(reader.GetString(15)),
        UpdatedAt = SqliteDateTimeText.Parse(reader.GetString(16)),
    };
}
```

`MessageStore.cs` — after `this.InitializeOutboxSchema();` (L668) add `this.InitializeNotifyQueueSchema();`.

`MessageStore.History.cs` `PurgeAsync` — after
`await this.DeleteOutboxRowsForPurgeAsync(transaction, request.Scope, cancellationToken).ConfigureAwait(false);` add:
```csharp
                await this.DeleteNotifyRowsForPurgeAsync(transaction, cancellationToken).ConfigureAwait(false);
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyQueueStoreTests|FullyQualifiedName~PurgeEventTests|FullyQualifiedName~OutboxTests"`
Expected: PASS.

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Events/EventIds.cs src/Cortex.Contained.Agent.Host/Outbound/Governance src/Cortex.Contained.Agent.Host/Storage tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyQueueStoreTests.cs
git commit -m "feat(notify): NotifyQueue table, budget counts from outbox rows, purge hook" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B4: Content-free `notify_*` events

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Events/EventTypes.cs`
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyEventRecorder.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyEventRecorderTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyEventRecorderTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();
    private readonly NotifyEventRecorder recorder;

    public NotifyEventRecorderTests()
    {
        this.recorder = new NotifyEventRecorder(this.h.Store, this.h.Time, NullLogger<NotifyEventRecorder>.Instance);
    }

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private static NotifyQueueRow Row(string id) => new()
    {
        Id = id,
        IdempotencyKey = "k-" + id,
        MessageRowId = 7,
        Kind = "proactive",
        ChannelId = "discord-dm",
        ProducerKey = "task:t1",
        ProducerKind = AuthorKinds.ScheduledTask,
        ProducerLabel = "weather secret label",
        Reason = NotifyReasons.QuietHours,
        ReleaseAt = NotifyTestKit.Winter(8, 0, day: 30),
        ExpiresAt = NotifyTestKit.Winter(17, 0, day: 30),
        State = NotifyQueueStates.Queued,
        CreatedAt = NotifyTestKit.Winter(23),
        UpdatedAt = NotifyTestKit.Winter(23),
    };

    private static IDisposable Run(string runId) => RunScope.Begin(new RunProvenance(runId, AuthorKinds.ScheduledTask, "t1", "discord-dm", "scheduled task t1"));

    [Fact]
    public async Task Queued_IsContentFreeAndIdempotent()
    {
        using (Run("run_q"))
        {
            await this.recorder.QueuedAsync(Row("nq_1"), CancellationToken.None);
            await this.recorder.QueuedAsync(Row("nq_1"), CancellationToken.None);
        }

        var queued = Assert.Single(await this.h.Store.ListRunAsync("run_q", CancellationToken.None));
        Assert.Equal(EventTypes.NotifyQueued, queued.Type);
        Assert.Equal("discord-dm", queued.ChannelId);
        Assert.Equal(["kind", "producerKind", "queueId", "reason", "releaseAt"], queued.Payload.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.DoesNotContain("secret", queued.Payload.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Suppressed_Muted_CarriesTheRule()
    {
        using (Run("run_s"))
        {
            await this.recorder.SuppressedAsync("proactive", "discord-dm", NotifyReasons.Muted, "mr_1", queueId: null, CancellationToken.None);
        }

        var suppressed = Assert.Single(await this.h.Store.ListRunAsync("run_s", CancellationToken.None));
        Assert.Equal(EventTypes.NotifySuppressed, suppressed.Type);
        Assert.Equal("mr_1", (string?)suppressed.Payload["ruleId"]);
        Assert.Equal(NotifyReasons.Muted, (string?)suppressed.Payload["reason"]);
    }

    [Fact]
    public async Task Digested_ListsItemIdsAndRange()
    {
        using (Run("run_d"))
        {
            await this.recorder.DigestedAsync("ob_d", "discord-dm", [Row("nq_1"), Row("nq_2") with { CreatedAt = NotifyTestKit.Winter(23, 30) }], CancellationToken.None);
        }

        var digested = Assert.Single(await this.h.Store.ListRunAsync("run_d", CancellationToken.None));
        Assert.Equal(EventTypes.NotifyDigested, digested.Type);
        Assert.Equal(2, (int)digested.Payload["items"]!);
        Assert.Equal("ob_d", (string?)digested.Payload["digestOutboxId"]);
        Assert.Equal(["nq_1", "nq_2"], digested.Payload["itemIds"]!.AsArray().Select(n => (string)n!));
    }

    [Fact]
    public async Task MuteAdded_HasNoChannelSoItSurvivesChannelErasure()
    {
        using (Run("run_m"))
        {
            await this.recorder.MuteAddedAsync(new MuteRule("mr_1", MuteKeyTypes.Topic, "rain") { Label = "rain label" }, CancellationToken.None);
        }

        var added = Assert.Single(await this.h.Store.ListRunAsync("run_m", CancellationToken.None));
        Assert.Equal(EventTypes.NotifyMuteAdded, added.Type);
        Assert.Null(added.ChannelId);
        Assert.DoesNotContain("rain", added.Payload.ToJsonString(), StringComparison.Ordinal);
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyEventRecorderTests"`
Expected: build error.

- [ ] **Step 3: Implement**

`EventTypes.cs` — before `DigestUpdated` add:
```csharp
    /// <summary>A governed notification was queued for a digest (content-free).</summary>
    public const string NotifyQueued = "notify_queued";

    /// <summary>A governed notification was dropped: muted or expired (content-free).</summary>
    public const string NotifySuppressed = "notify_suppressed";

    /// <summary>Queued notifications were delivered in one digest (content-free; item ids only).</summary>
    public const string NotifyDigested = "notify_digested";

    /// <summary>The owner added a mute rule (no keywords or labels).</summary>
    public const string NotifyMuteAdded = "notify_mute_added";

    /// <summary>A mute rule was removed.</summary>
    public const string NotifyMuteRemoved = "notify_mute_removed";
```

`NotifyEventRecorder.cs`:
```csharp
using System.Text.Json.Nodes;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>
/// Records the governance events (spec §6). Payloads hold ids, enums, counts and times only — never message text,
/// keywords or labels. Best effort: a failed append is logged; nothing is recorded while storage is locked.
/// </summary>
public sealed partial class NotifyEventRecorder
{
    private readonly IEventLog log;
    private readonly TimeProvider time;
    private readonly ILogger<NotifyEventRecorder> logger;
    private readonly IStorageState? storage;

    /// <summary>Creates the recorder.</summary>
    public NotifyEventRecorder(IEventLog log, TimeProvider time, ILogger<NotifyEventRecorder> logger, IStorageState? storage = null)
    {
        this.log = log;
        this.time = time;
        this.logger = logger;
        this.storage = storage;
    }

    /// <summary><c>notify_queued</c> for <paramref name="row"/>.</summary>
    public Task QueuedAsync(NotifyQueueRow row, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        return this.AppendAsync(EventTypes.NotifyQueued, row.ChannelId, "notify_queued:" + row.Id, new JsonObject
        {
            ["queueId"] = row.Id,
            ["kind"] = row.Kind,
            ["reason"] = row.Reason,
            ["releaseAt"] = SqliteDateTimeText.Format(row.ReleaseAt),
            ["producerKind"] = row.ProducerKind,
        }, cancellationToken);
    }

    /// <summary><c>notify_suppressed</c>; <paramref name="queueId"/> is set when a queued item expired.</summary>
    public Task SuppressedAsync(string kind, string channelId, string reason, string? ruleId, string? queueId, CancellationToken cancellationToken)
    {
        var payload = new JsonObject { ["kind"] = kind, ["reason"] = reason };
        if (ruleId is not null)
        {
            payload["ruleId"] = ruleId;
        }

        if (queueId is not null)
        {
            payload["queueId"] = queueId;
        }

        return this.AppendAsync(EventTypes.NotifySuppressed, channelId, queueId is null ? null : "notify_suppressed:" + queueId, payload, cancellationToken);
    }

    /// <summary><c>notify_digested</c> for the digest row <paramref name="digestOutboxId"/>.</summary>
    public Task DigestedAsync(string digestOutboxId, string channelId, IReadOnlyList<NotifyQueueRow> items, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        return this.AppendAsync(EventTypes.NotifyDigested, channelId, "notify_digested:" + digestOutboxId, new JsonObject
        {
            ["digestOutboxId"] = digestOutboxId,
            ["items"] = items.Count,
            ["itemIds"] = new JsonArray([.. items.Select(item => (JsonNode?)JsonValue.Create(item.Id))]),
            ["queuedFrom"] = items.Count == 0 ? null : SqliteDateTimeText.Format(items.Min(item => item.CreatedAt)),
            ["queuedTo"] = items.Count == 0 ? null : SqliteDateTimeText.Format(items.Max(item => item.CreatedAt)),
        }, cancellationToken);
    }

    /// <summary><c>notify_mute_added</c> (no channel: owner settings survive history erasure).</summary>
    public Task MuteAddedAsync(MuteRule rule, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var payload = new JsonObject { ["ruleId"] = rule.Id, ["keyType"] = rule.KeyType, ["createdBy"] = rule.CreatedBy };
        if (rule.ExpiresAt is { } expires)
        {
            payload["expiresAt"] = SqliteDateTimeText.Format(expires);
        }

        return this.AppendAsync(EventTypes.NotifyMuteAdded, null, "notify_mute_added:" + rule.Id, payload, cancellationToken);
    }

    /// <summary><c>notify_mute_removed</c>; <paramref name="by"/> is a <see cref="MuteCreators"/> value.</summary>
    public Task MuteRemovedAsync(string ruleId, string by, CancellationToken cancellationToken) =>
        this.AppendAsync(EventTypes.NotifyMuteRemoved, null, "notify_mute_removed:" + ruleId, new JsonObject { ["ruleId"] = ruleId, ["by"] = by }, cancellationToken);

    private async Task AppendAsync(string type, string? channelId, string? idempotencyKey, JsonObject payload, CancellationToken cancellationToken)
    {
        if (this.storage is { CanServeWithoutWaiting: false })
        {
            this.LogSkipped(type);
            return;
        }

        try
        {
            await this.log.AppendAsync(
                EventDraft.ForRun(type, RunScope.Current) with
                {
                    ChannelId = channelId,
                    IdempotencyKey = idempotencyKey,
                    Ts = this.time.GetUtcNow(),
                    Payload = payload,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.LogFailed(type, ex.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Skipped recording {EventType}: storage is not open")]
    private partial void LogSkipped(string eventType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not record {EventType}: {Error}")]
    private partial void LogFailed(string eventType, string error);
}
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyEventRecorderTests"`
Expected: PASS (4 tests).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Events/EventTypes.cs src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyEventRecorder.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyEventRecorderTests.cs
git commit -m "feat(notify): content-free notify_* events" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B5: Effective-settings provider

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifySettingsProvider.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifySettingsProviderTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifySettingsProviderTests
{
    private readonly NotifyOptions options = new();
    private NotifyOverrides overrides = NotifyOverrides.None;

    private NotifySettingsProvider Provider() => new(() => this.options, () => this.overrides, NullLogger<NotifySettingsProvider>.Instance);

    [Fact]
    public void Current_OverlaysOverrides()
    {
        this.overrides = NotifyOverrides.None with { DailyBudget = 3, HourlyBudget = 2 };

        Assert.Equal(3, this.Provider().Current.DailyBudget);
    }

    [Fact]
    public void Current_InvalidCombination_FallsBackToDefaults()
    {
        this.overrides = NotifyOverrides.None with { HourlyBudget = 50 };

        Assert.Same(NotifySettings.Default, this.Provider().Current);
    }

    [Fact]
    public void Current_CachedUntilAnInputChanges()
    {
        var provider = this.Provider();
        var first = provider.Current;

        Assert.Same(first, provider.Current);
        this.overrides = NotifyOverrides.None with { UrgentPerDay = 1 };
        Assert.Equal(1, provider.Current.UrgentPerDay);
    }

    [Fact]
    public void Current_WithoutOverrideSource_UsesOptions()
    {
        var provider = new NotifySettingsProvider(() => this.options, overrides: null, NullLogger<NotifySettingsProvider>.Instance);

        Assert.Equal(12, provider.Current.DailyBudget);
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifySettingsProviderTests"`
Expected: build error.

- [ ] **Step 3: Implement** `NotifySettingsProvider.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>
/// The effective <see cref="NotifySettings"/>: configured options overlaid with the owner's overrides, recomputed only
/// when either input instance changes (<c>IOptionsMonitor.CurrentValue</c> and the overrides store hand out new
/// instances on change). An invalid combination logs a warning and yields <see cref="NotifySettings.Default"/>.
/// </summary>
public sealed partial class NotifySettingsProvider
{
    private readonly Func<NotifyOptions> options;
    private readonly Func<NotifyOverrides> overrides;
    private readonly ILogger<NotifySettingsProvider> logger;
    private readonly Lock syncLock = new();
    private NotifyOptions? lastOptions;
    private NotifyOverrides? lastOverrides;
    private NotifySettings last = NotifySettings.Default;

    /// <summary>Creates the provider; a null <paramref name="overrides"/> means no Bridge overrides.</summary>
    public NotifySettingsProvider(Func<NotifyOptions> options, Func<NotifyOverrides>? overrides, ILogger<NotifySettingsProvider> logger)
    {
        this.options = options;
        this.overrides = overrides ?? (static () => NotifyOverrides.None);
        this.logger = logger;
    }

    /// <summary>The settings in force now.</summary>
    public NotifySettings Current
    {
        get
        {
            var currentOptions = this.options();
            var currentOverrides = this.overrides();
            lock (this.syncLock)
            {
                if (ReferenceEquals(currentOptions, this.lastOptions) && ReferenceEquals(currentOverrides, this.lastOverrides))
                {
                    return this.last;
                }

                var settings = NotifySettings.Resolve(currentOptions, currentOverrides, out var errors);
                if (errors.Count > 0)
                {
                    var joined = string.Join("; ", errors);
                    this.LogInvalid(joined);
                }

                this.lastOptions = currentOptions;
                this.lastOverrides = currentOverrides;
                this.last = settings;
                return settings;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[notify] invalid governance settings ({Errors}); using the defaults")]
    private partial void LogInvalid(string errors);
}
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifySettingsProviderTests"`
Expected: PASS (4 tests).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifySettingsProvider.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifySettingsProviderTests.cs
git commit -m "feat(notify): cached effective-settings provider" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B6: `GovernedOutbox` decorator

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/GovernedOutbox.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/GovernedOutboxTests.cs`

The harness clock starts at 2026-11-29 09:00Z (10:00 in Paris, active hours); `FakeTimeProvider` only moves forward.

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class GovernedOutboxTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();
    private readonly HashSet<string> urgentTasks = new(StringComparer.Ordinal);
    private NotifySettings settings = NotifySettings.Default;
    private bool outboxEnabled = true;

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private GovernedOutbox Governed() => new(
        this.h.Outbox,
        this.h.Store,
        this.h.Store,
        () => this.settings,
        () => this.outboxEnabled,
        this.h.Time,
        NotifyTestKit.Paris,
        this.urgentTasks.Contains,
        NullLogger<GovernedOutbox>.Instance,
        new NotifyEventRecorder(this.h.Store, this.h.Time, NullLogger<NotifyEventRecorder>.Instance));

    private void At(DateTimeOffset instant) => this.h.Time.SetUtcNow(instant);

    private static IDisposable TaskRun(string taskId = "t1") =>
        RunScope.Begin(new RunProvenance("run_" + taskId, AuthorKinds.ScheduledTask, taskId, "discord-dm", $"scheduled task {taskId} (\"weather\")"));

    private async Task<OutboxResult> SendAsync(OutboundRequest request)
    {
        using var run = TaskRun();
        return await this.Governed().SendAsync(request, CancellationToken.None);
    }

    [Fact]
    public async Task SendAsync_ActiveHoursWithinBudget_PassesThrough()
    {
        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Rain"));

        Assert.Null(result.Governance);
        Assert.NotNull(result.OutboxId);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task SendAsync_QuietHours_QueuedWithoutOutboxRowOrSend()
    {
        this.At(NotifyTestKit.Winter(23));

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Rain from 07:00"));

        Assert.Equal("queued", result.Governance);
        Assert.Equal(OutboxState.Pending, result.State);
        Assert.Null(result.OutboxId);
        Assert.Empty(this.h.Transport.Sent);
        Assert.Null(await this.h.Store.GetOutboxByKeyAsync("k1", CancellationToken.None));
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), result.ReleaseAt);
        Assert.StartsWith("Not sent now (quiet hours 22:00–08:00). Queued as nq_", result.GovernanceNote, StringComparison.Ordinal);
        var row = await this.h.Store.GetNotificationAsync(result.QueueId!, CancellationToken.None);
        Assert.Equal("task:t1", row!.ProducerKey);
        Assert.Equal(MessageCategory.Deferred, (await this.h.MessageAsync("discord-dm", result.MessageRowId!.Value)).Category);
        var queued = Assert.Single(await this.h.Store.ListRunAsync("run_t1", CancellationToken.None), e => e.Type == EventTypes.NotifyQueued);
        Assert.DoesNotContain("Rain", queued.Payload.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendAsync_SameKeyTwiceInQuietHours_OneQueueItem()
    {
        this.At(NotifyTestKit.Winter(23));

        var first = await this.SendAsync(OutboxHarness.Proactive("k1", "Rain"));
        var second = await this.SendAsync(OutboxHarness.Proactive("k1", "Rain"));

        Assert.Equal(first.QueueId, second.QueueId);
        Assert.True(second.Replayed);
        Assert.Equal(1, await this.h.Store.CountQueuedNotificationsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SendAsync_HourlyBudgetUsed_QueuedUntilNextHour()
    {
        for (var i = 0; i < 4; i++)
        {
            Assert.Null((await this.SendAsync(OutboxHarness.Proactive($"k{i}", $"update {i}"))).Governance);
        }

        var fifth = await this.SendAsync(OutboxHarness.Proactive("k4", "update 4"));

        Assert.Equal("queued", fifth.Governance);
        Assert.Equal(NotifyTestKit.Winter(11), fifth.ReleaseAt);
        Assert.Contains("hourly notification budget of 4 used", fifth.GovernanceNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendAsync_FailedRows_DoNotCountTowardTheBudget()
    {
        this.h.Transport.Default = new TransportOutcome(TransportResult.Rejected) { ErrorClass = "rejected" };
        for (var i = 0; i < 4; i++)
        {
            await this.SendAsync(OutboxHarness.Proactive($"k{i}", $"update {i}"));
        }

        var fifth = await this.SendAsync(OutboxHarness.Proactive("k4", "update 4"));

        Assert.Null(fifth.Governance);
        Assert.Equal(5, this.h.Transport.Sent.Count);
    }

    [Fact]
    public async Task SendAsync_NewInstance_StillSeesTheBudgetSpent()
    {
        for (var i = 0; i < 4; i++)
        {
            await this.SendAsync(OutboxHarness.Proactive($"k{i}", $"update {i}"));
        }

        using var run = TaskRun();
        var afterRestart = await this.Governed().SendAsync(OutboxHarness.Proactive("k4", "update 4"), CancellationToken.None);

        Assert.Equal("queued", afterRestart.Governance);
    }

    [Fact]
    public async Task SendAsync_ExplicitUrgentInQuietHours_SentAndMarkedUrgent()
    {
        this.At(NotifyTestKit.Winter(23));

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Leave now") with { Urgent = true, UrgentReason = UrgentReasons.TimeCritical });

        Assert.Null(result.Governance);
        var row = await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None);
        Assert.True(OutboxExtra.Deserialize(row!.ExtraJson).Urgent);
    }

    [Fact]
    public async Task SendAsync_UrgentOverQuota_GovernedAsNormal()
    {
        this.settings = NotifySettings.Default with { UrgentPerDay = 1 };
        this.At(NotifyTestKit.Winter(23));
        await this.SendAsync(OutboxHarness.Proactive("k1", "first") with { Urgent = true, UrgentReason = UrgentReasons.Safety });

        var second = await this.SendAsync(OutboxHarness.Proactive("k2", "second") with { Urgent = true, UrgentReason = UrgentReasons.Safety });

        Assert.Equal("queued", second.Governance);
        Assert.StartsWith("Urgent quota (1/day) used; governed as a normal notification: Not sent now", second.GovernanceNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SendAsync_UrgentOverQuotaInActiveHours_SentWithNote()
    {
        this.settings = NotifySettings.Default with { UrgentPerDay = 0 };

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "x") with { Urgent = true, UrgentReason = UrgentReasons.Safety });

        Assert.NotNull(result.OutboxId);
        Assert.Equal("Urgent quota (0/day) used; sent as a normal notification.", result.GovernanceNote);
        Assert.False(OutboxExtra.Deserialize((await this.h.Store.GetOutboxAsync(result.OutboxId!, CancellationToken.None))!.ExtraJson).Urgent);
    }

    [Fact]
    public async Task SendAsync_TimerRun_UrgentWithoutAsking()
    {
        this.At(NotifyTestKit.Winter(23));
        using var run = RunScope.Begin(new RunProvenance("run_tm", AuthorKinds.Timer, null, "discord-dm", "timer x1"));

        var result = await this.Governed().SendAsync(OutboxHarness.Proactive("k1", "Next set"), CancellationToken.None);

        Assert.Null(result.Governance);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task SendAsync_UrgentTaskRun_UrgentWithoutAsking()
    {
        this.urgentTasks.Add("t1");
        this.At(NotifyTestKit.Winter(23));

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Take the pills"));

        Assert.Null(result.Governance);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task SendAsync_GreetingOrVoice_NeverGoverned()
    {
        this.At(NotifyTestKit.Winter(23));

        var greeting = await this.SendAsync(OutboxHarness.Proactive("g1", "Continuing here", kind: OutboundKind.Greeting));
        var voice = await this.SendAsync(OutboxHarness.Proactive("v1", "spoken") with { Hints = new OutboundHints { IsVoice = true } });

        Assert.Null(greeting.Governance);
        Assert.Null(voice.Governance);
        Assert.Equal(2, this.h.Transport.Sent.Count);
    }

    [Fact]
    public async Task SendAsync_GovernanceOrOutboxDisabled_PassesThrough()
    {
        this.At(NotifyTestKit.Winter(23));
        this.settings = NotifySettings.Default with { Enabled = false };
        var disabled = await this.SendAsync(OutboxHarness.Proactive("k1", "one"));
        this.settings = NotifySettings.Default;
        this.outboxEnabled = false;
        var noOutbox = await this.SendAsync(OutboxHarness.Proactive("k2", "two"));

        Assert.Null(disabled.Governance);
        Assert.Null(noOutbox.Governance);
        Assert.Equal(2, this.h.Transport.Sent.Count);
    }

    [Fact]
    public async Task SendAsync_WouldExpireBeforeRelease_SuppressedNotQueued()
    {
        this.At(NotifyTestKit.Winter(23));

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Rain in 10 minutes") with { NotifyExpiresAfter = TimeSpan.FromMinutes(30) });

        Assert.Equal(NotifyReasons.Expired, result.Governance);
        Assert.Equal(OutboxState.Suppressed, result.State);
        Assert.Equal("Not sent: it would expire before the next allowed time (Mon 08:00). Do not resend.", result.GovernanceNote);
        Assert.Equal(0, await this.h.Store.CountQueuedNotificationsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SendAsync_FollowupInQuietHours_QueuedUnderTheSubagentProducer()
    {
        this.At(NotifyTestKit.Winter(23));
        var followup = OutboxHarness.Proactive("followup:s9", "Gate changed to B12") with { Kind = OutboundKind.Followup };

        using var run = RunScope.Begin(new RunProvenance("run_f", AuthorKinds.Main, null, "discord-dm", "completion of subagent s9"));
        var result = await this.Governed().SendAsync(followup, CancellationToken.None);

        var row = await this.h.Store.GetNotificationAsync(result.QueueId!, CancellationToken.None);
        Assert.Equal("producer:subagent:s9", row!.ProducerKey);
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~GovernedOutboxTests"`
Expected: build error — `GovernedOutbox` does not exist.

- [ ] **Step 3: Implement** `GovernedOutbox.cs`:
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>
/// Proactivity governance in front of the outbox (spec §2.2). Governed kinds (proactive, follow-up; never voice) are
/// decided by <see cref="NotifyGovernor"/> before dedup and caps: a send that passes is handed to the inner outbox
/// unchanged (plus the urgent flag); a queued send writes a <c>NotifyQueue</c> row and a <c>Deferred</c> message and
/// never an <c>Outbox</c> row; a suppressed send writes nothing but an event. Budgets are counted from outbox rows.
/// </summary>
public sealed partial class GovernedOutbox : IOutbox
{
    /// <summary><see cref="OutboxResult.Governance"/> of a queued send.</summary>
    internal const string QueuedOutcome = "queued";

    private readonly IOutbox inner;
    private readonly IOutboxStore outboxStore;
    private readonly INotifyQueueStore queue;
    private readonly Func<NotifySettings> settings;
    private readonly Func<bool> outboxEnabled;
    private readonly TimeProvider time;
    private readonly TimeZoneInfo zone;
    private readonly Func<string, bool> isUrgentTask;
    private readonly ILogger<GovernedOutbox> logger;
    private readonly NotifyEventRecorder? events;

    /// <summary>Creates the decorator over <paramref name="inner"/> (the durable outbox).</summary>
    public GovernedOutbox(
        IOutbox inner,
        IOutboxStore outboxStore,
        INotifyQueueStore queue,
        Func<NotifySettings> settings,
        Func<bool> outboxEnabled,
        TimeProvider time,
        TimeZoneInfo zone,
        Func<string, bool> isUrgentTask,
        ILogger<GovernedOutbox> logger,
        NotifyEventRecorder? events = null)
    {
        this.inner = inner;
        this.outboxStore = outboxStore;
        this.queue = queue;
        this.settings = settings;
        this.outboxEnabled = outboxEnabled;
        this.time = time;
        this.zone = zone;
        this.isUrgentTask = isUrgentTask;
        this.logger = logger;
        this.events = events;
    }

    /// <inheritdoc />
    public async Task<OutboxResult> SendAsync(OutboundRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var current = this.settings();
        if (!request.Kind.IsGoverned() || request.Hints.IsVoice || !current.Enabled || !this.outboxEnabled()
            || await this.outboxStore.GetOutboxByKeyAsync(request.IdempotencyKey, cancellationToken).ConfigureAwait(false) is not null)
        {
            // Not governed, or already decided and sent once (the outbox replays its row).
            return await this.inner.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var now = this.time.GetUtcNow();
        if (await this.queue.GetNotificationByKeyAsync(request.IdempotencyKey, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return QueuedResult(existing, existing.Id + " was already queued; do not resend.", replayed: true, now);
        }

        var run = RunScope.Current;
        var producer = NotifyProducer.For(run, request.Kind, NotifyProducer.FollowupSource(request.IdempotencyKey));
        var (urgent, urgentReason) = this.Urgency(request, run);
        var counts = await this.queue.CountNotifyBudgetAsync(ActiveHours.DayStart(now, this.zone), now.AddHours(-1), cancellationToken).ConfigureAwait(false);
        var activeMutes = await LoadMutesAsync(now, cancellationToken).ConfigureAwait(false);
        var decision = NotifyGovernor.Decide(
            new NotifyRequest(request.Kind.ToWire(), request.ChannelId, request.Text, producer.Key, producer.TaskId, urgent, urgentReason, request.NotifyExpiresAfter is { } after ? now + after : null),
            new NotifyContext(now, this.zone, current, counts.SentToday, counts.SentLastHour, counts.UrgentToday, activeMutes));

        switch (decision)
        {
            case QueueForDigest queued:
                return await this.QueueAsync(request, producer, run, queued, current, now, cancellationToken).ConfigureAwait(false);
            case SuppressNotification suppressed:
                return await this.SuppressAsync(request, suppressed, activeMutes, now).ConfigureAwait(false);
            default:
                var send = (SendNow)decision;
                this.LogSent(request.Kind, send.Urgent, decision.UrgentQuotaExceeded);
                var result = await this.inner.SendAsync(request with { Urgent = send.Urgent, UrgentReason = send.Urgent ? urgentReason : null }, cancellationToken).ConfigureAwait(false);
                return decision.UrgentQuotaExceeded ? result with { GovernanceNote = NotifyMessages.UrgentDowngradedSent(current) } : result;
        }
    }

    private static OutboxResult QueuedResult(NotifyQueueRow row, string note, bool replayed, DateTimeOffset now) =>
        new(null, OutboxState.Pending, row.MessageRowId)
        {
            Governance = QueuedOutcome,
            QueueId = row.Id,
            ReleaseAt = row.ReleaseAt,
            ExpiresAt = row.ExpiresAt,
            GovernanceNote = note,
            AttemptedAt = now,
            Replayed = replayed,
        };

    // Part C replaces this with the mute store (and makes it an instance method).
    private static Task<IReadOnlyList<MuteRule>> LoadMutesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        _ = now;
        _ = cancellationToken;
        return Task.FromResult<IReadOnlyList<MuteRule>>([]);
    }

    private (bool Urgent, string? Reason) Urgency(OutboundRequest request, RunProvenance? run)
    {
        if (request.Urgent)
        {
            return (true, request.UrgentReason ?? UrgentReasons.TimeCritical);
        }

        if (run is { AuthorKind: AuthorKinds.Timer })
        {
            return (true, UrgentReasons.OwnerRequestedTime);
        }

        return run is { AuthorKind: AuthorKinds.ScheduledTask, AuthorId: { } taskId } && this.isUrgentTask(taskId)
            ? (true, UrgentReasons.OwnerRequestedTime)
            : (false, null);
    }

    private async Task<OutboxResult> QueueAsync(OutboundRequest request, NotifyProducer producer, RunProvenance? run, QueueForDigest queued, NotifySettings current, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var row = new NotifyQueueRow
        {
            Id = EventIds.NewQueueId(),
            IdempotencyKey = request.IdempotencyKey,
            Kind = request.Kind.ToWire(),
            ChannelId = request.ChannelId,
            ProducerKey = producer.Key,
            ProducerKind = producer.Kind,
            ProducerLabel = producer.Label,
            RunId = run?.RunId,
            Reason = queued.Reason,
            ReleaseAt = queued.ReleaseAt,
            ExpiresAt = queued.ExpiresAt,
            State = NotifyQueueStates.Queued,
            AttachmentsJson = NotifyQueueRow.SerializeAttachments(request.Attachments),
            CreatedAt = now,
            UpdatedAt = now,
        };
        var payload = new MessageRecord
        {
            UserId = "assistant",
            ChannelId = request.ChannelId,
            Role = "assistant",
            Content = request.PersistText ?? request.Text,
            Timestamp = now,
            MessageId = request.MessageId ?? Guid.NewGuid().ToString("N"),
            Category = MessageCategory.Deferred,
        };

        var inserted = await this.queue.EnqueueNotificationAsync(row, payload, cancellationToken).ConfigureAwait(false);
        if (inserted.Created && this.events is not null)
        {
            await this.events.QueuedAsync(inserted.Row, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogQueued(inserted.Row.Id, request.Kind, queued.Reason);
        var note = NotifyMessages.Queued(queued, inserted.Row.Id, current, now, this.zone);
        return QueuedResult(inserted.Row, note, replayed: !inserted.Created, now);
    }

    private async Task<OutboxResult> SuppressAsync(OutboundRequest request, SuppressNotification suppressed, IReadOnlyList<MuteRule> activeMutes, DateTimeOffset now)
    {
        var rule = suppressed.RuleId is null ? null : activeMutes.FirstOrDefault(m => string.Equals(m.Id, suppressed.RuleId, StringComparison.Ordinal));
        var note = rule is not null
            ? NotifyMessages.Muted(rule, this.zone)
            : NotifyMessages.Expired(suppressed.ReleaseAt ?? now, now, this.zone);
        if (this.events is not null)
        {
            await this.events.SuppressedAsync(request.Kind.ToWire(), request.ChannelId, suppressed.Reason, suppressed.RuleId, queueId: null, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogSuppressed(request.Kind, suppressed.Reason);
        return new OutboxResult(null, OutboxState.Suppressed, null)
        {
            Governance = suppressed.Reason,
            GovernanceNote = note,
            Rejection = note,
            AttemptedAt = now,
        };
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "notify: {Kind} sent (urgent={Urgent}, urgentQuotaExceeded={UrgentQuotaExceeded})")]
    private partial void LogSent(OutboundKind kind, bool urgent, bool urgentQuotaExceeded);

    [LoggerMessage(Level = LogLevel.Information, Message = "notify: {Kind} queued as {QueueId} ({Reason})")]
    private partial void LogQueued(string queueId, OutboundKind kind, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "notify: {Kind} suppressed ({Reason})")]
    private partial void LogSuppressed(OutboundKind kind, string reason);
}
```
(`LoadMutesAsync` discards its parameters so Part C can replace only its body; `QueuedResult` for a replayed key keeps the
original row.)

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~GovernedOutboxTests"`
Expected: PASS (15 tests).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/GovernedOutbox.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/GovernedOutboxTests.cs
git commit -m "feat(notify): GovernedOutbox decorator (quiet hours, budgets, urgency, queue)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B7: `NotifyReleaser` — expiry and one digest per release

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyReleaser.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyReleaserTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyReleaserTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();
    private readonly NotifyEventRecorder events;
    private readonly NotifyReleaser releaser;
    private NotifySettings settings = NotifySettings.Default;

    public NotifyReleaserTests()
    {
        this.events = new NotifyEventRecorder(this.h.Store, this.h.Time, NullLogger<NotifyEventRecorder>.Instance);
        this.releaser = new NotifyReleaser(this.h.Store, this.h.Store, this.h.Outbox, () => this.settings, this.h.Time, NotifyTestKit.Paris, NullLogger<NotifyReleaser>.Instance, this.events);
    }

    public async ValueTask DisposeAsync()
    {
        this.releaser.Dispose();
        await this.h.DisposeAsync();
    }

    private void At(DateTimeOffset instant) => this.h.Time.SetUtcNow(instant);

    private async Task<OutboxResult> QueueAsync(string key, string text, string channel = "discord-dm")
    {
        var governed = new GovernedOutbox(this.h.Outbox, this.h.Store, this.h.Store, () => this.settings, () => true, this.h.Time, NotifyTestKit.Paris, _ => false, NullLogger<GovernedOutbox>.Instance, this.events);
        using var run = RunScope.Begin(new RunProvenance("run_" + key, AuthorKinds.ScheduledTask, "t1", channel, "scheduled task t1 (\"weather\")"));
        var result = await governed.SendAsync(OutboxHarness.Proactive(key, text, channel), CancellationToken.None);
        Assert.Equal("queued", result.Governance);
        return result;
    }

    [Fact]
    public async Task Release_DueItems_OneDigestAndItemsBecomeProactive()
    {
        this.At(NotifyTestKit.Winter(23));
        var rain = await this.QueueAsync("k1", "Rain from 07:00");
        this.At(NotifyTestKit.Winter(23, 30));
        await this.QueueAsync("k2", "Wind 40 km/h");
        this.At(NotifyTestKit.Winter(8, 1, day: 30));

        var result = await this.releaser.ReleaseAsync(force: false, CancellationToken.None);

        Assert.Equal(2, result.Digested);
        var envelope = Assert.Single(this.h.Transport.Sent);
        Assert.Equal(OutboundKind.Digest, envelope.Kind);
        Assert.StartsWith("While you were away — 2 updates (queued 23:00–23:30):", envelope.Text, StringComparison.Ordinal);
        Assert.Contains("Rain from 07:00", envelope.Text, StringComparison.Ordinal);
        Assert.Equal(MessageCategory.Proactive, (await this.h.MessageAsync("discord-dm", rain.MessageRowId!.Value)).Category);
        var item = await this.h.Store.GetNotificationAsync(rain.QueueId!, CancellationToken.None);
        Assert.Equal(NotifyQueueStates.Digested, item!.State);
        Assert.Equal(result.DigestOutboxId, item.DigestOutboxId);
    }

    [Fact]
    public async Task Release_TwoTicks_OneDigest()
    {
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain");
        this.At(NotifyTestKit.Winter(8, 1, day: 30));

        await this.releaser.ReleaseAsync(force: false, CancellationToken.None);
        var second = await this.releaser.ReleaseAsync(force: false, CancellationToken.None);

        Assert.Equal(0, second.Digested);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task Release_NotDue_SendsNothing()
    {
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain");
        this.At(NotifyTestKit.Winter(7, 59, day: 30));

        var result = await this.releaser.ReleaseAsync(force: false, CancellationToken.None);

        Assert.Equal(0, result.Digested);
        Assert.Empty(this.h.Transport.Sent);
    }

    [Fact]
    public async Task Release_Forced_SendsBeforeTheReleaseTime()
    {
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain");

        var result = await this.releaser.ReleaseAsync(force: true, CancellationToken.None);

        Assert.Equal(1, result.Digested);
        Assert.Single(this.h.Transport.Sent);
    }

    [Fact]
    public async Task Release_GovernanceDisabled_ReleasesEverythingNow()
    {
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain");
        this.settings = NotifySettings.Default with { Enabled = false };

        Assert.Equal(1, (await this.releaser.ReleaseAsync(force: false, CancellationToken.None)).Digested);
    }

    [Fact]
    public async Task Release_ExpiredItem_DroppedNotDigested()
    {
        this.At(NotifyTestKit.Winter(23));
        var rain = await this.QueueAsync("k1", "Rain");
        this.At(NotifyTestKit.Winter(17, 30, day: 30));

        var result = await this.releaser.ReleaseAsync(force: false, CancellationToken.None);

        Assert.Equal(1, result.Expired);
        Assert.Equal(0, result.Digested);
        Assert.Empty(this.h.Transport.Sent);
        Assert.Equal(NotifyQueueStates.Expired, (await this.h.Store.GetNotificationAsync(rain.QueueId!, CancellationToken.None))!.State);
        Assert.Equal(MessageCategory.Undelivered, (await this.h.MessageAsync("discord-dm", rain.MessageRowId!.Value)).Category);
    }

    [Fact]
    public async Task Release_GoesToTheLatestOwnerChannel()
    {
        await this.h.Store.SaveMessageAsync("u", "webchat-default", "user", "hi", NotifyTestKit.Winter(22));
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain");

        await this.releaser.ReleaseAsync(force: true, CancellationToken.None);

        Assert.Equal("webchat-default", Assert.Single(this.h.Transport.Sent).ChannelId);
    }

    [Fact]
    public async Task Release_LatestOwnerChannelIsVoice_UsesTheItemChannel()
    {
        await this.h.Store.SaveMessageAsync("u", "voice-default", "user", "hey", NotifyTestKit.Winter(22));
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain");

        await this.releaser.ReleaseAsync(force: true, CancellationToken.None);

        Assert.Equal("discord-dm", Assert.Single(this.h.Transport.Sent).ChannelId);
    }

    [Fact]
    public async Task Release_DigestRowAndEvent_BelongToASystemRun()
    {
        this.At(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1", "Rain");
        await this.QueueAsync("k2", "Wind");

        var result = await this.releaser.ReleaseAsync(force: true, CancellationToken.None);

        var digestRow = await this.h.Store.GetOutboxAsync(result.DigestOutboxId!, CancellationToken.None);
        Assert.Equal(OutboundKind.Digest, digestRow!.Kind);
        var runEvents = await this.h.Store.ListRunAsync(digestRow.RunId!, CancellationToken.None);
        var digested = Assert.Single(runEvents, e => e.Type == EventTypes.NotifyDigested);
        Assert.Equal(2, (int)digested.Payload["items"]!);
        Assert.All(runEvents, e => Assert.Equal(AuthorKinds.System, e.AuthorKind));
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyReleaserTests"`
Expected: build error.

- [ ] **Step 3: Implement** `NotifyReleaser.cs`:
```csharp
using System.Security.Cryptography;
using System.Text;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Outcome of one release.</summary>
/// <param name="Digested">Items delivered in the digest.</param>
/// <param name="Expired">Items dropped as expired.</param>
/// <param name="DigestOutboxId">The digest's outbox row, when one was sent.</param>
public sealed record NotifyReleaseResult(int Digested, int Expired, string? DigestOutboxId);

/// <summary>
/// Releases the governance queue (spec §2.6–2.7): expired items are dropped (<c>Undelivered</c>), due items — all
/// items when forced or when governance is off — are rendered into one code-built digest and sent through the
/// (ungoverned) outbox as kind <c>digest</c> in a <c>system</c> run. The digest's idempotency key hashes its item ids,
/// so a crash between send and bookkeeping replays instead of resending. Serialised by a semaphore (tick vs Bridge).
/// </summary>
public sealed partial class NotifyReleaser : IDisposable
{
    /// <summary>Label of the digest run (shown in the deliveries projection).</summary>
    public const string DigestRunLabel = "notification digest";

    private const int MaxBatch = 500;
    private const string FallbackChannel = "webchat-default";
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    private readonly INotifyQueueStore queue;
    private readonly IOutboxStore outboxStore;
    private readonly IOutbox outbox;
    private readonly Func<NotifySettings> settings;
    private readonly TimeProvider time;
    private readonly TimeZoneInfo zone;
    private readonly ILogger<NotifyReleaser> logger;
    private readonly NotifyEventRecorder? events;
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset lastPrune = DateTimeOffset.MinValue;

    /// <summary>Creates the releaser; <paramref name="outbox"/> must be the inner (ungoverned) outbox.</summary>
    public NotifyReleaser(
        INotifyQueueStore queue,
        IOutboxStore outboxStore,
        IOutbox outbox,
        Func<NotifySettings> settings,
        TimeProvider time,
        TimeZoneInfo zone,
        ILogger<NotifyReleaser> logger,
        NotifyEventRecorder? events = null)
    {
        this.queue = queue;
        this.outboxStore = outboxStore;
        this.outbox = outbox;
        this.settings = settings;
        this.time = time;
        this.zone = zone;
        this.logger = logger;
        this.events = events;
    }

    /// <summary>One release pass; <paramref name="force"/> digests every queued item now ("Send digest now").</summary>
    public async Task<NotifyReleaseResult> ReleaseAsync(bool force, CancellationToken cancellationToken)
    {
        await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await this.ReleaseLockedAsync(force, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this.gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => this.gate.Dispose();

    /// <summary>Idempotency key of a digest of <paramref name="rows"/> (stable for the same item set).</summary>
    internal static string DigestKey(IEnumerable<NotifyQueueRow> rows)
    {
        var ids = string.Join(',', rows.Select(row => row.Id).Order(StringComparer.Ordinal));
        return "digest:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ids)))[..32];
    }

    /// <summary>Voice channels never receive a digest.</summary>
    internal static bool IsVoice(string channelId) => channelId is "voice-default" or "discord-voice";

    private async Task<NotifyReleaseResult> ReleaseLockedAsync(bool force, CancellationToken cancellationToken)
    {
        var now = this.time.GetUtcNow();
        var current = this.settings();
        var expired = 0;
        var due = new List<NotifyQueueRow>();
        foreach (var row in await this.queue.ListQueuedNotificationsAsync(MaxBatch, cancellationToken).ConfigureAwait(false))
        {
            if (row.ExpiresAt <= now)
            {
                if (await this.queue.ExpireNotificationAsync(row.Id, now, cancellationToken).ConfigureAwait(false))
                {
                    expired++;
                    if (this.events is not null)
                    {
                        await this.events.SuppressedAsync(row.Kind, row.ChannelId, NotifyReasons.Expired, null, row.Id, CancellationToken.None).ConfigureAwait(false);
                    }
                }

                continue;
            }

            if (force || !current.Enabled || row.ReleaseAt <= now)
            {
                due.Add(row);
            }
        }

        await this.PruneAsync(now, current, cancellationToken).ConfigureAwait(false);
        var items = new List<QueuedNotification>(due.Count);
        var included = new List<NotifyQueueRow>(due.Count);
        foreach (var row in due)
        {
            // Null when the payload was erased meanwhile; the purge removes such rows.
            var text = await this.outboxStore.GetOutboxPayloadTextAsync(row.MessageRowId, cancellationToken).ConfigureAwait(false);
            if (text is null)
            {
                continue;
            }

            items.Add(new QueuedNotification(row.Id, row.CreatedAt, row.ProducerLabel ?? row.ProducerKind, text, NotifyQueueRow.DeserializeAttachments(row.AttachmentsJson)));
            included.Add(row);
        }

        if (items.Count == 0)
        {
            if (expired > 0)
            {
                this.LogExpired(expired);
            }

            return new NotifyReleaseResult(0, expired, null);
        }

        var digest = NotifyDigestComposer.Compose(items, new NotifyDigestLimits(current.DigestItemChars, current.DigestMaxChars), this.zone);
        var channel = await this.PickChannelAsync(current, included, cancellationToken).ConfigureAwait(false);
        using var run = RunScope.Begin(new RunProvenance(EventIds.NewRunId(), AuthorKinds.System, null, channel, DigestRunLabel));
        var sent = await this.outbox.SendAsync(
            new OutboundRequest
            {
                Kind = OutboundKind.Digest,
                ChannelId = channel,
                IdempotencyKey = DigestKey(included),
                Text = digest.Text,
                Attachments = digest.Attachments.Count > 0 ? digest.Attachments : null,
                CorrelationId = Guid.NewGuid().ToString("N"),
                Category = MessageCategory.Proactive,
            },
            CancellationToken.None).ConfigureAwait(false);
        var digestId = sent.OutboxId ?? sent.OperationId ?? "passthrough";
        await this.queue.MarkNotificationsDigestedAsync(included.ConvertAll(row => row.Id), digestId, now, CancellationToken.None).ConfigureAwait(false);
        if (this.events is not null)
        {
            await this.events.DigestedAsync(digestId, channel, included, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogDigested(digestId, included.Count, expired);
        return new NotifyReleaseResult(included.Count, expired, digestId);
    }

    private async Task<string> PickChannelAsync(NotifySettings current, List<NotifyQueueRow> rows, CancellationToken cancellationToken)
    {
        if (current.DefaultChannel is { } configured)
        {
            return configured;
        }

        var latest = await this.queue.GetLatestOwnerChannelAsync(cancellationToken).ConfigureAwait(false);
        if (latest is not null && !IsVoice(latest))
        {
            return latest;
        }

        return rows.Select(row => row.ChannelId).FirstOrDefault(channel => !IsVoice(channel)) ?? FallbackChannel;
    }

    private async Task PruneAsync(DateTimeOffset now, NotifySettings current, CancellationToken cancellationToken)
    {
        if (now - this.lastPrune < PruneInterval)
        {
            return;
        }

        this.lastPrune = now;
        await this.queue.PruneNotificationsAsync(now.AddDays(-current.RetentionDays), cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "notify: digest {DigestId} sent with {Items} item(s); {Expired} expired")]
    private partial void LogDigested(string digestId, int items, int expired);

    [LoggerMessage(Level = LogLevel.Information, Message = "notify: {Expired} queued item(s) expired")]
    private partial void LogExpired(int expired);
}
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyReleaserTests"`
Expected: PASS (9 tests).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyReleaser.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyReleaserTests.cs
git commit -m "feat(notify): release queued notifications as one idempotent digest; expire stale ones" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B8: Release tick (`BackgroundService`)

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyReleaseService.cs`

The loop is a thin timer around `NotifyReleaser.ReleaseAsync` (tested in B7); like `OutboxSweeper` it is not
unit-tested (G22). It is wired in B12.

- [ ] **Step 1: Implement** `NotifyReleaseService.cs`:
```csharp
using Cortex.Contained.Agent.Host.Storage;
using Microsoft.Extensions.Hosting;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Every <c>releaseTickSeconds</c>: release due digests and expire stale items. Skips while storage is locked.</summary>
public sealed partial class NotifyReleaseService : BackgroundService
{
    private readonly NotifyReleaser releaser;
    private readonly Func<NotifySettings> settings;
    private readonly TimeProvider time;
    private readonly ILogger<NotifyReleaseService> logger;
    private readonly IStorageState? storage;

    /// <summary>Creates the service.</summary>
    public NotifyReleaseService(NotifyReleaser releaser, Func<NotifySettings> settings, TimeProvider time, ILogger<NotifyReleaseService> logger, IStorageState? storage = null)
    {
        this.releaser = releaser;
        this.settings = settings;
        this.time = time;
        this.logger = logger;
        this.storage = storage;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, this.settings().ReleaseTickSeconds)), this.time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            if (this.storage is { CanServeWithoutWaiting: false })
            {
                continue;
            }

            try
            {
                await this.releaser.ReleaseAsync(force: false, stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                this.LogReleaseFailed(ex.Message);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "notify release failed: {Error}")]
    private partial void LogReleaseFailed(string error);
}
```

- [ ] **Step 2: Build**

Run: `dotnet build src/Cortex.Contained.Agent.Host/Cortex.Contained.Agent.Host.csproj`
Expected: build succeeded, 0 warnings. (`GovernedOutbox` and `NotifyReleaseService` are `public` so that CA1812 —
uninstantiated internal class — cannot fire before B12 wires them.)

- [ ] **Step 3: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyReleaseService.cs
git commit -m "feat(notify): release tick background service" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B9: `send_message` urgency and expiry; dispatcher maps governance results

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyHints.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Tools/IProactiveMessageDispatcher.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Tools/ProactiveMessageDispatcher.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Tools/BuiltIn/SendMessageTool.cs`
- Modify: `tests/Cortex.Contained.Agent.Host.Tests/TransferSessionToolTests.cs` (L73, L844-850, L871-879, L890, L966, L1047)
- Modify: `tests/Cortex.Contained.Evals/TransferSessionEvals.cs` (L114, L304)
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/SendMessageGovernanceTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.Tools.BuiltIn;
using Cortex.Contained.Contracts.Messages;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class SendMessageGovernanceTests : IDisposable
{
    private static readonly ToolExecutionContext Context = new() { ConversationId = "conv-1", ChannelId = "webchat-default" };

    private readonly IProactiveMessageDispatcher dispatcher = Substitute.For<IProactiveMessageDispatcher>();
    private readonly string sandbox = Path.Combine(Path.GetTempPath(), "cortex-notify-send-" + Guid.NewGuid().ToString("N"));
    private readonly SendMessageTool tool;

    public SendMessageGovernanceTests()
    {
        Directory.CreateDirectory(this.sandbox);
        var channels = new ActiveChannelStore();
        channels.Set(["discord-dm", "webchat-default"]);
        this.tool = new SendMessageTool(channels, this.dispatcher, new AttachmentLoader(this.sandbox));
        this.dispatcher
            .DispatchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ToolExecutionContext?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<MediaAttachment>?>(), Arg.Any<OutboundKind>(), Arg.Any<NotifyHints?>())
            .Returns(new ProactiveDispatchResult { Success = true });
    }

    public void Dispose()
    {
        try { Directory.Delete(this.sandbox, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Execute_UrgentWithoutReason_Rejected()
    {
        var result = await this.tool.ExecuteAsync("""{"channel":"discord","text":"hi","urgent":true}""", Context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("urgentReason", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_ExpiresInMinutesOutOfRange_Rejected()
    {
        var result = await this.tool.ExecuteAsync("""{"channel":"discord","text":"hi","expiresInMinutes":0}""", Context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("expiresInMinutes must be an integer between 1 and 1440.", result.Error);
    }

    [Fact]
    public async Task Execute_UrgentAndExpiry_PassedToTheDispatcher()
    {
        await this.tool.ExecuteAsync("""{"channel":"discord","text":"Leave now","urgent":true,"urgentReason":"time_critical","expiresInMinutes":20}""", Context, CancellationToken.None);

        await this.dispatcher.Received(1).DispatchAsync(
            "discord-dm",
            "Leave now",
            Arg.Any<ToolExecutionContext?>(),
            Arg.Any<CancellationToken>(),
            Arg.Any<IReadOnlyList<MediaAttachment>?>(),
            Arg.Any<OutboundKind>(),
            Arg.Is<NotifyHints?>(n => n != null && n.Urgent && n.UrgentReason == UrgentReasons.TimeCritical && n.ExpiresInMinutes == 20));
    }

    [Fact]
    public async Task Execute_GovernedResult_IsASuccessCarryingTheNote()
    {
        this.dispatcher
            .DispatchAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ToolExecutionContext?>(), Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyList<MediaAttachment>?>(), Arg.Any<OutboundKind>(), Arg.Any<NotifyHints?>())
            .Returns(new ProactiveDispatchResult { Success = true, Note = "Not sent now (quiet hours 22:00–08:00). Queued as nq_1 for the 08:00 digest. Do not resend." });

        var result = await this.tool.ExecuteAsync("""{"channel":"discord","text":"Rain"}""", Context, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("Not sent now (quiet hours 22:00–08:00). Queued as nq_1 for the 08:00 digest. Do not resend.", result.Content);
    }

    [Fact]
    public async Task Dispatcher_QueuedResult_IsSuccessWithoutSessionInjection()
    {
        var outbox = Substitute.For<IOutbox>();
        outbox.SendAsync(Arg.Any<OutboundRequest>(), Arg.Any<CancellationToken>())
            .Returns(new OutboxResult(null, OutboxState.Pending, 5) { Governance = "queued", GovernanceNote = "Queued. Do not resend." });
        var realDispatcher = new ProactiveMessageDispatcher(outbox, NullLogger<ProactiveMessageDispatcher>.Instance);
        var context = new ToolExecutionContext { ConversationId = "c", ChannelId = "webchat-default", ToolCallId = "call_1" };

        var result = await realDispatcher.DispatchAsync("discord-dm", "hi", context, CancellationToken.None, notify: new NotifyHints(true, UrgentReasons.Safety, 15));

        Assert.True(result.Success);
        Assert.Equal("Queued. Do not resend.", result.Note);
        Assert.Empty(context.ProactiveMessages.Collected);
        await outbox.Received(1).SendAsync(
            Arg.Is<OutboundRequest>(r => r.Urgent && r.UrgentReason == UrgentReasons.Safety && r.NotifyExpiresAfter == TimeSpan.FromMinutes(15)),
            Arg.Any<CancellationToken>());
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~SendMessageGovernanceTests"`
Expected: build error (`NotifyHints`, the 7-argument `DispatchAsync`, `ProactiveDispatchResult.Note`).

- [ ] **Step 3: Implement**

`NotifyHints.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Governance hints a producer passes with a proactive send (<c>send_message</c>).</summary>
/// <param name="Urgent">Bypass quiet hours and the budget (quota-limited; never bypasses mutes).</param>
/// <param name="UrgentReason">An <see cref="UrgentReasons"/> value when urgent.</param>
/// <param name="ExpiresInMinutes">Drop the message when it cannot be delivered within this many minutes.</param>
public sealed record NotifyHints(bool Urgent, string? UrgentReason, int? ExpiresInMinutes);
```

`IProactiveMessageDispatcher.cs`:
- add `using Cortex.Contained.Agent.Host.Outbound.Governance;`;
- add to the `DispatchAsync` XML docs `/// <param name="notify">Governance hints (urgency, expiry); null = none.</param>` and the trailing parameter:
```csharp
        OutboundKind kind = OutboundKind.Proactive,
        NotifyHints? notify = null);
```
- add to `ProactiveDispatchResult`:
```csharp
    /// <summary>
    /// Governance text to return to the model instead of "Message sent" (queued, muted, expired, or an urgent send
    /// governed as normal). A queued/muted/expired send is still <see cref="Success"/>: the producer must not retry.
    /// </summary>
    public string? Note { get; init; }
```

`ProactiveMessageDispatcher.cs`:
- add `using Cortex.Contained.Agent.Host.Outbound.Governance;`;
- signature: append `, NotifyHints? notify = null` after `OutboundKind kind = OutboundKind.Proactive`;
- in the `new OutboundRequest { … }` initializer, after `DedupScope = OutboundContent.ScopeFor(run),` add:
```csharp
                Urgent = notify?.Urgent ?? false,
                UrgentReason = notify?.UrgentReason,
                NotifyExpiresAfter = notify?.ExpiresInMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null,
```
- directly before `switch (result.State)` add:
```csharp
        if (result.Governance is not null)
        {
            // Queued for a digest, muted or expired: nothing to retry and nothing to inject (the owner has not seen it).
            this.LogDispatchGoverned(channelId, result.Governance);
            return new ProactiveDispatchResult { Success = true, Note = result.GovernanceNote };
        }

```
- in the `case OutboxState.Sent or OutboxState.Delivered:` branch return
  `new ProactiveDispatchResult { Success = true, ConversationId = result.ConversationId, Note = result.GovernanceNote };`
- add the logger:
```csharp
    [LoggerMessage(Level = LogLevel.Information, Message = "proactive_dispatch governed: channel={ChannelId} outcome={Outcome}")]
    private partial void LogDispatchGoverned(string channelId, string outcome);
```

`SendMessageTool.cs`:
- add `using Cortex.Contained.Agent.Host.Outbound.Governance;`;
- both `Description` strings: append the sentence
  `" Proactive messages are governed: outside the owner's active hours or over the notification budget they are queued for one digest (the result says so; never resend). Set urgent only when the owner asked to be told at that time, or it is time-critical or about safety."`
  (inside the `if (activeChannels.Count > 0)` branch append it to `desc` before the voice note; in the fallback string
  append it at the end);
- in `ParametersSchema`, after the `attachments` property add:
```json
                    "urgent": {
                      "type": "boolean",
                      "description": "Only when the owner asked to be told at this time, or it is time-critical or about safety: bypasses quiet hours and the budget (limited per day). Requires urgentReason."
                    },
                    "urgentReason": {
                      "type": "string",
                      "enum": ["owner_requested_time", "time_critical", "safety"]
                    },
                    "expiresInMinutes": {
                      "type": "integer",
                      "minimum": 1,
                      "maximum": 1440,
                      "description": "Drop the message if it cannot be delivered within this many minutes (a cue that is useless later)."
                    }
```
  (add a comma after the `attachments` property's closing brace);
- in `ExecuteAsync`, directly after the `attachmentPaths.Count > MaxAttachments` check add:
```csharp
            var urgent = root.TryGetProperty("urgent", out var urgentElement) && urgentElement.ValueKind == JsonValueKind.True;
            var urgentReason = root.TryGetProperty("urgentReason", out var reasonElement) && reasonElement.ValueKind == JsonValueKind.String
                ? reasonElement.GetString()
                : null;
            if (urgent && !UrgentReasons.IsValid(urgentReason))
            {
                return AgentToolResult.Fail("urgentReason is required when urgent is true: owner_requested_time, time_critical or safety.");
            }

            int? expiresInMinutes = null;
            if (root.TryGetProperty("expiresInMinutes", out var expiresElement) && expiresElement.ValueKind != JsonValueKind.Null)
            {
                if (expiresElement.ValueKind != JsonValueKind.Number || !expiresElement.TryGetInt32(out var minutes) || minutes < 1 || minutes > 1440)
                {
                    return AgentToolResult.Fail("expiresInMinutes must be an integer between 1 and 1440.");
                }

                expiresInMinutes = minutes;
            }
```
- replace the dispatch call and success return with:
```csharp
            var dispatchResult = await this.dispatcher.DispatchAsync(
                channelId, text, context, cancellationToken, attachments,
                notify: new NotifyHints(urgent, urgent ? urgentReason : null, expiresInMinutes)).ConfigureAwait(false);

            if (dispatchResult.Success)
            {
                return AgentToolResult.Ok(dispatchResult.Note ?? ("Message sent successfully" +
                              (dispatchResult.ConversationId is not null ? $" (conversation: {dispatchResult.ConversationId})" : string.Empty)));
            }
```

NSubstitute matchers (an omitted optional argument would be a literal `null` mixed with argument specs): in
`TransferSessionToolTests.cs` at L73, L890, L966 and L1047 replace
`Arg.Any<IReadOnlyList<MediaAttachment>?>(), Arg.Any<OutboundKind>())` with
`Arg.Any<IReadOnlyList<MediaAttachment>?>(), Arg.Any<OutboundKind>(), Arg.Any<NotifyHints?>())`; in the two
`Received(1).DispatchAsync(` calls (L844-850, L871-879) replace the last line `Arg.Is(OutboundKind.Greeting));` with
`Arg.Is(OutboundKind.Greeting),` + new line `Arg.Any<NotifyHints?>());`; add
`using Cortex.Contained.Agent.Host.Outbound.Governance;`. Do the same at L114 and L304 of
`tests/Cortex.Contained.Evals/TransferSessionEvals.cs` (plus the `using`).

- [ ] **Step 4: Run the new and the affected tests**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~SendMessageGovernanceTests|FullyQualifiedName~SendMessageToolTests|FullyQualifiedName~ProactiveMessageDispatcherTests|FullyQualifiedName~TransferSessionToolTests|FullyQualifiedName~DeliveryRecorderTests"`
Expected: PASS. Then `dotnet build tests/Cortex.Contained.Evals` — build succeeded.

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyHints.cs src/Cortex.Contained.Agent.Host/Tools tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/SendMessageGovernanceTests.cs tests/Cortex.Contained.Agent.Host.Tests/TransferSessionToolTests.cs tests/Cortex.Contained.Evals/TransferSessionEvals.cs
git commit -m "feat(notify): send_message urgency and expiry; governed sends are tool successes" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B10: Urgent scheduled tasks

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Scheduler/ScheduledTask.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Scheduler/SqliteTaskStore.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Tools/BuiltIn/ScheduleTaskTool.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/SqliteTaskStoreUrgentTests.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/SchedulerToolTests.cs` (add one test)

- [ ] **Step 1: Write the failing tests**

`SqliteTaskStoreUrgentTests.cs`:
```csharp
using Cortex.Contained.Agent.Host.Scheduler;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Tests;

public sealed class SqliteTaskStoreUrgentTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), "cortex-urgent-migration-" + Guid.NewGuid().ToString("N"));

    private string ConnectionString => $"Data Source={Path.Combine(this.path, "scheduler", "tasks.db")}";

    [Fact]
    public void Version4Upgrade_KeepsTasksAsNotUrgent_AndPersistsUrgent()
    {
        Directory.CreateDirectory(Path.Combine(this.path, "scheduler"));
        using (var connection = new SqliteConnection(this.ConnectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE tasks (
                    id TEXT PRIMARY KEY, description TEXT NOT NULL, message_text TEXT NOT NULL,
                    scheduled_at_utc TEXT NOT NULL, cron_expression TEXT, max_executions INTEGER,
                    created_at_utc TEXT NOT NULL, status TEXT NOT NULL DEFAULT 'pending',
                    last_executed_at_utc TEXT, next_execution_utc TEXT NOT NULL,
                    execution_count INTEGER NOT NULL DEFAULT 0, channel_id TEXT, origin_channel_id TEXT);
                INSERT INTO tasks (id, description, message_text, scheduled_at_utc, created_at_utc, next_execution_utc)
                VALUES ('existing', 'Weather', 'Check the weather', '2026-11-29T07:00:00.0000000Z',
                    '2026-11-28T07:00:00.0000000Z', '2026-11-29T07:00:00.0000000Z');
                PRAGMA user_version = 4;
                """;
            command.ExecuteNonQuery();
        }

        using (var store = new SqliteTaskStore(this.path))
        {
            Assert.False(store.GetById("existing")!.Urgent);
            store.Upsert(new ScheduledTask
            {
                Id = "pills",
                Description = "Pills",
                MessageText = "Remind me to take the pills",
                ScheduledAtUtc = new DateTimeOffset(2026, 11, 29, 21, 30, 0, TimeSpan.Zero),
                NextExecutionUtc = new DateTimeOffset(2026, 11, 29, 21, 30, 0, TimeSpan.Zero),
                Urgent = true,
            });
        }

        using var reopened = new SqliteTaskStore(this.path);
        Assert.True(reopened.GetById("pills")!.Urgent);
        Assert.False(reopened.GetById("existing")!.Urgent);
    }

    public void Dispose()
    {
        using var connection = new SqliteConnection(this.ConnectionString);
        SqliteConnection.ClearPool(connection);
        if (Directory.Exists(this.path))
        {
            Directory.Delete(this.path, recursive: true);
        }
    }
}
```

In `SchedulerToolTests.cs`, add after the first test:
```csharp
    [Fact]
    public async Task ScheduleTaskTool_Create_UrgentIsPersistedAndReported()
    {
        var args = """{"action":"create","description":"Pills","message":"Remind me to take the pills","delay_minutes":30,"urgent":true}""";

        var result = await _scheduleTaskTool.ExecuteAsync(args, _context, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Contains(", urgent", result.Content, StringComparison.Ordinal);
        Assert.True(Assert.Single(_scheduler.GetActive()).Urgent);
    }
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~SqliteTaskStoreUrgentTests|FullyQualifiedName~SchedulerToolTests"`
Expected: build error — `ScheduledTask.Urgent` does not exist.

- [ ] **Step 3: Implement**

`ScheduledTask.cs` — after `OriginChannelId` add:
```csharp
    /// <summary>
    /// The owner asked to be told at exactly this time: sends from this task's runs are urgent
    /// (<c>owner_requested_time</c>) and bypass quiet hours and the notification budget (never mutes).
    /// </summary>
    public bool Urgent { get; set; }
```

`SqliteTaskStore.cs`:
- `private const int CurrentSchemaVersion = 5;`
- in `EnsureSchema`, change `if (version < CurrentSchemaVersion)` (the `origin_channel_id` block) to `if (version < 4)`,
  its `command.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion}";` to `command.CommandText = "PRAGMA user_version = 4";`,
  and add `version = 4;` after `transaction.Commit();` inside that block; then append:
```csharp
        if (version < CurrentSchemaVersion)
        {
            // Existing schedules are not urgent.
            using var transaction = this.Connection.BeginTransaction();
            using var command = this.Connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "ALTER TABLE tasks ADD COLUMN urgent INTEGER NOT NULL DEFAULT 0";
            command.ExecuteNonQuery();
            command.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion}";
            command.ExecuteNonQuery();
            transaction.Commit();
        }
```
- `Upsert`: add `, urgent` after `origin_channel_id` in the column list and `, $urgent` after `$originChannelId` in VALUES.
- `BindTaskParameters`: add `cmd.Parameters.AddWithValue("$urgent", task.Urgent ? 1 : 0);`
- `ReadTasks`: add `Urgent = reader.GetInt64(reader.GetOrdinal("urgent")) != 0,` after `OriginChannelId = …,`.

`ScheduleTaskTool.cs`:
- schema: after the `channel` property add
```json
                    "urgent": {
                      "type": "boolean",
                      "description": "True only when the owner asked to be told at exactly this time: the task's messages then bypass quiet hours and the notification budget."
                    },
```
- in the create handler, before `var task = new ScheduledTask`, add
  `var urgent = root.TryGetProperty("urgent", out var urgentElement) && urgentElement.ValueKind == JsonValueKind.True;`
  and set `Urgent = urgent,` in the initializer (after `OriginChannelId = context.ChannelId,`);
- the success text: replace `{maxExecInfo}")));` with `{maxExecInfo}{(urgent ? ", urgent" : string.Empty)}")));`.

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~SqliteTaskStore|FullyQualifiedName~SchedulerToolTests|FullyQualifiedName~SchedulerService"`
Expected: PASS (the v3 origin migration test now upgrades 3 → 5).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Scheduler src/Cortex.Contained.Agent.Host/Tools/BuiltIn/ScheduleTaskTool.cs tests/Cortex.Contained.Agent.Host.Tests/SqliteTaskStoreUrgentTests.cs tests/Cortex.Contained.Agent.Host.Tests/SchedulerToolTests.cs
git commit -m "feat(notify): urgent scheduled tasks (schema v5)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B11: Governed follow-ups do not stream

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Agent/TurnDeliveryTarget.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Agent/TurnResponseDelivery.cs` (`StreamChunkAsync`)
- Modify: `src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs` (ctor + L955)
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/FollowupStreamingTests.cs`

- [ ] **Step 1: Write the failing test**
```csharp
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class FollowupStreamingTests
{
    private readonly IAgentHubClient client = Substitute.For<IAgentHubClient>();

    private TurnResponseDelivery Delivery(bool bufferStream) => new(
        this.client,
        NullMessageStore.Instance,
        Substitute.For<IOutbox>(),
        new TurnDeliveryTarget("conv-1", "discord-dm", "corr-1", UseProactiveDelivery: false, FinalKind: OutboundKind.Followup, FollowupSourceId: "s9", BufferStream: bufferStream),
        NullLogger.Instance);

    [Fact]
    public async Task StreamChunk_BufferedFollowup_SendsNothing()
    {
        await this.Delivery(bufferStream: true).StreamChunkAsync("partial", 0);

        await this.client.DidNotReceive().OnResponseChunk(Arg.Any<ResponseChunkMessage>());
    }

    [Fact]
    public async Task StreamChunk_UnbufferedFollowup_Streams()
    {
        await this.Delivery(bufferStream: false).StreamChunkAsync("partial", 0);

        await this.client.Received(1).OnResponseChunk(Arg.Is<ResponseChunkMessage>(m => m.Text == "partial" && !m.IsComplete));
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~FollowupStreamingTests"`
Expected: build error — no `BufferStream` parameter.

- [ ] **Step 3: Implement**

`TurnDeliveryTarget.cs` — add the doc line
`/// <param name="BufferStream">Do not stream chunks (a governed follow-up may be queued or muted; only the final send carries text).</param>`
and the trailing parameter `string? FinalCorrelationId = null,` → `string? FinalCorrelationId = null,` + new line
`bool BufferStream = false);` (replace the closing `);` of the record accordingly).

`TurnResponseDelivery.StreamChunkAsync` — change the guard to:
```csharp
        if (this.target.UseProactiveDelivery || this.target.BufferStream)
        {
            return;
        }
```

`AgentRuntime.cs`:
- field next to `replyOutcomes`: `private readonly Func<bool>? notificationsGoverned;`
- ctor: after `Events.ReplyOutcomeRecorder? replyOutcomes = null` add `, Func<bool>? notificationsGoverned = null`
  (keep it the last parameter) and as the first body line after `this.replyOutcomes = replyOutcomes;` add
  `this.notificationsGoverned = notificationsGoverned;`;
- at the `new TurnDeliveryTarget(...)` in `GenerateResponseAsync` (L955) append the named argument:
```csharp
            new TurnDeliveryTarget(replyConversationId, channelId, correlationId, useProactiveDelivery, isVoice, followupSourceId is null ? Outbound.OutboundKind.Reply : Outbound.OutboundKind.Followup, followupSourceId,
                BufferStream: followupSourceId is not null && !isVoice && this.notificationsGoverned?.Invoke() == true),
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~FollowupStreamingTests|FullyQualifiedName~AgentRuntimeOutboxTests|FullyQualifiedName~TurnResponseDelivery"`
Expected: PASS.

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Agent tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/FollowupStreamingTests.cs
git commit -m "feat(notify): governed follow-up turns send only their final text" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B12: Wire governance in `Program.cs`

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Program.cs`

- [ ] **Step 1: Replace the `IOutbox` registration**

Replace the line (L289)
```csharp
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.IOutbox>(sp => sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Outbox>());
```
with:
```csharp
// --- Proactivity governance (docs/superpowers/specs/2026-11-29-proactivity-governance-design.md): quiet hours,
// budgets, urgency and digests in front of the outbox. Producers get the governed IOutbox; the digest release and the
// Bridge reports use Outbox directly.
builder.Services.Configure<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyOptions>(
    builder.Configuration.GetSection(Cortex.Contained.Agent.Host.Outbound.Governance.NotifyOptions.SectionName));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.Governance.INotifyQueueStore>(sp => sp.GetRequiredService<MessageStore>());
builder.Services.AddSingleton(sp =>
{
    var notifyOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyOptions>>();
    return new Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider(
        () => notifyOptions.CurrentValue,
        overrides: null,
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>>());
});
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyEventRecorder(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventLog>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyEventRecorder>>(),
    sp.GetRequiredService<IStorageState>()));
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.IOutbox>(sp =>
{
    var outboxOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>();
    var notifySettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>();
    var scheduler = sp.GetRequiredService<SchedulerService>();
    return new Cortex.Contained.Agent.Host.Outbound.Governance.GovernedOutbox(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Outbox>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutboxStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.INotifyQueueStore>(),
        () => notifySettings.Current,
        () => outboxOptions.CurrentValue.Enabled,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone,
        taskId => scheduler.GetTask(taskId)?.Urgent == true,
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.GovernedOutbox>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyEventRecorder>());
});
builder.Services.AddSingleton(sp =>
{
    var notifySettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>();
    return new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyReleaser(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.INotifyQueueStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutboxStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Outbox>(),
        () => notifySettings.Current,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone,
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyReleaser>>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyEventRecorder>());
});
builder.Services.AddHostedService(sp =>
{
    var notifySettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>();
    return new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyReleaseService(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyReleaser>(),
        () => notifySettings.Current,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyReleaseService>>(),
        sp.GetRequiredService<IStorageState>());
});
```

- [ ] **Step 2: Pass the follow-up switch to `AgentRuntime`**

In the `new AgentRuntime(` factory (L1024-1063), after
`replyOutcomes: sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.ReplyOutcomeRecorder>()` replace the closing
`));` with:
```csharp
        replyOutcomes: sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.ReplyOutcomeRecorder>(),
        notificationsGoverned: () =>
            sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>().Current.Enabled
            && sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.OutboxOptions>>().CurrentValue.Enabled));
```

- [ ] **Step 3: Build and run the DI smoke tests**

Run: `dotnet build cortex-contained.sln`
Expected: build succeeded, 0 warnings.
Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~Program|FullyQualifiedName~ServiceRegistration|FullyQualifiedName~Startup"`
Expected: PASS (or "No test matches" — then the build is the check).

- [ ] **Step 4: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Program.cs
git commit -m "feat(notify): wire GovernedOutbox, release service and follow-up buffering" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B13: Integration — encrypted store, restart, release

**Files:**
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyGovernanceIntegrationTests.cs`

- [ ] **Step 1: Write the test** (it passes on the code above; it pins the cross-restart behaviour)
```csharp
using System.Text;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

[Trait("Category", "Integrity")]
public sealed class NotifyGovernanceIntegrationTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"notify-int-{Guid.NewGuid():N}");
    private readonly StorageKeyRing ring = new();

    public NotifyGovernanceIntegrationTests()
    {
        this.ring.Provide(Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray()));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(this.dir, recursive: true); } catch { /* best effort */ }
    }

    private MessageStore Encrypted() =>
        new(Path.Combine(this.dir, "messages.db"), NullLogger<MessageStore>.Instance, new MessageStoreEncryption(this.ring, TimeSpan.FromSeconds(5)));

    private static Outbox OutboxOver(MessageStore store, FakeOutboundTransport transport, FakeTimeProvider time) =>
        new(store, store, transport, static () => new OutboxOptions(), time, NullLogger<Outbox>.Instance);

    private bool AnyFileContains(string marker)
    {
        var needle = Encoding.UTF8.GetBytes(marker);
        foreach (var file in Directory.EnumerateFiles(this.dir))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            if (copy.ToArray().AsSpan().IndexOf(needle) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    [Fact]
    public async Task QueueThenRestartThenRelease_OneDigestRowAndNoPlaintextOnDisk()
    {
        var time = new FakeTimeProvider(NotifyTestKit.Winter(23));
        var transport = new FakeOutboundTransport();
        string queueId;
        await using (var store = this.Encrypted())
        {
            var governed = new GovernedOutbox(OutboxOver(store, transport, time), store, store, () => NotifySettings.Default, () => true, time, NotifyTestKit.Paris, _ => false, NullLogger<GovernedOutbox>.Instance);
            var queued = await governed.SendAsync(OutboxHarness.Proactive("k1", "zqnotifymarker rain"), CancellationToken.None);
            queueId = queued.QueueId!;
        }

        SqliteConnection.ClearAllPools();
        Assert.False(this.AnyFileContains("zqnotifymarker"));
        Assert.Empty(transport.Sent);

        time.SetUtcNow(NotifyTestKit.Winter(8, 5, day: 30));
        await using (var store = this.Encrypted())
        {
            using var releaser = new NotifyReleaser(store, store, OutboxOver(store, transport, time), () => NotifySettings.Default, time, NotifyTestKit.Paris, NullLogger<NotifyReleaser>.Instance);

            var result = await releaser.ReleaseAsync(force: false, CancellationToken.None);

            Assert.Equal(1, result.Digested);
            Assert.Equal(OutboundKind.Digest, (await store.GetOutboxAsync(result.DigestOutboxId!, CancellationToken.None))!.Kind);
            Assert.Equal(NotifyQueueStates.Digested, (await store.GetNotificationAsync(queueId, CancellationToken.None))!.State);
        }

        var digest = Assert.Single(transport.Sent);
        Assert.Contains("zqnotifymarker rain", digest.Text, StringComparison.Ordinal);
    }
}
```

- [ ] **Step 2: Run**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyGovernanceIntegrationTests"`
Expected: PASS.

- [ ] **Step 3: Commit**
```powershell
git add tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyGovernanceIntegrationTests.cs
git commit -m "test(notify): queue survives restart and is released as one encrypted digest" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task B14: Part B related tests

- [ ] **Step 1: Run the affected suites**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~Outbound|FullyQualifiedName~SendMessage|FullyQualifiedName~ProactiveMessageDispatcher|FullyQualifiedName~TransferSession|FullyQualifiedName~SqliteTaskStore|FullyQualifiedName~Scheduler|FullyQualifiedName~Events|FullyQualifiedName~AgentRuntime|FullyQualifiedName~ToolPayloadPolicy|FullyQualifiedName~History"`
Expected: PASS.

- [ ] **Step 2: Run the whole agent test project and build the evals**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests` and `dotnet build tests/Cortex.Contained.Evals`
Expected: PASS / build succeeded. A failure in an `AgentRuntime` follow-up test that expected streamed chunks means
the test constructs the runtime with `notificationsGoverned` on — it should not (the default is null = off).

- [ ] **Step 3: Commit** (only if a fix was needed)
```powershell
git add -A src/Cortex.Contained.Agent.Host tests/Cortex.Contained.Agent.Host.Tests
git commit -m "test(notify): part B green" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

# Part C — Mutes, tools, Bridge settings card

### Task C1: Owner overrides file (`notify-settings.json`)

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifySettingsStore.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Program.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifySettingsStoreTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifySettingsStoreTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "notify-settings-" + Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(this.dir, "notify-settings.json");

    private NotifySettingsStore Store() => new(this.FilePath, NullLogger<NotifySettingsStore>.Instance);

    public void Dispose()
    {
        try { Directory.Delete(this.dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Apply_Valid_PersistsAndReloads()
    {
        var result = this.Store().Apply(NotifyOverrides.None with { DailyBudget = 20, ActiveStart = "07:00" }, resetToDefaults: false, new NotifyOptions());

        Assert.True(result.Applied);
        var reloaded = this.Store().Current;
        Assert.Equal(20, reloaded.DailyBudget);
        Assert.Equal("07:00", reloaded.ActiveStart);
    }

    [Fact]
    public void Apply_Invalid_RejectedAndUnchanged()
    {
        var store = this.Store();

        var result = store.Apply(NotifyOverrides.None with { HourlyBudget = 50 }, resetToDefaults: false, new NotifyOptions());

        Assert.False(result.Applied);
        Assert.Contains("hourlyBudget must not exceed dailyBudget.", result.Errors);
        Assert.Same(NotifyOverrides.None, store.Current);
        Assert.False(File.Exists(this.FilePath));
    }

    [Fact]
    public void Apply_MergesWithPreviousOverrides_AndResetDropsThem()
    {
        var store = this.Store();
        store.Apply(NotifyOverrides.None with { DailyBudget = 20 }, resetToDefaults: false, new NotifyOptions());

        store.Apply(NotifyOverrides.None with { HourlyBudget = 2 }, resetToDefaults: false, new NotifyOptions());
        Assert.Equal(20, store.Current.DailyBudget);
        Assert.Equal(2, store.Current.HourlyBudget);

        store.Apply(NotifyOverrides.None with { UrgentPerDay = 1 }, resetToDefaults: true, new NotifyOptions());
        Assert.Null(store.Current.DailyBudget);
        Assert.Equal(1, store.Current.UrgentPerDay);
    }

    [Fact]
    public void Load_CorruptFile_MeansNoOverrides()
    {
        Directory.CreateDirectory(this.dir);
        File.WriteAllText(this.FilePath, "{");

        Assert.Same(NotifyOverrides.None, this.Store().Current);
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifySettingsStoreTests"`
Expected: build error.

- [ ] **Step 3: Implement** `NotifySettingsStore.cs`:
```csharp
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Outcome of <see cref="NotifySettingsStore.Apply"/>.</summary>
/// <param name="Applied">False when validation or persistence failed (overrides unchanged).</param>
/// <param name="Errors">Owner-readable errors.</param>
/// <param name="Current">Overrides after the call.</param>
public sealed record NotifySettingsApplyResult(bool Applied, IReadOnlyList<string> Errors, NotifyOverrides Current);

/// <summary>
/// The owner's governance overrides from the Bridge card, in <c>&lt;state&gt;/notify-settings.json</c> (state volume,
/// outside the tool sandbox, kept by Self-Update). A change is validated against the configured options before it is
/// persisted atomically; <see cref="Current"/> returns a new instance after every applied change, which is how
/// <see cref="NotifySettingsProvider"/> notices it. A missing or unreadable file means no overrides.
/// </summary>
public sealed partial class NotifySettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string filePath;
    private readonly ILogger<NotifySettingsStore> logger;
    private readonly Lock syncLock = new();
    private NotifyOverrides current;

    /// <summary>Loads the overrides from <paramref name="filePath"/>.</summary>
    public NotifySettingsStore(string filePath, ILogger<NotifySettingsStore> logger)
    {
        this.filePath = filePath;
        this.logger = logger;
        this.current = this.Load();
    }

    /// <summary>The persisted overrides.</summary>
    public NotifyOverrides Current
    {
        get
        {
            lock (this.syncLock)
            {
                return this.current;
            }
        }
    }

    /// <summary>Merges <paramref name="patch"/> (null members unchanged) into the overrides, validates against <paramref name="baseline"/> and persists.</summary>
    public NotifySettingsApplyResult Apply(NotifyOverrides patch, bool resetToDefaults, NotifyOptions baseline)
    {
        ArgumentNullException.ThrowIfNull(patch);
        ArgumentNullException.ThrowIfNull(baseline);
        lock (this.syncLock)
        {
            var previous = this.current;
            var next = Merge(resetToDefaults ? NotifyOverrides.None : previous, patch);
            NotifySettings.Resolve(baseline, next, out var errors);
            if (errors.Count > 0)
            {
                return new NotifySettingsApplyResult(false, errors, previous);
            }

            try
            {
                this.Persist(next);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                this.LogWriteFailed(this.filePath, ex.Message);
                return new NotifySettingsApplyResult(false, [$"Could not save the notification settings: {ex.Message}"], previous);
            }

            this.current = next;
            this.LogApplied();
            return new NotifySettingsApplyResult(true, [], next);
        }
    }

    private static NotifyOverrides Merge(NotifyOverrides baseOverrides, NotifyOverrides patch) => baseOverrides with
    {
        Enabled = patch.Enabled ?? baseOverrides.Enabled,
        ActiveStart = patch.ActiveStart ?? baseOverrides.ActiveStart,
        ActiveEnd = patch.ActiveEnd ?? baseOverrides.ActiveEnd,
        DailyBudget = patch.DailyBudget ?? baseOverrides.DailyBudget,
        HourlyBudget = patch.HourlyBudget ?? baseOverrides.HourlyBudget,
        UrgentPerDay = patch.UrgentPerDay ?? baseOverrides.UrgentPerDay,
        DefaultChannel = patch.DefaultChannel ?? baseOverrides.DefaultChannel,
    };

    private NotifyOverrides Load()
    {
        try
        {
            if (File.Exists(this.filePath))
            {
                return JsonSerializer.Deserialize<NotifyOverrides>(File.ReadAllText(this.filePath), Json) ?? NotifyOverrides.None;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            this.LogReadFailed(this.filePath, ex.Message);
        }

        return NotifyOverrides.None;
    }

    private void Persist(NotifyOverrides overrides)
    {
        var directory = Path.GetDirectoryName(this.filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = this.filePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(overrides, Json));
        File.Move(temp, this.filePath, overwrite: true);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[notify-settings] read failed for {Path}: {Reason}; using the configured defaults")]
    private partial void LogReadFailed(string path, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "[notify-settings] write failed for {Path}: {Reason}")]
    private partial void LogWriteFailed(string path, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "[notify-settings] overrides applied")]
    private partial void LogApplied();
}
```

`Program.cs` — in the governance block from B12, before the `NotifySettingsProvider` registration add:
```csharp
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsStore(
    Path.Combine(stateRoot, "notify-settings.json"),
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsStore>>()));
```
and in the provider factory replace `overrides: null,` with:
```csharp
        overrides: () => sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsStore>().Current,
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifySettingsStoreTests|FullyQualifiedName~NotifySettingsProviderTests"`
Expected: PASS.

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifySettingsStore.cs src/Cortex.Contained.Agent.Host/Program.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifySettingsStoreTests.cs
git commit -m "feat(notify): owner overrides persisted in notify-settings.json" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C2: `MuteRules` table and store

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/IMuteRuleStore.cs`
- Create: `src/Cortex.Contained.Agent.Host/Storage/MessageStore.MuteRules.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Storage/MessageStore.cs` (schema init)
- Modify: `src/Cortex.Contained.Agent.Host/Storage/MessageStore.NotifyQueue.cs` (`DeleteNotifyRowsForPurgeAsync`)
- Modify: `src/Cortex.Contained.Agent.Host/Program.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/MuteRuleStoreTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.History;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tests.Outbound;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class MuteRuleStoreTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private static MuteRule Rule(string keyType = MuteKeyTypes.Task, string value = "t1", DateTimeOffset? expiresAt = null, long? source = null) =>
        new(EventIds.NewMuteRuleId(), keyType, value) { Label = "weather", CreatedAt = NotifyTestKit.Winter(9), ExpiresAt = expiresAt, SourceMessageRowId = source };

    [Fact]
    public async Task Add_ThenListActive()
    {
        var added = await this.h.Store.AddMuteRuleAsync(Rule(), CancellationToken.None);

        Assert.True(added.Created);
        var active = Assert.Single(await this.h.Store.ListActiveMuteRulesAsync(NotifyTestKit.Winter(10), CancellationToken.None));
        Assert.Equal(added.Rule.Id, active.Id);
        Assert.Equal("weather", active.Label);
    }

    [Fact]
    public async Task Add_SameKeyAgain_RenewsInsteadOfDuplicating()
    {
        var first = await this.h.Store.AddMuteRuleAsync(Rule(expiresAt: NotifyTestKit.Winter(23)), CancellationToken.None);

        var second = await this.h.Store.AddMuteRuleAsync(Rule(expiresAt: null), CancellationToken.None);

        Assert.False(second.Created);
        Assert.Equal(first.Rule.Id, second.Rule.Id);
        Assert.Null(second.Rule.ExpiresAt);
        Assert.Null(Assert.Single(await this.h.Store.ListMuteRulesAsync(CancellationToken.None)).ExpiresAt);
    }

    [Fact]
    public async Task Remove_HidesTheRuleAndAllowsAddingItAgain()
    {
        var added = await this.h.Store.AddMuteRuleAsync(Rule(), CancellationToken.None);

        Assert.True(await this.h.Store.RemoveMuteRuleAsync(added.Rule.Id, NotifyTestKit.Winter(11), CancellationToken.None));
        Assert.False(await this.h.Store.RemoveMuteRuleAsync(added.Rule.Id, NotifyTestKit.Winter(11), CancellationToken.None));
        Assert.Empty(await this.h.Store.ListActiveMuteRulesAsync(NotifyTestKit.Winter(12), CancellationToken.None));
        Assert.True((await this.h.Store.AddMuteRuleAsync(Rule(), CancellationToken.None)).Created);
    }

    [Fact]
    public async Task ListActive_SkipsExpired_ListAllKeepsThem()
    {
        await this.h.Store.AddMuteRuleAsync(Rule(expiresAt: NotifyTestKit.Winter(11)), CancellationToken.None);

        Assert.Empty(await this.h.Store.ListActiveMuteRulesAsync(NotifyTestKit.Winter(12), CancellationToken.None));
        Assert.Single(await this.h.Store.ListMuteRulesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task RecordHit_CountsAndStamps()
    {
        var added = await this.h.Store.AddMuteRuleAsync(Rule(), CancellationToken.None);

        await this.h.Store.RecordMuteHitAsync(added.Rule.Id, NotifyTestKit.Winter(12), CancellationToken.None);
        await this.h.Store.RecordMuteHitAsync(added.Rule.Id, NotifyTestKit.Winter(13), CancellationToken.None);

        var rule = await this.h.Store.GetMuteRuleAsync(added.Rule.Id, CancellationToken.None);
        Assert.Equal(2, rule!.HitCount);
        Assert.Equal(NotifyTestKit.Winter(13), rule.LastHitAt);
    }

    [Fact]
    public async Task Purge_KeepsTheRuleButForgetsItsSourceMessage()
    {
        var source = await this.h.Store.SaveMessageAsync("u", "discord-dm", "user", "don't tell me about the weather", NotifyTestKit.Winter(9));
        var added = await this.h.Store.AddMuteRuleAsync(Rule(source: source), CancellationToken.None);

        await this.h.Store.PurgeAsync(new MessagePurgeRequest(new HistoryPurgeScope("discord-dm", null)), CancellationToken.None);

        var rule = await this.h.Store.GetMuteRuleAsync(added.Rule.Id, CancellationToken.None);
        Assert.NotNull(rule);
        Assert.Null(rule.SourceMessageRowId);
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~MuteRuleStoreTests"`
Expected: build error.

- [ ] **Step 3: Implement**

`IMuteRuleStore.cs`:
```csharp
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Persistence of owner mute rules (implemented by <see cref="MessageStore"/>).</summary>
public interface IMuteRuleStore
{
    /// <summary>Adds <paramref name="rule"/>; when a rule with the same key exists (not removed) it is renewed and returned instead.</summary>
    Task<MuteRuleAddResult> AddMuteRuleAsync(MuteRule rule, CancellationToken cancellationToken);

    /// <summary>Rules not removed and not expired at <paramref name="now"/>, oldest first.</summary>
    Task<IReadOnlyList<MuteRule>> ListActiveMuteRulesAsync(DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Every rule not removed (expired ones included), newest first.</summary>
    Task<IReadOnlyList<MuteRule>> ListMuteRulesAsync(CancellationToken cancellationToken);

    /// <summary>The rule with <paramref name="ruleId"/> (removed ones included), or null.</summary>
    Task<MuteRule?> GetMuteRuleAsync(string ruleId, CancellationToken cancellationToken);

    /// <summary>Marks the rule removed; false when it does not exist or was already removed.</summary>
    Task<bool> RemoveMuteRuleAsync(string ruleId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Counts one suppressed send.</summary>
    Task RecordMuteHitAsync(string ruleId, DateTimeOffset at, CancellationToken cancellationToken);
}

/// <summary>Result of <see cref="IMuteRuleStore.AddMuteRuleAsync"/>.</summary>
/// <param name="Rule">The stored rule.</param>
/// <param name="Created">False when an existing rule was renewed.</param>
public sealed record MuteRuleAddResult(MuteRule Rule, bool Created);
```

`MessageStore.MuteRules.cs`:
```csharp
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Storage;

/// <summary>
/// Owner mute rules (<c>MuteRules</c>) in <c>messages.db</c>. One live rule per key (partial unique index): adding the
/// same key renews it. Rules are owner settings: history erasure only forgets their source message.
/// </summary>
public sealed partial class MessageStore : IMuteRuleStore
{
    private const string MuteRuleColumns = "Id, KeyType, KeyValue, Label, CreatedBy, SourceMessageRowId, ExpiresAt, HitCount, LastHitAt, CreatedAt, RemovedAt";

    /// <inheritdoc />
    public Task<MuteRuleAddResult> AddMuteRuleAsync(MuteRule rule, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return this.WriteAsync(
            async transaction =>
            {
                MuteRule? existing = null;
                await using (var find = this.WriterCommand(transaction, $"SELECT {MuteRuleColumns} FROM MuteRules WHERE KeyType = @type AND KeyValue = @value AND RemovedAt IS NULL;"))
                {
                    find.Parameters.AddWithValue("@type", rule.KeyType);
                    find.Parameters.AddWithValue("@value", rule.KeyValue);
                    await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        existing = ReadMuteRule(reader);
                    }
                }

                if (existing is not null)
                {
                    await using var renew = this.WriterCommand(transaction, "UPDATE MuteRules SET ExpiresAt = @expires, Label = COALESCE(@label, Label) WHERE Id = @id;");
                    renew.Parameters.AddWithValue("@id", existing.Id);
                    renew.Parameters.AddWithValue("@expires", rule.ExpiresAt is { } expires ? SqliteDateTimeText.Format(expires) : DBNull.Value);
                    renew.Parameters.AddWithValue("@label", (object?)rule.Label ?? DBNull.Value);
                    await renew.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    return new MuteRuleAddResult(existing with { ExpiresAt = rule.ExpiresAt, Label = rule.Label ?? existing.Label }, Created: false);
                }

                await using var insert = this.WriterCommand(transaction, $"""
                    INSERT INTO MuteRules ({MuteRuleColumns})
                    VALUES (@id, @type, @value, @label, @createdBy, @source, @expires, 0, NULL, @created, NULL);
                    """);
                insert.Parameters.AddWithValue("@id", rule.Id);
                insert.Parameters.AddWithValue("@type", rule.KeyType);
                insert.Parameters.AddWithValue("@value", rule.KeyValue);
                insert.Parameters.AddWithValue("@label", (object?)rule.Label ?? DBNull.Value);
                insert.Parameters.AddWithValue("@createdBy", rule.CreatedBy);
                insert.Parameters.AddWithValue("@source", (object?)rule.SourceMessageRowId ?? DBNull.Value);
                insert.Parameters.AddWithValue("@expires", rule.ExpiresAt is { } expiresAt ? SqliteDateTimeText.Format(expiresAt) : DBNull.Value);
                insert.Parameters.AddWithValue("@created", SqliteDateTimeText.Format(rule.CreatedAt));
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return new MuteRuleAddResult(rule with { HitCount = 0, LastHitAt = null, RemovedAt = null }, Created: true);
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MuteRule>> ListActiveMuteRulesAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        await this.ReadMuteRulesAsync(
            "RemovedAt IS NULL AND (ExpiresAt IS NULL OR ExpiresAt > @now) ORDER BY CreatedAt",
            cmd => cmd.Parameters.AddWithValue("@now", SqliteDateTimeText.Format(now)),
            cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MuteRule>> ListMuteRulesAsync(CancellationToken cancellationToken) =>
        await this.ReadMuteRulesAsync("RemovedAt IS NULL ORDER BY CreatedAt DESC", static _ => { }, cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<MuteRule?> GetMuteRuleAsync(string ruleId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        var rules = await this.ReadMuteRulesAsync("Id = @id", cmd => cmd.Parameters.AddWithValue("@id", ruleId), cancellationToken).ConfigureAwait(false);
        return rules.Count == 0 ? null : rules[0];
    }

    /// <inheritdoc />
    public Task<bool> RemoveMuteRuleAsync(string ruleId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        return this.WriteAsync(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, "UPDATE MuteRules SET RemovedAt = @at WHERE Id = @id AND RemovedAt IS NULL;");
                cmd.Parameters.AddWithValue("@id", ruleId);
                cmd.Parameters.AddWithValue("@at", SqliteDateTimeText.Format(at));
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
            },
            cancellationToken);
    }

    /// <inheritdoc />
    public Task RecordMuteHitAsync(string ruleId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        return this.WriteAsync(
            async transaction =>
            {
                await using var cmd = this.WriterCommand(transaction, "UPDATE MuteRules SET HitCount = HitCount + 1, LastHitAt = @at WHERE Id = @id;");
                cmd.Parameters.AddWithValue("@id", ruleId);
                cmd.Parameters.AddWithValue("@at", SqliteDateTimeText.Format(at));
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);
    }

    private void InitializeMuteRuleSchema()
    {
        using var cmd = this.writer.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS MuteRules (
                Id                 TEXT    PRIMARY KEY,
                KeyType            TEXT    NOT NULL,
                KeyValue           TEXT    NOT NULL,
                Label              TEXT    NULL,
                CreatedBy          TEXT    NOT NULL,
                SourceMessageRowId INTEGER NULL,
                ExpiresAt          TEXT    NULL,
                HitCount           INTEGER NOT NULL DEFAULT 0,
                LastHitAt          TEXT    NULL,
                CreatedAt          TEXT    NOT NULL,
                RemovedAt          TEXT    NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS ux_mute_live ON MuteRules (KeyType, KeyValue) WHERE RemovedAt IS NULL;
            """;
        cmd.ExecuteNonQuery();
    }

    private async Task<List<MuteRule>> ReadMuteRulesAsync(string whereAndOrder, Action<SqliteCommand> bind, CancellationToken cancellationToken)
    {
        await using var connection = await this.OpenReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {MuteRuleColumns} FROM MuteRules WHERE {whereAndOrder};";
        bind(cmd);
        var rules = new List<MuteRule>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rules.Add(ReadMuteRule(reader));
        }

        return rules;
    }

    private static MuteRule ReadMuteRule(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1), reader.GetString(2))
    {
        Label = reader.IsDBNull(3) ? null : reader.GetString(3),
        CreatedBy = reader.GetString(4),
        SourceMessageRowId = reader.IsDBNull(5) ? null : reader.GetInt64(5),
        ExpiresAt = reader.IsDBNull(6) ? null : SqliteDateTimeText.Parse(reader.GetString(6)),
        HitCount = reader.GetInt32(7),
        LastHitAt = reader.IsDBNull(8) ? null : SqliteDateTimeText.Parse(reader.GetString(8)),
        CreatedAt = SqliteDateTimeText.Parse(reader.GetString(9)),
        RemovedAt = reader.IsDBNull(10) ? null : SqliteDateTimeText.Parse(reader.GetString(10)),
    };
}
```
(`static _ => { }` is the empty bind; the private reader returns `List<MuteRule>` (CA1859) and the interface methods
await it.)

`MessageStore.cs` — after `this.InitializeNotifyQueueSchema();` add `this.InitializeMuteRuleSchema();`.

`MessageStore.NotifyQueue.cs` `DeleteNotifyRowsForPurgeAsync` — append after the `orphans` delete:
```csharp

        // Mute rules are owner settings and survive erasure; only the link to the erased request goes.
        await using var sources = this.WriterCommand(transaction, "UPDATE MuteRules SET SourceMessageRowId = NULL WHERE SourceMessageRowId IS NOT NULL AND SourceMessageRowId NOT IN (SELECT Id FROM Messages);");
        await sources.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
```
and change its summary to "…queue rows whose payload is gone; mute rules forget erased source messages."

`Program.cs` — after the `INotifyQueueStore` registration add:
```csharp
builder.Services.AddSingleton<Cortex.Contained.Agent.Host.Outbound.Governance.IMuteRuleStore>(sp => sp.GetRequiredService<MessageStore>());
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~MuteRuleStoreTests|FullyQualifiedName~NotifyQueueStoreTests|FullyQualifiedName~PurgeEventTests"`
Expected: PASS.

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/IMuteRuleStore.cs src/Cortex.Contained.Agent.Host/Storage src/Cortex.Contained.Agent.Host/Program.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/MuteRuleStoreTests.cs
git commit -m "feat(notify): MuteRules table (one live rule per key, survives erasure)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C3: The decorator enforces mutes

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Outbound/Governance/GovernedOutbox.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Program.cs` (GovernedOutbox factory)
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/GovernedOutboxTests.cs` (helper + 2 tests)

- [ ] **Step 1: Write the failing tests**

In `GovernedOutboxTests.Governed()`, append the argument `mutes: this.h.Store` after the `NotifyEventRecorder`
argument. Add:
```csharp
    [Fact]
    public async Task SendAsync_MutedTask_SuppressedWithoutRowAndHitCounted()
    {
        var rule = (await this.h.Store.AddMuteRuleAsync(
            new MuteRule(EventIds.NewMuteRuleId(), MuteKeyTypes.Task, "t1") { Label = "weather", CreatedAt = NotifyTestKit.Winter(9, 0, day: 28) },
            CancellationToken.None)).Rule;

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Rain"));

        Assert.Equal(NotifyReasons.Muted, result.Governance);
        Assert.Equal(OutboxState.Suppressed, result.State);
        Assert.Equal($"Not sent: the owner muted notifications for task \"weather\" (rule {rule.Id}, 2026-11-28). Do not resend.", result.GovernanceNote);
        Assert.Empty(this.h.Transport.Sent);
        Assert.Null(await this.h.Store.GetOutboxByKeyAsync("k1", CancellationToken.None));
        Assert.Equal(1, (await this.h.Store.GetMuteRuleAsync(rule.Id, CancellationToken.None))!.HitCount);
    }

    [Fact]
    public async Task SendAsync_TopicMute_BeatsUrgent()
    {
        await this.h.Store.AddMuteRuleAsync(new MuteRule(EventIds.NewMuteRuleId(), MuteKeyTypes.Topic, "rain") { CreatedAt = NotifyTestKit.Winter(9) }, CancellationToken.None);

        var result = await this.SendAsync(OutboxHarness.Proactive("k1", "Heavy RAIN now") with { Urgent = true, UrgentReason = UrgentReasons.Safety });

        Assert.Equal(NotifyReasons.Muted, result.Governance);
        Assert.Empty(this.h.Transport.Sent);
    }
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~GovernedOutboxTests"`
Expected: build error — no `mutes` parameter.

- [ ] **Step 3: Implement** in `GovernedOutbox.cs`:
- field `private readonly IMuteRuleStore? mutes;`; ctor: append `, IMuteRuleStore? mutes = null` after
  `NotifyEventRecorder? events = null` and assign `this.mutes = mutes;`;
- replace the B6 `LoadMutesAsync` (comment + method) with:
```csharp
    private async Task<IReadOnlyList<MuteRule>> LoadMutesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (this.mutes is null)
        {
            return [];
        }

        return await this.mutes.ListActiveMuteRulesAsync(now, cancellationToken).ConfigureAwait(false);
    }
```
  and its call site to `var activeMutes = await this.LoadMutesAsync(now, cancellationToken).ConfigureAwait(false);`;
- in `SuppressAsync`, directly after `var rule = …;` add:
```csharp
        if (rule is not null && this.mutes is not null)
        {
            await this.mutes.RecordMuteHitAsync(rule.Id, now, CancellationToken.None).ConfigureAwait(false);
        }
```

`Program.cs` — in the `GovernedOutbox` factory append the argument
`sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.IMuteRuleStore>()` after the
`NotifyEventRecorder` argument.

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~GovernedOutboxTests|FullyQualifiedName~NotifyReleaserTests"`
Expected: PASS (17 governed tests).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/GovernedOutbox.cs src/Cortex.Contained.Agent.Host/Program.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/GovernedOutboxTests.cs
git commit -m "feat(notify): mute rules suppress governed sends (never bypassed by urgency)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C4: Mute service and delivery-reference resolver

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyMuteService.cs`
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyRefResolver.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Program.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyMuteServiceTests.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyRefResolverTests.cs`

- [ ] **Step 1: Write the failing tests**

`NotifyMuteServiceTests.cs`:
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyMuteServiceTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();
    private readonly NotifyMuteService service;

    public NotifyMuteServiceTests()
    {
        this.service = new NotifyMuteService(
            this.h.Store, this.h.Time, NotifyTestKit.Paris, NullLogger<NotifyMuteService>.Instance,
            new NotifyEventRecorder(this.h.Store, this.h.Time, NullLogger<NotifyEventRecorder>.Instance));
    }

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    [Fact]
    public async Task Add_Topic_NormalizesKeywordsAndRecordsAnEvent()
    {
        MuteRule rule;
        using (RunScope.Begin(new RunProvenance("run_m", AuthorKinds.Main, null, "webchat-default", null)))
        {
            rule = await this.service.AddAsync(new MuteRequest(MuteKeyTypes.Topic, "Weather, RAIN", null, MuteCreators.Bridge, null, null), CancellationToken.None);
        }

        Assert.Equal("rain weather", rule.KeyValue);
        Assert.Null(rule.ExpiresAt);
        Assert.Equal(MuteCreators.Bridge, rule.CreatedBy);
        Assert.Single(await this.h.Store.ListRunAsync("run_m", CancellationToken.None), e => e.Type == EventTypes.NotifyMuteAdded);
    }

    [Fact]
    public async Task Add_Today_ExpiresAtOwnerMidnight()
    {
        var rule = await this.service.AddAsync(new MuteRequest(MuteKeyTypes.Task, "t1", "weather", MuteCreators.Chat, 42, MuteDurations.Today), CancellationToken.None);

        Assert.Equal(NotifyTestKit.Winter(0, day: 30), rule.ExpiresAt);
        Assert.Equal(42, rule.SourceMessageRowId);
    }

    [Fact]
    public async Task Add_Week_ExpiresInSevenDays()
    {
        var rule = await this.service.AddAsync(new MuteRequest(MuteKeyTypes.Producer, "timer", null, MuteCreators.Chat, null, MuteDurations.Week), CancellationToken.None);

        Assert.Equal(this.h.Time.GetUtcNow().AddDays(7), rule.ExpiresAt);
    }

    [Theory]
    [InlineData("producer", "main")]
    [InlineData("channel", "discord-dm")]
    [InlineData("topic", "a b c d")]
    [InlineData("task", "")]
    public async Task Add_Invalid_Throws(string keyType, string value)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => this.service.AddAsync(new MuteRequest(keyType, value, null, MuteCreators.Bridge, null, null), CancellationToken.None));
    }

    [Fact]
    public async Task Remove_TrueOnceThenFalse()
    {
        var rule = await this.service.AddAsync(new MuteRequest(MuteKeyTypes.Task, "t1", null, MuteCreators.Chat, null, null), CancellationToken.None);

        Assert.True(await this.service.RemoveAsync(rule.Id, MuteCreators.Bridge, CancellationToken.None));
        Assert.False(await this.service.RemoveAsync(rule.Id, MuteCreators.Bridge, CancellationToken.None));
        Assert.Empty(await this.service.ListAsync(CancellationToken.None));
    }
}
```

`NotifyRefResolverTests.cs`:
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyRefResolverTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();
    private readonly NotifyRefResolver resolver;

    public NotifyRefResolverTests()
    {
        this.resolver = new NotifyRefResolver(this.h.Store, this.h.Store, this.h.Store);
    }

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private async Task<OutboxResult> TaskDeliveryAsync()
    {
        using var run = RunScope.Begin(new RunProvenance("run_t1", AuthorKinds.ScheduledTask, "t1", "discord-dm", "scheduled task t1 (\"weather\")"));
        return await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k1", "Rain"), CancellationToken.None);
    }

    [Fact]
    public async Task Resolve_AttemptEventOperationOrOutboxId_OfATaskDelivery_IsTheTask()
    {
        var sent = await this.TaskDeliveryAsync();
        var attempt = (await this.h.Store.ListOperationAsync(sent.OperationId!, CancellationToken.None)).First(e => e.Type == EventTypes.DeliveryAttempted);

        foreach (var reference in new[] { attempt.Id, sent.OperationId!, sent.OutboxId! })
        {
            var producer = await this.resolver.ResolveAsync(reference, CancellationToken.None);
            Assert.Equal("task:t1", producer!.Key);
            Assert.Equal("t1", producer.TaskId);
        }
    }

    [Fact]
    public async Task Resolve_FollowupRow_IsTheSubagent()
    {
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("followup:s9", "Gate changed") with { Kind = OutboundKind.Followup }, CancellationToken.None);

        var producer = await this.resolver.ResolveAsync(sent.OutboxId!, CancellationToken.None);

        Assert.Equal("producer:subagent:s9", producer!.Key);
    }

    [Fact]
    public async Task Resolve_QueuedItem_UsesItsStoredProducer()
    {
        this.h.Time.SetUtcNow(NotifyTestKit.Winter(23));
        var governed = new GovernedOutbox(this.h.Outbox, this.h.Store, this.h.Store, () => NotifySettings.Default, () => true, this.h.Time, NotifyTestKit.Paris, _ => false, NullLogger<GovernedOutbox>.Instance);
        OutboxResult queued;
        using (RunScope.Begin(new RunProvenance("run_t1", AuthorKinds.ScheduledTask, "t1", "discord-dm", "weather")))
        {
            queued = await governed.SendAsync(OutboxHarness.Proactive("k1", "Rain"), CancellationToken.None);
        }

        var producer = await this.resolver.ResolveAsync(queued.QueueId!, CancellationToken.None);

        Assert.Equal("task:t1", producer!.Key);
        Assert.Equal("t1", producer.TaskId);
    }

    [Theory]
    [InlineData("ev_00000000000000000000000000000000")]
    [InlineData("nq_unknown")]
    [InlineData("hello")]
    public async Task Resolve_Unknown_IsNull(string reference)
    {
        Assert.Null(await this.resolver.ResolveAsync(reference, CancellationToken.None));
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyMuteServiceTests|FullyQualifiedName~NotifyRefResolverTests"`
Expected: build error.

- [ ] **Step 3: Implement**

`NotifyMuteService.cs`:
```csharp
using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>A request to mute.</summary>
/// <param name="KeyType">A <see cref="MuteKeyTypes"/> value.</param>
/// <param name="KeyValue">Task id, producer key without <c>producer:</c>, or keywords (space/comma separated).</param>
/// <param name="Label">Owner-facing label (task description, producer label).</param>
/// <param name="CreatedBy">A <see cref="MuteCreators"/> value.</param>
/// <param name="SourceMessageRowId">The owner's request message (chat).</param>
/// <param name="Duration">A <see cref="MuteDurations"/> value; null = forever.</param>
public sealed record MuteRequest(string KeyType, string KeyValue, string? Label, string CreatedBy, long? SourceMessageRowId, string? Duration);

/// <summary>Adds, removes and lists owner mute rules; validates input and records the <c>notify_mute_*</c> events.</summary>
public sealed partial class NotifyMuteService
{
    private const int MaxValueChars = 120;
    private static readonly char[] KeywordSeparators = [' ', ','];

    private readonly IMuteRuleStore store;
    private readonly TimeProvider time;
    private readonly TimeZoneInfo zone;
    private readonly ILogger<NotifyMuteService> logger;
    private readonly NotifyEventRecorder? events;

    /// <summary>Creates the service.</summary>
    public NotifyMuteService(IMuteRuleStore store, TimeProvider time, TimeZoneInfo zone, ILogger<NotifyMuteService> logger, NotifyEventRecorder? events = null)
    {
        this.store = store;
        this.time = time;
        this.zone = zone;
        this.logger = logger;
        this.events = events;
    }

    /// <summary>Validates and stores a rule (renewing an existing one with the same key).</summary>
    /// <exception cref="ArgumentException">Invalid scope, value or duration (owner-readable message).</exception>
    public async Task<MuteRule> AddAsync(MuteRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!MuteKeyTypes.IsValid(request.KeyType))
        {
            throw new ArgumentException("scope must be task, producer or topic.", nameof(request));
        }

        if (!MuteDurations.IsValid(request.Duration))
        {
            throw new ArgumentException("duration must be today, week or forever.", nameof(request));
        }

        var value = Value(request);
        var now = this.time.GetUtcNow();
        var rule = new MuteRule(EventIds.NewMuteRuleId(), request.KeyType, value)
        {
            Label = string.IsNullOrWhiteSpace(request.Label) ? null : Truncate(request.Label.Trim()),
            CreatedBy = request.CreatedBy,
            SourceMessageRowId = request.SourceMessageRowId,
            ExpiresAt = MuteDurations.ExpiresAt(request.Duration, now, this.zone),
            CreatedAt = now,
        };

        var added = await this.store.AddMuteRuleAsync(rule, cancellationToken).ConfigureAwait(false);
        if (added.Created && this.events is not null)
        {
            await this.events.MuteAddedAsync(added.Rule, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogAdded(added.Rule.Id, added.Rule.KeyType, request.CreatedBy, added.Created);
        return added.Rule;
    }

    /// <summary>Removes a rule; <paramref name="by"/> is a <see cref="MuteCreators"/> value.</summary>
    public async Task<bool> RemoveAsync(string ruleId, string by, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        var removed = await this.store.RemoveMuteRuleAsync(ruleId, this.time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        if (removed && this.events is not null)
        {
            await this.events.MuteRemovedAsync(ruleId, by, CancellationToken.None).ConfigureAwait(false);
        }

        this.LogRemoved(ruleId, by, removed);
        return removed;
    }

    /// <summary>Every rule not removed (expired ones included), newest first.</summary>
    public Task<IReadOnlyList<MuteRule>> ListAsync(CancellationToken cancellationToken) => this.store.ListMuteRulesAsync(cancellationToken);

    private static string Value(MuteRequest request)
    {
        if (request.KeyType == MuteKeyTypes.Topic)
        {
            var words = MuteMatcher.NormalizeKeywords(request.KeyValue.Split(KeywordSeparators, StringSplitOptions.RemoveEmptyEntries), out var error);
            return words is null ? throw new ArgumentException(error, nameof(request)) : MuteMatcher.TopicValue(words);
        }

        var value = request.KeyValue.Trim();
        if (value.Length is 0 or > MaxValueChars || value.Any(char.IsControl))
        {
            throw new ArgumentException("The mute key is empty or invalid.", nameof(request));
        }

        if (request.KeyType == MuteKeyTypes.Producer && value == "main")
        {
            throw new ArgumentException("Your own messages cannot be muted by producer; mute a topic instead.", nameof(request));
        }

        return value;
    }

    private static string Truncate(string text) => text.Length <= MaxValueChars ? text : text[..MaxValueChars];

    [LoggerMessage(Level = LogLevel.Information, Message = "notify: mute {RuleId} ({KeyType}) by {CreatedBy}, created={Created}")]
    private partial void LogAdded(string ruleId, string keyType, string createdBy, bool created);

    [LoggerMessage(Level = LogLevel.Information, Message = "notify: mute {RuleId} removed by {By}: {Removed}")]
    private partial void LogRemoved(string ruleId, string by, bool removed);
}
```

`NotifyRefResolver.cs`:
```csharp
using Cortex.Contained.Agent.Host.Events;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>
/// Resolves the delivery the owner means ("this") to the producer a mute applies to (spec §2.9): an attempt event
/// (<c>ev_…</c>, shown by the deliveries projection), a send operation (<c>op_…</c>), an outbox row (<c>ob_…</c>) or a
/// queued item (<c>nq_…</c>). The model names the delivery; the key is derived from recorded provenance.
/// </summary>
public sealed class NotifyRefResolver
{
    private const string TaskKeyPrefix = "task:";

    private readonly IEventLog events;
    private readonly IOutboxStore outbox;
    private readonly INotifyQueueStore queue;

    /// <summary>Creates the resolver.</summary>
    public NotifyRefResolver(IEventLog events, IOutboxStore outbox, INotifyQueueStore queue)
    {
        this.events = events;
        this.outbox = outbox;
        this.queue = queue;
    }

    /// <summary>The producer behind <paramref name="reference"/>, or null when it is unknown.</summary>
    public async Task<NotifyProducer?> ResolveAsync(string reference, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var id = reference.Trim();
        if (id.StartsWith(EventIds.QueuePrefix, StringComparison.Ordinal))
        {
            var row = await this.queue.GetNotificationAsync(id, cancellationToken).ConfigureAwait(false);
            return row is null ? null : new NotifyProducer(row.ProducerKey, row.ProducerKind, TaskIdOf(row.ProducerKey), row.ProducerLabel);
        }

        if (id.StartsWith(EventIds.OutboxPrefix, StringComparison.Ordinal))
        {
            var row = await this.outbox.GetOutboxAsync(id, cancellationToken).ConfigureAwait(false);
            if (row is null)
            {
                return null;
            }

            return row.Kind == OutboundKind.Followup
                ? NotifyProducer.For(null, null, null, OutboundKind.Followup, NotifyProducer.FollowupSource(row.IdempotencyKey))
                : await this.FromOperationAsync(row.OperationId, cancellationToken).ConfigureAwait(false);
        }

        if (id.StartsWith(EventIds.OperationPrefix, StringComparison.Ordinal))
        {
            return await this.FromOperationAsync(id, cancellationToken).ConfigureAwait(false);
        }

        if (!EventIds.IsEventId(id))
        {
            return null;
        }

        var record = await this.events.GetAsync(id, cancellationToken).ConfigureAwait(false);
        return record is { Type: EventTypes.DeliveryAttempted } ? await this.FromAttemptAsync(record, cancellationToken).ConfigureAwait(false) : null;
    }

    private static string? TaskIdOf(string producerKey) =>
        producerKey.StartsWith(TaskKeyPrefix, StringComparison.Ordinal) ? producerKey[TaskKeyPrefix.Length..] : null;

    private async Task<NotifyProducer?> FromOperationAsync(string operationId, CancellationToken cancellationToken)
    {
        var records = await this.events.ListOperationAsync(operationId, cancellationToken).ConfigureAwait(false);
        var attempt = records.FirstOrDefault(record => string.Equals(record.Type, EventTypes.DeliveryAttempted, StringComparison.Ordinal));
        return attempt is null ? null : await this.FromAttemptAsync(attempt, cancellationToken).ConfigureAwait(false);
    }

    private async Task<NotifyProducer> FromAttemptAsync(EventRecord attempt, CancellationToken cancellationToken)
    {
        if (string.Equals((string?)attempt.Payload["kind"], OutboundKind.Followup.ToWire(), StringComparison.Ordinal)
            && (string?)attempt.Payload["outboxId"] is { } outboxId
            && await this.outbox.GetOutboxAsync(outboxId, cancellationToken).ConfigureAwait(false) is { } row)
        {
            return NotifyProducer.For(null, null, null, OutboundKind.Followup, NotifyProducer.FollowupSource(row.IdempotencyKey));
        }

        return NotifyProducer.For(attempt.AuthorKind, attempt.AuthorId, (string?)attempt.Payload["producer"], OutboundKind.Proactive, null);
    }
}
```

`Program.cs` — after the `IMuteRuleStore` registration add:
```csharp
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMuteService(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.IMuteRuleStore>(),
    sp.GetRequiredService<TimeProvider>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone,
    sp.GetRequiredService<ILogger<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMuteService>>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyEventRecorder>()));
builder.Services.AddSingleton(sp => new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyRefResolver(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Events.IEventLog>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.IOutboxStore>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.INotifyQueueStore>()));
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyMuteServiceTests|FullyQualifiedName~NotifyRefResolverTests"`
Expected: PASS.

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyMuteService.cs src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyRefResolver.cs src/Cortex.Contained.Agent.Host/Program.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyMuteServiceTests.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyRefResolverTests.cs
git commit -m "feat(notify): mute service and delivery-reference resolver" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C5: `notify_mute`, `notify_unmute`, `notify_mutes_list`

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Tools/BuiltIn/NotifyMuteTool.cs`
- Create: `src/Cortex.Contained.Agent.Host/Tools/BuiltIn/NotifyUnmuteTool.cs`
- Create: `src/Cortex.Contained.Agent.Host/Tools/BuiltIn/NotifyMutesListTool.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyMessages.cs` (system-prompt line)
- Modify: `src/Cortex.Contained.Agent.Host/Events/ToolPayloadPolicy.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Agent/SubagentRunner.cs` (`s_excludedTools`)
- Modify: `src/Cortex.Contained.Agent.Host/Agent/PromptAssembler.cs`, `src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Program.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyMuteToolTests.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Agent/CurrentTimeStampPromptTests.cs` (one test)

- [ ] **Step 1: Write the failing tests**

`NotifyMuteToolTests.cs`:
```csharp
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.Tools.BuiltIn;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyMuteToolTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();
    private readonly NotifyMuteService service;
    private readonly NotifyMuteTool mute;

    public NotifyMuteToolTests()
    {
        this.service = new NotifyMuteService(this.h.Store, this.h.Time, NotifyTestKit.Paris, NullLogger<NotifyMuteService>.Instance);
        this.mute = new NotifyMuteTool(this.service, new NotifyRefResolver(this.h.Store, this.h.Store, this.h.Store), id => id == "t1" ? "weather" : null, NotifyTestKit.Paris);
    }

    public ValueTask DisposeAsync() => this.h.DisposeAsync();

    private static ToolExecutionContext Directed(bool directed = true) => new()
    {
        ConversationId = "webchat-default",
        ChannelId = "webchat-default",
        Reply = new ReplyObligation(directed: directed, enforced: true, userMessageRowId: 42),
    };

    private static IDisposable Run(string authorKind = AuthorKinds.Main) =>
        RunScope.Begin(new RunProvenance("run_" + authorKind, authorKind, authorKind == AuthorKinds.Main ? null : "x1", "webchat-default", null));

    private async Task<string> TaskDeliveryEventIdAsync()
    {
        using var run = RunScope.Begin(new RunProvenance("run_t1", AuthorKinds.ScheduledTask, "t1", "discord-dm", "scheduled task t1 (\"weather\")"));
        var sent = await this.h.Outbox.SendAsync(OutboxHarness.Proactive("k1", "Rain"), CancellationToken.None);
        return (await this.h.Store.ListOperationAsync(sent.OperationId!, CancellationToken.None)).First(e => e.Type == EventTypes.DeliveryAttempted).Id;
    }

    [Fact]
    public async Task Mute_TaskScopeFromADeliveryEvent_MutesTheTask()
    {
        var eventId = await this.TaskDeliveryEventIdAsync();
        using var run = Run();

        var result = await this.mute.ExecuteAsync($$"""{"deliveryRef":"{{eventId}}","scope":"task"}""", Directed(), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.StartsWith("Muted task \"weather\" (mr_", result.Content, StringComparison.Ordinal);
        Assert.EndsWith("The task still runs; delete it with schedule_task if it only sends this.", result.Content, StringComparison.Ordinal);
        var rule = Assert.Single(await this.h.Store.ListMuteRulesAsync(CancellationToken.None));
        Assert.Equal("t1", rule.KeyValue);
        Assert.Equal(42, rule.SourceMessageRowId);
        Assert.Equal(MuteCreators.Chat, rule.CreatedBy);
    }

    [Fact]
    public async Task Mute_TopicForToday_NeedsKeywordsAndExpiresAtMidnight()
    {
        using var run = Run();

        var missing = await this.mute.ExecuteAsync("""{"scope":"topic"}""", Directed(), CancellationToken.None);
        var result = await this.mute.ExecuteAsync("""{"scope":"topic","keywords":["Rain","weather"],"duration":"today"}""", Directed(), CancellationToken.None);

        Assert.False(missing.Success);
        Assert.True(result.Success, result.Error);
        Assert.Contains("about \"rain weather\"", result.Content, StringComparison.Ordinal);
        Assert.Contains(" until 2026-11-30 00:00", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mute_ProducerScopeOnATaskDelivery_AsksForTaskScope()
    {
        var eventId = await this.TaskDeliveryEventIdAsync();
        using var run = Run();

        var result = await this.mute.ExecuteAsync($$"""{"deliveryRef":"{{eventId}}","scope":"producer"}""", Directed(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("use scope task", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AuthorKinds.ScheduledTask, true)]
    [InlineData(AuthorKinds.Timer, true)]
    [InlineData(AuthorKinds.Subagent, true)]
    [InlineData(AuthorKinds.Main, false)]
    public async Task Mute_NotADirectedOwnerTurn_Refused(string authorKind, bool directed)
    {
        using var run = Run(authorKind);

        var result = await this.mute.ExecuteAsync("""{"scope":"topic","keywords":["rain"]}""", Directed(directed), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Empty(await this.h.Store.ListMuteRulesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Mute_UnknownReference_Fails()
    {
        using var run = Run();

        var result = await this.mute.ExecuteAsync("""{"deliveryRef":"ev_00000000000000000000000000000000","scope":"task"}""", Directed(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.StartsWith("Unknown delivery reference", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnmuteAndList_RoundTrip()
    {
        var rule = await this.service.AddAsync(new MuteRequest(MuteKeyTypes.Task, "t1", "weather", MuteCreators.Chat, null, null), CancellationToken.None);
        await this.h.Store.RecordMuteHitAsync(rule.Id, NotifyTestKit.Winter(11), CancellationToken.None);
        using var run = Run();

        var list = await new NotifyMutesListTool(this.service, NotifyTestKit.Paris).ExecuteAsync("{}", Directed(), CancellationToken.None);
        var unmute = await new NotifyUnmuteTool(this.service).ExecuteAsync($$"""{"ruleId":"{{rule.Id}}"}""", Directed(), CancellationToken.None);
        var again = await new NotifyUnmuteTool(this.service).ExecuteAsync($$"""{"ruleId":"{{rule.Id}}"}""", Directed(), CancellationToken.None);

        Assert.Equal($"{rule.Id} · task \"weather\" · forever · 1 hit(s)", list.Content);
        Assert.Equal($"Removed mute rule {rule.Id}.", unmute.Content);
        Assert.False(again.Success);
    }
}
```

In `tests/Cortex.Contained.Agent.Host.Tests/Agent/CurrentTimeStampPromptTests.cs` add (and extend `NewAssembler` with an
optional `Func<bool>? notifyNote = null` parameter passed as `notifyNote: notifyNote`):
```csharp
    [Fact]
    public async Task BuildPrompt_NotificationsGoverned_AddsTheStaticMuteLine()
    {
        using var session = new AgentSession("conv");

        var on = (await NewAssembler(null, notifyNote: () => true).BuildPromptAsync(session, CancellationToken.None))[0].Content!;
        var off = (await NewAssembler(null).BuildPromptAsync(session, CancellationToken.None))[0].Content!;

        Assert.Contains(Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMessages.SystemPromptNote, on, StringComparison.Ordinal);
        Assert.DoesNotContain("notify_mute", off, StringComparison.Ordinal);
    }
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyMuteToolTests|FullyQualifiedName~CurrentTimeStampPromptTests"`
Expected: build error.

- [ ] **Step 3: Implement**

`NotifyMessages.cs` — add:
```csharp
    /// <summary>Static system-prompt line (cache-stable), appended while governance is on.</summary>
    public const string SystemPromptNote =
        "\n\nWhen the owner says not to notify them about something, call `notify_mute` for the delivery they mean; do not write it into self-notes.";
```

`NotifyMuteTool.cs`:
```csharp
using System.Globalization;
using System.Text.Json;
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tools.BuiltIn;

/// <summary>
/// <c>notify_mute</c> (spec §2.8–2.9, §5): turns "don't notify me about this" into an enforced mute rule. Only while
/// answering a directed owner message in a main-agent run (never from scheduled tasks, timers or subagents). The model
/// names the delivery; the rule key is derived from its recorded provenance.
/// </summary>
internal sealed class NotifyMuteTool : IAgentTool
{
    private const string ProducerPrefix = "producer:";

    private readonly NotifyMuteService mutes;
    private readonly NotifyRefResolver resolver;
    private readonly Func<string, string?> taskDescription;
    private readonly TimeZoneInfo zone;

    public NotifyMuteTool(NotifyMuteService mutes, NotifyRefResolver resolver, Func<string, string?> taskDescription, TimeZoneInfo zone)
    {
        this.mutes = mutes;
        this.resolver = resolver;
        this.taskDescription = taskDescription;
        this.zone = zone;
    }

    /// <inheritdoc />
    public string Name => "notify_mute";

    /// <inheritdoc />
    public string Description =>
        "Mute future notifications the owner does not want (\"don't notify me about this\"). Name the delivery they mean "
        + "(its ev_… id from the deliveries list of the state snapshot; op_…, ob_… or a queued nq_… id also work) and a scope: "
        + "task (that scheduled task), producer (that subagent, or all session timers) or topic (1-3 keywords that must all appear). "
        + "The task keeps running; only its notifications are dropped. Only while answering the owner's own message.";

    /// <inheritdoc />
    public string ParametersSchema => """
        {"type":"object","properties":{
          "deliveryRef":{"type":"string","description":"The delivery the owner means (ev_…, op_…, ob_… or nq_…). Required for scope task or producer."},
          "scope":{"type":"string","enum":["task","producer","topic"]},
          "keywords":{"type":"array","items":{"type":"string"},"maxItems":3,"description":"Scope topic: 1-3 single words that must all appear in a message."},
          "duration":{"type":"string","enum":["today","week","forever"]}
        },"required":["scope"]}
        """;

    /// <summary>True only for a directed owner message handled by the main agent.</summary>
    internal static bool IsOwnerTurn(ToolExecutionContext context) =>
        RunScope.Current is { AuthorKind: AuthorKinds.Main } && context.Reply.Directed;

    /// <summary>The owner's request row, when known.</summary>
    internal static long? SourceRow(ToolExecutionContext context) =>
        context.Reply.UserMessageRowId > 0 ? context.Reply.UserMessageRowId : RunScope.Current?.UserMessageRowId;

    /// <inheritdoc />
    public async Task<AgentToolResult> ExecuteAsync(string argumentsJson, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!IsOwnerTurn(context))
        {
            return AgentToolResult.Fail("notify_mute only works while answering the owner's own message.");
        }

        string? scope;
        string? reference;
        string? duration;
        var keywords = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            var root = document.RootElement;
            scope = Text(root, "scope");
            reference = Text(root, "deliveryRef");
            duration = Text(root, "duration");
            if (root.TryGetProperty("keywords", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                keywords.AddRange(array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
            }
        }
        catch (JsonException ex)
        {
            return AgentToolResult.Fail($"Invalid JSON arguments: {ex.Message}");
        }

        if (!MuteDurations.IsValid(duration))
        {
            return AgentToolResult.Fail("duration must be today, week or forever.");
        }

        MuteRequest request;
        if (scope == MuteKeyTypes.Topic)
        {
            if (MuteMatcher.NormalizeKeywords(keywords, out var error) is not { } words)
            {
                return AgentToolResult.Fail(error!);
            }

            request = new MuteRequest(MuteKeyTypes.Topic, MuteMatcher.TopicValue(words), null, MuteCreators.Chat, SourceRow(context), duration);
        }
        else if (scope is MuteKeyTypes.Task or MuteKeyTypes.Producer)
        {
            if (string.IsNullOrWhiteSpace(reference))
            {
                return AgentToolResult.Fail("deliveryRef is required for scope task or producer.");
            }

            var producer = await this.resolver.ResolveAsync(reference, cancellationToken).ConfigureAwait(false);
            if (producer is null)
            {
                return AgentToolResult.Fail($"Unknown delivery reference '{reference}'.");
            }

            if (scope == MuteKeyTypes.Task)
            {
                if (producer.TaskId is null)
                {
                    return AgentToolResult.Fail("That delivery did not come from a scheduled task; use scope producer or topic.");
                }

                request = new MuteRequest(MuteKeyTypes.Task, producer.TaskId, this.taskDescription(producer.TaskId) ?? producer.Label, MuteCreators.Chat, SourceRow(context), duration);
            }
            else
            {
                if (producer.TaskId is not null)
                {
                    return AgentToolResult.Fail("That delivery came from a scheduled task; use scope task.");
                }

                if (producer.Key == NotifyProducer.MainKey || !producer.Key.StartsWith(ProducerPrefix, StringComparison.Ordinal))
                {
                    return AgentToolResult.Fail("That message came from you (or a digest), not from a subagent or timer; mute a topic or the queued item (nq_…) instead.");
                }

                request = new MuteRequest(MuteKeyTypes.Producer, producer.Key[ProducerPrefix.Length..], producer.Label, MuteCreators.Chat, SourceRow(context), duration);
            }
        }
        else
        {
            return AgentToolResult.Fail("scope must be task, producer or topic.");
        }

        MuteRule rule;
        try
        {
            rule = await this.mutes.AddAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            return AgentToolResult.Fail(ex.Message);
        }

        return AgentToolResult.Ok(this.Describe(rule));
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private string Describe(MuteRule rule)
    {
        var until = rule.ExpiresAt is { } expires
            ? " until " + TimeZoneInfo.ConvertTime(expires, this.zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : string.Empty;
        return rule.KeyType switch
        {
            MuteKeyTypes.Task => $"Muted task \"{rule.Label ?? rule.KeyValue}\" ({rule.Id}){until}. The task still runs; delete it with schedule_task if it only sends this.",
            MuteKeyTypes.Topic => $"Muted notifications about \"{rule.KeyValue}\" ({rule.Id}){until}.",
            _ => $"Muted notifications from {rule.Label ?? rule.KeyValue} ({rule.Id}){until}.",
        };
    }
}
```

`NotifyUnmuteTool.cs`:
```csharp
using System.Text.Json;
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tools.BuiltIn;

/// <summary><c>notify_unmute</c>: removes a mute rule. Same authority as <see cref="NotifyMuteTool"/>.</summary>
internal sealed class NotifyUnmuteTool : IAgentTool
{
    private readonly NotifyMuteService mutes;

    public NotifyUnmuteTool(NotifyMuteService mutes)
    {
        this.mutes = mutes;
    }

    /// <inheritdoc />
    public string Name => "notify_unmute";

    /// <inheritdoc />
    public string Description => "Remove a notification mute rule (mr_… id from notify_mutes_list) when the owner wants those notifications again.";

    /// <inheritdoc />
    public string ParametersSchema => """{"type":"object","properties":{"ruleId":{"type":"string"}},"required":["ruleId"]}""";

    /// <inheritdoc />
    public async Task<AgentToolResult> ExecuteAsync(string argumentsJson, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!NotifyMuteTool.IsOwnerTurn(context))
        {
            return AgentToolResult.Fail("notify_unmute only works while answering the owner's own message.");
        }

        string? ruleId;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            ruleId = document.RootElement.TryGetProperty("ruleId", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException ex)
        {
            return AgentToolResult.Fail($"Invalid JSON arguments: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(ruleId))
        {
            return AgentToolResult.Fail("ruleId is required.");
        }

        return await this.mutes.RemoveAsync(ruleId.Trim(), MuteCreators.Chat, cancellationToken).ConfigureAwait(false)
            ? AgentToolResult.Ok($"Removed mute rule {ruleId.Trim()}.")
            : AgentToolResult.Fail($"No mute rule {ruleId.Trim()}.");
    }
}
```

`NotifyMutesListTool.cs`:
```csharp
using System.Globalization;
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Tools.BuiltIn;

/// <summary><c>notify_mutes_list</c>: the owner's mute rules (ids, labels, expiry, hit counts — never message text).</summary>
internal sealed class NotifyMutesListTool : IAgentTool
{
    private readonly NotifyMuteService mutes;
    private readonly TimeZoneInfo zone;

    public NotifyMutesListTool(NotifyMuteService mutes, TimeZoneInfo zone)
    {
        this.mutes = mutes;
        this.zone = zone;
    }

    /// <inheritdoc />
    public string Name => "notify_mutes_list";

    /// <inheritdoc />
    public string Description => "List the owner's notification mute rules (id, scope, label, expiry, hits).";

    /// <inheritdoc />
    public string ParametersSchema => """{"type":"object","properties":{}}""";

    /// <inheritdoc />
    public async Task<AgentToolResult> ExecuteAsync(string argumentsJson, ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var rules = await this.mutes.ListAsync(cancellationToken).ConfigureAwait(false);
        if (rules.Count == 0)
        {
            return AgentToolResult.Ok("No mute rules.");
        }

        return AgentToolResult.Ok(string.Join('\n', rules.Select(rule =>
        {
            var expiry = rule.ExpiresAt is { } expires
                ? "until " + TimeZoneInfo.ConvertTime(expires, this.zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : "forever";
            return string.Create(CultureInfo.InvariantCulture, $"{rule.Id} · {rule.KeyType} \"{rule.Label ?? rule.KeyValue}\" · {expiry} · {rule.HitCount} hit(s)");
        })));
    }
}
```

`ToolPayloadPolicy.cs` — append to the `metadataOnly` set (after `"forget_voice_enrollment",`):
`"notify_mute", "notify_unmute", "notify_mutes_list",`.

`SubagentRunner.cs` `s_excludedTools` — add after `"no_reply",`:
```csharp
            "notify_mute",     // owner preferences are set by the owner, never by a worker
            "notify_unmute",
```

`PromptAssembler.cs`:
- field `private readonly Func<bool>? notifyNote;`; ctor: append `, Func<bool>? notifyNote = null` after
  `Func<bool>? replyRuleNote = null` and assign `this.notifyNote = notifyNote;`;
- after the `replyRuleNote` block in `BuildPromptAsync` add:
```csharp
        if (this.notifyNote?.Invoke() == true)
        {
            systemPrompt += Outbound.Governance.NotifyMessages.SystemPromptNote;
        }
```

`AgentRuntime.cs` — in the `new PromptAssembler(` call (L275) change the last argument line to
`replyRuleNote: () => this.replyRuleOptions?.CurrentValue.Enabled == true,` and add
`notifyNote: () => this.notificationsGoverned?.Invoke() == true);`.

`Program.cs` — next to `builder.Services.AddSingleton<IAgentTool>(new NoReplyTool());` add:
```csharp
builder.Services.AddSingleton<IAgentTool>(sp => new Cortex.Contained.Agent.Host.Tools.BuiltIn.NotifyMuteTool(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMuteService>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyRefResolver>(),
    taskId => sp.GetRequiredService<SchedulerService>().GetTask(taskId)?.Description,
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone));
builder.Services.AddSingleton<IAgentTool>(sp => new Cortex.Contained.Agent.Host.Tools.BuiltIn.NotifyUnmuteTool(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMuteService>()));
builder.Services.AddSingleton<IAgentTool>(sp => new Cortex.Contained.Agent.Host.Tools.BuiltIn.NotifyMutesListTool(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMuteService>(),
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone));
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyMuteToolTests|FullyQualifiedName~CurrentTimeStampPromptTests|FullyQualifiedName~ToolPayloadPolicyTests|FullyQualifiedName~SubagentRunner"`
Expected: PASS (the policy test classifies the three new tools).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyMuteToolTests.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/CurrentTimeStampPromptTests.cs
git commit -m "feat(notify): notify_mute, notify_unmute and notify_mutes_list tools" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C6: Status reader, hub DTOs and the control facade

**Files:**
- Create: `src/Cortex.Contained.Contracts/Hub/NotifyTypes.cs`
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyStatusReader.cs`
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyControlService.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Agent/OwnerClock.cs` (`ZoneLabel`)
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyControlServiceTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Events;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Tests.Outbound;
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

public sealed class NotifyControlServiceTests : IAsyncDisposable
{
    private readonly OutboxHarness h = new();
    private readonly string dir = Path.Combine(Path.GetTempPath(), "notify-control-" + Guid.NewGuid().ToString("N"));
    private readonly NotifyOptions options = new();
    private readonly NotifySettingsProvider provider;
    private readonly NotifyReleaser releaser;
    private readonly NotifyControlService control;

    public NotifyControlServiceTests()
    {
        var settingsStore = new NotifySettingsStore(Path.Combine(this.dir, "notify-settings.json"), NullLogger<NotifySettingsStore>.Instance);
        this.provider = new NotifySettingsProvider(() => this.options, () => settingsStore.Current, NullLogger<NotifySettingsProvider>.Instance);
        this.releaser = new NotifyReleaser(this.h.Store, this.h.Store, this.h.Outbox, () => this.provider.Current, this.h.Time, NotifyTestKit.Paris, NullLogger<NotifyReleaser>.Instance);
        this.control = new NotifyControlService(
            settingsStore,
            () => this.options,
            () => this.provider.Current,
            new NotifyStatusReader(this.h.Store, this.h.Store, () => this.provider.Current, this.h.Time, NotifyTestKit.Paris),
            new NotifyMuteService(this.h.Store, this.h.Time, NotifyTestKit.Paris, NullLogger<NotifyMuteService>.Instance),
            this.releaser,
            this.h.Time,
            "Europe/Paris");
    }

    public async ValueTask DisposeAsync()
    {
        this.releaser.Dispose();
        await this.h.DisposeAsync();
        try { Directory.Delete(this.dir, recursive: true); } catch (IOException) { }
    }

    private async Task QueueAsync(string key)
    {
        var governed = new GovernedOutbox(this.h.Outbox, this.h.Store, this.h.Store, () => this.provider.Current, () => true, this.h.Time, NotifyTestKit.Paris, _ => false, NullLogger<GovernedOutbox>.Instance, mutes: this.h.Store);
        using var run = RunScope.Begin(new RunProvenance("run_" + key, AuthorKinds.ScheduledTask, "t1", "discord-dm", "weather"));
        await governed.SendAsync(OutboxHarness.Proactive(key, "Rain"), CancellationToken.None);
    }

    [Fact]
    public void GetSettings_EffectiveValuesAndZone()
    {
        var settings = this.control.GetSettings();

        Assert.Equal("08:00", settings.ActiveStart);
        Assert.Equal("22:00", settings.ActiveEnd);
        Assert.Equal(string.Empty, settings.DefaultChannel);
        Assert.Equal("Europe/Paris", settings.TimeZone);
    }

    [Fact]
    public void Update_Valid_AppliedAndEffective()
    {
        var result = this.control.Update(new NotifySettingsPatchDto { DailyBudget = 20, DefaultChannel = "discord-dm" });

        Assert.True(result.Applied);
        Assert.Equal(20, result.Settings.DailyBudget);
        Assert.Equal("discord-dm", result.Settings.DefaultChannel);
    }

    [Fact]
    public void Update_Invalid_ErrorsAndUnchanged()
    {
        var result = this.control.Update(new NotifySettingsPatchDto { HourlyBudget = 50 });

        Assert.False(result.Applied);
        Assert.Contains("hourlyBudget must not exceed dailyBudget.", result.Errors);
        Assert.Equal(4, result.Settings.HourlyBudget);
    }

    [Fact]
    public async Task GetStatus_CountsQueueMutesAndQuietHours()
    {
        this.h.Time.SetUtcNow(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1");
        await this.control.AddMuteAsync(new MuteRuleCreateDto { KeyType = "topic", KeyValue = "wind" }, CancellationToken.None);

        var status = await this.control.GetStatusAsync(CancellationToken.None);

        Assert.True(status.QuietNow);
        Assert.Equal(1, status.Queued);
        Assert.Equal(NotifyTestKit.Winter(8, 0, day: 30), status.NextDigestAt);
        Assert.Equal(1, status.ActiveMutes);
        Assert.Equal("Europe/Paris", status.TimeZone);
    }

    [Fact]
    public async Task AddMute_InvalidScope_Throws()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => this.control.AddMuteAsync(new MuteRuleCreateDto { KeyType = "channel", KeyValue = "x" }, CancellationToken.None));
    }

    [Fact]
    public async Task ListAndRemoveMutes()
    {
        var added = await this.control.AddMuteAsync(new MuteRuleCreateDto { KeyType = "topic", KeyValue = "rain", Duration = "week" }, CancellationToken.None);

        var listed = Assert.Single(await this.control.ListMutesAsync(CancellationToken.None));
        Assert.Equal(added.Id, listed.Id);
        Assert.True(listed.Active);
        Assert.NotNull(listed.ExpiresAt);
        Assert.True(await this.control.RemoveMuteAsync(added.Id, CancellationToken.None));
        Assert.Empty(await this.control.ListMutesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Release_SendsTheQueueNow()
    {
        this.h.Time.SetUtcNow(NotifyTestKit.Winter(23));
        await this.QueueAsync("k1");

        var result = await this.control.ReleaseAsync(CancellationToken.None);

        Assert.Equal(1, result.Digested);
        Assert.NotNull(result.DigestOutboxId);
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyControlServiceTests"`
Expected: build error.

- [ ] **Step 3: Implement**

`src/Cortex.Contained.Contracts/Hub/NotifyTypes.cs`:
```csharp
namespace Cortex.Contained.Contracts.Hub;

/// <summary>Effective proactivity-governance settings of one agent (the Bridge "Notifications" card).</summary>
public sealed record NotifySettingsDto
{
    /// <summary>Governance on.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Start of the active window, <c>HH:mm</c> (owner zone).</summary>
    public string ActiveStart { get; init; } = "08:00";

    /// <summary>End of the active window, <c>HH:mm</c>.</summary>
    public string ActiveEnd { get; init; } = "22:00";

    /// <summary>Governed sends + digests per owner-local day.</summary>
    public int DailyBudget { get; init; } = 12;

    /// <summary>Governed sends + digests per rolling hour.</summary>
    public int HourlyBudget { get; init; } = 4;

    /// <summary>Urgent sends per owner-local day.</summary>
    public int UrgentPerDay { get; init; } = 6;

    /// <summary>Digest channel; empty = channel of the most recent owner message.</summary>
    public string DefaultChannel { get; init; } = string.Empty;

    /// <summary>Owner zone used for every window (read-only, from <c>History:TimeZone</c>).</summary>
    public string TimeZone { get; init; } = string.Empty;
}

/// <summary>A settings change; null members are unchanged, <see cref="ResetToDefaults"/> drops every override first.</summary>
public sealed record NotifySettingsPatchDto
{
    /// <summary>Drop every persisted override before applying the other members.</summary>
    public bool ResetToDefaults { get; init; }

    /// <summary>Governance on/off.</summary>
    public bool? Enabled { get; init; }

    /// <summary><c>HH:mm</c>.</summary>
    public string? ActiveStart { get; init; }

    /// <summary><c>HH:mm</c>.</summary>
    public string? ActiveEnd { get; init; }

    /// <summary>1–100.</summary>
    public int? DailyBudget { get; init; }

    /// <summary>1–100, at most the daily budget.</summary>
    public int? HourlyBudget { get; init; }

    /// <summary>0–100.</summary>
    public int? UrgentPerDay { get; init; }

    /// <summary>Channel id; empty string = most recent conversation.</summary>
    public string? DefaultChannel { get; init; }
}

/// <summary>Outcome of <c>SetNotifySettings</c>.</summary>
public sealed record NotifySettingsUpdateResultDto
{
    /// <summary>False when validation failed; nothing was persisted.</summary>
    public bool Applied { get; init; }

    /// <summary>Validation errors.</summary>
    public IReadOnlyList<string> Errors { get; init; } = [];

    /// <summary>The effective settings after the call.</summary>
    public required NotifySettingsDto Settings { get; init; }
}

/// <summary>Governance status (counts only).</summary>
public sealed record NotifyStatusDto
{
    /// <summary>Governance on.</summary>
    public bool Enabled { get; init; }

    /// <summary>Outside active hours now.</summary>
    public bool QuietNow { get; init; }

    /// <summary><c>HH:mm</c>.</summary>
    public string ActiveStart { get; init; } = string.Empty;

    /// <summary><c>HH:mm</c>.</summary>
    public string ActiveEnd { get; init; } = string.Empty;

    /// <summary>Queued items.</summary>
    public int Queued { get; init; }

    /// <summary>Next digest time, when anything is queued.</summary>
    public DateTimeOffset? NextDigestAt { get; init; }

    /// <summary>Budget used today.</summary>
    public int SentToday { get; init; }

    /// <summary>Daily budget.</summary>
    public int DailyBudget { get; init; }

    /// <summary>Budget used in the last hour.</summary>
    public int SentLastHour { get; init; }

    /// <summary>Hourly budget.</summary>
    public int HourlyBudget { get; init; }

    /// <summary>Urgent sends today.</summary>
    public int UrgentToday { get; init; }

    /// <summary>Urgent quota.</summary>
    public int UrgentPerDay { get; init; }

    /// <summary>Active mute rules.</summary>
    public int ActiveMutes { get; init; }

    /// <summary>Owner zone.</summary>
    public string TimeZone { get; init; } = string.Empty;
}

/// <summary>One mute rule (no message text).</summary>
public sealed record MuteRuleDto
{
    /// <summary><c>mr_…</c>.</summary>
    public required string Id { get; init; }

    /// <summary><c>task</c>, <c>producer</c> or <c>topic</c>.</summary>
    public required string KeyType { get; init; }

    /// <summary>Task id, producer or keywords.</summary>
    public required string KeyValue { get; init; }

    /// <summary>Task description / producer label.</summary>
    public string? Label { get; init; }

    /// <summary><c>chat</c> or <c>bridge</c>.</summary>
    public required string CreatedBy { get; init; }

    /// <summary>Creation time.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Expiry; null = forever.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Suppressed sends.</summary>
    public int HitCount { get; init; }

    /// <summary>Last suppression.</summary>
    public DateTimeOffset? LastHitAt { get; init; }

    /// <summary>Not expired.</summary>
    public bool Active { get; init; }
}

/// <summary>Body of <c>AddMuteRule</c>.</summary>
public sealed record MuteRuleCreateDto
{
    /// <summary><c>task</c>, <c>producer</c> or <c>topic</c>.</summary>
    public string? KeyType { get; init; }

    /// <summary>Task id, producer (<c>timer</c>, <c>subagent:{id}</c>) or 1–3 keywords.</summary>
    public string? KeyValue { get; init; }

    /// <summary><c>today</c>, <c>week</c> or <c>forever</c> (default).</summary>
    public string? Duration { get; init; }
}

/// <summary>Outcome of <c>ReleaseNotifyQueue</c>.</summary>
public sealed record NotifyReleaseResultDto
{
    /// <summary>Items delivered in the digest.</summary>
    public int Digested { get; init; }

    /// <summary>Items dropped as expired.</summary>
    public int Expired { get; init; }

    /// <summary>The digest's outbox row.</summary>
    public string? DigestOutboxId { get; init; }
}
```

`OwnerClock.cs` — after `Zone` add:
```csharp
    /// <summary>The zone as the owner reads it (IANA id when known), e.g. <c>Europe/Paris</c>.</summary>
    public string ZoneLabel => this.ZoneName();
```

`NotifyStatusReader.cs`:
```csharp
namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>A governance status snapshot (counts only).</summary>
/// <param name="Enabled">Governance on.</param>
/// <param name="QuietNow">Outside active hours now (false when off).</param>
/// <param name="ActiveStart">Window start.</param>
/// <param name="ActiveEnd">Window end.</param>
/// <param name="Queued">Queued items.</param>
/// <param name="NextReleaseAt">Next digest time.</param>
/// <param name="SentToday">Budget used today.</param>
/// <param name="DailyBudget">Daily budget.</param>
/// <param name="SentLastHour">Budget used in the last hour.</param>
/// <param name="HourlyBudget">Hourly budget.</param>
/// <param name="UrgentToday">Urgent sends today.</param>
/// <param name="UrgentPerDay">Urgent quota.</param>
/// <param name="ActiveMutes">Active mute rules.</param>
public sealed record NotifyStatus(bool Enabled, bool QuietNow, TimeOnly ActiveStart, TimeOnly ActiveEnd, int Queued, DateTimeOffset? NextReleaseAt, int SentToday, int DailyBudget, int SentLastHour, int HourlyBudget, int UrgentToday, int UrgentPerDay, int ActiveMutes);

/// <summary>Reads the governance status (state tail, Bridge card).</summary>
public interface INotifyStatusSource
{
    /// <summary>The status now.</summary>
    Task<NotifyStatus> GetAsync(CancellationToken cancellationToken);
}

/// <summary>Builds <see cref="NotifyStatus"/> from the queue, the budget rows and the mute rules.</summary>
public sealed class NotifyStatusReader : INotifyStatusSource
{
    private readonly INotifyQueueStore queue;
    private readonly IMuteRuleStore mutes;
    private readonly Func<NotifySettings> settings;
    private readonly TimeProvider time;
    private readonly TimeZoneInfo zone;

    /// <summary>Creates the reader.</summary>
    public NotifyStatusReader(INotifyQueueStore queue, IMuteRuleStore mutes, Func<NotifySettings> settings, TimeProvider time, TimeZoneInfo zone)
    {
        this.queue = queue;
        this.mutes = mutes;
        this.settings = settings;
        this.time = time;
        this.zone = zone;
    }

    /// <inheritdoc />
    public async Task<NotifyStatus> GetAsync(CancellationToken cancellationToken)
    {
        var now = this.time.GetUtcNow();
        var current = this.settings();
        var counts = await this.queue.CountNotifyBudgetAsync(ActiveHours.DayStart(now, this.zone), now.AddHours(-1), cancellationToken).ConfigureAwait(false);
        var queued = await this.queue.CountQueuedNotificationsAsync(cancellationToken).ConfigureAwait(false);
        var next = await this.queue.GetNextReleaseAtAsync(cancellationToken).ConfigureAwait(false);
        var activeMutes = await this.mutes.ListActiveMuteRulesAsync(now, cancellationToken).ConfigureAwait(false);
        var quiet = current.Enabled && !ActiveHours.IsActive(now, this.zone, current.ActiveStart, current.ActiveEnd);
        return new NotifyStatus(
            current.Enabled, quiet, current.ActiveStart, current.ActiveEnd, queued, next,
            counts.SentToday, current.DailyBudget, counts.SentLastHour, current.HourlyBudget, counts.UrgentToday, current.UrgentPerDay, activeMutes.Count);
    }
}
```

`NotifyControlService.cs`:
```csharp
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Agent-side facade behind the <c>INotifyHub</c> methods; keeps <c>AgentHub</c> thin and maps to DTOs.</summary>
public sealed class NotifyControlService
{
    private readonly NotifySettingsStore store;
    private readonly Func<NotifyOptions> options;
    private readonly Func<NotifySettings> settings;
    private readonly INotifyStatusSource status;
    private readonly NotifyMuteService mutes;
    private readonly NotifyReleaser releaser;
    private readonly TimeProvider time;
    private readonly string zoneLabel;

    /// <summary>Creates the facade.</summary>
    public NotifyControlService(NotifySettingsStore store, Func<NotifyOptions> options, Func<NotifySettings> settings, INotifyStatusSource status, NotifyMuteService mutes, NotifyReleaser releaser, TimeProvider time, string zoneLabel)
    {
        this.store = store;
        this.options = options;
        this.settings = settings;
        this.status = status;
        this.mutes = mutes;
        this.releaser = releaser;
        this.time = time;
        this.zoneLabel = zoneLabel;
    }

    /// <summary>The effective settings.</summary>
    public NotifySettingsDto GetSettings()
    {
        var current = this.settings();
        return new NotifySettingsDto
        {
            Enabled = current.Enabled,
            ActiveStart = NotifySettings.Format(current.ActiveStart),
            ActiveEnd = NotifySettings.Format(current.ActiveEnd),
            DailyBudget = current.DailyBudget,
            HourlyBudget = current.HourlyBudget,
            UrgentPerDay = current.UrgentPerDay,
            DefaultChannel = current.DefaultChannel ?? string.Empty,
            TimeZone = this.zoneLabel,
        };
    }

    /// <summary>Validates, persists and applies a settings change.</summary>
    public NotifySettingsUpdateResultDto Update(NotifySettingsPatchDto patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var result = this.store.Apply(
            new NotifyOverrides
            {
                Enabled = patch.Enabled,
                ActiveStart = patch.ActiveStart?.Trim(),
                ActiveEnd = patch.ActiveEnd?.Trim(),
                DailyBudget = patch.DailyBudget,
                HourlyBudget = patch.HourlyBudget,
                UrgentPerDay = patch.UrgentPerDay,
                DefaultChannel = patch.DefaultChannel?.Trim(),
            },
            patch.ResetToDefaults,
            this.options());
        return new NotifySettingsUpdateResultDto { Applied = result.Applied, Errors = result.Errors, Settings = this.GetSettings() };
    }

    /// <summary>The status.</summary>
    public async Task<NotifyStatusDto> GetStatusAsync(CancellationToken cancellationToken)
    {
        var current = await this.status.GetAsync(cancellationToken).ConfigureAwait(false);
        return new NotifyStatusDto
        {
            Enabled = current.Enabled,
            QuietNow = current.QuietNow,
            ActiveStart = NotifySettings.Format(current.ActiveStart),
            ActiveEnd = NotifySettings.Format(current.ActiveEnd),
            Queued = current.Queued,
            NextDigestAt = current.NextReleaseAt,
            SentToday = current.SentToday,
            DailyBudget = current.DailyBudget,
            SentLastHour = current.SentLastHour,
            HourlyBudget = current.HourlyBudget,
            UrgentToday = current.UrgentToday,
            UrgentPerDay = current.UrgentPerDay,
            ActiveMutes = current.ActiveMutes,
            TimeZone = this.zoneLabel,
        };
    }

    /// <summary>Every rule not removed.</summary>
    public async Task<IReadOnlyList<MuteRuleDto>> ListMutesAsync(CancellationToken cancellationToken)
    {
        var rules = await this.mutes.ListAsync(cancellationToken).ConfigureAwait(false);
        var now = this.time.GetUtcNow();
        return rules.Select(rule => ToDto(rule, now)).ToList();
    }

    /// <summary>Adds a rule from the Bridge.</summary>
    /// <exception cref="ArgumentException">Invalid input.</exception>
    public async Task<MuteRuleDto> AddMuteAsync(MuteRuleCreateDto request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var rule = await this.mutes.AddAsync(
            new MuteRequest(request.KeyType ?? string.Empty, request.KeyValue ?? string.Empty, null, MuteCreators.Bridge, null, request.Duration),
            cancellationToken).ConfigureAwait(false);
        return ToDto(rule, this.time.GetUtcNow());
    }

    /// <summary>Removes a rule from the Bridge.</summary>
    public Task<bool> RemoveMuteAsync(string ruleId, CancellationToken cancellationToken) =>
        this.mutes.RemoveAsync(ruleId, MuteCreators.Bridge, cancellationToken);

    /// <summary>"Send digest now".</summary>
    public async Task<NotifyReleaseResultDto> ReleaseAsync(CancellationToken cancellationToken)
    {
        var result = await this.releaser.ReleaseAsync(force: true, cancellationToken).ConfigureAwait(false);
        return new NotifyReleaseResultDto { Digested = result.Digested, Expired = result.Expired, DigestOutboxId = result.DigestOutboxId };
    }

    private static MuteRuleDto ToDto(MuteRule rule, DateTimeOffset now) => new()
    {
        Id = rule.Id,
        KeyType = rule.KeyType,
        KeyValue = rule.KeyValue,
        Label = rule.Label,
        CreatedBy = rule.CreatedBy,
        CreatedAt = rule.CreatedAt,
        ExpiresAt = rule.ExpiresAt,
        HitCount = rule.HitCount,
        LastHitAt = rule.LastHitAt,
        Active = rule.IsActive(now),
    };
}
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotifyControlServiceTests"`
Expected: PASS (7 tests).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Contracts/Hub/NotifyTypes.cs src/Cortex.Contained.Agent.Host/Outbound/Governance src/Cortex.Contained.Agent.Host/Agent/OwnerClock.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/NotifyControlServiceTests.cs
git commit -m "feat(notify): status reader, hub DTOs and control facade" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C7: Hub contract and agent hub methods

**Files:**
- Create: `src/Cortex.Contained.Contracts/Hub/INotifyHub.cs`
- Modify: `src/Cortex.Contained.Contracts/Hub/IAgentHub.cs`
- Create: `src/Cortex.Contained.Agent.Host/Hubs/AgentHub.Notify.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Hubs/AgentHub.cs` (field + ctor)
- Modify: `src/Cortex.Contained.Agent.Host/Program.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/AgentHubNotifyTests.cs`

- [ ] **Step 1: Write the failing test**
```csharp
using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR;

namespace Cortex.Contained.Agent.Host.Tests.Outbound.Governance;

/// <summary>The hub's <see cref="INotifyHub"/> adapter: a missing service or bad input becomes a <see cref="HubException"/>.</summary>
public sealed class AgentHubNotifyTests
{
    private readonly AgentHub hub;

    public AgentHubNotifyTests()
    {
        this.hub = (AgentHub)RuntimeHelpers.GetUninitializedObject(typeof(AgentHub));
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionAborted.Returns(CancellationToken.None);
        this.hub.Context = context;
    }

    [Fact]
    public async Task GetNotifySettings_ServiceMissing_ThrowsHubException()
    {
        await Assert.ThrowsAsync<HubException>(() => this.hub.GetNotifySettings());
    }

    [Fact]
    public async Task ReleaseNotifyQueue_ServiceMissing_ThrowsHubException()
    {
        await Assert.ThrowsAsync<HubException>(() => this.hub.ReleaseNotifyQueue());
    }

    [Fact]
    public async Task RemoveMuteRule_EmptyId_ThrowsHubException()
    {
        await Assert.ThrowsAsync<HubException>(() => this.hub.RemoveMuteRule(" "));
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~AgentHubNotifyTests"`
Expected: build error.

- [ ] **Step 3: Implement**

`INotifyHub.cs`:
```csharp
namespace Cortex.Contained.Contracts.Hub;

/// <summary>
/// Proactivity governance exposed by the agent (the Bridge "Notifications" card on the tenant Settings page). Part of
/// the composed <see cref="IAgentHub"/> surface.
/// </summary>
public interface INotifyHub
{
    /// <summary>The effective governance settings and the owner zone.</summary>
    Task<NotifySettingsDto> GetNotifySettings();

    /// <summary>Validates, persists (agent state volume) and applies a settings change.</summary>
    Task<NotifySettingsUpdateResultDto> SetNotifySettings(NotifySettingsPatchDto patch);

    /// <summary>Queue, budget, urgent and mute counts.</summary>
    Task<NotifyStatusDto> GetNotifyStatus();

    /// <summary>Every mute rule not removed (expired ones included).</summary>
    Task<IReadOnlyList<MuteRuleDto>> ListMuteRules();

    /// <summary>Adds (or renews) a mute rule; invalid input is a hub error.</summary>
    Task<MuteRuleDto> AddMuteRule(MuteRuleCreateDto request);

    /// <summary>Removes a mute rule; false when it does not exist.</summary>
    Task<bool> RemoveMuteRule(string ruleId);

    /// <summary>Sends every queued item now as one digest.</summary>
    Task<NotifyReleaseResultDto> ReleaseNotifyQueue();
}
```

`IAgentHub.cs` — add `<see cref="INotifyHub"/>` to the remarks list and `, INotifyHub` to the base list (after
`IDeliveryHub`).

`AgentHub.cs`:
- field after `deliveryReportSink`: `private readonly Outbound.Governance.NotifyControlService? notify;`
- ctor: after `Outbound.IDeliveryReportSink? deliveryReportSink = null` add `, Outbound.Governance.NotifyControlService? notify = null`
  and as the first body line `this.notify = notify;`.

`AgentHub.Notify.cs`:
```csharp
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR;

namespace Cortex.Contained.Agent.Host.Hubs;

/// <summary><see cref="INotifyHub"/>: the Bridge "Notifications" card (settings, status, mutes, send digest now).</summary>
public sealed partial class AgentHub
{
    /// <inheritdoc />
    public Task<NotifySettingsDto> GetNotifySettings() => Task.FromResult(this.NotifyControl.GetSettings());

    /// <inheritdoc />
    public Task<NotifySettingsUpdateResultDto> SetNotifySettings(NotifySettingsPatchDto patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        return Task.FromResult(this.NotifyControl.Update(patch));
    }

    /// <inheritdoc />
    public Task<NotifyStatusDto> GetNotifyStatus() => this.NotifyControl.GetStatusAsync(Context.ConnectionAborted);

    /// <inheritdoc />
    public Task<IReadOnlyList<MuteRuleDto>> ListMuteRules() => this.NotifyControl.ListMutesAsync(Context.ConnectionAborted);

    /// <inheritdoc />
    public async Task<MuteRuleDto> AddMuteRule(MuteRuleCreateDto request)
    {
        try
        {
            return await this.NotifyControl.AddMuteAsync(request, Context.ConnectionAborted).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            throw new HubException(ex.Message);
        }
    }

    /// <inheritdoc />
    public Task<bool> RemoveMuteRule(string ruleId)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
        {
            throw new HubException("ruleId is required.");
        }

        return this.NotifyControl.RemoveMuteAsync(ruleId.Trim(), Context.ConnectionAborted);
    }

    /// <inheritdoc />
    public Task<NotifyReleaseResultDto> ReleaseNotifyQueue() => this.NotifyControl.ReleaseAsync(Context.ConnectionAborted);

    private Outbound.Governance.NotifyControlService NotifyControl =>
        this.notify ?? throw new HubException("Notification settings are not available on this agent.");
}
```

`Program.cs` — after the `NotifyRefResolver` registration add:
```csharp
builder.Services.AddSingleton(sp =>
{
    var notifySettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>();
    return new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyStatusReader(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.INotifyQueueStore>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.IMuteRuleStore>(),
        () => notifySettings.Current,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().Zone);
});
builder.Services.AddSingleton(sp =>
{
    var notifyOptions = sp.GetRequiredService<IOptionsMonitor<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyOptions>>();
    var notifySettings = sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsProvider>();
    return new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyControlService(
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifySettingsStore>(),
        () => notifyOptions.CurrentValue,
        () => notifySettings.Current,
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyStatusReader>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMuteService>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyReleaser>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<Cortex.Contained.Agent.Host.Agent.OwnerClock>().ZoneLabel);
});
```
(`AgentHub` is activated by SignalR from DI; the optional `notify` parameter is filled because the service is
registered — same as `recall`.)

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~AgentHubNotifyTests|FullyQualifiedName~AgentHubRecallTests"` and `dotnet build cortex-contained.sln`
Expected: PASS; build succeeded (the Bridge compiles: it only consumes `IAgentHub` method names).

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Contracts/Hub src/Cortex.Contained.Agent.Host/Hubs src/Cortex.Contained.Agent.Host/Program.cs tests/Cortex.Contained.Agent.Host.Tests/Outbound/Governance/AgentHubNotifyTests.cs
git commit -m "feat(notify): INotifyHub contract and agent hub methods" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C8: Bridge relay — hub client, agent-client seam, endpoints

**Files:**
- Create: `src/Cortex.Contained.Bridge/Hub/HubClient.Notify.cs`
- Create: `src/Cortex.Contained.Bridge/Notify/INotifyAgentClient.cs`
- Create: `src/Cortex.Contained.Bridge/Endpoints/NotifyEndpoints.cs`
- Modify: `src/Cortex.Contained.Bridge/Program.cs` (after `app.MapRecallEndpoints();`, L1219)
- Test: `tests/Cortex.Contained.Bridge.Tests/Notify/NotifyEndpointsTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using System.Text.Json;
using Cortex.Contained.Bridge.Endpoints;
using Cortex.Contained.Bridge.Notify;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using NSubstitute.ExceptionExtensions;

namespace Cortex.Contained.Bridge.Tests.Notify;

/// <summary>The Notifications card API: authorization, disconnected agents, validation and relaying.</summary>
public sealed class NotifyEndpointsTests
{
    private const string RuleId = "mr_0123456789abcdef0123456789abcdef";

    private readonly INotifyAgentClient agent = Substitute.For<INotifyAgentClient>();

    private static int StatusOf(IResult result) => Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode ?? 200;

    private static JsonElement BodyOf(IResult result)
    {
        var value = result.GetType().GetProperty("Value")!.GetValue(result);
        return JsonSerializer.SerializeToElement(value, value!.GetType(), JsonSerializerOptions.Web);
    }

    [Fact]
    public void AllNotifyRoutes_RequireAuthorization()
    {
        var builder = WebApplication.CreateBuilder();
        using var app = builder.Build();
        app.MapNotifyEndpoints();

        var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().ToList();

        Assert.Equal(7, endpoints.Count);
        Assert.All(endpoints, endpoint => Assert.NotNull(endpoint.Metadata.GetMetadata<IAuthorizeData>()));
        Assert.All(endpoints, endpoint => Assert.Contains("/notify", endpoint.RoutePattern.RawText, StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetSettings_AgentDisconnected_Returns503()
    {
        Assert.Equal(503, StatusOf(await NotifyEndpoints.GetSettingsAsync(null, CancellationToken.None)));
    }

    [Fact]
    public async Task UpdateSettings_NoBody_Returns400()
    {
        Assert.Equal(400, StatusOf(await NotifyEndpoints.UpdateSettingsAsync(this.agent, null, CancellationToken.None)));
    }

    [Fact]
    public async Task UpdateSettings_RejectedByAgent_Returns400WithErrors()
    {
        this.agent.UpdateSettingsAsync(Arg.Any<NotifySettingsPatchDto>(), Arg.Any<CancellationToken>())
            .Returns(new NotifySettingsUpdateResultDto { Applied = false, Errors = ["hourlyBudget must not exceed dailyBudget."], Settings = new NotifySettingsDto() });

        var result = await NotifyEndpoints.UpdateSettingsAsync(this.agent, new NotifySettingsPatchDto { HourlyBudget = 50 }, CancellationToken.None);

        Assert.Equal(400, StatusOf(result));
        Assert.Equal("hourlyBudget must not exceed dailyBudget.", BodyOf(result).GetProperty("errors")[0].GetString());
    }

    [Fact]
    public async Task UpdateSettings_Applied_Returns200()
    {
        this.agent.UpdateSettingsAsync(Arg.Any<NotifySettingsPatchDto>(), Arg.Any<CancellationToken>())
            .Returns(new NotifySettingsUpdateResultDto { Applied = true, Settings = new NotifySettingsDto { DailyBudget = 20 } });

        var result = await NotifyEndpoints.UpdateSettingsAsync(this.agent, new NotifySettingsPatchDto { DailyBudget = 20 }, CancellationToken.None);

        Assert.Equal(200, StatusOf(result));
    }

    [Theory]
    [InlineData(null, "rain", null)]
    [InlineData("channel", "x", null)]
    [InlineData("topic", " ", null)]
    [InlineData("topic", "rain", "month")]
    public async Task AddMute_InvalidBody_Returns400WithoutCallingTheAgent(string? keyType, string keyValue, string? duration)
    {
        var result = await NotifyEndpoints.AddMuteAsync(this.agent, new MuteRuleCreateDto { KeyType = keyType, KeyValue = keyValue, Duration = duration }, CancellationToken.None);

        Assert.Equal(400, StatusOf(result));
        await this.agent.DidNotReceive().AddMuteAsync(Arg.Any<MuteRuleCreateDto>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AddMute_Valid_Relayed()
    {
        this.agent.AddMuteAsync(Arg.Any<MuteRuleCreateDto>(), Arg.Any<CancellationToken>())
            .Returns(new MuteRuleDto { Id = RuleId, KeyType = "topic", KeyValue = "rain", CreatedBy = "bridge", Active = true });

        var result = await NotifyEndpoints.AddMuteAsync(this.agent, new MuteRuleCreateDto { KeyType = "topic", KeyValue = "rain" }, CancellationToken.None);

        Assert.Equal(200, StatusOf(result));
        Assert.Equal(RuleId, BodyOf(result).GetProperty("id").GetString());
    }

    [Fact]
    public async Task AddMute_AgentRejects_Returns400()
    {
        this.agent.AddMuteAsync(Arg.Any<MuteRuleCreateDto>(), Arg.Any<CancellationToken>()).ThrowsAsync(new HubException("keywords: at most 3 words."));

        var result = await NotifyEndpoints.AddMuteAsync(this.agent, new MuteRuleCreateDto { KeyType = "topic", KeyValue = "a b c d" }, CancellationToken.None);

        Assert.Equal(400, StatusOf(result));
    }

    [Theory]
    [InlineData("x")]
    [InlineData("mr_XYZ")]
    [InlineData("mr_0123456789ABCDEF0123456789ABCDEF")]
    public async Task RemoveMute_InvalidId_Returns400(string ruleId)
    {
        Assert.Equal(400, StatusOf(await NotifyEndpoints.RemoveMuteAsync(this.agent, ruleId, CancellationToken.None)));
    }

    [Fact]
    public async Task RemoveMute_UnknownOrKnown_404Or200()
    {
        this.agent.RemoveMuteAsync(RuleId, Arg.Any<CancellationToken>()).Returns(false, true);

        Assert.Equal(404, StatusOf(await NotifyEndpoints.RemoveMuteAsync(this.agent, RuleId, CancellationToken.None)));
        Assert.Equal(200, StatusOf(await NotifyEndpoints.RemoveMuteAsync(this.agent, RuleId, CancellationToken.None)));
    }

    [Fact]
    public async Task Release_Relayed()
    {
        this.agent.ReleaseAsync(Arg.Any<CancellationToken>()).Returns(new NotifyReleaseResultDto { Digested = 2, DigestOutboxId = "ob_1" });

        var result = await NotifyEndpoints.ReleaseAsync(this.agent, CancellationToken.None);

        Assert.Equal(200, StatusOf(result));
        Assert.Equal(2, BodyOf(result).GetProperty("digested").GetInt32());
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Bridge.Tests --filter "FullyQualifiedName~NotifyEndpointsTests"`
Expected: build error.

- [ ] **Step 3: Implement**

`HubClient.Notify.cs`:
```csharp
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.SignalR.Client;

namespace Cortex.Contained.Bridge.Hub;

/// <summary>Notifications-card calls into the agent (<see cref="INotifyHub"/>).</summary>
public sealed partial class HubClient
{
    /// <summary>Effective governance settings.</summary>
    public async Task<NotifySettingsDto> GetNotifySettingsAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<NotifySettingsDto>(nameof(IAgentHub.GetNotifySettings), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Validates, persists and applies a settings change.</summary>
    public async Task<NotifySettingsUpdateResultDto> SetNotifySettingsAsync(NotifySettingsPatchDto patch, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<NotifySettingsUpdateResultDto>(nameof(IAgentHub.SetNotifySettings), patch, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Queue, budget and mute counts.</summary>
    public async Task<NotifyStatusDto> GetNotifyStatusAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<NotifyStatusDto>(nameof(IAgentHub.GetNotifyStatus), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Every mute rule not removed.</summary>
    public async Task<IReadOnlyList<MuteRuleDto>> ListMuteRulesAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<IReadOnlyList<MuteRuleDto>>(nameof(IAgentHub.ListMuteRules), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds a mute rule.</summary>
    public async Task<MuteRuleDto> AddMuteRuleAsync(MuteRuleCreateDto request, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<MuteRuleDto>(nameof(IAgentHub.AddMuteRule), request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a mute rule.</summary>
    public async Task<bool> RemoveMuteRuleAsync(string ruleId, CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<bool>(nameof(IAgentHub.RemoveMuteRule), ruleId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends the queued notifications now as one digest.</summary>
    public async Task<NotifyReleaseResultDto> ReleaseNotifyQueueAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        return await this.connection!.InvokeAsync<NotifyReleaseResultDto>(nameof(IAgentHub.ReleaseNotifyQueue), cancellationToken).ConfigureAwait(false);
    }
}
```
(Call `EnsureConnected()` exactly as `HubClient.Recall.cs` does.)

`INotifyAgentClient.cs`:
```csharp
using Cortex.Contained.Bridge.Hub;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Bridge.Notify;

/// <summary>The agent calls the Notifications endpoints make (a seam over <see cref="HubClient"/> for tests).</summary>
public interface INotifyAgentClient
{
    /// <summary>Effective settings.</summary>
    Task<NotifySettingsDto> GetSettingsAsync(CancellationToken cancellationToken);

    /// <summary>Settings change.</summary>
    Task<NotifySettingsUpdateResultDto> UpdateSettingsAsync(NotifySettingsPatchDto patch, CancellationToken cancellationToken);

    /// <summary>Status.</summary>
    Task<NotifyStatusDto> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>Mute rules.</summary>
    Task<IReadOnlyList<MuteRuleDto>> ListMutesAsync(CancellationToken cancellationToken);

    /// <summary>Adds a mute rule.</summary>
    Task<MuteRuleDto> AddMuteAsync(MuteRuleCreateDto request, CancellationToken cancellationToken);

    /// <summary>Removes a mute rule.</summary>
    Task<bool> RemoveMuteAsync(string ruleId, CancellationToken cancellationToken);

    /// <summary>Sends the queue now.</summary>
    Task<NotifyReleaseResultDto> ReleaseAsync(CancellationToken cancellationToken);
}

/// <summary>Adapts a connected <see cref="HubClient"/> to <see cref="INotifyAgentClient"/>.</summary>
public sealed class HubNotifyAgentClient(HubClient client) : INotifyAgentClient
{
    /// <summary>The adapter for <paramref name="client"/>, or null when it is missing or disconnected.</summary>
    public static INotifyAgentClient? For(HubClient? client) => client is { IsConnected: true } ? new HubNotifyAgentClient(client) : null;

    /// <inheritdoc />
    public Task<NotifySettingsDto> GetSettingsAsync(CancellationToken cancellationToken) => client.GetNotifySettingsAsync(cancellationToken);

    /// <inheritdoc />
    public Task<NotifySettingsUpdateResultDto> UpdateSettingsAsync(NotifySettingsPatchDto patch, CancellationToken cancellationToken) => client.SetNotifySettingsAsync(patch, cancellationToken);

    /// <inheritdoc />
    public Task<NotifyStatusDto> GetStatusAsync(CancellationToken cancellationToken) => client.GetNotifyStatusAsync(cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<MuteRuleDto>> ListMutesAsync(CancellationToken cancellationToken) => client.ListMuteRulesAsync(cancellationToken);

    /// <inheritdoc />
    public Task<MuteRuleDto> AddMuteAsync(MuteRuleCreateDto request, CancellationToken cancellationToken) => client.AddMuteRuleAsync(request, cancellationToken);

    /// <inheritdoc />
    public Task<bool> RemoveMuteAsync(string ruleId, CancellationToken cancellationToken) => client.RemoveMuteRuleAsync(ruleId, cancellationToken);

    /// <inheritdoc />
    public Task<NotifyReleaseResultDto> ReleaseAsync(CancellationToken cancellationToken) => client.ReleaseNotifyQueueAsync(cancellationToken);
}
```

`NotifyEndpoints.cs`:
```csharp
using System.Buffers;
using Cortex.Contained.Bridge.Notify;
using Cortex.Contained.Bridge.Tenants;
using Cortex.Contained.Contracts.Hub;
using Microsoft.AspNetCore.Mvc;

namespace Cortex.Contained.Bridge.Endpoints;

/// <summary>
/// The "Notifications" card API (all require authorization), relayed to the tenant's agent:
/// <c>/api/tenants/{tenantId}/notify/settings</c> (GET, PUT), <c>/status</c>, <c>/mutes</c> (GET, POST),
/// <c>/mutes/{ruleId}</c> (DELETE), <c>/release</c> (POST). Handlers are internal static seams tested without a host.
/// </summary>
internal static class NotifyEndpoints
{
    /// <summary>Longest mute key value accepted.</summary>
    internal const int MaxKeyValueLength = 200;

    private const string RulePrefix = "mr_";
    private static readonly SearchValues<char> Hex = SearchValues.Create("0123456789abcdef");

    /// <summary>Maps the endpoints onto <paramref name="app"/>.</summary>
    public static void MapNotifyEndpoints(this WebApplication app)
    {
        app.MapGet("/api/tenants/{tenantId}/notify/settings", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            GetSettingsAsync(HubNotifyAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();

        app.MapPut("/api/tenants/{tenantId}/notify/settings", (string tenantId, NotifySettingsPatchDto patch, [FromServices] TenantRouter router, CancellationToken ct) =>
            UpdateSettingsAsync(HubNotifyAgentClient.For(router.GetClient(tenantId)), patch, ct)).RequireAuthorization();

        app.MapGet("/api/tenants/{tenantId}/notify/status", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            GetStatusAsync(HubNotifyAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();

        app.MapGet("/api/tenants/{tenantId}/notify/mutes", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            ListMutesAsync(HubNotifyAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();

        app.MapPost("/api/tenants/{tenantId}/notify/mutes", (string tenantId, MuteRuleCreateDto body, [FromServices] TenantRouter router, CancellationToken ct) =>
            AddMuteAsync(HubNotifyAgentClient.For(router.GetClient(tenantId)), body, ct)).RequireAuthorization();

        app.MapDelete("/api/tenants/{tenantId}/notify/mutes/{ruleId}", (string tenantId, string ruleId, [FromServices] TenantRouter router, CancellationToken ct) =>
            RemoveMuteAsync(HubNotifyAgentClient.For(router.GetClient(tenantId)), ruleId, ct)).RequireAuthorization();

        app.MapPost("/api/tenants/{tenantId}/notify/release", (string tenantId, [FromServices] TenantRouter router, CancellationToken ct) =>
            ReleaseAsync(HubNotifyAgentClient.For(router.GetClient(tenantId)), ct)).RequireAuthorization();
    }

    internal static Task<IResult> GetSettingsAsync(INotifyAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.GetSettingsAsync(ct), Results.Ok);

    internal static Task<IResult> UpdateSettingsAsync(INotifyAgentClient? agent, NotifySettingsPatchDto? patch, CancellationToken ct)
    {
        if (patch is null)
        {
            return Task.FromResult(BadRequest("Request body is required"));
        }

        return agent is null
            ? Task.FromResult(NotConnected())
            : RecallEndpoints.RelayAsync(() => agent.UpdateSettingsAsync(patch, ct), result => result.Applied ? Results.Ok(result) : Results.Json(result, statusCode: 400));
    }

    internal static Task<IResult> GetStatusAsync(INotifyAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.GetStatusAsync(ct), Results.Ok);

    internal static Task<IResult> ListMutesAsync(INotifyAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.ListMutesAsync(ct), Results.Ok);

    internal static Task<IResult> AddMuteAsync(INotifyAgentClient? agent, MuteRuleCreateDto? body, CancellationToken ct)
    {
        if (body is null || body.KeyType is not ("task" or "producer" or "topic"))
        {
            return Task.FromResult(BadRequest("keyType must be task, producer or topic"));
        }

        if (string.IsNullOrWhiteSpace(body.KeyValue) || body.KeyValue.Length > MaxKeyValueLength || body.KeyValue.Any(char.IsControl))
        {
            return Task.FromResult(BadRequest("keyValue is required"));
        }

        if (body.Duration is not (null or "today" or "week" or "forever"))
        {
            return Task.FromResult(BadRequest("duration must be today, week or forever"));
        }

        return agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.AddMuteAsync(body, ct), Results.Ok);
    }

    internal static Task<IResult> RemoveMuteAsync(INotifyAgentClient? agent, string? ruleId, CancellationToken ct)
    {
        if (!IsRuleId(ruleId))
        {
            return Task.FromResult(BadRequest("ruleId is invalid"));
        }

        return agent is null
            ? Task.FromResult(NotConnected())
            : RecallEndpoints.RelayAsync(
                () => agent.RemoveMuteAsync(ruleId!, ct),
                removed => removed ? Results.Ok(new { removed }) : Results.Json(new { error = "Mute rule not found" }, statusCode: 404));
    }

    internal static Task<IResult> ReleaseAsync(INotifyAgentClient? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(NotConnected()) : RecallEndpoints.RelayAsync(() => agent.ReleaseAsync(ct), Results.Ok);

    /// <summary><c>mr_</c> + 32 lowercase hex characters.</summary>
    internal static bool IsRuleId(string? value) =>
        value is { Length: 35 } && value.StartsWith(RulePrefix, StringComparison.Ordinal) && !value.AsSpan(RulePrefix.Length).ContainsAnyExcept(Hex);

    private static IResult BadRequest(string error) => Results.Json(new { error }, statusCode: 400);

    private static IResult NotConnected() => Results.Json(new { error = "Agent not connected" }, statusCode: 503);
}
```

`Bridge/Program.cs` — after `app.MapRecallEndpoints();` add:
```csharp

// --- Notifications card API (per-tenant proactivity governance: settings, status, mutes, send digest now) ---
app.MapNotifyEndpoints();
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Bridge.Tests --filter "FullyQualifiedName~NotifyEndpointsTests|FullyQualifiedName~RecallEndpointsTests"`
Expected: PASS.

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Bridge tests/Cortex.Contained.Bridge.Tests/Notify/NotifyEndpointsTests.cs
git commit -m "feat(notify): Bridge endpoints and hub client for the Notifications card" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C9: Bridge "Notifications" card

**Files:**
- Modify: `src/Cortex.Contained.Bridge/wwwroot/app.html` (insert before `<!-- Voice Identification Card -->`, after the Self-Notes card)
- Modify: `src/Cortex.Contained.Bridge/wwwroot/js/pages/tenant-settings.js`

The guard rails are the existing UI tests (`XForKeyTests`: every `x-for` keyed by an id/index; `NativeDialogTests`:
no `confirm(`/`alert(`/`prompt(`), run in Step 3. Only `x-text` renders server data.

- [ ] **Step 1: Add the card** — insert into `app.html` directly before `<!-- Voice Identification Card -->`:
```html
                <!-- Notifications Card (proactivity governance) -->
                <div class="col-12">
                    <div class="card">
                        <div class="card-header"><i class="bi bi-bell me-2"></i>Notifications</div>
                        <div class="card-body">
                            <p class="text-secondary small mb-2">
                                Limits how often the agent messages you on its own (scheduled tasks, timers, background work).
                                Replies to your messages are never limited. Outside active hours, non-urgent messages wait and arrive as one digest.
                            </p>
                            <div class="alert alert-warning small py-1 px-2" x-show="notifyError" x-text="notifyError"></div>
                            <div class="row g-2 mb-2">
                                <div class="col-6 col-md-3">
                                    <label class="form-label small mb-0" for="notifyActiveStart">Active from</label>
                                    <input id="notifyActiveStart" type="time" class="form-control form-control-sm" x-model="notify.activeStart">
                                </div>
                                <div class="col-6 col-md-3">
                                    <label class="form-label small mb-0" for="notifyActiveEnd">Active until</label>
                                    <input id="notifyActiveEnd" type="time" class="form-control form-control-sm" x-model="notify.activeEnd">
                                </div>
                                <div class="col-4 col-md-2">
                                    <label class="form-label small mb-0" for="notifyDaily">Per day</label>
                                    <input id="notifyDaily" type="number" min="1" max="100" class="form-control form-control-sm" x-model.number="notify.dailyBudget">
                                </div>
                                <div class="col-4 col-md-2">
                                    <label class="form-label small mb-0" for="notifyHourly">Per hour</label>
                                    <input id="notifyHourly" type="number" min="1" max="100" class="form-control form-control-sm" x-model.number="notify.hourlyBudget">
                                </div>
                                <div class="col-4 col-md-2">
                                    <label class="form-label small mb-0" for="notifyUrgent">Urgent per day</label>
                                    <input id="notifyUrgent" type="number" min="0" max="100" class="form-control form-control-sm" x-model.number="notify.urgentPerDay">
                                </div>
                                <div class="col-12 col-md-5">
                                    <label class="form-label small mb-0" for="notifyChannel">Digest channel</label>
                                    <select id="notifyChannel" class="form-select form-select-sm" x-model="notify.defaultChannel">
                                        <template x-for="option in notifyChannelOptions" :key="option.id">
                                            <option :value="option.id" x-text="option.label"></option>
                                        </template>
                                    </select>
                                </div>
                                <div class="col-12 col-md-4 d-flex align-items-end">
                                    <div class="form-check form-switch mb-1">
                                        <input class="form-check-input" type="checkbox" id="notifyEnabled" x-model="notify.enabled">
                                        <label class="form-check-label small" for="notifyEnabled">Limits enabled</label>
                                    </div>
                                </div>
                            </div>
                            <p class="small text-secondary mb-2">Time zone: <span x-text="notify.timeZone"></span></p>
                            <div class="d-flex align-items-center gap-2 mb-3">
                                <button class="btn btn-sm btn-primary" @click="saveNotifySettings()" :disabled="savingNotify">
                                    <i class="bi bi-check-lg me-1"></i>Save
                                </button>
                                <button class="btn btn-sm btn-outline-secondary" @click="releaseNotifyQueue()" :disabled="savingNotify || !notifyStatus || notifyStatus.queued === 0">
                                    <i class="bi bi-send me-1"></i>Send digest now
                                </button>
                                <span class="text-secondary small" x-text="notifyStatusText"></span>
                            </div>
                            <h6 class="small fw-semibold mb-1">Mutes</h6>
                            <table class="table table-sm small align-middle mb-2" x-show="notifyMutes.length > 0">
                                <thead>
                                    <tr><th>Muted</th><th>Scope</th><th>Created</th><th>Expires</th><th>Hits</th><th></th></tr>
                                </thead>
                                <tbody>
                                    <template x-for="rule in notifyMutes" :key="rule.id">
                                        <tr>
                                            <td x-text="rule.label || rule.keyValue"></td>
                                            <td x-text="rule.keyType"></td>
                                            <td x-text="formatNotifyTime(rule.createdAt)"></td>
                                            <td x-text="rule.expiresAt ? formatNotifyTime(rule.expiresAt) + (rule.active ? '' : ' (expired)') : 'never'"></td>
                                            <td x-text="rule.hitCount"></td>
                                            <td class="text-end">
                                                <button class="btn btn-sm btn-outline-danger" @click="removeMuteRule(rule)" :disabled="savingNotify">Remove</button>
                                            </td>
                                        </tr>
                                    </template>
                                </tbody>
                            </table>
                            <p class="small text-secondary mb-2" x-show="notifyMutes.length === 0">
                                No mutes. Tell the agent "don't notify me about this", or mute a topic here.
                            </p>
                            <div class="d-flex gap-2">
                                <input class="form-control form-control-sm" placeholder="Topic keywords (1-3 words, all must appear)" x-model="newMuteKeywords" maxlength="120">
                                <button class="btn btn-sm btn-outline-secondary text-nowrap" @click="addTopicMute()" :disabled="savingNotify || !newMuteKeywords.trim()">Mute topic</button>
                            </div>
                        </div>
                    </div>
                </div>

```

- [ ] **Step 2: Add the state and methods** to `tenant-settings.js`

After the Self-Notes state (`selfNotesStatus: "",`) add:
```js

        // Notifications (proactivity governance)
        notify: { enabled: true, activeStart: "08:00", activeEnd: "22:00", dailyBudget: 12, hourlyBudget: 4, urgentPerDay: 6, defaultChannel: "", timeZone: "" },
        notifyStatus: null,
        notifyMutes: [],
        notifyError: "",
        savingNotify: false,
        newMuteKeywords: "",
        notifyChannelOptions: [
            { id: "", label: "Most recent conversation" },
            { id: "webchat-default", label: "WebChat" },
            { id: "discord-dm", label: "Discord (DM)" },
            { id: "discord-guild", label: "Discord (server)" },
        ],

        get notifyStatusText() {
            const s = this.notifyStatus;
            if (!s) return "";
            const quiet = s.quietNow ? "quiet hours now · " : "";
            const next = s.queued > 0 && s.nextDigestAt ? ` · next digest ${this.formatNotifyTime(s.nextDigestAt)}` : "";
            return `${quiet}${s.queued} queued${next} · ${s.sentToday}/${s.dailyBudget} today`;
        },
```
In `init()`, add `this.loadNotify()` to the second `Promise.all([...])` list.
After the Self-Notes methods (after `resetSelfNotes()`), add:
```js

        // ── Notifications ──────────────────────────────────

        notifyBase() {
            return `/api/tenants/${encodeURIComponent(this.tenantId)}/notify`;
        },

        async loadNotify() {
            this.notifyError = "";
            try {
                const [settings, status, mutes] = await Promise.all([
                    api.get(`${this.notifyBase()}/settings`),
                    api.get(`${this.notifyBase()}/status`),
                    api.get(`${this.notifyBase()}/mutes`),
                ]);
                if (settings) this.notify = settings;
                this.notifyStatus = status;
                this.notifyMutes = mutes || [];
            } catch (e) {
                this.notifyError = "Notifications unavailable: " + e.message;
            }
        },

        async saveNotifySettings() {
            this.savingNotify = true;
            this.notifyError = "";
            try {
                const result = await api.put(`${this.notifyBase()}/settings`, {
                    enabled: this.notify.enabled,
                    activeStart: this.notify.activeStart,
                    activeEnd: this.notify.activeEnd,
                    dailyBudget: Number(this.notify.dailyBudget),
                    hourlyBudget: Number(this.notify.hourlyBudget),
                    urgentPerDay: Number(this.notify.urgentPerDay),
                    defaultChannel: this.notify.defaultChannel || "",
                });
                this.notify = result.settings;
                this.notifyStatus = await api.get(`${this.notifyBase()}/status`);
                Alpine.store("toast").success("Notification settings saved");
            } catch (e) {
                this.notifyError = e.body && Array.isArray(e.body.errors) && e.body.errors.length > 0 ? e.body.errors.join(" ") : e.message;
            }
            this.savingNotify = false;
        },

        async releaseNotifyQueue() {
            if (!(await Alpine.store("confirm").ask({ title: "Send digest now", message: "Send every queued notification now as one digest?", confirmText: "Send" }))) {
                return;
            }
            this.savingNotify = true;
            try {
                const result = await api.post(`${this.notifyBase()}/release`);
                Alpine.store("toast").success(`Digest sent (${result.digested} item(s))`);
                await this.loadNotify();
            } catch (e) {
                Alpine.store("toast").error(e.message);
            }
            this.savingNotify = false;
        },

        async addTopicMute() {
            const keywords = this.newMuteKeywords.trim();
            if (!keywords) return;
            this.savingNotify = true;
            try {
                await api.post(`${this.notifyBase()}/mutes`, { keyType: "topic", keyValue: keywords });
                this.newMuteKeywords = "";
                await this.loadNotify();
            } catch (e) {
                Alpine.store("toast").error(e.message);
            }
            this.savingNotify = false;
        },

        async removeMuteRule(rule) {
            const what = rule.label || rule.keyValue;
            if (!(await Alpine.store("confirm").ask({ title: "Remove mute", message: `Notifications for "${what}" will be sent again.`, confirmText: "Remove", danger: true }))) {
                return;
            }
            this.savingNotify = true;
            try {
                await api.del(`${this.notifyBase()}/mutes/${encodeURIComponent(rule.id)}`);
                await this.loadNotify();
            } catch (e) {
                Alpine.store("toast").error(e.message);
            }
            this.savingNotify = false;
        },

        formatNotifyTime(iso) {
            if (!iso) return "";
            const date = new Date(iso);
            const options = { month: "short", day: "numeric", hour: "2-digit", minute: "2-digit" };
            try {
                return date.toLocaleString([], { ...options, timeZone: this.notify.timeZone || undefined });
            } catch {
                return date.toLocaleString([], options);
            }
        },
```

- [ ] **Step 3: Run the UI guard tests**

Run: `dotnet test tests/Cortex.Contained.Bridge.Tests --filter "FullyQualifiedName~WebUi"`
Expected: PASS (`XForKeyTests`, `NativeDialogTests`).

- [ ] **Step 4: Manual smoke (optional, when a dev Bridge is running)**

Open a tenant's Settings page: the card loads settings, status and mutes; Save with hourly > daily shows the
agent's error; "Mute topic" adds a row; "Remove" asks in-page and removes it.

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Bridge/wwwroot/app.html src/Cortex.Contained.Bridge/wwwroot/js/pages/tenant-settings.js
git commit -m "feat(notify): Notifications card on the tenant Settings page" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task C10: Part C related tests

- [ ] **Step 1: Run the affected suites**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~Outbound|FullyQualifiedName~ToolPayloadPolicy|FullyQualifiedName~AgentHub|FullyQualifiedName~CurrentTimeStamp|FullyQualifiedName~Subagent|FullyQualifiedName~Events"`
Run: `dotnet test tests/Cortex.Contained.Bridge.Tests --filter "FullyQualifiedName~Notify|FullyQualifiedName~WebUi|FullyQualifiedName~Recall"`
Run: `dotnet test tests/Cortex.Contained.Contracts.Tests`
Expected: PASS.

- [ ] **Step 2: Full build**

Run: `dotnet build cortex-contained.sln`
Expected: build succeeded, 0 warnings.

- [ ] **Step 3: Commit** (only if a fix was needed)
```powershell
git add -A src tests
git commit -m "test(notify): part C green" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

# Part D — State tail, metrics, docs

### Task D1: `notifications` state-tail projection (order 25)

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Agent/Context/NotificationsProjection.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Program.cs` (projection registrations, L1004-1017)
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Agent/Context/NotificationsProjectionTests.cs`

- [ ] **Step 1: Write the failing tests**
```csharp
using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class NotificationsProjectionTests
{
    private readonly INotifyStatusSource source = Substitute.For<INotifyStatusSource>();

    private static NotifyStatus Status(bool enabled = true, bool quiet = true, int queued = 3) => new(
        enabled, quiet, new TimeOnly(8, 0), new TimeOnly(22, 0), queued,
        queued > 0 ? new DateTimeOffset(2026, 11, 30, 7, 0, 0, TimeSpan.Zero) : null,
        SentToday: 7, DailyBudget: 12, SentLastHour: 1, HourlyBudget: 4, UrgentToday: 1, UrgentPerDay: 6, ActiveMutes: 2);

    [Fact]
    public async Task Render_QuietWithQueue_OneLine()
    {
        this.source.GetAsync(Arg.Any<CancellationToken>()).Returns(Status());

        var section = await new NotificationsProjection(this.source).RenderAsync(StateTestKit.Context(), 250, CancellationToken.None);

        Assert.Equal("notifications", section!.Name);
        Assert.Equal("quiet hours now (22:00–08:00) · 3 queued → digest Mon 08:00 · budget 7/12 today · urgent 1/6 · mutes 2", section.Body);
    }

    [Fact]
    public async Task Render_ActiveWithoutQueue()
    {
        this.source.GetAsync(Arg.Any<CancellationToken>()).Returns(Status(quiet: false, queued: 0));

        var section = await new NotificationsProjection(this.source).RenderAsync(StateTestKit.Context(), 250, CancellationToken.None);

        Assert.Equal("active hours (08:00–22:00) · budget 7/12 today · urgent 1/6 · mutes 2", section!.Body);
    }

    [Fact]
    public async Task Render_Disabled_Nothing()
    {
        this.source.GetAsync(Arg.Any<CancellationToken>()).Returns(Status(enabled: false));

        Assert.Null(await new NotificationsProjection(this.source).RenderAsync(StateTestKit.Context(), 250, CancellationToken.None));
    }

    [Fact]
    public async Task Render_StorageLocked_NeverWaits()
    {
        var storage = Substitute.For<IStorageState>();
        storage.CanServeWithoutWaiting.Returns(false);

        var section = await new NotificationsProjection(this.source, storage).RenderAsync(StateTestKit.Context(), 250, CancellationToken.None);

        Assert.Equal("unavailable (storage locked)", section!.Body);
        await this.source.DidNotReceive().GetAsync(Arg.Any<CancellationToken>());
    }
}
```

- [ ] **Step 2: Run and see it fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotificationsProjectionTests"`
Expected: build error.

- [ ] **Step 3: Implement**

`NotificationsProjection.cs`:
```csharp
using System.Globalization;
using Cortex.Contained.Agent.Host.Outbound.Governance;
using Cortex.Contained.Agent.Host.Storage;

namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>
/// One line of governance state (spec §6): quiet/active window, queued items and the next digest, budget and urgent
/// use, active mutes — so the model knows a notification will wait and does not resend or escalate it.
/// </summary>
public sealed class NotificationsProjection : IStateProjection
{
    private readonly INotifyStatusSource status;
    private readonly IStorageState? storage;

    /// <summary>Creates the projection; with <paramref name="storage"/> it never waits for a storage key.</summary>
    public NotificationsProjection(INotifyStatusSource status, IStorageState? storage = null)
    {
        this.status = status;
        this.storage = storage;
    }

    /// <inheritdoc />
    public string Name => "notifications";

    /// <inheritdoc />
    public int Order => 25;

    /// <inheritdoc />
    public int BudgetChars => 250;

    /// <inheritdoc />
    public async ValueTask<StateSection?> RenderAsync(StateContext context, int budgetChars, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (this.storage is { CanServeWithoutWaiting: false })
        {
            return new StateSection(this.Name, "unavailable (storage locked)", 0);
        }

        var current = await this.status.GetAsync(cancellationToken).ConfigureAwait(false);
        if (!current.Enabled)
        {
            return null;
        }

        var start = NotifySettings.Format(current.ActiveStart);
        var end = NotifySettings.Format(current.ActiveEnd);
        var hours = current.QuietNow ? $"quiet hours now ({end}–{start})" : $"active hours ({start}–{end})";
        var queue = current.Queued > 0 && current.NextReleaseAt is { } next
            ? string.Create(CultureInfo.InvariantCulture, $" · {current.Queued} queued → digest {StateTime.Clock(next, context.Now, context.Clock.Zone)}")
            : string.Empty;
        var body = string.Create(
            CultureInfo.InvariantCulture,
            $"{hours}{queue} · budget {current.SentToday}/{current.DailyBudget} today · urgent {current.UrgentToday}/{current.UrgentPerDay} · mutes {current.ActiveMutes}");
        return new StateSection(this.Name, body.Length > budgetChars ? body[..budgetChars] : body, 0);
    }
}
```

`Program.cs` — after the `DeliveriesProjection` registration add:
```csharp
builder.Services.AddSingleton<IStateProjection>(sp => new NotificationsProjection(
    sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyStatusReader>(),
    sp.GetRequiredService<IStorageState>()));
```

- [ ] **Step 4: Run and see it pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~NotificationsProjectionTests|FullyQualifiedName~StateSnapshotBuilder|FullyQualifiedName~PromptAssemblerStateTail"`
Expected: PASS.

- [ ] **Step 5: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Agent/Context/NotificationsProjection.cs src/Cortex.Contained.Agent.Host/Program.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/Context/NotificationsProjectionTests.cs
git commit -m "feat(notify): notifications line in the state tail" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task D2: Meter `Cortex.Notify`

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyMetrics.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Outbound/Governance/GovernedOutbox.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Outbound/Governance/NotifyReleaser.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Program.cs`

Instrumentation only (counts and enum tags, never text/keywords/labels); not unit-tested (G24). The existing
governance tests guard that the optional parameter changes nothing.

- [ ] **Step 1: Implement** `NotifyMetrics.cs`:
```csharp
using System.Diagnostics.Metrics;

namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>Meter <c>Cortex.Notify</c> (spec §9): counts and enum tags only.</summary>
public sealed class NotifyMetrics : IDisposable
{
    /// <summary>Meter name.</summary>
    public const string MeterName = "Cortex.Notify";

    private readonly Meter meter = new(MeterName);
    private readonly Counter<long> decisions;
    private readonly Counter<long> digests;
    private readonly Histogram<int> digestItems;
    private readonly Counter<long> expired;
    private readonly Counter<long> muteHits;
    private readonly Counter<long> urgent;
    private int queueDepth;

    /// <summary>Creates the instruments.</summary>
    public NotifyMetrics()
    {
        this.decisions = this.meter.CreateCounter<long>("notify.decisions");
        this.digests = this.meter.CreateCounter<long>("notify.digests");
        this.digestItems = this.meter.CreateHistogram<int>("notify.digest_items");
        this.expired = this.meter.CreateCounter<long>("notify.expired");
        this.muteHits = this.meter.CreateCounter<long>("notify.mute_hits");
        this.urgent = this.meter.CreateCounter<long>("notify.urgent");
        this.meter.CreateObservableGauge("notify.queue_depth", () => Volatile.Read(ref this.queueDepth));
    }

    /// <summary>A governance decision (<c>send</c>/<c>queue</c>/<c>suppress</c>) and its reason.</summary>
    public void Decision(string decision, string? reason) =>
        this.decisions.Add(1, new KeyValuePair<string, object?>("decision", decision), new KeyValuePair<string, object?>("reason", reason ?? "none"));

    /// <summary>A digest with <paramref name="items"/> items was sent.</summary>
    public void Digest(int items)
    {
        this.digests.Add(1);
        this.digestItems.Record(items);
    }

    /// <summary>Queued items dropped as expired.</summary>
    public void Expired(int count)
    {
        if (count > 0)
        {
            this.expired.Add(count);
        }
    }

    /// <summary>A mute rule suppressed a send.</summary>
    public void MuteHit(string keyType) => this.muteHits.Add(1, new KeyValuePair<string, object?>("keyType", keyType));

    /// <summary>An urgent send went out.</summary>
    public void Urgent(string reason) => this.urgent.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>Items still queued after a release pass.</summary>
    public void QueueDepth(int depth) => Volatile.Write(ref this.queueDepth, depth);

    /// <inheritdoc />
    public void Dispose() => this.meter.Dispose();
}
```

`GovernedOutbox.cs`:
- field `private readonly NotifyMetrics? metrics;`; ctor: append `, NotifyMetrics? metrics = null` after
  `IMuteRuleStore? mutes = null` and assign it;
- `default:` branch of the switch, after `this.LogSent(…)`:
```csharp
                this.metrics?.Decision("send", send.Urgent ? "urgent" : null);
                if (send.Urgent)
                {
                    this.metrics?.Urgent(urgentReason ?? UrgentReasons.TimeCritical);
                }
```
- `QueueAsync`, after `this.LogQueued(…)`: `this.metrics?.Decision("queue", queued.Reason);`
- `SuppressAsync`, after `this.LogSuppressed(…)`:
```csharp
        this.metrics?.Decision("suppress", suppressed.Reason);
        if (rule is not null)
        {
            this.metrics?.MuteHit(rule.KeyType);
        }
```

`NotifyReleaser.cs`:
- field `private readonly NotifyMetrics? metrics;`; ctor: append `, NotifyMetrics? metrics = null` after
  `NotifyEventRecorder? events = null` and assign it;
- in `ReleaseLockedAsync` replace
  `foreach (var row in await this.queue.ListQueuedNotificationsAsync(MaxBatch, cancellationToken).ConfigureAwait(false))`
  with
```csharp
        var queuedRows = await this.queue.ListQueuedNotificationsAsync(MaxBatch, cancellationToken).ConfigureAwait(false);
        foreach (var row in queuedRows)
```
- after `await this.PruneAsync(…)` add `this.metrics?.Expired(expired);`
- in the `items.Count == 0` branch, before `return`, add `this.metrics?.QueueDepth(queuedRows.Count - expired);`
- before the final `return new NotifyReleaseResult(included.Count, expired, digestId);` add:
```csharp
        this.metrics?.Digest(included.Count);
        this.metrics?.QueueDepth(Math.Max(0, queuedRows.Count - expired - included.Count));
```

`Program.cs`:
- register `builder.Services.AddSingleton(_ => new Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMetrics());`
  next to the other governance registrations;
- `GovernedOutbox` factory: append `sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMetrics>()`
  after the `IMuteRuleStore` argument;
- `NotifyReleaser` factory: append `sp.GetRequiredService<Cortex.Contained.Agent.Host.Outbound.Governance.NotifyMetrics>()`
  after the `NotifyEventRecorder` argument.

- [ ] **Step 2: Build and rerun the governance tests**

Run: `dotnet build cortex-contained.sln` then `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~Outbound.Governance"`
Expected: build succeeded, PASS.

- [ ] **Step 3: Commit**
```powershell
git add src/Cortex.Contained.Agent.Host/Outbound/Governance src/Cortex.Contained.Agent.Host/Program.cs
git commit -m "feat(notify): Cortex.Notify meter (decisions, digests, expiry, mutes, urgent, queue depth)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task D3: Documentation

**Files:**
- Modify: `docs/architecture.md` (new `### Proactivity governance` after `### Reply rule`, before `### Credential flow`)
- Modify: `docs/event-log.md` (new `## Proactivity governance` before `## Reply rule`)
- Modify: `docs/context-compiler.md` (projection table + storage-locked bullet)
- Modify: `docs/api-reference.md` (Bridge endpoint rows after the recall rows; hub section after `#### Recall (\`IRecallHub\`)`)

- [ ] **Step 1: `docs/architecture.md`** — insert:
```markdown
### Proactivity governance

`send_message` sends and subagent/coding follow-ups pass `GovernedOutbox` (an `IOutbox` decorator) before the outbox:
`NotifyGovernor` decides send / queue / suppress from mute rules, urgency, the owner's active hours (owner zone,
`History:TimeZone`) and a daily/hourly budget counted from `Outbox` rows. Queued items wait in `NotifyQueue` (text in
`Messages`, category `Deferred`) and `NotifyReleaseService` sends them as one code-built digest (outbox kind `digest`)
at the next allowed time; stale ones expire. Owner mutes (`notify_mute`, Bridge Settings → Notifications) are
enforced deterministically. Replies, greetings, notices and voice are never governed. Config `Agent:Notify`, owner
overrides in `<state>/notify-settings.json`. See [event-log.md](event-log.md#proactivity-governance).
```

- [ ] **Step 2: `docs/event-log.md`** — insert:
```markdown
## Proactivity governance

Governed kinds: `proactive` and `followup` (never voice, greetings, replies, segments, notices, task records). The
decision (`NotifyGovernor`, pure) runs **before** dedup/caps; first match wins:

1. `notify.enabled=false` (or `Agent:Outbox:Enabled=false`) → send.
2. An active mute rule matches → suppressed (`muted`), nothing stored but the event; the rule's hit count grows.
3. Urgent and the urgent quota (`urgentPerDay`, 6) is left → send (counts toward the daily budget). Urgent =
   `send_message urgent` (+ `urgentReason`), a run of a scheduled task created with `urgent: true`, or a session
   timer run. Over quota → governed as normal, and the tool result says so. Urgent never bypasses mutes.
4. Outside active hours (default 08:00–22:00, owner zone) → queued until the next window start.
5. `hourlyBudget` (4, rolling 60 min) used → queued until the next full hour, moved into active hours.
6. `dailyBudget` (12, owner-local day) used → queued until tomorrow's window start.
7. Otherwise → sent.

The budget counts `Outbox` rows of kinds `proactive|followup|digest` in states
`pending|sending|sent|delivered|ambiguous` (suppressed/failed rows never count), so it survives restarts; urgent rows
carry `"urgent":true` in `ExtraJson`. When the release time is not before the item's expiry (`queueTtlHours` 18, or
`send_message expiresInMinutes`) the send is suppressed as `expired` at once.

A queued send writes a `NotifyQueue` row (`nq_…`, keyed by the producer's idempotency key) and its text as a
`Messages` row of category `Deferred` (6: hidden from the chat UI, seeding, recall and injection; its insert event is
`internal_note`). No `Outbox` row is written. The producing run gets a **successful** tool result: `Not sent now
(quiet hours 22:00–08:00). Queued as nq_… for the 08:00 digest. Do not resend.` Governed follow-up turns do not stream
chunks (a queued follow-up must not already be on screen).

`NotifyReleaseService` (tick `releaseTickSeconds` 60) drops expired items (`notify_suppressed{reason:expired}`,
payload → `Undelivered`) and sends every due item — every item when forced ("Send digest now") or when governance is
off — as **one** digest: `While you were away — N updates (queued 22:14–06:50):`, one line per item (≤
`digestItemChars`), total ≤ `digestMaxChars`, overflow `(+N more — ask me)`, up to 4 images newest first. It goes
through the outbox as kind `digest` (not policy-gated; idempotency key = hash of the item ids, so a crash between send
and bookkeeping replays) in a `system` run labelled `notification digest`, to the configured channel, else the channel
of the most recent owner message (never voice), else the first item's channel. Items become `digested` and their
payload rows `Proactive` (history-indexed).

Mute rules (`MuteRules`, `mr_…`): `task:{id}`, `producer:{timer|subagent:{id}}`, `topic:{1-3 keywords}` (all
keywords, whole words, case-insensitive), optional expiry (`today`, `week`). Created only by the owner: `notify_mute`
in a main-agent run answering a directed owner message (the model names the delivery — `ev_…`/`op_…`/`ob_…`/`nq_…` —
and the key is derived from recorded provenance), or the Bridge card. One live rule per key (adding again renews).
Rules survive history erasure; erasure only nulls their `SourceMessageRowId`. Erasure deletes queue rows whose
payload is gone.

Events (content-free; no text, keywords or labels):

| Event | Payload |
|---|---|
| `notify_queued` | `queueId, kind, reason, releaseAt, producerKind` (channel = target channel) |
| `notify_suppressed` | `kind, reason (muted\|expired), ruleId?, queueId?` |
| `notify_digested` | `digestOutboxId, items, itemIds[], queuedFrom, queuedTo` |
| `notify_mute_added` | `ruleId, keyType, createdBy, expiresAt?` (no channel) |
| `notify_mute_removed` | `ruleId, by` (no channel) |

The digest's own outbox row records the usual `delivery_*` events; queued items record none of their own. Metrics
(meter `Cortex.Notify`): `notify.decisions{decision,reason}`, `notify.queue_depth`, `notify.digests`,
`notify.digest_items`, `notify.expired`, `notify.mute_hits{keyType}`, `notify.urgent{reason}`.

Configuration `Agent:Notify` (YAML `agent.notify`): `enabled` (true), `activeHours.start`/`end` ("08:00"/"22:00"),
`dailyBudget` 12, `hourlyBudget` 4 (≤ daily), `urgentPerDay` 6, `queueTtlHours` 18, `digestItemChars` 400,
`digestMaxChars` 3000, `defaultChannel` (null = most recent), `releaseTickSeconds` 60, `retentionDays` 30. The
Bridge card overrides `enabled`, the window, the budgets, the urgent quota and the digest channel
(`<state>/notify-settings.json`). Rollback: `enabled:false` — the next tick sends everything queued as one digest.
```

- [ ] **Step 3: `docs/context-compiler.md`** — in the projection table insert after the `deliveries` row:
```markdown
| 25 | `notifications` | `NotifyStatusReader` (queue, outbox budget rows, mute rules) | `quiet hours now (22:00–08:00) · 3 queued → digest 08:00 · budget 7/12 today · urgent 1/6 · mutes 2`; omitted when governance is off | 250 |
```
and change the storage-locked bullet to: `` - Storage locked (`IStorageState.CanServeWithoutWaiting == false`): `deliveries` and `notifications` render `unavailable (storage locked)` and never wait. ``

- [ ] **Step 4: `docs/api-reference.md`** — after the last `/recall/...` row of the Bridge table add:
```markdown
| GET | `/api/tenants/{tenantId}/notify/settings` | Yes | Effective notification governance settings `{ enabled, activeStart, activeEnd, dailyBudget, hourlyBudget, urgentPerDay, defaultChannel, timeZone }`. `503` while the agent is disconnected |
| PUT | `/api/tenants/{tenantId}/notify/settings` | Yes | Patch (null members unchanged; `resetToDefaults: true` drops every override). Persisted in the agent's `notify-settings.json`. Returns `{ applied, errors[], settings }`; `400` with the same body when invalid |
| GET | `/api/tenants/{tenantId}/notify/status` | Yes | `{ enabled, quietNow, activeStart, activeEnd, queued, nextDigestAt, sentToday, dailyBudget, sentLastHour, hourlyBudget, urgentToday, urgentPerDay, activeMutes, timeZone }` |
| GET | `/api/tenants/{tenantId}/notify/mutes` | Yes | Mute rules `[{ id, keyType, keyValue, label, createdBy, createdAt, expiresAt, hitCount, lastHitAt, active }]` |
| POST | `/api/tenants/{tenantId}/notify/mutes` | Yes | `{ keyType: task\|producer\|topic, keyValue, duration?: today\|week\|forever }` → the rule; `400` on invalid input |
| DELETE | `/api/tenants/{tenantId}/notify/mutes/{ruleId}` | Yes | Removes a rule (`mr_` + 32 hex); `404` when unknown |
| POST | `/api/tenants/{tenantId}/notify/release` | Yes | Sends every queued notification now as one digest → `{ digested, expired, digestOutboxId }` |
```
and after the Recall hub section add:
```markdown
#### Notifications (`INotifyHub`)

`GetNotifySettings()` → `NotifySettingsDto`, `SetNotifySettings(NotifySettingsPatchDto)` → `NotifySettingsUpdateResultDto`,
`GetNotifyStatus()` → `NotifyStatusDto`, `ListMuteRules()` → `MuteRuleDto[]`, `AddMuteRule(MuteRuleCreateDto)` →
`MuteRuleDto` (invalid input → `HubException`), `RemoveMuteRule(ruleId)` → `bool`, `ReleaseNotifyQueue()` →
`NotifyReleaseResultDto`. An agent without governance services answers every method with a `HubException`.
```

- [ ] **Step 5: Commit**
```powershell
git add docs/architecture.md docs/event-log.md docs/context-compiler.md docs/api-reference.md
git commit -m "docs(notify): proactivity governance, events, state tail and API" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

### Task D4: Part D related tests and final run

- [ ] **Step 1: Run the test projects**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests`
Run: `dotnet test tests/Cortex.Contained.Bridge.Tests`
Run: `dotnet test tests/Cortex.Contained.Contracts.Tests`
Run: `dotnet build cortex-contained.sln`
Expected: PASS / build succeeded, 0 warnings. (The live-LLM eval suites are not run; `Cortex.Contained.Evals` must build.)

- [ ] **Step 2: Commit** (only if a fix was needed)
```powershell
git add -A src tests docs
git commit -m "test(notify): part D green" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

## Spec coverage

| Spec | Where |
|---|---|
| §1 goals 1–2 (budget, quiet hours, digest, nothing lost) | A2, A4, A5, B3, B6, B7, B8, B12 |
| §1 goal 3 (durable, enforced, visible, removable mutes) | A3, C2–C5, C8, C9 |
| §1 goal 4 (content-free events, state tail) | B4, D1, D2 |
| §2.1 governed kinds, digest kind | B2, B6 (G3) |
| §2.2 decorator placement | B6, B12 (G2) |
| §2.3 order of checks | A4 |
| §2.4 urgency (send_message, schedule_task, timers, quota) | A4, B6, B9, B10 |
| §2.5 budget from durable rows | B3 (G5) |
| §2.6 deterministic digest, channel, idempotency, category flip | A5, B3, B7 (G20) |
| §2.7 queue expiry | A4 (G6), B7 |
| §2.8 mute keys, expiry, authority, task keeps running | A3, C2, C4, C5 (G15) |
| §2.9 "this" resolved by the model, checked by code | C4 (`NotifyRefResolver`), C5 |
| §3 schema | B3, C2 (G8) |
| §4 interfaces | A2, A4, A5 (G16) |
| §5 tool texts, system-prompt line | A6, B9, C5 |
| §6 projection, events | B4, D1 (G7, G19) |
| §7 configuration + validation | A1, B5, C1 (G1) |
| §8 Bridge card + endpoints + hub | C6–C9 (G17) |
| §9 observability | D2 (G24) |
| §10 migration / rollback | B1, B10, B7 (G21) |
| §12 test plan | A1–A6, B1–B13, C1–C9, D1 |
