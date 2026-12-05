using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Tests.Agent.Context;
using Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.WorkingMemory;

public sealed class RecentWindowCompactionTests
{
    private readonly IWorkingMemoryRuntime workingMemory = Substitute.For<IWorkingMemoryRuntime>();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly InMemoryConversationDigestStore digests = new();
    private WorkingMemoryOptions options = WorkingMemoryTestKit.MindOptions(o =>
    {
        o.Enabled = false;
        o.CompactWindow = true;
        o.RecentWindowTokens = 2_000;
    });

    public RecentWindowCompactionTests()
    {
        this.workingMemory.Options.Returns(_ => this.options);
        this.workingMemory.IsPrivateChannel(Arg.Any<string?>()).Returns(call => this.options.IsPrivateChannel(call.Arg<string?>()));
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmCompletionResult { Success = true, Content = DigestTestContent.Valid });
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => ContextRuntimeHarness.Reply("ok"));
    }

    private AgentRuntime Runtime(AgentMessageChannel? channel = null) =>
        ContextRuntimeHarness.Create(this.llm, ContextRuntimeHarness.Sessions(), channel ?? new AgentMessageChannel(), digests: this.digests, workingMemory: this.workingMemory);

    private static void Fill(AgentSession session, int pairs = 10)
    {
        for (var i = 0; i < pairs; i++)
        {
            var at = DateTimeOffset.UtcNow.AddMinutes(-60 + i);
            session.AddMessage(new LlmMessage { Role = "user", Content = "question " + i + " " + new string('q', 2_000), Timestamp = at });
            session.AddMessage(new LlmMessage { Role = "assistant", Content = "answer " + i + " " + new string('a', 2_000), Timestamp = at });
        }
    }

    [Fact]
    public async Task OverBudget_CompactsAndKeepsTheRecentUserTurnsVerbatim()
    {
        var runtime = this.Runtime();
        var session = runtime.GetOrCreateSessionForTest("webchat-default");
        Fill(session);

        var outcome = await runtime.CompactRecentWindowAsync(session, CancellationToken.None);

        Assert.Equal(MaintenanceCompactionOutcome.Merged, outcome);
        Assert.Equal(4, session.GetHistory().Count(m => m.Role == "user"));
        Assert.NotNull(await this.digests.GetDigestAsync("webchat-default", CancellationToken.None));
    }

    [Fact]
    public async Task PartBOff_DoesNothing()
    {
        this.options = WorkingMemoryTestKit.MindOptions(o => o.CompactWindow = false);
        var runtime = this.Runtime();
        var session = runtime.GetOrCreateSessionForTest("webchat-default");
        Fill(session);

        Assert.Null(await runtime.CompactRecentWindowAsync(session, CancellationToken.None));
        await this.llm.DidNotReceiveWithAnyArgs().CompleteAsync(default!, default);
    }

    [Fact]
    public async Task UnderBudget_DoesNothing()
    {
        var runtime = this.Runtime();
        var session = runtime.GetOrCreateSessionForTest("webchat-default");
        Fill(session, pairs: 1);

        Assert.Null(await runtime.CompactRecentWindowAsync(session, CancellationToken.None));
    }

    [Fact]
    public async Task PartAOn_PendingUpdate_WaitsForItThenCompacts()
    {
        this.options = WorkingMemoryTestKit.MindOptions(o => { o.CompactWindow = true; o.RecentWindowTokens = 2_000; });
        this.workingMemory.HasPendingUpdates.Returns(true);
        this.workingMemory.WaitForIdleAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(true);
        var runtime = this.Runtime();
        var session = runtime.GetOrCreateSessionForTest("webchat-default");
        Fill(session);

        Assert.Equal(MaintenanceCompactionOutcome.Merged, await runtime.CompactRecentWindowAsync(session, CancellationToken.None));
        await this.workingMemory.Received(1).WaitForIdleAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PartAOn_UpdateNeverFinishes_DefersToTheNextTurn()
    {
        this.options = WorkingMemoryTestKit.MindOptions(o => { o.CompactWindow = true; o.RecentWindowTokens = 2_000; });
        this.workingMemory.HasPendingUpdates.Returns(true);
        this.workingMemory.WaitForIdleAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(false);
        var runtime = this.Runtime();
        var session = runtime.GetOrCreateSessionForTest("webchat-default");
        Fill(session);

        Assert.Null(await runtime.CompactRecentWindowAsync(session, CancellationToken.None));
        await this.llm.DidNotReceiveWithAnyArgs().CompleteAsync(default!, default);
    }

    [Fact]
    public async Task MessageWaitingOnTheLane_DoesNothing()
    {
        var runtime = this.Runtime();
        var session = runtime.GetOrCreateSessionForTest("webchat-default");
        Fill(session);
        session.EnqueuePending(ContextRuntimeHarness.UserMessage("webchat-default", "next"));

        Assert.Null(await runtime.CompactRecentWindowAsync(session, CancellationToken.None));
    }

    [Fact]
    public async Task AfterAReply_TheLaneCompactsTheConversation()
    {
        var channel = new AgentMessageChannel();
        var runtime = this.Runtime(channel);
        Fill(runtime.GetOrCreateSessionForTest("webchat-default"));
        await runtime.StartProcessingAsync(CancellationToken.None);
        try
        {
            Assert.True(channel.TryEnqueue(ContextRuntimeHarness.UserMessage("webchat-default", "one more")));

            await ContextRuntimeHarness.WaitUntilAsync(
                () => this.digests.GetDigestAsync("webchat-default", CancellationToken.None).GetAwaiter().GetResult() is not null,
                "the conversation was never compacted after the reply");
        }
        finally
        {
            await runtime.StopProcessingAsync(CancellationToken.None);
        }
    }
}
