# Voice dialog engine (Pipecat, `cortex-dialog`)

Discord voice turn-taking can run in a sidecar instead of the Bridge: `cortex-dialog`
(`lib/cortex-dialog`, Pipecat 1.19, CPU only; image `ghcr.io/yury-opolev/cortex-dialog:0.1.3`, runs as non-root uid 10001,
pinned by digest in `docker-compose.yml` service `dialog`). Spec: `docs/superpowers/specs/2026-12-21-natural-voice-dialog-design.md`.
This is phase P0: the engine works end to end behind a switch; P2 completes it (below).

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
   owner's 48 kHz stereo → 16 kHz mono 20 ms frames, silence filled in real time (MicrophonePump)
        │ WS /v1/session (binary PCM + JSON)
        ▼
cortex-dialog: Silero VAD → segmented STT (cortex-stt) → transcript collector → Smart Turn v3
        → user_turn ──► Bridge: TryDispatchUtteranceAsync → agent (discord-voice-<tenant>)
   agent stream: AcceptTextChunk → agent_text, pre-tool segment → agent_tool_started, final → agent_done
        → Pipecat TTS (uni-voices, per sentence, en/ru by script) → 48 kHz PCM ─► Bridge → Opus
   user speaks over the reply → interrupted {playedText} → Bridge aborts the generation
        (unless a tool is executing: that generation runs on and its leftover text and agent_done are
        discarded) and records what was heard (OnTurnInterrupted, "…")
```

Discord sends nothing while the user is silent; the Bridge keeps sending silence frames so the
VAD and Smart Turn see the silence in real time.

## Protocol

JSON text frames, `"type"` first, camelCase; binary frames are PCM (16 kHz mono in, 48 kHz mono
out). Definitions: `cortex_dialog/protocol.py` and `Dialog/DialogMessages.cs`.

| Direction | Message | P0 |
|---|---|---|
| Bridge → dialog | `session_start {sessionId, language?}` / `session_end` | start sent on connect; the socket close ends the session |
| dialog → Bridge | `user_started_speaking` / `user_stopped_speaking` | sent, not used yet |
| dialog → Bridge | `user_turn {turnId, text, language, preemptive, audioMs, eosToTurnMs, sttMs}` | dispatched |
| Bridge → dialog | `agent_text {turnId, delta}` / `agent_done {turnId}` / `agent_tool_started {turnId}` | used |
| dialog → Bridge | `bot_started_speaking {turnId}` / `bot_stopped_speaking {turnId, playedText, interrupted}` | telemetry |
| dialog → Bridge | `turn_finished {turnId}` | the reply was fully played (or had nothing to play): the Bridge ends the turn, whichever of `agent_done` and the end of playback came first |
| dialog → Bridge | `interrupted {turnId, playedText}` | abort + history truncation |
| Bridge → dialog | `speak {id, text, language}` / `cancel {turnId}` | P2 / handled by the sidecar |
| dialog → Bridge | `turn_confirmed` / `turn_resumed` | P3 |

Messages for any turn but the active one are dropped on both sides. The sidecar ends a turn once
the agent is done and no response is still being synthesized or played (it tracks responses, not
only `bot_speaking`); a reply whose speech failed ends too. The Bridge reconnects the socket every
2 s while a voice session is live (`PipecatVoiceEngine.ReconnectDelay`), after any connection
failure (logged with the exception type only).

## Configuration of the sidecar

Compose sets `DIALOG_STT_URL=http://stt:8000` and `DIALOG_TTS_URL=http://uni-voices:8000`; the
other `DIALOG_*` variables (voices, VAD, silence cap 3 s, turn hold, STT budget 10 s) are listed in
`lib/cortex-dialog/README.md`. The image is pinned by digest (`CORTEX_DIALOG_IMAGE` overrides it
for a local build); `Self-Update.ps1` pulls it before the Bridge restarts, so the Bridge's
`compose up dialog` (60 s start timeout) never waits on a download.

Turn end: Smart Turn judges each pause when the VAD stops (0.2 s); a complete verdict ends the turn
only after a hold of 0.6 s more silence (0.9 s when its probability is below 0.9), so an owner who
resumes after a short mid-utterance pause stays in one turn (STT runs during the hold). An
incomplete verdict waits for the 3 s silence cap.

## Telemetry

- Bridge, one content-free line per turn: `[voice-turn] turn=… engine=pipecat eosToTurnMs=…
  sttMs=… dispatchMs=… agentFirstTextMs=… firstAudioMs=… toolRound=… interrupted=…` — every
  `…Ms` from the end of speech, -1 = did not happen.
- Sidecar: `[dialog-turn] turn=… audioMs=… sttMs=… eosToTurnMs=… firstAudioMs=… interrupted=…
  playedChars=…` (`docker logs cortex-dialog`).
- `python scripts/voice-turn-report.py --from <date> [--to <date>]` prints the legacy metrics, the
  legacy `endOfSpeechToTranscriptMs` (silence wait + Whisper) and a `pipecat` section.

## Offline harness and the P0 gate

1. Legacy baseline from the logs (UTF-8 file): `New-Item -ItemType Directory -Force artifacts\voice; python scripts/voice-turn-report.py --from 2026-12-08 --to 2026-12-20 --json | Out-File -Encoding utf8 artifacts\voice\legacy.json`.
2. Start the voice sidecars: `docker compose -f "$env:LOCALAPPDATA\Cortex\docker-compose.yml" --profile voice --profile tts up -d stt uni-voices dialog`.
3. Run the harness from the image (it is included) on the compose network, so it reaches the sidecar by service name:

```powershell
$image = (docker inspect cortex-dialog --format '{{.Config.Image}}')
docker run --rm --network cortex-contained_cortex-internal -v "$env:LOCALAPPDATA\Cortex:/data:ro" -v "${PWD}\artifacts\voice:/out" $image `
  python -m harness --url ws://dialog:8000/v1/session `
  --manifest /data/stt-eval-corpus/manifest.json --voice-samples /data/voice-samples `
  --legacy-report /out/legacy.json --out /out/dialog-harness.json
```

Each clip streams at real-time pace, framed like the Bridge's audio by 1 s of silence before and 6 s
after (longer than the silence cap); a fake agent answers every
`user_turn` with "Okay, got it." The report gives end of speech → `user_turn` and → first audio
(median/p90). **Gate (exit 0):** median end of speech → `user_turn` ≤ 60 % of the legacy
`endOfSpeechToTranscriptMs` median, every speech clip exactly one `user_turn`, no `user_turn`
for a non-speech clip.

## Not yet in P0 (P2)

Speaker verification of turns; proactive speech through `speak` (greeting and proactive messages
still use the Bridge's TTS pipeline on the same Opus stream, `ProactiveDmSender`); the spoken "can't hear you" notice
and sidecar restart on socket loss (P0 reconnects every 2 s); backchannel-aware interruptions and
pause/resume; clause-first TTS chunking; the voice-id enrollment wizard (needs the legacy engine).
