using System.Runtime.ExceptionServices;
using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Storage;
using Cortex.Contained.Agent.Host.WorkingMemory;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>
/// The seam over the shipped working-memory reflector (<see cref="WorkingMemoryReflector"/>): one
/// <see cref="IWorkingMemoryReflector.ApplyAsync"/> per coalesced update. The harness's exchanges become the reflector's
/// input lines through the shipped <see cref="WorkingMemoryExchanges.From"/> (one line each, long replies shortened like
/// live, the tool-result and delivery lines of the event log when the replay has them, unverified proactive rows read as
/// external text) and threads are mapped both ways. The reflector is built per profile: <c>ThreadTtlHours</c> and
/// <c>RunawayChars</c> from the profile, the model from <c>Evaluation:Replay:WorkingMemoryModel</c> else the memory
/// model. The real reflector has no detail setting, so a "rich" profile (S2) differs from S1 only by the rendered
/// <c>MaxThreads</c>. The lag rule, coalescing and caching stay in <see cref="ReplayWorkingMemoryTimeline"/>.
/// </summary>
public sealed class ReplayWorkingMemoryReflectorAdapter : IReplayWorkingMemory
{
    private readonly ILlmClient llm;
    private readonly IModelProvider models;
    private readonly string? model;
    private readonly TimeZoneInfo zone;
    private readonly ILogger<WorkingMemoryReflector> logger;
    private readonly Func<IReadOnlySet<string>, string>? newId;

    /// <param name="newId">Thread ids (tests pass a fixed one); null = the reflector's own.</param>
    public ReplayWorkingMemoryReflectorAdapter(ILlmClient llm, IModelProvider models, string? model, TimeZoneInfo zone, ILogger<WorkingMemoryReflector> logger, Func<IReadOnlySet<string>, string>? newId = null)
    {
        this.llm = llm;
        this.models = models;
        this.model = model;
        this.zone = zone;
        this.logger = logger;
        this.newId = newId;
    }

    public async Task<ReplayWorkingMemoryState> ApplyAsync(
        ReplayWorkingMemoryState previous,
        IReadOnlyList<ReplayExchange> exchanges,
        DateTimeOffset now,
        ReplayWorkingMemoryProfile profile,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(exchanges);
        ArgumentNullException.ThrowIfNull(profile);
        if (exchanges.Count == 0)
        {
            return previous;
        }

        var client = new BudgetStopCarrier(this.llm);
        var options = Options(profile, this.model);
        var reflector = new WorkingMemoryReflector(client, this.models, () => options, this.zone, this.logger, this.newId);
        var reflection = await reflector.ApplyAsync(ToThreads(previous.Threads), ToExchanges(exchanges), now, cancellationToken).ConfigureAwait(false);
        client.ThrowIfStopped();
        return reflection.Outcome switch
        {
            WorkingMemoryOutcome.Updated => new ReplayWorkingMemoryState(previous.Version + 1, now, FromThreads(reflection.Threads)),
            WorkingMemoryOutcome.NoExchanges => previous,
            WorkingMemoryOutcome.InvalidOutput => previous with { LastFailure = "invalid_output" },
            WorkingMemoryOutcome.Runaway => previous with { LastFailure = "runaway" },
            _ => previous with { LastFailure = reflection.FailureReason == "timeout" ? "timeout" : "llm_error", FailureStatus = reflection.FailureStatus },
        };
    }

    /// <summary>The real reflector's options for a profile (Part A on; nothing else of the live options matters to one call).</summary>
    internal static WorkingMemoryOptions Options(ReplayWorkingMemoryProfile profile, string? model) => new()
    {
        Enabled = true,
        MaxThreads = profile.MaxThreads,
        ThreadTtlHours = profile.ThreadTtlHours,
        RunawayChars = profile.RunawayChars,
        Model = model,
    };

    public static IReadOnlyList<WorkingMemoryThread> ToThreads(IReadOnlyList<ReplayWorkingMemoryThread> threads)
    {
        ArgumentNullException.ThrowIfNull(threads);
        return
        [
            .. threads.Select(t => new WorkingMemoryThread
            {
                Id = t.Id,
                Title = t.Title,
                State = t.State,
                Channels = t.Channels,
                StartedAt = t.StartedAt,
                TouchedAt = t.TouchedAt,
                Refs = t.Refs,
                OwnerRefs = t.OwnerRefs,
            }),
        ];
    }

    public static IReadOnlyList<ReplayWorkingMemoryThread> FromThreads(IReadOnlyList<WorkingMemoryThread> threads)
    {
        ArgumentNullException.ThrowIfNull(threads);
        return [.. threads.Select(t => new ReplayWorkingMemoryThread(t.Id, t.Title, t.State, t.Channels, t.StartedAt, t.TouchedAt, t.Refs) { OwnerRefs = t.OwnerRefs })];
    }

    /// <summary>The reflector input of <paramref name="exchanges"/>: their messages and event lines through the shipped builder.</summary>
    public static IReadOnlyList<WorkingMemoryExchange> ToExchanges(IReadOnlyList<ReplayExchange> exchanges)
    {
        ArgumentNullException.ThrowIfNull(exchanges);
        var unverified = exchanges.SelectMany(e => e.UnverifiedIds).ToHashSet();
        return WorkingMemoryExchanges.From(
            [.. exchanges.SelectMany(e => e.Messages).Select(Row)],
            [.. exchanges.SelectMany(e => e.Events)],
            unverified);
    }

    // Role and category decide the kind: the owner's own rows are owner-kind (only they create or extend a thread), external inbound text is external.
    private static MessageRecord Row(ReplayMessage message) => new()
    {
        Id = message.Id,
        UserId = message.Role == "user" ? "owner" : "assistant",
        ChannelId = message.ChannelId,
        Role = message.Role,
        Content = message.Content,
        Timestamp = message.Timestamp,
        Category = message.Category,
        ToolCalls = message.ToolCalls,
    };

    /// <summary>
    /// Passes calls through and remembers a budget stop of the metered client: the real reflector turns every client
    /// exception into a failed update (like live), which would let a stopped run cache a kept version.
    /// </summary>
    private sealed class BudgetStopCarrier(ILlmClient inner) : ILlmClient
    {
        private ExceptionDispatchInfo? stopped;

        public void ThrowIfStopped() => this.stopped?.Throw();

        public async Task<LlmCompletionResult> CompleteAsync(LlmCompletionRequest request, CancellationToken cancellationToken)
        {
            try
            {
                return await inner.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (ReplayBudgetExceededException ex)
            {
                this.stopped = ExceptionDispatchInfo.Capture(ex);
                throw;
            }
        }

        public IAsyncEnumerable<LlmStreamChunk> StreamCompleteAsync(LlmCompletionRequest request, CancellationToken cancellationToken) =>
            inner.StreamCompleteAsync(request, cancellationToken);
    }
}
