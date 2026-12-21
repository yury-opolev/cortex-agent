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
    private Exception? firstConnectError;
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
        var socket = new FakeDialogSocket { ConnectError = this.sockets.Count == 0 ? this.firstConnectError : null };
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
        await Eventually.TrueAsync(() => this.dispatched.Count == 2, "second turn dispatched");

        this.engine.OnAgentText("Found it, ");
        this.engine.OnAgentSegmentEnd();
        this.engine.OnAgentText("all logged.");
        this.engine.OnAgentDone();
        await Task.Delay(50);
        Assert.DoesNotContain(this.Socket.SentMessages, m => m is AgentTextMessage { TurnId: "t2" } or AgentDoneMessage { TurnId: "t2" } or AgentToolStartedMessage { TurnId: "t2" });

        this.engine.OnAgentText("Sure.");
        this.engine.OnAgentDone();
        await Eventually.TrueAsync(() => this.Socket.SentMessages.Count(m => m is AgentDoneMessage { TurnId: "t2" }) == 1, "t2 reply relayed");
        Assert.Equal(new AgentTextMessage("t2", "Sure."), this.Socket.SentMessages.OfType<AgentTextMessage>().Single(m => m.TurnId == "t2"));
        Assert.Empty(this.aborted);
    }

    [Fact]
    public async Task ConnectionFailure_OfAnyKind_ReconnectsAfterTheDelay()
    {
        this.firstConnectError = new InvalidOperationException("boom");
        await this.engine.StartSessionAsync(new RecordingAudioSink(), CancellationToken.None);
        await Eventually.TrueAsync(() => this.sockets.Count == 1 && this.sockets[0].Disposed, "first attempt failed");
        this.time.Advance(PipecatVoiceEngine.ReconnectDelay);

        await Eventually.TrueAsync(() => this.sockets.Count == 2 && this.sockets[1].SentMessages.Count == 1, "second session_start");
        Assert.Contains(this.logger.Lines, l => l.Contains("InvalidOperationException", StringComparison.Ordinal));
        Assert.DoesNotContain(this.logger.Lines, l => l.Contains("boom", StringComparison.Ordinal));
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
    public void Factory_BuildsTheEngineOnlyForPipecat()
    {
        var legacy = new VoiceHandlerConfig { TenantId = "default", GuildId = 1, VoiceChannelId = 2, LinkedUserId = 42 };
        var callbacks = new VoiceAgentCallbacks(_ => Task.CompletedTask, _ => Task.CompletedTask, _ => Task.CompletedTask);

        Assert.Null(VoiceEngineFactory.Create(new VoiceEngineContext(legacy, this.logger, this.time, callbacks, _ => "x")));
        Assert.IsType<PipecatVoiceEngine>(VoiceEngineFactory.Create(new VoiceEngineContext(
            legacy with { VoiceEngine = VoiceEngineKind.Pipecat }, this.logger, this.time, callbacks, _ => "x")));
    }
}
