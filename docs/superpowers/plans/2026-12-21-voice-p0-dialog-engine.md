# Voice P0 Dialog Engine Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship phase P0 of `docs/superpowers/specs/2026-12-21-natural-voice-dialog-design.md`: a production-quality `cortex-dialog` sidecar (Pipecat: Silero VAD, Smart Turn v3, cortex-stt/uni-voices adapters, agent bridge), a Bridge `PipecatVoiceEngine` behind `Discord:Voice:Engine=pipecat` with exclusive construction, compose/lifecycle/deploy wiring, the `[voice-turn]` telemetry line, and an offline latency harness with the P0 gate.

**Architecture:** A new private repo `yury-opolev/cortex-dialog` (submodule `lib/cortex-dialog`) runs one Pipecat pipeline per WebSocket connection: `transport in → VADProcessor(Silero) → CortexSTTService (segmented, POST cortex-stt) → TranscriptCollector → UserTurnProcessor(VAD start + Smart Turn v3 stop) → AgentBridge → CortexTTSService (POST uni-voices stream) → transport out → PlaybackTracker`. Small pure modules (`protocol`, `turns`, `language`, `config`) hold the logic; thin processors adapt it to Pipecat. In the Bridge, `DiscordVoiceHandler` gets an optional `IVoiceEngine` (null = legacy, still in the handler until P4); `PipecatVoiceEngine` pumps the owner's PCM over a `ClientWebSocket` (`DialogClient`, source-generated JSON), dispatches `user_turn` through the existing `TryDispatchUtteranceAsync`, relays streamed agent text as `agent_text`, plays the returned PCM through a shared Opus sink and handles `interrupted` with the existing abort/commit actions. With `pipecat` the legacy streaming STT and the LiveKit turn detector are never resolved from DI.

**Tech Stack:** Python 3.12 (pipecat-ai 1.19.0, FastAPI, uvicorn, aiohttp, onnxruntime CPU, pytest, websockets), Docker (python:3.12-slim), GitHub Actions + GHCR; .NET 10 / C# (xUnit, NSubstitute, `FakeTimeProvider`, `[LoggerMessage]`, System.Text.Json source generation, `System.Threading.Channels`), PowerShell 7.

---

## Verified facts this plan relies on (checked 2026-12-21)

- **The whole sidecar in this plan was prototyped and run** in `python:3.12-slim` with the pinned requirements: 65 pytest tests pass (unit tests with fakes + an end-to-end test that runs the real app — Silero VAD, Smart Turn v3, `FastAPIWebsocketTransport` — on uvicorn with fake STT/TTS servers and the harness client), `scripts/source_quality.py check` reports 0 errors, the image builds (426 MB) and `/health` answers `{"status":"ok",...}`. With an instant fake STT, end of speech → `user_turn` was **384 ms (en) / 367 ms (ru)** and → first reply audio 399 / 380 ms on the synthetic corpus clips.
- **All C# in this plan was compiled and tested** against the current tree (then reverted): the Discord tests (429, of which 53 in the new `Dialog` folder plus `BargeIn*`) and the whole Bridge suite (2198) pass, and the code-quality check passes after `ratchet`. Ratchet results: `DiscordVoiceHandler` class-lines 1520 → 1506, `JoinVoiceChannelAsync` function-lines 98 → 90, `TenantEndpoints` class-lines 1187 → 1180, `Program.cs <Main>` function-lines 920 → 881 and complexity 80 → 57. No allowance grows.
- **Pipecat 1.19.0 (read from the wheel):** VAD and turn detection are processors (`VADProcessor`, `UserTurnProcessor`); `UserTurnProcessor` fires `on_user_turn_started/stopped` and, with `user_turn_stop_timeout`, ends an open turn itself; `TurnAnalyzerUserTurnStopStrategy` ends a turn when Smart Turn says complete **and** a finalized transcript arrived (`SegmentedSTTService` marks the latest segment's transcript finalized); Smart Turn's `SmartTurnParams.stop_secs` is the silence cap. No frame carries the whole turn's transcript outside the LLM aggregator, so we collect `TranscriptionFrame`s ourselves. `FrameSerializer.serialize/deserialize` return lists. `STTService`/`TTSService` require complete settings (`STTSettings(model=None, language=None)`, `TTSSettings(model=None, voice=None, language=None)`), otherwise Pipecat logs an error per session. `WorkerRunner.run(worker)` is deprecated: `add_workers()` then `run()`. Pipecat's sentence aggregator emits a sentence only once the next non-space character arrives (or at `LLMFullResponseEndFrame`). `BotStarted/StoppedSpeakingFrame` and played `TTSTextFrame`s reach a processor placed **after** `transport.output()`. Pipecat logs transcripts and spoken text only at DEBUG.
- **Discord sends no audio frames while the user is silent.** Silero VAD and Smart Turn measure silence in audio, so the Bridge must fill silence in real time (`SilenceClock`), or the end of speech would only be noticed after the VAD's 1 s audio-idle timeout.
- **uni-voices** `POST /v1/synthesize/stream {engine, voice, text, sampleRate}` returns mono s16le at `X-Sample-Rate` (204 = nothing to say). The Bridge's defaults: en `kokoro:af_heart`, ru `silero-v5-russian:kseniya`. **whisper-stt** `POST /v1/transcribe?language=auto` (body: 16 kHz mono s16le) returns `{"text"}` or 204; it reports no language, so the sidecar detects it from the script (Cyrillic → `ru`).
- **Code-quality ratchet:** `DiscordVoiceHandler`, `DiscordChannel`, `TenantEndpoints` and `Program.cs <Main>` sit exactly at their allowances (class-lines, function-lines, complexity), and the type metric sums all partial parts and nested types, and a moved method keeps no allowance (a new symbol with 7 parameters would be a new violation). Hence: the Discord options parsing moves out of `Program.cs` into `DiscordChannelOptionsReader`; tenant id parsing into `TenantVoiceIds`; the barge-in actuator bodies (and their six static log methods) into `VoiceAgentActions` while `BuildArbiterCallbacks` keeps its signature; the voice-out pipeline construction into `CreateVoiceOut`. `DiscordChannel` is not touched.
- **Deployment:** speech sidecar images are not built by `Build-All.ps1`; the compose file pins them by GHCR digest (`tests/deployment/test_build_options.py` enforces it), the MSIX bundles the compose file and the Launcher syncs it to `%LOCALAPPDATA%\Cortex\docker-compose.yml`; the Bridge starts sidecars with `docker compose --profile … up -d` under a 60 s timeout, so a new image is pulled before the Bridge restarts. GHCR container packages of `yury-opolev` are private (whisper-stt, uni-voices), so this machine is already logged in to `ghcr.io`; the new `cortex-dialog` package works the same way.
- The Bridge reads Discord settings from `channels.discord.settings` in cortex.yml (keys like `DmVoiceTranscription`), falling back to `Discord:<Key>` in `IConfiguration`. The engine switch is YAML `VoiceEngine: pipecat` or configuration `Discord:Voice:Engine=pipecat` (env `Discord__Voice__Engine`); the endpoint is `DialogUrl` / `Discord:Voice:DialogUrl` (default `ws://127.0.0.1:5400/v1/session`).
- Corpora: `%LOCALAPPDATA%\Cortex\stt-eval-corpus\manifest.json` (synthetic, 24 en + 24 ru speech, 12 non-speech, 16 kHz mono WAV; built in P1 by `lib/whisper-stt/scripts/build_synthetic_corpus.py`) and `%LOCALAPPDATA%\Cortex\voice-samples\*.wav` (10 old owner clips, 16 kHz mono, no language).

## Spec deviations and decisions (P0)

1. **Agent text is relayed as raw deltas** and the sidecar's TTS uses Pipecat's sentence aggregation; clause-first chunking (§4.1) is P2. A pre-tool segment end becomes `agent_tool_started`, which closes the TTS response so the lead-in is spoken during the tool round.
2. **`MinWordsInterruptionStrategy` no longer exists in Pipecat.** P0 interrupts on VAD speech start (Silero, 0.2 s); backchannel filtering and pause/resume (no built-in support) are P2.
3. **`user_turn` carries two telemetry fields** beyond §5: `eosToTurnMs` (end of speech → turn decided, measured by the sidecar) and `sttMs` (last segment's STT time). The Bridge derives the end-of-speech instant from them for `[voice-turn]`.
4. **Played text is sentence-granular** (`TTSTextFrame` per synthesized sentence as it is played). Word timestamps are P2.
5. **Interrupted during a tool round:** the generation is not aborted (mirrors the legacy "never abort a running tool turn"); otherwise it is aborted unless the agent already finished. The played text, when any, goes to `OnTurnInterrupted` ending in "…".
6. **Not in P0 with `pipecat`:** speaker verification on turns, proactive `speak` through the sidecar (greeting and proactive messages still use the local TTS pipeline, writing to the same Opus sink through `SharedAudioOutSink`), the spoken "can't hear you" notice and sidecar restart on socket loss (P0 reconnects every 2 s), the enrollment wizard (needs the legacy receive loop). These are P2; `docs/voice-dialog-engine.md` lists them.
7. **Offline baseline:** the legacy engine cannot be replayed offline, so the gate compares the harness's end of speech → `user_turn` median with the legacy end of speech → transcript (`silenceMs + whisperMs` per committed turn) from the 8–20 Dec Bridge logs, added to `scripts/voice-turn-report.py` as `endOfSpeechToTranscriptMs`.
8. A turn whose last VAD segment transcribes to nothing ends by the stop timeout (silence cap + 2 s); acceptable for P0, measured by the harness's non-speech clips.

## File map

| File | Responsibility | Task |
|---|---|---|
| `lib/cortex-dialog/` (new repo): `version.json`, `.gitignore`, `.gitattributes`, `pytest.ini`, `requirements*.txt`, `Dockerfile`, `.github/workflows/{ci,release}.yml`, `scripts/{source_quality,version}.py`, `quality/baseline.json`, `tests/test_build_pins.py`, `tests/test_source_quality.py` | repo scaffold, pins, CI/release | 1 |
| `cortex_dialog/protocol.py`, `language.py`, `config.py` | §5 message types, script language, env config | 2 |
| `cortex_dialog/serializer.py` | binary PCM ⇄ audio frames, JSON ⇄ transport messages | 3 |
| `cortex_dialog/turns.py` | turn state machine, stale filtering, `[dialog-turn]` line | 4 |
| `cortex_dialog/outbox.py`, `user_turns.py` | send to Bridge; transcript collector + `user_turn` emitter | 5 |
| `cortex_dialog/agent_bridge.py`, `playback.py` | agent text → TTS frames, interruptions; played text, bot start/stop | 6 |
| `cortex_dialog/stt.py`, `tts.py`, `tests/fakes.py` | cortex-stt and uni-voices adapters | 7 |
| `harness/{clips,client,report,__main__}.py` | offline latency harness + gate | 8 |
| `cortex_dialog/pipeline.py`, `app.py`, `tests/fixtures/*.wav`, `tests/test_end_to_end.py` | pipeline factory, FastAPI `/health` + WS `/v1/session`, end-to-end test | 9 |
| `lib/cortex-dialog/README.md`; parent gitlink | docs, image smoke, PR/merge/release, pointer bump | 10 |
| `scripts/voice-turn-report.py`, `tests/voice_report/test_voice_turn_report.py` | legacy baseline metric; Pipecat `[voice-turn]` summary | 11 |
| `src/Cortex.Contained.Channels.Discord/VoiceEngineKind.cs`, `DiscordChannelOptions.cs`, `VoiceHandlerConfig.cs`; `src/Cortex.Contained.Bridge/Channels/DiscordChannelOptionsReader.cs`, `Tenants/TenantVoiceIds.cs`, `Tenants/TenantEndpoints.cs`, `Program.cs` | engine switch, options extraction, exclusive construction | 12 |
| `src/Cortex.Contained.Channels.Discord/Dialog/DialogMessages.cs`, `DialogSocket.cs`, `DialogClient.cs` | C# protocol, socket seam, send/receive loops | 13 |
| `Dialog/MicrophonePump.cs`, `Dialog/DialogAudioPlayer.cs`, `SharedAudioOutSink.cs` | microphone pump + silence clock, reply audio → Opus frames, shared sink | 14 |
| `VoiceAgentActions.cs`, `Dialog/VoiceTurnTelemetry.cs`, `DiscordVoiceHandler.cs` (BuildArbiterCallbacks body) | shared abort/commit actions; `[voice-turn]` | 15 |
| `IVoiceEngine.cs`, `Dialog/PipecatVoiceEngine.cs` | engine seam, context, factory; the Pipecat engine | 16 |
| `DiscordVoiceHandler.cs` | engine hooks (text, audio, session) | 17 |
| `docker-compose.yml`, `src/Cortex.Contained.Bridge/Speech/{IDialogComposeRunner,DialogReadinessProbe,DialogSidecarLifecycle}.cs`, `DockerComposeCommandRunner.cs`, `Program.cs`, `scripts/Self-Update.ps1`, `tests/deployment/test_build_options.py` | compose service, lifecycle + readiness, deploy pull | 18 |
| `docs/voice-dialog-engine.md`, `docs/self-update.md`, `CLAUDE.md` | docs | 19 |
| — | operational: deploy, offline gate, live check | 20 |

Task order: 1 → 2 → … → 10 (one submodule branch `feat/p0-dialog-engine`, merged in Task 10); 11 is independent; 12 → 13 → 14 → 15 → 16 → 17; 18 needs 10 (digest) and 12; 19 after 18; 20 last.

**Running the sidecar tests.** pipecat's dependencies (uvloop, native resampler) are Linux-first, so the sidecar suite runs in the same base image as production. From `lib\cortex-dialog` (PowerShell):

```powershell
function Invoke-DialogTests { docker run --rm -v "${PWD}:/w" -w /w -v cortex-dialog-pip:/root/.cache/pip python:3.12-slim sh -c "pip install -q --root-user-action=ignore -r requirements-dev.txt && python $($args -join ' ')" }
```

Every sidecar step below runs `Invoke-DialogTests -m pytest -q <files>` (the named volume caches wheels, so only the first run downloads). Define the function once per PowerShell session.

---

### Task 1 (cortex-dialog submodule): repository, submodule, scaffold, pins, CI and release

**Files (new repo `lib/cortex-dialog`):**
- Create: `version.json`, `.gitignore`, `.gitattributes`, `pytest.ini`, `requirements.txt`, `requirements-dev.txt`, `Dockerfile`, `.github/workflows/ci.yml`, `.github/workflows/release.yml`, `quality/baseline.json`, `cortex_dialog/__init__.py`, `harness/__init__.py`, `tests/__init__.py`, `scripts/__init__.py`
- Copy: `scripts/source_quality.py`, `scripts/version.py`, `tests/test_source_quality.py` from `lib/whisper-stt` (vendored identically, as the speech sidecars do)
- Test: `tests/test_build_pins.py`
- Parent: `.gitmodules`, `lib/cortex-dialog`

- [ ] **Step 1: Create the private repo and add it as a submodule on a feature branch**

```powershell
gh repo create yury-opolev/cortex-dialog --private --description "Pipecat dialog engine sidecar for Cortex Discord voice (CPU)" --add-readme
git submodule add https://github.com/yury-opolev/cortex-dialog.git lib/cortex-dialog
git -C lib\cortex-dialog checkout -b feat/p0-dialog-engine
```

Expected: `lib\cortex-dialog` contains the generated `README.md`; `git status` shows `.gitmodules` and `lib/cortex-dialog` staged.

- [ ] **Step 2: Write the failing pin test**

`lib/cortex-dialog/tests/test_build_pins.py`:

```python
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def requirement_lines():
    text = (ROOT / "requirements.txt").read_text(encoding="utf-8")
    return [line for line in text.splitlines() if line.strip() and not line.startswith("#")]


def test_every_runtime_dependency_is_pinned_and_pipecat_is_the_reviewed_release():
    lines = requirement_lines()
    assert "pipecat-ai[websocket]==1.19.0" in lines
    assert all("==" in line for line in lines)


def test_the_image_is_cpu_only():
    requirements = "\n".join(requirement_lines()).lower()
    dockerfile = (ROOT / "Dockerfile").read_text(encoding="utf-8")
    assert "onnxruntime==" in requirements
    assert not any(name in requirements for name in ("onnxruntime-gpu", "torch", "nvidia"))
    assert "FROM python:3.12-slim" in dockerfile and "cuda" not in dockerfile.lower()


def test_release_publishes_the_semver_image_to_ghcr():
    release = (ROOT / ".github" / "workflows" / "release.yml").read_text(encoding="utf-8")
    assert "images: ghcr.io/${{ github.repository_owner }}/cortex-dialog" in release
    assert "python scripts/version.py --build ${{ github.run_number }}" in release
    assert "python -m pytest -q" in release
```

- [ ] **Step 3: Run it to verify it fails**

```powershell
cd lib\cortex-dialog
New-Item -ItemType Directory -Force tests | Out-Null
Set-Content tests\__init__.py "" ; Set-Content requirements-dev.txt "pytest==9.2.0"
Invoke-DialogTests -m pytest -q tests/test_build_pins.py
```

Expected: `3 failed` (`FileNotFoundError: ... requirements.txt`).

- [ ] **Step 4: Write the scaffold**

`version.json`:

```json
{ "version": "0.1.0" }
```

`.gitignore`:

```text
__pycache__/
*.pyc
.venv/
.pytest_cache/
*.egg-info/
artifacts/
```

`.gitattributes`:

```text
# Force LF for files that run inside Linux containers, regardless of the host OS.
* text=auto eol=lf
*.sh text eol=lf
Dockerfile text eol=lf
*.py text eol=lf
*.wav binary
```

`pytest.ini`:

```ini
[pytest]
pythonpath = .
testpaths = tests
```

`requirements.txt` (the full set frozen from `pip freeze` in `python:3.12-slim` after `pip install 'pipecat-ai[websocket]==1.19.0' 'uvicorn[standard]==0.52.4'`; uvloop has no Windows build, hence the marker):

```text
# Runtime dependencies, frozen to the set validated for this image (python:3.12-slim, CPU only) so
# rebuilds cannot drift. pipecat-ai is the direct dependency; upgrade it deliberately and re-freeze
# (pip install 'pipecat-ai[websocket]==<new>' 'uvicorn[standard]==<new>' in a clean venv, pip freeze).
# onnxruntime is the CPU build: Silero VAD and Smart Turn v3 run on the CPU, no CUDA in this image.
aiofiles==25.1.0
aiohappyeyeballs==2.7.1
aiohttp==3.14.5
aiosignal==1.4.0
annotated-doc==0.0.7
annotated-types==0.8.0
anyio==4.16.0
attrs==26.1.0
cffi==2.1.1
click==8.5.1
docopt==0.6.2
docstring_parser==0.18.0
fastapi==0.168.3
flatbuffers==26.12.11
frozenlist==1.8.0
h11==0.16.0
httpcore2==2.18.1
httptools==0.9.0
httpx2==2.18.1
idna==3.22
jiter==0.21.0
loguru==0.7.3
loudness==0.2.0
Markdown==3.11.4
multidict==7.3.0
num2words==0.5.14
numpy==2.5.5
onnxruntime==1.32.0
openai==3.74.1
opentelemetry-api==1.46.2
packaging==26.4
pillow==13.0.0
pipecat-ai[websocket]==1.19.0
pipecat-resampler==0.4.0
propcache==0.5.4
protobuf==6.33.6
pycparser==3.12
pydantic==2.14.4
pydantic_core==2.50.5
python-dotenv==1.2.4
PyYAML==6.0.5
sentencex==1.0.38
sniffio==1.3.1
soundfile==0.13.1
starlette==1.11.2
truststore==0.10.5
typing-inspection==0.4.5
typing_extensions==4.16.0
uvicorn[standard]==0.52.4
uvloop==0.24.0; sys_platform != "win32"
watchfiles==1.3.0
websockets==17.4
yarl==1.25.1
```

`requirements-dev.txt`:

```text
-r requirements.txt
pytest==9.2.0
```

`Dockerfile`:

```dockerfile
# cortex-dialog: the Pipecat dialog engine for Cortex's Discord voice (CPU only).
# Silero VAD and Smart Turn v3 ship inside the pipecat-ai wheel and run on onnxruntime (CPU);
# speech recognition and synthesis stay in the cortex-stt and cortex-uni-voices GPU sidecars.
FROM python:3.12-slim

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    PIP_NO_CACHE_DIR=1

WORKDIR /app

COPY requirements.txt ./
RUN pip install --upgrade pip && pip install -r requirements.txt

COPY cortex_dialog/ ./cortex_dialog/
COPY harness/ ./harness/
COPY version.json ./

EXPOSE 8000

HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD python -c "import urllib.request,sys; \
        r=urllib.request.urlopen('http://localhost:8000/health'); \
        sys.exit(0 if r.status==200 else 1)" || exit 1

CMD ["uvicorn", "cortex_dialog.app:app", "--host", "0.0.0.0", "--port", "8000", "--timeout-graceful-shutdown", "5"]
```

`.github/workflows/ci.yml`:

```yaml
name: ci

# CPU-only test run: unit tests with fakes, plus the end-to-end test (real Silero VAD and Smart
# Turn v3 from the pipecat wheel, fake STT/TTS servers, the harness client as the Bridge).
on:
  push:
    branches: [main]
  pull_request:
  workflow_dispatch:

jobs:
  test:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v4
        with:
          fetch-depth: 0
      - uses: actions/setup-python@v5
        with:
          python-version: "3.12"
      - run: pip install -r requirements-dev.txt
      - name: Test source quality checker
        run: python -m unittest discover -s tests -p test_source_quality.py
      - name: Enforce source limits and baseline ratchet
        env:
          QUALITY_BASE: ${{ github.event.pull_request.base.sha }}
        run: |
          args=()
          if [ -n "$QUALITY_BASE" ]; then args+=(--base "$QUALITY_BASE"); fi
          python scripts/source_quality.py check "${args[@]}"
      - run: python -m pytest -q
```

`.github/workflows/release.yml`:

```yaml
name: release

# Build and publish the CPU image to GHCR. The build number bumps on every run
# (github.run_number), so the published version is 0.1.<run_number>, also tagged 0.1 and latest.
# Cortex (docker-compose.yml, service `dialog`) pins one release by digest.
on:
  push:
    branches: [main]
    tags: ["v*"]
  workflow_dispatch:

jobs:
  image:
    runs-on: ubuntu-latest
    permissions:
      contents: read
      packages: write
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-python@v5
        with:
          python-version: "3.12"
      - name: Gate on tests and source quality before publishing
        run: |
          pip install -r requirements-dev.txt
          python -m unittest discover -s tests -p test_source_quality.py
          python scripts/source_quality.py check
          python -m pytest -q

      - name: Compute version
        id: ver
        run: echo "version=$(python scripts/version.py --build ${{ github.run_number }})" >> "$GITHUB_OUTPUT"

      - name: Log in to GHCR
        uses: docker/login-action@v3
        with:
          registry: ghcr.io
          username: ${{ github.actor }}
          password: ${{ secrets.GITHUB_TOKEN }}

      - name: Image metadata
        id: meta
        uses: docker/metadata-action@v5
        with:
          images: ghcr.io/${{ github.repository_owner }}/cortex-dialog
          tags: |
            type=raw,value=${{ steps.ver.outputs.version }}
            type=raw,value=0.1
            type=raw,value=latest

      - name: Build and push
        uses: docker/build-push-action@v6
        with:
          context: .
          push: true
          tags: ${{ steps.meta.outputs.tags }}
          labels: ${{ steps.meta.outputs.labels }}
```

`quality/baseline.json`:

```json
{}
```

Empty package markers and the vendored checker:

```powershell
New-Item -ItemType Directory -Force cortex_dialog, harness, scripts, quality | Out-Null
foreach ($f in 'cortex_dialog\__init__.py', 'harness\__init__.py', 'scripts\__init__.py', 'tests\__init__.py') { Set-Content $f "" }
Copy-Item ..\whisper-stt\scripts\source_quality.py scripts\
Copy-Item ..\whisper-stt\scripts\version.py scripts\
Copy-Item ..\whisper-stt\tests\test_source_quality.py tests\
```

- [ ] **Step 5: Run the tests and the quality check**

```powershell
Invoke-DialogTests -m pytest -q
Invoke-DialogTests scripts/source_quality.py check
```

Expected: `... passed` (the pin tests and the vendored checker's tests); `Source quality: ... 0 errors.`

- [ ] **Step 6: Commit (submodule) and record the submodule (parent)**

```powershell
git add -A
git commit -m "chore: scaffold cortex-dialog (pins, CI, release, source quality)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
cd ..\..
git add .gitmodules lib/cortex-dialog
git commit -m "chore(dialog): add the cortex-dialog submodule" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

The parent pointer is bumped to the merged commit in Task 10.

---

### Task 2 (cortex-dialog): protocol, language and configuration

**Files:**
- Create: `cortex_dialog/protocol.py`, `cortex_dialog/language.py`, `cortex_dialog/config.py`
- Test: `tests/test_protocol.py`, `tests/test_config.py`

- [ ] **Step 1: Write the failing tests**

`tests/test_protocol.py`:

```python
import json
from dataclasses import fields

from cortex_dialog import protocol
from cortex_dialog.protocol import AgentText, BotStoppedSpeaking, SessionEnd, UserTurn


def test_messages_serialize_with_the_type_first_and_camel_case_fields():
    message = UserTurn("t1", "hello", "en", False, 1200, 350, 280)
    text = message.to_json()
    assert text.startswith('{"type":"user_turn",')
    assert json.loads(text) == {"type": "user_turn", "turnId": "t1", "text": "hello", "language": "en",
                                "preemptive": False, "audioMs": 1200, "eosToTurnMs": 350, "sttMs": 280}


def test_parse_reads_camel_case_and_applies_defaults():
    assert protocol.parse('{"type":"agent_text","turnId":"t1","delta":"Hi"}') == AgentText("t1", "Hi")
    assert protocol.parse('{"type":"bot_stopped_speaking"}') == BotStoppedSpeaking(None, "", False)
    assert protocol.parse('{"type":"session_end"}') == SessionEnd()


def test_parse_ignores_extra_fields():
    assert protocol.parse('{"type":"agent_text","turnId":"t1","delta":"Hi","extra":1}') == AgentText("t1", "Hi")


def test_parse_rejects_unknown_malformed_and_incomplete_messages():
    for text in ('{"type":"nope"}', "not json", "[1,2]", '{"type":"agent_text","turnId":"t1"}', "null"):
        assert protocol.parse(text) is None


def test_every_message_round_trips():
    for cls in protocol.MESSAGE_TYPES.values():
        values = {item.name: f"{item.name}-value" for item in fields(cls)}
        message = cls(**values)
        assert protocol.parse(message.to_json()) == message
```

`tests/test_config.py`:

```python
from cortex_dialog.config import DialogConfig
from cortex_dialog.language import detect_language


def test_defaults_point_at_the_compose_services():
    config = DialogConfig.from_env({})
    assert (config.stt_url, config.tts_url) == ("http://stt:8000", "http://uni-voices:8000")
    assert (config.in_sample_rate, config.out_sample_rate, config.silence_cap_secs) == (16000, 48000, 3.0)


def test_environment_overrides_are_typed_and_urls_lose_the_trailing_slash():
    config = DialogConfig.from_env({"DIALOG_STT_URL": "http://127.0.0.1:5300/", "DIALOG_OUT_SAMPLE_RATE": "24000",
                                    "DIALOG_SILENCE_CAP_SECS": "2.5", "DIALOG_TTS_URL": " "})
    assert config.stt_url == "http://127.0.0.1:5300"
    assert config.out_sample_rate == 24000 and config.silence_cap_secs == 2.5
    assert config.tts_url == "http://uni-voices:8000"


def test_voice_for_routes_russian_and_falls_back_to_english():
    config = DialogConfig()
    assert config.voice_for("ru") == ("silero-v5-russian", "kseniya")
    assert config.voice_for("en") == ("kokoro", "af_heart")
    assert config.voice_for("de") == ("kokoro", "af_heart")


def test_detect_language_by_script():
    assert detect_language("Запиши подход, пожалуйста.") == "ru"
    assert detect_language("Log the set, please.") == "en"
    assert detect_language("OK, запиши") == "ru"
    assert detect_language("12345 ...") == "en"
```

- [ ] **Step 2: Run them to verify they fail**

Run (in `lib\cortex-dialog`): `Invoke-DialogTests -m pytest -q tests/test_protocol.py tests/test_config.py`
Expected: collection errors, `ModuleNotFoundError: No module named 'cortex_dialog.protocol'`.

- [ ] **Step 3: Implement**

`cortex_dialog/protocol.py`:

```python
"""Bridge <-> cortex-dialog control protocol: JSON text frames with a leading "type".

Binary frames carry PCM and are not handled here. Field names are snake_case in Python and
camelCase on the wire. Every message type of the design (spec section 5) is defined, including
the ones P0 does not act on yet, so both sides share one vocabulary from the start.
"""
import json
from dataclasses import dataclass, fields
from typing import ClassVar


def camel(name):
    head, *rest = name.split("_")
    return head + "".join(part.title() for part in rest)


@dataclass(frozen=True)
class Message:
    type: ClassVar[str] = ""

    def to_dict(self):
        body = {"type": self.type}
        body.update({camel(item.name): getattr(self, item.name) for item in fields(self)})
        return body

    def to_json(self):
        return json.dumps(self.to_dict(), ensure_ascii=False, separators=(",", ":"))


@dataclass(frozen=True)
class SessionStart(Message):
    type: ClassVar[str] = "session_start"
    session_id: str
    language: str | None = None


@dataclass(frozen=True)
class SessionEnd(Message):
    type: ClassVar[str] = "session_end"


@dataclass(frozen=True)
class UserStartedSpeaking(Message):
    type: ClassVar[str] = "user_started_speaking"


@dataclass(frozen=True)
class UserStoppedSpeaking(Message):
    type: ClassVar[str] = "user_stopped_speaking"


@dataclass(frozen=True)
class UserTurn(Message):
    type: ClassVar[str] = "user_turn"
    turn_id: str
    text: str
    language: str
    preemptive: bool = False
    audio_ms: int = 0
    eos_to_turn_ms: int = 0
    stt_ms: int = 0


@dataclass(frozen=True)
class TurnConfirmed(Message):
    type: ClassVar[str] = "turn_confirmed"
    turn_id: str
    text: str


@dataclass(frozen=True)
class TurnResumed(Message):
    type: ClassVar[str] = "turn_resumed"
    turn_id: str


@dataclass(frozen=True)
class AgentText(Message):
    type: ClassVar[str] = "agent_text"
    turn_id: str
    delta: str


@dataclass(frozen=True)
class AgentDone(Message):
    type: ClassVar[str] = "agent_done"
    turn_id: str


@dataclass(frozen=True)
class AgentToolStarted(Message):
    type: ClassVar[str] = "agent_tool_started"
    turn_id: str


@dataclass(frozen=True)
class BotStartedSpeaking(Message):
    type: ClassVar[str] = "bot_started_speaking"
    turn_id: str | None = None


@dataclass(frozen=True)
class BotStoppedSpeaking(Message):
    type: ClassVar[str] = "bot_stopped_speaking"
    turn_id: str | None = None
    played_text: str = ""
    interrupted: bool = False


@dataclass(frozen=True)
class Interrupted(Message):
    type: ClassVar[str] = "interrupted"
    turn_id: str
    played_text: str = ""


@dataclass(frozen=True)
class Speak(Message):
    type: ClassVar[str] = "speak"
    id: str
    text: str
    language: str | None = None


@dataclass(frozen=True)
class Cancel(Message):
    type: ClassVar[str] = "cancel"
    turn_id: str


MESSAGE_TYPES = {cls.type: cls for cls in (
    SessionStart, SessionEnd, UserStartedSpeaking, UserStoppedSpeaking, UserTurn, TurnConfirmed,
    TurnResumed, AgentText, AgentDone, AgentToolStarted, BotStartedSpeaking, BotStoppedSpeaking,
    Interrupted, Speak, Cancel)}


def parse(text):
    """One JSON text frame -> its message, or None for anything malformed or unknown."""
    try:
        body = json.loads(text)
    except (TypeError, ValueError):
        return None
    if not isinstance(body, dict):
        return None
    cls = MESSAGE_TYPES.get(body.get("type"))
    if cls is None:
        return None
    values = {item.name: body[camel(item.name)] for item in fields(cls) if camel(item.name) in body}
    try:
        return cls(**values)
    except TypeError:
        return None
```

`cortex_dialog/language.py`:

```python
"""Reply/turn language from the script: Cyrillic letters mean Russian, anything else English."""


def detect_language(text, default="en"):
    letters = [char for char in text if char.isalpha()]
    if not letters:
        return default
    cyrillic = sum(1 for char in letters if "\u0400" <= char <= "\u04ff")
    return "ru" if cyrillic * 2 >= len(letters) else "en"
```

`cortex_dialog/config.py`:

```python
"""Runtime configuration from environment variables. The sidecar holds no secrets."""
import os
from dataclasses import dataclass, fields


@dataclass(frozen=True)
class DialogConfig:
    stt_url: str = "http://stt:8000"
    tts_url: str = "http://uni-voices:8000"
    tts_voice_en: str = "kokoro:af_heart"
    tts_voice_ru: str = "silero-v5-russian:kseniya"
    in_sample_rate: int = 16000
    out_sample_rate: int = 48000
    vad_confidence: float = 0.7
    vad_start_secs: float = 0.2
    vad_stop_secs: float = 0.2
    silence_cap_secs: float = 3.0
    stt_timeout_secs: float = 10.0
    tts_timeout_secs: float = 30.0

    @classmethod
    def from_env(cls, env=None):
        """Every field is overridable as DIALOG_<FIELD NAME IN CAPITALS>, e.g. DIALOG_STT_URL."""
        env = os.environ if env is None else env
        values = {}
        for item in fields(cls):
            raw = env.get(f"DIALOG_{item.name.upper()}")
            if raw is not None and raw.strip():
                values[item.name] = type(item.default)(raw.strip())
        config = cls(**values)
        return cls(**{**values, "stt_url": config.stt_url.rstrip("/"), "tts_url": config.tts_url.rstrip("/")})

    def voice_for(self, language):
        """(engine, voice) of the uni-voices voice for a language; English for anything else."""
        engine, _, voice = (self.tts_voice_ru if language == "ru" else self.tts_voice_en).partition(":")
        return engine, voice
```

- [ ] **Step 4: Run the tests**

Run: `Invoke-DialogTests -m pytest -q tests/test_protocol.py tests/test_config.py`
Expected: `9 passed`.

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog tests
git commit -m "feat: control protocol, script language detection and env configuration" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 3 (cortex-dialog): wire serializer

**Files:**
- Create: `cortex_dialog/serializer.py`
- Test: `tests/test_serializer.py`

- [ ] **Step 1: Write the failing test**

`tests/test_serializer.py`:

```python
import asyncio
import json

from pipecat.frames.frames import (
    InputAudioRawFrame,
    InputTransportMessageFrame,
    OutputAudioRawFrame,
    OutputTransportMessageUrgentFrame,
    TTSTextFrame,
)

from cortex_dialog.protocol import AgentDone
from cortex_dialog.serializer import DialogSerializer


def run(coroutine):
    return asyncio.run(coroutine)


def test_binary_frames_are_16k_mono_microphone_audio():
    frames = run(DialogSerializer(16000).deserialize(b"\x01\x00" * 320))
    assert len(frames) == 1 and isinstance(frames[0], InputAudioRawFrame)
    assert (frames[0].sample_rate, frames[0].num_channels, len(frames[0].audio)) == (16000, 1, 640)


def test_text_frames_become_parsed_protocol_messages():
    frames = run(DialogSerializer().deserialize('{"type":"agent_done","turnId":"t1"}'))
    assert len(frames) == 1 and isinstance(frames[0], InputTransportMessageFrame)
    assert frames[0].message == AgentDone("t1")


def test_unknown_text_frames_are_dropped():
    assert run(DialogSerializer().deserialize('{"type":"whatever"}')) == []


def test_output_audio_is_sent_as_raw_pcm():
    frame = OutputAudioRawFrame(audio=b"\x02\x00" * 960, sample_rate=48000, num_channels=1)
    assert run(DialogSerializer().serialize(frame)) == [b"\x02\x00" * 960]


def test_transport_messages_are_sent_as_json_and_other_frames_not_at_all():
    message = OutputTransportMessageUrgentFrame(message={"type": "interrupted", "turnId": "t1", "playedText": "Hi"})
    payload = run(DialogSerializer().serialize(message))
    assert [json.loads(item) for item in payload] == [{"type": "interrupted", "turnId": "t1", "playedText": "Hi"}]
    assert run(DialogSerializer().serialize(TTSTextFrame("Hi", text_type="sentence"))) == []
```

- [ ] **Step 2: Run it to verify it fails**

Run: `Invoke-DialogTests -m pytest -q tests/test_serializer.py`
Expected: `ModuleNotFoundError: No module named 'cortex_dialog.serializer'`.

- [ ] **Step 3: Implement**

`cortex_dialog/serializer.py`:

```python
"""Wire format: binary frames are mono s16le PCM, text frames are protocol JSON."""
import json

from pipecat.frames.frames import (
    InputAudioRawFrame,
    InputTransportMessageFrame,
    OutputAudioRawFrame,
    OutputTransportMessageFrame,
    OutputTransportMessageUrgentFrame,
)
from pipecat.serializers.base_serializer import FrameSerializer

from cortex_dialog import protocol


class DialogSerializer(FrameSerializer):
    """Inbound PCM is the Bridge's 16 kHz mono microphone; outbound PCM is the output rate."""

    def __init__(self, in_sample_rate=16000):
        super().__init__()
        self._in_sample_rate = in_sample_rate

    async def serialize(self, frame):
        if isinstance(frame, OutputAudioRawFrame):
            return [frame.audio]
        if isinstance(frame, (OutputTransportMessageFrame, OutputTransportMessageUrgentFrame)):
            return [json.dumps(frame.message, ensure_ascii=False, separators=(",", ":"))]
        return []

    async def deserialize(self, data):
        if isinstance(data, bytes):
            return [InputAudioRawFrame(audio=data, sample_rate=self._in_sample_rate, num_channels=1)]
        message = protocol.parse(data)
        return [InputTransportMessageFrame(message=message)] if message is not None else []
```

- [ ] **Step 4: Run the test**

Run: `Invoke-DialogTests -m pytest -q tests/test_serializer.py`
Expected: `5 passed`.

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/serializer.py tests/test_serializer.py
git commit -m "feat: serializer for PCM and protocol frames" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 4 (cortex-dialog): turn tracker

**Files:**
- Create: `cortex_dialog/turns.py`
- Test: `tests/test_turns.py`

- [ ] **Step 1: Write the failing test**

`tests/test_turns.py`:

```python
from cortex_dialog.protocol import BotStartedSpeaking, BotStoppedSpeaking, Interrupted, UserTurn
from cortex_dialog.turns import TurnTracker


class Clock:
    def __init__(self):
        self.now = 100.0

    def __call__(self):
        return self.now


def tracker_with_turn(clock):
    tracker = TurnTracker(clock=clock, new_id=lambda: "t1")
    clock.now = 100.4
    message = tracker.begin("Log a set.", "en", audio_ms=900, eos_at=100.0, stt_ms=250)
    return tracker, message


def test_begin_reports_the_turn_with_its_time_since_end_of_speech():
    _, message = tracker_with_turn(Clock())
    assert message == UserTurn("t1", "Log a set.", "en", False, 900, 400, 250)


def test_only_the_active_turn_is_accepted():
    tracker, _ = tracker_with_turn(Clock())
    assert tracker.accepts("t1")
    assert not tracker.accepts("t0") and not tracker.accepts(None)


def test_a_reply_ends_when_the_agent_is_done_and_playback_stopped():
    clock = Clock()
    tracker, _ = tracker_with_turn(clock)
    tracker.agent_text()
    clock.now = 101.2
    assert tracker.bot_started() == BotStartedSpeaking("t1")
    tracker.on_played("Logged.")
    assert tracker.agent_done() is None
    message, record = tracker.bot_stopped()
    assert message == BotStoppedSpeaking("t1", "Logged.", False)
    assert record.log_line() == ("[dialog-turn] turn=t1 audioMs=900 sttMs=250 eosToTurnMs=400 "
                                 "firstAudioMs=1200 interrupted=false playedChars=7")
    assert tracker.active_turn_id is None


def test_a_reply_without_text_ends_at_agent_done():
    tracker, _ = tracker_with_turn(Clock())
    record = tracker.agent_done()
    assert record is not None and record.first_audio_ms == -1
    assert tracker.active_turn_id is None


def test_playback_stopping_between_tool_rounds_does_not_end_the_turn():
    tracker, _ = tracker_with_turn(Clock())
    tracker.agent_text()
    tracker.bot_started()
    _, record = tracker.bot_stopped()
    assert record is None and tracker.accepts("t1")


def test_interrupt_reports_what_was_played_and_ends_the_turn():
    tracker, _ = tracker_with_turn(Clock())
    tracker.on_played("First sentence.")
    tracker.on_played("Second one.")
    message, record = tracker.interrupt()
    assert message == Interrupted("t1", "First sentence. Second one.")
    assert record.interrupted and tracker.active_turn_id is None


def test_interrupt_without_an_active_turn_reports_nothing():
    tracker = TurnTracker()
    assert tracker.interrupt() == (None, None)
    assert tracker.bot_started() == BotStartedSpeaking(None)


def test_cancel_ends_only_the_matching_turn():
    tracker, _ = tracker_with_turn(Clock())
    assert tracker.cancel("t0") is None and tracker.accepts("t1")
    assert tracker.cancel("t1").interrupted and tracker.active_turn_id is None
```

- [ ] **Step 2: Run it to verify it fails**

Run: `Invoke-DialogTests -m pytest -q tests/test_turns.py`
Expected: `ModuleNotFoundError: No module named 'cortex_dialog.turns'`.

- [ ] **Step 3: Implement**

`cortex_dialog/turns.py`:

```python
"""Per-session turn bookkeeping: the active agent turn, what of it was played, and its timings.

Pure (no Pipecat): the processors feed it events and send the messages it returns. A turn is
active from its `user_turn` until the agent is done and the bot stopped speaking (or the agent
finished without any text), or until it is interrupted or cancelled. Messages for any other
turn id are stale and dropped.
"""
import secrets
import time
from dataclasses import dataclass, field

from cortex_dialog.protocol import BotStartedSpeaking, BotStoppedSpeaking, Interrupted, UserTurn


@dataclass(frozen=True)
class TurnRecord:
    turn_id: str
    audio_ms: int
    stt_ms: int
    eos_to_turn_ms: int
    first_audio_ms: int
    interrupted: bool
    played_chars: int

    def log_line(self):
        """Content-free per-turn timing line; every ...Ms is measured from the end of speech."""
        return (f"[dialog-turn] turn={self.turn_id} audioMs={self.audio_ms} sttMs={self.stt_ms} "
                f"eosToTurnMs={self.eos_to_turn_ms} firstAudioMs={self.first_audio_ms} "
                f"interrupted={str(self.interrupted).lower()} playedChars={self.played_chars}")


@dataclass
class _Turn:
    turn_id: str
    audio_ms: int
    stt_ms: int
    eos_at: float
    eos_to_turn_ms: int
    first_audio_at: float | None = None
    text_seen: bool = False
    agent_done: bool = False
    bot_speaking: bool = False
    played: list[str] = field(default_factory=list)

    def played_text(self):
        return " ".join(part for part in self.played if part)


class TurnTracker:
    def __init__(self, clock=time.time, new_id=lambda: secrets.token_hex(4)):
        self._clock = clock
        self._new_id = new_id
        self._turn = None

    @property
    def active_turn_id(self):
        return self._turn.turn_id if self._turn else None

    def accepts(self, turn_id):
        return self._turn is not None and turn_id == self._turn.turn_id

    def begin(self, text, language, audio_ms, eos_at, stt_ms):
        """A user turn was decided: it becomes the active turn (any earlier one is dropped)."""
        eos_to_turn_ms = max(0, round((self._clock() - eos_at) * 1000))
        self._turn = _Turn(self._new_id(), audio_ms, stt_ms, eos_at, eos_to_turn_ms)
        return UserTurn(self._turn.turn_id, text, language, False, audio_ms, eos_to_turn_ms, stt_ms)

    def agent_text(self):
        self._turn.text_seen = True

    def agent_done(self):
        """The agent finished; a reply without any text ends the turn right away."""
        self._turn.agent_done = True
        if not self._turn.text_seen and not self._turn.bot_speaking:
            return self._finish(interrupted=False)
        return None

    def on_played(self, text):
        if self._turn is not None and text.strip():
            self._turn.played.append(text.strip())

    def bot_started(self):
        if self._turn is None:
            return BotStartedSpeaking(None)
        self._turn.bot_speaking = True
        if self._turn.first_audio_at is None:
            self._turn.first_audio_at = self._clock()
        return BotStartedSpeaking(self._turn.turn_id)

    def bot_stopped(self):
        """Returns the bot_stopped_speaking message and, when the reply is complete, the record."""
        if self._turn is None:
            return BotStoppedSpeaking(None), None
        self._turn.bot_speaking = False
        message = BotStoppedSpeaking(self._turn.turn_id, self._turn.played_text(), False)
        record = self._finish(interrupted=False) if self._turn.agent_done else None
        return message, record

    def interrupt(self):
        """The user took the floor: an active turn is interrupted with what was played of it."""
        if self._turn is None:
            return None, None
        message = Interrupted(self._turn.turn_id, self._turn.played_text())
        return message, self._finish(interrupted=True)

    def cancel(self, turn_id):
        """A Bridge-side abort of the active turn; nothing is reported back."""
        return self._finish(interrupted=True) if self.accepts(turn_id) else None

    def _finish(self, interrupted):
        turn, self._turn = self._turn, None
        first_audio_ms = -1
        if turn.first_audio_at is not None:
            first_audio_ms = max(0, round((turn.first_audio_at - turn.eos_at) * 1000))
        return TurnRecord(turn.turn_id, turn.audio_ms, turn.stt_ms, turn.eos_to_turn_ms,
                          first_audio_ms, interrupted, len(turn.played_text()))
```

- [ ] **Step 4: Run the test**

Run: `Invoke-DialogTests -m pytest -q tests/test_turns.py`
Expected: `8 passed`.

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/turns.py tests/test_turns.py
git commit -m "feat: turn tracker with stale-turn filtering and a per-turn timing line" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 5 (cortex-dialog): outbox, transcript collector and user-turn emitter

**Files:**
- Create: `cortex_dialog/outbox.py`, `cortex_dialog/user_turns.py`
- Test: `tests/test_user_turns.py`

- [ ] **Step 1: Write the failing test**

`tests/test_user_turns.py`:

```python
import asyncio

import pytest

from pipecat.frames.frames import TranscriptionFrame, VADUserStartedSpeakingFrame, VADUserStoppedSpeakingFrame
from pipecat.tests.utils import run_test

from cortex_dialog.protocol import UserStartedSpeaking, UserStoppedSpeaking, UserTurn
from cortex_dialog.turns import TurnTracker
from cortex_dialog.user_turns import CollectedTurn, TranscriptCollector, UserTurnEmitter


class RecordingOutbox:
    def __init__(self):
        self.sent = []

    async def send(self, message):
        self.sent.append(message)


def transcript(text, stt_ms):
    return TranscriptionFrame(text, "", "2026-12-21T00:00:00Z", result={"sttMs": stt_ms})


def test_collector_joins_the_segments_of_a_turn_and_forwards_every_frame():
    collector = TranscriptCollector()
    frames = [VADUserStartedSpeakingFrame(start_secs=0.2, timestamp=10.2), transcript("Log three sets", 300),
              VADUserStoppedSpeakingFrame(stop_secs=0.2, timestamp=11.4),
              VADUserStartedSpeakingFrame(start_secs=0.2, timestamp=11.7), transcript("of ten.", 200),
              VADUserStoppedSpeakingFrame(stop_secs=0.2, timestamp=12.4)]
    down, _ = asyncio.run(run_test(collector, frames_to_send=frames))
    assert len(down) == 6
    turn = collector.take()
    assert (turn.text, turn.audio_ms, turn.stt_ms) == ("Log three sets of ten.", 1200 + 700, 200)
    assert turn.eos_at == pytest.approx(12.2)
    assert collector.take() is None


class FakeCollector:
    def __init__(self, turn):
        self.turn = turn

    def take(self):
        return self.turn


class FakeTurnProcessor:
    def __init__(self):
        self.handlers = {}

    def add_event_handler(self, name, handler):
        self.handlers[name] = handler

    def fire(self, name):
        asyncio.run(self.handlers[name](self, None))


def attached(collector, tracker, outbox):
    processor = FakeTurnProcessor()
    UserTurnEmitter(collector, tracker, outbox).attach(processor)
    return processor


def test_emitter_reports_the_turn_with_its_language_and_timings():
    outbox = RecordingOutbox()
    tracker = TurnTracker(clock=lambda: 12.6, new_id=lambda: "t1")
    processor = attached(FakeCollector(CollectedTurn("Запиши подход.", 1500, 12.2, 300)), tracker, outbox)
    processor.fire("on_user_turn_started")
    processor.fire("on_user_turn_stopped")
    assert outbox.sent == [UserStartedSpeaking(), UserStoppedSpeaking(),
                           UserTurn("t1", "Запиши подход.", "ru", False, 1500, 400, 300)]
    assert tracker.accepts("t1")


def test_emitter_sends_no_turn_without_a_transcript():
    outbox = RecordingOutbox()
    attached(FakeCollector(None), TurnTracker(), outbox).fire("on_user_turn_stopped")
    assert outbox.sent == [UserStoppedSpeaking()]
```

- [ ] **Step 2: Run it to verify it fails**

Run: `Invoke-DialogTests -m pytest -q tests/test_user_turns.py`
Expected: `ModuleNotFoundError: No module named 'cortex_dialog.user_turns'`.

- [ ] **Step 3: Implement**

`cortex_dialog/outbox.py`:

```python
"""Sends protocol messages to the Bridge through the pipeline's output transport."""
from pipecat.frames.frames import OutputTransportMessageUrgentFrame


class Outbox:
    """Bound to the session's worker once it exists; messages are queued at the pipeline start
    and, being system frames, reach the output transport (and the serializer) right away."""

    def __init__(self):
        self._worker = None

    def bind(self, worker):
        self._worker = worker

    async def send(self, message):
        if self._worker is not None:
            await self._worker.queue_frame(OutputTransportMessageUrgentFrame(message=message.to_dict()))
```

`cortex_dialog/user_turns.py`:

```python
"""The user's side of a turn: collect its transcripts, then report it as `user_turn`.

Segmented STT transcribes each VAD speech segment separately, and no Pipecat frame carries
the whole turn's transcript outside the LLM aggregator, so the collector (placed between the
STT service and the UserTurnProcessor) gathers the segments and the emitter, hooked to the
UserTurnProcessor's events, sends them as one `user_turn` when the turn is decided.
"""
import time
from dataclasses import dataclass

from loguru import logger
from pipecat.frames.frames import TranscriptionFrame, VADUserStartedSpeakingFrame, VADUserStoppedSpeakingFrame
from pipecat.processors.frame_processor import FrameProcessor

from cortex_dialog.language import detect_language
from cortex_dialog.protocol import UserStartedSpeaking, UserStoppedSpeaking


@dataclass(frozen=True)
class CollectedTurn:
    text: str
    audio_ms: int
    eos_at: float
    stt_ms: int


class TranscriptCollector(FrameProcessor):
    def __init__(self, clock=time.time, **kwargs):
        super().__init__(**kwargs)
        self._clock = clock
        self._parts = []
        self._audio_ms = 0
        self._speech_started_at = None
        self._eos_at = None
        self._stt_ms = 0

    async def process_frame(self, frame, direction):
        await super().process_frame(frame, direction)
        if isinstance(frame, VADUserStartedSpeakingFrame):
            self._speech_started_at = frame.timestamp - frame.start_secs
        elif isinstance(frame, VADUserStoppedSpeakingFrame):
            self._on_speech_stopped(frame.timestamp - frame.stop_secs)
        elif isinstance(frame, TranscriptionFrame) and frame.text.strip():
            self._parts.append(frame.text.strip())
            if isinstance(frame.result, dict):
                self._stt_ms = int(frame.result.get("sttMs", 0))
        await self.push_frame(frame, direction)

    def _on_speech_stopped(self, eos_at):
        if self._speech_started_at is not None:
            self._audio_ms += max(0, round((eos_at - self._speech_started_at) * 1000))
        self._speech_started_at = None
        self._eos_at = eos_at

    def take(self):
        """The turn collected so far (and a reset), or None when nothing was transcribed."""
        text = " ".join(self._parts)
        turn = CollectedTurn(text, self._audio_ms, self._eos_at or self._clock(), self._stt_ms) if text else None
        self._parts, self._audio_ms, self._stt_ms = [], 0, 0
        return turn


class UserTurnEmitter:
    def __init__(self, collector, tracker, outbox):
        self._collector = collector
        self._tracker = tracker
        self._outbox = outbox

    def attach(self, user_turn_processor):
        user_turn_processor.add_event_handler("on_user_turn_started", self._on_started)
        user_turn_processor.add_event_handler("on_user_turn_stopped", self._on_stopped)

    async def _on_started(self, processor, strategy):
        await self._outbox.send(UserStartedSpeaking())

    async def _on_stopped(self, processor, strategy):
        await self._outbox.send(UserStoppedSpeaking())
        turn = self._collector.take()
        if turn is None:
            logger.info("[dialog] user turn ended without a transcript; not sent")
            return
        message = self._tracker.begin(turn.text, detect_language(turn.text), turn.audio_ms, turn.eos_at, turn.stt_ms)
        await self._outbox.send(message)
```

- [ ] **Step 4: Run the test**

Run: `Invoke-DialogTests -m pytest -q tests/test_user_turns.py`
Expected: `3 passed`.

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/outbox.py cortex_dialog/user_turns.py tests/test_user_turns.py
git commit -m "feat: collect segment transcripts and emit user_turn on turn stop" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 6 (cortex-dialog): agent bridge and playback tracker

**Files:**
- Create: `cortex_dialog/agent_bridge.py`, `cortex_dialog/playback.py`
- Test: `tests/test_agent_bridge.py`

- [ ] **Step 1: Write the failing test**

`tests/test_agent_bridge.py` (the `SleepFrame` matters: a `BotStoppedSpeakingFrame` is a system frame and would otherwise overtake the `TTSTextFrame` in the processor's queue; in the real pipeline the text frame is released by the output transport before the stop):

```python
import asyncio

from pipecat.frames.frames import (
    BotStartedSpeakingFrame,
    BotStoppedSpeakingFrame,
    InputTransportMessageFrame,
    InterruptionFrame,
    LLMFullResponseEndFrame,
    LLMFullResponseStartFrame,
    LLMTextFrame,
    TTSTextFrame,
)
from pipecat.tests.utils import SleepFrame, run_test

from cortex_dialog.agent_bridge import AgentBridge
from cortex_dialog.playback import PlaybackTracker
from cortex_dialog.protocol import (
    AgentDone,
    AgentText,
    AgentToolStarted,
    BotStartedSpeaking,
    BotStoppedSpeaking,
    Cancel,
    Interrupted,
)
from cortex_dialog.turns import TurnTracker


class RecordingOutbox:
    def __init__(self):
        self.sent = []

    async def send(self, message):
        self.sent.append(message)


def active_tracker():
    tracker = TurnTracker(new_id=lambda: "t1")
    tracker.begin("Log a set.", "en", 800, 0.0, 200)
    return tracker


def message(body):
    return InputTransportMessageFrame(message=body)


def run_bridge(tracker, frames):
    outbox = RecordingOutbox()
    down, _ = asyncio.run(run_test(AgentBridge(tracker, outbox), frames_to_send=frames))
    return down, outbox.sent


def test_agent_text_becomes_one_response_for_tts():
    down, _ = run_bridge(active_tracker(), [message(AgentText("t1", "Logged ")), message(AgentText("t1", "it.")),
                                            message(AgentDone("t1"))])
    assert [type(frame) for frame in down] == [LLMFullResponseStartFrame, LLMTextFrame, LLMTextFrame,
                                              LLMFullResponseEndFrame]
    assert [frame.text for frame in down if isinstance(frame, LLMTextFrame)] == ["Logged ", "it."]


def test_a_tool_round_closes_the_response_and_the_next_text_opens_another():
    down, _ = run_bridge(active_tracker(), [message(AgentText("t1", "One moment")), message(AgentToolStarted("t1")),
                                            message(AgentText("t1", "Done."))])
    assert [type(frame) for frame in down] == [LLMFullResponseStartFrame, LLMTextFrame, LLMFullResponseEndFrame,
                                              LLMFullResponseStartFrame, LLMTextFrame]


def test_text_for_another_turn_is_dropped():
    down, _ = run_bridge(active_tracker(), [message(AgentText("t0", "Stale."))])
    assert down == []


def test_an_interruption_during_a_turn_reports_what_was_played():
    tracker = active_tracker()
    tracker.on_played("Logged.")
    down, sent = run_bridge(tracker, [InterruptionFrame()])
    assert sent == [Interrupted("t1", "Logged.")]
    assert any(isinstance(frame, InterruptionFrame) for frame in down)
    assert tracker.active_turn_id is None


def test_an_interruption_without_a_turn_is_only_forwarded():
    down, sent = run_bridge(TurnTracker(), [InterruptionFrame()])
    assert sent == [] and any(isinstance(frame, InterruptionFrame) for frame in down)


def test_cancel_ends_the_turn_and_stops_playback():
    tracker = active_tracker()
    down, sent = run_bridge(tracker, [message(Cancel("t1"))])
    assert tracker.active_turn_id is None and sent == []
    assert any(isinstance(frame, InterruptionFrame) for frame in down)


def test_playback_tracker_reports_start_stop_and_the_played_text():
    tracker, outbox = active_tracker(), RecordingOutbox()
    tracker.agent_text()
    frames = [BotStartedSpeakingFrame(), TTSTextFrame("Logged.", text_type="sentence"), SleepFrame(sleep=0.1),
              BotStoppedSpeakingFrame()]
    asyncio.run(run_test(PlaybackTracker(tracker, outbox), frames_to_send=frames))
    assert outbox.sent == [BotStartedSpeaking("t1"), BotStoppedSpeaking("t1", "Logged.", False)]
```

- [ ] **Step 2: Run it to verify it fails**

Run: `Invoke-DialogTests -m pytest -q tests/test_agent_bridge.py`
Expected: `ModuleNotFoundError: No module named 'cortex_dialog.agent_bridge'`.

- [ ] **Step 3: Implement**

`cortex_dialog/agent_bridge.py`:

```python
"""The agent's side of a turn: Bridge control messages in, TTS input frames out.

`agent_text` deltas become one LLM response (start, text frames, end) for the TTS service,
`agent_tool_started` closes the response so the lead-in sentence is spoken while the tool
runs, and `agent_done` closes it for good. When the user takes the floor (an InterruptionFrame
from the UserTurnProcessor) during an active turn, the Bridge is told what was played.
"""
from loguru import logger
from pipecat.frames.frames import (
    InputTransportMessageFrame,
    InterruptionFrame,
    LLMFullResponseEndFrame,
    LLMFullResponseStartFrame,
    LLMTextFrame,
)
from pipecat.processors.frame_processor import FrameProcessor

from cortex_dialog.protocol import AgentDone, AgentText, AgentToolStarted, Cancel, SessionStart


class AgentBridge(FrameProcessor):
    def __init__(self, tracker, outbox, **kwargs):
        super().__init__(**kwargs)
        self._tracker = tracker
        self._outbox = outbox
        self._response_open = False

    async def process_frame(self, frame, direction):
        await super().process_frame(frame, direction)
        if isinstance(frame, InputTransportMessageFrame):
            await self._on_message(frame.message)
            return
        if isinstance(frame, InterruptionFrame):
            await self._on_interruption()
        await self.push_frame(frame, direction)

    async def _on_message(self, message):
        if isinstance(message, SessionStart):
            logger.info(f"[dialog] session {message.session_id} started")
            return
        turn_id = getattr(message, "turn_id", None)
        if not isinstance(message, (AgentText, AgentToolStarted, AgentDone, Cancel)):
            return
        if not self._tracker.accepts(turn_id):
            logger.debug(f"[dialog] dropped stale {message.type} for turn {turn_id}")
            return
        if isinstance(message, AgentText):
            await self._speak(message.delta)
        elif isinstance(message, AgentToolStarted):
            await self._close_response()
        elif isinstance(message, AgentDone):
            await self._close_response()
            self._log(self._tracker.agent_done())
        else:
            self._log(self._tracker.cancel(turn_id))
            self._response_open = False
            await self.broadcast_interruption()

    async def _speak(self, delta):
        self._tracker.agent_text()
        if not self._response_open:
            self._response_open = True
            await self.push_frame(LLMFullResponseStartFrame())
        await self.push_frame(LLMTextFrame(delta))

    async def _close_response(self):
        if self._response_open:
            self._response_open = False
            await self.push_frame(LLMFullResponseEndFrame())

    async def _on_interruption(self):
        self._response_open = False
        message, record = self._tracker.interrupt()
        if message is not None:
            await self._outbox.send(message)
        self._log(record)

    @staticmethod
    def _log(record):
        if record is not None:
            logger.info(record.log_line())
```

`cortex_dialog/playback.py`:

```python
"""Placed after the output transport, which passes frames on as their audio is played: sees
the spoken text (TTSTextFrame, sentence by sentence) and the bot's start and stop."""
from loguru import logger
from pipecat.frames.frames import BotStartedSpeakingFrame, BotStoppedSpeakingFrame, TTSTextFrame
from pipecat.processors.frame_processor import FrameProcessor


class PlaybackTracker(FrameProcessor):
    def __init__(self, tracker, outbox, **kwargs):
        super().__init__(**kwargs)
        self._tracker = tracker
        self._outbox = outbox

    async def process_frame(self, frame, direction):
        await super().process_frame(frame, direction)
        if isinstance(frame, TTSTextFrame):
            self._tracker.on_played(frame.text)
        elif isinstance(frame, BotStartedSpeakingFrame):
            await self._outbox.send(self._tracker.bot_started())
        elif isinstance(frame, BotStoppedSpeakingFrame):
            message, record = self._tracker.bot_stopped()
            await self._outbox.send(message)
            if record is not None:
                logger.info(record.log_line())
        await self.push_frame(frame, direction)
```

- [ ] **Step 4: Run the test**

Run: `Invoke-DialogTests -m pytest -q tests/test_agent_bridge.py`
Expected: `7 passed`.

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/agent_bridge.py cortex_dialog/playback.py tests/test_agent_bridge.py
git commit -m "feat: agent text to TTS frames, interruptions with played text, playback reports" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 7 (cortex-dialog): cortex-stt and uni-voices adapters

**Files:**
- Create: `cortex_dialog/stt.py`, `cortex_dialog/tts.py`
- Test: `tests/fakes.py`, `tests/test_speech_adapters.py`

- [ ] **Step 1: Write the failing tests**

`tests/fakes.py` (loopback HTTP fakes, also used by the end-to-end test):

```python
"""Loopback fakes of cortex-stt and cortex-uni-voices (stdlib HTTP server in a thread)."""
import json
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer


class FakeSpeechServer:
    """POST /v1/transcribe -> `transcript` (None means 204); POST /v1/synthesize/stream -> `speech_pcm`."""

    def __init__(self, transcript="Log three sets of ten push ups.", speech_pcm=bytes(48000), status=200, delay=0.0):
        self.transcript = transcript
        self.speech_pcm = speech_pcm
        self.status = status
        self.delay = delay
        self.transcribed = []
        self.synthesized = []
        self._server = ThreadingHTTPServer(("127.0.0.1", 0), self._handler())

    @property
    def url(self):
        return f"http://127.0.0.1:{self._server.server_address[1]}"

    def __enter__(self):
        threading.Thread(target=self._server.serve_forever, daemon=True).start()
        return self

    def __exit__(self, *exc):
        self._server.shutdown()
        self._server.server_close()

    def _handler(self):
        fake = self

        class Handler(BaseHTTPRequestHandler):
            def do_POST(self):
                body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
                time.sleep(fake.delay)
                if self.path.startswith("/v1/transcribe"):
                    fake.transcribed.append((self.path, body))
                    fake._transcribe(self)
                else:
                    fake.synthesized.append(json.loads(body))
                    fake._synthesize(self)

            def log_message(self, *args):
                pass

        return Handler

    def _transcribe(self, handler):
        if self.status != 200:
            return reply(handler, self.status, b"")
        if self.transcript is None:
            return reply(handler, 204, b"")
        return reply(handler, 200, json.dumps({"text": self.transcript}).encode(), {"Content-Type": "application/json"})

    def _synthesize(self, handler):
        if self.status != 200:
            return reply(handler, self.status, b"")
        return reply(handler, 200, self.speech_pcm, {"X-Sample-Rate": "48000"})


def reply(handler, status, payload, headers=None):
    try:
        handler.send_response(status)
        for name, value in (headers or {}).items():
            handler.send_header(name, value)
        handler.send_header("Content-Length", str(len(payload)))
        handler.end_headers()
        handler.wfile.write(payload)
    except (BrokenPipeError, ConnectionResetError):
        pass
```

`tests/test_speech_adapters.py`:

```python
import asyncio

import aiohttp
import pytest
from pipecat.frames.frames import ErrorFrame, TranscriptionFrame, TTSAudioRawFrame

from cortex_dialog.config import DialogConfig
from cortex_dialog.stt import CortexSTTService, SttClient, SttError
from cortex_dialog.tts import CortexTTSService, TtsClient
from tests.fakes import FakeSpeechServer

PCM = b"\x01\x00" * 1600


async def transcribe(server, timeout_secs=10.0):
    async with aiohttp.ClientSession() as session:
        return await SttClient(session, server.url, timeout_secs).transcribe(PCM)


def test_stt_posts_raw_pcm_with_automatic_language():
    with FakeSpeechServer(transcript=" Log a set. ") as server:
        assert asyncio.run(transcribe(server)) == "Log a set."
    assert server.transcribed == [("/v1/transcribe?language=auto", PCM)]


def test_stt_no_speech_is_none():
    with FakeSpeechServer(transcript=None) as server:
        assert asyncio.run(transcribe(server)) is None


def test_stt_errors_and_timeouts_raise_stt_error():
    with FakeSpeechServer(status=503) as server, pytest.raises(SttError, match="status 503"):
        asyncio.run(transcribe(server))
    with FakeSpeechServer(delay=0.5) as server, pytest.raises(SttError):
        asyncio.run(transcribe(server, timeout_secs=0.1))


async def collect(generator):
    return [frame async for frame in generator]


def test_stt_service_yields_the_transcript_with_its_stt_time():
    async def go():
        service = CortexSTTService(transcribe=lambda pcm: asyncio.sleep(0, result="Log a set."))
        return await collect(service.run_stt(PCM))

    frames = asyncio.run(go())
    assert len(frames) == 1 and isinstance(frames[0], TranscriptionFrame)
    assert frames[0].text == "Log a set." and frames[0].result["sttMs"] >= 0


def test_stt_service_turns_failures_into_an_error_frame():
    async def fail(pcm):
        raise SttError("status 500")

    async def go():
        return await collect(CortexSTTService(transcribe=fail).run_stt(PCM))

    frames = asyncio.run(go())
    assert len(frames) == 1 and isinstance(frames[0], ErrorFrame)


def tts_client(session, server):
    return TtsClient(session, server.url, 48000, DialogConfig().voice_for, 30.0)


def test_tts_request_picks_the_voice_by_the_sentence_language():
    client = TtsClient(None, "http://tts", 48000, DialogConfig().voice_for, 30.0)
    assert client.request_body("Привет!") == {"engine": "silero-v5-russian", "voice": "kseniya",
                                               "text": "Привет!", "sampleRate": 48000}
    assert client.request_body("Hi!")["engine"] == "kokoro"


def test_tts_service_streams_the_audio_at_the_returned_rate():
    async def go(server):
        async with aiohttp.ClientSession() as session:
            return await collect(CortexTTSService(client=tts_client(session, server)).run_tts("Hi!", "c1"))

    with FakeSpeechServer(speech_pcm=b"\x03\x00" * 9600) as server:
        frames = asyncio.run(go(server))
    audio = [frame for frame in frames if isinstance(frame, TTSAudioRawFrame)]
    assert sum(len(frame.audio) for frame in audio) == 19200
    assert {frame.sample_rate for frame in audio} == {48000}


def test_tts_service_reports_errors():
    async def go(server):
        async with aiohttp.ClientSession() as session:
            return await collect(CortexTTSService(client=tts_client(session, server)).run_tts("Hi!", "c1"))

    with FakeSpeechServer(status=500) as server:
        frames = asyncio.run(go(server))
    assert [type(frame) for frame in frames] == [ErrorFrame]
```

- [ ] **Step 2: Run them to verify they fail**

Run: `Invoke-DialogTests -m pytest -q tests/test_speech_adapters.py`
Expected: `ModuleNotFoundError: No module named 'cortex_dialog.stt'`.

- [ ] **Step 3: Implement**

`cortex_dialog/stt.py` (STT budget: `DIALOG_STT_TIMEOUT_SECS`, default 10 s; a failure is an `ErrorFrame`, never a stuck turn):

```python
"""STT adapter: each VAD speech segment goes to cortex-stt as raw 16 kHz mono s16le PCM."""
import asyncio
import time

import aiohttp
from loguru import logger
from pipecat.frames.frames import ErrorFrame, TranscriptionFrame
from pipecat.services.settings import STTSettings
from pipecat.services.stt_service import SegmentedSTTService
from pipecat.utils.time import time_now_iso8601

STT_SAMPLE_RATE = 16000


class SttError(Exception):
    pass


class SttClient:
    """POST /v1/transcribe (body: PCM, ?language=auto) -> {"text"} or 204 for no speech."""

    def __init__(self, session, base_url, timeout_secs):
        self._session = session
        self._url = f"{base_url}/v1/transcribe"
        self._timeout = aiohttp.ClientTimeout(total=timeout_secs)

    async def transcribe(self, pcm):
        try:
            async with self._session.post(self._url, data=pcm, params={"language": "auto"},
                                          headers={"Content-Type": "application/octet-stream"},
                                          timeout=self._timeout) as response:
                if response.status == 204:
                    return None
                if response.status != 200:
                    raise SttError(f"status {response.status}")
                body = await response.json()
        except (aiohttp.ClientError, asyncio.TimeoutError) as error:
            raise SttError(type(error).__name__) from error
        text = str(body.get("text") or "").strip()
        return text or None


class CortexSTTService(SegmentedSTTService):
    """Transcribes each segment as soon as VAD ends it, so STT overlaps the turn decision.

    The transcript carries its STT time in `result["sttMs"]` for the per-turn timing line.
    """

    def __init__(self, *, transcribe, **kwargs):
        super().__init__(sample_rate=STT_SAMPLE_RATE, ttfs_p99_latency=3.0,
                         settings=STTSettings(model=None, language=None), **kwargs)
        self._transcribe = transcribe

    @property
    def wants_wav_segments(self):
        return False

    @property
    def segment_sample_rate(self):
        return STT_SAMPLE_RATE

    async def run_stt(self, audio):
        started = time.monotonic()
        try:
            text = await self._transcribe(audio)
        except SttError as error:
            logger.warning(f"[dialog] stt failed: {error}")
            yield ErrorFrame(error=f"stt failed: {error}")
            return
        if text:
            stt_ms = round((time.monotonic() - started) * 1000)
            yield TranscriptionFrame(text, self._user_id, time_now_iso8601(), None, result={"sttMs": stt_ms})
```

`cortex_dialog/tts.py`:

```python
"""TTS adapter: each sentence goes to cortex-uni-voices and its PCM is streamed out as it arrives."""
import asyncio

import aiohttp
from loguru import logger
from pipecat.frames.frames import ErrorFrame
from pipecat.services.settings import TTSSettings
from pipecat.services.tts_service import TTSService

from cortex_dialog.language import detect_language

CHUNK_BYTES = 9600


class TtsClient:
    """POST /v1/synthesize/stream {engine, voice, text, sampleRate} -> chunked mono s16le PCM."""

    def __init__(self, session, base_url, sample_rate, voice_for, timeout_secs):
        self._session = session
        self._url = f"{base_url}/v1/synthesize/stream"
        self.sample_rate = sample_rate
        self._voice_for = voice_for
        self._timeout = aiohttp.ClientTimeout(total=timeout_secs)

    def request_body(self, text):
        engine, voice = self._voice_for(detect_language(text))
        return {"engine": engine, "voice": voice, "text": text, "sampleRate": self.sample_rate}

    def post(self, text):
        return self._session.post(self._url, json=self.request_body(text), timeout=self._timeout)


class CortexTTSService(TTSService):
    def __init__(self, *, client, **kwargs):
        super().__init__(push_start_frame=True, push_stop_frames=True, sample_rate=client.sample_rate,
                         settings=TTSSettings(model=None, voice=None, language=None), **kwargs)
        self._client = client

    async def run_tts(self, text, context_id):
        try:
            async with self._client.post(text) as response:
                if response.status == 204:
                    return
                if response.status != 200:
                    logger.warning(f"[dialog] tts failed: status {response.status}")
                    yield ErrorFrame(error=f"tts status {response.status}")
                    return
                rate = int(response.headers.get("X-Sample-Rate", self._client.sample_rate))
                async for frame in self._stream_audio_frames_from_iterator(
                        response.content.iter_chunked(CHUNK_BYTES), in_sample_rate=rate, context_id=context_id):
                    yield frame
        except (aiohttp.ClientError, asyncio.TimeoutError) as error:
            logger.warning(f"[dialog] tts failed: {type(error).__name__}")
            yield ErrorFrame(error=f"tts failed: {type(error).__name__}")
```

- [ ] **Step 4: Run the tests**

Run: `Invoke-DialogTests -m pytest -q tests/test_speech_adapters.py`
Expected: `8 passed`.

- [ ] **Step 5: Commit**

```powershell
git add cortex_dialog/stt.py cortex_dialog/tts.py tests/fakes.py tests/test_speech_adapters.py
git commit -m "feat: segmented STT adapter for cortex-stt and streaming TTS adapter for uni-voices" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 8 (cortex-dialog): offline latency harness

**Files:**
- Create: `harness/clips.py`, `harness/client.py`, `harness/report.py`, `harness/__main__.py`
- Test: `tests/test_harness.py`

- [ ] **Step 1: Write the failing test**

`tests/test_harness.py`:

```python
import asyncio
import json
import wave

import pytest
import websockets

from harness import __main__ as cli
from harness.client import REPLY, ClipResult, run_clip
from harness.clips import Clip, load_manifest, read_wav, speech_end_ms
from harness.report import quantiles, summarize


def write_wav(path, pcm, rate=16000):
    with wave.open(str(path), "wb") as wav:
        wav.setnchannels(1)
        wav.setsampwidth(2)
        wav.setframerate(rate)
        wav.writeframes(pcm)


LOUD = b"\x00\x20" * 320
QUIET = bytes(640)


def test_speech_end_is_the_end_of_the_last_loud_frame():
    assert speech_end_ms(QUIET + LOUD + LOUD + QUIET * 5) == 60
    assert speech_end_ms(QUIET * 3) is None


def test_manifest_clips_are_read_with_their_category(tmp_path):
    (tmp_path / "en").mkdir()
    write_wav(tmp_path / "en" / "001.wav", LOUD)
    (tmp_path / "manifest.json").write_text(json.dumps({"clips": [
        {"file": "en/001.wav", "language": "en", "category": "speech", "reference": "x", "consent": True}]}))
    assert load_manifest(tmp_path / "manifest.json") == [Clip("en/001.wav", "speech", "en", LOUD)]


def test_only_16k_mono_wav_is_accepted(tmp_path):
    write_wav(tmp_path / "a.wav", LOUD, rate=48000)
    with pytest.raises(ValueError, match="16 kHz"):
        read_wav(tmp_path / "a.wav")


def result(name, category, turns, first_audio=None):
    return ClipResult(name, category, list(turns), first_audio)


def test_gate_needs_a_40_percent_faster_median_and_no_lost_or_false_turns():
    results = [result("a", "speech", [500], 900), result("b", "speech", [700], 1100),
               result("n", "non_speech", [])]
    report = summarize(results, legacy_eos_to_transcript_ms=4400)
    assert report["endOfSpeechToUserTurnMs"] == {"n": 2, "median": 500, "p90": 700}
    assert report["gateTargetMs"] == 2640 and report["gatePassed"]
    assert not summarize(results, legacy_eos_to_transcript_ms=800)["gatePassed"]


def test_lost_and_false_turns_fail_the_gate():
    report = summarize([result("a", "speech", []), result("b", "speech", [400, 900]),
                        result("n", "non_speech", [300])], 4400)
    assert report["lostTurns"] == ["a", "b"] and report["falseTurns"] == ["n"]
    assert not report["gatePassed"]


def test_quantiles_ignore_missing_values():
    assert quantiles([None, 3, 1, 2]) == {"n": 3, "median": 2, "p90": 3}


def test_legacy_median_comes_from_the_voice_turn_report(tmp_path):
    path = tmp_path / "legacy.json"
    path.write_text(json.dumps({"endOfSpeechToTranscriptMs": {"n": 10, "median": 4400, "p90": 9000}}))
    args = cli.argparse.Namespace(legacy_ms=None, legacy_report=str(path))
    assert cli.legacy_median(args) == 4400


def test_run_clip_answers_each_user_turn_and_times_the_first_audio():
    received = []

    async def fake_dialog(socket):
        async for message in socket:
            if isinstance(message, bytes):
                continue
            body = json.loads(message)
            received.append(body)
            if body["type"] == "session_start":
                await socket.send(json.dumps({"type": "user_turn", "turnId": "t1", "text": "x", "language": "en"}))
            elif body["type"] == "agent_done":
                await socket.send(b"\x00\x00" * 480)

    async def go():
        async with websockets.serve(fake_dialog, "127.0.0.1", 0) as server:
            port = server.sockets[0].getsockname()[1]
            clip = Clip("c", "speech", "en", LOUD * 5)
            return await run_clip(f"ws://127.0.0.1:{port}", clip, 100, trailing_silence_ms=100, settle_ms=300)

    outcome = asyncio.run(go())
    assert outcome.user_turns == 1 and outcome.eos_to_first_audio_ms is not None
    assert {"type": "agent_text", "turnId": "t1", "delta": REPLY} in received
    assert {"type": "agent_done", "turnId": "t1"} in received
```

- [ ] **Step 2: Run it to verify it fails**

Run: `Invoke-DialogTests -m pytest -q tests/test_harness.py`
Expected: `ModuleNotFoundError: No module named 'harness.client'`.

- [ ] **Step 3: Implement**

`harness/clips.py`:

```python
"""Evaluation clips: the synthetic STT corpus (manifest.json) and recorded voice samples (*.wav)."""
import array
import json
import math
import wave
from dataclasses import dataclass
from pathlib import Path

SAMPLE_RATE = 16000
FRAME_BYTES = 640
SPEECH_RMS = 0.01


@dataclass(frozen=True)
class Clip:
    name: str
    category: str
    language: str | None
    pcm: bytes


def read_wav(path):
    with wave.open(str(path), "rb") as wav:
        if (wav.getframerate(), wav.getnchannels(), wav.getsampwidth()) != (SAMPLE_RATE, 1, 2):
            raise ValueError(f"{path}: expected 16 kHz mono 16-bit PCM")
        return wav.readframes(wav.getnframes())


def load_manifest(path):
    """Clips of a whisper-stt evaluation manifest: category "speech" or "non_speech"."""
    root = Path(path).parent
    body = json.loads(Path(path).read_text(encoding="utf-8"))
    return [Clip(item["file"], item["category"], item.get("language"), read_wav(root / item["file"]))
            for item in body["clips"]]


def load_voice_samples(folder):
    """Recorded owner utterances (one speech turn each)."""
    return [Clip(path.name, "speech", None, read_wav(path)) for path in sorted(Path(folder).glob("*.wav"))]


def frame_rms(frame):
    samples = array.array("h")
    samples.frombytes(frame)
    if not samples:
        return 0.0
    return math.sqrt(sum(sample * sample for sample in samples) / len(samples)) / 32768.0


def speech_end_ms(pcm):
    """End of the last 20 ms frame at or above the speech threshold, or None when there is none."""
    end = None
    for offset in range(0, len(pcm) - FRAME_BYTES + 1, FRAME_BYTES):
        if frame_rms(pcm[offset:offset + FRAME_BYTES]) >= SPEECH_RMS:
            end = (offset + FRAME_BYTES) * 1000 // (SAMPLE_RATE * 2)
    return end
```

`harness/client.py`:

```python
"""Streams one clip into cortex-dialog at real-time pace, plays a fake agent, times the replies.

End of speech is the clip's last loud frame (harness.clips.speech_end_ms) on the harness clock.
The fake agent answers every `user_turn` at once with a fixed sentence, so end of speech ->
first audio measures the turn decision, STT, TTS and the transport, without any LLM.
"""
import asyncio
import json
import time
from dataclasses import dataclass, field

import websockets

from harness.clips import FRAME_BYTES

REPLY = "Okay, got it."
FRAME_SECS = 0.02


@dataclass
class ClipResult:
    name: str
    category: str
    eos_to_turn_ms: list = field(default_factory=list)
    eos_to_first_audio_ms: int | None = None

    @property
    def user_turns(self):
        return len(self.eos_to_turn_ms)


async def send_paced(socket, pcm, started, clock):
    for index, offset in enumerate(range(0, len(pcm), FRAME_BYTES)):
        delay = started + index * FRAME_SECS - clock()
        if delay > 0:
            await asyncio.sleep(delay)
        await socket.send(pcm[offset:offset + FRAME_BYTES])


async def answer(socket, turn_id):
    await socket.send(json.dumps({"type": "agent_text", "turnId": turn_id, "delta": REPLY}))
    await socket.send(json.dumps({"type": "agent_done", "turnId": turn_id}))


async def read_replies(socket, result, eos_at, clock):
    async for message in socket:
        now = clock()
        since_eos = round((now - eos_at) * 1000) if eos_at is not None else -1
        if isinstance(message, bytes):
            if result.user_turns and result.eos_to_first_audio_ms is None:
                result.eos_to_first_audio_ms = since_eos
            continue
        body = json.loads(message)
        if body.get("type") == "user_turn":
            result.eos_to_turn_ms.append(since_eos)
            await answer(socket, body["turnId"])


async def run_clip(url, clip, eos_ms, trailing_silence_ms=2500, settle_ms=4000, clock=time.monotonic):
    async with websockets.connect(url, max_size=None) as socket:
        await socket.send(json.dumps({"type": "session_start", "sessionId": f"harness-{clip.name}"}))
        result = ClipResult(clip.name, clip.category)
        started = clock()
        eos_at = started + eos_ms / 1000 if eos_ms is not None else None
        reader = asyncio.create_task(read_replies(socket, result, eos_at, clock))
        await send_paced(socket, clip.pcm + bytes(32 * trailing_silence_ms), started, clock)
        await asyncio.sleep(settle_ms / 1000)
        reader.cancel()
        try:
            await reader
        except asyncio.CancelledError:
            pass
        return result
```

`harness/report.py` (gate: median end of speech → `user_turn` ≤ 60 % of the legacy median, every speech clip exactly one turn, no non-speech turn):

```python
"""Harness report: per-clip timings -> medians, lost/false turns and the offline P0 gate."""

GATE_IMPROVEMENT = 0.40


def quantiles(values):
    """Median and p90 by nearest rank, the same rule scripts/voice-turn-report.py uses."""
    values = sorted(value for value in values if value is not None)
    if not values:
        return {"n": 0, "median": None, "p90": None}

    def pick(fraction):
        return round(values[min(len(values) - 1, int(round(fraction * (len(values) - 1))))])

    return {"n": len(values), "median": pick(0.5), "p90": pick(0.9)}


def turn_failures(results):
    """Speech clips without exactly one user turn (lost), non-speech clips with any (false)."""
    lost = sorted(result.name for result in results if result.category == "speech" and result.user_turns != 1)
    false_turns = sorted(result.name for result in results if result.category != "speech" and result.user_turns)
    return lost, false_turns


def gate_target(legacy_ms):
    return round(legacy_ms * (1 - GATE_IMPROVEMENT)) if legacy_ms else None


def summarize(results, legacy_eos_to_transcript_ms):
    speech = [result for result in results if result.category == "speech"]
    lost, false_turns = turn_failures(results)
    to_turn = quantiles([result.eos_to_turn_ms[0] for result in speech if result.eos_to_turn_ms])
    target = gate_target(legacy_eos_to_transcript_ms)
    fast_enough = target is not None and to_turn["median"] is not None and to_turn["median"] <= target
    return {
        "clips": {"speech": len(speech), "nonSpeech": len(results) - len(speech)},
        "endOfSpeechToUserTurnMs": to_turn,
        "endOfSpeechToFirstAudioMs": quantiles([result.eos_to_first_audio_ms for result in speech]),
        "legacyEndOfSpeechToTranscriptMs": legacy_eos_to_transcript_ms,
        "gateTargetMs": target,
        "lostTurns": lost,
        "falseTurns": false_turns,
        "gatePassed": bool(fast_enough and not lost and not false_turns),
    }
```

`harness/__main__.py`:

```python
"""Offline latency harness for cortex-dialog (spec section 7, P0 gate).

    python -m harness --url ws://127.0.0.1:5400/v1/session \
        --manifest %LOCALAPPDATA%\\Cortex\\stt-eval-corpus\\manifest.json \
        --voice-samples %LOCALAPPDATA%\\Cortex\\voice-samples \
        --legacy-report legacy.json --out dialog-harness.json

`--legacy-report` is `scripts/voice-turn-report.py --json` output of the legacy engine; its
endOfSpeechToTranscriptMs median is the baseline. Exit code 0: gate passed, 1: failed.
"""
import argparse
import asyncio
import json
import sys
from pathlib import Path

from harness.client import run_clip
from harness.clips import load_manifest, load_voice_samples, speech_end_ms
from harness.report import summarize


def legacy_median(args):
    if args.legacy_ms is not None:
        return args.legacy_ms
    if args.legacy_report:
        report = json.loads(Path(args.legacy_report).read_text(encoding="utf-8"))
        return report["endOfSpeechToTranscriptMs"]["median"]
    return None


def load_clips(args):
    clips = []
    if args.manifest:
        clips += load_manifest(args.manifest)
    if args.voice_samples:
        clips += load_voice_samples(args.voice_samples)
    return clips


async def run_all(url, clips):
    results = []
    for clip in clips:
        result = await run_clip(url, clip, speech_end_ms(clip.pcm))
        print(f"{clip.name}: turns={result.user_turns} eosToTurnMs={result.eos_to_turn_ms} "
              f"eosToFirstAudioMs={result.eos_to_first_audio_ms}", file=sys.stderr)
        results.append(result)
    return results


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--url", default="ws://127.0.0.1:5400/v1/session")
    parser.add_argument("--manifest")
    parser.add_argument("--voice-samples")
    parser.add_argument("--legacy-report")
    parser.add_argument("--legacy-ms", type=int)
    parser.add_argument("--out")
    args = parser.parse_args(argv)
    clips = load_clips(args)
    if not clips:
        parser.error("no clips: pass --manifest and/or --voice-samples")
    report = summarize(asyncio.run(run_all(args.url, clips)), legacy_median(args))
    text = json.dumps(report, indent=2)
    print(text)
    if args.out:
        Path(args.out).write_text(text + "\n", encoding="utf-8")
    return 0 if report["gatePassed"] else 1


if __name__ == "__main__":
    sys.exit(main())
```

- [ ] **Step 4: Run the test and the quality check**

Run: `Invoke-DialogTests -m pytest -q tests/test_harness.py` then `Invoke-DialogTests scripts/source_quality.py check`
Expected: `8 passed`; `... 0 errors.`

- [ ] **Step 5: Commit**

```powershell
git add harness tests/test_harness.py
git commit -m "feat: offline latency harness with a fake agent and the P0 gate" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 9 (cortex-dialog): pipeline factory, FastAPI app and end-to-end test

**Files:**
- Create: `cortex_dialog/pipeline.py`, `cortex_dialog/app.py`
- Create: `tests/fixtures/speech_en.wav`, `tests/fixtures/speech_ru.wav`, `tests/fixtures/noise_pink.wav`
- Test: `tests/test_end_to_end.py`

- [ ] **Step 1: Add the audio fixtures**

They are synthetic (uni-voices Kokoro/Silero TTS of our own script text, and generated pink noise) from the P1 corpus, 16 kHz mono, ~280 KB together:

```powershell
New-Item -ItemType Directory -Force tests\fixtures | Out-Null
$corpus = "$env:LOCALAPPDATA\Cortex\stt-eval-corpus"
Copy-Item "$corpus\en\001.wav" tests\fixtures\speech_en.wav
Copy-Item "$corpus\ru\001.wav" tests\fixtures\speech_ru.wav
Copy-Item "$corpus\noise\05-pink.wav" tests\fixtures\noise_pink.wav
```

If the corpus is missing, rebuild it first with the running uni-voices sidecar: `python ..\whisper-stt\scripts\build_synthetic_corpus.py --out "$env:LOCALAPPDATA\Cortex\stt-eval-corpus"`.

- [ ] **Step 2: Write the failing test**

`tests/test_end_to_end.py`:

```python
"""End to end: the real app (Silero VAD, Smart Turn v3, Pipecat transport) on a real WebSocket,
with fake cortex-stt / cortex-uni-voices and the harness client playing the Bridge."""
import asyncio
import socket
import threading
import time
from pathlib import Path

import pytest
import uvicorn

from cortex_dialog.app import create_app
from cortex_dialog.config import DialogConfig
from harness.client import REPLY, run_clip
from harness.clips import Clip, read_wav, speech_end_ms
from tests.fakes import FakeSpeechServer

FIXTURES = Path(__file__).parent / "fixtures"


def free_port():
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        return probe.getsockname()[1]


@pytest.fixture(scope="module")
def speech():
    with FakeSpeechServer() as server:
        yield server


@pytest.fixture(scope="module")
def dialog_url(speech):
    port = free_port()
    app = create_app(DialogConfig(stt_url=speech.url, tts_url=speech.url))
    server = uvicorn.Server(uvicorn.Config(app, host="127.0.0.1", port=port, log_level="warning"))
    thread = threading.Thread(target=server.run, daemon=True)
    thread.start()
    deadline = time.monotonic() + 30
    while not server.started and time.monotonic() < deadline:
        time.sleep(0.05)
    yield f"ws://127.0.0.1:{port}/v1/session"
    server.should_exit = True
    thread.join(timeout=10)


def run_fixture(url, name, category):
    clip = Clip(name, category, None, read_wav(FIXTURES / name))
    return asyncio.run(run_clip(url, clip, speech_end_ms(clip.pcm)))


@pytest.mark.parametrize("name", ["speech_en.wav", "speech_ru.wav"])
def test_a_spoken_sentence_is_one_user_turn_and_the_reply_is_spoken(dialog_url, speech, name):
    result = run_fixture(dialog_url, name, "speech")
    assert result.user_turns == 1
    assert 0 < result.eos_to_turn_ms[0] < 4000
    assert result.eos_to_first_audio_ms is not None and result.eos_to_first_audio_ms >= result.eos_to_turn_ms[0]
    assert speech.synthesized[-1] == {"engine": "kokoro", "voice": "af_heart", "text": REPLY, "sampleRate": 48000}


def test_noise_is_not_a_user_turn(dialog_url):
    assert run_fixture(dialog_url, "noise_pink.wav", "non_speech").user_turns == 0
```

- [ ] **Step 3: Run it to verify it fails**

Run: `Invoke-DialogTests -m pytest -q tests/test_end_to_end.py`
Expected: `ModuleNotFoundError: No module named 'cortex_dialog.app'`.

- [ ] **Step 4: Implement**

`cortex_dialog/pipeline.py` (VAD start 0.2 s / stop 0.2 s, Smart Turn v3 with a 3 s silence cap, VAD start strategy with interruptions, the turn stop timeout cap + 2 s):

```python
"""One Pipecat pipeline per Bridge voice session (one WebSocket connection)."""
from pipecat.audio.turn.smart_turn.base_smart_turn import SmartTurnParams
from pipecat.audio.turn.smart_turn.local_smart_turn_v3 import LocalSmartTurnAnalyzerV3
from pipecat.audio.vad.silero import SileroVADAnalyzer
from pipecat.audio.vad.vad_analyzer import VADParams
from pipecat.pipeline.pipeline import Pipeline
from pipecat.pipeline.worker import PipelineParams, PipelineWorker
from pipecat.processors.audio.vad_processor import VADProcessor
from pipecat.transports.websocket.fastapi import FastAPIWebsocketParams, FastAPIWebsocketTransport
from pipecat.turns.user_start import VADUserTurnStartStrategy
from pipecat.turns.user_stop import TurnAnalyzerUserTurnStopStrategy
from pipecat.turns.user_turn_processor import UserTurnProcessor
from pipecat.turns.user_turn_strategies import UserTurnStrategies

from cortex_dialog.agent_bridge import AgentBridge
from cortex_dialog.outbox import Outbox
from cortex_dialog.playback import PlaybackTracker
from cortex_dialog.serializer import DialogSerializer
from cortex_dialog.stt import CortexSTTService, SttClient
from cortex_dialog.tts import CortexTTSService, TtsClient
from cortex_dialog.turns import TurnTracker
from cortex_dialog.user_turns import TranscriptCollector, UserTurnEmitter


def build_transport(websocket, config):
    return FastAPIWebsocketTransport(websocket=websocket, params=FastAPIWebsocketParams(
        audio_in_enabled=True, audio_in_sample_rate=config.in_sample_rate,
        audio_out_enabled=True, audio_out_sample_rate=config.out_sample_rate,
        add_wav_header=False, serializer=DialogSerializer(config.in_sample_rate), session_timeout=None))


def build_turn_processor(config):
    """Silero VAD starts a turn (and interrupts the bot); Smart Turn v3 ends it, with a silence cap."""
    smart_turn = LocalSmartTurnAnalyzerV3(params=SmartTurnParams(stop_secs=config.silence_cap_secs))
    strategies = UserTurnStrategies(
        start=[VADUserTurnStartStrategy(enable_interruptions=True)],
        stop=[TurnAnalyzerUserTurnStopStrategy(turn_analyzer=smart_turn)])
    return UserTurnProcessor(user_turn_strategies=strategies, user_turn_stop_timeout=config.silence_cap_secs + 2.0)


def build_vad(config):
    params = VADParams(confidence=config.vad_confidence, start_secs=config.vad_start_secs,
                       stop_secs=config.vad_stop_secs)
    return VADProcessor(vad_analyzer=SileroVADAnalyzer(params=params))


def build_worker(websocket, config, http):
    transport = build_transport(websocket, config)
    tracker, outbox = TurnTracker(), Outbox()
    collector = TranscriptCollector()
    turns = build_turn_processor(config)
    UserTurnEmitter(collector, tracker, outbox).attach(turns)
    stt = CortexSTTService(transcribe=SttClient(http, config.stt_url, config.stt_timeout_secs).transcribe)
    tts = CortexTTSService(client=TtsClient(http, config.tts_url, config.out_sample_rate, config.voice_for,
                                            config.tts_timeout_secs))
    pipeline = Pipeline([transport.input(), build_vad(config), stt, collector, turns,
                         AgentBridge(tracker, outbox), tts, transport.output(), PlaybackTracker(tracker, outbox)])
    worker = PipelineWorker(pipeline, params=PipelineParams(
        audio_in_sample_rate=config.in_sample_rate, audio_out_sample_rate=config.out_sample_rate,
        enable_metrics=False, enable_usage_metrics=False), enable_rtvi=False, idle_timeout_secs=None)
    outbox.bind(worker)

    @transport.event_handler("on_client_disconnected")
    async def on_client_disconnected(_transport, _websocket):
        await worker.cancel()

    return worker
```

`cortex_dialog/app.py` (one pipeline per connection; the models are loaded once at startup so `/health` proves they load; INFO logging keeps logs content-free):

```python
"""FastAPI surface of the dialog sidecar.

    GET /health      -> {"status": "ok", "version", "sessions"} once the VAD and turn models load
    WS  /v1/session  -> one Pipecat dialog pipeline per connection (protocol: cortex_dialog.protocol)
"""
import json
import sys
from contextlib import asynccontextmanager
from pathlib import Path

import aiohttp
from fastapi import FastAPI, WebSocket
from loguru import logger
from pipecat.audio.turn.smart_turn.local_smart_turn_v3 import LocalSmartTurnAnalyzerV3
from pipecat.audio.vad.silero import SileroVADAnalyzer
from pipecat.workers.runner import WorkerRunner

from cortex_dialog.config import DialogConfig
from cortex_dialog.pipeline import build_worker

VERSION = json.loads((Path(__file__).resolve().parent.parent / "version.json").read_text())["version"]


def configure_logging(level):
    """Pipecat logs transcripts and spoken text at DEBUG; INFO and above stay content-free."""
    logger.remove()
    logger.add(sys.stderr, level=level)


def create_app(config=None, log_level="INFO"):
    config = config or DialogConfig.from_env()
    configure_logging(log_level)
    sessions = {"active": 0}

    @asynccontextmanager
    async def lifespan(app):
        SileroVADAnalyzer()
        LocalSmartTurnAnalyzerV3()
        async with aiohttp.ClientSession() as http:
            app.state.http = http
            yield

    app = FastAPI(lifespan=lifespan)

    @app.get("/health")
    async def health():
        return {"status": "ok", "version": VERSION, "sessions": sessions["active"]}

    @app.websocket("/v1/session")
    async def session(websocket: WebSocket):
        await websocket.accept()
        sessions["active"] += 1
        logger.info("[dialog] session connected")
        try:
            runner = WorkerRunner(handle_sigint=False)
            await runner.add_workers(build_worker(websocket, config, app.state.http))
            await runner.run()
        finally:
            sessions["active"] -= 1
            logger.info("[dialog] session closed")

    return app


app = create_app()
```

- [ ] **Step 5: Run the whole suite and the quality check**

Run: `Invoke-DialogTests -m pytest -q` then `Invoke-DialogTests scripts/source_quality.py check`
Expected: `65 passed` (about 40 s; the end-to-end clips stream in real time); `Source quality: ... 0 errors.`

- [ ] **Step 6: Commit**

```powershell
git add cortex_dialog/pipeline.py cortex_dialog/app.py tests/test_end_to_end.py tests/fixtures
git commit -m "feat: Pipecat dialog pipeline per WebSocket session with health endpoint" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 10 (cortex-dialog): README, image smoke test, PR, merge, release, parent pointer

**Files:**
- Modify: `lib/cortex-dialog/README.md`
- Parent: `lib/cortex-dialog` (gitlink)

- [ ] **Step 1: Write the README**

Replace `lib/cortex-dialog/README.md` with:

````markdown
# cortex-dialog

The dialog engine of [Cortex](https://github.com/yury-opolev/cortex-agent)'s Discord voice: a
[Pipecat](https://github.com/pipecat-ai/pipecat) (BSD-2) pipeline per voice session that decides
when the owner's turn starts and ends (Silero VAD, Smart Turn v3, both on the CPU), transcribes it
through the `cortex-stt` sidecar, hands it to the Bridge, and speaks the agent's streamed reply
through the `cortex-uni-voices` sidecar. CPU only; no secrets; no model downloads at runtime.

## Protocol (`WS /v1/session`)

Binary frames: 16 kHz mono s16le PCM in (20 ms frames, silence included), mono s16le at
`DIALOG_OUT_SAMPLE_RATE` (48 kHz) out. Text frames: JSON with `"type"` first, camelCase fields —
see `cortex_dialog/protocol.py` (mirrored by `Dialog/DialogMessages.cs` in Cortex).

| Direction | Message |
|---|---|
| Bridge → dialog | `session_start {sessionId, language?}`, `session_end`, `agent_text {turnId, delta}`, `agent_done {turnId}`, `agent_tool_started {turnId}`, `speak {id, text, language}` (P2), `cancel {turnId}` |
| dialog → Bridge | `user_started_speaking`, `user_stopped_speaking`, `user_turn {turnId, text, language, preemptive, audioMs, eosToTurnMs, sttMs}`, `bot_started_speaking {turnId}`, `bot_stopped_speaking {turnId, playedText, interrupted}`, `interrupted {turnId, playedText}`, `turn_confirmed` / `turn_resumed` (P3) |

Messages for any turn but the active one are dropped.

## Configuration (environment)

`DIALOG_STT_URL` (`http://stt:8000`), `DIALOG_TTS_URL` (`http://uni-voices:8000`),
`DIALOG_TTS_VOICE_EN` (`kokoro:af_heart`), `DIALOG_TTS_VOICE_RU` (`silero-v5-russian:kseniya`),
`DIALOG_VAD_START_SECS` / `DIALOG_VAD_STOP_SECS` (0.2), `DIALOG_VAD_CONFIDENCE` (0.7),
`DIALOG_SILENCE_CAP_SECS` (3), `DIALOG_STT_TIMEOUT_SECS` (10), `DIALOG_TTS_TIMEOUT_SECS` (30),
`DIALOG_OUT_SAMPLE_RATE` (48000). Do not set `PIPECAT_ALLOWED_ORIGINS`: the Bridge sends no Origin.

Logs are content-free at INFO: one `[dialog-turn]` line per turn with its timings.

## Tests

Run in the production base image (pipecat's dependencies are Linux-first):

```bash
docker run --rm -v "$PWD:/w" -w /w python:3.12-slim sh -c "pip install -q -r requirements-dev.txt && python -m pytest -q && python scripts/source_quality.py check"
```

The end-to-end test runs the real app (Silero VAD, Smart Turn v3) against fake STT/TTS servers
with synthetic TTS clips in `tests/fixtures`.

## Offline latency harness

`python -m harness` streams 16 kHz WAV clips at real-time pace into a running cortex-dialog, plays
a fake agent that answers every `user_turn` at once, and reports end of speech → `user_turn` and →
first audio (median/p90), lost turns and false turns, with the Cortex P0 gate. The image contains
the harness; see Cortex `docs/voice-dialog-engine.md` for the full run.

## Source quality and releases

Same rules and vendored checker as the speech sidecars (complexity 15, function lines 80, class
lines 500, parameters 6; doubled sizes under `tests/`). Every push to `main` publishes
`ghcr.io/yury-opolev/cortex-dialog:0.1.<run>` (also `0.1`, `latest`); Cortex pins one by digest.
````

- [ ] **Step 2: Build the image and smoke-test it**

```powershell
docker build -t cortex-dialog:dev .
$id = docker run -d --rm -p 127.0.0.1:5499:8000 cortex-dialog:dev
Start-Sleep 10
curl.exe -s http://127.0.0.1:5499/health
docker stop $id
```

Expected: `{"status":"ok","version":"0.1.0","sessions":0}`.

- [ ] **Step 3: Commit, push, open and merge the PR (submodule repo)**

```powershell
git add README.md
git commit -m "docs: protocol, configuration, tests and harness" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
git push -u origin feat/p0-dialog-engine
gh pr create -R yury-opolev/cortex-dialog --base main --head feat/p0-dialog-engine --title "P0 dialog engine: Pipecat pipeline, adapters, protocol, harness" --body "cortex-dialog P0 for cortex-agent natural voice dialog (spec 2026-12-21): Silero VAD + Smart Turn v3 turn-taking, cortex-stt/uni-voices adapters, the Bridge control protocol, an offline latency harness, CI and GHCR release."
gh pr checks -R yury-opolev/cortex-dialog --watch
gh pr merge -R yury-opolev/cortex-dialog --squash --delete-branch
gh run watch -R yury-opolev/cortex-dialog $(gh run list -R yury-opolev/cortex-dialog -w release -L 1 --json databaseId -q ".[0].databaseId")
```

Expected: `ci` passes; after the merge the `release` run publishes the image. Record its run number: `$N = gh run list -R yury-opolev/cortex-dialog -w release -L 1 --json number -q ".[0].number"`.

- [ ] **Step 4: Point the parent at the merged commit**

```powershell
git -C lib\cortex-dialog fetch origin
git -C lib\cortex-dialog checkout --detach origin/main
git add lib/cortex-dialog
git commit -m "chore(dialog): bump cortex-dialog (P0 engine, harness, release)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

Expected: `git submodule status lib/cortex-dialog` shows the merge commit without `+`.

---

### Task 11: voice-turn-report — legacy end of speech → transcript and Pipecat `[voice-turn]` lines

**Files:**
- Modify: `scripts/voice-turn-report.py`
- Test: `tests/voice_report/test_voice_turn_report.py`

- [ ] **Step 1: Write the failing tests**

Append to `tests/voice_report/test_voice_turn_report.py`:

```python

def test_legacy_end_of_speech_to_transcript_is_the_silence_wait_plus_whisper():
    turns, barge_ins = _turns(TURN)
    expected = 1704 + 5390
    assert report.summarize(turns, barge_ins, 0)["endOfSpeechToTranscriptMs"] == {"n": 1, "median": expected, "p90": expected}


VOICE_TURN = (f"2026-12-22 10:00:01.000 +01:00 {CHANNEL} [voice-turn] turn=ab12 engine=pipecat eosToTurnMs=420 "
              "sttMs=310 dispatchMs=440 agentFirstTextMs=1900 firstAudioMs=2300 toolRound=true interrupted=false")
INTERRUPTED_TURN = (f"2026-12-22 10:00:09.000 +01:00 {CHANNEL} [voice-turn] turn=cd34 engine=pipecat eosToTurnMs=420 "
                    "sttMs=310 dispatchMs=440 agentFirstTextMs=-1 firstAudioMs=-1 toolRound=false interrupted=true")


def test_pipecat_voice_turn_lines_are_summarized_on_their_own():
    events = report.read_events(TURN + [VOICE_TURN, INTERRUPTED_TURN], report.parse_bridge_line)
    turns, barge_ins = report.build_turns(events)
    summary = report.summarize(turns, barge_ins, 0, report.pipecat_turns(events))
    assert len(turns) == 1
    assert summary["pipecat"] == {
        "turns": 2,
        "endOfSpeechToUserTurnMs": {"n": 2, "median": 420, "p90": 420},
        "endOfSpeechToFirstAudioMs": {"n": 1, "median": 2300, "p90": 2300},
        "toolTurnEndOfSpeechToFirstAudioMs": {"n": 1, "median": 2300, "p90": 2300},
        "sttMs": {"n": 2, "median": 310, "p90": 310},
        "interruptedPct": 50.0,
    }
```

- [ ] **Step 2: Run them to verify they fail**

Run: `python -m pytest -q tests\voice_report`
Expected: `2 failed` (`KeyError: 'endOfSpeechToTranscriptMs'`, `AttributeError: ... 'pipecat_turns'`).

- [ ] **Step 3: Implement**

In `scripts/voice-turn-report.py`:

Add to `BRIDGE_PATTERNS`, after the `barge_in` entry:

```python
    ("voice_turn", re.compile(r"\[voice-turn\] turn=(?P<turn>\S+) engine=pipecat eosToTurnMs=(?P<eos>-?\d+) "
                              r"sttMs=(?P<stt>-?\d+) dispatchMs=(?P<dispatch>-?\d+) agentFirstTextMs=(?P<text>-?\d+) "
                              r"firstAudioMs=(?P<audio>-?\d+) toolRound=(?P<tool>true|false) "
                              r"interrupted=(?P<interrupted>true|false)")),
```

In `build_turns`, after the `barge_in` branch:

```python
        if kind == "voice_turn":
            continue
```

In `_commit_stats`, after `"whisperMs": ...`:

```python
        "endOfSpeechToTranscriptMs": quantiles(
            [t.silence_ms + t.whisper_ms for t in committed if t.whisper_ms is not None]),
```

Above `summarize`, add:

```python
def pipecat_turns(events):
    """The fields of every Pipecat engine `[voice-turn]` line."""
    return [fields for _, kind, fields in events if kind == "voice_turn"]


def _ms(values):
    return quantiles([int(value) for value in values if int(value) >= 0])


def summarize_pipecat(voice_turns):
    """Spec section 2 metrics of the Pipecat engine, from its own per-turn timing lines."""
    tool = [turn for turn in voice_turns if turn["tool"] == "true"]
    interrupted = sum(1 for turn in voice_turns if turn["interrupted"] == "true")
    return {
        "turns": len(voice_turns),
        "endOfSpeechToUserTurnMs": _ms(turn["eos"] for turn in voice_turns),
        "endOfSpeechToFirstAudioMs": _ms(turn["audio"] for turn in voice_turns),
        "toolTurnEndOfSpeechToFirstAudioMs": _ms(turn["audio"] for turn in tool),
        "sttMs": _ms(turn["stt"] for turn in voice_turns),
        "interruptedPct": _share(interrupted, len(voice_turns)),
    }
```

Change `def summarize(turns, barge_ins, agent_matched):` to `def summarize(turns, barge_ins, agent_matched, voice_turns=()):` and add as the last entry of its dict:

```python
        "pipecat": summarize_pipecat(list(voice_turns)),
```

In `main`, replace `report = summarize(turns, barge_ins, matched)` with:

```python
    report = summarize(turns, barge_ins, matched, pipecat_turns(bridge))
```

- [ ] **Step 4: Run the tests and the Python quality check**

Run: `python -m pytest -q tests\voice_report` then `python scripts\source_quality.py check`
Expected: `11 passed`; `Source quality: ... 0 errors.`

- [ ] **Step 5: Commit**

```powershell
git add scripts/voice-turn-report.py tests/voice_report/test_voice_turn_report.py
git commit -m "feat(voice): voice-turn-report prints the legacy transcript latency and the Pipecat turn metrics" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 12: the engine switch, options extraction and exclusive construction

**Files:**
- Create: `src/Cortex.Contained.Channels.Discord/VoiceEngineKind.cs`, `src/Cortex.Contained.Bridge/Channels/DiscordChannelOptionsReader.cs`, `src/Cortex.Contained.Bridge/Tenants/TenantVoiceIds.cs`
- Modify: `src/Cortex.Contained.Channels.Discord/DiscordChannelOptions.cs`, `src/Cortex.Contained.Channels.Discord/VoiceHandlerConfig.cs`, `src/Cortex.Contained.Bridge/Tenants/TenantEndpoints.cs` (`BuildVoiceHandlerConfigs`), `src/Cortex.Contained.Bridge/Program.cs:627-694`, `quality/baseline.json`
- Test: `tests/Cortex.Contained.Bridge.Tests/Channels/DiscordChannelOptionsReaderTests.cs`

- [ ] **Step 1: Write the failing test**

`tests/Cortex.Contained.Bridge.Tests/Channels/DiscordChannelOptionsReaderTests.cs`:

```csharp
using Cortex.Contained.Bridge.Channels;
using Cortex.Contained.Channels.Discord;
using Cortex.Contained.Speech;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Cortex.Contained.Bridge.Tests.Channels;

public sealed class DiscordChannelOptionsReaderTests
{
    private static DiscordChannelOptions Read(Dictionary<string, string>? settings = null, Dictionary<string, string?>? configuration = null)
        => DiscordChannelOptionsReader.Read(
            settings ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            new ConfigurationBuilder().AddInMemoryCollection(configuration ?? []).Build(),
            botToken: "token");

    [Fact]
    public void Read_NothingConfigured_KeepsTheDefaults()
    {
        var options = Read();

        Assert.Equal(new DiscordChannelOptions { BotToken = "token" }, options);
        Assert.Equal(VoiceEngineKind.Legacy, options.VoiceEngine);
        Assert.Equal(new Uri("ws://127.0.0.1:5400/v1/session"), options.DialogUri);
    }

    [Fact]
    public void Read_YamlSettingsWinOverConfiguration()
    {
        var options = Read(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["EnableBargeIn"] = "false", ["SilenceTimeoutMs"] = "900", ["OutputGain"] = "1.5",
                ["BargeInClassifierMode"] = "heuristiconly", ["VoiceEngine"] = "Pipecat",
            },
            new Dictionary<string, string?> { ["Discord:EnableBargeIn"] = "true", ["Discord:DmVoiceTranscription"] = "true" });

        Assert.False(options.EnableBargeIn);
        Assert.True(options.DmVoiceTranscription);
        Assert.Equal(900, options.SilenceTimeoutMs);
        Assert.Equal(1.5f, options.OutputGain);
        Assert.Equal(BargeInClassifierMode.HeuristicOnly, options.BargeInClassifierMode);
        Assert.Equal(VoiceEngineKind.Pipecat, options.VoiceEngine);
    }

    [Fact]
    public void Read_VoiceEngineAndDialogUrl_FromDiscordVoiceConfiguration()
    {
        var options = Read(configuration: new Dictionary<string, string?>
        {
            ["Discord:Voice:Engine"] = "pipecat",
            ["Discord:Voice:DialogUrl"] = "ws://127.0.0.1:6400/v1/session",
        });

        Assert.Equal(VoiceEngineKind.Pipecat, options.VoiceEngine);
        Assert.Equal(new Uri("ws://127.0.0.1:6400/v1/session"), options.DialogUri);
    }

    [Theory]
    [InlineData("OutputGain", "-1")]
    [InlineData("OutputGain", "NaN")]
    [InlineData("BargeInOnsetGuardMs", "-5")]
    [InlineData("VoiceEngine", "livekit")]
    [InlineData("DialogUrl", "not a url")]
    public void Read_InvalidValues_KeepTheDefaults(string key, string value)
    {
        var options = Read(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [key] = value });

        Assert.Equal(new DiscordChannelOptions { BotToken = "token" }, options);
    }

    [Fact]
    public void LegacyVoiceServices_Pipecat_NeverBuildsTheLegacyTurnTakingServices()
    {
        var built = new List<string>();
        var services = new ServiceCollection()
            .AddSingleton(_ => { built.Add("streaming-stt"); return Substitute.For<IStreamingSpeechToText>(); })
            .AddSingleton(_ => { built.Add("turn-detector"); return Substitute.For<ITurnDetector>(); })
            .BuildServiceProvider();

        var pipecat = DiscordChannelOptionsReader.LegacyVoiceServices(VoiceEngineKind.Pipecat, services);
        Assert.Equal((null, null), pipecat);
        Assert.Empty(built);

        var legacy = DiscordChannelOptionsReader.LegacyVoiceServices(VoiceEngineKind.Legacy, services);
        Assert.NotNull(legacy.StreamingStt);
        Assert.NotNull(legacy.TurnDetector);
        Assert.Equal(["streaming-stt", "turn-detector"], built);
    }
}
```

- [ ] **Step 2: Run it to verify it fails**

Run: `dotnet test tests\Cortex.Contained.Bridge.Tests --filter "FullyQualifiedName~DiscordChannelOptionsReader"`
Expected: build error `CS0234: The type or namespace name 'DiscordChannelOptionsReader' does not exist`.

- [ ] **Step 3: Add the engine kind and the options**

`src/Cortex.Contained.Channels.Discord/VoiceEngineKind.cs`:

```csharp
namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// Which engine runs Discord voice turn-taking (<c>Discord:Voice:Engine</c>, restart-required).
/// Only the selected engine is constructed.
/// </summary>
public enum VoiceEngineKind
{
    /// <summary>In-process RMS VAD, LiveKit turn detector and streaming STT (the default).</summary>
    Legacy,

    /// <summary>The cortex-dialog sidecar (Pipecat: Silero VAD, Smart Turn v3) over a local WebSocket.</summary>
    Pipecat,
}

/// <summary>Parses the configured engine name; anything but <c>pipecat</c> is <see cref="VoiceEngineKind.Legacy"/>.</summary>
public static class VoiceEngineOption
{
    public static VoiceEngineKind Parse(string? value)
        => string.Equals(value?.Trim(), "pipecat", StringComparison.OrdinalIgnoreCase)
            ? VoiceEngineKind.Pipecat
            : VoiceEngineKind.Legacy;
}
```

In `src/Cortex.Contained.Channels.Discord/DiscordChannelOptions.cs`, after the `BargeInClassifierMode` property (end of the record):

```csharp
    /// <summary>The cortex-dialog sidecar's session endpoint when nothing is configured.</summary>
    public static readonly Uri DefaultDialogUri = new("ws://127.0.0.1:5400/v1/session");

    /// <summary>
    /// Discord voice engine (<c>Discord:Voice:Engine</c> = <c>legacy</c> | <c>pipecat</c>). Restart-required.
    /// With <see cref="VoiceEngineKind.Pipecat"/> the legacy streaming STT and turn detector are never built.
    /// </summary>
    public VoiceEngineKind VoiceEngine { get; init; } = VoiceEngineKind.Legacy;

    /// <summary>cortex-dialog session endpoint (<c>Discord:Voice:DialogUrl</c>), used with the Pipecat engine.</summary>
    public Uri DialogUri { get; init; } = DefaultDialogUri;
```

In `src/Cortex.Contained.Channels.Discord/VoiceHandlerConfig.cs`, after `LanguageSwitchThresholds` (end of the record):

```csharp
    /// <summary>Which engine runs this handler's turn-taking (copied from <see cref="DiscordChannelOptions.VoiceEngine"/>).</summary>
    public VoiceEngineKind VoiceEngine { get; init; } = VoiceEngineKind.Legacy;

    /// <summary>cortex-dialog session endpoint (copied from <see cref="DiscordChannelOptions.DialogUri"/>).</summary>
    public Uri DialogUri { get; init; } = DiscordChannelOptions.DefaultDialogUri;
```

- [ ] **Step 4: Add the reader (with the exclusive legacy-service resolution) and the tenant ids**

`src/Cortex.Contained.Bridge/Channels/DiscordChannelOptionsReader.cs`:

```csharp
using Cortex.Contained.Channels.Discord;
using Cortex.Contained.Speech;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Cortex.Contained.Bridge.Channels;

/// <summary>
/// Builds <see cref="DiscordChannelOptions"/> from the YAML <c>channels.discord.settings</c>,
/// falling back to <c>Discord:&lt;Key&gt;</c> in <see cref="IConfiguration"/> (environment,
/// appsettings). Unparseable values keep the documented defaults.
/// </summary>
internal sealed class DiscordChannelOptionsReader
{
    private readonly IReadOnlyDictionary<string, string> settings;
    private readonly IConfiguration configuration;

    private DiscordChannelOptionsReader(IReadOnlyDictionary<string, string> settings, IConfiguration configuration)
    {
        this.settings = settings;
        this.configuration = configuration;
    }

    public static DiscordChannelOptions Read(
        IReadOnlyDictionary<string, string> settings, IConfiguration configuration, string botToken)
    {
        var reader = new DiscordChannelOptionsReader(settings, configuration);
        return new DiscordChannelOptions
        {
            BotToken = botToken,
            DmVoiceTranscription = reader.Bool("DmVoiceTranscription", fallback: false),
            DmVoiceReplyMode = reader.Raw("DmVoiceReplyMode") ?? "text",
            SilenceTimeoutMs = reader.Int("SilenceTimeoutMs", fallback: 1500, minimum: int.MinValue),
            EnableBargeIn = reader.Bool("EnableBargeIn", fallback: true),
            EnableVoiceDaveEncryption = reader.Bool("EnableVoiceDaveEncryption", fallback: true),
            UseStreamingStt = reader.Bool("UseStreamingStt", fallback: true),
            UseTurnDetector = reader.Bool("UseTurnDetector", fallback: true),
            OutputGain = reader.Gain("OutputGain"),
            BargeInOnsetGuardMs = reader.Int("BargeInOnsetGuardMs", fallback: 150, minimum: 0),
            BargeInClassifierMode = Enum.TryParse<BargeInClassifierMode>(reader.Raw("BargeInClassifierMode"), ignoreCase: true, out var mode)
                ? mode
                : BargeInClassifierMode.HeuristicPlusLlm,
            VoiceEngine = VoiceEngineOption.Parse(reader.Raw("VoiceEngine", "Voice:Engine")),
            DialogUri = Uri.TryCreate(reader.Raw("DialogUrl", "Voice:DialogUrl"), UriKind.Absolute, out var dialogUri)
                ? dialogUri
                : DiscordChannelOptions.DefaultDialogUri,
        };
    }

    /// <summary>
    /// The legacy engine's streaming STT and turn detector, resolved (and so built: the LiveKit
    /// turn detector maps a ~400 MB model) only when Discord voice runs the legacy engine.
    /// </summary>
    public static (IStreamingSpeechToText? StreamingStt, ITurnDetector? TurnDetector) LegacyVoiceServices(
        VoiceEngineKind engine, IServiceProvider services)
        => engine == VoiceEngineKind.Legacy
            ? (services.GetService<IStreamingSpeechToText>(), services.GetService<ITurnDetector>())
            : (null, null);

    private string? Raw(string settingsKey, string? configurationKey = null)
        => this.settings.GetValueOrDefault(settingsKey) ?? this.configuration[$"Discord:{configurationKey ?? settingsKey}"];

    private bool Bool(string key, bool fallback) => bool.TryParse(this.Raw(key), out var value) ? value : fallback;

    private int Int(string key, int fallback, int minimum)
        => int.TryParse(this.Raw(key), out var value) && value >= minimum ? value : fallback;

    private float Gain(string key)
        => float.TryParse(this.Raw(key), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var gain)
            && float.IsFinite(gain) && gain >= 0f
                ? gain
                : 1.0f;
}
```

`src/Cortex.Contained.Bridge/Tenants/TenantVoiceIds.cs` (same acceptance as before: `ulong.TryParse` rejects null and blank):

```csharp
using Cortex.Contained.Contracts.Config;

namespace Cortex.Contained.Bridge.Tenants;

/// <summary>The Discord ids a tenant needs for a voice handler.</summary>
internal readonly record struct TenantVoiceIds(ulong GuildId, ulong VoiceChannelId, ulong LinkedUserId)
{
    /// <summary>The tenant's voice ids, or null when it is disabled or an id is missing or not a number.</summary>
    public static TenantVoiceIds? From(TenantConfig tenant)
    {
        if (!tenant.Enabled)
        {
            return null;
        }

        return ulong.TryParse(tenant.DiscordGuildId, out var guildId)
            && ulong.TryParse(tenant.DiscordVoiceChannelId, out var voiceChannelId)
            && ulong.TryParse(tenant.DiscordUserId, out var linkedUserId)
                ? new TenantVoiceIds(guildId, voiceChannelId, linkedUserId)
                : null;
    }
}
```

- [ ] **Step 5: Use them**

In `TenantEndpoints.BuildVoiceHandlerConfigs`, replace the two `if (...) { continue; }` blocks and the id assignments:

```csharp
            if (!tenant.Enabled
                || string.IsNullOrWhiteSpace(tenant.DiscordVoiceChannelId)
                || string.IsNullOrWhiteSpace(tenant.DiscordGuildId)
                || string.IsNullOrWhiteSpace(tenant.DiscordUserId))
            {
                continue;
            }

            if (!ulong.TryParse(tenant.DiscordGuildId, out var guildId)
                || !ulong.TryParse(tenant.DiscordVoiceChannelId, out var voiceChannelId)
                || !ulong.TryParse(tenant.DiscordUserId, out var linkedUserId))
            {
                continue;
            }
```

with

```csharp
            if (TenantVoiceIds.From(tenant) is not { } ids)
            {
                continue;
            }
```

and in the `new VoiceHandlerConfig { ... }` initializer use `GuildId = ids.GuildId`, `VoiceChannelId = ids.VoiceChannelId`, `LinkedUserId = ids.LinkedUserId`, and add after `LanguageSwitchThresholds = ...`:

```csharp
                VoiceEngine = globalOptions.VoiceEngine,
                DialogUri = globalOptions.DialogUri,
```

In `src/Cortex.Contained.Bridge/Program.cs`, replace the whole `var discordOptions = new DiscordChannelOptions { ... };` initializer (from `BotToken = botToken,` to `: BargeInClassifierMode.HeuristicPlusLlm, // default` and its `};`) with:

```csharp
        var discordOptions = Cortex.Contained.Bridge.Channels.DiscordChannelOptionsReader.Read(
            discordConfig.Settings, builder.Configuration, botToken);
```

and in the `AddSingleton<DiscordChannel>(sp => ...)` factory replace

```csharp
            IStreamingSpeechToText? streamingStt = sp.GetService<IStreamingSpeechToText>();
            ITurnDetector? turnDetector = sp.GetService<ITurnDetector>();
```

with

```csharp
            // Only the selected voice engine is built: with pipecat the legacy streaming STT and turn detector never are.
            var (streamingStt, turnDetector) = Cortex.Contained.Bridge.Channels.DiscordChannelOptionsReader.LegacyVoiceServices(discordOptions.VoiceEngine, sp);
```

(Both are lazy DI singletons consumed only by `DiscordChannel`, so not resolving them means the LiveKit ONNX model is never mapped and no partial-STT wrapper exists.)

- [ ] **Step 6: Ratchet the lowered allowances, build, run the tests**

```powershell
dotnet run --project tools\Cortex.CodeQuality -- ratchet --root .
dotnet build src\Cortex.Contained.Bridge\Cortex.Contained.Bridge.csproj
dotnet test tests\Cortex.Contained.Bridge.Tests --filter "FullyQualifiedName~DiscordChannelOptionsReader|FullyQualifiedName~Tenant|FullyQualifiedName~ChannelLifecycle"
```

Expected: `Source quality: ... 0 errors.` and `quality/baseline.json` lowers `TenantEndpoints` class-lines 1187 → 1180, `Program.cs <Main>` function-lines 920 → about 870 and complexity 80 → 57 (no allowance may increase; a `CQ001 ... exceeds` means new code broke a limit — shorten it, never raise); build succeeds; all selected tests pass (the new 9 included).

- [ ] **Step 7: Commit**

```powershell
git add src/Cortex.Contained.Channels.Discord/VoiceEngineKind.cs src/Cortex.Contained.Channels.Discord/DiscordChannelOptions.cs src/Cortex.Contained.Channels.Discord/VoiceHandlerConfig.cs src/Cortex.Contained.Bridge/Channels/DiscordChannelOptionsReader.cs src/Cortex.Contained.Bridge/Tenants/TenantVoiceIds.cs src/Cortex.Contained.Bridge/Tenants/TenantEndpoints.cs src/Cortex.Contained.Bridge/Program.cs tests/Cortex.Contained.Bridge.Tests/Channels/DiscordChannelOptionsReaderTests.cs quality/baseline.json
git commit -m "feat(voice): Discord:Voice:Engine switch; legacy turn-taking services built only for the legacy engine" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 13: C# dialog protocol, socket seam and client

**Files:**
- Create: `src/Cortex.Contained.Channels.Discord/Dialog/DialogMessages.cs`, `Dialog/DialogSocket.cs`, `Dialog/DialogClient.cs`
- Test: `tests/Cortex.Contained.Channels.Discord.Tests/Dialog/FakeDialogSocket.cs`, `Dialog/DialogClientTests.cs`

- [ ] **Step 1: Write the failing tests**

`tests/Cortex.Contained.Channels.Discord.Tests/Dialog/FakeDialogSocket.cs` (shared by the engine tests):

```csharp
using System.Collections.Concurrent;
using System.Threading.Channels;
using Cortex.Contained.Channels.Discord.Dialog;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

/// <summary>In-memory <see cref="IDialogSocket"/>: the test plays cortex-dialog.</summary>
internal sealed class FakeDialogSocket : IDialogSocket
{
    private readonly Channel<DialogFrame?> incoming = Channel.CreateUnbounded<DialogFrame?>();

    public ConcurrentQueue<DialogFrame> Sent { get; } = new();

    public Uri? ConnectedTo { get; private set; }

    public Exception? ConnectError { get; init; }

    public bool Disposed { get; private set; }

    public IReadOnlyList<DialogMessage> SentMessages
        => [.. this.Sent.Where(frame => frame.IsText).Select(frame => DialogClient.Parse(frame.Data.Span)!)];

    public IReadOnlyList<byte[]> SentAudio => [.. this.Sent.Where(frame => !frame.IsText).Select(frame => frame.Data.ToArray())];

    public Task ConnectAsync(Uri uri, CancellationToken ct)
    {
        if (this.ConnectError is { } error)
        {
            return Task.FromException(error);
        }

        this.ConnectedTo = uri;
        return Task.CompletedTask;
    }

    public Task SendAsync(DialogFrame frame, CancellationToken ct)
    {
        this.Sent.Enqueue(frame);
        return Task.CompletedTask;
    }

    public async Task<DialogFrame?> ReceiveAsync(CancellationToken ct)
        => await this.incoming.Reader.ReadAsync(ct).ConfigureAwait(false);

    public void Receive(DialogMessage message) => this.ReceiveJson(DialogClient.Serialize(message));

    public void ReceiveJson(string json) => this.incoming.Writer.TryWrite(DialogFrame.Json(json));

    public void ReceiveAudio(byte[] pcm) => this.incoming.Writer.TryWrite(DialogFrame.Pcm(pcm));

    public void Close() => this.incoming.Writer.TryWrite(null);

    public ValueTask DisposeAsync()
    {
        this.Disposed = true;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Polls a condition that background loops make true.</summary>
internal static class Eventually
{
    public static async Task TrueAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await Task.Delay(10);
        }
    }
}
```

`tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogClientTests.cs`:

```csharp
using System.Text;
using System.Text.Json;
using Cortex.Contained.Channels.Discord.Dialog;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class DialogClientTests
{
    [Fact]
    public void Serialize_WritesTheTypeFirstAndCamelCaseFields()
    {
        var json = DialogClient.Serialize(new AgentTextMessage("t1", "Logged."));

        Assert.Equal("""{"type":"agent_text","turnId":"t1","delta":"Logged."}""", json);
    }

    [Fact]
    public void Parse_ReadsTheSidecarsUserTurn()
    {
        const string json = """{"type":"user_turn","turnId":"t1","text":"Log a set.","language":"en","preemptive":false,"audioMs":900,"eosToTurnMs":380,"sttMs":250}""";

        var message = DialogClient.Parse(Encoding.UTF8.GetBytes(json));

        Assert.Equal(
            new UserTurnMessage { TurnId = "t1", Text = "Log a set.", Language = "en", AudioMs = 900, EosToTurnMs = 380, SttMs = 250 },
            message);
    }

    [Theory]
    [InlineData("""{"type":"no_such_message"}""")]
    [InlineData("""not json""")]
    [InlineData("""{"turnId":"t1"}""")]
    public void Parse_UnknownOrMalformed_IsNull(string json)
    {
        Assert.Null(DialogClient.Parse(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void EveryMessage_RoundTrips()
    {
        DialogMessage[] messages =
        [
            new SessionStartMessage("discord-voice-default", null), new SessionEndMessage(), new UserStartedSpeakingMessage(),
            new UserStoppedSpeakingMessage(), new UserTurnMessage { TurnId = "t1", Text = "Hi" }, new TurnConfirmedMessage("t1", "Hi"),
            new TurnResumedMessage("t1"), new AgentTextMessage("t1", "Hi"), new AgentDoneMessage("t1"), new AgentToolStartedMessage("t1"),
            new BotStartedSpeakingMessage("t1"), new BotStoppedSpeakingMessage("t1", "Hi", Interrupted: false),
            new InterruptedMessage("t1", "Hi"), new SpeakMessage("p1", "Hello", "en"), new CancelMessage("t1"),
        ];

        foreach (var message in messages)
        {
            var json = DialogClient.Serialize(message);
            Assert.StartsWith("{\"type\":", json, StringComparison.Ordinal);
            Assert.Equal(message, DialogClient.Parse(Encoding.UTF8.GetBytes(json)));
        }
    }

    [Fact]
    public async Task RunAsync_SendsPostedFramesInOrderAndDispatchesWhatArrives()
    {
        var socket = new FakeDialogSocket();
        var client = new DialogClient(socket);
        var handler = new RecordingHandler();
        client.Post(new AgentTextMessage("t1", "One "));
        client.PostAudio(new byte[] { 1, 2 });
        client.Post(new AgentDoneMessage("t1"));
        socket.ReceiveJson("""{"type":"bot_started_speaking","turnId":"t1"}""");
        socket.ReceiveAudio([7, 7]);
        socket.Close();

        await client.RunAsync(handler, CancellationToken.None);

        Assert.Equal(new BotStartedSpeakingMessage("t1"), Assert.Single(handler.Messages));
        Assert.Equal(new byte[] { 7, 7 }, Assert.Single(handler.Audio));
        Assert.Equal(
            ["agent_text", "pcm", "agent_done"],
            socket.Sent.Select(frame => frame.IsText ? JsonDocument.Parse(frame.Data).RootElement.GetProperty("type").GetString() : "pcm"));
    }

    private sealed class RecordingHandler : IDialogHandler
    {
        public List<DialogMessage> Messages { get; } = [];

        public List<byte[]> Audio { get; } = [];

        public Task OnMessageAsync(DialogMessage message)
        {
            this.Messages.Add(message);
            return Task.CompletedTask;
        }

        public Task OnAudioAsync(ReadOnlyMemory<byte> pcm)
        {
            this.Audio.Add(pcm.ToArray());
            return Task.CompletedTask;
        }
    }
}
```

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~Tests.Dialog"`
Expected: build error `CS0234: The type or namespace name 'Dialog' does not exist in the namespace 'Cortex.Contained.Channels.Discord'`.

- [ ] **Step 3: Implement**

`src/Cortex.Contained.Channels.Discord/Dialog/DialogMessages.cs` (`UserTurnMessage` uses init properties: seven positional parameters would break the 6-parameter limit):

```csharp
using System.Text.Json.Serialization;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// A Bridge ↔ cortex-dialog control message: one JSON text frame whose first property is
/// <c>"type"</c>. Binary frames carry PCM. Mirrors <c>cortex_dialog/protocol.py</c> in
/// lib/cortex-dialog; every message of the design is defined even where P0 does not act on it.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(SessionStartMessage), "session_start")]
[JsonDerivedType(typeof(SessionEndMessage), "session_end")]
[JsonDerivedType(typeof(UserStartedSpeakingMessage), "user_started_speaking")]
[JsonDerivedType(typeof(UserStoppedSpeakingMessage), "user_stopped_speaking")]
[JsonDerivedType(typeof(UserTurnMessage), "user_turn")]
[JsonDerivedType(typeof(TurnConfirmedMessage), "turn_confirmed")]
[JsonDerivedType(typeof(TurnResumedMessage), "turn_resumed")]
[JsonDerivedType(typeof(AgentTextMessage), "agent_text")]
[JsonDerivedType(typeof(AgentDoneMessage), "agent_done")]
[JsonDerivedType(typeof(AgentToolStartedMessage), "agent_tool_started")]
[JsonDerivedType(typeof(BotStartedSpeakingMessage), "bot_started_speaking")]
[JsonDerivedType(typeof(BotStoppedSpeakingMessage), "bot_stopped_speaking")]
[JsonDerivedType(typeof(InterruptedMessage), "interrupted")]
[JsonDerivedType(typeof(SpeakMessage), "speak")]
[JsonDerivedType(typeof(CancelMessage), "cancel")]
internal abstract record DialogMessage;

/// <summary>Bridge → dialog: a voice session begins.</summary>
internal sealed record SessionStartMessage(string SessionId, string? Language) : DialogMessage;

/// <summary>Bridge → dialog: the voice session ends.</summary>
internal sealed record SessionEndMessage : DialogMessage;

/// <summary>dialog → Bridge: a user turn started (VAD).</summary>
internal sealed record UserStartedSpeakingMessage : DialogMessage;

/// <summary>dialog → Bridge: the user turn ended.</summary>
internal sealed record UserStoppedSpeakingMessage : DialogMessage;

/// <summary>dialog → Bridge: a finished user turn to dispatch. Timings are measured from the end of speech.</summary>
internal sealed record UserTurnMessage : DialogMessage
{
    public required string TurnId { get; init; }

    public required string Text { get; init; }

    public string Language { get; init; } = "en";

    public bool Preemptive { get; init; }

    public int AudioMs { get; init; }

    public int EosToTurnMs { get; init; }

    public int SttMs { get; init; }
}

/// <summary>dialog → Bridge: a preemptive turn was confirmed (P3).</summary>
internal sealed record TurnConfirmedMessage(string TurnId, string Text) : DialogMessage;

/// <summary>dialog → Bridge: the user kept talking after a preemptive turn (P3).</summary>
internal sealed record TurnResumedMessage(string TurnId) : DialogMessage;

/// <summary>Bridge → dialog: a chunk of the agent's streamed reply.</summary>
internal sealed record AgentTextMessage(string TurnId, string Delta) : DialogMessage;

/// <summary>Bridge → dialog: the agent's reply is complete.</summary>
internal sealed record AgentDoneMessage(string TurnId) : DialogMessage;

/// <summary>Bridge → dialog: the agent started a tool round; speak what is pending now.</summary>
internal sealed record AgentToolStartedMessage(string TurnId) : DialogMessage;

/// <summary>dialog → Bridge: reply audio started playing.</summary>
internal sealed record BotStartedSpeakingMessage(string? TurnId) : DialogMessage;

/// <summary>dialog → Bridge: reply audio stopped.</summary>
internal sealed record BotStoppedSpeakingMessage(string? TurnId, string PlayedText, bool Interrupted) : DialogMessage;

/// <summary>dialog → Bridge: the user took the floor during the turn; <see cref="PlayedText"/> is what they heard.</summary>
internal sealed record InterruptedMessage(string TurnId, string PlayedText) : DialogMessage;

/// <summary>Bridge → dialog: proactive speech, queued while the user talks (P2).</summary>
internal sealed record SpeakMessage(string Id, string Text, string? Language) : DialogMessage;

/// <summary>Bridge → dialog: abort the turn (e.g. transport loss).</summary>
internal sealed record CancelMessage(string TurnId) : DialogMessage;

/// <summary>Source-generated JSON for the protocol (camelCase on the wire).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DialogMessage))]
internal sealed partial class DialogJsonContext : JsonSerializerContext
{
}
```

`src/Cortex.Contained.Channels.Discord/Dialog/DialogSocket.cs`:

```csharp
using System.Net.WebSockets;
using System.Text;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>One whole WebSocket message: protocol JSON (text) or PCM (binary).</summary>
internal readonly record struct DialogFrame(bool IsText, ReadOnlyMemory<byte> Data)
{
    public static DialogFrame Json(string json) => new(true, Encoding.UTF8.GetBytes(json));

    public static DialogFrame Pcm(ReadOnlyMemory<byte> pcm) => new(false, pcm);
}

/// <summary>The WebSocket to cortex-dialog, as <see cref="DialogClient"/> uses it (faked in tests).</summary>
internal interface IDialogSocket : IAsyncDisposable
{
    Task ConnectAsync(Uri uri, CancellationToken ct);

    Task SendAsync(DialogFrame frame, CancellationToken ct);

    /// <summary>The next whole message, or null once the peer closed the connection.</summary>
    Task<DialogFrame?> ReceiveAsync(CancellationToken ct);
}

/// <summary>Production <see cref="IDialogSocket"/> over <see cref="ClientWebSocket"/>.</summary>
internal sealed class ClientDialogSocket : IDialogSocket
{
    private readonly ClientWebSocket socket = new();
    private readonly byte[] chunk = new byte[16 * 1024];

    public Task ConnectAsync(Uri uri, CancellationToken ct) => this.socket.ConnectAsync(uri, ct);

    public Task SendAsync(DialogFrame frame, CancellationToken ct)
        => this.socket.SendAsync(
            frame.Data,
            frame.IsText ? WebSocketMessageType.Text : WebSocketMessageType.Binary,
            endOfMessage: true,
            ct).AsTask();

    public async Task<DialogFrame?> ReceiveAsync(CancellationToken ct)
    {
        using var message = new MemoryStream();
        while (true)
        {
            var result = await this.socket.ReceiveAsync(this.chunk.AsMemory(), ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            message.Write(this.chunk, 0, result.Count);
            if (result.EndOfMessage)
            {
                return new DialogFrame(result.MessageType == WebSocketMessageType.Text, message.ToArray());
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (this.socket.State == WebSocketState.Open)
        {
            try
            {
                await this.socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (WebSocketException)
            {
                // The peer is already gone; nothing to close.
            }
        }

        this.socket.Dispose();
    }
}
```

`src/Cortex.Contained.Channels.Discord/Dialog/DialogClient.cs`:

```csharp
using System.Text.Json;
using System.Threading.Channels;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>Receives what cortex-dialog sends: control messages and reply audio.</summary>
internal interface IDialogHandler
{
    Task OnMessageAsync(DialogMessage message);

    Task OnAudioAsync(ReadOnlyMemory<byte> pcm);
}

/// <summary>
/// The protocol over one connected <see cref="IDialogSocket"/>. Everything sent goes through one
/// queue drained by a single loop: a WebSocket allows one send at a time, and agent text must keep
/// its order. Posting never blocks the caller (the streaming dispatcher, the microphone pump).
/// </summary>
internal sealed class DialogClient
{
    private readonly IDialogSocket socket;
    private readonly Channel<DialogFrame> outbound = Channel.CreateUnbounded<DialogFrame>(
        new UnboundedChannelOptions { SingleReader = true });

    public DialogClient(IDialogSocket socket)
    {
        this.socket = socket;
    }

    public void Post(DialogMessage message) => this.outbound.Writer.TryWrite(DialogFrame.Json(Serialize(message)));

    public void PostAudio(ReadOnlyMemory<byte> pcm) => this.outbound.Writer.TryWrite(DialogFrame.Pcm(pcm));

    /// <summary>Sends and receives until the peer closes the socket or <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(IDialogHandler handler, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sending = this.SendLoopAsync(stop.Token);
        try
        {
            while (await this.socket.ReceiveAsync(stop.Token).ConfigureAwait(false) is { } frame)
            {
                await DispatchAsync(frame, handler).ConfigureAwait(false);
            }
        }
        finally
        {
            this.outbound.Writer.TryComplete();
            await stop.CancelAsync().ConfigureAwait(false);
            await sending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    internal static string Serialize(DialogMessage message)
        => JsonSerializer.Serialize(message, DialogJsonContext.Default.DialogMessage);

    /// <summary>A text frame's message, or null when it is malformed or of an unknown type.</summary>
    internal static DialogMessage? Parse(ReadOnlySpan<byte> utf8)
    {
        try
        {
            return JsonSerializer.Deserialize(utf8, DialogJsonContext.Default.DialogMessage);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static Task DispatchAsync(DialogFrame frame, IDialogHandler handler)
    {
        if (!frame.IsText)
        {
            return handler.OnAudioAsync(frame.Data);
        }

        return Parse(frame.Data.Span) is { } message ? handler.OnMessageAsync(message) : Task.CompletedTask;
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        await foreach (var frame in this.outbound.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            await this.socket.SendAsync(frame, ct).ConfigureAwait(false);
        }
    }
}
```

- [ ] **Step 4: Run the tests**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~Tests.Dialog"`
Expected: `Passed! ... Passed: 7`.

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Channels.Discord/Dialog tests/Cortex.Contained.Channels.Discord.Tests/Dialog
git commit -m "feat(voice): cortex-dialog protocol records and WebSocket client" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 14: microphone pump, reply audio player and shared sink

**Files:**
- Create: `src/Cortex.Contained.Channels.Discord/Dialog/MicrophonePump.cs`, `Dialog/DialogAudioPlayer.cs`, `src/Cortex.Contained.Channels.Discord/SharedAudioOutSink.cs`
- Test: `tests/Cortex.Contained.Channels.Discord.Tests/Dialog/MicrophonePumpTests.cs`, `Dialog/DialogAudioPlayerTests.cs`

- [ ] **Step 1: Write the failing tests**

`tests/Cortex.Contained.Channels.Discord.Tests/Dialog/MicrophonePumpTests.cs`:

```csharp
using Cortex.Contained.Channels.Discord.Dialog;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class MicrophonePumpTests
{
    [Fact]
    public void ToDialogFrame_Turns20msOfDiscordStereoInto20msOf16kMono()
    {
        var frame = MicrophonePump.ToDialogFrame(new byte[MicrophonePump.DiscordFrameBytes]);

        Assert.Equal(MicrophonePump.DialogFrameBytes, frame.Length);
    }

    [Fact]
    public void SilenceClock_OwesOneFramePer20msWithoutAudio()
    {
        var time = new FakeTimeProvider();
        var clock = new SilenceClock(time);

        time.Advance(TimeSpan.FromMilliseconds(45));
        Assert.Equal(2, clock.TakeOwedFrames());

        time.Advance(TimeSpan.FromMilliseconds(15));
        Assert.Equal(1, clock.TakeOwedFrames());
        Assert.Equal(0, clock.TakeOwedFrames());
    }

    [Fact]
    public void SilenceClock_RealAudioRestartsTheClock_AndAStallIsCapped()
    {
        var time = new FakeTimeProvider();
        var clock = new SilenceClock(time);
        time.Advance(TimeSpan.FromMilliseconds(30));
        clock.MarkAudio();
        Assert.Equal(0, clock.TakeOwedFrames());

        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(SilenceClock.MaxBurstFrames, clock.TakeOwedFrames());
        Assert.Equal(0, clock.TakeOwedFrames());
    }

    [Fact]
    public async Task RunAsync_SendsTheOwnersFrameThenSilenceWhileDiscordSendsNothing()
    {
        var sent = new List<byte[]>();
        var input = new OneFrameThenSilentStream();
        var pump = new MicrophonePump(input, pcm => { lock (sent) { sent.Add(pcm.ToArray()); } }, TimeProvider.System);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pump.RunAsync(cts.Token));

        lock (sent)
        {
            Assert.True(sent.Count >= 5, $"expected real-time silence filler, got {sent.Count} frames");
            Assert.All(sent, frame => Assert.Equal(MicrophonePump.DialogFrameBytes, frame.Length));
            Assert.Contains(sent[0], b => b != 0);
            Assert.All(sent.Skip(1), frame => Assert.All(frame, b => Assert.Equal(0, b)));
        }
    }

    /// <summary>One loud Discord frame, then reads that block until cancelled (Discord sends nothing in silence).</summary>
    private sealed class OneFrameThenSilentStream : Stream
    {
        private bool delivered;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!this.delivered)
            {
                this.delivered = true;
                buffer.Span[..MicrophonePump.DiscordFrameBytes].Fill(0x40);
                return MicrophonePump.DiscordFrameBytes;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
```

`tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogAudioPlayerTests.cs`:

```csharp
using Cortex.Contained.Channels.Discord.Dialog;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class DialogAudioPlayerTests
{
    [Fact]
    public async Task PlayAsync_CutsArbitraryChunksInto20msStereoFrames()
    {
        var sink = new RecordingAudioSink();
        var player = new DialogAudioPlayer(sink, gain: 1.0f);

        await player.PlayAsync(new byte[1000], CancellationToken.None);
        Assert.Empty(sink.Frames);

        await player.PlayAsync(new byte[2840], CancellationToken.None);

        Assert.Equal(2, sink.Frames.Count);
        Assert.All(sink.Frames, frame => Assert.Equal(3840, frame.Length));
    }

    [Fact]
    public async Task PlayAsync_AppliesTheOutputGain()
    {
        var sink = new RecordingAudioSink();
        var pcm = new byte[DialogAudioPlayer.MonoFrameBytes];
        pcm[0] = 100;

        await new DialogAudioPlayer(sink, gain: 2.0f).PlayAsync(pcm, CancellationToken.None);

        var frame = Assert.Single(sink.Frames);
        Assert.Equal(200, frame[0]);
        Assert.Equal(200, frame[2]);
    }

    [Fact]
    public async Task Clear_DropsThePartialFrame()
    {
        var sink = new RecordingAudioSink();
        var player = new DialogAudioPlayer(sink, gain: 1.0f);
        await player.PlayAsync(new byte[1000], CancellationToken.None);

        player.Clear();
        await player.PlayAsync(new byte[1000], CancellationToken.None);

        Assert.Empty(sink.Frames);
    }

    [Fact]
    public async Task PlayAsync_UnavailableSink_WritesNothing()
    {
        var sink = new RecordingAudioSink();
        sink.SetUnavailable();

        await new DialogAudioPlayer(sink, gain: 1.0f).PlayAsync(new byte[3840], CancellationToken.None);

        Assert.Empty(sink.Frames);
    }

    [Fact]
    public async Task SharedAudioOutSink_ForwardsUntilDisposed_ThenDisposesTheInnerSink()
    {
        var inner = new RecordingAudioSink();
        var shared = new SharedAudioOutSink(inner);
        await shared.WriteFrameAsync(new byte[3840], CancellationToken.None);

        await shared.DisposeAsync();
        await shared.WriteFrameAsync(new byte[3840], CancellationToken.None);

        Assert.Single(inner.Frames);
        Assert.False(inner.IsAvailable);
        Assert.False(shared.IsAvailable);
    }
}
```

- [ ] **Step 2: Run them to verify they fail**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~MicrophonePump|FullyQualifiedName~DialogAudioPlayer"`
Expected: build errors `CS0246: The type or namespace name 'MicrophonePump' could not be found` (and `DialogAudioPlayer`, `SilenceClock`, `SharedAudioOutSink`).

- [ ] **Step 3: Implement**

`src/Cortex.Contained.Channels.Discord/Dialog/MicrophonePump.cs`:

```csharp
using Cortex.Contained.Speech;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// Keeps cortex-dialog's audio clock running when Discord sends nothing. Discord stops sending
/// frames while the user is silent, but Silero VAD and Smart Turn measure silence in audio, so
/// without filler the end of speech would only be noticed after the VAD's idle timeout.
/// </summary>
internal sealed class SilenceClock
{
    internal static readonly TimeSpan FramePeriod = TimeSpan.FromMilliseconds(20);

    /// <summary>After a stall (e.g. a paused process) at most one second of silence is sent at once.</summary>
    internal const int MaxBurstFrames = 50;

    private readonly TimeProvider time;
    private long lastTicks;

    public SilenceClock(TimeProvider time)
    {
        this.time = time;
        this.lastTicks = time.GetUtcNow().UtcTicks;
    }

    /// <summary>A real frame was sent: the clock restarts from now.</summary>
    public void MarkAudio() => this.lastTicks = this.time.GetUtcNow().UtcTicks;

    /// <summary>How many 20 ms silence frames are due since the last frame sent.</summary>
    public int TakeOwedFrames()
    {
        var now = this.time.GetUtcNow().UtcTicks;
        var owed = (now - this.lastTicks) / FramePeriod.Ticks;
        if (owed <= 0)
        {
            return 0;
        }

        if (owed > MaxBurstFrames)
        {
            this.lastTicks = now;
            return MaxBurstFrames;
        }

        this.lastTicks += owed * FramePeriod.Ticks;
        return (int)owed;
    }
}

/// <summary>
/// The owner's microphone → cortex-dialog: Discord's 20 ms 48 kHz stereo frames become 20 ms
/// 16 kHz mono frames, and silence fills the gaps between them in real time.
/// </summary>
internal sealed class MicrophonePump
{
    internal const int DiscordFrameBytes = 3840;
    internal const int DialogFrameBytes = 640;

    private static readonly TimeSpan PollBudget = TimeSpan.FromMilliseconds(40);
    private static readonly byte[] SilenceFrame = new byte[DialogFrameBytes];

    private readonly Stream input;
    private readonly Action<ReadOnlyMemory<byte>> send;
    private readonly SilenceClock clock;

    public MicrophonePump(Stream input, Action<ReadOnlyMemory<byte>> send, TimeProvider time)
    {
        this.input = input;
        this.send = send;
        this.clock = new SilenceClock(time);
    }

    /// <summary>Runs until the stream ends, or until <paramref name="ct"/> is cancelled (then throws <see cref="OperationCanceledException"/>).</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var buffer = new byte[DiscordFrameBytes];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = await this.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }

            if (read > 0)
            {
                this.clock.MarkAudio();
                this.send(ToDialogFrame(buffer.AsSpan(0, read)));
                continue;
            }

            for (var owed = this.clock.TakeOwedFrames(); owed > 0; owed--)
            {
                this.send(SilenceFrame);
            }
        }
    }

    internal static byte[] ToDialogFrame(ReadOnlySpan<byte> stereo48k)
        => AudioConverter.Resample(
            AudioConverter.StereoToMono(stereo48k),
            AudioFormat.Discord.SampleRate,
            AudioFormat.Whisper.SampleRate);

    /// <summary>Bytes read; 0 when the stream ended; -1 when no frame came within the poll budget.</summary>
    private async Task<int> ReadAsync(byte[] buffer, CancellationToken ct)
    {
        using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
        poll.CancelAfter(PollBudget);
        try
        {
            return await this.input.ReadAsync(buffer, poll.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return -1;
        }
    }
}
```

`src/Cortex.Contained.Channels.Discord/Dialog/DialogAudioPlayer.cs`:

```csharp
using Cortex.Contained.Speech;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// cortex-dialog's reply audio (48 kHz mono s16le, any chunk size) → Discord's 20 ms 48 kHz
/// stereo frames through the session's <see cref="IAudioOutSink"/>, with the configured gain.
/// Used only from the dialog receive loop, so it is never re-entered.
/// </summary>
internal sealed class DialogAudioPlayer
{
    internal const int MonoFrameBytes = 1920;

    private readonly IAudioOutSink sink;
    private readonly float gain;
    private readonly byte[] pending = new byte[MonoFrameBytes];
    private int pendingLength;

    public DialogAudioPlayer(IAudioOutSink sink, float gain)
    {
        this.sink = sink;
        this.gain = gain;
    }

    public async Task PlayAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct)
    {
        var offset = 0;
        while (offset < pcm.Length)
        {
            var take = Math.Min(MonoFrameBytes - this.pendingLength, pcm.Length - offset);
            pcm.Slice(offset, take).CopyTo(this.pending.AsMemory(this.pendingLength));
            this.pendingLength += take;
            offset += take;
            if (this.pendingLength == MonoFrameBytes)
            {
                this.pendingLength = 0;
                await this.WriteFrameAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Drops a partial frame (the reply was interrupted).</summary>
    public void Clear() => this.pendingLength = 0;

    private ValueTask WriteFrameAsync(CancellationToken ct)
    {
        if (!this.sink.IsAvailable)
        {
            return ValueTask.CompletedTask;
        }

        var frame = AudioConverter.MonoToStereo(this.pending);
        AudioConverter.ApplyGain(frame, this.gain);
        return this.sink.WriteFrameAsync(frame, ct);
    }
}
```

`src/Cortex.Contained.Channels.Discord/SharedAudioOutSink.cs`:

```csharp
namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// Serializes frame writes from more than one producer onto one <see cref="IAudioOutSink"/>: with
/// the Pipecat engine both the <see cref="VoiceOutPipeline"/> (greeting, proactive speech) and the
/// dialog engine's reply audio write to the same Discord stream, which allows one writer at a time.
/// Disposing it disposes the wrapped sink (the pipeline owns the session's sink).
/// </summary>
internal sealed class SharedAudioOutSink : IAudioOutSink
{
    private readonly IAudioOutSink inner;
    private readonly SemaphoreSlim gate = new(1, 1);
    private volatile bool disposed;

    public SharedAudioOutSink(IAudioOutSink inner)
    {
        this.inner = inner;
    }

    public bool IsAvailable => !this.disposed && this.inner.IsAvailable;

    public async ValueTask WriteFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        if (this.disposed)
        {
            return;
        }

        await this.gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await this.inner.WriteFrameAsync(frame, ct).ConfigureAwait(false);
        }
        finally
        {
            this.gate.Release();
        }
    }

    public async ValueTask FlushAsync(CancellationToken ct)
    {
        if (this.disposed)
        {
            return;
        }

        await this.gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await this.inner.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            this.gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (this.disposed)
        {
            return;
        }

        this.disposed = true;
        await this.inner.DisposeAsync().ConfigureAwait(false);
    }
}
```

- [ ] **Step 4: Run the tests**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~MicrophonePump|FullyQualifiedName~DialogAudioPlayer"`
Expected: `Passed! ... Passed: 9`.

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Channels.Discord/Dialog/MicrophonePump.cs src/Cortex.Contained.Channels.Discord/Dialog/DialogAudioPlayer.cs src/Cortex.Contained.Channels.Discord/SharedAudioOutSink.cs tests/Cortex.Contained.Channels.Discord.Tests/Dialog/MicrophonePumpTests.cs tests/Cortex.Contained.Channels.Discord.Tests/Dialog/DialogAudioPlayerTests.cs
git commit -m "feat(voice): owner microphone pump with real-time silence, dialog reply audio to Opus frames" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 15: shared barge-in actions and the `[voice-turn]` line

**Files:**
- Create: `src/Cortex.Contained.Channels.Discord/VoiceAgentActions.cs`, `src/Cortex.Contained.Channels.Discord/Dialog/VoiceTurnTelemetry.cs`
- Modify: `src/Cortex.Contained.Channels.Discord/DiscordVoiceHandler.cs` (`BuildArbiterCallbacks` body; the six `LogStatic…` actuator log methods), `quality/baseline.json`
- Test: `tests/Cortex.Contained.Channels.Discord.Tests/Dialog/VoiceTurnTelemetryTests.cs` (existing `BargeInIntegrationTests` cover the moved actions unchanged)

- [ ] **Step 1: Write the failing test**

`tests/Cortex.Contained.Channels.Discord.Tests/Dialog/VoiceTurnTelemetryTests.cs` (also defines the `ListLogger` the engine tests use):

```csharp
using Cortex.Contained.Channels.Discord.Dialog;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class VoiceTurnTelemetryTests
{
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
    private readonly ListLogger logger = new();

    private static UserTurnMessage Turn(string id) => new() { TurnId = id, Text = "Log a set.", EosToTurnMs = 400, SttMs = 250 };

    [Fact]
    public void ACompletedTurn_LogsEveryStageFromTheEndOfSpeech()
    {
        var telemetry = new VoiceTurnTelemetry(this.logger, this.time);
        telemetry.Begin(Turn("t1"));
        this.time.Advance(TimeSpan.FromMilliseconds(20));
        telemetry.Dispatched();
        this.time.Advance(TimeSpan.FromMilliseconds(1180));
        telemetry.FirstText();
        telemetry.ToolRound();
        this.time.Advance(TimeSpan.FromMilliseconds(300));
        telemetry.FirstAudio();
        telemetry.FirstAudio();

        telemetry.Complete(interrupted: false);

        Assert.Equal(
            "[voice-turn] turn=t1 engine=pipecat eosToTurnMs=400 sttMs=250 dispatchMs=420 agentFirstTextMs=1600 firstAudioMs=1900 toolRound=true interrupted=false",
            Assert.Single(this.logger.Lines));
    }

    [Fact]
    public void ANewTurn_LogsTheUnfinishedOneFirst_AndATurnIsLoggedOnce()
    {
        var telemetry = new VoiceTurnTelemetry(this.logger, this.time);
        telemetry.Begin(Turn("t1"));
        telemetry.Begin(Turn("t2"));
        telemetry.Complete(interrupted: true);
        telemetry.Complete(interrupted: false);

        Assert.Equal(2, this.logger.Lines.Count);
        Assert.Contains("turn=t1", this.logger.Lines[0], StringComparison.Ordinal);
        Assert.Contains("dispatchMs=-1", this.logger.Lines[0], StringComparison.Ordinal);
        Assert.EndsWith("turn=t2 engine=pipecat eosToTurnMs=400 sttMs=250 dispatchMs=-1 agentFirstTextMs=-1 firstAudioMs=-1 toolRound=false interrupted=true", this.logger.Lines[1], StringComparison.Ordinal);
    }
}

/// <summary>Captures formatted log lines.</summary>
internal sealed class ListLogger : ILogger
{
    private readonly List<string> lines = [];

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (this.lines)
            {
                return [.. this.lines];
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (this.lines)
        {
            this.lines.Add(formatter(state, exception));
        }
    }
}
```

- [ ] **Step 2: Run it to verify it fails**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~VoiceTurnTelemetry"`
Expected: build error `CS0246: The type or namespace name 'VoiceTurnTelemetry' could not be found`.

- [ ] **Step 3: Implement the telemetry**

`src/Cortex.Contained.Channels.Discord/Dialog/VoiceTurnTelemetry.cs` (the line is built into a local before logging: CA1873 rejects an expensive argument expression):

```csharp
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// The content-free <c>[voice-turn]</c> line per Pipecat turn (spec §7). End of speech is the
/// time the <c>user_turn</c> arrived minus its <c>eosToTurnMs</c>; every <c>…Ms</c> value is
/// measured from it (-1 = did not happen). A turn is logged when its reply finished playing, when
/// it was interrupted, or when the next turn begins.
/// </summary>
internal sealed partial class VoiceTurnTelemetry
{
    private readonly ILogger logger;
    private readonly TimeProvider time;
    private readonly Lock gate = new();
    private TurnTimes? turn;

    public VoiceTurnTelemetry(ILogger logger, TimeProvider time)
    {
        this.logger = logger;
        this.time = time;
    }

    public void Begin(UserTurnMessage message)
    {
        lock (this.gate)
        {
            this.LogCurrent(interrupted: false);
            var endOfSpeech = this.time.GetUtcNow() - TimeSpan.FromMilliseconds(message.EosToTurnMs);
            this.turn = new TurnTimes(message.TurnId, endOfSpeech, message.EosToTurnMs, message.SttMs);
        }
    }

    public void Dispatched() => this.Mark(t => t.DispatchMs ??= this.SinceEndOfSpeech(t));

    public void FirstText() => this.Mark(t => t.FirstTextMs ??= this.SinceEndOfSpeech(t));

    public void FirstAudio() => this.Mark(t => t.FirstAudioMs ??= this.SinceEndOfSpeech(t));

    public void ToolRound() => this.Mark(t => t.ToolRound = true);

    public void Complete(bool interrupted)
    {
        lock (this.gate)
        {
            this.LogCurrent(interrupted);
        }
    }

    private void Mark(Action<TurnTimes> update)
    {
        lock (this.gate)
        {
            if (this.turn is { } current)
            {
                update(current);
            }
        }
    }

    private int SinceEndOfSpeech(TurnTimes t) => (int)(this.time.GetUtcNow() - t.EndOfSpeech).TotalMilliseconds;

    private void LogCurrent(bool interrupted)
    {
        if (this.turn is { } current)
        {
            this.turn = null;
            var line = current.ToLogLine(interrupted);
            this.LogTurn(line);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{VoiceTurnLine}")]
    private partial void LogTurn(string voiceTurnLine);

    internal sealed class TurnTimes(string turnId, DateTimeOffset endOfSpeech, int eosToTurnMs, int sttMs)
    {
        public DateTimeOffset EndOfSpeech { get; } = endOfSpeech;

        public int? DispatchMs { get; set; }

        public int? FirstTextMs { get; set; }

        public int? FirstAudioMs { get; set; }

        public bool ToolRound { get; set; }

        public string ToLogLine(bool interrupted)
            => FormattableString.Invariant(
                $"[voice-turn] turn={turnId} engine=pipecat eosToTurnMs={eosToTurnMs} sttMs={sttMs} dispatchMs={DispatchMs ?? -1} agentFirstTextMs={FirstTextMs ?? -1} firstAudioMs={FirstAudioMs ?? -1} toolRound={(ToolRound ? "true" : "false")} interrupted={(interrupted ? "true" : "false")}");
    }
}
```

- [ ] **Step 4: Move the actuator bodies into `VoiceAgentActions`**

`src/Cortex.Contained.Channels.Discord/VoiceAgentActions.cs` (log messages identical to the handler's, so existing log searches keep working):

```csharp
using Cortex.Contained.Contracts.Hub;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// The Bridge → Agent actions a voice turn can take when the user takes the floor, shared by the
/// legacy turn arbiter (<see cref="DiscordVoiceHandler.BuildArbiterCallbacks"/>) and the Pipecat
/// engine. Both are best effort: one retry, then a warning; they never throw.
/// </summary>
internal static partial class VoiceAgentActions
{
    /// <summary>Cancels the in-flight agent generation of the voice conversation.</summary>
    public static async Task AbortGenerationAsync(
        ILogger logger, string conversationId, Func<string, Task> onAbortGeneration, string reason)
    {
        LogHoldBackCancel(logger, reason);
        try
        {
            await onAbortGeneration(conversationId).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // best-effort cross-process abort; never throw out of the actuator
        catch (Exception ex)
        {
            try
            {
                await onAbortGeneration(conversationId).ConfigureAwait(false);
            }
            catch (Exception retryEx)
            {
                LogHoldBackAbortFailed(logger, conversationId, retryEx.Message);
                return;
            }

            LogHoldBackAbortRetried(logger, conversationId, ex.Message);
        }
#pragma warning restore CA1031
    }

    /// <summary>Records what the user actually heard (ending with "…") as the truncated assistant turn.</summary>
    public static async Task CommitInterruptAsync(
        ILogger logger, string conversationId, Func<TurnInterruptedNotification, Task> onTurnInterrupted, PlaybackProgress progress)
    {
        var playedText = PlaybackTruncation.BuildPlayedText(progress);
        var notification = new TurnInterruptedNotification
        {
            ConversationId = conversationId,
            PlayedText = playedText,
        };
        LogBargeInCommitted(logger, playedText.Length);
        try
        {
            await onTurnInterrupted(notification).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // best-effort; a lost notification only makes one turn's history optimistic
        catch (Exception ex)
        {
            try
            {
                await onTurnInterrupted(notification).ConfigureAwait(false);
            }
            catch (Exception retryEx)
            {
                LogBargeInSendFailed(logger, conversationId, retryEx.Message);
                return;
            }

            LogBargeInSendRetried(logger, conversationId, ex.Message);
        }
#pragma warning restore CA1031
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-in: hold-back cancel ({Reason}) — aborting in-flight Agent generation")]
    private static partial void LogHoldBackCancel(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-in: hold-back abort retried after error conv={ConversationId}: {ErrorMessage}")]
    private static partial void LogHoldBackAbortRetried(ILogger logger, string conversationId, string errorMessage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-in: hold-back abort failed (both attempts) conv={ConversationId}: {ErrorMessage}")]
    private static partial void LogHoldBackAbortFailed(ILogger logger, string conversationId, string errorMessage);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-in: barge-in committed, playedText={PlayedTextChars} chars — sending OnTurnInterrupted")]
    private static partial void LogBargeInCommitted(ILogger logger, int playedTextChars);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-in: OnTurnInterrupted retried after error conv={ConversationId}: {ErrorMessage}")]
    private static partial void LogBargeInSendRetried(ILogger logger, string conversationId, string errorMessage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-in: OnTurnInterrupted failed (both attempts) conv={ConversationId}: {ErrorMessage} — that turn's Agent history stays optimistic")]
    private static partial void LogBargeInSendFailed(ILogger logger, string conversationId, string errorMessage);
}
```

In `DiscordVoiceHandler.BuildArbiterCallbacks` keep the signature and XML docs; replace everything from `return new VoiceTurnArbiterCallbacks` to the method's closing brace with:

```csharp
        return new VoiceTurnArbiterCallbacks
        {
            StopPlayback = stopPlayback,
            ReenqueueSentence = reenqueueSentence,
            Classify = classify,

            // Hold-back (phases Committed/Thinking): the user kept talking after the end-of-turn
            // detector committed, so the premature LLM turn is cancelled in the Agent Host before
            // the re-absorbed audio re-runs end-of-turn detection as one continuous turn.
            CancelGenerationAndReabsorb = reason =>
                VoiceAgentActions.AbortGenerationAsync(logger, conversationId, onAbortGeneration, reason),

            // Barge-in commit (phase Speaking, classifier said Real): playback was already stopped;
            // record what the user actually heard as the truncated assistant turn.
            CommitInterrupt = progress =>
                VoiceAgentActions.CommitInterruptAsync(logger, conversationId, onTurnInterrupted, progress),
        };
    }
```

and delete the block that starts with `// ── Turn-arbitration actuator diagnostics` and ends before the `lang-detect` `[LoggerMessage]` (the six methods `LogStaticHoldBackCancel`, `LogStaticHoldBackAbortRetried`, `LogStaticHoldBackAbortFailed`, `LogStaticBargeInCommitted`, `LogStaticBargeInSendRetried`, `LogStaticBargeInSendFailed`).

- [ ] **Step 5: Ratchet, run the tests**

```powershell
dotnet run --project tools\Cortex.CodeQuality -- ratchet --root .
dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~VoiceTurnTelemetry|FullyQualifiedName~BargeIn"
```

Expected: `DiscordVoiceHandler` class-lines drop by about 65 in `quality/baseline.json`; all selected tests pass.

- [ ] **Step 6: Commit**

```powershell
git add src/Cortex.Contained.Channels.Discord/VoiceAgentActions.cs src/Cortex.Contained.Channels.Discord/Dialog/VoiceTurnTelemetry.cs src/Cortex.Contained.Channels.Discord/DiscordVoiceHandler.cs tests/Cortex.Contained.Channels.Discord.Tests/Dialog/VoiceTurnTelemetryTests.cs quality/baseline.json
git commit -m "refactor(voice): share the barge-in abort/commit actions; add the [voice-turn] line" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 16: `IVoiceEngine` and `PipecatVoiceEngine`

**Files:**
- Create: `src/Cortex.Contained.Channels.Discord/IVoiceEngine.cs`, `src/Cortex.Contained.Channels.Discord/Dialog/PipecatVoiceEngine.cs`
- Test: `tests/Cortex.Contained.Channels.Discord.Tests/Dialog/PipecatVoiceEngineTests.cs`

- [ ] **Step 1: Write the failing test**

`tests/Cortex.Contained.Channels.Discord.Tests/Dialog/PipecatVoiceEngineTests.cs` (sinks are locals: a `RecordingAudioSink` field would trip CA1001):

```csharp
using Cortex.Contained.Channels.Discord.Dialog;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class PipecatVoiceEngineTests : IAsyncLifetime
{
    private static readonly Uri DialogUri = new("ws://127.0.0.1:5400/v1/session");

    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));
    private readonly List<FakeDialogSocket> sockets = [];
    private readonly List<InboundMessage> dispatched = [];
    private readonly List<string> aborted = [];
    private readonly List<TurnInterruptedNotification> interrupted = [];
    private readonly ListLogger logger = new();
    private PipecatVoiceEngine engine = null!;

    public Task InitializeAsync()
    {
        var config = new VoiceHandlerConfig
        {
            TenantId = "default",
            GuildId = 1,
            VoiceChannelId = 2,
            LinkedUserId = 42,
            VoiceEngine = VoiceEngineKind.Pipecat,
            DialogUri = DialogUri,
        };
        var agent = new VoiceAgentCallbacks(
            message => { lock (this.dispatched) { this.dispatched.Add(message); } return Task.CompletedTask; },
            conversationId => { lock (this.aborted) { this.aborted.Add(conversationId); } return Task.CompletedTask; },
            notification => { lock (this.interrupted) { this.interrupted.Add(notification); } return Task.CompletedTask; });
        var context = new VoiceEngineContext(config, this.logger, this.time, agent, _ => "Owner");
        this.engine = new PipecatVoiceEngine(context, this.NextSocket);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await this.engine.StopSessionAsync();

    private FakeDialogSocket Socket => this.sockets[^1];

    private FakeDialogSocket NextSocket()
    {
        var socket = new FakeDialogSocket();
        lock (this.sockets)
        {
            this.sockets.Add(socket);
        }

        return socket;
    }

    private async Task StartWithTurnAsync(RecordingAudioSink? sink = null)
    {
        await this.engine.StartSessionAsync(sink ?? new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");
        this.Socket.Receive(new UserTurnMessage { TurnId = "t1", Text = "Log a set.", EosToTurnMs = 380, SttMs = 250 });
        await Eventually.TrueAsync(() => this.dispatched.Count == 1, "dispatch");
    }

    [Fact]
    public async Task StartSession_ConnectsAndStartsTheSession()
    {
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);

        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");
        Assert.Equal(DialogUri, this.Socket.ConnectedTo);
        Assert.Equal(new SessionStartMessage("discord-voice-default", null), this.Socket.SentMessages[0]);
    }

    [Fact]
    public async Task UserTurn_IsDispatchedToTheVoiceConversation()
    {
        await this.StartWithTurnAsync();

        var message = Assert.Single(this.dispatched);
        Assert.Equal("Log a set.", message.Content.Text);
        Assert.Equal("discord-voice-default", message.ConversationId);
        Assert.Equal("true", message.Properties!["voice"]);
        Assert.Equal("Owner", message.Sender.DisplayName);
    }

    [Fact]
    public async Task AgentReply_IsRelayedForTheCurrentTurn()
    {
        await this.StartWithTurnAsync();

        this.engine.OnAgentText("Logging that set. ");
        this.engine.OnAgentSegmentEnd();
        this.engine.OnAgentText("Done.");
        this.engine.OnAgentDone();

        await Eventually.TrueAsync(() => this.Socket.SentMessages.Count == 5, "reply relayed");
        Assert.Equal(
            new DialogMessage[]
            {
                new AgentTextMessage("t1", "Logging that set. "), new AgentToolStartedMessage("t1"),
                new AgentTextMessage("t1", "Done."), new AgentDoneMessage("t1"),
            },
            this.Socket.SentMessages.Skip(1));
    }

    [Fact]
    public async Task AgentText_WithoutATurn_IsDropped()
    {
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");

        this.engine.OnAgentText("Stray text.");

        await Task.Delay(50);
        Assert.Single(this.Socket.SentMessages);
    }

    [Fact]
    public async Task ReplyAudio_IsPlayedToTheSink()
    {
        var sink = new RecordingAudioSink();
        await this.StartWithTurnAsync(sink);

        this.Socket.ReceiveAudio(new byte[DialogAudioPlayer.MonoFrameBytes * 2]);

        await Eventually.TrueAsync(() => sink.Frames.Count == 2, "two 20 ms frames played");
    }

    [Fact]
    public async Task Interrupted_AbortsTheGenerationAndRecordsWhatWasHeard()
    {
        await this.StartWithTurnAsync();

        this.Socket.Receive(new InterruptedMessage("t1", "Logging that set."));

        await Eventually.TrueAsync(() => this.interrupted.Count == 1, "interruption recorded");
        Assert.Equal(["discord-voice-default"], this.aborted);
        Assert.Equal("Logging that set. …", this.interrupted[0].PlayedText);
        this.engine.OnAgentText("Late text.");
        await Task.Delay(50);
        Assert.DoesNotContain(this.Socket.SentMessages, m => m is AgentTextMessage);
    }

    [Fact]
    public async Task Interrupted_DuringAToolRound_DoesNotAbort_AndNothingHeardRecordsNothing()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentSegmentEnd();

        this.Socket.Receive(new InterruptedMessage("t1", string.Empty));
        this.Socket.Receive(new InterruptedMessage("t0", "stale"));

        await Eventually.TrueAsync(() => this.logger.Lines.Any(l => l.Contains("interrupted=true", StringComparison.Ordinal)), "turn logged");
        Assert.Empty(this.aborted);
        Assert.Empty(this.interrupted);
    }

    [Fact]
    public async Task ClosedConnection_ReconnectsAfterTheDelay()
    {
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "first session_start");

        this.sockets[0].Close();
        await Eventually.TrueAsync(() => this.sockets[0].Disposed, "first socket disposed");
        this.time.Advance(PipecatVoiceEngine.ReconnectDelay);

        await Eventually.TrueAsync(() => this.sockets.Count == 2 && this.sockets[1].SentMessages.Count == 1, "second session_start");
    }

    [Fact]
    public async Task OwnerAudio_IsStreamedAs16kMonoFrames_UntilTheStreamEnds()
    {
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");
        using var microphone = new MemoryStream(new byte[MicrophonePump.DiscordFrameBytes]);

        await this.engine.PumpOwnerAudioAsync(microphone, CancellationToken.None);

        await Eventually.TrueAsync(() => this.Socket.SentAudio.Count == 1, "one microphone frame sent");
        Assert.Equal(MicrophonePump.DialogFrameBytes, this.Socket.SentAudio[0].Length);
    }

    [Fact]
    public async Task VoiceTurnLine_IsLoggedWhenTheReplyFinishesPlaying()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Done.");
        this.engine.OnAgentDone();

        this.Socket.Receive(new BotStoppedSpeakingMessage("t1", "Done.", Interrupted: false));

        await Eventually.TrueAsync(() => this.logger.Lines.Any(l => l.StartsWith("[voice-turn] turn=t1", StringComparison.Ordinal)), "turn logged");
    }

    [Fact]
    public void Factory_BuildsTheEngineOnlyForPipecat()
    {
        var legacy = new VoiceHandlerConfig { TenantId = "default", GuildId = 1, VoiceChannelId = 2, LinkedUserId = 42 };
        var callbacks = new VoiceAgentCallbacks(_ => Task.CompletedTask, _ => Task.CompletedTask, _ => Task.CompletedTask);

        Assert.Null(VoiceEngineFactory.Create(new VoiceEngineContext(legacy, this.logger, this.time, callbacks, _ => "x")));
        Assert.IsType<PipecatVoiceEngine>(VoiceEngineFactory.Create(new VoiceEngineContext(
            legacy with { VoiceEngine = VoiceEngineKind.Pipecat }, this.logger, this.time, callbacks, _ => "x")));
    }
}
```

- [ ] **Step 2: Run it to verify it fails**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~PipecatVoiceEngine"`
Expected: build error `CS0246: The type or namespace name 'PipecatVoiceEngine' could not be found`.

- [ ] **Step 3: Implement**

`src/Cortex.Contained.Channels.Discord/IVoiceEngine.cs`:

```csharp
using Cortex.Contained.Channels.Discord.Dialog;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// A voice engine that owns the owner's turn-taking for one <see cref="DiscordVoiceHandler"/>:
/// it hears the owner's audio, decides turns, dispatches them, speaks the agent's streamed reply
/// and handles interruptions. The handler keeps everything Discord-specific (joining, DAVE, the
/// watchdog, proactive rings). The legacy engine is still the handler's own code, used when the
/// handler has no <see cref="IVoiceEngine"/> (removed with it in P4).
/// </summary>
internal interface IVoiceEngine
{
    /// <summary>A voice session began; reply audio goes to <paramref name="sink"/>. Never throws (connects in the background).</summary>
    Task StartSessionAsync(IAudioOutSink sink, CancellationToken ct);

    /// <summary>The voice session ended.</summary>
    Task StopSessionAsync();

    /// <summary>The owner's Discord audio stream (20 ms 48 kHz stereo frames) until it ends or <paramref name="ct"/> is cancelled.</summary>
    Task PumpOwnerAudioAsync(Stream audioIn, CancellationToken ct);

    /// <summary>A chunk of the agent's streamed reply.</summary>
    void OnAgentText(string chunk);

    /// <summary>A pre-tool segment ended: the agent is running a tool; the reply goes on.</summary>
    void OnAgentSegmentEnd();

    /// <summary>The agent's reply is complete.</summary>
    void OnAgentDone();
}

/// <summary>The Bridge → Agent calls a voice engine makes for the voice conversation.</summary>
internal sealed record VoiceAgentCallbacks(
    Func<InboundMessage, Task> OnTranscription,
    Func<string, Task> OnAbortGeneration,
    Func<TurnInterruptedNotification, Task> OnTurnInterrupted);

/// <summary>What a voice engine needs from its handler.</summary>
internal sealed record VoiceEngineContext(
    VoiceHandlerConfig Config,
    ILogger Logger,
    TimeProvider Time,
    VoiceAgentCallbacks Agent,
    Func<ulong, string> DisplayName);

/// <summary>Builds the configured engine; null means the handler's legacy turn logic.</summary>
internal static class VoiceEngineFactory
{
    public static IVoiceEngine? Create(VoiceEngineContext context)
        => context.Config.VoiceEngine == VoiceEngineKind.Pipecat
            ? new PipecatVoiceEngine(context, () => new ClientDialogSocket())
            : null;
}
```

`src/Cortex.Contained.Channels.Discord/Dialog/PipecatVoiceEngine.cs`:

```csharp
using System.Net.WebSockets;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// <see cref="IVoiceEngine"/> backed by the cortex-dialog sidecar (Pipecat). Per voice session it
/// keeps one WebSocket open (reconnecting every <see cref="ReconnectDelay"/> while the session
/// lasts), streams the owner's microphone into it, dispatches each <c>user_turn</c> through the
/// legacy dispatch path, relays the agent's streamed reply as <c>agent_text</c> and plays the
/// reply audio it gets back. On <c>interrupted</c> it aborts the generation (unless a tool round
/// already runs) and records what the user heard.
/// </summary>
internal sealed partial class PipecatVoiceEngine : IVoiceEngine, IDialogHandler
{
    internal static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(2);

    private readonly VoiceEngineContext context;
    private readonly ILogger logger;
    private readonly Func<IDialogSocket> socketFactory;
    private readonly VoiceTurnTelemetry telemetry;
    private readonly string conversationId;
    private CancellationTokenSource? sessionCts;
    private Task? runTask;
    private DialogAudioPlayer? player;
    private volatile DialogClient? client;
    private volatile string? currentTurnId;
    private volatile bool toolRound;
    private volatile bool agentDone;

    public PipecatVoiceEngine(VoiceEngineContext context, Func<IDialogSocket> socketFactory)
    {
        this.context = context;
        this.logger = context.Logger;
        this.socketFactory = socketFactory;
        this.telemetry = new VoiceTurnTelemetry(context.Logger, context.Time);
        this.conversationId = DiscordVoiceHandler.VoiceConversationId(context.Config.TenantId);
    }

    public Task StartSessionAsync(IAudioOutSink sink, CancellationToken ct)
    {
        this.player = new DialogAudioPlayer(sink, this.context.Config.OutputGain);
        this.sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = this.sessionCts.Token;
        this.runTask = Task.Run(() => this.RunAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopSessionAsync()
    {
        if (this.sessionCts is not { } cts)
        {
            return;
        }

        this.sessionCts = null;
        await cts.CancelAsync().ConfigureAwait(false);
        if (this.runTask is { } run)
        {
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        cts.Dispose();
        this.telemetry.Complete(interrupted: false);
        this.currentTurnId = null;
    }

    public async Task PumpOwnerAudioAsync(Stream audioIn, CancellationToken ct)
    {
        var pump = new MicrophonePump(audioIn, pcm => this.client?.PostAudio(pcm), this.context.Time);
        try
        {
            await pump.RunAsync(ct).ConfigureAwait(false);
            this.LogPumpEnded("end of stream");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Session over.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            this.LogPumpEnded(ex.Message);
        }
    }

    public void OnAgentText(string chunk)
    {
        if (this.currentTurnId is { } turnId && this.client is { } connected)
        {
            this.telemetry.FirstText();
            connected.Post(new AgentTextMessage(turnId, chunk));
        }
    }

    public void OnAgentSegmentEnd()
    {
        if (this.currentTurnId is { } turnId && this.client is { } connected)
        {
            this.toolRound = true;
            this.telemetry.ToolRound();
            connected.Post(new AgentToolStartedMessage(turnId));
        }
    }

    public void OnAgentDone()
    {
        if (this.currentTurnId is { } turnId && this.client is { } connected)
        {
            this.agentDone = true;
            connected.Post(new AgentDoneMessage(turnId));
        }
    }

    public Task OnMessageAsync(DialogMessage message) => message switch
    {
        UserTurnMessage turn => this.OnUserTurnAsync(turn),
        InterruptedMessage interrupted => this.OnInterruptedAsync(interrupted),
        BotStoppedSpeakingMessage stopped => this.OnBotStopped(stopped),
        _ => Task.CompletedTask,
    };

    public async Task OnAudioAsync(ReadOnlyMemory<byte> pcm)
    {
        if (this.player is { } output && this.sessionCts is { } cts)
        {
            this.telemetry.FirstAudio();
            await output.PlayAsync(pcm, cts.Token).ConfigureAwait(false);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await this.RunConnectionAsync(ct).ConfigureAwait(false);
            try
            {
                await Task.Delay(ReconnectDelay, this.context.Time, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task RunConnectionAsync(CancellationToken ct)
    {
        var socket = this.socketFactory();
        await using (socket.ConfigureAwait(false))
        {
            try
            {
                await socket.ConnectAsync(this.context.Config.DialogUri, ct).ConfigureAwait(false);
                var connected = new DialogClient(socket);
                connected.Post(new SessionStartMessage(this.conversationId, null));
                this.client = connected;
                this.LogConnected(this.context.Config.DialogUri);
                await connected.RunAsync(this, ct).ConfigureAwait(false);
                this.LogDisconnected();
            }
            catch (Exception ex) when (ex is WebSocketException or IOException && !ct.IsCancellationRequested)
            {
                this.LogConnectionFailed(this.context.Config.DialogUri, ex.Message);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Session over.
            }
            finally
            {
                this.client = null;
            }
        }
    }

    private async Task OnUserTurnAsync(UserTurnMessage turn)
    {
        this.telemetry.Begin(turn);
        this.currentTurnId = turn.TurnId;
        this.toolRound = false;
        this.agentDone = false;
        var userId = this.context.Config.LinkedUserId;
        var outcome = await DiscordVoiceHandler.TryDispatchUtteranceAsync(
            this.logger,
            turn.TurnId,
            userId,
            turn.SttMs,
            turn.Text,
            new VoiceGateDecision(PassesTranscript: true, Result: null),
            this.context.Config.TenantId,
            this.context.DisplayName(userId),
            this.context.Agent.OnTranscription).ConfigureAwait(false);
        if (outcome == DiscordVoiceHandler.UtteranceDispatchOutcome.Dispatched)
        {
            this.telemetry.Dispatched();
        }
    }

    private async Task OnInterruptedAsync(InterruptedMessage interrupted)
    {
        if (interrupted.TurnId != this.currentTurnId)
        {
            return;
        }

        this.currentTurnId = null;
        this.player?.Clear();
        this.telemetry.Complete(interrupted: true);
        if (!this.toolRound && !this.agentDone)
        {
            await VoiceAgentActions.AbortGenerationAsync(
                this.logger, this.conversationId, this.context.Agent.OnAbortGeneration, "pipecat-interrupted").ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(interrupted.PlayedText))
        {
            var progress = new PlaybackProgress([interrupted.PlayedText], null, 0.0);
            await VoiceAgentActions.CommitInterruptAsync(
                this.logger, this.conversationId, this.context.Agent.OnTurnInterrupted, progress).ConfigureAwait(false);
        }
    }

    private Task OnBotStopped(BotStoppedSpeakingMessage stopped)
    {
        if (this.agentDone && stopped.TurnId is not null && stopped.TurnId == this.currentTurnId)
        {
            this.telemetry.Complete(interrupted: false);
        }

        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-dialog: connected to {DialogUri}")]
    private partial void LogConnected(Uri dialogUri);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: connection closed by cortex-dialog; reconnecting")]
    private partial void LogDisconnected();

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-dialog: cannot reach {DialogUri}: {Error}; retrying")]
    private partial void LogConnectionFailed(Uri dialogUri, string error);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-dialog: microphone stream ended: {Error}")]
    private partial void LogPumpEnded(string error);
}
```

- [ ] **Step 4: Run the tests**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~Tests.Dialog"`
Expected: `Passed! ... Passed: 29` (all Dialog tests so far).

- [ ] **Step 5: Commit**

```powershell
git add src/Cortex.Contained.Channels.Discord/IVoiceEngine.cs src/Cortex.Contained.Channels.Discord/Dialog/PipecatVoiceEngine.cs tests/Cortex.Contained.Channels.Discord.Tests/Dialog/PipecatVoiceEngineTests.cs
git commit -m "feat(voice): PipecatVoiceEngine — cortex-dialog session, turn dispatch, reply relay, interruptions" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 17: wire the engine into `DiscordVoiceHandler`

**Files:**
- Modify: `src/Cortex.Contained.Channels.Discord/DiscordVoiceHandler.cs`, `quality/baseline.json`

The handler keeps everything Discord-specific; with an engine it forwards the owner's stream, the agent text and the session lifecycle, and runs no legacy receive loop. Every edit below is old → new.

- [ ] **Step 1: Field and construction**

After `private readonly VoiceWarmup warmup;`:

```csharp

    /// <summary>The cortex-dialog engine (<c>Discord:Voice:Engine=pipecat</c>); null runs the legacy turn logic below.</summary>
    private readonly IVoiceEngine? engine;
```

In the constructor, after the `this.warmup = new VoiceWarmup(...);` line:

```csharp
        this.engine = VoiceEngineFactory.Create(new VoiceEngineContext(
            config, logger, this.timeProvider, new VoiceAgentCallbacks(onTranscription, this.onAbortGeneration, this.onTurnInterrupted), this.DisplayNameOf));
```

- [ ] **Step 2: Agent text**

Replace the bodies of `AcceptTextChunk`, `FlushPendingSentence` and the start of `FlushAccumulator`:

```csharp
    public void AcceptTextChunk(string chunk)
    {
        if (this.engine is { } dialog)
        {
            dialog.OnAgentText(chunk);
        }
        else if (this.voiceOut is { } pipeline)
        {
            this.replyStream.Accept(chunk, pipeline);
        }
    }
```

```csharp
    public void FlushPendingSentence()
    {
        if (this.engine is { } dialog)
        {
            dialog.OnAgentSegmentEnd();
        }
        else if (this.voiceOut is { } pipeline)
        {
            this.replyStream.FlushSegment(pipeline);
        }
    }
```

```csharp
    public void FlushAccumulator()
    {
        if (this.engine is { } dialog)
        {
            dialog.OnAgentDone();
            return;
        }

        if (this.voiceOut is not { } pipeline)
        {
            return;
        }
```

(the rest of `FlushAccumulator` is unchanged).

- [ ] **Step 3: Join — shared sink, extracted pipeline construction, engine start**

In `JoinVoiceChannelAsync` replace

```csharp
            // One pipeline per voice session. Disposed in LeaveVoiceChannelAsync.
            var sink = new DiscordAudioOutSink(this.audioOutStream);
```

through the end of the `this.voiceOut = new VoiceOutPipeline(...) { SegmentPlaybackReached = this.replyStream.OnSegmentMarkerPlayed };` statement (including the `voiceOutOptions` block and its comment) with

```csharp
            // One pipeline per voice session. Disposed in LeaveVoiceChannelAsync. The sink is
            // shared: with the Pipecat engine its reply audio is written to the same stream.
            var sink = new SharedAudioOutSink(new DiscordAudioOutSink(this.audioOutStream));
            this.voiceOut = this.CreateVoiceOut(sink);
```

and replace `            this.replyStream.Reset();` with

```csharp
            this.replyStream.Reset();
            if (this.engine is { } dialog)
            {
                await dialog.StartSessionAsync(sink, this.sessionCts.Token).ConfigureAwait(false);
            }
```

Directly above `private async Task LeaveVoiceChannelAsync()` add:

```csharp
    /// <summary>
    /// The session's voice-out pipeline. onResponsePlaybackComplete fires when the in-band
    /// end-of-response marker reaches playback (the agent's whole answer has been spoken) and no
    /// barge-in superseded it → back to Listening; without it Phase stayed Speaking and every
    /// normal answer was mis-read as a barge-in. turnArbiter is assigned after this; the callback
    /// only runs later, on the playback thread, by which time it is set.
    /// </summary>
    private VoiceOutPipeline CreateVoiceOut(IAudioOutSink sink)
    {
        var voiceOutOptions = new VoiceOutOptions
        {
            OutputGain = this.config.OutputGain,
            SourceSampleRate = this.tts.OutputFormat.SampleRate,
        };
        return new VoiceOutPipeline(
            this.tts,
            sink,
            voiceOutOptions,
            this.logger,
            onResponsePlaybackComplete: () => this.turnArbiter?.OnAgentFinished(),
            defaultLanguageHintProvider: () => this.config.LanguageStore?.GetCurrent(this.LanguageChannelKey),
            noticeGender: this.config.VoiceGender) { SegmentPlaybackReached = this.replyStream.OnSegmentMarkerPlayed };
    }

    private string DisplayNameOf(ulong userId)
        => this.client.GetUser(userId) is { } u
            ? (u.GlobalName ?? u.Username)
            : userId.ToString(System.Globalization.CultureInfo.InvariantCulture);

```

and in `ProcessUserAudioAsync` replace

```csharp
            var displayName = this.client.GetUser(state.UserId) is { } u
                ? (u.GlobalName ?? u.Username)
                : state.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture);
```

with `            var displayName = this.DisplayNameOf(state.UserId);`.

- [ ] **Step 4: Leave and failed join stop the engine**

At the start of both `LeaveVoiceChannelAsync()` and `CleanupAfterJoinFailureAsync()`:

```csharp
        if (this.engine is { } dialog)
        {
            await dialog.StopSessionAsync().ConfigureAwait(false);
        }

```

- [ ] **Step 5: Owner audio goes to the engine; no legacy receive loop**

Replace `OnAudioStreamCreated` with:

```csharp
    private Task OnAudioStreamCreated(ulong userId, AudioInStream audioStream)
    {
        this.LogAudioStreamCreated(userId);

        var ct = this.sessionCts?.Token ?? CancellationToken.None;
        if (this.engine is { } dialog)
        {
            // Pipecat hears only the owner; other speakers are ignored, as in the legacy owner filter.
            if (userId == this.config.LinkedUserId)
            {
                _ = Task.Run(() => dialog.PumpOwnerAudioAsync(audioStream, ct), ct);
            }

            return Task.CompletedTask;
        }

        var state = new UserAudioState(userId);
        this.userAudioStates[userId] = state;

        _ = Task.Run(() => ReceiveUserAudioAsync(userId, audioStream, state, ct), ct);

        return Task.CompletedTask;
    }
```

(`OnAudioStreamDestroyed` needs no change: with an engine no `UserAudioState` exists, so it does nothing.)

- [ ] **Step 6: Ratchet, build, run all Discord tests**

```powershell
dotnet run --project tools\Cortex.CodeQuality -- ratchet --root .
dotnet test tests\Cortex.Contained.Channels.Discord.Tests
```

Expected: `quality/baseline.json` ends at `DiscordVoiceHandler` class-lines **1506** (was 1520 before Task 15) and `JoinVoiceChannelAsync` function-lines **90** (was 98); `Passed! ... Passed: 429`.

- [ ] **Step 7: Commit**

```powershell
git add src/Cortex.Contained.Channels.Discord/DiscordVoiceHandler.cs quality/baseline.json
git commit -m "feat(voice): run Discord voice turns through the Pipecat engine when selected" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 18: compose service, sidecar lifecycle with readiness, deploy pull

**Files:**
- Modify: `docker-compose.yml` (new `dialog` service after `stt`), `src/Cortex.Contained.Bridge/Speech/DockerComposeCommandRunner.cs`, `src/Cortex.Contained.Bridge/Program.cs`, `scripts/Self-Update.ps1`, `tests/deployment/test_build_options.py`, `quality/baseline.json`
- Create: `src/Cortex.Contained.Bridge/Speech/IDialogComposeRunner.cs`, `Speech/DialogReadinessProbe.cs`, `Speech/DialogSidecarLifecycle.cs`
- Test: `tests/Cortex.Contained.Bridge.Tests/Speech/DialogSidecarLifecycleTests.cs`

- [ ] **Step 1: Write the failing tests**

`tests/Cortex.Contained.Bridge.Tests/Speech/DialogSidecarLifecycleTests.cs`:

```csharp
using System.Net;
using Cortex.Contained.Bridge.Speech;
using Cortex.Contained.Channels.Discord;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Bridge.Tests.Speech;

public sealed class DialogSidecarLifecycleTests
{
    private readonly IDialogComposeRunner runner = Substitute.For<IDialogComposeRunner>();
    private readonly IDialogReadinessProbe probe = Substitute.For<IDialogReadinessProbe>();

    private DialogSidecarLifecycle Sut() => new(this.runner, this.probe, NullLogger<DialogSidecarLifecycle>.Instance)
    {
        ReadyPollInterval = TimeSpan.Zero,
        ReadyPollAttempts = 3,
    };

    [Fact]
    public void IsWanted_OnlyForThePipecatEngine()
    {
        Assert.True(DialogSidecarLifecycle.IsWanted(new DiscordChannelOptions { BotToken = "t", VoiceEngine = VoiceEngineKind.Pipecat }));
        Assert.False(DialogSidecarLifecycle.IsWanted(new DiscordChannelOptions { BotToken = "t" }));
        Assert.False(DialogSidecarLifecycle.IsWanted(null));
    }

    [Fact]
    public async Task Enabled_NotRunning_StartsAndWaitsUntilReady()
    {
        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(false);
        this.runner.StartDialogAsync(Arg.Any<CancellationToken>()).Returns(true);
        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(false, true);

        await this.Sut().ReconcileAsync(enabled: true, CancellationToken.None);

        await this.runner.Received(1).StartDialogAsync(Arg.Any<CancellationToken>());
        await this.probe.Received(2).IsReadyAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Enabled_StartFails_DoesNotPoll()
    {
        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(false);
        this.runner.StartDialogAsync(Arg.Any<CancellationToken>()).Returns(false);

        await this.Sut().ReconcileAsync(enabled: true, CancellationToken.None);

        await this.probe.DidNotReceive().IsReadyAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Enabled_NeverReady_GivesUpAfterTheAttempts()
    {
        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(true);
        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(false);

        await this.Sut().ReconcileAsync(enabled: true, CancellationToken.None);

        await this.runner.DidNotReceive().StartDialogAsync(Arg.Any<CancellationToken>());
        await this.probe.Received(3).IsReadyAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Disabled_Running_Stops()
    {
        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(true);

        await this.Sut().ReconcileAsync(enabled: false, CancellationToken.None);

        await this.runner.Received(1).StopDialogAsync(Arg.Any<CancellationToken>());
        await this.probe.DidNotReceive().IsReadyAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunnerThrows_DoesNotPropagate()
    {
        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>())
            .Returns<bool>(_ => throw new InvalidOperationException("docker exploded"));

        await this.Sut().ReconcileAsync(enabled: true, CancellationToken.None);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"status":"ok","version":"0.1.4","sessions":0}""", true)]
    [InlineData(HttpStatusCode.OK, """{"status":"starting"}""", false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", false)]
    public async Task Probe_ReadyOnlyWhenHealthSaysOk(HttpStatusCode status, string body, bool ready)
    {
        using var client = new HttpClient(new StubHandler(status, body)) { BaseAddress = new Uri("http://127.0.0.1:5400") };
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(DialogReadinessProbe.HttpClientName).Returns(client);

        Assert.Equal(ready, await new DialogReadinessProbe(factory).IsReadyAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Probe_ConnectionRefused_IsNotReady()
    {
        using var client = new HttpClient(new ThrowingHandler()) { BaseAddress = new Uri("http://127.0.0.1:5400") };
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(DialogReadinessProbe.HttpClientName).Returns(client);

        Assert.False(await new DialogReadinessProbe(factory).IsReadyAsync(CancellationToken.None));
    }

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused"));
    }
}
```

In `tests/deployment/test_build_options.py`, extend the image tuple of `test_released_speech_images_are_pinned_by_digest`:

```python
        images = (("stt", "whisper-stt", "WHISPER_STT_IMAGE"),
                  ("uni-voices", "uni-voices", "UNIVOICES_IMAGE"),
                  ("dialog", "cortex-dialog", "CORTEX_DIALOG_IMAGE"))
```

and add two tests to the class:

```python
    def test_dialog_sidecar_is_cpu_only_loopback_and_on_the_voice_profile(self):
        compose = (ROOT / "docker-compose.yml").read_text(encoding="utf-8")
        block = re.search(r"(?ms)^  dialog:\n(.*?)(?=^  [a-z][\w-]*:|\Z)", compose).group(1)
        self.assertIn("    container_name: cortex-dialog\n", block)
        self.assertIn("    profiles: [voice]\n", block)
        self.assertIn('      - "127.0.0.1:5400:8000"\n', block)
        self.assertIn('      DIALOG_STT_URL: "http://stt:8000"\n', block)
        self.assertIn('      DIALOG_TTS_URL: "http://uni-voices:8000"\n', block)
        self.assertNotIn("nvidia", block)

    def test_self_update_pulls_the_pinned_dialog_image_before_restarting_the_bridge(self):
        script = (ROOT / "scripts" / "Self-Update.ps1").read_text(encoding="utf-8")
        pull = script.index("--profile voice pull dialog")
        self.assertLess(pull, script.index("# --- 7. Deploy: containers, then MSIX"))
```

- [ ] **Step 2: Run them to verify they fail**

```powershell
python -m unittest discover -s tests\deployment -p "test_build_options.py" -k pinned -k dialog
dotnet test tests\Cortex.Contained.Bridge.Tests --filter "FullyQualifiedName~DialogSidecarLifecycle"
```

Expected: Python: `FAILED (failures=1, errors=2)` (no `dialog` block: `unexpectedly None` / `'NoneType' object has no attribute 'group'`; no pull: `ValueError: substring not found`); .NET: build error `CS0246: ... 'IDialogComposeRunner' could not be found`.

- [ ] **Step 3: Lifecycle, runner, probe**

`src/Cortex.Contained.Bridge/Speech/IDialogComposeRunner.cs`:

```csharp
namespace Cortex.Contained.Bridge.Speech;

/// <summary>
/// Narrow seam over the `docker compose` CLI for the dialog sidecar (cortex-dialog, container
/// <c>cortex-dialog</c>, profile <c>voice</c>). Implemented by <see cref="DockerComposeCommandRunner"/>.
/// </summary>
public interface IDialogComposeRunner
{
    /// <summary>`docker compose --profile voice up -d dialog`. Returns true on exit 0.</summary>
    Task<bool> StartDialogAsync(CancellationToken cancellationToken);

    /// <summary>`docker compose --profile voice stop dialog`. Returns true on exit 0.</summary>
    Task<bool> StopDialogAsync(CancellationToken cancellationToken);

    /// <summary>True if the `cortex-dialog` container is currently running.</summary>
    Task<bool> IsDialogRunningAsync(CancellationToken cancellationToken);
}

/// <summary>One bounded readiness poll of cortex-dialog's <c>GET /health</c>.</summary>
public interface IDialogReadinessProbe
{
    /// <summary>True when the sidecar answers 200 with <c>"status":"ok"</c>; never throws.</summary>
    Task<bool> IsReadyAsync(CancellationToken cancellationToken);
}
```

`src/Cortex.Contained.Bridge/Speech/DialogReadinessProbe.cs`:

```csharp
using System.Text.Json;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>Polls cortex-dialog's <c>GET /health</c> through the <c>dialog-sidecar</c> HttpClient.</summary>
public sealed class DialogReadinessProbe : IDialogReadinessProbe
{
    internal const string HttpClientName = "dialog-sidecar";
    internal static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(2);

    private readonly IHttpClientFactory httpFactory;

    public DialogReadinessProbe(IHttpClientFactory httpFactory)
    {
        this.httpFactory = httpFactory;
    }

    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        using var poll = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        poll.CancelAfter(PollTimeout);
        try
        {
            using var response = await this.httpFactory.CreateClient(HttpClientName)
                .GetAsync("/health", poll.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            using var doc = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(poll.Token).ConfigureAwait(false),
                cancellationToken: poll.Token).ConfigureAwait(false);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("status", out var status)
                && status.ValueKind == JsonValueKind.String
                && status.GetString() == "ok";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException
            && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
```

`src/Cortex.Contained.Bridge/Speech/DialogSidecarLifecycle.cs`:

```csharp
using Cortex.Contained.Channels.Discord;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Bridge.Speech;

/// <summary>
/// Converges the dialog sidecar (cortex-dialog) with the Discord voice engine: it runs only when
/// <c>Discord:Voice:Engine=pipecat</c>. Starting waits (bounded) until <c>/health</c> answers, so
/// the log says when the engine is usable. Mirrors <see cref="SttSidecarLifecycle"/>: failures are
/// logged, never propagated, so fire-and-forget startup cannot fault.
/// </summary>
public sealed partial class DialogSidecarLifecycle
{
    private readonly IDialogComposeRunner runner;
    private readonly IDialogReadinessProbe probe;
    private readonly ILogger<DialogSidecarLifecycle> logger;
    private readonly TimeProvider time;

    public DialogSidecarLifecycle(
        IDialogComposeRunner runner, IDialogReadinessProbe probe, ILogger<DialogSidecarLifecycle> logger, TimeProvider? time = null)
    {
        this.runner = runner;
        this.probe = probe;
        this.logger = logger;
        this.time = time ?? TimeProvider.System;
    }

    /// <summary>Gap between readiness polls after a start.</summary>
    internal TimeSpan ReadyPollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Readiness polls before giving up (the image's own healthcheck keeps watching).</summary>
    internal int ReadyPollAttempts { get; init; } = 30;

    /// <summary>Whether the configured Discord voice engine needs cortex-dialog.</summary>
    public static bool IsWanted(DiscordChannelOptions? options) => options?.VoiceEngine == VoiceEngineKind.Pipecat;

    public async Task ReconcileAsync(bool enabled, CancellationToken cancellationToken)
    {
        try
        {
            var running = await this.runner.IsDialogRunningAsync(cancellationToken).ConfigureAwait(false);
            if (!enabled)
            {
                if (running)
                {
                    this.LogStopping();
                    await this.runner.StopDialogAsync(cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            if (!running)
            {
                this.LogStarting();
                if (!await this.runner.StartDialogAsync(cancellationToken).ConfigureAwait(false))
                {
                    this.LogStartFailed();
                    return;
                }
            }

            await this.WaitReadyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.LogReconcileFailed(ex.Message);
        }
    }

    private async Task WaitReadyAsync(CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < this.ReadyPollAttempts; attempt++)
        {
            if (await this.probe.IsReadyAsync(cancellationToken).ConfigureAwait(false))
            {
                this.LogReady();
                return;
            }

            await Task.Delay(this.ReadyPollInterval, this.time, cancellationToken).ConfigureAwait(false);
        }

        this.LogNotReady(this.ReadyPollAttempts);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "cortex-dialog sidecar down — starting it (Discord voice engine: pipecat)")]
    private partial void LogStarting();

    [LoggerMessage(Level = LogLevel.Information, Message = "Discord voice engine is not pipecat — stopping cortex-dialog")]
    private partial void LogStopping();

    [LoggerMessage(Level = LogLevel.Warning, Message = "cortex-dialog failed to start (docker compose --profile voice up -d dialog)")]
    private partial void LogStartFailed();

    [LoggerMessage(Level = LogLevel.Information, Message = "cortex-dialog ready")]
    private partial void LogReady();

    [LoggerMessage(Level = LogLevel.Warning, Message = "cortex-dialog not ready after {Attempts} polls; voice sessions will keep retrying")]
    private partial void LogNotReady(int attempts);

    [LoggerMessage(Level = LogLevel.Warning, Message = "cortex-dialog reconcile failed: {Error}")]
    private partial void LogReconcileFailed(string error);
}
```

In `DockerComposeCommandRunner`: add `, IDialogComposeRunner` to the implemented interfaces, the constant `private const string DialogContainerName = "cortex-dialog";` after `RerankerContainerName`, and before `StartEmbeddingsAsync`:

```csharp
    /// <inheritdoc />
    public Task<bool> StartDialogAsync(CancellationToken cancellationToken)
        => this.RunCommandAsync(
            $"compose -f \"{this.composeFilePath}\" --profile voice up -d dialog",
            StartTimeout,
            cancellationToken);

    /// <inheritdoc />
    public Task<bool> StopDialogAsync(CancellationToken cancellationToken)
        => this.RunCommandAsync(
            $"compose -f \"{this.composeFilePath}\" --profile voice stop dialog",
            ShortTimeout,
            cancellationToken);

    /// <inheritdoc />
    public Task<bool> IsDialogRunningAsync(CancellationToken cancellationToken)
        => this.IsContainerRunningAsync(DialogContainerName, cancellationToken);

```

In `Program.cs`, after `builder.Services.AddSingleton<Cortex.Contained.Bridge.Speech.SttSidecarLifecycle>();`:

```csharp
builder.Services.AddSingleton<Cortex.Contained.Bridge.Speech.IDialogComposeRunner>(
    sp => sp.GetRequiredService<Cortex.Contained.Bridge.Speech.DockerComposeCommandRunner>());
builder.Services.AddHttpClient(Cortex.Contained.Bridge.Speech.DialogReadinessProbe.HttpClientName, c => c.BaseAddress = new Uri("http://127.0.0.1:5400"));
builder.Services.AddSingleton<Cortex.Contained.Bridge.Speech.IDialogReadinessProbe, Cortex.Contained.Bridge.Speech.DialogReadinessProbe>();
builder.Services.AddSingleton<Cortex.Contained.Bridge.Speech.DialogSidecarLifecycle>();
```

and before `// --- Embeddings sidecar lifecycle: converge with memory enable flag at startup ---`:

```csharp
// --- Dialog sidecar lifecycle: running only while Discord voice uses the pipecat engine ---
{
    var dialogLifecycle = app.Services.GetRequiredService<Cortex.Contained.Bridge.Speech.DialogSidecarLifecycle>();
    var dialogWanted = Cortex.Contained.Bridge.Speech.DialogSidecarLifecycle.IsWanted(app.Services.GetService<DiscordChannelOptions>());
    _ = Task.Run(() => dialogLifecycle.ReconcileAsync(dialogWanted, CancellationToken.None));
}

```

(Decisions live in `IsWanted`, so `<Main>` gains no complexity.)

- [ ] **Step 4: The compose service, pinned to the released digest**

Resolve the digest of the release from Task 10 (`$N` is its run number) and insert the service after `stt`:

```powershell
docker pull "ghcr.io/yury-opolev/cortex-dialog:0.1.$N"
$image = docker inspect --format '{{index .RepoDigests 0}}' "ghcr.io/yury-opolev/cortex-dialog:0.1.$N"   # ghcr.io/yury-opolev/cortex-dialog@sha256:<64 hex>
$block = @"

  # Dialog engine sidecar (cortex-dialog submodule, lib/cortex-dialog): Pipecat with Silero VAD and
  # Smart Turn v3 on the CPU, one pipeline per Discord voice session over a loopback WebSocket. It
  # reaches cortex-stt and cortex-uni-voices by service name. The Bridge's DialogSidecarLifecycle
  # starts it only with Discord:Voice:Engine=pipecat; profiles:[voice] keeps it out of the default
  # up. For local builds, set CORTEX_DIALOG_IMAGE=cortex-dialog:dev before `docker compose build dialog`.
  dialog:
    image: "`${CORTEX_DIALOG_IMAGE:-$image}"
    build:
      context: ./lib/cortex-dialog
    container_name: cortex-dialog
    profiles: [voice]
    environment:
      DIALOG_STT_URL: "http://stt:8000"
      DIALOG_TTS_URL: "http://uni-voices:8000"
    ports:
      - "127.0.0.1:5400:8000"
    networks:
      - cortex-internal
    restart: unless-stopped
"@
$compose = [IO.File]::ReadAllText("docker-compose.yml")
$anchor = "  # Embeddings provider for the semantic memory system."
$compose = $compose.Replace($anchor, $block.TrimStart("`r", "`n").Replace("`r`n", "`n") + "`n`n" + $anchor)
[IO.File]::WriteAllText("docker-compose.yml", $compose)
docker compose --profile voice config --services
```

Expected: the services list includes `dialog`; `git diff docker-compose.yml` shows only the new block, with `image: "${CORTEX_DIALOG_IMAGE:-ghcr.io/yury-opolev/cortex-dialog@sha256:...}"`.

- [ ] **Step 5: Pull the dialog image during Self-Update**

In `scripts/Self-Update.ps1`, directly above `    # --- 7. Deploy: containers, then MSIX ------------------------------------`:

```powershell
    # cortex-dialog (Discord:Voice:Engine=pipecat) is pinned by digest. Pull it before the Bridge restarts so
    # the Bridge's 60 s `compose up dialog` never waits on a download. Best effort: the legacy engine needs none.
    Say "pulling the pinned cortex-dialog image..."
    & docker compose -f (Join-Path $repoRoot 'docker-compose.yml') --profile voice pull dialog 2>&1 | ForEach-Object { Say "docker: $_" 'Gray' }
    $global:LASTEXITCODE = 0

```

- [ ] **Step 6: Run the tests**

```powershell
python -m unittest discover -s tests\deployment -p "test_*.py"
dotnet run --project tools\Cortex.CodeQuality -- ratchet --root .
dotnet test tests\Cortex.Contained.Bridge.Tests
```

Expected: deployment tests `OK` (the publish test takes a few minutes); `Source quality: ... 0 errors.` (Program `<Main>` lines settle at 881, complexity 57); Bridge `Passed! ... Passed: 2198`.

- [ ] **Step 7: Commit**

```powershell
git add docker-compose.yml scripts/Self-Update.ps1 tests/deployment/test_build_options.py src/Cortex.Contained.Bridge/Speech/IDialogComposeRunner.cs src/Cortex.Contained.Bridge/Speech/DialogReadinessProbe.cs src/Cortex.Contained.Bridge/Speech/DialogSidecarLifecycle.cs src/Cortex.Contained.Bridge/Speech/DockerComposeCommandRunner.cs src/Cortex.Contained.Bridge/Program.cs tests/Cortex.Contained.Bridge.Tests/Speech/DialogSidecarLifecycleTests.cs quality/baseline.json
git commit -m "feat(voice): cortex-dialog compose service, Bridge lifecycle with readiness, pull on self-update" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 19: documentation

**Files:**
- Create: `docs/voice-dialog-engine.md`
- Modify: `docs/self-update.md`, `CLAUDE.md`

- [ ] **Step 1: Write `docs/voice-dialog-engine.md`**

````markdown
# Voice dialog engine (Pipecat, `cortex-dialog`)

Discord voice turn-taking can run in a sidecar instead of the Bridge: `cortex-dialog`
(`lib/cortex-dialog`, Pipecat 1.19, CPU only). Spec: `docs/superpowers/specs/2026-12-21-natural-voice-dialog-design.md`.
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

Only the selected engine is built. With `pipecat` the Bridge never resolves the legacy streaming
STT or the LiveKit turn detector (`DiscordChannelOptionsReader.LegacyVoiceServices`), runs no RMS
VAD/receive loop, and the Bridge starts `cortex-dialog` at startup (`DialogSidecarLifecycle`,
`docker compose --profile voice up -d dialog`, then polls `/health`). There is no per-session
fallback to the legacy engine.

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
        (unless a tool round runs) and records what was heard (OnTurnInterrupted, "…")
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
| dialog → Bridge | `interrupted {turnId, playedText}` | abort + history truncation |
| Bridge → dialog | `speak {id, text, language}` / `cancel {turnId}` | P2 / handled by the sidecar |
| dialog → Bridge | `turn_confirmed` / `turn_resumed` | P3 |

Messages for any turn but the active one are dropped on both sides.

## Configuration of the sidecar

Compose sets `DIALOG_STT_URL=http://stt:8000` and `DIALOG_TTS_URL=http://uni-voices:8000`; the
other `DIALOG_*` variables (voices, VAD, silence cap 3 s, STT budget 10 s) are listed in
`lib/cortex-dialog/README.md`. The image is pinned by digest (`CORTEX_DIALOG_IMAGE` overrides it
for a local build); `Self-Update.ps1` pulls it before the Bridge restarts.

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

Each clip streams at real-time pace with 2.5 s trailing silence; a fake agent answers every
`user_turn` with "Okay, got it." The report gives end of speech → `user_turn` and → first audio
(median/p90). **Gate (exit 0):** median end of speech → `user_turn` ≤ 60 % of the legacy
`endOfSpeechToTranscriptMs` median, every speech clip exactly one `user_turn`, no `user_turn`
for a non-speech clip.

## Not yet in P0 (P2)

Speaker verification of turns; proactive speech through `speak` (greeting and proactive messages
still use the Bridge's TTS pipeline on the same Opus stream); the spoken "can't hear you" notice
and sidecar restart on socket loss (P0 reconnects every 2 s); backchannel-aware interruptions and
pause/resume; clause-first TTS chunking; the voice-id enrollment wizard (needs the legacy engine).
````

- [ ] **Step 2: Link it**

In `CLAUDE.md`, add to "Reference docs" after the Self-update entry:

```markdown
- [Voice dialog engine](docs/voice-dialog-engine.md) — the Pipecat `cortex-dialog` sidecar behind `Discord:Voice:Engine=pipecat`: protocol, configuration, `[voice-turn]` telemetry, offline harness and gate
```

In `docs/self-update.md`, after the paragraph ending "…pinning a different whisper-stt digest after its promotion gate: see [STT backend evaluation](stt-backend-evaluation.md).":

```markdown
The dialog sidecar (`cortex-dialog`, used with `Discord:Voice:Engine=pipecat`) is pinned the same
way (`CORTEX_DIALOG_IMAGE` for a local build). The deploy pulls the pinned image before the Bridge
restarts, so the Bridge can start it within its 60 s compose window. See
[Voice dialog engine](voice-dialog-engine.md).
```

- [ ] **Step 3: Commit**

```powershell
git add docs/voice-dialog-engine.md docs/self-update.md CLAUDE.md
git commit -m "docs(voice): the Pipecat dialog engine, protocol, telemetry and harness" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 20 (operational): deploy, run the offline gate, short live session

- [ ] **Step 1: Full test run and deploy (engine still legacy)**

```powershell
dotnet test cortex-contained.sln
.\scripts\Self-Update.ps1 -Schedule -SkipPull
```

Expected: all suites pass; the deploy is scheduled (the coda session ends when the Bridge restarts; it auto-rolls back on a failed health check). Voice behaviour is unchanged — the default engine is `legacy`.

- [ ] **Step 2: Offline gate**

Run the three commands of `docs/voice-dialog-engine.md` → "Offline harness and the P0 gate" (`dialog` can be started by hand for this; the Bridge does not need to run it yet).
Expected: `artifacts\voice\dialog-harness.json` with `"gatePassed": true`, no `lostTurns`, no `falseTurns`. If the gate fails, stop: record the report under "Results" in `docs/voice-dialog-engine.md` and report to the owner (spec §8: "Otherwise stop and report"). Check the Russian clips' turn decisions separately (`--manifest` only, then compare `eosToTurnMs` of `ru/*`): if Smart Turn is poor in Russian, note it for P2's silence-cap fallback (spec §10).

- [ ] **Step 3: Switch on and live-check**

Add `VoiceEngine: pipecat` under `channels.discord.settings` in `%LOCALAPPDATA%\Cortex\cortex.yml`, restart the Bridge (tray → restart, or `-Schedule` again), check `cortex-dialog ready` in the Bridge log, join voice and hold a short conversation (≥ 10 turns, including one tool turn and one interruption). Then:

```powershell
python scripts\voice-turn-report.py --from (Get-Date -Format yyyy-MM-dd) --json
```

Expected: the `pipecat` section shows every turn; end of speech → first audio median at least 40 % better than the legacy 9.0 s, no lost turns. To roll back: remove the setting and restart.

- [ ] **Step 4: Record and commit the results**

Append a `## Results (P0)` section to `docs/voice-dialog-engine.md` with the harness medians/p90, the legacy baseline and the live `pipecat` numbers (counts and timings only), then:

```powershell
git add docs/voice-dialog-engine.md
git commit -m "docs(voice): P0 dialog engine gate results" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

## Self-review

- **Spec coverage (P0 row of §8 plus the task's scope):** sidecar with Silero + Smart Turn + STT/TTS adapters + agent adapter without preemption (Tasks 2–9); full §5 message set defined on both sides (Tasks 2, 13); Bridge engine behind `Discord:Voice:Engine=pipecat` with exclusive construction (Tasks 12, 16, 17); compose + lifecycle + readiness + deploy pull (Task 18); offline harness and gate (Tasks 8, 11, 20); `[voice-turn]` line (Task 15) and report (Task 11); docs (Tasks 10, 19). §4.2 voice-id, proactive `speak`, sidecar-down notice and §4.3/§4.4 resume are P2 by the spec's phase table and listed as such.
- **Types and names:** `VoiceEngineKind`/`VoiceEngineOption` (12) → `DiscordChannelOptions.VoiceEngine/DialogUri`, `VoiceHandlerConfig.VoiceEngine/DialogUri` (12) → `VoiceEngineFactory` (16) and `DialogSidecarLifecycle.IsWanted` (18); `DialogClient.Serialize/Parse`, `DialogFrame.Json/Pcm` (13) used by `FakeDialogSocket` (13) and the engine (16); `MicrophonePump.DiscordFrameBytes/DialogFrameBytes`, `DialogAudioPlayer.MonoFrameBytes` (14) used in engine tests (16); `ListLogger` (15) used in 16; `VoiceAgentActions` (15) used by `BuildArbiterCallbacks` (15) and the engine (16); Python `UserTurn` fields ↔ C# `UserTurnMessage` (`turnId, text, language, preemptive, audioMs, eosToTurnMs, sttMs`).
- **No placeholders:** the only run-time values are the release run number `$N` and the image digest, both obtained by the commands that use them (Tasks 10 and 18).
