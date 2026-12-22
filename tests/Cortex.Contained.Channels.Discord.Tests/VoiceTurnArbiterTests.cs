using Cortex.Contained.Channels.Discord;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Channels.Discord.Tests;

public class VoiceTurnArbiterTests
{
    private static (VoiceTurnArbiter arb, List<string> calls) Build(
        InterruptClass classify = InterruptClass.Real,
        bool bargeInEnabled = true)
    {
        var calls = new List<string>();
        var cb = new VoiceTurnArbiterCallbacks
        {
            StopPlayback = () =>
            {
                calls.Add("stop");
                return Task.FromResult(new PlaybackProgress(["A."], "bee see", 0.5));
            },
            ReenqueueSentence = s => calls.Add($"reenqueue:{s}"),
            CancelGenerationAndReabsorb = r => { calls.Add($"cancelgen:{r}"); return Task.CompletedTask; },
            CommitInterrupt = p => { calls.Add($"commit:{PlaybackTruncation.BuildPlayedText(p)}"); return Task.CompletedTask; },
            Classify = (_, _, _) => Task.FromResult(classify),
        };
        return (new VoiceTurnArbiter(cb, bargeInEnabled, NullLogger.Instance), calls);
    }

    [Fact]
    public async Task SpeakingOnset_RealInterrupt_StopsThenCommits()
    {
        var (arb, calls) = Build(InterruptClass.Real);
        arb.SetPhase(ConversationPhase.Speaking);

        await arb.OnUserSpeechOnsetAsync("bee see brown", pEou: 0.4f, CancellationToken.None);

        Assert.Equal("stop", calls[0]);
        Assert.StartsWith("commit:", calls[1]);
        Assert.Equal(ConversationPhase.Listening, arb.Phase);
    }

    [Fact]
    public async Task SpeakingOnset_Backchannel_StopsThenResumes()
    {
        var (arb, calls) = Build(InterruptClass.Backchannel);
        arb.SetPhase(ConversationPhase.Speaking);

        await arb.OnUserSpeechOnsetAsync("mhm", pEou: 0.01f, CancellationToken.None);

        Assert.Equal("stop", calls[0]);
        Assert.Equal("reenqueue:bee see", calls[1]);
        Assert.Equal(ConversationPhase.Speaking, arb.Phase);
    }

    [Fact]
    public async Task ThinkingOnset_CancelsGeneration()
    {
        var (arb, calls) = Build();
        arb.SetPhase(ConversationPhase.Thinking);

        await arb.OnUserSpeechOnsetAsync("wait no", pEou: 0.3f, CancellationToken.None);

        Assert.Contains("cancelgen:thinking", calls);
        Assert.Equal(ConversationPhase.Listening, arb.Phase);
    }

    [Fact]
    public async Task SpeakingOnset_BargeInDisabled_NoStop()
    {
        var (arb, calls) = Build(bargeInEnabled: false);
        arb.SetPhase(ConversationPhase.Speaking);

        await arb.OnUserSpeechOnsetAsync("hello", pEou: 0.3f, CancellationToken.None);

        Assert.Empty(calls);
        Assert.Equal(ConversationPhase.Speaking, arb.Phase);
    }

    [Fact]
    public async Task AgentWorkingOnset_LeadInPlayedThenUserSpeaksDuringTool_NoInterruptCommitted()
    {
        var (arb, calls) = Build(InterruptClass.Real);
        arb.SetPhase(ConversationPhase.Speaking);
        arb.OnAgentSegmentPlayed();

        await arb.OnUserSpeechOnsetAsync("actually make it ninety", pEou: 0.4f, CancellationToken.None);

        Assert.Empty(calls);
        Assert.Equal(ConversationPhase.AgentWorking, arb.Phase);
    }

    [Fact]
    public void OnAgentSegmentPlayed_NotSpeaking_KeepsThePhase()
    {
        var (arb, _) = Build();
        arb.SetPhase(ConversationPhase.Thinking);

        arb.OnAgentSegmentPlayed();

        Assert.Equal(ConversationPhase.Thinking, arb.Phase);
    }

    [Fact]
    public void AgentWorking_NextReplyAudio_ReturnsToSpeaking()
    {
        var (arb, _) = Build();
        arb.SetPhase(ConversationPhase.Speaking);
        arb.OnAgentSegmentPlayed();

        arb.OnAgentFirstAudio();

        Assert.Equal(ConversationPhase.Speaking, arb.Phase);
    }

    [Fact]
    public void AgentWorking_EndOfResponse_ReturnsToListening()
    {
        var (arb, _) = Build();
        arb.SetPhase(ConversationPhase.Speaking);
        arb.OnAgentSegmentPlayed();

        arb.OnAgentFinished();

        Assert.Equal(ConversationPhase.Listening, arb.Phase);
    }

    [Fact]
    public async Task AgentWorking_UserCommitsThenSpeaksAgain_DoesNotAbortTheRunningToolTurn()
    {
        var (arb, calls) = Build();
        arb.SetPhase(ConversationPhase.Speaking);
        arb.OnAgentSegmentPlayed();
        arb.OnUserCommit();

        await arb.OnUserSpeechOnsetAsync("and also", pEou: 0.3f, CancellationToken.None);

        Assert.Empty(calls);
        Assert.Equal(ConversationPhase.AgentWorking, arb.Phase);
    }

    [Fact]
    public async Task AgentWorking_DispatchedUtteranceThenOnset_DoesNotAbortTheRunningToolTurn()
    {
        var (arb, calls) = Build();
        arb.SetPhase(ConversationPhase.Speaking);
        arb.OnAgentSegmentPlayed();
        arb.OnUserCommit();
        arb.OnAgentSentToLlm();

        await arb.OnUserSpeechOnsetAsync("and also", pEou: 0.3f, CancellationToken.None);

        Assert.Empty(calls);
        Assert.Equal(ConversationPhase.AgentWorking, arb.Phase);
    }

    [Fact]
    public async Task CommittedOnset_AfterTheAgentTurnFinished_StillCancelsTheGeneration()
    {
        var (arb, calls) = Build();
        arb.SetPhase(ConversationPhase.Speaking);
        arb.OnAgentSegmentPlayed();
        arb.OnAgentFinished();
        arb.OnUserCommit();

        await arb.OnUserSpeechOnsetAsync("wait", pEou: 0.3f, CancellationToken.None);

        Assert.Contains("cancelgen:committed", calls);
        Assert.Equal(ConversationPhase.Listening, arb.Phase);
    }

    [Fact]
    public void UtteranceSettled_NotDispatchedWhileAgentWorking_RestoresAgentWorking()
    {
        var (arb, _) = Build();
        arb.SetPhase(ConversationPhase.Speaking);
        arb.OnAgentSegmentPlayed();
        arb.OnUserCommit();

        arb.OnUtteranceSettled();

        Assert.Equal(ConversationPhase.AgentWorking, arb.Phase);
    }

    [Fact]
    public void UtteranceSettled_NotDispatchedWithNoAgentTurn_RestoresListening()
    {
        var (arb, _) = Build();
        arb.OnUserCommit();

        arb.OnUtteranceSettled();

        Assert.Equal(ConversationPhase.Listening, arb.Phase);
    }

    [Fact]
    public void UtteranceSettled_DispatchedUtterance_KeepsThinking()
    {
        var (arb, _) = Build();
        arb.OnUserCommit();
        arb.OnAgentSentToLlm();

        arb.OnUtteranceSettled();

        Assert.Equal(ConversationPhase.Thinking, arb.Phase);
    }

    [Fact]
    public async Task AbortedToolTurn_NoLongerProtectsTheNextGenerationFromBeingCancelled()
    {
        var (arb, calls) = Build();
        arb.SetPhase(ConversationPhase.Speaking);
        arb.OnAgentSegmentPlayed();

        arb.EndAbortedReply(new MarkerSink(), NewStream());

        Assert.Equal(ConversationPhase.Listening, arb.Phase);
        arb.OnUserCommit();
        arb.OnAgentSentToLlm();
        await arb.OnUserSpeechOnsetAsync("wait", pEou: 0.3f, CancellationToken.None);
        Assert.Contains("cancelgen:thinking", calls);
    }

    [Fact]
    public void AbortedWhileTheLeadInPlays_ClosesTheReplyBehindTheQueuedAudio()
    {
        var (arb, _) = Build();
        arb.SetPhase(ConversationPhase.Speaking);
        var sink = new MarkerSink();

        arb.EndAbortedReply(sink, NewStream());

        Assert.Equal(1, sink.EndsOfResponse);
    }

    private static VoiceReplyStream NewStream()
        => new(NullLogger.Instance, TimeProvider.System, () => { }, () => { }, () => 0);

    private sealed class MarkerSink : IVoiceReplySink
    {
        public int EndsOfResponse { get; private set; }

        public bool TryEnqueue(string text, string? languageHint = null) => true;

        public void MarkSegmentEnd()
        {
        }

        public void MarkEndOfResponse() => this.EndsOfResponse++;
    }

    [Fact]
    public async Task RealBargeIn_AfterAToolLeadIn_ClearsTheInFlightTurnSoAFurtherOnsetCancelsGeneration()
    {
        var (arb, calls) = Build(InterruptClass.Real);
        arb.SetPhase(ConversationPhase.Speaking);
        arb.OnAgentSegmentPlayed();
        arb.OnAgentFirstAudio();
        await arb.OnUserSpeechOnsetAsync("stop", pEou: 0.4f, CancellationToken.None);
        calls.Clear();
        arb.OnUserCommit();
        arb.OnAgentSentToLlm();

        await arb.OnUserSpeechOnsetAsync("and also", pEou: 0.3f, CancellationToken.None);

        Assert.Contains("cancelgen:thinking", calls);
        Assert.Equal(ConversationPhase.Listening, arb.Phase);
    }
}