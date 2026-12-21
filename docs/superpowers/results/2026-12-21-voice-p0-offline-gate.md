# Voice P0 offline gate — 2026-12-21

## Re-run after the turn-detection fix (cortex-dialog 0.1.2)

Sidecar image `ghcr.io/yury-opolev/cortex-dialog:0.1.2` (`@sha256:38e537c0…2d7e`), temporary container on the compose network (alias `dialog`), harness from the same image, same corpus, voice samples and legacy baseline as the first run (median 4456 ms, gate target ≤ 2674 ms). Two full runs.

**Verdict: PASSED (both runs).** Every speech clip gave exactly one `user_turn`, no non-speech clip gave one.

Report: `2026-12-21-voice-p0-offline-gate.json` (second run).

| Group | Clips | EOS→user_turn median / p90 (ms), run 1 · run 2 | EOS→first audio median / p90 (ms), run 1 · run 2 | Lost | False |
|---|---|---|---|---|---|
| en (synthetic) | 24 | 958 / 1148 · 990 / 1145 | 1041 / 1254 · 1047 / 1218 | 0 | – |
| ru (synthetic) | 24 | 994 / 1446 · 1175 / 1709 | 1044 / 1617 · 1369 / 1938 | 0 | – |
| non-speech | 12 | – | – | – | 0 |
| voice samples (real) | 10 | 864 / 3183 · 904 / 3183 | 937 / 3286 · 949 / 3300 | 0 | – |
| **All speech (n=58)** | 58 | **957 / 1168 · 1012 / 1627** | **1035 / 1287 · 1064 / 1811** | 0 | 0 |

The slower Russian clips in run 2 come from STT, not from turn detection: cortex-stt took a median of 947 ms per Russian clip in run 2 against 756 ms in run 1 (`[dialog-turn] sttMs`). English STT was the same in both runs (630 / 620 ms).

### Root causes of the first run's failures

- **Mid-utterance splits (`0fa64999`, `af175016` non-deterministic, `8cabd25d`).** Smart Turn judges every 0.2 s VAD pause. Pipecat ended the turn as soon as Smart Turn said complete and that pause's transcript came back. At real mid-utterance pauses Smart Turn said complete with probability 0.59–0.98, and the speaker resumed 0.2–0.52 s after the VAD stop. Whether the turn split therefore depended on whether STT (0.3–1.1 s) was faster than the speaker. **Fix:** `HoldingSmartTurnAnalyzer` ends the turn on a complete verdict only after 0.6 s more silence (0.9 s when the probability is below 0.9). Speech within the hold keeps the turn open, and Smart Turn judges the turn again at the next pause. STT runs during the hold.
- **`81a2721d` (no turn): harness artefact.**
  - The clip starts with speech at t = 0. Silero's volume reads 0 until its 0.4 s window has filled, so the VAD could not start before about 0.7 s, and by then this short, quiet word was over.
  - The Bridge sends continuous silence, so live audio never starts this way.
  - The harness now sends 1 s of silence before each clip. The VAD settings (`min_volume` 0.6, confidence 0.7) did not need changing.
  - Its EOS→turn is negative (−256 ms) because the harness takes the last frame above RMS 0.01 as the end of speech, and this clip has a non-speech blip after the word.
- **`8cabd25d`, `e0b385c6` (5.5–5.8 s): harness artefact on top of correct incomplete verdicts.**
  - Smart Turn gives probability 0.01–0.02 at their final pause, and `e0b385c6` is in fact cut off mid-sentence.
  - The harness sent only 2.5 s of trailing silence, less than the 3.2 s it takes to reach the silence cap (VAD stop 0.2 s plus 3 s), so these turns ended on the 5 s user-turn stop timeout instead.
  - With 6 s of trailing silence they end on the cap after 3.2 s. These two clips are the voice-sample p90.

### Still open

- A pause longer than the hold after a complete verdict still splits the turn, for example a sure "Thank you." followed by a 1 s pause. P3's `turn_resumed` is the place for that.
- Two of the ten real samples wait the full 3 s silence cap, because Smart Turn judges their final pause incomplete. Lowering the cap is a candidate for P2 tuning.

## First run (cortex-dialog 0.1.1) — history

Sidecar image `cortex-dialog@sha256:d04be76c…e911b` (temporary container, same network as `stt` / `uni-voices`), harness from the image, synthetic corpus (en 24, ru 24, non-speech 12) plus 10 real voice samples. Legacy baseline (2026-12-08..20): end of speech → transcript median 4456 ms / p90 7322 ms; gate target ≤ 2674 ms. Live session skipped (owner away).

**Verdict: FAILED (strict gate).** Latency passes by a wide margin; the gate fails only on "lost turns" in the real voice samples.

Report (since replaced by the re-run's): `2026-12-21-voice-p0-offline-gate.json` (second of two runs; the first run differed only in the voice-sample lost-turn list).

| Group | Clips | EOS→user_turn median / p90 (ms) | EOS→first audio median / p90 (ms) | Lost turns | False turns |
|---|---|---|---|---|---|
| en (synthetic) | 24 | 915 / 1002 | 964 / 1062 | 0 | – |
| ru (synthetic) | 24 | 964 / 1218 | 1021 / 1347 | 0 | – |
| non-speech | 12 | – | – | – | 0 |
| voice samples (real) | 10 | 921 / 5808 | 983 / 6077 | 3 (see below) | – |
| **All speech (n=57)** | 58 | **932 / 1071** | **1008 / 1216** | 3 | 0 |

Overall median ≈ 79 % (932 ms) better than the legacy 4456 ms.

### Anomalies (voice samples only)

- `81a2721d.wav`: no `user_turn` at all.
- `0fa64999.wav`: two turns (the first fires before the clip's end, negative EOS offset: mid-utterance split).
- `af175016.wav`: two turns in run 2 (one turn in run 1) — non-deterministic split.
- `8cabd25d.wav`, `e0b385c6.wav`: single turn but ~5.5–5.8 s end of speech → turn (the turn was held, presumably Smart Turn judged the utterance incomplete until the silence cap). These dominate the voice-sample p90.
- Russian synthetic clips: Smart Turn behaved as for English (no lost turns, median 964 ms); no Russian-specific problem seen in this corpus. No hallucinated turns on non-speech/noise.
- Whether the voice-sample splits are real errors depends on the clips' content (real recordings with pauses); these were not listened to. Candidates for P2 silence-cap / turn-hold tuning.
