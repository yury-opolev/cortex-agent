using Cortex.Contained.Bridge.Speech;
using Cortex.Contained.Speech;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Bridge.Tests.Speech;

internal sealed class ReadyProbe : ISidecarReadinessProbe
{
    public Func<int, bool> Ready { get; set; } = _ => true;

    public int Calls { get; private set; }

    public Task<bool> IsReadyAsync(SpeechSidecar sidecar, CancellationToken cancellationToken)
        => Task.FromResult(this.Ready(++this.Calls));
}

public sealed class SpeechSidecarRecoveryPolicyTests
{
    private static readonly TimeSpan Cooldown = SpeechSidecarFaultRecovery.RestartCooldown;
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private sealed class Rig
    {
        public Rig()
        {
            this.Tts.IsDanishRunningAsync(Arg.Any<CancellationToken>()).Returns(true);
            this.Tts.RestartDanishAsync(Arg.Any<CancellationToken>()).Returns(true);
            this.Stt.IsSttRunningAsync(Arg.Any<CancellationToken>()).Returns(true);
            this.Stt.RestartSttAsync(Arg.Any<CancellationToken>()).Returns(true);
            this.Sut = new SpeechSidecarFaultRecovery(
                this.Tts, this.Stt, this.Clock, NullLogger<SpeechSidecarFaultRecovery>.Instance,
                _ => this.Enabled, this.Probe);
        }

        public IComposeCommandRunner Tts { get; } = Substitute.For<IComposeCommandRunner>();

        public ISttComposeRunner Stt { get; } = Substitute.For<ISttComposeRunner>();

        public FakeTimeProvider Clock { get; } = new();

        public ReadyProbe Probe { get; } = new();

        public bool Enabled { get; set; } = true;

        public SpeechSidecarFaultRecovery Sut { get; }

        public async Task<bool> BurstAsync(SpeechSidecarFaultKind kind = SpeechSidecarFaultKind.Server, int times = 3)
        {
            for (var i = 0; i < times; i++)
            {
                this.Sut.OnSidecarFault(SpeechSidecar.Tts, "kokoro", kind);
            }

            return this.Sut.PendingRecovery is { } p && await p.WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => true);
        }

        public int Restarts => this.Tts.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IComposeCommandRunner.RestartDanishAsync));
    }

    [Fact]
    public async Task TwoConsecutiveTimeouts_Restart()
    {
        var rig = new Rig();

        await rig.BurstAsync(SpeechSidecarFaultKind.Timeout, 2);

        Assert.Equal(1, rig.Restarts);
    }

    [Fact]
    public async Task SingleTimeout_DoesNotRestart()
    {
        var rig = new Rig();

        await rig.BurstAsync(SpeechSidecarFaultKind.Timeout, 1);

        Assert.Equal(0, rig.Restarts);
    }

    [Fact]
    public async Task TimeoutsSeparatedByTransportFault_NeedThreeOverall()
    {
        var rig = new Rig();
        rig.Sut.OnSidecarFault(SpeechSidecar.Tts, "k", SpeechSidecarFaultKind.Timeout);
        rig.Sut.OnSidecarFault(SpeechSidecar.Tts, "k", SpeechSidecarFaultKind.Transport);
        rig.Sut.OnSidecarFault(SpeechSidecar.Tts, "k", SpeechSidecarFaultKind.Timeout);
        Assert.Equal(0, rig.Restarts);

        await rig.BurstAsync(SpeechSidecarFaultKind.Stream, 1);

        Assert.Equal(1, rig.Restarts);
    }

    [Theory]
    [InlineData(SpeechSidecarFaultKind.Server)]
    [InlineData(SpeechSidecarFaultKind.Transport)]
    [InlineData(SpeechSidecarFaultKind.Stream)]
    public async Task ThreeNonTimeoutFaults_Restart(SpeechSidecarFaultKind kind)
    {
        var rig = new Rig();

        await rig.BurstAsync(kind, 3);

        Assert.Equal(1, rig.Restarts);
    }

    [Theory]
    [InlineData(429)]
    [InlineData(499)]
    [InlineData(404)]
    public async Task OverloadAndDisconnectStatuses_NeverCount(int status)
    {
        var rig = new Rig();

        for (var i = 0; i < 10; i++)
        {
            rig.Sut.OnSidecarFault(SpeechSidecar.Tts, "k", status);
        }

        Assert.Equal(0, rig.Sut.ConsecutiveFaults(SpeechSidecar.Tts));
        Assert.Equal(0, rig.Restarts);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task PersistentFatal503_RecoversThroughWatchdog()
    {
        var rig = new Rig();

        for (var i = 0; i < 3; i++)
        {
            rig.Sut.OnSidecarFault(SpeechSidecar.Tts, "kokoro", 503);
        }

        await rig.Sut.PendingRecovery!;
        Assert.Equal(1, rig.Restarts);
    }

    [Fact]
    public async Task SttQueueExpiry504_DoesNotRestartABusyHealthyWorker()
    {
        var rig = new Rig();
        rig.Sut.OnSidecarFault(SpeechSidecar.Stt, "/v1/transcribe", 504);

        Assert.Equal(0, rig.Sut.ConsecutiveFaults(SpeechSidecar.Stt));
        Assert.Null(rig.Sut.PendingRecovery);
        await rig.Stt.DidNotReceive().RestartSttAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CooldownDoublesPerRestartUntilARealSuccess()
    {
        var rig = new Rig();
        await rig.BurstAsync();
        rig.Clock.Advance(Cooldown + Second);
        await rig.BurstAsync();
        Assert.Equal(2, rig.Restarts);

        rig.Clock.Advance(Cooldown + Second); // second restart needs 10 min
        await rig.BurstAsync();
        Assert.Equal(2, rig.Restarts);

        rig.Clock.Advance(Cooldown);
        await rig.BurstAsync();
        Assert.Equal(3, rig.Restarts);
    }

    [Fact]
    public async Task RealSuccess_ResetsBackoff()
    {
        var rig = new Rig();
        await rig.BurstAsync();
        rig.Clock.Advance(Cooldown + Second);
        await rig.BurstAsync();
        rig.Sut.OnSidecarSuccess(SpeechSidecar.Tts);

        rig.Clock.Advance(Cooldown + Second);
        await rig.BurstAsync();

        Assert.Equal(3, rig.Restarts);
    }

    [Fact]
    public async Task MoreThanThreeRestartsPerHour_AreCappedEvenAfterSuccesses()
    {
        var rig = new Rig();
        for (var i = 0; i < 3; i++)
        {
            await rig.BurstAsync();
            rig.Sut.OnSidecarSuccess(SpeechSidecar.Tts);
            rig.Clock.Advance(Cooldown + Second);
        }

        await rig.BurstAsync();
        Assert.Equal(3, rig.Restarts);

        rig.Clock.Advance(TimeSpan.FromHours(1));
        await rig.BurstAsync();
        Assert.Equal(4, rig.Restarts);
    }

    [Fact]
    public async Task ManuallyStoppedSidecar_IsNotRestarted()
    {
        var rig = new Rig();
        rig.Tts.IsDanishRunningAsync(Arg.Any<CancellationToken>()).Returns(false);

        await rig.BurstAsync();

        Assert.Equal(0, rig.Restarts);
        Assert.Equal(0, rig.Sut.ConsecutiveFaults(SpeechSidecar.Tts));
    }

    [Fact]
    public async Task DisabledSidecar_IsNotRestarted()
    {
        var rig = new Rig { Enabled = false };

        await rig.BurstAsync();

        Assert.Equal(0, rig.Restarts);
    }

    [Fact]
    public async Task StoppedDuringRestart_IsNotReportedAsRecoveredAndSkipsReadiness()
    {
        var rig = new Rig();
        rig.Tts.IsDanishRunningAsync(Arg.Any<CancellationToken>()).Returns(true, false);

        await rig.BurstAsync();

        Assert.Equal(1, rig.Restarts);
        Assert.Equal(0, rig.Probe.Calls);
        Assert.False(await rig.Sut.TryRecoverAsync(SpeechSidecar.Tts, CancellationToken.None));
    }

    [Fact]
    public async Task Restart_IsOnlySuccessfulOnceTheSidecarIsReady()
    {
        var rig = new Rig();
        rig.Probe.Ready = call => call >= 3;
        for (var i = 0; i < 3; i++)
        {
            rig.Sut.OnSidecarFault(SpeechSidecar.Tts, "k", 500);
        }

        var recovery = rig.Sut.PendingRecovery!;
        await AdvanceUntilAsync(rig.Clock, recovery);

        Assert.True(await recovery);
        Assert.Equal(3, rig.Probe.Calls);
    }

    [Fact]
    public async Task NeverReady_FailsAfterReadinessTimeout()
    {
        var rig = new Rig();
        rig.Probe.Ready = _ => false;
        for (var i = 0; i < 3; i++)
        {
            rig.Sut.OnSidecarFault(SpeechSidecar.Tts, "k", 500);
        }

        var recovery = rig.Sut.PendingRecovery!;
        await AdvanceUntilAsync(rig.Clock, recovery);

        Assert.False(await recovery);
        Assert.InRange(rig.Probe.Calls, 85, 95);
    }

    [Fact]
    public async Task ShutdownWhileWaitingForReadiness_StopsWithoutThrowing()
    {
        var rig = new Rig();
        rig.Probe.Ready = _ => false;
        for (var i = 0; i < 3; i++)
        {
            rig.Sut.OnSidecarFault(SpeechSidecar.Tts, "k", 500);
        }

        var recovery = rig.Sut.PendingRecovery!;
        await Task.Delay(50);
        rig.Sut.Dispose();

        Assert.False(await recovery.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task ConcurrentRecoveries_OfOneSidecar_AreSerialized()
    {
        var rig = new Rig();
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Tts.RestartDanishAsync(Arg.Any<CancellationToken>()).Returns(_ => release.Task);
        for (var i = 0; i < 3; i++)
        {
            rig.Sut.OnSidecarFault(SpeechSidecar.Tts, "k", 500);
        }

        var first = rig.Sut.PendingRecovery!;
        await Task.Delay(50);
        for (var i = 0; i < 3; i++)
        {
            rig.Sut.OnSidecarFault(SpeechSidecar.Tts, "k", 500);
        }

        release.SetResult(true);
        await first;

        Assert.Equal(1, rig.Restarts);
    }

    [Fact]
    public async Task ReadinessProbe_TreatsFatal503AndNotLoadedAsNotReady()
    {
        static HttpSidecarReadinessProbe Probe(string body, System.Net.HttpStatusCode code)
        {
            var factory = Substitute.For<IHttpClientFactory>();
            factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(new StubHandler(body, code))
            {
                BaseAddress = new Uri("http://localhost"),
            });
            return new HttpSidecarReadinessProbe(factory);
        }

        Assert.True(await Probe("""{"loaded":true,"healthy":true}""", System.Net.HttpStatusCode.OK)
            .IsReadyAsync(SpeechSidecar.Stt, CancellationToken.None));
        Assert.False(await Probe("""{"loaded":false}""", System.Net.HttpStatusCode.OK)
            .IsReadyAsync(SpeechSidecar.Stt, CancellationToken.None));
        Assert.True(await Probe("""{"engines":{"kokoro":{"loaded":true}}}""", System.Net.HttpStatusCode.OK)
            .IsReadyAsync(SpeechSidecar.Tts, CancellationToken.None));
        Assert.False(await Probe("""{"engines":{"kokoro":{"loaded":true}}}""", System.Net.HttpStatusCode.ServiceUnavailable)
            .IsReadyAsync(SpeechSidecar.Tts, CancellationToken.None));
    }

    private static async Task AdvanceUntilAsync(FakeTimeProvider clock, Task task)
    {
        var guard = 0;
        while (!task.IsCompleted && guard++ < 400)
        {
            clock.Advance(SpeechSidecarFaultRecovery.ReadinessPollInterval);
            await Task.Delay(1);
        }
    }

    private sealed class StubHandler(string body, System.Net.HttpStatusCode code) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
    }
}
