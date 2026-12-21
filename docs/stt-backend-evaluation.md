# STT backend evaluation and promotion (CTranslate2)

`cortex-stt` runs whisper-large-v3-turbo on HF Transformers by default. The same pinned
checkpoint can run on CTranslate2 (faster-whisper). It becomes the default only through the
whisper-stt promotion gate (`lib/whisper-stt/README.md`, "Comparison harness").

## Corpus (synthetic)

`Invoke-SttBackendEvaluation.ps1` builds it on first use into
`%LOCALAPPDATA%\Cortex\stt-eval-corpus` (outside git) with
`lib\whisper-stt\scripts\build_synthetic_corpus.py`: 24 English sentences (Kokoro voices),
24 Russian sentences (Silero voices) and 12 non-speech clips. It needs `cortex-uni-voices`
running. The speech is synthetic TTS, not recorded human speech; say so wherever results are
quoted.

## Run

```powershell
.\scripts\Invoke-SttBackendEvaluation.ps1 -CandidateImage ghcr.io/yury-opolev/whisper-stt:0.1.<n>-ct2
```

- Baseline: the image production runs (the `WHISPER_STT_IMAGE` pin in `docker-compose.yml`).
- `cortex-stt` is stopped for the run (VRAM) and started again afterwards; don't use voice meanwhile.
- `compare` runs with `--memory-unmeasured-ok`: Docker Desktop/WSL cannot read per-process GPU
  memory, so memory is recorded as unmeasured and **only the latency improvement** (≥ 15 % at
  p50 and p95 in every language, no quality regression) can pass the gate. The waiver is in
  `report.json` (`policy.memoryUnmeasuredOk`).
- Output folder: `%LOCALAPPDATA%\Cortex\stt-eval\<timestamp>\` with `base.json`, `cand.json`,
  `report.json`, `evaluation-meta.json`. Exit code 0 passed, 1 gate failed, 2 unusable input.

## Promote (only when the gate passed)

```powershell
.\scripts\Promote-SttBackend.ps1 -EvaluationDir "$env:LOCALAPPDATA\Cortex\stt-eval\<timestamp>"
```

It refuses unless the report passed for a ctranslate2 candidate, the candidate is a released
`ghcr.io/yury-opolev/whisper-stt` image, the pulled image has the evaluated image id, and the
image's `WHISPER_BACKEND` is `ctranslate2`. It then rewrites only the stt `image:` digest and the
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

- 2026-12-21, candidate `0.1.10-ct2` (digest `sha256:7a02dcad48bf0a4b23ad77132787f1be6a0df97e59c62afb21d31819e7cfafbd`), synthetic TTS corpus (24 en, 24 ru, 12 non-speech), Docker Desktop (memory unmeasured):
  FAILED — accuracy_regression:ru, non_speech_hallucination_regression. Next candidate per spec §4.5: Parakeet TDT v3.
  - Latency (detailed path, p50/p95 ms, Transformers -> CT2): en 2050/2248 -> 585/608; ru 2055/2313 -> 619/666 (about 70 % faster; latency criterion met).
  - WER: en 4.1 % -> 4.1 %; ru 5.9 % (9/152) -> 7.2 % (11/152) — regression.
  - Non-speech hallucinations (detailed path): 6/12 -> 8/12 — regression. Speech hallucinations: 0 in both.
  - The CT2 image ran on the GPU without crashing (smoke test passed). Report: `report.json` in `%LOCALAPPDATA%\Cortex\stt-eval\20261221-132831`.
