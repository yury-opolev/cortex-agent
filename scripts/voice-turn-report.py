"""Voice turn report: the natural-voice-dialog spec section 2 metrics from Bridge and agent logs.

    python scripts/voice-turn-report.py --from 2026-12-08 --to 2026-12-20
    python scripts/voice-turn-report.py --from 2026-12-21 --agent-log agent.log --json

End of speech = the commit time minus the commit's silenceMs (the user stopped talking that
long before the commit). First audio = the first "voice-out: sentence synthesized" after the
turn's dispatch (synthesis done, playback starts right after). Agent "[latency]" lines are
matched to Bridge dispatches through the nearest "Message enqueued" within 3 s; without the
agent log there is no tool-turn split. Without "--agent-log" the agent log is read with
"docker logs -t cortex-agent" for the same range. Output is content-free: counts and timings.
"""
import argparse
import datetime as dt
from dataclasses import dataclass
import json
import os
from pathlib import Path
import re
import subprocess
import sys

BRIDGE_LINE = re.compile(r"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+) ([+-])(\d\d):(\d\d) (.*)$")
AGENT_LINE = re.compile(r"^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d+))?Z (.*)$")
BRIDGE_PATTERNS = (
    ("onset", re.compile(r"voice-in: speech onset utt=(?P<utt>\S+)")),
    ("commit", re.compile(r'voice-in: committed utt=(?P<utt>\S+) reason="?(?P<reason>\w+)"? '
                          r"silenceMs=(?P<silence>\d+) .*?speechMs=(?P<speech>\d+)")),
    ("whisper", re.compile(r"voice-in: whisper done(?: \(empty\))? utt=(?P<utt>\S+) user=\S+ "
                           r"ms=(?P<ms>\d+)")),
    ("dispatch", re.compile(r"Message sent to agent for conversation discord-voice")),
    ("sentence", re.compile(r"Sentence enqueued for TTS \(\d+ chars")),
    ("audio", re.compile(r"voice-out: sentence synthesized .*? in (?P<synth>\d+) ms \(audio \d+ ms\)")),
    ("barge_in", re.compile(r"voice-out: barge-in stop")),
    ("voice_turn", re.compile(r"\[voice-turn\] turn=(?P<turn>\S+) engine=pipecat eosToTurnMs=(?P<eos>-?\d+) "
                              r"(?:vadStopMs=(?P<vad>-?\d+) smartTurnMs=(?P<smart>-?\d+) pTurn=(?P<pturn>-?[\d.]+) )?"
                              r"sttMs=(?P<stt>-?\d+) dispatchMs=(?P<dispatch>-?\d+) agentFirstTextMs=(?P<text>-?\d+) "
                              r"firstAudioMs=(?P<audio>-?\d+) toolRound=(?P<tool>true|false) "
                              r"(?:cue=(?P<cue>true|false) )?interrupted=(?P<interrupted>true|false)"
                              r"(?: falseInterrupt=(?P<false>\d+) outcome=(?P<outcome>\w+))?"
                              r"(?: preemptive=(?P<preemptive>\w+) confirmMs=(?P<confirm>-?\d+))?")),
)
AGENT_PATTERNS = (
    ("enqueued", re.compile(r"Message enqueued for discord-voice\S*: correlationId=(?P<corr>\w+)")),
    ("latency", re.compile(r"\[latency\] discord-voice\S* corr=(?P<corr>\w+) .*?rounds=(?P<rounds>\d+) "
                           r".*?toolMs=(?P<tool>\d+)")),
)
FIRST_AUDIO_LIMIT_MS = 60_000
AGENT_MATCH_WINDOW_MS = 3_000
CUT_OFF_MS = 3_000
FALSE_BARGE_IN_MS = 10_000
PHANTOM_ONSET_MS = 500
PHANTOM_SPEECH_MS = 300
LONG_SILENCE_MS = 3_500


def ms(start, end):
    return (end - start).total_seconds() * 1000


@dataclass
class Turn:
    utt: str
    onset: dt.datetime
    commit: dt.datetime | None = None
    reason: str | None = None
    silence_ms: int = 0
    speech_ms: int = 0
    whisper_ms: int | None = None
    dispatch: dt.datetime | None = None
    first_sentence: dt.datetime | None = None
    first_audio: dt.datetime | None = None
    next_onset: dt.datetime | None = None
    rounds: int | None = None
    tool_ms: int | None = None

    def first_audio_ms(self):
        """End of speech -> first synthesized reply audio, or None when Emma never answered."""
        if self.commit is None or self.dispatch is None or self.first_audio is None:
            return None
        if ms(self.dispatch, self.first_audio) > FIRST_AUDIO_LIMIT_MS:
            return None
        return ms(self.commit, self.first_audio) + self.silence_ms

    def is_tool_turn(self):
        return bool(self.tool_ms) or (self.rounds or 0) > 1


def _match(patterns, text):
    for kind, pattern in patterns:
        found = pattern.search(text)
        if found:
            return kind, {k: v for k, v in found.groupdict().items() if v is not None}
    return None


def parse_bridge_line(line):
    """One Serilog Bridge line -> (utc naive datetime, kind, fields), or None."""
    head = BRIDGE_LINE.match(line)
    if not head:
        return None
    found = _match(BRIDGE_PATTERNS, head.group(5))
    if not found:
        return None
    local = dt.datetime.strptime(head.group(1)[:23], "%Y-%m-%d %H:%M:%S.%f")
    offset = dt.timedelta(hours=int(head.group(3)), minutes=int(head.group(4)))
    utc = local - offset if head.group(2) == "+" else local + offset
    return utc, found[0], found[1]


def parse_agent_line(line):
    """One `docker logs -t` agent line -> (utc naive datetime, kind, fields), or None."""
    head = AGENT_LINE.match(line)
    if not head:
        return None
    found = _match(AGENT_PATTERNS, head.group(3))
    if not found:
        return None
    micros = int((head.group(2) or "0")[:6].ljust(6, "0"))
    when = dt.datetime.strptime(head.group(1), "%Y-%m-%dT%H:%M:%S") + dt.timedelta(microseconds=micros)
    return when, found[0], found[1]


def _find(turns, predicate):
    return next((turn for turn in reversed(turns) if predicate(turn)), None)


def _route(turns, kind, fields):
    if kind in ("commit", "whisper"):
        return _find(turns, lambda t: t.utt == fields["utt"])
    if kind == "dispatch":
        return _find(turns, lambda t: t.commit is not None and t.dispatch is None)
    return _find(turns, lambda t: t.dispatch is not None)


def _apply(turn, when, kind, fields):
    if kind == "commit" and turn.commit is None:
        turn.commit, turn.reason = when, fields["reason"]
        turn.silence_ms, turn.speech_ms = int(fields["silence"]), int(fields["speech"])
    elif kind == "whisper" and turn.whisper_ms is None:
        turn.whisper_ms = int(fields["ms"])
    elif kind == "dispatch":
        turn.dispatch = when
    elif kind == "sentence" and turn.first_sentence is None:
        turn.first_sentence = when
    elif kind == "audio" and turn.first_audio is None:
        turn.first_audio = when


def build_turns(events):
    """Fold time-ordered Bridge events into turns; returns (turns, barge-in times)."""
    turns, barge_ins = [], []
    for when, kind, fields in sorted(events, key=lambda e: e[0]):
        if kind == "onset":
            if turns and turns[-1].next_onset is None:
                turns[-1].next_onset = when
            turns.append(Turn(fields["utt"], when))
            continue
        if kind == "barge_in":
            barge_ins.append(when)
            continue
        if kind == "voice_turn":
            continue
        turn = _route(turns, kind, fields)
        if turn is not None:
            _apply(turn, when, kind, fields)
    return turns, barge_ins


def attach_agent(turns, agent_events):
    """Copy rounds/toolMs from the agent [latency] line onto each dispatched turn."""
    enqueued = [(when, f["corr"]) for when, kind, f in agent_events if kind == "enqueued"]
    latency = {f["corr"]: f for _, kind, f in agent_events if kind == "latency"}
    matched = 0
    for turn in turns:
        if turn.dispatch is None or not enqueued:
            continue
        when, corr = min(enqueued, key=lambda e: abs(ms(turn.dispatch, e[0])))
        if abs(ms(turn.dispatch, when)) <= AGENT_MATCH_WINDOW_MS and corr in latency:
            turn.rounds = int(latency[corr]["rounds"])
            turn.tool_ms = int(latency[corr]["tool"])
            matched += 1
    return matched


def quantiles(values):
    values = sorted(v for v in values if v is not None)
    if not values:
        return {"n": 0, "median": None, "p90": None}

    def pick(fraction):
        return round(values[min(len(values) - 1, int(round(fraction * (len(values) - 1))))])

    return {"n": len(values), "median": pick(0.5), "p90": pick(0.9)}


def phantom_turns(turns):
    """Dispatched turns whose speech began right after the previous dispatch and was a blip."""
    found = []
    for previous, turn in zip(turns, turns[1:]):
        if previous.dispatch is None or turn.dispatch is None:
            continue
        gap = ms(previous.dispatch, turn.onset)
        if 0 <= gap <= PHANTOM_ONSET_MS and turn.speech_ms < PHANTOM_SPEECH_MS:
            found.append(turn)
    return found


def cut_off_turns(turns):
    """Dispatched turns the user continued within 3 s, before Emma's first audio."""
    return [t for t in turns if t.dispatch and t.next_onset
            and ms(t.commit, t.next_onset) < CUT_OFF_MS
            and (t.first_audio is None or t.next_onset < t.first_audio)]


def false_barge_ins(barge_ins, turns):
    """Barge-in stops with no new dispatch within 10 s: Emma stopped, nothing was said."""
    dispatches = [t.dispatch for t in turns if t.dispatch]
    return sum(1 for stop in barge_ins
               if not any(0 <= ms(stop, d) <= FALSE_BARGE_IN_MS for d in dispatches))


def _share(part, whole):
    return round(100.0 * part / whole, 1) if whole else None


def _commit_stats(committed):
    silence = [t for t in committed if t.reason == "SilenceTimeout"]
    return {
        "silenceTimeoutCommitsPct": _share(len(silence), len(committed)),
        "longSilenceCommits": sum(1 for t in silence if t.silence_ms >= LONG_SILENCE_MS),
        "whisperMs": quantiles([t.whisper_ms for t in committed]),
        "endOfSpeechToTranscriptMs": quantiles(
            [t.silence_ms + t.whisper_ms for t in committed if t.whisper_ms is not None]),
    }


def pipecat_turns(events):
    """The fields of every Pipecat engine `[voice-turn]` line."""
    return [fields for _, kind, fields in events if kind == "voice_turn"]


def _ms(values):
    return quantiles([int(value) for value in values if value is not None and int(value) >= 0])


def _count(turns, field, value):
    return sum(1 for turn in turns if turn.get(field) == value)


def summarize_preemption(voice_turns):
    """P3 gated preemption: turns offered to the agent before they were decided, and what that won.
    `releasedLeadMs` is how much earlier a released turn reached the agent than its confirmation; the
    end of speech -> first audio of released turns is set against that of ordinary dispatched turns."""
    released = [turn for turn in voice_turns if turn.get("preemptive") == "released"]
    ordinary = [turn for turn in voice_turns if turn.get("preemptive") in (None, "none")
                and turn.get("outcome", "dispatched") == "dispatched"]
    offered = [turn for turn in voice_turns if turn.get("preemptive") not in (None, "none")]
    return {
        "offered": len(offered),
        "released": len(released),
        "cancelled": _count(voice_turns, "preemptive", "cancelled"),
        "deferred": _count(voice_turns, "preemptive", "deferred"),
        "releasedPct": _share(len(released), len(released) + len(ordinary)),
        "releasedLeadMs": _ms(int(turn["confirm"]) - int(turn["eos"]) for turn in released),
        "releasedEndOfSpeechToFirstAudioMs": _ms(turn["audio"] for turn in released),
        "ordinaryEndOfSpeechToFirstAudioMs": _ms(turn["audio"] for turn in ordinary),
    }


def summarize_pipecat(voice_turns):
    """Spec section 2 and 7 metrics of the Pipecat engine, from its own per-turn timing lines.
    P0 lines lack the vad/smart turn/cue/false interruption/outcome fields; they count as dispatched."""
    dispatched = [turn for turn in voice_turns if turn.get("outcome", "dispatched") == "dispatched"]
    tool = [turn for turn in dispatched if turn["tool"] == "true"]
    false_interrupts = sum(int(turn.get("false", 0)) for turn in dispatched)
    return {
        "turns": len(voice_turns),
        "dispatched": len(dispatched),
        "rejectedTurns": _count(voice_turns, "outcome", "rejected"),
        "endOfSpeechToUserTurnMs": _ms(turn["eos"] for turn in voice_turns),
        "vadStopMs": _ms(turn.get("vad") for turn in voice_turns),
        "smartTurnMs": _ms(turn.get("smart") for turn in voice_turns),
        "sttMs": _ms(turn["stt"] for turn in voice_turns),
        "dispatchMs": _ms(turn["dispatch"] for turn in dispatched),
        "agentFirstTextMs": _ms(turn["text"] for turn in dispatched),
        "endOfSpeechToFirstAudioMs": _ms(turn["audio"] for turn in dispatched),
        "toolTurnEndOfSpeechToFirstAudioMs": _ms(turn["audio"] for turn in tool),
        "toolTurnCuePct": _share(_count(tool, "cue", "true"), len(tool)),
        "interruptedPct": _share(_count(dispatched, "interrupted", "true"), len(dispatched)),
        "falseInterruptions": false_interrupts,
        "falseInterruptionsPer50Turns": round(50 * false_interrupts / len(dispatched), 2) if dispatched else None,
        "preemption": summarize_preemption(voice_turns),
    }


def summarize(turns, barge_ins, agent_matched, voice_turns=()):
    committed = [t for t in turns if t.commit]
    dispatched = [t for t in committed if t.dispatch]
    tool = [t for t in dispatched if t.is_tool_turn()]
    return {
        "turns": {"onsets": len(turns), "committed": len(committed), "dispatched": len(dispatched)},
        "endOfSpeechToFirstAudioMs": quantiles([t.first_audio_ms() for t in dispatched]),
        "toolTurnEndOfSpeechToFirstAudioMs": quantiles([t.first_audio_ms() for t in tool]),
        "agentMatchedTurns": agent_matched,
        **_commit_stats(committed),
        "phantomTurnsDispatched": len(phantom_turns(turns)),
        "bargeIns": len(barge_ins),
        "falseBargeInsEstimate": false_barge_ins(barge_ins, turns),
        "cutOffTurnsPct": _share(len(cut_off_turns(dispatched)), len(dispatched)),
        "dispatchToFirstSentenceMs": quantiles(
            [ms(t.dispatch, t.first_sentence) for t in dispatched if t.first_sentence]),
        "pipecat": summarize_pipecat(list(voice_turns)),
    }


def bridge_files(log_dir, start, end):
    day, files = start, []
    while day <= end:
        path = Path(log_dir) / f"bridge-{day:%Y%m%d}.log"
        if path.is_file():
            files.append(path)
        day += dt.timedelta(days=1)
    return files


def read_events(lines, parse):
    return [event for event in map(parse, lines) if event is not None]


def agent_lines(args, start, end):
    if args.agent_log:
        return Path(args.agent_log).read_text(encoding="utf-8", errors="replace").splitlines()
    command = ["docker", "logs", "-t", "--since", f"{start:%Y-%m-%d}T00:00:00",
               "--until", f"{end + dt.timedelta(days=1):%Y-%m-%d}T00:00:00", args.container]
    try:
        done = subprocess.run(command, capture_output=True, text=True, encoding="utf-8",
                              errors="replace", timeout=300, check=False)
    except (OSError, subprocess.SubprocessError):
        return []
    return (done.stdout + done.stderr).splitlines()


def _print(report):
    for key, value in report.items():
        print(f"{key}: {json.dumps(value)}")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--from", dest="start", required=True, type=dt.date.fromisoformat)
    parser.add_argument("--to", dest="end", type=dt.date.fromisoformat)
    parser.add_argument("--logs", default=os.path.expandvars(r"%LOCALAPPDATA%\Cortex\logs"))
    parser.add_argument("--agent-log")
    parser.add_argument("--container", default="cortex-agent")
    parser.add_argument("--json", action="store_true")
    args = parser.parse_args(argv)
    end = args.end or args.start
    bridge = []
    for path in bridge_files(args.logs, args.start, end):
        with open(path, encoding="utf-8", errors="replace") as handle:
            bridge += read_events(handle, parse_bridge_line)
    turns, barge_ins = build_turns(bridge)
    matched = attach_agent(turns, read_events(agent_lines(args, args.start, end), parse_agent_line))
    report = summarize(turns, barge_ins, matched, pipecat_turns(bridge))
    if args.json:
        print(json.dumps(report, indent=2))
    else:
        _print(report)
    return 0


if __name__ == "__main__":
    sys.exit(main())
