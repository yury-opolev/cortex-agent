using Cortex.Contained.Bridge.Channels;
using Cortex.Contained.Channels.Discord;
using Cortex.Contained.Speech;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Cortex.Contained.Bridge.Tests.Channels;

public sealed class DiscordChannelOptionsReaderTests
{
    private static DiscordChannelOptions Read(Dictionary<string, string>? settings = null, Dictionary<string, string?>? configuration = null)
        => DiscordChannelOptionsReader.Read(
            settings ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            new ConfigurationBuilder().AddInMemoryCollection(configuration ?? []).Build(),
            botToken: "token");

    [Fact]
    public void Read_NothingConfigured_KeepsTheDefaults()
    {
        var options = Read();

        Assert.Equal(new DiscordChannelOptions { BotToken = "token" }, options);
        Assert.Equal(VoiceEngineKind.Pipecat, options.VoiceEngine);
        Assert.Equal(new Uri("ws://127.0.0.1:5400/v1/session"), options.DialogUri);
    }

    [Theory]
    [InlineData("", VoiceEngineKind.Pipecat)]
    [InlineData("livekit", VoiceEngineKind.Pipecat)]
    [InlineData("legacy", VoiceEngineKind.Legacy)]
    [InlineData(" Legacy ", VoiceEngineKind.Legacy)]
    public void Read_VoiceEngine_IsPipecatUnlessLegacyIsNamed(string value, VoiceEngineKind expected)
    {
        var options = Read(configuration: new Dictionary<string, string?> { ["Discord:Voice:Engine"] = value });

        Assert.Equal(expected, options.VoiceEngine);
    }

    [Theory]
    [InlineData("livekit", true)]
    [InlineData("", false)]
    [InlineData("legacy", false)]
    [InlineData("pipecat", false)]
    public void Read_UnknownVoiceEngine_IsReported(string value, bool reported)
    {
        var unknown = new List<string>();

        DiscordChannelOptionsReader.Read(
            new Dictionary<string, string> { ["VoiceEngine"] = value }, new ConfigurationBuilder().Build(), "token", unknown.Add);

        Assert.Equal(reported ? [value] : [], unknown);
    }

    [Fact]
    public void Read_YamlSettingsWinOverConfiguration()
    {
        var options = Read(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["EnableBargeIn"] = "false", ["SilenceTimeoutMs"] = "900", ["OutputGain"] = "1.5",
                ["BargeInClassifierMode"] = "heuristiconly", ["VoiceEngine"] = "Pipecat",
            },
            new Dictionary<string, string?> { ["Discord:EnableBargeIn"] = "true", ["Discord:DmVoiceTranscription"] = "true" });

        Assert.False(options.EnableBargeIn);
        Assert.True(options.DmVoiceTranscription);
        Assert.Equal(900, options.SilenceTimeoutMs);
        Assert.Equal(1.5f, options.OutputGain);
        Assert.Equal(BargeInClassifierMode.HeuristicOnly, options.BargeInClassifierMode);
        Assert.Equal(VoiceEngineKind.Pipecat, options.VoiceEngine);
    }

    [Fact]
    public void Read_VoiceEngineAndDialogUrl_FromDiscordVoiceConfiguration()
    {
        var options = Read(configuration: new Dictionary<string, string?>
        {
            ["Discord:Voice:Engine"] = "pipecat",
            ["Discord:Voice:DialogUrl"] = "ws://127.0.0.1:6400/v1/session",
        });

        Assert.Equal(VoiceEngineKind.Pipecat, options.VoiceEngine);
        Assert.Equal(new Uri("ws://127.0.0.1:6400/v1/session"), options.DialogUri);
    }

    [Theory]
    [InlineData("OutputGain", "-1")]
    [InlineData("OutputGain", "NaN")]
    [InlineData("BargeInOnsetGuardMs", "-5")]
    [InlineData("VoiceEngine", "livekit")]
    [InlineData("DialogUrl", "not a url")]
    public void Read_InvalidValues_KeepTheDefaults(string key, string value)
    {
        var options = Read(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [key] = value });

        Assert.Equal(new DiscordChannelOptions { BotToken = "token" }, options);
    }

    [Fact]
    public void LegacyVoiceServices_Pipecat_NeverBuildsTheLegacyTurnTakingServices()
    {
        var built = new List<string>();
        var services = new ServiceCollection()
            .AddSingleton(_ => { built.Add("streaming-stt"); return Substitute.For<IStreamingSpeechToText>(); })
            .AddSingleton(_ => { built.Add("turn-detector"); return Substitute.For<ITurnDetector>(); })
            .BuildServiceProvider();

        var pipecat = DiscordChannelOptionsReader.LegacyVoiceServices(VoiceEngineKind.Pipecat, services);
        Assert.Equal((null, null), pipecat);
        Assert.Empty(built);

        var legacy = DiscordChannelOptionsReader.LegacyVoiceServices(VoiceEngineKind.Legacy, services);
        Assert.NotNull(legacy.StreamingStt);
        Assert.NotNull(legacy.TurnDetector);
        Assert.Equal(["streaming-stt", "turn-detector"], built);
    }
}
