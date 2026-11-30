using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context;

public sealed class StateTailRuntimeTests
{
    [Fact]
    public async Task UserTurn_RequestEndsWithTheStateTail_AndHistoryNeverHoldsIt()
    {
        var requests = new List<IReadOnlyList<LlmMessage>>();
        var llm = Substitute.For<ILlmClient>();
        llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (requests)
                {
                    requests.Add(call.Arg<LlmCompletionRequest>().Messages);
                }

                return ContextRuntimeHarness.Reply("done");
            });
        var sessions = ContextRuntimeHarness.Sessions();
        var channel = new AgentMessageChannel();
        var runtime = ContextRuntimeHarness.Create(llm, sessions, channel, clock: StateTestKit.Clock(), stateSnapshots: PromptAssemblerStateTailTests.Builder());
        await runtime.StartProcessingAsync(CancellationToken.None);
        try
        {
            Assert.True(channel.TryEnqueue(ContextRuntimeHarness.UserMessage("conv-1", "hello")));
            await ContextRuntimeHarness.WaitUntilAsync(
                () => sessions.GetOrCreateWithIdleCheck("conv-1").GetHistory().Any(m => m is { Role: "assistant", Content: "done" }),
                "turn never finished");

            IReadOnlyList<LlmMessage> request;
            lock (requests)
            {
                request = requests[0];
            }

            Assert.Equal(LlmMessageType.StateTail, request[^1].MessageType);
            Assert.DoesNotContain(sessions.GetOrCreateWithIdleCheck("conv-1").GetHistory(), m => m.MessageType == LlmMessageType.StateTail);
        }
        finally
        {
            await runtime.StopProcessingAsync(CancellationToken.None);
        }
    }
}
