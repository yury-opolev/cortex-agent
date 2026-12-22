using Cortex.Contained.Bridge.Channels;
using Cortex.Contained.Channels.Discord;
using Microsoft.Extensions.Configuration;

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
        Assert.Equal(new Uri("ws://127.0.0.1:5400/v1/session"), options.DialogUri);
    }

    [Theory]
    [InlineData("legacy", true)]
    [InlineData(" Legacy ", true)]
    [InlineData("pipecat", false)]
    [InlineData("livekit", false)]
    [InlineData("", false)]
    public void Read_VoiceEngineLegacy_IsReportedOnceAndPipecatIsUsed(string value, bool reported)
    {
        var told = 0;

        var options = DiscordChannelOptionsReader.Read(
            new Dictionary<string, string> { ["VoiceEngine"] = value }, new ConfigurationBuilder().Build(), "token", () => told++);

        Assert.Equal(reported ? 1 : 0, told);
        Assert.Equal(new DiscordChannelOptions { BotToken = "token" }, options);
    }

    [Fact]
    public void Read_LegacyVoiceEngineFromConfiguration_IsReported()
    {
        var told = 0;

        DiscordChannelOptionsReader.Read(
            new Dictionary<string, string>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Discord:Voice:Engine"] = "legacy" }).Build(),
            "token",
            () => told++);

        Assert.Equal(1, told);
    }

    [Fact]
    public void Read_RemovedLegacySettings_AreIgnored()
    {
        var options = Read(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SilenceTimeoutMs"] = "900", ["UseStreamingStt"] = "false", ["UseTurnDetector"] = "false", ["EnableBargeIn"] = "false",
            ["BargeInOnsetGuardMs"] = "10", ["BargeInClassifierMode"] = "HeuristicOnly",
        });

        Assert.Equal(new DiscordChannelOptions { BotToken = "token" }, options);
    }

    [Fact]
    public void Read_YamlSettingsWinOverConfiguration()
    {
        var options = Read(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["OutputGain"] = "1.5", ["DmVoiceTranscription"] = "false" },
            new Dictionary<string, string?> { ["Discord:OutputGain"] = "2", ["Discord:DmVoiceReplyMode"] = "voice" });

        Assert.Equal(1.5f, options.OutputGain);
        Assert.False(options.DmVoiceTranscription);
        Assert.Equal("voice", options.DmVoiceReplyMode);
    }

    [Fact]
    public void Read_DialogUrl_FromDiscordVoiceConfiguration()
    {
        var options = Read(configuration: new Dictionary<string, string?>
        {
            ["Discord:Voice:DialogUrl"] = "ws://127.0.0.1:6400/v1/session",
        });

        Assert.Equal(new Uri("ws://127.0.0.1:6400/v1/session"), options.DialogUri);
    }

    [Theory]
    [InlineData("OutputGain", "-1")]
    [InlineData("OutputGain", "NaN")]
    [InlineData("DialogUrl", "not a url")]
    public void Read_InvalidValues_KeepTheDefaults(string key, string value)
    {
        var options = Read(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [key] = value });

        Assert.Equal(new DiscordChannelOptions { BotToken = "token" }, options);
    }
}
