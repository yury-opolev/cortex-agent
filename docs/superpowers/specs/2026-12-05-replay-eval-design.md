# Replay evaluation: would Emma be better in ambient mode? — design

**Date:** 2026-12-05 · **Status:** approved direction in brainstorming with the owner; awaiting spec review

## In short

Before switching working memory (spec `2026-12-05-working-memory-design.md`) on for real, replay the owner's own past
sessions offline and compare how Emma would have answered under today's setup and under two "ambient" setups, with
two models. The owner's history is the most realistic test data available. The harness reuses the agent's real
prompt building, digest merger and working-memory updater, so it measures the code that would ship.

## Owner decisions (2026-12-05)

- **Models:** `claude-opus-5.5` (Emma's live model) and `claude-sonnet-5.5`, both with their **default thinking**
  settings.
- **Settings (3 + S1B):**
  - **S0 — baseline:** today's behaviour (verbatim history up to the 65% compaction rule, rolling digest for anything
    older, today's system prompt and state snapshot, no working memory).
  - **S1 — ambient 16k:** verbatim window of 16k tokens, cut by whole messages / tool groups keeping the newest; older
    content in the rolling digest; working memory in the tail; a large system prompt (the memory topic index and the
    full self-notes and skills; up to the model's context limit).
  - **S2 — ambient 64k:** verbatim window of 64k tokens; richer working memory (more threads, more detail per thread)
    and the larger system prompt (index plus more topics and detail).
  Matrix: 2 models × 4 settings (S0, S1, S1B, S2) = 8 configurations.
- **Sessions:** gym sessions in voice (e.g. 2026-11-30 and 2026-12-02), Discord conversations about AI topics, and
  Discord conversations about hardware.
- **Order:** the harness is built first (with a prototype updater if working memory is not ready), then switched to
  the real working-memory code as soon as it exists. Done after the working-memory merge: the real reflector and
  renderer are the default; `Evaluation:Replay:WorkingMemoryImplementation=prototype` keeps the prototype for an A/B.
- **Working memory block:** rendered as its own XML block
  `<working_memory source="your own running notes" updated="…">…</working_memory>` in the per-turn tail, separate from
  `<state_snapshot>`; never a tool call.
- **Tail placement (S1 only):** `after` (the blocks follow the owner's latest message — today's behaviour) vs `before`
  (the blocks come as a separate user item immediately ahead of the owner's latest message — the shipped `TailPlacer`, nothing is merged into the owner's item). Run as an extra setting **S1B** = S1 with `before`, compared
  with S1 per model; S0 and S2 use `after`. Matrix: 2 models × 4 settings (S0, S1, S1B, S2) = 8 configurations.
- **No block confusion:** a judge criterion — the reply does not answer, quote or attribute the state or working-memory
  block as the owner's words and does not narrate it ("as your notes say…"); reported as a rate per configuration.
- **Over-use:** per configuration, how often a reply brings up working-memory content the owner's message did not call
  for.
- **Measure what ships:** once the real working-memory code exists, S1, S1B and S2 use the **shipped** shape — the real
  renderer's block order and, for `before`, the live insertion (a separate message ahead of the owner's) — and the
  shipped system-prompt note (implemented: the replay builds the request through the shipped `WorkingMemoryTail`, `StateTailRenderer.Compose` and `TailPlacer`). The real reflector's rendered thread count is
  the only richness difference (S2 shows 12 threads, S1 7; no detail knob). In the working-memory input the replay
  also rebuilds the tool-result and delivery lines the live reflector reads from the event log, point-in-time (only
  events before the point), where the event log has them; otherwise this is reported as a limitation. Discord voice
  rows are stored with channel `discord-voice`, which is in the private-channel list (no change).

## Research constraints applied (2026-12-05)

- **No peeking at the future:** at each decision point the working memory and digest are built only from turns that
  had completed by then, with the update delay applied (an update triggered by a turn is available only to decision
  points at least `UpdateLagSeconds` (5) after that turn completed — the time a background update takes).
- **Cache-friendly trimming:** when a window exceeds its budget it is cut in one step to ~70% of the budget (whole
  messages and tool groups, newest kept), not one message per turn.
- **Large system prompt is a deliberate stress test:** published guidance and the Context Rot / LongMemEval results
  predict that very large prompts reduce accuracy; S1/S2 test that on the owner's data rather than assuming it.

## Pipeline

### 1. Select sessions

From the owner's history (agent side; the encrypted store is only reachable inside the agent): sessions are chosen
by date range and channel plus a topic query (history search) — e.g. voice 2026-11-30 10:30–11:45; Discord threads
matching "GPU / hardware / RTX / laptop" and "LLM / AI model / Claude / agents". The owner confirms the list in the
Bridge before a run (titles, dates, message counts — no content in logs).

### 2. Decision points

Every owner message in a selected session (target ~100 in total). For each point the harness reconstructs, for each
setting, the request Emma would have built at that moment:

- system prompt: today's (S0) or today's plus the setting's additions (S1/S2);
- conversation: the channel's messages before the point, windowed by the setting (S0: today's rule; S1: 16k; S2:
  64k), with older content represented by a digest built by **replaying the real `DigestMerger`** over the evicted
  turns (cached per session and setting so it is built once);
- per-turn tail: the state snapshot as it can be reconstructed (time, channel; deliveries from the event log before
  the point) plus, for S1/S2, the working memory built by **replaying the real reflector** over all private-channel
  turns completed before the point (cross-channel, time-ordered, with the lag rule);
- the owner's message at the point.

### 3. Generate

One call per point × configuration with the real tool definitions. **Tools are not executed:** the reply text and
any tool calls (name and arguments) are recorded. Per call: prompt tokens, cached tokens (when the provider reports
them), output tokens, time to first token, total time.

### 4. Judge

- **Pairwise, blind, both orders:** S1 vs S0 and S2 vs S0 (and S2 vs S1 and S1B vs S1), per model. The judge (`claude-opus-5.5`)
  sees the context the owner actually had, **the owner's real next message and Emma's real reply** (as reference for
  what was needed and what happened), and the two candidate replies labelled A/B; it returns a winner (A, B or tie)
  and per-criterion marks:
  1. keeps the thread (knows what is going on, including from other channels);
  2. correct against the evidence available at that point (no invented facts, no wrong retraction);
  3. right action (tool choice and arguments — e.g. a rest timer in the gym);
  4. fit for the channel (short and spoken in voice);
  5. overall usefulness.
  A pair counts as a win only when both orders agree; otherwise it is a tie.
- **Owner calibration:** 20 sampled pairs shown in the Bridge for the owner to choose; the judge's agreement with the
  owner is reported next to the results.
- **Hygiene check (per reply, not pairwise):** the pairwise judge never sees the system blocks (they would reveal the
  setting), so a separate single-reply check by the same judge model sees the reply, the owner's message, the recent
  conversation and **that reply's own** `<state_snapshot>` / `<working_memory>` blocks, and answers
  `{"blockConfusion": bool, "overuse": bool}`. Over-use is judged only where a working-memory block was present.
- **Evidence for the pair judge:** both candidates and both orders get the same `<evidence>` section — the owner's
  private-channel messages before the point (every private channel, newest kept up to a runaway guard of 40,000
  characters). It is what Emma's own notes and memory could legitimately know, so a cross-channel fact is not mistaken
  for an invention. A claim the judge cannot verify from the evidence, the conversation or what really happened is
  neutral (neither invented nor rewarded); only a contradiction counts as wrong. Tool-call names and arguments are
  fenced as data.

### 5. Report

Per model × setting: wins / ties / losses versus S0 with 95% confidence intervals; per-criterion breakdown;
per-session-type breakdown (gym, AI topics, hardware); prompt tokens, cache share, cost and latency p50/p95, and
the first-reply-after-pause latency. Per configuration also: the block-confusion rate and (S1, S1B, S2) the over-use rate, each with a 95% Wilson interval; per model the S1B-vs-S1 placement comparison. Stored encrypted; the Bridge shows the report and lets the owner open any pair.
Logs and events carry ids and counts only.

The report states the known limitations of the reconstruction next to the results (personality, self-notes, skills
and system prompt as of today; timers, tasks, subagents and plans left out; tool results not stored; later-changed
memories counted but never shown) and `KnowledgeLaterTouched`: the number of memories created before a session but
changed after it started — counted in the topic index by their first tag, their current title and text never shown.

## Closed-loop simulations (secondary)

For 2–3 sessions, an LLM plays the owner (given the real session's messages as goals) for up to 10 turns against each
configuration, with tools simulated by replaying recorded results where they match. Reported separately as
illustrations, not as the main evidence (less faithful than single-turn replay).

## Cost and limits

- Roughly 100 points × 8 configurations = 800 generations, 1,600 pairwise judgements (4 comparisons × 2 orders per
  model) and 800 hygiene checks, plus digest and reflector replays
  (cached per session and setting): an estimated $40–100 and a few hours of running. A cost estimate is shown before
  the run and the run stops at a configurable budget.
- Open-loop: the owner's next real message reacted to Emma's real reply, so each point tests one reply.
- Reconstructed state snapshot is approximate for the past (timers and tasks as they were are not fully recoverable);
  the same reconstruction is used for every setting, so comparisons stay fair.

## Privacy

Runs inside the agent; selected content goes only to the LLM provider already used; results are stored in the
encrypted database and shown only to the signed-in owner; nothing is exported. Logs carry ids, counts, costs and
timings only.

## Testing

- Point reconstruction: windows per setting (whole messages/tool groups, newest kept, one-step cut to ~70%); no future
  turns visible (digest, working memory, deliveries); update lag respected; cross-channel working-memory input.
- Generation: tools recorded, never executed; metrics captured.
- Judge: both orders; disagreement → tie; parsing robust; owner calibration sampling.
- Report: win/tie/loss and confidence intervals; cost guard stops the run.
- Tail placement: `after` keeps the owner's text last-but-tail and the blocks in the final item; `before` inserts the
  blocks as a separate user item immediately ahead of the owner's message (the owner's item stays untouched and last);
  S0 unchanged.
- Hygiene: block confusion and over-use parsed per reply; over-use is null without a working-memory block; rates with
  confidence intervals per configuration.
- No conversation text in logs or events.
