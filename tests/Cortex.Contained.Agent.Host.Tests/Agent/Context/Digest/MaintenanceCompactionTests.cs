using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class MaintenanceCompactionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly InMemoryConversationDigestStore digests = new();

    public MaintenanceCompactionTests() =>
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmCompletionResult { Success = true, Content = DigestTestContent.Valid });

    private CompactionOrchestrator Orchestrator()
    {
        var models = Substitute.For<IModelProvider>();
        models.ContextWindow.Returns(128_000);
        models.DefaultModel.Returns("test-model");
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());
        return new CompactionOrchestrator(
            this.llm,
            models,
            imageAging,
            NullLogger<CompactionOrchestrator>.Instance,
            digests: this.digests,
            ownerClock: new OwnerClock(new FakeTimeProvider(T0.AddHours(1)), TimeZoneInfo.Utc));
    }

    private static AgentSession Session(int turns)
    {
        var session = new AgentSession("conv-1");
        for (var i = 0; i < turns; i++)
        {
            session.AddMessage(new LlmMessage { Role = "user", Content = $"u{i}", Timestamp = T0.AddMinutes(2 * i) });
            session.AddMessage(new LlmMessage { Role = "assistant", Content = $"a{i}", Timestamp = T0.AddMinutes((2 * i) + 1) });
        }

        return session;
    }

    [Fact]
    public async Task EnoughBeyondTheWindow_MergesIntoTheDigest()
    {
        var session = Session(8);

        var outcome = await this.Orchestrator().CompactForMaintenanceAsync(session, 8, CancellationToken.None);

        Assert.Equal(MaintenanceCompactionOutcome.Merged, outcome);
        Assert.Equal(1, (await this.digests.GetDigestAsync("conv-1", CancellationToken.None))!.Version);
        Assert.Equal(8, session.MessageCount);
    }

    [Fact]
    public async Task TooFewBeyondTheWindow_IsTooShort_AndMakesNoCall()
    {
        var session = Session(6);

        var outcome = await this.Orchestrator().CompactForMaintenanceAsync(session, 8, CancellationToken.None);

        Assert.Equal(MaintenanceCompactionOutcome.TooShort, outcome);
        Assert.Null(await this.digests.GetDigestAsync("conv-1", CancellationToken.None));
        await this.llm.DidNotReceiveWithAnyArgs().CompleteAsync(default!, default);
    }

    [Fact]
    public async Task CallerCancellation_IsCancelled_AndChangesNothing()
    {
        using var cts = new CancellationTokenSource();
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns<LlmCompletionResult>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });
        var session = Session(8);

        var outcome = await this.Orchestrator().CompactForMaintenanceAsync(session, 8, cts.Token);

        Assert.Equal(MaintenanceCompactionOutcome.Cancelled, outcome);
        Assert.Equal(16, session.MessageCount);
        Assert.Null(await this.digests.GetDigestAsync("conv-1", CancellationToken.None));
    }

    [Theory]
    [InlineData(8, 8)]
    [InlineData(6, 4)]
    public void CountEvictable_IsWhatACompactionWouldEvict(int turns, int expected)
    {
        Assert.Equal(expected, this.Orchestrator().CountEvictable(Session(turns)));
    }
}
