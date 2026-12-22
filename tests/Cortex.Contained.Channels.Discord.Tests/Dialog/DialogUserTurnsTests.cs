using Cortex.Contained.Channels.Discord.Dialog;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;
using Cortex.Contained.Contracts.Recording;
using Cortex.Contained.Speech.SpeakerId;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class DialogUserTurnsTests
{
    private readonly List<InboundMessage> dispatched = [];
    private readonly List<int> captured = [];
    private readonly List<string> observed = [];
    private readonly RecordingVerifier verifier = new();
    private readonly FakeRecorder recorder = new();
    private readonly TurnAudioBuffer audio = new();
    private bool wizardActive;

    private static UserTurnMessage Turn => new() { TurnId = "t1", Text = "Log a set.", SpeechStartMs = 1000, SpeechEndMs = 2000, SttMs = 300 };

    private DialogUserTurns Create(ISpeakerVerifier? verifier = null)
    {
        var config = new VoiceHandlerConfig
        {
            TenantId = "default",
            GuildId = 1,
            VoiceChannelId = 2,
            LinkedUserId = 42,
            SpeakerVerifier = verifier ?? this.verifier,
            Recorder = this.recorder,
        };
        var agent = new VoiceAgentCallbacks(
            message => { this.dispatched.Add(message); return Task.CompletedTask; }, _ => Task.CompletedTask, _ => Task.CompletedTask);
        var hooks = new VoiceEngineHooks(
            samples => { this.captured.Add(samples.Length); return Task.FromResult(this.wizardActive); },
            (_, _) => true,
            () => "en",
            this.observed.Add);
        var context = new VoiceEngineContext(config, new ListLogger(), new FakeTimeProvider(), agent, _ => "Owner", hooks);
        this.audio.Append(new byte[3000 * TurnAudioBuffer.BytesPerMs]);
        return new DialogUserTurns(context, this.audio);
    }

    [Fact]
    public async Task AVerifiedTurn_IsRecordedAndDispatched_WithItsAudioVerified()
    {
        var outcome = await this.Create().HandleAsync(Turn);

        Assert.Equal(UserTurnOutcome.Dispatched, outcome);
        Assert.Equal("Log a set.", Assert.Single(this.dispatched).Content.Text);
        Assert.Equal(1600 * 16, this.verifier.Samples);
        Assert.Equal(("discord:2", 1600 * TurnAudioBuffer.BytesPerMs, "t1", "Log a set."), this.recorder.Committed);
        Assert.Equal(["Log a set."], this.observed);
    }

    [Fact]
    public async Task ACandidate_IsVerifiedAndSentHeld_WithoutTheWizardRecorderOrLanguage()
    {
        var turns = this.Create();

        var offer = await turns.OfferAsync(Turn, turns.Cut(Turn));

        Assert.True(offer.Gate.PassesTranscript);
        var held = Assert.Single(this.dispatched);
        Assert.Same(held, offer.Held);
        Assert.Equal(new HeldTurnRequest { TurnId = "t1", Action = HeldTurnAction.Hold }, HeldTurnRequest.FromProperties(held.Properties));
        Assert.Equal("true", held.Properties!["voice"]);
        Assert.Empty(this.captured);
        Assert.Null(this.recorder.Committed);
        Assert.Empty(this.observed);
    }

    [Fact]
    public async Task ACandidateFromAnotherSpeaker_IsNotSent()
    {
        this.verifier.Result = new VerificationResult.Reject(0.1f);
        var turns = this.Create();

        var offer = await turns.OfferAsync(Turn, turns.Cut(Turn));

        Assert.False(offer.Gate.PassesTranscript);
        Assert.Null(offer.Held);
        Assert.Empty(this.dispatched);
    }

    [Fact]
    public async Task AReleasedTurn_ReusesItsSpeakerCheck_AndCarriesTheRelease()
    {
        var turns = this.Create();
        var offer = await turns.OfferAsync(Turn, turns.Cut(Turn));
        this.dispatched.Clear();
        var checks = this.verifier.Calls;

        var outcome = await turns.HandleAsync(Turn, turns.Cut(Turn), new TurnDispatch(() => { }, HeldTurnAction.Release, offer.Gate));

        Assert.Equal(UserTurnOutcome.Dispatched, outcome);
        Assert.Equal(checks, this.verifier.Calls);
        Assert.Equal(HeldTurnAction.Release, HeldTurnRequest.FromProperties(Assert.Single(this.dispatched).Properties)!.Action);
        Assert.Equal(["Log a set."], this.observed);
    }

    [Fact]
    public async Task ARejectedSpeaker_IsNotDispatched()
    {
        this.verifier.Result = new VerificationResult.Reject(0.1f);

        Assert.Equal(UserTurnOutcome.Rejected, await this.Create().HandleAsync(Turn));
        Assert.Empty(this.dispatched);
    }

    [Fact]
    public async Task ABrokenVerifier_FailsOpen()
    {
        Assert.Equal(UserTurnOutcome.Dispatched, await this.Create(new ThrowingVerifier()).HandleAsync(Turn));
    }

    [Fact]
    public async Task WhileTheEnrollmentWizardRuns_TheTurnFeedsItAndNothingElse()
    {
        this.wizardActive = true;

        Assert.Equal(UserTurnOutcome.Enrollment, await this.Create().HandleAsync(Turn));
        Assert.Equal([1600 * 16], this.captured);
        Assert.Empty(this.dispatched);
        Assert.Null(this.recorder.Committed);
        Assert.Equal(0, this.verifier.Samples);
    }

    private sealed class RecordingVerifier : ISpeakerVerifier
    {
        public VerificationResult Result { get; set; } = new VerificationResult.Accept(0.9f);

        public int Samples { get; private set; }

        public int Calls { get; private set; }

        public ValueTask<VerificationResult> VerifyAsync(ReadOnlyMemory<short> pcm16Mono16k, string tenantId, CancellationToken cancellationToken)
        {
            this.Calls++;
            this.Samples = pcm16Mono16k.Length;
            return ValueTask.FromResult(this.Result);
        }
    }

    private sealed class ThrowingVerifier : ISpeakerVerifier
    {
        public ValueTask<VerificationResult> VerifyAsync(ReadOnlyMemory<short> pcm16Mono16k, string tenantId, CancellationToken cancellationToken)
            => throw new InvalidOperationException("embedder down");
    }

    private sealed class FakeRecorder : IRecordingController
    {
        public (string ChannelKey, int Bytes, string UtteranceId, string Text)? Committed { get; private set; }

        public IReadOnlyCollection<ActiveSession> AllActive => [];

        public Task<StartResult> StartAsync(string channelKey, string? label, CancellationToken ct, string? channelDisplay = null, string? tenantId = null)
            => throw new NotSupportedException();

        public Task<StopResult> StopAsync(string channelKey, StopReason reason, CancellationToken ct) => throw new NotSupportedException();

        public ActiveSession? GetActive(string channelKey) => null;

        public void RecordCommittedUtterance(string channelKey, ReadOnlySpan<byte> pcm16k, string utteranceId, string text, string reason)
            => this.Committed = (channelKey, pcm16k.Length, utteranceId, text);
    }
}
