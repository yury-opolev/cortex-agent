using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Agent.Host.Llm;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.WorkingMemory;

/// <summary>
/// The real reflector: fades expired threads, fits the newest exchanges into the input budget, makes one call
/// (<see cref="WorkingMemoryOptions.Model"/> or the memory model, temperature 0, 20 s), guards the output size,
/// parses the op contract and applies it in code. Logs carry lengths, counts and error classes only.
/// </summary>
public sealed partial class WorkingMemoryReflector : IWorkingMemoryReflector
{
    /// <summary>Default call timeout.</summary>
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Output token limit: well above <see cref="WorkingMemoryOptions.RunawayChars"/>, so a long legitimate edit is never cut (the owner rule: no text caps).</summary>
    internal const int MaxOutputTokens = 16_384;

    private readonly ILlmClient client;
    private readonly IModelProvider models;
    private readonly Func<WorkingMemoryOptions> options;
    private readonly TimeZoneInfo zone;
    private readonly ILogger<WorkingMemoryReflector> logger;
    private readonly Func<IReadOnlySet<string>, string>? newId;
    private readonly TimeSpan timeout;

    /// <summary>Creates the reflector (<paramref name="newId"/> and <paramref name="timeout"/> exist for tests).</summary>
    public WorkingMemoryReflector(
        ILlmClient client,
        IModelProvider models,
        Func<WorkingMemoryOptions> options,
        TimeZoneInfo zone,
        ILogger<WorkingMemoryReflector> logger,
        Func<IReadOnlySet<string>, string>? newId = null,
        TimeSpan? timeout = null)
    {
        this.client = client;
        this.models = models;
        this.options = options;
        this.zone = zone;
        this.logger = logger;
        this.newId = newId;
        this.timeout = timeout ?? CallTimeout;
    }

    /// <inheritdoc />
    public async Task<WorkingMemoryReflection> ApplyAsync(
        IReadOnlyList<WorkingMemoryThread> previous,
        IReadOnlyList<WorkingMemoryExchange> exchanges,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(exchanges);
        if (exchanges.Count == 0)
        {
            return Kept(WorkingMemoryOutcome.NoExchanges, previous, null);
        }

        var options = this.options();
        var faded = WorkingMemoryOpApplier.Fade(previous, now, options.ThreadTtlHours);
        var (kept, omitted) = WorkingMemoryExchanges.FitNewest(exchanges, now, this.zone, WorkingMemoryExchanges.MaxInputChars);
        var request = new LlmCompletionRequest
        {
            Model = string.IsNullOrWhiteSpace(options.Model) ? this.models.MemoryModel : options.Model,
            Messages =
            [
                new LlmMessage { Role = "system", Content = WorkingMemoryPrompts.SystemPrompt },
                new LlmMessage { Role = "user", Content = WorkingMemoryPrompts.BuildUserPrompt(faded, kept, omitted, now, this.zone) },
            ],
            Temperature = 0.0,
            MaxTokens = MaxOutputTokens,
            ClampMaxTokensToModel = true,
            RequestId = $"working-memory-{Guid.NewGuid():N}",
            ConversationId = "working-memory",
        };

        string content;
        string? finishReason;
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            linked.CancelAfter(this.timeout);
            try
            {
                var result = await this.client.CompleteAsync(request, linked.Token).ConfigureAwait(false);
                if (!result.Success || string.IsNullOrWhiteSpace(result.Content))
                {
                    return this.Failed(previous, result.ErrorCode ?? "empty", result.Success ? null : ProviderErrorLabel.From(result.ErrorMessage));
                }

                content = result.Content;
                finishReason = result.FinishReason;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return this.Failed(previous, "timeout");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return this.Failed(previous, ex.GetType().Name);
            }
        }

        if (content.Length > options.RunawayChars)
        {
            this.LogRejected("runaway", content.Length);
            return Kept(WorkingMemoryOutcome.Runaway, previous, "runaway");
        }

        if (string.Equals(finishReason, "length", StringComparison.OrdinalIgnoreCase) || string.Equals(finishReason, "max_tokens", StringComparison.OrdinalIgnoreCase))
        {
            this.LogRejected("truncated", content.Length);
            return Kept(WorkingMemoryOutcome.Runaway, previous, "truncated");
        }

        var edit = WorkingMemoryOpParser.Parse(content);
        if (edit is null)
        {
            this.LogRejected("invalid_output", content.Length);
            return Kept(WorkingMemoryOutcome.InvalidOutput, previous, "invalid_output");
        }

        var applied = WorkingMemoryOpApplier.Apply(previous, edit, kept, now, options.ThreadTtlHours, this.newId);
        return new WorkingMemoryReflection(WorkingMemoryOutcome.Updated, applied.Threads, applied.Applied, applied.Dropped, applied.Expired, null);
    }

    private static WorkingMemoryReflection Kept(WorkingMemoryOutcome outcome, IReadOnlyList<WorkingMemoryThread> previous, string? reason) =>
        new(outcome, previous, 0, new Dictionary<string, int>(StringComparer.Ordinal), 0, reason);

    private WorkingMemoryReflection Failed(IReadOnlyList<WorkingMemoryThread> previous, string reason, string? status = null)
    {
        this.LogCallFailed(reason);
        return Kept(WorkingMemoryOutcome.Failed, previous, reason) with { FailureStatus = status };
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "[working-memory] reflector call failed ({Reason})")]
    private partial void LogCallFailed(string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[working-memory] reflector output rejected ({Reason}, chars={Chars})")]
    private partial void LogRejected(string reason, int chars);
}
