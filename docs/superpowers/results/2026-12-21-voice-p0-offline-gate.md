# Voice P0 offline gate — 2026-12-21

Sidecar image `cortex-dialog@sha256:d04be76c…e911b` (temporary container, same network as `stt` / `uni-voices`), harness from the image, synthetic corpus (en 24, ru 24, non-speech 12) plus 10 real voice samples. Legacy baseline (2026-12-08..20): end of speech → transcript median 4456 ms / p90 7322 ms; gate target ≤ 2674 ms. Live session skipped (owner away).

**Verdict: FAILED (strict gate).** Latency passes by a wide margin; the gate fails only on "lost turns" in the real voice samples.

Report: `2026-12-21-voice-p0-offline-gate.json` (second of two runs; the first run differed only in the voice-sample lost-turn list).

| Group | Clips | EOS→user_turn median / p90 (ms) | EOS→first audio median / p90 (ms) | Lost turns | False turns |
|---|---|---|---|---|---|
| en (synthetic) | 24 | 915 / 1002 | 964 / 1062 | 0 | – |
| ru (synthetic) | 24 | 964 / 1218 | 1021 / 1347 | 0 | – |
| non-speech | 12 | – | – | – | 0 |
| voice samples (real) | 10 | 921 / 5808 | 983 / 6077 | 3 (see below) | – |
| **All speech (n=57)** | 58 | **932 / 1071** | **1008 / 1216** | 3 | 0 |

Overall median ≈ 79 % (932 ms) better than the legacy 4456 ms.

## Anomalies (voice samples only)

- `81a2721d.wav`: no `user_turn` at all.
- `0fa64999.wav`: two turns (the first fires before the clip's end, negative EOS offset: mid-utterance split).
- `af175016.wav`: two turns in run 2 (one turn in run 1) — non-deterministic split.
- `8cabd25d.wav`, `e0b385c6.wav`: single turn but ~5.5–5.8 s end of speech → turn (the turn was held, presumably Smart Turn judged the utterance incomplete until the silence cap). These dominate the voice-sample p90.
- Russian synthetic clips: Smart Turn behaved as for English (no lost turns, median 964 ms); no Russian-specific problem seen in this corpus. No hallucinated turns on non-speech/noise.
- Whether the voice-sample splits are real errors depends on the clips' content (real recordings with pauses); these were not listened to. Candidates for P2 silence-cap / turn-hold tuning.
