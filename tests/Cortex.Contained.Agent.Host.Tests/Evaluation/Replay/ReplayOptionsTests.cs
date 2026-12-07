using Cortex.Contained.Agent.Host.Evaluation.Replay;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayOptionsTests
{
    private static ReplayOptions Bound(params (string Key, string Value)[] values)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => ReplayOptions.SectionName + ":" + v.Key, v => (string?)v.Value))
            .Build();
        var services = new ServiceCollection();
        services.Configure<ReplayOptions>(configuration.GetSection(ReplayOptions.SectionName));
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<ReplayOptions>>().Value;
    }

    [Fact]
    public void Bind_ConfiguredModels_ReplaceTheDefaultsInsteadOfAppending()
    {
        var options = Bound(("Models:0", "claude-opus-5.5"));

        Assert.Equal(
            ["S0@claude-opus-5.5", "S1@claude-opus-5.5", "S1B@claude-opus-5.5", "S2@claude-opus-5.5"],
            ReplayMatrix.Configurations(options).Select(c => c.Id));
        Assert.Null(options.Validate());
    }

    [Fact]
    public void Bind_ConfiguredPrivateChannels_NarrowTheDefaults()
    {
        var options = Bound(("PrivateChannels:0", "discord-dm"));

        Assert.Equal(["discord-dm"], options.EffectivePrivateChannels);
    }

    [Fact]
    public void Bind_NothingConfigured_UsesTheDefaults()
    {
        var options = Bound(("BudgetUsd", "50"));

        Assert.Equal(["claude-opus-5.5", "claude-sonnet-5.5"], options.EffectiveModels);
        Assert.Equal(["webchat-default", "discord-dm", "discord-voice", "voice-default"], options.EffectivePrivateChannels);
        Assert.Equal(8, ReplayMatrix.Configurations(options).Count);
    }

    [Fact]
    public void Bind_ConfiguredRetryBackoff_ReplacesTheDefaultSteps()
    {
        var options = Bound(("RetryBackoffSeconds:0", "1"), ("RetryBackoffSeconds:1", "2"));

        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], options.EffectiveRetryBackoff);
        Assert.Null(options.Validate());
    }

    [Theory]
    [InlineData("TransientRetries", "-1")]
    [InlineData("TransientRetries", "11")]
    [InlineData("RetryBackoffSeconds:0", "0")]
    [InlineData("RetryBackoffSeconds:0", "3601")]
    [InlineData("DigestMergeTimeoutSeconds", "29")]
    [InlineData("DigestMergeTimeoutSeconds", "3601")]
    public void Validate_RetryOrTimeoutOutOfRange_NamesTheOption(string key, string value)
    {
        var error = Bound((key, value)).Validate();

        Assert.NotNull(error);
        Assert.Contains(key.Split(':')[0], error, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_DuplicateModels_ReturnsAnError()
    {
        Assert.NotNull(new ReplayOptions { Models = ["claude-opus-5.5", "Claude-Opus-5.5"] }.Validate());
    }

    [Theory]
    [InlineData("discord-guild")]
    [InlineData("Discord-Guild")]
    public void Validate_GuildInThePrivateChannels_ReturnsAnError(string guild)
    {
        Assert.NotNull(new ReplayOptions { PrivateChannels = ["discord-dm", guild] }.Validate());
    }

    [Fact]
    public void Validate_DuplicateOrBlankPrivateChannels_ReturnsAnError()
    {
        Assert.NotNull(new ReplayOptions { PrivateChannels = ["discord-dm", "discord-dm"] }.Validate());
        Assert.NotNull(new ReplayOptions { PrivateChannels = ["discord-dm", " "] }.Validate());
    }
}
