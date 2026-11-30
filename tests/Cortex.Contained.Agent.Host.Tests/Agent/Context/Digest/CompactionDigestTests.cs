using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class CompactionDigestTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly InMemoryConversationDigestStore digests = new();

    public CompactionDigestTests() => this.Answer(DigestTestContent.Valid);

    private void Answer(string? content, bool success = true) =>
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmCompletionResult { Success = success, Content = content });

    private CompactionOrchestrator Orchestrator(int contextWindow = 128_000, IConversationDigestStore? store = null)
    {
        var models = Substitute.For<IModelProvider>();
        models.ContextWindow.Returns(contextWindow);
        models.DefaultModel.Returns("test-model");
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());
        return new CompactionOrchestrator(
            this.llm,
            models,
            imageAging,
            NullLogger<CompactionOrchestrator>.Instance,
            digests: store ?? this.digests,
            ownerClock: new OwnerClock(new FakeTimeProvider(T0.AddHours(1)), TimeZoneInfo.Utc));
    }

    private static AgentSession Session(int turns, int chars = 10)
    {
        var session = new AgentSession("conv-1");
        AddTurns(session, 0, turns, chars);
        return session;
    }

    private static void AddTurns(AgentSession session, int first, int count, int chars = 10)
    {
        for (var i = first; i < first + count; i++)
        {
            session.AddMessage(new LlmMessage { Role = "user", Content = $"u{i} " + new string('x', chars), Timestamp = T0.AddMinutes(2 * i) });
            session.AddMessage(new LlmMessage { Role = "assistant", Content = $"a{i}", Timestamp = T0.AddMinutes((2 * i) + 1) });
        }
    }

    [Fact]
    public async Task Compact_MergeSucceeds_StoresVersionOneAndKeepsTheRecentWindow()
    {
        var session = Session(6);

        await this.Orchestrator().CompactConversationAsync(session, CancellationToken.None);

        var digest = await this.digests.GetDigestAsync("conv-1", CancellationToken.None);
        Assert.NotNull(digest);
        Assert.Equal(1, digest.Version);
        Assert.Equal(DigestSources.Merge, digest.Source);
        Assert.Equal(DigestTestContent.Valid, digest.Content);
        Assert.Equal(4, digest.MessageCount);
        Assert.Equal(T0, digest.CoversFromTs);
        Assert.Equal(T0.AddMinutes(3), digest.CoversThroughTs);
        var history = session.GetHistory();
        Assert.Equal(8, history.Count);
        Assert.StartsWith("u2", history[0].Content, StringComparison.Ordinal);
        Assert.DoesNotContain(history, m => m.MessageType == LlmMessageType.CompactionSummary);
    }

    [Fact]
    public async Task Compact_SecondTime_MergesIntoThePreviousDigest()
    {
        var session = Session(6);
        var orchestrator = this.Orchestrator();
        await orchestrator.CompactConversationAsync(session, CancellationToken.None);
        AddTurns(session, 6, 2);

        await orchestrator.CompactConversationAsync(session, CancellationToken.None);

        var digest = await this.digests.GetDigestAsync("conv-1", CancellationToken.None);
        Assert.Equal(2, digest!.Version);
        Assert.Equal(8, digest.MessageCount);
        Assert.Equal(T0, digest.CoversFromTs);
        await this.llm.Received(1).CompleteAsync(
            Arg.Is<LlmCompletionRequest>(r => r.Messages[1].Content!.StartsWith("<previous_digest>\n" + DigestTestContent.Valid, StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Compact_InvalidOutput_FallsBack_KeepsPreviousContentAndRecordsAGap()
    {
        var session = Session(6);
        var orchestrator = this.Orchestrator();
        await orchestrator.CompactConversationAsync(session, CancellationToken.None);
        AddTurns(session, 6, 2);
        this.Answer("no headings at all");

        await orchestrator.CompactConversationAsync(session, CancellationToken.None);

        var digest = await this.digests.GetDigestAsync("conv-1", CancellationToken.None);
        Assert.Equal(2, digest!.Version);
        Assert.Equal(DigestSources.Fallback, digest.Source);
        Assert.Equal(DigestTestContent.Valid, digest.Content);
        var gap = Assert.Single(digest.Gaps);
        Assert.Equal("merge_failed", gap.Reason);
        Assert.Equal(4, gap.Count);
        Assert.Equal(8, session.GetHistory().Count);
    }

    [Fact]
    public async Task Compact_LlmThrows_FallsBackWithAnEmptyDigest()
    {
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<LlmCompletionResult>(new HttpRequestException("down")));
        var session = Session(6);

        await this.Orchestrator().CompactConversationAsync(session, CancellationToken.None);

        var digest = await this.digests.GetDigestAsync("conv-1", CancellationToken.None);
        Assert.Equal(DigestSources.Fallback, digest!.Source);
        Assert.Equal(string.Empty, digest.Content);
        Assert.Equal(8, session.GetHistory().Count);
    }

    [Fact]
    public async Task Compact_VersionConflict_LeavesHistoryUntouched()
    {
        var store = Substitute.For<IConversationDigestStore>();
        store.GetDigestAsync("conv-1", Arg.Any<CancellationToken>()).Returns((ConversationDigest?)null);
        store.TryWriteDigestAsync(Arg.Any<ConversationDigest>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(false);
        var session = Session(6);

        await this.Orchestrator(store: store).CompactConversationAsync(session, CancellationToken.None);

        Assert.Equal(12, session.GetHistory().Count);
    }

    [Fact]
    public async Task Compact_StoreFails_LeavesHistoryUntouched()
    {
        var store = Substitute.For<IConversationDigestStore>();
        store.GetDigestAsync("conv-1", Arg.Any<CancellationToken>()).Returns((ConversationDigest?)null);
        store.TryWriteDigestAsync(Arg.Any<ConversationDigest>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new InvalidOperationException("disk")));
        var session = Session(6);

        await this.Orchestrator(store: store).CompactConversationAsync(session, CancellationToken.None);

        Assert.Equal(12, session.GetHistory().Count);
    }

    [Fact]
    public async Task Compact_NoTurnsBeyondTheWindow_DoesNothing()
    {
        var session = Session(4);

        await this.Orchestrator().CompactConversationAsync(session, CancellationToken.None);

        Assert.Equal(8, session.GetHistory().Count);
        Assert.Null(await this.digests.GetDigestAsync("conv-1", CancellationToken.None));
        await this.llm.DidNotReceiveWithAnyArgs().CompleteAsync(default!, default);
    }

    [Fact]
    public async Task Emergency_StripSufficient_MakesNoLlmCall()
    {
        var session = Session(6);

        await this.Orchestrator().EmergencyCompactAsync(session, CancellationToken.None);

        await this.llm.DidNotReceiveWithAnyArgs().CompleteAsync(default!, default);
        Assert.Equal(12, session.GetHistory().Count);
    }

    [Fact]
    public async Task Emergency_StillTooLargeAndMergeFails_StillShrinks()
    {
        this.Answer(null, success: false);
        var session = Session(6, chars: 2000);

        await this.Orchestrator(contextWindow: 1000).EmergencyCompactAsync(session, CancellationToken.None);

        Assert.Equal(2, session.GetHistory().Count);
        Assert.Equal(DigestSources.Fallback, (await this.digests.GetDigestAsync("conv-1", CancellationToken.None))!.Source);
    }
}
