using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Cortex.Contained.Contracts.Config;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class CompactionRaceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
    private readonly InMemoryConversationDigestStore digests = new();

    private CompactionOrchestrator Orchestrator(ILlmClient llm, IConversationDigestStore? store = null)
    {
        var models = Substitute.For<IModelProvider>();
        models.ContextWindow.Returns(128_000);
        models.DefaultModel.Returns("m");
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());
        return new CompactionOrchestrator(
            llm, models, imageAging, NullLogger<CompactionOrchestrator>.Instance,
            digests: store ?? this.digests,
            ownerClock: new OwnerClock(new FakeTimeProvider(T0.AddHours(1)), TimeZoneInfo.Utc));
    }

    private static AgentSession Session(string id = "conv-1", bool persists = true)
    {
        var session = new AgentSession(id) { PersistsDigest = persists };
        for (var i = 0; i < 6; i++)
        {
            session.AddMessage(new LlmMessage { Role = "user", Content = $"u{i}", Timestamp = T0.AddMinutes(2 * i) });
            session.AddMessage(new LlmMessage { Role = "assistant", Content = $"a{i}" });
        }

        return session;
    }

    private static ILlmClient LlmThat(Action duringMerge)
    {
        var llm = Substitute.For<ILlmClient>();
        llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                duringMerge();
                return new LlmCompletionResult { Success = true, Content = DigestTestContent.Valid };
            });
        return llm;
    }

    [Fact]
    public async Task Compact_ResetDuringMerge_WritesNoDigestAndKeepsHistoryReset()
    {
        var session = Session();
        var llm = LlmThat(session.ClearHistory);

        await this.Orchestrator(llm).CompactConversationAsync(session, CancellationToken.None);

        Assert.Null(await this.digests.GetDigestAsync("conv-1", CancellationToken.None));
        Assert.Empty(session.GetHistory());
    }

    [Fact]
    public async Task Compact_ResetBetweenWriteAndHistoryUpdate_DeletesTheWrittenDigest()
    {
        var session = Session();
        var store = Substitute.For<IConversationDigestStore>();
        store.GetDigestAsync("conv-1", Arg.Any<CancellationToken>()).Returns((ConversationDigest?)null);
        store.TryWriteDigestAsync(Arg.Any<ConversationDigest>(), 0, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                session.ClearHistory();
                return true;
            });

        await this.Orchestrator(LlmThat(() => { }), store).CompactConversationAsync(session, CancellationToken.None);

        await store.Received(1).DeleteDigestAsync("conv-1", Arg.Any<CancellationToken>());
        Assert.Empty(session.GetHistory());
    }

    [Fact]
    public async Task Compact_PurgeDuringMerge_WritesNoDigest()
    {
        var session = Session();
        var store = Substitute.For<IConversationDigestStore>();
        store.GetDigestAsync("conv-1", Arg.Any<CancellationToken>()).Returns((ConversationDigest?)null);
        var generation = 1L;
        store.ReadPurgeGenerationAsync(Arg.Any<CancellationToken>()).Returns(_ => generation);

        await this.Orchestrator(LlmThat(() => generation = 2), store).CompactConversationAsync(session, CancellationToken.None);

        await store.DidNotReceiveWithAnyArgs().TryWriteDigestAsync(default!, default, default);
        Assert.Equal(12, session.GetHistory().Count);
    }

    [Fact]
    public async Task Compact_GluedDeliveryDuringMerge_IsKept()
    {
        var session = Session();
        var llm = LlmThat(() => session.AppendOrGlueAssistantMessage("late proactive"));

        await this.Orchestrator(llm).CompactConversationAsync(session, CancellationToken.None);

        var history = session.GetHistory();
        Assert.Equal(8, history.Count);
        Assert.Contains("late proactive", history[^1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Compact_NonPersistingSession_NeverTouchesTheDigestStore()
    {
        var session = Session(persists: false);
        var store = Substitute.For<IConversationDigestStore>();
        var llm = Substitute.For<ILlmClient>();

        await this.Orchestrator(llm, store).CompactConversationAsync(session, CancellationToken.None);

        Assert.Empty(store.ReceivedCalls());
        await llm.DidNotReceiveWithAnyArgs().CompleteAsync(default!, default);
        Assert.Equal(12, session.GetHistory().Count);
    }
}
