# Voice performance: measuring live conversations

How fast Emma answers in Discord voice, measured from your real conversations. The logs hold
timings only, never words.

## Quick start

```powershell
cd C:\Users\yurio\Documents\github\cortex-agent
.\scripts\Show-VoiceReport.ps1            # today
.\scripts\Show-VoiceReport.ps1 -Days 7    # the last 7 days
.\scripts\Show-VoiceReport.ps1 -From 2026-12-22 -To 2026-12-28
```

Example output (22 Dec 2026, first day on Pipecat + CT2 STT):

```
Stage                                 Median P90   Target            Status
End of speech -> Emma starts speaking 5.9 s  8.4 s <= 3.5 s / <= 6 s OVER / OVER
  ...turn end decided at              1.7 s  3.1 s
  ...transcript ready (STT) at        1.4 s  2.7 s
  ...sent to the agent at             2.3 s  3.2 s
  ...first reply text (LLM) at        4.5 s  5.3 s
Turns that used tools -> first audio  6.5 s  8.5 s

Turns: 26 (with tools: 18, rejected by speaker check: 0)
Interrupted by you: 0%   false interruptions: 1 (1.92 per 50 turns, target <= 1: OVER)
Early start (preemption): 4 of 26 turns (15.4%)
```

Requirements: Python 3 on PATH; the Bridge logs in `%LOCALAPPDATA%\Cortex\logs` (kept by the Bridge).

## How to read it

Every time is measured **from the moment you stopped speaking**, so the stages are points on one
timeline, not durations to add up.

| Line | What it means | What moves it |
|---|---|---|
| End of speech → Emma starts speaking | The headline: how long you wait. **Median** = a typical turn, **P90** = the slow 1 in 10 | everything below |
| turn end decided at | Silence detected + Smart Turn decided you finished (includes a short deliberate hold) | dialog sidecar turn settings |
| transcript ready (STT) at | Whisper (CT2) finished the transcript; runs in parallel with the turn decision | STT model/backend |
| sent to the agent at | the turn was handed to Emma | the later of the two above |
| first reply text (LLM) at | Emma's first words of the reply exist | LLM model, prompt size, tools |
| Turns that used tools | the same headline for turns where Emma called a tool (calendar, memory, search…) | tool speed, "speak before tools" |
| false interruptions | Emma stopped because she thought you interrupted, but you only said "uh-huh" | backchannel lexicon |
| rejected by speaker check | turns dropped because the voice didn't match yours | should be 0 for you |
| Early start (preemption) | turns where Emma started thinking before the turn was confirmed | — |

**Targets** (from the design spec): median ≤ 3.5 s, P90 ≤ 6 s, false interruptions ≤ 1 per 50 turns.
**Before the voice work:** median 9.0 s, P90 16.7 s.

Where the time goes: subtract neighbouring lines. In the example, the agent got the turn at 2.3 s
and had first text at 4.5 s, so the LLM took about 2.2 s; audio started ~1.4 s later (TTS of the first
clause plus Discord). Most turns used tools, which is why the median is above target.

## Comparing before and after a change

1. Before deploying a change, note the report for the previous days:
   `.\scripts\Show-VoiceReport.ps1 -From <a week ago> -To <deploy day - 1>`.
2. Deploy, use voice normally for a few days.
3. Run the same report for the days after: `-From <deploy day + 1> -To <today>`.
4. Compare medians and P90s. Use at least ~30 turns per side; fewer is indicative only
   (the script warns).

## Single turns and raw data

- One line per turn in the Bridge log (timings only):
  `Select-String '\[voice-turn\]' "$env:LOCALAPPDATA\Cortex\logs\bridge-20261222.log"`.
  Field meanings: [voice-dialog-engine.md → Telemetry](voice-dialog-engine.md#telemetry).
- Full numbers as JSON (all fields, including preemption details):
  `python scripts\voice-turn-report.py --from 2026-12-22 --to 2026-12-28 --json`.
  Read its `pipecat` section; the top-level fields are the removed legacy engine's metrics.
- Sidecar view of the same turns: `docker logs cortex-dialog | Select-String dialog-turn`.

## Troubleshooting

- **"No voice turns in this period"**: no Discord voice conversation in those days, or the Bridge
  logs were rotated away. Check `Get-ChildItem $env:LOCALAPPDATA\Cortex\logs\bridge-*.log`.
- **`python` not found**: install Python 3 or run `py scripts\voice-turn-report.py …`.
- **Many rejected turns**: speaker verification does not recognise you; re-run voice enrollment.
- **STT suddenly slow**: check the backend: `curl.exe -s http://127.0.0.1:5300/info` should show
  `"backend":"ctranslate2"`.
