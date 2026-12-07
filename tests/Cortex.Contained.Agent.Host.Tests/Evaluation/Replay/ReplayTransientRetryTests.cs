using Cortex.Contained.Agent.Host.Evaluation.Labelling;
using Cortex.Contained.Agent.Host.Evaluation.Replay;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Replay;

public sealed class ReplayTransientRetryTests
{
    private static readonly TimeSpan[] Steps = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60)];
    private readonly List<TimeSpan> delays = [];

    private ReplayTransientRetry Retry(int retries = 3) => new(retries, Steps, (delay, _) =>
    {
        this.delays.Add(delay);
        return Task.CompletedTask;
    });

    [Fact]
    public async Task RunAsync_TransientFailuresThenSuccess_WaitsTheBackoffStepsInOrder()
    {
        var attempts = 0;

        var result = await this.Retry().RunAsync("digest merge", _ => ++attempts < 3 ? throw new ReplayTransientFailureException("timeout") : Task.FromResult(42), CancellationToken.None);

        Assert.Equal((42, 3), (result, attempts));
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)], this.delays);
    }

    [Fact]
    public async Task RunAsync_FailingAfterEveryRetry_RethrowsAfterFiveTwentyAndSixtySeconds()
    {
        var attempts = 0;

        await Assert.ThrowsAsync<ReplayTransientFailureException>(() => this.Retry().RunAsync<int>("generation", _ =>
        {
            attempts++;
            throw new ReplayTransientFailureException("HTTP 529");
        }, CancellationToken.None));

        Assert.Equal(4, attempts);
        Assert.Equal(Steps, this.delays);
    }

    [Fact]
    public async Task RunAsync_MoreRetriesThanSteps_RepeatsTheLastStep()
    {
        await Assert.ThrowsAsync<ReplayTransientFailureException>(() => this.Retry(retries: 5).RunAsync<int>("judgement", _ => throw new ReplayTransientFailureException("timeout"), CancellationToken.None));

        TimeSpan[] expected = [.. Steps, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60)];
        Assert.Equal(expected, this.delays);
    }

    [Fact]
    public async Task RunAsync_ProviderKeptFailingForAJudge_IsRetriedToo()
    {
        var attempts = 0;

        var verdict = await this.Retry().RunAsync("judgement", _ => ++attempts == 1 ? throw new LabellingTransportException("HTTP 529") : Task.FromResult("A"), CancellationToken.None);

        Assert.Equal("A", verdict);
        Assert.Equal([TimeSpan.FromSeconds(5)], this.delays);
    }

    [Fact]
    public async Task RunAsync_BudgetStop_IsNeverRetried()
    {
        var attempts = 0;

        await Assert.ThrowsAsync<ReplayBudgetExceededException>(() => this.Retry().RunAsync<int>("generation", _ =>
        {
            attempts++;
            throw new ReplayBudgetExceededException("budget");
        }, CancellationToken.None));

        Assert.Equal(1, attempts);
        Assert.Empty(this.delays);
    }

    [Fact]
    public async Task RunAsync_CancelledRun_IsNeverRetried()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var attempts = 0;

        await Assert.ThrowsAsync<ReplayTransientFailureException>(() => this.Retry().RunAsync<int>("generation", _ =>
        {
            attempts++;
            throw new ReplayTransientFailureException("timeout");
        }, cts.Token));

        Assert.Equal(1, attempts);
        Assert.Empty(this.delays);
    }
}
