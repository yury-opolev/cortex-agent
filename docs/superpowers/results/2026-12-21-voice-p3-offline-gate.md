# Voice P3 offline gate — 2026-12-22

**Result: not passed.** Preemption is correct (no lost, false or unresolved turns) but almost never gets a window: 8 and 7 candidates against the 50 or more expected, and no gain in the median end of speech → first audio.

Sidecar image `ghcr.io/yury-opolev/cortex-dialog:0.1.7` (`@sha256:e240b50b997743ac17b1ff375832f4a1c4debf2f3f382b1dffb91876f892cc58`, the digest pinned in `docker-compose.yml`). Two temporary containers on `cortex-contained_cortex-internal` (`cortex-dialog-p3`, and `cortex-dialog-p3-off` with `DIALOG_PREEMPTION=false`), next to the running `cortex-stt` and `cortex-uni-voices`; both stopped and removed afterwards. Harness from the same image with `--barge-in --think-ms 1500`; same corpus (en 24, ru 24, non-speech 12), 10 real voice samples and legacy baseline as P0 (4456 ms, target ≤ 2674 ms). No deploy, no live session.

Report: `2026-12-21-voice-p3-offline-gate.json` (run 2 with preemption).

## Test runs (this branch)

| Suite | Result |
|---|---|
| Agent.Host.Tests | 5262 passed |
| Bridge.Tests | 2205 passed |
| Discord.Tests | 484 passed (first run 483 + 1 failed, see below) |
| Voice / Speech / Contracts / WebChat / CloudMessaging / Launcher / Integration / CodeQuality | 158 / 505 / 271 / 33 / 45 / 17 / 20 / 29 passed |
| `tests/voice_report`, `tests/deployment`, `tests/source_quality` (pytest) | 28 passed, 5 subtests passed |
| `Test-CodeQuality.ps1` | 0 errors |

`PipecatVoiceEngineTests.ACandidateTheUserWentOnFrom_IsDiscarded_AndLoggedAsResumed` failed once: a race in the test (it asserted the log line as soon as the discard was dispatched, and the line is written after). Fixed in the test (`3f54a47f`); 4 further runs passed. `HandleMessageAsync_SetsSessionTitle` did not fail. The unit tests that prove no tool runs on an unconfirmed turn (`HeldTurnTests`, `HeldTurnPrefetcherTests`) are part of the passing Agent.Host run.

## Latency

Median / p90 in ms from the end of speech; run 1 · run 2 · reference (preemption off). Candidate and confirmation figures cover only the clips that had a candidate (count in brackets).

| Group | Run | → user turn | → candidate | → confirmation | → first audio |
|---|---|---|---|---|---|
| en (24) | 1 | 1212 / 1524 | 770 / 880 (6) | 864 / 1144 (6) | 2995 / 3273 |
| | 2 | 1232 / 1366 | 820 / 850 (3) | 1144 / 1165 (3) | 2947 / 3118 |
| | off | 1217 / 1569 | – | – | 2924 / 3266 |
| ru (24) | 1 | 1324 / 1495 | – | – | 3035 / 3214 |
| | 2 | 1341 / 1486 | – | – | 3039 / 3258 |
| | off | 1302 / 1419 | – | – | 2998 / 3119 |
| non-speech (12) | all three | no turn | – | – | – |
| voice samples (10) | 1 | 1098 / 1391 | 695 / 1391 (2) | 2686 / 2746 (2) | 2833 / 3185 |
| | 2 | 1154 / 1284 | 798 / 1323 (4) | 2683 / 2744 (3) | 2939 / 3023 |
| | off | 1247 / 2684 | – | – | 2942 / 4451 |
| **All speech (58)** | 1 | **1242 / 1496** | **858 / 1103 (8)** | **1144 / 2686 (8)** | **2997 / 3240** |
| | 2 | **1274 / 1406** | **798 / 850 (7)** | **1144 / 2683 (6)** | **2980 / 3123** |
| | off | **1267 / 1569** | – | – | **2951 / 3266** |

## Gate criteria

| Criterion | Expected | Run 1 · run 2 | Met |
|---|---|---|---|
| Lost / false turns | none | 0 / 0 · 0 / 0 (reference 0 / 0) | yes |
| Unresolved candidates | none | 0 · 0 | yes |
| Candidates | ≥ 50 | 8 · 7 | **no** |
| End of speech → candidate, median | 300–500 ms | 858 · 798 | **no** |
| End of speech → confirmation, median | 900–1000 ms | 1144 · 1144 | **no** |
| First audio median below the reference | ≥ 300 ms | 46 ms slower · 29 ms slower | **no** |
| `gatePassed` | true | false · false (reference false) | **no** |
| Missed interruptions | none | none · "Стоп." | run 1 only |
| False interruptions | at most "Uh-huh." | "Uh-huh." · none | yes |

## Preemption

| | Run 1 | Run 2 | Reference |
|---|---|---|---|
| candidates | 8 | 7 | 0 |
| confirmed | 8 | 6 | 0 |
| resumed | 0 | 1 | 0 |
| reopened | 0 | 0 | 0 |
| unresolved | 0 | 0 | 0 |
| share of turns confirmed from a candidate | 0.138 | 0.103 | 0.0 |

Every candidate was resolved once (confirmed + resumed = candidates). The resumed one is voice sample `af175016`: offered during a pause before the end of speech, then the user went on; one turn resulted.

## Gain where a candidate did appear (against the same clip in the reference run)

- **Turns held by Smart Turn to about 2.7 s** (voice samples `8cabd25d`, `e0b385c6`): first audio 4617 → 3084 / 3046 ms and 4451 → 3125 / 3023 ms, **1.3–1.6 s sooner**.
- **Turns decided at about 0.85–1.15 s:** between 10 ms later and 350 ms sooner; the candidate is only a little ahead of the decision.

## Why there are so few candidates

A candidate is offered only when the final transcript arrives while Smart Turn still holds the turn (`CandidateStopStrategy`). If STT takes longer than the hold, the turn is decided the moment the text arrives. STT in these runs: median 983 ms, p90 1203 ms (reference 1011 / 1208), from the sidecar's `[dialog-turn]` lines, barge-in scenarios included. The plan's expectation of a candidate 300–500 ms after the end of speech assumed a faster transcript. P2 was already partly STT-bound (end of speech → user turn 940–970 ms at the first gate, 1244–1286 ms at the re-run). The GPU showed 7.5 of 8.2 GB in use during run 1; whether that slows STT was not tested.

`gatePassed` is `false` in all three reports because of barge-in only: the harness combines its latency and turn checks (all clean; end of speech → user turn 1242–1274 ms against the 2674 ms target) with `bargeIn.passed`. Its latency check does not use the candidate count or the first-audio gain; those are the plan's criteria in the table above. The first-audio figures include the 1500 ms think time.

## Barge-in

| Scenario | Run 1 | Run 2 | Reference |
|---|---|---|---|
| "Uh-huh." | **false interruption** | resumed | **false interruption** |
| other 6 backchannels | resumed | resumed | resumed |
| "Stop." | interrupted | interrupted | interrupted |
| "Стоп." | interrupted | **missed** | **missed** |
| en/002–004, ru/001–003 | all committed | all committed | all committed |

Both failures also happen without preemption and were diagnosed in the P2 results ("Uh-huh." misheard by STT; "Стоп." too short for the VAD start window).

## Open

- The latency goal of gated preemption is not met with the current STT time. Options, none tried here: a faster STT (the `ctranslate2` backend of `whisper-stt`), a longer Smart Turn hold while a transcript is pending, or both.
- "Стоп." is still missed in some runs.
- No live session was run.
