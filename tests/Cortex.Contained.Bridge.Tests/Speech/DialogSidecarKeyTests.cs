using Cortex.Contained.Bridge.Security;
using Cortex.Contained.Bridge.Speech;
using Cortex.Contained.Channels.Discord;
using Microsoft.Extensions.DependencyInjection;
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

    [Fact]
    public void Connect_GivesTheDiscordOptionsTheKeyAndTheRecovery()
    {
        using var lifecycle = new DialogSidecarLifecycle(
            Substitute.For<IDialogComposeRunner>(), Substitute.For<IDialogReadinessProbe>(), NullLogger<DialogSidecarLifecycle>.Instance);

        var options = DialogSidecarRegistration.Connect(new DiscordChannelOptions { BotToken = "t" }, lifecycle, () => "k1");

        Assert.Equal("k1", options.DialogKey?.Invoke());
        Assert.Same(lifecycle, options.DialogRecovery);
    }
}
