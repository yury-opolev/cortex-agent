using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Tests.Agent.Context;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

/// <summary>The runtime's busy signals for the nightly consolidation (plan decisions C4/C5).</summary>
public sealed class AgentRuntimeActivityTests
{
    private readonly AgentSessionStore sessions = ContextRuntimeHarness.Sessions();
    private readonly AgentMessageChannel channel = new();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();

    private static async IAsyncEnumerable<LlmStreamChunk> Blocked(Task gate)
    {
        await gate;
        await foreach (var chunk in ContextRuntimeHarness.Reply("done"))
        {
            yield return chunk;
        }
    }

    [Fact]
    public async Task ATurn_CountsAsInFlight_AndTheArrivalCallbackFires()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>()).Returns(_ => Blocked(gate.Task));
        var runtime = ContextRuntimeHarness.Create(this.llm, this.sessions, this.channel);
        var arrived = 0;
        runtime.SetMessageArrivedCallback(() => Interlocked.Increment(ref arrived));

        await runtime.StartProcessingAsync(CancellationToken.None);
        try
        {
            Assert.True(this.channel.TryEnqueue(ContextRuntimeHarness.UserMessage("conv-1", "hi")));
            await ContextRuntimeHarness.WaitUntilAsync(() => runtime.TurnsInFlight == 1, "the turn never started");
            Assert.Equal(1, Volatile.Read(ref arrived));

            gate.SetResult();
            await ContextRuntimeHarness.WaitUntilAsync(() => runtime.TurnsInFlight == 0, "the turn never ended");
        }
        finally
        {
            await runtime.StopProcessingAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void PendingMessages_SumsTheSessionQueues()
    {
        var runtime = ContextRuntimeHarness.Create(this.llm, this.sessions, this.channel);

        this.sessions.GetOrCreate("conv-1").EnqueuePending(ContextRuntimeHarness.UserMessage("conv-1", "a"));
        this.sessions.GetOrCreate("conv-2").EnqueuePending(ContextRuntimeHarness.UserMessage("conv-2", "b"));

        Assert.Equal(2, runtime.PendingMessages);
    }

    [Fact]
    public void LastVoiceActivity_OnlyCountsVoiceConversations()
    {
        var runtime = ContextRuntimeHarness.Create(this.llm, this.sessions, this.channel);
        this.sessions.GetOrCreate("webchat-default").AddMessage(new LlmMessage { Role = "user", Content = "typed" });
        Assert.Null(runtime.LastVoiceActivityAt);

        this.sessions.GetOrCreate("voice-default").AddMessage(new LlmMessage { Role = "user", Content = "spoken" });

        Assert.NotNull(runtime.LastVoiceActivityAt);
    }
}
