using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Channels.Discord.Tests;

public sealed class VoiceReplyStreamTests
{
    private const string End = "<end>";
    private readonly RecordingReplySink sink = new();
    private int firstAudioSignals;
    private int segmentsPlayed;

    private VoiceReplyStream NewStream() => new(NullLogger.Instance, new FakeTimeProvider(), () => this.firstAudioSignals++, () => this.segmentsPlayed++, () => this.sink.Sequence);

    [Fact]
    public void FlushSegment_PartialPreToolPhrase_SpeaksItWithoutEndingTheResponse()
    {
        var stream = this.NewStream();
        stream.Accept("Logging that set", this.sink);
        Assert.Empty(this.sink.Events);

        stream.FlushSegment(this.sink);

        Assert.Equal(["Logging that set", "<segment-end:1>"], this.sink.Events);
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

        Assert.Equal(["Starting your rest timer", "<segment-end:1>", "Done, ninety seconds on the clock.", End], this.sink.Events);
        Assert.Equal("Starting your rest timer Done, ninety seconds on the clock.", text);
        Assert.Equal(2, this.firstAudioSignals);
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
    public void Accept_AfterSegmentFlush_SignalsFirstAudioAgain()
    {
        var stream = this.NewStream();
        stream.Accept("Logging that set", this.sink);
        stream.FlushSegment(this.sink);

        stream.Accept("Done, logged. ", this.sink);

        Assert.Equal(2, this.firstAudioSignals);
    }

    [Fact]
    public void OnSegmentMarkerPlayed_NothingSpokenSinceTheFlush_ReportsTheSegmentPlayed()
    {
        var stream = this.NewStream();
        stream.Accept("Logging that set", this.sink);
        stream.FlushSegment(this.sink);

        stream.OnSegmentMarkerPlayed(1);

        Assert.Equal(1, this.segmentsPlayed);
    }

    [Fact]
    public void OnSegmentMarkerPlayed_NextRoundAudioAlreadyQueued_StaysSilent()
    {
        var stream = this.NewStream();
        stream.Accept("Logging that set", this.sink);
        stream.FlushSegment(this.sink);
        stream.Accept("Done, logged. ", this.sink);

        stream.OnSegmentMarkerPlayed(1);

        Assert.Equal(0, this.segmentsPlayed);
    }

    [Fact]
    public void OnSegmentMarkerPlayed_AudioEnqueuedOutsideTheStreamAfterTheFlush_StaysSilent()
    {
        var stream = this.NewStream();
        stream.Accept("Logging that set", this.sink);
        stream.FlushSegment(this.sink);

        this.sink.Sequence++; // a proactive message enqueued straight into the pipeline
        stream.OnSegmentMarkerPlayed(1);

        Assert.Equal(0, this.segmentsPlayed);
    }

    [Fact]
    public void OnSegmentMarkerPlayed_ReportsWhileHoldingTheStreamGate()
    {
        VoiceReplyStream? stream = null;
        var acceptWasBlocked = false;
        stream = new VoiceReplyStream(NullLogger.Instance, new FakeTimeProvider(), () => { }, () =>
        {
            var concurrent = Task.Run(() => stream!.Accept("More. ", this.sink));
            acceptWasBlocked = !concurrent.Wait(TimeSpan.FromMilliseconds(200));
        }, () => this.sink.Sequence);
        stream.Accept("Logging that set", this.sink);
        stream.FlushSegment(this.sink);

        stream.OnSegmentMarkerPlayed(1);

        Assert.True(acceptWasBlocked);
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

        public long Sequence { get; set; }

        public bool TryEnqueue(string text, string? languageHint = null)
        {
            this.Sequence++;
            this.Events.Add(text);
            return true;
        }

        public void MarkEndOfResponse() => this.Events.Add(End);

        public void MarkSegmentEnd() => this.Events.Add($"<segment-end:{this.Sequence}>");
    }
}
