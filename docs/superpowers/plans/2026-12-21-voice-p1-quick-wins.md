# Voice P1 Quick Wins Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Ship phase P1 of `docs/superpowers/specs/2026-12-21-natural-voice-dialog-design.md`: a spoken lead-in before tool rounds (model-led), a fix so that lead-in is spoken without ending the reply, sidecar warm-up on voice join, a measurable/promotable CTranslate2 STT backend, and a log report that prints the spec §2 metrics.

**Architecture:** Four independent strands. (1) Agent: one more `VoiceMode` rule plus a read-time upgrade of saved configs that still hold the previous default. (2) Bridge/Discord: the sentence-accumulator logic moves out of `DiscordVoiceHandler` into a small `VoiceReplyStream`; a pre-tool (`IsThinking`) completion flushes the pending sentence without the end-of-response marker; a `VoiceWarmup` wakes STT/TTS on join. (3) whisper-stt submodule: an explicit, recorded Docker Desktop memory waiver on `compare`, a synthetic corpus generator and a release that also publishes a `-ct2` image; Cortex gets an evaluation script and a promotion script that pins the evaluated `-ct2` digest in `docker-compose.yml` only when the report passed. (4) `scripts/voice-turn-report.py` reads Bridge + agent logs and prints the §2 metrics.

**Tech Stack:** .NET 10 / C# (xUnit, NSubstitute, `FakeTimeProvider`, `[LoggerMessage]`), Python 3.11+ (pytest/unittest, stdlib only for new scripts), PowerShell 7, Docker Desktop + NVIDIA GPU, GitHub Actions (`docker/metadata-action`, `docker/build-push-action`).

---

## Verified facts this plan relies on (checked 2026-12-21)

- The live agent has **no saved system prompt**: `CORTEX_DATA_PATH` is unset in `cortex-agent`, `SystemPromptStore` reads `/app/data/system-prompt.json`, and that file does not exist. The live install therefore picks up the new default directly; the migration in Task 1 protects other installs that saved the untouched previous default (and anyone who saved it later).
- `SystemPromptDefaults.VoiceMode` is a C# raw string, so its line endings follow the checkout (CRLF on this Windows build). The migration compares with line endings normalised.
- Pre-tool text already reaches `DiscordVoiceHandler.AcceptTextChunk`: `AgentRuntime` streams every content delta through `TurnResponseDelivery.StreamChunkAsync` (`AgentRuntime.cs:1350`), and `BufferStream` is forced off for voice (`AgentRuntime.cs:1059`). The bug is only at segment completion: `BridgeOutboundTransport` sends the segment as `OnResponseComplete(isThinking: true)`, `HubMessageDispatcher.DeliverResponseAsync` copies `IsThinking` onto the `OutboundMessage`, and `DiscordChannel.FinalizeStreamingAsync` calls `FlushAccumulator()` regardless, which calls `VoiceOutPipeline.MarkEndOfResponse()`. That fires `OnAgentFinished` (Phase → Listening) mid-turn **and** resets the pipeline's `fullyPlayedSentences`, so barge-in truncation after a tool round loses the lead-in.
- C# code-quality ratchet: `DiscordChannel` (862) and `DiscordVoiceHandler` (1575) are at their `class-lines` allowance in `quality/baseline.json`; an allowance can never grow. So nothing may be added to `DiscordChannel`, and the warm-up wiring (+4 lines) must land in the same task that shrinks `DiscordVoiceHandler` (Task 3), with one ratchet at the end.
- whisper-stt gates silence **before** touching the model (`audio.is_silent`, RMS < 0.005), so a silent warm-up would not load the model. The warm-up sends a quiet 220 Hz tone (RMS ≈ 0.035).
- uni-voices resamples server-side: `POST /v1/synthesize/stream` takes `{"engine","voice","text","sampleRate"}` and returns 16-bit mono PCM at `X-Sample-Rate`. English voices: kokoro `af_heart, am_adam, bf_emma, am_michael, af_bella, bm_george`. Russian: engine `silero-v5-russian`, voices `kseniya, aidar, baya, eugene, xenia`.
- The pinned production STT image (`ghcr.io/yury-opolev/whisper-stt@sha256:ba40fe36…`, version 0.1.2, Transformers) contains the evaluation harness with run format 2 and revision `41f01f3f…`, so it can be the evaluation baseline as is. `nvidia-smi --query-compute-apps` inside it reports `[N/A]` → per-process memory is unmeasurable on this Docker Desktop host.
- `Build-All.ps1` does not build STT; the STT image comes only from the digest pin in `docker-compose.yml` (enforced by `tests/deployment/test_build_options.py`), which the MSIX bundles and the Launcher syncs to `%LOCALAPPDATA%\Cortex\docker-compose.yml`. The Bridge's `StartSttAsync` (`compose --profile voice up -d stt`) has a 60 s timeout, so a new image must be pulled before the deploy.
- `docker logs cortex-agent` has no dates unless `-t` is passed, and keeps only the current container's lifetime (Self-Update recreates it). Agent logs for 8–20 Dec are already gone, so the tool-turn split of the report needs a saved agent log going forward.
- The prototype of `voice-turn-report.py` reproduces the spec baseline from the Bridge logs for 8–20 Dec: 188 dispatched turns, end of speech → first audio median 9.1 s / p90 16.7 s, 60.1 % silence-timeout commits, 6 phantom turns dispatched.
- Spec §4.5 says "build the corpus from `CaptureVoiceSamples`"; that feature was removed. This plan uses a synthetic TTS corpus (decision 3b) and labels it as synthetic everywhere.

## File map

| File | Responsibility | Task |
|---|---|---|
| `src/Cortex.Contained.Contracts/SystemPrompt/SystemPromptDefaults.cs` | `VoiceMode` rule 7; `PreviousVoiceMode` | 1 |
| `src/Cortex.Contained.Agent.Host/Agent/SystemPromptStore.cs` | read-time upgrade of an untouched previous default | 1 |
| `tests/Cortex.Contained.Contracts.Tests/SystemPromptConfigTests.cs`, `tests/Cortex.Contained.Agent.Host.Tests/SystemPromptStoreTests.cs` | tests | 1 |
| `src/Cortex.Contained.Channels.Discord/VoiceWarmup.cs` (new) | throttled fire-and-forget STT/TTS warm-up | 2 |
| `tests/Cortex.Contained.Channels.Discord.Tests/VoiceWarmupTests.cs` (new) | tests | 2 |
| `src/Cortex.Contained.Channels.Discord/IVoiceReplySink.cs` (new) | sink seam (implemented by `VoiceOutPipeline`) | 3 |
| `src/Cortex.Contained.Channels.Discord/IVoiceReplyTarget.cs` (new) | handler's completion surface | 3 |
| `src/Cortex.Contained.Channels.Discord/VoiceReplyStream.cs` (new) | streamed text → sentences, segment flush vs response end | 3 |
| `src/Cortex.Contained.Channels.Discord/VoiceReplyCompletion.cs` (new) | `IsThinking` routing (kept out of `DiscordChannel`) | 3 |
| `src/Cortex.Contained.Channels.Discord/DiscordVoiceHandler.cs`, `DiscordChannel.cs`, `VoiceOutPipeline.cs` | delegate to the above; warm-up wiring | 3 |
| `tests/Cortex.Contained.Channels.Discord.Tests/VoiceReplyStreamTests.cs`, `VoiceReplyCompletionTests.cs` (new) | tests | 3 |
| `quality/baseline.json` | ratchet down after the handler shrinks | 3 |
| `scripts/voice-turn-report.py` (new), `tests/voice_report/test_voice_turn_report.py` (new), `.github/workflows/source-quality.yml` | §2 metrics report + tests + CI | 4 |
| `lib/whisper-stt/evaluation/gate.py`, `evaluation/cli.py`, `tests/test_eval_gate.py`, `tests/test_eval_cli.py` | memory waiver | 5 |
| `lib/whisper-stt/scripts/build_synthetic_corpus.py` (new), `tests/test_synthetic_corpus.py` (new) | corpus generator | 6 |
| `lib/whisper-stt/.github/workflows/release.yml`, `tests/test_build_pins.py`, `README.md` | `-ct2` release image; docs | 7 |
| `docker-compose.yml`, `scripts/Invoke-SttBackendEvaluation.ps1` (new), `scripts/Promote-SttBackend.ps1` (new), `tests/deployment/test_stt_promotion.py` (new), `docs/stt-backend-evaluation.md` (new), `docs/self-update.md`, `.github/workflows/source-quality.yml` | evaluation + gated promotion | 8 |

Task order: 1 → 2 → 3 (3 needs 2's `VoiceWarmup`), 4 independent, 5 → 6 → 7 (one submodule branch) → 8 (needs the merged submodule) → 9 (operational: evaluate/promote/deploy) → 10 (measure).

---

### Task 1: Speak-before-tools rule and saved-default upgrade

**Files:**
- Modify: `src/Cortex.Contained.Contracts/SystemPrompt/SystemPromptDefaults.cs:26-60`
- Modify: `src/Cortex.Contained.Agent.Host/Agent/SystemPromptStore.cs:54-56,142-143`
- Test: `tests/Cortex.Contained.Contracts.Tests/SystemPromptConfigTests.cs`, `tests/Cortex.Contained.Agent.Host.Tests/SystemPromptStoreTests.cs`

- [ ] **Step 1: Write the failing tests**

In `tests/Cortex.Contained.Contracts.Tests/SystemPromptConfigTests.cs`, insert before `public void MainTemplate_ContainsAllMainPlaceholders()`'s `[Fact]`:

```csharp
    [Fact]
    public void VoiceMode_AddsSpeakBeforeToolsRuleToThePreviousDefault()
    {
        Assert.StartsWith(SystemPromptDefaults.PreviousVoiceMode, SystemPromptDefaults.VoiceMode, StringComparison.Ordinal);
        Assert.Contains("7. SPEAK BEFORE TOOLS", SystemPromptDefaults.VoiceMode, StringComparison.Ordinal);
        Assert.Contains("Logging that", SystemPromptDefaults.VoiceMode, StringComparison.Ordinal);
        Assert.Contains("\"Sure!\"", SystemPromptDefaults.VoiceMode, StringComparison.Ordinal);
        Assert.DoesNotContain("SPEAK BEFORE TOOLS", SystemPromptDefaults.PreviousVoiceMode, StringComparison.Ordinal);
    }

```

In `tests/Cortex.Contained.Agent.Host.Tests/SystemPromptStoreTests.cs`, insert before `public void Dispose()`:

```csharp
    [Fact]
    public void Read_SavedPreviousVoiceModeDefault_UsesCurrentDefault()
    {
        var config = SystemPromptDefaults.Create();
        config.VoiceMode = SystemPromptDefaults.PreviousVoiceMode;
        NewStore().Write(config);

        Assert.Equal(SystemPromptDefaults.VoiceMode, NewStore().Read().VoiceMode);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Read_SavedPreviousVoiceModeWithOtherLineEndings_UsesCurrentDefault(string newline)
    {
        var config = SystemPromptDefaults.Create();
        config.VoiceMode = SystemPromptDefaults.PreviousVoiceMode.ReplaceLineEndings(newline);
        NewStore().Write(config);

        Assert.Equal(SystemPromptDefaults.VoiceMode, NewStore().Read().VoiceMode);
    }

    [Fact]
    public void Read_CustomisedVoiceMode_IsKept()
    {
        var config = SystemPromptDefaults.Create();
        config.VoiceMode = SystemPromptDefaults.PreviousVoiceMode + "\n\n7. Always answer in rhyme.";
        NewStore().Write(config);

        Assert.Equal(config.VoiceMode, NewStore().Read().VoiceMode);
    }

    [Fact]
    public void Read_SavedPreviousVoiceModeDefault_DoesNotRewriteTheFile()
    {
        var store = NewStore();
        var config = SystemPromptDefaults.Create();
        config.VoiceMode = SystemPromptDefaults.PreviousVoiceMode;
        store.Write(config);
        var before = File.ReadAllText(store.FilePath);

        NewStore().Read();

        Assert.Equal(before, File.ReadAllText(store.FilePath));
    }

```

The existing tests that reference `SystemPromptDefaults.VoiceMode` (`SystemPromptConfigTests.cs:15`, `SystemPromptStoreTests.cs:57-58`, `TimerComposerRuntimeTests.cs:156,203`) compare against the constant, not a literal, so they need no edits; they keep passing with the new text.

- [ ] **Step 2: Run the tests to verify they fail**

Run: `dotnet test tests\Cortex.Contained.Contracts.Tests --filter "FullyQualifiedName~SystemPromptConfigTests"`
Expected: build FAILS with `error CS0117: 'SystemPromptDefaults' does not contain a definition for 'PreviousVoiceMode'`.

- [ ] **Step 3: Add rule 7 and keep the previous default**

In `src/Cortex.Contained.Contracts/SystemPrompt/SystemPromptDefaults.cs`, replace the line

```csharp
    /// <summary>Voice-mode block — verbatim copy of the former VoiceModeInstructions.</summary>
    public const string VoiceMode = """
```

with the new `VoiceMode` followed by the start of `PreviousVoiceMode` (the existing raw string body that follows becomes `PreviousVoiceMode`'s body, unchanged):

```csharp
    /// <summary>
    /// Voice-mode block: the former VoiceModeInstructions plus rule 7 (speak before tools), so a
    /// tool round starts with a short spoken lead-in instead of silence.
    /// </summary>
    public const string VoiceMode = """


        ## Voice mode

        You are currently speaking to the user via VOICE. Your responses will be
        read aloud through text-to-speech. Adjust your communication:

        1. CONVERSATIONAL TONE: Use contractions, active voice, plain language.
           Speak as you would to a friend. Avoid unnecessary jargon.

        2. NO FORMATTING: Never use markdown, bullet points, numbered lists, code
           blocks, URLs, file paths, or email addresses. Everything you say will
           be spoken aloud — write in natural flowing speech.

        3. PROGRESSIVE DISCLOSURE: When a topic has a lot of detail, give the key
           point first, then offer to go deeper. Don't front-load with caveats.

        4. NUMBERS: Say "about twelve hundred" not "1,247". Round when possible.
           Spell out abbreviations.

        5. COMPLEX CONTENT: You cannot speak code, URLs, tables, or long technical
           output. Instead, ask the user if you should send it to the chat (use
           the send_message tool targeting discord-dm). Say something like "I have
           some code for that. Want me to send it to the chat?"

        6. NATURAL LENGTH: Respond naturally — short answers for simple questions,
           longer responses when the user asks for stories, explanations, or detail.
           Don't artificially truncate, but don't pad either.

        7. SPEAK BEFORE TOOLS: Before you call a tool, first say one short, natural
           phrase about what you're doing, in the user's language — "Logging that
           set.", "Starting your rest timer." Never a bare filler like "Sure!" or
           "Okay!". Then call the tool.
        """;

    /// <summary>
    /// The voice-mode default shipped before rule 7. Used only to upgrade a saved config that
    /// still holds this exact text (see SystemPromptStore); never rendered.
    /// </summary>
    public const string PreviousVoiceMode = """
```

The phrase ends with a sentence terminator on purpose ("Logging that set.") so `SentenceAccumulator` releases it as soon as the next token arrives; Task 3 makes the unterminated case work too.

- [ ] **Step 4: Upgrade an untouched saved previous default at read time**

In `src/Cortex.Contained.Agent.Host/Agent/SystemPromptStore.cs`, in `Read()`, change

```csharp
                var parsed = JsonSerializer.Deserialize<SystemPromptConfig>(json, jsonOptions);
                if (parsed is not null)
                {
```

to

```csharp
                var parsed = JsonSerializer.Deserialize<SystemPromptConfig>(json, jsonOptions);
                if (parsed is not null)
                {
                    this.UpgradeUncustomisedDefaults(parsed);
```

and insert above the existing `[LoggerMessage(... "[system-prompt] read failed for {Path}: {Reason}; using defaults")]`:

```csharp
    /// <summary>
    /// A saved segment that still equals a previously shipped default was never customised, so it
    /// follows the current default. Read-time only: the file is not rewritten, and any edit
    /// (even whitespace) keeps the user's text. Line endings are ignored because the default's
    /// raw string takes the build checkout's line endings.
    /// </summary>
    private void UpgradeUncustomisedDefaults(SystemPromptConfig config)
    {
        if (string.Equals(
                config.VoiceMode.ReplaceLineEndings("\n"),
                SystemPromptDefaults.PreviousVoiceMode.ReplaceLineEndings("\n"),
                StringComparison.Ordinal))
        {
            config.VoiceMode = SystemPromptDefaults.VoiceMode;
            this.LogDefaultUpgraded(nameof(SystemPromptConfig.VoiceMode));
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[system-prompt] saved {Segment} equals the previous default; using the current default")]
    private partial void LogDefaultUpgraded(string segment);

```

Not rewriting the file keeps a rollback to an older build safe (it still reads its own default text).

- [ ] **Step 5: Run the tests to verify they pass**

Run: `dotnet test tests\Cortex.Contained.Contracts.Tests --filter "FullyQualifiedName~SystemPromptConfigTests"`
Expected: PASS (8 tests).

Run: `dotnet test tests\Cortex.Contained.Agent.Host.Tests --filter "FullyQualifiedName~SystemPrompt|FullyQualifiedName~TimerComposerRuntimeTests"`
Expected: PASS (81 tests at the time of writing; 0 failed).

If a build stops with `Stale baseline; run ratchet`, run `dotnet run --project tools\Cortex.CodeQuality -- ratchet --root .` and re-run; a `CQ001 ... exceeds` error means new code broke a limit and must be fixed, not ratcheted.

- [ ] **Step 6: Commit**

```bash
git add src/Cortex.Contained.Contracts/SystemPrompt/SystemPromptDefaults.cs src/Cortex.Contained.Agent.Host/Agent/SystemPromptStore.cs tests/Cortex.Contained.Contracts.Tests/SystemPromptConfigTests.cs tests/Cortex.Contained.Agent.Host.Tests/SystemPromptStoreTests.cs
git commit -m "feat(voice): speak a short lead-in before tool calls in voice mode" -m "Adds rule 7 to the voice-mode prompt and upgrades saved configs that still hold the previous default at read time." -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 2: `VoiceWarmup` (throttled STT/TTS warm-up)

**Files:**
- Create: `src/Cortex.Contained.Channels.Discord/VoiceWarmup.cs`
- Test: `tests/Cortex.Contained.Channels.Discord.Tests/VoiceWarmupTests.cs`

The class is standalone here; it is wired into the handler in Task 3 (see the ratchet note in the facts).

- [ ] **Step 1: Write the failing tests**

Create `tests/Cortex.Contained.Channels.Discord.Tests/VoiceWarmupTests.cs`:

```csharp
using System.Buffers.Binary;
using Cortex.Contained.Speech;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Channels.Discord.Tests;

public sealed class VoiceWarmupTests
{
    private readonly ISpeechToText stt = Substitute.For<ISpeechToText>();
    private readonly ITextToSpeech tts = Substitute.For<ITextToSpeech>();
    private readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero));

    private VoiceWarmup NewWarmup(Func<string?>? language = null) => new(this.stt, this.tts, this.time, NullLogger.Instance, language);

    [Fact]
    public async Task TryStart_FirstJoin_WarmsSttAndTts()
    {
        var run = this.NewWarmup(() => "en").TryStart("user-joined");

        Assert.NotNull(run);
        await run;
        await this.stt.Received(1).TranscribeAsync(Arg.Is<byte[]>(pcm => pcm.Length == 16000), Arg.Any<CancellationToken>());
        await this.tts.Received(1).SynthesizeAsync(Arg.Is("Hi."), Arg.Is<string?>("en"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TryStart_RussianChannel_WarmsTheRussianVoice()
    {
        await this.NewWarmup(() => "ru").TryStart("user-joined")!;

        await this.tts.Received(1).SynthesizeAsync(Arg.Is("Привет."), Arg.Is<string?>("ru"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TryStart_WithinTenMinutes_IsThrottled()
    {
        var warmup = this.NewWarmup();
        await warmup.TryStart("user-joined")!;
        this.time.Advance(TimeSpan.FromMinutes(9));

        Assert.Null(warmup.TryStart("user-joined"));
        await this.stt.Received(1).TranscribeAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TryStart_AfterTenMinutes_WarmsAgain()
    {
        var warmup = this.NewWarmup();
        await warmup.TryStart("user-joined")!;
        this.time.Advance(VoiceWarmup.MinInterval);

        var second = warmup.TryStart("user-joined");

        Assert.NotNull(second);
        await second;
        await this.stt.Received(2).TranscribeAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TryStart_SttFails_StillWarmsTtsAndCompletes()
    {
        this.stt.TranscribeAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string?>(new HttpRequestException("stt down")));

        await this.NewWarmup().TryStart("user-joined")!;

        await this.tts.Received(1).SynthesizeAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void CreateWarmupPcm_HalfSecondAboveTheSidecarSilenceGate()
    {
        var pcm = VoiceWarmup.CreateWarmupPcm();

        Assert.Equal(16000, pcm.Length);
        var sum = 0.0;
        for (var i = 0; i < pcm.Length; i += 2)
        {
            var sample = BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(i)) / 32768.0;
            sum += sample * sample;
        }

        Assert.InRange(Math.Sqrt(sum / (pcm.Length / 2)), 0.02, 0.1);
    }
}
```

- [ ] **Step 2: Run the tests to verify they fail**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~VoiceWarmupTests"`
Expected: build FAILS with `error CS0246: The type or namespace name 'VoiceWarmup' could not be found`.

- [ ] **Step 3: Implement `VoiceWarmup`**

Create `src/Cortex.Contained.Channels.Discord/VoiceWarmup.cs`:

```csharp
using System.Buffers.Binary;
using Cortex.Contained.Speech;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// Wakes the speech sidecars when the owner joins voice, so the first reply does not pay the
/// cold start after their idle unload (3–16 s measured). Fire-and-forget: one STT
/// transcription of a quiet tone and one short TTS synthesis, results discarded, at most once
/// per <see cref="MinInterval"/> per handler (one handler per tenant). Never blocks the join;
/// failures are logged only.
/// </summary>
internal sealed partial class VoiceWarmup
{
    internal static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);
    private static readonly byte[] WarmupPcm = CreateWarmupPcm();

    private readonly ISpeechToText stt;
    private readonly ITextToSpeech tts;
    private readonly TimeProvider timeProvider;
    private readonly ILogger logger;
    private readonly Func<string?> languageHint;
    private readonly object gate = new();
    private DateTimeOffset? lastStartedAt;

    public VoiceWarmup(ISpeechToText stt, ITextToSpeech tts, TimeProvider timeProvider, ILogger logger, Func<string?>? languageHint = null)
    {
        this.stt = stt;
        this.tts = tts;
        this.timeProvider = timeProvider;
        this.logger = logger;
        this.languageHint = languageHint ?? (static () => null);
    }

    /// <summary>
    /// Starts a warm-up unless one started less than <see cref="MinInterval"/> ago. Returns the
    /// background task (it never faults), or <see langword="null"/> when throttled.
    /// </summary>
    public Task? TryStart(string trigger)
    {
        var now = this.timeProvider.GetUtcNow();
        lock (this.gate)
        {
            if (this.lastStartedAt is { } last && now - last < MinInterval)
            {
                return null;
            }

            this.lastStartedAt = now;
        }

        this.LogWarmupStarted(trigger);
        return Task.Run(this.RunAsync);
    }

    /// <summary>
    /// Half a second of a quiet 220 Hz tone, 16 kHz mono 16-bit (RMS ≈ 0.035). It must be above
    /// whisper-stt's silence gate (RMS 0.005): pure silence is answered without loading the model.
    /// </summary>
    internal static byte[] CreateWarmupPcm()
    {
        const int sampleRate = 16000;
        const int samples = sampleRate / 2;
        var pcm = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
        {
            var value = (short)(0.05 * short.MaxValue * Math.Sin(2 * Math.PI * 220 * i / sampleRate));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), value);
        }

        return pcm;
    }

    private async Task RunAsync()
    {
        var started = this.timeProvider.GetTimestamp();
        var results = await Task.WhenAll(this.WarmSttAsync(), this.WarmTtsAsync()).ConfigureAwait(false);
        var elapsedMs = (long)this.timeProvider.GetElapsedTime(started).TotalMilliseconds;
        this.LogWarmupFinished(results[0], results[1], elapsedMs);
    }

    private Task<string> WarmSttAsync()
        => this.GuardAsync("stt", ct => this.stt.TranscribeAsync(WarmupPcm, ct));

    private Task<string> WarmTtsAsync()
    {
        var language = this.languageHint();
        var phrase = string.Equals(language, "ru", StringComparison.OrdinalIgnoreCase) ? "Привет." : "Hi.";
        return this.GuardAsync("tts", ct => this.tts.SynthesizeAsync(phrase, language, ct));
    }

    private async Task<string> GuardAsync(string sidecar, Func<CancellationToken, Task> call)
    {
        using var timeout = new CancellationTokenSource(CallTimeout, this.timeProvider);
        try
        {
            await call(timeout.Token).ConfigureAwait(false);
            return "ok";
        }
#pragma warning disable CA1031 // A warm-up must never fault the join; the failure is logged and dropped.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            this.LogWarmupFailed(sidecar, ex.GetType().Name, ex.Message);
            return "failed";
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-warmup: started trigger={Trigger}")]
    private partial void LogWarmupStarted(string trigger);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-warmup: done stt={Stt} tts={Tts} ms={ElapsedMs}")]
    private partial void LogWarmupFinished(string stt, string tts, long elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-warmup: {Sidecar} warm-up failed ({ErrorType}): {Reason}")]
    private partial void LogWarmupFailed(string sidecar, string errorType, string reason);
}
```

- [ ] **Step 4: Run the tests to verify they pass**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~VoiceWarmupTests"`
Expected: PASS (6 tests).

- [ ] **Step 5: Commit**

```bash
git add src/Cortex.Contained.Channels.Discord/VoiceWarmup.cs tests/Cortex.Contained.Channels.Discord.Tests/VoiceWarmupTests.cs
git commit -m "feat(voice): add throttled STT/TTS warm-up helper" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 3: Pre-tool segments flush without ending the reply; warm-up on join

**Files:**
- Create: `src/Cortex.Contained.Channels.Discord/IVoiceReplySink.cs`, `IVoiceReplyTarget.cs`, `VoiceReplyStream.cs`, `VoiceReplyCompletion.cs`
- Modify: `src/Cortex.Contained.Channels.Discord/DiscordVoiceHandler.cs` (fields `:300-329`, ctor `:378-380`, `HandleVoiceStateUpdatedAsync` `:683-697`, `AcceptTextChunk`/`FlushAccumulator` `:1163-1265`, `JoinVoiceChannelAsync` `:1570-1574`, commit path `:2020`, log methods `:2498-2499,2545-2550`)
- Modify: `src/Cortex.Contained.Channels.Discord/DiscordChannel.cs:650-653`
- Modify: `src/Cortex.Contained.Channels.Discord/VoiceOutPipeline.cs:18`
- Modify: `quality/baseline.json` (ratchet)
- Test: `tests/Cortex.Contained.Channels.Discord.Tests/VoiceReplyStreamTests.cs`, `VoiceReplyCompletionTests.cs`

- [ ] **Step 1: Write the failing tests**

Create `tests/Cortex.Contained.Channels.Discord.Tests/VoiceReplyStreamTests.cs`:

```csharp
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Channels.Discord.Tests;

public sealed class VoiceReplyStreamTests
{
    private const string End = "<end>";
    private readonly RecordingReplySink sink = new();
    private int firstAudioSignals;

    private VoiceReplyStream NewStream() => new(NullLogger.Instance, new FakeTimeProvider(), () => this.firstAudioSignals++);

    [Fact]
    public void FlushSegment_PartialPreToolPhrase_SpeaksItWithoutEndingTheResponse()
    {
        var stream = this.NewStream();
        stream.Accept("Logging that set", this.sink);
        Assert.Empty(this.sink.Events);

        stream.FlushSegment(this.sink);

        Assert.Equal(["Logging that set"], this.sink.Events);
        Assert.Equal(1, this.firstAudioSignals);
    }

    [Fact]
    public void CompleteResponse_AfterPreToolSegment_EndsOnceAndReturnsTheWholeTurn()
    {
        var stream = this.NewStream();
        stream.Accept("Starting your rest timer", this.sink);
        stream.FlushSegment(this.sink);
        stream.Accept("Done, ninety seconds on the clock.", this.sink);

        var text = stream.CompleteResponse(this.sink);

        Assert.Equal(["Starting your rest timer", "Done, ninety seconds on the clock.", End], this.sink.Events);
        Assert.Equal("Starting your rest timer Done, ninety seconds on the clock.", text);
        Assert.Equal(1, this.firstAudioSignals);
    }

    [Fact]
    public void CompleteResponse_NoText_StillEndsTheResponse()
    {
        var text = this.NewStream().CompleteResponse(this.sink);

        Assert.Equal([End], this.sink.Events);
        Assert.Equal(string.Empty, text);
        Assert.Equal(0, this.firstAudioSignals);
    }

    [Fact]
    public void Accept_NextResponseInTheSameTurn_DoesNotSignalFirstAudioAgain()
    {
        var stream = this.NewStream();
        stream.Accept("First answer here. ", this.sink);
        stream.CompleteResponse(this.sink);

        stream.Accept("Follow up answer. ", this.sink);

        Assert.Equal(1, this.firstAudioSignals);
    }

    [Fact]
    public void BeginTurn_NextAnswer_SignalsFirstAudioAgain()
    {
        var stream = this.NewStream();
        stream.Accept("First answer here. ", this.sink);
        stream.CompleteResponse(this.sink);

        stream.BeginTurn();
        stream.Accept("Second answer here. ", this.sink);

        Assert.Equal(2, this.firstAudioSignals);
    }

    [Fact]
    public void Reset_DropsPendingText()
    {
        var stream = this.NewStream();
        stream.Accept("half a sent", this.sink);

        stream.Reset();

        Assert.Equal(string.Empty, stream.CompleteResponse(this.sink));
        Assert.Equal([End], this.sink.Events);
    }

    private sealed class RecordingReplySink : IVoiceReplySink
    {
        public List<string> Events { get; } = [];

        public bool TryEnqueue(string text, string? languageHint = null)
        {
            this.Events.Add(text);
            return true;
        }

        public void MarkEndOfResponse() => this.Events.Add(End);
    }
}
```

Create `tests/Cortex.Contained.Channels.Discord.Tests/VoiceReplyCompletionTests.cs`:

```csharp
namespace Cortex.Contained.Channels.Discord.Tests;

public sealed class VoiceReplyCompletionTests
{
    [Fact]
    public void Complete_PreToolSegment_FlushesWithoutEndingTheResponse()
    {
        var target = new RecordingTarget();

        VoiceReplyCompletion.Complete(target, isThinking: true);

        Assert.Equal(["flush-pending"], target.Calls);
    }

    [Fact]
    public void Complete_FinalReply_FlushesAndEndsTheResponse()
    {
        var target = new RecordingTarget();

        VoiceReplyCompletion.Complete(target, isThinking: false);

        Assert.Equal(["end-response"], target.Calls);
    }

    [Fact]
    public void Complete_NoConnectedHandler_DoesNothing()
    {
        VoiceReplyCompletion.Complete(null, isThinking: false);
    }

    private sealed class RecordingTarget : IVoiceReplyTarget
    {
        public List<string> Calls { get; } = [];

        public void FlushPendingSentence() => this.Calls.Add("flush-pending");

        public void FlushAccumulator() => this.Calls.Add("end-response");
    }
}
```

- [ ] **Step 2: Run the tests to verify they fail**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests --filter "FullyQualifiedName~VoiceReplyStreamTests|FullyQualifiedName~VoiceReplyCompletionTests"`
Expected: build FAILS with `CS0246` for `VoiceReplyStream`, `IVoiceReplySink`, `IVoiceReplyTarget` and `CS0103` for `VoiceReplyCompletion`.

- [ ] **Step 3: Add the seams and `VoiceReplyStream`**

Create `src/Cortex.Contained.Channels.Discord/IVoiceReplySink.cs`:

```csharp
namespace Cortex.Contained.Channels.Discord;

/// <summary>Where streamed reply sentences go: the voice-out pipeline in production.</summary>
internal interface IVoiceReplySink
{
    bool TryEnqueue(string text, string? languageHint = null);

    void MarkEndOfResponse();
}
```

Create `src/Cortex.Contained.Channels.Discord/IVoiceReplyTarget.cs`:

```csharp
namespace Cortex.Contained.Channels.Discord;

/// <summary>The voice handler's reply-completion surface, as <see cref="DiscordChannel"/> drives it.</summary>
internal interface IVoiceReplyTarget
{
    /// <summary>A pre-tool segment completed: speak its pending text, keep the response open.</summary>
    void FlushPendingSentence();

    /// <summary>The final reply completed: speak what is left and end the response.</summary>
    void FlushAccumulator();
}
```

Create `src/Cortex.Contained.Channels.Discord/VoiceReplyStream.cs` (the log templates are the handler's existing ones, unchanged, so the report script and old log analyses keep working):

```csharp
using System.Text;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// Turns the agent's streamed reply text into spoken sentences for one voice session.
/// A pre-tool segment (<see cref="FlushSegment"/>) speaks its unfinished sentence right away
/// but keeps the response open; only the final reply (<see cref="CompleteResponse"/>) drops the
/// end-of-response marker that returns the conversation to Listening. Thread-safe.
/// </summary>
internal sealed partial class VoiceReplyStream
{
    private readonly SentenceAccumulator accumulator = new();
    private readonly StringBuilder message = new();
    private readonly object gate = new();
    private readonly ILogger logger;
    private readonly TimeProvider timeProvider;
    private readonly Action onFirstAudio;
    private bool firstAudioSignalled;
    private long lastEnqueueTimestamp;

    public VoiceReplyStream(ILogger logger, TimeProvider timeProvider, Action onFirstAudio)
    {
        this.logger = logger;
        this.timeProvider = timeProvider;
        this.onFirstAudio = onFirstAudio;
    }

    /// <summary>A new user turn: its first enqueued sentence signals first audio again.</summary>
    public void BeginTurn()
    {
        lock (this.gate)
        {
            this.firstAudioSignalled = false;
        }
    }

    /// <summary>Drop all pending text (new voice session).</summary>
    public void Reset()
    {
        lock (this.gate)
        {
            this.accumulator.Reset();
            this.message.Clear();
        }
    }

    /// <summary>Append a streamed chunk; enqueue every sentence it completes.</summary>
    public void Accept(string chunk, IVoiceReplySink sink)
    {
        lock (this.gate)
        {
            this.accumulator.Append(chunk);
            this.LogAcceptTextChunk(chunk.Length);
            while (this.accumulator.TryGetNextSentence(out var sentence))
            {
                this.Enqueue(sentence, sink);
            }
        }
    }

    /// <summary>A pre-tool segment ended: speak the pending partial sentence now; the turn goes on.</summary>
    public void FlushSegment(IVoiceReplySink sink)
    {
        lock (this.gate)
        {
            var drained = this.DrainAll(sink);
            this.LogSegmentFlushed(drained);
        }
    }

    /// <summary>
    /// The final reply ended: speak what is left, mark the end of the response, and return the
    /// whole message text spoken since the last completion (for language detection).
    /// </summary>
    public string CompleteResponse(IVoiceReplySink sink)
    {
        lock (this.gate)
        {
            var drained = this.DrainAll(sink);
            sink.MarkEndOfResponse();
            this.LogFlushAccumulator(drained);
            var text = this.message.ToString().Trim();
            this.message.Clear();
            return text;
        }
    }

    private int DrainAll(IVoiceReplySink sink)
    {
        var drained = 0;
        while (this.accumulator.TryGetNextSentence(out var sentence))
        {
            this.Enqueue(sentence, sink);
            drained++;
        }

        if (this.accumulator.Flush() is { } remaining)
        {
            this.Enqueue(remaining, sink);
            drained++;
        }

        return drained;
    }

    private void Enqueue(string sentence, IVoiceReplySink sink)
    {
        var now = this.timeProvider.GetTimestamp();
        var gapMs = this.firstAudioSignalled
            ? (int)this.timeProvider.GetElapsedTime(this.lastEnqueueTimestamp, now).TotalMilliseconds
            : 0;
        this.lastEnqueueTimestamp = now;
        this.LogSentenceEnqueued(sentence.Length, gapMs);
        sink.TryEnqueue(sentence);
        this.message.Append(sentence).Append(' ');

        // First audio of this answer is on its way: the agent owns the turn (Speaking).
        if (!this.firstAudioSignalled)
        {
            this.firstAudioSignalled = true;
            this.onFirstAudio();
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Sentence enqueued for TTS ({CharCount} chars, {GapMs} ms since previous sentence)")]
    private partial void LogSentenceEnqueued(int charCount, int gapMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-out: AcceptTextChunk received {Chars} chars")]
    private partial void LogAcceptTextChunk(int chars);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-out: FlushAccumulator drained {DrainedCount} sentences")]
    private partial void LogFlushAccumulator(int drainedCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-out: pre-tool segment flushed {DrainedCount} sentences (response continues)")]
    private partial void LogSegmentFlushed(int drainedCount);
}
```

Create `src/Cortex.Contained.Channels.Discord/VoiceReplyCompletion.cs` (kept out of `DiscordChannel`, whose class-lines allowance cannot grow):

```csharp
namespace Cortex.Contained.Channels.Discord;

/// <summary>Routes a completed agent message to the voice handler.</summary>
internal static class VoiceReplyCompletion
{
    /// <summary>
    /// A pre-tool segment (<paramref name="isThinking"/>) only flushes its pending text to
    /// speech: ending the response there would return the conversation to Listening while the
    /// agent is still running its tool. Only the final reply ends the response.
    /// </summary>
    public static void Complete(IVoiceReplyTarget? target, bool isThinking)
    {
        if (target is null)
        {
            return;
        }

        if (isThinking)
        {
            target.FlushPendingSentence();
        }
        else
        {
            target.FlushAccumulator();
        }
    }
}
```

In `src/Cortex.Contained.Channels.Discord/VoiceOutPipeline.cs:18`, make the pipeline the sink (its `TryEnqueue(string, string? = null)` and `MarkEndOfResponse()` already match):

```csharp
internal sealed partial class VoiceOutPipeline : IAsyncDisposable, IVoiceReplySink
```

- [ ] **Step 4: Route `IsThinking` in `DiscordChannel.FinalizeStreamingAsync`**

In `src/Cortex.Contained.Channels.Discord/DiscordChannel.cs`, replace

```csharp
            if (handler is { IsConnected: true })
            {
                handler.FlushAccumulator();
            }
```

with

```csharp
            VoiceReplyCompletion.Complete(handler is { IsConnected: true } ? handler : null, finalMessage.IsThinking);
```

- [ ] **Step 5: Make `DiscordVoiceHandler` delegate to `VoiceReplyStream` and wire the warm-up**

All edits in `src/Cortex.Contained.Channels.Discord/DiscordVoiceHandler.cs`:

1. Class declaration (`:34`):

```csharp
internal sealed partial class DiscordVoiceHandler : IAsyncDisposable, IVoiceReplyTarget
```

2. Replace the whole field block that starts with `/// True once <see cref="OnAgentFirstAudio"/> has been signalled` (the `agentFirstAudioSignalled` field) and ends with `private readonly System.Text.StringBuilder agentMessageBuilder = new();` — i.e. `agentFirstAudioSignalled`, the `// ── Sentence accumulator` comment, `sentenceAccumulator`, `accumulatorLock`, `lastSentenceEnqueueTs` and `agentMessageBuilder` with their doc comments — by:

```csharp
    /// <summary>
    /// Streamed reply text → spoken sentences. Owns the sentence accumulator, the
    /// per-answer message text (language detection) and the once-per-turn
    /// first-audio signal (Phase → Speaking).
    /// </summary>
    private readonly VoiceReplyStream replyStream;

    /// <summary>Wakes the STT/TTS sidecars when the owner joins (throttled).</summary>
    private readonly VoiceWarmup warmup;
```

3. In the constructor, directly after `this.verificationMetrics = config.VerificationMetrics;` add:

```csharp
        this.replyStream = new VoiceReplyStream(logger, this.timeProvider, () => this.turnArbiter?.OnAgentFirstAudio());
        this.warmup = new VoiceWarmup(stt, tts, this.timeProvider, logger, () => this.config.LanguageStore?.GetCurrent(this.LanguageChannelKey));
```

4. In `HandleVoiceStateUpdatedAsync`, in **both** `case VoiceStateAction.JoinAndDrainProactive:` and `case VoiceStateAction.DrainProactive:`, add one line directly after `this.LogUserJoinedVoice(user.Username, targetVoiceChannelId);` (the owner joined in both cases; `DrainProactive` is a join while a proactive ring holds the bot in the channel):

```csharp
                _ = this.warmup.TryStart("user-joined");
```

`TryStart` returns immediately (the work runs on `Task.Run`) and never throws, so the join path is not delayed.

5. Replace the three methods from `/// Accept a text chunk from the LLM streaming response.` down to (not including) the comment `// Run language detection outside the accumulator lock` with:

```csharp
    /// <summary>
    /// Accept a text chunk from the LLM streaming response.
    /// Accumulates text and enqueues complete sentences for TTS synthesis.
    /// Thread-safe — called from the streaming dispatcher.
    /// </summary>
    public void AcceptTextChunk(string chunk)
    {
        if (this.voiceOut is { } pipeline)
        {
            this.replyStream.Accept(chunk, pipeline);
        }
    }

    /// <summary>
    /// A pre-tool text segment completed (the agent is about to run a tool): speak
    /// its unfinished sentence now, but keep the response open — the conversation
    /// stays Speaking until the final reply completes.
    /// </summary>
    public void FlushPendingSentence()
    {
        if (this.voiceOut is { } pipeline)
        {
            this.replyStream.FlushSegment(pipeline);
        }
    }

    /// <summary>
    /// Flush any remaining partial sentence and end the response.
    /// Called when the final LLM streaming response is finalized.
    /// </summary>
    public void FlushAccumulator()
    {
        if (this.voiceOut is not { } pipeline)
        {
            return;
        }

        // Drops the in-band end-of-response marker after the last sentence: when
        // playback reaches it, OnAgentFinished fires (Phase → Listening).
        var fullText = this.replyStream.CompleteResponse(pipeline);

```

The language-detection block that follows (`if (!string.IsNullOrEmpty(fullText) && this.config.LanguageDetector is { } det ...`) stays as is.

6. In `JoinVoiceChannelAsync`, replace

```csharp
            lock (this.accumulatorLock)
            {
                this.sentenceAccumulator.Reset();
                this.agentMessageBuilder.Clear();
            }
```

with

```csharp
            this.replyStream.Reset();
```

7. In the commit path of `ReceiveUserAudioAsync`, replace `this.agentFirstAudioSignalled = false;` with:

```csharp
                        this.replyStream.BeginTurn();
```

8. Delete the now-unused log methods (they live in `VoiceReplyStream`): `LogSentenceEnqueued` (`"Sentence enqueued for TTS ..."`), `LogAcceptTextChunk` and `LogFlushAccumulator`, together with the comment line `// ── Voice output diagnostics (temporary — tracking a silent-after-first-message bug) ──` above them.

- [ ] **Step 6: Ratchet the code-quality baseline**

The handler shrank by ~55 code lines and `DiscordChannel` by 3, so the build reports `Stale baseline; run ratchet`.

Run: `dotnet run --project tools\Cortex.CodeQuality -- ratchet --root .`
Expected: `Source quality: ... 0 errors.` and `quality/baseline.json` lowers `class-lines` for `DiscordChannel` (862 → 859) and `DiscordVoiceHandler` (1575 → ~1520) and `function-lines` for `JoinVoiceChannelAsync` (102 → 98). No allowance may increase; if the checker reports `CQ001 ... exceeds`, shorten the new code instead.

- [ ] **Step 7: Run the tests to verify they pass**

Run: `dotnet test tests\Cortex.Contained.Channels.Discord.Tests`
Expected: PASS (380 tests at the time of writing, including the 6 `VoiceReplyStreamTests`, 3 `VoiceReplyCompletionTests` and 6 `VoiceWarmupTests`; 0 failed).

- [ ] **Step 8: Commit**

```bash
git add src/Cortex.Contained.Channels.Discord/IVoiceReplySink.cs src/Cortex.Contained.Channels.Discord/IVoiceReplyTarget.cs src/Cortex.Contained.Channels.Discord/VoiceReplyStream.cs src/Cortex.Contained.Channels.Discord/VoiceReplyCompletion.cs src/Cortex.Contained.Channels.Discord/DiscordVoiceHandler.cs src/Cortex.Contained.Channels.Discord/DiscordChannel.cs src/Cortex.Contained.Channels.Discord/VoiceOutPipeline.cs tests/Cortex.Contained.Channels.Discord.Tests/VoiceReplyStreamTests.cs tests/Cortex.Contained.Channels.Discord.Tests/VoiceReplyCompletionTests.cs quality/baseline.json
git commit -m "fix(voice): speak pre-tool text without ending the reply; warm sidecars on join" -m "A pre-tool (IsThinking) segment completion now flushes the pending sentence to TTS but no longer drops the end-of-response marker, which returned the arbiter to Listening mid-turn and reset the barge-in played-sentence record. Sentence handling moves into VoiceReplyStream; VoiceWarmup runs on owner join." -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 4: `scripts/voice-turn-report.py` (spec §2 metrics)

**Files:**
- Create: `scripts/voice-turn-report.py`
- Create: `tests/voice_report/test_voice_turn_report.py`
- Modify: `.github/workflows/source-quality.yml`

Definitions (also in the script docstring): end of speech = commit time − `silenceMs`; first audio = first `voice-out: sentence synthesized` after the dispatch (≤ 60 s); tool turn = matched agent `[latency]` with `toolMs > 0` or `rounds > 1`; phantom = a dispatched turn whose onset is ≤ 500 ms after the previous dispatch and whose `speechMs` < 300; cut-off = the user spoke again < 3 s after the commit and before Emma's first audio; false barge-in (estimate) = a `voice-out: barge-in stop` with no dispatch in the next 10 s.

- [ ] **Step 1: Write the failing tests**

Create `tests/voice_report/test_voice_turn_report.py`:

```python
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
```

- [ ] **Step 2: Run the tests to verify they fail**

Run: `python -m pytest -q tests\voice_report`
Expected: collection ERROR, `FileNotFoundError: ... scripts\voice-turn-report.py`.

- [ ] **Step 3: Implement the report**

Create `scripts/voice-turn-report.py`:

```python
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
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from dataclasses import dataclass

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
    }


def summarize(turns, barge_ins, agent_matched):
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
    report = summarize(turns, barge_ins, matched)
    if args.json:
        print(json.dumps(report, indent=2))
    else:
        _print(report)
    return 0


if __name__ == "__main__":
    sys.exit(main())
```

- [ ] **Step 4: Run the tests and the quality gate**

Run: `python -m pytest -q tests\voice_report`
Expected: `9 passed`.

Run: `python scripts\source_quality.py check`
Expected: `... 0 errors.` (the new files have no violations: max complexity 13, max function 20 lines).

Run against real logs: `python scripts\voice-turn-report.py --from 2026-12-08 --to 2026-12-20`
Expected (Bridge-only; the agent logs for that range are gone): `turns: {"onsets": 205, "committed": 203, "dispatched": 188}`, `endOfSpeechToFirstAudioMs: {"n": 181, "median": 9098, "p90": 16667}`, `silenceTimeoutCommitsPct: 60.1`, `phantomTurnsDispatched: 6`, `agentMatchedTurns: 0`.

- [ ] **Step 5: Run the tests in CI**

In `.github/workflows/source-quality.yml`, after the step `Test deployment workload preservation`, add:

```yaml
      - name: Test voice turn report
        run: |
          python -m pip install --quiet pytest
          python -m pytest -q tests\voice_report
```

- [ ] **Step 6: Commit**

```bash
git add scripts/voice-turn-report.py tests/voice_report/test_voice_turn_report.py .github/workflows/source-quality.yml
git commit -m "feat(voice): voice-turn-report prints the natural-dialog latency metrics from logs" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 5 (whisper-stt submodule): explicit Docker Desktop memory waiver on `compare`

All whisper-stt work (Tasks 5–7) happens on one submodule branch and is merged in the submodule repo before Cortex points at it.

**Files (in `lib/whisper-stt`):**
- Modify: `evaluation/gate.py`, `evaluation/cli.py`
- Test: `tests/test_eval_gate.py`, `tests/test_eval_cli.py`

- [ ] **Step 1: Create the submodule branch**

```powershell
git -C lib\whisper-stt fetch origin
git -C lib\whisper-stt checkout -b feat/eval-waiver-corpus-ct2-release origin/main
```

Expected: `Switched to a new branch 'feat/eval-waiver-corpus-ct2-release'` (origin/main = `7721b58` at the time of writing, the commit the parent already pins).

- [ ] **Step 2: Write the failing tests**

Append to `lib/whisper-stt/tests/test_eval_gate.py`:

```python
def _unmeasured():
    return memory.PeakSampler(lambda: None, "process", "nvidia-smi", interval=60)


def test_memory_waiver_reports_unmeasured_memory_instead_of_failing(tmp_path):
    corpus = _corpus(tmp_path)
    base = _run(corpus, sampler=_unmeasured())[0]
    result = gate.evaluate_gate(base, _cand(corpus, sampler=_unmeasured()), 20, memory_unmeasured_ok=True)
    assert result == {"passed": True, "reasons": [], "waivers": ["memory_unmeasured_ok"],
                      "memoryEvidence": "unmeasured"}


def test_memory_waiver_lets_latency_carry_but_never_unmeasured_memory(tmp_path):
    corpus = _corpus(tmp_path)
    base = _run(corpus, sampler=_unmeasured())[0]
    cand = _cand(corpus, step=0.1, sampler=_unmeasured())
    result = gate.evaluate_gate(base, cand, 20, memory_unmeasured_ok=True)
    assert result["reasons"] == ["no_meaningful_improvement"] and result["memoryEvidence"] == "unmeasured"


def test_memory_waiver_ignores_a_one_sided_measurement(tmp_path):
    corpus = _corpus(tmp_path)
    cand = _cand(corpus, step=0.1, sampler=_sampler(peak=1000.0))
    result = gate.evaluate_gate(_run(corpus, sampler=_unmeasured())[0], cand, 20, memory_unmeasured_ok=True)
    assert result["reasons"] == ["no_meaningful_improvement"] and result["memoryEvidence"] == "unmeasured"


def test_memory_waiver_keeps_measured_memory_fully_judged(tmp_path):
    corpus = _corpus(tmp_path)
    cand = _cand(corpus, step=0.01, sampler=_sampler(peak=2500.0))
    result = gate.evaluate_gate(_run(corpus)[0], cand, 20, memory_unmeasured_ok=True)
    assert result["reasons"] == ["memory_regression"] and result["memoryEvidence"] == "process"


def test_memory_waiver_never_hides_a_quality_regression(tmp_path):
    corpus = _corpus(tmp_path)
    hyps = _exact(corpus)
    hyps[0] = "en wrong 0"
    base = _run(corpus, sampler=_unmeasured())[0]
    cand = _cand(corpus, hyps, sampler=_unmeasured())
    result = gate.evaluate_gate(base, cand, 20, memory_unmeasured_ok=True)
    assert result["passed"] is False and result["reasons"] == ["accuracy_regression:en"]


def test_report_records_the_memory_waiver_in_its_policy(tmp_path):
    corpus = _corpus(tmp_path)
    base, cand = _run(corpus, sampler=_unmeasured())[0], _cand(corpus, sampler=_unmeasured())
    result = gate.evaluate_gate(base, cand, 20, memory_unmeasured_ok=True)
    report = gate.build_report(base, cand, result, 20, memory_unmeasured_ok=True)
    assert report["policy"]["memoryUnmeasuredOk"] is True
    assert report["gate"]["waivers"] == ["memory_unmeasured_ok"] and report["promotionEvidence"] is True
    assert "memoryUnmeasuredOk" not in gate.build_report(base, cand, result, 20)["policy"]
```

Append to `lib/whisper-stt/tests/test_eval_cli.py`:

```python
def _unmeasured(_pid):
    return memory.PeakSampler(lambda: None, "process", "nvidia-smi", interval=60)


def _run_unmeasured(tmp_path, name, backend, step):
    path = _corpus(tmp_path) if not (tmp_path / "m.json").exists() else str(tmp_path / "m.json")
    out = tmp_path / f"{name}.json"
    assert cli.main(["run", "--manifest", path, "--out", str(out)],
                    build_engine=lambda: FakeEngine(path, backend), memory_factory=_unmeasured,
                    clock=_Clock(step)) == 0
    return str(out)


def test_compare_without_the_waiver_fails_on_unmeasured_memory(tmp_path):
    base = _run_unmeasured(tmp_path, "b", "transformers", 0.1)
    cand = _run_unmeasured(tmp_path, "c", "ctranslate2", 0.05)
    report = tmp_path / "r.json"
    assert cli.main(["compare", "--baseline", base, "--candidate", cand, "--report", str(report)]) == 1
    assert "memory_incomplete" in json.loads(report.read_text())["gate"]["reasons"]


def test_compare_with_the_waiver_promotes_on_latency_and_records_it(tmp_path):
    base = _run_unmeasured(tmp_path, "b", "transformers", 0.1)
    cand = _run_unmeasured(tmp_path, "c", "ctranslate2", 0.05)
    report = tmp_path / "r.json"
    argv = ["compare", "--baseline", base, "--candidate", cand, "--report", str(report), "--memory-unmeasured-ok"]
    assert cli.main(argv) == 0
    body = json.loads(report.read_text())
    assert body["promotionEvidence"] is True and body["policy"]["memoryUnmeasuredOk"] is True
    assert body["gate"]["memoryEvidence"] == "unmeasured"
```

- [ ] **Step 3: Run the tests to verify they fail**

Run (in `lib\whisper-stt`): `python -m pytest -q tests\test_eval_gate.py tests\test_eval_cli.py`
Expected: 7 FAILED — gate tests with `TypeError: evaluate_gate() got an unexpected keyword argument 'memory_unmeasured_ok'`, the CLI waiver test with `SystemExit: 2` (`unrecognized arguments: --memory-unmeasured-ok`); `test_compare_without_the_waiver_fails_on_unmeasured_memory` already passes (default behaviour unchanged).

- [ ] **Step 4: Implement the waiver in the gate**

Replace `lib/whisper-stt/evaluation/gate.py` with:

```python
"""Promotion gate: the ct2 candidate must not regress against the pinned Transformers baseline.

Everything is judged on the production `detailed` path; the plain final pass is reported
separately. Passing is necessary, not sufficient, evidence; reasons are codes, never content.

`memory_unmeasured_ok` is an explicit, recorded waiver for hosts where per-process GPU memory
cannot be read (Docker Desktop/WSL report N/A). With it, a run without usable per-process
memory is reported as "unmeasured" instead of failing, memory is then ignored entirely (it can
neither regress nor carry promotion) and the latency improvement alone must carry it.
"""
import math

import config
from ct2_engine import DECODING_SETTINGS
from evaluation.manifest import FLOOR_PER_LANGUAGE, LANGUAGES, MIN_NON_SPEECH
from evaluation.runner import FORMAT

REQUIRED_PATH = "detailed"
MIN_IMPROVEMENT = 0.15
_EPSILON = 1e-9
_LATENCY_KEYS = ("latencyP50Ms", "latencyP95Ms")
MEMORY_WAIVER = "memory_unmeasured_ok"


def _count(value) -> bool:
    return isinstance(value, int) and not isinstance(value, bool) and value >= 0


def _measure(value) -> bool:
    ok = isinstance(value, (int, float)) and not isinstance(value, bool)
    return ok and math.isfinite(value) and value >= 0


def _language_valid(stats: dict) -> bool:
    counts = ("samples", "referenceWords", "wordErrors", "hallucinations")
    if not all(_count(stats[k]) for k in counts) or stats["samples"] < 1 or stats["referenceWords"] < 1:
        return False
    aligned = stats.get("alignedSamples", 0)
    if not _count(aligned) or max(stats["hallucinations"], aligned) > stats["samples"]:
        return False
    if not all(_measure(stats[k]) for k in ("wer", "latencyP50Ms", "latencyP95Ms")):
        return False
    return abs(stats["wer"] - stats["wordErrors"] / stats["referenceWords"]) < _EPSILON and (
        stats["latencyP50Ms"] <= stats["latencyP95Ms"]
    )


def _path_valid(path: dict) -> bool:
    quiet = path["nonSpeech"]
    if not (_count(quiet["samples"]) and _count(quiet["hallucinations"])):
        return False
    return quiet["hallucinations"] <= quiet["samples"] and all(
        _language_valid(stats) for stats in path["languages"].values()
    )


def _memory_valid(memory: dict) -> bool:
    peak = memory.get("peakMb")
    return (peak is None or _measure(peak)) and _count(memory.get("samples", 0))


def _well_formed(run) -> bool:
    try:
        return (
            run["format"] == FORMAT
            and isinstance(run["memory"], dict)
            and isinstance(run["paths"], dict)
            and all(k in run for k in ("backend", "device", "corpusFingerprint", "modelRevision", "decoding"))
            and _memory_valid(run["memory"])
            and all(_path_valid(path) for path in run["paths"].values())
        )
    except (KeyError, TypeError, AttributeError, ZeroDivisionError):
        return False


def _coverage_ok(path: dict, minimum: int) -> bool:
    languages = path["languages"]
    return (
        all(languages.get(language, {}).get("samples", 0) >= minimum for language in LANGUAGES)
        and path["nonSpeech"]["samples"] >= MIN_NON_SPEECH
    )


def _latency_ok(path: dict) -> bool:
    return all(
        stats.get("latencyP50Ms", 0) > 0 and stats.get("latencyP95Ms", 0) > 0
        for stats in path["languages"].values()
    )


def _memory_problem(memory: dict) -> list[str]:
    if memory.get("scope") != "process":
        return ["memory_not_per_process"]
    if not memory.get("complete") or not (memory.get("peakMb") or 0) > 0:
        return ["memory_incomplete"]
    return []


def _memory_usable(baseline: dict, candidate: dict, waived: bool) -> bool:
    """Without the waiver memory is always judged; with it only when both runs measured it."""
    return not waived or not (_memory_problem(baseline["memory"]) or _memory_problem(candidate["memory"]))


def _run_problems(run: dict, minimum: int, waived: bool) -> list[str]:
    path = run["paths"].get(REQUIRED_PATH)
    if path is None:
        return ["detailed_path_missing"]
    problems = []
    if not _coverage_ok(path, minimum):
        problems.append("insufficient_coverage")
    if run["device"] != "cuda":
        problems.append("not_cuda")
    if not _latency_ok(path):
        problems.append("latency_unmeasured")
    return problems + ([] if waived else _memory_problem(run["memory"]))


def _identity_problems(baseline: dict, candidate: dict) -> list[str]:
    problems = []
    if baseline["backend"] != "transformers":
        problems.append("baseline_not_transformers")
    if candidate["backend"] != "ctranslate2":
        problems.append("candidate_not_ctranslate2")
    if baseline["modelRevision"] != config.MODEL_REVISION or candidate["modelRevision"] != config.MODEL_REVISION:
        problems.append("revision_unpinned")
    if candidate["decoding"] != DECODING_SETTINGS:
        problems.append("decoding_mismatch")
    if baseline["corpusFingerprint"] != candidate["corpusFingerprint"]:
        problems.append("corpus_mismatch")
    if baseline.get("language") != candidate.get("language"):
        problems.append("language_mismatch")
    return problems


def _rate(stats: dict, key: str) -> float:
    return stats[key] / stats["samples"]


def _language_regressions(base: dict, cand: dict) -> list[str]:
    reasons = []
    for language in LANGUAGES:
        b, c = base["languages"].get(language), cand["languages"].get(language)
        if not b or not c:
            continue
        if c["wer"] > b["wer"]:
            reasons.append(f"accuracy_regression:{language}")
        if _rate(c, "hallucinations") > _rate(b, "hallucinations"):
            reasons.append(f"hallucination_regression:{language}")
        if "alignedSamples" in b and _rate(c, "alignedSamples") < _rate(b, "alignedSamples"):
            reasons.append(f"alignment_regression:{language}")
    return reasons


def _regressions(base: dict, cand: dict) -> list[str]:
    reasons = _language_regressions(base, cand)
    if _rate(cand["nonSpeech"], "hallucinations") > _rate(base["nonSpeech"], "hallucinations"):
        reasons.append("non_speech_hallucination_regression")
    return reasons


def _latency_regressions(base: dict, cand: dict) -> list[str]:
    return [
        f"latency_regression:{language}"
        for language in LANGUAGES
        if language in base["languages"]
        and language in cand["languages"]
        and any(cand["languages"][language][k] > base["languages"][language][k] for k in _LATENCY_KEYS)
    ]


def _better(candidate: float, baseline: float) -> bool:
    return candidate <= baseline * (1 - MIN_IMPROVEMENT) + _EPSILON


def _latency_improved(base: dict, cand: dict) -> bool:
    return all(
        _better(cand["languages"][language][k], base["languages"][language][k])
        for language in LANGUAGES
        for k in _LATENCY_KEYS
    )


def _speed_memory_reasons(
    baseline: dict, candidate: dict, other_reasons: list[str], memory_usable: bool
) -> list[str]:
    """Candidate must not be slower or larger, and must be meaningfully better in one of them."""
    base, cand = baseline["paths"][REQUIRED_PATH], candidate["paths"][REQUIRED_PATH]
    base_peak, cand_peak = baseline["memory"]["peakMb"], candidate["memory"]["peakMb"]
    reasons = _latency_regressions(base, cand)
    if memory_usable and base_peak and cand_peak and cand_peak > base_peak:
        reasons.append("memory_regression")
    if other_reasons or reasons:
        return reasons
    memory_better = memory_usable and _better(cand_peak, base_peak)
    if not (_latency_improved(base, cand) or memory_better):
        reasons.append("no_meaningful_improvement")
    return reasons


def _dedupe(reasons: list[str]) -> list[str]:
    return list(dict.fromkeys(reasons))


def _evaluate(baseline: dict, candidate: dict, minimum: int, waived: bool) -> list[str]:
    reasons = _identity_problems(baseline, candidate)
    for run in (baseline, candidate):
        reasons += _run_problems(run, minimum, waived)
    base_path = baseline["paths"].get(REQUIRED_PATH)
    cand_path = candidate["paths"].get(REQUIRED_PATH)
    if base_path and cand_path:
        reasons += _regressions(base_path, cand_path)
        usable = _memory_usable(baseline, candidate, waived)
        reasons += _speed_memory_reasons(baseline, candidate, reasons, usable)
    return _dedupe(reasons)


def _waiver(baseline: dict, candidate: dict) -> dict:
    usable = _memory_usable(baseline, candidate, True)
    return {"waivers": [MEMORY_WAIVER], "memoryEvidence": "process" if usable else "unmeasured"}


def evaluate_gate(
    baseline: dict, candidate: dict, min_per_language: int, memory_unmeasured_ok: bool = False
) -> dict:
    if min_per_language < FLOOR_PER_LANGUAGE:
        raise ValueError(f"per-language minimum cannot be below the floor of {FLOOR_PER_LANGUAGE}")
    if not (_well_formed(baseline) and _well_formed(candidate)):
        return {"passed": False, "reasons": ["malformed_run"]}
    try:
        reasons = _evaluate(baseline, candidate, min_per_language, memory_unmeasured_ok)
        extra = _waiver(baseline, candidate) if memory_unmeasured_ok else {}
    except (KeyError, TypeError, ZeroDivisionError, AttributeError):
        reasons, extra = ["malformed_run"], {}
    return {"passed": not reasons, "reasons": reasons, **extra}


def _plain_report(baseline: dict, candidate: dict) -> dict:
    base, cand = baseline["paths"].get("plain"), candidate["paths"].get("plain")
    if not base or not cand:
        return {"measured": False, "regressions": []}
    return {"measured": True, "regressions": _language_regressions(base, cand)}


def _policy(min_per_language: int, memory_unmeasured_ok: bool) -> dict:
    policy = {
        "minPerLanguage": min_per_language,
        "perLanguageFloor": FLOOR_PER_LANGUAGE,
        "minNonSpeech": MIN_NON_SPEECH,
        "requiredPath": REQUIRED_PATH,
        "baselineBackend": "transformers",
        "candidateBackend": "ctranslate2",
        "pinnedRevision": config.MODEL_REVISION,
        "memoryScopeRequired": "process",
        "minImprovement": MIN_IMPROVEMENT,
        "latencyRegressionAllowed": False,
        "memoryRegressionAllowed": False,
        "improvementRequired": "all-language p50 and p95 latency, or peak memory, at least minImprovement better",
    }
    if memory_unmeasured_ok:
        policy["memoryUnmeasuredOk"] = True
        policy["improvementRequired"] += "; peak memory counts only when both runs measured it per process"
    return policy


def build_report(baseline: dict, candidate: dict, result: dict, min_per_language: int,
                 memory_unmeasured_ok: bool = False) -> dict:
    malformed = result["reasons"] == ["malformed_run"]
    plain = None if malformed else _plain_report(baseline, candidate)
    return {
        "format": 2,
        "policy": _policy(min_per_language, memory_unmeasured_ok),
        "baseline": None if malformed else baseline,
        "candidate": None if malformed else candidate,
        "gate": result,
        "plainFinalPass": plain,
        "promotionEvidence": result["passed"],
    }
```

Default behaviour is byte-for-byte unchanged: without the flag `_memory_usable` is always true, `_run_problems` still adds `memory_not_per_process`/`memory_incomplete`, and the result/policy dicts have exactly the old keys (existing tests assert dict equality).

- [ ] **Step 5: Add the CLI flag**

Replace `lib/whisper-stt/evaluation/cli.py` with:

```python
"""Offline comparison CLI: validate a corpus, run ONE backend, compare two run files.

    python -m evaluation validate --manifest corpus/manifest.json
    WHISPER_BACKEND=transformers python -m evaluation run --manifest M --out base.json
    WHISPER_BACKEND=ctranslate2  python -m evaluation run --manifest M --out cand.json
    python -m evaluation compare --baseline base.json --candidate cand.json --report report.json
    python -m evaluation compare ... --memory-unmeasured-ok   # Docker Desktop/WSL waiver, recorded

Runs happen in separate processes so only one GPU model is ever loaded. Audio never leaves
the machine and output contains counts and timings only. The per-language minimum has a
hard floor (20) that cannot be lowered. Exit codes: 0 ok, 1 gate failed, 2 unusable input.
"""
import argparse
import json
import os
import sys
import time

from evaluation import gate, manifest, memory, runner


def _default_build_engine():
    import app

    return app._build_engine()


def _load(args):
    corpus = manifest.load_manifest(args.manifest)
    manifest.require_coverage(corpus, args.min_per_language)
    return corpus


def _validate(args, build_engine, memory_factory) -> int:
    corpus = _load(args)
    counts = {lang: sum(s.category == "speech" and s.language == lang for s in corpus.samples)
              for lang in manifest.LANGUAGES}
    counts["non_speech"] = sum(s.category == "non_speech" for s in corpus.samples)
    print(json.dumps({"clips": counts, "fingerprint": corpus.fingerprint}))
    return 0


def _run(args, build_engine, memory_factory) -> int:
    corpus = _load(args)
    paths = tuple(p for p in args.paths.split(",") if p)
    if not paths or any(p not in runner.PATHS for p in paths):
        raise ValueError(f"--paths must be a comma list of {runner.PATHS}")
    result = runner.run_backend(
        build_engine(), corpus, memory=memory_factory(os.getpid()), paths=paths,
        language=args.language, clock=args.clock,
    )
    with open(args.out, "w", encoding="utf-8") as handle:
        json.dump(result, handle, indent=2, allow_nan=False)
    return 0


def _compare(args, build_engine, memory_factory) -> int:
    with open(args.baseline, encoding="utf-8") as b, open(args.candidate, encoding="utf-8") as c:
        baseline, candidate = json.load(b), json.load(c)
    waived = args.memory_unmeasured_ok
    result = gate.evaluate_gate(baseline, candidate, args.min_per_language, memory_unmeasured_ok=waived)
    with open(args.report, "w", encoding="utf-8") as handle:
        report = gate.build_report(baseline, candidate, result, args.min_per_language, memory_unmeasured_ok=waived)
        json.dump(report, handle, indent=2, allow_nan=False)
    print(json.dumps(result))
    return 0 if result["passed"] else 1


def _parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(prog="evaluation")
    sub = parser.add_subparsers(dest="command", required=True)
    for name, handler, flags in (
        ("validate", _validate, ["manifest"]),
        ("run", _run, ["manifest", "out"]),
        ("compare", _compare, ["baseline", "candidate", "report"]),
    ):
        command = sub.add_parser(name)
        command.set_defaults(handler=handler)
        for flag in flags:
            command.add_argument(f"--{flag}", required=True)
        command.add_argument("--min-per-language", type=int, default=manifest.MIN_PER_LANGUAGE)
    sub.choices["run"].add_argument("--paths", default=",".join(runner.PATHS))
    sub.choices["run"].add_argument("--language", default="auto")
    sub.choices["compare"].add_argument(
        "--memory-unmeasured-ok", action="store_true",
        help="Docker Desktop/WSL waiver: report missing per-process GPU memory as unmeasured "
             "instead of failing; latency alone must then carry promotion. Recorded in the report.",
    )
    return parser


def main(argv=None, build_engine=_default_build_engine, memory_factory=memory.process_sampler,
         clock=time.perf_counter) -> int:
    args = _parser().parse_args(argv)
    args.clock = clock  # injectable so tests measure deterministic latencies
    try:
        return args.handler(args, build_engine, memory_factory)
    except (manifest.ManifestError, ValueError, OSError) as exc:
        print(f"rejected: {exc}", file=sys.stderr)
        return 2
```

- [ ] **Step 6: Run the tests and the source-quality check**

Run (in `lib\whisper-stt`): `python -m pytest -q tests\test_eval_gate.py tests\test_eval_cli.py`
Expected: `102 passed`.

Run: `python scripts\source_quality.py check`
Expected: `Source quality: ... 0 legacy/current violations, 0 errors.`

- [ ] **Step 7: Commit (in the submodule)**

```bash
git -C lib/whisper-stt add evaluation/gate.py evaluation/cli.py tests/test_eval_gate.py tests/test_eval_cli.py
git -C lib/whisper-stt commit -m "feat(evaluation): explicit memory-unmeasured waiver for Docker Desktop/WSL" -m "compare --memory-unmeasured-ok reports missing per-process GPU memory as unmeasured instead of failing; memory then cannot regress or carry promotion, latency must. The waiver is recorded in the report. Default unchanged." -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 6 (whisper-stt submodule): synthetic corpus generator

**Files (in `lib/whisper-stt`):**
- Create: `scripts/build_synthetic_corpus.py`
- Test: `tests/test_synthetic_corpus.py`

- [ ] **Step 1: Write the failing tests**

Create `lib/whisper-stt/tests/test_synthetic_corpus.py`:

```python
import array
import json
import math
import wave

import pytest

from evaluation import manifest
from scripts import build_synthetic_corpus as corpus


def _tone(rate, seconds=0.5, hz=440.0):
    samples = [0.3 * math.sin(2 * math.pi * hz * i / rate) for i in range(int(rate * seconds))]
    return corpus.to_pcm16(samples).tobytes(), rate


def _rms(samples):
    return math.sqrt(sum((s / 32767) ** 2 for s in samples) / len(samples))


def test_sentence_sets_exceed_the_gate_floor_and_spell_numbers_as_words():
    for sentences in (corpus.EN_SENTENCES, corpus.RU_SENTENCES):
        assert len(sentences) >= 24 and len(set(sentences)) == len(sentences)
        assert not any(ch.isdigit() for s in sentences for ch in s)
    assert len(corpus.NOISE_CLIPS) >= 12


def test_resample_scales_length_and_keeps_a_constant_signal():
    flat = array.array("h", [1000] * 2400)
    out = corpus.resample_pcm16(flat, 24000, 16000)
    assert len(out) == 1600 and set(out) == {1000}
    assert corpus.resample_pcm16(flat, 16000, 16000) == flat


@pytest.mark.parametrize("kind", ["white", "pink", "brown", "hum50", "hum60", "clicks"])
def test_noise_is_deterministic_and_scaled_to_the_requested_level(kind):
    first = corpus.noise(kind, 1.0, 0.02, seed=7)
    assert len(first) == corpus.RATE and first == corpus.noise(kind, 1.0, 0.02, seed=7)
    assert _rms(first) == pytest.approx(0.02, rel=0.05)


def test_silence_is_digital_zero_and_unknown_kinds_are_rejected():
    assert set(corpus.noise("silence", 0.5, 0.0)) == {0}
    with pytest.raises(ValueError):
        corpus.noise("thunder", 1.0, 0.1)


def test_build_writes_a_corpus_the_evaluation_loader_accepts(tmp_path):
    calls = []

    def fake_tts(engine, voice, text):
        calls.append((engine, voice, text))
        return _tone(24000)

    path = corpus.build(tmp_path, fake_tts)
    loaded = manifest.load_manifest(path)
    manifest.require_coverage(loaded)
    body = json.loads(path.read_text(encoding="utf-8"))
    assert body["synthetic"] is True and all(c["consent"] is True for c in body["clips"])
    speech = [c for c in body["clips"] if c["category"] == "speech"]
    assert [c["reference"] for c in speech] == list(corpus.EN_SENTENCES + corpus.RU_SENTENCES)
    assert {e for e, _, _ in calls} == {"kokoro", "silero-v5-russian"}
    with wave.open(str(tmp_path / "en" / "001.wav"), "rb") as clip:
        assert (clip.getframerate(), clip.getnchannels(), clip.getsampwidth()) == (16000, 1, 2)


def test_build_fails_cleanly_when_the_sidecar_returns_no_audio(tmp_path):
    with pytest.raises(corpus.CorpusError):
        corpus.build(tmp_path, lambda engine, voice, text: (b"", 16000))
```

- [ ] **Step 2: Run the tests to verify they fail**

Run (in `lib\whisper-stt`): `python -m pytest -q tests\test_synthetic_corpus.py`
Expected: collection ERROR, `ImportError: cannot import name 'build_synthetic_corpus' from 'scripts'`.

- [ ] **Step 3: Implement the generator (stdlib only)**

Create `lib/whisper-stt/scripts/build_synthetic_corpus.py`:

```python
"""Build a SYNTHETIC speech-to-text evaluation corpus from the local uni-voices TTS sidecar.

    python scripts/build_synthetic_corpus.py --out "%LOCALAPPDATA%/Cortex/stt-eval-corpus"

Writes 16 kHz mono 16-bit WAVs plus `manifest.json` for `python -m evaluation`:
English clips from Kokoro voices, Russian clips from Silero voices, and non-speech clips
(silence, low/pink/brown noise, mains hum, clicks) generated here. References are the exact
script sentences that were synthesized, so they are true by construction. The corpus is
synthetic TTS speech, not recorded human speech: it is evidence about the backends on clean
read speech and must be labelled as such wherever its results are quoted. Nothing is
uploaded; the only network call is to the TTS sidecar on the given (loopback) URL.
"""
import argparse
import array
import json
import math
import random
import sys
import urllib.error
import urllib.request
import wave
from pathlib import Path

RATE = 16000
EN_VOICES = ("af_heart", "am_adam", "bf_emma", "am_michael", "af_bella", "bm_george")
RU_VOICES = ("kseniya", "aidar", "baya", "eugene", "xenia")
ENGINES = {"en": "kokoro", "ru": "silero-v5-russian"}
LEAD_SILENCE_S, TAIL_SILENCE_S = 0.25, 0.4
EN_SENTENCES = (
    "Log three sets of ten push ups for today.",
    "Start a ninety second rest timer, please.",
    "How many squats did I do on Monday?",
    "Remind me to drink some water in twenty minutes.",
    "I just finished my second set of pull ups.",
    "What's on my calendar for tomorrow morning?",
    "Add sixty kilos on the bench press, eight reps.",
    "Can you stop the timer, I'm ready to go again.",
    "Set an alarm for half past six tomorrow.",
    "How long was my run yesterday evening?",
    "Put milk, eggs and bread on the shopping list.",
    "I'm going to take a short break now.",
    "What was my best deadlift this month?",
    "Tell me a quick joke before my next set.",
    "Change the rest timer to two minutes.",
    "Did I already log my lunch today?",
    "I walked about four thousand steps this morning.",
    "Let's continue the workout with lunges.",
    "Remind me to call my mother at seven tonight.",
    "How much protein have I eaten so far?",
    "Skip the plank today, my back is sore.",
    "Thanks, that was really helpful.",
    "Read me the weather forecast for the weekend.",
    "Mark the last set as done and start the next one.",
)
RU_SENTENCES = (
    "Запиши три подхода по десять отжиманий.",
    "Поставь таймер отдыха на девяносто секунд.",
    "Сколько приседаний я сделал в понедельник?",
    "Напомни мне выпить воды через двадцать минут.",
    "Я только что закончил второй подход подтягиваний.",
    "Что у меня в календаре на завтрашнее утро?",
    "Добавь шестьдесят килограммов на жим лёжа, восемь повторений.",
    "Останови таймер, я готов продолжать.",
    "Поставь будильник на половину седьмого.",
    "Сколько времени длилась моя вчерашняя пробежка?",
    "Добавь молоко, яйца и хлеб в список покупок.",
    "Я сейчас сделаю небольшой перерыв.",
    "Какой у меня лучший результат в становой тяге за месяц?",
    "Расскажи короткую шутку перед следующим подходом.",
    "Измени таймер отдыха на две минуты.",
    "Я уже записал свой обед сегодня?",
    "Сегодня утром я прошёл около четырёх тысяч шагов.",
    "Давай продолжим тренировку выпадами.",
    "Напомни мне позвонить маме в семь вечера.",
    "Сколько белка я уже съел сегодня?",
    "Пропусти планку сегодня, у меня болит спина.",
    "Спасибо, это очень помогло.",
    "Расскажи прогноз погоды на выходные.",
    "Отметь последний подход и начни следующий.",
)
NOISE_CLIPS = (
    ("silence", 2.0, 0.0), ("silence", 1.0, 0.0), ("white", 2.0, 0.002), ("white", 2.0, 0.01),
    ("pink", 2.0, 0.01), ("pink", 3.0, 0.03), ("brown", 2.0, 0.01), ("brown", 3.0, 0.03),
    ("hum50", 2.0, 0.02), ("hum60", 2.0, 0.02), ("clicks", 2.0, 0.05), ("clicks", 3.0, 0.15),
)


class CorpusError(RuntimeError):
    """The sidecar did not produce usable audio."""


def _clamp(value: float) -> int:
    return max(-32768, min(32767, int(round(value * 32767))))


def to_pcm16(samples) -> array.array:
    return array.array("h", (_clamp(s) for s in samples))


def resample_pcm16(samples: array.array, src_rate: int, dst_rate: int) -> array.array:
    """Linear-interpolation resample of 16-bit mono PCM."""
    if src_rate == dst_rate or not samples:
        return array.array("h", samples)
    length = max(1, int(len(samples) * dst_rate / src_rate))
    step, last = src_rate / dst_rate, len(samples) - 1
    out = array.array("h")
    for i in range(length):
        pos = i * step
        left = min(int(pos), last)
        right = min(left + 1, last)
        frac = pos - left
        out.append(int(round(samples[left] * (1 - frac) + samples[right] * frac)))
    return out


def _scaled(raw: list, rms: float) -> list:
    current = math.sqrt(sum(v * v for v in raw) / len(raw)) or 1.0
    return [v * rms / current for v in raw]


def _pink(rng: random.Random, count: int) -> list:
    b0 = b1 = b2 = 0.0
    out = []
    for _ in range(count):
        white = rng.uniform(-1, 1)
        b0 = 0.99765 * b0 + white * 0.0990460
        b1 = 0.96300 * b1 + white * 0.2965164
        b2 = 0.57000 * b2 + white * 1.0526913
        out.append(b0 + b1 + b2 + white * 0.1848)
    return out


def _brown(rng: random.Random, count: int) -> list:
    level, out = 0.0, []
    for _ in range(count):
        level = 0.995 * level + rng.uniform(-1, 1) * 0.1
        out.append(level)
    return out


def _hum(base_hz: float, count: int) -> list:
    return [sum(math.sin(2 * math.pi * base_hz * k * i / RATE) / k for k in (1, 2, 3)) for i in range(count)]


def _clicks(rng: random.Random, count: int) -> list:
    out = [0.0] * count
    for _ in range(max(1, count // 4000)):
        start = rng.randrange(0, max(1, count - 40))
        for j in range(40):
            out[start + j] = math.exp(-j / 6) * rng.choice((-1, 1))
    return out


def noise(kind: str, seconds: float, rms: float, seed: int = 0) -> array.array:
    """Deterministic non-speech clip of `kind`, scaled to `rms` (0 = digital silence)."""
    count, rng = int(seconds * RATE), random.Random(seed)
    makers = {
        "white": lambda: [rng.uniform(-1, 1) for _ in range(count)],
        "pink": lambda: _pink(rng, count),
        "brown": lambda: _brown(rng, count),
        "hum50": lambda: _hum(50.0, count),
        "hum60": lambda: _hum(60.0, count),
        "clicks": lambda: _clicks(rng, count),
    }
    if kind == "silence" or rms == 0:
        return array.array("h", bytes(2 * count))
    if kind not in makers:
        raise ValueError(f"unknown noise kind {kind!r}")
    return to_pcm16(_scaled(makers[kind](), rms))


def write_wav(path: Path, samples: array.array) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    data = array.array("h", samples)
    if sys.byteorder != "little":
        data.byteswap()
    with wave.open(str(path), "wb") as out:
        out.setnchannels(1)
        out.setsampwidth(2)
        out.setframerate(RATE)
        out.writeframes(data.tobytes())


def http_synthesize(base_url: str, engine: str, voice: str, text: str) -> tuple:
    """POST /v1/synthesize/stream; returns (pcm16 little-endian bytes, sample rate)."""
    body = json.dumps({"engine": engine, "voice": voice, "text": text, "sampleRate": RATE}).encode("utf-8")
    request = urllib.request.Request(f"{base_url.rstrip('/')}/v1/synthesize/stream", data=body,
                                     headers={"Content-Type": "application/json"}, method="POST")
    try:
        with urllib.request.urlopen(request, timeout=120) as response:
            return response.read(), int(response.headers.get("X-Sample-Rate", RATE))
    except (urllib.error.URLError, OSError, ValueError) as exc:
        raise CorpusError(f"TTS sidecar request failed for {engine}/{voice}: {exc}") from exc


def _speech_clip(synthesize, language: str, voice: str, text: str) -> array.array:
    pcm, rate = synthesize(ENGINES[language], voice, text)
    if len(pcm) < 2:
        raise CorpusError(f"no audio for a {language} sentence ({ENGINES[language]}/{voice})")
    samples = array.array("h")
    samples.frombytes(pcm[: len(pcm) - len(pcm) % 2])
    if sys.byteorder != "little":
        samples.byteswap()
    padded = noise("silence", LEAD_SILENCE_S, 0) + resample_pcm16(samples, rate, RATE)
    return padded + noise("silence", TAIL_SILENCE_S, 0)


def _speech_entries(out_dir: Path, synthesize) -> list:
    clips = []
    for language, sentences, voices in (("en", EN_SENTENCES, EN_VOICES), ("ru", RU_SENTENCES, RU_VOICES)):
        for index, text in enumerate(sentences, start=1):
            voice = voices[(index - 1) % len(voices)]
            name = f"{language}/{index:03d}.wav"
            write_wav(out_dir / name, _speech_clip(synthesize, language, voice, text))
            clips.append({"file": name, "language": language, "reference": text, "consent": True,
                          "category": "speech", "voice": voice})
    return clips


def _noise_entries(out_dir: Path) -> list:
    clips = []
    for index, (kind, seconds, rms) in enumerate(NOISE_CLIPS, start=1):
        name = f"noise/{index:02d}-{kind}.wav"
        write_wav(out_dir / name, noise(kind, seconds, rms, seed=index))
        clips.append({"file": name, "reference": "", "consent": True, "category": "non_speech"})
    return clips


def write_manifest(out_dir: Path, clips: list) -> Path:
    path = out_dir / "manifest.json"
    manifest = {
        "synthetic": True,
        "source": "uni-voices TTS (Kokoro en, Silero ru) + generated noise; references are the script text",
        "clips": clips,
    }
    path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return path


def build(out_dir: Path, synthesize) -> Path:
    """Write every clip and the manifest; `synthesize(engine, voice, text) -> (pcm, rate)`."""
    out_dir = Path(out_dir)
    clips = _speech_entries(out_dir, synthesize) + _noise_entries(out_dir)
    return write_manifest(out_dir, clips)


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--out", required=True, help="corpus folder (keep it outside git)")
    parser.add_argument("--tts-url", default="http://127.0.0.1:8000")
    args = parser.parse_args(argv)
    try:
        path = build(Path(args.out), lambda e, v, t: http_synthesize(args.tts_url, e, v, t))
    except CorpusError as exc:
        print(f"corpus build failed: {exc}", file=sys.stderr)
        return 1
    print(f"wrote {path}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
```

- [ ] **Step 4: Run the tests, the quality check and a live smoke call**

Run (in `lib\whisper-stt`): `python -m pytest -q tests\test_synthetic_corpus.py`
Expected: `11 passed`.

Run: `python scripts\source_quality.py check`
Expected: `... 0 errors.`

Live check against the running sidecar (no files written):

```powershell
@'
from scripts import build_synthetic_corpus as c
for e, v, t in (("kokoro", "af_heart", c.EN_SENTENCES[0]), ("silero-v5-russian", "kseniya", c.RU_SENTENCES[0])):
    pcm, rate = c.http_synthesize("http://127.0.0.1:8000", e, v, t)
    print(e, rate, round(len(pcm) / 2 / rate, 2), "s")
'@ | python -
```

Expected: `kokoro 16000 2.9 s` and `silero-v5-russian 16000 2.46 s` (±0.3 s).

- [ ] **Step 5: Commit (in the submodule)**

```bash
git -C lib/whisper-stt add scripts/build_synthetic_corpus.py tests/test_synthetic_corpus.py
git -C lib/whisper-stt commit -m "feat(evaluation): synthetic en/ru corpus generator from the uni-voices TTS sidecar" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 7 (whisper-stt submodule): publish a `-ct2` release image; docs; merge; bump the parent pointer

**Files (in `lib/whisper-stt`):**
- Modify: `.github/workflows/release.yml`, `README.md`
- Test: `tests/test_build_pins.py`
- Parent: `lib/whisper-stt` (gitlink)

- [ ] **Step 1: Write the failing test**

Append to `lib/whisper-stt/tests/test_build_pins.py`:

```python
def test_release_publishes_the_ct2_backend_as_a_separately_tagged_image():
    release = (ROOT / ".github" / "workflows" / "release.yml").read_text(encoding="utf-8")
    assert "backend: transformers" in release and "backend: ctranslate2" in release
    assert 'suffix: "-ct2"' in release and "suffix=${{ matrix.suffix }},onlatest=true" in release
    assert "build-args: WHISPER_BACKEND=${{ matrix.backend }}" in release
```

- [ ] **Step 2: Run it to verify it fails**

Run (in `lib\whisper-stt`): `python -m pytest -q tests\test_build_pins.py`
Expected: 1 FAILED (`assert "backend: transformers" in release`).

- [ ] **Step 3: Build both backends in the release workflow**

Replace `lib/whisper-stt/.github/workflows/release.yml` with:

```yaml
name: release

# Build and publish the GPU images to GHCR. The build number bumps on every run
# (github.run_number), so the published semantic version is 0.1.<run_number>.
# Two images per run, one backend each: Transformers (default) keeps the plain tags
# (0.1.<n>, 0.1, latest); CTranslate2 gets the same tags with a -ct2 suffix.
# Consumers (Cortex docker-compose) pin one of them by digest after the promotion gate.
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
    strategy:
      fail-fast: false
      matrix:
        include:
          - backend: transformers
            suffix: ""
          - backend: ctranslate2
            suffix: "-ct2"
    steps:
      - uses: actions/checkout@v4
      - name: Gate source quality before building models
        run: |
          python3 -m unittest discover -s tests -p test_source_quality.py
          python3 scripts/source_quality.py check

      # The image bakes the Whisper weights at build time, so it is large.
      # Reclaim preinstalled toolchains the runner doesn't need or the build can
      # run out of disk mid-way.
      - name: Free disk space
        run: |
          sudo rm -rf /usr/share/dotnet /opt/ghc /usr/local/lib/android \
            /usr/local/share/boost "$AGENT_TOOLSDIRECTORY" || true
          sudo docker system prune -af || true
          df -h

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
          images: ghcr.io/${{ github.repository_owner }}/whisper-stt
          flavor: |
            suffix=${{ matrix.suffix }},onlatest=true
          tags: |
            type=raw,value=${{ steps.ver.outputs.version }}
            type=raw,value=0.1
            type=raw,value=latest

      - name: Build and push
        uses: docker/build-push-action@v6
        with:
          context: .
          push: true
          build-args: WHISPER_BACKEND=${{ matrix.backend }}
          tags: ${{ steps.meta.outputs.tags }}
          labels: ${{ steps.meta.outputs.labels }}
```

`onlatest=true` matters: without it `docker/metadata-action` does not suffix the `latest` tag and the ct2 job would overwrite the Transformers `latest`.

- [ ] **Step 4: Document the waiver, the corpus and the release tags**

In `lib/whisper-stt/README.md`, replace

````markdown
```bash
docker build --build-arg WHISPER_BACKEND=ctranslate2 -t whisper-stt:ct2 .
```
````

with

````markdown
```bash
docker build --build-arg WHISPER_BACKEND=ctranslate2 -t whisper-stt:ct2 .
```

Releases publish both backends from the same commit: `ghcr.io/yury-opolev/whisper-stt:0.1.<n>`
(also `0.1`, `latest`; Transformers) and `ghcr.io/yury-opolev/whisper-stt:0.1.<n>-ct2` (also
`0.1-ct2`, `latest-ct2`; CTranslate2). Consumers pin one by digest after the gate below passes.
````

and replace

```markdown
deployment. **Docker Desktop/WSL blocker:** per-process GPU memory is typically N/A there, so
the memory gate fails and no promotion evidence is produced. Run the evaluation inside the
image on a host where `nvidia-smi` lists the benchmark PID (the `evaluation/` package and
`corpus` are copied/mounted into the container for this), or collect evidence on native Linux.
```

with

```markdown
deployment. **Docker Desktop/WSL:** per-process GPU memory is typically N/A there, so by
default the memory gate fails and no promotion evidence is produced. `compare
--memory-unmeasured-ok` is an explicit waiver for such hosts: a run without per-process memory
is reported as `memoryEvidence: "unmeasured"` instead of failing, memory can then neither
regress nor carry promotion, so every language's p50 and p95 latency must be at least 15%
better. The waiver is recorded in the report (`policy.memoryUnmeasuredOk`, `gate.waivers`);
without the flag nothing changes. Hosts where `nvidia-smi` lists the benchmark PID (native
Linux) should not use it. Run the evaluation inside the image (the `evaluation/` package is in
the image; mount the corpus).

**Synthetic corpus.** `python scripts/build_synthetic_corpus.py --out <folder>` builds a
gate-sized corpus (24 en + 24 ru sentences, 12 non-speech clips) from a running uni-voices TTS
sidecar (`--tts-url`, default `http://127.0.0.1:8000`; Kokoro for English, Silero for Russian)
plus generated silence/noise/hum/clicks. References are the synthesized script text, so they
are true by construction, and the manifest is marked `"synthetic": true`. It is clean read TTS
speech, not recorded human speech: quote its results as such. Keep the folder outside git.
```

Leave the "**Status: implemented, not validated. The candidate image is unverified until a GPU smoke test passes.**" paragraph as is (`test_ct2_candidate_image_is_documented_as_unverified_until_a_gpu_smoke_test` pins it; Task 9 updates it once the gate passed).

- [ ] **Step 5: Run the full submodule suite and the quality check**

Run (in `lib\whisper-stt`): `python -m pytest -q`
Expected: `297 passed`.

Run: `python scripts\source_quality.py check`
Expected: `... 0 errors.`

- [ ] **Step 6: Commit, push, open and merge the PR (submodule repo)**

```powershell
git -C lib\whisper-stt add .github/workflows/release.yml README.md tests/test_build_pins.py
git -C lib\whisper-stt commit -m "build(release): publish a -ct2 CTranslate2 image next to the default" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
git -C lib\whisper-stt push -u origin feat/eval-waiver-corpus-ct2-release
gh pr create -R yury-opolev/whisper-stt --base main --head feat/eval-waiver-corpus-ct2-release --title "Evaluation waiver for Docker Desktop, synthetic corpus, -ct2 release image" --body "Memory-unmeasured waiver on compare (recorded in the report, default unchanged), a synthetic en/ru corpus generator, and a release matrix that also publishes ghcr.io/yury-opolev/whisper-stt:<version>-ct2. Needed by cortex-agent voice P1 (STT CTranslate2 evaluation)."
gh pr checks -R yury-opolev/whisper-stt --watch
gh pr merge -R yury-opolev/whisper-stt --squash --delete-branch
```

Expected: the `ci` check passes; after the merge the `release` workflow on `main` builds two jobs (`transformers`, `ctranslate2`). Wait for it: `gh run watch -R yury-opolev/whisper-stt $(gh run list -R yury-opolev/whisper-stt -w release -L 1 --json databaseId -q ".[0].databaseId")`. Record its run number `N` (`gh run list -R yury-opolev/whisper-stt -w release -L 1 --json number -q ".[0].number"`); the candidate tag is `ghcr.io/yury-opolev/whisper-stt:0.1.N-ct2`.

- [ ] **Step 7: Point the parent at the merged commit**

```powershell
git -C lib\whisper-stt fetch origin
git -C lib\whisper-stt checkout --detach origin/main
git add lib/whisper-stt
git commit -m "chore(stt): bump whisper-stt (eval waiver, synthetic corpus, -ct2 release)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

Expected: `git submodule status lib/whisper-stt` shows the merge commit with no `+`.

---

### Task 8: Cortex evaluation and gated promotion scripts

**Files:**
- Modify: `docker-compose.yml` (stt `build:`)
- Create: `scripts/Invoke-SttBackendEvaluation.ps1`, `scripts/Promote-SttBackend.ps1`
- Create: `tests/deployment/test_stt_promotion.py`
- Create: `docs/stt-backend-evaluation.md`
- Modify: `docs/self-update.md`, `.github/workflows/source-quality.yml`

- [ ] **Step 1: Write the failing tests**

Create `tests/deployment/test_stt_promotion.py`:

```python
import json
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
import unittest

ROOT = Path(__file__).resolve().parents[2]
NEW_DIGEST = "ghcr.io/yury-opolev/whisper-stt@sha256:" + "a" * 64
IMAGE_ID = "sha256:" + "b" * 64
DOCKER_STUB = (
    "function global:docker { $global:LASTEXITCODE = 0; $line = $args -join ' '; "
    f"if ($line -like 'image inspect*RepoDigests*') {{ '{NEW_DIGEST}' }} "
    f"elseif ($line -like 'image inspect*.Id*') {{ '{IMAGE_ID}' }} "
    "elseif ($line -like 'run *printenv*') { 'ctranslate2' } }; "
)


class SttPromotionTests(unittest.TestCase):
    def _promote(self, folder, report=None, image_id=IMAGE_ID):
        folder = Path(folder)
        compose = folder / "docker-compose.yml"
        shutil.copyfile(ROOT / "docker-compose.yml", compose)
        evaluation = folder / "eval"
        evaluation.mkdir()
        passed = {"promotionEvidence": True, "gate": {"passed": True, "reasons": []},
                  "candidate": {"backend": "ctranslate2"}}
        (evaluation / "report.json").write_text(json.dumps(report or passed), encoding="utf-8")
        meta = {"candidateImage": "ghcr.io/yury-opolev/whisper-stt:0.1.9-ct2", "candidateImageId": image_id}
        (evaluation / "evaluation-meta.json").write_text(json.dumps(meta), encoding="utf-8")
        script = ROOT / "scripts" / "Promote-SttBackend.ps1"
        command = (DOCKER_STUB + f"& '{script}' -EvaluationDir '{evaluation}' -ComposePath '{compose}'; "
                   "exit $LASTEXITCODE")
        completed = subprocess.run(["pwsh", "-NoProfile", "-Command", command],
                                   capture_output=True, text=True, timeout=60)
        return completed, compose.read_text(encoding="utf-8")

    def test_stt_local_build_backend_is_a_compose_variable(self):
        compose = (ROOT / "docker-compose.yml").read_text(encoding="utf-8")
        self.assertRegex(compose, r'(?m)^        WHISPER_BACKEND: "\$\{WHISPER_STT_BACKEND:-(transformers|ctranslate2)\}"$')

    def test_promotion_pins_the_evaluated_ct2_digest_and_backend_only(self):
        original = (ROOT / "docker-compose.yml").read_text(encoding="utf-8")
        with TemporaryDirectory() as folder:
            completed, compose = self._promote(folder)
        self.assertEqual(0, completed.returncode, completed.stdout + completed.stderr)
        self.assertIn(f'image: "${{WHISPER_STT_IMAGE:-{NEW_DIGEST}}}"', compose)
        self.assertIn('WHISPER_BACKEND: "${WHISPER_STT_BACKEND:-ctranslate2}"', compose)
        changed = [(a, b) for a, b in zip(original.splitlines(), compose.splitlines()) if a != b]
        self.assertEqual(2, len(changed))
        self.assertEqual(len(original.splitlines()), len(compose.splitlines()))

    def test_promotion_refuses_a_failed_gate(self):
        failed = {"promotionEvidence": False, "gate": {"passed": False, "reasons": ["latency_regression:ru"]},
                  "candidate": {"backend": "ctranslate2"}}
        with TemporaryDirectory() as folder:
            completed, compose = self._promote(folder, report=failed)
        self.assertNotEqual(0, completed.returncode)
        self.assertNotIn(NEW_DIGEST, compose)

    def test_promotion_refuses_an_image_that_was_not_the_evaluated_one(self):
        with TemporaryDirectory() as folder:
            completed, compose = self._promote(folder, image_id="sha256:" + "c" * 64)
        self.assertNotEqual(0, completed.returncode)
        self.assertNotIn(NEW_DIGEST, compose)


if __name__ == "__main__":
    unittest.main()
```

- [ ] **Step 2: Run them to verify they fail**

Run: `python -m unittest discover -s tests\deployment -p test_stt_promotion.py`
Expected: 2 FAILED — `test_stt_local_build_backend_is_a_compose_variable` (regex not found) and `test_promotion_pins_the_evaluated_ct2_digest_and_backend_only` (`Promote-SttBackend.ps1` is not recognized → non-zero exit). The two refusal tests pass vacuously until the script exists; they guard it afterwards.

- [ ] **Step 3: Make the local-build backend a compose variable**

In `docker-compose.yml`, in the `stt:` service, replace

```yaml
    build:
      context: ./lib/whisper-stt
    container_name: cortex-stt
```

with

```yaml
    build:
      context: ./lib/whisper-stt
      args:
        # Backend baked into a LOCAL build (`docker compose build stt`); released images carry their
        # own. Promote-SttBackend.ps1 flips this default together with the image digest.
        WHISPER_BACKEND: "${WHISPER_STT_BACKEND:-transformers}"
    container_name: cortex-stt
```

Verify: `docker compose -f docker-compose.yml --profile voice config stt` prints `WHISPER_BACKEND: transformers` under `build.args` and the unchanged pinned image.

- [ ] **Step 4: Create the evaluation script**

Create `scripts/Invoke-SttBackendEvaluation.ps1`:

```powershell
<#
.SYNOPSIS
    Run the whisper-stt CTranslate2 promotion gate on this machine (Docker Desktop + NVIDIA GPU).

.DESCRIPTION
    1. Builds the synthetic corpus if -CorpusDir has no manifest.json
       (lib\whisper-stt\scripts\build_synthetic_corpus.py; cortex-uni-voices must be running).
    2. Makes sure the baseline and candidate images exist: a ghcr.io reference is pulled, a local
       tag is built from lib\whisper-stt when missing or with -Rebuild. The baseline defaults to the
       Transformers image production runs today (the WHISPER_STT_IMAGE pin in docker-compose.yml).
    3. Stops cortex-stt to free VRAM for the run and starts it again afterwards (finally block).
       Do not use voice while this runs.
    4. Validates the corpus, then runs `python -m evaluation run` once per backend inside its
       image (--gpus all, corpus mounted read-only at /corpus, results at /out).
    5. Runs `compare --memory-unmeasured-ok` inside the candidate image: Docker Desktop/WSL
       cannot read per-process GPU memory, so memory is recorded as unmeasured and only the
       latency improvement can carry promotion (the waiver is written into the report).
    Writes base.json, cand.json, report.json and evaluation-meta.json (image ids, corpus, waiver)
    to -OutDir. Exit code is compare's: 0 passed, 1 gate failed, 2 unusable input.

    To produce evidence Promote-SttBackend.ps1 accepts, evaluate the RELEASED candidate:
    -CandidateImage ghcr.io/yury-opolev/whisper-stt:<version>-ct2

.EXAMPLE
    .\scripts\Invoke-SttBackendEvaluation.ps1 -CandidateImage ghcr.io/yury-opolev/whisper-stt:0.1.9-ct2
.EXAMPLE
    .\scripts\Invoke-SttBackendEvaluation.ps1 -DryRun
#>
[CmdletBinding()]
param(
    [string]$CorpusDir = (Join-Path $env:LOCALAPPDATA 'Cortex\stt-eval-corpus'),
    [string]$OutDir = (Join-Path $env:LOCALAPPDATA ('Cortex\stt-eval\' + (Get-Date -Format 'yyyyMMdd-HHmmss'))),
    [string]$BaselineImage = '',
    [string]$CandidateImage = 'whisper-stt:ct2',
    [string]$Language = 'auto',
    [string]$SttContainer = 'cortex-stt',
    [switch]$Rebuild,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$source = Join-Path $repoRoot 'lib\whisper-stt'

if (-not $BaselineImage) {
    # Default baseline: the Transformers image production runs today (the compose pin).
    $compose = Get-Content -Raw (Join-Path $repoRoot 'docker-compose.yml')
    $BaselineImage = [regex]::Match($compose, 'WHISPER_STT_IMAGE:-(ghcr\.io/yury-opolev/whisper-stt@sha256:[0-9a-f]{64})').Groups[1].Value
    if (-not $BaselineImage) { throw 'no pinned whisper-stt image found in docker-compose.yml' }
}

function Invoke-Docker([string[]]$Arguments, [switch]$AllowFailure) {
    Write-Host "docker $($Arguments -join ' ')" -ForegroundColor Gray
    if ($DryRun) { $global:LASTEXITCODE = 0; return }
    & docker @Arguments | ForEach-Object { Write-Host $_ }
    if ($LASTEXITCODE -ne 0 -and -not $AllowFailure) { throw "docker $($Arguments[0]) failed ($LASTEXITCODE)" }
}

function Test-DockerImage([string]$Image) {
    if ($DryRun) { return $true }
    & docker image inspect $Image *> $null
    return $LASTEXITCODE -eq 0
}

function Initialize-EvaluationImage([string]$Image, [string]$Backend) {
    if ($Image.StartsWith('ghcr.io/')) { Invoke-Docker @('pull', $Image); return }
    if ($Rebuild -or -not (Test-DockerImage $Image)) {
        Invoke-Docker @('build', '--build-arg', "WHISPER_BACKEND=$Backend", '-t', $Image, $source)
    }
}

function Get-ImageId([string]$Image) {
    if ($DryRun) { return 'dry-run' }
    return (& docker image inspect --format '{{.Id}}' $Image).Trim()
}

function Invoke-Evaluation([string]$Image, [string]$Backend, [string[]]$Command, [switch]$Gpu, [switch]$AllowFailure) {
    $dockerArgs = @('run', '--rm')
    if ($Gpu) { $dockerArgs += @('--gpus', 'all') }
    $dockerArgs += @('-e', "WHISPER_BACKEND=$Backend", '-v', "${CorpusDir}:/corpus:ro", '-v', "${OutDir}:/out",
        '--entrypoint', 'python', $Image, '-m', 'evaluation') + $Command
    Invoke-Docker $dockerArgs -AllowFailure:$AllowFailure
}

$manifest = Join-Path $CorpusDir 'manifest.json'
if (-not (Test-Path $manifest)) {
    $builder = Join-Path $source 'scripts\build_synthetic_corpus.py'
    Write-Host "python $builder --out $CorpusDir" -ForegroundColor Gray
    if (-not $DryRun) {
        & python $builder --out $CorpusDir
        if ($LASTEXITCODE -ne 0) { throw 'corpus build failed (is cortex-uni-voices running?)' }
    }
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
Initialize-EvaluationImage $BaselineImage 'transformers'
Initialize-EvaluationImage $CandidateImage 'ctranslate2'

$sttWasRunning = $false
if (-not $DryRun) { $sttWasRunning = (& docker inspect --format '{{.State.Running}}' $SttContainer 2>$null) -eq 'true' }
$code = 2
try {
    if ($sttWasRunning) { Invoke-Docker @('stop', $SttContainer) }
    Invoke-Evaluation $CandidateImage 'ctranslate2' @('validate', '--manifest', '/corpus/manifest.json')
    Invoke-Evaluation $BaselineImage 'transformers' @('run', '--manifest', '/corpus/manifest.json', '--out', '/out/base.json', '--language', $Language) -Gpu
    Invoke-Evaluation $CandidateImage 'ctranslate2' @('run', '--manifest', '/corpus/manifest.json', '--out', '/out/cand.json', '--language', $Language) -Gpu
    Invoke-Evaluation $CandidateImage 'ctranslate2' @('compare', '--baseline', '/out/base.json', '--candidate', '/out/cand.json', '--report', '/out/report.json', '--memory-unmeasured-ok') -AllowFailure
    $code = $LASTEXITCODE
}
finally {
    if ($sttWasRunning) { Invoke-Docker @('start', $SttContainer) -AllowFailure }
}

$synthetic = $false
if (Test-Path $manifest) { $synthetic = [bool]((Get-Content -Raw $manifest | ConvertFrom-Json).synthetic) }
$meta = [ordered]@{
    createdUtc = (Get-Date).ToUniversalTime().ToString('o')
    baselineImage = $BaselineImage
    baselineImageId = Get-ImageId $BaselineImage
    candidateImage = $CandidateImage
    candidateImageId = Get-ImageId $CandidateImage
    corpusDir = $CorpusDir
    syntheticCorpus = $synthetic
    language = $Language
    memoryWaiver = 'memory_unmeasured_ok'
}
$meta | ConvertTo-Json | Set-Content -Path (Join-Path $OutDir 'evaluation-meta.json') -Encoding utf8

$reportPath = Join-Path $OutDir 'report.json'
if (Test-Path $reportPath) {
    $gate = (Get-Content -Raw $reportPath | ConvertFrom-Json).gate
    $verdict = if ($gate.passed) { 'PASSED' } else { 'FAILED: ' + ($gate.reasons -join ', ') }
    Write-Host "STT gate $verdict (memory: $($gate.memoryEvidence)); report: $reportPath"
}
exit $code
```

- [ ] **Step 5: Create the promotion script**

Create `scripts/Promote-SttBackend.ps1`:

```powershell
<#
.SYNOPSIS
    Promote the CTranslate2 whisper-stt backend to the compose default, ONLY when its gate passed.

.DESCRIPTION
    Reads report.json and evaluation-meta.json written by Invoke-SttBackendEvaluation.ps1 and
    refuses unless:
      - the report is promotion evidence (gate passed, candidate backend ctranslate2);
      - the evaluated candidate is a released GHCR whisper-stt image;
      - the pulled image is byte-for-byte the evaluated one (same image id);
      - the image really runs the ctranslate2 backend (WHISPER_BACKEND baked into the image).
    Then it rewrites the stt service in docker-compose.yml: the WHISPER_STT_IMAGE default digest
    becomes the evaluated image's digest and the local-build backend default becomes ctranslate2.
    Nothing else in the file changes. Commit the change and deploy with Self-Update; the Bridge
    recreates cortex-stt on the new digest at startup (the image is already pulled here).

    Rollback: restore the previous digest/backend lines (git revert the promotion commit) and
    redeploy. Immediate rollback without a deploy: set a user environment variable
    WHISPER_STT_IMAGE=<previous digest reference> (printed below), restart the Bridge, then
    `docker compose -f "$env:LOCALAPPDATA\Cortex\docker-compose.yml" --profile voice up -d stt`.

.EXAMPLE
    .\scripts\Promote-SttBackend.ps1 -EvaluationDir "$env:LOCALAPPDATA\Cortex\stt-eval\20261221-140000"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$EvaluationDir,
    [string]$ComposePath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'docker-compose.yml'),
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$releasedRepository = 'ghcr.io/yury-opolev/whisper-stt'
$digestPattern = '^ghcr\.io/yury-opolev/whisper-stt@sha256:[0-9a-f]{64}$'
$imageLine = '(?m)^(    image: "\$\{WHISPER_STT_IMAGE:-)(ghcr\.io/yury-opolev/whisper-stt@sha256:[0-9a-f]{64})(\}")(?=\r?$)'
$backendLine = '(?m)^(        WHISPER_BACKEND: "\$\{WHISPER_STT_BACKEND:-)(\w+)(\}")(?=\r?$)'

function Read-Json([string]$Path) {
    if (-not (Test-Path $Path)) { throw "missing $Path" }
    return Get-Content -Raw -Path $Path | ConvertFrom-Json
}

function Invoke-DockerText([string[]]$Arguments) {
    $output = & docker @Arguments
    if ($LASTEXITCODE -ne 0) { throw "docker $($Arguments -join ' ') failed ($LASTEXITCODE)" }
    return (@($output) -join "`n").Trim()
}

$report = Read-Json (Join-Path $EvaluationDir 'report.json')
$meta = Read-Json (Join-Path $EvaluationDir 'evaluation-meta.json')
if ($report.promotionEvidence -ne $true -or $report.gate.passed -ne $true -or $report.candidate.backend -ne 'ctranslate2') {
    throw "refusing: the report is not ctranslate2 promotion evidence (reasons: $($report.gate.reasons -join ', '))"
}

$image = [string]$meta.candidateImage
if (-not $image.StartsWith("${releasedRepository}:") -and -not $image.StartsWith("${releasedRepository}@")) {
    throw "refusing: only a released $releasedRepository image can be pinned (evaluated: $image)"
}

Invoke-DockerText @('pull', $image) | Out-Null
$digests = (Invoke-DockerText @('image', 'inspect', '--format', '{{join .RepoDigests "\n"}}', $image)) -split "`n"
$digest = $digests | Where-Object { $_ -match $digestPattern } | Select-Object -First 1
if (-not $digest) { throw "refusing: no $releasedRepository digest for $image" }

$imageId = Invoke-DockerText @('image', 'inspect', '--format', '{{.Id}}', $image)
if ($imageId -ne [string]$meta.candidateImageId) {
    throw "refusing: $image is $imageId but the evaluated image was $($meta.candidateImageId)"
}

$backend = Invoke-DockerText @('run', '--rm', '--entrypoint', 'printenv', $digest, 'WHISPER_BACKEND')
if ($backend -ne 'ctranslate2') { throw "refusing: $digest runs backend '$backend', not ctranslate2" }

$compose = Get-Content -Raw -Path $ComposePath
$imageMatches = [regex]::Matches($compose, $imageLine)
$backendMatches = [regex]::Matches($compose, $backendLine)
if ($imageMatches.Count -ne 1 -or $backendMatches.Count -ne 1) {
    throw "refusing: expected exactly one stt image line and one WHISPER_STT_BACKEND line in $ComposePath"
}

$previous = $imageMatches[0].Groups[2].Value
$updated = [regex]::Replace($compose, $imageLine, { param($m) $m.Groups[1].Value + $digest + $m.Groups[3].Value })
$updated = [regex]::Replace($updated, $backendLine, { param($m) $m.Groups[1].Value + 'ctranslate2' + $m.Groups[3].Value })

Write-Host "stt image : $previous -> $digest"
Write-Host "rollback  : WHISPER_STT_IMAGE=$previous (see the script help)"
if ($DryRun) {
    Write-Host 'dry run: docker-compose.yml not modified'
    exit 0
}

[System.IO.File]::WriteAllText($ComposePath, $updated)
Write-Host "updated $ComposePath; commit it and deploy with .\scripts\Self-Update.ps1 -Schedule -SkipPull"
```

- [ ] **Step 6: Run the tests and a dry run**

Run: `python -m unittest discover -s tests\deployment -p test_stt_promotion.py`
Expected: `Ran 4 tests ... OK`.

Run: `python -m unittest discover -s tests\deployment -p test_build_options.py`
Expected: OK (the digest-pin test still matches the `image:` line).

Run: `pwsh -NoProfile -File scripts\Invoke-SttBackendEvaluation.ps1 -DryRun -CandidateImage ghcr.io/yury-opolev/whisper-stt:0.1.N-ct2 -OutDir .\artifacts\stt-eval-dry`
Expected: prints the corpus build command (if no corpus yet), `docker pull` for both images (baseline = the compose-pinned `…@sha256:ba40fe36…`), then `validate`, two `run ... --gpus all` lines and `compare ... --memory-unmeasured-ok`; exit 0.

- [ ] **Step 7: Document the procedure**

Create `docs/stt-backend-evaluation.md`:

````markdown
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
````

In `docs/self-update.md`, after the paragraph that ends `Remove those development overrides before a released deployment.`, add:

```markdown
The STT backend (Transformers vs CTranslate2) is switched only by pinning a different
whisper-stt digest after its promotion gate: see [STT backend evaluation](stt-backend-evaluation.md).
```

- [ ] **Step 8: Run the promotion tests in CI**

In `.github/workflows/source-quality.yml`, in the step `Test deployment workload preservation`, change the pattern so both deployment test files run:

```yaml
        run: python -m unittest discover -s tests\deployment -p "test_*.py"
```

- [ ] **Step 9: Commit**

```bash
git add docker-compose.yml scripts/Invoke-SttBackendEvaluation.ps1 scripts/Promote-SttBackend.ps1 tests/deployment/test_stt_promotion.py docs/stt-backend-evaluation.md docs/self-update.md .github/workflows/source-quality.yml
git commit -m "feat(stt): CTranslate2 evaluation run and gated, digest-pinned promotion" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 9 (operational): run the gate, promote or record the failure, deploy

Prerequisites: Tasks 1–8 committed; `cortex-uni-voices` running; the `-ct2` release from Task 7 published as `0.1.N-ct2`.

- [ ] **Step 1: Run the evaluation**

```powershell
.\scripts\Invoke-SttBackendEvaluation.ps1 -CandidateImage ghcr.io/yury-opolev/whisper-stt:0.1.N-ct2
$code = $LASTEXITCODE
```

Expected: the corpus is built once (`wrote …\stt-eval-corpus\manifest.json`), `validate` prints `{"clips": {"en": 24, "ru": 24, "non_speech": 12}, ...}`, both runs finish, and the last line is `STT gate PASSED (memory: unmeasured); report: …` (exit 0) or `STT gate FAILED: <reasons> …` (exit 1). Afterwards `docker ps` shows `cortex-stt` running again. This run is also the first GPU smoke test of the CT2 image; a crash (exit 2 / docker error) is a smoke-test failure to record.

- [ ] **Step 2a (gate passed): promote and deploy**

```powershell
.\scripts\Promote-SttBackend.ps1 -EvaluationDir (Get-ChildItem "$env:LOCALAPPDATA\Cortex\stt-eval" | Sort-Object Name | Select-Object -Last 1).FullName
git add docker-compose.yml
git commit -m "feat(stt): promote the CTranslate2 backend (gate passed, latency-only evidence on Docker Desktop)" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
.\scripts\Self-Update.ps1 -Schedule -SkipPull
```

Expected: the promotion prints `stt image : …ba40fe36… -> ghcr.io/yury-opolev/whisper-stt@sha256:<new>` and the rollback reference; Self-Update says the deploy is scheduled ("restarting into v<version> in ~45s"). After the restart: `curl -s http://127.0.0.1:5300/info` → `"backend":"ctranslate2"`.

Then, in the whisper-stt repo, replace the README status paragraph ("**Status: implemented, not validated. …**") with a dated note that the CT2 image passed the GPU smoke test and the latency gate on Docker Desktop with the memory waiver and a synthetic corpus, and update `test_ct2_candidate_image_is_documented_as_unverified_until_a_gpu_smoke_test` to assert that note (e.g. `"smoke test passed" in readme`); PR, merge, bump the parent pointer as in Task 7 Step 7.

- [ ] **Step 2b (gate failed): record the documented failure**

Append to `docs/stt-backend-evaluation.md`:

```markdown
## Results

- 2026-12-<dd>, candidate `0.1.N-ct2`, synthetic corpus, Docker Desktop (memory unmeasured):
  FAILED — <reasons from report.json gate.reasons>. Next candidate per spec §4.5: Parakeet TDT v3.
```

Commit it (`docs(stt): record CTranslate2 gate result`). The compose pin stays on Transformers.

---

### Task 10 (operational): measure

- [ ] **Step 1: Keep the agent log**

Before any deploy (Self-Update recreates `cortex-agent` and its log is lost), and after a few days of voice use:

```powershell
docker logs -t cortex-agent *> "$env:LOCALAPPDATA\Cortex\logs\agent-$(Get-Date -Format yyyyMMdd).log"
```

- [ ] **Step 2: Report before/after**

```powershell
python scripts\voice-turn-report.py --from 2026-12-08 --to 2026-12-20
python scripts\voice-turn-report.py --from <deploy day> --to <today> --agent-log "$env:LOCALAPPDATA\Cortex\logs\agent-<yyyymmdd>.log"
```

P1 gate (spec §8): `toolTurnEndOfSpeechToFirstAudioMs.median` ≤ 2500 and the STT gate passed (or the documented failure from Task 9 Step 2b). `agentMatchedTurns` must be > 0, otherwise the tool-turn split is missing; re-run with the saved agent log.

---

## Self-review

- Spec coverage: §4.3 bullet 1 → Task 1 (+ Task 3 makes the lead-in audible immediately); §4.5 → Tasks 5–9 (corpus, gate run, switch, documented failure path); §4.6 → Tasks 2–3 (STT + TTS; `cortex-dialog` start is P0/P2 scope); §7 analysis script → Task 4; §8 P1 gate → Task 10. The §4.3 harness cue (fallback) is part of the Pipecat agent adapter (§4.1) and stays in P0/P2.
- Decisions: model-led rule + migration for the previous default (1); flush without `MarkEndOfResponse` and pre-tool text confirmed streaming (3); waiver flag, corpus generator, evaluation script, config-driven promotion with rollback (5–8); warm-up class with injected clients and `TimeProvider`, ≤ 1 per 10 min per tenant, fire-and-forget (2–3); report with pytest (4).
- All code blocks were compiled and run while planning (C#: Discord 380 tests, Contracts and Agent.Host system-prompt tests; Python: whisper-stt 297 tests, report 9, promotion 4) in a scratch copy; quality checkers report 0 errors.
