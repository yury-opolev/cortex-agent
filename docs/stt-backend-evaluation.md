# STT backend evaluation and promotion (CTranslate2)

`cortex-stt` runs whisper-large-v3-turbo on HF Transformers by default. The same pinned
checkpoint can run on CTranslate2 (faster-whisper). It becomes the default only through the
whisper-stt promotion gate (`lib/whisper-stt/README.md`, "Comparison harness").

## Corpus options

| `-Corpus` | Speech | Non-speech | Folder (outside git) |
|-----------|--------|------------|----------------------|
| `synthetic` (default) | 24 en (Kokoro) + 24 ru (Silero) TTS sentences | 12 generated | `%LOCALAPPDATA%\Cortex\stt-eval-corpus` |
| `open` | up to 300 en + 300 ru recorded human clips (FLEURS test) | 60 ESC-50 + 12 generated | `%LOCALAPPDATA%\Cortex\stt-open-corpus\corpus` |

`Invoke-SttBackendEvaluation.ps1` builds the chosen corpus on first use; an existing
`manifest.json` is reused (delete it to rebuild). Say which corpus produced any quoted result.

- **Synthetic** (`lib\whisper-stt\scripts\build_synthetic_corpus.py`) needs `cortex-uni-voices`
  running. It is clean TTS speech, not recorded human speech.
- **Open** (`lib\whisper-stt\scripts\build_open_corpus.py`) needs `ffmpeg` with libopus on
  `PATH` and, for the first build, internet access (about 750 MB, no token; cached in
  `%LOCALAPPDATA%\Cortex\stt-open-corpus\cache`). Downloads are pinned to fixed revisions and
  the sample is seeded. Speech is leveled to about -23 dBFS RMS (many FLEURS recordings are
  quieter than the silence gate). Each clip is round-tripped through Opus as Discord sends it (48 kHz
  stereo, 64 kbps VBR, 20 ms frames) and back to 16 kHz mono; `-NoOpus` skips that. It is read
  speech through a simulated codec, not captured Discord audio. FLEURS references contain
  digits, so absolute WER includes number formatting; only the backend comparison is meaningful.

### Attribution and licences (open corpus)

- [google/fleurs](https://huggingface.co/datasets/google/fleurs) (Conneau et al., 2022),
  `en_us` and `ru_ru` test splits, `raw_transcription` references: CC-BY-4.0.
- [ESC-50](https://github.com/karolpiczak/ESC-50) (K. J. Piczak, 2015), environmental sounds
  without human or animal voices: CC BY-NC 3.0, so **private, non-commercial evaluation only**;
  per-recording credits are in the cached `LICENSE`.
- Changes made: resampled to 16 kHz mono, speech level normalized, Opus round trip. `ATTRIBUTION.txt` beside the
  manifest and each clip's `source`/`license` fields record this. Do not commit or
  redistribute the audio.

## Run

```powershell
.\scripts\Invoke-SttBackendEvaluation.ps1 -Corpus open -CandidateImage ghcr.io/yury-opolev/whisper-stt:0.1.<n>-ct2
```

Omit `-Corpus open` for the synthetic corpus. The open corpus takes roughly an hour to run.

- Baseline: the image production runs (the `WHISPER_STT_IMAGE` pin in `docker-compose.yml`).
- `cortex-stt` is stopped for the run (VRAM) and started again afterwards; don't use voice meanwhile.
- `compare` runs with `--memory-unmeasured-ok`: Docker Desktop/WSL cannot read per-process GPU
  memory, so memory is recorded as unmeasured and **only the latency improvement** (≥ 15 % at
  p50 and p95 in every language, no quality regression) can pass the gate. The waiver is in
  `report.json` (`policy.memoryUnmeasuredOk`).
- Output folder: `%LOCALAPPDATA%\Cortex\stt-eval\<timestamp>\` with `base.json`, `cand.json`,
  `report.json`, `evaluation-meta.json`. Exit code 0 passed, 1 gate failed, 2 unusable input.

### Tolerance policy (opt-in) and re-judging

By default the gate is strict: any WER, hallucination or alignment regression fails. `-Tolerance`
passes `--tolerance` to `compare` (needs the whisper-stt gate with that flag) and records
`gateTolerance` in `evaluation-meta.json`:

- per-language WER may regress by at most +0.005 absolute and the non-speech hallucination rate
  by at most +0.10 absolute; these are listed in `gate.tolerated` (e.g. `accuracy_regression:en`)
  instead of failing. Larger regressions fail as before; speech hallucination and alignment stay strict.
- when anything was tolerated, every language's p50 must be at least 30 % faster
  (`insufficient_improvement_for_tolerance` otherwise), no latency may regress and p95 must still
  be at least 15 % faster. Memory cannot carry tolerance.
- recorded in `policy.tolerance` and `gate.waivers` (`tolerance`).

To re-judge an existing run with the checked-out gate code (no corpus, no runs, `cortex-stt`
untouched, candidate image unchanged):

```powershell
.\scripts\Invoke-SttBackendEvaluation.ps1 -CompareOnly -Tolerance -OutDir "$env:LOCALAPPDATA\Cortex\stt-eval\<timestamp>"
```

This runs only `compare` inside the evaluated candidate image with `lib\whisper-stt\evaluation`
bind-mounted read-only over `/app/evaluation`, then adds `gateTolerance`, `rejudgedUtc` and
`gateSource` (the whisper-stt submodule commit) to `evaluation-meta.json`; image ids are kept.

## Promote (only when the gate passed)

```powershell
.\scripts\Promote-SttBackend.ps1 -EvaluationDir "$env:LOCALAPPDATA\Cortex\stt-eval\<timestamp>"
```

It refuses unless the report passed for a ctranslate2 candidate, the candidate is a released
`ghcr.io/yury-opolev/whisper-stt` image, the pulled image has the evaluated image id, and the
image's `WHISPER_BACKEND` is `ctranslate2`. If the gate passed with tolerated regressions
(`gate.tolerated`), they are printed prominently before promoting. It then rewrites only the stt `image:` digest and the
local-build backend default in `docker-compose.yml`. Commit, then deploy with
`.\scripts\Self-Update.ps1 -Schedule -SkipPull`; the Bridge recreates `cortex-stt` on the new
digest at startup (the script already pulled it, so the 60 s start window is enough).
`curl http://127.0.0.1:5300/info` must then report `"backend":"ctranslate2"`.

## Rollback

- Permanent: revert the promotion commit (restores the previous digest and backend) and deploy.
- Immediate, without a deploy: set a user environment variable
  `WHISPER_STT_IMAGE=<previous digest reference>` (the promotion script prints it), restart the
  Bridge so its compose calls inherit it, then
  `docker compose -f "$env:LOCALAPPDATA\Cortex\docker-compose.yml" --profile voice up -d stt`.
  Remove the variable after the revert is deployed.

## Results

- 2026-12-22, **promoted** under the owner-approved tolerance policy. The open-corpus run below was
  re-judged with `-CompareOnly -Tolerance` (gate code whisper-stt `f7eec0e`, same base/cand runs and
  image ids): **PASSED** with tolerated `accuracy_regression:en` (+0.17 pp), `accuracy_regression:ru`
  (+0.36 pp) and `non_speech_hallucination_regression` (+9.7 pp), carried by p50 41 % (en) / 64 % (ru)
  faster. `Promote-SttBackend.ps1` pinned `sha256:7a02dcad…afbd` with backend `ctranslate2`.
  Rollback digest: `sha256:ba40fe36…7585` (Transformers).
- 2026-12-22, candidate `0.1.10-ct2` (digest `sha256:7a02dcad48bf0a4b23ad77132787f1be6a0df97e59c62afb21d31819e7cfafbd`)
  vs the production pin (`sha256:ba40fe36…7585`), **open corpus** with Opus round trip (300 en + 300 ru FLEURS,
  60 ESC-50 + 12 generated non-speech; fingerprint `c2a0cf92…8610`), `--language auto`, Docker Desktop
  (memory unmeasured). **FAILED** — `accuracy_regression:en`, `accuracy_regression:ru`,
  `non_speech_hallucination_regression`. Not promoted.

  | detailed path | Transformers | CT2 |
  |---|---|---|
  | en WER (errors / 6512 words) | 5.18 % (337) | 5.34 % (348) |
  | ru WER (errors / 5785 words) | 4.15 % (240) | 4.51 % (261) |
  | en latency p50 / p95, ms | 3231 / 4394 | 1904 / 3188 |
  | ru latency p50 / p95, ms | 4041 / 6650 | 1467 / 2495 |
  | speech hallucinations (en, ru) | 0, 0 | 0, 0 |
  | non-speech hallucinations | 56/72 | 63/72 |

  The latency criterion is met. The plain path also regresses WER in both languages (en 334 → 348,
  ru 237 → 261 errors). Other containers were running on the host, so absolute latencies are indicative.
  Report: `%LOCALAPPDATA%\Cortex\stt-eval\20261222-083733`.
- 2026-12-22, first open-corpus run (`20261222-075100`): **invalid, do not quote.** 227 of 300 English
  and 38 Russian clips were quieter than the sidecar's silence gate (RMS < 0.005) and never reached
  either model. The builder now levels speech to about -23 dBFS; the gate and images were unchanged.

- 2026-12-21, candidate `0.1.10-ct2` (digest `sha256:7a02dcad48bf0a4b23ad77132787f1be6a0df97e59c62afb21d31819e7cfafbd`), synthetic TTS corpus (24 en, 24 ru, 12 non-speech), Docker Desktop (memory unmeasured):
  FAILED — accuracy_regression:ru, non_speech_hallucination_regression. Next candidate per spec §4.5: Parakeet TDT v3.
  - Latency (detailed path, p50/p95 ms, Transformers -> CT2): en 2050/2248 -> 585/608; ru 2055/2313 -> 619/666 (about 70 % faster; latency criterion met).
  - WER: en 4.1 % -> 4.1 %; ru 5.9 % (9/152) -> 7.2 % (11/152) — regression.
  - Non-speech hallucinations (detailed path): 6/12 -> 8/12 — regression. Speech hallucinations: 0 in both.
  - The CT2 image ran on the GPU without crashing (smoke test passed). Report: `report.json` in `%LOCALAPPDATA%\Cortex\stt-eval\20261221-132831`.
