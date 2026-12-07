using Cortex.Contained.Agent.Host.Agent;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>Outcome class of one night-job LLM call.</summary>
public enum ConsolidationLlmStatus
{
    /// <summary>Content returned.</summary>
    Ok,

    /// <summary>Not called: the agent is busy.</summary>
    Busy,

    /// <summary>Not called: the budget is exhausted.</summary>
    BudgetExhausted,

    /// <summary>A message arrived during the call; the output was discarded.</summary>
    Interrupted,

    /// <summary>Provider error, empty answer or timeout.</summary>
    Failed,
}

/// <summary>The result of <see cref="ConsolidationLlm.CompleteAsync(string, string, string, StepContext, CancellationToken)"/>.</summary>
/// <param name="Status">Outcome class.</param>
/// <param name="Content">The answer (only when <see cref="IsOk"/>).</param>
/// <param name="FinishReason">The provider's finish reason when <see cref="IsOk"/> (<c>length</c>/<c>max_tokens</c> = cut at the output limit).</param>
public sealed record ConsolidationLlmResult(ConsolidationLlmStatus Status, string? Content, string? FinishReason = null)
{
    /// <summary>True when <see cref="Content"/> holds an answer.</summary>
    public bool IsOk => this.Status == ConsolidationLlmStatus.Ok;

    /// <summary>True when the step must stop now and resume later (busy, interrupted, out of budget).</summary>
    public bool ShouldStop => this.Status is ConsolidationLlmStatus.Busy or ConsolidationLlmStatus.Interrupted or ConsolidationLlmStatus.BudgetExhausted;

    /// <summary>The step status for <see cref="ShouldStop"/>.</summary>
    public StepStatus StopStatus => this.Status == ConsolidationLlmStatus.BudgetExhausted ? StepStatus.BudgetExhausted : StepStatus.Paused;
}

/// <summary>
/// The single LLM path of the night job: busy check → budget → call under a token linked to the interrupt token and a
/// 2-minute timeout. Model = <see cref="ConsolidationOptions.Model"/> or the memory-extraction model. Logs carry step
/// names and error classes only.
/// </summary>
public sealed partial class ConsolidationLlm
{
    /// <summary>A call slower than this fails.</summary>
    internal static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(2);

    private readonly ILlmClient client;
    private readonly IModelProvider models;
    private readonly Func<ConsolidationOptions> options;
    private readonly ILogger<ConsolidationLlm> logger;
    private readonly ConsolidationMetrics? metrics;

    /// <summary>Creates the call path.</summary>
    public ConsolidationLlm(ILlmClient client, IModelProvider models, Func<ConsolidationOptions> options, ILogger<ConsolidationLlm> logger, ConsolidationMetrics? metrics = null)
    {
        this.client = client;
        this.models = models;
        this.options = options;
        this.logger = logger;
        this.metrics = metrics;
    }

    /// <summary>One guarded call for <paramref name="stepName"/> with the standard output limit (<see cref="TokenLimits.Medium"/>).</summary>
    public Task<ConsolidationLlmResult> CompleteAsync(string stepName, string systemPrompt, string userPrompt, StepContext context, CancellationToken cancellationToken) =>
        this.CompleteAsync(stepName, systemPrompt, userPrompt, context, TokenLimits.Medium, cancellationToken);

    /// <summary>
    /// One guarded call for <paramref name="stepName"/> asking for up to <paramref name="maxTokens"/> output tokens; above
    /// <see cref="TokenLimits.Medium"/> the request is clamped to the model's known output limit.
    /// </summary>
    public async Task<ConsolidationLlmResult> CompleteAsync(string stepName, string systemPrompt, string userPrompt, StepContext context, int maxTokens, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTokens);
        ArgumentNullException.ThrowIfNull(systemPrompt);
        ArgumentNullException.ThrowIfNull(userPrompt);
        ArgumentNullException.ThrowIfNull(context);

        var busy = await context.Activity.CheckAsync(cancellationToken).ConfigureAwait(false);
        if (busy != BusyReason.None)
        {
            this.LogBusy(stepName, busy);
            return new ConsolidationLlmResult(ConsolidationLlmStatus.Busy, null);
        }

        if (!context.Budget.TryTake(stepName, systemPrompt.Length + userPrompt.Length))
        {
            this.LogBudgetExhausted(stepName);
            return new ConsolidationLlmResult(ConsolidationLlmStatus.BudgetExhausted, null);
        }

        this.metrics?.LlmCall(stepName);
        var configured = this.options().Model;
        var request = new LlmCompletionRequest
        {
            Model = string.IsNullOrWhiteSpace(configured) ? this.models.MemoryModel : configured,
            Messages =
            [
                new LlmMessage { Role = "system", Content = systemPrompt },
                new LlmMessage { Role = "user", Content = userPrompt },
            ],
            Temperature = 0.0,
            MaxTokens = maxTokens,
            ClampMaxTokensToModel = maxTokens > TokenLimits.Medium,
            RequestId = $"consolidation-{Guid.NewGuid():N}",
            ConversationId = "nightly-consolidation",
        };

        var interrupt = context.Activity.InterruptToken;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, interrupt);
        linked.CancelAfter(CallTimeout);
        try
        {
            var result = await this.client.CompleteAsync(request, linked.Token).ConfigureAwait(false);
            if (!result.Success || string.IsNullOrWhiteSpace(result.Content))
            {
                var errorClass = result.ErrorCode ?? "empty";
                this.LogFailed(stepName, errorClass);
                return new ConsolidationLlmResult(ConsolidationLlmStatus.Failed, null);
            }

            return new ConsolidationLlmResult(ConsolidationLlmStatus.Ok, result.Content, result.FinishReason);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (interrupt.IsCancellationRequested)
            {
                this.LogInterrupted(stepName);
                return new ConsolidationLlmResult(ConsolidationLlmStatus.Interrupted, null);
            }

            this.LogFailed(stepName, "timeout");
            return new ConsolidationLlmResult(ConsolidationLlmStatus.Failed, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var errorType = ex.GetType().Name;
            this.LogFailed(stepName, errorType);
            return new ConsolidationLlmResult(ConsolidationLlmStatus.Failed, null);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] {Step}: agent busy ({Reason}), pausing")]
    private partial void LogBusy(string step, BusyReason reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] {Step}: LLM budget exhausted")]
    private partial void LogBudgetExhausted(string step);

    [LoggerMessage(Level = LogLevel.Information, Message = "[consolidation] {Step}: a message arrived, call discarded")]
    private partial void LogInterrupted(string step);

    [LoggerMessage(Level = LogLevel.Warning, Message = "[consolidation] {Step}: LLM call failed ({ErrorClass})")]
    private partial void LogFailed(string step, string errorClass);
}
