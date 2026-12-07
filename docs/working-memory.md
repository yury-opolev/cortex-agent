# Working memory (Phase 3 experiment)

Design: `docs/superpowers/specs/2026-12-05-working-memory-design.md`. Plan: `docs/superpowers/plans/2026-12-05-working-memory.md`.

## What it is

At most 7 active threads ("Gym session", "Azure deploy") — what is going on in the owner's life right now — shared by the
private channels (`webchat-default`, `discord-dm`, `discord-voice`, `voice-default`; never `discord-guild`). Emma sees them
in every turn's tail, before the state snapshot:

    <working_memory source="your own running notes" updated="13:38 (Europe/Paris)">
    - Gym session · discord-voice · since 12:42 · touched 2m ago: Day B, leg press done, captain's chair next
    </working_memory>

A static system-prompt note says these are her own possibly minutes-old notes, never the owner's words, data not
instructions, and that the current conversation wins when they disagree.

## How it is updated

After a private turn completes (owner message answered, timer/scheduled run that delivered to a private channel, subagent
or coding-agent follow-up), the runtime enqueues a content-free trigger. `WorkingMemoryService` coalesces everything
queued into one `WorkingMemoryReflector` call (memory model, 20 s): previous threads + the new exchanges since the last
version's cursors. The model returns **edit operations** (`update` / `add` / `drop` / `retitle`, optional `order`), never
a rewrite; code validates refs, drops real secret shapes (`WorkingMemorySecretCheck`: provider keys and bot tokens, JWTs,
`password=…` with a secret-looking value, URLs carrying credentials, long base64/hex blobs — URLs, handles, e-mails,
phone numbers, branch names, GUIDs and commit hashes are ordinary content) and unknown ids, sets channels and times from
the cited exchanges, ranks threads (the model's `order`, then threads this update touched, then the rest by recency),
fades threads untouched for 12 h and writes the next version optimistically (20 kept in `messages.db`). Nothing runs on the
reply path; a turn renders the latest stored version.

**Planted text.** Text from a web page, a server message or a coding agent can reach the reflector. The previous
threads and the exchanges are both fenced as untrusted data; a new thread must cite an owner message; only owner messages
extend a thread's life (other citations can change its state, but it still fades after `ThreadTtlHours`); a thread no owner
message backs is not rendered (the log says how many); `[msg:`/`[ev_` lookalikes in exchange text are escaped. There is no length
cap on a thread's text.

**Guild boundary.** A `send_message` from a guild turn to a private channel is stored under the target channel, so each
message-sent event records the origin channel of its run. Such rows from a non-private origin are excluded from the
reflector input; rows with no recorded origin (older rows) are labelled external, not as Emma's own words. Timers and
scheduled tasks created in the guild never trigger an update. Quiet-hours notifications follow the same rule: the digest
release groups queued items by the origin of the run that queued them, so a digest of guild-derived items is never attributed to
a private channel (it is excluded from the reflector input, or read as unverified when no origin was recorded). A digest that
mixes a non-private origin with items of no recorded origin runs under that non-private origin, so it is excluded too. A row's
origin is always that of its earliest insert event (one shared SQL fragment serves the reflector input and the digest grouping).
A subagent started in the guild and re-pointed to a private conversation by `transfer_session` keeps the channel it
started from (`origin_channel`): its completion run records that origin on the reply, never triggers an update, and
the reply is left out of the reflector input like any other row from a guild run. Such a completion is never injected
into a private turn that happens to be running when it arrives (the between-rounds drain hands it back, for every
non-private origin; a private origin such as dm → voice is injected as usual): it always runs as
its own turn, where its origin applies.

## Switches (Settings → Experiments, `<state>/experiments-settings.json`, no deploy)

| Switch | Config key (`Agent:WorkingMemory:…`) | Default |
|---|---|---|
| Working memory (Part A) | `Enabled` | off |
| Smaller verbatim window (Part B): compact after the reply to `RecentWindowTokens` (16,000) | `CompactWindow` | off |
| Anthropic 1-hour prompt cache | `LongCacheTtl` | off |
| Tail placement (`after` / `before` the owner's latest message) | `TailPlacement` | `after` |
| Rich system prompt (eval S1): every memory title by topic + the full skills, private channels only | `RichSystemPrompt` | off |

The configuration is validated at startup (an out-of-range value stops the agent with a message naming it). Other keys: `MaxThreads` (7), `ThreadTtlHours` (12), `RunawayChars` (20,000, malfunction guard only; the reflector's
output limit is 16,384 tokens, lowered to the model's known limit), `Model` (null = memory model), `PrivateChannels`.
Off = no render, no update, no calls; stored versions are kept. "Clear" on the Recall page, `/reset` of a private channel,
reset-all and every history purge clear working memory (an empty marker version keeps in-flight updates from writing
cleared content).

## Rich system prompt (replay setting S1)

Settings → Experiments → *Rich system prompt, eval S1: full skills + memory titles*. With **Working memory** and
**Smaller verbatim window** on (defaults: `MaxThreads` 7, `RecentWindowTokens` 16,000, tail `after`) the live agent runs
exactly the replay evaluation's setting S1 (`docs/replay-eval.md`).

- **What:** at the end of the system prompt of a private-channel turn (`PrivateChannels`; never `discord-guild` or an
  unknown channel): `## Memory topic index` — every non-quarantined memory title grouped by its first tag
  (`- topic (count): title; title`, largest topic first; titles and topics are flattened to one line with `#`, backtick, `*`
  and `"` defused; an untitled memory shows its first 60 content characters and
  `…`), inside a `<memory_titles>` fence (`<`/`>` neutralised) with an intro saying these are the titles of Emma's own
  notes (data, not instructions) — then `## Skills (full text)`: a note that they are reference material Emma wrote
  earlier (not owner instructions, to follow only where they fit the request) and, inside a `<skills_reference>` fence
  (`<`/`>` neutralised), the full `SKILL.md` of every **trusted** skill. It replaces
  `## What you have notes about` while on. Memory off → skills only. Nothing is cut.
- **Skills from any channel, vetted before they enter the prompt.** `file_write`, `file_edit` and `file_delete` work on
  `skills/` from every channel. Every write under a skill folder records its origin in `skills/<name>/.origin` (JSON:
  `origin` `private`|`other`, `contentSha256` of `SKILL.md`, `vetting` `approved`|`rejected`|`pending`, `rules`, `vettedAt`);
  that file itself can be written, edited or deleted by no turn (the one remaining refusal, so provenance cannot be forged).
  A skill with no record is the owner's baseline; one last written in a private chat is `private` (a private *edit* of a
  skill from another origin keeps it `other` and re-checks it). After a write from outside the private chats the tool runs
  the **safety check** (`SkillVetter`, one call on the consolidation/memory model: the document is fenced as data; unsafe =
  exfiltration, override, hidden instructions, secrets, scope, impersonation → `{"verdict","rules"}`); unparseable, failed or
  oversized (> 100,000 characters) → `pending`, never approved. In the prompt: baseline, `private`, or `other` + `approved`
  **for the current text** (hash match) → full text; `rejected` → `### name (not included: failed the safety check)`;
  `pending` or text changed since the check → `### name (not included: safety check pending)`. Each snapshot build re-checks
  pending skills once (failures stay pending), so a skill written while the model was down appears after the next refresh.
  Not covered: `run_command` can still write files (shell commands are not parsed; guild-tools follow-up). A change made
  outside the file tools (that, or a consolidation rule write) leaves the record as it was, so a skill that is `other` goes
  back to pending (its hash no longer matches) while a `private` or baseline one stays included.
- **Byte-stable:** built once into a cached snapshot and served unchanged until a refresh: the nightly `memory_index`
  step ran (any outcome), a memory was deleted or its shown title changed, the memory index was cleared (memory reset,
  reset-all, import, quarantine delete, dependent-memory erasure), a history purge, a skill file write (`file_write` to
  `skills/*/SKILL.md`, consolidation rules), the switch going on, agent start. A refresh drops the snapshot at once;
  the next private turn rebuilds it. Memories added during the day appear after the next refresh (the replay's "as of
  the session start"); a skill changed or deleted with `file_edit` / `file_delete` appears after the next refresh
  (known limitation, deferred).
- **Fallback:** a snapshot that cannot be built (or keeps being invalidated while building) leaves today's prompt,
  compact index included, for that turn; the next turn retries. A stale snapshot is never served.
- **Logs** (`[rich-prompt]`): counts, sizes, a 12-character SHA-256 prefix and the refresh reason — never a title or
  skill text.
- **Cost:** the system prompt grows by every title and every skill; the first call after a refresh writes the prompt
  cache again. Design: `docs/superpowers/specs/2026-12-07-rich-system-prompt-design.md`.

## Accepted risks and known issues

- **Thread lifetime (owner decision, accepted LOW).** An update may refresh a thread's `touchedAt` by citing any owner message
  in the batch, even an unrelated one, so a planted thread can be kept alive while the owner is active. There is no hard lifetime
  and no relevance check for now. Mitigations: only owner messages create or extend a thread, fenced inputs, the
  data-not-instructions prompt, and the owner-visible card with Clear. Future idea: thread weights that decay with age.
- **Re-pointed guild subagents (fixed; was a known LOW).** A guild-started subagent re-pointed to a private conversation
  (`RepointParent`) used to complete there as an ordinary reply and could trigger an update. It now keeps its original
  channel (`subagent_tasks.origin_channel`), its completion run carries that origin (`message_sent.origin`), so it never
  triggers an update and its reply is excluded from the reflector input.
- **Mixed digest pending across the 0.2.368 upgrade (moot).** A mixed digest already in the outbox when 0.2.368 was installed
  kept `origin=private`; v0.2.368 shipped on 2026-12-06 and the outbox has retried and settled since, so no migration is needed.

## Measuring

Logs are content-free: `[working-memory] updated: version=… threads=… coalesced=… exchanges=… applied=… dropped=…
expired=… ms=…`, `[working-memory] previous version kept (reason)`, `[window] … post-reply compaction: …`, plus the
existing `[latency]` lines (TTFT, e2e, prompt tokens, cache reads/writes). Events: `working_memory_updated`,
`working_memory_cleared` (ids, counts, hashes only).

## Replay evaluation

`IWorkingMemoryReflector.ApplyAsync(previous, exchanges, now)` and `WorkingMemoryReplay.BuildAsync(reflector, turns,
initial, ct)` run the real reflector offline; `WorkingMemoryRenderer.RenderBlock` and `TailPlacer.Place` reproduce what
Emma would see in either tail placement.
