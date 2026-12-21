# Voice P2 offline gate — 2026-12-21

Sidecar image `ghcr.io/yury-opolev/cortex-dialog:0.1.4` (`@sha256:475edf13…312a`, the digest pinned in `docker-compose.yml`), temporary container on the compose network (alias `dialog-p2`) next to the running `cortex-stt` and `cortex-uni-voices`. Harness from the same image, same corpus (en 24, ru 24, non-speech 12), 10 real voice samples and legacy baseline as P0 (median 4456 ms, gate target ≤ 2674 ms), plus `--barge-in` scenarios. Silence cap 2.5 s (unchanged). Live session skipped (owner away).

Report: `2026-12-21-voice-p2-offline-gate.json`.

## Test runs (this branch)

| Suite | Result |
|---|---|
| Agent.Host.Tests | 5255 passed |
| Bridge.Tests | 2202 passed |
| Discord.Tests | 467 passed |
| Voice / Speech / Contracts / WebChat / CloudMessaging / Launcher / Integration / CodeQuality | 158 / 505 / 268 / 33 / 45 / 17 / 20 / 29 passed |
| `tests/voice_report`, `tests/deployment`, `tests/source_quality` (pytest) | 27 passed |
| cortex-dialog sidecar suite (Docker, `python:3.12`) | 129 passed |
| `Test-CodeQuality.ps1` | 0 errors |

The Agent test that failed once during planning did not fail (5255/5255).

## Latency, two runs (run 1 · run 2)

| Group | Clips | EOS→user_turn median / p90 (ms) | EOS→first audio median / p90 (ms) | Lost / split | False |
|---|---|---|---|---|---|
| en (synthetic) | 24 | 904 / 1143 · 987 / 1144 | 953 / 1202 · 1040 / 1196 | 0 | – |
| ru (synthetic) | 24 | 969 / 1092 · 976 / 1049 | 1028 / 1148 · 1029 / 1099 | 0 | – |
| non-speech | 12 | – | – | – | 0 · 0 |
| voice samples (real) | 10 | 908 / 2682 · 897 / 2683 | 958 / 2760 · 1085 / 2765 | 0 | – |
| **All speech** | 58 | **940 / 1143 · 971 / 1144** | **999 / 1202 · 1036 / 1199** | 0 | 0 |

P0 was 957 / 1012 ms median; the voice-sample p90 fell from 3183 to about 2680 ms with the 2.5 s cap. No speech clip was lost or split, so the cap stays at 2.5 s.

## Barge-in

| Scenario | Outcome (run 1 · run 2) |
|---|---|
| backchannel "Uh-huh." | **false interruption** (interrupted, 2 turns, no resume) · resumed |
| backchannel "Ага.", "Угу.", "Да." | resumed · resumed (each, 1 user turn, no interruption) |
| 3 more backchannels (7 in all) | resumed · resumed |
| interruption en/002, en/003, en/004, ru/001, ru/002, ru/003 | all committed as interruptions (2 user turns, 0 resumes) · same |

False-interruption rate: 0.143 (1/7) in run 1, 0.0 in run 2. Missed interruptions: none. Resumes: 6 · 7. Two further runs on the same container (an earlier pair, 4 in all) gave "Uh-huh." passing once and failing once, so it fails about half the time: gate `passed` is true in 2 of 4 runs; the only failing item is that scenario.

## Clause-first TTS (Task 8 end-to-end test)

First audio after the turn with the reply streamed at 60 ms/word: 684 ms clause-first against 1183 ms sentence-first.

## Open

- Synthesized "Uh-huh." is sometimes transcribed as two words and so committed as an interruption (the known failure; the rule was not lowered).
- No live session was run.
