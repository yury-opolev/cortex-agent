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

    private VoiceWarmup NewWarmup(Func<string?>? language = null, Cortex.Contained.Channels.Discord.Dialog.IDialogRecovery? dialog = null)
        => new(this.stt, this.tts, this.time, NullLogger.Instance, language, dialog);

    [Fact]
    public async Task TryStart_WithThePipecatEngine_AlsoStartsTheDialogSidecar()
    {
        var dialog = Substitute.For<Cortex.Contained.Channels.Discord.Dialog.IDialogRecovery>();
        dialog.EnsureRunningAsync(Arg.Any<CancellationToken>()).Returns(true);

        await this.NewWarmup(dialog: dialog).TryStart("user-joined")!;

        await dialog.Received(1).EnsureRunningAsync(Arg.Any<CancellationToken>());
        await dialog.DidNotReceive().RestartAsync(Arg.Any<CancellationToken>());
    }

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
