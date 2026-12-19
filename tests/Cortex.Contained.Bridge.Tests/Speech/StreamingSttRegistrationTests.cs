using Cortex.Contained.Bridge.Speech;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Speech;
using Cortex.Contained.Speech.Stt;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Bridge.Tests.Speech;

public sealed class StreamingSttRegistrationTests
{
    private static (ServiceProvider Provider, ISpeechToText Batch) Build(SttConfig stt)
    {
        var batch = Substitute.For<ISpeechToText>();
        batch.IsReady.Returns(true);
        batch.TranscribeAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>()).Returns("plain");
        batch.TranscribeDetailedAsync(Arg.Any<byte[]>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new DetailedTranscription("detailed"));
        var services = new ServiceCollection();
        services.AddSingleton(batch);
        services.AddLogging();
        services.AddStreamingStt(stt);
        return (services.BuildServiceProvider(), batch);
    }

    private static async Task<string> FinalOf(ServiceProvider provider)
    {
        var streaming = provider.GetRequiredService<IStreamingSpeechToText>();
        streaming.AcceptAudio(new byte[2000]);
        return await streaming.GetFinalResultAsync();
    }

    [Fact]
    public async Task DefaultConfig_KeepsTheDetailedFinalPass()
    {
        var (provider, batch) = Build(new SttConfig());
        using (provider)
        {
            Assert.Equal("detailed", await FinalOf(provider));
            await batch.DidNotReceive().TranscribeAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task PlainFinalPass_IsAnExplicitOptIn()
    {
        var (provider, _) = Build(new SttConfig { FinalPass = "plain" });
        using (provider)
        {
            Assert.Equal("plain", await FinalOf(provider));
        }
    }

    [Fact]
    public void InvalidFinalPass_FailsAtRegistrationNotAtFirstUtterance()
        => Assert.Throws<ArgumentException>(() => Build(new SttConfig { FinalPass = "turbo" }));

    [Fact]
    public void RegisteredStreamingEngine_IsTheSameWhisperWrapperAsBefore()
    {
        var (provider, _) = Build(new SttConfig());
        using (provider)
        {
            Assert.IsType<WhisperStreamingSpeechToText>(provider.GetRequiredService<IStreamingSpeechToText>());
        }
    }
}
