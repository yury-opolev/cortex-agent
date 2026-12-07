using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Tests.Agent.Context;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.WorkingMemory;

public sealed class WorkingMemoryRuntimeTests
{
    private readonly IWorkingMemoryRuntime workingMemory = Substitute.For<IWorkingMemoryRuntime>();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly List<LlmCompletionRequest> requests = [];
    private WorkingMemoryOptions options = WorkingMemoryTestKit.MindOptions();

    public WorkingMemoryRuntimeTests()
    {
        this.workingMemory.Options.Returns(_ => this.options);
        this.workingMemory.IsPrivateChannel(Arg.Any<string?>()).Returns(call => this.options.IsPrivateChannel(call.Arg<string?>()));
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (this.requests)
                {
                    this.requests.Add(call.Arg<LlmCompletionRequest>());
                }

                return ContextRuntimeHarness.Reply("ok");
            });
    }

    private async Task RunTurnAsync(AgentMessage message)
    {
        var channel = new AgentMessageChannel();
        var runtime = ContextRuntimeHarness.Create(this.llm, ContextRuntimeHarness.Sessions(), channel, workingMemory: this.workingMemory);
        await runtime.StartProcessingAsync(CancellationToken.None);
        try
        {
            Assert.True(channel.TryEnqueue(message));
            await ContextRuntimeHarness.WaitUntilAsync(() => { lock (this.requests) { return this.requests.Count > 0; } }, "the turn never called the model");
            await ContextRuntimeHarness.WaitUntilAsync(() => runtime.TurnsInFlight == 0, "the turn never finished");
        }
        finally
        {
            await runtime.StopProcessingAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task OwnerTurnInAPrivateChannel_EnqueuesOneContentFreeTrigger()
    {
        var message = ContextRuntimeHarness.UserMessage("webchat-default", "leg press done");

        await this.RunTurnAsync(message);

        this.workingMemory.Received(1).OnTurnCompleted(Arg.Is<WorkingMemoryTrigger>(t =>
            t.ConversationId == "webchat-default" && t.ChannelId == "webchat-default" && t.CorrelationId == message.CorrelationId));
    }

    [Fact]
    public async Task GuildTurn_EnqueuesNothing()
    {
        var message = ContextRuntimeHarness.UserMessage("discord-guild", "hello all") with { ChannelId = "discord-guild" };

        await this.RunTurnAsync(message);

        this.workingMemory.DidNotReceiveWithAnyArgs().OnTurnCompleted(default!);
    }

    [Fact]
    public async Task CompletionOfASubagentStartedInTheGuild_EnqueuesNothing()
    {
        var message = new AgentMessage
        {
            ConversationId = "discord-dm",
            ChannelId = "discord-dm",
            Text = "[subagent sa-1 finished]",
            Source = AgentMessageSource.SubagentCompletion,
            SubagentTaskId = "sa-1",
            OriginChannelId = "discord-guild",
        };

        await this.RunTurnAsync(message);

        this.workingMemory.DidNotReceiveWithAnyArgs().OnTurnCompleted(default!);
    }

    [Fact]
    public async Task RepointedGuildCompletionArrivingMidTurn_IsNotInjectedIntoThePrivateTurn_AndRunsAsItsOwnTurnWithoutATrigger()
    {
        var (seen, owner) = await this.MidTurnCompletionAsync("discord-guild", expectedCalls: 3);

        Assert.DoesNotContain(seen[1].Messages, m => (m.Content ?? string.Empty).Contains("guild-derived result", StringComparison.Ordinal));
        Assert.Contains(seen[2].Messages, m => (m.Content ?? string.Empty).Contains("guild-derived result", StringComparison.Ordinal));
        this.workingMemory.Received(1).OnTurnCompleted(Arg.Is<WorkingMemoryTrigger>(t => t.CorrelationId == owner.CorrelationId));
        this.workingMemory.ReceivedWithAnyArgs(1).OnTurnCompleted(default!);
    }

    [Fact]
    public async Task RepointedPrivateCompletionArrivingMidTurn_IsStillInjectedIntoTheRunningTurn()
    {
        var (seen, _) = await this.MidTurnCompletionAsync("discord-dm", expectedCalls: 2);

        Assert.Equal(2, seen.Count);
        Assert.Contains(seen[1].Messages, m => (m.Content ?? string.Empty).Contains("guild-derived result", StringComparison.Ordinal));
    }

    // A private turn blocked in a tool while a subagent completion re-pointed here (originally started in
    // <originChannelId>) arrives; returns the model requests seen once the turn(s) finished.
    private async Task<(List<LlmCompletionRequest> Seen, AgentMessage Owner)> MidTurnCompletionAsync(string originChannelId, int expectedCalls)
    {
        const string completionText = "[subagent sa-1 finished] guild-derived result";
        var entered = new ManualResetEventSlim(false);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = Substitute.For<IAgentTool>();
        gate.Name.Returns("wait_gate");
        gate.Description.Returns("Blocks until the test releases it");
        gate.ParametersSchema.Returns("""{"type":"object","properties":{}}""");
        gate.ExecuteAsync(Arg.Any<string>(), Arg.Any<ToolExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                entered.Set();
                await release.Task.ConfigureAwait(false);
                return new AgentToolResult { Success = true, Content = "released" };
            });
        var calls = 0;
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (this.requests)
                {
                    this.requests.Add(call.Arg<LlmCompletionRequest>());
                }

                return Interlocked.Increment(ref calls) == 1 ? ContextRuntimeHarness.ToolCall("wait_gate") : ContextRuntimeHarness.Reply("ok");
            });
        var channel = new AgentMessageChannel();
        var owner = ContextRuntimeHarness.UserMessage("discord-dm", "start") with { ChannelId = "discord-dm" };
        var runtime = ContextRuntimeHarness.Create(this.llm, ContextRuntimeHarness.Sessions(), channel, tools: [gate], workingMemory: this.workingMemory);
        await runtime.StartProcessingAsync(CancellationToken.None);
        try
        {
            Assert.True(channel.TryEnqueue(owner));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "the gate tool never started");

            Assert.True(channel.TryEnqueue(new AgentMessage
            {
                ConversationId = "discord-dm",
                ChannelId = "discord-dm",
                Text = completionText,
                Source = AgentMessageSource.SubagentCompletion,
                SubagentTaskId = "sa-1",
                OriginChannelId = originChannelId,
            }));
            var session = runtime.GetOrCreateSessionForTest("discord-dm");
            await ContextRuntimeHarness.WaitUntilAsync(() => session.PendingMessageCount > 0, "the completion never reached the session queue");

            release.SetResult();
            await ContextRuntimeHarness.WaitUntilAsync(() => Volatile.Read(ref calls) == expectedCalls && runtime.TurnsInFlight == 0, "the turn(s) never finished");
        }
        finally
        {
            release.TrySetResult();
            await runtime.StopProcessingAsync(CancellationToken.None);
        }

        lock (this.requests)
        {
            return ([.. this.requests], owner);
        }
    }

    [Fact]
    public async Task PartAOff_EnqueuesNothing()
    {
        this.options = WorkingMemoryTestKit.MindOptions(o => o.Enabled = false);

        await this.RunTurnAsync(ContextRuntimeHarness.UserMessage("webchat-default", "hi"));

        this.workingMemory.DidNotReceiveWithAnyArgs().OnTurnCompleted(default!);
    }

    [Theory]
    [InlineData(true, "1h")]
    [InlineData(false, null)]
    public async Task LongCacheTtl_SetsTheOneHourCacheOnTurnRequests(bool on, string? expected)
    {
        this.options = WorkingMemoryTestKit.MindOptions(o => o.LongCacheTtl = on);

        await this.RunTurnAsync(ContextRuntimeHarness.UserMessage("webchat-default", "hi"));

        lock (this.requests)
        {
            Assert.Equal(expected, this.requests[0].PromptCacheTtl);
        }
    }

    [Theory]
    [InlineData("webchat-default", 1)]
    [InlineData("discord-voice-default", 1)]
    [InlineData("discord-guild", 0)]
    public async Task ResetSessionAsync_ClearsWorkingMemoryOnlyForPrivateChannels(string channelId, int clears)
    {
        var runtime = ContextRuntimeHarness.Create(this.llm, ContextRuntimeHarness.Sessions(), new AgentMessageChannel(), workingMemory: this.workingMemory);

        await runtime.ResetSessionAsync(channelId, CancellationToken.None);

        await this.workingMemory.Received(clears).ClearAsync("reset", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResetAllSessionsAsync_ClearsWorkingMemory()
    {
        var runtime = ContextRuntimeHarness.Create(this.llm, ContextRuntimeHarness.Sessions(), new AgentMessageChannel(), workingMemory: this.workingMemory);

        await runtime.ResetAllSessionsAsync(CancellationToken.None);

        await this.workingMemory.Received(1).ClearAsync("reset_all", Arg.Any<CancellationToken>());
    }
}
