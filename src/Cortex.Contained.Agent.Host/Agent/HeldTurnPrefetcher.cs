using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Cortex.Contained.Agent.Host.Pipeline;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>What <see cref="HeldTurnPrefetcher"/> borrows from the runtime.</summary>
/// <param name="BuildRequest">The turn's LLM request for a session (round 0): (session, channel id, is voice, token).</param>
/// <param name="Enqueue">Puts a message on the runtime's queue.</param>
/// <param name="MaxHistory">The history bound a turn trims to after adding its message.</param>
internal sealed record HeldTurnHooks(
    Func<AgentSession, string, bool, CancellationToken, Task<LlmCompletionRequest>> BuildRequest,
    Func<AgentMessage, CancellationToken, ValueTask> Enqueue,
    int MaxHistory);

/// <summary>
/// Gated preemption of voice turns (spec §4.3, <see cref="HeldTurnRequest"/>). A held message is not a
/// turn: nothing is queued, no history, store, event or outcome is written, no tool runs. Only the
/// turn's first LLM call starts, on a copy of the conversation plus the held text, and its stream is
/// buffered. The released message is queued as a normal message; when its turn's first call comes and
/// the conversation is exactly the copy (nothing was added, glued, trimmed or compacted meanwhile), that
/// call is the buffered one, so the time the owner's turn took to be decided was spent thinking. A
/// discarded, expired (<see cref="HoldLimit"/>, <see cref="ReleasedLimit"/>) or outdated prefetch is
/// cancelled. A hold is skipped while the conversation is busy (a turn running or queued) or due for
/// idle compaction, since its first call would not see what the turn sees.
/// </summary>
internal sealed partial class HeldTurnPrefetcher
{
    /// <summary>A held turn not released by then is dropped (the Bridge discards it then too).</summary>
    internal static readonly TimeSpan HoldLimit = TimeSpan.FromSeconds(5);

    /// <summary>A released turn's buffered call not taken by then (its turn waited behind another) is dropped.</summary>
    internal static readonly TimeSpan ReleasedLimit = TimeSpan.FromSeconds(30);

    private readonly ILlmClient llm;
    private readonly AgentSessionStore sessions;
    private readonly HeldTurnHooks hooks;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly ConcurrentDictionary<string, Prefetch> prefetches = new(StringComparer.Ordinal);

    public HeldTurnPrefetcher(ILlmClient llm, AgentSessionStore sessions, HeldTurnHooks hooks, TimeProvider time, ILogger logger)
    {
        this.llm = llm;
        this.sessions = sessions;
        this.hooks = hooks;
        this.time = time;
        this.logger = logger;
    }

    /// <summary>Queues <paramref name="message"/> unless it is a hold or a discard, which only start or cancel a prefetch.</summary>
    public async ValueTask EnqueueAsync(HeldTurnRequest? held, AgentMessage message, CancellationToken cancellationToken)
    {
        switch (held?.Action)
        {
            case HeldTurnAction.Hold:
                this.Hold(held.TurnId, message);
                return;
            case HeldTurnAction.Discard:
                this.Drop(message.ConversationId, held.TurnId, "discarded");
                return;
            case HeldTurnAction.Release:
                this.Release(message.ConversationId, held.TurnId);
                break;
        }

        await this.hooks.Enqueue(message, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The turn's LLM stream: the released prefetch when <paramref name="session"/> is still what it was built on, else a new call.</summary>
    public IAsyncEnumerable<LlmStreamChunk> StreamAsync(LlmCompletionRequest request, AgentSession session, CancellationToken cancellationToken)
        => this.TakeReleased(session) is { } prefetch
            ? prefetch.ReadAsync(cancellationToken)
            : this.llm.StreamCompleteAsync(request, cancellationToken);

    private void Hold(string turnId, AgentMessage message)
    {
        var text = ContentSanitizer.Sanitize(message.Text);
        if (!this.sessions.TryGet(message.ConversationId, out var live) || live is null
            || live.IsGenerating || live.PendingMessageCount > 0 || live.NeedsIdleCompaction || this.sessions.IsIdleExpired(live)
            || string.IsNullOrWhiteSpace(text))
        {
            this.LogHoldSkipped(message.ConversationId, turnId);
            return;
        }

        var copy = new AgentSession(message.ConversationId);
        copy.RewriteHistory(live.GetHistory());
        copy.AddMessage(new LlmMessage { Role = "user", Content = text, Timestamp = message.Timestamp });
        copy.TrimHistory(this.hooks.MaxHistory);
        var prefetch = new Prefetch(turnId, copy.GetHistory());
        if (this.prefetches.TryRemove(message.ConversationId, out var replaced))
        {
            replaced.Dispose();
        }

        this.prefetches[message.ConversationId] = prefetch;
        prefetch.Start(ct => this.PumpAsync(copy, message, prefetch, ct));
        this.Expire(message.ConversationId, prefetch, HoldLimit);
        this.LogHeld(message.ConversationId, turnId);
    }

    private async Task PumpAsync(AgentSession copy, AgentMessage message, Prefetch prefetch, CancellationToken ct)
    {
        using (copy)
        {
            var request = await this.hooks.BuildRequest(copy, message.ChannelId, message.IsVoice, ct).ConfigureAwait(false);
            await foreach (var chunk in this.llm.StreamCompleteAsync(request, ct).ConfigureAwait(false))
            {
                prefetch.Write(chunk);
            }
        }
    }

    private void Release(string conversationId, string turnId)
    {
        if (this.prefetches.TryGetValue(conversationId, out var prefetch) && prefetch.TurnId == turnId && prefetch.TryRelease())
        {
            this.Expire(conversationId, prefetch, ReleasedLimit);
            this.LogReleased(conversationId, turnId);
        }
    }

    private void Drop(string conversationId, string turnId, string reason)
    {
        if (this.prefetches.TryGetValue(conversationId, out var prefetch) && prefetch.TurnId == turnId
            && this.prefetches.TryRemove(new KeyValuePair<string, Prefetch>(conversationId, prefetch)))
        {
            prefetch.Dispose();
            this.LogDropped(conversationId, turnId, reason);
        }
    }

    private void Expire(string conversationId, Prefetch prefetch, TimeSpan after)
    {
        var released = prefetch.Released;
        _ = Task.Delay(after, this.time).ContinueWith(
            _ =>
            {
                if (prefetch.Released == released)
                {
                    this.Drop(conversationId, prefetch.TurnId, released ? "not taken in time" : "not released in time");
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
    }

    private Prefetch? TakeReleased(AgentSession session)
    {
        if (!this.prefetches.TryGetValue(session.ConversationId, out var prefetch) || !prefetch.Released
            || !this.prefetches.TryRemove(new KeyValuePair<string, Prefetch>(session.ConversationId, prefetch)))
        {
            return null;
        }

        if (prefetch.BuiltOn(session.GetHistory()))
        {
            this.LogTaken(session.ConversationId, prefetch.TurnId);
            return prefetch;
        }

        prefetch.Dispose();
        this.LogDropped(session.ConversationId, prefetch.TurnId, "the conversation changed");
        return null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[held-turn] {ConversationId} turn={TurnId} held: first LLM call started")]
    private partial void LogHeld(string conversationId, string turnId);

    [LoggerMessage(Level = LogLevel.Information, Message = "[held-turn] {ConversationId} turn={TurnId} hold skipped (conversation busy or not ready)")]
    private partial void LogHoldSkipped(string conversationId, string turnId);

    [LoggerMessage(Level = LogLevel.Information, Message = "[held-turn] {ConversationId} turn={TurnId} released")]
    private partial void LogReleased(string conversationId, string turnId);

    [LoggerMessage(Level = LogLevel.Information, Message = "[held-turn] {ConversationId} turn={TurnId} taken by its turn")]
    private partial void LogTaken(string conversationId, string turnId);

    [LoggerMessage(Level = LogLevel.Information, Message = "[held-turn] {ConversationId} turn={TurnId} dropped: {Reason}")]
    private partial void LogDropped(string conversationId, string turnId, string reason);

    /// <summary>One held turn's buffered first LLM call; disposing it cancels the call.</summary>
    private sealed class Prefetch(string turnId, IReadOnlyList<LlmMessage> history) : IDisposable
    {
        private readonly CancellationTokenSource cts = new();
        private readonly Channel<LlmStreamChunk> chunks = Channel.CreateUnbounded<LlmStreamChunk>(new UnboundedChannelOptions { SingleReader = true });
        private int released;

        public string TurnId { get; } = turnId;

        public bool Released => Volatile.Read(ref this.released) == 1;

        public bool TryRelease() => Interlocked.CompareExchange(ref this.released, 1, 0) == 0;

        public void Start(Func<CancellationToken, Task> pump)
        {
            var token = this.cts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    await pump(token).ConfigureAwait(false);
                    this.chunks.Writer.TryComplete();
                }
#pragma warning disable CA1031 // the failure belongs to the turn that reads the stream (or to nobody)
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    this.chunks.Writer.TryComplete(ex);
                }
            });
        }

        public void Write(LlmStreamChunk chunk) => this.chunks.Writer.TryWrite(chunk);

        /// <summary>The live history is the copy the call was built on: the same messages, and the same text for the turn's own.</summary>
        public bool BuiltOn(IReadOnlyList<LlmMessage> live)
        {
            if (live.Count != history.Count || live.Count == 0)
            {
                return false;
            }

            for (var i = 0; i < live.Count - 1; i++)
            {
                if (!ReferenceEquals(live[i], history[i]))
                {
                    return false;
                }
            }

            return live[^1].Role == "user" && string.Equals(live[^1].Content, history[^1].Content, StringComparison.Ordinal);
        }

        public async IAsyncEnumerable<LlmStreamChunk> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            using (this)
            {
                using var link = cancellationToken.Register(this.Cancel);
                await foreach (var chunk in this.chunks.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    yield return chunk;
                }
            }
        }

        public void Dispose()
        {
            this.Cancel();
            this.cts.Dispose();
        }

        private void Cancel()
        {
            try
            {
                this.cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed: the call was cancelled then.
            }
        }
    }
}
