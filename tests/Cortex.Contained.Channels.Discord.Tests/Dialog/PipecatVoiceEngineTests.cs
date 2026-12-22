using Cortex.Contained.Channels.Discord.Dialog;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;
using Cortex.Contained.Speech.SpeakerId;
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
    private readonly List<(string Text, string? Language)> spokenLocally = [];
    private readonly FakeRecovery recovery = new();
    private Exception? connectError;
    private int failingConnections;
    private Exception? factoryError;
    private Exception? disposeError;
    private int factoryCalls;
    private string sidecarKey = FakeDialogSocket.TestKey;
    private bool autoAuth = true;
    private volatile bool enrolling;
    private int ownerHeard;
    private string? language;
    private Dictionary<string, string>? voices;
    private readonly RecordingFaults faults = new();
    private readonly FixedVerifier verifier;
    private VerificationResult verification = new VerificationResult.Accept(0.9f);
    private PipecatVoiceEngine engine = null!;
    private Task localSpeech = Task.CompletedTask;

    public PipecatVoiceEngineTests()
    {
        this.verifier = new FixedVerifier(() => this.verification);
    }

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
            DialogRecovery = this.recovery,
            DialogKey = () => FakeDialogSocket.TestKey,
            SpeakerVerifier = this.verifier,
            SpeechFaults = this.faults,
        };
        var agent = new VoiceAgentCallbacks(
            message => { lock (this.dispatched) { this.dispatched.Add(message); } return Task.CompletedTask; },
            conversationId => { lock (this.aborted) { this.aborted.Add(conversationId); } return Task.CompletedTask; },
            notification => { lock (this.interrupted) { this.interrupted.Add(notification); } return Task.CompletedTask; });
        var hooks = VoiceEngineHooks.None with
        {
            SpeakLocally = (text, language) => { lock (this.spokenLocally) { this.spokenLocally.Add((text, language)); } return true; },
            CaptureEnrollment = _ => Task.FromResult(this.enrolling),
            IsEnrolling = () => this.enrolling,
            OwnerHeard = () => Interlocked.Increment(ref this.ownerHeard),
            Language = () => this.language,
            Voices = () => this.voices,
            LocalSpeechDrained = () => this.localSpeech,
        };
        var context = new VoiceEngineContext(config, this.logger, this.time, agent, _ => "Owner", hooks);
        this.engine = new PipecatVoiceEngine(context, this.NextSocket);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await this.engine.StopSessionAsync();

    private FakeDialogSocket Socket => this.sockets[^1];

    private FakeDialogSocket NextSocket()
    {
        if (Interlocked.Increment(ref this.factoryCalls) == 1 && this.factoryError is { } error)
        {
            throw error;
        }

        var socket = new FakeDialogSocket
        {
            ConnectError = this.sockets.Count < this.failingConnections ? this.connectError : null,
            DisposeError = this.sockets.Count == 0 ? this.disposeError : null,
            Key = this.sidecarKey,
            AutoAuth = this.autoAuth,
        };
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
    public async Task Speak_WhileTheHandlerIsStillSpeaking_IsSentOnceItHasDrained_InOrder()
    {
        var local = new TaskCompletionSource();
        this.localSpeech = local.Task;
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");

        Assert.True(this.engine.TrySpeak("Your timer is done.", "en"));
        Assert.True(this.engine.TrySpeak("And the kettle.", "en"));
        await Task.Delay(100);
        Assert.DoesNotContain(this.Socket.SentMessages, message => message is SpeakMessage);

        local.SetResult();
        await Eventually.TrueAsync(() => this.Socket.SentMessages.Count == 3, "speak");
        Assert.Equal(
            ["Your timer is done.", "And the kettle."],
            this.Socket.SentMessages.OfType<SpeakMessage>().Select(speak => speak.Text));
    }

    [Fact]
    public async Task SidecarAudio_WhileTheHandlerIsStillSpeaking_IsHeld()
    {
        var sink = new RecordingAudioSink();
        await this.engine.StartSessionAsync(sink, CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");
        var local = new TaskCompletionSource();
        this.localSpeech = local.Task;

        this.Socket.ReceiveAudio(new byte[DialogAudioPlayer.MonoFrameBytes]);
        await Task.Delay(100);
        Assert.Empty(sink.Frames);

        local.SetResult();
        await Eventually.TrueAsync(() => sink.Frames.Count == 1, "played after the local speech");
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
    public async Task StartSession_SendsTheConfiguredVoicesAndTheChannelLanguage()
    {
        this.language = "ru";
        this.voices = new() { ["en"] = "kokoro:am_adam", ["ru"] = "silero-v5-russian:aidar" };

        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");

        var start = Assert.IsType<SessionStartMessage>(this.Socket.SentMessages[0]);
        Assert.Equal("ru", start.Language);
        Assert.Equal(this.voices, start.Voices);
    }

    [Fact]
    public async Task SidecarSpeechOutcomes_FeedTheWatchdog()
    {
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");

        this.Socket.Receive(new SpeechFaultMessage("stt", "timeout"));
        this.Socket.Receive(new SpeechFaultMessage("tts", "http_error"));
        this.Socket.Receive(new SpeechFaultMessage("tts", "rejected"));
        this.Socket.Receive(new SpeechFaultMessage("stt", "connection"));
        this.Socket.Receive(new SpeechOkMessage("tts"));
        await Eventually.TrueAsync(() => this.faults.Events.Count == 4, "outcomes");

        Assert.Equal(["Stt fault Timeout", "Tts fault Server", "Stt fault Transport", "Tts ok"], this.faults.Events);
        Assert.Empty(this.spokenLocally);
    }

    [Fact]
    public async Task AReplyThatWasNotSynthesized_PlaysTheLocalNoticeOnce_AndIsRecordedAsNotHeard()
    {
        await this.StartWithTurnAsync();

        this.Socket.Receive(new SpeechFaultMessage("tts", "connection", "t1", Lost: true));
        this.Socket.Receive(new SpeechFaultMessage("tts", "connection", "t1", Lost: true));
        this.Socket.Receive(new TurnFinishedMessage("t1", SpeechLost: true));
        await Eventually.TrueAsync(() => this.interrupted.Count == 1, "not heard");

        Assert.Equal((PipecatVoiceEngine.SpeakingNoticeEnglish, "en"), Assert.Single(this.spokenLocally));
        Assert.Equal("[nothing was heard: speech synthesis failed]", this.interrupted[0].PlayedText);
        Assert.Empty(this.aborted);
    }

    [Fact]
    public async Task APartlySynthesizedReply_KeepsOnlyWhatWasPlayed()
    {
        await this.StartWithTurnAsync();

        this.Socket.Receive(new TurnFinishedMessage("t1", SpeechLost: true, PlayedText: "Logged."));
        await Eventually.TrueAsync(() => this.interrupted.Count == 1, "played part");

        Assert.StartsWith("Logged.", this.interrupted[0].PlayedText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InterruptingAReplyThatWasLost_RecordsItAsNotHeard()
    {
        await this.StartWithTurnAsync();
        this.Socket.Receive(new BotStartedSpeakingMessage("t1"));
        this.Socket.Receive(new SpeechFaultMessage("tts", "timeout", "t1", Lost: true));

        this.Socket.Receive(new InterruptedMessage("t1", string.Empty));
        await Eventually.TrueAsync(() => this.interrupted.Count == 1, "not heard");

        Assert.Equal(string.Empty, this.interrupted[0].PlayedText);
    }

    private sealed class RecordingFaults : Cortex.Contained.Speech.ISpeechSidecarFaultListener
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> events = new();

        public IReadOnlyList<string> Events => [.. this.events];

        public void OnSidecarFault(Cortex.Contained.Speech.SpeechSidecar sidecar, string detail, int statusCode)
            => this.events.Enqueue($"{sidecar} status {statusCode}");

        public void OnSidecarFault(Cortex.Contained.Speech.SpeechSidecar sidecar, string detail, Cortex.Contained.Speech.SpeechSidecarFaultKind kind)
            => this.events.Enqueue($"{sidecar} fault {kind}");

        public void OnSidecarSuccess(Cortex.Contained.Speech.SpeechSidecar sidecar) => this.events.Enqueue($"{sidecar} ok");
    }

    [Fact]
    public async Task UnauthenticatedPeer_GetsNoAudio_AndItsUserTurnIsNotDispatched()
    {
        this.autoAuth = false;
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.ConnectedTo is not null, "connect");

        await this.engine.PumpOwnerAudioAsync(new MemoryStream(new byte[3840 * 3]), CancellationToken.None);
        Assert.False(this.engine.TrySpeak("secret reminder", "en"));
        this.Socket.Receive(new UserTurnMessage { TurnId = "t1", Text = "Delete everything." });
        await Eventually.TrueAsync(() => this.Socket.Rejected && this.Socket.Disposed, "rejected");

        Assert.Empty(this.Socket.Sent);
        Assert.Empty(this.dispatched);
        Assert.Equal(0, Volatile.Read(ref this.ownerHeard));
    }

    [Fact]
    public async Task FailedAuthentication_IsAnOutage_WithAWarningThatCarriesNoSecret()
    {
        this.sidecarKey = new string('f', 64);

        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.spokenLocally.Count == 1, "outage notice");

        Assert.Empty(this.sockets[0].Sent);
        var warning = Assert.Single(this.logger.Lines, line => line.Contains("failed authentication", StringComparison.Ordinal));
        Assert.DoesNotContain(FakeDialogSocket.TestKey, warning, StringComparison.OrdinalIgnoreCase);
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
    public async Task UserTurn_TellsTheHandlerTheOwnerWasHeard()
    {
        // The handler ends its DAVE decrypt-failure run on this; without it failures add up until a forced rejoin.
        await this.StartWithTurnAsync();

        Assert.Equal(1, Volatile.Read(ref this.ownerHeard));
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

    /// <summary>Advances the fake clock in small steps until background retries made <paramref name="condition"/> true.</summary>
    private async Task AdvanceUntilAsync(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            this.time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task ClosedConnection_SaysItCannotHear_RestartsTheSidecar_AndReconnects()
    {
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "first session_start");

        this.sockets[0].Close();

        await this.AdvanceUntilAsync(() => this.sockets.Count == 2 && this.sockets[1].SentMessages.Count == 1, "second session_start");
        Assert.Equal([(PipecatVoiceEngine.NoticeEnglish, "en")], this.spokenLocally);
        Assert.Equal(1, this.recovery.Restarts);
    }

    [Fact]
    public async Task AnUnreachableSidecar_IsRetriedWithBackoff_ThenTheSessionGivesUp()
    {
        this.connectError = new InvalidOperationException("refused");
        this.failingConnections = int.MaxValue;
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);

        await this.AdvanceUntilAsync(
            () => this.logger.Lines.Any(l => l.Contains("giving up", StringComparison.Ordinal)), "gave up");

        Assert.Equal(DialogOutage.Delays.Length + 1, this.sockets.Count);
        Assert.Single(this.spokenLocally);
        Assert.Equal(2, this.recovery.Restarts);
    }

    [Fact]
    public async Task TurnFinished_AfterPlaybackStoppedBeforeAgentDone_EndsTheTurn()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Let me check.");
        this.Socket.Receive(new BotStoppedSpeakingMessage("t1", "Let me check.", Interrupted: false));
        this.engine.OnAgentDone();

        this.Socket.Receive(new TurnFinishedMessage("t1"));
        await Eventually.TrueAsync(() => this.logger.Lines.Any(l => l.StartsWith("[voice-turn] turn=t1", StringComparison.Ordinal) && l.Contains("interrupted=false", StringComparison.Ordinal)), "turn logged");

        this.Socket.Receive(new InterruptedMessage("t1", "Let me check."));
        await Task.Delay(50);
        Assert.Empty(this.interrupted);
        Assert.Empty(this.aborted);
    }

    [Fact]
    public async Task Interrupted_DuringThePostToolAnswer_AbortsTheGeneration()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Let me check.");
        this.engine.OnAgentSegmentEnd();
        this.engine.OnAgentText("Found it, ");

        this.Socket.Receive(new InterruptedMessage("t1", "Let me check."));

        await Eventually.TrueAsync(() => this.interrupted.Count == 1, "interruption recorded");
        Assert.Equal(["discord-voice-default"], this.aborted);
    }

    [Fact]
    public async Task Interrupted_DuringAToolRound_DiscardsTheOldReplyAndTheNextTurnFlowsNormally()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Let me check.");
        this.engine.OnAgentSegmentEnd();
        this.Socket.Receive(new InterruptedMessage("t1", "Let me check."));
        await Eventually.TrueAsync(() => this.interrupted.Count == 1, "interruption recorded");
        this.Socket.Receive(new UserTurnMessage { TurnId = "t2", Text = "Never mind.", EosToTurnMs = 300, SttMs = 200 });
        await Task.Delay(100);
        Assert.Single(this.dispatched);

        this.engine.OnAgentText("Found it, ");
        this.engine.OnAgentSegmentEnd();
        this.engine.OnAgentText("all logged.");
        await Task.Delay(50);
        Assert.Single(this.dispatched);
        this.engine.OnAgentDone();
        await Eventually.TrueAsync(() => this.dispatched.Count == 2, "second turn dispatched once the old generation completed");
        Assert.DoesNotContain(this.Socket.SentMessages, m => m is AgentTextMessage { TurnId: "t2" } or AgentDoneMessage { TurnId: "t2" } or AgentToolStartedMessage { TurnId: "t2" });

        this.engine.OnAgentText("Sure.");
        this.engine.OnAgentDone();
        await Eventually.TrueAsync(() => this.Socket.SentMessages.Count(m => m is AgentDoneMessage { TurnId: "t2" }) == 1, "t2 reply relayed");
        Assert.Equal(new AgentTextMessage("t2", "Sure."), this.Socket.SentMessages.OfType<AgentTextMessage>().Single(m => m.TurnId == "t2"));
        Assert.Empty(this.aborted);
    }

    [Fact]
    public async Task Interrupted_DuringAToolRound_WhenTheOldCompletionIsLost_AbortsAtTheLimitAndDispatchesTheNextTurn()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentSegmentEnd();
        this.Socket.Receive(new InterruptedMessage("t1", string.Empty));
        await Eventually.TrueAsync(() => this.logger.Lines.Any(l => l.Contains("interrupted=true", StringComparison.Ordinal)), "interruption logged");
        this.Socket.Receive(new UserTurnMessage { TurnId = "t2", Text = "Never mind.", EosToTurnMs = 300, SttMs = 200 });
        await Task.Delay(50);
        Assert.Single(this.dispatched);

        await this.AdvanceUntilAsync(() => this.dispatched.Count == 2, "second turn dispatched at the limit");

        Assert.Equal(["discord-voice-default"], this.aborted);
        this.engine.OnAgentText("Sure.");
        this.engine.OnAgentDone();
        await Eventually.TrueAsync(() => this.Socket.SentMessages.Contains(new AgentDoneMessage("t2")), "t2 reply relayed");
        Assert.Contains(new AgentTextMessage("t2", "Sure."), this.Socket.SentMessages);
    }

    [Fact]
    public async Task UserTurn_HeldDuringADiscard_GetsItsSpeakerCheckAudioEvenAfterALongHold()
    {
        await this.StartWithTurnAsync();
        using var first = new MemoryStream(new byte[MicrophonePump.DiscordFrameBytes * 50]);
        await this.engine.PumpOwnerAudioAsync(first, CancellationToken.None);
        this.engine.OnAgentSegmentEnd();
        this.Socket.Receive(new InterruptedMessage("t1", string.Empty));
        await Eventually.TrueAsync(() => this.logger.Lines.Any(l => l.Contains("interrupted=true", StringComparison.Ordinal)), "interruption logged");
        this.Socket.Receive(new UserTurnMessage { TurnId = "t2", Text = "Never mind.", SpeechStartMs = 300, SpeechEndMs = 700 });
        await Task.Delay(50);
        using var later = new MemoryStream(new byte[MicrophonePump.DiscordFrameBytes * 1600]);
        await this.engine.PumpOwnerAudioAsync(later, CancellationToken.None);

        this.engine.OnAgentDone();

        await Eventually.TrueAsync(() => this.dispatched.Count == 2, "second turn dispatched");
        Assert.Equal(1000 * 16, this.verifier.LastSamples);
    }

    [Fact]
    public async Task ConnectionFailure_OfAnyKind_ReconnectsAfterTheDelay()
    {
        this.connectError = new InvalidOperationException("boom");
        this.failingConnections = 1;
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);

        await this.AdvanceUntilAsync(() => this.sockets.Count == 2 && this.sockets[1].SentMessages.Count == 1, "second session_start");
        Assert.Contains(this.logger.Lines, l => l.Contains("InvalidOperationException", StringComparison.Ordinal));
        Assert.DoesNotContain(this.logger.Lines, l => l.Contains("boom", StringComparison.Ordinal));
    }
    [Fact]
    public async Task ASocketFactoryThatThrows_IsRetried()
    {
        this.factoryError = new InvalidOperationException("no socket");
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);

        await this.AdvanceUntilAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start after the retry");
    }

    [Fact]
    public async Task ASocketThatFailsToDispose_IsReplaced()
    {
        this.disposeError = new InvalidOperationException("dispose");
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "first session_start");

        this.sockets[0].Close();

        await this.AdvanceUntilAsync(() => this.sockets.Count == 2 && this.sockets[1].SentMessages.Count == 1, "second session_start");
    }

    [Fact]
    public async Task ACueHeardBeforeTheReply_DoesNotMakeAnUnplayedReplyHeard()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentSegmentEnd();
        this.Socket.Receive(new BotStartedSpeakingMessage("t1"));
        await Task.Delay(50);
        this.engine.OnAgentText("Logged.");
        this.engine.OnAgentDone();

        this.Socket.Receive(new InterruptedMessage("t1", string.Empty, Cue: true));

        await Eventually.TrueAsync(() => this.interrupted.Count == 1, "unheard reply reported");
        Assert.Equal(string.Empty, this.interrupted[0].PlayedText);
    }

    [Fact]
    public async Task UserTurn_CarriesTheCorrelationIdTheTurnIsBoundTo()
    {
        await this.StartWithTurnAsync();

        Assert.EndsWith("-t1", this.Correlation(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FollowUpCompletion_WhileTheOwnerTurnWaits_DoesNotEndIt_AndIsSpoken()
    {
        await this.StartWithTurnAsync();

        this.engine.OnAgentText("Your build passed.", "followup-1");
        this.engine.OnAgentDone("followup-1");
        this.engine.OnAgentText("Logged.", this.Correlation());
        this.engine.OnAgentDone(this.Correlation());

        await Eventually.TrueAsync(() => this.Socket.SentMessages.Count == 4, "speak, then the answer");
        var speak = Assert.IsType<SpeakMessage>(this.Socket.SentMessages[1]);
        Assert.Equal("Your build passed.", speak.Text);
        Assert.Equal(
            new DialogMessage[] { new AgentTextMessage("t1", "Logged."), new AgentDoneMessage("t1") },
            this.Socket.SentMessages.Skip(2));
    }

    [Fact]
    public async Task FollowUpText_WithNoOwnerTurnOpen_IsSpoken()
    {
        await this.StartAsync();

        this.engine.OnAgentText("Your build ", "followup-1");
        this.engine.OnAgentText("passed.", "followup-1");
        this.engine.OnAgentDone("followup-1");

        await Eventually.TrueAsync(() => this.Socket.SentMessages.Count == 2, "spoken");
        Assert.Equal("Your build passed.", Assert.IsType<SpeakMessage>(this.Socket.SentMessages[1]).Text);
    }

    [Fact]
    public async Task OutputOfAnInterruptedTurn_IsDropped_NotSpoken()
    {
        await this.StartWithTurnAsync();
        var correlation = this.Correlation();
        this.Socket.Receive(new InterruptedMessage("t1", "Logging."));
        await Eventually.TrueAsync(() => this.aborted.Count == 1, "aborted");

        this.engine.OnAgentText("Late text.", correlation);
        this.engine.OnAgentDone(correlation, aborted: true);

        await Task.Delay(50);
        Assert.DoesNotContain(this.Socket.SentMessages, m => m is SpeakMessage or AgentTextMessage or AgentDoneMessage);
    }

    [Fact]
    public async Task ToolStartedWithoutALeadIn_TellsTheSidecar_AndAnInterruptionDiscardsInsteadOfAborting()
    {
        await this.StartWithTurnAsync();

        this.engine.OnAgentToolStarted(this.Correlation());
        this.engine.OnAgentToolStarted(this.Correlation());
        await Eventually.TrueAsync(() => this.Socket.SentMessages.Count == 2, "tool started");
        this.Socket.Receive(new InterruptedMessage("t1", string.Empty));

        await Eventually.TrueAsync(() => this.logger.Lines.Any(l => l.Contains("interrupted=true", StringComparison.Ordinal)), "turn logged");
        Assert.Equal(new AgentToolStartedMessage("t1"), this.Socket.SentMessages[1]);
        Assert.Equal(2, this.Socket.SentMessages.Count);
        Assert.Empty(this.aborted);
    }

    [Fact]
    public async Task ADispatchedTurnThatNeverCompletes_IsFinishedAfterTheLimit_AndALateAnswerIsSpoken()
    {
        await this.StartWithTurnAsync();
        await Task.Delay(50);

        this.time.Advance(TimeSpan.FromSeconds(121));

        await Eventually.TrueAsync(() => this.Socket.SentMessages.Contains(new AgentDoneMessage("t1")), "turn finished");
        Assert.Contains(this.logger.Lines, l => l.Contains("never completed", StringComparison.Ordinal));
        this.engine.OnAgentText("Sorry, late.", this.Correlation());
        this.engine.OnAgentDone(this.Correlation());
        await Eventually.TrueAsync(() => this.Socket.SentMessages.OfType<SpeakMessage>().Any(), "late answer spoken");
    }

    [Fact]
    public async Task ACompletedTurn_IsNotFinishedAgainByTheLimit()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Done.", this.Correlation());
        this.engine.OnAgentDone(this.Correlation());

        this.time.Advance(TimeSpan.FromSeconds(121));
        await Task.Delay(100);

        Assert.Single(this.Socket.SentMessages.OfType<AgentDoneMessage>());
    }

    private string Correlation(int index = 0) => this.dispatched[index].Properties!["correlationId"];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWaitingTurnTheUserSpokeOver_KeepsItsWords(bool anotherTurnFollows)
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Let me check.", this.Correlation());
        this.engine.OnAgentToolStarted(this.Correlation());
        this.Socket.Receive(new InterruptedMessage("t1", "Let me check."));
        await Eventually.TrueAsync(() => this.interrupted.Count == 1, "interruption recorded");
        this.Socket.Receive(new UserTurnMessage { TurnId = "t2", Text = "And add a set.", EosToTurnMs = 300 });
        this.Socket.Receive(new InterruptedMessage("t2", string.Empty));
        if (anotherTurnFollows)
        {
            this.Socket.Receive(new UserTurnMessage { TurnId = "t3", Text = "Ten reps.", EosToTurnMs = 300 });
        }

        await Task.Delay(100);
        Assert.Single(this.dispatched);

        this.engine.OnAgentDone(this.Correlation());

        await Eventually.TrueAsync(() => this.dispatched.Count == 2, "words dispatched");
        Assert.Equal(anotherTurnFollows ? "And add a set. Ten reps." : "And add a set.", this.dispatched[1].Content.Text);
        await Task.Delay(100);
        Assert.Equal(2, this.dispatched.Count);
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

        this.Socket.Receive(new TurnFinishedMessage("t1"));

        await Eventually.TrueAsync(() => this.logger.Lines.Any(l => l.StartsWith("[voice-turn] turn=t1", StringComparison.Ordinal)), "turn logged");
    }

    [Fact]
    public async Task ARejectedSpeaker_IsNotDispatched_AndTheTurnIsCancelledInTheSidecar()
    {
        this.verification = new VerificationResult.Reject(0.1f);
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");

        this.Socket.Receive(new UserTurnMessage { TurnId = "t1", Text = "Someone else.", EosToTurnMs = 380 });

        await Eventually.TrueAsync(() => this.Socket.SentMessages.Contains(new CancelMessage("t1")), "turn cancelled");
        Assert.Empty(this.dispatched);
        Assert.Contains(this.logger.Lines, l => l.StartsWith("[voice-turn] turn=t1", StringComparison.Ordinal) && l.Contains(" outcome=rejected ", StringComparison.Ordinal));
        this.engine.OnAgentText("Stray.");
        await Task.Delay(50);
        Assert.DoesNotContain(this.Socket.SentMessages, m => m is AgentTextMessage);
    }

    [Fact]
    public async Task ProactiveSpeech_IsSpokenByTheSidecar_OnlyWhileConnected()
    {
        Assert.False(this.engine.TrySpeak("Too early.", "en"));
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");

        Assert.True(this.engine.TrySpeak("Your timer is done.", "en"));

        await Eventually.TrueAsync(() => this.Socket.SentMessages.Count == 2, "speak sent");
        var speak = Assert.IsType<SpeakMessage>(this.Socket.SentMessages[1]);
        Assert.Equal(("Your timer is done.", "en"), (speak.Text, speak.Language));
    }

    [Fact]
    public async Task LosingTheSidecarMidTurn_AbortsTheGeneration()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Logging ");

        this.Socket.Close();

        await Eventually.TrueAsync(() => this.aborted.Count == 1, "generation aborted");
        Assert.Contains(this.logger.Lines, l => l.StartsWith("[voice-turn] turn=t1", StringComparison.Ordinal) && l.Contains("interrupted=true", StringComparison.Ordinal));
        // What was heard is unknown here, so nothing is recorded.
        await Task.Delay(50);
        Assert.Empty(this.interrupted);
    }

    [Fact]
    public async Task ResumedDuringADiscard_AConfirmedTurnStillWaiting_DoesNotAbortTheRunningTool()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Let me check.");
        this.engine.OnAgentSegmentEnd();
        this.Socket.Receive(new InterruptedMessage("t1", "Let me check."));
        await Eventually.TrueAsync(() => this.interrupted.Count == 1, "interruption recorded");
        this.Socket.Receive(Candidate("Never"));
        this.Socket.Receive(new TurnConfirmedMessage("c1", "Never", 300));
        this.Socket.Receive(new TurnResumedMessage("c1"));
        this.Socket.Receive(new UserTurnMessage { TurnId = "t3", Text = "Never mind.", EosToTurnMs = 300, SttMs = 200 });
        await Task.Delay(100);
        Assert.Empty(this.aborted);
        Assert.Single(this.dispatched);

        this.engine.OnAgentDone();

        await Eventually.TrueAsync(() => this.dispatched.Count == 2, "merged turn dispatched after the old completion");
        Assert.Equal("Never mind.", this.dispatched[1].Content.Text);
        Assert.Empty(this.aborted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFinishedReplyNobodyHeard_IsReportedWithEmptyPlayedText(bool resumed)
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Logged.");
        this.engine.OnAgentDone();

        this.Socket.Receive(resumed ? new TurnResumedMessage("t1") : new InterruptedMessage("t1", string.Empty));

        await Eventually.TrueAsync(() => this.interrupted.Count == 1, "unheard reply reported");
        Assert.Equal(string.Empty, this.interrupted[0].PlayedText);
        Assert.Empty(this.aborted);
    }

    [Fact]
    public async Task AReplyThatStartedPlaying_InterruptedBeforeAnySentenceEnded_IsNotReportedAsUnheard()
    {
        await this.StartWithTurnAsync();
        this.engine.OnAgentText("Logged.");
        this.engine.OnAgentDone();
        this.Socket.Receive(new BotStartedSpeakingMessage("t1"));

        this.Socket.Receive(new InterruptedMessage("t1", string.Empty));

        await Eventually.TrueAsync(() => this.logger.Lines.Any(l => l.Contains("interrupted=true", StringComparison.Ordinal)), "turn logged");
        await Task.Delay(50);
        Assert.Empty(this.interrupted);
    }

    [Fact]
    public async Task WhileEnrolling_ACandidateIsNotHeld()
    {
        this.enrolling = true;
        await this.StartAsync();

        this.Socket.Receive(Candidate());
        this.Socket.Receive(new TurnConfirmedMessage("c1", "Log a set.", 900));

        await Eventually.TrueAsync(() => this.Socket.SentMessages.Contains(new CancelMessage("c1")), "turn cancelled");
        Assert.Empty(this.dispatched);
        Assert.Contains(this.logger.Lines, l => l.EndsWith("outcome=enrollment preemptive=deferred confirmMs=900", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AHeldTurnTheWizardTook_IsDiscarded_AndLoggedAsCancelled()
    {
        await this.StartAsync();
        this.Socket.Receive(Candidate());
        await Eventually.TrueAsync(() => this.dispatched.Count == 1, "held");
        this.enrolling = true;

        this.Socket.Receive(new TurnConfirmedMessage("c1", "Log a set.", 900));

        await Eventually.TrueAsync(() => this.Socket.SentMessages.Contains(new CancelMessage("c1")), "turn cancelled");
        Assert.Equal("c1:Discard", Held(this.dispatched[1]));
        Assert.Contains(this.logger.Lines, l => l.EndsWith("outcome=enrollment preemptive=cancelled confirmMs=900", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheOwnersMicrophone_IsKeptForTheTurnsSpeakerCheck()
    {
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");
        using var microphone = new MemoryStream(new byte[MicrophonePump.DiscordFrameBytes * 50]);
        await this.engine.PumpOwnerAudioAsync(microphone, CancellationToken.None);

        this.Socket.Receive(new UserTurnMessage { TurnId = "t1", Text = "Log a set.", SpeechStartMs = 300, SpeechEndMs = 700 });

        await Eventually.TrueAsync(() => this.dispatched.Count == 1, "dispatch");
        Assert.Equal(1000 * 16, this.verifier.LastSamples);
    }

    private static UserTurnMessage Candidate(string text = "Log a set.")
        => new() { TurnId = "c1", Text = text, Preemptive = true, EosToTurnMs = 300, SttMs = 200 };

    private static string? Held(InboundMessage message)
        => HeldTurnRequest.FromProperties(message.Properties) is { } held ? $"{held.TurnId}:{held.Action}" : null;

    private async Task StartAsync()
    {
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.Socket.SentMessages.Count == 1, "session_start");
    }

    [Fact]
    public async Task ACandidate_IsOfferedHeld_AndReleasedWhenConfirmedWithTheSameWords()
    {
        await this.StartAsync();

        this.Socket.Receive(Candidate());
        await Eventually.TrueAsync(() => this.dispatched.Count == 1, "held");
        Assert.Equal("c1:Hold", Held(this.dispatched[0]));
        this.Socket.Receive(new TurnConfirmedMessage("c1", "log a set", 900));
        await Eventually.TrueAsync(() => this.dispatched.Count == 2, "released");

        Assert.Equal("c1:Release", Held(this.dispatched[1]));
        Assert.Equal("log a set", this.dispatched[1].Content.Text);
        this.engine.OnAgentText("Logged.");
        this.engine.OnAgentDone();
        this.Socket.Receive(new TurnFinishedMessage("c1"));
        await Eventually.TrueAsync(() => this.logger.Lines.Any(l => l.StartsWith("[voice-turn] turn=c1", StringComparison.Ordinal)), "turn logged");
        Assert.Contains(new AgentTextMessage("c1", "Logged."), this.Socket.SentMessages);
        Assert.EndsWith("outcome=dispatched preemptive=released confirmMs=900", this.logger.Lines.Single(l => l.StartsWith("[voice-turn]", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACandidateConfirmedWithOtherWords_IsDiscarded_AndTheFinalTextIsAnOrdinaryTurn()
    {
        await this.StartAsync();
        this.Socket.Receive(Candidate());
        await Eventually.TrueAsync(() => this.dispatched.Count == 1, "held");

        this.Socket.Receive(new TurnConfirmedMessage("c1", "Log two sets.", 900));

        await Eventually.TrueAsync(() => this.dispatched.Count == 3, "discarded, then dispatched");
        Assert.Equal("c1:Discard", Held(this.dispatched[1]));
        Assert.Null(Held(this.dispatched[2]));
        Assert.Equal("Log two sets.", this.dispatched[2].Content.Text);
    }

    [Fact]
    public async Task ACandidateTheUserWentOnFrom_IsDiscarded_AndLoggedAsResumed()
    {
        await this.StartAsync();
        this.Socket.Receive(Candidate());
        await Eventually.TrueAsync(() => this.dispatched.Count == 1, "held");

        this.Socket.Receive(new TurnResumedMessage("c1"));

        await Eventually.TrueAsync(() => this.dispatched.Count == 2, "discarded");
        Assert.Equal("c1:Discard", Held(this.dispatched[1]));
        // The line is written after the discard has been sent.
        await Eventually.TrueAsync(() => this.logger.Lines.Any(l => l.StartsWith("[voice-turn] turn=c1", StringComparison.Ordinal) && l.EndsWith("outcome=resumed preemptive=cancelled confirmMs=-1", StringComparison.Ordinal)), "logged");
        Assert.Empty(this.aborted);
    }

    [Fact]
    public async Task ACandidateNotConfirmedInTime_IsDiscarded_AndALateConfirmationDispatchesItNormally()
    {
        await this.StartAsync();
        this.Socket.Receive(Candidate());
        await Eventually.TrueAsync(() => this.dispatched.Count == 1, "held");

        await this.AdvanceUntilAsync(() => this.dispatched.Count == 2, "discarded at the limit");
        Assert.Equal("c1:Discard", Held(this.dispatched[1]));
        this.Socket.Receive(new TurnConfirmedMessage("c1", "Log a set.", 6000));

        await Eventually.TrueAsync(() => this.dispatched.Count == 3, "dispatched");
        Assert.Null(Held(this.dispatched[2]));
    }

    [Fact]
    public async Task ACandidateFromAnotherSpeaker_IsNotHeld_AndItsConfirmationIsRejected()
    {
        this.verification = new VerificationResult.Reject(0.1f);
        await this.StartAsync();

        this.Socket.Receive(Candidate());
        this.Socket.Receive(new TurnConfirmedMessage("c1", "Log a set.", 900));

        await Eventually.TrueAsync(() => this.Socket.SentMessages.Contains(new CancelMessage("c1")), "turn cancelled");
        Assert.Empty(this.dispatched);
        Assert.Contains(this.logger.Lines, l => l.EndsWith("outcome=rejected preemptive=deferred confirmMs=900", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResumedAfterTheTurnWasDispatched_EndsItLikeAnInterruptionWithNothingHeard()
    {
        await this.StartWithTurnAsync();

        this.Socket.Receive(new TurnResumedMessage("t1"));

        await Eventually.TrueAsync(() => this.aborted.Count == 1, "generation aborted");
        Assert.Empty(this.interrupted);
    }

    [Fact]
    public void Factory_BuildsTheEngineOnlyForPipecat()
    {
        var config = new VoiceHandlerConfig { TenantId = "default", GuildId = 1, VoiceChannelId = 2, LinkedUserId = 42 };
        var callbacks = new VoiceAgentCallbacks(_ => Task.CompletedTask, _ => Task.CompletedTask, _ => Task.CompletedTask);

        Assert.IsType<PipecatVoiceEngine>(VoiceEngineFactory.Create(new VoiceEngineContext(config, this.logger, this.time, callbacks, _ => "x")));
        Assert.Null(VoiceEngineFactory.Create(new VoiceEngineContext(
            config with { VoiceEngine = VoiceEngineKind.Legacy }, this.logger, this.time, callbacks, _ => "x")));
    }

    private sealed class FakeRecovery : IDialogRecovery
    {
        private int restarts;

        public int Restarts => Volatile.Read(ref this.restarts);

        public Task<bool> EnsureRunningAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<bool> RestartAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this.restarts);
            return Task.FromResult(true);
        }
    }

    private sealed class FixedVerifier(Func<VerificationResult> result) : ISpeakerVerifier
    {
        public int LastSamples { get; private set; }

        public ValueTask<VerificationResult> VerifyAsync(ReadOnlyMemory<short> pcm16Mono16k, string tenantId, CancellationToken cancellationToken)
        {
            LastSamples = pcm16Mono16k.Length;
            return ValueTask.FromResult(result());
        }
    }
}
