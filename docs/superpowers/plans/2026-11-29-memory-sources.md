# Memory sources — implementation plan

**Spec:** `docs/superpowers/specs/2026-11-28-memory-sources-design.md` (source of truth)
**Branch:** `feat/memory-sources` (outer repo) and `feat/memory-sources` inside `lib/memory-mcp`
**Method:** TDD per task (xUnit + NSubstitute, `Method_Condition_Expected`), one small commit per task,
0 warnings. References carry ids only; logs carry counts/ids only; tests use invented data.

## Decisions taken while planning

| # | Decision |
|---|---|
| P1 | memory-mcp keeps every existing signature. New overloads take `IReadOnlyList<string>? sources` before the `CancellationToken` (`IngestAsync(content, title, tags, force, sources, ct)`, `UpdateAsync(id, content, title, tags, sources, ct)`); the old ones forward with `sources: null`. Store gains `SetSourcesAsync` (replace, does not touch `UpdatedAt`) and `FindMemoryIdsWithAnySourceAsync` (the spec's `HasAnySource`). |
| P2 | `UpdateAsync` semantics: `sources == null` keeps the list (content or metadata update); non-null replaces it. A sources-only update does not change `UpdatedAt` (confirming a memory is not editing it). |
| P3 | Migration: `ALTER TABLE chunks ADD COLUMN Sources TEXT NOT NULL DEFAULT '[]'` when `PRAGMA table_info(chunks)` lacks it; idempotent on every open. |
| P4 | Cortex owns the meaning of references (`MemorySources`: parse, format, merge with cap 20, oldest dropped). |
| P5 | The turn's user message id travels in `RunProvenance.UserMessageRowId` (re-scoped with `RunScope.Begin(current with {…})` right after the save). Only a normal user message counts; scheduled-task instructions, timers and subagents record none (no triggering event exists to reference today). |
| P6 | Rendering perspective: the agent reads `memory_search`, so a user row renders as `user`, an assistant row as `you`; the Bridge page (read by the owner) shows `you` for the user and `assistant` for the agent. |
| P7 | Purge: a memory with recorded (`msg:`) sources is quarantined when every recorded row is gone (deleted) or about to be purged (preview); otherwise not, whatever its `CreatedAt`. No recorded sources → today's time-window rule. Attribution to a purge (review list, delete step) = the window containing `CreatedAt`, else the latest purge after `CreatedAt`. A new resumable erasure step `memory-sources` prunes missing references from mixed memories (uses `FindMemoryIdsWithAnySourceAsync`). |
| P8 | Backfill follows the event-backfill pattern (lightest existing): `IHistoryHub.BackfillMemorySources` → `POST /api/tenants/{id}/memories/source-backfill` → Recall page button. Match = top hybrid history hit with `Until = CreatedAt + 24h`, gated on the result's best dense similarity (`TopSimilarity ≥ 0.6`); keyword-only results never match. |
| P9 | The truthfulness rule is a static system-prompt section appended by `PromptAssembler` (the default template has no truthfulness section; cache-safe like the clock note). |
| P10 | History deep link: `MemorySourceDto.HistoryOffset` (page offset of the row in its channel) → `/tenants/{t}/history/{channel}?offset=N&highlight=<rowId>`; the channel page reads both and highlights by the new `MessageEntryDto.RowId`. |

## Tasks

### A. memory-mcp (`lib/memory-mcp`, branch `feat/memory-sources`)

**A1 — Sources on models and storage**
- Modify `src/MemoryMcp.Core/Models/ChunkRecord.cs` (`ChunkRecord.Sources`, `MemoryResult.Sources`, `SearchResult.Sources`).
- Modify `src/MemoryMcp.Core/Storage/SqliteVecMemoryStore.cs` (schema, migration, insert, get, KNN/exact search, `SetSourcesAsync`, `FindMemoryIdsWithAnySourceAsync`), `Storage/IMemoryStore.cs`.
- Tests `tests/MemoryMcp.Core.Tests/Storage/SqliteVecMemoryStoreSourcesTests.cs`: `Initialize_ExistingDatabaseWithoutSources_AddsColumnWithEmptyDefault`, `Initialize_RunTwice_IsIdempotent`, `StoreMemory_WithSources_RoundTrips`, `SetSources_ReplacesListAndKeepsUpdatedAt`, `FindMemoryIdsWithAnySource_ReturnsOnlyMatches`, `Search_ReturnsSources`.
- Commit `feat(storage): sources column on memory chunks`.

**A2 — Service API**
- Modify `Services/IMemoryService.cs`, `Services/MemoryService.cs`, `Services/HybridMemorySearch.cs` (carry Sources).
- Tests in `tests/MemoryMcp.Core.Tests/Services/MemoryServiceTests.cs`: `IngestAsync_WithSources_StoresThemOnEveryChunk`, `UpdateAsync_ContentWithoutSources_KeepsExisting`, `UpdateAsync_ContentWithSources_Replaces`, `UpdateAsync_SourcesOnly_ReplacesWithoutReembedding`, `FindWithAnySourceAsync_DelegatesToStore`.
- Run all memory-mcp tests; commit `feat(memory): ingest/update accept sources`.

### B. Cortex

**B1 — Submodule pointer + adapters**: `Storage/EncryptedMemoryStore.cs`, `Memory/QuarantineAwareMemoryService.cs` implement the new members. Build 0 warnings. Commit `chore: memory-mcp with memory sources`.

**B2 — `MemorySources` helper**: create `src/Cortex.Contained.Agent.Host/Memory/MemorySources.cs`; tests `tests/.../Memory/MemorySourcesTests.cs` (`Merge_OverCap_DropsOldest`, `Merge_Duplicates_KeptOnce`, `Parse_*`, `RecordedMessageIds_IgnoresInferredAndOwnerEdits`).

**B3 — `ExtractionEntry.SourceRef` + turn scope**: `Agent/ExtractionEntry.cs`, `Events/RunProvenance.cs` (`UserMessageRowId`), `Agent/AgentRuntime.cs` (capture the save's row id, re-scope, set entry refs from it and `session.LastAssistantRecordId`). Test in `AgentRuntimeTests`: `HandleMessageAsync_UserTurn_ExtractionEntriesCarryMessageRefs`.

**B4 — Extraction labels**: `Memory/MemoryExtractionService.cs` (`ExtractionLabels.BuildConversation`, `ResolveSources`, `sources` on extracted facts), `MemoryConsolidationService.ConsolidationFact.Sources`. Tests `tests/.../Memory/ExtractionSourceLabelsTests.cs`: labels map to `msg:` ids, unknown/missing labels fall back to the batch's user messages, prompt contains labels and no ids.

**B5 — Consolidation rules**: `Memory/MemoryConsolidationService.cs` (ADD → fact sources; UPDATE → union, cap 20; DELETE+ADD → new sources; NOOP with memoryId → add sources). Tests in `MemoryConsolidationServiceTests.cs`.

**B6 — Compaction union**: `Memory/MemoryCompactionService.cs` (pass the duplicate's sources as the fact's, and union them into the survivor before deleting a NOOP duplicate). Test in `MemoryCompactionServiceTests.cs`.

**B7 — Tools**: `Tools/BuiltIn/MemoryIngestTool.cs`, `MemoryUpdateTool.cs` record `msg:<RunScope.Current.UserMessageRowId>`. Tests `MemoryIngestTool_UserTurn_RecordsTurnMessage`, `MemoryUpdateTool_UserTurn_AddsTurnMessage`, `…_NoUserTurn_RecordsNothing`.

**B8 — Owner edits**: `Memory/IMemoryManagementService.cs`, `MemoryManagementService.cs` (sources on create, added sources on update, `Sources` on list items), `Hubs/AgentHub.cs` (adds `owner-edit:<yyyy-mm-dd>`). Tests in `MemoryManagementServiceTests` / hub tests.

**B9 — Source lookup + rendering**: `Storage/MessageStore.Sources.cs` (`IMessageSourceLookup`: role, channel, timestamp, history page offset of ids), `NullMessageStore`, `Memory/MemorySourceRenderer.cs`; `MemorySearchTool`, `MemoryGetTool`, `MemoryFormatHelper`. Tests `MemorySourceRendererTests` (four line forms, deleted row, "+N more", lookup failure never throws) and one test per tool.

**B10 — Prompt rule**: `Agent/PromptAssembler.cs` + `Memory/MemorySources.TruthfulnessRule`. Test `BuildPromptAsync_Always_ContainsMemorySourceRule`.

**B11 — Purge (D3)**: `Memory/MemoryQuarantine.cs` (sources-aware rule, `IMemoryQuarantineSource.ReadExistingMessageIdsAsync`), `MemoryCreationTime.Sources`, `History/HistoryPurgeService.cs` (preview passes the ids to be purged), `IHistoryErasureStore.ReadPurgeMessageIdsAsync`, `History/ErasureTask.cs` (`memory-sources` step), `Memory/MemorySourcePruneStep.cs`. Tests in `MemoryQuarantineTests`, `MemorySourcePruneStepTests`.

**B12 — Backfill**: `Memory/MemorySourceBackfillService.cs` (+ `IMemorySourceMatcher` over `HistoryRecallService`), `Contracts/Hub/IHistoryHub.cs`, `HistoryPurgeTypes.cs` (`MemorySourceBackfillResultDto`), `AgentHub`, `Bridge/Hub/HubClient.cs`, `Bridge/Tenants/TenantEndpoints.cs`, `wwwroot/js/pages/tenant-recall.js`, `app.html`. Tests `MemorySourceBackfillServiceTests` (above threshold → `inferred:`, below → empty, idempotent, only empty-source memories scanned).

**B13 — Bridge Memory page**: `Contracts/Hub/HubTypes.cs` (`MemoryItem.Sources`, `MemorySourceDto`, `MessageEntryDto.RowId`), `AgentHub` (resolve sources for list/get), `wwwroot/app.html`, `js/pages/tenant-memory.js`, `js/pages/tenant-channel-history.js`. Tests: hub resolution test; existing `XForKeyTests`/`NativeDialogTests` must stay green.

**B14 — Docs**: `docs/architecture.md` (memory section), `docs/history-locator.md` (D10/purge), `docs/api-reference.md` (new endpoint).

**Verify:** `dotnet build cortex-contained.sln` (0 warnings), memory-mcp tests, `dotnet test tests/Cortex.Contained.Agent.Host.Tests`, `dotnet test tests/Cortex.Contained.Bridge.Tests`.
