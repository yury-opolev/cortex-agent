using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class DigestLifecycleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
    private readonly AgentSessionStore sessions = ContextRuntimeHarness.Sessions();
    private readonly InMemoryConversationDigestStore digests = new();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();

    public DigestLifecycleTests() =>
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmCompletionResult { Success = true, Content = DigestTestContent.Valid });

    private AgentRuntime Runtime() => ContextRuntimeHarness.Create(this.llm, this.sessions, new AgentMessageChannel(), digests: this.digests);

    private static HubChatMessage Chat(int minute, string role, string text) =>
        new() { MessageId = minute.ToString(System.Globalization.CultureInfo.InvariantCulture), Role = role, Text = text, Timestamp = T0.AddMinutes(minute) };

    [Fact]
    public async Task ResetSession_DeletesTheDigest()
    {
        await this.digests.TryWriteDigestAsync(DigestTestContent.Digest(), 0, CancellationToken.None);

        await this.Runtime().ResetSessionAsync("conv-1", CancellationToken.None);

        Assert.Null(await this.digests.GetDigestAsync("conv-1", CancellationToken.None));
    }

    [Fact]
    public async Task ResetAllSessions_DeletesEveryDigest()
    {
        await this.digests.TryWriteDigestAsync(DigestTestContent.Digest(), 0, CancellationToken.None);
        await this.digests.TryWriteDigestAsync(DigestTestContent.Digest(conversationId: "conv-2", channelId: "conv-2"), 0, CancellationToken.None);

        await this.Runtime().ResetAllSessionsAsync(CancellationToken.None);

        Assert.Null(await this.digests.GetDigestAsync("conv-2", CancellationToken.None));
    }

    [Fact]
    public async Task TransferSession_LeavesTheTargetDigestUnchanged()
    {
        await this.digests.TryWriteDigestAsync(DigestTestContent.Digest(), 0, CancellationToken.None);

        await this.Runtime().TransferSessionAsync("conv-1", [new LlmMessage { Role = "user", Content = "seed", MessageType = LlmMessageType.CompactionSummary }], CancellationToken.None);

        Assert.Equal(1, (await this.digests.GetDigestAsync("conv-1", CancellationToken.None))!.Version);
    }

    [Fact]
    public async Task SeedHistory_DropsMessagesTheDigestAlreadyCovers()
    {
        await this.digests.TryWriteDigestAsync(DigestTestContent.Digest(through: T0.AddMinutes(5)), 0, CancellationToken.None);

        await this.Runtime().SeedHistoryAsync(
            "conv-1",
            [Chat(1, "user", "old q"), Chat(2, "assistant", "old a"), Chat(6, "user", "new q"), Chat(7, "assistant", "new a")],
            CancellationToken.None);

        Assert.Equal(["new q", "new a"], this.sessions.GetOrCreate("conv-1").GetHistory().Select(m => m.Content));
    }

    [Fact]
    public async Task SeedHistory_LargeSeed_CompactsIntoADigest()
    {
        var seed = Enumerable.Range(0, 24).Select(i => Chat(i, i % 2 == 0 ? "user" : "assistant", $"m{i}")).ToArray();

        await this.Runtime().SeedHistoryAsync("conv-seed", seed, CancellationToken.None);

        Assert.NotNull(await this.digests.GetDigestAsync("conv-seed", CancellationToken.None));
        Assert.Equal(8, this.sessions.GetOrCreate("conv-seed").GetHistory().Count);
    }
}
