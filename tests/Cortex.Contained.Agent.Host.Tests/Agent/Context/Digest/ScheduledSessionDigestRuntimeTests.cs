using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class ScheduledSessionDigestRuntimeTests
{
    [Fact]
    public async Task ScheduledTaskRun_NeverReadsOrWritesAConversationDigest()
    {
        var digests = Substitute.For<IConversationDigestStore>();
        digests.GetDigestAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(DigestTestContent.Digest());
        var requests = new List<IReadOnlyList<LlmMessage>>();
        var llm = Substitute.For<ILlmClient>();
        llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (requests)
                {
                    requests.Add(call.Arg<LlmCompletionRequest>().Messages);
                }

                return ContextRuntimeHarness.Reply("checked");
            });
        var channel = new AgentMessageChannel();
        var runtime = ContextRuntimeHarness.Create(llm, ContextRuntimeHarness.Sessions(), channel, digests: digests);
        await runtime.StartProcessingAsync(CancellationToken.None);
        try
        {
            Assert.True(channel.TryEnqueue(new AgentMessage
            {
                ConversationId = "scheduled-t1",
                ChannelId = "webchat-default",
                Text = "Task ID: t1\nInstructions: check the weather",
                Source = AgentMessageSource.ScheduledTask,
                CorrelationId = Guid.NewGuid().ToString("N"),
                Timestamp = DateTimeOffset.UtcNow,
            }));
            await ContextRuntimeHarness.WaitUntilAsync(() => { lock (requests) { return requests.Count > 0; } }, "the scheduled run never called the model");

            lock (requests)
            {
                Assert.DoesNotContain(requests[0], m => m.MessageType == LlmMessageType.CompactionSummary);
            }
        }
        finally
        {
            await runtime.StopProcessingAsync(CancellationToken.None);
        }

        await digests.DidNotReceiveWithAnyArgs().GetDigestAsync(default!, default);
        await digests.DidNotReceiveWithAnyArgs().TryWriteDigestAsync(default!, default, default);
        await digests.DidNotReceiveWithAnyArgs().DeleteDigestAsync(default!, default);
    }
}
