using Cortex.Contained.Speech.Stt;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Speech.Tests;

public sealed class WhisperStreamingFinalPassTests
{
    private sealed class RecordingStt : ISpeechToText
    {
        public List<byte[]> PlainCalls { get; } = [];
        public List<(byte[] Pcm, string? Prompt)> DetailedCalls { get; } = [];
        public string? PlainResult { get; set; } = "plain text";

        public bool IsReady => true;

        public Task<string?> TranscribeAsync(byte[] pcmData, CancellationToken cancellationToken = default)
        {
            this.PlainCalls.Add(pcmData);
            return Task.FromResult(this.PlainResult);
        }

        public Task<DetailedTranscription?> TranscribeDetailedAsync(
            byte[] pcmData, string? prompt, CancellationToken cancellationToken = default)
        {
            this.DetailedCalls.Add((pcmData, prompt));
            return Task.FromResult<DetailedTranscription?>(
                new DetailedTranscription("detailed text", [new TranscribedToken("detailed", 0, 400), new TranscribedToken(" text", 400, 800)]));
        }

        public void Dispose()
        {
        }
    }

    private static WhisperStreamingSpeechToText Make(RecordingStt stt, SttFinalPassMode? mode)
        => mode is null
            ? new(stt, NullLogger<WhisperStreamingSpeechToText>.Instance)
            : new(stt, NullLogger<WhisperStreamingSpeechToText>.Instance, finalPass: mode.Value);

    private static byte[] Pcm(int bytes) => new byte[bytes];

    [Theory]
    [InlineData(null)]
    [InlineData(SttFinalPassMode.Detailed)]
    public async Task Final_DefaultMode_StaysTheAuthoritativeDetailedPass(SttFinalPassMode? mode)
    {
        var stt = new RecordingStt();
        using var sut = Make(stt, mode);
        sut.AcceptAudio(Pcm(4000));

        Assert.Equal("detailed text", await sut.GetFinalResultAsync());
        Assert.Empty(stt.PlainCalls);
        var call = Assert.Single(stt.DetailedCalls);
        Assert.Equal(4000, call.Pcm.Length);
        Assert.Null(call.Prompt);
    }

    [Fact]
    public async Task Final_PlainMode_UsesPlainTranscribeOnTheWholeUtterance()
    {
        var stt = new RecordingStt();
        using var sut = Make(stt, SttFinalPassMode.Plain);
        sut.AcceptAudio(Pcm(4000));
        sut.AcceptAudio(Pcm(2000));

        Assert.Equal("plain text", await sut.GetFinalResultAsync());
        Assert.Equal(6000, Assert.Single(stt.PlainCalls).Length);
        Assert.Empty(stt.DetailedCalls);
    }

    [Fact]
    public async Task Final_PlainMode_NoSpeechIsEmptyString()
    {
        var stt = new RecordingStt { PlainResult = null };
        using var sut = Make(stt, SttFinalPassMode.Plain);
        sut.AcceptAudio(Pcm(2000));

        Assert.Equal(string.Empty, await sut.GetFinalResultAsync());
    }

    [Fact]
    public async Task Final_PlainMode_EmptyUtteranceDoesNotCallTheEngine()
    {
        var stt = new RecordingStt();
        using var sut = Make(stt, SttFinalPassMode.Plain);

        Assert.Equal(string.Empty, await sut.GetFinalResultAsync());
        Assert.Empty(stt.PlainCalls);
    }

    [Fact]
    public async Task PartialPasses_KeepDetailedWordTimingEvenWhenFinalIsPlain()
    {
        var stt = new RecordingStt();
        using var sut = Make(stt, SttFinalPassMode.Plain);
        sut.AcceptAudio(Pcm(4000));

        await sut.TranscribePendingAsync();

        Assert.Single(stt.DetailedCalls);
        Assert.Empty(stt.PlainCalls);
        Assert.False(string.IsNullOrEmpty(sut.GetPartialResult()));
    }

    [Fact]
    public async Task Final_PlainMode_ConsumesTheUtteranceLikeTheDetailedPass()
    {
        var stt = new RecordingStt();
        using var sut = Make(stt, SttFinalPassMode.Plain);
        sut.AcceptAudio(Pcm(2000));
        await sut.GetFinalResultAsync();

        Assert.Equal(string.Empty, sut.GetPartialResult());
        Assert.Equal(string.Empty, await sut.GetFinalResultAsync());
        Assert.Single(stt.PlainCalls);
    }

    [Theory]
    [InlineData(null, SttFinalPassMode.Detailed)]
    [InlineData("", SttFinalPassMode.Detailed)]
    [InlineData("detailed", SttFinalPassMode.Detailed)]
    [InlineData("Plain", SttFinalPassMode.Plain)]
    [InlineData(" plain ", SttFinalPassMode.Plain)]
    public void Parse_AcceptsKnownModesAndDefaultsToDetailed(string? value, SttFinalPassMode expected)
        => Assert.Equal(expected, SttFinalPassModeParser.Parse(value));

    [Theory]
    [InlineData("fast")]
    [InlineData("word")]
    public void Parse_RejectsUnknownModesInsteadOfSilentlyFallingBack(string value)
    {
        var ex = Assert.Throws<ArgumentException>(() => SttFinalPassModeParser.Parse(value));
        Assert.Contains("detailed", ex.Message, StringComparison.Ordinal);
        Assert.Contains("plain", ex.Message, StringComparison.Ordinal);
    }
}
