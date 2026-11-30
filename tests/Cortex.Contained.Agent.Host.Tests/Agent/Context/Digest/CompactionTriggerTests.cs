using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Agent.Context.Digest;
using Cortex.Contained.Agent.Host.Tools;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

public sealed class CompactionTriggerTests
{
    private readonly AgentSessionStore sessions = ContextRuntimeHarness.Sessions();
    private readonly InMemoryConversationDigestStore digests = new();
    private readonly AgentMessageChannel channel = new();
    private readonly List<IReadOnlyList<LlmMessage>> requests = [];
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private int calls;

    public CompactionTriggerTests() =>
        this.llm.CompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new LlmCompletionResult { Success = true, Content = DigestTestContent.Valid });

    private void Stream(Func<int, IAsyncEnumerable<LlmStreamChunk>> byCall) =>
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (this.requests)
                {
                    this.requests.Add(call.Arg<LlmCompletionRequest>().Messages);
                }

                return byCall(Interlocked.Increment(ref this.calls));
            });

    private AgentSession Prepopulated(int turns)
    {
        var session = this.sessions.GetOrCreate("conv-1");
        for (var i = 0; i < turns; i++)
        {
            session.AddMessage(new LlmMessage { Role = "user", Content = $"u{i}" });
            session.AddMessage(new LlmMessage { Role = "assistant", Content = $"a{i}" });
        }

        return session;
    }

    private async Task RunTurnAsync(AgentRuntime runtime, string text)
    {
        await runtime.StartProcessingAsync(CancellationToken.None);
        try
        {
            Assert.True(this.channel.TryEnqueue(ContextRuntimeHarness.UserMessage("conv-1", text)));
            await ContextRuntimeHarness.WaitUntilAsync(
                () => this.sessions.GetOrCreate("conv-1").GetHistory().Any(m => m is { Role: "assistant", Content: "done" }),
                "turn never finished");
        }
        finally
        {
            await runtime.StopProcessingAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task IdleCompaction_BeforeTheNewMessage_WritesTheDigestAndPromptsWithIt()
    {
        this.Stream(_ => ContextRuntimeHarness.Reply("done"));
        var session = this.Prepopulated(6);
        session.NeedsIdleCompaction = true;

        await this.RunTurnAsync(ContextRuntimeHarness.Create(this.llm, this.sessions, this.channel, digests: this.digests), "hello again");

        Assert.NotNull(await this.digests.GetDigestAsync("conv-1", CancellationToken.None));
        Assert.Equal(LlmMessageType.CompactionSummary, this.requests[0][1].MessageType);
    }

    [Fact]
    public async Task ToolLoopCompaction_OverThreshold_WritesTheDigest()
    {
        this.Stream(n => n == 1 ? ContextRuntimeHarness.ToolCall("noop", promptTokens: 200_000) : ContextRuntimeHarness.Reply("done"));
        this.Prepopulated(6);
        var runtime = ContextRuntimeHarness.Create(this.llm, this.sessions, this.channel, tools: [new NoopTool()], digests: this.digests);

        await this.RunTurnAsync(runtime, "go");

        Assert.Equal(DigestSources.Merge, (await this.digests.GetDigestAsync("conv-1", CancellationToken.None))!.Source);
        Assert.Equal(LlmMessageType.CompactionSummary, this.requests[^1][1].MessageType);
    }

    private sealed class NoopTool : IAgentTool
    {
        public string Name => "noop";

        public string Description => "Does nothing.";

        public string ParametersSchema => """{"type":"object","properties":{}}""";

        public Task<AgentToolResult> ExecuteAsync(string argumentsJson, ToolExecutionContext context, CancellationToken cancellationToken) =>
            Task.FromResult(AgentToolResult.Ok("ok"));
    }
}
