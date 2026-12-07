# Replay evaluation of ambient mode

Before working memory and the smaller verbatim window are switched on for real, the agent replays the owner's own past
sessions offline and measures whether Emma would have answered better under the "ambient" settings than today, for
each candidate model. Design: `docs/superpowers/specs/2026-12-05-replay-eval-design.md`; implementation plan:
`docs/superpowers/plans/2026-12-05-replay-eval.md`.

## What it measures

For every owner message of the chosen sessions (a *decision point*) the agent rebuilds the request Emma would have
built at that moment under each setting — through the real `PromptAssembler`, `DigestMerger`, window policy, state
snapshot and tool definitions, with every input cut at that point in time — and generates one reply per
configuration. **Tools are never executed and nothing is sent**: a reply that would have called a tool is recorded
with the call (name and arguments) and judged on it.

| Setting | Verbatim window | Working memory | System prompt | Per-turn blocks |
|---|---|---|---|---|
| S0 — today | today's 65% compaction rule, older content in the rolling digest | none | today's | after your message |
| S1 — ambient 16k | 16k tokens, cut in one step to 70% when over | 7 concise threads | + memory topic index and full skills | after your message |
| S1B — placement | as S1 | as S1 | as S1 | a separate item ahead of your message |
| S2 — ambient 64k | 64k tokens | 12 richer threads | + index, skills and memory detail (40k tokens) | after your message |

Matrix: models (default `claude-opus-5.5`, `claude-sonnet-5.5`) × 4 settings = 8 configurations; per model 4
comparisons: S1 vs S0, S2 vs S0, S2 vs S1, S1B vs S1.

The live agent runs S1 with Settings → Experiments: Working memory + Smaller verbatim window + Rich system prompt
(`docs/working-memory.md`). The live section uses the same topic, title and skill rules (`RichPromptText`), fences the
titles as data and is never cut.

Working memory is rebuilt by replaying the reflector over every private-channel turn completed before the point
(cross-channel, time-ordered), with the live update delay: an update is visible only `UpdateLagSeconds` (5) after the
turn that triggered it, exactly like the single live background consumer. Its block is
`<working_memory source="your own running notes" updated="…">` in the per-turn tail, ahead of `<state_snapshot>`.

**The replay measures what ships.** S1, S1B and S2 go through the shipped path: the reconstructed version sits behind the
shipped `WorkingMemoryTail`, so `PromptAssembler` adds the shipped system-prompt note, renders the block with the
shipped `WorkingMemoryRenderer`, composes it with the snapshot (`StateTailRenderer.Compose`) and places it with the
shipped `TailPlacer` — after your message, or (S1B) as a separate user item right ahead of it. There is no replay-only
note or placement.

## Working memory implementation

Working memory is updated by the shipped reflector (`IWorkingMemoryReflector` / `WorkingMemoryReflector`) through
`ReplayWorkingMemoryReflectorAdapter`, so the replay measures the code that ships. The harness keeps the lag rule, the
coalescing of the single live consumer and the cache; the adapter maps the harness's exchanges to the reflector's input
lines through the shipped `WorkingMemoryExchanges` and the threads both ways (the owner's own messages are owner-kind:
only they create a thread or extend its life, and a thread with no owner message behind it is not rendered).

The input is read like live: your messages and Emma's, the tool-result and first-delivery lines of the event log
(content-free, only events before the point: each is attached to the next turn of its channel to complete),
proactive rows and replies whose recorded origin run is outside the private channels left out (a subagent started in the
guild and re-pointed to a private conversation keeps that origin) and proactive rows with no recorded origin read as
external text. A session whose private channels have no such events in the event log is counted in the
report's limitations (message lines only). Differences from live, the same for every configuration:

- The real reflector has no detail setting: S2's richer working memory differs from S1 only by its 12 rendered threads
  (S1: 7).
- Its model is `WorkingMemoryModel`, else the memory model. If `Agent:WorkingMemory:Model` is set, set
  `Evaluation:Replay:WorkingMemoryModel` to the same model.

Like live, an update the reflector rejects (invalid or runaway output) keeps the previous version and **leaves its turns
unread**: they are input of the next update (the result is cached, so a resume sees the same states). A provider failure
or timeout is not a result: the update is retried (`TransientRetries`, 5 s, 20 s and 60 s apart); if it still fails the
run stops (resumable, exit code 4) and Resume retries that update; nothing is cached.

`WorkingMemoryImplementation = prototype` selects the harness's prototype reflector instead (its own prompt with edit
operations, message lines only; S2 asks it for more detail) for an A/B against the real one; the block is rendered and
placed the same way for both. The implementation is recorded when you confirm the sessions and shown in the report;
resuming a run with the other implementation is refused (confirm again to switch). Reports built before the switch to
the real reflector are not comparable with later ones.

## The judge

- **Pairwise and blind.** The judge (`claude-opus-5.5`) sees the conversation you had, your message, **your real next
  message and Emma's real reply** (as a reference for what was needed and what happened) and the two candidate replies
  as A and B. It never sees the system blocks (they would reveal the setting). It answers a winner and five criteria:
  keeps the thread, correct against the evidence, right action (tool choice and arguments), fit for the channel,
  overall usefulness.
- **Both orders.** Every pair is judged with the challenger first and second; a win counts only when both orders
  agree, otherwise it is a tie.
- **Evidence.** Both candidates and both orders get the same `<evidence>` section: your private-channel messages before
  the point, from every private channel — what Emma's own notes and memory could legitimately know. **A claim the judge
  cannot verify from the evidence, the conversation or what really happened is neutral**: it is neither counted as
  invented nor rewarded; only a contradiction counts as wrong.
- **Hygiene check.** Separately, every reply is checked on its own, with its own `<state_snapshot>` and
  `<working_memory>` blocks visible, for **block confusion** (answering, quoting or attributing a block as your words,
  or narrating it) and, where a working-memory block was present, **over-use** (bringing up working-memory content
  your message did not call for).
- **Your calibration.** After the run, 20 judged pairs (round-robin over the comparisons, seeded) are shown to you in a
  seeded random A/B order. You choose A, B or tie; the judge's choice is revealed only after you submit. The report
  then shows the agreement (share and Cohen's κ over challenger / tie / baseline).

## The report

Per comparison: wins / ties / losses (challenger's side), win and loss rates with 95% Wilson intervals, a sign test,
the per-criterion and per-session-type (gym, AI topics, hardware, other) breakdown. Per configuration: mean prompt
tokens, cache share, cost, time to first token and total time p50/p95, the same for the first reply after a pause of
5 minutes or more (cold cache), tool calls, the block-confusion rate and (S1, S1B, S2) the over-use rate with 95% Wilson
intervals. Then your calibration agreement, `KnowledgeLaterTouched` and the limitations.

**`KnowledgeLaterTouched`** — the larger system prompt's topic index is built from the memories as they were at the
start of each session (created before it). A memory created before but changed by consolidation after the session
started is counted toward its topic, but its current title and text are never shown (they could carry the future).
The report says how many such memories there were.

**Limitations** (stated in every report; the same for every configuration, so comparisons stay fair):

- The personality, self-notes, skills and system prompt are read as of today, not as of each decision point.
- Timers, scheduled tasks, subagents and plans as they were are not reconstructable and are left out of the state
  snapshot.
- Tool results are not stored in the message history, so the replayed conversations show tool calls without their
  results.
- Memories changed by consolidation after a session started are counted in the topic index but their current text is
  never shown.

The replay is open-loop: your real next message reacted to Emma's real reply, so each point tests one reply.

## How to run it

1. **Recall page → Replay evaluation → Find sessions.** One row per query: type (gym, AI topics, hardware, other), the
   stored conversation — the channel its messages are stored under: `discord-voice`, `discord-dm`, `webchat-default` or
   `voice-default` (the voice conversation id `discord-voice-default` is accepted as an alias of `discord-voice`) — a
   time range (at most 92 days) and optionally a
   topic (history search, e.g. "GPU / RTX / laptop"). Candidates show times and counts only — no message text leaves
   the agent for the list.
2. **Choose and confirm** with the Bridge password and a budget (default 1000 USD — a runaway guard, not an expected
   cost: spend is metered as tokens × list prices, not your provider's bill). The agent builds the decision points
   (at most 120, evenly sampled in time) and the cost estimate — an upper bound without cache discounts.
3. **Start.** The run is the `replay-eval` evaluation job inside the agent and takes hours; you can close the page.
   Progress (replies, hygiene checks, judged pairs, spend) is polled while it runs. It **stops at the budget**,
   resumably. A transient failure (provider error, timeout, HTTP 429/5xx, transport) of a digest merge, reply,
   working-memory update, judgement or hygiene check is retried `TransientRetries` (3) times, 5 s, 20 s and 60 s apart
   (a replayed digest merge may take `DigestMergeTimeoutSeconds`, 5 minutes); only then does the run stop, resumably.
   A rejected request (HTTP 400/413/422) or an invalid answer is never retried, in any step. **Resume** (password again, optionally a higher budget)
   continues where it stopped — every finished reply, check and judgement is kept. **Cancel** keeps progress too.
4. **Calibrate** with the Bridge password (a 15-minute grading grant, as for the evaluation κ sample): choose A, B or
   tie for every pair, then **Submit calibration**.
5. **Read the report** in the card or download it as JSON. **Open a pair** shows any judged pair with labels (A = the
   challenger, B = the baseline), the judge's winner and reason; any pair at a point of your calibration sample opens
   only after you submitted it.

## Closed-loop simulations (secondary)

After a completed run you can simulate 1–3 of the confirmed sessions (card → Report → Closed-loop simulations,
password again, optionally a higher budget). For every configuration the conversation starts from the reconstruction at
the session's first decision point with your real first message; then an LLM (`SimulatorModel`, default the judge
model) plays you, with your real messages of that session as goals, for up to `SimulationTurns` (10) turns or until it
decides the conversation is over. Replies are generated exactly like replay replies; a tool call gets a stub answer —
`replayed` when the real session used that tool (its result is not stored), otherwise `not available in this
simulation` — for at most 3 rounds. Working memory is updated through the same reflector after every simulated
exchange. The window is not trimmed during the few simulated turns. **Nothing runs and nothing is sent.**

Simulations are illustrations, not evidence: a simulated owner is less faithful than the single-turn replay. The
report lists them (turns, tool calls, cost, why they stopped); a transcript opens with the grading grant, and only
after you submitted the calibration (a transcript shows which setting wrote each reply).

## Privacy

Everything runs inside the agent, where the encrypted history is readable; selected content goes only to the LLM
provider already in use. Every record with text (points, digests, working memory, replies, verdicts, calibration,
report) is a sealed file under `<EvaluationDirectory>/replay`, encrypted with the evaluation key ring on an encrypted
install. The status, job output, logs and the report carry ids, counts, costs and timings only. Decrypted pairs are
fetched one at a time with the grading grant, `Cache-Control: no-store`, and never logged. Nothing is exported.

## Configuration (`Evaluation:Replay`)

The section is not validated at startup: an invalid setting (for example a duplicate model, `discord-guild` among the
private channels, or an unknown `WorkingMemoryImplementation`) never affects the rest of the agent. The card shows the
error as its status message and every replay action (find, confirm, start, resume, simulate, calibration) refuses with it.

| Option | Default | Meaning |
|---|---|---|
| `Models` | `claude-opus-5.5`, `claude-sonnet-5.5` | Candidate models (each with its default thinking); a configured list replaces the defaults |
| `JudgeModel` | `claude-opus-5.5` | Pairwise judge and hygiene check |
| `WorkingMemoryModel` | the memory model | Model of the working-memory reflector |
| `WorkingMemoryImplementation` | `real` | `real` (the shipped reflector) or `prototype` (A/B); case-insensitive |
| `UpdateLagSeconds` | 5 | An update is visible this long after its turn completed |
| `SessionGapMinutes` | 60 | A silence this long splits a conversation into sessions |
| `PauseMinutes` | 5 | A point after this much silence is a "first reply after a pause" (cold cache) |
| `WorkingMemoryLookbackHours` | 12 | Working memory is replayed from empty this long before a session |
| `ThreadTtlHours` | 12 | Threads untouched this long are not rendered and are removed |
| `HistoryLookbackDays` | 14 | History read before a session (the replay starts there without a digest) |
| `TrimRatio` | 0.7 | An over-budget window is cut in one step to this share |
| `S1WindowTokens` / `S2WindowTokens` | 16000 / 64000 | Verbatim window budgets |
| `S1MaxThreads` / `S2MaxThreads` | 7 / 12 | Rendered working-memory threads |
| `S2MemoryDetailTokens` | 40000 | Memory detail added to the S2 system prompt |
| `RunawayChars` | 20000 | Malfunction guard of the reflector output (never truncates) |
| `MaxPoints` | 120 | Decision points per run (evenly sampled when more) |
| `CalibrationPairs` / `CalibrationSeed` | 20 / 20261205 | Your calibration sample |
| `SimulatorModel` | the judge model | Plays you in closed-loop simulations |
| `SimulationTurns` | 10 | Your simulated turns per simulation |
| `BudgetUsd` | 1000 | Default budget (a runaway guard); the run stops resumably when the metered spend reaches the confirmed budget |
| `MaxAttempts` | 3 | Attempts within one generation or judgement call (invalid answers, quick 2–8 s backoff) |
| `TransientRetries` | 3 | Retries of a step that still failed transiently (digest merge, reply, working-memory update, judgement, hygiene check) before the run stops resumably |
| `RetryBackoffSeconds` | 5, 20, 60 | Waits before those retries; the last value repeats |
| `DigestMergeTimeoutSeconds` | 300 | Timeout of one replayed digest merge (a live merge has 2 minutes) |
| `PrivateChannels` | `webchat-default`, `discord-dm`, `discord-voice`, `voice-default` | Channels that feed working memory and the evidence (never `discord-guild`) |
| `Prices` | opus 5/25, sonnet 3/15 USD per MTok | Per-model prices; cache reads ×0.1, cache writes ×1.25 of the input price |
| `DefaultPrice` | 5/25 | Price of a model missing from `Prices` |

The REST endpoints and hub methods are listed in `docs/api-reference.md` (Replay evaluation).
