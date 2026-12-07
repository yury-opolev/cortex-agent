# Deferred Follow-ups Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Close five deferred maintenance items: (1) two flaky grounding tests, (2) ~72,000 leaked test temp directories, (3) replay evaluation: the voice conversation id in Find, and retries instead of stopping on one transient failure, (4) barge-in cancellations logged as errors, (5) the known LOW where a guild-started subagent re-pointed to a private conversation feeds working memory.

**Architecture:** Batch 1 is test reliability: a shared test-support project (`tests/Cortex.Contained.TestSupport`: `TempDirectory`, `XunitDisposalGuard`), an `IAsyncLifetime` bridge on every test class that xUnit v2 never disposed, fixtures that release SQLite handles before deleting, and a wider match timeout for the grounding patterns. Batch 2 is behaviour: a voice-id alias in replay Find, a `ReplayTransientRetry` around every replay step plus a longer replay digest-merge timeout, a requested-cancellation path in `AgentRuntime` that logs at Information, and an `origin_channel` on re-pointed subagent tasks that flows through the completion run into the D21 origin mechanism of working memory.

**Tech Stack:** .NET 10, C# latest, xUnit v2 (2.9.3) + NSubstitute, `Microsoft.Extensions.Time.Testing.FakeTimeProvider`, Microsoft.Data.Sqlite (+ SQLite3MC bundle), source-generated `[LoggerMessage]` and `[GeneratedRegex]`, `WebApplicationFactory` (integration tests), Alpine.js web UI.

---

## Batches

| Batch | Items | Tasks | Production code touched |
|---|---|---|---|
| **1 — Test reliability** | 1 flaky grounding tests, 2 temp-dir leaks | 1–8 | Only the grounding regex timeout constant (Task 1). |
| **2 — Behaviour fixes** | 4 barge-in log level, 3a voice alias, 3b replay retries + digest timeout, 5 re-pointed subagent origin | 9–20 | `AgentRuntime`, replay evaluation, `DigestMerger` (optional timeout, live default unchanged), subagent store (schema v5), working-memory input. |

Run Batch 1 first: Batch 2 tasks add test classes and benefit from the disposal guard and `TempDirectory`.

## Ground rules for every task

- **Work only in** `C:\Users\yurio\Documents\github\cortex-wt-memory-index` (branch `feat/memory-index`).
- **Build rules:** `TreatWarningsAsErrors`, `AnalysisLevel=latest-recommended`, code style enforced in build. In `src/`: `this.` qualification, file-scoped namespaces, XML docs on public members, `ConfigureAwait(false)`, `StringComparison.Ordinal`, `CultureInfo.InvariantCulture`, filtered catches, `ArgumentNullException.ThrowIfNull` on public entry points, `CancellationToken` last.
- **Tests:** xUnit + NSubstitute, `Method_Condition_Expected` names. Agent tests in `tests/Cortex.Contained.Agent.Host.Tests/`. After Task 2, test projects that reference `Cortex.Contained.TestSupport` have a global `using Cortex.Contained.TestSupport;` (`<Using Include=… />` in the csproj) — never add a local `using Cortex.Contained.TestSupport;`.
- **Run one test class:** `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~<ClassName>"`.
- **Logs** carry ids, counts, step names and labels only — never message text.
- **Commit convention** (PowerShell; every task ends with one commit):

```powershell
git add <files>
git commit -m "<type(scope): subject>" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

- **Temp-leak probe** (used by Tasks 5–8). Paste into the PowerShell session once; it runs one test project (optionally filtered) and reports the top-level `%TEMP%` directories the run left behind. Each `dotnet test` invocation itself leaves up to 2 empty random-named directories (`abcd1234.xyz`, created by the toolchain, not by test code) and may create `MSBuildTemp*` / `system-commandline-sentinel-files`; those are reported separately and are not leaks.

```powershell
function Measure-TempLeaks([string] $Project, [string] $Filter) {
    $t = [IO.Path]::GetTempPath()
    $before = [Collections.Generic.HashSet[string]]::new([string[]][IO.Directory]::EnumerateDirectories($t))
    $nested = Join-Path $t 'cortex-integration-tests'
    $nestedBefore = if (Test-Path $nested) { @(Get-ChildItem $nested -Directory).Count } else { 0 }
    $testArgs = @('test', $Project, '--no-build')
    if ($Filter) { $testArgs += @('--filter', $Filter) }
    dotnet @testArgs 2>&1 | Select-String 'Passed!|Failed!|^\s+Failed '
    $new = @([IO.Directory]::EnumerateDirectories($t) | Where-Object { -not $before.Contains($_) } | ForEach-Object { [IO.Path]::GetFileName($_) })
    $toolchain = @($new | Where-Object { $_ -match '^[a-z0-9]{8}\.[a-z0-9]{3}$' -or $_ -like 'MSBuildTemp*' -or $_ -eq 'system-commandline-sentinel-files' })
    $leaked = @($new | Where-Object { $toolchain -notcontains $_ })
    $nestedAfter = if (Test-Path $nested) { @(Get-ChildItem $nested -Directory).Count } else { 0 }
    "leaked: $($leaked.Count) [$($leaked -join ', ')]; random-named: $($toolchain.Count); integration nested: $($nestedAfter - $nestedBefore)"
}
```

## Why (root causes found while planning)

### Item 1 — flaky `JsonEvidenceExtractorTests.Extract_PlainText_UsesMessageRules` and `GroundingRendererTests.EventLine_MessageGone_ShowsCountsOnly`

Both tests turn plain text into values through `ValueExtractor` (13 source-generated regexes with a **100 ms** match timeout) and, for the renderer test, the Fitbit evidence body through `JsonEvidenceExtractor` (ISO-timestamp regex, **50 ms**). Every other input is deterministic and was checked: the extraction context is a fixed instant (`GroundingTestKit.Now`), all parsing is `CultureInfo.InvariantCulture`, there is no mutable static state in `Events/Grounding` (only readonly tables and generated regexes), no `AsyncLocal`/`RunScope` is read, and the only test that changes `CultureInfo.CurrentCulture` (`OwnerClockTests`) restores it on its own thread. The one non-deterministic input is the **wall clock of the regex timeout**: it starts before the first call JIT-compiles the generated matcher and keeps running while the thread is not scheduled. Run alone on an idle 20-core machine these two exact tests take 37–64 ms (`--logger "console;verbosity=detailed"`), almost all first-call cost — 40–65 % of the 100 ms budget. In a full solution run (all test hosts saturating the CPU) a stall pushes one match past the budget: `ValueExtractor` returns a partial `TimedOut` result (the test kit ignored `TimedOut` and asserted exact values) or the ISO regex throws `RegexMatchTimeoutException` out of `JsonEvidenceExtractor`. It could not be forced on demand (40 CPU burners × 6 filtered runs passed), which matches "seen once in full runs". It is not ordering or shared state, so an xUnit collection would not help.

### Item 2 — ~72,000 temp directories (21 GB)

Measured with the probe on `HEAD`: one `Cortex.Contained.Agent.Host.Tests` run leaves ~810 directories, Bridge ~17 `cortex-test-*` + ~35 random-named, Integration 4–5 under `%TEMP%\cortex-integration-tests`. Four causes:

1. **xUnit v2 never calls `IAsyncDisposable.DisposeAsync` on a test class** — only `IDisposable.Dispose` and `IAsyncLifetime.DisposeAsync` (xunit/xunit#2017). 99 test classes put their cleanup there (91 Agent.Host, 5 Bridge, 1 Voice, 2 WebChat), including every class that keeps an `OutboxHarness`, `HistoryHarness` or `TempMessageStore` in a field — so stores were never closed, runtimes never stopped and directories never deleted. Bridging them to `IAsyncLifetime` alone (validated in a scratch worktree) takes an Agent.Host run from ~810 leaked directories to 13, with all 5,057 tests still passing.
2. **A disposed pooled SQLite connection keeps its file open.** `SqliteStoreBase` opens `Pooling=Enabled` and its `Dispose` returns the connection to the pool (`MessageStore` clears its own reader pool; the other stores do not). The fixtures' `try { Directory.Delete(...) } catch { }` then fails silently: `subagent-store-tests-*`, `todo-store-tests-*`, `cortex-voiceprint-tests-*`, intermittently `memory-kw-*`, `eas-test-*`, `cortex-scheduler-tests-*`. Verified: a plain `Directory.Delete` right after a pooled dispose throws `IOException`; after `SqliteConnection.ClearAllPools()` it succeeds.
3. **A store never disposed:** `SubagentExecutionCoordinatorShutdownTests` creates a `SubagentSessionStore` per test and never disposes it (the coordinator does not own it).
4. **No cleanup at all:** Bridge `SessionManagerTests` / `CortexSessionAuthHandlerTests` (`cortex-test-*`, one per test), every `Directory.CreateTempSubdirectory()` call site in Bridge tests (random-named), and the Integration `AgentHostFactory` (never deletes its root). The integration hosts also keep `maintenance.db` open: `Program` registers `MaintenanceStore` as a ready-made instance (`AddSingleton(new …)`), which the container never disposes.

### Item 3a — Find with `discord-voice-default` returns nothing

Messages are stored by **channel id**: `AgentRuntime` saves the inbound row with `channelId: message.ChannelId` (`discord-voice`), outbound rows use `request.ChannelId`. `discord-voice-default` is the runtime conversation id (`ChannelConversationResolver.ResolveConversationId`) and is never a store key, so `ReplayCorpusReader.ReadAsync("discord-voice-default", …)` reads zero rows. The docs, the hub XML doc and the Find placeholder all suggest the conversation id.

### Item 3b — run `r20261207074535` stopped at 394/584 replies on one digest-merge timeout

`ReplayDigestReplayer.MergeAsync` throws `ReplayTransientFailureException` on the **first** `llm_error`/`timeout` — digest merges have no retry at all; working-memory updates (`ReplayWorkingMemoryTimeline`) are the same. Generation and judges/hygiene only retry inside one call (`MaxAttempts`, 2–8 s backoff). The `timeout` label is `DigestMerger`'s own 2-minute `CancelAfter` (an `HttpClient` timeout surfaces as `llm_error`, because `DirectLlmClient.CompleteWithRetryAsync` turns it into a failed result).

### Item 4 — "Consumer error processing message for discord-voice-default (correlationId=session-loop): A task was canceled." at ERR

Barge-in → Bridge → `AgentRuntime.AbortGenerationAsync` → `GenerationState.Abort()` cancels the turn's generation token → `GenerateResponseAsync` throws `OperationCanceledException` → `ProcessClaimedMessageAsync` logs `Generation cancelled` (Warning) and **rethrows** → `SessionLoopAsync`'s catch excludes `OperationCanceledException`, so it leaves the loop → `EnsureSessionLoop`'s `catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)` does not match (the consumer token is not cancelled; only the turn was) → the generic catch logs `LogConsumerMessageError(…, "session-loop", ex.Message)` at **Error**. The session loop also ends; the next message starts a new one (a message queued while the old loop was ending waits for the next arrival).

### Item 5 — re-pointed guild subagent feeds working memory

`TransferSessionTool` calls `SubagentSessionStore.RepointParent(taskId, targetConversation, targetChannel)`, which overwrites `parent_channel`. The coordinator builds the completion message with `ChannelId = task.ParentChannel` (now private), `RunProvenance.ForMessage` makes that the run's channel, so the reply's `message_sent` event records a **private** `origin`; `WorkingMemoryTriggerPolicy` counts a `SubagentCompletion` in its own private channel, and `ReadWorkingMemoryInputAsync` checks the origin only for `Proactive` rows (a completion reply is a `Normal` row). Guild-derived text can enter cross-channel working memory.

## Decisions taken while planning

| # | Question | Decision |
|---|---|---|
| D1 | How to fix a wall-clock flake "at the root". | The timeout is a backstop against pathological input (the patterns are linear and text is capped at 20,000 chars), not a latency budget. One shared constant `ValueExtractor.RegexTimeoutMs` = **1,000 ms** for all grounding patterns (was 100 ms, ISO 50 ms) gives 15–25× headroom over the measured first-call cost. The test kit now asserts `TimedOut == false` with a message naming the cause, so a recurrence explains itself. No xUnit collection (not a shared-state problem), no retry-on-timeout (would only lower the odds and double a pathological cost). |
| D2 | Where the shared helper lives. | New class library `tests/Cortex.Contained.TestSupport` (name does not end in `.Tests`, so it is not a test project; the Self-Update gate still selects only `*.Tests`; the agent Dockerfile restores only the agent csproj). It references `Microsoft.Data.Sqlite.Core` (provider-neutral; Agent.Host and Bridge use the SQLite3MC bundle) and `xunit.extensibility.core` 2.9.3 (new `PackageVersion`; `FactAttribute`, `IAsyncLifetime`). Each consuming test project gets a global using. |
| D3 | When to clear SQLite pools. | `TempDirectory.Delete` clears pools **only after a failed delete**, then retries 50/100/200/400/800 ms (~1.55 s total). `ClearAllPools` is process-global and races with other classes' pooled connections (see `McpActionStoreCollectionDefinition`); fixtures that release their own handles never trigger it. A directory that still cannot be deleted is left (returns `false`), never failing a test. |
| D4 | 99 test classes with `IAsyncDisposable`. | Add an explicit bridge (`Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;` / `Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();`) right before each class's `DisposeAsync`, by a mechanical script — the existing `ValueTask DisposeAsync()` bodies and every `await using` stay untouched. A reflection guard (`XunitDisposalGuard`, written once in TestSupport, one 3-line test per affected project) fails on any future test class with `IAsyncDisposable` but without `IAsyncLifetime`. No xUnit v3 migration. |
| D5 | Which fixtures to edit. | Every fixture that still leaks after D4 (measured), plus the fixtures behind every prefix the owner listed, switch their delete to `TempDirectory.Delete` (or own a `TempDirectory`). The other ~150 fixtures already delete correctly once disposed; they are not churned. |
| D6 | `MaintenanceStore` is never disposed by the container. | Production code unchanged (owner rule: no behaviour change). The integration factories collect ready-made `SqliteStoreBase` instances from their hosts' service collections (`TestHostStores`) and dispose them after the hosts stopped. |
| D7 | Existing leftovers in `%TEMP%`. | Not deleted automatically; Task 8 prints the one-off cleanup command for the owner. |
| D8 | Voice alias in Find. | `ReplayEvaluationApi.FindAsync` maps every conversation id through `ReplayCorpusReader.StoredConversation` (= `CanonicalChannel`): `discord-voice-<tenant>` → `discord-voice`, everything else unchanged. Candidates show the stored key. Bridge validation unchanged. Docs, hub XML doc, placeholder and a tooltip name the stored keys. |
| D9 | Retry layering in the replay. | One `ReplayTransientRetry` around each step — digest merge, working-memory update, generation, hygiene check, judgement (and, in simulations, reply, working-memory update and simulated owner) — on top of the unchanged in-call attempts (`MaxAttempts`). "Transient" is each step's existing signal: `ReplayTransientFailureException` (llm_error, timeout, HTTP 429/5xx, transport) or `LabellingTransportException`. Data-caused failures (HTTP 400/413/422, `invalid_output`, runaway) are never retried; a budget stop and cancellation are never retried. Nothing is cached before a step succeeds, so resume semantics are unchanged. |
| D10 | Retry options. | `TransientRetries` (default **3**, 0–10) and `RetryBackoffSeconds` (default **5, 20, 60**; the last step repeats; each 1–3,600; `int[]?` null by default because the binder appends to initialised arrays). Waits go through `ReplayRunnerContext.DelayAsync` (default `Task.Delay` on the context's `TimeProvider`; tests set `DelayOverride`). The generator's and the judges' in-call backoffs use the same delay, so tests never sleep. |
| D11 | Replay digest-merge timeout. | Live merges already allow **2 minutes** (`DigestMerger.MergeTimeout`), so "longer than live" needs more than 120 s: `DigestMergeTimeoutSeconds` default **300** (30–3,600). `DigestMerger` gets optional `mergeTimeout` and `TimeProvider` constructor parameters (defaults: the live 2 minutes, the system clock), so live compaction is unchanged. |
| D12 | Which cancellations are "requested". | In `ProcessClaimedMessageAsync`: `generationToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested` = barge-in, `/stop` or another abort → `Generation cancelled` at **Information**, the `Cancelled` reply outcome is recorded as before, and the turn ends normally (the session loop goes on to the next message). Shutdown (consumer token cancelled) still rethrows and the loop ends quietly. A cancellation nobody requested (neither token cancelled) still rethrows and stays an **Error** at the loop. `LogGenerationCancelled` moves from Warning to Information. |
| D13 | Where the original channel of a re-pointed task lives. | `subagent_tasks.origin_channel` (schema **v5**, additive migration; NULL = `parent_channel` is where it started). `RepointParent` sets `origin_channel = COALESCE(origin_channel, parent_channel)`, so the first channel survives repeated transfers. `SubagentTask.OriginChannel` → `AgentMessage.OriginChannelId` → `RunProvenance.OriginChannelId` (null = `ChannelId`) → `MessageEvents.ForInsert` records `origin = OriginChannelId ?? ChannelId` (the D21 mechanism). The run's `ChannelId` (event channel, erasure domain) is unchanged. |
| D14 | How working memory treats such a run. | `WorkingMemoryTriggerPolicy.ChannelFor` takes an optional `originChannelId`: a non-private origin never triggers an update. `ReadWorkingMemoryInputAsync` applies the D21 origin filter to `Normal` assistant rows too (not only `Proactive`): a recorded non-private origin is left out; a `Normal` row without an origin stays an ordinary row (never unverified). `ReplayExchangeBuilder` mirrors this so the replay keeps measuring what ships. |

## File structure

### New files

| File | Responsibility |
|---|---|
| `tests/Cortex.Contained.TestSupport/Cortex.Contained.TestSupport.csproj` | Shared test helpers (class library). |
| `tests/Cortex.Contained.TestSupport/TempDirectory.cs` | Unique temp directory, deleted on dispose; `Delete(path)` with retry and SQLite pool release. |
| `tests/Cortex.Contained.TestSupport/XunitDisposalGuard.cs` | Lists test classes xUnit v2 would never dispose. |
| `tests/Cortex.Contained.Agent.Host.Tests/Infrastructure/TempDirectoryTests.cs` | Proves `TempDirectory` deletes (also a database of a disposed pooled connection). |
| `tests/Cortex.Contained.{Agent.Host,Bridge,Channels.Voice,Channels.WebChat}.Tests/Infrastructure/TestClassDisposalTests.cs` | The disposal guard per project. |
| `tests/Cortex.Contained.Integration.Tests/TestHostStores.cs` | Disposes ready-made `SqliteStoreBase` singletons of test hosts. |
| `tests/Cortex.Contained.Agent.Host.Tests/Agent/AgentRuntimeTurnCancellationTests.cs` | Barge-in cancellation log level. |
| `src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayTransientRetry.cs` | Retry of one replay step on a transient failure. |
| `tests/Cortex.Contained.Agent.Host.Tests/Evaluation/Replay/ReplayTransientRetryTests.cs` | Its tests. |

### Modified files (by task)

| Task | Files |
|---|---|
| 1 | `src/…/Events/Grounding/ValueExtractor.cs`, `src/…/Events/Grounding/JsonEvidenceExtractor.cs`, `tests/…/Events/Grounding/GroundingTestKit.cs` |
| 2 | `Directory.Packages.props`, `cortex-contained.sln`, `tests/Cortex.Contained.Agent.Host.Tests/Cortex.Contained.Agent.Host.Tests.csproj` |
| 3 | the 91 Agent.Host test files of Appendix A |
| 4 | Bridge, Voice, WebChat test csproj files + the 8 files of Appendix A |
| 5 | 16 Agent.Host fixtures (Task 5 table) |
| 6 | 7 Bridge test files (Task 6) |
| 7 | `tests/Cortex.Contained.Integration.Tests/{Cortex.Contained.Integration.Tests.csproj, AgentHostFactory.cs, StorageEncryptionIntegrationTests.cs}` |
| 9 | `src/…/Agent/AgentRuntime.cs`, `tests/…/Agent/Context/ContextRuntimeHarness.cs` |
| 10 | `src/…/Evaluation/Replay/ReplayCorpus.cs`, `src/…/Evaluation/Replay/ReplayEvaluationApi.cs`, `src/Cortex.Contained.Contracts/Hub/IReplayEvaluationHub.cs`, `src/Cortex.Contained.Bridge/wwwroot/app.html`, `docs/replay-eval.md`, `docs/api-reference.md`, `tests/…/Evaluation/Replay/ReplayEvaluationApiTests.cs` |
| 11 | `src/…/Evaluation/Replay/ReplayOptions.cs`, `tests/…/Evaluation/Replay/ReplayOptionsTests.cs` |
| 13 | `src/…/Agent/Context/Digest/DigestMerger.cs`, `tests/…/Agent/Context/Digest/DigestMergerTests.cs` |
| 14 | `src/…/Evaluation/Replay/ReplayDigestReplayer.cs`, `src/…/Evaluation/Replay/ReplayWorkingMemoryTimeline.cs`, their tests |
| 15 | `src/…/Evaluation/Replay/ReplayEvaluationRunner.cs`, `src/…/Evaluation/Replay/ReplaySimulator.cs`, `tests/…/Evaluation/Replay/ReplayEvaluationRunnerTests.cs`, `docs/replay-eval.md` |
| 16 | `src/…/Agent/SubagentTask.cs`, `src/…/Agent/SubagentSessionStore.cs`, `tests/…/SubagentSessionStoreTests.cs`, `tests/…/SubagentSessionStoreMigrationTests.cs` |
| 17 | `src/…/Agent/AgentMessage.cs`, `src/…/Agent/SubagentExecutionCoordinator.cs`, `src/…/Events/RunProvenance.cs`, `src/…/Events/MessageEvents.cs`, `src/…/Storage/MessageStore.WorkingMemory.cs`, `tests/…/SubagentExecutionCoordinatorTests.cs`, `tests/…/Storage/MessageStoreWorkingMemoryTests.cs` |
| 18 | `src/…/WorkingMemory/WorkingMemoryTriggerPolicy.cs`, `src/…/Agent/AgentRuntime.cs`, `src/…/Evaluation/Replay/ReplayExchange.cs`, their tests |
| 19 | `docs/working-memory.md`, `docs/cross-channel-session-transfer.md`, `docs/replay-eval.md` |

(`src/…` = `src/Cortex.Contained.Agent.Host`, `tests/…` = `tests/Cortex.Contained.Agent.Host.Tests`.)

---

# Batch 1 — Test reliability

## Task 1: Grounding patterns get a 1-second backstop timeout (item 1)

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Events/Grounding/ValueExtractor.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Events/Grounding/JsonEvidenceExtractor.cs`
- Modify: `tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingTestKit.cs`

There is no deterministic failing test for a wall-clock stall (see "Why"); the kit change makes any recurrence name its cause, and Step 5 is the stress check.

- [ ] **Step 1: Make the test kit refuse a timed-out extraction**

Replace the body of `GroundingTestKit` (keep the file's `using` and namespace) with:

```csharp
/// <summary>Shared fixtures: Sunday 29 November 2026, 13:00 in Paris (UTC+1).</summary>
internal static class GroundingTestKit
{
    private const string TimedOut = "A grounding pattern hit its match timeout (a machine stall): the extracted values are incomplete.";

    public static readonly TimeZoneInfo Paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");

    public static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    public static ExtractionContext Context => new(Paris, Now);

    public static double Day(int year, int month, int day) => new DateOnly(year, month, day).DayNumber;

    public static ExtractedValue Single(string text) => Assert.Single(Values(text));

    /// <summary>The message-side values of <paramref name="text"/>; fails if a pattern timed out.</summary>
    public static IReadOnlyList<ExtractedValue> Values(string text)
    {
        var result = ValueExtractor.Extract(text, Context);
        Assert.False(result.TimedOut, TimedOut);
        return result.Values;
    }

    /// <summary>The evidence values of <paramref name="body"/>; fails if a pattern timed out.</summary>
    public static IReadOnlyList<EvidenceValue> Evidence(string body)
    {
        var outcome = JsonEvidenceExtractor.ExtractWithStatus(body, Context, maxValues: 500, maxChars: 1_048_576);
        Assert.False(outcome.TimedOut, TimedOut);
        return outcome.Values;
    }

    public static GroundingResult Check(string text, IReadOnlyList<EvidenceValue>? owner = null, bool partial = false, int maxSpans = 40, IReadOnlyList<(string Id, string Body)>? evidence = null) =>
        GroundingMatcher.Match(
            text,
            Values(text),
            owner ?? [],
            [.. (evidence ?? []).Select(e => new EvidenceItem(e.Id, Evidence(e.Body)))],
            maxSpans,
            partial);
}
```

- [ ] **Step 2: Run the grounding tests (still pass; behaviour unchanged)**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~Events.Grounding"`
Expected: PASS (235 tests).

- [ ] **Step 3: Widen the timeout in `ValueExtractor`**

Replace:

```csharp
    private const int RegexTimeoutMs = 100;
```

with:

```csharp
    /// <summary>
    /// Match timeout of every grounding pattern (also <see cref="JsonEvidenceExtractor"/>'s). A backstop against a
    /// pathological input only — the patterns are linear and the text is capped at <see cref="MaxTextChars"/>. The clock
    /// also runs while the first call JIT-compiles a generated matcher and while the thread is not scheduled, so a tight
    /// budget turns machine load into lost values (an observed 100 ms budget flaked under a full test run).
    /// </summary>
    internal const int RegexTimeoutMs = 1000;
```

- [ ] **Step 4: Use the same constant for the ISO-timestamp pattern**

In `JsonEvidenceExtractor.cs` replace:

```csharp
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}(?:[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?)?$", RegexOptions.CultureInvariant, 50)]
```

with:

```csharp
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}(?:[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?)?$", RegexOptions.CultureInvariant, ValueExtractor.RegexTimeoutMs)]
```

- [ ] **Step 5: Build and stress the grounding tests**

```powershell
dotnet build tests/Cortex.Contained.Agent.Host.Tests -v q
1..20 | ForEach-Object { dotnet test tests/Cortex.Contained.Agent.Host.Tests --no-build --filter "FullyQualifiedName~Events.Grounding" 2>&1 | Select-String 'Passed!|Failed!' }
```

Expected: 20 × `Passed!`. Then `dotnet test tests/Cortex.Contained.Agent.Host.Tests --no-build` — expected PASS.

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Events/Grounding/ValueExtractor.cs src/Cortex.Contained.Agent.Host/Events/Grounding/JsonEvidenceExtractor.cs tests/Cortex.Contained.Agent.Host.Tests/Events/Grounding/GroundingTestKit.cs
git commit -m "fix(grounding): a 1 s backstop regex timeout so machine load cannot drop values; tests name a timeout" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 2: Shared test support — `TempDirectory` and `XunitDisposalGuard` (item 2)

**Files:**
- Create: `tests/Cortex.Contained.TestSupport/Cortex.Contained.TestSupport.csproj`
- Create: `tests/Cortex.Contained.TestSupport/TempDirectory.cs`
- Create: `tests/Cortex.Contained.TestSupport/XunitDisposalGuard.cs`
- Create: `tests/Cortex.Contained.Agent.Host.Tests/Infrastructure/TempDirectoryTests.cs`
- Modify: `Directory.Packages.props`, `cortex-contained.sln`, `tests/Cortex.Contained.Agent.Host.Tests/Cortex.Contained.Agent.Host.Tests.csproj`

- [ ] **Step 1: Write the failing test**

`tests/Cortex.Contained.Agent.Host.Tests/Infrastructure/TempDirectoryTests.cs`:

```csharp
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.Agent.Host.Tests.Infrastructure;

public sealed class TempDirectoryTests
{
    [Fact]
    public void Dispose_DeletesTheDirectoryWithItsFilesAndSubdirectories()
    {
        var temp = new TempDirectory("temp-directory-tests");
        File.WriteAllText(temp.Combine("a.txt"), "a");
        File.WriteAllText(Path.Combine(temp.NewSubdirectory(), "b.txt"), "b");

        temp.Dispose();

        Assert.False(Directory.Exists(temp.Path));
    }

    [Fact]
    public void Dispose_DatabaseOfADisposedPooledConnection_IsDeletedToo()
    {
        var temp = new TempDirectory("temp-directory-tests");
        var database = temp.Combine("store.db");
        using (var connection = new SqliteConnection($"Data Source={database};Pooling=True"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE t (x INTEGER); INSERT INTO t VALUES (1);";
            command.ExecuteNonQuery();
        }

        temp.Dispose();

        Assert.False(Directory.Exists(temp.Path));
    }
}
```

(The second case is the SQLite pitfall: the disposed connection goes back to the pool and keeps the file open; a plain `Directory.Delete` throws `IOException` on Windows.)

- [ ] **Step 2: Run it to verify it fails**

Run: `dotnet build tests/Cortex.Contained.Agent.Host.Tests -v q`
Expected: FAIL — `CS0246: The type or namespace name 'TempDirectory' could not be found`.

- [ ] **Step 3: Create the project**

`tests/Cortex.Contained.TestSupport/Cortex.Contained.TestSupport.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <!-- Shared test helpers (not a test project: the name does not end in .Tests). Properties come from Directory.Build.props. -->

  <PropertyGroup>
    <IsPackable>false</IsPackable>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.Data.Sqlite.Core" />
    <PackageReference Include="xunit.extensibility.core" />
  </ItemGroup>

</Project>
```

In `Directory.Packages.props`, right after `<PackageVersion Include="xunit" Version="2.9.3" />`, add:

```xml
    <PackageVersion Include="xunit.extensibility.core" Version="2.9.3" />
```

`tests/Cortex.Contained.TestSupport/TempDirectory.cs`:

```csharp
using Microsoft.Data.Sqlite;

namespace Cortex.Contained.TestSupport;

/// <summary>
/// A uniquely named directory under the system temp folder (<c>&lt;prefix&gt;-&lt;32 hex&gt;</c>), deleted with everything in
/// it on <see cref="Dispose"/>. <see cref="Delete"/> retries while files are still held: after the first failure it
/// clears the SQLite connection pools (a disposed pooled connection keeps its file open), then waits 50, 100, 200, 400
/// and 800 ms between tries. A directory that still cannot be deleted is left behind instead of failing the test.
/// </summary>
public sealed class TempDirectory : IDisposable
{
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMilliseconds(50),
        TimeSpan.FromMilliseconds(100),
        TimeSpan.FromMilliseconds(200),
        TimeSpan.FromMilliseconds(400),
        TimeSpan.FromMilliseconds(800),
    ];

    /// <summary>Creates <c>%TEMP%/&lt;prefix&gt;-&lt;guid&gt;</c>.</summary>
    /// <param name="prefix">Names the owner, e.g. <c>outbox</c>; shows up in leak reports.</param>
    public TempDirectory(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        this.Path = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}")).FullName;
    }

    /// <summary>Full path of the directory; it exists until <see cref="Dispose"/>.</summary>
    public string Path { get; }

    /// <summary>A path inside the directory (not created).</summary>
    public string Combine(params string[] parts) => System.IO.Path.Combine([this.Path, .. parts]);

    /// <summary>Creates a new uniquely named subdirectory and returns its full path.</summary>
    public string NewSubdirectory() => Directory.CreateDirectory(this.Combine(Guid.NewGuid().ToString("N"))).FullName;

    /// <summary>Deletes the directory (see <see cref="Delete"/>).</summary>
    public void Dispose() => Delete(this.Path);

    /// <summary>Deletes <paramref name="path"/> and everything in it, retrying as the class describes; true when it is gone.</summary>
    public static bool Delete(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == RetryDelays.Length)
                {
                    return false;
                }

                if (attempt == 0)
                {
                    SqliteConnection.ClearAllPools();
                }

                Thread.Sleep(RetryDelays[attempt]);
            }
        }
    }
}
```

`tests/Cortex.Contained.TestSupport/XunitDisposalGuard.cs`:

```csharp
using System.Reflection;
using Xunit;

namespace Cortex.Contained.TestSupport;

/// <summary>
/// xUnit v2 disposes a test class only through <see cref="IDisposable"/> and <see cref="IAsyncLifetime"/>: an
/// <see cref="IAsyncDisposable.DisposeAsync"/> is never called, so the cleanup it holds (closing stores, deleting temp
/// directories, stopping runtimes) silently never runs.
/// </summary>
public static class XunitDisposalGuard
{
    /// <summary>
    /// Full names of the test classes of <paramref name="assembly"/> (a public instance method carries
    /// <see cref="FactAttribute"/> or <see cref="TheoryAttribute"/>) that implement <see cref="IAsyncDisposable"/>
    /// without <see cref="IAsyncLifetime"/>, sorted.
    /// </summary>
    public static IReadOnlyList<string> UndisposedTestClasses(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return
        [
            .. assembly.GetTypes()
                .Where(type => type is { IsClass: true, IsAbstract: false }
                    && typeof(IAsyncDisposable).IsAssignableFrom(type)
                    && !typeof(IAsyncLifetime).IsAssignableFrom(type)
                    && type.GetMethods(BindingFlags.Public | BindingFlags.Instance).Any(method => method.IsDefined(typeof(FactAttribute), inherit: true)))
                .Select(type => type.FullName ?? type.Name)
                .Order(StringComparer.Ordinal),
        ];
    }
}
```

Register and reference it:

```powershell
dotnet sln cortex-contained.sln add tests\Cortex.Contained.TestSupport\Cortex.Contained.TestSupport.csproj --solution-folder tests
dotnet add tests\Cortex.Contained.Agent.Host.Tests reference tests\Cortex.Contained.TestSupport
```

In `tests/Cortex.Contained.Agent.Host.Tests/Cortex.Contained.Agent.Host.Tests.csproj`, add to the `<ItemGroup>` with the `<Using … />` items:

```xml
    <Using Include="Cortex.Contained.TestSupport" />
```

- [ ] **Step 4: Run the tests to verify they pass**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~TempDirectoryTests"`
Expected: PASS (2 tests).

- [ ] **Step 5: Commit**

```powershell
git add Directory.Packages.props cortex-contained.sln tests/Cortex.Contained.TestSupport tests/Cortex.Contained.Agent.Host.Tests/Cortex.Contained.Agent.Host.Tests.csproj tests/Cortex.Contained.Agent.Host.Tests/Infrastructure/TempDirectoryTests.cs
git commit -m "test(support): shared TempDirectory (retrying, SQLite-aware delete) and xUnit disposal guard" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 3: Agent.Host test classes are disposed by xUnit (item 2, cause 1)

**Files:**
- Create: `tests/Cortex.Contained.Agent.Host.Tests/Infrastructure/TestClassDisposalTests.cs`
- Modify: the 91 Agent.Host files of Appendix A (one bridge per listed class)

- [ ] **Step 1: Write the failing guard test**

`tests/Cortex.Contained.Agent.Host.Tests/Infrastructure/TestClassDisposalTests.cs`:

```csharp
namespace Cortex.Contained.Agent.Host.Tests.Infrastructure;

public sealed class TestClassDisposalTests
{
    [Fact]
    public void AsyncDisposableTestClasses_AlsoImplementIAsyncLifetime_SoXunitDisposesThem()
    {
        Assert.Empty(XunitDisposalGuard.UndisposedTestClasses(typeof(TestClassDisposalTests).Assembly));
    }
}
```

- [ ] **Step 2: Run it to verify it fails**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~TestClassDisposalTests"`
Expected: FAIL — `Assert.Empty() Failure: Collection was not empty`, listing the 91 classes of Appendix A (e.g. `Cortex.Contained.Agent.Host.Tests.MessageStoreTests`).

- [ ] **Step 3: Bridge every listed class**

Run from the repository root (PowerShell). The script adds `IAsyncLifetime` to the base list of every class named `…Tests` in a file with `[Fact]`/`[Theory]` whose base list has `IAsyncDisposable` but not `IAsyncLifetime`, and inserts the two explicit members right before that class's first `public [async] ValueTask DisposeAsync()`. It keeps the file's line endings and BOM.

```powershell
$bridge = {
    param([string] $TestsRoot)
    $classPattern = '(?s)(?<decl>\bclass\s+(?<name>\w+Tests)\s*(?:<[^>]*>)?\s*:\s*(?<bases>[^{]*?))\{'
    $changed = @()
    foreach ($file in Get-ChildItem -Path $TestsRoot -Recurse -Filter *.cs | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' }) {
        $text = [IO.File]::ReadAllText($file.FullName)
        if ($text -notmatch '\[(Fact|Theory)') { continue }
        $offset = 0
        $edited = $false
        while ($true) {
            $m = [regex]::Match($text.Substring($offset), $classPattern)
            if (-not $m.Success) { break }
            $start = $offset + $m.Index
            $bases = $m.Groups['bases'].Value
            $next = $start + $m.Length
            if ($bases -match '\bIAsyncDisposable\b' -and $bases -notmatch '\bIAsyncLifetime\b') {
                $basesStart = $start + $m.Groups['bases'].Index - $m.Index
                $newBases = [regex]::Replace($bases, '\bIAsyncDisposable\b', 'IAsyncDisposable, IAsyncLifetime', 1)
                $text = $text.Substring(0, $basesStart) + $newBases + $text.Substring($basesStart + $bases.Length)
                $next += $newBases.Length - $bases.Length
                $dispose = [regex]::Match($text.Substring($next), '(?m)^(?<indent>[ \t]*)public (?:async )?ValueTask DisposeAsync\(\)')
                if (-not $dispose.Success) { throw "No DisposeAsync after class $($m.Groups['name'].Value) in $($file.FullName)" }
                $at = $next + $dispose.Index
                $indent = $dispose.Groups['indent'].Value
                $bridgeText = "${indent}Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;`r`n`r`n${indent}Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();`r`n`r`n"
                if ($text -notmatch "`r`n") { $bridgeText = $bridgeText -replace "`r`n", "`n" }
                $text = $text.Substring(0, $at) + $bridgeText + $text.Substring($at)
                $next = $at + $bridgeText.Length + $dispose.Length
                $edited = $true
                $changed += "$($file.FullName.Substring($TestsRoot.Length).TrimStart('\'))::$($m.Groups['name'].Value)"
            }
            $offset = $next
        }
        if ($edited) {
            $bytes = [IO.File]::ReadAllBytes($file.FullName)
            $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
            [IO.File]::WriteAllText($file.FullName, $text, (New-Object System.Text.UTF8Encoding($bom)))
        }
    }
    $changed | Sort-Object
    "$($changed.Count) test classes bridged"
}
& $bridge -TestsRoot (Resolve-Path tests\Cortex.Contained.Agent.Host.Tests).Path
```

Expected last line: `91 test classes bridged`, and the list equals Appendix A's Agent.Host part. A bridged class looks like this (`MessageStoreTests`):

```csharp
public class MessageStoreTests : IAsyncDisposable, IAsyncLifetime
{
    // … fields and constructor unchanged …

    Task IAsyncLifetime.InitializeAsync() => Task.CompletedTask;

    Task IAsyncLifetime.DisposeAsync() => this.DisposeAsync().AsTask();

    public async ValueTask DisposeAsync()
    {
        // … unchanged …
    }
```

- [ ] **Step 4: Build, run the guard and the whole project**

Run: `dotnet build tests/Cortex.Contained.Agent.Host.Tests -v q` — Expected: 0 errors.
Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --no-build`
Expected: PASS (every test, including the guard). The disposals that now run were validated while planning: 5,057/5,057 passed.

- [ ] **Step 5: Measure**

Run: `Measure-TempLeaks tests\Cortex.Contained.Agent.Host.Tests`
Expected: `leaked:` at most ~13 (only `cortex-voiceprint-tests-*`, `subagent-shutdown-*`, `subagent-store-tests-*`, `todo-store-tests-*` — fixed in Task 5); before this task ~810.

- [ ] **Step 6: Commit**

```powershell
git add tests/Cortex.Contained.Agent.Host.Tests
git commit -m "test(agent): xUnit disposes the IAsyncDisposable test classes (IAsyncLifetime bridge + guard)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 4: Bridge, Voice and WebChat test classes are disposed too (item 2, cause 1)

**Files:**
- Modify: `tests/Cortex.Contained.Bridge.Tests/Cortex.Contained.Bridge.Tests.csproj`, `tests/Cortex.Contained.Channels.Voice.Tests/Cortex.Contained.Channels.Voice.Tests.csproj`, `tests/Cortex.Contained.Channels.WebChat.Tests/Cortex.Contained.Channels.WebChat.Tests.csproj`
- Create: `tests/Cortex.Contained.Bridge.Tests/Infrastructure/TestClassDisposalTests.cs`, `tests/Cortex.Contained.Channels.Voice.Tests/Infrastructure/TestClassDisposalTests.cs`, `tests/Cortex.Contained.Channels.WebChat.Tests/Infrastructure/TestClassDisposalTests.cs`
- Modify: the 8 Bridge/Voice/WebChat files of Appendix A

- [ ] **Step 1: Reference TestSupport and add the global using**

```powershell
foreach ($p in 'Cortex.Contained.Bridge.Tests','Cortex.Contained.Channels.Voice.Tests','Cortex.Contained.Channels.WebChat.Tests') {
    dotnet add "tests\$p" reference tests\Cortex.Contained.TestSupport
}
```

In each of the three csproj files add `<Using Include="Cortex.Contained.TestSupport" />` next to `<Using Include="Xunit" />`.

- [ ] **Step 2: Write the three failing guard tests**

`tests/Cortex.Contained.Bridge.Tests/Infrastructure/TestClassDisposalTests.cs`:

```csharp
namespace Cortex.Contained.Bridge.Tests.Infrastructure;

public sealed class TestClassDisposalTests
{
    [Fact]
    public void AsyncDisposableTestClasses_AlsoImplementIAsyncLifetime_SoXunitDisposesThem()
    {
        Assert.Empty(XunitDisposalGuard.UndisposedTestClasses(typeof(TestClassDisposalTests).Assembly));
    }
}
```

The Voice and WebChat files are identical except for the namespace: `Cortex.Contained.Channels.Voice.Tests.Infrastructure` and `Cortex.Contained.Channels.WebChat.Tests.Infrastructure`.

- [ ] **Step 3: Run them to verify they fail**

```powershell
foreach ($p in 'Cortex.Contained.Bridge.Tests','Cortex.Contained.Channels.Voice.Tests','Cortex.Contained.Channels.WebChat.Tests') {
    dotnet test "tests\$p" --filter "FullyQualifiedName~TestClassDisposalTests" 2>&1 | Select-String 'Passed!|Failed!'
}
```

Expected: 3 × `Failed!` (Bridge lists 5 classes, Voice 1, WebChat 2 — Appendix A).

- [ ] **Step 4: Bridge them**

Define `$bridge` exactly as in Task 3 Step 3 (same script block), then:

```powershell
foreach ($p in 'Cortex.Contained.Bridge.Tests','Cortex.Contained.Channels.Voice.Tests','Cortex.Contained.Channels.WebChat.Tests') {
    & $bridge -TestsRoot (Resolve-Path "tests\$p").Path
}
```

Expected: `5 test classes bridged`, `1 test classes bridged`, `2 test classes bridged`.

- [ ] **Step 5: Run the three projects**

```powershell
foreach ($p in 'Cortex.Contained.Bridge.Tests','Cortex.Contained.Channels.Voice.Tests','Cortex.Contained.Channels.WebChat.Tests') {
    dotnet test "tests\$p" 2>&1 | Select-String 'Passed!|Failed!'
}
```

Expected: 3 × `Passed!`.

- [ ] **Step 6: Commit**

```powershell
git add tests/Cortex.Contained.Bridge.Tests tests/Cortex.Contained.Channels.Voice.Tests tests/Cortex.Contained.Channels.WebChat.Tests
git commit -m "test(bridge,channels): xUnit disposes the IAsyncDisposable test classes (IAsyncLifetime bridge + guard)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 5: Agent.Host fixtures delete through `TempDirectory` (item 2, causes 2 and 3)

**Files:** the 16 fixtures below (all under `tests/Cortex.Contained.Agent.Host.Tests/`).

- [ ] **Step 1: Measure the failing state**

```powershell
dotnet build tests/Cortex.Contained.Agent.Host.Tests -v q
Measure-TempLeaks tests\Cortex.Contained.Agent.Host.Tests "FullyQualifiedName~SubagentSessionStoreTests|FullyQualifiedName~SqliteTodoStoreTests|FullyQualifiedName~SqliteVoiceprintStoreTests|FullyQualifiedName~SubagentExecutionCoordinatorShutdownTests"
```

Expected: `leaked:` > 0 (`subagent-store-tests-*`, `todo-store-tests-*`, `cortex-voiceprint-tests-*`, `subagent-shutdown-*`).

- [ ] **Step 2: Replace each best-effort delete with `TempDirectory.Delete`**

In each file replace the exact old text with the new text (one occurrence each; the global using from Task 2 resolves `TempDirectory`):

| File | Old | New |
|---|---|---|
| `SubagentSessionStoreTests.cs` | `try { Directory.Delete(_tempDir, recursive: true); } catch { /* cleanup best-effort */ }` | `TempDirectory.Delete(_tempDir);` |
| `TodoStoreTests.cs` | `try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }` | `TempDirectory.Delete(_tempDir);` |
| `SchedulerServiceTests.cs` | `try { Directory.Delete(_tempDir, recursive: true); } catch { /* cleanup best-effort */ }` | `TempDirectory.Delete(_tempDir);` |
| `MessageStoreTests.cs` | `try { Directory.Delete(_tempDir, recursive: true); } catch { /* best effort */ }` | `TempDirectory.Delete(_tempDir);` |
| `Storage/MessageStoreOutboxTests.cs` | `try { Directory.Delete(this.dir, recursive: true); } catch { /* best effort */ }` | `TempDirectory.Delete(this.dir);` |
| `Outbound/OutboxTestKit.cs` | `try { Directory.Delete(this.dir, recursive: true); } catch { /* best effort */ }` | `TempDirectory.Delete(this.dir);` |
| `History/HistoryHarness.cs` | `try { Directory.Delete(this.Root, recursive: true); } catch { /* best effort */ }` | `TempDirectory.Delete(this.Root);` |
| `Evaluation/Frozen/FrozenCorpusRunTests.cs` | `try { Directory.Delete(this.root, recursive: true); } catch (IOException) { /* best effort */ }` | `TempDirectory.Delete(this.root);` |
| `Evaluation/Frozen/EvalCorpusCliTests.cs` | `try { Directory.Delete(this.root, recursive: true); } catch (IOException) { /* best effort */ }` | `TempDirectory.Delete(this.root);` |
| `Events/StorageReadinessTests.cs` | `try { Directory.Delete(this.root, recursive: true); } catch { /* best effort */ }` | `TempDirectory.Delete(this.root);` |
| `Reranking/HistoryRerankEvalTests.cs` | `try { Directory.Delete(this.root, recursive: true); } catch { /* best effort */ }` | `TempDirectory.Delete(this.root);` |

Multi-line ones:

`Consolidation/ConsolidationTestKit.cs` (`TempMessageStore.DisposeAsync`) — replace

```csharp
        try
        {
            Directory.Delete(this.dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
```

with `        TempDirectory.Delete(this.dir);`

`Memory/MemoryKeywordIndexTests.cs` (`Dispose`) — replace

```csharp
        try
        {
            Directory.Delete(this.directory, recursive: true);
        }
        catch (IOException)
        {
            // best effort: a pooled handle may still be closing
        }
```

with `        TempDirectory.Delete(this.directory);`

`Coding/CodingAgentSessionStoreTests.cs` (`Dispose`) — replace

```csharp
        try
        {
            Directory.Delete(this.tempRoot, recursive: true);
        }
        catch
        {
            // ignore
        }
```

with `        TempDirectory.Delete(this.tempRoot);`

`SpeakerId/SqliteVoiceprintStoreTests.cs` (`Dispose`) — replace

```csharp
        try
        {
            Directory.Delete(this.tempDir, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
```

with `        TempDirectory.Delete(this.tempDir);`

- [ ] **Step 3: Make `SubagentExecutionCoordinatorShutdownTests` dispose its store**

Replace everything from `public class SubagentExecutionCoordinatorShutdownTests` to the end of `SubagentExecutionCoordinatorShutdownTests.cs` (keep the usings, namespace and the class XML doc) with:

```csharp
public sealed class SubagentExecutionCoordinatorShutdownTests : IDisposable
{
    private readonly TempDirectory temp = new("subagent-shutdown");
    private readonly SubagentSessionStore store;

    public SubagentExecutionCoordinatorShutdownTests()
    {
        this.store = new SubagentSessionStore(this.temp.Path, NullLogger<SubagentSessionStore>.Instance);
    }

    public void Dispose()
    {
        this.store.Dispose();
        this.temp.Dispose();
    }

    private SubagentExecutionCoordinator NewCoordinator()
    {
        var registry = new SubagentRunnerRegistry(2, NullLogger<SubagentRunnerRegistry>.Instance);
        var executor = Substitute.For<ISubagentExecutor>();
        var channel = new AgentMessageChannel();

        return new SubagentExecutionCoordinator(
            this.store,
            registry,
            executor,
            _ => new SubagentRunner(
                Substitute.For<ILlmClient>(),
                new ToolRegistry([], new ActiveChannelStore(), NullLogger<ToolRegistry>.Instance),
                10,
                NullLogger<SubagentRunner>.Instance),
            new SubagentMessageRouter(channel, registry, NullLogger<SubagentMessageRouter>.Instance),
            NullLogger<SubagentExecutionCoordinator>.Instance,
            TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task StopAsync_AfterDispose_DoesNotThrow()
    {
        // The container disposing the singleton before the host finishes stopping it is a real
        // ordering, not a contrived one — this is exactly what WebApplicationFactory teardown does.
        var coordinator = this.NewCoordinator();
        await coordinator.StartAsync(CancellationToken.None);

        coordinator.Dispose();

        await coordinator.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StopAsync_CalledTwice_DoesNotThrow()
    {
        var coordinator = this.NewCoordinator();
        await coordinator.StartAsync(CancellationToken.None);

        await coordinator.StopAsync(CancellationToken.None);
        await coordinator.StopAsync(CancellationToken.None);

        coordinator.Dispose();
    }

    [Fact]
    public async Task Dispose_CalledTwice_DoesNotThrow()
    {
        var coordinator = this.NewCoordinator();
        await coordinator.StartAsync(CancellationToken.None);
        await coordinator.StopAsync(CancellationToken.None);

        coordinator.Dispose();
        coordinator.Dispose();
    }

    [Fact]
    public async Task StopAsync_WithoutStart_DoesNotThrow()
    {
        // Shutdown can run after a startup failure, before StartAsync ever created the source.
        var coordinator = this.NewCoordinator();

        await coordinator.StopAsync(CancellationToken.None);
        coordinator.Dispose();
    }
}
```

- [ ] **Step 4: Build and measure the whole project**

```powershell
dotnet build tests/Cortex.Contained.Agent.Host.Tests -v q
Measure-TempLeaks tests\Cortex.Contained.Agent.Host.Tests
```

Expected: `Passed!` and `leaked: 0 []` (validated while planning: 0 leaked, 5,060 passed).

- [ ] **Step 5: Commit**

```powershell
git add tests/Cortex.Contained.Agent.Host.Tests
git commit -m "test(agent): fixtures release SQLite handles before deleting their temp directories" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 6: Bridge tests that never cleaned up (item 2, cause 4)

**Files (all under `tests/Cortex.Contained.Bridge.Tests/`):** `AuthTests.cs`, `SecurityTests.cs`, `Coding/CodaSessionManagerTests.cs`, `Coding/CodingFoldersEndpointsTests.cs`, `Coding/CodingFoldersStoreTests.cs`, `Coding/CodingHubBinderRoutingTests.cs`, `Storage/JsonFileSettingsStoreTests.cs`

- [ ] **Step 1: Measure the failing state**

```powershell
dotnet build tests/Cortex.Contained.Bridge.Tests -v q
Measure-TempLeaks tests\Cortex.Contained.Bridge.Tests
```

Expected: `leaked:` ~17 (`cortex-test-*`) and `random-named:` ~37 (35 of them from `Directory.CreateTempSubdirectory()`).

- [ ] **Step 2: `AuthTests.cs` — both classes own a `TempDirectory`**

Replace

```csharp
public class SessionManagerTests
{
    private readonly SecretManager _secretManager;
```

with

```csharp
public sealed class SessionManagerTests : IDisposable
{
    private readonly TempDirectory temp = new("cortex-test");
    private readonly SecretManager _secretManager;
```

and

```csharp
public class CortexSessionAuthHandlerTests
{
    private readonly SessionManager _sessionManager;
```

with

```csharp
public sealed class CortexSessionAuthHandlerTests : IDisposable
{
    private readonly TempDirectory temp = new("cortex-test");
    private readonly SessionManager _sessionManager;
```

In both constructors replace

```csharp
        var tempDir = Path.Combine(Path.GetTempPath(), "cortex-test-" + Guid.NewGuid().ToString("N"));
```

with

```csharp
        var tempDir = this.temp.Combine("data");
```

and add right after each constructor:

```csharp

    public void Dispose() => this.temp.Dispose();
```

- [ ] **Step 3: `SecurityTests.cs` — `SecretManagerTests` cleans up even when a test fails**

Replace `public class SecretManagerTests` with `public sealed class SecretManagerTests : IDisposable`, and replace

```csharp
    private void Cleanup()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
```

with

```csharp
    public void Dispose() => this.Cleanup();

    private void Cleanup() => TempDirectory.Delete(_tempDir);
```

- [ ] **Step 4: `CreateTempSubdirectory` sites use the class's `TempDirectory`**

`Coding/CodaSessionManagerTests.cs` — replace

```csharp
public sealed class CodaSessionManagerCeilingTests
{
    private static CodingFoldersStore NewStore()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
```

with

```csharp
public sealed class CodaSessionManagerCeilingTests : IDisposable
{
    private readonly TempDirectory temp = new("coda-ceiling");

    public void Dispose() => this.temp.Dispose();

    private CodingFoldersStore NewStore()
    {
        var dir = this.temp.NewSubdirectory();
```

then replace the remaining 7 occurrences of `Directory.CreateTempSubdirectory().FullName` in that class with `this.temp.NewSubdirectory()`.

`Coding/CodingFoldersEndpointsTests.cs` — replace

```csharp
public sealed class CodingFoldersEndpointsTests
{
```

with

```csharp
public sealed class CodingFoldersEndpointsTests : IDisposable
{
    private readonly TempDirectory temp = new("coding-folders-endpoints");

    public void Dispose() => this.temp.Dispose();

```

and all 5 occurrences of `Directory.CreateTempSubdirectory().FullName` with `this.temp.NewSubdirectory()` (the two `Path.GetTempFileName()` sites already delete in `finally`).

`Coding/CodingFoldersStoreTests.cs` — replace

```csharp
public sealed class CodingFoldersStoreTests
{
    private static CodingFoldersStore NewStore() =>
        new(Path.Combine(Directory.CreateTempSubdirectory().FullName, "coding-folders.json"));
```

with

```csharp
public sealed class CodingFoldersStoreTests : IDisposable
{
    private readonly TempDirectory temp = new("coding-folders-store");

    public void Dispose() => this.temp.Dispose();

    private CodingFoldersStore NewStore() =>
        new(Path.Combine(this.temp.NewSubdirectory(), "coding-folders.json"));
```

and the 3 remaining `Directory.CreateTempSubdirectory().FullName` with `this.temp.NewSubdirectory()`.

`Storage/JsonFileSettingsStoreTests.cs` — replace

```csharp
public sealed class JsonFileSettingsStoreTests
{
```

with

```csharp
public sealed class JsonFileSettingsStoreTests : IDisposable
{
    private readonly TempDirectory temp = new("json-settings-store");

    public void Dispose() => this.temp.Dispose();

```

replace `    private static TestStore NewStore(out string path)` with `    private TestStore NewStore(out string path)`, and both `Directory.CreateTempSubdirectory().FullName` with `this.temp.NewSubdirectory()`.

`Coding/CodingHubBinderRoutingTests.cs` (`GetSessionTenantIdTests` already deletes `this.tempRoot`) — replace

```csharp
    private static CodaSession MakeSession(string sessionId, string tenantId)
    {
        var workDir = Directory.CreateTempSubdirectory().FullName;
```

with

```csharp
    private CodaSession MakeSession(string sessionId, string tenantId)
    {
        var workDir = Directory.CreateDirectory(Path.Combine(this.tempRoot, "work", Guid.NewGuid().ToString("N"))).FullName;
```

- [ ] **Step 5: Build and measure**

```powershell
dotnet build tests/Cortex.Contained.Bridge.Tests -v q
Measure-TempLeaks tests\Cortex.Contained.Bridge.Tests
```

Expected: `Passed!`, `leaked: 0 []`, `random-named:` ≤ 2 (validated while planning: 2,140 passed, 0 leaked, 2 toolchain directories).

- [ ] **Step 6: Commit**

```powershell
git add tests/Cortex.Contained.Bridge.Tests
git commit -m "test(bridge): fixtures that created temp directories now delete them" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 7: Integration hosts delete their directories (item 2, cause 4)

**Files:**
- Create: `tests/Cortex.Contained.Integration.Tests/TestHostStores.cs`
- Modify: `tests/Cortex.Contained.Integration.Tests/Cortex.Contained.Integration.Tests.csproj`, `AgentHostFactory.cs`, `StorageEncryptionIntegrationTests.cs`

- [ ] **Step 1: Measure the failing state**

```powershell
dotnet build tests/Cortex.Contained.Integration.Tests -v q
Measure-TempLeaks tests\Cortex.Contained.Integration.Tests
```

Expected: `integration nested:` 4–5 (one per `AgentHostFactory` host plus the `enc-*` root, each still holding `state/maintenance/maintenance.db`).

- [ ] **Step 2: Reference TestSupport**

```powershell
dotnet add tests\Cortex.Contained.Integration.Tests reference tests\Cortex.Contained.TestSupport
```

Add `<Using Include="Cortex.Contained.TestSupport" />` next to `<Using Include="Xunit" />` in the csproj.

- [ ] **Step 3: Collect the stores the container never disposes**

`tests/Cortex.Contained.Integration.Tests/TestHostStores.cs`:

```csharp
using Cortex.Contained.Agent.Host.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;

namespace Cortex.Contained.Integration.Tests;

/// <summary>
/// Single-connection stores that Program registers as ready-made instances (<c>AddSingleton(new …)</c>, e.g. the
/// maintenance store): the container never disposes those, so their database files stay open after a test host
/// stops and its directory cannot be deleted. A factory collects them from every host it builds and disposes them
/// once the hosts have stopped.
/// </summary>
internal sealed class TestHostStores
{
    private readonly List<SqliteStoreBase> stores = [];
    private readonly Lock sync = new();

    /// <summary>Remembers the ready-made stores of the host <paramref name="builder"/> builds.</summary>
    public void CollectFrom(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services =>
        {
            lock (this.sync)
            {
                this.stores.AddRange(services.Where(d => !d.IsKeyedService).Select(d => d.ImplementationInstance).OfType<SqliteStoreBase>());
            }
        });

    /// <summary>Disposes every collected store (call after the hosts stopped).</summary>
    public void DisposeAll()
    {
        lock (this.sync)
        {
            foreach (var store in this.stores)
            {
                store.Dispose();
            }

            this.stores.Clear();
        }
    }
}
```

- [ ] **Step 4: `AgentHostFactory` — one `TempDirectory` per host, deleted on dispose**

In `AgentHostFactory.cs`, add the fields after `TestHubToken`:

```csharp

    private readonly List<TempDirectory> roots = [];
    private readonly TestHostStores stores = new();
```

Replace

```csharp
        var tempRoot = Path.Combine(Path.GetTempPath(), "cortex-integration-tests", Guid.NewGuid().ToString("N"));
        var tempDataPath = Path.Combine(tempRoot, "data");
        var tempStatePath = Path.Combine(tempRoot, "state");
```

with

```csharp
        // WithWebHostBuilder builds further hosts through this method: each gets its own directory.
        var root = new TempDirectory("cortex-integration-tests");
        lock (this.roots)
        {
            this.roots.Add(root);
        }

        var tempDataPath = root.Combine("data");
        var tempStatePath = root.Combine("state");
```

and replace the end of `ConfigureWebHost`

```csharp
        builder.UseSetting("CORTEX_STATE_PATH", tempStatePath);
    }
```

with

```csharp
        builder.UseSetting("CORTEX_STATE_PATH", tempStatePath);
        this.stores.CollectFrom(builder);
    }

    /// <summary>Stops the hosts (derived ones too), closes the stores the container does not dispose, then deletes the directories.</summary>
    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        this.stores.DisposeAll();
        lock (this.roots)
        {
            foreach (var root in this.roots)
            {
                root.Dispose();
            }

            this.roots.Clear();
        }
    }
```

(One directory per `ConfigureWebHost` call matters: `TransferSessionIntegrationTests` builds a derived host with `WithWebHostBuilder`; sharing one directory between the base and the derived host made `EndToEnd_TransferAttemptsProactiveDispatch_ViaRealDiGraph` fail while planning. `WebApplicationFactory.Dispose()` calls the virtual `DisposeAsync`, so both disposal paths reach the override.)

- [ ] **Step 5: `StorageEncryptionIntegrationTests` — close the store, retrying delete**

Replace

```csharp
        try { Directory.Delete(this.root, recursive: true); } catch (IOException) { /* best effort */ }
```

with

```csharp
        TempDirectory.Delete(this.root);
```

Replace

```csharp
    private sealed class StorageHostFactory(string root) : WebApplicationFactory<AgentHub>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
```

with

```csharp
    private sealed class StorageHostFactory(string root) : WebApplicationFactory<AgentHub>
    {
        private readonly TestHostStores stores = new();

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            this.stores.DisposeAll();
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
```

and replace

```csharp
            Directory.CreateDirectory(Path.Combine(root, "state"));
        }
```

with

```csharp
            Directory.CreateDirectory(Path.Combine(root, "state"));
            this.stores.CollectFrom(builder);
        }
```

- [ ] **Step 6: Build and measure**

```powershell
dotnet build tests/Cortex.Contained.Integration.Tests -v q
Measure-TempLeaks tests\Cortex.Contained.Integration.Tests
```

Expected: `Passed!` (20 tests), `leaked: 0 []`, `integration nested: 0` (validated while planning).

- [ ] **Step 7: Commit**

```powershell
git add tests/Cortex.Contained.Integration.Tests
git commit -m "test(integration): test hosts close their ready-made stores and delete their directories" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 8: Verify Batch 1 across every test project

**Files:** none.

- [ ] **Step 1: Build the solution**

Run: `dotnet build cortex-contained.sln -v q` — Expected: 0 warnings, 0 errors.

- [ ] **Step 2: Measure every `*.Tests` project**

```powershell
foreach ($project in Get-ChildItem tests -Directory -Filter '*.Tests') {
    "== $($project.Name)"
    Measure-TempLeaks $project.FullName
}
```

Expected for every project: `Passed!`, `leaked: 0 []`, `random-named:` ≤ 2, `integration nested: 0`. (Before Batch 1: Agent.Host ~810, Bridge ~17 + ~35 random-named, Integration 4–5.)

- [ ] **Step 3: Stress the two formerly flaky tests in a loaded full run**

Run twice: `dotnet test cortex-contained.sln --no-build --filter "FullyQualifiedName!~Evals"` — Expected: PASS both times.

- [ ] **Step 4: Tell the owner the one-off cleanup command (do not run it)**

Existing leftovers stay until the owner removes them. Report this command (it only touches top-level `%TEMP%` directories with the prefixes these test runs used, older than two hours, plus the old nested integration folder):

```powershell
$t = [IO.Path]::GetTempPath()
$prefixes = 'agent-history','agent-memsrc','consolidation','cortex-scheduler-tests','cortex-test','cortex-voiceprint-tests','deliveries','delivery-report','delivery-tests','digests','eas-test','eval-corpus','eventlog','frozen','history-eval','history-harness','history-label','history-list-tool','history-read-tool','history-rerank-eval','hub-ready','index-enc','label-cli','memory-kw','mi','msgstore-bulk-tests','msgstore-events','msgstore-journal','msgstore-tests','night','notify-control','outbox','package','purge-events','quarantine','reply-outcome','reply-sends','review','smoke','srclookup','storage-ready','sub-completion','sub-redeliver','subagent-shutdown','subagent-store-tests','todo-store-tests','tool-events','transfer-tool-tests','wm'
$cutoff = (Get-Date).AddHours(-2)
Get-ChildItem $t -Directory | Where-Object { $_.LastWriteTime -lt $cutoff -and $_.Name -match ('^(' + (($prefixes | ForEach-Object { [regex]::Escape($_) }) -join '|') + ')(-[a-z0-9-]+)?-[0-9a-f]{8,32}$') } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
Get-ChildItem (Join-Path $t 'cortex-integration-tests') -Directory -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -lt $cutoff } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
```

No commit (nothing changed).

---

# Batch 2 — Behaviour fixes

## Task 9: A barge-in cancellation is logged at Information, not as a consumer error (item 4)

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs`
- Modify: `tests/Cortex.Contained.Agent.Host.Tests/Agent/Context/ContextRuntimeHarness.cs`
- Create: `tests/Cortex.Contained.Agent.Host.Tests/Agent/AgentRuntimeTurnCancellationTests.cs`

- [ ] **Step 1: Let the harness take a logger**

In `ContextRuntimeHarness.cs` add `using Microsoft.Extensions.Logging;`, add a last parameter to `Create`

```csharp
        Cortex.Contained.Agent.Host.WorkingMemory.WorkingMemoryTail? workingMemoryTail = null,
        ILogger<AgentRuntime>? logger = null)
```

(replacing `Cortex.Contained.Agent.Host.WorkingMemory.WorkingMemoryTail? workingMemoryTail = null)`), and in the `new AgentRuntime(` call replace `Path.GetTempPath(), Path.GetTempPath(), NullLogger<AgentRuntime>.Instance,` with `Path.GetTempPath(), Path.GetTempPath(), logger ?? NullLogger<AgentRuntime>.Instance,`.

- [ ] **Step 2: Write the failing tests**

`tests/Cortex.Contained.Agent.Host.Tests/Agent/AgentRuntimeTurnCancellationTests.cs`:

```csharp
using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Tests.Agent.Context;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

/// <summary>A turn the owner cancels (voice barge-in, abort) is a cancellation, not a consumer error.</summary>
public sealed class AgentRuntimeTurnCancellationTests
{
    private const string Conversation = "discord-voice-default";
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly LevelLogger logger = new();

    private static AgentMessage Voice(string text) => new()
    {
        ConversationId = Conversation,
        ChannelId = "discord-voice",
        Text = text,
        Source = AgentMessageSource.User,
        IsVoice = true,
    };

    private static async IAsyncEnumerable<LlmStreamChunk> HangUntilCancelled(TaskCompletionSource started, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        started.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken);
        yield break;
    }

    private async Task RunAsync(AgentMessageChannel channel, Func<AgentRuntime, Task> scenario)
    {
        var runtime = ContextRuntimeHarness.Create(this.llm, ContextRuntimeHarness.Sessions(), channel, logger: this.logger);
        await runtime.StartProcessingAsync(CancellationToken.None);
        try
        {
            await scenario(runtime);
        }
        finally
        {
            await runtime.StopProcessingAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BargeIn_CancelledTurn_IsLoggedAsInformation_AndTheNextMessageIsAnswered()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Interlocked.Increment(ref calls) == 1
                ? HangUntilCancelled(started, call.Arg<CancellationToken>())
                : ContextRuntimeHarness.Reply("go on"));
        var channel = new AgentMessageChannel();

        await this.RunAsync(channel, async runtime =>
        {
            Assert.True(channel.TryEnqueue(Voice("tell me about the bench press")));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await runtime.AbortGenerationAsync(Conversation);
            Assert.True(channel.TryEnqueue(Voice("wait, stop")));

            await ContextRuntimeHarness.WaitUntilAsync(() => Volatile.Read(ref calls) == 2 && runtime.TurnsInFlight == 0, "the message after the barge-in was never answered");
        });

        Assert.DoesNotContain(this.logger.Entries, e => e.Level >= LogLevel.Error && e.Message.StartsWith("Consumer error", StringComparison.Ordinal));
        Assert.Contains(this.logger.Entries, e => e.Level == LogLevel.Information && e.Message == "Generation cancelled for " + Conversation);
    }

    [Fact]
    public async Task CancellationNobodyRequested_IsStillAConsumerError()
    {
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => throw new TaskCanceledException());
        var channel = new AgentMessageChannel();

        await this.RunAsync(channel, async _ =>
        {
            Assert.True(channel.TryEnqueue(Voice("hello")));
            await ContextRuntimeHarness.WaitUntilAsync(() => this.logger.Entries.Any(e => e.Level == LogLevel.Error), "the failure was never logged");
        });

        Assert.Contains(this.logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("(correlationId=session-loop)", StringComparison.Ordinal));
    }

    private sealed class LevelLogger : ILogger<AgentRuntime>
    {
        private readonly List<(LogLevel Level, string Message)> entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (this.entries)
                {
                    return [.. this.entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (this.entries)
            {
                this.entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
```

- [ ] **Step 3: Run them to verify the first fails**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~AgentRuntimeTurnCancellationTests"`
Expected: `BargeIn_…` FAILS (an Error `Consumer error processing message for discord-voice-default (correlationId=session-loop): A task was canceled.` is logged, and `Generation cancelled` is a Warning); `CancellationNobodyRequested_…` passes (it pins that real errors stay errors).

- [ ] **Step 4: Split requested cancellation from the rest**

In `AgentRuntime.ProcessClaimedMessageAsync` replace

```csharp
        catch (OperationCanceledException)
        {
            this.LogGenerationCancelled(session.ConversationId);
            await this.RecordReplyOutcomeAsync(replyObligation, message.ChannelId, message.CorrelationId,
                ReplyRule.Decide(replyObligation, ReplyTurnEnd.Cancelled, segmentDelivered: false), sent: null).ConfigureAwait(false);
            throw;
        }
```

with

```csharp
        catch (OperationCanceledException) when (generationToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // Voice barge-in, /stop or another abort: the owner ended this turn. It is not an error, and the session
            // loop goes on with the next message (rethrowing would end the loop and log the cancellation as a failure).
            this.LogGenerationCancelled(session.ConversationId);
            await this.RecordReplyOutcomeAsync(replyObligation, message.ChannelId, message.CorrelationId,
                ReplyRule.Decide(replyObligation, ReplyTurnEnd.Cancelled, segmentDelivered: false), sent: null).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown (the session loop ends quietly) or a cancellation nobody requested (the loop logs it as an error).
            this.LogGenerationCancelled(session.ConversationId);
            await this.RecordReplyOutcomeAsync(replyObligation, message.ChannelId, message.CorrelationId,
                ReplyRule.Decide(replyObligation, ReplyTurnEnd.Cancelled, segmentDelivered: false), sent: null).ConfigureAwait(false);
            throw;
        }
```

and change the log level:

```csharp
    [LoggerMessage(Level = LogLevel.Warning, Message = "Generation cancelled for {ConversationId}")]
```

→

```csharp
    [LoggerMessage(Level = LogLevel.Information, Message = "Generation cancelled for {ConversationId}")]
```

(`generationToken` is declared before the `try`; nothing follows the `finally`, so returning normally is what the caller already did after a caught failure; the caller's claim guard still releases unconfirmed subagent notifications.)

- [ ] **Step 5: Run the tests**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~AgentRuntimeTurnCancellationTests|FullyQualifiedName~AgentRuntimeSubagentCompletionTests|FullyQualifiedName~ProactiveReportCancellationTests|FullyQualifiedName~AgentRuntimeTests"`
Expected: PASS.

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/Context/ContextRuntimeHarness.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/AgentRuntimeTurnCancellationTests.cs
git commit -m "fix(agent): a barge-in or abort ends the turn as a cancellation (Information), not a consumer error" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 10: Replay Find accepts the voice conversation id as an alias of the stored key (item 3a)

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayCorpus.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayEvaluationApi.cs`
- Modify: `src/Cortex.Contained.Contracts/Hub/IReplayEvaluationHub.cs`
- Modify: `src/Cortex.Contained.Bridge/wwwroot/app.html`
- Modify: `docs/replay-eval.md`, `docs/api-reference.md`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Evaluation/Replay/ReplayEvaluationApiTests.cs`

- [ ] **Step 1: Write the failing test**

In `ReplayEvaluationApiTests.cs`, change the helper signature and its corpus line:

```csharp
    private ReplayEvaluationApi ApiWith(EvaluationJobService service, Func<ReplayOptions>? options = null, ReplayMessage[]? messages = null)
```

```csharp
        var corpus = new ReplayCorpusReader(Store(messages ?? this.messages));
```

Add the test:

```csharp
    [Fact]
    public async Task Find_DiscordVoiceDefault_IsAnAliasOfTheStoredDiscordVoiceKey()
    {
        ReplayMessage[] voice = [Owner(1, "discord-voice", T0, "set done"), Emma(2, "discord-voice", T0.AddSeconds(5), "rest 90 s")];
        var api = this.ApiWith(this.jobs, messages: voice);

        var found = await api.FindAsync(new ReplayFindRequestDto { Queries = [new ReplaySessionQueryDto("gym", "discord-voice-default", T0.AddHours(-1), T0.AddHours(1), null)] }, CancellationToken.None);

        var session = Assert.Single(found.Candidates);
        Assert.Equal(("discord-voice", "discord-voice"), (session.ConversationId, session.ChannelId));
    }
```

- [ ] **Step 2: Run it to verify it fails**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~ReplayEvaluationApiTests.Find_DiscordVoiceDefault"`
Expected: FAIL — `Assert.Single() Failure: The collection was empty`.

- [ ] **Step 3: Normalise in the API**

In `ReplayCorpus.cs`, change the `ReplaySessionQuery` doc to

```csharp
/// <param name="ConversationId">The stored channel key (<c>discord-voice</c>, <c>discord-dm</c>, …); null = any (topic queries only).</param>
```

and, after `CanonicalChannel`, add:

```csharp
    /// <summary>
    /// The key the messages of <paramref name="conversationId"/> are stored under. Rows are stored by channel, so a
    /// voice conversation id (<c>discord-voice-default</c>) is an alias of <c>discord-voice</c>; other ids are unchanged.
    /// </summary>
    public static string StoredConversation(string conversationId) => CanonicalChannel(conversationId);
```

In `ReplayEvaluationApi.FindAsync` replace

```csharp
            .Select(q => new ReplaySessionQuery(q.Type, string.IsNullOrWhiteSpace(q.ConversationId) ? null : q.ConversationId.Trim(), q.From, q.To, string.IsNullOrWhiteSpace(q.Topic) ? null : q.Topic.Trim()))
```

with

```csharp
            .Select(q => new ReplaySessionQuery(q.Type, string.IsNullOrWhiteSpace(q.ConversationId) ? null : ReplayCorpusReader.StoredConversation(q.ConversationId.Trim()), q.From, q.To, string.IsNullOrWhiteSpace(q.Topic) ? null : q.Topic.Trim()))
```

In `IReplayEvaluationHub.cs` replace

```csharp
/// <param name="ConversationId">Stored channel key (e.g. <c>discord-voice-default</c>); null only with a topic.</param>
```

with

```csharp
/// <param name="ConversationId">Stored channel key (<c>discord-voice</c>, <c>discord-dm</c>, <c>webchat-default</c>, <c>voice-default</c>; <c>discord-voice-default</c> is accepted as an alias of <c>discord-voice</c>); null only with a topic.</param>
```

- [ ] **Step 4: UI hint and docs**

`app.html` — replace

```html
                                    <input class="form-control form-control-sm" maxlength="200" placeholder="e.g. discord-voice-default" x-model="q.conversationId">
```

with

```html
                                    <input class="form-control form-control-sm" maxlength="200" placeholder="e.g. discord-voice or discord-dm" title="The channel the messages are stored under: discord-voice, discord-dm, webchat-default or voice-default" x-model="q.conversationId">
```

`docs/replay-eval.md` — replace

```markdown
   stored conversation (e.g. `discord-voice-default`, `discord-dm`), a time range (at most 92 days) and optionally a
```

with

```markdown
   stored conversation — the channel its messages are stored under: `discord-voice`, `discord-dm`, `webchat-default` or
   `voice-default` (the voice conversation id `discord-voice-default` is accepted as an alias of `discord-voice`) — a
   time range (at most 92 days) and optionally a
```

`docs/api-reference.md` (row `POST /api/tenants/{tenantId}/eval/replay/find`) — replace

```markdown
a conversation or a topic, each ≤ 200 characters). Keeps the candidates in the agent; `400` on invalid input |
```

with

```markdown
a conversation or a topic, each ≤ 200 characters; `conversationId` is the channel the messages are stored under — `discord-voice`, `discord-dm`, `webchat-default`, `voice-default` — and `discord-voice-default` is accepted as an alias of `discord-voice`). Keeps the candidates in the agent; `400` on invalid input |
```

- [ ] **Step 5: Run the replay tests**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~Evaluation.Replay"` and `dotnet test tests/Cortex.Contained.Bridge.Tests --filter "FullyQualifiedName~ReplayEvaluation"`
Expected: PASS.

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayCorpus.cs src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayEvaluationApi.cs src/Cortex.Contained.Contracts/Hub/IReplayEvaluationHub.cs src/Cortex.Contained.Bridge/wwwroot/app.html docs/replay-eval.md docs/api-reference.md tests/Cortex.Contained.Agent.Host.Tests/Evaluation/Replay/ReplayEvaluationApiTests.cs
git commit -m "fix(replay): Find reads voice sessions under discord-voice and accepts discord-voice-default as an alias" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 11: Replay retry and digest-timeout options (item 3b)

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayOptions.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Evaluation/Replay/ReplayOptionsTests.cs`

- [ ] **Step 1: Write the failing tests**

Add to `ReplayOptionsTests`:

```csharp
    [Fact]
    public void Bind_ConfiguredRetryBackoff_ReplacesTheDefaultSteps()
    {
        var options = Bound(("RetryBackoffSeconds:0", "1"), ("RetryBackoffSeconds:1", "2"));

        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], options.EffectiveRetryBackoff);
        Assert.Null(options.Validate());
    }

    [Theory]
    [InlineData("TransientRetries", "-1")]
    [InlineData("TransientRetries", "11")]
    [InlineData("RetryBackoffSeconds:0", "0")]
    [InlineData("RetryBackoffSeconds:0", "3601")]
    [InlineData("DigestMergeTimeoutSeconds", "29")]
    [InlineData("DigestMergeTimeoutSeconds", "3601")]
    public void Validate_RetryOrTimeoutOutOfRange_NamesTheOption(string key, string value)
    {
        var error = Bound((key, value)).Validate();

        Assert.NotNull(error);
        Assert.Contains(key.Split(':')[0], error, StringComparison.Ordinal);
    }
```

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet build tests/Cortex.Contained.Agent.Host.Tests -v q`
Expected: FAIL — `CS1061: 'ReplayOptions' does not contain a definition for 'EffectiveRetryBackoff'`.

- [ ] **Step 3: Add the options**

In `ReplayOptions`, after `DefaultPrivateChannels`:

```csharp
    private static readonly int[] DefaultRetryBackoffSeconds = [5, 20, 60];
```

After `MaxAttempts`:

```csharp
    /// <summary>
    /// A step that failed transiently — provider error, timeout, HTTP 429/5xx, transport — after its own attempts (digest
    /// merge, working-memory update, generation, hygiene check, judgement) is retried this many times before the run stops
    /// resumably. Data-caused failures are never retried.
    /// </summary>
    public int TransientRetries { get; set; } = 3;

    /// <summary>Seconds to wait before each retry; null = 5, 20, 60. The last step repeats (configuration binding appends to an initialised array, so it starts null).</summary>
    public int[]? RetryBackoffSeconds { get; set; }

    /// <summary>The waits between retries: the configured ones, else 5 s, 20 s, 60 s.</summary>
    public IReadOnlyList<TimeSpan> EffectiveRetryBackoff =>
        [.. (this.RetryBackoffSeconds is { Length: > 0 } configured ? configured : DefaultRetryBackoffSeconds).Select(seconds => TimeSpan.FromSeconds(seconds))];

    /// <summary>How long one replayed digest merge may take (a live merge has 2 minutes); the replay runs for hours against a busy provider.</summary>
    public int DigestMergeTimeoutSeconds { get; set; } = 300;
```

In `Validate()`, right before `return this.BudgetUsd <= 0 ? …`:

```csharp
        if (this.TransientRetries is < 0 or > 10)
        {
            return "Evaluation:Replay:TransientRetries must be between 0 and 10.";
        }

        if (this.RetryBackoffSeconds is { } steps && steps.Any(seconds => seconds is < 1 or > 3600))
        {
            return "Evaluation:Replay:RetryBackoffSeconds values must be between 1 and 3600.";
        }

        if (this.DigestMergeTimeoutSeconds is < 30 or > 3600)
        {
            return "Evaluation:Replay:DigestMergeTimeoutSeconds must be between 30 and 3600.";
        }

```

- [ ] **Step 4: Run the tests**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~ReplayOptionsTests"`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayOptions.cs tests/Cortex.Contained.Agent.Host.Tests/Evaluation/Replay/ReplayOptionsTests.cs
git commit -m "feat(replay): TransientRetries, RetryBackoffSeconds and DigestMergeTimeoutSeconds options" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 12: `ReplayTransientRetry` (item 3b)

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayTransientRetry.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Evaluation/Replay/ReplayTransientRetryTests.cs`

- [ ] **Step 1: Write the failing tests**

```csharp
using Cortex.Contained.Agent.Host.Evaluation.Labelling;
using Cortex.Contained.Agent.Host.Evaluation.Replay;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayTransientRetryTests
{
    private static readonly TimeSpan[] Steps = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60)];
    private readonly List<TimeSpan> delays = [];

    private ReplayTransientRetry Retry(int retries = 3) => new(retries, Steps, (delay, _) =>
    {
        this.delays.Add(delay);
        return Task.CompletedTask;
    });

    [Fact]
    public async Task RunAsync_TransientFailuresThenSuccess_WaitsTheBackoffStepsInOrder()
    {
        var attempts = 0;

        var result = await this.Retry().RunAsync("digest merge", _ => ++attempts < 3 ? throw new ReplayTransientFailureException("timeout") : Task.FromResult(42), CancellationToken.None);

        Assert.Equal((42, 3), (result, attempts));
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)], this.delays);
    }

    [Fact]
    public async Task RunAsync_FailingAfterEveryRetry_RethrowsAfterFiveTwentyAndSixtySeconds()
    {
        var attempts = 0;

        await Assert.ThrowsAsync<ReplayTransientFailureException>(() => this.Retry().RunAsync<int>("generation", _ =>
        {
            attempts++;
            throw new ReplayTransientFailureException("HTTP 529");
        }, CancellationToken.None));

        Assert.Equal(4, attempts);
        Assert.Equal(Steps, this.delays);
    }

    [Fact]
    public async Task RunAsync_MoreRetriesThanSteps_RepeatsTheLastStep()
    {
        await Assert.ThrowsAsync<ReplayTransientFailureException>(() => this.Retry(retries: 5).RunAsync<int>("judgement", _ => throw new ReplayTransientFailureException("timeout"), CancellationToken.None));

        TimeSpan[] expected = [.. Steps, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60)];
        Assert.Equal(expected, this.delays);
    }

    [Fact]
    public async Task RunAsync_ProviderKeptFailingForAJudge_IsRetriedToo()
    {
        var attempts = 0;

        var verdict = await this.Retry().RunAsync("judgement", _ => ++attempts == 1 ? throw new LabellingTransportException("HTTP 529") : Task.FromResult("A"), CancellationToken.None);

        Assert.Equal("A", verdict);
        Assert.Equal([TimeSpan.FromSeconds(5)], this.delays);
    }

    [Fact]
    public async Task RunAsync_BudgetStop_IsNeverRetried()
    {
        var attempts = 0;

        await Assert.ThrowsAsync<ReplayBudgetExceededException>(() => this.Retry().RunAsync<int>("generation", _ =>
        {
            attempts++;
            throw new ReplayBudgetExceededException("budget");
        }, CancellationToken.None));

        Assert.Equal(1, attempts);
        Assert.Empty(this.delays);
    }

    [Fact]
    public async Task RunAsync_CancelledRun_IsNeverRetried()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var attempts = 0;

        await Assert.ThrowsAsync<ReplayTransientFailureException>(() => this.Retry().RunAsync<int>("generation", _ =>
        {
            attempts++;
            throw new ReplayTransientFailureException("timeout");
        }, cts.Token));

        Assert.Equal(1, attempts);
        Assert.Empty(this.delays);
    }
}
```

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet build tests/Cortex.Contained.Agent.Host.Tests -v q`
Expected: FAIL — `CS0246: The type or namespace name 'ReplayTransientRetry' could not be found`.

- [ ] **Step 3: Implement**

`src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayTransientRetry.cs`:

```csharp
using Cortex.Contained.Agent.Host.Evaluation.Labelling;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>
/// Retries one replay step (digest merge, working-memory update, generation, hygiene check, judgement) whose failure is
/// transient — the step signals it with <see cref="ReplayTransientFailureException"/> (provider error, timeout, HTTP
/// 429/5xx, transport) or <see cref="LabellingTransportException"/> — up to <c>retries</c> times, waiting the backoff
/// steps in between (the last step repeats). When every retry failed the last failure propagates and the run stops
/// resumably. A budget stop, a data-caused failure and cancellation are never retried. Nothing is cached before a step
/// succeeds, so a retry repeats exactly the failed call. Logs carry the step name and counts only.
/// </summary>
internal sealed partial class ReplayTransientRetry
{
    private readonly int retries;
    private readonly IReadOnlyList<TimeSpan> backoff;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly ILogger logger;

    /// <param name="retries">Retries after the first attempt (0 = none).</param>
    /// <param name="backoff">Wait before retry 1, 2, …; the last one repeats.</param>
    /// <param name="delay">Waits (tests pass a recorder).</param>
    /// <param name="logger">Retry warnings; null = none.</param>
    public ReplayTransientRetry(int retries, IReadOnlyList<TimeSpan> backoff, Func<TimeSpan, CancellationToken, Task> delay, ILogger? logger = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(retries);
        ArgumentNullException.ThrowIfNull(backoff);
        ArgumentNullException.ThrowIfNull(delay);
        if (retries > 0 && backoff.Count == 0)
        {
            throw new ArgumentException("Retries need at least one backoff step.", nameof(backoff));
        }

        this.retries = retries;
        this.backoff = backoff;
        this.delay = delay;
        this.logger = logger ?? NullLogger.Instance;
    }

    /// <summary>No retries: the first transient failure propagates.</summary>
    public static ReplayTransientRetry None { get; } = new(0, [], static (_, _) => Task.CompletedTask);

    /// <summary>Runs <paramref name="step"/>, retrying it on a transient failure as the class describes.</summary>
    /// <param name="stage">Names the step in logs (<c>digest merge</c>, <c>generation</c>, …).</param>
    public async Task<T> RunAsync<T>(string stage, Func<CancellationToken, Task<T>> step, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(step);
        for (var retry = 0; ; retry++)
        {
            try
            {
                return await step(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is ReplayTransientFailureException or LabellingTransportException
                && retry < this.retries
                && !cancellationToken.IsCancellationRequested)
            {
                var wait = this.backoff[Math.Min(retry, this.backoff.Count - 1)];
                this.LogRetry(stage, retry + 1, this.retries, (int)wait.TotalSeconds);
                await this.delay(wait, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Replay {Stage} failed transiently; retry {Retry}/{Retries} in {DelaySeconds} s")]
    private partial void LogRetry(string stage, int retry, int retries, int delaySeconds);
}
```

- [ ] **Step 4: Run the tests**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~ReplayTransientRetryTests"`
Expected: PASS (6 tests).

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayTransientRetry.cs tests/Cortex.Contained.Agent.Host.Tests/Evaluation/Replay/ReplayTransientRetryTests.cs
git commit -m "feat(replay): ReplayTransientRetry retries a transiently failed step with backoff" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 13: `DigestMerger` takes an optional timeout and clock; the replay waits 5 minutes (item 3b)

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Agent/Context/Digest/DigestMerger.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Agent/Context/Digest/DigestMergerTests.cs`

- [ ] **Step 1: Write the failing test**

Add `using Microsoft.Extensions.Time.Testing;` to `DigestMergerTests.cs` and:

```csharp
    [Fact]
    public async Task MergeAsync_ConfiguredTimeout_IsMeasuredOnTheGivenClock()
    {
        var time = new FakeTimeProvider(T0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => HangAsync(started, call.Arg<CancellationToken>()));
        var models = Substitute.For<IModelProvider>();
        models.DefaultModel.Returns("test-model");
        var merger = new DigestMerger(this.llm, models, TimeZoneInfo.Utc, TimeSpan.FromMinutes(5), time);

        var merge = merger.MergeAsync(null, Segment(), "conv-1", 128_000, 8000, T0, CancellationToken.None);
        await started.Task;
        time.Advance(DigestMerger.MergeTimeout);

        Assert.False(merge.IsCompleted);

        time.Advance(TimeSpan.FromMinutes(3));
        var result = await merge;

        Assert.Equal("timeout", result.FailureReason);
    }

    private static async Task<LlmCompletionResult> HangAsync(TaskCompletionSource started, CancellationToken cancellationToken)
    {
        started.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return new LlmCompletionResult();
    }
```

- [ ] **Step 2: Run it to verify it fails**

Run: `dotnet build tests/Cortex.Contained.Agent.Host.Tests -v q`
Expected: FAIL — `CS1729: 'DigestMerger' does not contain a constructor that takes 5 arguments`.

- [ ] **Step 3: Implement**

In `DigestMerger`, replace the fields and constructor

```csharp
    private readonly ILlmClient llmClient;
    private readonly IModelProvider modelProvider;
    private readonly TimeZoneInfo zone;

    public DigestMerger(ILlmClient llmClient, IModelProvider modelProvider, TimeZoneInfo zone)
    {
        this.llmClient = llmClient;
        this.modelProvider = modelProvider;
        this.zone = zone;
    }
```

with

```csharp
    private readonly ILlmClient llmClient;
    private readonly IModelProvider modelProvider;
    private readonly TimeZoneInfo zone;
    private readonly TimeSpan mergeTimeout;
    private readonly TimeProvider time;

    /// <param name="mergeTimeout">How long one merge or rewrite may take; null = <see cref="MergeTimeout"/> (live). The replay evaluation waits longer.</param>
    /// <param name="time">Clock of that timeout; null = the system clock.</param>
    public DigestMerger(ILlmClient llmClient, IModelProvider modelProvider, TimeZoneInfo zone, TimeSpan? mergeTimeout = null, TimeProvider? time = null)
    {
        this.llmClient = llmClient;
        this.modelProvider = modelProvider;
        this.zone = zone;
        this.mergeTimeout = mergeTimeout ?? MergeTimeout;
        this.time = time ?? TimeProvider.System;
    }
```

In both `MergeAsync` and `RewriteAsync` replace

```csharp
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(MergeTimeout);
```

with

```csharp
        using var timer = new CancellationTokenSource(this.mergeTimeout, this.time);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timer.Token);
```

Change the `MergeTimeout` doc to `/// <summary>A live merge slower than this falls back (the default of <c>mergeTimeout</c>).</summary>`.

- [ ] **Step 4: Run the digest tests**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~Digest"`
Expected: PASS (live callers — `CompactionOrchestrator`, `DigestRewriterTests` — use the defaults).

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Agent/Context/Digest/DigestMerger.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/Context/Digest/DigestMergerTests.cs
git commit -m "feat(digest): optional merge timeout and clock (live default unchanged)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 14: Digest merges and working-memory updates are retried (item 3b)

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayDigestReplayer.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayWorkingMemoryTimeline.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Evaluation/Replay/ReplayDigestReplayerTests.cs`, `ReplayWorkingMemoryTimelineTests.cs`

- [ ] **Step 1: Write the failing tests**

`ReplayDigestReplayerTests.cs` — give the helper a retry parameter:

```csharp
    private ReplayDigestReplayer Replayer(ReplayCostMeter? meter = null, ReplayTransientRetry? retry = null)
```

```csharp
            200_000,
            8000,
            retry);
```

and add:

```csharp
    [Fact]
    public async Task MergeAsync_ProviderFailsOnce_IsRetriedAfterFiveSeconds_AndMerged()
    {
        var failures = 1;
        var merged = this.llm.Complete;
        this.llm.Complete = request => Interlocked.Decrement(ref failures) >= 0 ? new LlmCompletionResult { Success = false, ErrorMessage = "boom" } : merged(request);
        var delays = new List<TimeSpan>();
        var retry = new ReplayTransientRetry(3, new ReplayOptions().EffectiveRetryBackoff, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var digest = await this.Replayer(retry: retry).MergeAsync("k6", null, Segment(), "discord-dm", "discord-dm", Now, Now, CancellationToken.None);

        Assert.Equal(DigestSources.Merge, digest!.Source);
        Assert.Equal(2, this.llm.Requests.Count);
        Assert.Equal([TimeSpan.FromSeconds(5)], delays);
    }
```

`ReplayWorkingMemoryTimelineTests.cs` — add:

```csharp
    [Fact]
    public async Task StateAtAsync_UpdateTimesOutOnce_IsRetried_AndTheRunGoesOn()
    {
        this.SecondCallFails("timeout");
        var delays = new List<TimeSpan>();
        var retry = new ReplayTransientRetry(3, new ReplayOptions().EffectiveRetryBackoff, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });
        var timeline = new ReplayWorkingMemoryTimeline(this.memory, new ReplayRunStore(this.dir, () => EvalProtection.Plaintext), TimeSpan.FromSeconds(5), retry);

        var state = await timeline.StateAtAsync("s|S1", ThreeTurns(), T0, Profile, CancellationToken.None);

        Assert.Equal(3, state.Version);
        Assert.Equal(4, this.Calls().Count);
        Assert.Equal([TimeSpan.FromSeconds(5)], delays);
    }
```

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet build tests/Cortex.Contained.Agent.Host.Tests -v q`
Expected: FAIL — `CS1739`/`CS1729` (no `retry` parameter / constructor taking 4 arguments).

- [ ] **Step 3: Retry the merge**

In `ReplayDigestReplayer` add the field and the constructor parameter:

```csharp
    private readonly ReplayTransientRetry retry;

    public ReplayDigestReplayer(DigestMerger merger, ReplayRunStore store, ReplayCostMeter meter, int contextWindow, int maxDigestChars, ReplayTransientRetry? retry = null)
    {
        this.merger = merger;
        this.store = store;
        this.meter = meter;
        this.contextWindow = contextWindow;
        this.maxDigestChars = maxDigestChars;
        this.retry = retry ?? ReplayTransientRetry.None;
    }
```

Replace the block from `// DigestMerger swallows every provider exception …` through the end of `if (merge.Success) { … } else { … }` with:

```csharp
        // DigestMerger swallows every provider exception (the budget stop included) into a failed result: check the
        // budget before and after each call so a budget stop propagates instead of becoming a cached fallback digest.
        // A provider failure or timeout is transient: it is retried, and when every retry failed the run stops
        // (resumable) — later digests would build on a fallback. An invalid answer is a property of the data and stays
        // cached as a fallback.
        var merge = await this.retry.RunAsync("digest merge", async ct =>
        {
            this.meter.EnsureWithinBudget();
            var result = await this.merger.MergeAsync(previous, segment, conversationId, this.contextWindow, this.maxDigestChars, now, ct).ConfigureAwait(false);
            if (!result.Success)
            {
                this.meter.EnsureWithinBudget();
                if (!string.Equals(result.FailureReason, "invalid_output", StringComparison.Ordinal))
                {
                    throw new ReplayTransientFailureException("The digest merge failed (" + (result.FailureReason ?? "unknown") + "): the run stopped; resume to retry it.");
                }
            }

            return result;
        }, cancellationToken).ConfigureAwait(false);

        ConversationDigest next;
        if (merge.Success)
        {
            next = DigestCoverage.Extend(previous, segment, merge.Content!, merge.Gaps, DigestSources.Merge, conversationId, channelId, now, windowStart);
            this.Merges++;
        }
        else
        {
            next = DigestCoverage.Extend(
                previous,
                segment,
                previous?.Content ?? string.Empty,
                [.. merge.Gaps, DigestCoverage.GapFor(segment, "merge_failed", now)],
                DigestSources.Fallback,
                conversationId,
                channelId,
                now,
                windowStart);
            this.Failures++;
        }
```

- [ ] **Step 4: Retry the working-memory update**

In `ReplayWorkingMemoryTimeline` add the field and parameter:

```csharp
    private readonly ReplayTransientRetry retry;

    public ReplayWorkingMemoryTimeline(IReplayWorkingMemory memory, ReplayRunStore store, TimeSpan lag, ReplayTransientRetry? retry = null)
    {
        this.memory = memory;
        this.store = store;
        this.lag = lag;
        this.retry = retry ?? ReplayTransientRetry.None;
    }
```

Replace

```csharp
            if (next is null)
            {
                next = await this.memory.ApplyAsync(cursor.State, input, batch.FinishedAt, profile, cancellationToken).ConfigureAwait(false);

                // A provider failure or timeout is not a result: stop, resumable, so Resume retries this update. Nothing is cached.
                if (next.LastFailure is "llm_error" or "timeout")
                {
                    throw new ReplayTransientFailureException($"A working-memory update failed ({next.LastFailure}) after {input.Count} turns: the run stopped; resume to retry it.");
                }

                this.store.Write(ReplayKinds.WorkingMemory, cacheKey, next);
```

with

```csharp
            if (next is null)
            {
                // A provider failure or timeout is not a result: it is retried; when every retry failed the run stops
                // (resumable) so Resume retries this update. Nothing is cached.
                var previous = cursor.State;
                next = await this.retry.RunAsync("working-memory update", async ct =>
                {
                    var applied = await this.memory.ApplyAsync(previous, input, batch.FinishedAt, profile, ct).ConfigureAwait(false);
                    return applied.LastFailure is "llm_error" or "timeout"
                        ? throw new ReplayTransientFailureException($"A working-memory update failed ({applied.LastFailure}) after {input.Count} turns: the run stopped; resume to retry it.")
                        : applied;
                }, cancellationToken).ConfigureAwait(false);

                this.store.Write(ReplayKinds.WorkingMemory, cacheKey, next);
```

- [ ] **Step 5: Run the replay tests**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~ReplayDigestReplayerTests|FullyQualifiedName~ReplayWorkingMemoryTimelineTests"`
Expected: PASS (the existing stop tests construct without a retry and still stop on the first failure).

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayDigestReplayer.cs src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayWorkingMemoryTimeline.cs tests/Cortex.Contained.Agent.Host.Tests/Evaluation/Replay/ReplayDigestReplayerTests.cs tests/Cortex.Contained.Agent.Host.Tests/Evaluation/Replay/ReplayWorkingMemoryTimelineTests.cs
git commit -m "feat(replay): digest merges and working-memory updates retry transient failures" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 15: Generation, hygiene, judgement and simulations retry; the replay uses its digest timeout (item 3b)

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayEvaluationRunner.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplaySimulator.cs`
- Modify: `docs/replay-eval.md`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Evaluation/Replay/ReplayEvaluationRunnerTests.cs`

- [ ] **Step 1: Record delays in the runner tests and write the failing tests**

In `ReplayEvaluationRunnerTests`, add the recorder:

```csharp
    private readonly List<TimeSpan> delays = [];

    private Task RecordDelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        lock (this.delays)
        {
            this.delays.Add(delay);
        }

        return Task.CompletedTask;
    }
```

In `Runner(…)` replace `            new FakeTimeProvider(T0.AddDays(1)));` (the last context argument) with

```csharp
            new FakeTimeProvider(T0.AddDays(1)))
        {
            DelayOverride = this.RecordDelayAsync,
        };
```

Add the tests:

```csharp
    [Fact]
    public async Task RunAsync_GenerationFailsOnceTransiently_IsRetriedAfterFiveSeconds_AndTheRunCompletes()
    {
        var failures = 1;
        this.llm.Stream = _ => Interlocked.Decrement(ref failures) >= 0 ? new[] { new LlmStreamChunk { ErrorMessage = "HTTP 529 overloaded: body" } } : TextChunks();

        var exit = await this.Runner(options: new ReplayOptions { Models = ["claude-opus-5.5"], MaxAttempts = 1 }).RunAsync(Run(new StringWriter()), CancellationToken.None);

        Assert.Equal(0, exit);
        Assert.Equal(8, this.store.ReadState()!.Generated);
        Assert.Equal([TimeSpan.FromSeconds(5)], this.delays);
    }

    [Fact]
    public async Task RunAsync_GenerationFailsOnEveryRetry_StopsResumablyAfterFiveTwentyAndSixtySeconds()
    {
        this.llm.Stream = _ => [new LlmStreamChunk { ErrorMessage = "HTTP 529 overloaded: body" }];

        var exit = await this.Runner(options: new ReplayOptions { Models = ["claude-opus-5.5"], MaxAttempts = 1 }).RunAsync(Run(new StringWriter()), CancellationToken.None);

        Assert.Equal(ReplayEvaluationRunner.ExitProvider, exit);
        Assert.Equal(ReplayRunStatuses.Stopped, this.store.ReadState()!.Status);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60)], this.delays);
    }

    [Theory]
    [InlineData("compare two candidate replies")]
    [InlineData("check one reply")]
    public async Task RunAsync_JudgeOrHygieneProviderFailsOnce_IsRetried_AndTheRunCompletes(string prompt)
    {
        var failures = 1;
        var answer = this.llm.Complete;
        this.llm.Complete = request => (request.Messages[0].Content ?? string.Empty).Contains(prompt, StringComparison.Ordinal) && Interlocked.Decrement(ref failures) >= 0
            ? new LlmCompletionResult { Success = false, ErrorMessage = "HTTP 529 overloaded" }
            : answer(request);

        var exit = await this.Runner(options: new ReplayOptions { Models = ["claude-opus-5.5"], MaxAttempts = 1 }).RunAsync(Run(new StringWriter()), CancellationToken.None);

        Assert.Equal(0, exit);
        var state = this.store.ReadState()!;
        Assert.Equal((8, 8), (state.Judged, state.HygieneChecked));
        Assert.Contains(TimeSpan.FromSeconds(5), this.delays);
    }
```

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet build tests/Cortex.Contained.Agent.Host.Tests -v q`
Expected: FAIL — `CS0117: 'ReplayRunnerContext' does not contain a definition for 'DelayOverride'`.

- [ ] **Step 3: The context's delay seam**

In `ReplayEvaluationRunner.cs` replace the end of the `ReplayRunnerContext` record

```csharp
    TimeZoneInfo Zone,
    TimeProvider Time);
```

with

```csharp
    TimeZoneInfo Zone,
    TimeProvider Time)
{
    /// <summary>Test seam: waits between attempts and retries; null = <see cref="Task.Delay(TimeSpan, TimeProvider, CancellationToken)"/> on <see cref="Time"/>.</summary>
    public Func<TimeSpan, CancellationToken, Task>? DelayOverride { get; init; }

    /// <summary>Waits <paramref name="delay"/> (retry and attempt backoff).</summary>
    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) =>
        this.DelayOverride?.Invoke(delay, cancellationToken) ?? Task.Delay(delay, this.Time, cancellationToken);
}
```

- [ ] **Step 4: Reconstructor — replay digest timeout and retries**

Replace the `ReplayReconstructor` constructor

```csharp
    public ReplayReconstructor(ReplayRunnerContext context, ILlmClient llm, ReplayCostMeter meter)
    {
        this.context = context;
        this.digests = new ReplayDigestReplayer(new DigestMerger(llm, context.LiveModel, context.Zone), context.Store, meter, LiveWindow(context), context.Compaction.MaxDigestChars);
        this.memory = new ReplayWorkingMemoryTimeline(context.WorkingMemory(llm), context.Store, TimeSpan.FromSeconds(context.Options.UpdateLagSeconds));
    }
```

with

```csharp
    public ReplayReconstructor(ReplayRunnerContext context, ILlmClient llm, ReplayCostMeter meter, ReplayTransientRetry retry)
    {
        this.context = context;
        var merger = new DigestMerger(llm, context.LiveModel, context.Zone, TimeSpan.FromSeconds(context.Options.DigestMergeTimeoutSeconds), context.Time);
        this.digests = new ReplayDigestReplayer(merger, context.Store, meter, LiveWindow(context), context.Compaction.MaxDigestChars, retry);
        this.memory = new ReplayWorkingMemoryTimeline(context.WorkingMemory(llm), context.Store, TimeSpan.FromSeconds(context.Options.UpdateLagSeconds), retry);
    }
```

- [ ] **Step 5: Runner — one retry policy per run, threaded through every phase**

In `RunAsync`, after `var llm = new ReplayMeteredLlmClient(ctx.Llm, meter);` add:

```csharp
        var retry = new ReplayTransientRetry(ctx.Options.TransientRetries, ctx.Options.EffectiveRetryBackoff, ctx.DelayAsync, this.logger);
```

and change the call `await this.RunCommandAsync(ctx, run, state, meter, llm, cancellationToken)` to `await this.RunCommandAsync(ctx, run, state, meter, llm, retry, cancellationToken)`.

Replace `Labelling`:

```csharp
    private static LabellingLlm Labelling(ReplayRunnerContext ctx, ILlmClient llm) =>
        new(llm, ctx.ProviderFor, new LabellingOptions { MaxCalls = int.MaxValue, MaxAttempts = ctx.Options.MaxAttempts, MinCallIntervalMs = 0 }, delay: ctx.DelayAsync);
```

Replace `RunCommandAsync`:

```csharp
    private async Task RunCommandAsync(ReplayRunnerContext ctx, EvaluationRun run, ReplayRunState state, ReplayCostMeter meter, ILlmClient llm, ReplayTransientRetry retry, CancellationToken cancellationToken)
    {
        if (run.Args.Count > 0 && run.Args[0] == "simulate")
        {
            await this.SimulateAsync(ctx, run, state, meter, llm, retry, cancellationToken).ConfigureAwait(false);
            return;
        }

        await this.GenerateAsync(ctx, state, meter, llm, retry, run.Output, cancellationToken).ConfigureAwait(false);
        await HygieneAsync(ctx, state, meter, llm, retry, cancellationToken).ConfigureAwait(false);
        await JudgeAsync(ctx, state, meter, llm, retry, cancellationToken).ConfigureAwait(false);
        state.Phase = ReplayPhases.Report;
        state.SpentUsd = meter.Spent;
        ReplayReportBuilder.BuildFromStore(ctx.Store, ctx.Options, state, ctx.Time.GetUtcNow());
        await run.Output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"replay: report written; {state.Generated} replies, {state.Judged} pairs, {state.HygieneChecked} hygiene checks")).ConfigureAwait(false);
    }
```

`SimulateAsync`: add `ReplayTransientRetry retry` after `ILlmClient llm` in its signature and pass it on: `await this.SimulateSessionsAsync(ctx, run, state, meter, llm, retry, cancellationToken).ConfigureAwait(false);`.

`SimulateSessionsAsync`: add `ReplayTransientRetry retry` after `ILlmClient llm`, and replace

```csharp
        var simulator = new ReplaySimulator(
            ctx,
            new ReplayGenerator(llm, meter, ctx.Time, options.MaxAttempts, ctx.Temperature),
            Labelling(ctx, llm),
            options.SimulatorModel ?? options.JudgeModel,
            ctx.WorkingMemory(llm),
            meter);
        var reconstructor = new ReplayReconstructor(ctx, llm, meter);
```

with

```csharp
        var simulator = new ReplaySimulator(
            ctx,
            new ReplayGenerator(llm, meter, ctx.Time, options.MaxAttempts, ctx.Temperature, ctx.DelayAsync),
            Labelling(ctx, llm),
            options.SimulatorModel ?? options.JudgeModel,
            ctx.WorkingMemory(llm),
            meter,
            retry);
        var reconstructor = new ReplayReconstructor(ctx, llm, meter, retry);
```

`GenerateAsync`: change the signature to `private async Task GenerateAsync(ReplayRunnerContext ctx, ReplayRunState state, ReplayCostMeter meter, ILlmClient llm, ReplayTransientRetry retry, TextWriter output, CancellationToken cancellationToken)`, replace

```csharp
        var generator = new ReplayGenerator(llm, meter, ctx.Time, options.MaxAttempts, ctx.Temperature);
        var reconstructor = new ReplayReconstructor(ctx, llm, meter);
```

with

```csharp
        var generator = new ReplayGenerator(llm, meter, ctx.Time, options.MaxAttempts, ctx.Temperature, ctx.DelayAsync);
        var reconstructor = new ReplayReconstructor(ctx, llm, meter, retry);
```

and replace

```csharp
                    var generation = await generator.GenerateAsync(point, configuration, request, ctx.ToolsFor(point.ConversationId), limits.MaxOutputTokens, cancellationToken).ConfigureAwait(false);

                    // A transient failure (429, 5xx, timeout, transport) after every attempt must not become a permanent
                    // generation_failed: stop, resumable. Only data-caused rejections are stored as an error.
                    if (generation.Error is { } error && !ReplayGenerator.IsDataCaused(error))
                    {
                        throw new ReplayTransientFailureException("Generation failed (" + error + ") after every attempt: the run stopped; resume to retry it.");
                    }
```

with

```csharp
                    // A transient failure (429, 5xx, timeout, transport) after every attempt must not become a permanent
                    // generation_failed: it is retried, then the run stops resumably. Only data-caused rejections are stored as an error.
                    var generation = await retry.RunAsync("generation", async ct =>
                    {
                        var attempt = await generator.GenerateAsync(point, configuration, request, ctx.ToolsFor(point.ConversationId), limits.MaxOutputTokens, ct).ConfigureAwait(false);
                        return attempt.Error is { } error && !ReplayGenerator.IsDataCaused(error)
                            ? throw new ReplayTransientFailureException("Generation failed (" + error + ") after every attempt: the run stopped; resume to retry it.")
                            : attempt;
                    }, cancellationToken).ConfigureAwait(false);
```

`HygieneAsync`: signature `private static async Task HygieneAsync(ReplayRunnerContext ctx, ReplayRunState state, ReplayCostMeter meter, ILlmClient llm, ReplayTransientRetry retry, CancellationToken cancellationToken)`; replace

```csharp
            ctx.Store.Write(ReplayKinds.Hygiene, key, await judge.JudgeAsync(point, generation, cancellationToken).ConfigureAwait(false));
```

with

```csharp
            ctx.Store.Write(ReplayKinds.Hygiene, key, await retry.RunAsync("hygiene check", ct => judge.JudgeAsync(point, generation, ct), cancellationToken).ConfigureAwait(false));
```

`JudgeAsync`: signature `private static async Task JudgeAsync(ReplayRunnerContext ctx, ReplayRunState state, ReplayCostMeter meter, ILlmClient llm, ReplayTransientRetry retry, CancellationToken cancellationToken)`; replace

```csharp
                ctx.Store.Write(ReplayKinds.Judgements, key, await judge.JudgeAsync(comparison, point, challenger, baseline, evidence, cancellationToken).ConfigureAwait(false));
```

with

```csharp
                ctx.Store.Write(ReplayKinds.Judgements, key, await retry.RunAsync("judgement", ct => judge.JudgeAsync(comparison, point, challenger, baseline, evidence, ct), cancellationToken).ConfigureAwait(false));
```

In the `catch (ReplayTransientFailureException ex)` of `RunAsync`, change the output line to `"stopped: a step kept failing after every retry"`.

- [ ] **Step 6: Simulator — the same retries**

In `ReplaySimulator` add the field and a last constructor parameter:

```csharp
    private readonly ReplayTransientRetry retry;

    public ReplaySimulator(ReplayRunnerContext context, ReplayGenerator generator, LabellingLlm owner, string ownerModel, IReplayWorkingMemory memory, ReplayCostMeter meter, ReplayTransientRetry retry)
    {
        this.context = context;
        this.generator = generator;
        this.owner = owner;
        this.ownerModel = ownerModel;
        this.memory = memory;
        this.meter = meter;
        this.retry = retry;
    }
```

Replace

```csharp
                var answer = await this.owner.CompleteJsonAsync<ReplayOwnerAnswer>(
                    this.ownerModel,
                    ReplaySimulatorPrompts.OwnerSystem,
                    ReplaySimulatorPrompts.OwnerUser(session.ChannelId, input.Goals, transcript),
                    OwnerMaxTokens,
                    a => a.Done == true || !string.IsNullOrWhiteSpace(a.Message),
                    cancellationToken).ConfigureAwait(false);
```

with

```csharp
                var answer = await this.retry.RunAsync("simulated owner", ct => this.owner.CompleteJsonAsync<ReplayOwnerAnswer>(
                    this.ownerModel,
                    ReplaySimulatorPrompts.OwnerSystem,
                    ReplaySimulatorPrompts.OwnerUser(session.ChannelId, input.Goals, transcript),
                    OwnerMaxTokens,
                    a => a.Done == true || !string.IsNullOrWhiteSpace(a.Message),
                    ct), cancellationToken).ConfigureAwait(false);
```

Replace

```csharp
            var (generation, calls, rounds) = await this.ReplyAsync(point, input, request, tools, turn, cancellationToken).ConfigureAwait(false);
            if (generation.Error is { } error && !ReplayGenerator.IsDataCaused(error))
            {
                // Like the replay: a transient failure after every attempt stops the run resumably; nothing is stored.
                throw new ReplayTransientFailureException("Simulation reply failed (" + error + ") after every attempt: the run stopped; simulate again to retry it.");
            }
```

with

```csharp
            // Like the replay: a transient failure after every attempt is retried, then stops the run resumably; nothing is stored.
            var (generation, calls, rounds) = await this.retry.RunAsync("simulated reply", async ct =>
            {
                var reply = await this.ReplyAsync(point, input, request, tools, turn, ct).ConfigureAwait(false);
                return reply.Generation.Error is { } error && !ReplayGenerator.IsDataCaused(error)
                    ? throw new ReplayTransientFailureException("Simulation reply failed (" + error + ") after every attempt: the run stopped; simulate again to retry it.")
                    : reply;
            }, cancellationToken).ConfigureAwait(false);
```

Replace

```csharp
                memory = await this.memory.ApplyAsync(memory, exchanges, replyAt, profile, cancellationToken).ConfigureAwait(false);
                if (memory.LastFailure is "llm_error" or "timeout")
                {
                    throw new ReplayTransientFailureException("A working-memory update failed (" + memory.LastFailure + ") during a simulation: the run stopped; simulate again to retry it.");
                }
```

with

```csharp
                var before = memory;
                memory = await this.retry.RunAsync("simulated working-memory update", async ct =>
                {
                    var applied = await this.memory.ApplyAsync(before, exchanges, replyAt, profile, ct).ConfigureAwait(false);
                    return applied.LastFailure is "llm_error" or "timeout"
                        ? throw new ReplayTransientFailureException("A working-memory update failed (" + applied.LastFailure + ") during a simulation: the run stopped; simulate again to retry it.")
                        : applied;
                }, cancellationToken).ConfigureAwait(false);
```

- [ ] **Step 7: Docs**

`docs/replay-eval.md` — replace

```markdown
unread**: they are input of the next update (the result is cached, so a resume sees the same states). A provider failure
or timeout is not a result: the run stops (resumable, exit code 4) and Resume retries that update; nothing is cached.
```

with

```markdown
unread**: they are input of the next update (the result is cached, so a resume sees the same states). A provider failure
or timeout is not a result: the update is retried (`TransientRetries`, 5 s, 20 s and 60 s apart); if it still fails the
run stops (resumable, exit code 4) and Resume retries that update; nothing is cached.
```

replace

```markdown
   Progress (replies, hygiene checks, judged pairs, spend) is polled while it runs. It **stops at the budget**,
   resumably; provider failures also stop it resumably. **Resume** (password again, optionally a higher budget)
```

with

```markdown
   Progress (replies, hygiene checks, judged pairs, spend) is polled while it runs. It **stops at the budget**,
   resumably. A transient failure (provider error, timeout, HTTP 429/5xx, transport) of a digest merge, reply,
   working-memory update, judgement or hygiene check is retried `TransientRetries` (3) times, 5 s, 20 s and 60 s apart
   (a replayed digest merge may take `DigestMergeTimeoutSeconds`, 5 minutes); only then does the run stop, resumably.
   A rejected request (HTTP 400/413/422) or an invalid answer is never retried. **Resume** (password again, optionally a higher budget)
```

and in the configuration table replace the `MaxAttempts` row with:

```markdown
| `MaxAttempts` | 3 | Attempts within one generation or judgement call (invalid answers, quick 2–8 s backoff) |
| `TransientRetries` | 3 | Retries of a step that still failed transiently (digest merge, reply, working-memory update, judgement, hygiene check) before the run stops resumably |
| `RetryBackoffSeconds` | 5, 20, 60 | Waits before those retries; the last value repeats |
| `DigestMergeTimeoutSeconds` | 300 | Timeout of one replayed digest merge (a live merge has 2 minutes) |
```

- [ ] **Step 8: Run the replay tests**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~Evaluation.Replay"`
Expected: PASS (the existing transient-stop tests now stop after 3 recorded retries; their assertions are unchanged).

- [ ] **Step 9: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayEvaluationRunner.cs src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplaySimulator.cs docs/replay-eval.md tests/Cortex.Contained.Agent.Host.Tests/Evaluation/Replay/ReplayEvaluationRunnerTests.cs
git commit -m "feat(replay): every step retries transient failures 5/20/60 s before the run stops; 5-minute replay digest merges" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 16: A re-pointed subagent task keeps the channel it started from (item 5)

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Agent/SubagentTask.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Agent/SubagentSessionStore.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/SubagentSessionStoreTests.cs`, `tests/Cortex.Contained.Agent.Host.Tests/SubagentSessionStoreMigrationTests.cs`

- [ ] **Step 1: Write the failing tests**

`SubagentSessionStoreTests.cs`, in the `RepointParent` section:

```csharp
    [Fact]
    public void RepointParent_KeepsTheChannelTheTaskStartedFrom_AcrossTransfers()
    {
        _store.Create(CreateTask("sa-rep-004", "From the guild", parentConversation: "discord-guild", parentChannel: "discord-guild"));
        _store.Create(CreateTask("sa-rep-005", "Never moved"));

        _store.RepointParent("sa-rep-004", "discord-dm", "discord-dm");
        _store.RepointParent("sa-rep-004", "discord-voice-default", "discord-voice");

        var moved = _store.GetById("sa-rep-004")!;
        Assert.Equal(("discord-voice", "discord-guild"), (moved.ParentChannel, moved.OriginChannel));
        Assert.Null(_store.GetById("sa-rep-005")!.OriginChannel);
    }
```

`SubagentSessionStoreMigrationTests.cs` — add:

```csharp
    [Fact]
    public void Constructor_V4Database_AddsTheOriginChannelColumn_AndKeepsTasks()
    {
        using (var store = CreateStore())
        {
            store.Create(new SubagentTask
            {
                TaskId = "sa-v4",
                ParentConversation = "discord-guild",
                ParentChannel = "discord-guild",
                Description = "d",
                Prompt = "p",
                State = SubagentTaskState.Queued,
                LastProgressAt = DateTimeOffset.UtcNow,
            });
        }

        // Turn the fresh database back into a v4 one (no origin_channel column).
        using (var conn = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE subagent_tasks DROP COLUMN origin_channel; PRAGMA user_version = 4;";
            cmd.ExecuteNonQuery();
        }

        using var reopened = CreateStore();

        Assert.Equal(5, ReadUserVersion());
        var task = reopened.GetById("sa-v4");
        Assert.NotNull(task);
        Assert.Null(task.OriginChannel);
    }
```

In the same file update the schema-version expectations: replace every `Assert.Equal(4, ReadUserVersion());` (5 occurrences) with `Assert.Equal(5, ReadUserVersion());`, rename `Constructor_NewDatabase_CreatesVersion4Schema` to `Constructor_NewDatabase_CreatesVersion5Schema` and `Constructor_V3Database_MigratesToV4WithoutDroppingTasks` to `Constructor_V3Database_MigratesToCurrentWithoutDroppingTasks`.

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet build tests/Cortex.Contained.Agent.Host.Tests -v q`
Expected: FAIL — `CS1061: 'SubagentTask' does not contain a definition for 'OriginChannel'`.

- [ ] **Step 3: The property**

In `SubagentTask`, after `ParentChannel`:

```csharp
    /// <summary>
    /// The channel the task was started from, once <c>transfer_session</c> re-pointed it to another conversation
    /// (<see cref="SubagentSessionStore.RepointParent"/>); null = <see cref="ParentChannel"/> is where it started. Its
    /// completion run keeps this origin, so a guild-started task never feeds working memory from a private conversation.
    /// </summary>
    public string? OriginChannel { get; init; }
```

- [ ] **Step 4: Schema v5**

In `SubagentSessionStore`:

- `private const int CurrentSchemaVersion = 4;` → `private const int CurrentSchemaVersion = 5;`
- Replace `EnsureSchema` with:

```csharp
    private void EnsureSchema()
    {
        var version = GetSchemaVersion();
        if (version == 0)
        {
            this.CreateVersion5Schema();
            return;
        }

        if (version == 1)
        {
            this.MigrateVersion1ToVersion2();
            version = 2;
        }

        if (version == 2)
        {
            this.MigrateVersion2ToVersion3();
            version = 3;
        }

        if (version == 3)
        {
            this.MigrateVersion3ToVersion4();
            version = 4;
        }

        if (version == 4)
        {
            this.MigrateVersion4ToVersion5();
            return;
        }

        if (version != CurrentSchemaVersion)
        {
            throw new InvalidOperationException($"Unsupported subagent schema version {version}.");
        }
    }
```

- In `MigrateVersion3ToVersion4` replace `this.LogSchemaMigrated(3, CurrentSchemaVersion);` with `this.LogSchemaMigrated(3, 4);`; in `MigrateVersion2ToVersion3` replace `this.LogSchemaMigrated(2, CurrentSchemaVersion);` with `this.LogSchemaMigrated(2, 3);` (they named the current version as their target, which is now 5).
- After `MigrateVersion3ToVersion4` add:

```csharp
    /// <summary>
    /// Migrates v4 to v5 non-destructively: adds <c>origin_channel</c> (the channel a re-pointed task started from;
    /// NULL = <c>parent_channel</c> is where it started, which is true of every existing row).
    /// </summary>
    private void MigrateVersion4ToVersion5()
    {
        using var transaction = this.Connection.BeginTransaction();
        using var cmd = this.Connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            ALTER TABLE subagent_tasks ADD COLUMN origin_channel TEXT;

            PRAGMA user_version = 5;
            """;
        cmd.ExecuteNonQuery();
        transaction.Commit();

        this.LogSchemaMigrated(4, 5);
    }
```

- Rename `CreateVersion4Schema` to `CreateVersion5Schema` (doc: "Creates the complete v5 schema …"), add the column after `parent_task_id`:

```sql
                depth                   INTEGER NOT NULL DEFAULT 0,
                parent_task_id          TEXT,
                origin_channel          TEXT
            );
```

(replacing `                parent_task_id          TEXT` + `            );`) and change its `PRAGMA user_version = 4;` to `PRAGMA user_version = 5;`.

- [ ] **Step 5: `RepointParent` keeps the first channel**

Replace its doc and SQL:

```csharp
    /// <summary>
    /// Update a task's parent conversation/channel. Used when the user moves a
    /// conversation across channels via <c>transfer_session</c> — without
    /// repointing, the subagent's completion trigger would land in the
    /// original (now-abandoned) conversation. The channel the task started from is
    /// kept in <c>origin_channel</c> (the first one, across repeated transfers).
    /// No-op if the task id is unknown.
    /// </summary>
```

```csharp
            cmd.CommandText = """
                UPDATE subagent_tasks
                SET origin_channel = COALESCE(origin_channel, parent_channel),
                    parent_conversation = $parentConversation,
                    parent_channel = $parentChannel
                WHERE task_id = $taskId
                """;
```

(SQLite evaluates every right-hand side on the old row, so `COALESCE` sees the old `parent_channel`.)

In `ReadTasks`, after the `ParentTaskId = …` initializer add:

```csharp
            OriginChannel = reader.IsDBNull(reader.GetOrdinal("origin_channel"))
                ? null : reader.GetString(reader.GetOrdinal("origin_channel")),
```

- [ ] **Step 6: Run the subagent store tests**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~SubagentSessionStore"`
Expected: PASS.

- [ ] **Step 7: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Agent/SubagentTask.cs src/Cortex.Contained.Agent.Host/Agent/SubagentSessionStore.cs tests/Cortex.Contained.Agent.Host.Tests/SubagentSessionStoreTests.cs tests/Cortex.Contained.Agent.Host.Tests/SubagentSessionStoreMigrationTests.cs
git commit -m "feat(subagents): a re-pointed task keeps the channel it started from (schema v5 origin_channel)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 17: The completion run records the original channel as the reply's origin (item 5)

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Agent/AgentMessage.cs`, `src/Cortex.Contained.Agent.Host/Agent/SubagentExecutionCoordinator.cs`, `src/Cortex.Contained.Agent.Host/Events/RunProvenance.cs`, `src/Cortex.Contained.Agent.Host/Events/MessageEvents.cs`, `src/Cortex.Contained.Agent.Host/Storage/MessageStore.WorkingMemory.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/SubagentExecutionCoordinatorTests.cs`, `tests/Cortex.Contained.Agent.Host.Tests/Storage/MessageStoreWorkingMemoryTests.cs`

- [ ] **Step 1: Write the failing tests**

`SubagentExecutionCoordinatorTests.cs`:

```csharp
    [Fact]
    public async Task CompletionNotification_RepointedTask_CarriesTheChannelItStartedFrom()
    {
        _store.Create(new SubagentTask
        {
            TaskId = "sa-moved",
            ParentConversation = "discord-guild",
            ParentChannel = "discord-guild",
            Description = "d",
            Prompt = "p",
            State = SubagentTaskState.Completed,
            Result = "done",
            CompletedAt = DateTimeOffset.UtcNow,
            NotificationState = SubagentNotificationState.Pending,
        });
        _store.RepointParent("sa-moved", "discord-dm", "discord-dm");
        var channel = new AgentMessageChannel();
        var registry = new SubagentRunnerRegistry(2, NullLogger<SubagentRunnerRegistry>.Instance);
        var coordinator = new SubagentExecutionCoordinator(
            _store,
            registry,
            new RecordingExecutor(),
            _ => NewRunner(),
            new SubagentMessageRouter(channel, registry, NullLogger<SubagentMessageRouter>.Instance),
            NullLogger<SubagentExecutionCoordinator>.Instance);
        await using var harness = new Harness(coordinator, registry);
        await coordinator.StartAsync(CancellationToken.None);

        harness.MarkAllReady();

        AgentMessage? message = null;
        await WaitUntilAsync(() => channel.TryRead(out message));
        Assert.Equal(("discord-dm", "discord-dm", "discord-guild"), (message!.ConversationId, message.ChannelId, message.OriginChannelId));
    }
```

`MessageStoreWorkingMemoryTests.cs`:

```csharp
    [Fact]
    public async Task ReadInput_RepliesOfARunFromTheGuild_AreLeftOut()
    {
        long fromGuild;
        long ordinary;
        using (RunScope.Begin(new RunProvenance("run_completion", AuthorKinds.Main, null, "discord-dm", null) { OriginChannelId = "discord-guild" }))
        {
            fromGuild = await this.SaveAsync("discord-dm", "assistant", "result of a subagent started in the guild", TimeSpan.FromMinutes(3));
        }

        using (RunScope.Begin(new RunProvenance("run_dm", AuthorKinds.Main, null, "discord-dm", null)))
        {
            ordinary = await this.SaveAsync("discord-dm", "assistant", "an ordinary reply", TimeSpan.FromMinutes(2));
        }

        var rows = await this.ReadAsync();

        Assert.Equal([ordinary], rows.Messages.Select(m => m.Id));
        Assert.DoesNotContain(fromGuild, rows.Messages.Select(m => m.Id));
        Assert.Empty(rows.UnverifiedMessageIds);
    }
```

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet build tests/Cortex.Contained.Agent.Host.Tests -v q`
Expected: FAIL — `CS1061: 'AgentMessage' does not contain a definition for 'OriginChannelId'` (and `RunProvenance`).

- [ ] **Step 3: Carry the origin**

`AgentMessage.cs`, after `SubagentTaskId`:

```csharp

    /// <summary>
    /// The channel the run behind this message started from when it is not <see cref="ChannelId"/>: a subagent
    /// re-pointed by <c>transfer_session</c> completes in the conversation it was moved to but keeps its original
    /// channel. Set by <see cref="SubagentExecutionCoordinator"/>; null = <see cref="ChannelId"/>.
    /// </summary>
    public string? OriginChannelId { get; init; }
```

`SubagentExecutionCoordinator.EnqueuePendingNotificationsAsync` — in the `new AgentMessage { … }`, after `ChannelId = task.ParentChannel,` add:

```csharp
                OriginChannelId = task.OriginChannel,
```

`RunProvenance.cs`, after `SourceSubagentId`:

```csharp

    /// <summary>
    /// The channel this run's content comes from when it is not <see cref="ChannelId"/>: a subagent re-pointed by
    /// <c>transfer_session</c> completes in the conversation it was moved to but keeps the channel it was started from.
    /// Recorded as the <c>origin</c> of the rows the run stores; null = <see cref="ChannelId"/>.
    /// </summary>
    public string? OriginChannelId { get; init; }
```

and in `ForMessage`, replace

```csharp
            {
                SourceSubagentId = message.SubagentTaskId,
            },
```

with

```csharp
            {
                SourceSubagentId = message.SubagentTaskId,
                OriginChannelId = message.OriginChannelId,
            },
```

`MessageEvents.ForInsert` — replace

```csharp
        if (type is EventTypes.MessageSent or EventTypes.InternalNote && row.Role == "assistant" && run?.ChannelId is { } origin)
        {
            // Where the run that produced this text came from (a proactive send is stored under its target channel; a queued
            // notification is a Deferred row that becomes Proactive when its digest is sent).
            payload["origin"] = origin;
        }
```

with

```csharp
        if (type is EventTypes.MessageSent or EventTypes.InternalNote && row.Role == "assistant" && (run?.OriginChannelId ?? run?.ChannelId) is { } origin)
        {
            // Where the run that produced this text came from (a proactive send is stored under its target channel; a queued
            // notification is a Deferred row that becomes Proactive when its digest is sent; a re-pointed subagent's reply
            // is stored in the conversation it was moved to but comes from the channel it started in).
            payload["origin"] = origin;
        }
```

- [ ] **Step 4: Filter replies by origin too**

`MessageStore.WorkingMemory.cs` (`ReadWorkingMemoryInputAsync`) — replace the comment

```csharp
        // A proactive (send_message) row is stored under its TARGET channel, but the text may derive from the run's own
        // channel. Its insert event records that origin: a row from a run outside the private channels (a guild turn that
        // sent to a private channel) is left out; a row with no recorded origin (stored before the marker existed, or
        // outside any run) is kept but reported as unverified, so it is read as external text, not as Emma's own words.
```

with

```csharp
        // A proactive (send_message) row is stored under its TARGET channel and a re-pointed subagent's reply under the
        // conversation it was moved to, but the text may derive from the run's own channel. Their insert event records
        // that origin: a row from a run outside the private channels (a guild turn that sent to a private channel, a
        // guild-started subagent completing in a private conversation) is left out. A proactive row with no recorded
        // origin (stored before the marker existed, or outside any run) is kept but reported as unverified, so it is
        // read as external text, not as Emma's own words; a reply with no recorded origin is an ordinary reply.
```

and in the SQL replace

```sql
                           CASE WHEN m.Category = 3
```

with

```sql
                           CASE WHEN m.Category = 3 OR (m.Category = 0 AND m.Role = 'assistant')
```

(The `Unverified` column stays `Category = 3 AND Origin IS NULL`; `ix_events_message` serves the per-row lookup.)

- [ ] **Step 5: Run the tests**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~SubagentExecutionCoordinatorTests|FullyQualifiedName~MessageStoreWorkingMemoryTests|FullyQualifiedName~Events|FullyQualifiedName~WorkingMemory"`
Expected: PASS.

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Agent/AgentMessage.cs src/Cortex.Contained.Agent.Host/Agent/SubagentExecutionCoordinator.cs src/Cortex.Contained.Agent.Host/Events/RunProvenance.cs src/Cortex.Contained.Agent.Host/Events/MessageEvents.cs src/Cortex.Contained.Agent.Host/Storage/MessageStore.WorkingMemory.cs tests/Cortex.Contained.Agent.Host.Tests/SubagentExecutionCoordinatorTests.cs tests/Cortex.Contained.Agent.Host.Tests/Storage/MessageStoreWorkingMemoryTests.cs
git commit -m "fix(working-memory): a re-pointed guild subagent's reply records the guild origin and is left out" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 18: Such a completion never triggers working memory; the replay mirrors the input rule (item 5)

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/WorkingMemory/WorkingMemoryTriggerPolicy.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs` (`NotifyWorkingMemory`)
- Modify: `src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayExchange.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/WorkingMemory/WorkingMemoryTriggerPolicyTests.cs`, `tests/Cortex.Contained.Agent.Host.Tests/WorkingMemory/WorkingMemoryRuntimeTests.cs`, `tests/Cortex.Contained.Agent.Host.Tests/Evaluation/Replay/ReplayExchangeEventsTests.cs`

- [ ] **Step 1: Write the failing tests**

`WorkingMemoryTriggerPolicyTests.cs`:

```csharp
    [Theory]
    [InlineData("discord-guild", null)]
    [InlineData("discord-voice", "discord-dm")]
    public void ChannelFor_RepointedSubagent_CountsOnlyWhenItStartedInAPrivateChannel(string origin, string? expected)
    {
        Assert.Equal(expected, WorkingMemoryTriggerPolicy.ChannelFor(AgentMessageSource.SubagentCompletion, "discord-dm", [], IsPrivate, origin));
    }
```

`WorkingMemoryRuntimeTests.cs`:

```csharp
    [Fact]
    public async Task CompletionOfASubagentStartedInTheGuild_EnqueuesNothing()
    {
        var message = new AgentMessage
        {
            ConversationId = "discord-dm",
            ChannelId = "discord-dm",
            Text = "[subagent sa-1 finished]",
            Source = AgentMessageSource.SubagentCompletion,
            SubagentTaskId = "sa-1",
            OriginChannelId = "discord-guild",
        };

        await this.RunTurnAsync(message);

        this.workingMemory.DidNotReceiveWithAnyArgs().OnTurnCompleted(default!);
    }
```

`ReplayExchangeEventsTests.cs`:

```csharp
    [Fact]
    public void Build_Replies_ByTheirRecordedOrigin()
    {
        var messages = new[]
        {
            Owner(20, "discord-dm", T0, "hi"),
            Emma(21, "discord-dm", T0.AddSeconds(5), "hello"),
            Emma(22, "discord-dm", T0.AddMinutes(5), "result of a subagent started in the guild"),
            Emma(23, "discord-dm", T0.AddMinutes(6), "an older reply without a recorded origin"),
        };
        var events = new[]
        {
            Event(1, T0.AddSeconds(5), EventTypes.MessageSent, "discord-dm", new JsonObject { ["origin"] = "discord-dm" }, messageRowId: 21),
            Event(2, T0.AddMinutes(5), EventTypes.MessageSent, "discord-dm", new JsonObject { ["origin"] = "discord-guild" }, messageRowId: 22),
        };

        var exchanges = ReplayExchangeBuilder.Build(messages, Private, events);

        Assert.Equal([20L, 21L, 23L], exchanges.SelectMany(e => e.Messages).Select(m => m.Id));
        Assert.Empty(exchanges.SelectMany(e => e.UnverifiedIds));
    }
```

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~WorkingMemoryTriggerPolicyTests|FullyQualifiedName~WorkingMemoryRuntimeTests|FullyQualifiedName~ReplayExchangeEventsTests"`
Expected: build FAILS on the policy test (`CS1501: No overload for method 'ChannelFor' takes 5 arguments`).

- [ ] **Step 3: The policy**

Replace `WorkingMemoryTriggerPolicy.ChannelFor` (with its doc) by:

```csharp
    /// <summary>
    /// Owner messages, subagent completions and coding-agent follow-ups count in their own channel when it is private;
    /// scheduled tasks and fired timers count only when they were created in a private channel and delivered to a private
    /// channel (a run from the guild never feeds working memory). A run whose content comes from another channel
    /// (<paramref name="originChannelId"/>: a subagent re-pointed by <c>transfer_session</c>) counts only when that
    /// channel is private too. Null = no update.
    /// </summary>
    public static string? ChannelFor(AgentMessageSource source, string? channelId, IReadOnlyList<string> proactiveChannels, Func<string?, bool> isPrivate, string? originChannelId = null)
    {
        ArgumentNullException.ThrowIfNull(proactiveChannels);
        ArgumentNullException.ThrowIfNull(isPrivate);
        if (originChannelId is not null && !isPrivate(originChannelId))
        {
            return null;
        }

        return source is AgentMessageSource.ScheduledTask or AgentMessageSource.SessionTimer
            ? isPrivate(channelId) ? proactiveChannels.FirstOrDefault(channel => isPrivate(channel)) : null
            : isPrivate(channelId) ? channelId : null;
    }
```

In `AgentRuntime.NotifyWorkingMemory` replace

```csharp
        var channelId = WorkingMemory.WorkingMemoryTriggerPolicy.ChannelFor(message.Source, message.ChannelId, turn.ProactiveChannels, memory.IsPrivateChannel);
```

with

```csharp
        var channelId = WorkingMemory.WorkingMemoryTriggerPolicy.ChannelFor(message.Source, message.ChannelId, turn.ProactiveChannels, memory.IsPrivateChannel, message.OriginChannelId);
```

- [ ] **Step 4: Replay parity**

In `ReplayExchange.cs` replace `Eligible` with:

```csharp
    private static bool Eligible(ReplayMessage message, Dictionary<long, string?>? origins, IReadOnlyCollection<string> privateChannels, HashSet<long> unverified)
    {
        if (origins is null)
        {
            return true;
        }

        var origin = origins.GetValueOrDefault(message.Id);
        if (message.Category == MessageCategory.Proactive)
        {
            if (origin is null)
            {
                unverified.Add(message.Id);
                return true;
            }

            return privateChannels.Contains(origin);
        }

        // Like live: a reply of a run that started outside the private channels (a guild-started subagent re-pointed to a
        // private conversation) is left out; a reply with no recorded origin is an ordinary reply.
        return message.Role != "assistant" || message.Category != MessageCategory.Normal || origin is null || privateChannels.Contains(origin);
    }
```

and in the `ReplayExchangeBuilder` summary replace "a proactive row whose recorded origin run is outside the private channels is left out" with "a proactive row or reply whose recorded origin run is outside the private channels is left out".

- [ ] **Step 5: Run the tests**

Run: `dotnet test tests/Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~WorkingMemory|FullyQualifiedName~Evaluation.Replay"`
Expected: PASS.

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/WorkingMemory/WorkingMemoryTriggerPolicy.cs src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs src/Cortex.Contained.Agent.Host/Evaluation/Replay/ReplayExchange.cs tests/Cortex.Contained.Agent.Host.Tests/WorkingMemory/WorkingMemoryTriggerPolicyTests.cs tests/Cortex.Contained.Agent.Host.Tests/WorkingMemory/WorkingMemoryRuntimeTests.cs tests/Cortex.Contained.Agent.Host.Tests/Evaluation/Replay/ReplayExchangeEventsTests.cs
git commit -m "fix(working-memory): a completion of a guild-started subagent never triggers an update; replay mirrors it" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 19: Docs — the known LOW is fixed

**Files:** `docs/working-memory.md`, `docs/cross-channel-session-transfer.md`, `docs/replay-eval.md`

- [ ] **Step 1: `docs/working-memory.md`**

In "Guild boundary", after the sentence ending "…not as Emma's own words." add:

```markdown
A subagent started in the guild and re-pointed to a private conversation by `transfer_session` keeps the channel it
started from (`origin_channel`): its completion run records that origin on the reply, never triggers an update, and
the reply is left out of the reflector input like any other row from a guild run.
```

Replace the known-LOW bullet

```markdown
- **Known LOW, for later:** a guild-started subagent re-pointed to a private conversation (`RepointParent`) completes there
  as an ordinary reply and can trigger an update; it should keep its original origin channel.
```

with

```markdown
- **Re-pointed guild subagents (fixed; was a known LOW).** A guild-started subagent re-pointed to a private conversation
  (`RepointParent`) used to complete there as an ordinary reply and could trigger an update. It now keeps its original
  channel (`subagent_tasks.origin_channel`), its completion run carries that origin (`message_sent.origin`), so it never
  triggers an update and its reply is excluded from the reflector input.
```

- [ ] **Step 2: `docs/cross-channel-session-transfer.md`**

At the end of the bullet that begins "In-flight subagents owned by the source conversation are filtered by topic before seeding.", append:

```markdown
 A subagent that follows the user keeps the channel it was started from as its origin (`origin_channel`): when that is the guild, its completion in a private conversation never feeds working memory (see `working-memory.md`).
```

- [ ] **Step 3: `docs/replay-eval.md`**

Replace

```markdown
proactive rows whose recorded origin run is outside the private channels left out and proactive rows with no recorded
origin read as external text.
```

with

```markdown
proactive rows and replies whose recorded origin run is outside the private channels left out (a subagent started in the
guild and re-pointed to a private conversation keeps that origin) and proactive rows with no recorded origin read as
external text.
```

- [ ] **Step 4: Commit**

```powershell
git add docs/working-memory.md docs/cross-channel-session-transfer.md docs/replay-eval.md
git commit -m "docs(working-memory): re-pointed guild subagents keep their origin (known LOW fixed)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 20: Final verification

**Files:** none.

- [ ] **Step 1: Build**

Run: `dotnet build cortex-contained.sln -v q` — Expected: 0 warnings, 0 errors.

- [ ] **Step 2: All unit and integration tests**

Run: `dotnet test cortex-contained.sln --no-build --filter "FullyQualifiedName!~Evals"`
Expected: PASS (every `*.Tests` project; the live-LLM eval suites are excluded as in the Self-Update gate).

- [ ] **Step 3: Leak check once more**

Run the Task 8 Step 2 loop. Expected: `leaked: 0 []` for every project.

- [ ] **Step 4: Spot-check the behaviours**

```powershell
dotnet test tests/Cortex.Contained.Agent.Host.Tests --no-build --filter "FullyQualifiedName~AgentRuntimeTurnCancellationTests|FullyQualifiedName~ReplayTransientRetryTests|FullyQualifiedName~ReplayEvaluationRunnerTests|FullyQualifiedName~ReplayEvaluationApiTests|FullyQualifiedName~WorkingMemoryTriggerPolicyTests|FullyQualifiedName~SubagentSessionStore|FullyQualifiedName~TestClassDisposalTests|FullyQualifiedName~TempDirectoryTests"
```

Expected: PASS.

- [ ] **Step 5: Push**

```powershell
git push -q
```

---

## Appendix A — test classes bridged to `IAsyncLifetime` (Tasks 3 and 4)

Produced by the bridge script while planning (99 classes in 98 files). Paths are relative to `tests/Cortex.Contained.`.

**Agent.Host.Tests (91):** `Agent/AgentRuntimeMemorySourceTests.cs` (AgentRuntimeMemorySourceTests) · `Agent/TurnResponseDeliveryTests.cs` (TurnResponseDeliveryTests) · `AgentRuntimeTests.cs` (AgentRuntimeHistoryPersistenceTests, AgentRuntimeSubagentCompletionTests) · `Consolidation/ConsolidationControlServiceTests.cs` · `Consolidation/ConsolidationQueriesTests.cs` · `Consolidation/MemoryIndexStepTests.cs` · `Consolidation/NightEndToEndTests.cs` · `Consolidation/ProposalExpiryHookTests.cs` · `Consolidation/RuleCurateStepTests.cs` · `Consolidation/RuleProposalApplierTests.cs` · `Consolidation/RuleProposalStoreTests.cs` · `Evaluation/Frozen/EvalCorpusCliTests.cs` · `Evaluation/Frozen/FrozenCorpusBuilderTests.cs` · `Evaluation/Frozen/FrozenCorpusPackageTests.cs` · `Evaluation/Frozen/FrozenCorpusRunTests.cs` · `Evaluation/Labelling/HistoryLabelSourceTests.cs` · `Evaluation/Labelling/LabelCliTests.cs` · `Events/DeliveryRecorderTests.cs` · `Events/DeliveryReportBuilderTests.cs` · `Events/EventBackfillServiceTests.cs` · `Events/EventGetToolTests.cs` · `Events/EventLogTests.cs` · `Events/Grounding/GroundingEndToEndTests.cs` · `Events/HistoryIndexEncryptionTests.cs` · `Events/MessageStoreEventTests.cs` · `Events/PurgeEventTests.cs` · `Events/RecentDeliveriesTests.cs` · `Events/ReplyOutcomeRecorderTests.cs` · `Events/ReplySendEventTests.cs` · `Events/StorageReadinessTests.cs` · `Events/ToolRegistryEventTests.cs` · `History/AgentHubHistoryTests.cs` · `History/DependentMemoryErasureTests.cs` · `History/HistoryDenseHealthTests.cs` · `History/HistoryEmbeddingJobsTests.cs` · `History/HistoryEmbeddingServiceTests.cs` · `History/HistoryEvalCliTests.cs` · `History/HistoryEvalCorpusTests.cs` · `History/HistoryHostedServicesTests.cs` · `History/HistoryHybridSearchTests.cs` · `History/HistoryMemorySourceMatcherTests.cs` · `History/HistoryProjectorTests.cs` · `History/HistoryPurgePreviewTests.cs` · `History/HistoryPurgeServiceTests.cs` · `History/HistoryRecallServiceTests.cs` · `History/HistorySearchToolHybridTests.cs` · `History/HistorySearchToolTests.cs` · `History/HistorySmokeCliTests.cs` · `History/MemoryQuarantineTests.cs` · `History/MemorySourcePurgeTests.cs` · `History/MessageStoreJournalTests.cs` · `History/PurgeFencingTests.cs` · `History/RecallToolLeaseTests.cs` · `HistoryListChannelsToolTests.cs` · `HistoryReadToolTests.cs` · `Hubs/AgentHubSubagentReadinessTests.cs` · `Integrity/CrashInjectionTests.cs` · `Integrity/DenseIntegrityTests.cs` · `Integrity/EventErasureTests.cs` · `Integrity/ProjectionIntegrityTests.cs` · `MessageStoreBulkTests.cs` · `MessageStoreTests.cs` · `Outbound/Governance/DeferredCategoryTests.cs` · `Outbound/Governance/GovernedOutboxTests.cs` · `Outbound/Governance/MuteRuleStoreTests.cs` · `Outbound/Governance/NotifyControlServiceTests.cs` · `Outbound/Governance/NotifyEventRecorderTests.cs` · `Outbound/Governance/NotifyMuteServiceTests.cs` · `Outbound/Governance/NotifyMuteToolTests.cs` · `Outbound/Governance/NotifyQueueStoreTests.cs` · `Outbound/Governance/NotifyRefResolverTests.cs` · `Outbound/Governance/NotifyReleaserTests.cs` · `Outbound/OutboundPolicyTests.cs` · `Outbound/OutboxPolicyTests.cs` · `Outbound/OutboxReportTests.cs` · `Outbound/OutboxSweepTests.cs` · `Outbound/OutboxTests.cs` · `Outbound/PassthroughOutboxTests.cs` · `ProactiveMessageDispatcherTests.cs` · `Recall/QuarantineReviewServiceTests.cs` · `Recall/RecallControlServiceTests.cs` · `Reranking/HistoryRerankEvalTests.cs` · `Reranking/HistoryRerankTests.cs` · `Storage/MessageStoreDigestTests.cs` · `Storage/MessageStoreMemoryIndexTests.cs` · `Storage/MessageStoreOutboxTests.cs` · `Storage/MessageStoreSourceLookupTests.cs` · `Storage/MessageStoreWorkingMemoryTests.cs` · `SubagentCompletionRedeliveryTests.cs` · `TransferSessionToolTests.cs` (each file's class has the file's name unless noted).

**Bridge.Tests (5):** `ChannelManagerTests.cs` · `Coding/CodaSessionIntegrationTests.cs` · `Coding/CodaSessionTests.cs` · `HubMessageDispatcherTests.cs` · `TenantRouterTests.cs`.

**Channels.Voice.Tests (1):** `VoiceChannelTests.cs`. **Channels.WebChat.Tests (2):** `WebChatChannelTests.cs` · `WebChatHubShutdownTests.cs`.

The non-test `Harness : IAsyncDisposable` in `SubagentExecutionCoordinatorTests.cs` is a helper used with `await using` and is deliberately not bridged (the script only matches classes named `…Tests`; the guard only flags classes with test methods).

## As implemented

Deviations from the plan text found while implementing (behaviour is as planned):

- **Tasks 3 and 4 (bridge script).** The PowerShell rewrite script was not run; the same two edits per class (add `IAsyncLifetime` to the base list, insert the two explicit members before `DisposeAsync`) were applied with the editor. Result is identical: 91 Agent.Host classes (90 files), 5 Bridge, 1 Voice, 2 WebChat; the guard tests are green in all four projects.
- **Task 3 measurement.** After the bridge alone, one Agent.Host run left 12 directories (3 voiceprint, 4 subagent-shutdown, 4 subagent-store-tests, 1 todo-store-tests); Task 5 brought it to 0.
- **Task 7 baseline.** `integration nested` was 9 before the change (plan: 4–5); 0 after.
- **Task 8.** Step 3 (loaded full run) was run once, not twice; Step 4 (cleanup command for the owner) was left to the owner.
- **Task 16.** `NestedDelegationTests.Store_NewDatabase_IsSchemaVersion4` also pinned the schema version; it is now `…IsCurrentSchemaVersion` (expects 5). It was not in the plan's file list and surfaced in the solution-wide run.
- **Review fix 1 (after Task 18).** `AgentRuntime`'s between-rounds pending drain also hands back (`EnqueuePending`, before the task id is consumed) any message with a **non-private** `OriginChannelId` (`!IsPrivateChannel(origin)`; a private origin such as dm → voice is still injected mid-turn — corrected in the memory-index review, M1), so a re-pointed guild completion arriving mid-turn runs as its own turn instead of being injected into the private turn.
- **Review fix 2 (after Task 18).** D9's "HTTP 400/413/422 are never retried" now holds for every step, not just generation: `LabellingTransportException` and `ReplayTransientFailureException` carry a `StatusLabel` (never provider text), `DigestMergeResult`, `WorkingMemoryReflection` (live, additive) and `ReplayWorkingMemoryState` carry a `FailureStatus` taken from the provider's error message (`ProviderErrorLabel`), and `ReplayTransientRetry` skips the retry when `ReplayGenerator.IsDataCaused(label)`. A data-caused digest-merge or working-memory failure still stops the run resumably, as before (only the retries are skipped).
- **Task 9.** Before the fix `BargeIn_…` failed with "the message after the barge-in was never answered" (the session loop had ended on the cancellation; the Error log is the same cause).
- **Task 13.** The test's hanging stub returns `new LlmCompletionResult { Success = false }` (`Success` is a required member).
- **Task 14.** `ReplayWorkingMemoryTimeline` is a public class and `ReplayTransientRetry` is internal, so its constructor became `internal` (CS0051 otherwise); only the replay runner and tests construct it.
- **Task 15.** The `docs/replay-eval.md` sentences quoted in the plan did not match the file verbatim; the real "provider failures also stop it resumably" and `MaxAttempts` lines were replaced with the planned content. In `ReplaySimulator` the lambda's local is named `attempt` (the plan's `reply` collides with a later local).

## Self-review

- **Coverage.** Item 1 → Task 1. Item 2 → Tasks 2–8 (all four causes; every prefix the owner listed: `outbox-`/`outbox-store-`/`memory-kw-`/`frozen-run-`/`history-harness-`/`eas-test-`/`msgstore-tests-`/`cortex-scheduler-tests-`/`consolidation-`/`eval-corpus-`/`storage-ready-`/`history-rerank-eval-` are fixed by Task 3 (never disposed) and hardened in Task 5; Bridge and Integration in Tasks 6–7; helper test in Task 2; production code untouched). Item 3a → Task 10. Item 3b → Tasks 11–15 (retry for digest merge, generation, reflector, judge, hygiene; options with validation; docs; longer replay digest timeout with the live default unchanged). Item 4 → Task 9 (capturing logger; real errors stay errors). Item 5 → Tasks 16–19 (origin kept, completion run carries it, no trigger, excluded from the input, replay parity, docs note fixed).
- **Validated while planning** (scratch worktree, since removed): the bridge script (99 classes, builds, 5,057 + 2,139 + 157 + 32 tests pass), `TempDirectory` + guard (red then green), Tasks 5–7 (0 leaked directories in Agent.Host, Bridge and Integration runs), the pooled-SQLite delete failure and its `ClearAllPools` fix.
- **Type consistency.** `TempDirectory(string prefix)`, `.Path`, `.Combine(params string[])`, `.NewSubdirectory()`, `static Delete(string)`; `XunitDisposalGuard.UndisposedTestClasses(Assembly)`; `ReplayTransientRetry(int, IReadOnlyList<TimeSpan>, Func<TimeSpan, CancellationToken, Task>, ILogger?)`, `.RunAsync<T>(string, Func<CancellationToken, Task<T>>, CancellationToken)`, `.None`; `ReplayOptions.TransientRetries`/`RetryBackoffSeconds`/`EffectiveRetryBackoff`/`DigestMergeTimeoutSeconds`; `ReplayRunnerContext.DelayOverride`/`DelayAsync`; `DigestMerger(…, TimeSpan? mergeTimeout = null, TimeProvider? time = null)`; `SubagentTask.OriginChannel`, `AgentMessage.OriginChannelId`, `RunProvenance.OriginChannelId`; `WorkingMemoryTriggerPolicy.ChannelFor(…, string? originChannelId = null)`; `ReplayCorpusReader.StoredConversation(string)` — used with these exact names in every task.

