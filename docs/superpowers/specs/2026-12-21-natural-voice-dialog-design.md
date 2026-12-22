# Natural voice dialog: Pipecat dialog engine for Discord voice

Status: draft for owner review (2026-12-21)

## 1. Why

Live voice conversations with Emma do not yet feel natural. Over 8–20 Dec 2026 the logs show 188 voice turns on
`discord-voice-default`.

**End of your speech → Emma's first audio: median 9.0 s, p90 16.7 s.**

| Stage | Median | Share | Cause |
|---|---|---|---|
| Deciding you've finished | 1.6 s (p90 4.0 s) | ~18% | Loudness-threshold VAD. The text-only turn model is hard-coded to `en` and often outputs 0, so 60% of turns fall back to the 1.5 s or 4 s silence timeouts. |
| Speech-to-text | 2.75 s | ~31% | Whisper large-v3-turbo on the Transformers backend runs at roughly 1× the audio length. Partial transcripts are computed but never used. 6 turns were lost to 60 s timeouts when the GPU was contended. |
| LLM and tools | 4.2 s | ~47% | 76% of voice turns call a tool first (gym tracker, timer). Nothing is spoken until the last LLM round. |
| TTS | 0.27 s | ~3% | Fine, apart from 3–16 s cold starts after the 8 h idle unload. |

Turn-taking flaws:
- Phantom turns: a loudness blip right after dispatch is transcribed into an invented 8–28-character turn, which splits Emma's reply (6 dispatched).
- Barge-in stops Emma on 150 ms of loudness, before knowing whether you are really talking.
- Proactive speech can start while you are mid-sentence.

Open-source voice frameworks have already solved most of the turn-taking part. Pipecat (BSD-2) provides:
- Silero neural VAD;
- Smart Turn v3, an audio turn model that hears intonation (about 8M parameters, ~65 ms on CPU, 23 languages);
- interruption strategies (a minimum number of words before Emma is interrupted, so backchannels like "uh-huh" don't cut her off);
- pause and resume of the bot's speech on interruption.

No framework fixes the tool round or the STT backend. Those are fixed separately here.

## 2. Goals and targets

Measured from Bridge and agent logs, the same way as the baseline above:

| Metric | Today | Target |
|---|---|---|
| End of speech → first audio | 9.0 s median / 16.7 s p90 | ≤ 3.5 s / ≤ 6 s |
| End of speech → first audio, tool turns | ~9 s | ≤ 2.5 s (spoken lead-in or cue) |
| Turns committed by silence timeout | 60% (15% wait 4 s) | ≤ 15%, none at 4 s |
| Phantom turns dispatched | 6 in 10 days | 0 |
| False barge-ins (Emma stopped, nothing was said) | not measured | ≤ 1 in 50 turns, and Emma resumes |
| Cut-off turns (you continued within 3 s) | 1 in 202 | ≤ 1% |

**Scope:**
- Discord voice only.
- The owner only: one dialog pipeline for the owner's Discord user; other speakers are ignored, as today.
- English required; Russian kept.

**Not in scope:**
- The desktop push-to-talk channel.
- Multi-party conversations.
- Replacing the Discord transport: Discord.Net with DAVE encryption stays in the Bridge.
- Changing Emma's model.
- True overlapping full duplex (Moshi-style), which isn't possible with a cloud LLM brain.

## 3. Approach

Use **Pipecat as a local dialog engine sidecar** that runs the whole speech loop. It has no connection to Discord.

```
Discord ──(Opus, DAVE)── Bridge (Discord.Net)
                           │  raw PCM in / PCM out + JSON control, local WebSocket
                           ▼
                    cortex-dialog sidecar (Python, Pipecat, CPU)
                    Silero VAD → Smart Turn v3 → STT adapter ──► cortex-stt  (existing sidecar, GPU)
                         │ interruption strategies              TTS adapter ──► cortex-uni-voices (existing, GPU)
                         ▼
                    Cortex agent adapter ──(turn / text / cancel over the same WebSocket)──► Bridge ──► Agent (Emma)
```

- The Bridge keeps everything Discord-specific:
  - joining and the DAVE transport;
  - the reconnect watchdog;
  - speaker verification (voice-id);
  - proactive ringing and invites;
  - dispatching turns to Emma, and the conversation history.
- Pipecat owns the natural-dialog logic, as it was designed to:
  - when you start and stop speaking, and when your turn is really over;
  - when Emma is interrupted, versus just hearing a backchannel;
  - pausing and resuming her speech;
  - streaming text into TTS and audio back out.
- The speech models stay in the existing sidecars (`cortex-stt`, `cortex-uni-voices`), reached through small Pipecat service adapters. That means one copy of each model on the 8 GB GPU, and the existing health checks and recovery still apply. The dialog sidecar itself is CPU-only.
- Emma's brain is unchanged: tools, memory and ambient mode stay in the agent. Pipecat's own LLM context is not used. A custom processor sends each completed user turn to the Bridge and streams Emma's text back.

**Alternatives considered:**
- (A) Port Silero VAD, Smart Turn and the interruption rules into the .NET voice handler. Rejected: we would keep maintaining our own turn-taking code, which is where today's bugs come from.
- (B2) Pipecat only emits turn and interruption events, and .NET keeps playback. Rejected: the playback reactions (pause, resume from the right word) and preemption would be split across two processes.
- (C) Replace the voice layer wholesale with Pipecat or LiveKit. Rejected: Discord needs DAVE, and LiveKit needs its own WebRTC server.

## 4. Components

### 4.0 Process layout

Three containers, two of which already exist.

| Container | Runs | Hardware | Why there |
|---|---|---|---|
| `cortex-dialog` (new) | Pipecat, **Silero VAD** and **Smart Turn v3**, in-process | CPU | VAD and the turn model are tiny (Silero ~2 MB; Smart Turn ~8M parameters, ~65 ms per check). VAD examines every 20 ms frame, so a network call per frame would be pure overhead. Pipecat ships both as built-in analyzers. |
| `cortex-stt` (existing) | Whisper (Transformers, or CTranslate2 after the gate in §4.5) | GPU | Large model. It is called over HTTP once per speech segment, so the hop costs milliseconds against hundreds of milliseconds of inference. |
| `cortex-uni-voices` (existing) | Kokoro (English) and the Russian voices | GPU | Large models. It also serves speech outside live calls (proactive messages delivered as Discord voice-message DMs), so it stays a shared service. |

**Not one combined container**, because a combined container would:
- either duplicate the GPU models in VRAM on the 8 GB laptop GPU or take them away from the other features that use them;
- turn the small CPU dialog image into a large CUDA image;
- tie a dialog restart to speech recognition;
- drop the existing per-sidecar health checks, recovery and the STT promotion gate.

The cost of the split is one loopback HTTP hop per STT segment and per TTS request; it is measured in P0.

**VRAM budget** (measured 2026-12-21 on the RTX 4070 Laptop, 8,188 MiB):

| Load | Used |
|---|---|
| Windows desktop + embeddings (qwen3-embedding 0.6b, 1.5 GB, resident) + reranker (qwen3-reranker-0.6b) + TTS (Kokoro, plus Russian Silero when used) | 5,258 MiB |
| + Whisper large-v3-turbo (Transformers FP16) loaded | +1,986 MiB → 7,244 MiB (≈ 0.9 GB free) |
| + `cortex-dialog` (Silero VAD + Smart Turn, ONNX on CPU) | +0 MiB |

The dialog engine adds no VRAM. Two changes reduce GPU pressure:
- The CTranslate2 STT backend (§4.5) uses less memory. The promotion gate measures the actual saving.
- Pipecat transcribes each finished segment once, instead of today's partial re-transcription every 250 ms (about 3 extra Whisper runs per turn).

If headroom is still under 1 GB after P1, the reranker moves to CPU. It is not on the voice path.

### 4.1 `cortex-dialog` sidecar (new)

- **Repository and runtime:**
  - New private repo `yury-opolev/cortex-dialog`, added as a submodule at `lib/cortex-dialog`.
  - Python, with an exact pinned Pipecat version (1.19.x at the time of writing).
  - Docker container `cortex-dialog` on `127.0.0.1` only, CPU-only.
  - Managed by the Bridge like the other sidecars (compose, `/health`, start on voice join).
- **One pipeline per voice session:**

  `transport in → Silero VAD → user turn strategies (Smart Turn v3) → STT adapter → Cortex agent adapter → TTS adapter → transport out`

- **Transport:**
  - A WebSocket server transport with a small custom serializer.
  - Binary frames carry 16 kHz mono s16le PCM in 20 ms frames inbound, and the TTS sample rate outbound.
  - Text frames carry JSON control messages (§5).
- **VAD:**
  - Silero, with a minimum speech start of about 200 ms, which removes phantom blips.
  - A short stop window (about 200 ms); Smart Turn then decides whether the turn is really over.
- **Turn detection:**
  - Smart Turn v3 (`LocalSmartTurnAnalyzerV3`) on CPU.
  - A silence cap of about 3 s as a last resort, replacing today's 4 s.
- **Interruptions:**
  - While Emma speaks, your speech must reach a minimum of 2 words (`MinWordsInterruptionStrategy`) before she is cut off. Shorter speech ("yeah", "mm-hmm") is treated as a backchannel.
  - When VAD fires, Emma's audio is paused first, not stopped. She resumes if it turns out not to be an interruption.
  - When Emma is silent, any speech starts a turn immediately.
- **STT adapter:**
  - A segmented STT service. Each VAD speech segment is posted to `cortex-stt` `/v1/transcribe` as soon as the segment ends, so transcription overlaps the turn-detection wait.
  - Language is `auto`; a prompt carries the previous segment of the same turn.
- **TTS adapter:**
  - Calls `cortex-uni-voices` `/v1/synthesize/stream` and forwards audio chunks as they arrive.
  - Text is split on clause boundaries for the first chunk, so speech starts before the whole first sentence is ready.
  - Language routing (en/ru) is passed through.
- **Cortex agent adapter:** a processor that:
  - turns the finished user transcription into a `user_turn` control message;
  - feeds the returned `agent_text` deltas into TTS;
  - sends a `cancel` when the turn is interrupted;
  - reports the text Emma actually spoke (§4.4).
- **Logs:** content-free, one structured line per turn with stage timings (§7).

### 4.2 Bridge: `PipecatVoiceEngine` (new, in `Channels.Discord`)

- **Per owner voice session:**
  - Opens the WebSocket to `cortex-dialog`.
  - Streams the owner's PCM (48 kHz stereo → 16 kHz mono, which already exists).
  - Plays received PCM through the existing Opus send path.
- **Turn handling:** on `user_turn` it:
  - runs speaker verification on that turn's buffered audio, fail-open, as today;
  - dispatches the turn to the agent on `discord-voice-default`;
  - relays the agent's streamed text (`AcceptTextChunk`) back as `agent_text`;
  - relays tool-round notices (`OnToolExecution`) as `agent_tool_started`.
- **On `interrupted`:** calls the existing `AbortGeneration` path, then `OnTurnInterrupted` with the played text. That keeps today's history truncation.
- **Proactive speech:** sent as `speak`. Pipecat queues it while you are talking and plays it when you are silent, which fixes speaking over you.
- **Selection (exclusive):**
  - `Discord:Voice:Engine` = `pipecat` | `legacy` (default `legacy` until the spike gate passes; restart-required, like other channel settings).
  - Only the selected engine is constructed. With `pipecat`, the Bridge loads none of the legacy pieces: no RMS VAD, no LiveKit turn-detector ONNX model, no background partial STT.
  - There is no automatic per-session fallback. If `cortex-dialog` is unhealthy at join or the socket drops, Emma plays a short pre-synthesized notice ("I can't hear you right now, give me a moment"). The Bridge then restarts the sidecar and reconnects the session.
  - The legacy `DiscordVoiceHandler` turn logic is removed after two stable weeks on `pipecat`, the same as the ambient-mode switches.
  - 2026-12-22: `pipecat` is now the default (`legacy` stays as rollback); the removal list is "P4b" in `docs/voice-dialog-engine.md`.

### 4.3 Agent: speak before tools and gated preemption

- **Speak before tools (model-led):**
  - Add a rule to `SystemPromptDefaults.VoiceMode`: before calling a tool in a voice conversation, first say one short natural phrase about what you are doing ("Logging that set", "Starting your rest timer"); never a filler like "Sure!".
  - The existing pre-tool text delivery (`DeliverPreToolTextAsync`) already sends that text. The Bridge relays it immediately; the clause rule in §4.1 means it is spoken without waiting.
- **Harness cue (fallback):**
  - If a tool round starts and nothing has been spoken in the turn for about 1.5 s, the agent adapter plays a short cue.
  - The cues are a few rotated phrases per language ("One moment", "Секунду"), synthesized once and cached.
  - At most one cue per turn.
- **Gated preemption:**
  1. When VAD reports you stopped speaking and the transcript is ready, Pipecat sends `user_turn` with `preemptive: true` before Smart Turn confirms.
  2. The agent starts the turn in **held** mode. Text streams normally, but the Bridge buffers it instead of sending it to TTS. The first tool call waits on a per-turn confirmation, with a 5 s timeout that resolves as cancel.
  3. On `turn_confirmed`:
     - same text (normalized) → release the buffered text and the waiting tool call;
     - different text → `AbortGeneration`, then dispatch the final text as a new turn.

     A cancelled preemptive turn leaves no user message or reply in history. This reuses the hold-back cancel semantics that exist today.
  4. On `turn_resumed` (you kept talking) → cancel, then wait for the next `user_turn`.
  - No tool ever runs on an unconfirmed turn.

### 4.4 Interruptions and history

- Pipecat knows which TTS text was actually played up to the moment of interruption (word or chunk boundaries).
- The agent adapter sends `interrupted {turnId, playedText}`. The Bridge forwards it to `OnTurnInterrupted`, so Emma's history holds only what you heard, as today.
- A false interruption (VAD fired, but fewer than 2 words followed within about 1.5 s) resumes playback where it paused. Nothing is sent to the agent.

### 4.5 Faster STT (independent of Pipecat)

- `cortex-stt` already has an opt-in CTranslate2 (faster-whisper) backend for the same pinned checkpoint, with a promotion gate:
  - ≥ 20 en and ≥ 20 ru clips with references, plus ≥ 10 non-speech clips;
  - no quality regression;
  - ≥ 15% lower latency or peak memory.
- Build the evaluation corpus from the opt-in voice-sample capture (`CaptureVoiceSamples`), run the gate, and switch `WHISPER_BACKEND=ctranslate2` if it passes.
- If it fails on latency, evaluate Parakeet TDT v3 (multilingual) as a second candidate through the same gate. Russian quality must be shown, not assumed.
- Status 2026-12-22: the CTranslate2 candidate failed the gate (Russian accuracy and non-speech hallucination regressions, `docs/stt-backend-evaluation.md`); Transformers stays, and no second candidate has been evaluated.

### 4.6 Warm-up

When the owner joins a voice channel, the Bridge sends one tiny warm-up request each to `cortex-stt` and `cortex-uni-voices`, and starts `cortex-dialog`. This removes the 3–16 s cold starts after the 8 h idle unload.

## 5. Control protocol (Bridge ↔ cortex-dialog, JSON text frames)

| Direction | Message | Purpose |
|---|---|---|
| Bridge → dialog | `session_start {sessionId, language?}` / `session_end` | Pipeline lifecycle |
| dialog → Bridge | `user_started_speaking` / `user_stopped_speaking` | Telemetry, proactive gating |
| dialog → Bridge | `user_turn {turnId, text, language, preemptive, audioMs}` | A turn to dispatch |
| dialog → Bridge | `turn_confirmed {turnId, text}` / `turn_resumed {turnId}` | Gated preemption |
| Bridge → dialog | `agent_text {turnId, delta}` / `agent_done {turnId}` | Emma's streamed reply |
| Bridge → dialog | `agent_tool_started {turnId}` | Cue fallback timing |
| dialog → Bridge | `bot_started_speaking` / `bot_stopped_speaking {turnId, playedText, interrupted}` | Playback state, history truncation |
| dialog → Bridge | `interrupted {turnId, playedText}` | Cancel the generation, then `OnTurnInterrupted` |
| Bridge → dialog | `speak {id, text, language}` | Proactive speech, queued while you talk |
| Bridge → dialog | `cancel {turnId}` | Bridge-side abort (e.g. transport loss) |

Binary frames carry PCM in both directions. Every message carries `turnId` when relevant, and late messages for a stale turn are dropped.

## 6. Error handling

- **cortex-dialog down at join, or the socket drops mid-session:** the spoken "can't hear you" notice, a warning log, a sidecar restart and an automatic reconnect. There is no fallback to the legacy engine; it isn't loaded.
- **STT or TTS sidecar errors or timeouts:**
  - STT gets a 10 s budget per segment; a failure means one "Sorry, I missed that" cue, not a silent loss.
  - TTS keeps today's fallback notice.
- **Agent errors:** today's reply-rule outcomes. The adapter plays the error notice text if one is delivered.
- **Preemption confirmation timeout:** cancel, then a normal dispatch on the final turn.
- **Clocks and ordering:** stale `turnId` messages are ignored; one active turn per session.

## 7. Telemetry and measurement

- **One content-free line per turn:**

  `[voice-turn] turn=… vadStopMs=… smartTurnMs=… pTurn=… sttMs=… dispatchMs=… agentFirstTextMs=… firstAudioMs=… toolRound=… cue=… preemptive=held|released|cancelled interrupted=… falseInterrupt=…`

  Every `…Ms` value is measured from the end of your speech, so the end of speech → first audio time is read directly.
- **Analysis script:** the baseline analysis is turned into `scripts/voice-turn-report.py`, which outputs the §2 metrics from the logs for any date range.
- **Offline harness:** recorded owner clips (voice-sample capture) are streamed through both engines at real-time pace. It reports end of speech → transcript-ready and turn decisions per clip.

## 8. Phases

| Phase | Content | Gate |
|---|---|---|
| **P0 Spike** (time-boxed, ~3 days) | Minimal `cortex-dialog` (Silero + Smart Turn + STT/TTS adapters + agent adapter without preemption), Bridge engine behind `Discord:Voice:Engine=pipecat`, offline harness, the `[voice-turn]` line | On the same clips and a short live session, end of speech → first audio ≥ 40% better than legacy, no lost turns. Otherwise stop and report. |
| **P1** (parallel with P0) | Speak-before-tools rule + harness cue; STT CTranslate2 evaluation and switch; warm-up on join | Tool-turn first audio ≤ 2.5 s; STT gate passed or a documented failure |
| **P2 Production engine** | Full control protocol, voice-id, proactive `speak`, interruption history, fallback, sidecar lifecycle in the Bridge and Self-Update, docs | Full test suites, one week live: §2 targets except the preemption share |
| **P3 Gated preemption** | Held mode in the agent and Bridge, `turn_confirmed` / `turn_resumed` | No tool ever runs on an unconfirmed turn (tests); median improves further |
| **P4 Cleanup** | After two stable weeks: remove the legacy turn logic and the engine switch | — |

Status 2026-12-22:
- P1: the STT gate failed and is documented (§4.5).
- P3: built; the offline gate is only partly met — no lost, false or unresolved turns, but too few candidates and no median latency gain (`docs/superpowers/results/2026-12-21-voice-p3-offline-gate.md`).
- P4: `pipecat` is the default; removing the legacy engine (P4b, `docs/voice-dialog-engine.md`) is pending.

## 9. Testing

- **Python sidecar (pytest):**
  - serializer and protocol;
  - the agent adapter state machine (turn → text → done, interrupt, cancel, stale `turnId`);
  - cue timing;
  - preemption hold, release and cancel;
  - a fake STT/TTS end-to-end run on recorded clips.
- **Bridge (xUnit):**
  - `PipecatVoiceEngine` protocol handling, with a fake socket;
  - engine exclusivity (no legacy pieces constructed with `pipecat`), sidecar-down notice and reconnect;
  - voice-id gating;
  - proactive `speak` queueing;
  - interruption → `AbortGeneration` + `OnTurnInterrupted`.
- **Agent:** held mode, where the first tool waits for confirmation, a mismatch leaves no history, and a timeout cancels; the voice-mode prompt rule is present.
- **Live check:** the §7 report before and after each phase.

## 10. Risks

- **Smart Turn quality in Russian:** the README lists Russian, but this is unverified. Measure it on Russian clips in P0. If it's poor, fall back to the silence cap only for `ru` turns.
- **Pipecat API churn:** pin the exact version and upgrade deliberately.
- **The 8 GB laptop GPU is still shared with other apps:** only about 0.9 GB is free with all models loaded. When other apps take VRAM, CUDA spills into shared memory and STT slows 30–100×. The CTranslate2 backend and single-pass segments reduce load, the reranker can move to CPU, and timeouts now become a spoken "missed that" instead of silence.
- **One extra local hop per frame:** loopback WebSocket, expected to add well under 10 ms. Measure it in P0.
- **Speaker verification needs the turn's audio:** the Bridge buffers each turn's PCM while forwarding it.
