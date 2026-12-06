using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Cortex.Contained.Agent.Host.Evaluation.Labelling;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>A tool call the candidate asked for (recorded, never executed).</summary>
public sealed record ReplayToolCall(string Name, string Arguments);

/// <summary>One candidate reply with its metrics (text sealed in the run store; numbers in the report).</summary>
public sealed record ReplayGeneration(
    string PointId,
    string ConfigurationId,
    string Model,
    string SettingId,
    string? Text,
    IReadOnlyList<ReplayToolCall> ToolCalls,
    int PromptTokens,
    int CacheReadTokens,
    int CacheWriteTokens,
    int OutputTokens,
    double? TtftMs,
    double TotalMs,
    double CostUsd,
    bool AfterPause,
    string? StateBlock,
    string? WorkingMemoryBlock,
    string? Error)
{
    public int TotalInputTokens => this.PromptTokens + this.CacheReadTokens + this.CacheWriteTokens;
}

/// <summary>
/// One streamed call per point × configuration with the real tool definitions and the model's default thinking
/// (<c>ReasoningEffort</c> null), pinned to the provider that lists the model. The reply text and any tool calls are
/// recorded; tools are never executed, so a reply that would have called a tool is judged on that call. Measures
/// tokens (fresh, cache read/write, output), time to first token and total time. Provider errors keep only a status
/// label; a point after a pause starts with a nonce so it misses the prompt cache like a cold cache would.
/// </summary>
public sealed partial class ReplayGenerator
{
    private readonly ILlmClient llm;
    private readonly ReplayCostMeter meter;
    private readonly TimeProvider time;
    private readonly int maxAttempts;
    private readonly double temperature;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;

    public ReplayGenerator(ILlmClient llm, ReplayCostMeter meter, TimeProvider time, int maxAttempts, double temperature, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        this.llm = llm;
        this.meter = meter;
        this.time = time;
        this.maxAttempts = maxAttempts;
        this.temperature = temperature;
        this.delay = delay ?? Task.Delay;
    }

    public async Task<ReplayGeneration> GenerateAsync(DecisionPoint point, ReplayConfiguration configuration, ReplayRequest request, IReadOnlyList<LlmToolDefinition> tools, int maxOutputTokens, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(point);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(tools);
        var messages = point.AfterPause ? ColdCache(request.Messages, point.Id) : request.Messages;
        string? error = null;
        for (var attempt = 0; attempt < this.maxAttempts; attempt++)
        {
            var outcome = await this.StreamOnceAsync(point, configuration, messages, tools, maxOutputTokens, cancellationToken).ConfigureAwait(false);
            if (outcome.Error is null)
            {
                var usage = outcome.Usage ?? new LlmTokenUsage();
                return new ReplayGeneration(
                    point.Id, configuration.Id, configuration.Model, configuration.Setting.Id, outcome.Text, outcome.ToolCalls,
                    usage.PromptTokens, usage.CacheReadTokens, usage.CacheWriteTokens, usage.CompletionTokens,
                    outcome.TtftMs, outcome.TotalMs, ReplayCostMeter.Cost(this.meter.PriceOf(configuration.Model), usage),
                    point.AfterPause, request.StateBlock, request.WorkingMemoryBlock, null);
            }

            error = outcome.Error;
            if (attempt + 1 < this.maxAttempts)
            {
                await this.delay(LabellingLlm.Backoff(attempt, error), cancellationToken).ConfigureAwait(false);
            }
        }

        return new ReplayGeneration(
            point.Id, configuration.Id, configuration.Model, configuration.Setting.Id, null, [], 0, 0, 0, 0, null, 0, 0,
            point.AfterPause, request.StateBlock, request.WorkingMemoryBlock, error);
    }

    /// <summary>
    /// True when a stored error label comes from the data (a request the provider rejects: HTTP 400, 413, 422), so
    /// repeating it would fail the same way. Everything else — HTTP 429, 5xx, timeouts, credentials, transport — is
    /// transient and stops the run resumably instead of becoming a permanent <c>generation_failed</c>.
    /// </summary>
    internal static bool IsDataCaused(string error) => error is "HTTP 400" or "HTTP 413" or "HTTP 422";

    internal static IReadOnlyList<LlmMessage> ColdCache(IReadOnlyList<LlmMessage> messages, string pointId) =>
        messages.Count > 0 && messages[0].Role == "system"
            ? [messages[0] with { Content = "[replay " + pointId + "]\n" + messages[0].Content }, .. messages.Skip(1)]
            : messages;

    /// <summary>"HTTP 529" for an HTTP error, otherwise a generic label (provider messages may carry body text).</summary>
    internal static string ErrorLabel(string error) =>
        HttpStatus().Match(error) is { Success: true } status ? "HTTP " + status.Groups[1].Value : "transport error";

    [GeneratedRegex(@"\bHTTP (\d{3})\b")]
    private static partial Regex HttpStatus();

    private async Task<Outcome> StreamOnceAsync(DecisionPoint point, ReplayConfiguration configuration, IReadOnlyList<LlmMessage> messages, IReadOnlyList<LlmToolDefinition> tools, int maxOutputTokens, CancellationToken cancellationToken)
    {
        var request = new LlmCompletionRequest
        {
            Model = configuration.Model,
            Messages = messages,
            Tools = tools.Count > 0 ? tools : null,
            Temperature = this.temperature,
            MaxTokens = maxOutputTokens,
            RequestId = string.Create(CultureInfo.InvariantCulture, $"replay-{point.Id}-{Guid.NewGuid():N}"),
            ConversationId = ReplayKeys.ConversationId,
            PinnedProvider = true,
        };

        var started = this.time.GetTimestamp();
        double? ttft = null;
        var text = new StringBuilder();
        var calls = new SortedDictionary<int, (string? Name, StringBuilder Arguments)>();
        LlmTokenUsage? usage = null;
        await foreach (var chunk in this.llm.StreamCompleteAsync(request, cancellationToken).ConfigureAwait(false))
        {
            if (chunk.ErrorMessage is not null)
            {
                return Outcome.Failed(ErrorLabel(chunk.ErrorMessage));
            }

            if (chunk.IsKeepAlive)
            {
                continue;
            }

            if (chunk.ContentDelta is not null || chunk.ToolCallDeltas is { Count: > 0 })
            {
                ttft ??= this.time.GetElapsedTime(started).TotalMilliseconds;
            }

            text.Append(chunk.ContentDelta);
            foreach (var delta in chunk.ToolCallDeltas ?? [])
            {
                var call = calls.TryGetValue(delta.Index, out var existing) ? existing : (null, new StringBuilder());
                calls[delta.Index] = (delta.Name ?? call.Name, call.Arguments.Append(delta.ArgumentsDelta));
            }

            if (chunk.Usage is not null)
            {
                usage = chunk.Usage;
            }
        }

        return new Outcome(
            text.Length == 0 ? null : text.ToString(),
            [.. calls.Values.Where(c => c.Name is not null).Select(c => new ReplayToolCall(c.Name!, c.Arguments.ToString()))],
            usage,
            ttft,
            this.time.GetElapsedTime(started).TotalMilliseconds,
            null);
    }

    private sealed record Outcome(string? Text, IReadOnlyList<ReplayToolCall> ToolCalls, LlmTokenUsage? Usage, double? TtftMs, double TotalMs, string? Error)
    {
        public static Outcome Failed(string error) => new(null, [], null, null, 0, error);
    }
}
