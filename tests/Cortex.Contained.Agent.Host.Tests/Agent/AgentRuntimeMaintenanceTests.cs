using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Tests.Agent.Context;
using Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

public sealed class AgentRuntimeMaintenanceTests
{
    private readonly AgentSessionStore sessions = ContextRuntimeHarness.Sessions();
    private readonly InMemoryConversationDigestStore digests = new();
    private readonly AgentMessageChannel channel = new();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();

    public AgentRuntimeMaintenanceTests() =>
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmCompletionResult { Success = true, Content = DigestTestContent.Valid });

    private AgentRuntime Runtime() => ContextRuntimeHarness.Create(this.llm, this.sessions, this.channel, digests: this.digests);

    private AgentSession Prepopulated(string conversationId, int turns)
    {
        var session = this.sessions.GetOrCreate(conversationId);
        for (var i = 0; i < turns; i++)
        {
            session.AddMessage(new LlmMessage { Role = "user", Content = $"u{i}" });
            session.AddMessage(new LlmMessage { Role = "assistant", Content = $"a{i}" });
        }

        return session;
    }

    [Fact]
    public void ListIdleConversations_ReturnsSessionsIdleSinceTheCutoff_InIdOrder()
    {
        this.Prepopulated("conv-b", 1);
        this.Prepopulated("conv-a", 1);
        var runtime = this.Runtime();

        Assert.Equal(["conv-a", "conv-b"], runtime.ListIdleConversations(DateTimeOffset.UtcNow.AddMinutes(1)));
        Assert.Empty(runtime.ListIdleConversations(DateTimeOffset.UtcNow.AddHours(-1)));
    }

    [Fact]
    public async Task CompactForMaintenance_IdleSession_WritesTheDigest()
    {
        this.Prepopulated("conv-1", 8);
        var runtime = this.Runtime();

        Assert.Equal(8, runtime.CountEvictableMessages("conv-1"));
        Assert.Equal(MaintenanceCompactionOutcome.Merged, await runtime.CompactForMaintenanceAsync("conv-1", 8, CancellationToken.None));
        Assert.NotNull(await this.digests.GetDigestAsync("conv-1", CancellationToken.None));
    }

    [Fact]
    public async Task CompactForMaintenance_UnknownConversation_IsNoSession()
    {
        Assert.Equal(0, this.Runtime().CountEvictableMessages("nope"));
        Assert.Equal(MaintenanceCompactionOutcome.NoSession, await this.Runtime().CompactForMaintenanceAsync("nope", 8, CancellationToken.None));
    }

    [Fact]
    public async Task CompactForMaintenance_PendingMessage_IsBusy()
    {
        var session = this.Prepopulated("conv-1", 8);
        session.EnqueuePending(ContextRuntimeHarness.UserMessage("conv-1", "are you there?"));

        Assert.Equal(MaintenanceCompactionOutcome.Busy, await this.Runtime().CompactForMaintenanceAsync("conv-1", 8, CancellationToken.None));
        await this.llm.DidNotReceiveWithAnyArgs().CompleteAsync(default!, default);
    }
}
