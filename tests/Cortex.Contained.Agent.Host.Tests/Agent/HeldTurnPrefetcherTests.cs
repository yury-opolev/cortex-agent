using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Contracts.Config;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

public sealed class HeldTurnPrefetcherTests
{
    private readonly FakeTimeProvider time = new();
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly List<AgentMessage> queued = [];
    private readonly List<CancellationToken> calls = [];
    private readonly AgentSessionStore sessions = new(new SessionConfig(), new MemorySettingsStore(), NullLogger<AgentSessionStore>.Instance);
    private readonly AgentSession session;
    private readonly HeldTurnPrefetcher prefetcher;

    public HeldTurnPrefetcherTests()
    {
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var token = call.ArgAt<CancellationToken>(1);
            lock (this.calls)
            {
                this.calls.Add(token);
            }

            return Hang(token);
        });
        this.session = this.sessions.GetOrCreate("c");
        this.session.AddMessage(new LlmMessage { Role = "user", Content = "Hi." });
        var hooks = new HeldTurnHooks(
            (s, _, _, _) => Task.FromResult(Request(s.GetHistory())),
            (message, _) =>
            {
                this.queued.Add(message);
                return ValueTask.CompletedTask;
            },
            MaxHistory: 100);
        this.prefetcher = new HeldTurnPrefetcher(this.llm, this.sessions, hooks, this.time, NullLogger.Instance);
    }

    [Fact]
    public async Task HoldAndDiscard_QueueNothing_ARelease_IsQueuedAsANormalMessage()
    {
        await this.SendAsync(HeldTurnAction.Hold);
        await this.SendAsync(HeldTurnAction.Discard);
        Assert.Empty(this.queued);

        await this.SendAsync(HeldTurnAction.Release);

        Assert.Equal("Log a set.", Assert.Single(this.queued).Text);
    }

    [Fact]
    public async Task AHoldNotReleasedInTime_IsCancelled_AndItsLateReleaseCallsTheLlmAfresh()
    {
        await this.SendAsync(HeldTurnAction.Hold);
        await Eventually(() => this.CallCount == 1, "held call started");

        this.time.Advance(HeldTurnPrefetcher.HoldLimit);
        await Eventually(() => this.calls[0].IsCancellationRequested, "held call cancelled");
        await this.SendAsync(HeldTurnAction.Release);
        this.session.AddMessage(new LlmMessage { Role = "user", Content = "Log a set." });
        _ = this.prefetcher.StreamAsync(Request([]), this.session, CancellationToken.None);

        Assert.Equal(2, this.CallCount);
    }

    [Fact]
    public async Task AReleasedCallNotTakenInTime_IsCancelled()
    {
        await this.SendAsync(HeldTurnAction.Hold);
        await this.SendAsync(HeldTurnAction.Release);
        await Eventually(() => this.CallCount == 1, "held call started");

        this.time.Advance(HeldTurnPrefetcher.HoldLimit);
        await Task.Delay(50);
        Assert.False(this.calls[0].IsCancellationRequested);
        this.time.Advance(HeldTurnPrefetcher.ReleasedLimit);

        await Eventually(() => this.calls[0].IsCancellationRequested, "released call cancelled");
    }

    [Fact]
    public async Task NoHold_WhileTheConversationIsBusy()
    {
        this.session.EnqueuePending(Message());

        await this.SendAsync(HeldTurnAction.Hold);
        await Task.Delay(50);

        Assert.Equal(0, this.CallCount);
    }

    [Fact]
    public async Task NoHold_WhenTheConversationIsDueForIdleCompaction()
    {
        this.session.RestoreTimestamps(createdAt: null, DateTimeOffset.UtcNow.AddDays(-30));

        await this.SendAsync(HeldTurnAction.Hold);
        await Task.Delay(50);

        Assert.Equal(0, this.CallCount);
        // The check leaves the idle handling to the turn itself.
        Assert.False(this.session.NeedsIdleCompaction);
        Assert.Null(this.session.IdleHandledAt);
        Assert.Equal(1, this.session.MessageCount);
    }

    private int CallCount
    {
        get
        {
            lock (this.calls)
            {
                return this.calls.Count;
            }
        }
    }

    private ValueTask SendAsync(HeldTurnAction action)
        => this.prefetcher.EnqueueAsync(new HeldTurnRequest { TurnId = "c1", Action = action }, Message(), CancellationToken.None);

    private static LlmCompletionRequest Request(IReadOnlyList<LlmMessage> messages)
        => new() { Model = "m", Messages = messages, RequestId = "r", ConversationId = "c" };

    private static AgentMessage Message() => new()
    {
        ConversationId = "c",
        ChannelId = "discord-voice",
        Text = "Log a set.",
        Source = AgentMessageSource.User,
        IsVoice = true,
    };

    private static async Task Eventually(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, because);
            await Task.Delay(20);
        }
    }

    private static async IAsyncEnumerable<LlmStreamChunk> Hang([EnumeratorCancellation] CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        yield break;
    }
}
