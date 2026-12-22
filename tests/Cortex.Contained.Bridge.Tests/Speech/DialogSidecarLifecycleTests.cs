using System.Net;
using Cortex.Contained.Bridge.Speech;
using Cortex.Contained.Channels.Discord;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Bridge.Tests.Speech;

public sealed class DialogSidecarLifecycleTests
{
    private readonly IDialogComposeRunner runner = Substitute.For<IDialogComposeRunner>();
    private readonly IDialogReadinessProbe probe = Substitute.For<IDialogReadinessProbe>();

    private DialogSidecarLifecycle Sut() => new(this.runner, this.probe, NullLogger<DialogSidecarLifecycle>.Instance)
    {
        ReadyPollInterval = TimeSpan.Zero,
        ReadyPollAttempts = 3,
    };

    [Fact]
    public void IsWanted_OnlyForThePipecatEngine()
    {
        Assert.True(DialogSidecarLifecycle.IsWanted(new DiscordChannelOptions { BotToken = "t", VoiceEngine = VoiceEngineKind.Pipecat }));
        Assert.True(DialogSidecarLifecycle.IsWanted(new DiscordChannelOptions { BotToken = "t" }));
        Assert.False(DialogSidecarLifecycle.IsWanted(new DiscordChannelOptions { BotToken = "t", VoiceEngine = VoiceEngineKind.Legacy }));
        Assert.False(DialogSidecarLifecycle.IsWanted(null));
    }

    [Fact]
    public async Task Enabled_NotRunning_StartsAndWaitsUntilReady()
    {
        this.runner.StartDialogAsync(Arg.Any<CancellationToken>()).Returns(true);
        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(false, true);

        await this.Sut().ReconcileAsync(enabled: true, CancellationToken.None);

        await this.runner.Received(1).StartDialogAsync(Arg.Any<CancellationToken>());
        await this.probe.Received(2).IsReadyAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Enabled_StartFails_DoesNotPoll()
    {
        this.runner.StartDialogAsync(Arg.Any<CancellationToken>()).Returns(false);

        await this.Sut().ReconcileAsync(enabled: true, CancellationToken.None);

        await this.probe.DidNotReceive().IsReadyAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Enabled_AlreadyRunning_StillComposesUp_SoANewlyPulledImageIsPickedUp()
    {
        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(true);
        this.runner.StartDialogAsync(Arg.Any<CancellationToken>()).Returns(true);
        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(true);

        await this.Sut().ReconcileAsync(enabled: true, CancellationToken.None);

        await this.runner.Received(1).StartDialogAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Enabled_NeverReady_GivesUpAfterTheAttempts()
    {
        this.runner.StartDialogAsync(Arg.Any<CancellationToken>()).Returns(true);
        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(false);

        Assert.False(await this.Sut().EnsureRunningAsync(CancellationToken.None));

        await this.probe.Received(3).IsReadyAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Restart_RunningSidecar_IsRestartedAndWaitedFor()
    {
        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(true);
        this.runner.RestartDialogAsync(Arg.Any<CancellationToken>()).Returns(true);
        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(false, true);

        Assert.True(await this.Sut().RestartAsync(CancellationToken.None));

        await this.runner.Received(1).RestartDialogAsync(Arg.Any<CancellationToken>());
        await this.runner.DidNotReceive().StartDialogAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Restart_WhenTheSidecarAnswersHealthAlready_DoesNothing()
    {
        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(true);

        Assert.True(await this.Sut().RestartAsync(CancellationToken.None));

        await this.runner.DidNotReceive().RestartDialogAsync(Arg.Any<CancellationToken>());
        await this.runner.DidNotReceive().StartDialogAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Restart_RightAfterASuccessfulRestart_IsSkipped_ButNotMuchLater()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var sut = new DialogSidecarLifecycle(this.runner, this.probe, NullLogger<DialogSidecarLifecycle>.Instance, time)
        {
            ReadyPollInterval = TimeSpan.Zero,
            ReadyPollAttempts = 3,
        };
        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(true);
        this.runner.RestartDialogAsync(Arg.Any<CancellationToken>()).Returns(true);
        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(false, true, false, false, true);

        Assert.True(await sut.RestartAsync(CancellationToken.None));
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.True(await sut.RestartAsync(CancellationToken.None));
        await this.runner.Received(1).RestartDialogAsync(Arg.Any<CancellationToken>());

        time.Advance(TimeSpan.FromSeconds(6));
        Assert.True(await sut.RestartAsync(CancellationToken.None));
        await this.runner.Received(2).RestartDialogAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Restart_ShortlyAfterTheInitialStart_IsNotHeldBackByTheCooldown()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var sut = new DialogSidecarLifecycle(this.runner, this.probe, NullLogger<DialogSidecarLifecycle>.Instance, time)
        {
            ReadyPollInterval = TimeSpan.Zero,
            ReadyPollAttempts = 3,
        };
        this.runner.StartDialogAsync(Arg.Any<CancellationToken>()).Returns(true);
        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(true);
        this.runner.RestartDialogAsync(Arg.Any<CancellationToken>()).Returns(true);
        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(true, false, true);
        Assert.True(await sut.EnsureRunningAsync(CancellationToken.None));
        time.Advance(TimeSpan.FromSeconds(3));

        Assert.True(await sut.RestartAsync(CancellationToken.None));

        await this.runner.Received(1).RestartDialogAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Restart_StoppedSidecar_IsStarted()
    {
        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(false);
        this.runner.StartDialogAsync(Arg.Any<CancellationToken>()).Returns(true);
        this.probe.IsReadyAsync(Arg.Any<CancellationToken>()).Returns(true);

        Assert.True(await this.Sut().RestartAsync(CancellationToken.None));

        await this.runner.DidNotReceive().RestartDialogAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Restart_RunnerThrows_IsFalseAndDoesNotPropagate()
    {
        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>())
            .Returns<bool>(_ => throw new InvalidOperationException("docker exploded"));

        Assert.False(await this.Sut().RestartAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Disabled_Running_Stops()
    {
        this.runner.IsDialogRunningAsync(Arg.Any<CancellationToken>()).Returns(true);

        await this.Sut().ReconcileAsync(enabled: false, CancellationToken.None);

        await this.runner.Received(1).StopDialogAsync(Arg.Any<CancellationToken>());
        await this.probe.DidNotReceive().IsReadyAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunnerThrows_DoesNotPropagate()
    {
        this.runner.StartDialogAsync(Arg.Any<CancellationToken>())
            .Returns<bool>(_ => throw new InvalidOperationException("docker exploded"));

        await this.Sut().ReconcileAsync(enabled: true, CancellationToken.None);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"status":"ok","version":"0.1.4","sessions":0}""", true)]
    [InlineData(HttpStatusCode.OK, """{"status":"starting"}""", false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", false)]
    public async Task Probe_ReadyOnlyWhenHealthSaysOk(HttpStatusCode status, string body, bool ready)
    {
        using var client = new HttpClient(new StubHandler(status, body)) { BaseAddress = new Uri("http://127.0.0.1:5400") };
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(DialogReadinessProbe.HttpClientName).Returns(client);

        Assert.Equal(ready, await new DialogReadinessProbe(factory).IsReadyAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Probe_ConnectionRefused_IsNotReady()
    {
        using var client = new HttpClient(new ThrowingHandler()) { BaseAddress = new Uri("http://127.0.0.1:5400") };
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(DialogReadinessProbe.HttpClientName).Returns(client);

        Assert.False(await new DialogReadinessProbe(factory).IsReadyAsync(CancellationToken.None));
    }

    private sealed class StubHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromException<HttpResponseMessage>(new HttpRequestException("connection refused"));
    }
}
