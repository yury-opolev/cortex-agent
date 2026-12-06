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
        var kept = session.GetHistory().Count(m => m.Role == "user");
        Assert.InRange(kept, 1, 4);
        Assert.True(TokenEstimator.EstimateTokens(session.GetHistory()) <= this.options.RecentWindowTokens, "the cut must land at or below the soft budget");
        Assert.NotNull(await this.digests.GetDigestAsync("webchat-default", CancellationToken.None));
    }

    [Fact]
    public async Task FourLargeRecentTurns_CompactOnceWellBelowTheBudget_AndTheNextTurnDoesNotMergeAgain()
    {
        var runtime = this.Runtime();
        var session = runtime.GetOrCreateSessionForTest("webchat-default");
        FillLarge(session, pairs: 4);

        var first = await runtime.CompactRecentWindowAsync(session, CancellationToken.None);

        Assert.Equal(MaintenanceCompactionOutcome.Merged, first);
        Assert.Equal(1, session.GetHistory().Count(m => m.Role == "user"));
        await this.llm.Received(1).CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>());

        FillLarge(session, pairs: 1);
        var second = await runtime.CompactRecentWindowAsync(session, CancellationToken.None);

        Assert.NotEqual(MaintenanceCompactionOutcome.Merged, second);
        await this.llm.Received(1).CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SmallEvictablePart_BelowHalfTheBudget_DoesNotTriggerAMerge()
    {
        var runtime = this.Runtime();
        var session = runtime.GetOrCreateSessionForTest("webchat-default");
        // Four turns of ~330 tokens: 1,300 in total (under the 2,000 budget) plus a big newest turn pushes it over.
        for (var i = 0; i < 2; i++)
        {
            session.AddMessage(new LlmMessage { Role = "user", Content = "q" + i + new string('q', 600), Timestamp = DateTimeOffset.UtcNow });
            session.AddMessage(new LlmMessage { Role = "assistant", Content = "a" + i + new string('a', 600), Timestamp = DateTimeOffset.UtcNow });
        }

        session.AddMessage(new LlmMessage { Role = "user", Content = "big " + new string('b', 6_000), Timestamp = DateTimeOffset.UtcNow });
        session.AddMessage(new LlmMessage { Role = "assistant", Content = "ok", Timestamp = DateTimeOffset.UtcNow });

        var outcome = await runtime.CompactRecentWindowAsync(session, CancellationToken.None);

        Assert.NotEqual(MaintenanceCompactionOutcome.Merged, outcome);
        await this.llm.DidNotReceiveWithAnyArgs().CompleteAsync(default!, default);
    }

    private static void FillLarge(AgentSession session, int pairs)
    {
        for (var i = 0; i < pairs; i++)
        {
            var at = DateTimeOffset.UtcNow;
            session.AddMessage(new LlmMessage { Role = "user", Content = "question " + i + " " + new string('q', 3_000), Timestamp = at });
            session.AddMessage(new LlmMessage { Role = "assistant", Content = "answer " + i + " " + new string('a', 3_000), Timestamp = at });
        }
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
    public async Task MessageArrivingRightAfterTheLaneRegisters_IsSeenAndNothingRuns()
    {
        var runtime = this.Runtime();
        var session = runtime.GetOrCreateSessionForTest("webchat-default");
        Fill(session);
        runtime.AfterWindowCompactionRegistered = s => s.EnqueuePending(ContextRuntimeHarness.UserMessage("webchat-default", "arrived in the window"));

        Assert.Null(await runtime.CompactRecentWindowAsync(session, CancellationToken.None));
        await this.llm.DidNotReceiveWithAnyArgs().CompleteAsync(default!, default);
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
