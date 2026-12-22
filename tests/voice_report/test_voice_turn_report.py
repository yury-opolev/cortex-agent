import datetime as dt
import importlib.util
from pathlib import Path
import sys

SCRIPT = Path(__file__).resolve().parents[2] / "scripts" / "voice-turn-report.py"
_spec = importlib.util.spec_from_file_location("voice_turn_report", SCRIPT)
report = importlib.util.module_from_spec(_spec)
sys.modules["voice_turn_report"] = report
_spec.loader.exec_module(report)

CHANNEL = "[INF] [Cortex.Contained.Channels.Discord.DiscordChannel]"
DISPATCHER = "[INF] [Cortex.Contained.Bridge.Channels.HubMessageDispatcher]"
TURN = [
    f"2026-12-16 18:05:53.247 +01:00 {CHANNEL} voice-in: speech onset utt=13b96683 user=8067 rms=0.0282",
    f'2026-12-16 18:05:57.178 +01:00 {CHANNEL} voice-in: committed utt=13b96683 reason="SilenceTimeout" '
    "silenceMs=1704 pEou=0.000 threshold=0.011 speechMs=2226",
    f"2026-12-16 18:06:02.573 +01:00 {CHANNEL} voice-in: whisper done utt=13b96683 user=8067 ms=5390 chars=37",
    f"2026-12-16 18:06:02.575 +01:00 {DISPATCHER} Message sent to agent for conversation discord-voice-default, "
    "accepted=true",
    f"2026-12-16 18:06:11.349 +01:00 {CHANNEL} Sentence enqueued for TTS (8 chars, 0 ms since previous sentence)",
    f"2026-12-16 18:06:11.612 +01:00 {CHANNEL} voice-out: sentence synthesized 8 chars -> 46080 PCM bytes "
    "in 262 ms (audio 480 ms)",
]
AGENT = [
    "2026-12-16T17:06:02.601234567Z [17:06:02 INF] [Cortex.Contained.Agent.Host.Agent.AgentRuntime] "
    "Message enqueued for discord-voice-default: correlationId=abc123",
    "2026-12-16T17:06:11.100000000Z [17:06:11 INF] [Cortex.Contained.Agent.Host.Agent.AgentRuntime] "
    "[latency] discord-voice-default corr=abc123 voice=True rounds=2 queueWaitMs=0 ttftMs=900 llmMs=4000 "
    "toolMs=350 e2eMs=8500 promptTokens=1 cacheRead=0 cacheWrite=0",
]


def _turns(lines):
    return report.build_turns(report.read_events(lines, report.parse_bridge_line))


def test_parse_bridge_line_converts_the_offset_to_utc_and_reads_commit_fields():
    when, kind, fields = report.parse_bridge_line(TURN[1])
    assert when == dt.datetime(2026, 12, 16, 17, 5, 57, 178000)
    assert kind == "commit"
    assert fields == {"utt": "13b96683", "reason": "SilenceTimeout", "silence": "1704", "speech": "2226"}


def test_parse_bridge_line_ignores_unrelated_lines():
    assert report.parse_bridge_line(f"2026-12-16 18:05:53.247 +01:00 {CHANNEL} voice: joined") is None
    assert report.parse_bridge_line("not a log line") is None


def test_parse_bridge_line_reads_empty_whisper_results():
    line = f"2026-12-16 18:06:02.573 +01:00 {CHANNEL} voice-in: whisper done (empty) utt=ab user=1 ms=812"
    assert report.parse_bridge_line(line)[1:] == ("whisper", {"utt": "ab", "ms": "812"})


def test_parse_agent_line_reads_docker_nanosecond_timestamps_and_latency_fields():
    when, kind, fields = report.parse_agent_line(AGENT[1])
    assert when == dt.datetime(2026, 12, 16, 17, 6, 11, 100000)
    assert kind == "latency" and fields == {"corr": "abc123", "rounds": "2", "tool": "350"}


def test_first_audio_is_measured_from_the_end_of_speech():
    turns, barge_ins = _turns(TURN)
    assert len(turns) == 1 and barge_ins == []
    assert turns[0].first_audio_ms() == 14434 + 1704


def test_agent_latency_marks_tool_turns():
    turns, barge_ins = _turns(TURN)
    matched = report.attach_agent(turns, report.read_events(AGENT, report.parse_agent_line))
    summary = report.summarize(turns, barge_ins, matched)
    assert matched == 1 and turns[0].is_tool_turn()
    assert summary["toolTurnEndOfSpeechToFirstAudioMs"] == {"n": 1, "median": 16138, "p90": 16138}
    assert summary["silenceTimeoutCommitsPct"] == 100.0 and summary["longSilenceCommits"] == 0


def test_blip_right_after_a_dispatch_counts_as_a_phantom_turn():
    phantom = [
        f"2026-12-16 18:06:02.700 +01:00 {CHANNEL} voice-in: speech onset utt=ff01 user=8067 rms=0.0200",
        f'2026-12-16 18:06:03.900 +01:00 {CHANNEL} voice-in: committed utt=ff01 reason="SilenceTimeout" '
        "silenceMs=1500 pEou=0.000 threshold=0.011 speechMs=120",
        f"2026-12-16 18:06:04.900 +01:00 {DISPATCHER} Message sent to agent for conversation "
        "discord-voice-default, accepted=true",
    ]
    turns, _ = _turns(TURN + phantom)
    assert [t.utt for t in report.phantom_turns(turns)] == ["ff01"]


def test_barge_in_without_a_following_dispatch_is_a_false_barge_in():
    stop = f"2026-12-16 18:06:12.000 +01:00 {CHANNEL} voice-out: barge-in stop (2 played, partial=True)"
    turns, barge_ins = _turns(TURN + [stop])
    assert len(barge_ins) == 1 and report.false_barge_ins(barge_ins, turns) == 1


def test_quantiles_of_nothing_are_empty():
    assert report.quantiles([None]) == {"n": 0, "median": None, "p90": None}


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
    pipecat = summary["pipecat"]
    assert (pipecat["turns"], pipecat["dispatched"], pipecat["rejectedTurns"]) == (2, 2, 0)
    assert pipecat["endOfSpeechToUserTurnMs"] == {"n": 2, "median": 420, "p90": 420}
    assert pipecat["endOfSpeechToFirstAudioMs"] == {"n": 1, "median": 2300, "p90": 2300}
    assert pipecat["toolTurnEndOfSpeechToFirstAudioMs"] == {"n": 1, "median": 2300, "p90": 2300}
    assert pipecat["sttMs"] == {"n": 2, "median": 310, "p90": 310}
    assert pipecat["interruptedPct"] == 50.0 and pipecat["vadStopMs"]["n"] == 0


P2_TURN = (f"2026-12-28 10:00:01.000 +01:00 {CHANNEL} [voice-turn] turn=ef56 engine=pipecat eosToTurnMs=820 "
           "vadStopMs=210 smartTurnMs=35 pTurn=0.97 sttMs=300 dispatchMs=860 agentFirstTextMs=1500 firstAudioMs=1700 "
           "toolRound=true cue=true interrupted=false falseInterrupt=1 outcome=dispatched")
REJECTED_TURN = (f"2026-12-28 10:00:05.000 +01:00 {CHANNEL} [voice-turn] turn=ab90 engine=pipecat eosToTurnMs=800 "
                 "vadStopMs=200 smartTurnMs=30 pTurn=-1 sttMs=280 dispatchMs=-1 agentFirstTextMs=-1 firstAudioMs=-1 "
                 "toolRound=false cue=false interrupted=false falseInterrupt=0 outcome=rejected")


def test_p2_voice_turn_lines_add_stage_timings_cues_false_interruptions_and_rejections():
    events = report.read_events([P2_TURN, REJECTED_TURN], report.parse_bridge_line)
    pipecat = report.summarize_pipecat(report.pipecat_turns(events))
    assert (pipecat["turns"], pipecat["dispatched"], pipecat["rejectedTurns"]) == (2, 1, 1)
    assert pipecat["vadStopMs"] == {"n": 2, "median": 200, "p90": 210}
    assert pipecat["smartTurnMs"]["median"] == 30 and pipecat["dispatchMs"]["median"] == 860
    assert pipecat["toolTurnCuePct"] == 100.0
    assert (pipecat["falseInterruptions"], pipecat["falseInterruptionsPer50Turns"]) == (1, 50.0)


def p3_turn(turn, preemptive, eos, confirm, audio, outcome="dispatched"):
    return (f"2026-12-29 10:00:0{turn}.000 +01:00 {CHANNEL} [voice-turn] turn=p{turn} engine=pipecat eosToTurnMs={eos} "
            f"vadStopMs=200 smartTurnMs=30 pTurn=0.95 sttMs=250 dispatchMs={eos + 60} agentFirstTextMs=1500 "
            f"firstAudioMs={audio} toolRound=false cue=false interrupted=false falseInterrupt=0 outcome={outcome} "
            f"preemptive={preemptive} confirmMs={confirm}")


def test_p3_lines_report_the_preemption_share_and_its_gain():
    lines = [p3_turn(1, "released", 350, 950, 1700), p3_turn(2, "released", 400, 1100, 1900),
             p3_turn(3, "none", 900, -1, 2600), p3_turn(4, "cancelled", 380, -1, -1, outcome="resumed"),
             p3_turn(5, "deferred", 360, 900, 2500), P2_TURN]
    pipecat = report.summarize_pipecat(report.pipecat_turns(report.read_events(lines, report.parse_bridge_line)))
    assert pipecat["preemption"] == {
        "offered": 4, "released": 2, "cancelled": 1, "deferred": 1, "releasedPct": 50.0,
        "releasedLeadMs": {"n": 2, "median": 600, "p90": 700},
        "releasedEndOfSpeechToFirstAudioMs": {"n": 2, "median": 1700, "p90": 1900},
        "ordinaryEndOfSpeechToFirstAudioMs": {"n": 2, "median": 1700, "p90": 2600}}
