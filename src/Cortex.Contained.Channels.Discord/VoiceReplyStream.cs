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
    private readonly Action onSegmentPlayed;
    private readonly Func<long> enqueueSequence;
    private bool firstAudioSignalled;
    private long lastEnqueueTimestamp;

    public VoiceReplyStream(ILogger logger, TimeProvider timeProvider, Action onFirstAudio, Action onSegmentPlayed, Func<long> enqueueSequence)
    {
        this.logger = logger;
        this.timeProvider = timeProvider;
        this.onFirstAudio = onFirstAudio;
        this.onSegmentPlayed = onSegmentPlayed;
        this.enqueueSequence = enqueueSequence;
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

            // The reply goes on after the tool: its next sentence is first audio again (Speaking).
            this.firstAudioSignalled = false;
            sink.MarkSegmentEnd();
        }
    }

    /// <summary>
    /// Playback reached a segment-end marker. Reports the segment played only when nothing (reply or proactive)
    /// was enqueued into the pipeline after it (the next round's audio may already be queued behind the marker, and then the agent is still speaking).
    /// </summary>
    public void OnSegmentMarkerPlayed(long token)
    {
        // Under the gate: a concurrent enqueue must not signal Speaking between the check and the report.
        lock (this.gate)
        {
            if (this.enqueueSequence() == token)
            {
                this.onSegmentPlayed();
            }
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
