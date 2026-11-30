using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

/// <summary>Messages that arrive without a time (restored snapshots, undated seeds) must not shrink a digest's coverage.</summary>
public sealed class UndatedCoverageTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Extend_UndatedEvictedReplies_CoverUpToJustBeforeTheKeptWindow()
    {
        List<LlmMessage> segment =
        [
            new() { Role = "user", Content = "u", Timestamp = T0 },
            new() { Role = "assistant", Content = "a", Timestamp = default },
        ];
        var windowStart = T0.AddMinutes(30);

        var digest = DigestCoverage.Extend(null, segment, "c", [], DigestSources.Merge, "conv", "conv", T0.AddHours(5), windowStart);

        Assert.Equal(windowStart - TimeSpan.FromMilliseconds(1), digest.CoversThroughTs);
    }

    [Fact]
    public void Extend_AllDated_IgnoresTheWindow()
    {
        List<LlmMessage> segment = [new() { Role = "user", Content = "u", Timestamp = T0 }, new() { Role = "assistant", Content = "a", Timestamp = T0.AddMinutes(1) }];

        var digest = DigestCoverage.Extend(null, segment, "c", [], DigestSources.Merge, "conv", "conv", T0.AddHours(5), T0.AddMinutes(30));

        Assert.Equal(T0.AddMinutes(1), digest.CoversThroughTs);
    }

    [Fact]
    public async Task Compact_UndatedReplies_DigestCoversThemSoAPurgeFromTheirTimeDeletesIt()
    {
        var session = new AgentSession("conv-1");
        for (var i = 0; i < 6; i++)
        {
            session.AddMessage(new LlmMessage { Role = "user", Content = $"u{i}", Timestamp = T0.AddMinutes(10 * i) });
            session.AddMessage(new LlmMessage { Role = "assistant", Content = $"a{i}", Timestamp = default });
        }

        var store = new InMemoryConversationDigestStore();
        var llm = Substitute.For<ILlmClient>();
        llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmCompletionResult { Success = true, Content = DigestTestContent.Valid });
        var models = Substitute.For<IModelProvider>();
        models.ContextWindow.Returns(128_000);
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());
        var orchestrator = new CompactionOrchestrator(
            llm, models, imageAging, NullLogger<CompactionOrchestrator>.Instance, digests: store,
            ownerClock: new OwnerClock(new FakeTimeProvider(T0.AddDays(1)), TimeZoneInfo.Utc));

        await orchestrator.CompactConversationAsync(session, CancellationToken.None);

        var digest = await store.GetDigestAsync("conv-1", CancellationToken.None);
        Assert.True(digest!.CoversThroughTs > T0.AddMinutes(10), "coverage must reach past the user message of the last evicted turn");
        Assert.True(digest.CoversThroughTs < T0.AddMinutes(20));
    }
}
