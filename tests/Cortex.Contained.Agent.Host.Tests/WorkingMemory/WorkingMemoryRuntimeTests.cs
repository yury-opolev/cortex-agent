using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Tests.Agent.Context;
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
