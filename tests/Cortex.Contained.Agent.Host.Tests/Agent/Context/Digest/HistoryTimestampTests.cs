using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Cortex.Contained.Contracts.Config;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class HistoryTimestampTests
{
    [Fact]
    public void AddMessage_UndatedAssistantAndToolMessages_AreStamped()
    {
        var session = new AgentSession("c");
        var before = DateTimeOffset.UtcNow;

        session.AddMessage(new LlmMessage { Role = "assistant", Content = "a" });
        session.AddMessage(new LlmMessage { Role = "tool", Content = "t", ToolCallId = "1" });
        session.AppendMessageGroup([new LlmMessage { Role = "assistant", Content = "g" }]);
        session.AppendOrGlueAssistantMessage("p");

        Assert.All(session.GetHistory(), m => Assert.True(m.Timestamp >= before));
    }

    [Fact]
    public void AddMessage_UndatedUserMessage_StaysUndated_AndDatedOnesKeepTheirTime()
    {
        var session = new AgentSession("c");
        var at = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        session.AddMessage(new LlmMessage { Role = "user", Content = "u" });
        session.AddMessage(new LlmMessage { Role = "assistant", Content = "a", Timestamp = at });

        var history = session.GetHistory();
        Assert.Equal(default, history[0].Timestamp);
        Assert.Equal(at, history[1].Timestamp);
    }

    [Fact]
    public async Task Compact_CoverageEndsAtTheLastEvictedReply_NotAtItsUserMessage()
    {
        var t0 = new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
        var session = new AgentSession("conv-1");
        for (var i = 0; i < 6; i++)
        {
            session.AddMessage(new LlmMessage { Role = "user", Content = $"u{i}", Timestamp = t0.AddMinutes(10 * i) });
            session.AddMessage(new LlmMessage { Role = "assistant", Content = $"a{i}" });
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
            ownerClock: new OwnerClock(new FakeTimeProvider(t0.AddDays(1)), TimeZoneInfo.Utc));

        await orchestrator.CompactConversationAsync(session, CancellationToken.None);

        var digest = await store.GetDigestAsync("conv-1", CancellationToken.None);
        Assert.True(digest!.CoversThroughTs > t0.AddMinutes(10), "coverage must include the reply to the last evicted user message");
    }
}
