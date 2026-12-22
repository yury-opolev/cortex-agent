# Voice P3 Gated Preemption Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship phase P3 of `docs/superpowers/specs/2026-12-21-natural-voice-dialog-design.md` (§4.3 "Gated preemption", §5 `turn_confirmed` / `turn_resumed`, §6, §8 gate "No tool ever runs on an unconfirmed turn (tests); median improves further"): the owner's voice turn reaches the agent as soon as it is transcribed, before Smart Turn's hold or the silence cap has decided it, without any trace or side effect until it is confirmed.

**Architecture:** In `cortex-dialog` a `CandidateStopStrategy` (Smart Turn's stop strategy) fires `on_user_turn_candidate` when the latest segment's transcript is final while the turn is still undecided; the emitter sends it once as `user_turn {preemptive: true}` (only while no agent turn is active and nothing plays), then `turn_confirmed {turnId, text, eosToConfirmMs}` when the turn processor ends the turn, or `turn_resumed {turnId}` when the user speaks again first (`Preemption`, wired into `BargeIn.speech_started`). The same `turn_resumed` reopens a turn decided ≤ 1.5 s ago that has played nothing (`AgentBridge.withdraw`), and the next turn carries both parts. The Bridge (`DialogPreemption`) checks the candidate's speaker and sends it to the agent **held** (`InboundMessage` properties `voiceHeld`/`voiceHeldAction` → `HubInboundMessage.Held`); on confirmation with the same words it sends the release (an ordinary turn message reusing the speaker check), otherwise a discard (+ the final text as an ordinary turn); 5 s without confirmation discards. The agent (`HeldTurnPrefetcher`) never queues a held message: it starts only the turn's first LLM call on a copy of the conversation and buffers the stream; the released message is queued as a normal message and its turn's first `StreamLlmTurnAsync` takes the buffered stream when the conversation is exactly the copy — so the confirmation wait is spent thinking, while no tool runs, nothing is persisted, no reply outcome exists and nothing reaches the Bridge before release.

**Tech Stack:** Python 3.12 (pipecat-ai 1.19.0, pytest, websockets), Docker; .NET 10 / C# (xUnit, NSubstitute, `FakeTimeProvider`, `[LoggerMessage]`, `System.Threading.Channels`), PowerShell 7, GitHub Actions + GHCR.

---

## Verified facts this plan relies on (checked 2026-12-21)

- **Everything in this plan was prototyped and run, then reverted** (snapshots in the planning session). Sidecar (`python:3.12-slim`, pinned requirements): **196 passed** (P2: 186 + 10 new), incl. the end-to-end test on the real app: `speech_en.wav` was offered at **340 ms** after the end of speech and confirmed at **799 ms** (`[dialog-turn] … eosToTurnMs=340 … preemptive=true eosToConfirmMs=799`); `scripts/source_quality.py check`: 0 errors. C#: `Cortex.Contained.Channels.Discord.Tests` **484** passed, `Cortex.Contained.Bridge.Tests` **2205**, `Cortex.Contained.Agent.Host.Tests` **5262**, `Cortex.Contained.Contracts.Tests` **271**; `tests/voice_report` **13** passed; repo `scripts/source_quality.py check` 0 errors.
- **Pipecat 1.19.0 (read from the wheel, `pipecat/turns/…`):**
  - `TurnAnalyzerUserTurnStopStrategy` keeps `_text` (transcript since the last VAD start), `_vad_stopped`, `_vad_user_speaking`, `_turn_complete`; `_handle_transcription_finalized()` runs for a `TranscriptionFrame(finalized=True)` (and `TranscriptionFinalizedFrame`) and calls `_maybe_report_user_turn_stopped()`. A report ends the turn synchronously: the controller's handlers are registered `sync=True`, `_trigger_user_turn_stop` calls every stop strategy's `handle_user_turn_stopped()` → `_reset()` → `_text = ""`. So *after* `super()._handle_transcription_finalized()`, `_text and _vad_stopped and not _vad_user_speaking and not _turn_complete` means exactly "final transcript, user silent, turn still open" (a candidate).
  - `SegmentedSTTService.push_frame` marks a transcript `finalized` only when its segment is still the latest (`_transcribing_segment == _segment_count`); a VAD start increments the count, so a transcript overtaken by new speech is not final.
  - `BaseObject._register_event_handler(name, sync=True)` makes `_call_event_handler` await the handler inline; `UserTurnProcessor` registers its own events non-sync (each handler runs as a task), so the emitter's `on_user_turn_stopped` always runs after the candidate handler of the same turn.
  - `VADUserStartedSpeakingFrame` / `VADUserStoppedSpeakingFrame` / `InputAudioRawFrame` are `SystemFrame`s; `TranscriptionFrame` is a data frame (tests separate them with `SleepFrame`).
  - The user-turn stop timeout also fires `on_user_turn_stopped` (`_trigger_user_turn_stop(None, …)`), so every candidate is followed by a stop or a resume.
  - `from pipecat.turns.user_stop import TurnAnalyzerUserTurnStopStrategy` (already used by P2).
- **Agent:**
  - `PromptAssembler.BuildPromptAsync` reads only `session.ConversationId`, `SystemPromptSuffix`, `GetHistory()` and `ReadsDigest` and never modifies the session; `ConversationHistory` keeps message references (`Snapshot()`), and gluing / truncation (`AppendOrGlueAssistant`, `ReplaceOrAppendTrailingAssistant`) replace the record — so reference equality of the history detects any change.
  - The turn (`ProcessClaimedMessageAsync`) persists the user message (`messageStore.SaveMessageAsync`, the event log behind it), runs `TrimHistory(MaxHistory)`, builds the prompt each round, and only after the LLM stream calls tools, delivery, the reply rule, extraction and working memory — none of which a held message reaches, because it is never queued.
  - `AgentRuntime` sits at its code-quality allowances: class-lines **1892**, `GenerateResponseAsync` complexity 43 / function-lines 163, ctor function-lines 139 / 46 parameters. This plan moves `DescribeChangedFields` out (`SystemPromptConfigDiff`) and the request construction into `BuildTurnRequestAsync`, giving class-lines **1871**, `GenerateResponseAsync` **42 / 151** after the ratchet; the ctor is untouched (the prefetcher is created lazily).
  - SignalR uses the default JSON protocol, so the new `HubInboundMessage.Held` (record + enum) needs no protocol change; hub invocations per connection run one at a time, so hold → release → discard keep their order.
- **Bridge:**
  - `DiscordChannel`, `DiscordVoiceHandler` (and its ctor, 12 parameters), `ChannelLifecycleManager.RegisterChannels` and `HubClient` are at their allowances, so a new hub method (which would need a callback through all of them) is avoided: held/release/discard ride the existing `OnTranscription` → `MessageReceived` → `HubMessageDispatcher` → `SendMessage` path as message properties (one added line in the dispatcher's initializer; `OnChannelMessageReceivedAsync` complexity 19 unchanged).
  - `DiscordVoiceHandler.TryDispatchUtteranceAsync` (static, 9 parameters) builds the inbound message; the held marks are added inside the `onTranscription` delegate (`InboundMessage` is a record: `with { Properties = … }`).
  - `DiscordVoiceGate.EvaluateAsync` returns `ValueTask<VoiceGateDecision>`; `AudioConverter.BytesToShorts` returns `ReadOnlyMemory<short>`.
- Analyzer rules hit while prototyping: CA1068 (a `CancellationToken` must be the last parameter of a record ctor in tests), CA1859 (return `Task<SendMessageResult>`), CA1001 (a class owning a `CancellationTokenSource` must be `IDisposable`; the prefetch disposes it when it is dropped or read to the end).

## Spec deviations and decisions (P3)

1. **The held turn is buffered in the agent, not in the Bridge.** Spec §4.3 has the agent run the turn and the Bridge buffer its text. Running the real turn before confirmation would write the user message (history, `messages.db`, the event log), run `TrimHistory`, start the reply obligation and the working-memory/extraction bookkeeping — each would need staging and rollback, and the serial session loop would block on the confirmation. Instead a held message is not a turn at all: only its first LLM call starts (on a copy of the conversation + the held text) and its stream is buffered in the agent. The release is an ordinary message; its turn takes the buffered stream when the conversation is exactly the copy (same message objects, same text), else calls the LLM afresh. So: **no tool ever runs, nothing is persisted, no `reply_outcome` exists and nothing is streamed to the Bridge for an unconfirmed turn** (a discarded one leaves no trace; a released one is persisted exactly like any turn, with exactly one outcome), the session loop is never blocked, and pending drain/merge is untouched (a message arriving meanwhile changes the history, so the prefetch is dropped and the released turn simply runs normally). The Bridge therefore has nothing to buffer and needs no `AbortGeneration` for a held turn: `discard` cancels the buffered call.
2. **No new hub methods.** `Hold` / `Release` / `Discard` are a `HeldTurnRequest` on `HubInboundMessage` (`Held`), set from the channel message properties `voiceHeld` (turn id) / `voiceHeldAction` (`Hold`/`Release`/`Discard`, case-insensitive). See the Bridge facts above for why.
3. **The first tool call does not wait on a confirmation** (spec §4.3.2): it cannot happen at all before release, which is stricter. The held limit is 5 s on both sides (Bridge: discard; agent: `HoldLimit` drops the call); a released call not taken within 30 s (`ReleasedLimit`, its turn queued behind another) is dropped.
4. **When the agent does not hold:** the conversation has no session yet, a turn is running or queued, the session is due for idle compaction, or the text is empty — the release then runs as an ordinary turn. The Bridge does not offer a candidate while a discarded generation is still finishing (the P2 discard latch) or when the candidate's speaker check fails; such a candidate waits for its confirmation (`preemptive=deferred`). The candidate's speaker check is reused on release (verification moves off the post-confirmation path: a latency gain of its own).
5. **The sidecar offers a candidate** only while no agent turn is active, nothing is audible, no barge-in is pending and the VAD does not hear the user, once per candidate. Backchannel and interruption handling are unchanged.
6. **Merge window** (`DIALOG_MERGE_WINDOW_SECS`, 1.5 s): speech within 1.5 s of a decided turn that has played nothing (no first audio, not speaking, nothing audible) reopens it: `turn_resumed {turnId}` for that turn, its reply is dropped in the sidecar (`InterruptionFrame`), and the next turn's text starts with its words. The Bridge treats `turn_resumed` for a dispatched turn as an interruption with nothing heard (abort, or discard in a tool round, as P2). The fragment stays in the agent's history as an aborted user message, the merged turn repeats it — the legacy hold-back semantics (`CancelGenerationAndReabsorb`). `turn_resumed` also withdraws a candidate the turn ended without (a backchannel over the reply, no transcript).
7. **Telemetry values:** `[voice-turn] … outcome=dispatched|rejected|enrollment|empty|resumed preemptive=none|held|released|cancelled|deferred confirmMs=…` (`held` = offered held, still undecided when logged; `cancelled` = the held call was discarded: other words, the user went on, or 5 s passed; `deferred` = offered but not held). `confirmMs` is the sidecar's `eosToConfirmMs`; `eosToTurnMs` of a preemptive turn is when it was offered. The sidecar line gains `preemptive=true|false eosToConfirmMs=…`, and a withdrawn candidate logs `[dialog-candidate] turn=… outcome=resumed eosToCandidateMs=…`.
8. **`DIALOG_PREEMPTION`** (default `true`) switches candidates off; switches now parse `true/false/1/0/yes/no/on/off` (before, `bool("false")` would have been `True`).
9. **Offline gate:** the harness fake agent "thinks" `--think-ms` (1500 ms, a typical time to first token) from the moment it gets a turn — the candidate for preemptive turns — and answers only after `turn_confirmed`. The gain is measured against a reference run with `DIALOG_PREEMPTION=false`.

## File map

| File | Responsibility | Task |
|---|---|---|
| `lib/cortex-dialog/cortex_dialog/protocol.py`, `config.py` (+ `tests/test_config.py`) | `turn_confirmed.eosToConfirmMs`; `preemption`, `merge_window_secs`; switch parsing | 1 |
| `cortex_dialog/turns.py` (+ `tests/test_turns.py`) | `offer` / `confirm` / `reopenable`; record fields | 2 |
| `cortex_dialog/user_turns.py`, `cortex_dialog/preemption.py` (+ `tests/test_user_turns.py`, `tests/test_preemption.py`) | collector `peek`/`speaking`, `merge_turns`; candidate strategy; `Preemption`; emitter offers/confirms | 3 |
| `cortex_dialog/barge_in.py`, `cortex_dialog/agent_bridge.py` (+ tests) | speech reopens (`reopen`); `withdraw` | 4 |
| `cortex_dialog/pipeline.py`, `harness/client.py`, `harness/barge_in.py`, `harness/report.py`, `harness/__main__.py` (+ `tests/test_harness.py`, `tests/test_end_to_end.py`) | wiring; held fake agent, `--think-ms`, preemption report | 5 |
| `lib/cortex-dialog/README.md`; parent gitlink | docs, PR, merge, release, pointer | 6 |
| `src/Cortex.Contained.Contracts/Hub/HeldTurnRequest.cs`, `Hub/HubTypes.cs`, `src/Cortex.Contained.Bridge/Channels/HubMessageDispatcher.cs` (+ `tests/Cortex.Contained.Contracts.Tests/HeldTurnRequestTests.cs`) | the held-turn request and its mapping | 7 |
| `src/Cortex.Contained.Agent.Host/Agent/HeldTurnPrefetcher.cs` (+ `HeldTurnPrefetcherTests.cs`) | hold/release/discard, buffered first call, limits | 8 |
| `Agent/AgentRuntime.cs`, `Agent/SystemPromptConfigDiff.cs`, `quality/baseline.json` (+ `Agent/HeldTurnTests.cs`) | wiring, extraction, ratchet; the "no tool / no trace" tests | 9 |
| `src/Cortex.Contained.Channels.Discord/Dialog/{DialogMessages,VoiceHeldTurn,DialogUserTurns}.cs` (+ `DialogUserTurnsTests.cs`) | protocol field, held marks, `OfferAsync`, `TurnDispatch` | 10 |
| `Dialog/VoiceTurnTelemetry.cs` (+ `VoiceTurnTelemetryTests.cs`) | `preemptive` / `confirmMs` | 11 |
| `Dialog/DialogPreemption.cs`, `Dialog/PipecatVoiceEngine.cs` (+ `PipecatVoiceEngineTests.cs`) | the Bridge's side of preemption | 12 |
| `scripts/voice-turn-report.py`, `tests/voice_report/test_voice_turn_report.py` | preemption share and gain | 13 |
| `docker-compose.yml` | new digest | 14 |
| `docs/voice-dialog-engine.md`, `CLAUDE.md` | docs | 15 |
| `docs/superpowers/results/2026-12-21-voice-p3-offline-gate.{md,json}` | operational gate | 16 |

Task order: 1 → … → 6 on one submodule branch `feat/p3-preemption` (merged and released in Task 6); 7 → 8 → 9; 7 → 10 → 11 → 12; 13 independent; 14 needs 6; 15 after 14; 16 last. Each sidecar task runs only its own test files until Task 5 runs the whole suite (the pipeline keeps its P2 wiring until Task 5).

**Running the sidecar tests** (as in P0/P2), from `lib\cortex-dialog` in PowerShell:

```powershell
function Invoke-DialogTests { docker run --rm -v "${PWD}:/w" -w /w -v cortex-dialog-pip:/root/.cache/pip python:3.12-slim sh -c "pip install -q --root-user-action=ignore -r requirements-dev.txt && python $($args -join ' ')" }
```

The source-quality checker walks the working tree, so run it on the host: `python scripts/source_quality.py check`.

**Running the C# tests:** `dotnet test tests\<Project> --filter "<filter>"`. If a build fails with `Stale baseline; run ratchet`, run `dotnet run --project tools\Cortex.CodeQuality -- ratchet --root .` (it only lowers allowances) and build again.

---

### Task 1 (cortex-dialog): protocol field and the preemption switches

**Files:**
- Modify: `lib/cortex-dialog/cortex_dialog/protocol.py`, `lib/cortex-dialog/cortex_dialog/config.py`
- Test: `lib/cortex-dialog/tests/test_config.py`

- [ ] **Step 1: Create the branch**

```powershell
cd lib\cortex-dialog
git fetch origin
git checkout -b feat/p3-preemption origin/main
```

- [ ] **Step 2: Write the failing test**

Apply to `tests/test_config.py`:

```diff
--- a/tests/test_config.py
+++ b/tests/test_config.py
@@ -17,6 +17,12 @@
     assert config.tts_url == "http://uni-voices:8000"
 
 
+def test_preemption_is_on_by_default_and_switches_read_words():
+    assert DialogConfig.from_env({}).preemption and DialogConfig.from_env({}).merge_window_secs == 1.5
+    for word, expected in (("false", False), ("0", False), ("off", False), ("true", True), ("ON", True)):
+        assert DialogConfig.from_env({"DIALOG_PREEMPTION": word}).preemption is expected, word
+
+
 def test_voice_for_routes_russian_and_falls_back_to_english():
     config = DialogConfig()
     assert config.voice_for("ru") == ("silero-v5-russian", "kseniya")
```

- [ ] **Step 3: Run it to see it fail**

Run: `Invoke-DialogTests -m pytest -q tests/test_config.py`
Expected: FAIL — `AttributeError: 'DialogConfig' object has no attribute 'preemption'`.

- [ ] **Step 4: Implement**

Replace `cortex_dialog/config.py` with:

```python
"""Runtime configuration from environment variables. The sidecar holds no secrets."""
import os
from dataclasses import dataclass, fields

TRUE_WORDS = ("1", "true", "yes", "on")


def parse_value(default, raw):
    """`raw` as the type of `default` (bool("false") would be True, so switches are read as words)."""
    if isinstance(default, bool):
        return raw.lower() in TRUE_WORDS
    return type(default)(raw)


@dataclass(frozen=True)
class DialogConfig:
    stt_url: str = "http://stt:8000"
    tts_url: str = "http://uni-voices:8000"
    tts_voice_en: str = "kokoro:af_heart"
    tts_voice_ru: str = "silero-v5-russian:kseniya"
    in_sample_rate: int = 16000
    out_sample_rate: int = 48000
    vad_confidence: float = 0.7
    vad_start_secs: float = 0.2
    vad_stop_secs: float = 0.2
    silence_cap_secs: float = 2.5
    turn_hold_secs: float = 0.6
    turn_unsure_hold_secs: float = 0.9
    turn_sure_probability: float = 0.9
    stt_timeout_secs: float = 10.0
    tts_timeout_secs: float = 30.0
    barge_in_window_secs: float = 1.5
    barge_in_min_words: int = 2
    barge_in_min_speech_secs: float = 0.7
    playback_lead_secs: float = 0.2
    cue_after_secs: float = 1.5
    clause_min_chars: int = 30
    preemption: bool = True
    merge_window_secs: float = 1.5

    @classmethod
    def from_env(cls, env=None):
        """Every field is overridable as DIALOG_<FIELD NAME IN CAPITALS>, e.g. DIALOG_STT_URL; a switch reads
        true/false (also 1/0, yes/no, on/off)."""
        env = os.environ if env is None else env
        values = {}
        for item in fields(cls):
            raw = env.get(f"DIALOG_{item.name.upper()}")
            if raw is not None and raw.strip():
                values[item.name] = parse_value(item.default, raw.strip())
        config = cls(**values)
        return cls(**{**values, "stt_url": config.stt_url.rstrip("/"), "tts_url": config.tts_url.rstrip("/")})

    def voice_for(self, language):
        """(engine, voice) of the uni-voices voice for a language; English for anything else."""
        engine, _, voice = (self.tts_voice_ru if language == "ru" else self.tts_voice_en).partition(":")
        return engine, voice
```

Apply to `cortex_dialog/protocol.py` (the existing `test_every_message_round_trips` covers the new field):

```diff
--- a/cortex_dialog/protocol.py
+++ b/cortex_dialog/protocol.py
@@ -68,13 +68,17 @@
 
 @dataclass(frozen=True)
 class TurnConfirmed(Message):
+    """The preemptive `user_turn` of the same id is a turn: `text` is its final text."""
     type: ClassVar[str] = "turn_confirmed"
     turn_id: str
     text: str
+    eos_to_confirm_ms: int = -1
 
 
 @dataclass(frozen=True)
 class TurnResumed(Message):
+    """The user went on: the preemptive `user_turn` (or a turn confirmed moments ago that played nothing) is
+    withdrawn; the next turn carries its words."""
     type: ClassVar[str] = "turn_resumed"
     turn_id: str
 
```

- [ ] **Step 5: Run the tests to see them pass**

Run: `Invoke-DialogTests -m pytest -q tests/test_config.py tests/test_protocol.py`
Expected: PASS (`11 passed`).

- [ ] **Step 6: Commit**

```powershell
git add cortex_dialog/config.py cortex_dialog/protocol.py tests/test_config.py
git commit -m "Preemption switches and the confirmation time on turn_confirmed" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 2 (cortex-dialog): the turn tracker offers, confirms and reopens turns

**Files:**
- Modify: `lib/cortex-dialog/cortex_dialog/turns.py`
- Test: `lib/cortex-dialog/tests/test_turns.py`

- [ ] **Step 1: Write the failing tests**

Apply to `tests/test_turns.py` (two expected log lines gain `preemptive=false eosToConfirmMs=-1`; two new tests):

```diff
--- a/tests/test_turns.py
+++ b/tests/test_turns.py
@@ -1,6 +1,13 @@
 import asyncio
 
-from cortex_dialog.protocol import BotStartedSpeaking, BotStoppedSpeaking, Interrupted, TurnFinished, UserTurn
+from cortex_dialog.protocol import (
+    BotStartedSpeaking,
+    BotStoppedSpeaking,
+    Interrupted,
+    TurnConfirmed,
+    TurnFinished,
+    UserTurn,
+)
 from cortex_dialog.turns import TurnTracker, report_finished
 from cortex_dialog.user_turns import CollectedTurn
 
@@ -43,7 +50,8 @@
     message, record = tracker.bot_stopped()
     assert message == BotStoppedSpeaking("t1", "Logged.", False)
     assert record.log_line() == ("[dialog-turn] turn=t1 audioMs=900 sttMs=250 eosToTurnMs=400 "
-                                 "firstAudioMs=1200 interrupted=false playedChars=7 cue=false falseInterrupts=0")
+                                 "firstAudioMs=1200 interrupted=false playedChars=7 cue=false falseInterrupts=0 "
+                                 "preemptive=false eosToConfirmMs=-1")
     assert tracker.active_turn_id is None
 
 
@@ -177,7 +185,7 @@
     outbox = RecordingOutbox()
     asyncio.run(report_finished(outbox, record))
     assert outbox.sent == [TurnFinished("t1", True, 1)]
-    assert record.log_line().endswith("cue=true falseInterrupts=1")
+    assert record.log_line().endswith("cue=true falseInterrupts=1 preemptive=false eosToConfirmMs=-1")
 
 
 def test_an_interrupted_turn_reports_its_cue_and_false_interruptions():
@@ -194,3 +202,27 @@
     assert tracker.language == "ru"
     tracker.interrupt()
     assert tracker.language == "en"
+
+
+def test_an_offered_candidate_is_not_active_until_it_is_confirmed_under_its_own_id():
+    clock = Clock()
+    tracker = TurnTracker(clock=clock, new_id=lambda: "c1")
+    collected = CollectedTurn("Log a set.", 900, 100.0, 250, speech_start_ms=4200, speech_end_ms=5100, vad_stop_ms=210)
+    clock.now = 100.3
+    candidate = tracker.offer(collected, "en", verdict=(0.93, 41))
+    assert candidate == UserTurn("c1", "Log a set.", "en", True, 900, 300, 250, 210, 41, 0.93, 4200, 5100)
+    assert tracker.active_turn_id is None
+    clock.now = 100.9
+    assert tracker.confirm(collected, candidate) == TurnConfirmed("c1", "Log a set.", 900)
+    assert tracker.accepts("c1")
+    record = tracker.agent_done()
+    assert record.log_line().endswith("eosToTurnMs=300 firstAudioMs=-1 interrupted=false playedChars=0 cue=false "
+                                      "falseInterrupts=0 preemptive=true eosToConfirmMs=900")
+
+
+def test_a_turn_can_be_reopened_until_its_reply_is_heard():
+    clock = Clock()
+    tracker, _ = tracker_with_turn(clock)
+    assert tracker.reopenable("t1") and not tracker.reopenable("t0")
+    tracker.bot_started()
+    assert not tracker.reopenable("t1")
```

- [ ] **Step 2: Run them to see them fail**

Run: `Invoke-DialogTests -m pytest -q tests/test_turns.py`
Expected: FAIL — the two log-line assertions (the record has no `preemptive=… eosToConfirmMs=…` yet) and `AttributeError: 'TurnTracker' object has no attribute 'offer'` / `'reopenable'`.

- [ ] **Step 3: Implement**

Replace `cortex_dialog/turns.py` with:

```python
"""Per-session turn bookkeeping: the active agent turn, what of it was played, and its timings.

Pure (no Pipecat): the processors feed it events and send the messages it returns. A turn is
active from its `user_turn` until the agent is done and nothing is left to play (no response still
being synthesized or played, the bot not speaking), or until it is interrupted or cancelled. Messages for any other
turn id are stale and dropped.
"""
import secrets
import time
from dataclasses import dataclass, field

from loguru import logger

from cortex_dialog.protocol import (
    BotStartedSpeaking,
    BotStoppedSpeaking,
    Interrupted,
    TurnConfirmed,
    TurnFinished,
    UserTurn,
)


@dataclass(frozen=True)
class TurnRecord:
    turn_id: str
    audio_ms: int
    stt_ms: int
    eos_to_turn_ms: int
    first_audio_ms: int
    interrupted: bool
    played_chars: int
    cue: bool = False
    false_interrupts: int = 0
    preemptive: bool = False
    eos_to_confirm_ms: int = -1

    def log_line(self):
        """Content-free per-turn timing line; every ...Ms is measured from the end of speech. A preemptive
        turn's eosToTurnMs is when it was offered, eosToConfirmMs when it was confirmed (-1 otherwise)."""
        return (f"[dialog-turn] turn={self.turn_id} audioMs={self.audio_ms} sttMs={self.stt_ms} "
                f"eosToTurnMs={self.eos_to_turn_ms} firstAudioMs={self.first_audio_ms} "
                f"interrupted={str(self.interrupted).lower()} playedChars={self.played_chars} "
                f"cue={str(self.cue).lower()} falseInterrupts={self.false_interrupts} "
                f"preemptive={str(self.preemptive).lower()} eosToConfirmMs={self.eos_to_confirm_ms}")


@dataclass
class _Turn:
    turn_id: str
    language: str
    audio_ms: int
    stt_ms: int
    eos_at: float
    eos_to_turn_ms: int
    preemptive: bool = False
    eos_to_confirm_ms: int = -1
    first_audio_at: float | None = None
    text_seen: bool = False
    agent_done: bool = False
    bot_speaking: bool = False
    open_responses: int = 0
    cue: bool = False
    false_interrupts: int = 0
    played: list[str] = field(default_factory=list)

    def played_text(self):
        return " ".join(part for part in self.played if part)


class TurnTracker:
    def __init__(self, clock=time.time, new_id=lambda: secrets.token_hex(4)):
        self._clock = clock
        self._new_id = new_id
        self._turn = None

    @property
    def active_turn_id(self):
        return self._turn.turn_id if self._turn else None

    @property
    def language(self):
        """The active turn's language (cues are spoken in it); English without a turn."""
        return self._turn.language if self._turn else "en"

    def accepts(self, turn_id):
        return self._turn is not None and turn_id == self._turn.turn_id

    def begin(self, collected, language, verdict=None):
        """A user turn was decided (`collected`: user_turns.CollectedTurn, `verdict`: Smart Turn's
        (probability, ms) or None): it becomes the active turn, and any earlier one is dropped."""
        message = self._user_turn(self._new_id(), collected, language, verdict, preemptive=False)
        self._activate(message, collected, eos_to_confirm_ms=-1)
        return message

    def offer(self, collected, language, verdict=None):
        """A candidate (gated preemption): the user stopped and all of it is transcribed, but the turn is
        not decided yet. Its `user_turn {preemptive: true}`; it becomes active only when confirmed."""
        return self._user_turn(self._new_id(), collected, language, verdict, preemptive=True)

    def confirm(self, collected, candidate):
        """The candidate's turn was decided: it becomes the active turn under the candidate's id."""
        self._activate(candidate, collected, eos_to_confirm_ms=self._since(collected.eos_at))
        return TurnConfirmed(candidate.turn_id, collected.text, self._turn.eos_to_confirm_ms)

    def reopenable(self, turn_id):
        """The active turn has played nothing and plays nothing: the user may still go on with it."""
        turn = self._turn
        return self.accepts(turn_id) and turn.first_audio_at is None and not turn.bot_speaking

    def _user_turn(self, turn_id, collected, language, verdict, preemptive):
        probability, smart_turn_ms = verdict if verdict is not None else (-1.0, -1)
        return UserTurn(turn_id, collected.text, language, preemptive, collected.audio_ms,
                        self._since(collected.eos_at), collected.stt_ms, collected.vad_stop_ms, smart_turn_ms,
                        probability, collected.speech_start_ms, collected.speech_end_ms)

    def _activate(self, message, collected, eos_to_confirm_ms):
        self._turn = _Turn(message.turn_id, message.language, collected.audio_ms, collected.stt_ms, collected.eos_at,
                           message.eos_to_turn_ms, message.preemptive, eos_to_confirm_ms)

    def _since(self, eos_at):
        return max(0, round((self._clock() - eos_at) * 1000))

    def agent_text(self):
        self._turn.text_seen = True

    def agent_done(self):
        """The agent finished; the turn ends now unless some of its reply is still to be played."""
        self._turn.agent_done = True
        return self._finish_if_played()

    def response_started(self):
        """A response (the text up to a tool round or the end of the reply) went to speech synthesis."""
        self._turn.open_responses += 1

    def response_played(self, turn_id):
        """A response left the output transport: all of its audio (if any) was played."""
        if not self.accepts(turn_id):
            return None
        self._turn.open_responses = max(0, self._turn.open_responses - 1)
        return self._finish_if_played()

    def cue_due(self, turn_id):
        """Nothing of the turn was spoken or is being synthesized, and it had no cue yet."""
        turn = self._turn
        return (self.accepts(turn_id) and not turn.cue and turn.first_audio_at is None
                and turn.open_responses == 0)

    def mark_cue(self):
        if self._turn is not None:
            self._turn.cue = True

    def false_interrupt(self):
        """The user spoke over the reply, but only a backchannel: playback resumed."""
        if self._turn is not None:
            self._turn.false_interrupts += 1

    def on_played(self, text):
        if self._turn is not None and text.strip():
            self._turn.played.append(text.strip())

    def bot_started(self):
        if self._turn is None:
            return BotStartedSpeaking(None)
        self._turn.bot_speaking = True
        if self._turn.first_audio_at is None:
            self._turn.first_audio_at = self._clock()
        return BotStartedSpeaking(self._turn.turn_id)

    def bot_stopped(self):
        """Returns the bot_stopped_speaking message and, when the reply is complete, the record."""
        if self._turn is None:
            return BotStoppedSpeaking(None), None
        self._turn.bot_speaking = False
        message = BotStoppedSpeaking(self._turn.turn_id, self._turn.played_text(), False)
        return message, self._finish_if_played()

    def interrupt(self):
        """The user took the floor: an active turn is interrupted with what was played of it."""
        if self._turn is None:
            return None, None
        turn = self._turn
        message = Interrupted(turn.turn_id, turn.played_text(), turn.cue, turn.false_interrupts)
        return message, self._finish(interrupted=True)

    def cancel(self, turn_id):
        """A Bridge-side abort of the active turn; nothing is reported back."""
        return self._finish(interrupted=True) if self.accepts(turn_id) else None

    def _finish_if_played(self):
        turn = self._turn
        if turn.agent_done and turn.open_responses == 0 and not turn.bot_speaking:
            return self._finish(interrupted=False)
        return None

    def _finish(self, interrupted):
        turn, self._turn = self._turn, None
        first_audio_ms = -1
        if turn.first_audio_at is not None:
            first_audio_ms = max(0, round((turn.first_audio_at - turn.eos_at) * 1000))
        return TurnRecord(turn.turn_id, turn.audio_ms, turn.stt_ms, turn.eos_to_turn_ms, first_audio_ms,
                          interrupted, len(turn.played_text()), turn.cue, turn.false_interrupts, turn.preemptive,
                          turn.eos_to_confirm_ms)


async def report_finished(outbox, record):
    """Logs a finished turn's record and, for a reply that completed, tells the Bridge."""
    if record is None:
        return
    logger.info(record.log_line())
    if not record.interrupted:
        await outbox.send(TurnFinished(record.turn_id, record.cue, record.false_interrupts))
```

- [ ] **Step 4: Run the tests to see them pass**

Run: `Invoke-DialogTests -m pytest -q tests/test_turns.py`
Expected: PASS (`21 passed`).

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/turns.py tests/test_turns.py
git commit -m "Turn tracker: offer a candidate, confirm it under its id, tell whether a turn can be reopened" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 3 (cortex-dialog): candidates — the stop strategy, `Preemption` and the emitter

**Files:**
- Create: `lib/cortex-dialog/cortex_dialog/preemption.py`, `lib/cortex-dialog/tests/test_preemption.py`
- Modify: `lib/cortex-dialog/cortex_dialog/user_turns.py`
- Test: `lib/cortex-dialog/tests/test_user_turns.py`

- [ ] **Step 1: Write the failing tests**

Create `tests/test_preemption.py` (the strategy runs in a real `UserTurnProcessor` with Smart Turn's verdict scripted to 0.95, i.e. a 0.6 s hold; the audio frames carry the silence the hold counts):

```python
import asyncio
import time

from pipecat.frames.frames import (
    InputAudioRawFrame,
    TranscriptionFrame,
    VADUserStartedSpeakingFrame,
    VADUserStoppedSpeakingFrame,
)
from pipecat.tests.utils import SleepFrame, run_test
from pipecat.turns.user_start import VADUserTurnStartStrategy
from pipecat.turns.user_turn_processor import UserTurnProcessor
from pipecat.turns.user_turn_strategies import UserTurnStrategies

from cortex_dialog.preemption import CandidateStopStrategy, Preemption
from cortex_dialog.protocol import TurnResumed, UserTurn
from cortex_dialog.session import Session
from cortex_dialog.turns import TurnTracker
from cortex_dialog.user_turns import CollectedTurn
from tests.test_smart_turn import SILENCE, SPEECH, analyzer


def mic(chunk, frames):
    return [InputAudioRawFrame(audio=chunk, sample_rate=16000, num_channels=1) for _ in range(frames)]


def utterance(silence_before_transcript_ms, silence_after_ms):
    """Speech, the VAD stop, silence, the segment's final transcript, more silence."""
    now = time.time()
    return [VADUserStartedSpeakingFrame(start_secs=0.2, timestamp=now), *mic(SPEECH, 25),
            VADUserStoppedSpeakingFrame(stop_secs=0.2, timestamp=now), *mic(SILENCE, silence_before_transcript_ms // 20),
            SleepFrame(sleep=0.05), TranscriptionFrame("Log a set.", "", "2026-12-21T00:00:00Z", finalized=True),
            SleepFrame(sleep=0.05), *mic(SILENCE, silence_after_ms // 20), SleepFrame(sleep=0.1)]


def turn_events(frames):
    """The candidate and stop events of a turn processor like the pipeline's (Smart Turn's verdict scripted at 0.95,
    so a 0.6 s hold)."""
    stop = CandidateStopStrategy(turn_analyzer=analyzer(0.95, hold_secs=0.6))
    strategies = UserTurnStrategies(start=[VADUserTurnStartStrategy(enable_interruptions=False)], stop=[stop])
    processor = UserTurnProcessor(user_turn_strategies=strategies, user_turn_stop_timeout=4.5)
    events = []

    async def on_candidate(strategy):
        events.append("candidate")

    async def on_stopped(processor, strategy):
        events.append("stopped")

    stop.add_event_handler("on_user_turn_candidate", on_candidate)
    processor.add_event_handler("on_user_turn_stopped", on_stopped)
    asyncio.run(run_test(processor, frames_to_send=frames))
    return events


def test_a_final_transcript_inside_the_hold_is_a_candidate_before_the_hold_ends_the_turn():
    assert turn_events(utterance(silence_before_transcript_ms=100, silence_after_ms=700)) == ["candidate", "stopped"]


def test_a_transcript_after_the_hold_ends_the_turn_without_a_candidate():
    assert turn_events(utterance(silence_before_transcript_ms=700, silence_after_ms=200)) == ["stopped"]


class RecordingOutbox:
    def __init__(self):
        self.sent = []

    async def send(self, message):
        self.sent.append(message)


class Clock:
    def __init__(self):
        self.now = 50.0

    def __call__(self):
        return self.now


def preemption(withdrawn=True, window=1.5):
    clock, calls = Clock(), []

    async def withdraw(turn_id):
        calls.append(turn_id)
        return withdrawn

    session = Session(TurnTracker(), RecordingOutbox(), gate=None)
    return Preemption(session, withdraw, enabled=True, merge_window_secs=window, clock=clock), session, clock, calls


CANDIDATE = UserTurn("c1", "Log a set", "en", True)
FIRST = CollectedTurn("Wait, wait.", 900, 10.0, 200, speech_start_ms=1000, speech_end_ms=1900)
THEN = CollectedTurn("I need the timer.", 1100, 12.0, 300, speech_start_ms=2600, speech_end_ms=3700, vad_stop_ms=220)


def test_speech_after_a_candidate_withdraws_it():
    rules, session, _, calls = preemption()
    rules.offer(CANDIDATE)
    assert asyncio.run(rules.reopen())
    assert session.outbox.sent == [TurnResumed("c1")] and rules.offered is None and calls == []
    assert not asyncio.run(rules.reopen())


def test_a_turn_decided_moments_ago_is_reopened_and_its_words_lead_the_next_turn():
    rules, session, clock, calls = preemption()
    rules.confirmed("t1", FIRST)
    clock.now += 1.2
    assert asyncio.run(rules.reopen())
    assert session.outbox.sent == [TurnResumed("t1")] and calls == ["t1"]
    assert rules.merged(THEN, keep=True) == CollectedTurn("Wait, wait. I need the timer.", 2000, 12.0, 300, 1000, 3700, 220)
    assert rules.merged(None) == FIRST and rules.merged(THEN) == THEN


def test_a_turn_is_not_reopened_after_the_merge_window_or_once_it_was_heard():
    rules, session, clock, calls = preemption()
    rules.confirmed("t1", FIRST)
    clock.now += 1.6
    assert not asyncio.run(rules.reopen()) and calls == []
    heard, session, _, calls = preemption(withdrawn=False)
    heard.confirmed("t1", FIRST)
    assert not asyncio.run(heard.reopen()) and calls == ["t1"] and session.outbox.sent == []
    assert heard.merged(THEN) == THEN
```

Apply to `tests/test_user_turns.py` (the emitter now takes a `Preemption` and the stop strategy; three new tests):

```diff
--- a/tests/test_user_turns.py
+++ b/tests/test_user_turns.py
@@ -10,7 +10,8 @@
 )
 from pipecat.tests.utils import run_test
 
-from cortex_dialog.protocol import UserStartedSpeaking, UserStoppedSpeaking, UserTurn
+from cortex_dialog.preemption import Preemption
+from cortex_dialog.protocol import TurnConfirmed, TurnResumed, UserStartedSpeaking, UserStoppedSpeaking, UserTurn
 from cortex_dialog.session import Session
 from cortex_dialog.turns import TurnTracker
 from cortex_dialog.user_turns import CollectedTurn, TranscriptCollector, UserTurnEmitter
@@ -52,12 +53,18 @@
 class FakeCollector:
     def __init__(self, turn):
         self.turn = turn
+        self.speaking = False
+
+    def peek(self):
+        return self.turn
 
     def take(self):
         return self.turn
 
 
 class FakeBargeIn:
+    pending = False
+
     def __init__(self, keep=True):
         self.keep = keep
         self.ended = []
@@ -82,9 +89,20 @@
         asyncio.run(self.handlers[name](self, None))
 
 
-def attached(collector, session, barge_in):
-    processor = FakeTurnProcessor()
-    UserTurnEmitter(collector, session, barge_in, Verdicts()).attach(processor)
+async def nothing_withdrawn(turn_id):
+    return False
+
+
+class FakeStopStrategy(FakeTurnProcessor):
+    def fire(self, name):
+        asyncio.run(self.handlers[name](self))
+
+
+def attached(collector, session, barge_in, preemption=False):
+    processor, strategy = FakeTurnProcessor(), FakeStopStrategy()
+    rules = Preemption(session, nothing_withdrawn, enabled=preemption, merge_window_secs=1.5)
+    UserTurnEmitter(collector, session, barge_in, Verdicts(), rules).attach(processor, strategy)
+    processor.candidate = lambda: strategy.fire("on_user_turn_candidate")
     return processor
 
 
@@ -115,3 +133,44 @@
     attached(FakeCollector(CollectedTurn("Yeah.", 300, 1.0, 100)), session, barge_in).fire("on_user_turn_stopped")
     assert session.outbox.sent == [UserStoppedSpeaking()] and barge_in.ended == ["Yeah."]
     assert session.tracker.active_turn_id is None
+
+
+class FakeGate:
+    holds_audio = False
+
+
+def test_a_candidate_is_offered_then_confirmed_under_its_id():
+    clock = iter([12.5, 13.1])
+    session = Session(TurnTracker(clock=lambda: next(clock), new_id=lambda: "c1"), RecordingOutbox(), FakeGate())
+    turn = CollectedTurn("Log a set.", 1500, 12.2, 300, 8000, 9500, 220)
+    processor = attached(FakeCollector(turn), session, FakeBargeIn(), preemption=True)
+    processor.candidate()
+    processor.candidate()
+    assert not session.tracker.accepts("c1")
+    processor.fire("on_user_turn_stopped")
+    assert session.outbox.sent == [UserTurn("c1", "Log a set.", "en", True, 1500, 300, 300, 220, 35, 0.97, 8000, 9500),
+                                   UserStoppedSpeaking(), TurnConfirmed("c1", "Log a set.", 900)]
+    assert session.tracker.accepts("c1")
+
+
+def test_no_candidate_while_preemption_is_off_the_user_speaks_or_an_agent_turn_is_active():
+    turn = CollectedTurn("Log a set.", 1500, 12.2, 300)
+    off = Session(TurnTracker(), RecordingOutbox(), FakeGate())
+    attached(FakeCollector(turn), off, FakeBargeIn()).candidate()
+    speaking, collector = Session(TurnTracker(), RecordingOutbox(), FakeGate()), FakeCollector(turn)
+    collector.speaking = True
+    attached(collector, speaking, FakeBargeIn(), preemption=True).candidate()
+    busy = Session(TurnTracker(new_id=lambda: "t0"), RecordingOutbox(), FakeGate())
+    busy.tracker.begin(turn, "en")
+    attached(FakeCollector(turn), busy, FakeBargeIn(), preemption=True).candidate()
+    assert off.outbox.sent == speaking.outbox.sent == busy.outbox.sent == []
+
+
+def test_a_candidate_that_ends_as_a_backchannel_is_withdrawn():
+    session = Session(TurnTracker(new_id=lambda: "c1"), RecordingOutbox(), FakeGate())
+    processor = attached(FakeCollector(CollectedTurn("Yeah.", 300, 1.0, 100)), session, FakeBargeIn(keep=False),
+                         preemption=True)
+    processor.candidate()
+    processor.fire("on_user_turn_stopped")
+    assert session.outbox.sent[1:] == [UserStoppedSpeaking(), TurnResumed("c1")]
+    assert session.tracker.active_turn_id is None
```

- [ ] **Step 2: Run them to see them fail**

Run: `Invoke-DialogTests -m pytest -q tests/test_preemption.py tests/test_user_turns.py`
Expected: FAIL — `ModuleNotFoundError: No module named 'cortex_dialog.preemption'` (collection errors in both files).

- [ ] **Step 3: Implement**

Replace `cortex_dialog/user_turns.py` with:

```python
"""The user's side of a turn: collect its transcripts, then report it as `user_turn`.

Segmented STT transcribes each VAD speech segment separately, and no Pipecat frame carries
the whole turn's transcript outside the LLM aggregator, so the collector (placed between the
STT service and the UserTurnProcessor) gathers the segments and the emitter, hooked to the
UserTurnProcessor's events, sends them as one `user_turn` when the turn is decided.

The collector also counts the session's input audio, so the turn says where its speech starts
and ends in the stream (`speechStartMs`/`speechEndMs`, ms since the connection opened): the
Bridge, which numbers the frames it sends the same way, cuts the turn's audio out of its buffer
for speaker verification, the enrollment wizard and the recorder.

Gated preemption (cortex_dialog.preemption): when the stop strategy says the turn could be over, the
emitter offers it as `user_turn {preemptive: true}` (the collector is only peeked), and when the turn
is decided it confirms it (`turn_confirmed`) instead of sending a second `user_turn`.
"""
import time
from dataclasses import dataclass

from loguru import logger
from pipecat.frames.frames import (
    InputAudioRawFrame,
    TranscriptionFrame,
    VADUserStartedSpeakingFrame,
    VADUserStoppedSpeakingFrame,
)
from pipecat.processors.frame_processor import FrameProcessor

from cortex_dialog.language import detect_language
from cortex_dialog.protocol import TurnResumed, UserStartedSpeaking, UserStoppedSpeaking


@dataclass(frozen=True)
class CollectedTurn:
    text: str
    audio_ms: int
    eos_at: float
    stt_ms: int
    speech_start_ms: int = 0
    speech_end_ms: int = 0
    vad_stop_ms: int = -1


def merge_turns(first, then):
    """One turn of two: the user went on after `first` (a turn reopened within the merge window)."""
    return CollectedTurn(f"{first.text} {then.text}", first.audio_ms + then.audio_ms, then.eos_at, then.stt_ms,
                         first.speech_start_ms, then.speech_end_ms, then.vad_stop_ms)


class TranscriptCollector(FrameProcessor):
    def __init__(self, clock=time.time, **kwargs):
        super().__init__(**kwargs)
        self._clock = clock
        self._samples = 0
        self._sample_rate = 16000
        self._reset()

    def _reset(self):
        self._parts = []
        self._audio_ms = 0
        self._speech_started_at = None
        self._eos_at = None
        self._stt_ms = 0
        self._speech_start_ms = None
        self._speech_end_ms = 0
        self._vad_stop_ms = -1

    @property
    def speaking(self):
        """The VAD hears the user now."""
        return self._speech_started_at is not None

    @property
    def position_ms(self):
        """Input audio received so far, in ms."""
        return self._samples * 1000 // self._sample_rate

    async def process_frame(self, frame, direction):
        await super().process_frame(frame, direction)
        if isinstance(frame, InputAudioRawFrame):
            self._sample_rate = frame.sample_rate
            self._samples += len(frame.audio) // (2 * frame.num_channels)
        elif isinstance(frame, VADUserStartedSpeakingFrame):
            self._on_speech_started(frame)
        elif isinstance(frame, VADUserStoppedSpeakingFrame):
            self._on_speech_stopped(frame)
        elif isinstance(frame, TranscriptionFrame) and frame.text.strip():
            self._parts.append(frame.text.strip())
            if isinstance(frame.result, dict):
                self._stt_ms = int(frame.result.get("sttMs", 0))
        await self.push_frame(frame, direction)

    def _on_speech_started(self, frame):
        self._speech_started_at = frame.timestamp - frame.start_secs
        if self._speech_start_ms is None:
            self._speech_start_ms = max(0, self.position_ms - round(frame.start_secs * 1000))

    def _on_speech_stopped(self, frame):
        eos_at = frame.timestamp - frame.stop_secs
        if self._speech_started_at is not None:
            self._audio_ms += max(0, round((eos_at - self._speech_started_at) * 1000))
        self._speech_started_at = None
        self._eos_at = eos_at
        self._speech_end_ms = max(0, self.position_ms - round(frame.stop_secs * 1000))
        self._vad_stop_ms = max(0, round((self._clock() - eos_at) * 1000))

    def peek(self):
        """The turn collected so far, or None when nothing was transcribed."""
        text = " ".join(self._parts)
        if not text:
            return None
        return CollectedTurn(text, self._audio_ms, self._eos_at or self._clock(), self._stt_ms,
                             self._speech_start_ms or 0, self._speech_end_ms, self._vad_stop_ms)

    def take(self):
        """The turn collected so far (and a reset), or None when nothing was transcribed."""
        turn = self.peek()
        self._reset()
        return turn


class UserTurnEmitter:
    """Sends each decided user turn, unless barge-in handling dismissed it as a backchannel; offers it
    earlier as a candidate when preemption is on (`preemption`: cortex_dialog.preemption.Preemption)."""

    def __init__(self, collector, session, barge_in, verdicts, preemption):
        self._collector = collector
        self._session = session
        self._barge_in = barge_in
        self._verdicts = verdicts
        self._preemption = preemption

    def attach(self, user_turn_processor, stop_strategy=None):
        user_turn_processor.add_event_handler("on_user_turn_started", self._on_started)
        user_turn_processor.add_event_handler("on_user_turn_stopped", self._on_stopped)
        if stop_strategy is not None:
            stop_strategy.add_event_handler("on_user_turn_candidate", self._on_candidate)

    async def _on_started(self, processor, strategy):
        self._session.floor.user_turn = True
        await self._session.outbox.send(UserStartedSpeaking())

    async def _on_candidate(self, strategy):
        """The turn could be over: offered to the agent while nothing else goes on (no agent turn, nothing
        audible, no barge-in pending, the user silent), once."""
        session = self._session
        if (not self._preemption.enabled or self._preemption.offered is not None or self._collector.speaking
                or session.tracker.active_turn_id is not None or session.audible or self._barge_in.pending):
            return
        turn = self._preemption.merged(self._collector.peek(), keep=True)
        if turn is None:
            return
        message = session.tracker.offer(turn, detect_language(turn.text), self._verdicts.last_verdict)
        self._preemption.offer(message)
        await session.outbox.send(message)

    async def _on_stopped(self, processor, strategy):
        self._session.floor.user_turn = False
        await self._session.outbox.send(UserStoppedSpeaking())
        turn = self._preemption.merged(self._collector.take())
        candidate = self._preemption.take_candidate()
        if not await self._barge_in.turn_ended(turn.text if turn else ""):
            await self._drop(candidate, "[dialog] user turn was a backchannel over the reply; not sent")
            return
        if turn is None:
            await self._drop(candidate, "[dialog] user turn ended without a transcript; not sent")
            return
        tracker = self._session.tracker
        if candidate is None:
            message = tracker.begin(turn, detect_language(turn.text), self._verdicts.last_verdict)
        else:
            message = tracker.confirm(turn, candidate)
        await self._session.outbox.send(message)
        self._preemption.confirmed(message.turn_id, turn)

    async def _drop(self, candidate, reason):
        logger.info(reason)
        if candidate is not None:
            await self._session.outbox.send(TurnResumed(candidate.turn_id))
```

Create `cortex_dialog/preemption.py`:

```python
"""Gated preemption (spec 4.3): a user turn is offered to the agent before it is decided.

Smart Turn holds a complete verdict for 0.6-0.9 s of silence and an incomplete one until the
silence cap, while the turn's transcript is usually ready a few hundred ms after the VAD stop. A
candidate is the turn as soon as the user stopped and all of it is transcribed, while the stop
strategy still waits: `user_turn {preemptive: true}` lets the agent start thinking (held: it runs
no tool and keeps nothing until the turn is confirmed). Then either the turn is decided
(`turn_confirmed {turnId, text}`; the tracker begins it under the candidate's id) or the user
speaks again first (`turn_resumed {turnId}`; the collector still holds the whole turn, so the
next candidate or turn carries it all).

A turn decided moments ago is reopened the same way when the user goes on within the merge
window before anything of its reply was heard: `turn_resumed` for it, its reply is dropped, and
the next turn starts with its words (a confident Smart Turn verdict plus a pause longer than the
hold no longer splits an utterance in two).
"""
import time
from dataclasses import dataclass

from loguru import logger
from pipecat.turns.user_stop import TurnAnalyzerUserTurnStopStrategy

from cortex_dialog.protocol import TurnResumed
from cortex_dialog.user_turns import merge_turns


class CandidateStopStrategy(TurnAnalyzerUserTurnStopStrategy):
    """Smart Turn's stop strategy, also firing `on_user_turn_candidate` when the turn could be over: the
    latest segment's transcript is final, the VAD heard the user stop, and the turn is still open."""

    def __init__(self, **kwargs):
        super().__init__(**kwargs)
        self._register_event_handler("on_user_turn_candidate", sync=True)

    async def _handle_transcription_finalized(self):
        await super()._handle_transcription_finalized()
        if self._text and self._vad_stopped and not self._vad_user_speaking and not self._turn_complete:
            await self._call_event_handler("on_user_turn_candidate")


@dataclass(frozen=True)
class _Decided:
    turn_id: str
    collected: object
    at: float


class Preemption:
    """The session's candidate and the turn decided last. `withdraw(turn_id)` (AgentBridge.withdraw) ends a
    decided turn that played nothing; it returns False when the turn was heard or is over."""

    def __init__(self, session, withdraw, *, enabled, merge_window_secs, clock=time.monotonic):
        self.enabled = enabled
        self._session = session
        self._withdraw = withdraw
        self._window = merge_window_secs
        self._clock = clock
        self._candidate = None
        self._decided = None
        self._carry = None

    @property
    def offered(self):
        """The candidate's `user_turn`, or None."""
        return self._candidate

    def offer(self, message):
        self._candidate = message

    def take_candidate(self):
        candidate, self._candidate = self._candidate, None
        return candidate

    def merged(self, collected, keep=False):
        """`collected` behind the words of a reopened turn (dropped from here unless `keep`)."""
        carry = self._carry
        if not keep:
            self._carry = None
        if carry is None or collected is None:
            return collected or carry
        return merge_turns(carry, collected)

    def confirmed(self, turn_id, collected):
        """A turn was decided (and sent or confirmed): the merge window starts."""
        self._decided = _Decided(turn_id, collected, self._clock())

    async def reopen(self):
        """The user speaks again: the candidate, or a turn decided within the merge window that played nothing,
        is withdrawn (`turn_resumed`). False when there is neither."""
        turn_id = self._withdraw_candidate() or await self._reopen_decided()
        if turn_id is None:
            return False
        await self._session.outbox.send(TurnResumed(turn_id))
        return True

    def _withdraw_candidate(self):
        candidate = self.take_candidate()
        if candidate is None:
            return None
        logger.info(f"[dialog-candidate] turn={candidate.turn_id} outcome=resumed "
                    f"eosToCandidateMs={candidate.eos_to_turn_ms}")
        return candidate.turn_id

    async def _reopen_decided(self):
        decided, self._decided = self._decided, None
        if decided is None or self._clock() - decided.at > self._window:
            return None
        if not await self._withdraw(decided.turn_id):
            return None
        self._carry = decided.collected
        logger.info(f"[dialog] the user went on within the merge window: turn {decided.turn_id} reopened")
        return decided.turn_id
```

- [ ] **Step 4: Run the tests to see them pass**

Run: `Invoke-DialogTests -m pytest -q tests/test_preemption.py tests/test_user_turns.py`
Expected: PASS (`12 passed`). The first strategy test gives `["candidate", "stopped"]` (transcript 100 ms into the 600 ms hold); the second `["stopped"]` (transcript after the hold ended: the turn stops at once, no candidate).

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/preemption.py cortex_dialog/user_turns.py tests/test_preemption.py tests/test_user_turns.py
git commit -m "Offer a transcribed turn as a candidate before it is decided; confirm or withdraw it" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 4 (cortex-dialog): speech reopens a candidate or an unheard turn

**Files:**
- Modify: `lib/cortex-dialog/cortex_dialog/barge_in.py`, `lib/cortex-dialog/cortex_dialog/agent_bridge.py`
- Test: `lib/cortex-dialog/tests/test_barge_in.py`, `lib/cortex-dialog/tests/test_agent_bridge.py`

- [ ] **Step 1: Write the failing tests**

Apply to `tests/test_barge_in.py`:

```diff
--- a/tests/test_barge_in.py
+++ b/tests/test_barge_in.py
@@ -257,3 +257,18 @@
     coordinator, _, taken = barge_in(FakeGate())
     asyncio.run(coordinator.speech_started(0.2))
     assert taken == [True]
+
+
+def test_speech_that_reopens_a_turn_neither_interrupts_nor_pauses():
+    gate = FakeGate(holds_audio=True)
+    taken = []
+
+    async def take_floor():
+        taken.append(True)
+
+    async def reopen():
+        return True
+
+    coordinator = BargeIn(policy(Clock()), Session(TurnTracker(), None, gate), take_floor, reopen)
+    asyncio.run(coordinator.speech_started(0.2))
+    assert taken == [] and not gate.paused and not coordinator.pending
```

Apply to `tests/test_agent_bridge.py` (the `InterruptionFrame` resets the test sink's queue, so only its presence is asserted):

```diff
--- a/tests/test_agent_bridge.py
+++ b/tests/test_agent_bridge.py
@@ -238,3 +238,24 @@
     end.cortex_turn_id = "t1"
     run_playback(session, [BotStartedSpeakingFrame(), end, SleepFrame(sleep=0.1), BotStoppedSpeakingFrame()])
     assert session.outbox.sent[-1] == TurnFinished("t1")
+
+
+def test_withdraw_ends_an_unheard_turn_silently_and_drops_its_reply_on_the_way():
+    session = session_with_turn()
+    down = run_with_action(AgentBridge(session), [message(AgentText("t1", "Logging "))],
+                           lambda bridge: bridge.withdraw("t1"))
+    assert session.outbox.sent == [] and session.tracker.active_turn_id is None
+    assert InterruptionFrame in [type(frame) for frame in down]
+
+
+def test_withdraw_refuses_a_heard_or_finished_turn():
+    session = session_with_turn()
+    session.tracker.bot_started()
+    results = []
+
+    async def withdraw_twice(bridge):
+        results.append(await bridge.withdraw("t1"))
+        results.append(await bridge.withdraw("t0"))
+
+    run_with_action(AgentBridge(session), [], withdraw_twice)
+    assert results == [False, False] and session.tracker.accepts("t1")
```

- [ ] **Step 2: Run them to see them fail**

Run: `Invoke-DialogTests -m pytest -q tests/test_barge_in.py tests/test_agent_bridge.py`
Expected: FAIL — `TypeError: BargeIn.__init__() takes 4 positional arguments but 5 were given` and `AttributeError: 'AgentBridge' object has no attribute 'withdraw'`.

- [ ] **Step 3: Implement**

Apply to `cortex_dialog/barge_in.py`:

```diff
--- a/cortex_dialog/barge_in.py
+++ b/cortex_dialog/barge_in.py
@@ -125,13 +125,20 @@
         self._dismissed = dismiss
         return verdict
 
+async def _nothing_to_reopen():
+    return False
+
+
 class BargeIn:
-    """Applies the policy to the session: pauses the gate, takes the floor or resumes."""
-
-    def __init__(self, policy, session, take_floor):
+    """Applies the policy to the session: pauses the gate, takes the floor or resumes. Speech that goes on
+    with a turn still being decided (or decided moments ago, unheard) reopens it (`reopen`,
+    cortex_dialog.preemption) instead of interrupting anything."""
+
+    def __init__(self, policy, session, take_floor, reopen=_nothing_to_reopen):
         self._policy = policy
         self._session = session
         self._take_floor = take_floor
+        self._reopen = reopen
 
     @property
     def pending(self):
@@ -139,6 +146,8 @@
 
     async def speech_started(self, already_secs):
         if self._policy.pending:
+            self._policy.speech_started(already_secs)
+        elif await self._reopen():
             self._policy.speech_started(already_secs)
         elif self._session.audible:
             self._policy.pause(already_secs)
```

Apply to `cortex_dialog/agent_bridge.py`:

```diff
--- a/cortex_dialog/agent_bridge.py
+++ b/cortex_dialog/agent_bridge.py
@@ -66,6 +66,16 @@
             await report_finished(self._outbox, record)
         if record is not None or self._session.audible:
             await self.push_frame(InterruptionFrame())
+
+    async def withdraw(self, turn_id):
+        """The user went on with the turn before anything of its reply was heard: it ends without a report
+        and what of its reply is on the way to speech is dropped. False when it is over, heard or audible."""
+        if not self._tracker.reopenable(turn_id) or self._session.audible:
+            return False
+        self._response_open = False
+        await report_finished(self._outbox, self._tracker.cancel(turn_id))
+        await self.push_frame(InterruptionFrame())
+        return True
 
     async def _on_message(self, message):
         if isinstance(message, SessionStart):
```

- [ ] **Step 4: Run the tests to see them pass**

Run: `Invoke-DialogTests -m pytest -q tests/test_barge_in.py tests/test_agent_bridge.py`
Expected: PASS (`41 passed`).

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/barge_in.py cortex_dialog/agent_bridge.py tests/test_barge_in.py tests/test_agent_bridge.py
git commit -m "Speech that goes on with an undecided or unheard turn reopens it instead of interrupting" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 5 (cortex-dialog): pipeline wiring, the held fake agent, the preemption report, end to end

**Files:**
- Modify: `lib/cortex-dialog/cortex_dialog/pipeline.py`, `lib/cortex-dialog/harness/client.py`, `lib/cortex-dialog/harness/barge_in.py`, `lib/cortex-dialog/harness/report.py`, `lib/cortex-dialog/harness/__main__.py`
- Test: `lib/cortex-dialog/tests/test_harness.py`, `lib/cortex-dialog/tests/test_end_to_end.py`

- [ ] **Step 1: Write the failing tests**

Apply to `tests/test_harness.py`:

```diff
--- a/tests/test_harness.py
+++ b/tests/test_harness.py
@@ -153,3 +153,58 @@
     assert [scenario.name for scenario in scenarios if scenario.kind == "interruption"] == [
         "interruption Stop.", "interruption Стоп.", "interruption en/2.wav", "interruption ru/1.wav"]
     assert server.synthesized[0] == {"engine": "kokoro", "voice": "af_heart", "text": "Yeah.", "sampleRate": 16000}
+
+
+def held_dialog(outcome):
+    """A dialog that offers a candidate, then confirms or withdraws it; records what the fake agent sends."""
+    received = []
+
+    async def fake_dialog(socket):
+        async for message in socket:
+            if isinstance(message, bytes):
+                continue
+            body = json.loads(message)
+            received.append(body)
+            if body["type"] == "session_start":
+                await socket.send(json.dumps({"type": "user_turn", "turnId": "c1", "text": "x", "language": "en",
+                                              "preemptive": True}))
+                await asyncio.sleep(0.1)
+                await socket.send(json.dumps({"type": outcome, "turnId": "c1", "text": "x"}))
+
+    return fake_dialog, received
+
+
+def run_held(outcome):
+    fake_dialog, received = held_dialog(outcome)
+
+    async def go():
+        async with websockets.serve(fake_dialog, "127.0.0.1", 0) as server:
+            port = server.sockets[0].getsockname()[1]
+            clip = Clip("c", "speech", "en", LOUD * 5)
+            return await run_clip(f"ws://127.0.0.1:{port}", clip, 100,
+                                  Framing(leading_silence_ms=0, trailing_silence_ms=100, settle_ms=400))
+
+    return asyncio.run(go()), received
+
+
+def test_a_candidate_is_answered_only_once_it_is_confirmed():
+    outcome, received = run_held("turn_confirmed")
+    assert (len(outcome.eos_to_candidate_ms), len(outcome.eos_to_confirm_ms), outcome.resumed) == (1, 1, 0)
+    assert outcome.user_turns == 1 and outcome.unresolved_candidates == 0
+    assert {"type": "agent_done", "turnId": "c1"} in received
+
+
+def test_a_withdrawn_candidate_is_never_answered():
+    outcome, received = run_held("turn_resumed")
+    assert (outcome.resumed, outcome.user_turns, outcome.unresolved_candidates) == (1, 0, 0)
+    assert not [body for body in received if body["type"] == "agent_text"]
+
+
+def test_the_report_counts_candidates_and_fails_on_an_unresolved_one():
+    confirmed = ClipResult("a", "speech", [300], 900, eos_to_candidate_ms=[300], eos_to_confirm_ms=[950])
+    dangling = ClipResult("b", "speech", [400], 1000, eos_to_candidate_ms=[350, 1200], eos_to_confirm_ms=[1000])
+    report = summarize([confirmed, dangling], legacy_eos_to_transcript_ms=4400)
+    assert report["preemption"] == {"candidates": 3, "confirmed": 2, "resumed": 0, "reopened": 0,
+                                    "confirmedShare": 1.0, "unresolved": ["b"]}
+    assert report["endOfSpeechToCandidateMs"]["median"] == 300 and report["endOfSpeechToConfirmedMs"]["n"] == 2
+    assert not report["gatePassed"]
```

Apply to `tests/test_end_to_end.py`:

```diff
--- a/tests/test_end_to_end.py
+++ b/tests/test_end_to_end.py
@@ -127,3 +127,10 @@
     speech = read_wav(FIXTURES / "speech_en.wav")
     result = asyncio.run(run_scenario(barge_in_url, Scenario("stop", "interruption", speech, speech)))
     assert result.handled and result.interrupted and result.user_turns == 2
+
+
+def test_a_spoken_sentence_is_offered_before_it_is_confirmed_and_answered_only_once_confirmed(dialog_url):
+    result = run_fixture(dialog_url, "speech_en.wav", reply=Reply(think_ms=0))
+    assert len(result.eos_to_candidate_ms) == len(result.eos_to_confirm_ms) == 1 and result.unresolved_candidates == 0
+    assert result.eos_to_candidate_ms[0] + 300 <= result.eos_to_confirm_ms[0]
+    assert result.user_turns == 1 and result.eos_to_first_audio_ms >= result.eos_to_confirm_ms[0]
```

- [ ] **Step 2: Run them to see them fail**

Run: `Invoke-DialogTests -m pytest -q tests/test_harness.py tests/test_end_to_end.py -k "candidate or withdrawn or confirmed"`
Expected: FAIL — `TypeError: ClipResult.__init__() got an unexpected keyword argument 'eos_to_candidate_ms'` and `AttributeError: 'ClipResult' object has no attribute 'eos_to_candidate_ms'`.

- [ ] **Step 3: Implement**

Replace `cortex_dialog/pipeline.py` with:

```python
"""One Pipecat pipeline per Bridge voice session (one WebSocket connection)."""
from pipecat.audio.vad.silero import SileroVADAnalyzer
from pipecat.audio.vad.vad_analyzer import VADParams
from pipecat.pipeline.pipeline import Pipeline
from pipecat.pipeline.worker import PipelineParams, PipelineWorker
from pipecat.processors.audio.vad_processor import VADProcessor
from pipecat.transports.websocket.fastapi import FastAPIWebsocketParams, FastAPIWebsocketTransport
from pipecat.turns.user_start import VADUserTurnStartStrategy
from pipecat.turns.user_turn_processor import UserTurnProcessor
from pipecat.turns.user_turn_strategies import UserTurnStrategies

from cortex_dialog.agent_bridge import AgentBridge
from cortex_dialog.barge_in import BargeIn, BargeInMonitor, BargeInPolicy
from cortex_dialog.outbox import Outbox
from cortex_dialog.playback import PlaybackTracker
from cortex_dialog.playback_gate import PlaybackGate
from cortex_dialog.preemption import CandidateStopStrategy, Preemption
from cortex_dialog.serializer import DialogSerializer
from cortex_dialog.session import Session
from cortex_dialog.smart_turn import HoldingSmartTurnAnalyzer
from cortex_dialog.stt import CortexSTTService, SttClient
from cortex_dialog.tts import CortexTTSService, TtsClient
from cortex_dialog.turns import TurnTracker
from cortex_dialog.user_turns import TranscriptCollector, UserTurnEmitter


def build_transport(websocket, config):
    return FastAPIWebsocketTransport(websocket=websocket, params=FastAPIWebsocketParams(
        audio_in_enabled=True, audio_in_sample_rate=config.in_sample_rate,
        audio_out_enabled=True, audio_out_sample_rate=config.out_sample_rate,
        add_wav_header=False, serializer=DialogSerializer(config.in_sample_rate), session_timeout=None))


def build_smart_turn(config):
    """Smart Turn v3 ends a turn after a short hold (cortex_dialog.smart_turn), or after the
    silence cap when it judges the turn incomplete."""
    return HoldingSmartTurnAnalyzer(
        hold_secs=config.turn_hold_secs, unsure_hold_secs=config.turn_unsure_hold_secs,
        sure_probability=config.turn_sure_probability, stop_secs=config.silence_cap_secs)


def build_turn_processor(config, smart_turn):
    """Silero VAD starts a turn without interrupting the bot: BargeIn decides interruptions. Returns the
    processor and its stop strategy (which also reports candidates for preemption)."""
    stop = CandidateStopStrategy(turn_analyzer=smart_turn)
    strategies = UserTurnStrategies(start=[VADUserTurnStartStrategy(enable_interruptions=False)], stop=[stop])
    processor = UserTurnProcessor(user_turn_strategies=strategies, user_turn_stop_timeout=config.silence_cap_secs + 2.0)
    return processor, stop


def build_vad(config):
    params = VADParams(confidence=config.vad_confidence, start_secs=config.vad_start_secs,
                       stop_secs=config.vad_stop_secs)
    return VADProcessor(vad_analyzer=SileroVADAnalyzer(params=params))


def build_barge_in(config, session, bridge, preemption):
    policy = BargeInPolicy(window_secs=config.barge_in_window_secs, min_words=config.barge_in_min_words,
                           min_speech_secs=config.barge_in_min_speech_secs)
    return BargeIn(policy, session, bridge.take_floor, preemption.reopen)


def build_worker(websocket, config, http, cues=None):
    transport = build_transport(websocket, config)
    session = Session(TurnTracker(), Outbox(),
                      PlaybackGate(sample_rate=config.out_sample_rate, lead_secs=config.playback_lead_secs))
    bridge = AgentBridge(session, cues=cues, cue_after_secs=config.cue_after_secs)
    preemption = Preemption(session, bridge.withdraw, enabled=config.preemption,
                            merge_window_secs=config.merge_window_secs)
    barge_in = build_barge_in(config, session, bridge, preemption)
    collector = TranscriptCollector()
    smart_turn = build_smart_turn(config)
    turns, stop = build_turn_processor(config, smart_turn)
    UserTurnEmitter(collector, session, barge_in, smart_turn, preemption).attach(turns, stop)
    stt = CortexSTTService(transcribe=SttClient(http, config.stt_url, config.stt_timeout_secs).transcribe)
    tts = CortexTTSService(client=TtsClient(http, config.tts_url, config.out_sample_rate, config.voice_for,
                                            config.tts_timeout_secs), clause_min_chars=config.clause_min_chars)
    pipeline = Pipeline([transport.input(), build_vad(config), stt, collector, BargeInMonitor(barge_in), turns,
                         bridge, tts, session.gate, transport.output(), PlaybackTracker(session)])
    worker = PipelineWorker(pipeline, params=PipelineParams(
        audio_in_sample_rate=config.in_sample_rate, audio_out_sample_rate=config.out_sample_rate,
        enable_metrics=False, enable_usage_metrics=False), enable_rtvi=False, idle_timeout_secs=None)
    session.outbox.bind(worker)

    @transport.event_handler("on_client_disconnected")
    async def on_client_disconnected(_transport, _websocket):
        await worker.cancel()

    return worker
```

Replace `harness/client.py` with:

```python
"""Streams one clip into cortex-dialog at real-time pace, plays a fake agent, times the replies.

End of speech is the clip's last loud frame (harness.clips.speech_end_ms) on the harness clock.
Like the Bridge, which sends silence whenever the owner is quiet, the clip is framed by silence:
a second before it (Silero's volume window must fill before the VAD can start) and, after it,
longer than the silence cap, so a turn Smart Turn holds still ends on the cap, not on a timeout.
The fake agent answers every `user_turn` with a fixed reply, at once or word by word every
`token_ms` (like a streaming LLM), so end of speech -> first audio measures the turn decision,
STT, TTS and the transport, without any LLM. `think_ms` stands in for the LLM's time to the first
word. Like the Bridge and the held agent, a preemptive `user_turn` is thought about at once but
answered only once `turn_confirmed`, and dropped on `turn_resumed`.
"""
import asyncio
import json
import time
from dataclasses import dataclass, field

import websockets

from harness.clips import FRAME_BYTES

REPLY = "Okay, got it."
FRAME_SECS = 0.02


@dataclass(frozen=True)
class Framing:
    """Silence around the clip and the wait for replies after it, in ms."""
    leading_silence_ms: int = 1000
    trailing_silence_ms: int = 6000
    settle_ms: int = 1000


@dataclass(frozen=True)
class Reply:
    """The fake agent's answer: sent at once (token_ms=0) or word by word, `think_ms` after the turn."""
    text: str = REPLY
    token_ms: int = 0
    think_ms: int = 0

    def deltas(self):
        if self.token_ms <= 0:
            return [self.text]
        words = self.text.split(" ")
        return [word + (" " if index < len(words) - 1 else "") for index, word in enumerate(words)]


@dataclass
class ClipResult:
    name: str
    category: str
    eos_to_turn_ms: list = field(default_factory=list)
    eos_to_first_audio_ms: int | None = None
    finished_turns: int = 0
    eos_to_reply_sent_ms: int | None = None
    eos_to_candidate_ms: list = field(default_factory=list)
    eos_to_confirm_ms: list = field(default_factory=list)
    resumed: int = 0
    reopened: int = 0

    @property
    def user_turns(self):
        """Decided turns (a candidate counts when confirmed; a reopened turn is part of the next)."""
        return len(self.eos_to_turn_ms) - self.reopened

    @property
    def unresolved_candidates(self):
        """Candidates followed by neither `turn_confirmed` nor `turn_resumed`."""
        return len(self.eos_to_candidate_ms) - len(self.eos_to_confirm_ms) - self.resumed


async def send_paced(socket, pcm, started, clock):
    for index, offset in enumerate(range(0, len(pcm), FRAME_BYTES)):
        delay = started + index * FRAME_SECS - clock()
        if delay > 0:
            await asyncio.sleep(delay)
        await socket.send(pcm[offset:offset + FRAME_BYTES])


async def answer(socket, turn_id, reply=Reply()):
    for delta in reply.deltas():
        await socket.send(json.dumps({"type": "agent_text", "turnId": turn_id, "delta": delta}))
        if reply.token_ms > 0:
            await asyncio.sleep(reply.token_ms / 1000)
    await socket.send(json.dumps({"type": "agent_done", "turnId": turn_id}))


class FakeAgent:
    """Answers each turn in a task of its own, so reply audio is timed while the answer still streams."""

    def __init__(self, socket, result, reply, since_eos):
        self._socket = socket
        self._result = result
        self._reply = reply
        self._since_eos = since_eos
        self._offered = {}
        self._held = {}
        self._answers = []

    async def on_message(self, body):
        kind, result = body.get("type"), self._result
        if kind == "user_turn" and body.get("preemptive"):
            self._offered[body["turnId"]] = self._since_eos()
            result.eos_to_candidate_ms.append(self._offered[body["turnId"]])
            self._held[body["turnId"]] = asyncio.get_running_loop().create_future()
            self._think(body["turnId"], self._held[body["turnId"]])
        elif kind == "user_turn":
            result.eos_to_turn_ms.append(self._since_eos())
            self._think(body["turnId"], None)
        elif kind == "turn_confirmed":
            result.eos_to_confirm_ms.append(self._since_eos())
            result.eos_to_turn_ms.append(self._offered.get(body["turnId"], result.eos_to_confirm_ms[-1]))
            self._decide(body["turnId"], True)
        elif kind == "turn_resumed":
            self._decide(body["turnId"], False)
        elif kind == "turn_finished":
            result.finished_turns += 1

    def _think(self, turn_id, decision):
        self._answers.append(asyncio.create_task(self._answer(turn_id, decision)))

    def _decide(self, turn_id, confirmed):
        decision = self._held.pop(turn_id, None)
        if decision is None:
            self._result.reopened += int(not confirmed)
            return
        self._result.resumed += int(not confirmed)
        decision.set_result(confirmed)

    async def _answer(self, turn_id, decision):
        await asyncio.sleep(self._reply.think_ms / 1000)
        if decision is not None and not await decision:
            return
        await answer(self._socket, turn_id, self._reply)
        self._result.eos_to_reply_sent_ms = self._since_eos()


async def read_replies(socket, result, eos_at, clock, reply=Reply()):
    def since_eos():
        return round((clock() - eos_at) * 1000) if eos_at is not None else -1

    agent = FakeAgent(socket, result, reply, since_eos)
    async for message in socket:
        if isinstance(message, bytes):
            if result.user_turns and result.eos_to_first_audio_ms is None:
                result.eos_to_first_audio_ms = since_eos()
            continue
        await agent.on_message(json.loads(message))


async def run_clip(url, clip, eos_ms, framing=Framing(), clock=time.monotonic, reply=Reply()):
    async with websockets.connect(url, max_size=None) as socket:
        await socket.send(json.dumps({"type": "session_start", "sessionId": f"harness-{clip.name}"}))
        result = ClipResult(clip.name, clip.category)
        started = clock()
        eos_at = started + (framing.leading_silence_ms + eos_ms) / 1000 if eos_ms is not None else None
        reader = asyncio.create_task(read_replies(socket, result, eos_at, clock, reply))
        pcm = bytes(32 * framing.leading_silence_ms) + clip.pcm + bytes(32 * framing.trailing_silence_ms)
        await send_paced(socket, pcm, started, clock)
        await asyncio.sleep(framing.settle_ms / 1000)
        reader.cancel()
        try:
            await reader
        except asyncio.CancelledError:
            pass
        return result
```

Replace `harness/report.py` with:

```python
"""Harness report: per-clip timings -> medians, lost/false turns, preemption and the offline gate."""

GATE_IMPROVEMENT = 0.40


def quantiles(values):
    """Median and p90 by nearest rank, the same rule scripts/voice-turn-report.py uses."""
    values = sorted(value for value in values if value is not None)
    if not values:
        return {"n": 0, "median": None, "p90": None}

    def pick(fraction):
        return round(values[min(len(values) - 1, int(round(fraction * (len(values) - 1))))])

    return {"n": len(values), "median": pick(0.5), "p90": pick(0.9)}


def turn_failures(results):
    """Speech clips without exactly one user turn (lost), non-speech clips with any (false)."""
    lost = sorted(result.name for result in results if result.category == "speech" and result.user_turns != 1)
    false_turns = sorted(result.name for result in results if result.category != "speech" and result.user_turns)
    return lost, false_turns


def preemption(results):
    """Candidates (preemptive `user_turn`s) and how they ended; every one must be confirmed or resumed."""
    candidates = sum(len(result.eos_to_candidate_ms) for result in results)
    confirmed = sum(len(result.eos_to_confirm_ms) for result in results)
    turns = sum(result.user_turns for result in results)
    return {
        "candidates": candidates,
        "confirmed": confirmed,
        "resumed": sum(result.resumed for result in results),
        "reopened": sum(result.reopened for result in results),
        "confirmedShare": round(confirmed / turns, 3) if turns else None,
        "unresolved": sorted(result.name for result in results if result.unresolved_candidates),
    }


def gate_target(legacy_ms):
    return round(legacy_ms * (1 - GATE_IMPROVEMENT)) if legacy_ms else None


def summarize(results, legacy_eos_to_transcript_ms):
    speech = [result for result in results if result.category == "speech"]
    lost, false_turns = turn_failures(results)
    to_turn = quantiles([result.eos_to_turn_ms[0] for result in speech if result.eos_to_turn_ms])
    target = gate_target(legacy_eos_to_transcript_ms)
    fast_enough = target is not None and to_turn["median"] is not None and to_turn["median"] <= target
    preempted = preemption(results)
    return {
        "clips": {"speech": len(speech), "nonSpeech": len(results) - len(speech)},
        "endOfSpeechToUserTurnMs": to_turn,
        "endOfSpeechToCandidateMs": quantiles([result.eos_to_candidate_ms[0] for result in speech
                                               if result.eos_to_candidate_ms]),
        "endOfSpeechToConfirmedMs": quantiles([result.eos_to_confirm_ms[0] for result in speech
                                               if result.eos_to_confirm_ms]),
        "endOfSpeechToFirstAudioMs": quantiles([result.eos_to_first_audio_ms for result in speech]),
        "preemption": preempted,
        "legacyEndOfSpeechToTranscriptMs": legacy_eos_to_transcript_ms,
        "gateTargetMs": target,
        "lostTurns": lost,
        "falseTurns": false_turns,
        "gatePassed": bool(fast_enough and not lost and not false_turns and not preempted["unresolved"]),
    }
```

Apply to `harness/barge_in.py` (a candidate is not a turn until it is confirmed):

```diff
--- a/harness/barge_in.py
+++ b/harness/barge_in.py
@@ -83,7 +83,7 @@
 
     async def _on_message(self, body):
         kind, result = body.get("type"), self._result
-        if kind == "user_turn":
+        if (kind == "user_turn" and not body.get("preemptive")) or kind == "turn_confirmed":
             result.user_turns += 1
             reply = Reply(LONG_REPLY) if result.user_turns == 1 else Reply("Okay.")
             self._answers.append(asyncio.create_task(answer(self._socket, body["turnId"], reply)))
```

Apply to `harness/__main__.py`:

```diff
--- a/harness/__main__.py
+++ b/harness/__main__.py
@@ -3,11 +3,14 @@
     python -m harness --url ws://127.0.0.1:5400/v1/session \
         --manifest %LOCALAPPDATA%\\Cortex\\stt-eval-corpus\\manifest.json \
         --voice-samples %LOCALAPPDATA%\\Cortex\\voice-samples \
-        --legacy-report legacy.json --barge-in --tts-url http://uni-voices:8000 --out dialog-harness.json
+        --legacy-report legacy.json --barge-in --tts-url http://uni-voices:8000 --think-ms 1500 \
+        --out dialog-harness.json
 
 `--legacy-report` is `scripts/voice-turn-report.py --json` output of the legacy engine; its
 endOfSpeechToTranscriptMs median is the baseline. `--barge-in` also runs the backchannel and
-interruption scenarios (harness.barge_in). Exit code 0: gate passed, 1: failed.
+interruption scenarios (harness.barge_in). `--think-ms` is the fake agent's time to its first word
+(an LLM's), started at the preemptive `user_turn` and answered once the turn is confirmed, so end
+of speech -> first audio shows what preemption wins. Exit code 0: gate passed, 1: failed.
 """
 import argparse
 import asyncio
@@ -16,7 +19,7 @@
 from pathlib import Path
 
 from harness.barge_in import build_scenarios, run_scenario, summarize_barge_in
-from harness.client import run_clip
+from harness.client import Reply, run_clip
 from harness.clips import load_manifest, load_voice_samples, speech_end_ms
 from harness.report import summarize
 
@@ -39,12 +42,13 @@
     return clips
 
 
-async def run_all(url, clips):
+async def run_all(url, clips, reply=Reply()):
     results = []
     for clip in clips:
-        result = await run_clip(url, clip, speech_end_ms(clip.pcm))
+        result = await run_clip(url, clip, speech_end_ms(clip.pcm), reply=reply)
         print(f"{clip.name}: turns={result.user_turns} eosToTurnMs={result.eos_to_turn_ms} "
-              f"eosToFirstAudioMs={result.eos_to_first_audio_ms}", file=sys.stderr)
+              f"candidates={result.eos_to_candidate_ms} confirmed={result.eos_to_confirm_ms} "
+              f"resumed={result.resumed} eosToFirstAudioMs={result.eos_to_first_audio_ms}", file=sys.stderr)
         results.append(result)
     return results
 
@@ -68,12 +72,13 @@
     parser.add_argument("--legacy-ms", type=int)
     parser.add_argument("--barge-in", action="store_true")
     parser.add_argument("--tts-url", default="http://uni-voices:8000")
+    parser.add_argument("--think-ms", type=int, default=0)
     parser.add_argument("--out")
     args = parser.parse_args(argv)
     clips = load_clips(args)
     if not clips:
         parser.error("no clips: pass --manifest and/or --voice-samples")
-    report = summarize(asyncio.run(run_all(args.url, clips)), legacy_median(args))
+    report = summarize(asyncio.run(run_all(args.url, clips, Reply(think_ms=args.think_ms))), legacy_median(args))
     if args.barge_in:
         report["bargeIn"] = summarize_barge_in(asyncio.run(run_barge_ins(args.url, clips, args.tts_url)))
         report["gatePassed"] = report["gatePassed"] and report["bargeIn"]["passed"]
```

- [ ] **Step 4: Run the whole suite and the source-quality check**

Run: `Invoke-DialogTests -m pytest -q` then `python scripts/source_quality.py check`
Expected: `196 passed` (about 100 s; the end-to-end test logs `[dialog-turn] … preemptive=true eosToConfirmMs=…` with `eosToTurnMs` ≈ 300–400 and `eosToConfirmMs` ≈ 800); `Source quality: … 0 errors.`

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/pipeline.py harness tests/test_harness.py tests/test_end_to_end.py
git commit -m "Wire gated preemption into the session pipeline; the harness holds candidates and reports them" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 6 (cortex-dialog): README, image smoke test, PR, merge, release, parent pointer

**Files:**
- Modify: `lib/cortex-dialog/README.md`
- Parent: `lib/cortex-dialog` (gitlink)

- [ ] **Step 1: Update the README**

In `README.md`, replace the `dialog → Bridge` row of the protocol table with:

```markdown
| dialog → Bridge | `user_started_speaking`, `user_stopped_speaking`, `user_turn {turnId, text, language, preemptive, audioMs, eosToTurnMs, sttMs, vadStopMs, smartTurnMs, pTurn, speechStartMs, speechEndMs}`, `turn_confirmed {turnId, text, eosToConfirmMs}`, `turn_resumed {turnId}`, `bot_started_speaking {turnId}`, `bot_stopped_speaking {turnId, playedText, interrupted}`, `turn_finished {turnId, cue, falseInterrupts}`, `interrupted {turnId, playedText, cue, falseInterrupts}` |
```

After the paragraph that starts "Messages for any turn but the active one are dropped.", add:

```markdown
Gated preemption (`cortex_dialog/preemption.py`): as soon as the user stopped and the latest
segment's transcript is final while Smart Turn's hold or the silence cap still waits, the turn is
offered once as `user_turn {preemptive: true}` (only while no agent turn is active and nothing
plays). It is not active until the turn is decided: `turn_confirmed {turnId, text, eosToConfirmMs}`
(the same id; agent messages for it are accepted from then on), or, when the user speaks again
first, `turn_resumed {turnId}` and the next candidate or turn carries the whole turn. Speech within
1.5 s of a decided turn that has played nothing reopens it the same way (`turn_resumed` for it, its
reply dropped) and the next turn starts with its words.
```

In `## Configuration (environment)`, replace `` `DIALOG_CLAUSE_MIN_CHARS` (30). `` with `` `DIALOG_CLAUSE_MIN_CHARS` (30), `DIALOG_PREEMPTION` (`true`; `false`/`0`/`off` sends no candidates), `DIALOG_MERGE_WINDOW_SECS` (1.5; 0 never reopens a decided turn). ``

Replace the paragraph starting "Logs are content-free at INFO" with:

```markdown
Logs are content-free at INFO: one `[dialog-turn]` line per turn with its timings, `cue`,
`falseInterrupts`, `preemptive` and `eosToConfirmMs` (a preemptive turn's `eosToTurnMs` is when it
was offered), and one `[dialog-candidate] turn=… outcome=resumed eosToCandidateMs=…` per withdrawn
candidate.
```

In `## Offline latency harness`, append:

```markdown
A preemptive `user_turn` is answered only after `turn_confirmed` and never after `turn_resumed`;
`--think-ms` makes the fake agent think that long (from the candidate, for a preemptive turn) before
its first word, so end of speech → first audio shows what preemption wins. The report adds end of
speech → candidate and → confirmation and a `preemption` section; the gate also needs every
candidate confirmed or resumed.
```

- [ ] **Step 2: Build the image and smoke-test it**

```powershell
docker build -t cortex-dialog:dev .
$id = docker run -d --rm -p 127.0.0.1:5499:8000 cortex-dialog:dev
Start-Sleep 10
curl.exe -s http://127.0.0.1:5499/health
docker stop $id
```

Expected: `{"status":"ok","version":"0.1.0","sessions":0}`.

- [ ] **Step 3: Commit, push, open and merge the PR (submodule repo)**

```powershell
git add README.md
git commit -m "docs: gated preemption, its switches and the harness" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
git push -u origin feat/p3-preemption
gh pr create -R yury-opolev/cortex-dialog --base main --head feat/p3-preemption --title "P3 gated preemption: candidates, turn_confirmed / turn_resumed, merge window" --body "cortex-dialog P3 for cortex-agent natural voice dialog (spec 2026-12-21 sections 4.3, 5): a transcribed but undecided turn is offered as user_turn {preemptive: true}, then confirmed (turn_confirmed) or withdrawn (turn_resumed); a decided turn that played nothing is reopened when the user goes on within 1.5 s; DIALOG_PREEMPTION / DIALOG_MERGE_WINDOW_SECS; harness --think-ms and the preemption report."
gh pr checks -R yury-opolev/cortex-dialog --watch
gh pr merge -R yury-opolev/cortex-dialog --squash --delete-branch
gh run watch -R yury-opolev/cortex-dialog $(gh run list -R yury-opolev/cortex-dialog -w release -L 1 --json databaseId -q ".[0].databaseId")
$N = gh run list -R yury-opolev/cortex-dialog -w release -L 1 --json number -q ".[0].number"
```

Expected: `ci` passes; the `release` run publishes `ghcr.io/yury-opolev/cortex-dialog:0.1.$N`.

- [ ] **Step 4: Point the parent at the merged commit**

```powershell
cd ..\..
git -C lib\cortex-dialog fetch origin
git -C lib\cortex-dialog checkout --detach origin/main
git add lib/cortex-dialog
git commit -m "chore(dialog): bump cortex-dialog (P3 gated preemption)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

Expected: `git submodule status lib/cortex-dialog` shows the merge commit without `+`.

---

### Task 7: the held-turn request on the hub message

**Files:**
- Create: `src/Cortex.Contained.Contracts/Hub/HeldTurnRequest.cs`, `tests/Cortex.Contained.Contracts.Tests/HeldTurnRequestTests.cs`
- Modify: `src/Cortex.Contained.Contracts/Hub/HubTypes.cs`, `src/Cortex.Contained.Bridge/Channels/HubMessageDispatcher.cs`

- [ ] **Step 1: Write the failing test**

Create `tests/Cortex.Contained.Contracts.Tests/HeldTurnRequestTests.cs`:

```csharp
using System.Text.Json;
using Cortex.Contained.Contracts.Hub;

namespace Cortex.Contained.Contracts.Tests;

public class HeldTurnRequestTests
{
    [Fact]
    public void FromProperties_ReadsTheTurnAndItsAction()
    {
        var properties = new Dictionary<string, string>
        {
            ["voice"] = "true",
            [HeldTurnRequest.TurnIdProperty] = "c1",
            [HeldTurnRequest.ActionProperty] = "release",
        };

        Assert.Equal(new HeldTurnRequest { TurnId = "c1", Action = HeldTurnAction.Release }, HeldTurnRequest.FromProperties(properties));
    }

    [Fact]
    public void FromProperties_IsNullWithoutATurnOrWithAnUnknownAction()
    {
        Assert.Null(HeldTurnRequest.FromProperties(null));
        Assert.Null(HeldTurnRequest.FromProperties(new Dictionary<string, string> { ["voice"] = "true" }));
        Assert.Null(HeldTurnRequest.FromProperties(new Dictionary<string, string>
        {
            [HeldTurnRequest.TurnIdProperty] = "c1",
            [HeldTurnRequest.ActionProperty] = "maybe",
        }));
    }

    [Fact]
    public void AHeldMessage_CrossesTheHubAsJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var message = new HubInboundMessage
        {
            ConversationId = "discord-voice-default",
            ChannelId = "discord-voice",
            SenderIdHash = "h",
            Text = "Log a set.",
            Held = new HeldTurnRequest { TurnId = "c1", Action = HeldTurnAction.Hold },
        };

        var copy = JsonSerializer.Deserialize<HubInboundMessage>(JsonSerializer.Serialize(message, options), options);

        Assert.Equal(message.Held, copy!.Held);
    }
}
```

- [ ] **Step 2: Run it to see it fail**

Run: `dotnet test tests\Cortex.Contained.Contracts.Tests --filter "FullyQualifiedName~HeldTurnRequestTests"`
Expected: build FAIL — `error CS0246: The type or namespace name 'HeldTurnRequest' could not be found`.

- [ ] **Step 3: Implement**

Create `src/Cortex.Contained.Contracts/Hub/HeldTurnRequest.cs`:

```csharp
namespace Cortex.Contained.Contracts.Hub;

/// <summary>
/// Gated preemption of a voice turn (Bridge → Agent, on <see cref="HubInboundMessage.Held"/>). The voice
/// engine offers the owner's turn before it is decided: <see cref="HeldTurnAction.Hold"/> lets the agent
/// start the turn's first LLM call while running no tool and keeping nothing; <see cref="HeldTurnAction.Release"/>
/// is the decided turn (a normal message that reuses that call when nothing changed meanwhile);
/// <see cref="HeldTurnAction.Discard"/> withdraws it. The Bridge carries it from the channel in the
/// message's properties (<see cref="TurnIdProperty"/>, <see cref="ActionProperty"/>).
/// </summary>
public sealed record HeldTurnRequest
{
    /// <summary>Channel message property with the held turn's id.</summary>
    public const string TurnIdProperty = "voiceHeld";

    /// <summary>Channel message property with the action: <c>hold</c>, <c>release</c> or <c>discard</c>.</summary>
    public const string ActionProperty = "voiceHeldAction";

    /// <summary>The voice engine's id of the turn (the same for its hold, release and discard).</summary>
    public required string TurnId { get; init; }

    public required HeldTurnAction Action { get; init; }

    /// <summary>The request carried in a channel message's properties, or null when it carries none.</summary>
    public static HeldTurnRequest? FromProperties(IReadOnlyDictionary<string, string>? properties)
    {
        if (properties is null
            || !properties.TryGetValue(TurnIdProperty, out var turnId)
            || !properties.TryGetValue(ActionProperty, out var action)
            || !Enum.TryParse<HeldTurnAction>(action, ignoreCase: true, out var parsed))
        {
            return null;
        }

        return new HeldTurnRequest { TurnId = turnId, Action = parsed };
    }
}

/// <summary>What a <see cref="HeldTurnRequest"/> asks of the agent.</summary>
public enum HeldTurnAction
{
    /// <summary>The turn may be over: think, but run no tool and keep nothing.</summary>
    Hold,

    /// <summary>The turn is decided: process it as a normal message.</summary>
    Release,

    /// <summary>The turn was not over: forget it.</summary>
    Discard,
}
```

Apply to `src/Cortex.Contained.Contracts/Hub/HubTypes.cs`:

```diff
--- a/src/Cortex.Contained.Contracts/Hub/HubTypes.cs
+++ b/src/Cortex.Contained.Contracts/Hub/HubTypes.cs
@@ -31,6 +31,9 @@ public sealed record HubInboundMessage
     /// (conversational tone, no markdown, progressive disclosure).
     /// </summary>
     public bool IsVoice { get; init; }
+
+    /// <summary>Gated preemption of a voice turn (<see cref="HeldTurnRequest"/>); null for every other message.</summary>
+    public HeldTurnRequest? Held { get; init; }
 }
 
 /// <summary>Result of sending a message to the agent.</summary>
```

Apply to `src/Cortex.Contained.Bridge/Channels/HubMessageDispatcher.cs` (the only change on the Bridge's dispatch path; the voice engine marks the channel message):

```diff
--- a/src/Cortex.Contained.Bridge/Channels/HubMessageDispatcher.cs
+++ b/src/Cortex.Contained.Bridge/Channels/HubMessageDispatcher.cs
@@ -176,6 +176,7 @@ public sealed partial class HubMessageDispatcher
                 Timestamp = message.Timestamp,
                 CorrelationId = correlationId,
                 IsVoice = message.Properties?.ContainsKey("voice") == true,
+                Held = HeldTurnRequest.FromProperties(message.Properties),
             };
 
             // Resolve which HubClient to use:
```

- [ ] **Step 4: Run the tests to see them pass**

Run: `dotnet test tests\Cortex.Contained.Contracts.Tests` then `dotnet build src\Cortex.Contained.Bridge\Cortex.Contained.Bridge.csproj`
Expected: `Passed: 271`; build succeeded (0 warnings).

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Contracts/Hub/HeldTurnRequest.cs src/Cortex.Contained.Contracts/Hub/HubTypes.cs src/Cortex.Contained.Bridge/Channels/HubMessageDispatcher.cs tests/Cortex.Contained.Contracts.Tests/HeldTurnRequestTests.cs
git commit -m "feat(contracts): a held voice turn on the hub message (hold, release, discard)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 8: Agent — `HeldTurnPrefetcher`

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Agent/HeldTurnPrefetcher.cs`, `tests/Cortex.Contained.Agent.Host.Tests/Agent/HeldTurnPrefetcherTests.cs`

- [ ] **Step 1: Write the failing tests**

Create `tests/Cortex.Contained.Agent.Host.Tests/Agent/HeldTurnPrefetcherTests.cs`:

```csharp
using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

public sealed class HeldTurnPrefetcherTests
{
    private readonly FakeTimeProvider time = new();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly List<AgentMessage> queued = [];
    private readonly List<CancellationToken> calls = [];
    private readonly AgentSessionStore sessions = new(new SessionConfig(), new MemorySettingsStore(), NullLogger<AgentSessionStore>.Instance);
    private readonly AgentSession session;
    private readonly HeldTurnPrefetcher prefetcher;

    public HeldTurnPrefetcherTests()
    {
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var token = call.ArgAt<CancellationToken>(1);
            lock (this.calls)
            {
                this.calls.Add(token);
            }

            return Hang(token);
        });
        this.session = this.sessions.GetOrCreate("c");
        this.session.AddMessage(new LlmMessage { Role = "user", Content = "Hi." });
        var hooks = new HeldTurnHooks(
            (s, _, _, _) => Task.FromResult(Request(s.GetHistory())),
            (message, _) =>
            {
                this.queued.Add(message);
                return ValueTask.CompletedTask;
            },
            MaxHistory: 100);
        this.prefetcher = new HeldTurnPrefetcher(this.llm, this.sessions, hooks, this.time, NullLogger.Instance);
    }

    [Fact]
    public async Task HoldAndDiscard_QueueNothing_ARelease_IsQueuedAsANormalMessage()
    {
        await this.SendAsync(HeldTurnAction.Hold);
        await this.SendAsync(HeldTurnAction.Discard);
        Assert.Empty(this.queued);

        await this.SendAsync(HeldTurnAction.Release);

        Assert.Equal("Log a set.", Assert.Single(this.queued).Text);
    }

    [Fact]
    public async Task AHoldNotReleasedInTime_IsCancelled_AndItsLateReleaseCallsTheLlmAfresh()
    {
        await this.SendAsync(HeldTurnAction.Hold);
        await Eventually(() => this.CallCount == 1, "held call started");

        this.time.Advance(HeldTurnPrefetcher.HoldLimit);
        await Eventually(() => this.calls[0].IsCancellationRequested, "held call cancelled");
        await this.SendAsync(HeldTurnAction.Release);
        this.session.AddMessage(new LlmMessage { Role = "user", Content = "Log a set." });
        _ = this.prefetcher.StreamAsync(Request([]), this.session, CancellationToken.None);

        Assert.Equal(2, this.CallCount);
    }

    [Fact]
    public async Task AReleasedCallNotTakenInTime_IsCancelled()
    {
        await this.SendAsync(HeldTurnAction.Hold);
        await this.SendAsync(HeldTurnAction.Release);
        await Eventually(() => this.CallCount == 1, "held call started");

        this.time.Advance(HeldTurnPrefetcher.HoldLimit);
        await Task.Delay(50);
        Assert.False(this.calls[0].IsCancellationRequested);
        this.time.Advance(HeldTurnPrefetcher.ReleasedLimit);

        await Eventually(() => this.calls[0].IsCancellationRequested, "released call cancelled");
    }

    [Fact]
    public async Task NoHold_WhileTheConversationIsBusy()
    {
        this.session.EnqueuePending(Message());

        await this.SendAsync(HeldTurnAction.Hold);
        await Task.Delay(50);

        Assert.Equal(0, this.CallCount);
    }

    private int CallCount
    {
        get
        {
            lock (this.calls)
            {
                return this.calls.Count;
            }
        }
    }

    private ValueTask SendAsync(HeldTurnAction action)
        => this.prefetcher.EnqueueAsync(new HeldTurnRequest { TurnId = "c1", Action = action }, Message(), CancellationToken.None);

    private static LlmCompletionRequest Request(IReadOnlyList<LlmMessage> messages)
        => new() { Model = "m", Messages = messages, RequestId = "r", ConversationId = "c" };

    private static AgentMessage Message() => new()
    {
        ConversationId = "c",
        ChannelId = "discord-voice",
        Text = "Log a set.",
        Source = AgentMessageSource.User,
        IsVoice = true,
    };

    private static async Task Eventually(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await Task.Delay(20);
        }
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Hang([EnumeratorCancellation] CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        yield break;
    }
}
```

- [ ] **Step 2: Run them to see them fail**

Run: `dotnet test tests\Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~HeldTurnPrefetcherTests"`
Expected: build FAIL — `error CS0246: The type or namespace name 'HeldTurnPrefetcher' could not be found` (and `HeldTurnHooks`).

- [ ] **Step 3: Implement**

Create `src/Cortex.Contained.Agent.Host/Agent/HeldTurnPrefetcher.cs`:

```csharp
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Cortex.Contained.Agent.Host.Pipeline;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>What <see cref="HeldTurnPrefetcher"/> borrows from the runtime.</summary>
/// <param name="BuildRequest">The turn's LLM request for a session (round 0): (session, channel id, is voice, token).</param>
/// <param name="Enqueue">Puts a message on the runtime's queue.</param>
/// <param name="MaxHistory">The history bound a turn trims to after adding its message.</param>
internal sealed record HeldTurnHooks(
    Func<AgentSession, string, bool, CancellationToken, Task<LlmCompletionRequest>> BuildRequest,
    Func<AgentMessage, CancellationToken, ValueTask> Enqueue,
    int MaxHistory);

/// <summary>
/// Gated preemption of voice turns (spec §4.3, <see cref="HeldTurnRequest"/>). A held message is not a
/// turn: nothing is queued, no history, store, event or outcome is written, no tool runs. Only the
/// turn's first LLM call starts, on a copy of the conversation plus the held text, and its stream is
/// buffered. The released message is queued as a normal message; when its turn's first call comes and
/// the conversation is exactly the copy (nothing was added, glued, trimmed or compacted meanwhile), that
/// call is the buffered one, so the time the owner's turn took to be decided was spent thinking. A
/// discarded, expired (<see cref="HoldLimit"/>, <see cref="ReleasedLimit"/>) or outdated prefetch is
/// cancelled. A hold is skipped while the conversation is busy (a turn running or queued) or due for
/// idle compaction, since its first call would not see what the turn sees.
/// </summary>
internal sealed partial class HeldTurnPrefetcher
{
    /// <summary>A held turn not released by then is dropped (the Bridge discards it then too).</summary>
    internal static readonly TimeSpan HoldLimit = TimeSpan.FromSeconds(5);

    /// <summary>A released turn's buffered call not taken by then (its turn waited behind another) is dropped.</summary>
    internal static readonly TimeSpan ReleasedLimit = TimeSpan.FromSeconds(30);

    private readonly ILlmClient llm;
    private readonly AgentSessionStore sessions;
    private readonly HeldTurnHooks hooks;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly ConcurrentDictionary<string, Prefetch> prefetches = new(StringComparer.Ordinal);

    public HeldTurnPrefetcher(ILlmClient llm, AgentSessionStore sessions, HeldTurnHooks hooks, TimeProvider time, ILogger logger)
    {
        this.llm = llm;
        this.sessions = sessions;
        this.hooks = hooks;
        this.time = time;
        this.logger = logger;
    }

    /// <summary>Queues <paramref name="message"/> unless it is a hold or a discard, which only start or cancel a prefetch.</summary>
    public async ValueTask EnqueueAsync(HeldTurnRequest? held, AgentMessage message, CancellationToken cancellationToken)
    {
        switch (held?.Action)
        {
            case HeldTurnAction.Hold:
                this.Hold(held.TurnId, message);
                return;
            case HeldTurnAction.Discard:
                this.Drop(message.ConversationId, held.TurnId, "discarded");
                return;
            case HeldTurnAction.Release:
                this.Release(message.ConversationId, held.TurnId);
                break;
        }

        await this.hooks.Enqueue(message, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The turn's LLM stream: the released prefetch when <paramref name="session"/> is still what it was built on, else a new call.</summary>
    public IAsyncEnumerable<LlmStreamChunk> StreamAsync(LlmCompletionRequest request, AgentSession session, CancellationToken cancellationToken)
        => this.TakeReleased(session) is { } prefetch
            ? prefetch.ReadAsync(cancellationToken)
            : this.llm.StreamCompleteAsync(request, cancellationToken);

    private void Hold(string turnId, AgentMessage message)
    {
        var text = ContentSanitizer.Sanitize(message.Text);
        if (!this.sessions.TryGet(message.ConversationId, out var live) || live is null
            || live.IsGenerating || live.PendingMessageCount > 0 || live.NeedsIdleCompaction || string.IsNullOrWhiteSpace(text))
        {
            this.LogHoldSkipped(message.ConversationId, turnId);
            return;
        }

        var copy = new AgentSession(message.ConversationId);
        copy.RewriteHistory(live.GetHistory());
        copy.AddMessage(new LlmMessage { Role = "user", Content = text, Timestamp = message.Timestamp });
        copy.TrimHistory(this.hooks.MaxHistory);
        var prefetch = new Prefetch(turnId, copy.GetHistory());
        if (this.prefetches.TryRemove(message.ConversationId, out var replaced))
        {
            replaced.Dispose();
        }

        this.prefetches[message.ConversationId] = prefetch;
        prefetch.Start(ct => this.PumpAsync(copy, message, prefetch, ct));
        this.Expire(message.ConversationId, prefetch, HoldLimit);
        this.LogHeld(message.ConversationId, turnId);
    }

    private async Task PumpAsync(AgentSession copy, AgentMessage message, Prefetch prefetch, CancellationToken ct)
    {
        using (copy)
        {
            var request = await this.hooks.BuildRequest(copy, message.ChannelId, message.IsVoice, ct).ConfigureAwait(false);
            await foreach (var chunk in this.llm.StreamCompleteAsync(request, ct).ConfigureAwait(false))
            {
                prefetch.Write(chunk);
            }
        }
    }

    private void Release(string conversationId, string turnId)
    {
        if (this.prefetches.TryGetValue(conversationId, out var prefetch) && prefetch.TurnId == turnId && prefetch.TryRelease())
        {
            this.Expire(conversationId, prefetch, ReleasedLimit);
            this.LogReleased(conversationId, turnId);
        }
    }

    private void Drop(string conversationId, string turnId, string reason)
    {
        if (this.prefetches.TryGetValue(conversationId, out var prefetch) && prefetch.TurnId == turnId
            && this.prefetches.TryRemove(new KeyValuePair<string, Prefetch>(conversationId, prefetch)))
        {
            prefetch.Dispose();
            this.LogDropped(conversationId, turnId, reason);
        }
    }

    private void Expire(string conversationId, Prefetch prefetch, TimeSpan after)
    {
        var released = prefetch.Released;
        _ = Task.Delay(after, this.time).ContinueWith(
            _ =>
            {
                if (prefetch.Released == released)
                {
                    this.Drop(conversationId, prefetch.TurnId, released ? "not taken in time" : "not released in time");
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    private Prefetch? TakeReleased(AgentSession session)
    {
        if (!this.prefetches.TryGetValue(session.ConversationId, out var prefetch) || !prefetch.Released
            || !this.prefetches.TryRemove(new KeyValuePair<string, Prefetch>(session.ConversationId, prefetch)))
        {
            return null;
        }

        if (prefetch.BuiltOn(session.GetHistory()))
        {
            this.LogTaken(session.ConversationId, prefetch.TurnId);
            return prefetch;
        }

        prefetch.Dispose();
        this.LogDropped(session.ConversationId, prefetch.TurnId, "the conversation changed");
        return null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[held-turn] {ConversationId} turn={TurnId} held: first LLM call started")]
    private partial void LogHeld(string conversationId, string turnId);

    [LoggerMessage(Level = LogLevel.Information, Message = "[held-turn] {ConversationId} turn={TurnId} hold skipped (conversation busy or not ready)")]
    private partial void LogHoldSkipped(string conversationId, string turnId);

    [LoggerMessage(Level = LogLevel.Information, Message = "[held-turn] {ConversationId} turn={TurnId} released")]
    private partial void LogReleased(string conversationId, string turnId);

    [LoggerMessage(Level = LogLevel.Information, Message = "[held-turn] {ConversationId} turn={TurnId} taken by its turn")]
    private partial void LogTaken(string conversationId, string turnId);

    [LoggerMessage(Level = LogLevel.Information, Message = "[held-turn] {ConversationId} turn={TurnId} dropped: {Reason}")]
    private partial void LogDropped(string conversationId, string turnId, string reason);

    /// <summary>One held turn's buffered first LLM call; disposing it cancels the call.</summary>
    private sealed class Prefetch(string turnId, IReadOnlyList<LlmMessage> history) : IDisposable
    {
        private readonly CancellationTokenSource cts = new();
        private readonly Channel<LlmStreamChunk> chunks = Channel.CreateUnbounded<LlmStreamChunk>(new UnboundedChannelOptions { SingleReader = true });
        private int released;

        public string TurnId { get; } = turnId;

        public bool Released => Volatile.Read(ref this.released) == 1;

        public bool TryRelease() => Interlocked.CompareExchange(ref this.released, 1, 0) == 0;

        public void Start(Func<CancellationToken, Task> pump)
        {
            var token = this.cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await pump(token).ConfigureAwait(false);
                    this.chunks.Writer.TryComplete();
                }
#pragma warning disable CA1031 // the failure belongs to the turn that reads the stream (or to nobody)
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    this.chunks.Writer.TryComplete(ex);
                }
            });
        }

        public void Write(LlmStreamChunk chunk) => this.chunks.Writer.TryWrite(chunk);

        /// <summary>The live history is the copy the call was built on: the same messages, and the same text for the turn's own.</summary>
        public bool BuiltOn(IReadOnlyList<LlmMessage> live)
        {
            if (live.Count != history.Count || live.Count == 0)
            {
                return false;
            }

            for (var i = 0; i < live.Count - 1; i++)
            {
                if (!ReferenceEquals(live[i], history[i]))
                {
                    return false;
                }
            }

            return live[^1].Role == "user" && string.Equals(live[^1].Content, history[^1].Content, StringComparison.Ordinal);
        }

        public async IAsyncEnumerable<LlmStreamChunk> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            using (this)
            {
                using var link = cancellationToken.Register(this.Cancel);
                await foreach (var chunk in this.chunks.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    yield return chunk;
                }
            }
        }

        public void Dispose()
        {
            this.Cancel();
            this.cts.Dispose();
        }

        private void Cancel()
        {
            try
            {
                this.cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed: the call was cancelled then.
            }
        }
    }
}
```

- [ ] **Step 4: Run the tests to see them pass**

Run: `dotnet test tests\Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~HeldTurnPrefetcherTests"`
Expected: `Passed: 4`.

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Agent/HeldTurnPrefetcher.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/HeldTurnPrefetcherTests.cs
git commit -m "feat(agent): held voice turns start only their first LLM call and buffer it" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 9: Agent — wire held turns into the runtime; no tool, no trace until released

**Files:**
- Create: `src/Cortex.Contained.Agent.Host/Agent/SystemPromptConfigDiff.cs`, `tests/Cortex.Contained.Agent.Host.Tests/Agent/HeldTurnTests.cs`
- Modify: `src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs`, `quality/baseline.json`

- [ ] **Step 1: Write the failing tests**

Create `tests/Cortex.Contained.Agent.Host.Tests/Agent/HeldTurnTests.cs` (the P3 gate tests: a held turn whose model answer is a tool call runs no tool, writes nothing to the store, sends nothing to the Bridge and leaves the history unchanged until it is released; then the tool runs once and the first call is reused; a discard cancels the call and leaves nothing; a conversation that changed meanwhile gets a fresh call):

```csharp
using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Hubs;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

/// <summary>Gated preemption: a held voice turn runs no tool and leaves no trace until it is released.</summary>
public sealed class HeldTurnTests : IAsyncLifetime
{
    private const string Conversation = "discord-voice-default";

    private readonly IAgentHubClient caller = Substitute.For<IAgentHubClient>();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly IAgentTool probe = Substitute.For<IAgentTool>();
    private readonly IMessageStore store = Substitute.For<IMessageStore>();
    private readonly List<CancellationToken> calls = [];
    private readonly AgentRuntime runtime;
    private readonly AgentSession session;

    public HeldTurnTests()
    {
        this.probe.Name.Returns("probe");
        this.probe.Description.Returns("probe");
        this.probe.ParametersSchema.Returns("""{"type":"object","properties":{}}""");
        this.probe.ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>()).Returns(AgentToolResult.Ok("ok"));
        var sessionConfig = new SessionConfig();
        var sessions = new AgentSessionStore(sessionConfig, new MemorySettingsStore(), NullLogger<AgentSessionStore>.Instance);
        var activeChannels = new ActiveChannelStore();
        var hubContext = Substitute.For<IHubContext<AgentHub, IAgentHubClient>>();
        var hubClients = Substitute.For<IHubClients<IAgentHubClient>>();
        hubContext.Clients.Returns(hubClients);
        hubClients.Client(Arg.Any<string>()).Returns(this.caller);
        var accessor = new BridgeClientAccessor(hubContext);
        accessor.SetConnectionId("conn");
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());
        this.runtime = new AgentRuntime(
            sessions, this.llm, new ToolRegistry([this.probe], activeChannels, NullLogger<ToolRegistry>.Instance), sessionConfig,
            new AgentMessageChannel(), accessor, activeChannels, Substitute.For<IHttpClientFactory>(), Path.GetTempPath(), Path.GetTempPath(),
            NullLogger<AgentRuntime>.Instance, new ModelProvider(), imageAging, messageStore: this.store);
        this.session = this.runtime.GetOrCreateSessionForTest(Conversation);
        this.session.AddMessage(new LlmMessage { Role = "user", Content = "Hi." });
        this.session.AddMessage(new LlmMessage { Role = "assistant", Content = "Hello." });
    }

    public Task InitializeAsync() => this.runtime.StartProcessingAsync(CancellationToken.None);

    public Task DisposeAsync() => this.runtime.StopProcessingAsync(CancellationToken.None);

    [Fact]
    public async Task HeldTurn_RunsNoTool_AndLeavesNoTrace_UntilReleased_ThenReusesItsCall()
    {
        this.ToolCallThenAnswer();

        await this.SendAsync(HeldTurnAction.Hold);
        await Eventually(() => this.CallCount == 1, "the held turn's first call started");
        await Task.Delay(100);

        Assert.Equal(2, this.session.MessageCount);
        await this.probe.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default!, default);
        Assert.Empty(this.store.ReceivedCalls());
        Assert.Empty(this.caller.ReceivedCalls());

        await this.SendAsync(HeldTurnAction.Release);
        await Eventually(() => this.Completed, "the released turn answered");

        await this.probe.Received(1).ExecuteAsync("{}", Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>());
        Assert.Equal(2, this.CallCount);
        Assert.Equal("Log a set.", this.session.GetHistory()[2].Content);
    }

    [Fact]
    public async Task DiscardedHeldTurn_CancelsItsCall_AndLeavesNoTrace()
    {
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => this.Record(Hang(call.ArgAt<CancellationToken>(1)), call.ArgAt<CancellationToken>(1)));

        await this.SendAsync(HeldTurnAction.Hold);
        await Eventually(() => this.CallCount == 1, "the held turn's first call started");
        await this.SendAsync(HeldTurnAction.Discard);

        await Eventually(() => this.calls[0].IsCancellationRequested, "the call was cancelled");
        await Task.Delay(100);
        Assert.Equal(2, this.session.MessageCount);
        await this.probe.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default!, default);
        Assert.Empty(this.store.ReceivedCalls());
        Assert.Empty(this.caller.ReceivedCalls());
    }

    [Fact]
    public async Task ReleasedTurn_WhoseConversationChangedMeanwhile_CallsTheLlmAfresh()
    {
        this.ToolCallThenAnswer();
        await this.SendAsync(HeldTurnAction.Hold);
        await Eventually(() => this.CallCount == 1, "the held turn's first call started");

        this.session.AppendOrGlueAssistantMessage("(a proactive note)");
        await this.SendAsync(HeldTurnAction.Release);
        await Eventually(() => this.Completed, "the released turn answered");

        Assert.Equal(3, this.CallCount);
        Assert.True(this.calls[0].IsCancellationRequested);
        await this.probe.Received(1).ExecuteAsync("{}", Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>());
    }

    private int CallCount
    {
        get
        {
            lock (this.calls)
            {
                return this.calls.Count;
            }
        }
    }

    private bool Completed => this.caller.ReceivedCalls().Any(c => c.GetMethodInfo().Name == nameof(IAgentHubClient.OnResponseComplete));

    private void ToolCallThenAnswer()
        => this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var toolRan = call.ArgAt<LlmCompletionRequest>(0).Messages.Any(m => m.Role == "tool");
            return this.Record(!toolRan
                ? Stream(
                    new LlmStreamChunk { ToolCallDeltas = [new LlmToolCallDelta { Index = 0, Id = "call_x", Name = "probe", ArgumentsDelta = "{}" }] },
                    new LlmStreamChunk { IsComplete = true, FinishReason = "tool_calls" })
                : Stream(new LlmStreamChunk { ContentDelta = "Logged.", IsComplete = true, FinishReason = "stop" }), call.ArgAt<CancellationToken>(1));
        });

    private IAsyncEnumerable<LlmStreamChunk> Record(IAsyncEnumerable<LlmStreamChunk> stream, CancellationToken token = default)
    {
        lock (this.calls)
        {
            this.calls.Add(token);
        }

        return stream;
    }

    private Task<SendMessageResult> SendAsync(HeldTurnAction action) => this.runtime.HandleMessageAsync(
        new HubInboundMessage
        {
            ConversationId = Conversation,
            ChannelId = "discord-voice",
            SenderIdHash = "h",
            Text = "Log a set.",
            Timestamp = DateTimeOffset.UtcNow,
            IsVoice = true,
            Held = new HeldTurnRequest { TurnId = "c1", Action = action },
        },
        CancellationToken.None);

    private static async Task Eventually(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await Task.Delay(20);
        }
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Stream(params LlmStreamChunk[] chunks)
    {
        await Task.CompletedTask;
        foreach (var chunk in chunks)
        {
            yield return chunk;
        }
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Hang([EnumeratorCancellation] CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        yield break;
    }
}
```

- [ ] **Step 2: Run them to see them fail**

Run: `dotnet test tests\Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~Agent.HeldTurnTests"`
Expected: FAIL — `Held` is ignored, so the hold runs as an ordinary turn: `HeldTurn_RunsNoTool…` fails with `Assert.Equal() Failure: Expected: 2 Actual: 6` (the user message, the tool call and result and the answer were written), and the other two fail too (the discard never reaches a held call; the release runs a second turn).

- [ ] **Step 3: Implement**

Create `src/Cortex.Contained.Agent.Host/Agent/SystemPromptConfigDiff.cs` (moved verbatim out of `AgentRuntime` to make room within its class-lines allowance):

```csharp
namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>Which fields of the system-prompt configuration an update changed (for the audit log).</summary>
internal static class SystemPromptConfigDiff
{
    /// <summary>
    /// Compares the old and new system-prompt configs field-by-field for the audit log.
    /// Returns a comma-separated list of changed field names, or "none" if identical.
    /// </summary>
    public static string ChangedFields(
        Contracts.SystemPrompt.SystemPromptConfig oldConfig, Contracts.SystemPrompt.SystemPromptConfig newConfig)
    {
        var changed = new List<string>();
        if (!string.Equals(oldConfig.MainTemplate, newConfig.MainTemplate, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.MainTemplate));
        }

        if (!string.Equals(oldConfig.SubagentTemplate, newConfig.SubagentTemplate, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.SubagentTemplate));
        }

        if (!string.Equals(oldConfig.VoiceMode, newConfig.VoiceMode, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.VoiceMode));
        }

        if (!string.Equals(oldConfig.CodingRelay, newConfig.CodingRelay, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.CodingRelay));
        }

        if (!string.Equals(oldConfig.CodingRelayAutonomous, newConfig.CodingRelayAutonomous, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.CodingRelayAutonomous));
        }

        if (!string.Equals(oldConfig.SubagentInstructions, newConfig.SubagentInstructions, StringComparison.Ordinal))
        {
            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.SubagentInstructions));
        }

        return changed.Count > 0 ? string.Join(",", changed) : "none";
    }
}
```

Apply to `src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs` (the held-turn router replaces the enqueue in `HandleMessageAsync`; `StreamLlmTurnAsync` asks it for the stream; the request construction moves into `BuildTurnRequestAsync`, which the prefetcher reuses; the prefetcher is created lazily so the constructor stays as is):

```diff
--- a/src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs
+++ b/src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs
@@ -93,6 +93,7 @@ public sealed partial class AgentRuntime : IAgentRuntime, IBootstrapContextStore
     private readonly CompactionOrchestrator compaction;
     private readonly SlashCommandHandler slashCommandHandler;
     private readonly IntentComposer intentComposer;
+    private HeldTurnPrefetcher? heldTurns;
 
     /// <summary>Stateless; conversation keys are not always channel ids (voice adds a tenant).</summary>
     private static readonly Tools.ChannelConversationResolver ConversationResolver = new();
@@ -130,6 +131,10 @@ public sealed partial class AgentRuntime : IAgentRuntime, IBootstrapContextStore
     /// <inheritdoc />
     public void SetMessageArrivedCallback(Action callback) => this.messageArrived = callback;
 
+    /// <summary>Gated preemption of voice turns: held messages start their first LLM call early, released ones reuse it.</summary>
+    private HeldTurnPrefetcher HeldTurns => LazyInitializer.EnsureInitialized(ref this.heldTurns, () => new HeldTurnPrefetcher(
+        this.llmClient, this.sessions, new HeldTurnHooks(this.BuildTurnRequestAsync, this.messageQueue.EnqueueAsync, this.sessionConfig.MaxHistory), TimeProvider.System, this.logger));
+
     private string defaultModel => modelProvider.DefaultModel;
     private int maxTokens = 8192;
     private double temperature = 0.7;
@@ -375,7 +380,7 @@ public sealed partial class AgentRuntime : IAgentRuntime, IBootstrapContextStore
             IsVoice = message.IsVoice,
         };
 
-        await this.messageQueue.EnqueueAsync(agentMessage, cancellationToken).ConfigureAwait(false);
+        await this.HeldTurns.EnqueueAsync(message.Held, agentMessage, cancellationToken).ConfigureAwait(false);
 
         this.LogMessageEnqueued(message.ConversationId, correlationId);
 
@@ -1075,24 +1080,9 @@ public sealed partial class AgentRuntime : IAgentRuntime, IBootstrapContextStore
 
         for (var round = 0; round < MaxToolRounds; round++)
         {
-            // Build the LLM request with tool definitions
-            var messages = await this.promptAssembler.BuildPromptAsync(session, cancellationToken, channelId, isVoice).ConfigureAwait(false);
-            var requestId = Guid.NewGuid().ToString("N");
-
+            var request = await this.BuildTurnRequestAsync(session, channelId, isVoice, toolDefinitions, cancellationToken).ConfigureAwait(false);
             reply.CountRound();
 
-            var request = new LlmCompletionRequest
-            {
-                Model = this.defaultModel,
-                Messages = messages,
-                Temperature = this.temperature,
-                MaxTokens = TokenLimits.ResolveMaxOutput(this.modelProvider),
-                RequestId = requestId,
-                ConversationId = session.ConversationId,
-                Tools = toolDefinitions.Count > 0 ? toolDefinitions : null,
-                ReasoningEffort = this.reasoningEffort,
-            };
-
             var streamed = await this.StreamLlmTurnAsync(request, delivery, session, round, replyConversationId, latency, cancellationToken).ConfigureAwait(false);
             if (streamed.Outcome == StreamOutcome.RetryAfterCompaction)
             {
@@ -1249,6 +1239,27 @@ public sealed partial class AgentRuntime : IAgentRuntime, IBootstrapContextStore
         return new TurnOutcome(finalText, deliveredToConversation, [.. turnContext.ProactiveMessages.Collected.Select(p => p.ChannelId)]);
     }
 
+    /// <summary>The LLM request of a turn's round: the assembled prompt with the conversation's tools.</summary>
+    private Task<LlmCompletionRequest> BuildTurnRequestAsync(AgentSession session, string channelId, bool isVoice, CancellationToken cancellationToken)
+        => this.BuildTurnRequestAsync(session, channelId, isVoice, this.toolRegistry.GetDefinitionsForConversation(session.ConversationId), cancellationToken);
+
+    private async Task<LlmCompletionRequest> BuildTurnRequestAsync(
+        AgentSession session, string channelId, bool isVoice, IReadOnlyList<LlmToolDefinition> toolDefinitions, CancellationToken cancellationToken)
+    {
+        var messages = await this.promptAssembler.BuildPromptAsync(session, cancellationToken, channelId, isVoice).ConfigureAwait(false);
+        return new LlmCompletionRequest
+        {
+            Model = this.defaultModel,
+            Messages = messages,
+            Temperature = this.temperature,
+            MaxTokens = TokenLimits.ResolveMaxOutput(this.modelProvider),
+            RequestId = Guid.NewGuid().ToString("N"),
+            ConversationId = session.ConversationId,
+            Tools = toolDefinitions.Count > 0 ? toolDefinitions : null,
+            ReasoningEffort = this.reasoningEffort,
+        };
+    }
+
     /// <summary>Closes a still-open voice reply, then records the outcome of a directed turn (an empty final text sends nothing).</summary>
     private async Task SettleReplyAsync(
         ReplyObligation reply,
@@ -1318,7 +1329,7 @@ public sealed partial class AgentRuntime : IAgentRuntime, IBootstrapContextStore
 
         latency.MarkLlmRequestStart();
 
-        await foreach (var chunk in this.llmClient.StreamCompleteAsync(request, cancellationToken).ConfigureAwait(false))
+        await foreach (var chunk in this.HeldTurns.StreamAsync(request, session, cancellationToken).ConfigureAwait(false))
         {
             if (chunk.ErrorMessage is not null)
             {
@@ -2392,7 +2403,7 @@ public sealed partial class AgentRuntime : IAgentRuntime, IBootstrapContextStore
 
         if (result.IsValid)
         {
-            var changedFields = DescribeChangedFields(oldConfig, config);
+            var changedFields = SystemPromptConfigDiff.ChangedFields(oldConfig, config);
             var newFingerprint = this.systemPromptStore?.Fingerprint() ?? "default";
             this.LogSystemPromptUpdated(changedFields, oldFingerprint, newFingerprint, result.Warnings.Count);
         }
@@ -2419,47 +2430,6 @@ public sealed partial class AgentRuntime : IAgentRuntime, IBootstrapContextStore
         return messages.FirstOrDefault(m => m.Role == "system")?.Content ?? string.Empty;
     }
 
-    /// <summary>
-    /// Compares the old and new system-prompt configs field-by-field for the audit log.
-    /// Returns a comma-separated list of changed field names, or "none" if identical.
-    /// </summary>
-    private static string DescribeChangedFields(
-        Contracts.SystemPrompt.SystemPromptConfig oldConfig, Contracts.SystemPrompt.SystemPromptConfig newConfig)
-    {
-        var changed = new List<string>();
-        if (!string.Equals(oldConfig.MainTemplate, newConfig.MainTemplate, StringComparison.Ordinal))
-        {
-            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.MainTemplate));
-        }
-
-        if (!string.Equals(oldConfig.SubagentTemplate, newConfig.SubagentTemplate, StringComparison.Ordinal))
-        {
-            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.SubagentTemplate));
-        }
-
-        if (!string.Equals(oldConfig.VoiceMode, newConfig.VoiceMode, StringComparison.Ordinal))
-        {
-            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.VoiceMode));
-        }
-
-        if (!string.Equals(oldConfig.CodingRelay, newConfig.CodingRelay, StringComparison.Ordinal))
-        {
-            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.CodingRelay));
-        }
-
-        if (!string.Equals(oldConfig.CodingRelayAutonomous, newConfig.CodingRelayAutonomous, StringComparison.Ordinal))
-        {
-            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.CodingRelayAutonomous));
-        }
-
-        if (!string.Equals(oldConfig.SubagentInstructions, newConfig.SubagentInstructions, StringComparison.Ordinal))
-        {
-            changed.Add(nameof(Contracts.SystemPrompt.SystemPromptConfig.SubagentInstructions));
-        }
-
-        return changed.Count > 0 ? string.Join(",", changed) : "none";
-    }
-
     /// <summary>
     /// Detects voice gender from a personality description using a cheap LLM call.
     /// Returns "male" or "female".
```

- [ ] **Step 4: Build, ratchet the lowered allowances, run the tests**

```powershell
dotnet build src\Cortex.Contained.Agent.Host\Cortex.Contained.Agent.Host.csproj
dotnet run --project tools\Cortex.CodeQuality -- ratchet --root .
git --no-pager diff quality/baseline.json
dotnet test tests\Cortex.Contained.Agent.Host.Tests
```

Expected: the first build fails with `Stale baseline; run ratchet` (three allowances dropped); the ratchet changes exactly:

```diff
--- a/quality/baseline.json
+++ b/quality/baseline.json
@@ -1,5 +1,5 @@
 {
-  "class-lines:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.AgentRuntime": 1892,
+  "class-lines:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.AgentRuntime": 1871,
   "class-lines:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.SubagentSessionStore": 967,
   "class-lines:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Evaluation.Orchestration.EvaluationRunService": 725,
   "class-lines:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.History.HistoryIndexDatabase": 524,
@@ -24,7 +24,7 @@
   "complexity:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.AgentLoop.ExecuteAsync(AgentLoopConfig,IAgentLoopCallbacks,CancellationToken)": 26,
   "complexity:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.AgentRuntime.BuildContentBlocksAsync(string,IReadOnlyList\u003CContracts.Messages.MediaAttachment\u003E?,CancellationToken)": 17,
   "complexity:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.AgentRuntime.ExecuteToolRoundAsync(AgentSession,TurnResponseDelivery,ToolExecutionContext,IReadOnlyList\u003CLlmToolCall\u003E,string?,DoomLoopDetector,int,string,TurnLatencyTracker,HashSet\u003Cstring\u003E,CancellationToken)": 23,
-  "complexity:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.AgentRuntime.GenerateResponseAsync(AgentSession,string,string,string,bool,string?,bool,long,HashSet\u003Cstring\u003E,CancellationToken,string?,ReplyObligation?)": 43,
+  "complexity:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.AgentRuntime.GenerateResponseAsync(AgentSession,string,string,string,bool,string?,bool,long,HashSet\u003Cstring\u003E,CancellationToken,string?,ReplyObligation?)": 42,
   "complexity:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.AgentRuntime.ProcessClaimedMessageAsync(AgentMessage,MessageSourceBehavior,HashSet\u003Cstring\u003E,CancellationToken)": 45,
   "complexity:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.CompactionOrchestrator.CompactCoreAsync(AgentSession,bool,int,CancellationToken,int?)": 28,
   "complexity:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.Context.Digest.DigestCoverage.Extend(ConversationDigest?,IReadOnlyList\u003CLlmMessage\u003E,string,IReadOnlyList\u003CDigestGap\u003E,string,string,string,DateTimeOffset,DateTimeOffset?)": 19,
@@ -152,7 +152,7 @@
   "function-lines:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.AgentLoop.ExecuteAsync(AgentLoopConfig,IAgentLoopCallbacks,CancellationToken)": 191,
   "function-lines:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.AgentRuntime..ctor(AgentSessionStore,ILlmClient,ToolRegistry,SessionConfig,AgentMessageChannel,BridgeClientAccessor,ActiveChannelStore,IHttpClientFactory,string,string,ILogger\u003CAgentRuntime\u003E,IModelProvider,IOptionsMonitor\u003CImageAgingConfig\u003E,Memory.MemoryExtractionService?,MemoryMcp.Core.Services.IMemoryService?,MemoryMcp.Core.Services.IEmbeddingService?,Storage.IMessageStore?,SubagentSessionStore?,TodoStoreResolver?,SelfNotesStore?,SystemPromptStore?,SkillRegistry?,IImageDescriber?,IOptionsMonitor\u003CConversationCompactionConfig\u003E?,AgentMetrics?,ILoggerFactory?,Memory.MemorySettingsStore?,SubagentRunnerRegistry?,Action?,string?,Events.DeliveryRecorder?,Events.DeliveryReportBuilder?,History.HistoryToolsSwitch?,OwnerClock?,Context.StateSnapshotBuilder?,Context.Digest.IConversationDigestStore?,Outbound.IOutbox?,IOptionsMonitor\u003CReplyRuleOptions\u003E?,Events.ReplyOutcomeRecorder?,Func\u003Cbool\u003E?,Events.Grounding.EvidenceCapture?,Events.SubagentEvidenceIndex?,WorkingMemory.IWorkingMemoryRuntime?,WorkingMemory.WorkingMemoryTail?,MemoryIndex.MemoryIndexSection?,RichPrompt.RichSystemPromptSection?)": 139,
   "function-lines:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.AgentRuntime.ExecuteToolRoundAsync(AgentSession,TurnResponseDelivery,ToolExecutionContext,IReadOnlyList\u003CLlmToolCall\u003E,string?,DoomLoopDetector,int,string,TurnLatencyTracker,HashSet\u003Cstring\u003E,CancellationToken)": 140,
-  "function-lines:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.AgentRuntime.GenerateResponseAsync(AgentSession,string,string,string,bool,string?,bool,long,HashSet\u003Cstring\u003E,CancellationToken,string?,ReplyObligation?)": 163,
+  "function-lines:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.AgentRuntime.GenerateResponseAsync(AgentSession,string,string,string,bool,string?,bool,long,HashSet\u003Cstring\u003E,CancellationToken,string?,ReplyObligation?)": 151,
   "function-lines:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.AgentRuntime.ProcessClaimedMessageAsync(AgentMessage,MessageSourceBehavior,HashSet\u003Cstring\u003E,CancellationToken)": 186,
   "function-lines:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.CompactionOrchestrator.CompactCoreAsync(AgentSession,bool,int,CancellationToken,int?)": 95,
   "function-lines:src/Cortex.Contained.Agent.Host|Cortex.Contained.Agent.Host.Agent.PromptAssembler.BuildPromptAsync(AgentSession,CancellationToken,string?,bool)": 140,
```

and `Passed: 5262` (5255 + 4 + 3).

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs src/Cortex.Contained.Agent.Host/Agent/SystemPromptConfigDiff.cs quality/baseline.json tests/Cortex.Contained.Agent.Host.Tests/Agent/HeldTurnTests.cs
git commit -m "feat(agent): a held voice turn runs no tool and leaves no trace until released; its turn reuses the call" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 10: Bridge — protocol field, held marks, offering a candidate

**Files:**
- Create: `src/Cortex.Contained.Channels.Discord/Dialog/VoiceHeldTurn.cs`
- Modify: `src/Cortex.Contained.Channels.Discord/Dialog/DialogMessages.cs`, `src/Cortex.Contained.Channels.Discord/Dialog/DialogUserTurns.cs`
- Test: `tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogUserTurnsTests.cs`

- [ ] **Step 1: Write the failing tests**

Apply to `tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogUserTurnsTests.cs`:

```diff
--- a/tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogUserTurnsTests.cs
+++ b/tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogUserTurnsTests.cs
@@ -1,4 +1,5 @@
 using Cortex.Contained.Channels.Discord.Dialog;
+using Cortex.Contained.Contracts.Hub;
 using Cortex.Contained.Contracts.Messages;
 using Cortex.Contained.Contracts.Recording;
 using Cortex.Contained.Speech.SpeakerId;
@@ -53,6 +54,52 @@ public sealed class DialogUserTurnsTests
         Assert.Equal(["Log a set."], this.observed);
     }
 
+    [Fact]
+    public async Task ACandidate_IsVerifiedAndSentHeld_WithoutTheWizardRecorderOrLanguage()
+    {
+        var turns = this.Create();
+
+        var offer = await turns.OfferAsync(Turn, turns.Cut(Turn));
+
+        Assert.True(offer.Gate.PassesTranscript);
+        var held = Assert.Single(this.dispatched);
+        Assert.Same(held, offer.Held);
+        Assert.Equal(new HeldTurnRequest { TurnId = "t1", Action = HeldTurnAction.Hold }, HeldTurnRequest.FromProperties(held.Properties));
+        Assert.Equal("true", held.Properties!["voice"]);
+        Assert.Empty(this.captured);
+        Assert.Null(this.recorder.Committed);
+        Assert.Empty(this.observed);
+    }
+
+    [Fact]
+    public async Task ACandidateFromAnotherSpeaker_IsNotSent()
+    {
+        this.verifier.Result = new VerificationResult.Reject(0.1f);
+        var turns = this.Create();
+
+        var offer = await turns.OfferAsync(Turn, turns.Cut(Turn));
+
+        Assert.False(offer.Gate.PassesTranscript);
+        Assert.Null(offer.Held);
+        Assert.Empty(this.dispatched);
+    }
+
+    [Fact]
+    public async Task AReleasedTurn_ReusesItsSpeakerCheck_AndCarriesTheRelease()
+    {
+        var turns = this.Create();
+        var offer = await turns.OfferAsync(Turn, turns.Cut(Turn));
+        this.dispatched.Clear();
+        var checks = this.verifier.Calls;
+
+        var outcome = await turns.HandleAsync(Turn, turns.Cut(Turn), new TurnDispatch(() => { }, HeldTurnAction.Release, offer.Gate));
+
+        Assert.Equal(UserTurnOutcome.Dispatched, outcome);
+        Assert.Equal(checks, this.verifier.Calls);
+        Assert.Equal(HeldTurnAction.Release, HeldTurnRequest.FromProperties(Assert.Single(this.dispatched).Properties)!.Action);
+        Assert.Equal(["Log a set."], this.observed);
+    }
+
     [Fact]
     public async Task ARejectedSpeaker_IsNotDispatched()
     {
@@ -86,8 +133,11 @@ public sealed class DialogUserTurnsTests
 
         public int Samples { get; private set; }
 
+        public int Calls { get; private set; }
+
         public ValueTask<VerificationResult> VerifyAsync(ReadOnlyMemory<short> pcm16Mono16k, string tenantId, CancellationToken cancellationToken)
         {
+            this.Calls++;
             this.Samples = pcm16Mono16k.Length;
             return ValueTask.FromResult(this.Result);
         }
```

- [ ] **Step 2: Run them to see them fail**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~DialogUserTurnsTests"`
Expected: build FAIL — `'DialogUserTurns' does not contain a definition for 'OfferAsync'`, `The type or namespace name 'TurnDispatch' could not be found`.

- [ ] **Step 3: Implement**

Apply to `src/Cortex.Contained.Channels.Discord/Dialog/DialogMessages.cs`:

```diff
--- a/src/Cortex.Contained.Channels.Discord/Dialog/DialogMessages.cs
+++ b/src/Cortex.Contained.Channels.Discord/Dialog/DialogMessages.cs
@@ -71,10 +71,10 @@ internal sealed record UserTurnMessage : DialogMessage
     public int SpeechEndMs { get; init; }
 }
 
-/// <summary>dialog → Bridge: a preemptive turn was confirmed (P3).</summary>
-internal sealed record TurnConfirmedMessage(string TurnId, string Text) : DialogMessage;
+/// <summary>dialog → Bridge: the preemptive <c>user_turn</c> of the same id is a turn; <see cref="Text"/> is its final text, <see cref="EosToConfirmMs"/> when it was decided (from the end of speech).</summary>
+internal sealed record TurnConfirmedMessage(string TurnId, string Text, int EosToConfirmMs = -1) : DialogMessage;
 
-/// <summary>dialog → Bridge: the user kept talking after a preemptive turn (P3).</summary>
+/// <summary>dialog → Bridge: the user went on: the preemptive turn (or a turn decided moments ago that played nothing) is withdrawn; the next turn carries its words.</summary>
 internal sealed record TurnResumedMessage(string TurnId) : DialogMessage;
 
 /// <summary>Bridge → dialog: a chunk of the agent's streamed reply.</summary>
```

Create `src/Cortex.Contained.Channels.Discord/Dialog/VoiceHeldTurn.cs`:

```csharp
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>Marks a voice turn's inbound message as part of gated preemption (<see cref="HeldTurnRequest"/>, carried in its properties).</summary>
internal static class VoiceHeldTurn
{
    /// <summary><paramref name="message"/> carrying <paramref name="action"/> for turn <paramref name="turnId"/>; unchanged when there is no action.</summary>
    public static InboundMessage Mark(InboundMessage message, string turnId, HeldTurnAction? action)
    {
        if (action is not { } held)
        {
            return message;
        }

        var properties = new Dictionary<string, string>(message.Properties ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            [HeldTurnRequest.TurnIdProperty] = turnId,
            [HeldTurnRequest.ActionProperty] = held.ToString(),
        };
        return message with { Properties = properties };
    }

    /// <summary>The two texts say the same words (case, punctuation, ё/е and spacing aside).</summary>
    public static bool SameWords(string first, string second)
        => string.Equals(Words(first), Words(second), StringComparison.Ordinal);

    private static string Words(string text)
    {
        var letters = text.ToUpperInvariant().Replace('Ё', 'Е').Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray();
        return string.Join(' ', new string(letters).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
```

Replace `src/Cortex.Contained.Channels.Discord/Dialog/DialogUserTurns.cs` with:

```csharp
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;
using Cortex.Contained.Speech;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>How a <c>user_turn</c> ended up.</summary>
internal enum UserTurnOutcome
{
    Dispatched,
    Rejected,
    Empty,
    Enrollment,

    /// <summary>A candidate (gated preemption) the user went on from: never a turn of its own.</summary>
    Resumed,
}

/// <summary>How a turn goes to the agent.</summary>
/// <param name="BeforeDispatch">Called right before the turn goes to the agent.</param>
/// <param name="Held">The gated-preemption action its message carries (<see cref="HeldTurnAction.Release"/> for a confirmed candidate), or null.</param>
/// <param name="Gate">The speaker check already made on the turn's audio when it was offered, or null to check now.</param>
internal sealed record TurnDispatch(Action BeforeDispatch, HeldTurnAction? Held = null, VoiceGateDecision? Gate = null);

/// <summary>A candidate offered to the agent: its speaker check and the held message sent (null when it was not sent).</summary>
internal sealed record HeldOffer(VoiceGateDecision Gate, InboundMessage? Held);

/// <summary>
/// A <c>user_turn</c> from cortex-dialog → the agent, the way the legacy engine handles a committed
/// utterance: the turn's audio is cut from <see cref="TurnAudioBuffer"/>; while the enrollment wizard
/// runs it takes the audio and nothing is dispatched; otherwise the turn is recorded (<c>/voice-record</c>),
/// its language noted, the speaker verified (fail-open, <see cref="DiscordVoiceGate"/>) and, if it passes,
/// dispatched to the voice conversation.
/// </summary>
internal sealed partial class DialogUserTurns
{
    private readonly VoiceEngineContext context;
    private readonly TurnAudioBuffer audio;

    public DialogUserTurns(VoiceEngineContext context, TurnAudioBuffer audio)
    {
        this.context = context;
        this.audio = audio;
    }

    /// <summary>The turn's audio, cut at once: a turn that is held back must not lose it to the rolling buffer.</summary>
    public byte[] Cut(UserTurnMessage turn) => this.audio.Slice(turn.SpeechStartMs, turn.SpeechEndMs);

    public Task<UserTurnOutcome> HandleAsync(UserTurnMessage turn) => this.HandleAsync(turn, this.Cut(turn), static () => { });

    /// <param name="turn">The turn.</param>
    /// <param name="pcm">Its audio (<see cref="Cut"/>).</param>
    /// <param name="beforeDispatch">Called right before the turn goes to the agent.</param>
    public Task<UserTurnOutcome> HandleAsync(UserTurnMessage turn, byte[] pcm, Action beforeDispatch)
        => this.HandleAsync(turn, pcm, new TurnDispatch(beforeDispatch));

    /// <param name="turn">The turn.</param>
    /// <param name="pcm">Its audio (<see cref="Cut"/>).</param>
    /// <param name="dispatch">How it goes to the agent.</param>
    public async Task<UserTurnOutcome> HandleAsync(UserTurnMessage turn, byte[] pcm, TurnDispatch dispatch)
    {
        var config = this.context.Config;
        var samples = AudioConverter.BytesToShorts(pcm);
        if (await this.context.Handler.CaptureEnrollment(samples).ConfigureAwait(false))
        {
            return UserTurnOutcome.Enrollment;
        }

        RecorderTap.Record(config.Recorder, config.VoiceChannelId, pcm, turn.TurnId, turn.Text, this.LogCaptureFailed);
        this.context.Handler.ObserveUserText(turn.Text);
        var gate = dispatch.Gate ?? await this.VerifyAsync(samples).ConfigureAwait(false);
        var outcome = await this.DispatchAsync(turn, gate, message =>
        {
            dispatch.BeforeDispatch();
            return this.context.Agent.OnTranscription(VoiceHeldTurn.Mark(message, turn.TurnId, dispatch.Held));
        }).ConfigureAwait(false);
        return outcome switch
        {
            DiscordVoiceHandler.UtteranceDispatchOutcome.Dispatched => UserTurnOutcome.Dispatched,
            DiscordVoiceHandler.UtteranceDispatchOutcome.SkippedRejected => UserTurnOutcome.Rejected,
            _ => UserTurnOutcome.Empty,
        };
    }

    /// <summary>
    /// A candidate (gated preemption): the speaker is checked and, when it passes, the turn goes to the agent
    /// held (<see cref="HeldTurnAction.Hold"/>). The wizard, the recorder and the language wait for the
    /// turn to be confirmed (<see cref="HandleAsync(UserTurnMessage, byte[], TurnDispatch)"/>).
    /// </summary>
    public async Task<HeldOffer> OfferAsync(UserTurnMessage turn, byte[] pcm)
    {
        var gate = await this.VerifyAsync(AudioConverter.BytesToShorts(pcm)).ConfigureAwait(false);
        InboundMessage? held = null;
        if (gate.PassesTranscript)
        {
            await this.DispatchAsync(turn, gate, message =>
            {
                held = VoiceHeldTurn.Mark(message, turn.TurnId, HeldTurnAction.Hold);
                return this.context.Agent.OnTranscription(held);
            }).ConfigureAwait(false);
        }

        return new HeldOffer(gate, held);
    }

    private ValueTask<VoiceGateDecision> VerifyAsync(ReadOnlyMemory<short> samples)
    {
        var config = this.context.Config;
        return DiscordVoiceGate.EvaluateAsync(config.SpeakerVerifier, config.TenantId, samples, CancellationToken.None, config.VerificationMetrics);
    }

    private Task<DiscordVoiceHandler.UtteranceDispatchOutcome> DispatchAsync(UserTurnMessage turn, VoiceGateDecision gate, Func<InboundMessage, Task> send)
    {
        var config = this.context.Config;
        return DiscordVoiceHandler.TryDispatchUtteranceAsync(
            this.context.Logger,
            turn.TurnId,
            config.LinkedUserId,
            turn.SttMs,
            turn.Text,
            gate,
            config.TenantId,
            this.context.DisplayName(config.LinkedUserId),
            send);
    }

    private void LogCaptureFailed(string turnId, string error) => LogRecorderTapFailed(this.context.Logger, turnId, error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-capture: tap failed for utt={UtteranceId}: {Error}")]
    private static partial void LogRecorderTapFailed(ILogger logger, string utteranceId, string error);
}
```

- [ ] **Step 4: Run the tests to see them pass**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~DialogUserTurnsTests|FullyQualifiedName~DialogClientTests"`
Expected: PASS.

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Channels.Discord/Dialog/DialogMessages.cs src/Cortex.Contained.Channels.Discord/Dialog/VoiceHeldTurn.cs src/Cortex.Contained.Channels.Discord/Dialog/DialogUserTurns.cs tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogUserTurnsTests.cs
git commit -m "feat(voice): offer a candidate turn held after its speaker check; release reuses the check" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 11: Bridge — `[voice-turn]` `preemptive` and `confirmMs`

**Files:**
- Modify: `src/Cortex.Contained.Channels.Discord/Dialog/VoiceTurnTelemetry.cs`
- Test: `tests/Cortex.Contained.Channels.Discord.Tests/Dialog/VoiceTurnTelemetryTests.cs`

- [ ] **Step 1: Write the failing tests**

Apply to `tests/Cortex.Contained.Channels.Discord.Tests/Dialog/VoiceTurnTelemetryTests.cs`:

```diff
--- a/tests/Cortex.Contained.Channels.Discord.Tests/Dialog/VoiceTurnTelemetryTests.cs
+++ b/tests/Cortex.Contained.Channels.Discord.Tests/Dialog/VoiceTurnTelemetryTests.cs
@@ -31,7 +31,7 @@ public sealed class VoiceTurnTelemetryTests
         telemetry.Complete(interrupted: false);
 
         Assert.Equal(
-            "[voice-turn] turn=t1 engine=pipecat eosToTurnMs=400 vadStopMs=210 smartTurnMs=35 pTurn=0.97 sttMs=250 dispatchMs=420 agentFirstTextMs=1600 firstAudioMs=1900 toolRound=true cue=false interrupted=false falseInterrupt=0 outcome=dispatched",
+            "[voice-turn] turn=t1 engine=pipecat eosToTurnMs=400 vadStopMs=210 smartTurnMs=35 pTurn=0.97 sttMs=250 dispatchMs=420 agentFirstTextMs=1600 firstAudioMs=1900 toolRound=true cue=false interrupted=false falseInterrupt=0 outcome=dispatched preemptive=none confirmMs=-1",
             Assert.Single(this.logger.Lines));
     }
 
@@ -47,7 +47,7 @@ public sealed class VoiceTurnTelemetryTests
         Assert.Equal(2, this.logger.Lines.Count);
         Assert.Contains("turn=t1", this.logger.Lines[0], StringComparison.Ordinal);
         Assert.Contains("dispatchMs=-1", this.logger.Lines[0], StringComparison.Ordinal);
-        Assert.EndsWith("turn=t2 engine=pipecat eosToTurnMs=400 vadStopMs=210 smartTurnMs=35 pTurn=0.97 sttMs=250 dispatchMs=-1 agentFirstTextMs=-1 firstAudioMs=-1 toolRound=false cue=false interrupted=true falseInterrupt=0 outcome=dispatched", this.logger.Lines[1], StringComparison.Ordinal);
+        Assert.EndsWith("turn=t2 engine=pipecat eosToTurnMs=400 vadStopMs=210 smartTurnMs=35 pTurn=0.97 sttMs=250 dispatchMs=-1 agentFirstTextMs=-1 firstAudioMs=-1 toolRound=false cue=false interrupted=true falseInterrupt=0 outcome=dispatched preemptive=none confirmMs=-1", this.logger.Lines[1], StringComparison.Ordinal);
     }
 
     [Fact]
@@ -59,12 +59,46 @@ public sealed class VoiceTurnTelemetryTests
         telemetry.Complete(interrupted: false, cue: true, falseInterrupts: 2);
 
         Assert.EndsWith(
-            "smartTurnMs=-1 pTurn=-1 sttMs=250 dispatchMs=-1 agentFirstTextMs=-1 firstAudioMs=-1 toolRound=false cue=true interrupted=false falseInterrupt=2 outcome=rejected",
+            "smartTurnMs=-1 pTurn=-1 sttMs=250 dispatchMs=-1 agentFirstTextMs=-1 firstAudioMs=-1 toolRound=false cue=true interrupted=false falseInterrupt=2 outcome=rejected preemptive=none confirmMs=-1",
             Assert.Single(this.logger.Lines),
             StringComparison.Ordinal);
     }
 }
 
+public sealed class VoiceTurnTelemetryPreemptionTests
+{
+    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
+    private readonly ListLogger logger = new();
+
+    [Fact]
+    public void TheConfirmationTime_IsTheSidecars_WhenItSaysSo()
+    {
+        var telemetry = new VoiceTurnTelemetry(this.logger, this.time);
+        telemetry.Begin(new UserTurnMessage { TurnId = "c1", Text = "Log a set.", Preemptive = true, EosToTurnMs = 350 });
+        telemetry.Confirmed(870);
+
+        telemetry.Complete(interrupted: false);
+
+        Assert.EndsWith("preemptive=none confirmMs=870", Assert.Single(this.logger.Lines), StringComparison.Ordinal);
+    }
+
+    [Fact]
+    public void APreemptiveTurn_LogsWhatPreemptionDidAndWhenItWasConfirmed()
+    {
+        var telemetry = new VoiceTurnTelemetry(this.logger, this.time);
+        telemetry.Begin(new UserTurnMessage { TurnId = "c1", Text = "Log a set.", Preemptive = true, EosToTurnMs = 350 });
+        telemetry.Preemption("held");
+        this.time.Advance(TimeSpan.FromMilliseconds(550));
+        telemetry.Confirmed(-1);
+        telemetry.Preemption("released");
+        telemetry.Confirmed(2000);
+
+        telemetry.Complete(interrupted: false);
+
+        Assert.EndsWith("eosToTurnMs=350 vadStopMs=-1 smartTurnMs=-1 pTurn=-1 sttMs=0 dispatchMs=-1 agentFirstTextMs=-1 firstAudioMs=-1 toolRound=false cue=false interrupted=false falseInterrupt=0 outcome=dispatched preemptive=released confirmMs=900", Assert.Single(this.logger.Lines), StringComparison.Ordinal);
+    }
+}
+
 /// <summary>Captures formatted log lines.</summary>
 internal sealed class ListLogger : ILogger
 {
```

- [ ] **Step 2: Run them to see them fail**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~VoiceTurnTelemetry"`
Expected: build FAIL — `'VoiceTurnTelemetry' does not contain a definition for 'Preemption'` / `'Confirmed'`.

- [ ] **Step 3: Implement**

Apply to `src/Cortex.Contained.Channels.Discord/Dialog/VoiceTurnTelemetry.cs`:

```diff
--- a/src/Cortex.Contained.Channels.Discord/Dialog/VoiceTurnTelemetry.cs
+++ b/src/Cortex.Contained.Channels.Discord/Dialog/VoiceTurnTelemetry.cs
@@ -8,9 +8,15 @@ namespace Cortex.Contained.Channels.Discord.Dialog;
 /// time the <c>user_turn</c> arrived minus its <c>eosToTurnMs</c>; every <c>…Ms</c> value is
 /// measured from it (-1 = did not happen), except <c>smartTurnMs</c> (Smart Turn's inference time).
 /// <c>cue</c>: a tool-round cue was played; <c>falseInterrupt</c>: backchannels the reply resumed
-/// after; <c>outcome</c>: dispatched, rejected (speaker verification), enrollment or empty. A turn is
-/// logged when its reply finished playing, when it was interrupted or not dispatched, or when the
-/// next turn begins.
+/// after; <c>outcome</c>: dispatched, rejected (speaker verification), enrollment, empty or resumed (a
+/// candidate the user went on from); <c>preemptive</c> (gated preemption): none (an ordinary turn), held
+/// (offered to the agent held, still undecided when logged), released (confirmed with the same words, so the
+/// agent kept the thinking it did meanwhile), cancelled (the held thinking was discarded: other words, the
+/// user went on, or not confirmed within 5 s) or deferred (offered but not held: speaker check failed or the
+/// agent was finishing a discarded generation); <c>confirmMs</c>: end of speech → <c>turn_confirmed</c>
+/// (-1 for an ordinary turn), while <c>eosToTurnMs</c> of a preemptive turn is when it was offered. A turn is
+/// logged when its reply finished playing, when it was interrupted, resumed or not dispatched, or when
+/// the next turn begins.
 /// </summary>
 internal sealed partial class VoiceTurnTelemetry
 {
@@ -45,6 +51,12 @@ internal sealed partial class VoiceTurnTelemetry
 
     public void Outcome(UserTurnOutcome outcome) => this.Mark(t => t.Outcome = outcome);
 
+    /// <summary>What gated preemption did with the turn: held, released, cancelled or deferred.</summary>
+    public void Preemption(string state) => this.Mark(t => t.Preemptive = state);
+
+    /// <summary>The preemptive turn was confirmed: <paramref name="eosToConfirmMs"/> after the end of speech by the sidecar's clock (-1: now).</summary>
+    public void Confirmed(int eosToConfirmMs) => this.Mark(t => t.ConfirmMs ??= eosToConfirmMs >= 0 ? eosToConfirmMs : this.SinceEndOfSpeech(t));
+
     public void Complete(bool interrupted, bool cue = false, int falseInterrupts = 0)
     {
         lock (this.gate)
@@ -93,10 +105,14 @@ internal sealed partial class VoiceTurnTelemetry
 
         public UserTurnOutcome Outcome { get; set; } = UserTurnOutcome.Dispatched;
 
+        public string Preemptive { get; set; } = "none";
+
+        public int? ConfirmMs { get; set; }
+
         public string ToLogLine(bool interrupted, bool cue, int falseInterrupts)
             => string.Create(
                 CultureInfo.InvariantCulture,
-                $"[voice-turn] turn={message.TurnId} engine=pipecat eosToTurnMs={message.EosToTurnMs} vadStopMs={message.VadStopMs} smartTurnMs={message.SmartTurnMs} pTurn={message.PTurn:0.###} sttMs={message.SttMs} dispatchMs={this.DispatchMs ?? -1} agentFirstTextMs={this.FirstTextMs ?? -1} firstAudioMs={this.FirstAudioMs ?? -1} toolRound={Flag(this.ToolRound)} cue={Flag(cue)} interrupted={Flag(interrupted)} falseInterrupt={falseInterrupts} outcome={Name(this.Outcome)}");
+                $"[voice-turn] turn={message.TurnId} engine=pipecat eosToTurnMs={message.EosToTurnMs} vadStopMs={message.VadStopMs} smartTurnMs={message.SmartTurnMs} pTurn={message.PTurn:0.###} sttMs={message.SttMs} dispatchMs={this.DispatchMs ?? -1} agentFirstTextMs={this.FirstTextMs ?? -1} firstAudioMs={this.FirstAudioMs ?? -1} toolRound={Flag(this.ToolRound)} cue={Flag(cue)} interrupted={Flag(interrupted)} falseInterrupt={falseInterrupts} outcome={Name(this.Outcome)} preemptive={this.Preemptive} confirmMs={this.ConfirmMs ?? -1}");
 
         private static string Flag(bool value) => value ? "true" : "false";
 
@@ -105,6 +121,7 @@ internal sealed partial class VoiceTurnTelemetry
             UserTurnOutcome.Rejected => "rejected",
             UserTurnOutcome.Empty => "empty",
             UserTurnOutcome.Enrollment => "enrollment",
+            UserTurnOutcome.Resumed => "resumed",
             _ => "dispatched",
         };
     }
```

- [ ] **Step 4: Run the tests to see them pass**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~VoiceTurnTelemetry"`
Expected: PASS (5 tests).

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Channels.Discord/Dialog/VoiceTurnTelemetry.cs tests/Cortex.Contained.Channels.Discord.Tests/Dialog/VoiceTurnTelemetryTests.cs
git commit -m "feat(voice): [voice-turn] reports what preemption did and when the turn was confirmed" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 12: Bridge — `DialogPreemption` and the engine

**Files:**
- Create: `src/Cortex.Contained.Channels.Discord/Dialog/DialogPreemption.cs`
- Modify: `src/Cortex.Contained.Channels.Discord/Dialog/PipecatVoiceEngine.cs`
- Test: `tests/Cortex.Contained.Channels.Discord.Tests/Dialog/PipecatVoiceEngineTests.cs`

- [ ] **Step 1: Write the failing tests**

Apply to `tests/Cortex.Contained.Channels.Discord.Tests/Dialog/PipecatVoiceEngineTests.cs` (six new tests; the existing rejected-speaker test now matches ` outcome=rejected ` inside the line, which gains trailing fields):

```diff
--- a/tests/Cortex.Contained.Channels.Discord.Tests/Dialog/PipecatVoiceEngineTests.cs
+++ b/tests/Cortex.Contained.Channels.Discord.Tests/Dialog/PipecatVoiceEngineTests.cs
@@ -358,7 +358,7 @@ public sealed class PipecatVoiceEngineTests : IAsyncLifetime
 
         await Eventually.TrueAsync(() => this.Socket.SentMessages.Contains(new CancelMessage("t1")), "turn cancelled");
         Assert.Empty(this.dispatched);
-        Assert.Contains(this.logger.Lines, l => l.StartsWith("[voice-turn] turn=t1", StringComparison.Ordinal) && l.EndsWith("outcome=rejected", StringComparison.Ordinal));
+        Assert.Contains(this.logger.Lines, l => l.StartsWith("[voice-turn] turn=t1", StringComparison.Ordinal) && l.Contains(" outcome=rejected ", StringComparison.Ordinal));
         this.engine.OnAgentText("Stray.");
         await Task.Delay(50);
         Assert.DoesNotContain(this.Socket.SentMessages, m => m is AgentTextMessage);
@@ -404,6 +404,109 @@ public sealed class PipecatVoiceEngineTests : IAsyncLifetime
         Assert.Equal(1000 * 16, this.verifier.LastSamples);
     }
 
+    private static UserTurnMessage Candidate(string text = "Log a set.")
+        => new() { TurnId = "c1", Text = text, Preemptive = true, EosToTurnMs = 300, SttMs = 200 };
+
+    private static string? Held(InboundMessage message)
+        => HeldTurnRequest.FromProperties(message.Properties) is { } held ? $"{held.TurnId}:{held.Action}" : null;
+
+    private async Task StartAsync()
+    {
+        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
+        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");
+    }
+
+    [Fact]
+    public async Task ACandidate_IsOfferedHeld_AndReleasedWhenConfirmedWithTheSameWords()
+    {
+        await this.StartAsync();
+
+        this.Socket.Receive(Candidate());
+        await Eventually.TrueAsync(() => this.dispatched.Count == 1, "held");
+        Assert.Equal("c1:Hold", Held(this.dispatched[0]));
+        this.Socket.Receive(new TurnConfirmedMessage("c1", "log a set", 900));
+        await Eventually.TrueAsync(() => this.dispatched.Count == 2, "released");
+
+        Assert.Equal("c1:Release", Held(this.dispatched[1]));
+        Assert.Equal("log a set", this.dispatched[1].Content.Text);
+        this.engine.OnAgentText("Logged.");
+        this.engine.OnAgentDone();
+        this.Socket.Receive(new TurnFinishedMessage("c1"));
+        await Eventually.TrueAsync(() => this.logger.Lines.Any(l => l.StartsWith("[voice-turn] turn=c1", StringComparison.Ordinal)), "turn logged");
+        Assert.Contains(new AgentTextMessage("c1", "Logged."), this.Socket.SentMessages);
+        Assert.EndsWith("outcome=dispatched preemptive=released confirmMs=900", this.logger.Lines.Single(l => l.StartsWith("[voice-turn]", StringComparison.Ordinal)), StringComparison.Ordinal);
+    }
+
+    [Fact]
+    public async Task ACandidateConfirmedWithOtherWords_IsDiscarded_AndTheFinalTextIsAnOrdinaryTurn()
+    {
+        await this.StartAsync();
+        this.Socket.Receive(Candidate());
+        await Eventually.TrueAsync(() => this.dispatched.Count == 1, "held");
+
+        this.Socket.Receive(new TurnConfirmedMessage("c1", "Log two sets.", 900));
+
+        await Eventually.TrueAsync(() => this.dispatched.Count == 3, "discarded, then dispatched");
+        Assert.Equal("c1:Discard", Held(this.dispatched[1]));
+        Assert.Null(Held(this.dispatched[2]));
+        Assert.Equal("Log two sets.", this.dispatched[2].Content.Text);
+    }
+
+    [Fact]
+    public async Task ACandidateTheUserWentOnFrom_IsDiscarded_AndLoggedAsResumed()
+    {
+        await this.StartAsync();
+        this.Socket.Receive(Candidate());
+        await Eventually.TrueAsync(() => this.dispatched.Count == 1, "held");
+
+        this.Socket.Receive(new TurnResumedMessage("c1"));
+
+        await Eventually.TrueAsync(() => this.dispatched.Count == 2, "discarded");
+        Assert.Equal("c1:Discard", Held(this.dispatched[1]));
+        Assert.Contains(this.logger.Lines, l => l.StartsWith("[voice-turn] turn=c1", StringComparison.Ordinal) && l.EndsWith("outcome=resumed preemptive=cancelled confirmMs=-1", StringComparison.Ordinal));
+        Assert.Empty(this.aborted);
+    }
+
+    [Fact]
+    public async Task ACandidateNotConfirmedInTime_IsDiscarded_AndALateConfirmationDispatchesItNormally()
+    {
+        await this.StartAsync();
+        this.Socket.Receive(Candidate());
+        await Eventually.TrueAsync(() => this.dispatched.Count == 1, "held");
+
+        await this.AdvanceUntilAsync(() => this.dispatched.Count == 2, "discarded at the limit");
+        Assert.Equal("c1:Discard", Held(this.dispatched[1]));
+        this.Socket.Receive(new TurnConfirmedMessage("c1", "Log a set.", 6000));
+
+        await Eventually.TrueAsync(() => this.dispatched.Count == 3, "dispatched");
+        Assert.Null(Held(this.dispatched[2]));
+    }
+
+    [Fact]
+    public async Task ACandidateFromAnotherSpeaker_IsNotHeld_AndItsConfirmationIsRejected()
+    {
+        this.verification = new VerificationResult.Reject(0.1f);
+        await this.StartAsync();
+
+        this.Socket.Receive(Candidate());
+        this.Socket.Receive(new TurnConfirmedMessage("c1", "Log a set.", 900));
+
+        await Eventually.TrueAsync(() => this.Socket.SentMessages.Contains(new CancelMessage("c1")), "turn cancelled");
+        Assert.Empty(this.dispatched);
+        Assert.Contains(this.logger.Lines, l => l.EndsWith("outcome=rejected preemptive=deferred confirmMs=900", StringComparison.Ordinal));
+    }
+
+    [Fact]
+    public async Task ResumedAfterTheTurnWasDispatched_EndsItLikeAnInterruptionWithNothingHeard()
+    {
+        await this.StartWithTurnAsync();
+
+        this.Socket.Receive(new TurnResumedMessage("t1"));
+
+        await Eventually.TrueAsync(() => this.aborted.Count == 1, "generation aborted");
+        Assert.Empty(this.interrupted);
+    }
+
     [Fact]
     public void Factory_BuildsTheEngineOnlyForPipecat()
     {
```

- [ ] **Step 2: Run them to see them fail**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~PipecatVoiceEngineTests"`
Expected: `Failed: 6, Passed: 22` — a preemptive `user_turn` is still dispatched as an ordinary turn (`Expected: "c1:Hold" Actual: null`), and `turn_confirmed` / `turn_resumed` are ignored (`Eventually.TrueAsync` timeouts).

- [ ] **Step 3: Implement**

Create `src/Cortex.Contained.Channels.Discord/Dialog/DialogPreemption.cs`:

```csharp
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>A decided user turn on its way to the agent: its audio, the held-turn action its message carries and a speaker check already made.</summary>
internal sealed record DecidedTurn(UserTurnMessage Turn, byte[] Pcm, HeldTurnAction? Held = null, VoiceGateDecision? Gate = null, InboundMessage? HeldMessage = null);

/// <summary>
/// The Bridge's side of gated preemption (spec §4.3). A preemptive <c>user_turn</c> (a candidate: the user
/// stopped and is transcribed, but the turn is not decided) is checked against the owner's voice and offered to
/// the agent held (<see cref="HeldTurnAction.Hold"/>: it starts thinking, runs no tool and keeps nothing). On
/// <c>turn_confirmed</c> with the same words the turn is released (the agent reuses that thinking); with other
/// words the held turn is discarded and the final text goes as a normal turn; on <c>turn_resumed</c> it is
/// discarded. A candidate not confirmed within <see cref="ConfirmLimit"/> is discarded in the agent, and a late
/// confirmation then dispatches it normally. While the agent still runs a discarded generation (the discard
/// latch) or the speaker check fails, the candidate is not offered and simply waits for its confirmation.
/// </summary>
internal sealed partial class DialogPreemption
{
    internal static readonly TimeSpan ConfirmLimit = TimeSpan.FromSeconds(5);

    private readonly VoiceEngineContext context;
    private readonly ILogger logger;
    private readonly DialogUserTurns userTurns;
    private readonly VoiceTurnTelemetry telemetry;
    private readonly Lock gate = new();
    private DecidedTurn? candidate;

    public DialogPreemption(VoiceEngineContext context, DialogUserTurns userTurns, VoiceTurnTelemetry telemetry)
    {
        this.context = context;
        this.logger = context.Logger;
        this.userTurns = userTurns;
        this.telemetry = telemetry;
    }

    /// <summary>A candidate arrived; <paramref name="mayHold"/>: the agent is not finishing a discarded generation.</summary>
    public async Task OfferAsync(UserTurnMessage turn, bool mayHold)
    {
        this.telemetry.Begin(turn);
        var pcm = this.userTurns.Cut(turn);
        var offer = mayHold ? await this.userTurns.OfferAsync(turn, pcm).ConfigureAwait(false) : null;
        var held = offer?.Held;
        this.telemetry.Preemption(held is null ? "deferred" : "held");
        var offered = new DecidedTurn(turn, pcm, Gate: offer?.Gate, HeldMessage: held);
        lock (this.gate)
        {
            this.candidate = offered;
        }

        if (held is not null)
        {
            _ = this.ExpireAsync(offered);
        }
    }

    /// <summary>The candidate's turn was decided: the turn to dispatch, or null when no candidate of that id is waiting.</summary>
    public async Task<DecidedTurn?> ConfirmAsync(TurnConfirmedMessage confirmed)
    {
        if (this.Take(confirmed.TurnId) is not { } offered)
        {
            return null;
        }

        this.telemetry.Confirmed(confirmed.EosToConfirmMs);
        var turn = offered with { Turn = offered.Turn with { Text = confirmed.Text, Preemptive = false } };
        if (offered.HeldMessage is not { } held)
        {
            return turn;
        }

        if (VoiceHeldTurn.SameWords(offered.Turn.Text, confirmed.Text))
        {
            this.telemetry.Preemption("released");
            return turn with { Held = HeldTurnAction.Release };
        }

        this.telemetry.Preemption("cancelled");
        await this.DiscardAsync(held).ConfigureAwait(false);
        return turn with { HeldMessage = null };
    }

    /// <summary>A released turn did not reach the agent (the enrollment wizard took it): its held thinking is discarded.</summary>
    public Task SettleAsync(DecidedTurn turn, UserTurnOutcome outcome)
        => turn.Held == HeldTurnAction.Release && outcome != UserTurnOutcome.Dispatched && turn.HeldMessage is { } held
            ? this.DiscardAsync(held)
            : Task.CompletedTask;

    /// <summary>The user went on from the candidate: discarded and logged; false when no candidate of that id is waiting.</summary>
    public async Task<bool> ResumeAsync(string turnId)
    {
        if (this.Take(turnId) is not { } offered)
        {
            return false;
        }

        if (offered.HeldMessage is { } held)
        {
            this.telemetry.Preemption("cancelled");
            await this.DiscardAsync(held).ConfigureAwait(false);
        }

        this.telemetry.Outcome(UserTurnOutcome.Resumed);
        this.telemetry.Complete(interrupted: false);
        return true;
    }

    /// <summary>The session or its connection ended: a waiting candidate is dropped (and discarded in the agent).</summary>
    public Task DropAsync()
    {
        DecidedTurn? offered;
        lock (this.gate)
        {
            offered = this.candidate;
            this.candidate = null;
        }

        return offered?.HeldMessage is { } held ? this.DiscardAsync(held) : Task.CompletedTask;
    }

    private DecidedTurn? Take(string turnId)
    {
        lock (this.gate)
        {
            if (this.candidate is not { } offered || offered.Turn.TurnId != turnId)
            {
                return null;
            }

            this.candidate = null;
            return offered;
        }
    }

    private async Task ExpireAsync(DecidedTurn offered)
    {
        await Task.Delay(ConfirmLimit, this.context.Time).ConfigureAwait(false);
        lock (this.gate)
        {
            if (!ReferenceEquals(this.candidate, offered))
            {
                return;
            }

            this.candidate = offered with { HeldMessage = null };
        }

        this.LogNotConfirmed(offered.Turn.TurnId);
        this.telemetry.Preemption("cancelled");
        await this.DiscardAsync(offered.HeldMessage!).ConfigureAwait(false);
    }

    /// <summary>Tells the agent to forget the held turn. Best effort: the agent drops it by itself after its own limit.</summary>
    private async Task DiscardAsync(InboundMessage held)
    {
        var discard = VoiceHeldTurn.Mark(held, HeldTurnRequest.FromProperties(held.Properties)!.TurnId, HeldTurnAction.Discard);
        try
        {
            await this.context.Agent.OnTranscription(discard).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // best effort; the agent's own hold limit drops the held turn anyway
        catch (Exception ex)
#pragma warning restore CA1031
        {
            this.LogDiscardFailed(ex.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-dialog: candidate turn {TurnId} not confirmed in time; its held thinking is discarded")]
    private partial void LogNotConfirmed(string turnId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: discarding a held turn failed ({ErrorType}); the agent drops it after its own limit")]
    private partial void LogDiscardFailed(string errorType);
}
```

Apply to `src/Cortex.Contained.Channels.Discord/Dialog/PipecatVoiceEngine.cs`:

```diff
--- a/src/Cortex.Contained.Channels.Discord/Dialog/PipecatVoiceEngine.cs
+++ b/src/Cortex.Contained.Channels.Discord/Dialog/PipecatVoiceEngine.cs
@@ -10,8 +10,11 @@ namespace Cortex.Contained.Channels.Discord.Dialog;
 /// agent's streamed reply as <c>agent_text</c>, sends proactive speech as <c>speak</c> and plays the
 /// audio it gets back. On <c>interrupted</c> it aborts the generation (unless a tool is executing,
 /// whose generation runs on and is discarded, <see cref="DialogTurnState"/>) and records what the
-/// user heard; <c>turn_finished</c> ends the turn. When the sidecar is unreachable it says so through
-/// the handler's own TTS, restarts the sidecar and retries with backoff (<see cref="DialogOutage"/>).
+/// user heard; <c>turn_finished</c> ends the turn. A preemptive <c>user_turn</c> is offered to the agent held
+/// and released, replaced or discarded by <c>turn_confirmed</c> / <c>turn_resumed</c> (<see cref="DialogPreemption"/>);
+/// <c>turn_resumed</c> for a dispatched turn (the user went on before hearing anything) ends it like an
+/// interruption. When the sidecar is unreachable it says so through the handler's own TTS, restarts the
+/// sidecar and retries with backoff (<see cref="DialogOutage"/>).
 /// </summary>
 internal sealed partial class PipecatVoiceEngine : IVoiceEngine, IDialogHandler
 {
@@ -25,6 +28,7 @@ internal sealed partial class PipecatVoiceEngine : IVoiceEngine, IDialogHandler
     private readonly DialogTurnState turns;
     private readonly TurnAudioBuffer audio = new();
     private readonly DialogUserTurns userTurns;
+    private readonly DialogPreemption preemption;
     private readonly string conversationId;
     private CancellationTokenSource? sessionCts;
     private Task? runTask;
@@ -39,6 +43,7 @@ internal sealed partial class PipecatVoiceEngine : IVoiceEngine, IDialogHandler
         this.telemetry = new VoiceTurnTelemetry(context.Logger, context.Time);
         this.turns = new DialogTurnState();
         this.userTurns = new DialogUserTurns(context, this.audio);
+        this.preemption = new DialogPreemption(context, this.userTurns, this.telemetry);
         this.conversationId = DiscordVoiceHandler.VoiceConversationId(context.Config.TenantId);
     }
 
@@ -66,6 +71,7 @@ internal sealed partial class PipecatVoiceEngine : IVoiceEngine, IDialogHandler
         }
 
         cts.Dispose();
+        await this.preemption.DropAsync().ConfigureAwait(false);
         this.telemetry.Complete(interrupted: false);
         this.turns.Clear();
     }
@@ -127,7 +133,10 @@ internal sealed partial class PipecatVoiceEngine : IVoiceEngine, IDialogHandler
 
     public Task OnMessageAsync(DialogMessage message) => message switch
     {
+        UserTurnMessage { Preemptive: true } candidate => this.preemption.OfferAsync(candidate, this.turns.WaitDiscardEndAsync().IsCompleted),
         UserTurnMessage turn => this.OnUserTurnAsync(turn),
+        TurnConfirmedMessage confirmed => this.OnConfirmedAsync(confirmed),
+        TurnResumedMessage resumed => this.OnResumedAsync(resumed),
         InterruptedMessage interrupted => this.OnInterruptedAsync(interrupted),
         TurnFinishedMessage finished => this.OnTurnFinished(finished),
         _ => Task.CompletedTask,
@@ -240,28 +249,53 @@ internal sealed partial class PipecatVoiceEngine : IVoiceEngine, IDialogHandler
             await this.EndTurnAsync(lost, playedText: string.Empty).ConfigureAwait(false);
         }
 
+        await this.preemption.DropAsync().ConfigureAwait(false);
+
         return connectedAt is { } at && this.context.Time.GetUtcNow() - at >= DialogOutage.StableAfter;
     }
 
-    private async Task OnUserTurnAsync(UserTurnMessage turn)
+    private Task OnUserTurnAsync(UserTurnMessage turn)
     {
         this.telemetry.Begin(turn);
+        return this.StartTurnAsync(new DecidedTurn(turn, this.userTurns.Cut(turn)));
+    }
+
+    private async Task OnConfirmedAsync(TurnConfirmedMessage confirmed)
+    {
+        if (await this.preemption.ConfirmAsync(confirmed).ConfigureAwait(false) is { } decided)
+        {
+            await this.StartTurnAsync(decided).ConfigureAwait(false);
+        }
+    }
+
+    /// <summary>The user went on: a waiting candidate is withdrawn; a dispatched turn (nothing of it heard yet) ends like an interruption.</summary>
+    private async Task OnResumedAsync(TurnResumedMessage resumed)
+    {
+        if (!await this.preemption.ResumeAsync(resumed.TurnId).ConfigureAwait(false))
+        {
+            await this.EndTurnAsync(resumed.TurnId, playedText: string.Empty).ConfigureAwait(false);
+        }
+    }
+
+    private async Task StartTurnAsync(DecidedTurn decided)
+    {
+        var turn = decided.Turn;
         this.turns.Begin(turn.TurnId);
-        var pcm = this.userTurns.Cut(turn);
         var discarded = this.turns.WaitDiscardEndAsync();
         if (!discarded.IsCompleted && this.sessionCts is { } cts)
         {
             // Off the receive loop: it must keep handling the sidecar's messages and audio meanwhile.
-            _ = this.HandleAfterDiscardAsync(turn, pcm, discarded, cts.Token);
+            _ = this.HandleAfterDiscardAsync(decided, discarded, cts.Token);
             return;
         }
 
-        await this.HandleUserTurnAsync(turn, pcm).ConfigureAwait(false);
+        await this.HandleUserTurnAsync(decided).ConfigureAwait(false);
     }
 
     /// <summary>Holds a turn back until the generation the user interrupted during a tool round is over, so the agent runs it as its own turn.</summary>
-    private async Task HandleAfterDiscardAsync(UserTurnMessage turn, byte[] pcm, Task discarded, CancellationToken ct)
+    private async Task HandleAfterDiscardAsync(DecidedTurn decided, Task discarded, CancellationToken ct)
     {
+        var turn = decided.Turn;
         try
         {
             try
@@ -278,7 +312,7 @@ internal sealed partial class PipecatVoiceEngine : IVoiceEngine, IDialogHandler
 
             if (this.turns.CurrentTurnId == turn.TurnId)
             {
-                await this.HandleUserTurnAsync(turn, pcm).ConfigureAwait(false);
+                await this.HandleUserTurnAsync(decided).ConfigureAwait(false);
             }
         }
         catch (OperationCanceledException) when (ct.IsCancellationRequested)
@@ -287,9 +321,12 @@ internal sealed partial class PipecatVoiceEngine : IVoiceEngine, IDialogHandler
         }
     }
 
-    private async Task HandleUserTurnAsync(UserTurnMessage turn, byte[] pcm)
+    private async Task HandleUserTurnAsync(DecidedTurn decided)
     {
-        var outcome = await this.userTurns.HandleAsync(turn, pcm, this.turns.ResumeOutput).ConfigureAwait(false);
+        var turn = decided.Turn;
+        var outcome = await this.userTurns.HandleAsync(
+            turn, decided.Pcm, new TurnDispatch(this.turns.ResumeOutput, decided.Held, decided.Gate)).ConfigureAwait(false);
+        await this.preemption.SettleAsync(decided, outcome).ConfigureAwait(false);
         if (outcome == UserTurnOutcome.Dispatched)
         {
             this.telemetry.Dispatched();
```

- [ ] **Step 4: Run the tests to see them pass**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests` then `dotnet test tests\Cortex.Contained.Bridge.Tests`
Expected: `Passed: 484`; `Passed: 2205`.

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Channels.Discord/Dialog/DialogPreemption.cs src/Cortex.Contained.Channels.Discord/Dialog/PipecatVoiceEngine.cs tests/Cortex.Contained.Channels.Discord.Tests/Dialog/PipecatVoiceEngineTests.cs
git commit -m "feat(voice): hold candidate turns in the agent; release, replace or discard them on turn_confirmed / turn_resumed" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 13: voice-turn-report — preemption share and gain

**Files:**
- Modify: `scripts/voice-turn-report.py`
- Test: `tests/voice_report/test_voice_turn_report.py`

- [ ] **Step 1: Write the failing test**

Apply to `tests/voice_report/test_voice_turn_report.py`:

```diff
--- a/tests/voice_report/test_voice_turn_report.py
+++ b/tests/voice_report/test_voice_turn_report.py
@@ -137,3 +137,22 @@ def test_p2_voice_turn_lines_add_stage_timings_cues_false_interruptions_and_reje
     assert pipecat["smartTurnMs"]["median"] == 30 and pipecat["dispatchMs"]["median"] == 860
     assert pipecat["toolTurnCuePct"] == 100.0
     assert (pipecat["falseInterruptions"], pipecat["falseInterruptionsPer50Turns"]) == (1, 50.0)
+
+
+def p3_turn(turn, preemptive, eos, confirm, audio, outcome="dispatched"):
+    return (f"2026-12-29 10:00:0{turn}.000 +01:00 {CHANNEL} [voice-turn] turn=p{turn} engine=pipecat eosToTurnMs={eos} "
+            f"vadStopMs=200 smartTurnMs=30 pTurn=0.95 sttMs=250 dispatchMs={eos + 60} agentFirstTextMs=1500 "
+            f"firstAudioMs={audio} toolRound=false cue=false interrupted=false falseInterrupt=0 outcome={outcome} "
+            f"preemptive={preemptive} confirmMs={confirm}")
+
+
+def test_p3_lines_report_the_preemption_share_and_its_gain():
+    lines = [p3_turn(1, "released", 350, 950, 1700), p3_turn(2, "released", 400, 1100, 1900),
+             p3_turn(3, "none", 900, -1, 2600), p3_turn(4, "cancelled", 380, -1, -1, outcome="resumed"),
+             p3_turn(5, "deferred", 360, 900, 2500), P2_TURN]
+    pipecat = report.summarize_pipecat(report.pipecat_turns(report.read_events(lines, report.parse_bridge_line)))
+    assert pipecat["preemption"] == {
+        "offered": 4, "released": 2, "cancelled": 1, "deferred": 1, "releasedPct": 50.0,
+        "releasedLeadMs": {"n": 2, "median": 600, "p90": 700},
+        "releasedEndOfSpeechToFirstAudioMs": {"n": 2, "median": 1700, "p90": 1900},
+        "ordinaryEndOfSpeechToFirstAudioMs": {"n": 2, "median": 1700, "p90": 2600}}
```

- [ ] **Step 2: Run it to see it fail**

Run: `python -m pytest -q tests\voice_report`
Expected: FAIL — `KeyError: 'preemption'`.

- [ ] **Step 3: Implement**

Apply to `scripts/voice-turn-report.py` (the regex reads the new trailing fields when present, so P0/P2 lines still parse; P0/P2 lines count as ordinary turns):

```diff
--- a/scripts/voice-turn-report.py
+++ b/scripts/voice-turn-report.py
@@ -37,7 +37,8 @@ BRIDGE_PATTERNS = (
                               r"sttMs=(?P<stt>-?\d+) dispatchMs=(?P<dispatch>-?\d+) agentFirstTextMs=(?P<text>-?\d+) "
                               r"firstAudioMs=(?P<audio>-?\d+) toolRound=(?P<tool>true|false) "
                               r"(?:cue=(?P<cue>true|false) )?interrupted=(?P<interrupted>true|false)"
-                              r"(?: falseInterrupt=(?P<false>\d+) outcome=(?P<outcome>\w+))?")),
+                              r"(?: falseInterrupt=(?P<false>\d+) outcome=(?P<outcome>\w+))?"
+                              r"(?: preemptive=(?P<preemptive>\w+) confirmMs=(?P<confirm>-?\d+))?")),
 )
 AGENT_PATTERNS = (
     ("enqueued", re.compile(r"Message enqueued for discord-voice\S*: correlationId=(?P<corr>\w+)")),
@@ -247,6 +248,26 @@ def _count(turns, field, value):
     return sum(1 for turn in turns if turn.get(field) == value)
 
 
+def summarize_preemption(voice_turns):
+    """P3 gated preemption: turns offered to the agent before they were decided, and what that won.
+    `releasedLeadMs` is how much earlier a released turn reached the agent than its confirmation; the
+    end of speech -> first audio of released turns is set against that of ordinary dispatched turns."""
+    released = [turn for turn in voice_turns if turn.get("preemptive") == "released"]
+    ordinary = [turn for turn in voice_turns if turn.get("preemptive") in (None, "none")
+                and turn.get("outcome", "dispatched") == "dispatched"]
+    offered = [turn for turn in voice_turns if turn.get("preemptive") not in (None, "none")]
+    return {
+        "offered": len(offered),
+        "released": len(released),
+        "cancelled": _count(voice_turns, "preemptive", "cancelled"),
+        "deferred": _count(voice_turns, "preemptive", "deferred"),
+        "releasedPct": _share(len(released), len(released) + len(ordinary)),
+        "releasedLeadMs": _ms(int(turn["confirm"]) - int(turn["eos"]) for turn in released),
+        "releasedEndOfSpeechToFirstAudioMs": _ms(turn["audio"] for turn in released),
+        "ordinaryEndOfSpeechToFirstAudioMs": _ms(turn["audio"] for turn in ordinary),
+    }
+
+
 def summarize_pipecat(voice_turns):
     """Spec section 2 and 7 metrics of the Pipecat engine, from its own per-turn timing lines.
     P0 lines lack the vad/smart turn/cue/false interruption/outcome fields; they count as dispatched."""
@@ -269,6 +290,7 @@ def summarize_pipecat(voice_turns):
         "interruptedPct": _share(_count(dispatched, "interrupted", "true"), len(dispatched)),
         "falseInterruptions": false_interrupts,
         "falseInterruptionsPer50Turns": round(50 * false_interrupts / len(dispatched), 2) if dispatched else None,
+        "preemption": summarize_preemption(voice_turns),
     }
 
 
```

- [ ] **Step 4: Run the tests and the source-quality check**

Run: `python -m pytest -q tests\voice_report` then `python scripts\source_quality.py check`
Expected: `13 passed`; `0 errors`.

- [ ] **Step 5: Commit**

```powershell
git add scripts/voice-turn-report.py tests/voice_report/test_voice_turn_report.py
git commit -m "feat(voice): voice-turn-report shows the preemption share and the first-audio gain" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 14: pin the P3 sidecar image

**Files:**
- Modify: `docker-compose.yml` (service `dialog`, `image:` line)

- [ ] **Step 1: Resolve the release digest and pin it**

```powershell
docker pull "ghcr.io/yury-opolev/cortex-dialog:0.1.$N"
$image = docker inspect --format '{{index .RepoDigests 0}}' "ghcr.io/yury-opolev/cortex-dialog:0.1.$N"
(Get-Content docker-compose.yml -Raw) -replace 'ghcr\.io/yury-opolev/cortex-dialog@sha256:[0-9a-f]{64}', $image | Set-Content -NoNewline docker-compose.yml
git --no-pager diff docker-compose.yml
```

Expected: exactly the `image:` line of `dialog` changes to the new `@sha256:` digest (`$N` from Task 6).

- [ ] **Step 2: Run the deployment tests**

Run: `python -m pytest -q tests\deployment`
Expected: `10 passed`.

- [ ] **Step 3: Commit**

```powershell
git add docker-compose.yml
git commit -m "chore(dialog): pin cortex-dialog 0.1.$N (P3)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 15: documentation

**Files:**
- Modify: `docs/voice-dialog-engine.md`, `CLAUDE.md`

- [ ] **Step 1: Update `docs/voice-dialog-engine.md`**

Replace the line "P0 built the engine behind a switch; P2 made it complete (…)." with "P0 built the engine behind a switch; P2 made it complete (speaker verification, the enrollment wizard and recorder, proactive speech, backchannel-aware interruptions, cues, clause-first replies, sidecar recovery); P3 adds gated preemption (the agent starts thinking before the owner's turn is decided, with no tool and no trace until it is)."

In `## How a turn flows`, replace the three lines

```
        → barge-in monitor → Smart Turn v3 → user_turn {…, speechStartMs, speechEndMs}
        ──► Bridge (DialogUserTurns): the turn's audio (+300 ms each side) →
```

with

```
        → barge-in monitor → Smart Turn v3 → user_turn {…, speechStartMs, speechEndMs}
          (transcribed before Smart Turn decides: user_turn {preemptive: true} first, then
           turn_confirmed {turnId, text} or turn_resumed {turnId} — see Gated preemption)
        ──► Bridge (DialogUserTurns): the turn's audio (+300 ms each side) →
```

In the protocol table, replace the row ``| dialog → Bridge | `turn_confirmed` / `turn_resumed` | P3 |`` with:

```markdown
| dialog → Bridge | `turn_confirmed {turnId, text, eosToConfirmMs}` / `turn_resumed {turnId}` | gated preemption: release (same words) or discard + ordinary turn (other words); discard; a dispatched turn the user went on with ends like an interruption with nothing heard |
```

and change the `user_turn` row's last cell to "wizard / recorder / speaker gate, then dispatched; `preemptive: true`: speaker gate, then held in the agent".

Add after the paragraph that ends "…the warm-up also starts cortex-dialog if it is not running." a new section:

```markdown
## Gated preemption (P3)

Smart Turn holds a complete verdict for 0.6–0.9 s of silence and an incomplete one until the 2.5 s
cap, while the turn is usually transcribed about 0.3 s after the end of speech. As soon as the
latest segment's transcript is final and the turn is still undecided, the sidecar sends the turn
once as `user_turn {preemptive: true}` (a candidate; only while no agent turn is active and nothing
plays). The Bridge (`DialogPreemption`) checks the speaker and sends it to the agent **held**
(`InboundMessage` properties `voiceHeld` = turn id, `voiceHeldAction` = `Hold`; the dispatcher maps
them to `HubInboundMessage.Held`). The agent (`HeldTurnPrefetcher`) does not queue a held message:
it starts only the turn's first LLM call, on a copy of the conversation plus the held text, and
buffers the stream — no tool runs, nothing is written (history, `messages.db`, event log, reply
outcome, memory extraction, working memory) and nothing is streamed to the Bridge. It skips the hold
when the conversation is busy (a turn running or queued), due for idle compaction, or has no session.

- `turn_confirmed` with the same words (case, punctuation and spacing aside) → the Bridge sends the
  turn as an ordinary message marked `Release`, reusing the speaker check; the agent queues it, and
  when its turn's first LLM call comes and the conversation is exactly the copy, that call is the
  buffered one (otherwise it calls afresh and drops the buffer).
- `turn_confirmed` with other words → `Discard` (the agent cancels the buffered call), then the final
  text as an ordinary turn.
- `turn_resumed` (the user went on) → `Discard`; the next candidate or turn carries the whole turn.
  `turn_resumed` for a turn already dispatched (the user went on within 1.5 s, before hearing
  anything) ends it like an interruption with nothing heard; the merged next turn repeats its words.
- 5 s without a confirmation → `Discard` (the agent drops a held call after 5 s by itself, and a
  released one not taken within 30 s); a late confirmation is then dispatched as an ordinary turn.
- While a discarded generation is still finishing (the discard latch) or the speaker check failed,
  the candidate is not held and waits for its confirmation.

Switches: `DIALOG_PREEMPTION=false` (sidecar) stops candidates; `DIALOG_MERGE_WINDOW_SECS` (1.5; 0 off).
```

In `## Telemetry`, replace the Bridge bullet's `outcome=dispatched|rejected|enrollment|empty` with `outcome=dispatched|rejected|enrollment|empty|resumed preemptive=none|held|released|cancelled|deferred confirmMs=…` and append to that bullet: "A preemptive turn's `eosToTurnMs` is when it was offered and `confirmMs` when it was confirmed (the sidecar's clock); `released` = confirmed with the same words, the agent kept its thinking; `cancelled` = the held thinking was discarded; `deferred` = offered but not held." Replace the sidecar bullet with "Sidecar: `[dialog-turn] turn=… audioMs=… sttMs=… eosToTurnMs=… firstAudioMs=… interrupted=… playedChars=… cue=… falseInterrupts=… preemptive=… eosToConfirmMs=…` and `[dialog-candidate] turn=… outcome=resumed eosToCandidateMs=…` (`docker logs cortex-dialog`)." Add a bullet: "Agent: `[held-turn] <conversation> turn=… held | hold skipped | released | taken by its turn | dropped: <reason>`." Append to the report bullet: "and `preemption` (offered, released, cancelled, deferred, released share, how much earlier a released turn reached the agent, end of speech → first audio of released vs ordinary turns)."

In `## Offline harness and gates`, add `--think-ms 1500` to the harness command, and append:

```markdown
`--think-ms` makes the fake agent think that long before its first word, from the moment it gets
the turn — the candidate for a preemptive one, which it answers only after `turn_confirmed`. The
report adds end of speech → candidate and → confirmation and `preemption` (candidates, confirmed,
resumed, reopened, unresolved); the P3 gate also needs every candidate confirmed or resumed. Run it
once more against a sidecar with `DIALOG_PREEMPTION=false` for the reference. Results:
`docs/superpowers/results/2026-12-21-voice-p3-offline-gate.md` (P3).
```

Replace the section `## Not yet (P3, P4)` with:

```markdown
## Not yet (P4)

Removing the legacy turn logic and the engine switch after two stable weeks is P4.
```

- [ ] **Step 2: Update `CLAUDE.md`**

Replace the Voice dialog engine reference line with:

```markdown
- [Voice dialog engine](docs/voice-dialog-engine.md) — the Pipecat `cortex-dialog` sidecar behind `Discord:Voice:Engine=pipecat`: protocol, speaker gate/wizard/recorder on Pipecat turns, backchannel-aware interruptions, proactive `speak`, cues, sidecar recovery, gated preemption (held turns: `HubInboundMessage.Held`, `HeldTurnPrefetcher` — no tool, no trace until confirmed), `[voice-turn]` telemetry, offline harness and gates
```

- [ ] **Step 3: Commit**

```powershell
git add docs/voice-dialog-engine.md CLAUDE.md
git commit -m "docs(voice): gated preemption (P3)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 16 (operational): full test run, offline gate on all clips, results

No deploy or install.

- [ ] **Step 1: Full test run**

```powershell
dotnet test cortex-contained.sln
python -m pytest -q tests\voice_report tests\deployment
.\scripts\Test-CodeQuality.ps1
```

Expected: everything passes (the live-LLM eval projects need credentials; without them run `dotnet test` per `tests/*.Tests` project, as `Self-Update.ps1` does).

- [ ] **Step 2: Run the P3 sidecar, and a reference with preemption off, next to the voice sidecars**

```powershell
$image = (Select-String -Path docker-compose.yml -Pattern 'ghcr\.io/yury-opolev/cortex-dialog@sha256:[0-9a-f]{64}').Matches[0].Value
docker compose -f "$env:LOCALAPPDATA\Cortex\docker-compose.yml" --profile voice --profile tts up -d stt uni-voices
docker run -d --rm --name cortex-dialog-p3 --network cortex-contained_cortex-internal --network-alias dialog-p3 `
  -e DIALOG_STT_URL=http://stt:8000 -e DIALOG_TTS_URL=http://uni-voices:8000 $image
docker run -d --rm --name cortex-dialog-p3-off --network cortex-contained_cortex-internal --network-alias dialog-p3-off `
  -e DIALOG_STT_URL=http://stt:8000 -e DIALOG_TTS_URL=http://uni-voices:8000 -e DIALOG_PREEMPTION=false $image
Start-Sleep 15
docker logs cortex-dialog-p3 2>&1 | Select-String "Application startup complete"
docker logs cortex-dialog-p3-off 2>&1 | Select-String "Application startup complete"
```

Expected: both lines found.

- [ ] **Step 3: Offline gate — two runs with preemption, one reference run without**

```powershell
New-Item -ItemType Directory -Force artifacts\voice | Out-Null
$runs = @(@{ Url = "ws://dialog-p3:8000/v1/session"; Out = "dialog-harness-p3-1.json" },
          @{ Url = "ws://dialog-p3:8000/v1/session"; Out = "dialog-harness-p3-2.json" },
          @{ Url = "ws://dialog-p3-off:8000/v1/session"; Out = "dialog-harness-p3-off.json" })
foreach ($run in $runs) {
  docker run --rm --network cortex-contained_cortex-internal -v "$env:LOCALAPPDATA\Cortex:/data:ro" -v "${PWD}\artifacts\voice:/out" $image `
    python -m harness --url $run.Url `
    --manifest /data/stt-eval-corpus/manifest.json --voice-samples /data/voice-samples `
    --legacy-report /out/legacy.json --barge-in --tts-url http://uni-voices:8000 --think-ms 1500 --out "/out/$($run.Out)"
}
```

(`artifacts\voice\legacy.json` is the P0 baseline; rebuild it with `python scripts/voice-turn-report.py --from 2026-12-08 --to 2026-12-20 --json | Out-File -Encoding utf8 artifacts\voice\legacy.json` if missing.)

Expected for both P3 runs: `"gatePassed": true`; `lostTurns`, `falseTurns` and `preemption.unresolved` empty (every candidate confirmed or resumed); `preemption.candidates` ≥ 50 (almost every speech clip; P2's turns were decided ~950 ms after the end of speech, a candidate comes ~300–500 ms after it); `endOfSpeechToCandidateMs` median ≈ 300–500 ms and `endOfSpeechToConfirmedMs` median ≈ 900–1000 ms (P2's end of speech → `user_turn`); `endOfSpeechToFirstAudioMs` median at least 300 ms below the reference run's (which has no candidates: `preemption.candidates` = 0, first audio ≈ decision + 1500 ms + TTS); `bargeIn.missedInterruptions` empty and `bargeIn.falseInterruptions` at most the known "Uh-huh." flake. The P3 unit tests (Task 9 `HeldTurnTests`, Task 8 `HeldTurnPrefetcherTests`) are the gate's proof that no tool runs on an unconfirmed turn.

If a speech clip is lost or split, or a candidate is unresolved, read `docker logs cortex-dialog-p3` (`[dialog-turn]`, `[dialog-candidate]`) and the clip's stderr line (`candidates=… confirmed=… resumed=…`) and report it; do not change the rules to pass.

- [ ] **Step 4: Record and commit the results**

```powershell
docker stop cortex-dialog-p3 cortex-dialog-p3-off
Copy-Item artifacts\voice\dialog-harness-p3-2.json docs\superpowers\results\2026-12-21-voice-p3-offline-gate.json
```

Write `docs/superpowers/results/2026-12-21-voice-p3-offline-gate.md` in the style of the P2 results: sidecar image and digest; the test-run table; per group (en, ru, non-speech, voice samples, all) EOS → candidate, EOS → confirmation, EOS → first audio median/p90 for both P3 runs and the reference run; preemption counts (candidates, confirmed, resumed, reopened, unresolved); lost/false turns; barge-in table; anything open. Counts and timings only. Then:

```powershell
git add docs/superpowers/results/2026-12-21-voice-p3-offline-gate.md docs/superpowers/results/2026-12-21-voice-p3-offline-gate.json
git commit -m "docs(voice): P3 offline gate results" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

## Self-review

- **Requirement coverage:** (1) sidecar candidate once per candidate, `turn_confirmed` with final text, `turn_resumed` then merged next turn, non-preemptive path unchanged, merge window fixing the split-turn follow-up, `DIALOG_PREEMPTION` — Tasks 1–5; (2) Bridge: speaker check then held dispatch with a turn token, release / replace / discard, 5 s timeout, small testable classes (`VoiceHeldTurn`, `DialogPreemption`, `TurnDispatch`), quality allowances respected (no line added to `DiscordChannel`/`DiscordVoiceHandler`/`HubClient`) — Tasks 7, 10–12 (buffering moved to the agent: deviation 1); (3) Agent: no tool ever on an unconfirmed turn, nothing persisted, no reply outcome, no extraction/working-memory trigger, no trace on discard, persisted exactly as a normal turn on release, session loop never blocked, pending drain/merge unchanged, timeouts — Tasks 8–9 (deviations 1–3); (4) telemetry and the report — Tasks 2, 3, 11, 13; (5) offline gate incl. candidate resolution and the gain against a preemption-off reference — Tasks 5, 16; (6) docs — Tasks 6, 15.
- **Types and names:** Python `TurnTracker.offer(collected, language, verdict)` / `confirm(collected, candidate)` / `reopenable(turn_id)`; `Preemption(session, withdraw, *, enabled, merge_window_secs, clock)` with `offered`, `offer`, `take_candidate`, `merged(collected, keep)`, `confirmed(turn_id, collected)`, `reopen()`; `UserTurnEmitter(collector, session, barge_in, verdicts, preemption).attach(processor, stop_strategy)`; `BargeIn(policy, session, take_floor, reopen)`; `AgentBridge.withdraw(turn_id)`; `TurnConfirmed(turn_id, text, eos_to_confirm_ms)` ↔ C# `TurnConfirmedMessage(TurnId, Text, EosToConfirmMs)`; `HeldTurnRequest{TurnId, Action}` / `HeldTurnAction{Hold, Release, Discard}` / `TurnIdProperty="voiceHeld"`, `ActionProperty="voiceHeldAction"` used by `VoiceHeldTurn.Mark` and `HubMessageDispatcher`; `HeldTurnPrefetcher(llm, sessions, HeldTurnHooks(BuildRequest, Enqueue, MaxHistory), time, logger)` with `EnqueueAsync(held, message, ct)` / `StreamAsync(request, session, ct)` used by `AgentRuntime`; `DialogUserTurns.OfferAsync(turn, pcm) → HeldOffer(Gate, Held)`, `HandleAsync(turn, pcm, TurnDispatch(BeforeDispatch, Held, Gate))`; `DecidedTurn(Turn, Pcm, Held, Gate, HeldMessage)` shared by `DialogPreemption` and `PipecatVoiceEngine`; `VoiceTurnTelemetry.Preemption(state)` / `Confirmed(eosToConfirmMs)`; `UserTurnOutcome.Resumed` ↔ `outcome=resumed`.
- **No placeholders:** run-time values are only the release run number `$N` and the image digest `$image` (Tasks 6, 14, 16), obtained by the commands that use them.
