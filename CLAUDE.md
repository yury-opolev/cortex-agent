# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Build & Run

```bash
# Build entire solution
dotnet build cortex-contained.sln

# Build single project
dotnet build src/Cortex.Contained.Agent.Host/Cortex.Contained.Agent.Host.csproj

# Full dev startup (builds Docker image + starts Agent container + Bridge)
.\scripts\Start-Cortex.ps1

# Bridge-only restart (skip container rebuild)
.\scripts\Start-Cortex.ps1 -BridgeOnly

# Rebuild Docker image only
.\scripts\Build-AgentImage.ps1
```

## Deploying a change (self-update)

To put the **running** install onto a built change (Bridge MSIX + agent image). Safe to run from a coda session — coda runs on the host and triggers the deploy **detached**:

```powershell
# deploy the current working tree — builds, test-gates, verifies, then schedules the detached deploy
.\scripts\Self-Update.ps1 -Schedule -SkipPull

# or: update this machine to the latest origin/main (drop -SkipPull to pull first)
.\scripts\Self-Update.ps1 -Schedule
```

One command: the script owns build → test-gate → verify → schedule, and deploys exactly the version it just built. Do **not** run `Build-All.ps1` first and then pass `-TargetVersion` — `Build-All` bumps `version.json` on every run, so that sequence builds twice and discards the first version. `-TargetVersion` is a pin over already-built artifacts and therefore requires `-SkipBuild` (the script fails fast otherwise).

`-Schedule` verifies the manifest (sha256 + signature), runs the test gate, and schedules a one-shot task that deploys ~45s later. Installing the MSIX force-restarts the Bridge, which **ends the coda session** — that is expected; the deploy continues detached, polls `/health`, and **auto-rolls-back** on failure. After scheduling, tell the user "restarting into v\<version> in ~45s". Do NOT run `-Apply` inline from coda (it would be killed mid-deploy — see the guide). Full guide: **[docs/self-update.md](docs/self-update.md)**.

The test gate runs every `tests/*.Tests` project. The live-LLM evaluation suites (`Cortex.Contained.Evals`, `Cortex.Contained.ScenarioEvals`) are **excluded by default** — they call real providers and need `EVAL_LLM_API_KEY` / `SCENARIO_EVAL_BRIDGE_PASSWORD`, so without credentials they fail environmentally and would block every deploy. Add `-IncludeEvals` on a machine that has them.

## Tests

```bash
# All tests
dotnet test cortex-contained.sln

# Single test project
dotnet test tests/Cortex.Contained.Agent.Host.Tests

# Filter by class
dotnet test --filter "ClassName=BuiltInToolTests"

# Filter by test name
dotnet test --filter "Name~FileRead_ExistingFile_ReturnsContent"
```

xUnit + NSubstitute. Global usings for `Xunit` and `NSubstitute` are set in test .csproj files. Test methods use underscore naming (`Method_Condition_Expected`); CA1707 is suppressed in test projects via `Directory.Build.props`.

Shared test helpers live in `tests/Cortex.Contained.TestSupport` (e.g. `TempDirectory`). Test classes must use `IAsyncLifetime` for async cleanup: xUnit v2 never calls `IAsyncDisposable.DisposeAsync`, so the cleanup would silently never run (a guard test, `TestClassDisposalTests`, enforces it).

## Architecture

Two-process system communicating over SignalR:

- **Agent Host** (`src/Cortex.Contained.Agent.Host`) — runs in Docker. AI runtime, tool execution (sandboxed to `/app/data`), memory system (SQLite + sqlite-vec), task scheduler. No stored secrets — credentials pushed from Bridge at startup and held in memory only.
- **Bridge** (`src/Cortex.Contained.Bridge`) — runs on Windows host. Web UI (Kestrel on port 5080), channel management (WebChat/Discord/Voice), DPAPI secret storage, message history.
- **Contracts** (`src/Cortex.Contained.Contracts`) — shared library with typed SignalR hub contracts (`IAgentHub`/`IAgentHubClient`), DTOs, `IChannel` interface, YAML config provider.

### Key subsystems in Agent Host

| Subsystem | Role |
|-----------|------|
| `AgentRuntime` | Core loop: prompt building, LLM calls, tool execution, session management. Per-channel message serialization via `AgentMessageChannel`. |
| `DirectLlmClient` | Calls LLM APIs directly (OpenAI, Anthropic, GitHub Copilot, Ollama). Multi-provider with fallback. |
| `ToolRegistry` | Built-in agent tools (file/grep/run/memory/self-notes/scheduler/subagents/history). FrozenDictionary lookup, cached tool definitions, output truncation. |
| `MemoryExtractionService` | Background `Channel<T>` queue. Extracts facts from conversations, then consolidates via LLM (ADD/UPDATE/DELETE/NOOP). |
| `MemoryCompactionService` | Periodic sweep merging near-duplicate memories. |
| `MemoryConsolidationService` | Shared LLM-based dedup logic with `SemaphoreSlim` lock serializing all memory writes. |
| `SchedulerService` | SQLite-backed one-shot and cron recurring tasks. 10s tick interval. |
| `Outbox` | Durable outbound gateway: one `Outbox` row per send in `messages.db`, inline dispatch, policy (dedup/caps/breaker), Bridge delivery reports, `OutboxSweeper`. See `docs/event-log.md`. |
| Reply rule | Directed owner messages end with exactly one `reply_outcome` (`replied`, `empty`, `error_notice`, `reply_failed`, `cancelled`, `merged`); `ReplyRule`, `ReplyObligation`. |
| `ModelProvider` | Shared model name provider (`IModelProvider`). Breaks circular DI between AgentRuntime and memory services. |

### Memory system flow

1. After each response: user+assistant messages appended to extraction buffer on `AgentSession`
2. Buffer accumulates throughout the conversation — no extraction while context is active
3. On compaction (65% context window, idle, manual, emergency, seeded): buffer flushed → `MemoryExtractionService` → LLM extracts facts → `MemoryConsolidationService` decides ADD/UPDATE/DELETE/NOOP
4. All memory writes serialized through consolidation lock (shared by extraction, ingest tool, compaction)
5. Nightly (owner zone, default 03:30–06:00): `NightlyConsolidationService` runs compaction, memory hygiene (guarded deletes recorded as `memory_invalidated`), memory verify (memories corrected against the previous days' owner messages, `memory_verified`), memory index (a validated topic map of what the memories are about, built from their titles, shown after `## Memory` on private channels only, stored in the encrypted `messages.db`; cleared when memories are deleted or retitled), digest refresh and a review that proposes line-level self-notes/skill edits for owner approval in Bridge Settings (review/curate paused by default, `pausedSteps`) — see docs/consolidation.md

### Conversation compaction

`CompactionOrchestrator.CompactConversationAsync` evicts the turns older than the recent window (`PreserveRecentTurns`, budget `PreserveBudgetRatio`) into the conversation's rolling digest (`ConversationDigests` in `messages.db`, one LLM merge per compaction, store-then-mutate, fallback keeps the old text and records a gap) when context reaches 65% of the window. The digest is rendered as prompt message [1]; the per-call state tail is the last message. Triggered at 5 sites: idle, regular (tool loop), emergency (context overflow), manual `/compact`, seeded history. The extraction buffer is always flushed first. See docs/context-compiler.md.

### Cross-channel session transfer

`transfer_session` and `revert_transfer` tools let the agent move a conversation's context across channels (`"let's continue in voice"`). Uses an `ITopicSlicer` LLM call to find the topic boundary, then seeds the target session via `IAgentRuntime.TransferSessionAsync`. After seeding, emits a proactive greeting via the shared `IProactiveMessageDispatcher` — so voice channels with an absent user get the Bridge-side ring/invite flow automatically (see `docs/architecture.md` for the full picture).

## Key patterns

- **Logging**: Source-generated `[LoggerMessage]` on `partial` classes. Structured, zero-allocation.
- **DI**: Explicit constructor injection in `Program.cs` (not attribute-based). Memory services are nullable on `AgentRuntime` for backward compatibility.
- **Tools**: Implement `IAgentTool` with `Name`, `Description`, `ParametersSchema` (JSON Schema string), `ExecuteAsync`. Registered as singletons.
- **Channels**: Implement `IChannel` plus optional capability interfaces (`IChannelWithStreaming`, `IChannelWithPairing`). Consumers check via pattern matching.
- **Config**: YAML with `${ENV_VAR:-default}` substitution. Runtime-mutable memory settings via `IOptionsMonitor` + `MemorySettingsStore`.
- **LLM JSON parsing**: `PropertyNameCaseInsensitive = true` with camelCase JSON in prompts. Use `MemoryConsolidationService.StripToJson()` to strip markdown fences.
- **Thread safety**: `AgentSession.syncLock` for history and extraction buffer. Per-channel `SemaphoreSlim` in `AgentRuntime` for message serialization.

## Project layout

```
src/
  Cortex.Contained.Contracts/        Shared interfaces, DTOs, SignalR contracts
  Cortex.Contained.Agent.Host/       AI agent (Docker) — runtime, tools, memory
  Cortex.Contained.Bridge/           Windows service — web UI, channels, secrets
  Cortex.Contained.Channels.*/       Channel implementations (WebChat, Discord, Voice)
  Cortex.Contained.Speech/           STT/TTS engines (Whisper, Kokoro, Silero)
  Cortex.Contained.Common/           Shared Windows utilities
lib/
  memory-mcp/                        Semantic memory library (git submodule)
tests/
  *.Tests/                           Unit tests (xUnit + NSubstitute)
  Cortex.Contained.Evals/            LLM evaluation tests
scripts/
  Start-Cortex.ps1                   Dev startup (build + run all)
  Build-AgentImage.ps1               Docker image build with versioning
```

## Reference docs

- [Architecture overview](docs/architecture.md) — system components, data flow, persistence, Docker setup
- [Multi-tenant architecture](docs/multi-tenant-architecture.md) — tenant isolation, routing, provisioning
- [Personality architecture](docs/personality-architecture.md) — persona/personality storage, delivery, and editing
- [API reference](docs/api-reference.md) — REST API endpoints
- [Security](docs/security.md) — threat model, DPAPI secrets, sandbox, auth
- [MCP plugin system](docs/mcp-plugin-system.md) — host-side MCP servers (stdio + HTTP) as native agent tools; how the catalog/invocations ride the Bridge↔agent SignalR hub; host-side auth (DPAPI / OAuth 2.1)
- [Design reference](docs/design-reference.md) — design patterns and conventions
- [Setup guide](docs/setup-guide.md) — installation and configuration
- [Self-update](docs/self-update.md) — how to deploy a cortex change to the running install (MSIX + agent image), detached from a coda session
- [Voice performance](docs/voice-performance.md) — how to measure live Discord voice latency: `.\scripts\Show-VoiceReport.ps1 -Days 7`, how to read it, before/after comparison
- [Voice dialog engine](docs/voice-dialog-engine.md) — the Pipecat `cortex-dialog` sidecar, the only Discord voice engine (the legacy in-process engine was removed in P4b; rollback = redeploy a previous version): protocol, speaker gate/wizard/recorder on Pipecat turns, backchannel-aware interruptions, proactive `speak`, cues, sidecar recovery, gated preemption (held turns: `HubInboundMessage.Held`, `HeldTurnPrefetcher` — no tool, no trace until confirmed), `[voice-turn]` telemetry and measuring live conversations (`scripts/voice-turn-report.py`), offline harness and gates
- [Reranker](docs/reranker.md) — the opt-in `cortex-reranker` sidecar after hybrid history/memory fusion: exposure, Bridge key, Self-Update coverage, Gate R workflow
- [History locator](docs/history-locator.md) — episodic history search (`history_search`/`history_read`), journal + FTS5 index, erasure workflow, D10 memory quarantine, smoke eval and behaviour gate
- [Event log and provenance](docs/event-log.md) — content-free events for messages, tools and sends; delivery reports; `event_get`; backfill; encryption at rest
- [Working memory](docs/working-memory.md) — ambient mode (always on for private channels): shared `<working_memory>` tail block kept by a background reflector (per-thread edit ops), Part B post-reply window compaction, rich system prompt (every memory title + full skills)
- [Nightly consolidation](docs/consolidation.md) — owner-zone night job: hooks, memory hygiene, memory verify, memory index, digest refresh, rule proposals and approval
- [Context compiler](docs/context-compiler.md) — per-call state tail (user-role `<state_snapshot>`) and rolling conversation digest; prompt cache layout
- [Replay evaluation](docs/replay-eval.md) — offline replay of the owner's past sessions under today's and the ambient settings (S0/S1/S1B/S2 × models): point-in-time reconstruction, blind pairwise judge in both orders with owner calibration, hygiene check, budget stop; Recall page card

## Build configuration

- **SDK**: .NET 10, `<LangVersion>latest</LangVersion>`
- **TreatWarningsAsErrors**: enabled globally
- **AnalysisLevel**: `latest-recommended`
- **Central package management**: `Directory.Packages.props`
- **Windows-specific projects**: Bridge, Voice, Common target `net10.0-windows`
- **Docker**: Multi-stage Dockerfile, `cortex-agent:latest` image, Ollama sidecar for embeddings
