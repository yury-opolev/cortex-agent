using System.Collections.Concurrent;
using Cortex.Contained.Speech;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Channels.Discord.Tests;

/// <summary>
/// <see cref="VoiceOutPipeline"/> coverage beyond plain playback: the drain point the voice engine waits
/// on, and the last-resort "trouble speaking" notice when synthesis fails.
/// </summary>
public class VoiceOutPipelineNoticeTests
{
    private const int FrameBytes = 960 * 2 * 2;

    private static VoiceOutOptions Options(int sampleRate) => new() { OutputGain = 1.0f, SourceSampleRate = sampleRate };

    private static int NoticeFrames(byte[] mono48k) => ((mono48k.Length * 2) + FrameBytes - 1) / FrameBytes;

    [Fact]
    public async Task Drained_CompletesOnlyAfterTheQueuedSpeechPlayed()
    {
        var tts = new StubTextToSpeech();
        var sink = new GatedRecordingSink(gateAfterFrames: 1);
        await using var p = new VoiceOutPipeline(tts, sink, Options(tts.OutputFormat.SampleRate), NullLogger.Instance);
        Assert.True(p.Drained.IsCompleted);

        p.TryEnqueue("Hello there.");
        await sink.WaitForGateAsync();
        var drained = p.Drained;
        Assert.False(drained.IsCompleted);

        sink.Release();
        await drained.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AllSynthesisFails_PlaysPreBakedNotice()
    {
        var sink = new RecordingAudioSink();
        var tts = new StubTextToSpeech { BytesPerCall = 0 }; // synthesis always returns empty
        await using var p = new VoiceOutPipeline(tts, sink, Options(tts.OutputFormat.SampleRate), NullLogger.Instance);

        p.TryEnqueue("This will fail to synthesize.");
        await WaitForFramesAsync(sink, atLeast: 1);

        Assert.NotEmpty(sink.Frames);
    }

    [Fact]
    public async Task ValidatedNoSpeech_IsNeutralAndPlaysNeitherAudioNorNotice()
    {
        var sink = new RecordingAudioSink();
        var tts = Substitute.For<ITextToSpeech>();
        tts.OutputFormat.Returns(AudioFormat.Silero);
        tts.SynthesizeAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(TtsAudio.NoSpeech);
        await using var p = new VoiceOutPipeline(tts, sink, Options(AudioFormat.Silero.SampleRate), NullLogger.Instance);

        p.TryEnqueue("?!");
        await Task.Delay(400);

        await tts.Received(1).SynthesizeAsync("?!", Arg.Any<string?>(), Arg.Any<CancellationToken>());
        Assert.Empty(sink.Frames);
    }

    private static ITtsProvider FakeProvider(string name, string language, Func<byte[]> audio)
    {
        var provider = Substitute.For<ITtsProvider>();
        provider.Name.Returns(name);
        provider.Voices.Returns([new TtsVoiceInfo("voice", language, VoiceGender.Female)]);
        provider.IsReady.Returns(true);
        provider.OutputFormat.Returns(AudioFormat.Silero);
        provider.SynthesizeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(audio()));
        return provider;
    }

    [Fact]
    public async Task CompositeNoSpeechFromRussianProvider_PlaysNoNoticeAndNeverUsesTheDefaultVoice()
    {
        var russian = FakeProvider("silero-v5-russian", "ru", () => TtsAudio.NoSpeech);
        var english = FakeProvider("kokoro", "en", () => new byte[] { 0, 1 });
        var configs = new Dictionary<string, Cortex.Contained.Speech.Tts.LanguageVoiceConfig>(StringComparer.OrdinalIgnoreCase)
        {
            ["ru"] = new Cortex.Contained.Speech.Tts.LanguageVoiceConfig { MaleVoice = "silero-v5-russian:voice", FemaleVoice = "silero-v5-russian:voice" },
            ["en"] = new Cortex.Contained.Speech.Tts.LanguageVoiceConfig { MaleVoice = "kokoro:voice", FemaleVoice = "kokoro:voice" },
        };
        using var tts = new Cortex.Contained.Speech.Tts.CompositeTtsEngine(
            [russian, english], "en", VoiceGender.Female, configs, NullLogger<Cortex.Contained.Speech.Tts.CompositeTtsEngine>.Instance);
        var sink = new RecordingAudioSink();
        await using var p = new VoiceOutPipeline(tts, sink, Options(AudioFormat.Silero.SampleRate), NullLogger.Instance);

        p.TryEnqueue("Привет, как дела?");
        await Task.Delay(500);

        await russian.Received(1).SynthesizeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await english.DidNotReceive().SynthesizeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Empty(sink.Frames);
    }

    [Fact]
    public async Task AllSynthesisFails_NoticePlaysAtMostOncePerResponse()
    {
        var sink = new RecordingAudioSink();
        var tts = new StubTextToSpeech { BytesPerCall = 0 };
        var noticeFrames = NoticeFrames(VoiceNoticeAudio.TroubleSpeakingFemalePcm48kMono);
        await using var p = new VoiceOutPipeline(tts, sink, Options(tts.OutputFormat.SampleRate), NullLogger.Instance);

        // Two sentences in a single response, both fail to synthesize.
        p.TryEnqueue("First failing sentence. Second failing sentence.");
        await WaitForFramesAsync(sink, atLeast: noticeFrames);
        await Task.Delay(300); // allow any (erroneous) second notice to enqueue+play

        Assert.InRange(sink.Frames.Count, noticeFrames - 1, noticeFrames + 1);
        Assert.True(tts.CallCount >= 2, $"both sentences should have been attempted (calls={tts.CallCount})");
    }

    [Fact]
    public async Task AllSynthesisFails_NoticeResetsAcrossResponses()
    {
        var sink = new RecordingAudioSink();
        var tts = new StubTextToSpeech { BytesPerCall = 0 };
        var noticeFrames = NoticeFrames(VoiceNoticeAudio.TroubleSpeakingFemalePcm48kMono);
        await using var p = new VoiceOutPipeline(tts, sink, Options(tts.OutputFormat.SampleRate), NullLogger.Instance);

        p.TryEnqueue("Response one fails.");
        await WaitForFramesAsync(sink, atLeast: noticeFrames - 1);
        await Task.Delay(200);

        p.TryEnqueue("Response two also fails.");

        await WaitForFramesAsync(sink, atLeast: (noticeFrames * 2) - 2);
    }

    [Fact]
    public async Task AllSynthesisFails_NoticeSkipsResample_WhenSourceSampleRateNon48k()
    {
        // The notice asset is always 48 kHz mono: a (wrong) 24k→48k upsample would double its frame count.
        var sink = new RecordingAudioSink();
        var tts = new StubTextToSpeech { BytesPerCall = 0 };
        var noticeFrames = NoticeFrames(VoiceNoticeAudio.TroubleSpeakingFemalePcm48kMono);
        await using var p = new VoiceOutPipeline(tts, sink, Options(24000), NullLogger.Instance);

        p.TryEnqueue("This will fail to synthesize.");
        await WaitForFramesAsync(sink, atLeast: noticeFrames - 1);
        await Task.Delay(300);

        Assert.InRange(sink.Frames.Count, noticeFrames - 1, noticeFrames + 1);
    }

    [Fact]
    public async Task AllSynthesisFails_PlaysMaleNotice_WhenNoticeGenderMale()
    {
        var sink = new RecordingAudioSink();
        var tts = new StubTextToSpeech { BytesPerCall = 0 };
        var maleNoticeFrames = NoticeFrames(VoiceNoticeAudio.TroubleSpeakingMalePcm48kMono);
        await using var p = new VoiceOutPipeline(tts, sink, Options(tts.OutputFormat.SampleRate), NullLogger.Instance, noticeGender: VoiceGender.Male);

        p.TryEnqueue("This will fail to synthesize.");
        await WaitForFramesAsync(sink, atLeast: maleNoticeFrames - 1);
        await Task.Delay(300);

        Assert.InRange(sink.Frames.Count, maleNoticeFrames - 1, maleNoticeFrames + 1);
    }

    private static async Task WaitForFramesAsync(RecordingAudioSink sink, int atLeast, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (sink.Frames.Count >= atLeast)
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException($"Waited {timeoutMs} ms for {atLeast} frames; got {sink.Frames.Count}.");
    }

    /// <summary>Accepts frames until <c>gateAfterFrames</c> have been written, then blocks the next write until released or disposed.</summary>
    private sealed class GatedRecordingSink(int gateAfterFrames) : IAudioOutSink
    {
        private readonly ConcurrentQueue<byte[]> frames = new();
        private readonly TaskCompletionSource gateReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int written;

        public bool IsAvailable => true;

        public Task WaitForGateAsync() => this.gateReached.Task;

        public void Release() => this.release.TrySetResult();

        public async ValueTask WriteFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
        {
            if (Interlocked.Increment(ref this.written) >= gateAfterFrames)
            {
                this.gateReached.TrySetResult();
                await this.release.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            this.frames.Enqueue(frame.ToArray());
        }

        public ValueTask FlushAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            this.release.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
