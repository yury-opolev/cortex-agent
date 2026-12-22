using Cortex.Contained.Bridge.Security;
using Cortex.Contained.Bridge.Speech;
using Cortex.Contained.Channels.Discord;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Bridge.Tests.Speech;

/// <summary>The per-install secret the Bridge and cortex-dialog authenticate each other with.</summary>
public sealed class DialogSidecarKeyTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), $"cortex-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(this.tempDir, recursive: true); } catch { /* cleanup */ }
    }

    private SecretManager Secrets()
    {
        Directory.CreateDirectory(this.tempDir);
        return new SecretManager(new InMemorySecretStore(), NullLogger<SecretManager>.Instance, this.tempDir);
    }

    [Fact]
    public void GetOrCreateDialogKey_IsStable256BitHex_PersistedAndItsOwn()
    {
        var key = this.Secrets().GetOrCreateDialogKey();

        Assert.Matches("^[0-9a-f]{64}$", key);
        Assert.Equal(key, this.Secrets().GetOrCreateDialogKey());
        Assert.NotEqual(key, this.Secrets().GetOrCreateRerankerKey());
        Assert.Equal(key, this.Secrets().GetOrCreateDialogKey());
    }

    [Fact]
    public void ComposeRunner_FromTheContainer_PassesTheKeyInTheProcessEnvironment()
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton<DockerComposeCommandRunner>();
        services.AddDialogSidecar(() => "k1");
        using var provider = services.BuildServiceProvider();

        var environment = provider.GetRequiredService<DockerComposeCommandRunner>().DialogEnvironment();

        Assert.Equal(new Dictionary<string, string> { ["CORTEX_DIALOG_KEY"] = "k1" }, environment);
    }

    [Fact]
    public void RestartRecreatesTheContainer_SoItGetsTheKey()
    {
        const string ComposeFile = @"C:\c\docker-compose.yml";

        Assert.Equal(
            $"compose -f \"{ComposeFile}\" --profile voice up -d dialog",
            DockerComposeCommandRunner.DialogUpArguments(ComposeFile, recreate: false));
        Assert.Equal(
            $"compose -f \"{ComposeFile}\" --profile voice up -d --force-recreate dialog",
            DockerComposeCommandRunner.DialogUpArguments(ComposeFile, recreate: true));
    }

    [Theory]
    [InlineData("ws://127.0.0.1:5400/v1/session", "http://127.0.0.1:5400/")]
    [InlineData("ws://127.0.0.1:6400/v1/session", "http://127.0.0.1:6400/")]
    [InlineData("wss://dialog.example:8443/v1/session", "https://dialog.example:8443/")]
    public void HealthProbe_FollowsTheConfiguredDialogUri(string dialogUrl, string health)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(new DiscordChannelOptions { BotToken = "t", DialogUri = new Uri(dialogUrl) });
        services.AddDialogSidecar(() => "k1");
        using var provider = services.BuildServiceProvider();

        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(DialogReadinessProbe.HttpClientName);

        Assert.Equal(new Uri(health), client.BaseAddress);
    }

    [Theory]
    [InlineData("ws://127.0.0.1:5400/v1/session", true)]
    [InlineData("ws://127.0.0.1:6400/v1/session", false)]
    [InlineData("ws://dialog.example:5400/v1/session", false)]
    public async Task ComposeIsManaged_OnlyForTheLocalDefaultDialogUri(string dialogUrl, bool managed)
    {
        var runner = Substitute.For<IDialogComposeRunner>();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(new DiscordChannelOptions { BotToken = "t", DialogUri = new Uri(dialogUrl) });
        services.AddDialogSidecar(() => "k1");
        services.AddSingleton(runner);
        services.AddSingleton(Substitute.For<IDialogReadinessProbe>());
        await using var provider = services.BuildServiceProvider();

        await Assert.Single(provider.GetServices<IHostedService>()).StartAsync(CancellationToken.None);
        for (var wait = 0; wait < 50 && !runner.ReceivedCalls().Any(); wait++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(managed, runner.ReceivedCalls().Any());
        using var lifecycle = provider.GetRequiredService<DialogSidecarLifecycle>();
        var connected = DialogSidecarRegistration.Connect(
            provider.GetRequiredService<DiscordChannelOptions>(), lifecycle, () => "k1",
            Substitute.For<Cortex.Contained.Speech.ISpeechSidecarFaultListener>());
        Assert.Equal(managed, connected.DialogRecovery is not null);
        Assert.Equal(managed, connected.SpeechFaults is not null);
    }

    [Fact]
    public void Connect_GivesTheDiscordOptionsTheKeyAndTheRecovery()
    {
        using var lifecycle = new DialogSidecarLifecycle(
            Substitute.For<IDialogComposeRunner>(), Substitute.For<IDialogReadinessProbe>(), NullLogger<DialogSidecarLifecycle>.Instance);
        var faults = Substitute.For<Cortex.Contained.Speech.ISpeechSidecarFaultListener>();

        var options = DialogSidecarRegistration.Connect(new DiscordChannelOptions { BotToken = "t" }, lifecycle, () => "k1", faults);

        Assert.Equal("k1", options.DialogKey?.Invoke());
        Assert.Same(lifecycle, options.DialogRecovery);
        Assert.Same(faults, options.SpeechFaults);
    }
}
