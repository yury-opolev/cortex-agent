using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class PromptAssemblerDigestTests
{
    private readonly InMemoryConversationDigestStore digests = new();

    private PromptAssembler Assembler()
    {
        var models = Substitute.For<IModelProvider>();
        models.ContextWindow.Returns(128_000);
        models.DefaultModel.Returns("test-model");
        var imageAging = Substitute.For<IOptionsMonitor<ImageAgingConfig>>();
        imageAging.CurrentValue.Returns(new ImageAgingConfig());
        var builder = new StateSnapshotBuilder(
            [new ClockProjection()], StateTestKit.Options(), new FakeTimeProvider(StateTestKit.Now), NullLogger<StateSnapshotBuilder>.Instance);
        return new PromptAssembler(
            () => "You are a test.",
            models,
            imageAging,
            NullLogger<PromptAssembler>.Instance,
            ownerClock: StateTestKit.Clock(),
            stateSnapshots: builder,
            digests: this.digests);
    }

    private static AgentSession Session()
    {
        var session = new AgentSession("conv-1");
        session.AddMessage(new LlmMessage { Role = "user", Content = "q", Timestamp = StateTestKit.Now });
        session.AddMessage(new LlmMessage { Role = "assistant", Content = "a", Timestamp = StateTestKit.Now });
        return session;
    }

    [Fact]
    public async Task BuildPrompt_WithDigest_OrdersSystemDigestWindowTail()
    {
        await this.digests.TryWriteDigestAsync(DigestTestContent.Digest(), 0, CancellationToken.None);
        var session = Session();

        var messages = await this.Assembler().BuildPromptAsync(session, CancellationToken.None);

        Assert.Equal(
            [LlmMessageType.Normal, LlmMessageType.CompactionSummary, LlmMessageType.Normal, LlmMessageType.Normal, LlmMessageType.StateTail],
            messages.Select(m => m.MessageType));
        Assert.Equal("system", messages[0].Role);
        Assert.Equal(DigestRenderer.Render(DigestTestContent.Digest(), StateTestKit.Paris).Content, messages[1].Content);
        Assert.Equal(2, session.GetHistory().Count);
    }

    [Fact]
    public async Task BuildPrompt_SessionThatDoesNotReadDigests_GetsNone()
    {
        await this.digests.TryWriteDigestAsync(DigestTestContent.Digest(), 0, CancellationToken.None);
        var session = new AgentSession("conv-1") { ReadsDigest = false };
        session.AddMessage(new LlmMessage { Role = "user", Content = "q", Timestamp = StateTestKit.Now });

        var messages = await this.Assembler().BuildPromptAsync(session, CancellationToken.None);

        Assert.DoesNotContain(messages, m => m.MessageType == LlmMessageType.CompactionSummary);
    }

    [Fact]
    public async Task BuildPrompt_NoDigest_InsertsNothing()
    {
        var session = Session();

        var messages = await this.Assembler().BuildPromptAsync(session, CancellationToken.None);

        Assert.DoesNotContain(messages, m => m.MessageType == LlmMessageType.CompactionSummary);
    }
}
