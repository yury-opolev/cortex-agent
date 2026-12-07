using System.Runtime.CompilerServices;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Tests.Agent.Context;
using Cortex.Contained.Contracts.Llm;
using Microsoft.Extensions.Logging;

namespace Cortex.Contained.Agent.Host.Tests.Agent;

/// <summary>A turn the owner cancels (voice barge-in, abort) is a cancellation, not a consumer error.</summary>
public sealed class AgentRuntimeTurnCancellationTests
{
    private const string Conversation = "discord-voice-default";
    private readonly ILlmClient llm = Substitute.For<ILlmClient>();
    private readonly LevelLogger logger = new();

    private static AgentMessage Voice(string text) => new()
    {
        ConversationId = Conversation,
        ChannelId = "discord-voice",
        Text = text,
        Source = AgentMessageSource.User,
        IsVoice = true,
    };

    private static async IAsyncEnumerable<LlmStreamChunk> HangUntilCancelled(TaskCompletionSource started, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        started.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken);
        yield break;
    }

    private async Task RunAsync(AgentMessageChannel channel, Func<AgentRuntime, Task> scenario)
    {
        var runtime = ContextRuntimeHarness.Create(this.llm, ContextRuntimeHarness.Sessions(), channel, logger: this.logger);
        await runtime.StartProcessingAsync(CancellationToken.None);
        try
        {
            await scenario(runtime);
        }
        finally
        {
            await runtime.StopProcessingAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task BargeIn_CancelledTurn_IsLoggedAsInformation_AndTheNextMessageIsAnswered()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Interlocked.Increment(ref calls) == 1
                ? HangUntilCancelled(started, call.Arg<CancellationToken>())
                : ContextRuntimeHarness.Reply("go on"));
        var channel = new AgentMessageChannel();

        await this.RunAsync(channel, async runtime =>
        {
            Assert.True(channel.TryEnqueue(Voice("tell me about the bench press")));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await runtime.AbortGenerationAsync(Conversation);
            Assert.True(channel.TryEnqueue(Voice("wait, stop")));

            await ContextRuntimeHarness.WaitUntilAsync(() => Volatile.Read(ref calls) == 2 && runtime.TurnsInFlight == 0, "the message after the barge-in was never answered");
        });

        Assert.DoesNotContain(this.logger.Entries, e => e.Level >= LogLevel.Error && e.Message.StartsWith("Consumer error", StringComparison.Ordinal));
        Assert.Contains(this.logger.Entries, e => e.Level == LogLevel.Information && e.Message == "Generation cancelled for " + Conversation);
    }

    [Fact]
    public async Task CancellationNobodyRequested_IsStillAConsumerError()
    {
        this.llm.StreamCompleteAsync(Arg.Any<LlmCompletionRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => throw new TaskCanceledException());
        var channel = new AgentMessageChannel();

        await this.RunAsync(channel, async _ =>
        {
            Assert.True(channel.TryEnqueue(Voice("hello")));
            await ContextRuntimeHarness.WaitUntilAsync(() => this.logger.Entries.Any(e => e.Level == LogLevel.Error), "the failure was never logged");
        });

        Assert.Contains(this.logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("(correlationId=session-loop)", StringComparison.Ordinal));
    }

    private sealed class LevelLogger : ILogger<AgentRuntime>
    {
        private readonly List<(LogLevel Level, string Message)> entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (this.entries)
                {
                    return [.. this.entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (this.entries)
            {
                this.entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
