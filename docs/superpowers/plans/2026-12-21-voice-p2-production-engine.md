# Voice P2 Production Engine Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship phase P2 of `docs/superpowers/specs/2026-12-21-natural-voice-dialog-design.md`: the Pipecat engine becomes production-complete — speaker verification, the enrollment wizard and `/voice-record` on the Pipecat path, proactive speech through the sidecar (`speak`), backchannel-aware interruptions with pause/resume, a cached tool-round cue, clause-first TTS, a spoken "can't hear you" notice with sidecar restart and bounded reconnects, the P0 discard-latch fixes, dialog warm-up on join, a tuned silence cap, the full `[voice-turn]` telemetry and deploy coverage.

**Architecture:** In `cortex-dialog` (submodule `lib/cortex-dialog`) the pipeline becomes `transport in → VAD → STT → TranscriptCollector (counts input audio) → BargeInMonitor → UserTurnProcessor (no Pipecat interruptions) → AgentBridge (turn text, speak queue, cue, take_floor) → CortexTTSService (ClauseFirstAggregator) → PlaybackGate (paces audio ≤0.2 s ahead, pause/resume) → transport out → PlaybackTracker`. Small pure classes (`BargeInPolicy`, `TurnTracker`, `CueCache`) hold the rules; the processors share one `Session` (tracker, outbox, gate, floor). In the Bridge, `PipecatVoiceEngine` keeps the last 30 s of the owner's 16 kHz microphone (`TurnAudioBuffer`), hands each `user_turn` to `DialogUserTurns` (wizard → recorder → language → `DiscordVoiceGate` → dispatch; a turn not dispatched is `cancel`led in the sidecar), keeps the turn/latch state behind one lock (`DialogTurnState`), and on sidecar loss speaks a notice through the handler's own TTS, restarts the sidecar (`IDialogRecovery` = the Bridge's `DialogSidecarLifecycle`) and retries with backoff (`DialogOutage`). The enrollment wizard moves out of `DiscordVoiceHandler` into `VoiceEnrollmentWizard`, shared by both engines.

**Tech Stack:** Python 3.12 (pipecat-ai 1.19.0, FastAPI, aiohttp, pytest, websockets), Docker; .NET 10 / C# (xUnit, NSubstitute, `FakeTimeProvider`, `[LoggerMessage]`, System.Text.Json source generation), PowerShell 7, GitHub Actions + GHCR.

---

## Verified facts this plan relies on (checked 2026-12-21)

- **Everything in this plan was prototyped and run, then reverted.** Sidecar (in `python:3.12-slim` with the pinned requirements): 129 pytest tests pass, including the end-to-end tests on the real app (Silero VAD, Smart Turn v3, `FastAPIWebsocketTransport`) with fake STT/TTS: a 0.4 s backchannel over a 6 s reply pauses it, resumes it and the reply finishes (`falseInterrupts=1`, no `interrupted`, no second `user_turn`); a full utterance over the reply interrupts it (`interrupted`, played text "Sure.") and becomes the next turn. Clause-first TTS: with the reply streamed at 60 ms/word, first audio after the turn was **684 ms clause-first vs 1183 ms sentence-first**. `scripts/source_quality.py check`: 0 errors. C#: `Cortex.Contained.Channels.Discord.Tests` 467 pass, `Cortex.Contained.Bridge.Tests` 2202 pass, `Cortex.Contained.Agent.Host.Tests` 5255 pass, `tests/voice_report` 12 pass, `tests/deployment` 10 pass; code-quality ratchet: `DiscordVoiceHandler` class-lines **1452 → 1344**, `TenantEndpoints` **1180 → 1178**; no allowance grows.
- **Pipecat 1.19.0 (read from the wheel):** an `InterruptionFrame` resets every processor's queue of non-system frames, so a `TranscriptionFrame` pushed just before an interruption into `UserTurnProcessor` would be lost; `broadcast_interruption()` also goes upstream. Hence P2 interrupts **downstream only, from `AgentBridge`** (`push_frame(InterruptionFrame())`) and the start strategy runs with `enable_interruptions=False`. The output transport queues *all* audio it is given (`MediaSender._audio_queue`) and paces it itself, so a pause must hold audio **before** the transport (`PlaybackGate`). `TTSService` has no `text_aggregator` argument; it builds `self._text_aggregator = SimpleTextAggregator(...)` in `__init__` (replaced only in `setup()` when expressive conversation is on, which we do not enable), so `CortexTTSService` replaces it after `super().__init__`. `SimpleTextAggregator._check_sentence_with_lookahead` is documented for subclasses. Non-system downstream frames entering `TTSService` are queued behind its audio contexts, so the cue is injected into the gate, not through the TTS. `VADProcessor` pushes each audio frame before its VAD event; `STTService(audio_passthrough=True)` passes `InputAudioRawFrame` on, so the collector counts input audio exactly. `TurnMetricsData` carries `probability` and `e2e_processing_time_ms`. `TTSSpeakFrame(text, append_to_context=...)` is spoken as a turn of its own. `pipecat.tests.utils` has `run_test`, `SleepFrame`, `WaitUntilFrame(condition)`.
- **System.Text.Json source generation sets every `init` property that is missing from the JSON to `default`** (property initializers do not apply). The sidecar always sends every `user_turn` field (Python dataclass `to_dict`), so the new C# fields are always present; `DialogClientTests` checks the real wire shape.
- **The agent already ends a voice reply that spoke a pre-tool segment** with an empty final `OnResponseComplete` when the turn completes or the LLM errors (`AgentRuntime.SettleReplyAsync` → `TurnResponseDelivery.EndOpenVoiceReplyAsync`). Only an exception escaping `GenerateResponseAsync` (to the outer catch at `AgentRuntime.cs:880`) skipped it, and a Bridge↔agent hub drop can lose it (it is sent directly, not through the outbox). Errors reach a voice conversation as `OnError` → `DiscordChannel.SendMessageAsync` → proactive speech, never as `OnAgentDone`.
- **Deployment:** `Self-Update.ps1` pulls the pinned dialog image before the Bridge restarts (P0), but `DialogSidecarLifecycle.ReconcileAsync` only waited for readiness when the container already ran, so a deploy kept running the **old** sidecar image. P2 always runs `compose up -d dialog` (a no-op when up to date, a recreate when the pinned image changed).
- **Code-quality ratchet:** `DiscordVoiceHandler`, `DiscordChannel`, `TenantEndpoints`, `Program.cs <Main>` and `AgentRuntime.GenerateResponseAsync` sit at their allowances. The build runs the checker per project, and a value that *dropped* fails the build ("Stale baseline; run ratchet") until `dotnet run --project tools\Cortex.CodeQuality -- ratchet --root .` lowers it. `DiscordChannel` is not touched; `<Main>` and `GenerateResponseAsync` change one line each in place.
- Analyzer rules that bit the prototype: CA1873 (log an expensive argument → compute it into a local first), CA1001 (a class owning a `Timer`/`SemaphoreSlim` must be disposable), CA2012/CA1861 in tests (use hand fakes for `ValueTask` members, no inline constant arrays).

## Spec deviations and decisions (P2)

1. **Interruption rule** (spec §4.1/§4.4, `MinWordsInterruptionStrategy` no longer exists): speech that starts while the bot is audible **pauses** the reply in the `PlaybackGate`. It takes the floor (Bridge gets `interrupted`) when ≥ 2 words are transcribed or the speech lasts ≥ 0.7 s (VAD start counted 0.2 s earlier); otherwise, after 1.5 s or when that user turn ends, playback **resumes** where it paused and that user turn is not sent. A user turn the window dismissed that turns out to have ≥ 2 words still takes the floor when it ends (no lost turns). Speech while nothing plays takes the floor at once (P0 behaviour for a turn still being thought about).
2. **Played text stays sentence-granular**: a sentence's `TTSTextFrame` leaves the gate only behind its audio, so text that was paused and then dropped is never reported as played.
3. **Proactive speech** goes through `DiscordVoiceHandler.SendVoiceAsync` → `IVoiceEngine.TrySpeak` → `speak`, so the greeting, ring-drain, reminders, agent error notices and wizard prompts all use it with no change to `ProactiveVoiceCoordinator` or the ring/invite flow. The sidecar plays it when no user turn is open, no agent turn is active and nothing plays; interruptions apply. When the socket is down, the handler's own TTS pipeline speaks it (as in P0). The sidecar picks the voice by script (Cyrillic → Russian); `speak.language` is carried but not used.
4. **The cue** (spec §4.3): 1.5 s after `agent_tool_started`, if the turn has spoken nothing and nothing is being synthesized, one cue per turn ("One moment." / "Just a second." / "Let me check."; "Секунду." / "Одну минуту." / "Сейчас посмотрю.", rotated), synthesized once per process through uni-voices (prefetched at the first session) and played through the gate. Its text is never reported as played; `firstAudioMs` includes it and `cue=true` flags it.
5. **Clause-first TTS**: a response's first chunk ends at `, ; : — –` or a spaced hyphen followed by whitespace once it has ≥ 30 characters; every response (each tool round) starts clause-first again.
6. **The sidecar-down notice** is synthesized on demand by the Bridge's own TTS pipeline (`VoiceOutPipeline.TryEnqueue`, which has its own embedded fallback notice), not pre-synthesized.
7. **Discard latch** (P0 minor 1): `DialogTurnState` sets the latch and clears the turn atomically (fixes the interrupt/`OnAgentDone` race, minor 2); the agent now also ends an open voice reply when an exception escapes the turn (`TurnResponseDelivery` is `IAsyncDisposable`, skipped for aborted turns so a late completion cannot end the owner's next turn); a 60 s `DiscardLimit` bounds the latch when the completion is lost with a hub drop. Generation tagging was rejected: the streaming path (`IChannelWithStreaming.SendStreamingUpdateAsync`) carries no correlation id, and adding one touches every channel. Socket factory and socket disposal moved inside the catch-all (minor 3).
8. **Reconnect plan** (spec §6): first failure of an outage → spoken notice + sidecar restart; retries after 1, 2, 4, 8, 16, 30, 30, 30 s, restarting again on the fourth; then the session gives up (error log) until the owner joins again. A connection that stayed up 10 s ends the outage. Losing the socket mid-turn ends the turn like an interruption with nothing heard (abort, or discard in a tool round).
9. **Speaker verification** runs after the turn is decided (the STT is already done), serially before dispatch; the `[voice-turn]` `dispatchMs` shows its cost. The turn's audio is cut by stream position: `user_turn` carries `speechStartMs`/`speechEndMs` (ms since the connection opened); both sides count 20 ms frames from the connection start; the Bridge adds 300 ms on each side.
10. **The silence cap default becomes 2.5 s** (was 3 s), configurable as before with `DIALOG_SILENCE_CAP_SECS`; Task 20 re-runs the offline gate and falls back to 3.0 if any speech clip is split or lost.
11. **Telemetry line** (spec §7) keeps P0's `engine=pipecat eosToTurnMs=…` prefix (the report reads old lines too) and adds `vadStopMs smartTurnMs pTurn cue falseInterrupt outcome`; `smartTurnMs` is Smart Turn's inference time, not a time from the end of speech; `outcome` is `dispatched|rejected|enrollment|empty`. `preemptive=` is P3.
12. **The owner's language** (sticky `ChannelLanguageStore`) is updated from Pipecat turns too (it was legacy-only), so local notices, proactive DMs and the warm-up voice follow the conversation.

## File map

| File | Responsibility | Task |
|---|---|---|
| `lib/cortex-dialog/cortex_dialog/protocol.py`, `config.py`, `smart_turn.py` (+ tests) | new `user_turn`/`turn_finished`/`interrupted` fields; barge-in, cue, clause, lead settings; cap 2.5 s; last Smart Turn verdict | 1 |
| `cortex_dialog/session.py`, `turns.py`, `user_turns.py` (+ `tests/test_turns.py`, `test_user_turns.py`) | shared session/floor; tracker with cue, false interruptions, language; collector stream positions; emitter consults barge-in | 2 |
| `cortex_dialog/tts.py`, `cues.py` (+ `test_speech_adapters.py`, `test_cues.py`) | clause-first aggregator, whole-PCM synthesis; cue cache and frames | 3 |
| `cortex_dialog/playback_gate.py` (+ `test_playback_gate.py`) | paced, pausable reply audio | 4 |
| `cortex_dialog/barge_in.py` (+ `test_barge_in.py`) | backchannel policy, coordinator, monitor processor | 5 |
| `cortex_dialog/agent_bridge.py`, `playback.py` (+ `test_agent_bridge.py`) | `take_floor`, `speak` queue, cue timing; floor tracking | 6 |
| `harness/client.py`, `harness/barge_in.py`, `harness/__main__.py` (+ `test_harness.py`) | streamed replies, barge-in scenarios and report, CLI | 7 |
| `cortex_dialog/pipeline.py`, `app.py` (+ `test_end_to_end.py`) | wiring; process-wide cue cache; e2e incl. clause-first, backchannel, interruption | 8 |
| `lib/cortex-dialog/README.md`; parent gitlink | docs, PR, merge, release, pointer | 9 |
| `scripts/voice-turn-report.py`, `tests/voice_report/test_voice_turn_report.py` | P2 `[voice-turn]` fields, false-interruption rate | 10 |
| `src/Cortex.Contained.Channels.Discord/Dialog/DialogMessages.cs` (+ `DialogClientTests.cs`) | C# protocol fields | 11 |
| `Dialog/TurnAudioBuffer.cs`, `Dialog/DialogTurnState.cs`, `Dialog/DialogOutage.cs` (+ tests) | turn audio ring; turn/latch state; reconnect plan | 12 |
| `VoiceEnrollmentWizard.cs`, `IVoiceEngine.cs`, `Dialog/IDialogRecovery.cs`, `VoiceHandlerConfig.cs`, `DiscordChannelOptions.cs`, `VoiceWarmup.cs`, `DiscordVoiceHandler.cs`, `Dialog/PipecatVoiceEngine.cs` (interim `TrySpeak`) (+ tests) | wizard extraction, engine hooks, speak routing, dialog warm-up | 13 |
| `Dialog/DialogUserTurns.cs`, `Dialog/VoiceTurnTelemetry.cs` (+ tests) | wizard/recorder/verification/dispatch of a turn; full `[voice-turn]` | 14 |
| `Dialog/PipecatVoiceEngine.cs` (+ `PipecatVoiceEngineTests.cs`) | the P2 engine | 15 |
| `src/Cortex.Contained.Bridge/Speech/{DialogSidecarLifecycle,IDialogComposeRunner,DockerComposeCommandRunner}.cs`, `Tenants/TenantEndpoints.cs`, `Program.cs` (+ `DialogSidecarLifecycleTests.cs`) | `IDialogRecovery`, always compose up, restart; wiring | 16 |
| `src/Cortex.Contained.Agent.Host/Agent/{TurnResponseDelivery,AgentRuntime}.cs` (+ `TurnResponseDeliveryTests.cs`) | end an open voice reply when a turn throws | 17 |
| `docker-compose.yml`, `tests/deployment/test_build_options.py` | new digest | 18 |
| `docs/voice-dialog-engine.md`, `docs/self-update.md`, `CLAUDE.md` | docs | 19 |
| `docs/superpowers/results/2026-12-21-voice-p2-offline-gate.md` | operational gate | 20 |

Task order: 1 → … → 9 on one submodule branch `feat/p2-production-engine` (merged in Task 9); 10 and 11 are independent; 11 → 12 → 13 → 14 → 15; 16 after 13; 17 independent; 18 needs 9; 19 after 18; 20 last. Inside the sidecar, `pipeline.py` keeps the P0 wiring until Task 8, so Tasks 2–7 run only their own test files; Task 8 runs the whole suite.

**Running the sidecar tests** (as in P0), from `lib\cortex-dialog` in PowerShell:

```powershell
function Invoke-DialogTests { docker run --rm -v "${PWD}:/w" -w /w -v cortex-dialog-pip:/root/.cache/pip python:3.12-slim sh -c "pip install -q --root-user-action=ignore -r requirements-dev.txt && python $($args -join ' ')" }
```

**Running the C# tests:** `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "<filter>"` etc. If a build fails with `Stale baseline; run ratchet`, run `dotnet run --project tools\Cortex.CodeQuality -- ratchet --root .` (it only lowers allowances) and build again.

---

### Task 1 (cortex-dialog): protocol fields, settings, the last Smart Turn verdict

**Files:**
- Modify: `lib/cortex-dialog/cortex_dialog/protocol.py`, `cortex_dialog/config.py`, `cortex_dialog/smart_turn.py`
- Test: `lib/cortex-dialog/tests/test_protocol.py`, `tests/test_config.py`, `tests/test_smart_turn.py`

- [ ] **Step 1: Branch the submodule**

```powershell
git -C lib\cortex-dialog fetch origin
git -C lib\cortex-dialog checkout -b feat/p2-production-engine origin/main
```

Expected: `Switched to a new branch 'feat/p2-production-engine'`.

- [ ] **Step 2: Write the failing tests**

Apply to `tests/test_protocol.py`:

```diff
--- a/tests/test_protocol.py
+++ b/tests/test_protocol.py
@@ -10,7 +10,9 @@ def test_messages_serialize_with_the_type_first_and_camel_case_fields():
     text = message.to_json()
     assert text.startswith('{"type":"user_turn",')
     assert json.loads(text) == {"type": "user_turn", "turnId": "t1", "text": "hello", "language": "en",
-                                "preemptive": False, "audioMs": 1200, "eosToTurnMs": 350, "sttMs": 280}
+                                "preemptive": False, "audioMs": 1200, "eosToTurnMs": 350, "sttMs": 280,
+                                "vadStopMs": -1, "smartTurnMs": -1, "pTurn": -1.0, "speechStartMs": 0,
+                                "speechEndMs": 0}
 
 
 def test_parse_reads_camel_case_and_applies_defaults():
@@ -33,3 +35,9 @@ def test_every_message_round_trips():
         values = {item.name: f"{item.name}-value" for item in fields(cls)}
         message = cls(**values)
         assert protocol.parse(message.to_json()) == message
+
+
+def test_turn_end_messages_carry_the_cue_and_false_interruptions():
+    assert protocol.parse('{"type":"turn_finished","turnId":"t1"}') == protocol.TurnFinished("t1", False, 0)
+    assert json.loads(protocol.Interrupted("t1", "Hi.", True, 2).to_json()) == {
+        "type": "interrupted", "turnId": "t1", "playedText": "Hi.", "cue": True, "falseInterrupts": 2}
```

Apply to `tests/test_config.py`:

```diff
--- a/tests/test_config.py
+++ b/tests/test_config.py
@@ -5,7 +5,7 @@ from cortex_dialog.language import detect_language
 def test_defaults_point_at_the_compose_services():
     config = DialogConfig.from_env({})
     assert (config.stt_url, config.tts_url) == ("http://stt:8000", "http://uni-voices:8000")
-    assert (config.in_sample_rate, config.out_sample_rate, config.silence_cap_secs) == (16000, 48000, 3.0)
+    assert (config.in_sample_rate, config.out_sample_rate, config.silence_cap_secs) == (16000, 48000, 2.5)
     assert (config.turn_hold_secs, config.turn_unsure_hold_secs, config.turn_sure_probability) == (0.6, 0.9, 0.9)
 
 
```

Apply to `tests/test_smart_turn.py`:

```diff
--- a/tests/test_smart_turn.py
+++ b/tests/test_smart_turn.py
@@ -76,3 +76,11 @@ def test_the_silence_cap_is_back_for_the_next_turn_after_a_held_completion():
 def test_a_zero_hold_keeps_pipecats_immediate_completion():
     state, _ = pause(analyzer(0.95, hold_secs=0, unsure_hold_secs=0), 0)
     assert state == COMPLETE
+
+
+def test_the_last_verdict_keeps_the_probability_and_inference_time():
+    turn = analyzer(0.95)
+    assert turn.last_verdict is None
+    pause(turn, 0)
+    probability, inference_ms = turn.last_verdict
+    assert probability == 0.95 and inference_ms >= 0
```

- [ ] **Step 3: Run them to verify they fail**

```powershell
cd lib\cortex-dialog
Invoke-DialogTests -m pytest -q tests/test_protocol.py tests/test_config.py tests/test_smart_turn.py
```

Expected: 4 failed (`TypeError` on `TurnFinished("t1", False, 0)`, the extra JSON keys, `3.0 != 2.5`, `AttributeError: ... 'last_verdict'`).

- [ ] **Step 4: Implement**

`cortex_dialog/protocol.py`:

```diff
--- a/cortex_dialog/protocol.py
+++ b/cortex_dialog/protocol.py
@@ -59,6 +59,11 @@ class UserTurn(Message):
     audio_ms: int = 0
     eos_to_turn_ms: int = 0
     stt_ms: int = 0
+    vad_stop_ms: int = -1
+    smart_turn_ms: int = -1
+    p_turn: float = -1.0
+    speech_start_ms: int = 0
+    speech_end_ms: int = 0
 
 
 @dataclass(frozen=True)
@@ -112,6 +117,8 @@ class TurnFinished(Message):
     """The reply was fully played (or had nothing to play): the turn is over."""
     type: ClassVar[str] = "turn_finished"
     turn_id: str
+    cue: bool = False
+    false_interrupts: int = 0
 
 
 @dataclass(frozen=True)
@@ -119,6 +126,8 @@ class Interrupted(Message):
     type: ClassVar[str] = "interrupted"
     turn_id: str
     played_text: str = ""
+    cue: bool = False
+    false_interrupts: int = 0
 
 
 @dataclass(frozen=True)
```

`cortex_dialog/config.py`:

```diff
--- a/cortex_dialog/config.py
+++ b/cortex_dialog/config.py
@@ -14,12 +14,18 @@ class DialogConfig:
     vad_confidence: float = 0.7
     vad_start_secs: float = 0.2
     vad_stop_secs: float = 0.2
-    silence_cap_secs: float = 3.0
+    silence_cap_secs: float = 2.5
     turn_hold_secs: float = 0.6
     turn_unsure_hold_secs: float = 0.9
     turn_sure_probability: float = 0.9
     stt_timeout_secs: float = 10.0
     tts_timeout_secs: float = 30.0
+    barge_in_window_secs: float = 1.5
+    barge_in_min_words: int = 2
+    barge_in_min_speech_secs: float = 0.7
+    playback_lead_secs: float = 0.2
+    cue_after_secs: float = 1.5
+    clause_min_chars: int = 30
 
     @classmethod
     def from_env(cls, env=None):
```

`cortex_dialog/smart_turn.py`:

```diff
--- a/cortex_dialog/smart_turn.py
+++ b/cortex_dialog/smart_turn.py
@@ -29,11 +29,13 @@ class HoldingSmartTurnAnalyzer(LocalSmartTurnAnalyzerV3):
         self._holds = {"sure_probability": sure_probability, "hold_secs": hold_secs,
                        "unsure_hold_secs": unsure_hold_secs}
         self._cap_ms = self._stop_ms
+        self.last_verdict = None
 
     def _process_speech_segment(self, audio_buffer):
         state, result = super()._process_speech_segment(audio_buffer)
         if result is None:
             return state, result
+        self.last_verdict = (round(result.probability, 3), round(result.e2e_processing_time_ms))
         hold = hold_ms(result.probability, **self._holds)
         logger.debug(f"[dialog] smart turn probability={result.probability:.2f} holdMs={hold}")
         if hold is None or hold <= 0:
```

- [ ] **Step 5: Run the tests to verify they pass**

Run: `Invoke-DialogTests -m pytest -q tests/test_protocol.py tests/test_config.py tests/test_smart_turn.py`
Expected: all pass.

- [ ] **Step 6: Commit**

```powershell
git add cortex_dialog/protocol.py cortex_dialog/config.py cortex_dialog/smart_turn.py tests/test_protocol.py tests/test_config.py tests/test_smart_turn.py
git commit -m "Protocol fields for turn audio, stage timings, cue and false interruptions; 2.5 s silence cap" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 2 (cortex-dialog): session, turn tracker, collector positions, emitter

**Files:**
- Create: `lib/cortex-dialog/cortex_dialog/session.py`
- Replace: `cortex_dialog/turns.py`, `cortex_dialog/user_turns.py`
- Test (replace): `tests/test_turns.py`, `tests/test_user_turns.py`

- [ ] **Step 1: Write the failing tests**

Replace `tests/test_turns.py` with:

```python
import asyncio

from cortex_dialog.protocol import BotStartedSpeaking, BotStoppedSpeaking, Interrupted, TurnFinished, UserTurn
from cortex_dialog.turns import TurnTracker, report_finished
from cortex_dialog.user_turns import CollectedTurn


class Clock:
    def __init__(self):
        self.now = 100.0

    def __call__(self):
        return self.now


def tracker_with_turn(clock):
    tracker = TurnTracker(clock=clock, new_id=lambda: "t1")
    clock.now = 100.4
    collected = CollectedTurn("Log a set.", 900, 100.0, 250, speech_start_ms=4200, speech_end_ms=5100, vad_stop_ms=210)
    message = tracker.begin(collected, "en", verdict=(0.93, 41))
    return tracker, message


def test_begin_reports_the_turn_with_its_time_since_end_of_speech():
    _, message = tracker_with_turn(Clock())
    assert message == UserTurn("t1", "Log a set.", "en", False, 900, 400, 250, 210, 41, 0.93, 4200, 5100)


def test_only_the_active_turn_is_accepted():
    tracker, _ = tracker_with_turn(Clock())
    assert tracker.accepts("t1")
    assert not tracker.accepts("t0") and not tracker.accepts(None)


def test_a_reply_ends_when_the_agent_is_done_and_playback_stopped():
    clock = Clock()
    tracker, _ = tracker_with_turn(clock)
    tracker.agent_text()
    clock.now = 101.2
    assert tracker.bot_started() == BotStartedSpeaking("t1")
    tracker.on_played("Logged.")
    assert tracker.agent_done() is None
    message, record = tracker.bot_stopped()
    assert message == BotStoppedSpeaking("t1", "Logged.", False)
    assert record.log_line() == ("[dialog-turn] turn=t1 audioMs=900 sttMs=250 eosToTurnMs=400 "
                                 "firstAudioMs=1200 interrupted=false playedChars=7 cue=false falseInterrupts=0")
    assert tracker.active_turn_id is None


def test_a_reply_without_text_ends_at_agent_done():
    tracker, _ = tracker_with_turn(Clock())
    record = tracker.agent_done()
    assert record is not None and record.first_audio_ms == -1
    assert tracker.active_turn_id is None


def test_playback_stopping_between_tool_rounds_does_not_end_the_turn():
    tracker, _ = tracker_with_turn(Clock())
    tracker.agent_text()
    tracker.bot_started()
    _, record = tracker.bot_stopped()
    assert record is None and tracker.accepts("t1")


def test_interrupt_reports_what_was_played_and_ends_the_turn():
    tracker, _ = tracker_with_turn(Clock())
    tracker.on_played("First sentence.")
    tracker.on_played("Second one.")
    message, record = tracker.interrupt()
    assert message == Interrupted("t1", "First sentence. Second one.")
    assert record.interrupted and tracker.active_turn_id is None


def test_interrupt_without_an_active_turn_reports_nothing():
    tracker = TurnTracker()
    assert tracker.interrupt() == (None, None)
    assert tracker.bot_started() == BotStartedSpeaking(None)


def test_cancel_ends_only_the_matching_turn():
    tracker, _ = tracker_with_turn(Clock())
    assert tracker.cancel("t0") is None and tracker.accepts("t1")
    assert tracker.cancel("t1").interrupted and tracker.active_turn_id is None


def test_a_reply_whose_playback_stopped_before_agent_done_ends_at_agent_done():
    tracker, _ = tracker_with_turn(Clock())
    tracker.agent_text()
    tracker.bot_started()
    tracker.on_played("Let me check.")
    _, record = tracker.bot_stopped()
    assert record is None
    record = tracker.agent_done()
    assert record is not None and not record.interrupted and tracker.active_turn_id is None


def test_agent_done_waits_for_a_response_still_being_synthesized_and_played():
    tracker, _ = tracker_with_turn(Clock())
    tracker.agent_text()
    tracker.response_started()
    assert tracker.agent_done() is None
    record = tracker.response_played("t1")
    assert record is not None and tracker.active_turn_id is None


def test_a_reply_whose_speech_failed_ends_when_its_response_passes_without_audio():
    tracker, _ = tracker_with_turn(Clock())
    tracker.agent_text()
    tracker.response_started()
    assert tracker.response_played("t1") is None
    record = tracker.agent_done()
    assert record is not None and record.first_audio_ms == -1


def test_a_response_played_while_the_bot_still_speaks_ends_the_turn_at_the_stop():
    tracker, _ = tracker_with_turn(Clock())
    tracker.agent_text()
    tracker.response_started()
    tracker.bot_started()
    tracker.agent_done()
    assert tracker.response_played("t1") is None
    _, record = tracker.bot_stopped()
    assert record is not None


def test_a_later_response_keeps_the_turn_open_after_playback_stops_between_tool_rounds():
    tracker, _ = tracker_with_turn(Clock())
    tracker.agent_text()
    tracker.response_started()
    tracker.bot_started()
    assert tracker.response_played("t1") is None
    tracker.agent_text()
    tracker.response_started()
    tracker.bot_stopped()
    assert tracker.agent_done() is None and tracker.accepts("t1")
    tracker.bot_started()
    assert tracker.response_played("t1") is None
    assert tracker.bot_stopped()[1] is not None


def test_a_response_played_for_another_turn_is_ignored():
    tracker, _ = tracker_with_turn(Clock())
    tracker.response_started()
    tracker.agent_done()
    assert tracker.response_played("t0") is None and tracker.accepts("t1")


def test_a_turn_without_a_smart_turn_verdict_reports_minus_one():
    tracker = TurnTracker(clock=lambda: 1.0, new_id=lambda: "t2")
    message = tracker.begin(CollectedTurn("Hi.", 300, 1.0, 100), "en")
    assert (message.p_turn, message.smart_turn_ms, message.vad_stop_ms) == (-1.0, -1, -1)


class RecordingOutbox:
    def __init__(self):
        self.sent = []

    async def send(self, message):
        self.sent.append(message)


def test_a_cue_is_due_only_while_nothing_of_the_turn_was_spoken_or_is_being_synthesized():
    tracker, _ = tracker_with_turn(Clock())
    assert tracker.cue_due("t1") and not tracker.cue_due("t0")
    tracker.response_started()
    assert not tracker.cue_due("t1")
    tracker.response_played("t1")
    tracker.mark_cue()
    assert not tracker.cue_due("t1")


def test_the_cue_and_false_interruptions_are_reported_with_the_finished_turn():
    tracker, _ = tracker_with_turn(Clock())
    tracker.mark_cue()
    tracker.false_interrupt()
    record = tracker.agent_done()
    outbox = RecordingOutbox()
    asyncio.run(report_finished(outbox, record))
    assert outbox.sent == [TurnFinished("t1", True, 1)]
    assert record.log_line().endswith("cue=true falseInterrupts=1")


def test_an_interrupted_turn_reports_its_cue_and_false_interruptions():
    tracker, _ = tracker_with_turn(Clock())
    tracker.false_interrupt()
    message, _ = tracker.interrupt()
    assert message == Interrupted("t1", "", False, 1)


def test_the_turn_language_is_kept_for_its_cue():
    tracker, _ = tracker_with_turn(Clock())
    assert tracker.language == "en"
    tracker.begin(CollectedTurn("Запиши.", 300, 100.0, 100), "ru")
    assert tracker.language == "ru"
    tracker.interrupt()
    assert tracker.language == "en"
```

Replace `tests/test_user_turns.py` with:

```python
import asyncio

import pytest

from pipecat.frames.frames import (
    InputAudioRawFrame,
    TranscriptionFrame,
    VADUserStartedSpeakingFrame,
    VADUserStoppedSpeakingFrame,
)
from pipecat.tests.utils import run_test

from cortex_dialog.protocol import UserStartedSpeaking, UserStoppedSpeaking, UserTurn
from cortex_dialog.session import Session
from cortex_dialog.turns import TurnTracker
from cortex_dialog.user_turns import CollectedTurn, TranscriptCollector, UserTurnEmitter

SECOND = bytes(32000)


class RecordingOutbox:
    def __init__(self):
        self.sent = []

    async def send(self, message):
        self.sent.append(message)


def transcript(text, stt_ms):
    return TranscriptionFrame(text, "", "2026-12-21T00:00:00Z", result={"sttMs": stt_ms})


def mic(seconds):
    return InputAudioRawFrame(audio=SECOND * seconds, sample_rate=16000, num_channels=1)


def test_collector_joins_the_segments_of_a_turn_and_forwards_every_frame():
    collector = TranscriptCollector(clock=lambda: 12.5)
    frames = [mic(2), VADUserStartedSpeakingFrame(start_secs=0.2, timestamp=10.2), transcript("Log three sets", 300),
              VADUserStoppedSpeakingFrame(stop_secs=0.2, timestamp=11.4),
              VADUserStartedSpeakingFrame(start_secs=0.2, timestamp=11.7), transcript("of ten.", 200), mic(1),
              VADUserStoppedSpeakingFrame(stop_secs=0.2, timestamp=12.4)]
    down, _ = asyncio.run(run_test(collector, frames_to_send=frames))
    assert len(down) == 8
    turn = collector.take()
    assert (turn.text, turn.audio_ms, turn.stt_ms) == ("Log three sets of ten.", 1200 + 700, 200)
    assert turn.eos_at == pytest.approx(12.2)
    assert (turn.speech_start_ms, turn.speech_end_ms, turn.vad_stop_ms) == (1800, 2800, 300)
    assert collector.take() is None


class FakeCollector:
    def __init__(self, turn):
        self.turn = turn

    def take(self):
        return self.turn


class FakeBargeIn:
    def __init__(self, keep=True):
        self.keep = keep
        self.ended = []

    async def turn_ended(self, text):
        self.ended.append(text)
        return self.keep


class Verdicts:
    last_verdict = (0.97, 35)


class FakeTurnProcessor:
    def __init__(self):
        self.handlers = {}

    def add_event_handler(self, name, handler):
        self.handlers[name] = handler

    def fire(self, name):
        asyncio.run(self.handlers[name](self, None))


def attached(collector, session, barge_in):
    processor = FakeTurnProcessor()
    UserTurnEmitter(collector, session, barge_in, Verdicts()).attach(processor)
    return processor


def session_with(tracker):
    return Session(tracker, RecordingOutbox(), gate=None)


def test_emitter_reports_the_turn_with_its_language_and_timings():
    session = session_with(TurnTracker(clock=lambda: 12.6, new_id=lambda: "t1"))
    turn = CollectedTurn("Запиши подход.", 1500, 12.2, 300, 8000, 9500, 220)
    processor = attached(FakeCollector(turn), session, FakeBargeIn())
    processor.fire("on_user_turn_started")
    assert session.floor.user_turn
    processor.fire("on_user_turn_stopped")
    assert session.outbox.sent == [UserStartedSpeaking(), UserStoppedSpeaking(),
                                   UserTurn("t1", "Запиши подход.", "ru", False, 1500, 400, 300, 220, 35, 0.97, 8000, 9500)]
    assert session.tracker.accepts("t1") and not session.floor.user_turn


def test_emitter_sends_no_turn_without_a_transcript():
    session = session_with(TurnTracker())
    attached(FakeCollector(None), session, FakeBargeIn()).fire("on_user_turn_stopped")
    assert session.outbox.sent == [UserStoppedSpeaking()]


def test_emitter_drops_a_backchannel():
    session, barge_in = session_with(TurnTracker()), FakeBargeIn(keep=False)
    attached(FakeCollector(CollectedTurn("Yeah.", 300, 1.0, 100)), session, barge_in).fire("on_user_turn_stopped")
    assert session.outbox.sent == [UserStoppedSpeaking()] and barge_in.ended == ["Yeah."]
    assert session.tracker.active_turn_id is None
```

- [ ] **Step 2: Run them to verify they fail**

Run: `Invoke-DialogTests -m pytest -q tests/test_turns.py tests/test_user_turns.py`
Expected: collection errors — `ImportError: cannot import name 'Session' from 'cortex_dialog.session'` / `CollectedTurn.__init__() got an unexpected keyword argument 'speech_start_ms'`.

- [ ] **Step 3: Implement**

`cortex_dialog/session.py`:

```python
"""What the processors of one dialog session share: the turn tracker, the outbox to the Bridge,
the playback gate, and who holds the floor."""
from dataclasses import dataclass, field


@dataclass
class Floor:
    """`bot_speaking`: the output transport is playing (BotStarted..BotStopped). `user_turn`: a user
    turn is open (from its start until the turn processor ends it)."""
    bot_speaking: bool = False
    user_turn: bool = False


@dataclass
class Session:
    tracker: object
    outbox: object
    gate: object
    floor: Floor = field(default_factory=Floor)

    @property
    def audible(self):
        """Reply or proactive audio is playing or waiting in the gate (paused or not)."""
        return self.floor.bot_speaking or self.gate.holds_audio
```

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

from cortex_dialog.protocol import BotStartedSpeaking, BotStoppedSpeaking, Interrupted, TurnFinished, UserTurn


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

    def log_line(self):
        """Content-free per-turn timing line; every ...Ms is measured from the end of speech."""
        return (f"[dialog-turn] turn={self.turn_id} audioMs={self.audio_ms} sttMs={self.stt_ms} "
                f"eosToTurnMs={self.eos_to_turn_ms} firstAudioMs={self.first_audio_ms} "
                f"interrupted={str(self.interrupted).lower()} playedChars={self.played_chars} "
                f"cue={str(self.cue).lower()} falseInterrupts={self.false_interrupts}")


@dataclass
class _Turn:
    turn_id: str
    language: str
    audio_ms: int
    stt_ms: int
    eos_at: float
    eos_to_turn_ms: int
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
        eos_to_turn_ms = max(0, round((self._clock() - collected.eos_at) * 1000))
        self._turn = _Turn(self._new_id(), language, collected.audio_ms, collected.stt_ms, collected.eos_at,
                           eos_to_turn_ms)
        probability, smart_turn_ms = verdict if verdict is not None else (-1.0, -1)
        return UserTurn(self._turn.turn_id, collected.text, language, False, collected.audio_ms, eos_to_turn_ms,
                        collected.stt_ms, collected.vad_stop_ms, smart_turn_ms, probability,
                        collected.speech_start_ms, collected.speech_end_ms)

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
                          interrupted, len(turn.played_text()), turn.cue, turn.false_interrupts)


async def report_finished(outbox, record):
    """Logs a finished turn's record and, for a reply that completed, tells the Bridge."""
    if record is None:
        return
    logger.info(record.log_line())
    if not record.interrupted:
        await outbox.send(TurnFinished(record.turn_id, record.cue, record.false_interrupts))
```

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
from cortex_dialog.protocol import UserStartedSpeaking, UserStoppedSpeaking


@dataclass(frozen=True)
class CollectedTurn:
    text: str
    audio_ms: int
    eos_at: float
    stt_ms: int
    speech_start_ms: int = 0
    speech_end_ms: int = 0
    vad_stop_ms: int = -1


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

    def take(self):
        """The turn collected so far (and a reset), or None when nothing was transcribed."""
        text = " ".join(self._parts)
        turn = None
        if text:
            turn = CollectedTurn(text, self._audio_ms, self._eos_at or self._clock(), self._stt_ms,
                                 self._speech_start_ms or 0, self._speech_end_ms, self._vad_stop_ms)
        self._reset()
        return turn


class UserTurnEmitter:
    """Sends each decided user turn, unless barge-in handling dismissed it as a backchannel."""

    def __init__(self, collector, session, barge_in, verdicts):
        self._collector = collector
        self._session = session
        self._barge_in = barge_in
        self._verdicts = verdicts

    def attach(self, user_turn_processor):
        user_turn_processor.add_event_handler("on_user_turn_started", self._on_started)
        user_turn_processor.add_event_handler("on_user_turn_stopped", self._on_stopped)

    async def _on_started(self, processor, strategy):
        self._session.floor.user_turn = True
        await self._session.outbox.send(UserStartedSpeaking())

    async def _on_stopped(self, processor, strategy):
        self._session.floor.user_turn = False
        await self._session.outbox.send(UserStoppedSpeaking())
        turn = self._collector.take()
        if not await self._barge_in.turn_ended(turn.text if turn else ""):
            logger.info("[dialog] user turn was a backchannel over the reply; not sent")
            return
        if turn is None:
            logger.info("[dialog] user turn ended without a transcript; not sent")
            return
        verdict = self._verdicts.last_verdict
        message = self._session.tracker.begin(turn, detect_language(turn.text), verdict)
        await self._session.outbox.send(message)
```

- [ ] **Step 4: Run the tests to verify they pass**

Run: `Invoke-DialogTests -m pytest -q tests/test_turns.py tests/test_user_turns.py`
Expected: all pass (`pipeline.py` and `agent_bridge.py` still use the old signatures until Tasks 6 and 8; do not run the whole suite yet).

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/session.py cortex_dialog/turns.py cortex_dialog/user_turns.py tests/test_turns.py tests/test_user_turns.py
git commit -m "Session state, turn audio positions, cue and false-interruption bookkeeping" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 3 (cortex-dialog): clause-first TTS and the cue cache

**Files:**
- Replace: `lib/cortex-dialog/cortex_dialog/tts.py`
- Create: `cortex_dialog/cues.py`
- Test: `tests/test_speech_adapters.py` (modify), `tests/test_cues.py` (create)

- [ ] **Step 1: Write the failing tests**

Apply to `tests/test_speech_adapters.py`:

```diff
--- a/tests/test_speech_adapters.py
+++ b/tests/test_speech_adapters.py
@@ -6,7 +6,7 @@ from pipecat.frames.frames import ErrorFrame, TranscriptionFrame, TTSAudioRawFra
 
 from cortex_dialog.config import DialogConfig
 from cortex_dialog.stt import CortexSTTService, SttClient, SttError
-from cortex_dialog.tts import CortexTTSService, TtsClient
+from cortex_dialog.tts import ClauseFirstAggregator, CortexTTSService, TtsClient
 from tests.fakes import FakeSpeechServer
 
 PCM = b"\x01\x00" * 1600
@@ -91,3 +91,49 @@ def test_tts_service_reports_errors():
     with FakeSpeechServer(status=500) as server:
         frames = asyncio.run(go(server))
     assert [type(frame) for frame in frames] == [ErrorFrame]
+
+
+async def aggregate(aggregator, deltas):
+    chunks = []
+    for delta in deltas:
+        chunks += [aggregation.text async for aggregation in aggregator.aggregate(delta)]
+    flushed = await aggregator.flush()
+    return chunks + ([flushed.text] if flushed else [])
+
+
+def words(text):
+    return [word + " " for word in text.split(" ")]
+
+
+def test_the_first_chunk_ends_at_a_clause_once_it_is_long_enough_then_sentences_follow():
+    text = "Okay, I logged three sets of ten push ups, and your rest timer is running. Take a breath. Ready?"
+    chunks = asyncio.run(aggregate(ClauseFirstAggregator(min_chars=30), words(text)))
+    assert chunks == ["Okay, I logged three sets of ten push ups,", "and your rest timer is running.",
+                      "Take a breath.", "Ready?"]
+
+
+def test_short_clauses_and_numbers_do_not_split_the_first_chunk():
+    chunks = asyncio.run(aggregate(ClauseFirstAggregator(min_chars=30), words("Sure, that's 1,000 reps in total today. Nice.")))
+    assert chunks == ["Sure, that's 1,000 reps in total today.", "Nice."]
+
+
+def test_every_response_starts_clause_first_again():
+    aggregator = ClauseFirstAggregator(min_chars=10)
+
+    async def two_responses():
+        first = await aggregate(aggregator, words("Right away, starting it. Done."))
+        second = await aggregate(aggregator, words("All logged, see you soon."))
+        return first, second
+
+    assert asyncio.run(two_responses()) == (["Right away,", "starting it.", "Done."], ["All logged,", "see you soon."])
+
+
+def test_synthesize_returns_the_whole_pcm_or_none():
+    async def go(server):
+        async with aiohttp.ClientSession() as session:
+            return await tts_client(session, server).synthesize("One moment.")
+
+    with FakeSpeechServer(speech_pcm=b"\x05\x00" * 4800) as server:
+        assert asyncio.run(go(server)) == b"\x05\x00" * 4800
+    with FakeSpeechServer(status=500) as server:
+        assert asyncio.run(go(server)) is None
```

`tests/test_cues.py`:

```python
import asyncio

from pipecat.frames.frames import TTSAudioRawFrame, TTSStoppedFrame

from cortex_dialog.cues import CUE_PHRASES, CueCache, cue_frames


class Synth:
    def __init__(self, fail=False):
        self.calls = []
        self.fail = fail

    async def __call__(self, text):
        self.calls.append(text)
        return None if self.fail else text.encode()


def test_phrases_rotate_per_language_and_unknown_languages_use_english():
    cache = CueCache(Synth())
    assert [cache.next_phrase("en") for _ in range(4)] == [*CUE_PHRASES["en"], CUE_PHRASES["en"][0]]
    assert cache.next_phrase("ru") == CUE_PHRASES["ru"][0]
    assert cache.next_phrase("de") == CUE_PHRASES["en"][1]


def test_each_phrase_is_synthesized_once():
    synth = Synth()
    cache = CueCache(synth)

    async def twice_round():
        return [await cache.audio_for("en") for _ in range(2 * len(CUE_PHRASES["en"]))]

    audio = asyncio.run(twice_round())
    assert audio[0] == CUE_PHRASES["en"][0].encode()
    assert synth.calls == list(CUE_PHRASES["en"])


def test_a_failed_synthesis_gives_no_cue_and_is_retried_later():
    synth = Synth(fail=True)
    cache = CueCache(synth)
    assert asyncio.run(cache.audio_for("en")) is None
    synth.fail = False
    asyncio.run(cache.prefetch())
    assert len(synth.calls) == 1 + sum(len(phrases) for phrases in CUE_PHRASES.values())


def test_cue_frames_are_chunked_tts_audio_ending_with_a_stop():
    frames = cue_frames(bytes(9600 * 2 + 100), 48000)
    assert [type(frame) for frame in frames] == [TTSAudioRawFrame] * 3 + [TTSStoppedFrame]
    assert len(frames[2].audio) == 100 and frames[0].sample_rate == 48000
```

- [ ] **Step 2: Run them to verify they fail**

Run: `Invoke-DialogTests -m pytest -q tests/test_speech_adapters.py tests/test_cues.py`
Expected: `ImportError: cannot import name 'ClauseFirstAggregator'` and `ModuleNotFoundError: No module named 'cortex_dialog.cues'`.

- [ ] **Step 3: Implement**

Replace `cortex_dialog/tts.py` with:

```python
"""TTS adapter: each text chunk goes to cortex-uni-voices and its PCM is streamed out as it arrives.

A reply's first chunk is released at a clause boundary once it is long enough (ClauseFirstAggregator),
the rest sentence by sentence, so speech starts before the whole first sentence has streamed in.
"""
import asyncio

import aiohttp
from loguru import logger
from pipecat.frames.frames import ErrorFrame
from pipecat.services.settings import TTSSettings
from pipecat.services.tts_service import TTSService
from pipecat.utils.text.base_text_aggregator import Aggregation, TextType
from pipecat.utils.text.simple_text_aggregator import SimpleTextAggregator

from cortex_dialog.language import detect_language

CHUNK_BYTES = 9600
CLAUSE_MARKS = ",;:\u2014\u2013"


class ClauseFirstAggregator(SimpleTextAggregator):
    """Sentence aggregation, except that a response's first chunk ends at the first clause mark
    (, ; : em/en dash, or a spaced hyphen) followed by a space once it has `min_chars` characters.
    The mark must be followed by whitespace, so "1,000" is not split."""

    def __init__(self, min_chars=30, **kwargs):
        super().__init__(**kwargs)
        self._min_chars = min_chars
        self._first = True

    async def aggregate(self, text):
        for char in text:
            if self._first and self._clause_ends_before(char):
                chunk = self._text.strip(" ")
                await self.reset()
                self._first = False
                yield Aggregation(text=chunk, type=TextType.SENTENCE)
                continue
            self._text += char
            sentence = await self._check_sentence_with_lookahead(char)
            if sentence:
                self._first = False
                yield sentence

    def _clause_ends_before(self, char):
        text = self._text
        if not char.isspace() or not text:
            return False
        last = text[-1]
        is_mark = last in CLAUSE_MARKS or (last == "-" and text[-2:-1] == " ")
        return is_mark and len(text.strip()) >= self._min_chars

    async def handle_interruption(self):
        await super().handle_interruption()
        self._first = True

    async def reset(self):
        await super().reset()
        self._first = True


class TtsClient:
    """POST /v1/synthesize/stream {engine, voice, text, sampleRate} -> chunked mono s16le PCM."""

    def __init__(self, session, base_url, sample_rate, voice_for, timeout_secs):
        self._session = session
        self._url = f"{base_url}/v1/synthesize/stream"
        self.sample_rate = sample_rate
        self._voice_for = voice_for
        self._timeout = aiohttp.ClientTimeout(total=timeout_secs)

    def request_body(self, text):
        engine, voice = self._voice_for(detect_language(text))
        return {"engine": engine, "voice": voice, "text": text, "sampleRate": self.sample_rate}

    def post(self, text):
        return self._session.post(self._url, json=self.request_body(text), timeout=self._timeout)

    async def synthesize(self, text):
        """The whole PCM of a short text at `sample_rate` (the cached cues), or None on failure."""
        try:
            async with self.post(text) as response:
                rate = int(response.headers.get("X-Sample-Rate", self.sample_rate))
                if response.status != 200 or rate != self.sample_rate:
                    return None
                return await response.read()
        except (aiohttp.ClientError, asyncio.TimeoutError):
            return None


class CortexTTSService(TTSService):
    def __init__(self, *, client, clause_min_chars=30, **kwargs):
        super().__init__(push_start_frame=True, push_stop_frames=True, sample_rate=client.sample_rate,
                         settings=TTSSettings(model=None, voice=None, language=None), **kwargs)
        self._client = client
        self._text_aggregator = ClauseFirstAggregator(
            clause_min_chars, aggregation_type=self._text_aggregator.aggregation_type,
            language=self._text_aggregator.language)

    async def run_tts(self, text, context_id):
        try:
            async with self._client.post(text) as response:
                if response.status == 204:
                    return
                if response.status != 200:
                    logger.warning(f"[dialog] tts failed: status {response.status}")
                    yield ErrorFrame(error=f"tts status {response.status}")
                    return
                rate = int(response.headers.get("X-Sample-Rate", self._client.sample_rate))
                async for frame in self._stream_audio_frames_from_iterator(
                        response.content.iter_chunked(CHUNK_BYTES), in_sample_rate=rate, context_id=context_id):
                    yield frame
        except (aiohttp.ClientError, asyncio.TimeoutError) as error:
            logger.warning(f"[dialog] tts failed: {type(error).__name__}")
            yield ErrorFrame(error=f"tts failed: {type(error).__name__}")
```

`cortex_dialog/cues.py`:

```python
"""A short spoken cue for a tool round that would otherwise be silent (spec 4.3).

A few phrases per language, rotated, each synthesized once through uni-voices and kept in memory
for the life of the process (all sessions share them). The cue is played through the
PlaybackGate as ordinary reply audio, so the user can talk over it like over any reply; its text
is never reported as played.
"""
from loguru import logger
from pipecat.frames.frames import TTSAudioRawFrame, TTSStoppedFrame

CUE_PHRASES = {
    "en": ("One moment.", "Just a second.", "Let me check."),
    "ru": ("Секунду.", "Одну минуту.", "Сейчас посмотрю."),
}
CHUNK_BYTES = 9600


class CueCache:
    def __init__(self, synthesize):
        self._synthesize = synthesize
        self._audio = {}
        self._next = dict.fromkeys(CUE_PHRASES, 0)

    def next_phrase(self, language):
        language = language if language in CUE_PHRASES else "en"
        phrases = CUE_PHRASES[language]
        phrase = phrases[self._next[language] % len(phrases)]
        self._next[language] += 1
        return phrase

    async def audio_for(self, language):
        """The next cue's PCM, synthesized on first use; None when uni-voices fails."""
        phrase = self.next_phrase(language)
        if phrase not in self._audio:
            pcm = await self._synthesize(phrase)
            if not pcm:
                logger.warning("[dialog] cue synthesis failed")
                return None
            self._audio[phrase] = pcm
        return self._audio[phrase]

    async def prefetch(self):
        """Synthesizes every phrase not cached yet (best effort, at the first session)."""
        for phrases in CUE_PHRASES.values():
            for phrase in phrases:
                if phrase not in self._audio and (pcm := await self._synthesize(phrase)):
                    self._audio[phrase] = pcm


def cue_frames(pcm, sample_rate):
    """The cue as TTS audio chunks and a stop, which the output transport plays like a reply."""
    frames = [TTSAudioRawFrame(pcm[offset:offset + CHUNK_BYTES], sample_rate, 1)
              for offset in range(0, len(pcm), CHUNK_BYTES)]
    return [*frames, TTSStoppedFrame()]
```

- [ ] **Step 4: Run the tests to verify they pass**

Run: `Invoke-DialogTests -m pytest -q tests/test_speech_adapters.py tests/test_cues.py`
Expected: all pass; the clause test yields `["Okay, I logged three sets of ten push ups,", "and your rest timer is running.", "Take a breath.", "Ready?"]`.

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/tts.py cortex_dialog/cues.py tests/test_speech_adapters.py tests/test_cues.py
git commit -m "Clause-first first chunk; cached tool-round cues" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 4 (cortex-dialog): the playback gate

**Files:**
- Create: `lib/cortex-dialog/cortex_dialog/playback_gate.py`
- Test: `tests/test_playback_gate.py`

- [ ] **Step 1: Write the failing test**

`tests/test_playback_gate.py`:

```python
import asyncio

from pipecat.frames.frames import (
    InterruptionFrame,
    OutputAudioRawFrame,
    TTSAudioRawFrame,
    TTSStoppedFrame,
    TTSTextFrame,
)
from pipecat.pipeline.pipeline import Pipeline
from pipecat.processors.frame_processor import FrameProcessor
from pipecat.tests.utils import SleepFrame, WaitUntilFrame, run_test

from cortex_dialog.cues import cue_frames
from cortex_dialog.playback_gate import PlaybackGate

RATE = 48000
TENTH = bytes(2 * RATE // 10)


class Stamps(FrameProcessor):
    """Records when each frame left the gate."""

    def __init__(self, **kwargs):
        super().__init__(**kwargs)
        self.seen = []

    async def process_frame(self, frame, direction):
        await super().process_frame(frame, direction)
        self.seen.append((asyncio.get_running_loop().time(), frame))
        await self.push_frame(frame, direction)


def audio():
    return TTSAudioRawFrame(TENTH, RATE, 1)


def run_gate(gate, frames):
    stamps = Stamps()
    down, _ = asyncio.run(run_test(Pipeline([gate, stamps]), frames_to_send=frames))
    return down, stamps.seen


def test_audio_is_handed_on_in_order_and_only_a_little_ahead_of_real_time():
    gate = PlaybackGate(sample_rate=RATE, lead_secs=0.2)
    frames = [audio() for _ in range(10)] + [TTSTextFrame("One sentence.", text_type="sentence")]
    down, seen = run_gate(gate, frames)
    assert [type(frame) for frame in down] == [TTSAudioRawFrame] * 10 + [TTSTextFrame]
    times = [when for when, frame in seen if isinstance(frame, OutputAudioRawFrame)]
    assert times[-1] - times[0] >= 0.6


def test_a_paused_gate_holds_everything_until_it_is_resumed():
    gate = PlaybackGate(sample_rate=RATE)
    gate.pause()
    resumed = []

    def resume():
        resumed.append(asyncio.get_running_loop().time())
        gate.resume()
        return True

    frames = [audio(), audio(), TTSTextFrame("Held.", text_type="sentence"),
              WaitUntilFrame(condition=lambda: gate.holds_audio), SleepFrame(sleep=0.3), WaitUntilFrame(condition=resume)]
    down, seen = run_gate(gate, frames)
    assert [type(frame) for frame in down] == [TTSAudioRawFrame, TTSAudioRawFrame, TTSTextFrame]
    assert all(when >= resumed[0] for when, frame in seen if isinstance(frame, (TTSAudioRawFrame, TTSTextFrame)))


def test_an_interruption_drops_what_the_gate_holds_and_unpauses_it():
    gate = PlaybackGate(sample_rate=RATE)
    gate.pause()
    frames = [audio(), TTSTextFrame("Never heard.", text_type="sentence"),
              WaitUntilFrame(condition=lambda: gate.holds_audio), InterruptionFrame(), SleepFrame(sleep=0.1)]
    down, _ = run_gate(gate, frames)
    assert [type(frame) for frame in down] == [InterruptionFrame]
    assert not gate.paused and not gate.holds_audio


def test_frames_queued_from_outside_play_like_tts_audio():
    gate = PlaybackGate(sample_rate=RATE)
    frames = [SleepFrame(sleep=0.05), WaitUntilFrame(condition=lambda: gate.play(cue_frames(TENTH * 2, RATE)) or True),
              SleepFrame(sleep=0.4)]
    down, _ = run_gate(gate, frames)
    assert [type(frame) for frame in down] == [TTSAudioRawFrame, TTSAudioRawFrame, TTSStoppedFrame]
```

- [ ] **Step 2: Run it to verify it fails**

Run: `Invoke-DialogTests -m pytest -q tests/test_playback_gate.py`
Expected: `ModuleNotFoundError: No module named 'cortex_dialog.playback_gate'`.

- [ ] **Step 3: Implement**

`cortex_dialog/playback_gate.py`:

```python
"""Paces reply audio into the output transport so it can be paused and resumed.

Pipecat's output transport queues all the audio it is given and plays it in real time, and TTS
delivers audio faster than that, so audio already handed to the transport cannot be held back.
The gate sits between the TTS service and the output transport and hands frames on in order,
audio only `lead_secs` ahead of real time. Pausing stops the hand-over (at most the lead, about
0.2 s, still plays); resuming continues from the same frame; an InterruptionFrame drops what the
gate holds. Text frames (the spoken sentences) leave the gate only behind their audio, so text
that was paused and then dropped is never reported as played.
"""
import asyncio
import time
from collections import deque

from pipecat.frames.frames import (
    CancelFrame,
    EndFrame,
    InterruptionFrame,
    OutputAudioRawFrame,
    StartFrame,
    SystemFrame,
)
from pipecat.processors.frame_processor import FrameDirection, FrameProcessor


def audio_secs(frame):
    return len(frame.audio) / (2 * frame.num_channels * frame.sample_rate)


class PlaybackGate(FrameProcessor):
    def __init__(self, sample_rate=48000, lead_secs=0.2, clock=time.monotonic, **kwargs):
        super().__init__(**kwargs)
        self.sample_rate = sample_rate
        self._lead = lead_secs
        self._clock = clock
        self._queue = deque()
        self._paused = False
        self._wake = asyncio.Event()
        self._task = None
        self._played_until = 0.0

    @property
    def paused(self):
        return self._paused

    @property
    def holds_audio(self):
        return any(isinstance(frame, OutputAudioRawFrame) for frame in self._queue)

    def pause(self):
        self._paused = True

    def resume(self):
        self._paused = False
        self._wake.set()

    def play(self, frames):
        """Queues frames made outside the TTS service (the cached tool-round cue)."""
        self._queue.extend(frames)
        self._wake.set()

    async def process_frame(self, frame, direction):
        await super().process_frame(frame, direction)
        if isinstance(frame, StartFrame):
            await self.push_frame(frame, direction)
            self._task = self.create_task(self._release())
        elif isinstance(frame, CancelFrame):
            await self._stop()
            await self.push_frame(frame, direction)
        elif isinstance(frame, InterruptionFrame):
            self._queue.clear()
            self.resume()
            await self.push_frame(frame, direction)
        elif direction == FrameDirection.DOWNSTREAM and not isinstance(frame, SystemFrame):
            self._queue.append(frame)
            self._wake.set()
        else:
            await self.push_frame(frame, direction)

    async def cleanup(self):
        await super().cleanup()
        await self._stop()

    async def _stop(self):
        if self._task is not None:
            await self.cancel_task(self._task)
            self._task = None

    async def _release(self):
        while True:
            await self._wake.wait()
            self._wake.clear()
            while self._queue and not self._paused:
                frame = self._queue[0]
                if isinstance(frame, OutputAudioRawFrame):
                    ahead = self._played_until - self._clock()
                    if ahead > self._lead:
                        await asyncio.sleep(ahead - self._lead)
                        continue
                    self._played_until = max(self._clock(), self._played_until) + audio_secs(frame)
                self._queue.popleft()
                await self.push_frame(frame)
                if isinstance(frame, EndFrame):
                    return
```

- [ ] **Step 4: Run it to verify it passes**

Run: `Invoke-DialogTests -m pytest -q tests/test_playback_gate.py`
Expected: 4 passed (1 s of audio takes ≥ 0.6 s to leave the gate; nothing leaves a paused gate before `resume()`; an interruption drops what it holds).

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/playback_gate.py tests/test_playback_gate.py
git commit -m "Pausable playback gate ahead of the output transport" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 5 (cortex-dialog): backchannel-aware barge-in

**Files:**
- Create: `lib/cortex-dialog/cortex_dialog/barge_in.py`
- Test: `tests/test_barge_in.py`

- [ ] **Step 1: Write the failing test**

`tests/test_barge_in.py`:

```python
import asyncio

from pipecat.frames.frames import TranscriptionFrame, VADUserStartedSpeakingFrame, VADUserStoppedSpeakingFrame
from pipecat.tests.utils import SleepFrame, run_test

from cortex_dialog.barge_in import BargeIn, BargeInMonitor, BargeInPolicy, Verdict, word_count
from cortex_dialog.session import Session
from cortex_dialog.turns import TurnTracker
from cortex_dialog.user_turns import CollectedTurn

class Clock:
    def __init__(self):
        self.now = 50.0

    def __call__(self):
        return self.now


class FakeGate:
    def __init__(self, holds_audio=False):
        self.holds_audio = holds_audio
        self.paused = False

    def pause(self):
        self.paused = True

    def resume(self):
        self.paused = False


def policy(clock):
    return BargeInPolicy(window_secs=1.5, min_words=2, min_speech_secs=0.7, clock=clock)


def test_words_are_counted_by_whitespace():
    assert word_count(" No,  stop. ") == 2 and word_count("") == 0


def test_speech_that_lasts_takes_the_floor():
    clock = Clock()
    rules = policy(clock)
    rules.pause(already_secs=0.2)
    clock.now += 0.4
    assert rules.tick() is Verdict.WAIT
    clock.now += 0.1
    assert rules.tick() is Verdict.TAKE_FLOOR and not rules.pending


def test_two_words_take_the_floor_even_when_short():
    clock = Clock()
    rules = policy(clock)
    rules.pause(already_secs=0.2)
    rules.speech_stopped()
    assert rules.transcript("No,") is Verdict.WAIT
    assert rules.transcript("stop.") is Verdict.TAKE_FLOOR


def test_a_short_backchannel_resumes_after_the_window_and_its_turn_is_dropped_once():
    clock = Clock()
    rules = policy(clock)
    rules.pause(already_secs=0.2)
    clock.now += 0.3
    rules.speech_stopped()
    assert rules.transcript("Yeah.") is Verdict.WAIT
    clock.now += 1.2
    assert rules.tick() is Verdict.RESUME
    assert rules.turn_ended("Yeah.") is Verdict.RESUME
    assert rules.turn_ended("Log another set.") is Verdict.TAKE_FLOOR


def test_a_dismissed_turn_that_turns_out_long_still_takes_the_floor():
    clock = Clock()
    rules = policy(clock)
    rules.pause(already_secs=0.2)
    rules.speech_stopped()
    clock.now += 1.5
    assert rules.tick() is Verdict.RESUME
    assert rules.turn_ended("Actually wait a moment") is Verdict.TAKE_FLOOR


def test_a_turn_ending_while_paused_is_decided_by_its_words():
    clock = Clock()
    rules = policy(clock)
    rules.pause(already_secs=0.2)
    rules.speech_stopped()
    assert rules.turn_ended("Mm-hmm.") is Verdict.RESUME
    rules.pause(already_secs=0.2)
    rules.speech_stopped()
    assert rules.turn_ended("Stop that.") is Verdict.TAKE_FLOOR


def test_still_speaking_when_the_window_ends_takes_the_floor():
    clock = Clock()
    rules = BargeInPolicy(window_secs=1.5, min_words=2, min_speech_secs=5.0, clock=clock)
    rules.pause(already_secs=0.2)
    clock.now += 1.5
    assert rules.tick() is Verdict.TAKE_FLOOR


def test_a_turn_without_barge_in_is_a_turn():
    assert policy(Clock()).turn_ended("Hello.") is Verdict.TAKE_FLOOR


def barge_in(gate, clock=None):
    taken = []

    async def take_floor():
        taken.append(True)

    session = Session(TurnTracker(new_id=lambda: "t1"), None, gate)
    return BargeIn(policy(clock or Clock()), session, take_floor), session, taken


def test_speech_over_audio_pauses_the_gate_instead_of_interrupting():
    gate = FakeGate(holds_audio=True)
    coordinator, _, taken = barge_in(gate)
    asyncio.run(coordinator.speech_started(0.2))
    assert gate.paused and coordinator.pending and taken == []


def test_speech_while_nothing_plays_takes_the_floor_at_once():
    coordinator, _, taken = barge_in(FakeGate())
    asyncio.run(coordinator.speech_started(0.2))
    assert taken == [True] and not coordinator.pending


def test_a_backchannel_resumes_the_gate_and_counts_a_false_interruption():
    clock, gate = Clock(), FakeGate(holds_audio=True)
    coordinator, session, taken = barge_in(gate, clock)
    session.tracker.begin(CollectedTurn("Log a set.", 900, 0.0, 250), "en")

    async def scenario():
        await coordinator.speech_started(0.2)
        coordinator.speech_stopped()
        clock.now += 1.5
        await coordinator.tick()
        return await coordinator.turn_ended("Yeah.")

    assert asyncio.run(scenario()) is False
    assert not gate.paused and taken == []
    _, record = session.tracker.interrupt()
    assert record.false_interrupts == 1


def test_monitor_feeds_vad_and_transcripts_to_barge_in():
    gate = FakeGate(holds_audio=True)
    coordinator, _, taken = barge_in(gate)
    frames = [VADUserStartedSpeakingFrame(start_secs=0.2, timestamp=1.0), VADUserStoppedSpeakingFrame(stop_secs=0.2, timestamp=1.4),
              TranscriptionFrame("No, stop.", "", "2026-12-21T00:00:00Z"), SleepFrame(sleep=0.1)]
    down, _ = asyncio.run(run_test(BargeInMonitor(coordinator), frames_to_send=frames))
    assert len(down) == 3 and gate.paused and taken == [True]
```

- [ ] **Step 2: Run it to verify it fails**

Run: `Invoke-DialogTests -m pytest -q tests/test_barge_in.py`
Expected: `ModuleNotFoundError: No module named 'cortex_dialog.barge_in'`.

- [ ] **Step 3: Implement**

`cortex_dialog/barge_in.py`:

```python
"""Backchannel-aware interruptions (spec 4.1, 4.4).

When the user starts speaking while the bot is audible, the bot's audio is paused (held in the
PlaybackGate), not dropped. The speech then either takes the floor - two or more words
transcribed, or speech lasting `min_speech_secs` - and the reply is interrupted, or it is a
backchannel ("yeah", "mm-hmm") and playback resumes where it paused once `window_secs` pass or
the user turn ends, and that user turn is not sent. Speech while the bot is silent takes the
floor at once (an active turn still being thought about or synthesized is interrupted).

Pipecat has no false-interruption resume: its start strategies run with enable_interruptions=False
and this module decides when to interrupt (AgentBridge.take_floor).
"""
import asyncio
import time
from enum import Enum

from loguru import logger
from pipecat.frames.frames import (
    CancelFrame,
    EndFrame,
    StartFrame,
    TranscriptionFrame,
    VADUserStartedSpeakingFrame,
    VADUserStoppedSpeakingFrame,
)
from pipecat.processors.frame_processor import FrameProcessor


def word_count(text):
    return len(text.split())


class Verdict(Enum):
    WAIT = "wait"
    TAKE_FLOOR = "take_floor"
    RESUME = "resume"


class BargeInPolicy:
    """The decision rules on a clock (pure). `pending` from the pause until a verdict."""

    def __init__(self, *, window_secs, min_words, min_speech_secs, clock=time.monotonic):
        self._window = window_secs
        self._min_words = min_words
        self._min_speech = min_speech_secs
        self._clock = clock
        self._paused_at = None
        self._speech_since = None
        self._words = 0
        self._dismissed = False

    @property
    def pending(self):
        return self._paused_at is not None

    def pause(self, already_secs):
        """Speech started over the bot's audio, which is now paused."""
        now = self._clock()
        self._paused_at, self._words = now, 0
        self._speech_since = now - already_secs

    def speech_started(self, already_secs):
        self._speech_since = self._clock() - already_secs

    def speech_stopped(self):
        self._speech_since = None

    def transcript(self, text):
        if self.pending:
            self._words += word_count(text)
        return self.tick()

    def tick(self):
        if not self.pending:
            return Verdict.WAIT
        now = self._clock()
        speaking_long = self._speech_since is not None and now - self._speech_since >= self._min_speech
        if self._words >= self._min_words or speaking_long:
            return self._decide(Verdict.TAKE_FLOOR, dismiss=False)
        if now - self._paused_at >= self._window:
            if self._speech_since is not None:
                return self._decide(Verdict.TAKE_FLOOR, dismiss=False)
            return self._decide(Verdict.RESUME, dismiss=True)
        return Verdict.WAIT

    def turn_ended(self, text):
        """The user turn ended: TAKE_FLOOR sends it as a turn, RESUME drops it as a backchannel."""
        enough = word_count(text) >= self._min_words
        if self.pending:
            enough = enough or self._words >= self._min_words
            return self._decide(Verdict.TAKE_FLOOR if enough else Verdict.RESUME, dismiss=False)
        if self._dismissed:
            self._dismissed = False
            return Verdict.TAKE_FLOOR if enough else Verdict.RESUME
        return Verdict.TAKE_FLOOR

    def _decide(self, verdict, dismiss):
        self._paused_at = None
        self._dismissed = dismiss
        return verdict


class BargeIn:
    """Applies the policy to the session: pauses the gate, takes the floor or resumes."""

    def __init__(self, policy, session, take_floor):
        self._policy = policy
        self._session = session
        self._take_floor = take_floor

    @property
    def pending(self):
        return self._policy.pending

    async def speech_started(self, already_secs):
        if self._policy.pending:
            self._policy.speech_started(already_secs)
        elif self._session.audible:
            self._policy.pause(already_secs)
            self._session.gate.pause()
        else:
            self._policy.speech_started(already_secs)
            await self._take_floor()

    def speech_stopped(self):
        self._policy.speech_stopped()

    async def transcript(self, text):
        await self._apply(self._policy.transcript(text))

    async def tick(self):
        await self._apply(self._policy.tick())

    async def turn_ended(self, text):
        verdict = self._policy.turn_ended(text)
        await self._apply(verdict)
        return verdict is Verdict.TAKE_FLOOR

    async def _apply(self, verdict):
        if verdict is Verdict.TAKE_FLOOR:
            await self._take_floor()
        elif verdict is Verdict.RESUME and self._session.gate.paused:
            self._session.gate.resume()
            self._session.tracker.false_interrupt()
            logger.info("[dialog] backchannel over the reply: playback resumed")


class BargeInMonitor(FrameProcessor):
    """Feeds VAD and transcript frames to BargeIn and ticks it while a verdict is pending.
    Placed after the TranscriptCollector, before the UserTurnProcessor."""

    def __init__(self, barge_in, tick_secs=0.05, **kwargs):
        super().__init__(**kwargs)
        self._barge_in = barge_in
        self._tick_secs = tick_secs
        self._ticker = None

    async def process_frame(self, frame, direction):
        await super().process_frame(frame, direction)
        if isinstance(frame, StartFrame):
            self._ticker = self.create_task(self._tick())
        elif isinstance(frame, (EndFrame, CancelFrame)) and self._ticker is not None:
            await self.cancel_task(self._ticker)
            self._ticker = None
        elif isinstance(frame, VADUserStartedSpeakingFrame):
            await self._barge_in.speech_started(frame.start_secs)
        elif isinstance(frame, VADUserStoppedSpeakingFrame):
            self._barge_in.speech_stopped()
        elif isinstance(frame, TranscriptionFrame) and frame.text.strip():
            await self._barge_in.transcript(frame.text)
        await self.push_frame(frame, direction)

    async def _tick(self):
        while True:
            await asyncio.sleep(self._tick_secs)
            if self._barge_in.pending:
                await self._barge_in.tick()
```

- [ ] **Step 4: Run it to verify it passes**

Run: `Invoke-DialogTests -m pytest -q tests/test_barge_in.py`
Expected: 12 passed.

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/barge_in.py tests/test_barge_in.py
git commit -m "Pause on speech over the reply; take the floor on two words or 0.7 s, else resume" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 6 (cortex-dialog): agent bridge (take_floor, speak, cue) and playback tracking

**Files:**
- Replace: `lib/cortex-dialog/cortex_dialog/agent_bridge.py`, `cortex_dialog/playback.py`
- Test (replace): `tests/test_agent_bridge.py`

- [ ] **Step 1: Write the failing test**

Replace `tests/test_agent_bridge.py` with:

```python
import asyncio

from pipecat.frames.frames import (
    BotStartedSpeakingFrame,
    BotStoppedSpeakingFrame,
    InputTransportMessageFrame,
    InterruptionFrame,
    LLMFullResponseEndFrame,
    LLMFullResponseStartFrame,
    LLMTextFrame,
    TTSAudioRawFrame,
    TTSSpeakFrame,
    TTSStoppedFrame,
    TTSTextFrame,
)
from pipecat.tests.utils import SleepFrame, WaitUntilFrame, run_test

from cortex_dialog.agent_bridge import AgentBridge
from cortex_dialog.playback import PlaybackTracker
from cortex_dialog.protocol import (
    AgentDone,
    AgentText,
    AgentToolStarted,
    BotStartedSpeaking,
    BotStoppedSpeaking,
    Cancel,
    Interrupted,
    Speak,
    TurnFinished,
)
from cortex_dialog.session import Session
from cortex_dialog.turns import TurnTracker
from cortex_dialog.user_turns import CollectedTurn


class RecordingOutbox:
    def __init__(self):
        self.sent = []

    async def send(self, message):
        self.sent.append(message)


class FakeGate:
    sample_rate = 48000

    def __init__(self):
        self.holds_audio = False
        self.played = []

    def play(self, frames):
        self.played.extend(frames)


class FakeCues:
    def __init__(self, pcm=bytes(19200)):
        self.pcm = pcm
        self.languages = []

    async def audio_for(self, language):
        self.languages.append(language)
        return self.pcm

    async def prefetch(self):
        pass


def session_with_turn(language="en"):
    tracker = TurnTracker(new_id=lambda: "t1")
    tracker.begin(CollectedTurn("Log a set.", 800, 0.0, 200), language)
    return Session(tracker, RecordingOutbox(), FakeGate())


def message(body):
    return InputTransportMessageFrame(message=body)


def run_bridge(session, frames, **kwargs):
    down, _ = asyncio.run(run_test(AgentBridge(session, **kwargs), frames_to_send=frames))
    return down


def run_with_action(bridge, frames, action):
    """Runs the bridge, calling `action(bridge)` once the frames before it were sent."""
    async def go():
        acted = asyncio.Event()

        async def act():
            await action(bridge)
            acted.set()

        def start():
            asyncio.get_running_loop().create_task(act())
            return True

        sent = [*frames, WaitUntilFrame(condition=start), WaitUntilFrame(condition=acted.is_set), SleepFrame(sleep=0.05)]
        down, _ = await run_test(bridge, frames_to_send=sent)
        return down

    return asyncio.run(go())


def test_agent_text_becomes_one_response_for_tts():
    down = run_bridge(session_with_turn(), [message(AgentText("t1", "Logged ")), message(AgentText("t1", "it.")),
                                            message(AgentDone("t1"))])
    assert [type(frame) for frame in down] == [LLMFullResponseStartFrame, LLMTextFrame, LLMTextFrame,
                                              LLMFullResponseEndFrame]
    assert [frame.text for frame in down if isinstance(frame, LLMTextFrame)] == ["Logged ", "it."]


def test_a_tool_round_closes_the_response_and_the_next_text_opens_another():
    down = run_bridge(session_with_turn(), [message(AgentText("t1", "One moment")), message(AgentToolStarted("t1")),
                                            message(AgentText("t1", "Done."))])
    assert [type(frame) for frame in down] == [LLMFullResponseStartFrame, LLMTextFrame, LLMFullResponseEndFrame,
                                              LLMFullResponseStartFrame, LLMTextFrame]


def test_text_for_another_turn_is_dropped():
    assert run_bridge(session_with_turn(), [message(AgentText("t0", "Stale."))]) == []


def test_take_floor_reports_what_was_played_and_interrupts_playback():
    session = session_with_turn()
    session.tracker.on_played("Logged.")
    down = run_with_action(AgentBridge(session), [], lambda bridge: bridge.take_floor())
    assert session.outbox.sent == [Interrupted("t1", "Logged.")]
    assert [type(frame) for frame in down] == [InterruptionFrame]
    assert session.tracker.active_turn_id is None


def test_take_floor_with_nothing_active_does_nothing():
    session = Session(TurnTracker(), RecordingOutbox(), FakeGate())
    down = run_with_action(AgentBridge(session), [], lambda bridge: bridge.take_floor())
    assert down == [] and session.outbox.sent == []


def test_take_floor_stops_audible_proactive_speech():
    session = Session(TurnTracker(), RecordingOutbox(), FakeGate())
    session.floor.bot_speaking = True
    down = run_with_action(AgentBridge(session), [], lambda bridge: bridge.take_floor())
    assert [type(frame) for frame in down] == [InterruptionFrame] and session.outbox.sent == []


def test_cancel_ends_the_turn_silently_and_stops_audible_playback():
    session = session_with_turn()
    session.gate.holds_audio = True
    down = run_bridge(session, [message(Cancel("t1"))])
    assert session.tracker.active_turn_id is None and session.outbox.sent == []
    assert [type(frame) for frame in down] == [InterruptionFrame]


def test_a_reply_without_text_finishes_the_turn_at_agent_done():
    session = session_with_turn()
    run_bridge(session, [message(AgentDone("t1"))])
    assert session.outbox.sent == [TurnFinished("t1")] and session.tracker.active_turn_id is None


def test_a_response_end_is_stamped_with_its_turn_so_playback_can_match_it():
    session = session_with_turn()
    down = run_bridge(session, [message(AgentText("t1", "Logged.")), message(AgentDone("t1"))])
    end = next(frame for frame in down if isinstance(frame, LLMFullResponseEndFrame))
    assert end.cortex_turn_id == "t1" and session.outbox.sent == [] and session.tracker.accepts("t1")


def test_a_silent_tool_round_plays_one_cached_cue_in_the_turn_language():
    session, cues = session_with_turn("ru"), FakeCues()
    frames = [message(AgentToolStarted("t1")), SleepFrame(sleep=0.15), message(AgentToolStarted("t1")),
              SleepFrame(sleep=0.15)]
    run_bridge(session, frames, cues=cues, cue_after_secs=0.05)
    assert cues.languages == ["ru"]
    assert [type(frame) for frame in session.gate.played] == [TTSAudioRawFrame, TTSAudioRawFrame, TTSStoppedFrame]
    assert session.tracker.cue_due("t1") is False


def test_no_cue_when_the_lead_in_was_spoken():
    session, cues = session_with_turn(), FakeCues()
    frames = [message(AgentText("t1", "Logging that set.")), message(AgentToolStarted("t1")), SleepFrame(sleep=0.15)]
    run_bridge(session, frames, cues=cues, cue_after_secs=0.05)
    assert cues.languages == [] and session.gate.played == []


def test_proactive_speech_waits_for_the_active_turn_to_finish():
    session = session_with_turn()
    frames = [message(Speak("p1", "Your timer is done.", "en")), SleepFrame(sleep=0.25)]
    assert not any(isinstance(frame, TTSSpeakFrame) for frame in run_bridge(session, frames))
    idle = Session(TurnTracker(), RecordingOutbox(), FakeGate())
    down = run_bridge(idle, frames)
    speak = [frame for frame in down if isinstance(frame, TTSSpeakFrame)]
    assert [frame.text for frame in speak] == ["Your timer is done."] and not speak[0].append_to_context


def test_proactive_speech_waits_while_the_user_is_in_a_turn():
    session = Session(TurnTracker(), RecordingOutbox(), FakeGate())
    session.floor.user_turn = True
    down = run_bridge(session, [message(Speak("p1", "Later.", None)), SleepFrame(sleep=0.25)])
    assert not any(isinstance(frame, TTSSpeakFrame) for frame in down)


def run_playback(session, frames):
    asyncio.run(run_test(PlaybackTracker(session), frames_to_send=frames))


def test_playback_tracker_reports_start_stop_and_the_played_text():
    session = session_with_turn()
    session.tracker.agent_text()
    frames = [BotStartedSpeakingFrame(), TTSTextFrame("Logged.", text_type="sentence"), SleepFrame(sleep=0.1),
              BotStoppedSpeakingFrame()]
    run_playback(session, frames)
    assert session.outbox.sent == [BotStartedSpeaking("t1"), BotStoppedSpeaking("t1", "Logged.", False)]
    assert session.floor.bot_speaking is False


def test_playback_tracker_marks_the_bot_audible_while_it_speaks():
    session = session_with_turn()
    run_playback(session, [BotStartedSpeakingFrame(), SleepFrame(sleep=0.05)])
    assert session.floor.bot_speaking is True


def test_playback_stopping_before_agent_done_leaves_the_turn_to_agent_done():
    session = session_with_turn()
    session.tracker.agent_text()
    session.tracker.response_started()
    end = LLMFullResponseEndFrame()
    end.cortex_turn_id = "t1"
    frames = [BotStartedSpeakingFrame(), TTSTextFrame("Let me check.", text_type="sentence"), end,
              SleepFrame(sleep=0.1), BotStoppedSpeakingFrame()]
    run_playback(session, frames)
    assert session.outbox.sent[-1] == BotStoppedSpeaking("t1", "Let me check.", False)
    assert session.tracker.agent_done() is not None


def test_playback_reports_the_turn_finished_when_the_last_stop_completes_the_reply():
    session = session_with_turn()
    session.tracker.agent_text()
    session.tracker.response_started()
    session.tracker.agent_done()
    end = LLMFullResponseEndFrame()
    end.cortex_turn_id = "t1"
    run_playback(session, [BotStartedSpeakingFrame(), end, SleepFrame(sleep=0.1), BotStoppedSpeakingFrame()])
    assert session.outbox.sent[-1] == TurnFinished("t1")
```

- [ ] **Step 2: Run it to verify it fails**

Run: `Invoke-DialogTests -m pytest -q tests/test_agent_bridge.py`
Expected: failures — `AgentBridge.__init__()` takes the P0 `(tracker, outbox)` (`TypeError`), no `take_floor`.

- [ ] **Step 3: Implement**

Replace `cortex_dialog/agent_bridge.py` with:

```python
"""The agent's side of a turn: Bridge control messages in, TTS input frames out.

`agent_text` deltas become one LLM response (start, text frames, end) for the TTS service,
`agent_tool_started` closes the response so the lead-in sentence is spoken while the tool
runs (and, if the turn has said nothing 1.5 s later, a short cached cue is played), and
`agent_done` closes it for good. `speak` (proactive speech) waits until the user is not in a
turn, no agent turn is active and nothing plays. When BargeIn decides the user took the floor,
`take_floor` reports the active turn as interrupted with what was played and stops playback.
"""
import asyncio
from collections import deque

from loguru import logger
from pipecat.frames.frames import (
    CancelFrame,
    EndFrame,
    InputTransportMessageFrame,
    InterruptionFrame,
    LLMFullResponseEndFrame,
    LLMFullResponseStartFrame,
    LLMTextFrame,
    StartFrame,
    TTSSpeakFrame,
)
from pipecat.processors.frame_processor import FrameProcessor

from cortex_dialog.cues import cue_frames
from cortex_dialog.protocol import AgentDone, AgentText, AgentToolStarted, Cancel, SessionStart, Speak
from cortex_dialog.turns import report_finished

SPEAK_POLL_SECS = 0.1
TURN_MESSAGES = (AgentText, AgentToolStarted, AgentDone, Cancel)


class AgentBridge(FrameProcessor):
    def __init__(self, session, cues=None, cue_after_secs=1.5, **kwargs):
        super().__init__(**kwargs)
        self._session = session
        self._tracker = session.tracker
        self._outbox = session.outbox
        self._cues = cues
        self._cue_after = cue_after_secs
        self._response_open = False
        self._speech = deque()
        self._tasks = []

    async def process_frame(self, frame, direction):
        await super().process_frame(frame, direction)
        if isinstance(frame, StartFrame):
            await self.push_frame(frame, direction)
            self._tasks.append(self.create_task(self._speak_when_idle()))
            return
        if isinstance(frame, (EndFrame, CancelFrame)):
            await self._stop_tasks()
        elif isinstance(frame, InputTransportMessageFrame):
            await self._on_message(frame.message)
            return
        await self.push_frame(frame, direction)

    async def take_floor(self):
        """The user took the floor: an active turn is reported interrupted, playback stops."""
        self._response_open = False
        message, record = self._tracker.interrupt()
        if message is not None:
            await self._outbox.send(message)
            await report_finished(self._outbox, record)
        if record is not None or self._session.audible:
            await self.push_frame(InterruptionFrame())

    async def _on_message(self, message):
        if isinstance(message, SessionStart):
            logger.info(f"[dialog] session {message.session_id} started")
            if self._cues is not None:
                self._tasks.append(self.create_task(self._cues.prefetch()))
        elif isinstance(message, Speak):
            self._speech.append(message.text)
        elif isinstance(message, TURN_MESSAGES):
            await self._on_turn_message(message)

    async def _on_turn_message(self, message):
        if not self._tracker.accepts(message.turn_id):
            logger.debug(f"[dialog] dropped stale {message.type} for turn {message.turn_id}")
            return
        if isinstance(message, AgentText):
            await self._speak(message.delta)
        elif isinstance(message, AgentToolStarted):
            await self._close_response()
            self._schedule_cue(message.turn_id)
        elif isinstance(message, AgentDone):
            await self._close_response()
            await report_finished(self._outbox, self._tracker.agent_done())
        else:
            await report_finished(self._outbox, self._tracker.cancel(message.turn_id))
            self._response_open = False
            if self._session.audible:
                await self.push_frame(InterruptionFrame())

    async def _speak(self, delta):
        self._tracker.agent_text()
        if not self._response_open:
            self._response_open = True
            self._tracker.response_started()
            await self.push_frame(LLMFullResponseStartFrame())
        await self.push_frame(LLMTextFrame(delta))

    async def _close_response(self):
        if self._response_open:
            self._response_open = False
            end = LLMFullResponseEndFrame()
            end.cortex_turn_id = self._tracker.active_turn_id
            await self.push_frame(end)

    def _schedule_cue(self, turn_id):
        self._tasks = [task for task in self._tasks if not task.done()]
        if self._cues is not None and self._tracker.cue_due(turn_id):
            self._tasks.append(self.create_task(self._cue_after_silence(turn_id)))

    async def _cue_after_silence(self, turn_id):
        await asyncio.sleep(self._cue_after)
        if not self._cue_due(turn_id):
            return
        pcm = await self._cues.audio_for(self._tracker.language)
        if pcm and self._cue_due(turn_id):
            self._tracker.mark_cue()
            self._session.gate.play(cue_frames(pcm, self._session.gate.sample_rate))
            logger.info(f"[dialog] cue played for turn {turn_id}")

    def _cue_due(self, turn_id):
        return self._tracker.cue_due(turn_id) and not self._session.audible

    def _idle(self):
        floor = self._session.floor
        return self._tracker.active_turn_id is None and not floor.user_turn and not self._session.audible

    async def _speak_when_idle(self):
        while True:
            await asyncio.sleep(SPEAK_POLL_SECS)
            if self._speech and self._idle():
                text = self._speech.popleft()
                logger.info(f"[dialog] speaking proactive text ({len(text)} chars)")
                await self.push_frame(TTSSpeakFrame(text, append_to_context=False))

    async def _stop_tasks(self):
        tasks, self._tasks = self._tasks, []
        for task in tasks:
            if not task.done():
                await self.cancel_task(task)
```

Replace `cortex_dialog/playback.py` with:

```python
"""Placed after the output transport, which passes frames on as their audio is played: sees
the spoken text (TTSTextFrame, sentence by sentence), the bot's start and stop, and the end of
each response (stamped by AgentBridge), which reaches here once all of its audio was played."""
from pipecat.frames.frames import BotStartedSpeakingFrame, BotStoppedSpeakingFrame, LLMFullResponseEndFrame, TTSTextFrame
from pipecat.processors.frame_processor import FrameProcessor

from cortex_dialog.turns import report_finished


class PlaybackTracker(FrameProcessor):
    def __init__(self, session, **kwargs):
        super().__init__(**kwargs)
        self._session = session
        self._tracker = session.tracker
        self._outbox = session.outbox

    async def process_frame(self, frame, direction):
        await super().process_frame(frame, direction)
        if isinstance(frame, TTSTextFrame):
            self._tracker.on_played(frame.text)
        elif isinstance(frame, BotStartedSpeakingFrame):
            self._session.floor.bot_speaking = True
            await self._outbox.send(self._tracker.bot_started())
        elif isinstance(frame, BotStoppedSpeakingFrame):
            self._session.floor.bot_speaking = False
            message, record = self._tracker.bot_stopped()
            await self._outbox.send(message)
            await report_finished(self._outbox, record)
        elif isinstance(frame, LLMFullResponseEndFrame) and hasattr(frame, "cortex_turn_id"):
            await report_finished(self._outbox, self._tracker.response_played(frame.cortex_turn_id))
        await self.push_frame(frame, direction)
```

- [ ] **Step 4: Run it to verify it passes**

Run: `Invoke-DialogTests -m pytest -q tests/test_agent_bridge.py`
Expected: 17 passed.

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/agent_bridge.py cortex_dialog/playback.py tests/test_agent_bridge.py
git commit -m "take_floor interrupts downstream only; proactive speak queue; one cue per silent tool round" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 7 (cortex-dialog): harness — streamed replies and barge-in scenarios

**Files:**
- Replace: `lib/cortex-dialog/harness/client.py`, `harness/__main__.py`
- Create: `harness/barge_in.py`
- Test: `tests/test_harness.py` (modify)

- [ ] **Step 1: Write the failing tests**

Apply to `tests/test_harness.py`:

```diff
--- a/tests/test_harness.py
+++ b/tests/test_harness.py
@@ -6,9 +6,11 @@ import pytest
 import websockets
 
 from harness import __main__ as cli
-from harness.client import REPLY, ClipResult, Framing, run_clip
+from harness.barge_in import BACKCHANNELS, BargeInResult, Microphone, build_scenarios, summarize_barge_in
+from harness.client import REPLY, ClipResult, Framing, Reply, run_clip
 from harness.clips import Clip, load_manifest, read_wav, speech_end_ms
 from harness.report import quantiles, summarize
+from tests.fakes import FakeSpeechServer
 
 
 def write_wav(path, pcm, rate=16000):
@@ -117,3 +119,37 @@ def test_run_clip_streams_leading_silence_before_the_clip_like_the_bridge():
 
     asyncio.run(go())
     assert bytes(audio) == QUIET * 10 + LOUD * 5 + QUIET * 5
+
+
+def test_a_streamed_reply_is_sent_word_by_word():
+    assert Reply("Okay, got it.", token_ms=40).deltas() == ["Okay, ", "got ", "it."]
+    assert Reply("Okay, got it.").deltas() == ["Okay, got it."]
+
+
+def test_the_microphone_sends_what_is_said_then_silence():
+    mic = Microphone()
+    mic.say(LOUD + LOUD[:100])
+    assert [mic.frame(), mic.frame(), mic.frame()] == [LOUD, LOUD[:100] + bytes(540), QUIET]
+
+
+def test_barge_in_results_count_false_and_missed_interruptions():
+    results = [BargeInResult("yeah", "backchannel", 1, False, True, 1),
+               BargeInResult("okay", "backchannel", 2, True, False, 0),
+               BargeInResult("stop", "interruption", 2, True, True, 0),
+               BargeInResult("wait", "interruption", 1, False, True, 0)]
+    assert summarize_barge_in(results) == {
+        "backchannels": 2, "falseInterruptions": ["okay"], "falseInterruptionRate": 0.5, "resumes": 1,
+        "interruptions": 2, "missedInterruptions": ["wait"], "passed": False}
+
+
+def test_scenarios_put_synthesized_backchannels_and_corpus_utterances_over_a_reply():
+    clips = [Clip("en/1.wav", "speech", "en", LOUD), Clip("en/2.wav", "speech", "en", LOUD * 2),
+             Clip("ru/1.wav", "speech", "ru", LOUD * 3), Clip("noise.wav", "non_speech", None, QUIET)]
+    with FakeSpeechServer(speech_pcm=QUIET) as server:
+        scenarios = asyncio.run(build_scenarios(clips, server.url))
+    backchannels = [scenario for scenario in scenarios if scenario.kind == "backchannel"]
+    assert len(backchannels) == sum(len(phrases) for phrases in BACKCHANNELS.values())
+    assert {scenario.prompt for scenario in scenarios} == {LOUD} and backchannels[0].overlay == QUIET
+    assert [scenario.name for scenario in scenarios if scenario.kind == "interruption"] == [
+        "interruption en/2.wav", "interruption ru/1.wav"]
+    assert server.synthesized[0] == {"engine": "kokoro", "voice": "af_heart", "text": "Yeah.", "sampleRate": 16000}
```

- [ ] **Step 2: Run them to verify they fail**

Run: `Invoke-DialogTests -m pytest -q tests/test_harness.py`
Expected: `ModuleNotFoundError: No module named 'harness.barge_in'`.

- [ ] **Step 3: Implement**

Replace `harness/client.py` with:

```python
"""Streams one clip into cortex-dialog at real-time pace, plays a fake agent, times the replies.

End of speech is the clip's last loud frame (harness.clips.speech_end_ms) on the harness clock.
Like the Bridge, which sends silence whenever the owner is quiet, the clip is framed by silence:
a second before it (Silero's volume window must fill before the VAD can start) and, after it,
longer than the silence cap, so a turn Smart Turn holds still ends on the cap, not on a timeout.
The fake agent answers every `user_turn` with a fixed reply, at once or word by word every
`token_ms` (like a streaming LLM), so end of speech -> first audio measures the turn decision,
STT, TTS and the transport, without any LLM.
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
    """The fake agent's answer: sent at once (token_ms=0) or word by word."""
    text: str = REPLY
    token_ms: int = 0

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

    @property
    def user_turns(self):
        return len(self.eos_to_turn_ms)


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


async def answer_and_time(socket, turn_id, reply, result, since_eos):
    await answer(socket, turn_id, reply)
    result.eos_to_reply_sent_ms = since_eos()


async def read_replies(socket, result, eos_at, clock, reply=Reply()):
    """Answers in a task of its own, so reply audio is timed while the answer still streams."""
    def since_eos():
        return round((clock() - eos_at) * 1000) if eos_at is not None else -1

    answers = []
    async for message in socket:
        if isinstance(message, bytes):
            if result.user_turns and result.eos_to_first_audio_ms is None:
                result.eos_to_first_audio_ms = since_eos()
            continue
        body = json.loads(message)
        if body.get("type") == "user_turn":
            result.eos_to_turn_ms.append(since_eos())
            answers.append(asyncio.create_task(answer_and_time(socket, body["turnId"], reply, result, since_eos)))
        elif body.get("type") == "turn_finished":
            result.finished_turns += 1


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

`harness/barge_in.py`:

```python
"""Barge-in scenarios: the user says something while the bot speaks a long reply.

A backchannel ("Yeah.", "Mm-hmm.") must not interrupt: the reply pauses, resumes and finishes,
and no user turn is sent for it. An interruption (a real utterance) must: `interrupted` arrives
and the utterance becomes the next user turn. Like the Bridge, the harness sends silence
whenever nothing is said, at real-time pace.
"""
import asyncio
import json
import time
from dataclasses import dataclass

import aiohttp
import websockets

from harness.client import FRAME_SECS, Reply, answer
from harness.clips import FRAME_BYTES

LONG_REPLY = ("Sure. I logged three sets of ten push-ups at sixty kilograms, and your rest timer is running "
              "for ninety seconds, so take a breath and get ready for the next set when it rings.")
BACKCHANNELS = {"en": ("Yeah.", "Mm-hmm.", "Okay.", "Uh-huh."), "ru": ("Ага.", "Угу.", "Да.")}
VOICES = {"en": ("kokoro", "af_heart"), "ru": ("silero-v5-russian", "kseniya")}
INTERRUPTIONS_PER_LANGUAGE = 3


@dataclass(frozen=True)
class Scenario:
    name: str
    kind: str
    prompt: bytes
    overlay: bytes


@dataclass
class BargeInResult:
    name: str
    kind: str
    user_turns: int = 0
    interrupted: bool = False
    finished: bool = False
    false_interrupts: int = 0

    @property
    def handled(self):
        if self.kind == "backchannel":
            return self.finished and not self.interrupted and self.user_turns == 1
        return self.interrupted and self.user_turns == 2


class Microphone:
    """20 ms frames of what is being said, silence otherwise."""

    def __init__(self):
        self._pending = bytearray()

    def say(self, pcm):
        self._pending += pcm

    def frame(self):
        chunk = bytes(self._pending[:FRAME_BYTES])
        del self._pending[:FRAME_BYTES]
        return chunk.ljust(FRAME_BYTES, b"\0")


class Conversation:
    """The fake agent's side: a long reply to the first turn, a short one to any later turn."""

    def __init__(self, socket, result, clock):
        self._socket = socket
        self._result = result
        self._clock = clock
        self._answers = []
        self.first_audio_at = None
        self.done = False

    async def read(self):
        async for message in self._socket:
            if isinstance(message, bytes):
                self.first_audio_at = self.first_audio_at or self._clock()
                continue
            await self._on_message(json.loads(message))

    async def _on_message(self, body):
        kind, result = body.get("type"), self._result
        if kind == "user_turn":
            result.user_turns += 1
            reply = Reply(LONG_REPLY) if result.user_turns == 1 else Reply("Okay.")
            self._answers.append(asyncio.create_task(answer(self._socket, body["turnId"], reply)))
        elif kind == "interrupted":
            result.interrupted = True
            result.false_interrupts = max(result.false_interrupts, body.get("falseInterrupts", 0))
        elif kind == "turn_finished":
            result.finished = result.finished or result.user_turns == 1
            result.false_interrupts = max(result.false_interrupts, body.get("falseInterrupts", 0))
            self.done = True


async def run_scenario(url, scenario, overlay_after_ms=1000, timeout_secs=30, clock=time.monotonic):
    async with websockets.connect(url, max_size=None) as socket:
        await socket.send(json.dumps({"type": "session_start", "sessionId": f"harness-{scenario.name}"}))
        result = BargeInResult(scenario.name, scenario.kind)
        conversation = Conversation(socket, result, clock)
        reader = asyncio.create_task(conversation.read())
        mic = Microphone()
        mic.say(bytes(32000) + scenario.prompt)
        started, index, said = clock(), 0, False
        while clock() - started < timeout_secs and not conversation.done:
            heard_for = clock() - conversation.first_audio_at if conversation.first_audio_at else -1
            if not said and heard_for >= overlay_after_ms / 1000:
                mic.say(scenario.overlay)
                said = True
            delay = started + index * FRAME_SECS - clock()
            if delay > 0:
                await asyncio.sleep(delay)
            await socket.send(mic.frame())
            index += 1
        reader.cancel()
        try:
            await reader
        except asyncio.CancelledError:
            pass
        return result


def summarize_barge_in(results):
    backchannels = [result for result in results if result.kind == "backchannel"]
    interruptions = [result for result in results if result.kind == "interruption"]
    false_interruptions = sorted(result.name for result in backchannels if not result.handled)
    missed = sorted(result.name for result in interruptions if not result.handled)
    return {
        "backchannels": len(backchannels),
        "falseInterruptions": false_interruptions,
        "falseInterruptionRate": round(len(false_interruptions) / len(backchannels), 3) if backchannels else None,
        "resumes": sum(result.false_interrupts for result in backchannels),
        "interruptions": len(interruptions),
        "missedInterruptions": missed,
        "passed": not false_interruptions and not missed,
    }


async def synthesize(http, tts_url, text, language):
    """16 kHz speech of a backchannel phrase from uni-voices."""
    engine, voice = VOICES[language]
    body = {"engine": engine, "voice": voice, "text": text, "sampleRate": 16000}
    async with http.post(f"{tts_url}/v1/synthesize/stream", json=body) as response:
        response.raise_for_status()
        return await response.read()


async def build_scenarios(clips, tts_url):
    """Backchannels synthesized by uni-voices over a reply to the first English speech clip, and
    the first speech clips of each language as real interruptions."""
    speech = [clip for clip in clips if clip.category == "speech"]
    prompt = next((clip for clip in speech if clip.language == "en"), speech[0])
    scenarios = []
    async with aiohttp.ClientSession() as http:
        for language, phrases in BACKCHANNELS.items():
            for phrase in phrases:
                overlay = await synthesize(http, tts_url, phrase, language)
                scenarios.append(Scenario(f"backchannel {phrase}", "backchannel", prompt.pcm, overlay))
    for language in VOICES:
        others = [clip for clip in speech if clip.language == language and clip is not prompt]
        scenarios += [Scenario(f"interruption {clip.name}", "interruption", prompt.pcm, clip.pcm)
                      for clip in others[:INTERRUPTIONS_PER_LANGUAGE]]
    return scenarios
```

Replace `harness/__main__.py` with:

```python
"""Offline latency harness for cortex-dialog (spec section 7, P0 and P2 gates).

    python -m harness --url ws://127.0.0.1:5400/v1/session \
        --manifest %LOCALAPPDATA%\\Cortex\\stt-eval-corpus\\manifest.json \
        --voice-samples %LOCALAPPDATA%\\Cortex\\voice-samples \
        --legacy-report legacy.json --barge-in --tts-url http://uni-voices:8000 --out dialog-harness.json

`--legacy-report` is `scripts/voice-turn-report.py --json` output of the legacy engine; its
endOfSpeechToTranscriptMs median is the baseline. `--barge-in` also runs the backchannel and
interruption scenarios (harness.barge_in). Exit code 0: gate passed, 1: failed.
"""
import argparse
import asyncio
import json
import sys
from pathlib import Path

from harness.barge_in import build_scenarios, run_scenario, summarize_barge_in
from harness.client import run_clip
from harness.clips import load_manifest, load_voice_samples, speech_end_ms
from harness.report import summarize


def legacy_median(args):
    if args.legacy_ms is not None:
        return args.legacy_ms
    if args.legacy_report:
        report = json.loads(Path(args.legacy_report).read_text(encoding="utf-8"))
        return report["endOfSpeechToTranscriptMs"]["median"]
    return None


def load_clips(args):
    clips = []
    if args.manifest:
        clips += load_manifest(args.manifest)
    if args.voice_samples:
        clips += load_voice_samples(args.voice_samples)
    return clips


async def run_all(url, clips):
    results = []
    for clip in clips:
        result = await run_clip(url, clip, speech_end_ms(clip.pcm))
        print(f"{clip.name}: turns={result.user_turns} eosToTurnMs={result.eos_to_turn_ms} "
              f"eosToFirstAudioMs={result.eos_to_first_audio_ms}", file=sys.stderr)
        results.append(result)
    return results


async def run_barge_ins(url, clips, tts_url):
    results = []
    for scenario in await build_scenarios(clips, tts_url):
        result = await run_scenario(url, scenario)
        print(f"{scenario.name}: handled={result.handled} interrupted={result.interrupted} "
              f"userTurns={result.user_turns} resumes={result.false_interrupts}", file=sys.stderr)
        results.append(result)
    return results


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--url", default="ws://127.0.0.1:5400/v1/session")
    parser.add_argument("--manifest")
    parser.add_argument("--voice-samples")
    parser.add_argument("--legacy-report")
    parser.add_argument("--legacy-ms", type=int)
    parser.add_argument("--barge-in", action="store_true")
    parser.add_argument("--tts-url", default="http://uni-voices:8000")
    parser.add_argument("--out")
    args = parser.parse_args(argv)
    clips = load_clips(args)
    if not clips:
        parser.error("no clips: pass --manifest and/or --voice-samples")
    report = summarize(asyncio.run(run_all(args.url, clips)), legacy_median(args))
    if args.barge_in:
        report["bargeIn"] = summarize_barge_in(asyncio.run(run_barge_ins(args.url, clips, args.tts_url)))
        report["gatePassed"] = report["gatePassed"] and report["bargeIn"]["passed"]
    text = json.dumps(report, indent=2, ensure_ascii=False)
    print(text)
    if args.out:
        Path(args.out).write_text(text + "\n", encoding="utf-8")
    return 0 if report["gatePassed"] else 1


if __name__ == "__main__":
    sys.exit(main())
```

- [ ] **Step 4: Run the tests to verify they pass**

Run: `Invoke-DialogTests -m pytest -q tests/test_harness.py`
Expected: 13 passed.

- [ ] **Step 5: Commit**

```powershell
git add harness tests/test_harness.py
git commit -m "Harness: word-by-word replies, backchannel and interruption scenarios, barge-in gate" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 8 (cortex-dialog): pipeline wiring, the process-wide cue cache, end-to-end tests

**Files:**
- Replace: `lib/cortex-dialog/cortex_dialog/pipeline.py`
- Modify: `cortex_dialog/app.py`
- Test (replace): `tests/test_end_to_end.py`

- [ ] **Step 1: Write the failing end-to-end tests**

Replace `tests/test_end_to_end.py` with:

```python
"""End to end: the real app (Silero VAD, Smart Turn v3, Pipecat transport) on a real WebSocket,
with fake cortex-stt / cortex-uni-voices and the harness client playing the Bridge."""
import asyncio
import socket
import threading
import time
from contextlib import contextmanager
from pathlib import Path

import pytest
import uvicorn

from cortex_dialog.app import create_app
from cortex_dialog.config import DialogConfig
from harness.barge_in import Scenario, run_scenario
from harness.client import REPLY, Reply, run_clip
from harness.clips import FRAME_BYTES, Clip, read_wav, speech_end_ms
from tests.fakes import FakeSpeechServer

FIXTURES = Path(__file__).parent / "fixtures"
LONG_FIRST_SENTENCE = ("Okay, I logged three sets of ten push ups at sixty kilograms, and your rest timer "
                       "is running now. Done.")


def free_port():
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        return probe.getsockname()[1]


@contextmanager
def serve(config):
    port = free_port()
    server = uvicorn.Server(uvicorn.Config(create_app(config), host="127.0.0.1", port=port, log_level="warning"))
    thread = threading.Thread(target=server.run, daemon=True)
    thread.start()
    deadline = time.monotonic() + 30
    while not server.started and time.monotonic() < deadline:
        time.sleep(0.05)
    yield f"ws://127.0.0.1:{port}/v1/session"
    server.should_exit = True
    thread.join(timeout=10)


@pytest.fixture(scope="module")
def speech():
    with FakeSpeechServer() as server:
        yield server


@pytest.fixture(scope="module")
def dialog_url(speech):
    with serve(DialogConfig(stt_url=speech.url, tts_url=speech.url)) as url:
        yield url


@pytest.fixture(scope="module")
def sentence_only_url(speech):
    with serve(DialogConfig(stt_url=speech.url, tts_url=speech.url, clause_min_chars=10_000)) as url:
        yield url


@pytest.fixture(scope="module")
def slow_speech():
    """Every synthesized chunk is 1.5 s of audio, so the reply is still playing when the user talks."""
    with FakeSpeechServer(speech_pcm=bytes(144_000)) as server:
        yield server


@pytest.fixture(scope="module")
def barge_in_url(slow_speech):
    with serve(DialogConfig(stt_url=slow_speech.url, tts_url=slow_speech.url)) as url:
        yield url


def fixture_clip(name, category="speech"):
    return Clip(name, category, None, read_wav(FIXTURES / name))


def run_fixture(url, name, category="speech", reply=Reply()):
    clip = fixture_clip(name, category)
    return asyncio.run(run_clip(url, clip, speech_end_ms(clip.pcm), reply=reply))


@pytest.mark.parametrize("name", ["speech_en.wav", "speech_ru.wav"])
def test_a_spoken_sentence_is_one_user_turn_and_the_reply_is_spoken(dialog_url, speech, name):
    result = run_fixture(dialog_url, name)
    assert result.user_turns == 1 and result.finished_turns == 1
    assert 0 < result.eos_to_turn_ms[0] < 4000
    assert result.eos_to_first_audio_ms is not None and result.eos_to_first_audio_ms >= result.eos_to_turn_ms[0]
    assert {"engine": "kokoro", "voice": "af_heart", "text": REPLY, "sampleRate": 48000} in speech.synthesized


def test_noise_is_not_a_user_turn(dialog_url):
    assert run_fixture(dialog_url, "noise_pink.wav", "non_speech").user_turns == 0


def test_the_first_clause_is_spoken_before_the_first_sentence_has_streamed_in(dialog_url, sentence_only_url, speech):
    reply = Reply(LONG_FIRST_SENTENCE, token_ms=60)
    clause_first = run_fixture(dialog_url, "speech_en.wav", reply=reply)
    assert "Okay, I logged three sets of ten push ups at sixty kilograms," in [
        body["text"] for body in speech.synthesized]
    sentence_first = run_fixture(sentence_only_url, "speech_en.wav", reply=reply)
    first_audio = clause_first.eos_to_first_audio_ms - clause_first.eos_to_turn_ms[0]
    sentence_audio = sentence_first.eos_to_first_audio_ms - sentence_first.eos_to_turn_ms[0]
    print(f"first audio after the turn: clause-first {first_audio} ms, sentence-first {sentence_audio} ms")
    assert first_audio + 250 <= sentence_audio


def backchannel_pcm():
    """About 0.4 s: the first word of the English fixture."""
    pcm = read_wav(FIXTURES / "speech_en.wav")
    return pcm[27 * FRAME_BYTES:46 * FRAME_BYTES]


def test_a_backchannel_pauses_the_reply_which_resumes_and_finishes(barge_in_url, slow_speech):
    slow_speech.transcript = "Yeah."
    scenario = Scenario("yeah", "backchannel", read_wav(FIXTURES / "speech_en.wav"), backchannel_pcm())
    try:
        result = asyncio.run(run_scenario(barge_in_url, scenario))
    finally:
        slow_speech.transcript = "Log three sets of ten push ups."
    assert result.handled and result.false_interrupts == 1


def test_a_real_utterance_over_the_reply_interrupts_it_and_becomes_the_next_turn(barge_in_url):
    speech = read_wav(FIXTURES / "speech_en.wav")
    result = asyncio.run(run_scenario(barge_in_url, Scenario("stop", "interruption", speech, speech)))
    assert result.handled and result.interrupted and result.user_turns == 2
```

- [ ] **Step 2: Run them to verify they fail**

Run: `Invoke-DialogTests -m pytest -q tests/test_end_to_end.py`
Expected: errors/failures — `create_app` still builds the P0 pipeline (`AgentBridge(tracker, outbox)` → `TypeError` at session start, no `user_turn`).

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
from pipecat.turns.user_stop import TurnAnalyzerUserTurnStopStrategy
from pipecat.turns.user_turn_processor import UserTurnProcessor
from pipecat.turns.user_turn_strategies import UserTurnStrategies

from cortex_dialog.agent_bridge import AgentBridge
from cortex_dialog.barge_in import BargeIn, BargeInMonitor, BargeInPolicy
from cortex_dialog.outbox import Outbox
from cortex_dialog.playback import PlaybackTracker
from cortex_dialog.playback_gate import PlaybackGate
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
    """Silero VAD starts a turn without interrupting the bot: BargeIn decides interruptions."""
    strategies = UserTurnStrategies(
        start=[VADUserTurnStartStrategy(enable_interruptions=False)],
        stop=[TurnAnalyzerUserTurnStopStrategy(turn_analyzer=smart_turn)])
    return UserTurnProcessor(user_turn_strategies=strategies, user_turn_stop_timeout=config.silence_cap_secs + 2.0)


def build_vad(config):
    params = VADParams(confidence=config.vad_confidence, start_secs=config.vad_start_secs,
                       stop_secs=config.vad_stop_secs)
    return VADProcessor(vad_analyzer=SileroVADAnalyzer(params=params))


def build_barge_in(config, session, bridge):
    policy = BargeInPolicy(window_secs=config.barge_in_window_secs, min_words=config.barge_in_min_words,
                           min_speech_secs=config.barge_in_min_speech_secs)
    return BargeIn(policy, session, bridge.take_floor)


def build_worker(websocket, config, http, cues=None):
    transport = build_transport(websocket, config)
    session = Session(TurnTracker(), Outbox(),
                      PlaybackGate(sample_rate=config.out_sample_rate, lead_secs=config.playback_lead_secs))
    bridge = AgentBridge(session, cues=cues, cue_after_secs=config.cue_after_secs)
    barge_in = build_barge_in(config, session, bridge)
    collector = TranscriptCollector()
    smart_turn = build_smart_turn(config)
    turns = build_turn_processor(config, smart_turn)
    UserTurnEmitter(collector, session, barge_in, smart_turn).attach(turns)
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

Apply to `cortex_dialog/app.py`:

```diff
--- a/cortex_dialog/app.py
+++ b/cortex_dialog/app.py
@@ -16,7 +16,9 @@ from pipecat.audio.vad.silero import SileroVADAnalyzer
 from pipecat.workers.runner import WorkerRunner
 
 from cortex_dialog.config import DialogConfig
+from cortex_dialog.cues import CueCache
 from cortex_dialog.pipeline import build_worker
+from cortex_dialog.tts import TtsClient
 
 VERSION = json.loads((Path(__file__).resolve().parent.parent / "version.json").read_text())["version"]
 
@@ -38,6 +40,8 @@ def create_app(config=None, log_level="INFO"):
         LocalSmartTurnAnalyzerV3()
         async with aiohttp.ClientSession() as http:
             app.state.http = http
+            tts = TtsClient(http, config.tts_url, config.out_sample_rate, config.voice_for, config.tts_timeout_secs)
+            app.state.cues = CueCache(tts.synthesize)
             yield
 
     app = FastAPI(lifespan=lifespan)
@@ -53,7 +57,7 @@ def create_app(config=None, log_level="INFO"):
         logger.info("[dialog] session connected")
         try:
             runner = WorkerRunner(handle_sigint=False)
-            await runner.add_workers(build_worker(websocket, config, app.state.http))
+            await runner.add_workers(build_worker(websocket, config, app.state.http, app.state.cues))
             await runner.run()
         finally:
             sessions["active"] -= 1
```

- [ ] **Step 4: Run the whole suite and the source checks**

```powershell
Invoke-DialogTests -m pytest -q -s tests/test_end_to_end.py
Invoke-DialogTests -m pytest -q
Invoke-DialogTests scripts/source_quality.py check
```

Expected: the end-to-end run prints `first audio after the turn: clause-first ~700 ms, sentence-first ~1200 ms` (the test asserts ≥ 250 ms apart) and logs `[dialog] backchannel over the reply: playback resumed`; the suite reports **129 passed**; `Source quality: … 0 errors`.

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/pipeline.py cortex_dialog/app.py tests/test_end_to_end.py
git commit -m "Wire barge-in, playback gate, clause-first TTS and cues into the session pipeline" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 9 (cortex-dialog): README, image smoke test, PR, merge, release, parent pointer

**Files:**
- Modify: `lib/cortex-dialog/README.md`
- Parent: `lib/cortex-dialog` (gitlink)

- [ ] **Step 1: Update the README**

In `README.md`, replace the protocol table and everything from `## Configuration (environment)` up to `## Tests` with:

````markdown
| Direction | Message |
|---|---|
| Bridge → dialog | `session_start {sessionId, language?}`, `session_end`, `agent_text {turnId, delta}`, `agent_done {turnId}`, `agent_tool_started {turnId}`, `speak {id, text, language}`, `cancel {turnId}` |
| dialog → Bridge | `user_started_speaking`, `user_stopped_speaking`, `user_turn {turnId, text, language, preemptive, audioMs, eosToTurnMs, sttMs, vadStopMs, smartTurnMs, pTurn, speechStartMs, speechEndMs}`, `bot_started_speaking {turnId}`, `bot_stopped_speaking {turnId, playedText, interrupted}`, `turn_finished {turnId, cue, falseInterrupts}`, `interrupted {turnId, playedText, cue, falseInterrupts}`, `turn_confirmed` / `turn_resumed` (P3) |

Messages for any turn but the active one are dropped. `speechStartMs`/`speechEndMs` locate the
turn's speech in the session's input audio (ms since the connection opened), so the Bridge can cut
the turn's audio out for speaker verification. `speak` is played once no user turn is open, no
agent turn is active and nothing plays; the voice is chosen by script.

## Configuration (environment)

`DIALOG_STT_URL` (`http://stt:8000`), `DIALOG_TTS_URL` (`http://uni-voices:8000`),
`DIALOG_TTS_VOICE_EN` (`kokoro:af_heart`), `DIALOG_TTS_VOICE_RU` (`silero-v5-russian:kseniya`),
`DIALOG_VAD_START_SECS` / `DIALOG_VAD_STOP_SECS` (0.2), `DIALOG_VAD_CONFIDENCE` (0.7),
`DIALOG_SILENCE_CAP_SECS` (2.5), `DIALOG_STT_TIMEOUT_SECS` (10), `DIALOG_TTS_TIMEOUT_SECS` (30),
`DIALOG_OUT_SAMPLE_RATE` (48000), `DIALOG_TURN_HOLD_SECS` (0.6), `DIALOG_TURN_UNSURE_HOLD_SECS` (0.9),
`DIALOG_TURN_SURE_PROBABILITY` (0.9), `DIALOG_BARGE_IN_WINDOW_SECS` (1.5), `DIALOG_BARGE_IN_MIN_WORDS` (2),
`DIALOG_BARGE_IN_MIN_SPEECH_SECS` (0.7), `DIALOG_PLAYBACK_LEAD_SECS` (0.2), `DIALOG_CUE_AFTER_SECS` (1.5),
`DIALOG_CLAUSE_MIN_CHARS` (30). Do not set `PIPECAT_ALLOWED_ORIGINS`: the Bridge sends no Origin.

Turn end: Smart Turn judges each pause once the VAD stops (0.2 s of silence). A complete verdict
ends the turn after the hold (silence after the VAD stop: 0.6 s, or 0.9 s when the probability is
below 0.9), so a speaker resuming after a short mid-utterance pause stays in one turn; STT runs
during the hold. An incomplete verdict waits for the silence cap. A hold of 0 is Pipecat's
behaviour (end as soon as the transcript is back).

Interruptions: speech over the reply pauses it (`PlaybackGate`, audio kept ≤ 0.2 s ahead of real
time). Two transcribed words, or 0.7 s of speech, interrupt it; otherwise it resumes after 1.5 s
(or when that user turn ends) and the backchannel is not sent as a turn. Speech while nothing
plays interrupts an active turn at once.

Replies: the first chunk of each response is spoken at a clause mark once it has 30 characters,
then sentence by sentence. A tool round that has said nothing for 1.5 s gets one short cue,
synthesized once per process and cached.

Logs are content-free at INFO: one `[dialog-turn]` line per turn with its timings, `cue` and
`falseInterrupts`.
````

In `## Offline latency harness`, append:

```markdown
`--barge-in` (with `--tts-url`) also plays backchannels synthesized by uni-voices ("Yeah.", "Mm-hmm.",
"Okay.", "Uh-huh.", "Ага.", "Угу.", "Да.") and three corpus utterances per language over a long reply,
and reports `bargeIn` (false and missed interruptions); the gate then also needs none of either.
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
git commit -m "docs: P2 protocol, settings, interruptions, clause-first replies, harness barge-in" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
git push -u origin feat/p2-production-engine
gh pr create -R yury-opolev/cortex-dialog --base main --head feat/p2-production-engine --title "P2 production engine: barge-in pause/resume, speak, cues, clause-first TTS" --body "cortex-dialog P2 for cortex-agent natural voice dialog (spec 2026-12-21 sections 4.1-4.4, 6, 7): backchannel-aware interruptions with pause/resume, proactive speak, cached tool-round cue, clause-first TTS, turn audio positions and stage timings, 2.5 s silence cap, harness barge-in scenarios."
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
git commit -m "chore(dialog): bump cortex-dialog (P2 production engine)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

Expected: `git submodule status lib/cortex-dialog` shows the merge commit without `+`.

---

### Task 10: voice-turn-report — the P2 `[voice-turn]` fields

**Files:**
- Modify: `scripts/voice-turn-report.py`
- Test: `tests/voice_report/test_voice_turn_report.py`

- [ ] **Step 1: Write the failing test**

Apply to `tests/voice_report/test_voice_turn_report.py`:

```diff
--- a/tests/voice_report/test_voice_turn_report.py
+++ b/tests/voice_report/test_voice_turn_report.py
@@ -112,11 +112,28 @@ def test_pipecat_voice_turn_lines_are_summarized_on_their_own():
     turns, barge_ins = report.build_turns(events)
     summary = report.summarize(turns, barge_ins, 0, report.pipecat_turns(events))
     assert len(turns) == 1
-    assert summary["pipecat"] == {
-        "turns": 2,
-        "endOfSpeechToUserTurnMs": {"n": 2, "median": 420, "p90": 420},
-        "endOfSpeechToFirstAudioMs": {"n": 1, "median": 2300, "p90": 2300},
-        "toolTurnEndOfSpeechToFirstAudioMs": {"n": 1, "median": 2300, "p90": 2300},
-        "sttMs": {"n": 2, "median": 310, "p90": 310},
-        "interruptedPct": 50.0,
-    }
+    pipecat = summary["pipecat"]
+    assert (pipecat["turns"], pipecat["dispatched"], pipecat["rejectedTurns"]) == (2, 2, 0)
+    assert pipecat["endOfSpeechToUserTurnMs"] == {"n": 2, "median": 420, "p90": 420}
+    assert pipecat["endOfSpeechToFirstAudioMs"] == {"n": 1, "median": 2300, "p90": 2300}
+    assert pipecat["toolTurnEndOfSpeechToFirstAudioMs"] == {"n": 1, "median": 2300, "p90": 2300}
+    assert pipecat["sttMs"] == {"n": 2, "median": 310, "p90": 310}
+    assert pipecat["interruptedPct"] == 50.0 and pipecat["vadStopMs"]["n"] == 0
+
+
+P2_TURN = (f"2026-12-28 10:00:01.000 +01:00 {CHANNEL} [voice-turn] turn=ef56 engine=pipecat eosToTurnMs=820 "
+           "vadStopMs=210 smartTurnMs=35 pTurn=0.97 sttMs=300 dispatchMs=860 agentFirstTextMs=1500 firstAudioMs=1700 "
+           "toolRound=true cue=true interrupted=false falseInterrupt=1 outcome=dispatched")
+REJECTED_TURN = (f"2026-12-28 10:00:05.000 +01:00 {CHANNEL} [voice-turn] turn=ab90 engine=pipecat eosToTurnMs=800 "
+                 "vadStopMs=200 smartTurnMs=30 pTurn=-1 sttMs=280 dispatchMs=-1 agentFirstTextMs=-1 firstAudioMs=-1 "
+                 "toolRound=false cue=false interrupted=false falseInterrupt=0 outcome=rejected")
+
+
+def test_p2_voice_turn_lines_add_stage_timings_cues_false_interruptions_and_rejections():
+    events = report.read_events([P2_TURN, REJECTED_TURN], report.parse_bridge_line)
+    pipecat = report.summarize_pipecat(report.pipecat_turns(events))
+    assert (pipecat["turns"], pipecat["dispatched"], pipecat["rejectedTurns"]) == (2, 1, 1)
+    assert pipecat["vadStopMs"] == {"n": 2, "median": 200, "p90": 210}
+    assert pipecat["smartTurnMs"]["median"] == 30 and pipecat["dispatchMs"]["median"] == 860
+    assert pipecat["toolTurnCuePct"] == 100.0
+    assert (pipecat["falseInterruptions"], pipecat["falseInterruptionsPer50Turns"]) == (1, 50.0)
```

- [ ] **Step 2: Run it to verify it fails**

Run: `python -m pytest -q tests\voice_report`
Expected: 2 failed (`KeyError: 'dispatched'`; the P2 line does not match the P0 pattern, so `turns == 0`).

- [ ] **Step 3: Implement**

Apply to `scripts/voice-turn-report.py`:

```diff
--- a/scripts/voice-turn-report.py
+++ b/scripts/voice-turn-report.py
@@ -33,9 +33,11 @@ BRIDGE_PATTERNS = (
     ("audio", re.compile(r"voice-out: sentence synthesized .*? in (?P<synth>\d+) ms \(audio \d+ ms\)")),
     ("barge_in", re.compile(r"voice-out: barge-in stop")),
     ("voice_turn", re.compile(r"\[voice-turn\] turn=(?P<turn>\S+) engine=pipecat eosToTurnMs=(?P<eos>-?\d+) "
+                              r"(?:vadStopMs=(?P<vad>-?\d+) smartTurnMs=(?P<smart>-?\d+) pTurn=(?P<pturn>-?[\d.]+) )?"
                               r"sttMs=(?P<stt>-?\d+) dispatchMs=(?P<dispatch>-?\d+) agentFirstTextMs=(?P<text>-?\d+) "
                               r"firstAudioMs=(?P<audio>-?\d+) toolRound=(?P<tool>true|false) "
-                              r"interrupted=(?P<interrupted>true|false)")),
+                              r"(?:cue=(?P<cue>true|false) )?interrupted=(?P<interrupted>true|false)"
+                              r"(?: falseInterrupt=(?P<false>\d+) outcome=(?P<outcome>\w+))?")),
 )
 AGENT_PATTERNS = (
     ("enqueued", re.compile(r"Message enqueued for discord-voice\S*: correlationId=(?P<corr>\w+)")),
@@ -238,20 +240,35 @@ def pipecat_turns(events):
 
 
 def _ms(values):
-    return quantiles([int(value) for value in values if int(value) >= 0])
+    return quantiles([int(value) for value in values if value is not None and int(value) >= 0])
+
+
+def _count(turns, field, value):
+    return sum(1 for turn in turns if turn.get(field) == value)
 
 
 def summarize_pipecat(voice_turns):
-    """Spec section 2 metrics of the Pipecat engine, from its own per-turn timing lines."""
-    tool = [turn for turn in voice_turns if turn["tool"] == "true"]
-    interrupted = sum(1 for turn in voice_turns if turn["interrupted"] == "true")
+    """Spec section 2 and 7 metrics of the Pipecat engine, from its own per-turn timing lines.
+    P0 lines lack the vad/smart turn/cue/false interruption/outcome fields; they count as dispatched."""
+    dispatched = [turn for turn in voice_turns if turn.get("outcome", "dispatched") == "dispatched"]
+    tool = [turn for turn in dispatched if turn["tool"] == "true"]
+    false_interrupts = sum(int(turn.get("false", 0)) for turn in dispatched)
     return {
         "turns": len(voice_turns),
+        "dispatched": len(dispatched),
+        "rejectedTurns": _count(voice_turns, "outcome", "rejected"),
         "endOfSpeechToUserTurnMs": _ms(turn["eos"] for turn in voice_turns),
-        "endOfSpeechToFirstAudioMs": _ms(turn["audio"] for turn in voice_turns),
-        "toolTurnEndOfSpeechToFirstAudioMs": _ms(turn["audio"] for turn in tool),
+        "vadStopMs": _ms(turn.get("vad") for turn in voice_turns),
+        "smartTurnMs": _ms(turn.get("smart") for turn in voice_turns),
         "sttMs": _ms(turn["stt"] for turn in voice_turns),
-        "interruptedPct": _share(interrupted, len(voice_turns)),
+        "dispatchMs": _ms(turn["dispatch"] for turn in dispatched),
+        "agentFirstTextMs": _ms(turn["text"] for turn in dispatched),
+        "endOfSpeechToFirstAudioMs": _ms(turn["audio"] for turn in dispatched),
+        "toolTurnEndOfSpeechToFirstAudioMs": _ms(turn["audio"] for turn in tool),
+        "toolTurnCuePct": _share(_count(tool, "cue", "true"), len(tool)),
+        "interruptedPct": _share(_count(dispatched, "interrupted", "true"), len(dispatched)),
+        "falseInterruptions": false_interrupts,
+        "falseInterruptionsPer50Turns": round(50 * false_interrupts / len(dispatched), 2) if dispatched else None,
     }
 
 
```

- [ ] **Step 4: Run it to verify it passes**

Run: `python -m pytest -q tests\voice_report; python scripts\source_quality.py check`
Expected: `12 passed`; `0 errors`. (Medians use the script's nearest-rank rule: of two values the lower is the median.)

- [ ] **Step 5: Commit**

```powershell
git add scripts/voice-turn-report.py tests/voice_report/test_voice_turn_report.py
git commit -m "voice-turn-report: P2 stage timings, cue share, false interruptions per 50 turns, rejected turns" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 11: C# protocol fields

**Files:**
- Modify: `src/Cortex.Contained.Channels.Discord/Dialog/DialogMessages.cs`
- Test: `tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogClientTests.cs`

- [ ] **Step 1: Write the failing test**

Apply to `DialogClientTests.cs`:

```diff
--- a/tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogClientTests.cs
+++ b/tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogClientTests.cs
@@ -17,12 +17,16 @@ public sealed class DialogClientTests
     [Fact]
     public void Parse_ReadsTheSidecarsUserTurn()
     {
-        const string json = """{"type":"user_turn","turnId":"t1","text":"Log a set.","language":"en","preemptive":false,"audioMs":900,"eosToTurnMs":380,"sttMs":250}""";
+        const string json = """{"type":"user_turn","turnId":"t1","text":"Log a set.","language":"en","preemptive":false,"audioMs":900,"eosToTurnMs":380,"sttMs":250,"vadStopMs":210,"smartTurnMs":35,"pTurn":0.97,"speechStartMs":4200,"speechEndMs":5100}""";
 
         var message = DialogClient.Parse(Encoding.UTF8.GetBytes(json));
 
         Assert.Equal(
-            new UserTurnMessage { TurnId = "t1", Text = "Log a set.", Language = "en", AudioMs = 900, EosToTurnMs = 380, SttMs = 250 },
+            new UserTurnMessage
+            {
+                TurnId = "t1", Text = "Log a set.", Language = "en", AudioMs = 900, EosToTurnMs = 380, SttMs = 250,
+                VadStopMs = 210, SmartTurnMs = 35, PTurn = 0.97, SpeechStartMs = 4200, SpeechEndMs = 5100,
+            },
             message);
     }
 
```

- [ ] **Step 2: Run it to verify it fails**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~DialogClientTests"`
Expected: build error `CS0117: 'UserTurnMessage' does not contain a definition for 'VadStopMs'`.

- [ ] **Step 3: Implement**

Apply to `DialogMessages.cs`:

```diff
--- a/src/Cortex.Contained.Channels.Discord/Dialog/DialogMessages.cs
+++ b/src/Cortex.Contained.Channels.Discord/Dialog/DialogMessages.cs
@@ -54,6 +54,21 @@ internal sealed record UserTurnMessage : DialogMessage
     public int EosToTurnMs { get; init; }
 
     public int SttMs { get; init; }
+
+    /// <summary>End of speech → the VAD's stop (ms), -1 when unknown.</summary>
+    public int VadStopMs { get; init; } = -1;
+
+    /// <summary>Smart Turn's inference time for the last pause (ms), -1 when it did not judge one.</summary>
+    public int SmartTurnMs { get; init; } = -1;
+
+    /// <summary>Smart Turn's probability that the turn was complete at the last pause, -1 when unknown.</summary>
+    public double PTurn { get; init; } = -1;
+
+    /// <summary>Where the turn's speech starts in the session's input audio (ms since the connection opened).</summary>
+    public int SpeechStartMs { get; init; }
+
+    /// <summary>Where the turn's speech ends in the session's input audio (ms since the connection opened).</summary>
+    public int SpeechEndMs { get; init; }
 }
 
 /// <summary>dialog → Bridge: a preemptive turn was confirmed (P3).</summary>
@@ -77,13 +92,13 @@ internal sealed record BotStartedSpeakingMessage(string? TurnId) : DialogMessage
 /// <summary>dialog → Bridge: reply audio stopped.</summary>
 internal sealed record BotStoppedSpeakingMessage(string? TurnId, string PlayedText, bool Interrupted) : DialogMessage;
 
-/// <summary>dialog → Bridge: the reply was fully played (or had nothing to play); the turn is over.</summary>
-internal sealed record TurnFinishedMessage(string TurnId) : DialogMessage;
+/// <summary>dialog → Bridge: the reply was fully played (or had nothing to play); the turn is over. <see cref="Cue"/>: a tool-round cue was played; <see cref="FalseInterrupts"/>: backchannels the reply resumed after.</summary>
+internal sealed record TurnFinishedMessage(string TurnId, bool Cue = false, int FalseInterrupts = 0) : DialogMessage;
 
 /// <summary>dialog → Bridge: the user took the floor during the turn; <see cref="PlayedText"/> is what they heard.</summary>
-internal sealed record InterruptedMessage(string TurnId, string PlayedText) : DialogMessage;
+internal sealed record InterruptedMessage(string TurnId, string PlayedText, bool Cue = false, int FalseInterrupts = 0) : DialogMessage;
 
-/// <summary>Bridge → dialog: proactive speech, queued while the user talks (P2).</summary>
+/// <summary>Bridge → dialog: proactive speech, played once the user is not talking and no reply plays.</summary>
 internal sealed record SpeakMessage(string Id, string Text, string? Language) : DialogMessage;
 
 /// <summary>Bridge → dialog: abort the turn (e.g. transport loss).</summary>
```

- [ ] **Step 4: Run it to verify it passes**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~DialogClientTests"`
Expected: all pass (the round-trip test covers the new optional record parameters).

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Channels.Discord/Dialog/DialogMessages.cs tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogClientTests.cs
git commit -m "feat(voice): dialog protocol fields for turn audio, stage timings, cue and false interruptions" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 12: turn audio buffer, turn state with the bounded discard latch, reconnect plan

**Files:**
- Create: `src/Cortex.Contained.Channels.Discord/Dialog/TurnAudioBuffer.cs`, `Dialog/DialogTurnState.cs`, `Dialog/DialogOutage.cs`
- Test: `tests/Cortex.Contained.Channels.Discord.Tests/Dialog/TurnAudioBufferTests.cs`, `DialogTurnStateTests.cs`, `DialogOutageTests.cs`

- [ ] **Step 1: Write the failing tests**

`TurnAudioBufferTests.cs`:

```csharp
using Cortex.Contained.Channels.Discord.Dialog;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class TurnAudioBufferTests
{
    private static byte[] Frames(int count, byte value) => Enumerable.Repeat(value, count * MicrophonePump.DialogFrameBytes).ToArray();

    [Fact]
    public void Slice_ReturnsTheTurnsAudioWithAMarginOnBothSides()
    {
        var buffer = new TurnAudioBuffer();
        buffer.Append(Frames(50, 0));
        buffer.Append(Frames(50, 7));
        buffer.Append(Frames(50, 0));

        var pcm = buffer.Slice(startMs: 1000, endMs: 2000);

        Assert.Equal((1000 + 600) * TurnAudioBuffer.BytesPerMs, pcm.Length);
        Assert.Equal(1000 * TurnAudioBuffer.BytesPerMs, pcm.Count(b => b == 7));
    }

    [Fact]
    public void Slice_IsClippedToWhatWasSent()
    {
        var buffer = new TurnAudioBuffer();
        buffer.Append(Frames(10, 3));

        Assert.Equal(200 * TurnAudioBuffer.BytesPerMs, buffer.Slice(startMs: 100, endMs: 5000).Length);
        Assert.Empty(buffer.Slice(startMs: 900, endMs: 1000));
    }

    [Fact]
    public void Slice_KeepsOnlyTheLastThirtySeconds()
    {
        var buffer = new TurnAudioBuffer();
        buffer.Append(Frames(500, 1));
        buffer.Append(Frames(1500, 2));

        var pcm = buffer.Slice(startMs: 0, endMs: 40_000);

        Assert.Equal((int)TurnAudioBuffer.Capacity.TotalMilliseconds * TurnAudioBuffer.BytesPerMs, pcm.Length);
        Assert.All(pcm, b => Assert.Equal(2, b));
    }

    [Fact]
    public void Reset_StartsThePositionsOfANewConnectionAtZero()
    {
        var buffer = new TurnAudioBuffer();
        buffer.Append(Frames(100, 1));
        buffer.Reset();
        buffer.Append(Frames(10, 9));

        Assert.All(buffer.Slice(startMs: 0, endMs: 200), b => Assert.Equal(9, b));
    }
}
```

`DialogTurnStateTests.cs`:

```csharp
using Cortex.Contained.Channels.Discord.Dialog;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class DialogTurnStateTests
{
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));

    private DialogTurnState WithTurn(string id = "t1")
    {
        var state = new DialogTurnState(this.time);
        state.Begin(id);
        return state;
    }

    [Fact]
    public void AgentOutput_BelongsToTheCurrentTurn()
    {
        var state = this.WithTurn();

        Assert.Equal("t1", state.OnText());
        Assert.Equal("t1", state.OnSegmentEnd());
        Assert.Equal("t1", state.OnDone());
        Assert.Null(new DialogTurnState(this.time).OnText());
    }

    [Fact]
    public void Interrupt_WhileTheAgentStreams_Aborts()
    {
        var state = this.WithTurn();
        state.OnText();

        Assert.Equal(InterruptAction.Abort, state.Interrupt("t1"));
        Assert.Null(state.CurrentTurnId);
        Assert.Equal(InterruptAction.Stale, state.Interrupt("t1"));
    }

    [Fact]
    public void Interrupt_AfterTheAgentFinished_OnlyRecords()
    {
        var state = this.WithTurn();
        state.OnDone();

        Assert.Equal(InterruptAction.None, state.Interrupt("t1"));
    }

    [Fact]
    public void Interrupt_DuringAToolRound_DiscardsUntilTheOldGenerationCompletes()
    {
        var state = this.WithTurn();
        state.OnSegmentEnd();

        Assert.Equal(InterruptAction.Discard, state.Interrupt("t1"));
        state.Begin("t2");
        Assert.Null(state.OnText());
        Assert.Null(state.OnDone());
        Assert.Equal("t2", state.OnText());
        Assert.Equal("t2", state.OnDone());
    }

    [Fact]
    public void Discarding_EndsOnItsOwnAfterTheLimit_WhenTheCompletionIsLost()
    {
        var state = this.WithTurn();
        state.OnSegmentEnd();
        state.Interrupt("t1");
        state.Begin("t2");

        this.time.Advance(DialogTurnState.DiscardLimit);

        Assert.Equal("t2", state.OnText());
    }

    [Fact]
    public void EndTurn_KeepsDiscarding_Clear_DropsEverything()
    {
        var state = this.WithTurn();
        state.OnSegmentEnd();
        state.Interrupt("t1");
        state.Begin("t2");

        Assert.Equal("t2", state.EndTurn());
        state.Begin("t3");
        Assert.Null(state.OnText());

        state.Clear();
        state.Begin("t4");
        Assert.Equal("t4", state.OnText());
    }

    [Fact]
    public void Finish_EndsOnlyTheCurrentTurn()
    {
        var state = this.WithTurn();

        Assert.False(state.Finish("t0"));
        Assert.True(state.Finish("t1"));
        Assert.Null(state.CurrentTurnId);
    }
}
```

`DialogOutageTests.cs`:

```csharp
using Cortex.Contained.Channels.Discord.Dialog;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class DialogOutageTests
{
    [Fact]
    public void AnOutage_SpeaksOnce_RestartsOnTheFirstAndFourthFailure_AndBacksOff()
    {
        var outage = new DialogOutage();

        var steps = Enumerable.Range(0, DialogOutage.Delays.Length).Select(_ => outage.Next(stable: false)).ToList();

        Assert.Equal([true, false, false, false, false, false, false, false], steps.Select(s => s.SpeakNotice));
        Assert.Equal([true, false, false, true, false, false, false, false], steps.Select(s => s.Restart));
        Assert.Equal(DialogOutage.Delays, steps.Select(s => s.Delay));
        Assert.True(outage.Next(stable: false).GiveUp);
    }

    [Fact]
    public void AStableConnection_EndsTheOutage()
    {
        var outage = new DialogOutage();
        outage.Next(stable: false);
        outage.Next(stable: false);

        var step = outage.Next(stable: true);

        Assert.True(step.SpeakNotice);
        Assert.Equal(DialogOutage.Delays[0], step.Delay);
    }
}
```

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~TurnAudioBuffer|FullyQualifiedName~DialogTurnState|FullyQualifiedName~DialogOutage"`
Expected: build errors `CS0246: The type or namespace name 'TurnAudioBuffer' could not be found` (and the other two).

- [ ] **Step 3: Implement**

`Dialog/TurnAudioBuffer.cs`:

```csharp
namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// The last <see cref="Capacity"/> of the 16 kHz mono microphone audio sent on the current dialog
/// connection, addressed by stream position (ms since the connection opened; the pump sends every
/// 20 ms, silence included, so cortex-dialog counts the same positions). A <c>user_turn</c> says where
/// its speech starts and ends, and the turn's audio is cut out for speaker verification, the
/// enrollment wizard and the recorder. Appended from the pump, read from the dialog loop: locked.
/// </summary>
internal sealed class TurnAudioBuffer
{
    internal const int BytesPerMs = 32;
    internal static readonly TimeSpan Capacity = TimeSpan.FromSeconds(30);

    /// <summary>Audio kept before and after the turn's speech: the VAD reports its edges late and early.</summary>
    internal static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(300);

    private readonly Lock gate = new();
    private readonly byte[] ring = new byte[(int)Capacity.TotalMilliseconds * BytesPerMs];
    private long written;

    /// <summary>A new connection: positions start again at 0.</summary>
    public void Reset()
    {
        lock (this.gate)
        {
            this.written = 0;
        }
    }

    public void Append(ReadOnlySpan<byte> pcm)
    {
        lock (this.gate)
        {
            foreach (var value in pcm)
            {
                this.ring[this.written % this.ring.Length] = value;
                this.written++;
            }
        }
    }

    /// <summary>The 16-bit PCM between the two positions (widened by <see cref="Margin"/>, clipped to what is still kept).</summary>
    public byte[] Slice(int startMs, int endMs)
    {
        lock (this.gate)
        {
            var oldest = Math.Max(0, this.written - this.ring.Length);
            var from = Math.Clamp(((long)startMs - (long)Margin.TotalMilliseconds) * BytesPerMs, oldest, this.written);
            var to = Math.Clamp(((long)endMs + (long)Margin.TotalMilliseconds) * BytesPerMs, from, this.written);
            var pcm = new byte[to - from];
            for (var i = 0; i < pcm.Length; i++)
            {
                pcm[i] = this.ring[(from + i) % this.ring.Length];
            }

            return pcm;
        }
    }
}
```

`Dialog/DialogTurnState.cs`:

```csharp
namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>What the engine does with the agent's generation when the user interrupts the turn.</summary>
internal enum InterruptAction
{
    /// <summary>The interruption is for another turn: nothing to do.</summary>
    Stale,

    /// <summary>The agent already finished: only record what was heard.</summary>
    None,

    /// <summary>Cancel the generation.</summary>
    Abort,

    /// <summary>A tool is running: let the generation finish, but drop its remaining output.</summary>
    Discard,
}

/// <summary>
/// The engine's view of the current turn and the agent's output for it, behind one lock: the agent
/// streams on the hub dispatcher's thread while the dialog loop handles turns and interruptions, so
/// the interrupt decision and the discard latch must change together. A generation interrupted during
/// a tool round runs on and its output is discarded until its completion (<see cref="OnDone"/>); the
/// agent always completes a voice reply that spoke a pre-tool segment (an empty final completion), and
/// <see cref="DiscardLimit"/> bounds the latch if that completion is lost (a hub drop).
/// </summary>
internal sealed class DialogTurnState
{
    internal static readonly TimeSpan DiscardLimit = TimeSpan.FromSeconds(60);

    private readonly TimeProvider time;
    private readonly Lock gate = new();
    private string? turnId;
    private bool toolRound;
    private bool agentDone;
    private DateTimeOffset? discardingSince;

    public DialogTurnState(TimeProvider time)
    {
        this.time = time;
    }

    public string? CurrentTurnId
    {
        get
        {
            lock (this.gate)
            {
                return this.turnId;
            }
        }
    }

    public void Begin(string id)
    {
        lock (this.gate)
        {
            this.turnId = id;
            this.toolRound = false;
            this.agentDone = false;
        }
    }

    /// <summary>The turn the agent's text belongs to, or null (no turn, or the output is discarded).</summary>
    public string? OnText()
    {
        lock (this.gate)
        {
            var id = this.Receiving();
            if (id is not null)
            {
                this.toolRound = false;
            }

            return id;
        }
    }

    /// <summary>The turn whose tool round started, or null.</summary>
    public string? OnSegmentEnd()
    {
        lock (this.gate)
        {
            var id = this.Receiving();
            if (id is not null)
            {
                this.toolRound = true;
            }

            return id;
        }
    }

    /// <summary>The turn the agent finished, or null; a completion ends the discarding.</summary>
    public string? OnDone()
    {
        lock (this.gate)
        {
            if (this.discardingSince is not null)
            {
                this.discardingSince = null;
                return null;
            }

            if (this.turnId is not null)
            {
                this.agentDone = true;
            }

            return this.turnId;
        }
    }

    public InterruptAction Interrupt(string id)
    {
        lock (this.gate)
        {
            if (id != this.turnId)
            {
                return InterruptAction.Stale;
            }

            this.turnId = null;
            if (this.agentDone)
            {
                return InterruptAction.None;
            }

            if (!this.toolRound)
            {
                return InterruptAction.Abort;
            }

            this.discardingSince = this.time.GetUtcNow();
            return InterruptAction.Discard;
        }
    }

    /// <summary>The turn ended normally (played, rejected, or captured by the enrollment wizard).</summary>
    public bool Finish(string id)
    {
        lock (this.gate)
        {
            if (id != this.turnId)
            {
                return false;
            }

            this.turnId = null;
            return true;
        }
    }

    /// <summary>The connection dropped: the turn is over (returned, if any); a discarded generation stays discarded.</summary>
    public string? EndTurn()
    {
        lock (this.gate)
        {
            var id = this.turnId;
            this.turnId = null;
            return id;
        }
    }

    /// <summary>The voice session ended: no turn, nothing to discard.</summary>
    public void Clear()
    {
        lock (this.gate)
        {
            this.turnId = null;
            this.discardingSince = null;
        }
    }

    private string? Receiving()
    {
        if (this.discardingSince is { } since && this.time.GetUtcNow() - since >= DiscardLimit)
        {
            this.discardingSince = null;
        }

        return this.discardingSince is null ? this.turnId : null;
    }
}
```

`Dialog/DialogOutage.cs`:

```csharp
namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>What to do after a connection to cortex-dialog failed or ended while the voice session lives.</summary>
internal readonly record struct OutageStep(bool SpeakNotice, bool Restart, TimeSpan Delay, bool GiveUp);

/// <summary>
/// The engine's retry plan while cortex-dialog is unreachable (spec §6). There is no legacy fallback:
/// the first failure of an outage plays the spoken notice and restarts the sidecar; retries back off
/// (<see cref="Delays"/>), restarting it once more on the fourth; after the last the session stops
/// trying until the owner joins again. A connection that stayed up for <see cref="StableAfter"/> ends
/// the outage, so a crash loop of short connections counts as one outage.
/// </summary>
internal sealed class DialogOutage
{
    internal static readonly TimeSpan StableAfter = TimeSpan.FromSeconds(10);

    internal static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30),
    ];

    private int failures;

    /// <summary>The next step after a connection ended; <paramref name="stable"/>: it had stayed up for <see cref="StableAfter"/>.</summary>
    public OutageStep Next(bool stable)
    {
        if (stable)
        {
            this.failures = 0;
        }

        this.failures++;
        if (this.failures > Delays.Length)
        {
            return new OutageStep(SpeakNotice: false, Restart: false, TimeSpan.Zero, GiveUp: true);
        }

        return new OutageStep(this.failures == 1, this.failures is 1 or 4, Delays[this.failures - 1], GiveUp: false);
    }
}
```

- [ ] **Step 4: Run them to verify they pass**

Run: the same `dotnet test` command.
Expected: all pass.

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Channels.Discord/Dialog/TurnAudioBuffer.cs src/Cortex.Contained.Channels.Discord/Dialog/DialogTurnState.cs src/Cortex.Contained.Channels.Discord/Dialog/DialogOutage.cs tests/Cortex.Contained.Channels.Discord.Tests/Dialog/TurnAudioBufferTests.cs tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogTurnStateTests.cs tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogOutageTests.cs
git commit -m "feat(voice): turn audio ring, locked turn state with a bounded discard latch, dialog reconnect plan" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 13: enrollment wizard extraction, engine hooks, speak routing, dialog warm-up

**Files:**
- Create: `src/Cortex.Contained.Channels.Discord/VoiceEnrollmentWizard.cs`, `Dialog/IDialogRecovery.cs`
- Modify: `IVoiceEngine.cs`, `VoiceHandlerConfig.cs`, `DiscordChannelOptions.cs`, `VoiceWarmup.cs`, `DiscordVoiceHandler.cs`, `Dialog/PipecatVoiceEngine.cs` (interim `TrySpeak`)
- Test: `tests/Cortex.Contained.Channels.Discord.Tests/VoiceEnrollmentWizardTests.cs` (create), `VoiceWarmupTests.cs`, `Dialog/DiscordVoiceHandlerEngineTests.cs`

- [ ] **Step 1: Write the failing tests**

`VoiceEnrollmentWizardTests.cs`:

```csharp
using Cortex.Contained.Channels.Discord.Dialog;
using Cortex.Contained.Speech.SpeakerId;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Channels.Discord.Tests;

public sealed class VoiceEnrollmentWizardTests
{
    private readonly List<string> spoken = [];

    private VoiceEnrollmentWizard Create(ISpeakerEmbedder? embedder) => new(
        new VoiceHandlerConfig
        {
            TenantId = "default",
            GuildId = 1,
            VoiceChannelId = 2,
            LinkedUserId = 42,
            SpeakerEmbedder = embedder,
            SubmitVoiceprintAsync = (_, _, _) => Task.CompletedTask,
        },
        (text, _) => { this.spoken.Add(text); return Task.CompletedTask; },
        NullLogger.Instance);

    [Fact]
    public async Task WithoutARunningWizard_AnUtteranceIsNotCaptured()
    {
        using var wizard = this.Create(new FakeEmbedder());

        Assert.False(await wizard.TryCaptureAsync(new short[16000]));
        Assert.False(wizard.IsActive);
    }

    [Fact]
    public async Task ARunningWizard_CapturesUtterances_UntilItEnds()
    {
        using var wizard = this.Create(new FakeEmbedder());

        await wizard.StartAsync();

        Assert.True(wizard.IsActive);
        Assert.Single(this.spoken);
        Assert.True(await wizard.TryCaptureAsync(new short[16000]));
        Assert.True(wizard.End());
        Assert.False(await wizard.TryCaptureAsync(new short[16000]));
    }

    [Fact]
    public async Task APendingWizard_StartsOnTheNextJoinOnly()
    {
        using var wizard = this.Create(new FakeEmbedder());
        wizard.ArmPending();

        await wizard.MaybeStartPendingAsync();
        wizard.End();
        await wizard.MaybeStartPendingAsync();

        Assert.Single(this.spoken);
    }

    [Fact]
    public void WithEngine_CopiesTheGlobalEngineSettings()
    {
        var recovery = Substitute.For<IDialogRecovery>();
        var options = new DiscordChannelOptions
        {
            BotToken = "t",
            VoiceEngine = VoiceEngineKind.Pipecat,
            DialogUri = new Uri("ws://127.0.0.1:6400/v1/session"),
            DialogRecovery = recovery,
        };

        var config = new VoiceHandlerConfig { TenantId = "default", GuildId = 1, VoiceChannelId = 2, LinkedUserId = 42 }.WithEngine(options);

        Assert.Equal((VoiceEngineKind.Pipecat, options.DialogUri, recovery), (config.VoiceEngine, config.DialogUri, config.DialogRecovery));
    }

    private sealed class FakeEmbedder : ISpeakerEmbedder
    {
        public string ModelId => "fake";

        public int EmbeddingDim => 2;

        public ValueTask<float[]> EmbedAsync(ReadOnlyMemory<short> pcm16Mono16k, CancellationToken cancellationToken)
            => ValueTask.FromResult<float[]>([1f, 0f]);
    }
}
```

Apply to `VoiceWarmupTests.cs`:

```diff
--- a/tests/Cortex.Contained.Channels.Discord.Tests/VoiceWarmupTests.cs
+++ b/tests/Cortex.Contained.Channels.Discord.Tests/VoiceWarmupTests.cs
@@ -11,7 +11,20 @@ public sealed class VoiceWarmupTests
     private readonly ITextToSpeech tts = Substitute.For<ITextToSpeech>();
     private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
 
-    private VoiceWarmup NewWarmup(Func<string?>? language = null) => new(this.stt, this.tts, this.time, NullLogger.Instance, language);
+    private VoiceWarmup NewWarmup(Func<string?>? language = null, Cortex.Contained.Channels.Discord.Dialog.IDialogRecovery? dialog = null)
+        => new(this.stt, this.tts, this.time, NullLogger.Instance, language, dialog);
+
+    [Fact]
+    public async Task TryStart_WithThePipecatEngine_AlsoStartsTheDialogSidecar()
+    {
+        var dialog = Substitute.For<Cortex.Contained.Channels.Discord.Dialog.IDialogRecovery>();
+        dialog.EnsureRunningAsync(Arg.Any<CancellationToken>()).Returns(true);
+
+        await this.NewWarmup(dialog: dialog).TryStart("user-joined")!;
+
+        await dialog.Received(1).EnsureRunningAsync(Arg.Any<CancellationToken>());
+        await dialog.DidNotReceive().RestartAsync(Arg.Any<CancellationToken>());
+    }
 
     [Fact]
     public async Task TryStart_FirstJoin_WarmsSttAndTts()
```

Apply to `Dialog/DiscordVoiceHandlerEngineTests.cs`:

```diff
--- a/tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DiscordVoiceHandlerEngineTests.cs
+++ b/tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DiscordVoiceHandlerEngineTests.cs
@@ -49,6 +49,23 @@ public sealed class DiscordVoiceHandlerEngineTests : IAsyncLifetime
         Assert.Equal(["segment-end", "done"], this.engine.Calls);
     }
 
+    [Fact]
+    public async Task SendVoice_WithEngine_IsSpokenByTheEngine()
+    {
+        await this.handler.SendVoiceAsync("Your timer is done.", languageHint: "en");
+
+        Assert.Equal(["speak:Your timer is done.:en"], this.engine.Calls);
+    }
+
+    [Fact]
+    public async Task SendVoice_WhenTheEngineCannotSpeak_FallsBackToTheHandlersPipeline()
+    {
+        this.engine.CanSpeak = false;
+
+        await Assert.ThrowsAsync<VoiceNotConnectedException>(() => this.handler.SendVoiceAsync("Hello."));
+        Assert.Equal(["speak:Hello.:"], this.engine.Calls);
+    }
+
     [Fact]
     public async Task LegacyHandler_WithoutEngine_RoutesNothingToAnEngine()
     {
@@ -80,6 +97,8 @@ public sealed class DiscordVoiceHandlerEngineTests : IAsyncLifetime
     {
         public List<string> Calls { get; } = [];
 
+        public bool CanSpeak { get; set; } = true;
+
         public Task StartSessionAsync(IAudioOutSink sink, CancellationToken ct) => Task.CompletedTask;
 
         public Task StopSessionAsync() => Task.CompletedTask;
@@ -91,5 +110,11 @@ public sealed class DiscordVoiceHandlerEngineTests : IAsyncLifetime
         public void OnAgentSegmentEnd() => this.Calls.Add("segment-end");
 
         public void OnAgentDone() => this.Calls.Add("done");
+
+        public bool TrySpeak(string text, string? language)
+        {
+            this.Calls.Add($"speak:{text}:{language}");
+            return this.CanSpeak;
+        }
     }
 }
```

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~VoiceEnrollmentWizard|FullyQualifiedName~VoiceWarmup|FullyQualifiedName~DiscordVoiceHandlerEngine"`
Expected: build errors (`VoiceEnrollmentWizard`, `IDialogRecovery`, `TrySpeak`, `WithEngine` not found).

- [ ] **Step 3: Implement**

`Dialog/IDialogRecovery.cs`:

```csharp
namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// Starts and restarts the cortex-dialog sidecar for the Pipecat engine. Implemented by the
/// Bridge's <c>DialogSidecarLifecycle</c> (docker compose); both calls wait, bounded, until
/// <c>/health</c> answers and never throw.
/// </summary>
public interface IDialogRecovery
{
    /// <summary>Starts cortex-dialog unless it runs (the warm-up when the owner joins voice). True once it is ready.</summary>
    Task<bool> EnsureRunningAsync(CancellationToken cancellationToken);

    /// <summary>Restarts cortex-dialog (the session lost it). True once it is ready again.</summary>
    Task<bool> RestartAsync(CancellationToken cancellationToken);
}
```

`VoiceEnrollmentWizard.cs` (the wizard code moved out of `DiscordVoiceHandler`, with `TryCaptureAsync` for the engine):

```csharp
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// The voice-id enrollment wizard of one voice handler, for either engine. While it runs it owns the
/// channel: each finished utterance feeds capture only (agent bypassed, speaker-id gate and barge-in
/// suspended), and the wizard speaks scripted prompts through <c>speak</c> (the handler's proactive
/// path). An inactivity timeout releases the lock. Moved out of <see cref="DiscordVoiceHandler"/>.
/// </summary>
internal sealed partial class VoiceEnrollmentWizard : IDisposable
{
    private readonly VoiceHandlerConfig config;
    private readonly Func<string, CancellationToken, Task> speak;
    private readonly ILogger logger;
    private readonly Lock gate = new();
    private WizardEnrollmentSession? session;
    private Timer? timeoutTimer;
    private bool pending;

    public VoiceEnrollmentWizard(VoiceHandlerConfig config, Func<string, CancellationToken, Task> speak, ILogger logger)
    {
        this.config = config;
        this.speak = speak;
        this.logger = logger;
    }

    /// <summary>True while the wizard owns the channel.</summary>
    public bool IsActive
    {
        get
        {
            lock (this.gate)
            {
                return this.session is not null;
            }
        }
    }

    /// <summary>
    /// Begins the wizard: locks the channel, speaks the intro and first phrase, arms the inactivity
    /// timeout. No-op (logged) when the embedder or the submit delegate is not configured.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (this.config.SpeakerEmbedder is null || this.config.SubmitVoiceprintAsync is null)
        {
            this.LogWizardUnavailable(this.config.TenantId);
            return;
        }

        lock (this.gate)
        {
            if (this.session is not null)
            {
                return;
            }

            this.session = new WizardEnrollmentSession(
                this.config.SpeakerEmbedder,
                this.config.EnrollSamplesRequired,
                this.config.EnrollMatchesRequired,
                this.config.EnrollConfirmThreshold);
            this.ArmTimeout();
        }

        this.LogWizardStarted(this.config.TenantId);
        var line = WizardScriptMapper.LineFor(WizardPhase.Enrolling, 0, this.config.EnrollSamplesRequired, this.config.EnrollMatchesRequired);
        await this.speak(line.Text, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts the wizard the next time the linked user joins voice.</summary>
    public void ArmPending()
    {
        lock (this.gate)
        {
            this.pending = true;
        }
    }

    public async Task MaybeStartPendingAsync()
    {
        bool start;
        lock (this.gate)
        {
            start = this.pending;
            this.pending = false;
        }

        if (start)
        {
            await this.StartAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Releases the lock. True if a wizard was active (so callers don't double-fire end logic). Idempotent.</summary>
    public bool End()
    {
        lock (this.gate)
        {
            if (this.session is null)
            {
                return false;
            }

            this.session = null;
            this.timeoutTimer?.Dispose();
            this.timeoutTimer = null;
            this.pending = false;
            return true;
        }
    }

    public void Dispose() => this.End();

    /// <summary>A finished utterance: captured (true) while the wizard runs, otherwise left to the caller (false).</summary>
    public async Task<bool> TryCaptureAsync(ReadOnlyMemory<short> pcm16kShorts)
    {
        WizardEnrollmentSession? current;
        lock (this.gate)
        {
            current = this.session;
            if (current is null)
            {
                return false;
            }

            this.ArmTimeout(); // reset inactivity timer on each repeat
        }

        try
        {
            var result = await WizardTurnAdvancer.AdvanceAsync(
                current,
                pcm16kShorts,
                text => this.speak(text, CancellationToken.None),
                (vp, modelId) => this.config.SubmitVoiceprintAsync!(this.config.TenantId, vp, modelId),
                this.config.EnrollSamplesRequired,
                this.config.EnrollMatchesRequired,
                CancellationToken.None).ConfigureAwait(false);

            if (result == WizardAdvanceResult.Completed)
            {
                this.End();
                this.LogWizardCompleted(this.config.TenantId);
            }
        }
#pragma warning disable CA1031 // wizard capture must never crash the audio loop
        catch (Exception ex)
        {
            this.LogWizardCaptureFailed(this.config.TenantId, ex.Message);
            this.End();
        }
#pragma warning restore CA1031

        return true;
    }

    private void ArmTimeout()
    {
        // caller holds the gate
        this.timeoutTimer?.Dispose();
        this.timeoutTimer = new Timer(_ => this.OnTimeout(), null, this.config.EnrollTimeoutMs, Timeout.Infinite);
    }

    private void OnTimeout()
    {
        if (!this.End())
        {
            return;
        }

        this.LogWizardTimedOut(this.config.TenantId);
        _ = this.speak("I didn't catch enough to enroll your voice — run /voice-id enroll to try again.", CancellationToken.None);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-enroll-wizard: started tenant={TenantId}")]
    private partial void LogWizardStarted(string tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-enroll-wizard: completed tenant={TenantId}")]
    private partial void LogWizardCompleted(string tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-enroll-wizard: timed out tenant={TenantId}")]
    private partial void LogWizardTimedOut(string tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-enroll-wizard: unavailable (no embedder/submit) tenant={TenantId}")]
    private partial void LogWizardUnavailable(string tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-enroll-wizard: capture failed tenant={TenantId} error={Error}")]
    private partial void LogWizardCaptureFailed(string tenantId, string error);
}
```

Apply to `IVoiceEngine.cs`:

```diff
--- a/src/Cortex.Contained.Channels.Discord/IVoiceEngine.cs
+++ b/src/Cortex.Contained.Channels.Discord/IVoiceEngine.cs
@@ -31,6 +31,9 @@ internal interface IVoiceEngine
 
     /// <summary>The agent's reply is complete.</summary>
     void OnAgentDone();
+
+    /// <summary>Proactive speech (a greeting, a reminder, a wizard prompt), spoken by the engine when the owner is not talking. False when the engine cannot speak now (the caller speaks it itself).</summary>
+    bool TrySpeak(string text, string? language);
 }
 
 /// <summary>The Bridge → Agent calls a voice engine makes for the voice conversation.</summary>
@@ -39,13 +42,31 @@ internal sealed record VoiceAgentCallbacks(
     Func<string, Task> OnAbortGeneration,
     Func<TurnInterruptedNotification, Task> OnTurnInterrupted);
 
+/// <summary>
+/// What a voice engine borrows from its handler besides the agent: the enrollment wizard (true when it
+/// captured the turn's 16 kHz audio), local speech through the handler's TTS pipeline (false when no
+/// session), the channel's sticky language, and the owner's text for language detection.
+/// </summary>
+internal sealed record VoiceEngineHooks(
+    Func<ReadOnlyMemory<short>, Task<bool>> CaptureEnrollment,
+    Func<string, string?, bool> SpeakLocally,
+    Func<string?> Language,
+    Action<string> ObserveUserText)
+{
+    public static VoiceEngineHooks None { get; } = new(_ => Task.FromResult(false), (_, _) => false, () => null, _ => { });
+}
+
 /// <summary>What a voice engine needs from its handler.</summary>
 internal sealed record VoiceEngineContext(
     VoiceHandlerConfig Config,
     ILogger Logger,
     TimeProvider Time,
     VoiceAgentCallbacks Agent,
-    Func<ulong, string> DisplayName);
+    Func<ulong, string> DisplayName,
+    VoiceEngineHooks? Hooks = null)
+{
+    public VoiceEngineHooks Handler => this.Hooks ?? VoiceEngineHooks.None;
+}
 
 /// <summary>Builds the configured engine; null means the handler's legacy turn logic.</summary>
 internal static class VoiceEngineFactory
```

Apply to `VoiceHandlerConfig.cs`:

```diff
--- a/src/Cortex.Contained.Channels.Discord/VoiceHandlerConfig.cs
+++ b/src/Cortex.Contained.Channels.Discord/VoiceHandlerConfig.cs
@@ -144,6 +144,17 @@ public sealed record VoiceHandlerConfig
     /// <summary>cortex-dialog session endpoint (copied from <see cref="DiscordChannelOptions.DialogUri"/>).</summary>
     public Uri DialogUri { get; init; } = DiscordChannelOptions.DefaultDialogUri;
 
+    /// <summary>Starts/restarts cortex-dialog (copied from <see cref="DiscordChannelOptions.DialogRecovery"/>); null: the engine only reconnects.</summary>
+    public Dialog.IDialogRecovery? DialogRecovery { get; init; }
+
+    /// <summary>This config with the global voice engine settings of <paramref name="options"/>: the engine, the dialog endpoint and the sidecar recovery.</summary>
+    public VoiceHandlerConfig WithEngine(DiscordChannelOptions options) => this with
+    {
+        VoiceEngine = options.VoiceEngine,
+        DialogUri = options.DialogUri,
+        DialogRecovery = options.DialogRecovery,
+    };
+
     /// <summary>Test seam: replaces the engine <see cref="VoiceEngineFactory"/> would build.</summary>
     internal Func<VoiceEngineContext, IVoiceEngine?>? EngineFactory { get; init; }
 }
```

Apply to `DiscordChannelOptions.cs`:

```diff
--- a/src/Cortex.Contained.Channels.Discord/DiscordChannelOptions.cs
+++ b/src/Cortex.Contained.Channels.Discord/DiscordChannelOptions.cs
@@ -93,4 +93,7 @@ public sealed record DiscordChannelOptions
 
     /// <summary>cortex-dialog session endpoint (<c>Discord:Voice:DialogUrl</c>), used with the Pipecat engine.</summary>
     public Uri DialogUri { get; init; } = DefaultDialogUri;
+
+    /// <summary>Starts/restarts cortex-dialog (the Bridge's sidecar lifecycle); set by the Bridge, not by configuration.</summary>
+    public Dialog.IDialogRecovery? DialogRecovery { get; init; }
 }
```

Apply to `VoiceWarmup.cs`:

```diff
--- a/src/Cortex.Contained.Channels.Discord/VoiceWarmup.cs
+++ b/src/Cortex.Contained.Channels.Discord/VoiceWarmup.cs
@@ -1,4 +1,5 @@
 using System.Buffers.Binary;
+using Cortex.Contained.Channels.Discord.Dialog;
 using Cortex.Contained.Speech;
 using Microsoft.Extensions.Logging;
 
@@ -7,7 +8,8 @@ namespace Cortex.Contained.Channels.Discord;
 /// <summary>
 /// Wakes the speech sidecars when the owner joins voice, so the first reply does not pay the
 /// cold start after their idle unload (3–16 s measured). Fire-and-forget: one STT
-/// transcription of a quiet tone and one short TTS synthesis, results discarded, at most once
+/// transcription of a quiet tone and one short TTS synthesis, results discarded, and with the
+/// Pipecat engine cortex-dialog is started if it is not running (spec §4.6), at most once
 /// per <see cref="MinInterval"/> per handler (one handler per tenant). Never blocks the join;
 /// failures are logged only.
 /// </summary>
@@ -22,16 +24,18 @@ internal sealed partial class VoiceWarmup
     private readonly TimeProvider timeProvider;
     private readonly ILogger logger;
     private readonly Func<string?> languageHint;
+    private readonly IDialogRecovery? dialog;
     private readonly object gate = new();
     private DateTimeOffset? lastStartedAt;
 
-    public VoiceWarmup(ISpeechToText stt, ITextToSpeech tts, TimeProvider timeProvider, ILogger logger, Func<string?>? languageHint = null)
+    public VoiceWarmup(ISpeechToText stt, ITextToSpeech tts, TimeProvider timeProvider, ILogger logger, Func<string?>? languageHint = null, IDialogRecovery? dialog = null)
     {
         this.stt = stt;
         this.tts = tts;
         this.timeProvider = timeProvider;
         this.logger = logger;
         this.languageHint = languageHint ?? (static () => null);
+        this.dialog = dialog;
     }
 
     /// <summary>
@@ -76,9 +80,9 @@ internal sealed partial class VoiceWarmup
     private async Task RunAsync()
     {
         var started = this.timeProvider.GetTimestamp();
-        var results = await Task.WhenAll(this.WarmSttAsync(), this.WarmTtsAsync()).ConfigureAwait(false);
+        var results = await Task.WhenAll(this.WarmSttAsync(), this.WarmTtsAsync(), this.WarmDialogAsync()).ConfigureAwait(false);
         var elapsedMs = (long)this.timeProvider.GetElapsedTime(started).TotalMilliseconds;
-        this.LogWarmupFinished(results[0], results[1], elapsedMs);
+        this.LogWarmupFinished(results[0], results[1], results[2], elapsedMs);
     }
 
     private Task<string> WarmSttAsync()
@@ -91,6 +95,18 @@ internal sealed partial class VoiceWarmup
         return this.GuardAsync("tts", ct => this.tts.SynthesizeAsync(phrase, language, ct));
     }
 
+    private Task<string> WarmDialogAsync()
+        => this.dialog is { } recovery
+            ? this.GuardAsync("dialog", async _ =>
+            {
+                // Not cancelled by the call timeout: a compose start must not be killed half-way; the lifecycle bounds itself.
+                if (!await recovery.EnsureRunningAsync(CancellationToken.None).ConfigureAwait(false))
+                {
+                    throw new TimeoutException("cortex-dialog is not ready");
+                }
+            })
+            : Task.FromResult("off");
+
     private async Task<string> GuardAsync(string sidecar, Func<CancellationToken, Task> call)
     {
         using var timeout = new CancellationTokenSource(CallTimeout, this.timeProvider);
@@ -111,8 +127,8 @@ internal sealed partial class VoiceWarmup
     [LoggerMessage(Level = LogLevel.Information, Message = "voice-warmup: started trigger={Trigger}")]
     private partial void LogWarmupStarted(string trigger);
 
-    [LoggerMessage(Level = LogLevel.Information, Message = "voice-warmup: done stt={Stt} tts={Tts} ms={ElapsedMs}")]
-    private partial void LogWarmupFinished(string stt, string tts, long elapsedMs);
+    [LoggerMessage(Level = LogLevel.Information, Message = "voice-warmup: done stt={Stt} tts={Tts} dialog={Dialog} ms={ElapsedMs}")]
+    private partial void LogWarmupFinished(string stt, string tts, string dialog, long elapsedMs);
 
     [LoggerMessage(Level = LogLevel.Warning, Message = "voice-warmup: {Sidecar} warm-up failed ({ErrorType}): {Reason}")]
     private partial void LogWarmupFailed(string sidecar, string errorType, string reason);
```

Apply to `DiscordVoiceHandler.cs` (the wizard fields, methods and log methods move out; `SendVoiceAsync` tries the engine first; the engine gets its hooks; the owner's language is observed through one method):

```diff
--- a/src/Cortex.Contained.Channels.Discord/DiscordVoiceHandler.cs
+++ b/src/Cortex.Contained.Channels.Discord/DiscordVoiceHandler.cs
@@ -320,15 +320,8 @@ internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceRepl
 
     private readonly ProactiveVoiceCoordinator proactiveCoordinator;
 
-    // ── Enrollment wizard (channel lock) ─────────────────────────────
-    // When non-null, this handler is running the deterministic enrollment
-    // wizard: committed utterances feed capture only (agent bypassed), the
-    // speaker-id gate and barge-in are suspended, and the wizard speaks
-    // scripted prompts. Guarded by wizardLock.
-    private readonly object wizardLock = new();
-    private WizardEnrollmentSession? wizardSession;
-    private Timer? wizardTimeoutTimer;
-    private bool pendingEnrollment;
+    /// <summary>The voice-id enrollment wizard (channel lock), for either engine.</summary>
+    private readonly VoiceEnrollmentWizard enrollment;
 
     // ── Constructor ──────────────────────────────────────────────────
 
@@ -361,9 +354,10 @@ internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceRepl
         this.speakerVerifier = config.SpeakerVerifier;
         this.verificationMetrics = config.VerificationMetrics;
         this.replyStream = new VoiceReplyStream(logger, this.timeProvider, () => this.turnArbiter?.OnAgentFirstAudio(), () => this.turnArbiter?.OnAgentSegmentPlayed(), () => this.voiceOut?.EnqueueSequence ?? 0);
-        this.warmup = new VoiceWarmup(stt, tts, this.timeProvider, logger, () => this.config.LanguageStore?.GetCurrent(this.LanguageChannelKey));
+        this.warmup = new VoiceWarmup(stt, tts, this.timeProvider, logger, () => this.config.LanguageStore?.GetCurrent(this.LanguageChannelKey), config.VoiceEngine == VoiceEngineKind.Pipecat ? config.DialogRecovery : null);
+        this.enrollment = new VoiceEnrollmentWizard(config, (text, ct) => this.EnqueueProactiveAsync(text, languageHint: "en", ct: ct), logger);
         this.engine = VoiceEngineFactory.Create(new VoiceEngineContext(
-            config, logger, this.timeProvider, new VoiceAgentCallbacks(onTranscription, this.onAbortGeneration, this.onTurnInterrupted), this.DisplayNameOf));
+            config, logger, this.timeProvider, new VoiceAgentCallbacks(onTranscription, this.onAbortGeneration, this.onTurnInterrupted), this.DisplayNameOf, this.EngineHooks()));
 
         // The barge-in interrupt classifier's optional LLM tier is unavailable
         // on the Discord voice path by architecture: the only LLM client
@@ -494,145 +488,16 @@ internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceRepl
         return await this.proactiveCoordinator.EnqueueAsync(text, userInVoice, ct, languageHint).ConfigureAwait(false);
     }
 
-    /// <summary>
-    /// Begin the deterministic enrollment wizard on this voice channel. Locks the
-    /// channel (committed utterances feed capture only), speaks the intro + first
-    /// phrase, and arms an inactivity timeout. No-op (logs) when the embedder or
-    /// submit delegate is not configured. Safe to call when the user is connected.
-    /// </summary>
+    /// <summary>Begin the deterministic enrollment wizard on this voice channel (<see cref="VoiceEnrollmentWizard.StartAsync"/>).</summary>
     /// <param name="cancellationToken">Cancellation token.</param>
-    public async Task StartEnrollmentWizardAsync(CancellationToken cancellationToken = default)
-    {
-        if (this.config.SpeakerEmbedder is null || this.config.SubmitVoiceprintAsync is null)
-        {
-            this.LogWizardUnavailable(this.config.TenantId);
-            return;
-        }
-
-        lock (this.wizardLock)
-        {
-            if (this.wizardSession is not null)
-            {
-                return; // already running
-            }
-
-            this.wizardSession = new WizardEnrollmentSession(
-                this.config.SpeakerEmbedder,
-                this.config.EnrollSamplesRequired,
-                this.config.EnrollMatchesRequired,
-                this.config.EnrollConfirmThreshold);
-            this.ArmWizardTimeout();
-        }
-
-        this.LogWizardStarted(this.config.TenantId);
-        var line = WizardScriptMapper.LineFor(WizardPhase.Enrolling, 0, this.config.EnrollSamplesRequired, this.config.EnrollMatchesRequired);
-        await this.EnqueueProactiveAsync(line.Text, languageHint: "en", ct: cancellationToken).ConfigureAwait(false);
-    }
+    public Task StartEnrollmentWizardAsync(CancellationToken cancellationToken = default) => this.enrollment.StartAsync(cancellationToken);
 
     /// <summary>
     /// Arm the wizard to start automatically the next time the linked user joins the
     /// configured voice channel. Used when <c>/voice-id enroll</c> is run while the
     /// user is not yet in voice — the bot rings them in, and the wizard begins on join.
     /// </summary>
-    public void ArmPendingEnrollment()
-    {
-        lock (this.wizardLock)
-        {
-            this.pendingEnrollment = true;
-        }
-    }
-
-    private async Task MaybeStartPendingEnrollmentAsync()
-    {
-        bool pending;
-        lock (this.wizardLock)
-        {
-            pending = this.pendingEnrollment;
-            this.pendingEnrollment = false;
-        }
-
-        if (pending)
-        {
-            await this.StartEnrollmentWizardAsync().ConfigureAwait(false);
-        }
-    }
-
-    private void ArmWizardTimeout()
-    {
-        // caller holds wizardLock
-        this.wizardTimeoutTimer?.Dispose();
-        this.wizardTimeoutTimer = new Timer(_ => this.OnWizardTimeout(), null, this.config.EnrollTimeoutMs, Timeout.Infinite);
-    }
-
-    private void OnWizardTimeout()
-    {
-        if (!this.EndEnrollmentWizard())
-        {
-            return;
-        }
-
-        this.LogWizardTimedOut(this.config.TenantId);
-        _ = this.EnqueueProactiveAsync("I didn't catch enough to enroll your voice — run /voice-id enroll to try again.", languageHint: "en", ct: CancellationToken.None);
-    }
-
-    /// <summary>Releases the wizard lock. Returns true if a wizard was active (so callers
-    /// don't double-fire end logic). Always safe to call (idempotent).</summary>
-    private bool EndEnrollmentWizard()
-    {
-        lock (this.wizardLock)
-        {
-            if (this.wizardSession is null)
-            {
-                return false;
-            }
-
-            this.wizardSession = null;
-            this.wizardTimeoutTimer?.Dispose();
-            this.wizardTimeoutTimer = null;
-            this.pendingEnrollment = false;
-            return true;
-        }
-    }
-
-    private async Task HandleEnrollmentUtteranceAsync(ReadOnlyMemory<short> pcm16kShorts)
-    {
-        WizardEnrollmentSession? session;
-        lock (this.wizardLock)
-        {
-            session = this.wizardSession;
-            if (session is null)
-            {
-                return;
-            }
-
-            this.ArmWizardTimeout(); // reset inactivity timer on each repeat
-        }
-
-        try
-        {
-            var result = await WizardTurnAdvancer.AdvanceAsync(
-                session,
-                pcm16kShorts,
-                async text => { await this.EnqueueProactiveAsync(text, languageHint: "en").ConfigureAwait(false); },
-                (vp, modelId) => this.config.SubmitVoiceprintAsync!(this.config.TenantId, vp, modelId),
-                this.config.EnrollSamplesRequired,
-                this.config.EnrollMatchesRequired,
-                CancellationToken.None).ConfigureAwait(false);
-
-            if (result == WizardAdvanceResult.Completed)
-            {
-                this.EndEnrollmentWizard();
-                this.LogWizardCompleted(this.config.TenantId);
-            }
-        }
-#pragma warning disable CA1031 // wizard capture must never crash the audio loop
-        catch (Exception ex)
-        {
-            this.LogWizardCaptureFailed(this.config.TenantId, ex.Message);
-            this.EndEnrollmentWizard();
-        }
-#pragma warning restore CA1031
-    }
+    public void ArmPendingEnrollment() => this.enrollment.ArmPending();
 
     /// <summary>
     /// Handle a user voice state update. When the user joins the configured voice channel,
@@ -674,7 +539,7 @@ internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceRepl
                 {
                     await EnsureConnectedAsync("user-joined").ConfigureAwait(false);
                     await this.proactiveCoordinator.OnUserJoinedAsync(CancellationToken.None).ConfigureAwait(false);
-                    await this.MaybeStartPendingEnrollmentAsync().ConfigureAwait(false);
+                    await this.enrollment.MaybeStartPendingAsync().ConfigureAwait(false);
                 });
                 break;
 
@@ -686,7 +551,7 @@ internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceRepl
                 _ = Task.Run(async () =>
                 {
                     await this.proactiveCoordinator.OnUserJoinedAsync(CancellationToken.None).ConfigureAwait(false);
-                    await this.MaybeStartPendingEnrollmentAsync().ConfigureAwait(false);
+                    await this.enrollment.MaybeStartPendingAsync().ConfigureAwait(false);
                 });
                 break;
 
@@ -750,7 +615,7 @@ internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceRepl
     {
         // The user is leaving the channel — release any active wizard lock so it
         // cannot get stuck holding the channel.
-        this.EndEnrollmentWizard();
+        this.enrollment.End();
 
         await this.connectionGate.WaitAsync().ConfigureAwait(false);
         try
@@ -1230,6 +1095,11 @@ internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceRepl
     /// <param name="ct">Cancellation token (API-compat only — see remarks).</param>
     public Task SendVoiceAsync(string text, string? languageHint = null, CancellationToken ct = default)
     {
+        if (this.engine is { } dialog && dialog.TrySpeak(text, languageHint))
+        {
+            return Task.CompletedTask;
+        }
+
         if (this.voiceOut is not { } pipeline)
         {
             throw new VoiceNotConnectedException("Bot is not connected to a voice channel");
@@ -1335,7 +1205,7 @@ internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceRepl
 
         this.watchdogCts.Dispose();
 
-        this.EndEnrollmentWizard();
+        this.enrollment.Dispose();
         await LeaveVoiceChannelAsync().ConfigureAwait(false);
         this.connectionGate.Dispose();
     }
@@ -1522,6 +1392,25 @@ internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceRepl
             ? (u.GlobalName ?? u.Username)
             : userId.ToString(System.Globalization.CultureInfo.InvariantCulture);
 
+    /// <summary>What the voice engine borrows from this handler: the wizard, local speech (notices), the channel language.</summary>
+    private VoiceEngineHooks EngineHooks() => new(
+        this.enrollment.TryCaptureAsync,
+        (text, language) => this.voiceOut?.TryEnqueue(text, language) == true,
+        () => this.config.LanguageStore?.GetCurrent(this.LanguageChannelKey),
+        this.ObserveUserLanguage);
+
+    /// <summary>Updates the channel's sticky language from what the owner said.</summary>
+    private void ObserveUserLanguage(string? transcription)
+    {
+        if (!string.IsNullOrWhiteSpace(transcription)
+            && this.config.LanguageDetector is { } detector
+            && this.config.LanguageStore is { } store)
+        {
+            var result = store.UpdateFromDetection(this.LanguageChannelKey, transcription, detector, this.config.LanguageSwitchThresholds);
+            this.LogLangDetect("user-in", this.LanguageChannelKey, result);
+        }
+    }
+
     private async Task LeaveVoiceChannelAsync()
     {
         if (this.engine is { } dialog)
@@ -1762,7 +1651,7 @@ internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceRepl
                         // classifier (the arbiter serializes phase transitions
                         // itself and gates on EnableBargeIn internally).
                         if (!state.OnsetSignalledToArbiter
-                            && this.wizardSession is null
+                            && !this.enrollment.IsActive
                             && this.turnArbiter is { } arbiter
                             && state.SpeechStartTime is { } onsetStart
                             && (state.LastSpeechTime - onsetStart).TotalMilliseconds
@@ -2042,10 +1931,10 @@ internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceRepl
         // Channel wizard lock: while the enrollment wizard owns this channel,
         // committed utterances feed capture only — the verify gate, STT,
         // recorder tap, and agent dispatch are all bypassed.
-        if (WizardLockDecision.Route(this.wizardSession is not null) == UtteranceRoute.EnrollmentCapture)
+        if (WizardLockDecision.Route(this.enrollment.IsActive) == UtteranceRoute.EnrollmentCapture)
         {
             this.sttCoordinator.DiscardUtterance(sttMark); // capture bypasses STT; drop its streamed frames
-            await this.HandleEnrollmentUtteranceAsync(pcm16kShorts).ConfigureAwait(false);
+            await this.enrollment.TryCaptureAsync(pcm16kShorts).ConfigureAwait(false);
             return;
         }
 
@@ -2081,17 +1970,7 @@ internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceRepl
             // Run language detection BEFORE dispatch so the agent's reply
             // (synthesized later via the TTS pipeline) reads the freshly
             // updated sticky current language from the store.
-            if (!string.IsNullOrWhiteSpace(transcription)
-                && this.config.LanguageDetector is { } userInDetector
-                && this.config.LanguageStore is { } userInStore)
-            {
-                var userInResult = userInStore.UpdateFromDetection(
-                    this.LanguageChannelKey,
-                    transcription,
-                    userInDetector,
-                    this.config.LanguageSwitchThresholds);
-                this.LogLangDetect("user-in", this.LanguageChannelKey, userInResult);
-            }
+            this.ObserveUserLanguage(transcription);
 
             var dispatchOutcome = await TryDispatchUtteranceAsync(
                 this.logger,
@@ -2346,21 +2225,6 @@ internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceRepl
     [LoggerMessage(Level = LogLevel.Information, Message = "voice-in: barge-in classifier mode HeuristicPlusLlm is configured but the LLM tier is unavailable on the Discord/Bridge path by architecture (the LLM client lives in the Agent Host container); running heuristic-only — Unsure resolves to Real (the safe default)")]
     private partial void LogBargeInLlmTierUnavailable();
 
-    [LoggerMessage(Level = LogLevel.Information, Message = "voice-enroll-wizard: started tenant={TenantId}")]
-    private partial void LogWizardStarted(string tenantId);
-
-    [LoggerMessage(Level = LogLevel.Information, Message = "voice-enroll-wizard: completed tenant={TenantId}")]
-    private partial void LogWizardCompleted(string tenantId);
-
-    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-enroll-wizard: timed out tenant={TenantId}")]
-    private partial void LogWizardTimedOut(string tenantId);
-
-    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-enroll-wizard: unavailable (no embedder/submit) tenant={TenantId}")]
-    private partial void LogWizardUnavailable(string tenantId);
-
-    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-enroll-wizard: capture failed tenant={TenantId} error={Error}")]
-    private partial void LogWizardCaptureFailed(string tenantId, string error);
-
     [LoggerMessage(Level = LogLevel.Information,
         Message = "lang-detect src={Source} channel={Channel} text_len={TextLength} top={Candidate} conf={ConfTop:F2} current_before={CurrentBefore} margin={Margin:F2} decision={Decision} current_after={CurrentAfter}")]
     private partial void LogLangDetectMessage(string source, string channel, int textLength, string candidate, double confTop, string currentBefore, double margin, string decision, string currentAfter);
```

Interim, so the P0 engine still implements the interface until Task 15 replaces it — add to `Dialog/PipecatVoiceEngine.cs` after `OnAgentDone()`:

```csharp
    public bool TrySpeak(string text, string? language)
    {
        if (this.client is not { } connected)
        {
            return false;
        }

        connected.Post(new SpeakMessage(Guid.NewGuid().ToString("N")[..8], text, language));
        return true;
    }
```

- [ ] **Step 4: Ratchet, build, run the tests**

```powershell
dotnet run --project tools\Cortex.CodeQuality -- ratchet --root .
dotnet test tests\Cortex.Contained.Channels.Discord.Tests
```

Expected: the ratchet lowers `class-lines:…DiscordVoiceHandler` (1452 → about 1344); all Discord tests pass.

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Channels.Discord tests/Cortex.Contained.Channels.Discord.Tests quality/baseline.json
git commit -m "feat(voice): enrollment wizard for both engines, engine hooks, proactive speech through the engine, dialog warm-up" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 14: a Pipecat turn's way to the agent, and the full `[voice-turn]` line

**Files:**
- Create: `src/Cortex.Contained.Channels.Discord/Dialog/DialogUserTurns.cs`
- Replace: `Dialog/VoiceTurnTelemetry.cs`
- Test: `tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogUserTurnsTests.cs` (create), `Dialog/VoiceTurnTelemetryTests.cs`

- [ ] **Step 1: Write the failing tests**

`DialogUserTurnsTests.cs`:

```csharp
using Cortex.Contained.Channels.Discord.Dialog;
using Cortex.Contained.Contracts.Messages;
using Cortex.Contained.Contracts.Recording;
using Cortex.Contained.Speech.SpeakerId;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class DialogUserTurnsTests
{
    private readonly List<InboundMessage> dispatched = [];
    private readonly List<int> captured = [];
    private readonly List<string> observed = [];
    private readonly RecordingVerifier verifier = new();
    private readonly FakeRecorder recorder = new();
    private readonly TurnAudioBuffer audio = new();
    private bool wizardActive;

    private static UserTurnMessage Turn => new() { TurnId = "t1", Text = "Log a set.", SpeechStartMs = 1000, SpeechEndMs = 2000, SttMs = 300 };

    private DialogUserTurns Create(ISpeakerVerifier? verifier = null)
    {
        var config = new VoiceHandlerConfig
        {
            TenantId = "default",
            GuildId = 1,
            VoiceChannelId = 2,
            LinkedUserId = 42,
            SpeakerVerifier = verifier ?? this.verifier,
            Recorder = this.recorder,
        };
        var agent = new VoiceAgentCallbacks(
            message => { this.dispatched.Add(message); return Task.CompletedTask; }, _ => Task.CompletedTask, _ => Task.CompletedTask);
        var hooks = new VoiceEngineHooks(
            samples => { this.captured.Add(samples.Length); return Task.FromResult(this.wizardActive); },
            (_, _) => true,
            () => "en",
            this.observed.Add);
        var context = new VoiceEngineContext(config, new ListLogger(), new FakeTimeProvider(), agent, _ => "Owner", hooks);
        this.audio.Append(new byte[3000 * TurnAudioBuffer.BytesPerMs]);
        return new DialogUserTurns(context, this.audio);
    }

    [Fact]
    public async Task AVerifiedTurn_IsRecordedAndDispatched_WithItsAudioVerified()
    {
        var outcome = await this.Create().HandleAsync(Turn);

        Assert.Equal(UserTurnOutcome.Dispatched, outcome);
        Assert.Equal("Log a set.", Assert.Single(this.dispatched).Content.Text);
        Assert.Equal(1600 * 16, this.verifier.Samples);
        Assert.Equal(("discord:2", 1600 * TurnAudioBuffer.BytesPerMs, "t1", "Log a set."), this.recorder.Committed);
        Assert.Equal(["Log a set."], this.observed);
    }

    [Fact]
    public async Task ARejectedSpeaker_IsNotDispatched()
    {
        this.verifier.Result = new VerificationResult.Reject(0.1f);

        Assert.Equal(UserTurnOutcome.Rejected, await this.Create().HandleAsync(Turn));
        Assert.Empty(this.dispatched);
    }

    [Fact]
    public async Task ABrokenVerifier_FailsOpen()
    {
        Assert.Equal(UserTurnOutcome.Dispatched, await this.Create(new ThrowingVerifier()).HandleAsync(Turn));
    }

    [Fact]
    public async Task WhileTheEnrollmentWizardRuns_TheTurnFeedsItAndNothingElse()
    {
        this.wizardActive = true;

        Assert.Equal(UserTurnOutcome.Enrollment, await this.Create().HandleAsync(Turn));
        Assert.Equal([1600 * 16], this.captured);
        Assert.Empty(this.dispatched);
        Assert.Null(this.recorder.Committed);
        Assert.Equal(0, this.verifier.Samples);
    }

    private sealed class RecordingVerifier : ISpeakerVerifier
    {
        public VerificationResult Result { get; set; } = new VerificationResult.Accept(0.9f);

        public int Samples { get; private set; }

        public ValueTask<VerificationResult> VerifyAsync(ReadOnlyMemory<short> pcm16Mono16k, string tenantId, CancellationToken cancellationToken)
        {
            this.Samples = pcm16Mono16k.Length;
            return ValueTask.FromResult(this.Result);
        }
    }

    private sealed class ThrowingVerifier : ISpeakerVerifier
    {
        public ValueTask<VerificationResult> VerifyAsync(ReadOnlyMemory<short> pcm16Mono16k, string tenantId, CancellationToken cancellationToken)
            => throw new InvalidOperationException("embedder down");
    }

    private sealed class FakeRecorder : IRecordingController
    {
        public (string ChannelKey, int Bytes, string UtteranceId, string Text)? Committed { get; private set; }

        public IReadOnlyCollection<ActiveSession> AllActive => [];

        public Task<StartResult> StartAsync(string channelKey, string? label, CancellationToken ct, string? channelDisplay = null, string? tenantId = null)
            => throw new NotSupportedException();

        public Task<StopResult> StopAsync(string channelKey, StopReason reason, CancellationToken ct) => throw new NotSupportedException();

        public ActiveSession? GetActive(string channelKey) => null;

        public void RecordCommittedUtterance(string channelKey, ReadOnlySpan<byte> pcm16k, string utteranceId, string text, string reason)
            => this.Committed = (channelKey, pcm16k.Length, utteranceId, text);
    }
}
```

Apply to `VoiceTurnTelemetryTests.cs`:

```diff
--- a/tests/Cortex.Contained.Channels.Discord.Tests/Dialog/VoiceTurnTelemetryTests.cs
+++ b/tests/Cortex.Contained.Channels.Discord.Tests/Dialog/VoiceTurnTelemetryTests.cs
@@ -9,7 +9,10 @@ public sealed class VoiceTurnTelemetryTests
     private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
     private readonly ListLogger logger = new();
 
-    private static UserTurnMessage Turn(string id) => new() { TurnId = id, Text = "Log a set.", EosToTurnMs = 400, SttMs = 250 };
+    private static UserTurnMessage Turn(string id) => new()
+    {
+        TurnId = id, Text = "Log a set.", EosToTurnMs = 400, SttMs = 250, VadStopMs = 210, SmartTurnMs = 35, PTurn = 0.97,
+    };
 
     [Fact]
     public void ACompletedTurn_LogsEveryStageFromTheEndOfSpeech()
@@ -28,7 +31,7 @@ public sealed class VoiceTurnTelemetryTests
         telemetry.Complete(interrupted: false);
 
         Assert.Equal(
-            "[voice-turn] turn=t1 engine=pipecat eosToTurnMs=400 sttMs=250 dispatchMs=420 agentFirstTextMs=1600 firstAudioMs=1900 toolRound=true interrupted=false",
+            "[voice-turn] turn=t1 engine=pipecat eosToTurnMs=400 vadStopMs=210 smartTurnMs=35 pTurn=0.97 sttMs=250 dispatchMs=420 agentFirstTextMs=1600 firstAudioMs=1900 toolRound=true cue=false interrupted=false falseInterrupt=0 outcome=dispatched",
             Assert.Single(this.logger.Lines));
     }
 
@@ -44,7 +47,21 @@ public sealed class VoiceTurnTelemetryTests
         Assert.Equal(2, this.logger.Lines.Count);
         Assert.Contains("turn=t1", this.logger.Lines[0], StringComparison.Ordinal);
         Assert.Contains("dispatchMs=-1", this.logger.Lines[0], StringComparison.Ordinal);
-        Assert.EndsWith("turn=t2 engine=pipecat eosToTurnMs=400 sttMs=250 dispatchMs=-1 agentFirstTextMs=-1 firstAudioMs=-1 toolRound=false interrupted=true", this.logger.Lines[1], StringComparison.Ordinal);
+        Assert.EndsWith("turn=t2 engine=pipecat eosToTurnMs=400 vadStopMs=210 smartTurnMs=35 pTurn=0.97 sttMs=250 dispatchMs=-1 agentFirstTextMs=-1 firstAudioMs=-1 toolRound=false cue=false interrupted=true falseInterrupt=0 outcome=dispatched", this.logger.Lines[1], StringComparison.Ordinal);
+    }
+
+    [Fact]
+    public void TheCue_FalseInterruptions_AndANonDispatchedOutcome_AreLogged()
+    {
+        var telemetry = new VoiceTurnTelemetry(this.logger, this.time);
+        telemetry.Begin(Turn("t1") with { PTurn = -1, SmartTurnMs = -1 });
+        telemetry.Outcome(UserTurnOutcome.Rejected);
+        telemetry.Complete(interrupted: false, cue: true, falseInterrupts: 2);
+
+        Assert.EndsWith(
+            "smartTurnMs=-1 pTurn=-1 sttMs=250 dispatchMs=-1 agentFirstTextMs=-1 firstAudioMs=-1 toolRound=false cue=true interrupted=false falseInterrupt=2 outcome=rejected",
+            Assert.Single(this.logger.Lines),
+            StringComparison.Ordinal);
     }
 }
 
```

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~DialogUserTurns|FullyQualifiedName~VoiceTurnTelemetry"`
Expected: build errors (`DialogUserTurns`, `UserTurnOutcome`, `Outcome(...)` not found).

- [ ] **Step 3: Implement**

`Dialog/DialogUserTurns.cs`:

```csharp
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
}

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

    public async Task<UserTurnOutcome> HandleAsync(UserTurnMessage turn)
    {
        var config = this.context.Config;
        var pcm = this.audio.Slice(turn.SpeechStartMs, turn.SpeechEndMs);
        var samples = AudioConverter.BytesToShorts(pcm);
        if (await this.context.Handler.CaptureEnrollment(samples).ConfigureAwait(false))
        {
            return UserTurnOutcome.Enrollment;
        }

        RecorderTap.Record(config.Recorder, config.VoiceChannelId, pcm, turn.TurnId, turn.Text, this.LogCaptureFailed);
        this.context.Handler.ObserveUserText(turn.Text);
        var gate = await DiscordVoiceGate.EvaluateAsync(
            config.SpeakerVerifier, config.TenantId, samples, CancellationToken.None, config.VerificationMetrics).ConfigureAwait(false);
        var outcome = await DiscordVoiceHandler.TryDispatchUtteranceAsync(
            this.context.Logger,
            turn.TurnId,
            config.LinkedUserId,
            turn.SttMs,
            turn.Text,
            gate,
            config.TenantId,
            this.context.DisplayName(config.LinkedUserId),
            this.context.Agent.OnTranscription).ConfigureAwait(false);
        return outcome switch
        {
            DiscordVoiceHandler.UtteranceDispatchOutcome.Dispatched => UserTurnOutcome.Dispatched,
            DiscordVoiceHandler.UtteranceDispatchOutcome.SkippedRejected => UserTurnOutcome.Rejected,
            _ => UserTurnOutcome.Empty,
        };
    }

    private void LogCaptureFailed(string turnId, string error) => LogRecorderTapFailed(this.context.Logger, turnId, error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-capture: tap failed for utt={UtteranceId}: {Error}")]
    private static partial void LogRecorderTapFailed(ILogger logger, string utteranceId, string error);
}
```

Replace `Dialog/VoiceTurnTelemetry.cs` with:

```csharp
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// The content-free <c>[voice-turn]</c> line per Pipecat turn (spec §7). End of speech is the
/// time the <c>user_turn</c> arrived minus its <c>eosToTurnMs</c>; every <c>…Ms</c> value is
/// measured from it (-1 = did not happen), except <c>smartTurnMs</c> (Smart Turn's inference time).
/// <c>cue</c>: a tool-round cue was played; <c>falseInterrupt</c>: backchannels the reply resumed
/// after; <c>outcome</c>: dispatched, rejected (speaker verification), enrollment or empty. A turn is
/// logged when its reply finished playing, when it was interrupted or not dispatched, or when the
/// next turn begins.
/// </summary>
internal sealed partial class VoiceTurnTelemetry
{
    private readonly ILogger logger;
    private readonly TimeProvider time;
    private readonly Lock gate = new();
    private TurnTimes? turn;

    public VoiceTurnTelemetry(ILogger logger, TimeProvider time)
    {
        this.logger = logger;
        this.time = time;
    }

    public void Begin(UserTurnMessage message)
    {
        lock (this.gate)
        {
            this.LogCurrent(interrupted: false, cue: false, falseInterrupts: 0);
            var endOfSpeech = this.time.GetUtcNow() - TimeSpan.FromMilliseconds(message.EosToTurnMs);
            this.turn = new TurnTimes(message, endOfSpeech);
        }
    }

    public void Dispatched() => this.Mark(t => t.DispatchMs ??= this.SinceEndOfSpeech(t));

    public void FirstText() => this.Mark(t => t.FirstTextMs ??= this.SinceEndOfSpeech(t));

    public void FirstAudio() => this.Mark(t => t.FirstAudioMs ??= this.SinceEndOfSpeech(t));

    public void ToolRound() => this.Mark(t => t.ToolRound = true);

    public void Outcome(UserTurnOutcome outcome) => this.Mark(t => t.Outcome = outcome);

    public void Complete(bool interrupted, bool cue = false, int falseInterrupts = 0)
    {
        lock (this.gate)
        {
            this.LogCurrent(interrupted, cue, falseInterrupts);
        }
    }

    private void Mark(Action<TurnTimes> update)
    {
        lock (this.gate)
        {
            if (this.turn is { } current)
            {
                update(current);
            }
        }
    }

    private int SinceEndOfSpeech(TurnTimes t) => (int)(this.time.GetUtcNow() - t.EndOfSpeech).TotalMilliseconds;

    private void LogCurrent(bool interrupted, bool cue, int falseInterrupts)
    {
        if (this.turn is { } current)
        {
            this.turn = null;
            var line = current.ToLogLine(interrupted, cue, falseInterrupts);
            this.LogTurn(line);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{VoiceTurnLine}")]
    private partial void LogTurn(string voiceTurnLine);

    internal sealed class TurnTimes(UserTurnMessage message, DateTimeOffset endOfSpeech)
    {
        public DateTimeOffset EndOfSpeech { get; } = endOfSpeech;

        public int? DispatchMs { get; set; }

        public int? FirstTextMs { get; set; }

        public int? FirstAudioMs { get; set; }

        public bool ToolRound { get; set; }

        public UserTurnOutcome Outcome { get; set; } = UserTurnOutcome.Dispatched;

        public string ToLogLine(bool interrupted, bool cue, int falseInterrupts)
            => string.Create(
                CultureInfo.InvariantCulture,
                $"[voice-turn] turn={message.TurnId} engine=pipecat eosToTurnMs={message.EosToTurnMs} vadStopMs={message.VadStopMs} smartTurnMs={message.SmartTurnMs} pTurn={message.PTurn:0.###} sttMs={message.SttMs} dispatchMs={this.DispatchMs ?? -1} agentFirstTextMs={this.FirstTextMs ?? -1} firstAudioMs={this.FirstAudioMs ?? -1} toolRound={Flag(this.ToolRound)} cue={Flag(cue)} interrupted={Flag(interrupted)} falseInterrupt={falseInterrupts} outcome={Name(this.Outcome)}");

        private static string Flag(bool value) => value ? "true" : "false";

        private static string Name(UserTurnOutcome outcome) => outcome switch
        {
            UserTurnOutcome.Rejected => "rejected",
            UserTurnOutcome.Empty => "empty",
            UserTurnOutcome.Enrollment => "enrollment",
            _ => "dispatched",
        };
    }
}
```

- [ ] **Step 4: Run them to verify they pass**

Run: the same `dotnet test` command.
Expected: all pass (verified turn: dispatched with 1600 ms of audio verified and recorded; rejected: not dispatched; broken verifier: fails open; wizard: captures only).

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Channels.Discord/Dialog/DialogUserTurns.cs src/Cortex.Contained.Channels.Discord/Dialog/VoiceTurnTelemetry.cs tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogUserTurnsTests.cs tests/Cortex.Contained.Channels.Discord.Tests/Dialog/VoiceTurnTelemetryTests.cs
git commit -m "feat(voice): Pipecat turns go through the wizard, recorder, language and speaker gate; full [voice-turn] line" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 15: the P2 `PipecatVoiceEngine`

**Files:**
- Replace: `src/Cortex.Contained.Channels.Discord/Dialog/PipecatVoiceEngine.cs`
- Test (replace): `tests/Cortex.Contained.Channels.Discord.Tests/Dialog/PipecatVoiceEngineTests.cs`

- [ ] **Step 1: Write the failing tests**

Replace `PipecatVoiceEngineTests.cs` with:

```csharp
using Cortex.Contained.Channels.Discord.Dialog;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;
using Cortex.Contained.Speech.SpeakerId;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class PipecatVoiceEngineTests : IAsyncLifetime
{
    private static readonly Uri DialogUri = new("ws://127.0.0.1:5400/v1/session");

    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
    private readonly List<FakeDialogSocket> sockets = [];
    private readonly List<InboundMessage> dispatched = [];
    private readonly List<string> aborted = [];
    private readonly List<TurnInterruptedNotification> interrupted = [];
    private readonly ListLogger logger = new();
    private readonly List<(string Text, string? Language)> spokenLocally = [];
    private readonly FakeRecovery recovery = new();
    private Exception? connectError;
    private int failingConnections;
    private readonly FixedVerifier verifier;
    private VerificationResult verification = new VerificationResult.Accept(0.9f);
    private PipecatVoiceEngine engine = null!;

    public PipecatVoiceEngineTests()
    {
        this.verifier = new FixedVerifier(() => this.verification);
    }

    public Task InitializeAsync()
    {
        var config = new VoiceHandlerConfig
        {
            TenantId = "default",
            GuildId = 1,
            VoiceChannelId = 2,
            LinkedUserId = 42,
            VoiceEngine = VoiceEngineKind.Pipecat,
            DialogUri = DialogUri,
            DialogRecovery = this.recovery,
            SpeakerVerifier = this.verifier,
        };
        var agent = new VoiceAgentCallbacks(
            message => { lock (this.dispatched) { this.dispatched.Add(message); } return Task.CompletedTask; },
            conversationId => { lock (this.aborted) { this.aborted.Add(conversationId); } return Task.CompletedTask; },
            notification => { lock (this.interrupted) { this.interrupted.Add(notification); } return Task.CompletedTask; });
        var hooks = VoiceEngineHooks.None with
        {
            SpeakLocally = (text, language) => { lock (this.spokenLocally) { this.spokenLocally.Add((text, language)); } return true; },
        };
        var context = new VoiceEngineContext(config, this.logger, this.time, agent, _ => "Owner", hooks);
        this.engine = new PipecatVoiceEngine(context, this.NextSocket);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await this.engine.StopSessionAsync();

    private FakeDialogSocket Socket => this.sockets[^1];

    private FakeDialogSocket NextSocket()
    {
        var socket = new FakeDialogSocket { ConnectError = this.sockets.Count < this.failingConnections ? this.connectError : null };
        lock (this.sockets)
        {
            this.sockets.Add(socket);
        }

        return socket;
    }

    private async Task StartWithTurnAsync(RecordingAudioSink? sink = null)
    {
        await this.engine.StartSessionAsync(sink ?? new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");
        this.Socket.Receive(new UserTurnMessage { TurnId = "t1", Text = "Log a set.", EosToTurnMs = 380, SttMs = 250 });
        await Eventually.TrueAsync(() => this.dispatched.Count == 1, "dispatch");
    }

    [Fact]
    public async Task StartSession_ConnectsAndStartsTheSession()
    {
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);

        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");
        Assert.Equal(DialogUri, this.Socket.ConnectedTo);
        Assert.Equal(new SessionStartMessage("discord-voice-default", null), this.Socket.SentMessages[0]);
    }

    [Fact]
    public async Task UserTurn_IsDispatchedToTheVoiceConversation()
    {
        await this.StartWithTurnAsync();

        var message = Assert.Single(this.dispatched);
        Assert.Equal("Log a set.", message.Content.Text);
        Assert.Equal("discord-voice-default", message.ConversationId);
        Assert.Equal("true", message.Properties!["voice"]);
        Assert.Equal("Owner", message.Sender.DisplayName);
    }

    [Fact]
    public async Task AgentReply_IsRelayedForTheCurrentTurn()
    {
        await this.StartWithTurnAsync();

        this.engine.OnAgentText("Logging that set. ");
        this.engine.OnAgentSegmentEnd();
        this.engine.OnAgentText("Done.");
        this.engine.OnAgentDone();

        await Eventually.TrueAsync(() => this.Socket.SentMessages.Count == 5, "reply relayed");
        Assert.Equal(
            new DialogMessage[]
            {
                new AgentTextMessage("t1", "Logging that set. "), new AgentToolStartedMessage("t1"),
                new AgentTextMessage("t1", "Done."), new AgentDoneMessage("t1"),
            },
            this.Socket.SentMessages.Skip(1));
    }

    [Fact]
    public async Task AgentText_WithoutATurn_IsDropped()
    {
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");

        this.engine.OnAgentText("Stray text.");

        await Task.Delay(50);
        Assert.Single(this.Socket.SentMessages);
    }

    [Fact]
    public async Task ReplyAudio_IsPlayedToTheSink()
    {
        var sink = new RecordingAudioSink();
        await this.StartWithTurnAsync(sink);

        this.Socket.ReceiveAudio(new byte[DialogAudioPlayer.MonoFrameBytes * 2]);

        await Eventually.TrueAsync(() => sink.Frames.Count == 2, "two 20 ms frames played");
    }

    [Fact]
    public async Task Interrupted_AbortsTheGenerationAndRecordsWhatWasHeard()
    {
        await this.StartWithTurnAsync();

        this.Socket.Receive(new InterruptedMessage("t1", "Logging that set."));

        await Eventually.TrueAsync(() => this.interrupted.Count == 1, "interruption recorded");
        Assert.Equal(["discord-voice-default"], this.aborted);
        Assert.Equal("Logging that set. …", this.interrupted[0].PlayedText);
        this.engine.OnAgentText("Late text.");
        await Task.Delay(50);
        Assert.DoesNotContain(this.Socket.SentMessages, m => m is AgentTextMessage);
    }

    [Fact]
    public async Task Interrupted_DuringAToolRound_DoesNotAbort_AndNothingHeardRecordsNothing()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentSegmentEnd();

        this.Socket.Receive(new InterruptedMessage("t1", string.Empty));
        this.Socket.Receive(new InterruptedMessage("t0", "stale"));

        await Eventually.TrueAsync(() => this.logger.Lines.Any(l => l.Contains("interrupted=true", StringComparison.Ordinal)), "turn logged");
        Assert.Empty(this.aborted);
        Assert.Empty(this.interrupted);
    }

    /// <summary>Advances the fake clock in small steps until background retries made <paramref name="condition"/> true.</summary>
    private async Task AdvanceUntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            this.time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task ClosedConnection_SaysItCannotHear_RestartsTheSidecar_AndReconnects()
    {
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "first session_start");

        this.sockets[0].Close();

        await this.AdvanceUntilAsync(() => this.sockets.Count == 2 && this.sockets[1].SentMessages.Count == 1, "second session_start");
        Assert.Equal([(PipecatVoiceEngine.NoticeEnglish, "en")], this.spokenLocally);
        Assert.Equal(1, this.recovery.Restarts);
    }

    [Fact]
    public async Task AnUnreachableSidecar_IsRetriedWithBackoff_ThenTheSessionGivesUp()
    {
        this.connectError = new InvalidOperationException("refused");
        this.failingConnections = int.MaxValue;
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);

        await this.AdvanceUntilAsync(
            () => this.logger.Lines.Any(l => l.Contains("giving up", StringComparison.Ordinal)), "gave up");

        Assert.Equal(DialogOutage.Delays.Length + 1, this.sockets.Count);
        Assert.Single(this.spokenLocally);
        Assert.Equal(2, this.recovery.Restarts);
    }

    [Fact]
    public async Task TurnFinished_AfterPlaybackStoppedBeforeAgentDone_EndsTheTurn()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Let me check.");
        this.Socket.Receive(new BotStoppedSpeakingMessage("t1", "Let me check.", Interrupted: false));
        this.engine.OnAgentDone();

        this.Socket.Receive(new TurnFinishedMessage("t1"));
        await Eventually.TrueAsync(() => this.logger.Lines.Any(l => l.StartsWith("[voice-turn] turn=t1", StringComparison.Ordinal) && l.Contains("interrupted=false", StringComparison.Ordinal)), "turn logged");

        this.Socket.Receive(new InterruptedMessage("t1", "Let me check."));
        await Task.Delay(50);
        Assert.Empty(this.interrupted);
        Assert.Empty(this.aborted);
    }

    [Fact]
    public async Task Interrupted_DuringThePostToolAnswer_AbortsTheGeneration()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Let me check.");
        this.engine.OnAgentSegmentEnd();
        this.engine.OnAgentText("Found it, ");

        this.Socket.Receive(new InterruptedMessage("t1", "Let me check."));

        await Eventually.TrueAsync(() => this.interrupted.Count == 1, "interruption recorded");
        Assert.Equal(["discord-voice-default"], this.aborted);
    }

    [Fact]
    public async Task Interrupted_DuringAToolRound_DiscardsTheOldReplyAndTheNextTurnFlowsNormally()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Let me check.");
        this.engine.OnAgentSegmentEnd();
        this.Socket.Receive(new InterruptedMessage("t1", "Let me check."));
        await Eventually.TrueAsync(() => this.interrupted.Count == 1, "interruption recorded");
        this.Socket.Receive(new UserTurnMessage { TurnId = "t2", Text = "Never mind.", EosToTurnMs = 300, SttMs = 200 });
        await Eventually.TrueAsync(() => this.dispatched.Count == 2, "second turn dispatched");

        this.engine.OnAgentText("Found it, ");
        this.engine.OnAgentSegmentEnd();
        this.engine.OnAgentText("all logged.");
        this.engine.OnAgentDone();
        await Task.Delay(50);
        Assert.DoesNotContain(this.Socket.SentMessages, m => m is AgentTextMessage { TurnId: "t2" } or AgentDoneMessage { TurnId: "t2" } or AgentToolStartedMessage { TurnId: "t2" });

        this.engine.OnAgentText("Sure.");
        this.engine.OnAgentDone();
        await Eventually.TrueAsync(() => this.Socket.SentMessages.Count(m => m is AgentDoneMessage { TurnId: "t2" }) == 1, "t2 reply relayed");
        Assert.Equal(new AgentTextMessage("t2", "Sure."), this.Socket.SentMessages.OfType<AgentTextMessage>().Single(m => m.TurnId == "t2"));
        Assert.Empty(this.aborted);
    }

    [Fact]
    public async Task ConnectionFailure_OfAnyKind_ReconnectsAfterTheDelay()
    {
        this.connectError = new InvalidOperationException("boom");
        this.failingConnections = 1;
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);

        await this.AdvanceUntilAsync(() => this.sockets.Count == 2 && this.sockets[1].SentMessages.Count == 1, "second session_start");
        Assert.Contains(this.logger.Lines, l => l.Contains("InvalidOperationException", StringComparison.Ordinal));
        Assert.DoesNotContain(this.logger.Lines, l => l.Contains("boom", StringComparison.Ordinal));
    }
    [Fact]
    public async Task OwnerAudio_IsStreamedAs16kMonoFrames_UntilTheStreamEnds()
    {
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");
        using var microphone = new MemoryStream(new byte[MicrophonePump.DiscordFrameBytes]);

        await this.engine.PumpOwnerAudioAsync(microphone, CancellationToken.None);

        await Eventually.TrueAsync(() => this.Socket.SentAudio.Count == 1, "one microphone frame sent");
        Assert.Equal(MicrophonePump.DialogFrameBytes, this.Socket.SentAudio[0].Length);
    }

    [Fact]
    public async Task VoiceTurnLine_IsLoggedWhenTheReplyFinishesPlaying()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Done.");
        this.engine.OnAgentDone();

        this.Socket.Receive(new TurnFinishedMessage("t1"));

        await Eventually.TrueAsync(() => this.logger.Lines.Any(l => l.StartsWith("[voice-turn] turn=t1", StringComparison.Ordinal)), "turn logged");
    }

    [Fact]
    public async Task ARejectedSpeaker_IsNotDispatched_AndTheTurnIsCancelledInTheSidecar()
    {
        this.verification = new VerificationResult.Reject(0.1f);
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");

        this.Socket.Receive(new UserTurnMessage { TurnId = "t1", Text = "Someone else.", EosToTurnMs = 380 });

        await Eventually.TrueAsync(() => this.Socket.SentMessages.Contains(new CancelMessage("t1")), "turn cancelled");
        Assert.Empty(this.dispatched);
        Assert.Contains(this.logger.Lines, l => l.StartsWith("[voice-turn] turn=t1", StringComparison.Ordinal) && l.EndsWith("outcome=rejected", StringComparison.Ordinal));
        this.engine.OnAgentText("Stray.");
        await Task.Delay(50);
        Assert.DoesNotContain(this.Socket.SentMessages, m => m is AgentTextMessage);
    }

    [Fact]
    public async Task ProactiveSpeech_IsSpokenByTheSidecar_OnlyWhileConnected()
    {
        Assert.False(this.engine.TrySpeak("Too early.", "en"));
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");

        Assert.True(this.engine.TrySpeak("Your timer is done.", "en"));

        await Eventually.TrueAsync(() => this.Socket.SentMessages.Count == 2, "speak sent");
        var speak = Assert.IsType<SpeakMessage>(this.Socket.SentMessages[1]);
        Assert.Equal(("Your timer is done.", "en"), (speak.Text, speak.Language));
    }

    [Fact]
    public async Task LosingTheSidecarMidTurn_AbortsTheGeneration()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Logging ");

        this.Socket.Close();

        await Eventually.TrueAsync(() => this.aborted.Count == 1, "generation aborted");
        Assert.Contains(this.logger.Lines, l => l.StartsWith("[voice-turn] turn=t1", StringComparison.Ordinal) && l.Contains("interrupted=true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheOwnersMicrophone_IsKeptForTheTurnsSpeakerCheck()
    {
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");
        using var microphone = new MemoryStream(new byte[MicrophonePump.DiscordFrameBytes * 50]);
        await this.engine.PumpOwnerAudioAsync(microphone, CancellationToken.None);

        this.Socket.Receive(new UserTurnMessage { TurnId = "t1", Text = "Log a set.", SpeechStartMs = 300, SpeechEndMs = 700 });

        await Eventually.TrueAsync(() => this.dispatched.Count == 1, "dispatch");
        Assert.Equal(1000 * 16, this.verifier.LastSamples);
    }

    [Fact]
    public void Factory_BuildsTheEngineOnlyForPipecat()
    {
        var legacy = new VoiceHandlerConfig { TenantId = "default", GuildId = 1, VoiceChannelId = 2, LinkedUserId = 42 };
        var callbacks = new VoiceAgentCallbacks(_ => Task.CompletedTask, _ => Task.CompletedTask, _ => Task.CompletedTask);

        Assert.Null(VoiceEngineFactory.Create(new VoiceEngineContext(legacy, this.logger, this.time, callbacks, _ => "x")));
        Assert.IsType<PipecatVoiceEngine>(VoiceEngineFactory.Create(new VoiceEngineContext(
            legacy with { VoiceEngine = VoiceEngineKind.Pipecat }, this.logger, this.time, callbacks, _ => "x")));
    }

    private sealed class FakeRecovery : IDialogRecovery
    {
        private int restarts;

        public int Restarts => Volatile.Read(ref this.restarts);

        public Task<bool> EnsureRunningAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> RestartAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this.restarts);
            return Task.FromResult(true);
        }
    }

    private sealed class FixedVerifier(Func<VerificationResult> result) : ISpeakerVerifier
    {
        public int LastSamples { get; private set; }

        public ValueTask<VerificationResult> VerifyAsync(ReadOnlyMemory<short> pcm16Mono16k, string tenantId, CancellationToken cancellationToken)
        {
            LastSamples = pcm16Mono16k.Length;
            return ValueTask.FromResult(result());
        }
    }
}
```

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~PipecatVoiceEngineTests"`
Expected: build error `CS0117: 'PipecatVoiceEngine' does not contain a definition for 'NoticeEnglish'`.

- [ ] **Step 3: Implement**

Replace `Dialog/PipecatVoiceEngine.cs` with:

```csharp
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// <see cref="IVoiceEngine"/> backed by the cortex-dialog sidecar (Pipecat). Per voice session it
/// keeps one WebSocket open, streams the owner's microphone into it (keeping the last 30 s for the
/// turns' audio), hands each <c>user_turn</c> to <see cref="DialogUserTurns"/> (wizard, recorder,
/// speaker verification, dispatch; a turn not dispatched is cancelled in the sidecar), relays the
/// agent's streamed reply as <c>agent_text</c>, sends proactive speech as <c>speak</c> and plays the
/// audio it gets back. On <c>interrupted</c> it aborts the generation (unless a tool is executing,
/// whose generation runs on and is discarded, <see cref="DialogTurnState"/>) and records what the
/// user heard; <c>turn_finished</c> ends the turn. When the sidecar is unreachable it says so through
/// the handler's own TTS, restarts the sidecar and retries with backoff (<see cref="DialogOutage"/>).
/// </summary>
internal sealed partial class PipecatVoiceEngine : IVoiceEngine, IDialogHandler
{
    internal const string NoticeEnglish = "I can't hear you right now, give me a moment.";
    internal const string NoticeRussian = "Я тебя сейчас не слышу, дай мне минутку.";

    private readonly VoiceEngineContext context;
    private readonly ILogger logger;
    private readonly Func<IDialogSocket> socketFactory;
    private readonly VoiceTurnTelemetry telemetry;
    private readonly DialogTurnState turns;
    private readonly TurnAudioBuffer audio = new();
    private readonly DialogUserTurns userTurns;
    private readonly string conversationId;
    private CancellationTokenSource? sessionCts;
    private Task? runTask;
    private DialogAudioPlayer? player;
    private volatile DialogClient? client;

    public PipecatVoiceEngine(VoiceEngineContext context, Func<IDialogSocket> socketFactory)
    {
        this.context = context;
        this.logger = context.Logger;
        this.socketFactory = socketFactory;
        this.telemetry = new VoiceTurnTelemetry(context.Logger, context.Time);
        this.turns = new DialogTurnState(context.Time);
        this.userTurns = new DialogUserTurns(context, this.audio);
        this.conversationId = DiscordVoiceHandler.VoiceConversationId(context.Config.TenantId);
    }

    public Task StartSessionAsync(IAudioOutSink sink, CancellationToken ct)
    {
        this.player = new DialogAudioPlayer(sink, this.context.Config.OutputGain);
        this.sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = this.sessionCts.Token;
        this.runTask = Task.Run(() => this.RunAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopSessionAsync()
    {
        if (this.sessionCts is not { } cts)
        {
            return;
        }

        this.sessionCts = null;
        await cts.CancelAsync().ConfigureAwait(false);
        if (this.runTask is { } run)
        {
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        cts.Dispose();
        this.telemetry.Complete(interrupted: false);
        this.turns.Clear();
    }

    public async Task PumpOwnerAudioAsync(Stream audioIn, CancellationToken ct)
    {
        var pump = new MicrophonePump(audioIn, this.SendMicrophone, this.context.Time);
        try
        {
            await pump.RunAsync(ct).ConfigureAwait(false);
            this.LogPumpEnded("end of stream");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Session over.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            this.LogPumpEnded(ex.Message);
        }
    }

    public void OnAgentText(string chunk)
    {
        if (this.turns.OnText() is { } turnId && this.client is { } connected)
        {
            this.telemetry.FirstText();
            connected.Post(new AgentTextMessage(turnId, chunk));
        }
    }

    public void OnAgentSegmentEnd()
    {
        if (this.turns.OnSegmentEnd() is { } turnId && this.client is { } connected)
        {
            this.telemetry.ToolRound();
            connected.Post(new AgentToolStartedMessage(turnId));
        }
    }

    public void OnAgentDone()
    {
        if (this.turns.OnDone() is { } turnId && this.client is { } connected)
        {
            connected.Post(new AgentDoneMessage(turnId));
        }
    }

    public bool TrySpeak(string text, string? language)
    {
        if (this.client is not { } connected)
        {
            return false;
        }

        connected.Post(new SpeakMessage(Guid.NewGuid().ToString("N")[..8], text, language));
        return true;
    }

    public Task OnMessageAsync(DialogMessage message) => message switch
    {
        UserTurnMessage turn => this.OnUserTurnAsync(turn),
        InterruptedMessage interrupted => this.OnInterruptedAsync(interrupted),
        TurnFinishedMessage finished => this.OnTurnFinished(finished),
        _ => Task.CompletedTask,
    };

    public async Task OnAudioAsync(ReadOnlyMemory<byte> pcm)
    {
        if (this.player is { } output && this.sessionCts is { } cts)
        {
            this.telemetry.FirstAudio();
            await output.PlayAsync(pcm, cts.Token).ConfigureAwait(false);
        }
    }

    private void SendMicrophone(ReadOnlyMemory<byte> pcm)
    {
        if (this.client is { } connected)
        {
            connected.PostAudio(pcm);
            this.audio.Append(pcm.Span);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var outage = new DialogOutage();
        while (!ct.IsCancellationRequested)
        {
            var stable = await this.RunConnectionAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            var step = outage.Next(stable);
            if (step.GiveUp)
            {
                this.LogGaveUp(DialogOutage.Delays.Length);
                return;
            }

            if (!await this.RecoverAsync(step, ct).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>The notice, a sidecar restart and the backoff of one outage step; false once the session ended.</summary>
    private async Task<bool> RecoverAsync(OutageStep step, CancellationToken ct)
    {
        if (step.SpeakNotice)
        {
            var russian = string.Equals(this.context.Handler.Language(), "ru", StringComparison.OrdinalIgnoreCase);
            this.context.Handler.SpeakLocally(russian ? NoticeRussian : NoticeEnglish, russian ? "ru" : "en");
        }

        try
        {
            if (step.Restart && this.context.Config.DialogRecovery is { } recovery)
            {
                this.LogRestarting();
                await recovery.RestartAsync(ct).ConfigureAwait(false);
            }

            await Task.Delay(step.Delay, this.context.Time, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>One connection, from connect to close; true when it stayed up for <see cref="DialogOutage.StableAfter"/>.</summary>
    private async Task<bool> RunConnectionAsync(CancellationToken ct)
    {
        DateTimeOffset? connectedAt = null;
        try
        {
            var socket = this.socketFactory();
            await using (socket.ConfigureAwait(false))
            {
                await socket.ConnectAsync(this.context.Config.DialogUri, ct).ConfigureAwait(false);
                connectedAt = this.context.Time.GetUtcNow();
                var connected = new DialogClient(socket);
                this.audio.Reset();
                connected.Post(new SessionStartMessage(this.conversationId, null));
                this.client = connected;
                this.LogConnected(this.context.Config.DialogUri);
                await connected.RunAsync(this, ct).ConfigureAwait(false);
                this.LogDisconnected();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Session over.
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            this.LogConnectionFailed(this.context.Config.DialogUri, ex.GetType().Name);
        }
        finally
        {
            this.client = null;
        }

        if (!ct.IsCancellationRequested && this.turns.CurrentTurnId is { } lost)
        {
            await this.EndTurnAsync(lost, playedText: string.Empty).ConfigureAwait(false);
        }

        return connectedAt is { } at && this.context.Time.GetUtcNow() - at >= DialogOutage.StableAfter;
    }

    private async Task OnUserTurnAsync(UserTurnMessage turn)
    {
        this.telemetry.Begin(turn);
        this.turns.Begin(turn.TurnId);
        var outcome = await this.userTurns.HandleAsync(turn).ConfigureAwait(false);
        if (outcome == UserTurnOutcome.Dispatched)
        {
            this.telemetry.Dispatched();
            return;
        }

        this.telemetry.Outcome(outcome);
        if (this.turns.Finish(turn.TurnId))
        {
            this.client?.Post(new CancelMessage(turn.TurnId));
            this.telemetry.Complete(interrupted: false);
        }
    }

    private Task OnInterruptedAsync(InterruptedMessage interrupted)
        => this.EndTurnAsync(interrupted.TurnId, interrupted.PlayedText, interrupted.Cue, interrupted.FalseInterrupts);

    /// <summary>The user took the floor (or the sidecar went away) during the turn: abort or discard the generation, keep what was heard.</summary>
    private async Task EndTurnAsync(string turnId, string playedText, bool cue = false, int falseInterrupts = 0)
    {
        var action = this.turns.Interrupt(turnId);
        if (action == InterruptAction.Stale)
        {
            return;
        }

        this.player?.Clear();
        this.telemetry.Complete(interrupted: true, cue, falseInterrupts);
        if (action == InterruptAction.Abort)
        {
            await VoiceAgentActions.AbortGenerationAsync(
                this.logger, this.conversationId, this.context.Agent.OnAbortGeneration, "pipecat-interrupted").ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(playedText))
        {
            var progress = new PlaybackProgress([playedText], null, 0.0);
            await VoiceAgentActions.CommitInterruptAsync(
                this.logger, this.conversationId, this.context.Agent.OnTurnInterrupted, progress).ConfigureAwait(false);
        }
    }

    private Task OnTurnFinished(TurnFinishedMessage finished)
    {
        if (this.turns.Finish(finished.TurnId))
        {
            this.telemetry.Complete(interrupted: false, finished.Cue, finished.FalseInterrupts);
        }

        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-dialog: connected to {DialogUri}")]
    private partial void LogConnected(Uri dialogUri);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: connection closed by cortex-dialog; reconnecting")]
    private partial void LogDisconnected();

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: connection to {DialogUri} failed ({ErrorType}); retrying")]
    private partial void LogConnectionFailed(Uri dialogUri, string errorType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: cortex-dialog unreachable; restarting the sidecar")]
    private partial void LogRestarting();

    [LoggerMessage(Level = LogLevel.Error, Message = "voice-dialog: cortex-dialog still unreachable after {Attempts} attempts; giving up until the owner joins voice again")]
    private partial void LogGaveUp(int attempts);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-dialog: microphone stream ended: {Error}")]
    private partial void LogPumpEnded(string error);
}
```

- [ ] **Step 4: Run all Discord tests**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests`
Expected: **467 passed** (the notice is spoken once per outage, the sidecar is restarted on the first and fourth failure, the session gives up after 9 attempts; a rejected turn is `cancel`led and logged `outcome=rejected`; losing the socket mid-turn aborts the generation).

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Channels.Discord/Dialog/PipecatVoiceEngine.cs tests/Cortex.Contained.Channels.Discord.Tests/Dialog/PipecatVoiceEngineTests.cs
git commit -m "feat(voice): speaker-gated Pipecat turns, speak, notice + sidecar restart with backoff, race-free discard latch" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 16: Bridge — the sidecar lifecycle as `IDialogRecovery`, always compose up, wiring

**Files:**
- Replace: `src/Cortex.Contained.Bridge/Speech/DialogSidecarLifecycle.cs`
- Modify: `Speech/IDialogComposeRunner.cs`, `Speech/DockerComposeCommandRunner.cs`, `Tenants/TenantEndpoints.cs`, `Program.cs`
- Test: `tests/Cortex.Contained.Bridge.Tests/Speech/DialogSidecarLifecycleTests.cs`

- [ ] **Step 1: Write the failing tests**

Apply to `DialogSidecarLifecycleTests.cs`:

```diff
--- a/tests/Cortex.Contained.Bridge.Tests/Speech/DialogSidecarLifecycleTests.cs
+++ b/tests/Cortex.Contained.Bridge.Tests/Speech/DialogSidecarLifecycleTests.cs
@@ -27,7 +27,6 @@ public sealed class DialogSidecarLifecycleTests
     [Fact]
     public async Task Enabled_NotRunning_StartsAndWaitsUntilReady()
     {
-        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(false);
         this.runner.StartDialogAsync(Arg.Any<CancellationToken>()).Returns(true);
         this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(false, true);
 
@@ -40,7 +39,6 @@ public sealed class DialogSidecarLifecycleTests
     [Fact]
     public async Task Enabled_StartFails_DoesNotPoll()
     {
-        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(false);
         this.runner.StartDialogAsync(Arg.Any<CancellationToken>()).Returns(false);
 
         await this.Sut().ReconcileAsync(enabled: true, CancellationToken.None);
@@ -49,17 +47,62 @@ public sealed class DialogSidecarLifecycleTests
     }
 
     [Fact]
-    public async Task Enabled_NeverReady_GivesUpAfterTheAttempts()
+    public async Task Enabled_AlreadyRunning_StillComposesUp_SoANewlyPulledImageIsPickedUp()
     {
         this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(true);
-        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(false);
+        this.runner.StartDialogAsync(Arg.Any<CancellationToken>()).Returns(true);
+        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(true);
 
         await this.Sut().ReconcileAsync(enabled: true, CancellationToken.None);
 
-        await this.runner.DidNotReceive().StartDialogAsync(Arg.Any<CancellationToken>());
+        await this.runner.Received(1).StartDialogAsync(Arg.Any<CancellationToken>());
+    }
+
+    [Fact]
+    public async Task Enabled_NeverReady_GivesUpAfterTheAttempts()
+    {
+        this.runner.StartDialogAsync(Arg.Any<CancellationToken>()).Returns(true);
+        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(false);
+
+        Assert.False(await this.Sut().EnsureRunningAsync(CancellationToken.None));
+
         await this.probe.Received(3).IsReadyAsync(Arg.Any<CancellationToken>());
     }
 
+    [Fact]
+    public async Task Restart_RunningSidecar_IsRestartedAndWaitedFor()
+    {
+        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(true);
+        this.runner.RestartDialogAsync(Arg.Any<CancellationToken>()).Returns(true);
+        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(false, true);
+
+        Assert.True(await this.Sut().RestartAsync(CancellationToken.None));
+
+        await this.runner.Received(1).RestartDialogAsync(Arg.Any<CancellationToken>());
+        await this.runner.DidNotReceive().StartDialogAsync(Arg.Any<CancellationToken>());
+    }
+
+    [Fact]
+    public async Task Restart_StoppedSidecar_IsStarted()
+    {
+        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(false);
+        this.runner.StartDialogAsync(Arg.Any<CancellationToken>()).Returns(true);
+        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(true);
+
+        Assert.True(await this.Sut().RestartAsync(CancellationToken.None));
+
+        await this.runner.DidNotReceive().RestartDialogAsync(Arg.Any<CancellationToken>());
+    }
+
+    [Fact]
+    public async Task Restart_RunnerThrows_IsFalseAndDoesNotPropagate()
+    {
+        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>())
+            .Returns<bool>(_ => throw new InvalidOperationException("docker exploded"));
+
+        Assert.False(await this.Sut().RestartAsync(CancellationToken.None));
+    }
+
     [Fact]
     public async Task Disabled_Running_Stops()
     {
@@ -74,7 +117,7 @@ public sealed class DialogSidecarLifecycleTests
     [Fact]
     public async Task RunnerThrows_DoesNotPropagate()
     {
-        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>())
+        this.runner.StartDialogAsync(Arg.Any<CancellationToken>())
             .Returns<bool>(_ => throw new InvalidOperationException("docker exploded"));
 
         await this.Sut().ReconcileAsync(enabled: true, CancellationToken.None);
```

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet test tests\Cortex.Contained.Bridge.Tests --filter "FullyQualifiedName~DialogSidecarLifecycleTests"`
Expected: build errors (`RestartDialogAsync`, `EnsureRunningAsync`, `RestartAsync` not found).

- [ ] **Step 3: Implement**

Replace `Speech/DialogSidecarLifecycle.cs` with:

```csharp
using Cortex.Contained.Channels.Discord;
using Cortex.Contained.Channels.Discord.Dialog;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>
/// Converges the dialog sidecar (cortex-dialog) with the Discord voice engine: it runs only when
/// <c>Discord:Voice:Engine=pipecat</c>. Starting always runs <c>compose up -d dialog</c>, which is a
/// no-op for an up-to-date container and recreates it when the pinned image changed (a deploy pulls
/// the new image, the Bridge restart picks it up). Starting and restarting wait (bounded) until
/// <c>/health</c> answers and are serialized. As <see cref="IDialogRecovery"/> the Pipecat engine
/// starts it on join (warm-up) and restarts it when a voice session loses it. Mirrors
/// <see cref="SttSidecarLifecycle"/>: failures are logged, never propagated.
/// </summary>
public sealed partial class DialogSidecarLifecycle : IDialogRecovery, IDisposable
{
    private readonly IDialogComposeRunner runner;
    private readonly IDialogReadinessProbe probe;
    private readonly ILogger<DialogSidecarLifecycle> logger;
    private readonly TimeProvider time;
    private readonly SemaphoreSlim gate = new(1, 1);

    public DialogSidecarLifecycle(
        IDialogComposeRunner runner, IDialogReadinessProbe probe, ILogger<DialogSidecarLifecycle> logger, TimeProvider? time = null)
    {
        this.runner = runner;
        this.probe = probe;
        this.logger = logger;
        this.time = time ?? TimeProvider.System;
    }

    /// <summary>Gap between readiness polls after a start.</summary>
    internal TimeSpan ReadyPollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Readiness polls before giving up (the image's own healthcheck keeps watching).</summary>
    internal int ReadyPollAttempts { get; init; } = 30;

    /// <summary>Whether the configured Discord voice engine needs cortex-dialog.</summary>
    public static bool IsWanted(DiscordChannelOptions? options) => options?.VoiceEngine == VoiceEngineKind.Pipecat;

    /// <summary>Bridge start: up (and recreated if its image changed) when wanted, stopped otherwise.</summary>
    public async Task ReconcileAsync(bool enabled, CancellationToken cancellationToken)
    {
        if (enabled)
        {
            await this.EnsureRunningAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await this.SerializedAsync(
            async ct =>
            {
                if (await this.runner.IsDialogRunningAsync(ct).ConfigureAwait(false))
                {
                    this.LogStopping();
                    await this.runner.StopDialogAsync(ct).ConfigureAwait(false);
                }

                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> EnsureRunningAsync(CancellationToken cancellationToken)
        => this.SerializedAsync(
            async ct =>
            {
                this.LogStarting();
                if (!await this.runner.StartDialogAsync(ct).ConfigureAwait(false))
                {
                    this.LogStartFailed();
                    return false;
                }

                return await this.WaitReadyAsync(ct).ConfigureAwait(false);
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<bool> RestartAsync(CancellationToken cancellationToken)
        => this.SerializedAsync(
            async ct =>
            {
                this.LogRestarting();
                var running = await this.runner.IsDialogRunningAsync(ct).ConfigureAwait(false);
                var done = running
                    ? await this.runner.RestartDialogAsync(ct).ConfigureAwait(false)
                    : await this.runner.StartDialogAsync(ct).ConfigureAwait(false);
                if (!done)
                {
                    this.LogStartFailed();
                    return false;
                }

                return await this.WaitReadyAsync(ct).ConfigureAwait(false);
            },
            cancellationToken);

    public void Dispose() => this.gate.Dispose();

    private async Task<bool> SerializedAsync(Func<CancellationToken, Task<bool>> action, CancellationToken cancellationToken)
    {
        try
        {
            await this.gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await action(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                this.gate.Release();
            }
        }
        catch (Exception ex)
        {
            this.LogReconcileFailed(ex.Message);
            return false;
        }
    }

    private async Task<bool> WaitReadyAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < this.ReadyPollAttempts; attempt++)
        {
            if (await this.probe.IsReadyAsync(cancellationToken).ConfigureAwait(false))
            {
                this.LogReady();
                return true;
            }

            await Task.Delay(this.ReadyPollInterval, this.time, cancellationToken).ConfigureAwait(false);
        }

        this.LogNotReady(this.ReadyPollAttempts);
        return false;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "cortex-dialog: compose up (Discord voice engine: pipecat; recreated if its image changed)")]
    private partial void LogStarting();

    [LoggerMessage(Level = LogLevel.Warning, Message = "cortex-dialog: restarting it for a voice session that lost it")]
    private partial void LogRestarting();

    [LoggerMessage(Level = LogLevel.Information, Message = "Discord voice engine is not pipecat — stopping cortex-dialog")]
    private partial void LogStopping();

    [LoggerMessage(Level = LogLevel.Warning, Message = "cortex-dialog failed to start (docker compose --profile voice up/restart dialog)")]
    private partial void LogStartFailed();

    [LoggerMessage(Level = LogLevel.Information, Message = "cortex-dialog ready")]
    private partial void LogReady();

    [LoggerMessage(Level = LogLevel.Warning, Message = "cortex-dialog not ready after {Attempts} polls; voice sessions will keep retrying")]
    private partial void LogNotReady(int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "cortex-dialog reconcile failed: {Error}")]
    private partial void LogReconcileFailed(string error);
}
```

Apply to `Speech/IDialogComposeRunner.cs`:

```diff
--- a/src/Cortex.Contained.Bridge/Speech/IDialogComposeRunner.cs
+++ b/src/Cortex.Contained.Bridge/Speech/IDialogComposeRunner.cs
@@ -12,6 +12,9 @@ public interface IDialogComposeRunner
     /// <summary>`docker compose --profile voice stop dialog`. Returns true on exit 0.</summary>
     Task<bool> StopDialogAsync(CancellationToken cancellationToken);
 
+    /// <summary>`docker compose --profile voice restart dialog`. Returns true on exit 0.</summary>
+    Task<bool> RestartDialogAsync(CancellationToken cancellationToken);
+
     /// <summary>True if the `cortex-dialog` container is currently running.</summary>
     Task<bool> IsDialogRunningAsync(CancellationToken cancellationToken);
 }
```

Apply to `Speech/DockerComposeCommandRunner.cs`:

```diff
--- a/src/Cortex.Contained.Bridge/Speech/DockerComposeCommandRunner.cs
+++ b/src/Cortex.Contained.Bridge/Speech/DockerComposeCommandRunner.cs
@@ -130,6 +130,13 @@ public sealed partial class DockerComposeCommandRunner : IComposeCommandRunner,
             ShortTimeout,
             cancellationToken);
 
+    /// <inheritdoc />
+    public Task<bool> RestartDialogAsync(CancellationToken cancellationToken)
+        => this.RunCommandAsync(
+            $"compose -f \"{this.composeFilePath}\" --profile voice restart dialog",
+            StartTimeout,
+            cancellationToken);
+
     /// <inheritdoc />
     public Task<bool> IsDialogRunningAsync(CancellationToken cancellationToken)
         => this.IsContainerRunningAsync(DialogContainerName, cancellationToken);
```

Apply to `Tenants/TenantEndpoints.cs` (the engine settings, now including the recovery, are copied by `VoiceHandlerConfig.WithEngine`; the class gets two lines shorter):

```diff
--- a/src/Cortex.Contained.Bridge/Tenants/TenantEndpoints.cs
+++ b/src/Cortex.Contained.Bridge/Tenants/TenantEndpoints.cs
@@ -1425,9 +1425,7 @@ public static class TenantEndpoints
                 LanguageDetector = languageDetector,
                 LanguageStore = languageStore,
                 LanguageSwitchThresholds = languageSwitchThresholds ?? Cortex.Contained.Speech.Tts.LanguageSwitchThresholds.Default,
-                VoiceEngine = globalOptions.VoiceEngine,
-                DialogUri = globalOptions.DialogUri,
-            };
+            }.WithEngine(globalOptions);
         }
 
         return configs;
```

Apply to `Program.cs` (one line in place; `DialogSidecarLifecycle` is registered by `AddDialogSidecar` and depends only on the compose runner and the probe, so there is no cycle):

```diff
--- a/src/Cortex.Contained.Bridge/Program.cs
+++ b/src/Cortex.Contained.Bridge/Program.cs
@@ -627,7 +627,7 @@ if (discordConfig is { Enabled: true })
         var discordOptions = Cortex.Contained.Bridge.Channels.DiscordChannelOptionsReader.Read(
             discordConfig.Settings, builder.Configuration, botToken);
 
-        builder.Services.AddSingleton(discordOptions);
+        builder.Services.AddSingleton(sp => discordOptions with { DialogRecovery = sp.GetRequiredService<Cortex.Contained.Bridge.Speech.DialogSidecarLifecycle>() });
         builder.Services.AddSingleton<DiscordChannel>(sp =>
         {
             var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger<DiscordChannel>();
```

- [ ] **Step 4: Ratchet, build, run the Bridge tests**

```powershell
dotnet run --project tools\Cortex.CodeQuality -- ratchet --root .
dotnet test tests\Cortex.Contained.Bridge.Tests
```

Expected: the ratchet lowers `class-lines:…TenantEndpoints` 1180 → 1178; **2202 passed**.

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Bridge tests/Cortex.Contained.Bridge.Tests quality/baseline.json
git commit -m "feat(voice): cortex-dialog recovery for voice sessions; compose up on start so a pulled image is used" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 17: Agent — end an open voice reply when the turn throws

**Files:**
- Modify: `src/Cortex.Contained.Agent.Host/Agent/TurnResponseDelivery.cs`, `Agent/AgentRuntime.cs`
- Test: `tests/Cortex.Contained.Agent.Host.Tests/Agent/TurnResponseDeliveryTests.cs`

- [ ] **Step 1: Write the failing tests**

Apply to `TurnResponseDeliveryTests.cs`:

```diff
--- a/tests/Cortex.Contained.Agent.Host.Tests/Agent/TurnResponseDeliveryTests.cs
+++ b/tests/Cortex.Contained.Agent.Host.Tests/Agent/TurnResponseDeliveryTests.cs
@@ -260,6 +260,41 @@ public sealed class TurnResponseDeliveryTests : IAsyncDisposable, IAsyncLifetime
     private static TurnResponseDelivery Durable(OutboxHarness h, bool proactive = false, bool isVoice = false) =>
         new(Substitute.For<IAgentHubClient>(), h.Store, h.Outbox, new TurnDeliveryTarget("reply-conv", "chan-1", "corr-1", proactive, isVoice), NullLogger.Instance);
 
+    private static TurnResponseDelivery Voice(OutboxHarness h, IAgentHubClient client, CancellationToken generation = default) =>
+        new(client, h.Store, h.Outbox, new TurnDeliveryTarget("reply-conv", "chan-1", "corr-1", UseProactiveDelivery: false, IsVoice: true), NullLogger.Instance)
+        {
+            GenerationToken = generation,
+        };
+
+    [Fact]
+    public async Task Dispose_AVoiceReplyLeftOpenByAFailedTurn_IsEndedWithAnEmptyCompletion()
+    {
+        await using var h = new OutboxHarness();
+        var client = Substitute.For<IAgentHubClient>();
+        var delivery = Voice(h, client);
+        await delivery.DeliverPreToolTextAsync("Logging that set.", CancellationToken.None);
+
+        await delivery.DisposeAsync();
+        await delivery.DisposeAsync();
+
+        await client.Received(1).OnResponseComplete(Arg.Is<ResponseCompleteMessage>(m => m.FullText == string.Empty && !m.IsThinking));
+    }
+
+    [Fact]
+    public async Task Dispose_AnAbortedVoiceTurn_SendsNoCompletion()
+    {
+        await using var h = new OutboxHarness();
+        var client = Substitute.For<IAgentHubClient>();
+        using var generation = new CancellationTokenSource();
+        var delivery = Voice(h, client, generation.Token);
+        await delivery.DeliverPreToolTextAsync("Checking.", CancellationToken.None);
+        await generation.CancelAsync();
+
+        await delivery.DisposeAsync();
+
+        await client.DidNotReceive().OnResponseComplete(Arg.Any<ResponseCompleteMessage>());
+    }
+
     [Fact]
     public async Task DeliverFinalResponse_Durable_OneReplyPerCorrelation()
     {
```

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet test tests\Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~TurnResponseDeliveryTests"`
Expected: build errors (`GenerationToken`, `DisposeAsync` not found).

- [ ] **Step 3: Implement**

Apply to `TurnResponseDelivery.cs`:

```diff
--- a/src/Cortex.Contained.Agent.Host/Agent/TurnResponseDelivery.cs
+++ b/src/Cortex.Contained.Agent.Host/Agent/TurnResponseDelivery.cs
@@ -25,7 +25,7 @@ namespace Cortex.Contained.Agent.Host.Agent;
 /// accept none, so there would be nothing to honour. The persistence methods take one because
 /// their <see cref="MessageStore"/> writes do observe it.
 /// </remarks>
-internal sealed partial class TurnResponseDelivery
+internal sealed partial class TurnResponseDelivery : IAsyncDisposable
 {
     private readonly IAgentHubClient client;
     private readonly IMessageStore messageStore;
@@ -67,6 +67,9 @@ internal sealed partial class TurnResponseDelivery
     {
     }
 
+    /// <summary>The turn's generation token: an aborted turn (barge-in, /stop) leaves its voice reply alone.</summary>
+    public CancellationToken GenerationToken { get; init; }
+
     /// <summary>Outcome of the last pre-tool segment send, if any.</summary>
     public OutboxResult? LastSegment { get; private set; }
 
@@ -185,6 +188,19 @@ internal sealed partial class TurnResponseDelivery
 #pragma warning restore CA1031
     }
 
+    /// <summary>
+    /// The turn is over. A voice reply still open here ended without settling (an exception escaped the turn):
+    /// it is ended like an empty last round, so the voice channel is not left waiting for a completion. An aborted
+    /// turn is not: the Bridge already ended it, and a late completion could end the owner's next turn.
+    /// </summary>
+    public async ValueTask DisposeAsync()
+    {
+        if (!this.GenerationToken.IsCancellationRequested)
+        {
+            await this.EndOpenVoiceReplyAsync().ConfigureAwait(false);
+        }
+    }
+
     public async Task NotifyToolStartedAsync(string toolName, string input)
     {
         await this.client.OnToolExecution(new ToolExecutionMessage
```

Apply to `AgentRuntime.cs` (same line count; `GenerateResponseAsync` keeps its allowance):

```diff
--- a/src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs
+++ b/src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs
@@ -1053,11 +1053,11 @@ public sealed partial class AgentRuntime : IAgentRuntime, IBootstrapContextStore
         var reply = obligation ?? new ReplyObligation(directed: false, enforced: false);
         var turnEnd = ReplyTurnEnd.Completed;
 
-        var delivery = new TurnResponseDelivery(
+        await using var delivery = new TurnResponseDelivery(
             client, this.messageStore, this.outbox,
             new TurnDeliveryTarget(replyConversationId, channelId, correlationId, useProactiveDelivery, isVoice, followupSourceId is null ? Outbound.OutboundKind.Reply : Outbound.OutboundKind.Followup, followupSourceId,
                 BufferStream: followupSourceId is not null && !isVoice && this.notificationsGoverned?.Invoke() == true),
-            this.logger);
+            this.logger) { GenerationToken = cancellationToken };
 
         // Per-turn latency profiling (queue-wait, TTFT, LLM, tools, e2e).
         var latency = new TurnLatencyTracker(TimeProvider.System);
```

- [ ] **Step 4: Run the agent tests**

Run: `dotnet test tests\Cortex.Contained.Agent.Host.Tests`
Expected: **5255 passed** (one timing-sensitive test failed once in the prototype and passed on re-run; re-run before investigating a single failure).

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Agent.Host/Agent/TurnResponseDelivery.cs src/Cortex.Contained.Agent.Host/Agent/AgentRuntime.cs tests/Cortex.Contained.Agent.Host.Tests/Agent/TurnResponseDeliveryTests.cs
git commit -m "fix(agent): a voice turn that throws still ends its open voice reply" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 18: pin the P2 sidecar image

**Files:**
- Modify: `docker-compose.yml` (service `dialog`, `image:` line)

- [ ] **Step 1: Resolve the release digest and pin it**

```powershell
docker pull "ghcr.io/yury-opolev/cortex-dialog:0.1.$N"
$image = docker inspect --format '{{index .RepoDigests 0}}' "ghcr.io/yury-opolev/cortex-dialog:0.1.$N"
(Get-Content docker-compose.yml -Raw) -replace 'ghcr\.io/yury-opolev/cortex-dialog@sha256:[0-9a-f]{64}', $image | Set-Content -NoNewline docker-compose.yml
git --no-pager diff docker-compose.yml
```

Expected: exactly the `image:` line of `dialog` changes to the new `@sha256:` digest.

- [ ] **Step 2: Run the deployment tests and confirm the pull is in place**

```powershell
python -m pytest -q tests\deployment
Select-String -Path scripts\Self-Update.ps1 -Pattern "--profile voice pull dialog"
```

Expected: `10 passed`; the pull line is found (`test_self_update_pulls_the_pinned_dialog_image_before_restarting_the_bridge` also checks it comes before the MSIX install). `Build-All.ps1` builds no sidecar images (they are pinned, as the speech sidecars), so it needs no change; the Bridge's start runs `compose up -d dialog`, which recreates the container on the pulled image (Task 16).

- [ ] **Step 3: Commit**

```powershell
git add docker-compose.yml
git commit -m "chore(dialog): pin cortex-dialog 0.1.$N (P2)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 19: documentation

**Files:**
- Modify: `docs/voice-dialog-engine.md`, `docs/self-update.md`, `CLAUDE.md`

- [ ] **Step 1: Update `docs/voice-dialog-engine.md`**

Replace the first paragraph's last sentence "This is phase P0: the engine works end to end behind a switch; P2 completes it (below)." with "P0 built the engine behind a switch; P2 made it complete (speaker verification, the enrollment wizard and recorder, proactive speech, backchannel-aware interruptions, cues, clause-first replies, sidecar recovery)."

Replace the section `## How a turn flows` (through the paragraph ending "…so the VAD and Smart Turn see the silence in real time.") with:

````markdown
## How a turn flows

```
Discord ─ Opus/DAVE ─ Bridge (DiscordVoiceHandler + PipecatVoiceEngine)
   owner's 48 kHz stereo → 16 kHz mono 20 ms frames, silence filled in real time (MicrophonePump);
   the last 30 s are kept by stream position (TurnAudioBuffer)
        │ WS /v1/session (binary PCM + JSON)
        ▼
cortex-dialog: Silero VAD → segmented STT (cortex-stt) → transcript collector (counts input audio)
        → barge-in monitor → Smart Turn v3 → user_turn {…, speechStartMs, speechEndMs}
        ──► Bridge (DialogUserTurns): the turn's audio (+300 ms each side) →
              enrollment wizard running? capture only, cancel the turn
              else /voice-record tap, sticky language, speaker verification (fail-open, 1.5 s)
              → rejected: cancel {turnId}; passed: dispatch → agent (discord-voice-<tenant>)
   agent stream: AcceptTextChunk → agent_text, pre-tool segment → agent_tool_started, final → agent_done
        → TTS (uni-voices; first chunk at a clause mark ≥ 30 chars, then sentences, en/ru by script)
        → PlaybackGate (≤ 0.2 s ahead of real time) → 48 kHz PCM ─► Bridge → Opus
   a tool round silent for 1.5 s → one cached cue ("One moment." / "Секунду.")
   speech over the reply → reply paused; ≥ 2 words or ≥ 0.7 s → interrupted {playedText}
        → Bridge aborts the generation (or, in a tool round, discards it to its completion)
        and records what was heard (OnTurnInterrupted, "…"); otherwise the reply resumes and the
        backchannel is not a turn
   proactive speech (greeting, reminders, ring drain, error notices, wizard prompts) → speak
        → played when no user turn is open, no agent turn active and nothing plays
```

Discord sends nothing while the user is silent; the Bridge keeps sending silence frames so the
VAD and Smart Turn see the silence in real time, and both sides number the audio the same way.
````

In the protocol table, replace the rows for `user_turn`, `turn_finished`, `interrupted` and `speak / cancel` with:

```markdown
| dialog → Bridge | `user_turn {turnId, text, language, preemptive, audioMs, eosToTurnMs, sttMs, vadStopMs, smartTurnMs, pTurn, speechStartMs, speechEndMs}` | wizard / recorder / speaker gate, then dispatched |
| dialog → Bridge | `turn_finished {turnId, cue, falseInterrupts}` | the reply was fully played (or had nothing to play): the Bridge ends the turn, whichever of `agent_done` and the end of playback came first |
| dialog → Bridge | `interrupted {turnId, playedText, cue, falseInterrupts}` | abort (or discard) + history truncation |
| Bridge → dialog | `speak {id, text, language}` / `cancel {turnId}` | proactive speech / a turn not dispatched (rejected speaker, wizard capture) |
```

Replace the paragraph starting "Messages for any turn but the active one are dropped." with:

```markdown
Messages for any turn but the active one are dropped on both sides. The sidecar ends a turn once
the agent is done and no response is still being synthesized or played. When cortex-dialog is
unreachable (at join or mid-session) the Bridge says "I can't hear you right now, give me a moment"
(Russian when the channel's language is Russian) through its own TTS, restarts the sidecar
(`docker compose restart dialog`), and reconnects after 1, 2, 4, 8, 16, 30, 30, 30 s, restarting it
once more on the fourth attempt; then it gives up until the owner joins again. A turn lost with the
socket is aborted. A generation interrupted during a tool round is discarded until its completion
(the agent always completes such a reply; 60 s bound if the completion is lost). When the owner
joins, the warm-up also starts cortex-dialog if it is not running.
```

In `## Configuration of the sidecar`, replace "(voices, VAD, silence cap 3 s, turn hold, STT budget 10 s)" with "(voices, VAD, silence cap 2.5 s, turn hold, STT budget 10 s, barge-in window 1.5 s / 2 words / 0.7 s, playback lead 0.2 s, cue after 1.5 s, clause 30 chars)", and append: "The Bridge runs `compose up -d dialog` on every start, so a pulled image replaces the running container." Replace "An incomplete verdict waits for the 3 s silence cap." with "An incomplete verdict waits for the 2.5 s silence cap."

Replace the `## Telemetry` bullets with:

```markdown
- Bridge, one content-free line per turn: `[voice-turn] turn=… engine=pipecat eosToTurnMs=…
  vadStopMs=… smartTurnMs=… pTurn=… sttMs=… dispatchMs=… agentFirstTextMs=… firstAudioMs=…
  toolRound=… cue=… interrupted=… falseInterrupt=… outcome=dispatched|rejected|enrollment|empty` —
  every `…Ms` from the end of speech (-1 = did not happen) except `smartTurnMs` (Smart Turn's
  inference time); `falseInterrupt` counts backchannels the reply resumed after.
- Sidecar: `[dialog-turn] turn=… audioMs=… sttMs=… eosToTurnMs=… firstAudioMs=… interrupted=…
  playedChars=… cue=… falseInterrupts=…` (`docker logs cortex-dialog`).
- `python scripts/voice-turn-report.py --from <date> [--to <date>]` prints the legacy metrics and a
  `pipecat` section: stage medians/p90, tool-turn first audio and cue share, interrupted share,
  false interruptions per 50 turns (target ≤ 1), rejected turns.
```

In `## Offline harness and the P0 gate`, rename the heading to `## Offline harness and gates`, add `--barge-in --tts-url http://uni-voices:8000` to the harness command, and append:

```markdown
With `--barge-in` the harness also plays seven synthesized backchannels and three corpus
utterances per language over a long reply; the P2 gate additionally needs no false interruption
(a backchannel that interrupted the reply or became a turn) and no missed interruption. Results:
`docs/superpowers/results/2026-12-21-voice-p0-offline-gate.md` (P0) and
`docs/superpowers/results/2026-12-21-voice-p2-offline-gate.md` (P2).
```

Delete the section `## Not yet in P0 (P2)` and add instead:

```markdown
## Not yet (P3, P4)

Gated preemption (`turn_confirmed` / `turn_resumed`, held agent turns) is P3; removing the legacy
turn logic and the engine switch after two stable weeks is P4.
```

- [ ] **Step 2: Update `docs/self-update.md` and `CLAUDE.md`**

In `docs/self-update.md`, in the paragraph starting "The dialog sidecar (`cortex-dialog`…", replace "so the Bridge can start it within its 60 s compose window." with "so the Bridge can start it within its 60 s compose window; the restarted Bridge runs `compose up -d dialog`, which recreates the container on the new image."

In `CLAUDE.md`, replace the Voice dialog engine reference line with:

```markdown
- [Voice dialog engine](docs/voice-dialog-engine.md) — the Pipecat `cortex-dialog` sidecar behind `Discord:Voice:Engine=pipecat`: protocol, speaker gate/wizard/recorder on Pipecat turns, backchannel-aware interruptions, proactive `speak`, cues, sidecar recovery, `[voice-turn]` telemetry, offline harness and gates
```

- [ ] **Step 3: Commit**

```powershell
git add docs/voice-dialog-engine.md docs/self-update.md CLAUDE.md
git commit -m "docs(voice): the P2 dialog engine" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 20 (operational): full test run, offline gate on all clips, barge-in scenarios, results

No deploy or install (that happens at the end of the project).

- [ ] **Step 1: Full test run**

```powershell
dotnet test cortex-contained.sln
python -m pytest -q tests\voice_report tests\deployment
.\scripts\Test-CodeQuality.ps1
```

Expected: everything passes (the live-LLM eval projects need credentials; run `dotnet test` per test project if they are not configured, as `Self-Update.ps1` does).

- [ ] **Step 2: Run the new sidecar next to the voice sidecars**

```powershell
$image = (Select-String -Path docker-compose.yml -Pattern 'ghcr\.io/yury-opolev/cortex-dialog@sha256:[0-9a-f]{64}').Matches[0].Value
docker compose -f "$env:LOCALAPPDATA\Cortex\docker-compose.yml" --profile voice --profile tts up -d stt uni-voices
docker run -d --rm --name cortex-dialog-p2 --network cortex-contained_cortex-internal --network-alias dialog-p2 `
  -e DIALOG_STT_URL=http://stt:8000 -e DIALOG_TTS_URL=http://uni-voices:8000 $image
Start-Sleep 15
docker logs cortex-dialog-p2 2>&1 | Select-String "Application startup complete"
```

(`$image` is the digest pinned in Task 18.) Expected: the line is found.

- [ ] **Step 3: Offline gate with barge-in scenarios (two runs)**

```powershell
New-Item -ItemType Directory -Force artifacts\voice | Out-Null
foreach ($run in 1, 2) {
  docker run --rm --network cortex-contained_cortex-internal -v "$env:LOCALAPPDATA\Cortex:/data:ro" -v "${PWD}\artifacts\voice:/out" $image `
    python -m harness --url ws://dialog-p2:8000/v1/session `
    --manifest /data/stt-eval-corpus/manifest.json --voice-samples /data/voice-samples `
    --legacy-report /out/legacy.json --barge-in --tts-url http://uni-voices:8000 --out "/out/dialog-harness-p2-$run.json"
}
```

(`artifacts\voice\legacy.json` is the P0 baseline; rebuild it with `python scripts/voice-turn-report.py --from 2026-12-08 --to 2026-12-20 --json | Out-File -Encoding utf8 artifacts\voice\legacy.json` if it is missing.) Expected for each run: `"gatePassed": true`; `lostTurns` and `falseTurns` empty; end of speech → `user_turn` median ≤ the P0 numbers (957 / 1012 ms) and the voice-sample p90 expected below P0's 3183 ms (the 2.5 s cap); `bargeIn.falseInterruptions` and `bargeIn.missedInterruptions` empty, `bargeIn.resumes` > 0.

If a speech clip is lost or split, re-run that run with `-e DIALOG_SILENCE_CAP_SECS=3.0` on the sidecar: if that fixes it, set the default back to 3.0 in `cortex_dialog/config.py` (and the README/docs), release and re-pin (Tasks 9 and 18). If a backchannel interrupted, check the scenario line on stderr (`interrupted=True`, `userTurns`) and `docker logs cortex-dialog-p2` (`[dialog] backchannel…` / `[dialog-turn] … falseInterrupts=`); a synthesized backchannel transcribed as two words ("Uh huh.") is the known failure — report it rather than lowering the rule.

- [ ] **Step 4: Record and commit the results**

```powershell
docker stop cortex-dialog-p2
Copy-Item artifacts\voice\dialog-harness-p2-2.json docs\superpowers\results\2026-12-21-voice-p2-offline-gate.json
```

Write `docs/superpowers/results/2026-12-21-voice-p2-offline-gate.md` in the style of the P0 results: sidecar image and digest; per group (en, ru, non-speech, voice samples, all) EOS → `user_turn` and EOS → first audio median/p90 for both runs; lost/false turns; the barge-in table (scenario, handled, resumes); the false-interruption rate; the clause-first end-to-end numbers (from Task 8); anything still open. Counts and timings only. Then:

```powershell
git add docs/superpowers/results/2026-12-21-voice-p2-offline-gate.md docs/superpowers/results/2026-12-21-voice-p2-offline-gate.json
git commit -m "docs(voice): P2 offline gate results" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

## Self-review

- **Scope coverage (task list of P2):** (1) speaker verification on Pipecat turns + `cancel` of rejected turns — Tasks 12, 14, 15; (2) enrollment wizard and `/voice-record` on the Pipecat path, sticky language too — Tasks 13, 14 (`MaybeStartPendingEnrollmentAsync` works unchanged: the wizard speaks through `speak`, captures through `TryCaptureAsync`); (3) proactive speech through `speak`, ring/invite unchanged — Tasks 6, 13, 15; (4) backchannel pause/resume and played-text accuracy — Tasks 4, 5, 6, 8; (5) cached cue — Tasks 3, 6; (6) clause-first TTS with measured TTFA — Tasks 3, 8; (7) sidecar-down notice, restart, bounded backoff — Tasks 12, 15, 16; (8) P0 minors: latch race, lost completion, socket factory/dispose — Tasks 12, 15, 17; (9) warm-up incl. dialog, silence cap — Tasks 1, 13, 20; (10) telemetry fields + report — Tasks 1, 2, 10, 14; (11) deploy coverage (pull verified, compose up on start, docs) — Tasks 16, 18, 19; (12) operational gate with backchannel scenarios — Tasks 7, 20.
- **Types and names:** Python `CollectedTurn(text, audio_ms, eos_at, stt_ms, speech_start_ms, speech_end_ms, vad_stop_ms)` ↔ `TurnTracker.begin(collected, language, verdict)` ↔ `UserTurn(…, vad_stop_ms, smart_turn_ms, p_turn, speech_start_ms, speech_end_ms)` ↔ C# `UserTurnMessage.VadStopMs/SmartTurnMs/PTurn/SpeechStartMs/SpeechEndMs`; `TurnFinished/Interrupted(cue, false_interrupts)` ↔ `TurnFinishedMessage/InterruptedMessage(Cue, FalseInterrupts)`; `Session(tracker, outbox, gate, floor)` used by `UserTurnEmitter`, `BargeIn`, `AgentBridge`, `PlaybackTracker`; `PlaybackGate.pause/resume/paused/holds_audio/play/sample_rate`; C# `VoiceEngineHooks(CaptureEnrollment, SpeakLocally, Language, ObserveUserText)` via `VoiceEngineContext.Handler`; `IDialogRecovery.EnsureRunningAsync/RestartAsync` implemented by `DialogSidecarLifecycle`; `DialogTurnState.Begin/OnText/OnSegmentEnd/OnDone/Interrupt/Finish/EndTurn/Clear`; `UserTurnOutcome` shared by `DialogUserTurns` and `VoiceTurnTelemetry.Outcome`.
- **No placeholders:** run-time values are only the release run number `$N` and the image digest `$image` (Tasks 9, 18), obtained by the commands that use them.
