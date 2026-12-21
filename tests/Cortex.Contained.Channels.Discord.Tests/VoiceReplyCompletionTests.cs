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
