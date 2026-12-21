# Voice dialog engine (Pipecat, `cortex-dialog`)

Discord voice turn-taking can run in a sidecar instead of the Bridge: `cortex-dialog`
(`lib/cortex-dialog`, Pipecat 1.19, CPU only; image `ghcr.io/yury-opolev/cortex-dialog:0.1.3`, runs as non-root uid 10001,
pinned by digest in `docker-compose.yml` service `dialog`). Spec: `docs/superpowers/specs/2026-12-21-natural-voice-dialog-design.md`.
P0 built the engine behind a switch; P2 made it complete (speaker verification, the enrollment wizard and recorder, proactive speech, backchannel-aware interruptions, cues, clause-first replies, sidecar recovery).

## Selecting the engine

`Discord:Voice:Engine` = `legacy` (default) | `pipecat`, restart-required. In cortex.yml:

```yaml
channels:
  discord:
    settings:
      VoiceEngine: pipecat            # or env Discord__Voice__Engine=pipecat
      DialogUrl: ws://127.0.0.1:5400/v1/session   # optional, the default
```

Only the selected engine is built (`VoiceEngineFactory`). With `pipecat` the Bridge never resolves
the legacy streaming STT or the LiveKit turn detector (`DiscordChannelOptionsReader.LegacyVoiceServices`),
runs no RMS VAD/receive loop, and starts `cortex-dialog` at startup: `DialogSidecarRegistration`
wires the hosted start, `DialogSidecarLifecycle` runs `docker compose --profile voice up -d dialog`
and polls `/health` (`127.0.0.1:5400`). There is no per-session fallback to the legacy engine.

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
   speech over the reply → reply paused; a floor word (stop/wait/no/стоп/нет), ≥ 2 words or ≥ 0.7 s → interrupted {playedText}
        → Bridge aborts the generation (or, in a tool round, discards it to its completion)
        and records what was heard (OnTurnInterrupted, "…"); otherwise the reply resumes and the
        backchannel (an utterance of only uh-huh/yeah/угу/да да…, classified as a whole, not by word
        count) is not a turn; noise while the agent is still thinking (bot silent, tool round) holds
        the gate and interrupts only on a transcript, so it cannot lose the reply
   proactive speech (greeting, reminders, ring drain, error notices, wizard prompts) → speak
        → played when no user turn is open, no agent turn active and nothing plays
```

Discord sends nothing while the user is silent; the Bridge keeps sending silence frames so the
VAD and Smart Turn see the silence in real time, and both sides number the audio the same way.

## Protocol

JSON text frames, `"type"` first, camelCase; binary frames are PCM (16 kHz mono in, 48 kHz mono
out). Definitions: `cortex_dialog/protocol.py` and `Dialog/DialogMessages.cs`.

| Direction | Message | P0 |
|---|---|---|
| Bridge → dialog | `session_start {sessionId, language?}` / `session_end` | start sent on connect; the socket close ends the session |
| dialog → Bridge | `user_started_speaking` / `user_stopped_speaking` | sent, not used yet |
| dialog → Bridge | `user_turn {turnId, text, language, preemptive, audioMs, eosToTurnMs, sttMs, vadStopMs, smartTurnMs, pTurn, speechStartMs, speechEndMs}` | wizard / recorder / speaker gate, then dispatched |
| Bridge → dialog | `agent_text {turnId, delta}` / `agent_done {turnId}` / `agent_tool_started {turnId}` | used |
| dialog → Bridge | `bot_started_speaking {turnId}` / `bot_stopped_speaking {turnId, playedText, interrupted}` | telemetry |
| dialog → Bridge | `turn_finished {turnId, cue, falseInterrupts}` | the reply was fully played (or had nothing to play): the Bridge ends the turn, whichever of `agent_done` and the end of playback came first |
| dialog → Bridge | `interrupted {turnId, playedText, cue, falseInterrupts}` | abort (or discard) + history truncation |
| Bridge → dialog | `speak {id, text, language}` / `cancel {turnId}` | proactive speech / a turn not dispatched (rejected speaker, wizard capture) |
| dialog → Bridge | `turn_confirmed` / `turn_resumed` | P3 |

Messages for any turn but the active one are dropped on both sides. The sidecar ends a turn once
the agent is done and no response is still being synthesized or played. When cortex-dialog is
unreachable (at join or mid-session) the Bridge says "I can't hear you right now, give me a moment"
(Russian when the channel's language is Russian) through its own TTS, restarts the sidecar
(`docker compose restart dialog`), and reconnects after 1, 2, 4, 8, 16, 30, 30, 30 s, restarting it
once more on the fourth attempt; then it gives up until the owner joins again. A turn lost with the
socket is aborted. A generation interrupted during a tool round is discarded until its completion
(the agent always completes such a reply); the next user turn is held back until then, so it reaches an idle agent as its own turn and gets its own answer (a turn dispatched meanwhile would be drained into the old generation and its answer discarded). If the completion is lost, after 60 s the Bridge aborts the generation (the agent sends no completion for an aborted one), ends the discard and dispatches the turn; agent output is ignored until the turn reaches the agent, so an in-flight chunk of the old generation is not taken for it. The turn's audio is cut from the microphone buffer on arrival, before any hold. A lost connection restarts the shared sidecar only if /health does not answer, and not again within 10 s of a successful start or restart. When the owner
joins, the warm-up also starts cortex-dialog if it is not running.

## Configuration of the sidecar

Compose sets `DIALOG_STT_URL=http://stt:8000` and `DIALOG_TTS_URL=http://uni-voices:8000`; the
other `DIALOG_*` variables (voices, VAD, silence cap 2.5 s, turn hold, STT budget 10 s, barge-in window 1.5 s / 2 words / 0.7 s, playback lead 0.2 s, cue after 1.5 s, clause 30 chars) are listed in
`lib/cortex-dialog/README.md`. The image is pinned by digest (`CORTEX_DIALOG_IMAGE` overrides it
for a local build); `Self-Update.ps1` pulls it before the Bridge restarts, so the Bridge's
`compose up dialog` (60 s start timeout) never waits on a download. The Bridge runs
`compose up -d dialog` on every start, so a pulled image replaces the running container.

Turn end: Smart Turn judges each pause when the VAD stops (0.2 s); a complete verdict ends the turn
only after a hold of 0.6 s more silence (0.9 s when its probability is below 0.9), so an owner who
resumes after a short mid-utterance pause stays in one turn (STT runs during the hold). An
incomplete verdict waits for the 2.5 s silence cap.

## Telemetry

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

## Offline harness and gates

1. Legacy baseline from the logs (UTF-8 file): `New-Item -ItemType Directory -Force artifacts\voice; python scripts/voice-turn-report.py --from 2026-12-08 --to 2026-12-20 --json | Out-File -Encoding utf8 artifacts\voice\legacy.json`.
2. Start the voice sidecars: `docker compose -f "$env:LOCALAPPDATA\Cortex\docker-compose.yml" --profile voice --profile tts up -d stt uni-voices dialog`.
3. Run the harness from the image (it is included) on the compose network, so it reaches the sidecar by service name:

```powershell
$image = (docker inspect cortex-dialog --format '{{.Config.Image}}')
docker run --rm --network cortex-contained_cortex-internal -v "$env:LOCALAPPDATA\Cortex:/data:ro" -v "${PWD}\artifacts\voice:/out" $image `
  python -m harness --url ws://dialog:8000/v1/session `
  --manifest /data/stt-eval-corpus/manifest.json --voice-samples /data/voice-samples `
  --legacy-report /out/legacy.json --barge-in --tts-url http://uni-voices:8000 --out /out/dialog-harness.json
```

Each clip streams at real-time pace, framed like the Bridge's audio by 1 s of silence before and 6 s
after (longer than the silence cap); a fake agent answers every
`user_turn` with "Okay, got it." The report gives end of speech → `user_turn` and → first audio
(median/p90). **Gate (exit 0):** median end of speech → `user_turn` ≤ 60 % of the legacy
`endOfSpeechToTranscriptMs` median, every speech clip exactly one `user_turn`, no `user_turn`
for a non-speech clip.

With `--barge-in` the harness also plays seven synthesized backchannels, "Stop." / "Стоп." and three corpus
utterances per language over a long reply; the P2 gate additionally needs no false interruption
(a backchannel that interrupted the reply or became a turn) and no missed interruption. Results:
`docs/superpowers/results/2026-12-21-voice-p0-offline-gate.md` (P0) and
`docs/superpowers/results/2026-12-21-voice-p2-offline-gate.md` (P2).

## Not yet (P3, P4)

Gated preemption (`turn_confirmed` / `turn_resumed`, held agent turns) is P3; removing the legacy
turn logic and the engine switch after two stable weeks is P4.
