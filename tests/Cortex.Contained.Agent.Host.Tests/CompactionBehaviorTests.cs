using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Tests.Agent.Context;
using Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests;

/// <summary>Manual compaction (<c>CompactChannelAsync</c>, the /compact path) through the real runtime.</summary>
public sealed class CompactionBehaviorTests : IAsyncLifetime
{
    private readonly AgentSessionStore sessions = ContextRuntimeHarness.Sessions();
    private readonly InMemoryConversationDigestStore digests = new();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly AgentRuntime runtime;

    public CompactionBehaviorTests()
    {
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmCompletionResult { Success = true, Content = DigestTestContent.Valid });
        this.runtime = ContextRuntimeHarness.Create(this.llm, this.sessions, new AgentMessageChannel(), digests: this.digests);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await this.runtime.StopProcessingAsync(CancellationToken.None);

    private AgentSession Session(string id, int turns)
    {
        var session = this.sessions.GetOrCreate(id);
        for (var i = 0; i < turns; i++)
        {
            session.AddMessage(new LlmMessage { Role = "user", Content = $"u{i}" });
            session.AddMessage(new LlmMessage { Role = "assistant", Content = $"a{i}" });
        }

        return session;
    }

    [Fact]
    public async Task CompactChannel_AtRest_KeepsTheLastFourTurnsVerbatimAndStoresTheDigest()
    {
        var session = this.Session("conv-at-rest", 6);

        var result = await this.runtime.CompactChannelAsync("conv-at-rest", CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(["u2", "a2", "u3", "a3", "u4", "a4", "u5", "a5"], session.GetHistory().Select(m => m.Content));
        Assert.Equal(1, (await this.digests.GetDigestAsync("conv-at-rest", CancellationToken.None))!.Version);
    }

    [Fact]
    public async Task CompactChannel_MidToolLoop_KeepsTheInFlightToolRound()
    {
        var session = this.Session("conv-mid-tool", 5);
        session.AddMessage(new LlmMessage { Role = "user", Content = "and also search again" });
        session.AddMessage(new LlmMessage { Role = "assistant", ToolCalls = [new LlmToolCall { Id = "call_9", Name = "search", Arguments = "{}" }] });
        session.AddMessage(new LlmMessage { Role = "tool", ToolCallId = "call_9", Content = "result-data" });

        await this.runtime.CompactChannelAsync("conv-mid-tool", CancellationToken.None);

        var history = session.GetHistory();
        Assert.Equal("tool", history[^1].Role);
        Assert.Equal("call_9", history[^2].ToolCalls![0].Id);
        Assert.DoesNotContain(history, m => m.MessageType == LlmMessageType.CompactionSummary);
    }

    [Fact]
    public async Task CompactChannel_TooFewMessages_SessionUntouched()
    {
        var session = this.Session("conv-small", 1);
        session.AddMessage(new LlmMessage { Role = "user", Content = "bye" });

        var result = await this.runtime.CompactChannelAsync("conv-small", CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(3, session.GetHistory().Count);
        await this.llm.DidNotReceive().CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>());
    }
}
