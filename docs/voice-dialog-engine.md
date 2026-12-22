# Voice dialog engine (Pipecat, `cortex-dialog`)

Discord voice turn-taking runs in a sidecar: `cortex-dialog`
(`lib/cortex-dialog`, Pipecat 1.19, CPU only; image `ghcr.io/yury-opolev/cortex-dialog:0.1.10`, runs as non-root uid 10001,
pinned by digest in `docker-compose.yml` service `dialog`). Spec: `docs/superpowers/specs/2026-12-21-natural-voice-dialog-design.md`.
P0 built the engine; P2 made it complete (speaker verification, the enrollment wizard and recorder, proactive speech, backchannel-aware interruptions, cues, clause-first replies, sidecar recovery); P3 adds gated preemption (the agent starts thinking before the owner's turn is decided, with no tool and no trace until it is); P4b removed the legacy in-process engine, so Pipecat is the only Discord voice engine.

## Configuration

There is no engine switch. In cortex.yml:

```yaml
channels:
  discord:
    settings:
      DialogUrl: ws://127.0.0.1:5400/v1/session   # optional, the default. Any other URL: the Bridge runs no compose for
                                                  # it (no start/stop/restart), probes <its host:port>/health, and that
                                                  # sidecar must hold the Bridge's CORTEX_DIALOG_KEY.
```

An existing `VoiceEngine: legacy` (or `Discord__Voice__Engine=legacy`) is ignored with one warning in the Bridge log
(`DiscordChannelOptionsReader`); so are the removed settings `VoiceEngine`, `SilenceTimeoutMs`, `UseStreamingStt`,
`UseTurnDetector`, `EnableBargeIn`, `BargeInOnsetGuardMs`, `BargeInClassifierMode` and `speech.stt.finalPass`. Nothing
fails to load.

### Rollback

The legacy engine is gone: rolling back means redeploying a previous version (`Self-Update.ps1` with an older
`-TargetVersion`, or the last-known-good build), which still has `VoiceEngine: legacy` and the LiveKit turn-detector
model in `%LOCALAPPDATA%\Cortex\models\turn-detector`.

The Bridge starts `cortex-dialog` at startup whenever the Discord channel is
configured (voice channels are linked per tenant at runtime): `DialogSidecarRegistration`
wires the hosted start, `DialogSidecarLifecycle` runs `docker compose --profile voice up -d dialog`
and polls `/health` (on the `DialogUrl` host and port). `DiscordVoiceHandler` runs no RMS VAD or receive loop of its own;
there is no per-session fallback engine (only the handler's own TTS pipeline speaks local notices when the sidecar cannot).

## How a turn flows

```
Discord ─ Opus/DAVE ─ Bridge (DiscordVoiceHandler + PipecatVoiceEngine)
   owner's 48 kHz stereo → 16 kHz mono 20 ms frames, silence filled in real time (MicrophonePump);
   the last 30 s are kept by stream position (TurnAudioBuffer)
        │ WS /v1/session (binary PCM + JSON)
        ▼
cortex-dialog: Silero VAD → segmented STT (cortex-stt) → transcript collector (counts input audio)
        → barge-in monitor → Smart Turn v3 → user_turn {…, speechStartMs, speechEndMs}
          (transcribed before Smart Turn decides: user_turn {preemptive: true} first, then
           turn_confirmed {turnId, text} or turn_resumed {turnId} — see Gated preemption)
        ──► Bridge (DialogUserTurns): the turn's audio (+300 ms each side) →
              enrollment wizard running? capture only, cancel the turn
              else /voice-record tap, sticky language, speaker verification (fail-open, 1.5 s)
              → rejected: cancel {turnId}; passed: dispatch → agent (discord-voice-<tenant>)
   agent stream: chunks → agent_text, pre-tool segment or tool start → agent_tool_started, final → agent_done
        → TTS (uni-voices; first chunk at a clause mark ≥ 30 chars, then sentences, en/ru by script)
        → PlaybackGate (≤ 0.2 s ahead of real time) → 48 kHz PCM ─► Bridge → Opus
   a tool round (the agent's `OnToolExecution` start, forwarded as agent_tool_started, or a pre-tool
        segment) closes the response so a lead-in is spoken; nothing audible 1.5 s later → one cached cue
        per turn ("One moment." / "Секунду.")
   speech over the reply → reply paused; a floor word (stop/wait/no/стоп/нет), ≥ 2 words or ≥ 0.7 s → interrupted {playedText}
        → Bridge aborts the generation (or, in a tool round, discards it to its completion)
        and records what was heard (OnTurnInterrupted, "…"; a reply that reached the turn but never
        started playing is reported with empty playedText, and the agent replaces it in history and in
        the stored row with "[nothing was heard: …]"; memory extraction gets the same text as history);
        otherwise the reply resumes and the
        backchannel (an utterance of only uh-huh/yeah/угу/да да…, classified as a whole, not by word
        count) is not a turn; noise while the agent is still thinking (bot silent, tool round) holds
        the gate and interrupts only on a transcript, so it cannot lose the reply
   proactive speech (greeting, reminders, ring drain, error notices, wizard prompts) → speak
        → played when no user turn is open, no agent turn active and nothing plays
```

The Bridge's own TTS still speaks what the sidecar cannot: the greeting when the sidecar is not yet
connected at join, and the notices. While it does, the engine holds its `speak` requests and the
sidecar's audio (`LocalSpeechTurns`), so two utterances are never mixed.

Discord sends nothing while the user is silent; the Bridge keeps sending silence frames so the
VAD and Smart Turn see the silence in real time, and both sides number the audio the same way.

## Protocol

### Handshake (before any audio or message)

Each WebSocket connection is mutually authenticated (`Dialog/DialogHandshake.cs`, `cortex_dialog/auth.py`)
with a per-install secret of 32 bytes: the Bridge generates it, keeps it DPAPI-encrypted and passes it to
the container as `CORTEX_DIALOG_KEY` (64 hex characters) through the `docker compose` process environment.

```
Bridge → dialog   auth_hello {nonceB}
dialog → Bridge   auth_proof {nonceS, macS = HMAC-SHA256(key, "sidecar|nonceB|nonceS")}
Bridge → dialog   auth_proof {macB = HMAC-SHA256(key, "bridge|nonceS|nonceB")}
```

Nonces (32 random bytes, fresh per connection) and MACs are hex; the MAC input uses the nonce strings as
sent; both sides compare in constant time. Only after both proofs does the Bridge send `session_start` and
audio and the sidecar build its pipeline. A wrong or missing proof, any other frame, or 3 s without an
answer closes the connection (policy violation, 1008). The Bridge logs a warning naming only the reason
(`no-key`, `timeout`, `closed`, `bad-proof`) and treats it like an unreachable sidecar (notice, restart,
backoff). Without a key the sidecar refuses every session and `/health` answers `status: unconfigured`
(not ready, so a restart recreates the container with the key).

### Messages
JSON text frames, `"type"` first, camelCase; binary frames are PCM (16 kHz mono in, 48 kHz mono
out). Definitions: `cortex_dialog/protocol.py` and `Dialog/DialogMessages.cs`.

| Direction | Message | P0 |
|---|---|---|
| Bridge → dialog | `session_start {sessionId, language?, voices?}` / `session_end` | start sent on connect with the channel's language and the configured voices; the socket close ends the session |
| dialog → Bridge | `user_started_speaking` / `user_stopped_speaking` | sent, not used yet |
| dialog → Bridge | `user_turn {turnId, text, language, preemptive, audioMs, eosToTurnMs, sttMs, vadStopMs, smartTurnMs, pTurn, speechStartMs, speechEndMs}` | wizard / recorder / speaker gate, then dispatched; `preemptive: true`: speaker gate, then held in the agent |
| Bridge → dialog | `agent_text {turnId, delta}` / `agent_done {turnId}` / `agent_tool_started {turnId}` | used |
| dialog → Bridge | `bot_started_speaking {turnId}` / `bot_stopped_speaking {turnId, playedText, interrupted}` | telemetry |
| dialog → Bridge | `turn_finished {turnId, cue, falseInterrupts, speechLost, playedText}` | the reply was fully played (or had nothing to play): the Bridge ends the turn, whichever of `agent_done` and the end of playback came first; `speechLost`: part of it could not be synthesized, `playedText` is what was heard |
| dialog → Bridge | `speech_fault {sidecar: stt\|tts, kind: timeout\|http_error\|connection\|rejected, turnId?, lost}` / `speech_ok {sidecar}` | content-free STT/TTS outcomes (see Speech faults) |
| dialog → Bridge | `interrupted {turnId, playedText, cue, falseInterrupts}` | abort (or discard) + history truncation |
| Bridge → dialog | `speak {id, text, language}` / `cancel {turnId}` | proactive speech / a turn not dispatched (rejected speaker, wizard capture) |
| dialog → Bridge | `turn_confirmed {turnId, text, eosToConfirmMs}` / `turn_resumed {turnId}` | gated preemption: release (same words) or discard + ordinary turn (other words); discard; a dispatched turn the user went on with ends like an interruption with nothing heard |

Messages for any turn but the active one are dropped on both sides. The sidecar ends a turn once
the agent is done and no response is still being synthesized or played. When cortex-dialog is
unreachable (at join or mid-session) the Bridge says "I can't hear you right now, give me a moment"
(Russian when the channel's language is Russian) through its own TTS, restarts the sidecar
(`docker compose up -d --force-recreate dialog`), and reconnects after 1, 2, 4, 8, 16, 30, 30, 30 s, restarting it
once more on the fourth attempt; then it gives up until the owner joins again. A turn lost with the
socket is aborted. A generation interrupted during a tool round is discarded until its completion
(the agent always completes a directed voice turn); the next user turn is held back until then, so it reaches an idle agent as its own turn and gets its own answer (a turn dispatched meanwhile would be drained into the old generation and its answer discarded). If the completion is lost, after 60 s the Bridge aborts the generation, ends the discard and dispatches the turn; agent output is ignored until the turn reaches the agent, so an in-flight chunk of the old generation is not taken for it. A held turn the user speaks over (the sidecar reports it interrupted) keeps its words: they are put in front of the next turn's, or dispatched alone when the discard ends and no turn followed. The turn's audio is cut from the microphone buffer on arrival, before any hold. A lost connection restarts the shared sidecar only if /health does not answer, and not again within 10 s of a successful start or restart. When the owner
joins, the warm-up also starts cortex-dialog if it is not running.

## Voices

`session_start.voices` maps each language to `"engine:voice"` exactly as the Bridge's own TTS resolves it
(`CompositeTtsEngine`: `speech.tts.languages`, the default tenant's `VoiceGender`; `IVoiceCatalog`). The sidecar uses
it for replies (language by script), `speak` (its `language`, unless the script contradicts it) and cues (cached per
voice). A language without an entry uses the sidecar's `DIALOG_TTS_VOICE_*` defaults. A changed voice setting applies
from the next connection (rejoin).

## Speech faults

The Bridge's watchdog (`SpeechSidecarFaultRecovery`, restarts a `cortex-stt` / `cortex-uni-voices` that is up but
failing) only sees the Bridge's own requests, so the sidecar reports its own: `speech_fault` per failed request and
`speech_ok` (the first success after a fault, else at most every 30 s). `DialogSpeechHealth` feeds them into the
watchdog (`timeout`, `http_error` → server fault, `connection` → transport; `rejected` — 4xx/429, STT 504 — never
counts); only for the compose-managed (default `DialogUrl`) sidecar.

- STT failed, and nothing else to answer: the sidecar plays a cached "Sorry, I missed that." / "Прости, повтори,
  пожалуйста." once the owner's turn is over.
- TTS failed for something to be heard (`lost: true`): the Bridge says "Sorry, having trouble speaking right now."
  ("Извини, сейчас не получается говорить.") through its own TTS (the baked clip when that fails too), once per turn
  (turnless: at most every 30 s). The failed text is never counted as played: at `turn_finished {speechLost}` the
  Bridge sends `OnTurnInterrupted` with what was heard, or "[nothing was heard: speech synthesis failed]", so history
  does not claim the owner heard the reply. The generation is not aborted.
- A transcript arriving after its turn already ended with no words (STT slower than the turn stop timeout during a
  barge-in hold) is dropped, not put in front of the next turn.

## Which output belongs to which turn

Every turn is dispatched with its own correlation id (`InboundMessage` property `correlationId`,
passed on by `HubMessageDispatcher`), and the agent's chunks, tool starts and completions carry it
back. Only output with the current turn's id is that turn's. Output of another generation in the
conversation (a subagent or coding-agent follow-up) is collected and sent as `speak`; output of an
interrupted turn is dropped. A voice message merged into a running turn takes over that turn's
correlation id. A started tool (`OnToolExecution`) is reported as `agent_tool_started` even without a
lead-in sentence.

A voice turn always ends:

- The agent ends a directed voice turn with a completion even when it has nothing to say (empty last
  round, LLM error). An aborted generation's completion is marked `IsAborted`: it ends only the turn
  with its correlation id.
- A message the Bridge could not send to the agent is completed by the Bridge with an empty reply.
- A dispatched turn with no completion after 120 s is finished by the engine (logged); a later answer
  is spoken as `speak`.

A tool cue playing before any reply text does not count as the reply having been heard.

## Gated preemption (P3)

Smart Turn holds a complete verdict for 0.6–0.9 s of silence and an incomplete one until the 2.5 s
cap, while the transcript is usually ready a few hundred ms after the VAD stop. As soon as the
latest segment's transcript is final and the turn is still undecided, the sidecar sends the turn
once as `user_turn {preemptive: true}` (a candidate; only while no agent turn is active, nothing is
audible, no barge-in is pending and the user is silent). The Bridge (`DialogPreemption`) checks the
speaker and sends it to the agent **held**: the `InboundMessage` carries the properties `voiceHeld`
(the turn id) and `voiceHeldAction` (`hold`, `release` or `discard`), which the dispatcher maps to
`HubInboundMessage.Held` (`HeldTurnRequest`). The agent (`HeldTurnPrefetcher`) does not queue a held
message: it starts only the turn's first LLM call, on a copy of the conversation plus the held text,
and buffers the stream. No tool runs and nothing is written (history, stores, events, reply outcome,
memory extraction) or streamed to the Bridge. It skips the hold when the conversation is busy (a turn
running or queued), due for idle compaction (also when the idle period has passed and no turn has
flagged it yet), or has no live session. The Bridge offers no candidate while the enrollment wizard runs.

- `turn_confirmed` with the same words (case, punctuation, ё/е and spacing aside) → the Bridge sends
  the turn as an ordinary message with `voiceHeldAction=release`, reusing the speaker check. The agent
  queues it; when the turn's first LLM call comes and the conversation is exactly the copy, that call
  is the buffered one, otherwise a new call is made and the buffer is dropped.
- `turn_confirmed` with other words → `discard` (the agent cancels the buffered call), then the final
  text goes as an ordinary turn.
- `turn_resumed` (the user went on) → `discard`; the next candidate or turn carries the whole turn.
  `turn_resumed` for a turn already dispatched within the merge window, before anything of its reply
  was heard, ends it like an interruption with nothing heard; the next turn starts with its words.
  For such a turn the sidecar only holds the reply when speech starts inside the window, and sends
  `turn_resumed` once words are transcribed: noise (a cough) resumes the reply and changes nothing.
  A turn that is still waiting for a discarded generation was never dispatched: resuming it aborts
  nothing.
- 5 s without a confirmation → the Bridge sends `discard` (the agent also drops an unreleased held call
  after 5 s, and a released one not taken within 30 s). A late confirmation is then dispatched as an
  ordinary turn.
- While a discarded generation is still finishing (the discard latch) or the speaker check failed, the
  candidate is not held and simply waits for its confirmation.

Switches: `DIALOG_PREEMPTION=false` (sidecar; `0`/`off` too) sends no candidates;
`DIALOG_MERGE_WINDOW_SECS` (1.5; 0 never reopens a decided turn).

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
  toolRound=… cue=… interrupted=… falseInterrupt=… outcome=dispatched|rejected|enrollment|empty|resumed
  preemptive=none|held|released|cancelled|deferred confirmMs=…` —
  every `…Ms` from the end of speech (-1 = did not happen) except `smartTurnMs` (Smart Turn's
  inference time); `falseInterrupt` counts backchannels the reply resumed after. A preemptive turn's
  `eosToTurnMs` is when it was offered and `confirmMs` when it was confirmed (the sidecar's clock);
  `released` = confirmed with the same words, the agent kept its thinking; `cancelled` = the held
  thinking was discarded; `deferred` = offered but not held.
- Sidecar: `[dialog-turn] turn=… audioMs=… sttMs=… eosToTurnMs=… firstAudioMs=… interrupted=…
  playedChars=… cue=… falseInterrupts=… preemptive=… eosToConfirmMs=…` and `[dialog-candidate] turn=…
  outcome=resumed eosToCandidateMs=…` (`docker logs cortex-dialog`).
- Agent: `[held-turn] <conversation> turn=… held: first LLM call started | hold skipped (conversation
  busy or not ready) | released | taken by its turn | dropped: <reason>`.
- `python scripts/voice-turn-report.py --from <date> [--to <date>]` summarises these lines; see
  [Measuring live conversations](#measuring-live-conversations). Its `pipecat` section has: stage medians/p90, tool-turn first audio and cue share, interrupted share,
  false interruptions per 50 turns (target ≤ 1), rejected turns, and `preemption` (offered, released,
  cancelled, deferred, released share, how much earlier a released turn reached the agent than its
  confirmation, end of speech → first audio of released vs ordinary turns).

## Measuring live conversations

Step-by-step guide with a readable report (`.\scripts\Show-VoiceReport.ps1 -Days 7`): [voice-performance.md](voice-performance.md). Details of the underlying script:

Every live Discord voice turn writes one content-free `[voice-turn]` line (timings and flags only, no
words) to the Bridge log, so real conversations can be measured after the fact:

```powershell
python scripts\voice-turn-report.py --from 2026-12-22                    # that day only (--to defaults to --from)
python scripts\voice-turn-report.py --from 2026-12-22 --to 2026-12-28    # a range (dates inclusive)
python scripts\voice-turn-report.py --from 2026-12-22 --json > artifacts\voice\live.json
```

- `--logs` defaults to `%LOCALAPPDATA%\Cortex\logs` (the `bridge-<yyyymmdd>.log` files).
- The agent side is read from `docker logs cortex-agent` (`--container`) or a file (`--agent-log`). Docker
  logs start at the last container recreation, so after a deploy only the newest turns match; the
  `pipecat` section needs Bridge logs only.
- The top-level fields (`turns`, `whisperMs`, `silenceTimeoutCommitsPct`, …) are the removed legacy
  engine's metrics; they are kept to rebuild historical baselines and are empty for current logs. Read
  the `pipecat` section.

How to read the `pipecat` section (every `…Ms` is measured from the end of speech; `n` = turns counted):

| Field | Meaning | Target / reference |
|---|---|---|
| `endOfSpeechToFirstAudioMs` | end of speech → Emma's first audio, **the headline metric** | ≤ 3.5 s median, ≤ 6 s p90 (spec); legacy baseline 9.0 s / 16.7 s |
| `endOfSpeechToUserTurnMs` | turn end decided (VAD stop + Smart Turn + hold) | ~1 s median offline |
| `sttMs` | transcript ready | CT2 STT since v0.2.377 |
| `dispatchMs` | turn handed to the agent | — |
| `agentFirstTextMs` | first reply text from the agent (LLM, and tools when a turn uses them) | the largest remaining share |
| `toolTurnEndOfSpeechToFirstAudioMs`, `toolTurnCuePct` | the same for turns with a tool round; share that played the cue | — |
| `interruptedPct`, `falseInterruptions`, `falseInterruptionsPer50Turns` | barge-ins and backchannels the reply resumed after | ≤ 1 false interruption per 50 turns |
| `rejectedTurns` | turns dropped by speaker verification | 0 for the owner |
| `preemption` | offered / released / cancelled held turns and their first-audio gain (see Gated preemption) | — |

Measure after a few days of normal use (at least ~30 turns) and compare like for like: the same
`--from`/`--to` span before and after a change. The `[voice-turn]` line of a single turn can also be
read directly with `Select-String '\[voice-turn\]' "$env:LOCALAPPDATA\Cortex\logs\bridge-<yyyymmdd>.log"`.

## Offline harness and gates

1. Legacy baseline from the logs (UTF-8 file): `New-Item -ItemType Directory -Force artifacts\voice; python scripts/voice-turn-report.py --from 2026-12-08 --to 2026-12-20 --json | Out-File -Encoding utf8 artifacts\voice\legacy.json`.
2. Start the voice sidecars: `docker compose -f "$env:LOCALAPPDATA\Cortex\docker-compose.yml" --profile voice --profile tts up -d stt uni-voices`. Leave `dialog` to the Bridge (it starts it with the key; a manual `up` without `CORTEX_DIALOG_KEY` recreates it unconfigured).
3. Run the harness from the image (it is included) on the compose network, so it reaches the sidecar by service name. It authenticates like the Bridge, with the running container's key:

```powershell
$image = (docker inspect cortex-dialog --format '{{.Config.Image}}')
$env:CORTEX_DIALOG_KEY = (docker inspect cortex-dialog --format '{{range .Config.Env}}{{println .}}{{end}}' |
  Select-String '^CORTEX_DIALOG_KEY=(.+)$').Matches.Groups[1].Value
docker run --rm -e CORTEX_DIALOG_KEY --network cortex-contained_cortex-internal -v "$env:LOCALAPPDATA\Cortex:/data:ro" -v "${PWD}\artifacts\voice:/out" $image `
  python -m harness --url ws://dialog:8000/v1/session `
  --manifest /data/stt-eval-corpus/manifest.json --voice-samples /data/voice-samples `
  --legacy-report /out/legacy.json --barge-in --tts-url http://uni-voices:8000 --think-ms 1500 --out /out/dialog-harness.json
Remove-Item Env:CORTEX_DIALOG_KEY
```

Each clip streams at real-time pace (end of speech = where an offline Silero VAD pass says the clip's voice stops), framed like the Bridge's audio by 1 s of silence before and 6 s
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

`--think-ms` makes the fake agent think that long before its first word, measured from the candidate
for a preemptive turn (the agent answers a candidate only after its `turn_confirmed`). The report adds
end of speech → candidate and → confirmation, and `preemption` (candidates, confirmed, resumed,
reopened, unresolved). The P3 gate also requires every candidate to be confirmed or resumed. Run it
once more against a sidecar with `DIALOG_PREEMPTION=false` for the reference. P3 results (not passed:
correct, but too few candidates for a latency gain):
[2026-12-21-voice-p3-offline-gate.md](superpowers/results/2026-12-21-voice-p3-offline-gate.md).

## P4b: legacy removal (done 2026-12-22)

The legacy in-process engine was removed (the two-stable-weeks wait was waived by the owner). What went:

- The engine switch (`VoiceEngineKind`, `DiscordChannelOptions.VoiceEngine`, the nullable engine in
  `DiscordVoiceHandler`); `DialogSidecarLifecycle` wants the sidecar whenever Discord is configured.
- `DiscordVoiceHandler`'s RMS VAD receive loop, turn detector, barge-in arbiter and reply stream, with the
  `streamingStt`, `turnDetector` and `daveStats` constructor parameters (it now takes `VoiceAgentCallbacks`).
- The Discord classes only it used: end of turn and hold-back, `VoiceTurnArbiter` and its decision types, the
  interrupt classifiers and `BackchannelLexicon`, `VoiceReplyStream`, `SentenceAccumulator`, with their tests and
  the turn-detection replay harness.
- `VoiceOutPipeline` shrank to local notices and the fallback: no barge-in stop/replay, epoch or progress
  accounting, end-of-response or segment-end markers; `Drained` (the engine waits on it) and the trouble notice stay
  (the notice now resets at each drain point).
- Speech: the LiveKit turn detector (`ITurnDetector`, `LiveKitTurnDetector`, prompt builder, tokenizer),
  `IStreamingSpeechToText`, `WhisperStreamingSpeechToText`, `StreamingSttCoordinator`, `SttFinalPassMode`,
  `ISpeechToText.TranscribeDetailedAsync` and the detailed transcription types.
- Bridge: the turn-detector and streaming STT registrations, the turn-detector model downloads in
  `SpeechModels.targets`, `speech.stt.finalPass`, and the Discord settings `SilenceTimeoutMs`, `UseStreamingStt`,
  `UseTurnDetector`, `EnableBargeIn`, `BargeInOnsetGuardMs`, `BargeInClassifierMode` (the local `voice` channel's own
  `SilenceTimeoutMs` stays). Existing config files with these keys still load; see Configuration.

Kept: `DiscordVoiceGate`, `RecorderTap`, `PlaybackProgress`, `PlaybackTruncation`, `VoiceAgentActions`,
`VoiceReplyCompletion`, `SentenceChunker`, `VoiceWarmup`, the enrollment wizard, `DaveEventStats`, `AudioConverter`;
`TryDispatchUtteranceAsync`, `UtteranceDispatchOutcome` and `VoiceConversationId` stay on `DiscordVoiceHandler`
(used by `DialogUserTurns`). `scripts/voice-turn-report.py` still parses the legacy log lines for historical baselines.
