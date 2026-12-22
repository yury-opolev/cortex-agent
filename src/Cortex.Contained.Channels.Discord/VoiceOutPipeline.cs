using System.Threading.Channels;
using Cortex.Contained.Speech;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// One voice-out session. Owns the sentence/audio queues, the producer/playback
/// background tasks, and the lifetime cancellation source. Created in
/// <see cref="DiscordVoiceHandler.JoinVoiceChannelAsync"/> after the audio sink
/// is ready; disposed in <see cref="DiscordVoiceHandler.LeaveVoiceChannelAsync"/>.
/// </summary>
/// <remarks>
/// Disposal cancels in-flight work and discards queued sentences and audio.
/// "Drop on disconnect" is enforced structurally — a disposed pipeline cannot
/// be reused. Each rejoin creates a new instance.
/// </remarks>
internal sealed partial class VoiceOutPipeline : IAsyncDisposable
{
    private const int OpusFrameSize = 960;
    private const int OpusFrameBytes = OpusFrameSize * 2 * 2; // 48 kHz stereo 16-bit, 20 ms

    private readonly ITextToSpeech tts;
    private readonly IAudioOutSink sink;
    private readonly VoiceOutOptions options;
    private readonly ILogger logger;

    // Bounded to cap memory under a runaway producer or a stalled playback sink.
    // One spoken response is at most a few dozen sentences, so 256 queued sentences
    // is far more headroom than any real response needs while still bounding growth.
    private const int SentenceQueueCapacity = 256;

    // Synthesized PCM is large (a sentence can be hundreds of KB), so the audio queue
    // is bounded more tightly. 64 chunks (~64 sentences of audio) keeps the producer
    // at most a bounded distance ahead of playback before WriteAsync applies
    // backpressure, preventing unbounded PCM accumulation if the sink stalls.
    private const int AudioQueueCapacity = 64;

    // SingleWriter is intentionally omitted: TryEnqueue may be called from any thread.
    // FullMode.Wait makes WriteAsync block (async) on a full queue; the sync TryWrite
    // callers (sentence queue) instead see TryWrite return false and drop gracefully,
    // which the enqueue paths already handle by logging an interrupted enqueue.
    private readonly Channel<SentenceMsg> sentenceQueue = Channel.CreateBounded<SentenceMsg>(
        new BoundedChannelOptions(SentenceQueueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
    private readonly Channel<AudioItem> audioQueue = Channel.CreateBounded<AudioItem>(
        new BoundedChannelOptions(AudioQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });

    private readonly CancellationTokenSource lifetimeCts = new();
    private readonly Task producerTask;
    private readonly Task playbackTask;

    private int disposed; // 0 = no, 1 = yes

    private readonly VoiceOutTroubleNotice troubleNotice;

    // Keeps a message's sentences and its drain point together in the queue.
    private readonly Lock enqueueLock = new();

    /// <summary>Test seam: splits a message into the queued sentences.</summary>
    internal Func<string, int, IReadOnlyList<string>> Chunk { get; init; } = SentenceChunker.Split;

    private readonly VoiceOutDrain drain = new();

    /// <summary>Completes when everything enqueued so far has been played.</summary>
    public Task Drained => this.drain.Latest;

    /// <summary>
    /// Provider for the default TTS language hint used when an enqueued
    /// sentence does not carry an explicit per-message hint. Resolved lazily
    /// inside the producer loop so the channel's sticky current language is
    /// read at synthesis time, not at enqueue time. <see langword="null"/>
    /// when language routing is not configured — synthesis then receives no
    /// hint and falls back to the TTS engine's default voice.
    /// </summary>
    private readonly Func<string?>? defaultLanguageHintProvider;

    public VoiceOutPipeline(
        ITextToSpeech tts,
        IAudioOutSink sink,
        VoiceOutOptions options,
        ILogger logger,
        Func<string?>? defaultLanguageHintProvider = null,
        VoiceGender noticeGender = VoiceGender.Female)
    {
        this.defaultLanguageHintProvider = defaultLanguageHintProvider;
        this.troubleNotice = new VoiceOutTroubleNotice(noticeGender);
        this.tts = tts;
        this.sink = sink;
        this.options = options;
        this.logger = logger;

        this.producerTask = Task.Run(() => this.ProducerLoopAsync(this.lifetimeCts.Token));
        this.playbackTask = Task.Run(() => this.PlaybackLoopAsync(this.lifetimeCts.Token));

        this.LogPipelineStarted();
    }

    /// <summary>
    /// Enqueue a text message. The message is sentence-chunked first; each sentence
    /// becomes one queue item. Returns false if the pipeline is disposing.
    /// </summary>
    /// <param name="text">The text to synthesize.</param>
    /// <param name="languageHint">Optional ISO 639-1 language code forwarded to
    /// the TTS engine for every sentence in this message (e.g. <c>"en"</c> for
    /// wizard prompts). When <see langword="null"/>, synthesis falls back to
    /// the pipeline's <c>defaultLanguageHintProvider</c> (typically the
    /// channel's sticky current language).</param>
    public bool TryEnqueue(string text, string? languageHint = null)
    {
        if (Volatile.Read(ref this.disposed) != 0)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var sentences = this.Chunk(text, this.options.MaxChunkChars);
        var queuedCount = 0;

        // The drain point goes in only once the message's sentences are queued: a concurrent enqueue must not split them.
        lock (this.enqueueLock)
        {
            while (queuedCount < sentences.Count
                && this.sentenceQueue.Writer.TryWrite(new SentenceMsg(sentences[queuedCount], languageHint)))
            {
                queuedCount++;
            }

            this.drain.Mark(this.sentenceQueue.Writer);
        }

        if (queuedCount < sentences.Count)
        {
            this.LogEnqueueInterrupted(queuedCount, sentences.Count);
            return queuedCount > 0;
        }

        this.LogEnqueued(text.Length, sentences.Count);
        return true;
    }

    private async Task ProducerLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var msg in this.sentenceQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                var goOn = msg.IsMarker
                    ? await this.ForwardDrainAsync(msg, ct).ConfigureAwait(false)
                    : await this.SynthesizeSentenceAsync(msg, ct).ConfigureAwait(false);
                if (!goOn)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on disposal.
        }
        finally
        {
            this.audioQueue.Writer.TryComplete();
            this.LogProducerExited();
        }
    }

    // Drain points are forwarded in-band (no synthesis) so playback releases them strictly after the
    // last sentence before them. False when the queue closed.
    private async Task<bool> ForwardDrainAsync(SentenceMsg msg, CancellationToken ct)
    {
        // A new response begins after a drain point — let it warn again if its synthesis also fails entirely.
        this.troubleNotice.Reset();

        var marker = new AudioItem(string.Empty, [], 0) { Drain = msg.Drain };
        return await VoiceOutMarker.QueuedAsync(this.audioQueue.Writer.WriteAsync(marker, ct)).ConfigureAwait(false);
    }

    /// <summary>Synthesizes one sentence onto the audio queue; false when the producer should exit.</summary>
    private async Task<bool> SynthesizeSentenceAsync(SentenceMsg msg, CancellationToken ct)
    {
        var sentence = msg.Sentence!;
        var hint = msg.LanguageHint ?? this.defaultLanguageHintProvider?.Invoke();

        try
        {
            var synthStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var pcm = await this.tts.SynthesizeAsync(sentence, languageHint: hint, cancellationToken: ct).ConfigureAwait(false);
            var synthMs = (int)System.Diagnostics.Stopwatch.GetElapsedTime(synthStart).TotalMilliseconds;

            // Nothing to play: validated unpronounceable text (sidecar 204: not a failure, so no notice).
            if (TtsAudio.IsNoSpeech(pcm))
            {
                return true;
            }

            if (pcm.Length == 0)
            {
                return await this.PlayTroubleNoticeAsync(sentence, ct).ConfigureAwait(false);
            }

            var needsResample = this.options.SourceSampleRate != 48000;
            var pcm48kStereo = VoiceOutPcm.ToStereo48k(pcm, needsResample, this.options.SourceSampleRate, this.options.OutputGain);
            var totalFrames = (pcm48kStereo.Length + OpusFrameBytes - 1) / OpusFrameBytes;
            try
            {
                await this.audioQueue.Writer.WriteAsync(
                    new AudioItem(sentence, pcm48kStereo, totalFrames), ct).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                return false;
            }

            // audioMs is the playable duration (20 ms per Opus frame). When
            // synthMs approaches or exceeds audioMs the producer cannot stay
            // ahead of playback → audible inter-sentence gaps. Logged at
            // Information so the synth-vs-playback margin is visible without
            // enabling Debug.
            this.LogSentenceSynthesized(sentence.Length, pcm48kStereo.Length, synthMs, totalFrames * 20);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            this.LogProducerError(ex.Message);
        }

        return true;
    }

    // Total synthesis failure (CompositeTtsEngine already retried the default-language voice):
    // last-resort notice, never dead air.
    private async Task<bool> PlayTroubleNoticeAsync(string sentence, CancellationToken ct)
    {
        if (this.troubleNotice.Take(sentence, this.options.OutputGain) is not { } notice)
        {
            return true;
        }

        if (!await VoiceOutMarker.QueuedAsync(this.audioQueue.Writer.WriteAsync(notice, ct)).ConfigureAwait(false))
        {
            return false;
        }

        this.LogNoticePlayed();
        return true;
    }

    /// <summary>Drain points; false when <paramref name="item"/> is audio to play.</summary>
    private static bool HandleWithoutPlaying(AudioItem item)
    {
        // Everything queued before a drain point has been played.
        if (item.Drain is not { } drained)
        {
            return false;
        }

        drained.TrySetResult();
        return true;
    }

    private async Task PlaybackLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var item in this.audioQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                if (HandleWithoutPlaying(item))
                {
                    continue;
                }

                var chunk = item.Pcm;
                if (!this.sink.IsAvailable)
                {
                    this.LogPlaybackSinkUnavailable(chunk.Length);
                    continue;
                }

                var disposing = false;   // ct/disposal → exit the loop
                var offset = 0;
                while (offset + OpusFrameBytes <= chunk.Length)
                {
                    if (ct.IsCancellationRequested)
                    {
                        disposing = true;
                        break;
                    }

                    if (!this.sink.IsAvailable)
                    {
                        break;
                    }

                    try
                    {
                        await this.sink.WriteFrameAsync(
                            new ReadOnlyMemory<byte>(chunk, offset, OpusFrameBytes), ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        disposing = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        this.LogPlaybackError(ex.Message);
                        break;
                    }

                    offset += OpusFrameBytes;
                }
                if (disposing) { break; }

                // Pad and write the last partial frame if any.
                if (offset < chunk.Length && this.sink.IsAvailable)
                {
                    var paddedFrame = new byte[OpusFrameBytes];
                    Buffer.BlockCopy(chunk, offset, paddedFrame, 0, chunk.Length - offset);
                    try
                    {
                        await this.sink.WriteFrameAsync(paddedFrame, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        disposing = true;
                    }
                    catch (Exception ex)
                    {
                        this.LogPlaybackError(ex.Message);
                    }
                }
                if (disposing) { break; }

                if (this.sink.IsAvailable)
                {
                    try
                    {
                        await this.sink.FlushAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        disposing = true;
                    }
                    catch (Exception ex)
                    {
                        this.LogPlaybackError(ex.Message);
                    }
                }
                if (disposing) { break; }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on disposal.
        }
        finally
        {
            this.LogPlaybackExited();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }

        var droppedSentences = 0;
        while (this.sentenceQueue.Reader.TryRead(out _))
        {
            droppedSentences++;
        }

        var droppedChunks = 0;
        while (this.audioQueue.Reader.TryRead(out _))
        {
            droppedChunks++;
        }

        this.lifetimeCts.Cancel();
        this.sentenceQueue.Writer.TryComplete();
        this.audioQueue.Writer.TryComplete();

        try
        {
            await this.producerTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            this.LogProducerError(ex.Message);
        }

        try
        {
            await this.playbackTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            this.LogPlaybackError(ex.Message);
        }

        // Dispose the sink AFTER both loops have stopped, so no in-flight write hits a disposed stream.
        try
        {
            await this.sink.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            this.LogPlaybackError(ex.Message);
        }

        this.lifetimeCts.Dispose();
        this.LogPipelineDisposed(droppedSentences, droppedChunks);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-out: pipeline started")]
    private partial void LogPipelineStarted();

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-out: pipeline disposed (dropped {DroppedSentences} sentences, {DroppedChunks} audio chunks)")]
    private partial void LogPipelineDisposed(int droppedSentences, int droppedChunks);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-out: enqueued {TextLength} chars as {SentenceCount} sentences")]
    private partial void LogEnqueued(int textLength, int sentenceCount);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-out: enqueue interrupted ({QueuedCount}/{TotalCount} sentences queued before channel closure)")]
    private partial void LogEnqueueInterrupted(int queuedCount, int totalCount);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-out: sentence synthesized {SentenceChars} chars -> {PcmBytes} PCM bytes in {SynthMs} ms (audio {AudioMs} ms)")]
    private partial void LogSentenceSynthesized(int sentenceChars, int pcmBytes, int synthMs, int audioMs);

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-out: producer loop exited")]
    private partial void LogProducerExited();

    [LoggerMessage(Level = LogLevel.Error, Message = "voice-out: producer error: {ErrorMessage}")]
    private partial void LogProducerError(string errorMessage);

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-out: all synthesis failed for a sentence; played pre-baked trouble notice")]
    private partial void LogNoticePlayed();

    [LoggerMessage(Level = LogLevel.Information, Message = "voice-out: playback loop exited")]
    private partial void LogPlaybackExited();

    [LoggerMessage(Level = LogLevel.Warning, Message = "voice-out: sink unavailable, dropped {ChunkBytes} byte chunk")]
    private partial void LogPlaybackSinkUnavailable(int chunkBytes);

    [LoggerMessage(Level = LogLevel.Error, Message = "voice-out: playback error: {ErrorMessage}")]
    private partial void LogPlaybackError(string errorMessage);
}
